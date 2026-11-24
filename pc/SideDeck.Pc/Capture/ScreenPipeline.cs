using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Vortice.Direct3D11;
using Size = System.Drawing.Size;

namespace SideDeck.Pc;

/// <summary>Настройки конвейера второго экрана.</summary>
/// <param name="Monitor">Какой монитор захватывать.</param>
/// <param name="Fps">Не больше стольких кадров в секунду.</param>
/// <param name="Mbps">Битрейт H.264, мегабит/с.</param>
/// <param name="Encoder">Аппаратный (если есть) или сразу программный кодировщик.</param>
/// <param name="Pacing">Когда кодировать: только изменения / изменения + один повтор / всегда.</param>
/// <param name="LowGpuPriority">Понизить приоритет нашей работы на видеокарте (игра важнее).</param>
/// <param name="OutputSize">
/// Размер видео, если он не такой, как у монитора (режим «Дублировать»: кадр уменьшаем под телефон).
/// Видеопроцессор уменьшает кадр в том же проходе, где переводит BGRA→NV12, — лишней работы видеокарте нет.
/// null — видео размером с монитор (как раньше).
/// </param>
public sealed record PipelineOptions(MonitorInfo Monitor, int Fps, int Mbps, EncoderKind Encoder, PacingMode Pacing, bool LowGpuPriority,
                                     Size? OutputSize = null);

/// <summary>
/// Конвейер второго экрана (замена ffmpeg): захват монитора (WGC) → «темп» (FramePacer) → BGRA→NV12
/// (видеоблок GPU) → H.264 (Media Foundation) → sink (обычно сокет к телефону).
///
/// Потоки:
/// 1) Поток кодирования «SideDeck screen encode» — единственный, кто трогает захват/конвертер/кодировщик
///    (создаёт, кодирует, пересоздаёт, освобождает). Тикает раз в 1000/Fps мс по точному таймеру Windows.
/// 2) Выход кодировщика приходит из ЕГО потока (аппаратный) или изнутри Encode (программный) — там кадр
///    только кладётся в FrameQueue, без ожидания сети.
/// 3) Задача отправки забирает кадры из очереди и зовёт sink(кадр), затем sink(AUD) — строго по одному,
///    по порядку. Медленный sink не тормозит кодирование: очередь ограничена, лишние P-кадры выбрасываются,
///    и просим ключевой кадр.
/// 4) События (отказ кодировщика из пула потоков, ошибка захвата, монитор пропал, сменился размер, Recreate)
///    только ставят флаги и будят поток кодирования — тот всё делает сам. Так Dispose кодировщика никогда
///    не совпадёт с Encode.
///
/// Экономия видеокарты: кадр конвертируется в NV12 только если кодировщик готов его принять, и сразу
/// в свободную текстуру кодировщика, прямо из «последнего кадра» захвата (без промежуточных копий).
///
/// Завершение (Completion, без исключения; причина — StopReason, её вид — StopKind): монитор пропал,
/// видеокарта потеряна (проверяем и сами раз в секунду — на неподвижном экране D3D-вызовов нет и иначе
/// потерю никто бы не заметил), ошибка sink, кодировщик/захват отказывают слишком часто (3 раза за 10 с),
/// не удалось пересоздать, монитор сменил размер, Dispose.
/// Смену размера конвейер НЕ переживает молча: телефон получил {w,h} один раз в начале сеанса, а область
/// касаний считается по старому размеру, — поэтому стоп (SizeChanged), и ScreenStreamer закрывает сеанс,
/// чтобы телефон переподключился и получил новые размеры.
/// Перезапуск после остановки — дело ScreenStreamer.
/// </summary>
public sealed class ScreenPipeline : IDisposable
{
    /// <summary>
    /// Сколько готовых кадров может ждать отправки. Мало — специально: цель второго экрана — малая задержка.
    /// 3 кадра — это не больше ~100 мс при 30 к/с (~50 мс при 60). Если телефон не успевает, лучше выбросить
    /// P-кадры и прислать свежий ключевой, чем копить отставание.
    /// </summary>
    const int QueueCapacity = 3;
    /// <summary>Сколько после остановки ждать задачу отправки, которая дописывает кадр в sink.</summary>
    const int WriterWaitMs = 1000;
    /// <summary>Сколько отказов кодировщика за окно терпим: на третьем — останавливаемся.</summary>
    const int MaxFailures = 3;
    static readonly TimeSpan FailureWindow = TimeSpan.FromSeconds(10);

    readonly PipelineOptions _o;
    readonly Func<ReadOnlyMemory<byte>, ValueTask> _sink;
    readonly FrameQueue _queue = new(QueueCapacity);
    readonly SemaphoreSlim _writeGate = new(1, 1);   // «сейчас идёт отправка кадра+AUD» (см. Rebuild)
    readonly CancellationTokenSource _cts = new();
    readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly AutoResetEvent _wake = new(false);       // разбудить поток кодирования раньше тика
    readonly Stopwatch _clock = Stopwatch.StartNew();
    readonly object _sync = new();                    // для StopReason / VideoSize / EncoderName / Recreate
    readonly List<TimeSpan> _failures = new();        // когда отказывал кодировщик (для окна 10 с)
    Thread? _thread;
    Task? _writer;                                    // задача отправки (WriteLoop)
    volatile bool _closed;                            // Completion вот-вот завершится: в sink больше ничего не пишем

    // Поток сейчас внутри вызова sink (синхронная его часть). Нужно Dispose: если его зовут из sink,
    // ждать поток кодирования нельзя — тот сам ждёт задачу отправки, получится взаимное ожидание.
    [ThreadStatic] static bool t_inSink;

    // Ресурсы — только из потока кодирования (и из Start до запуска потока).
    ID3D11Device? _device;
    WgcCapture? _capture;
    Nv12Converter? _converter;
    H264Encoder? _encoder;
    FramePacer _pacer;
    readonly TimeSpan _pacerInterval;  // 1/Fps — так же, как считает FramePacer (TimeSpan.FromSeconds)

    // Флаги-запросы от других потоков.
    volatile bool _stopping;
    volatile bool _sizeChanged;
    volatile bool _forceSizeMismatch;   // тест: считать, что размер сменился, даже если он тот же
    volatile string? _captureError;     // захват подряд не смог принять/скопировать кадры (ещё не обработано)
    volatile string? _encoderFailure;   // причина отказа текущего кодировщика (ещё не обработан)
    int _generation;                    // «поколение» кодировщика: выходы и отказы старых игнорируем
    int _keyRequests;                   // сколько раз попросили ключевой кадр (обнуляет поток кодирования)
    int _recreateRequested, _recreateDone;

    string? _stopReason;
    PipelineStopKind? _stopKind;
    Size _videoSize;
    string _encoderName = "";
    bool _isHardware;

    // Статистика (для лога и тестов).
    long _framesSent, _bytesSent;
    long _ticks, _tries, _submitted, _encodeTicks; // тиков; попыток подать кадр; подано; время в EncodeWith (Stopwatch)

    /// <summary>Завершается (без исключения), когда конвейер остановился и всё освободил. Причина — StopReason.</summary>
    public Task Completion => _completion.Task;

    /// <summary>Почему конвейер остановился (null — работает).</summary>
    public string? StopReason { get { lock (_sync) return _stopReason; } }

    /// <summary>Вид причины остановки (null — работает). По нему ScreenStreamer решает, что делать дальше.</summary>
    public PipelineStopKind? StopKind { get { lock (_sync) return _stopKind; } }

    /// <summary>Размер видео (чётный, как у кодировщика).</summary>
    public Size VideoSize { get { lock (_sync) return _videoSize; } }

    /// <summary>Имя текущего кодировщика (например, «AMDh264Encoder»).</summary>
    public string EncoderName { get { lock (_sync) return _encoderName; } }

    /// <summary>Текущий кодировщик аппаратный (видеокарта), а не программный (процессор).</summary>
    public bool IsHardware { get { lock (_sync) return _isHardware; } }

    /// <summary>Текущий кодировщик — для тестов (имитация отказа).</summary>
    internal H264Encoder? CurrentEncoder => Volatile.Read(ref _encoder);

    /// <summary>Текущий захват — для тестов (имитация ошибок захвата).</summary>
    internal WgcCapture? CurrentCapture => Volatile.Read(ref _capture);

    /// <summary>
    /// Для тестов: подменить ответ DeviceRemovedReason (например, 0x887A0005 — «видеокарта отключена»).
    /// null — спрашивать настоящее устройство.
    /// </summary>
    internal int? InjectDeviceRemovedReason { get; set; }

    internal long FramesSent => Interlocked.Read(ref _framesSent);
    internal long BytesSent => Interlocked.Read(ref _bytesSent);

    /// <summary>Счётчики для лога и тестов: тики, попытки, поданные кадры, среднее время подачи.</summary>
    internal string Stats
    {
        get
        {
            long tries = Interlocked.Read(ref _tries);
            double avgMs = tries == 0 ? 0 : Interlocked.Read(ref _encodeTicks) * 1000.0 / Stopwatch.Frequency / tries;
            return $"тиков {Interlocked.Read(ref _ticks)}, попыток {tries}, подано {Interlocked.Read(ref _submitted)}, " +
                   $"подача в среднем {avgMs:F1} мс, отправлено {FramesSent}, выброшено {_queue.Dropped}";
        }
    }

    ScreenPipeline(PipelineOptions o, Func<ReadOnlyMemory<byte>, ValueTask> sink)
    {
        if (o.Fps < 1) throw new ArgumentOutOfRangeException(nameof(o), "Fps должен быть ≥ 1");
        _o = o;
        _sink = sink;
        _pacer = new FramePacer(o.Pacing, o.Fps);
        _pacerInterval = TimeSpan.FromSeconds(1.0 / Math.Max(1, o.Fps));
    }

    /// <summary>
    /// Создать всё (устройство, захват, конвертер, кодировщик) и запустить. Ошибка создания — исключение
    /// отсюда (ничего не остаётся висеть). Дальше ошибки не бросаются, а завершают Completion.
    /// </summary>
    public static ScreenPipeline Start(PipelineOptions o, Func<ReadOnlyMemory<byte>, ValueTask> sink)
    {
        var p = new ScreenPipeline(o, sink);
        try
        {
            p._device = D3D.CreateDeviceForMonitor(o.Monitor.Handle, o.LowGpuPriority);
            p.StartCapture();
            p.CreateEncoder();
        }
        catch
        {
            p.ReleaseResources();
            throw;
        }

        var c = p._capture!;
        var e = p._encoder!;
        Log.Write($"второй экран: свой захват {o.Monitor.DeviceName} {c.Size.Width}×{c.Size.Height} → «{e.Name}» " +
                  $"({(e.IsHardware ? "аппаратный" : "программный")}), видео {e.Width}×{e.Height}, {o.Fps} к/с, {o.Mbps} Мбит/с, " +
                  $"темп {o.Pacing}, приоритет GPU {(o.LowGpuPriority ? "низкий" : "обычный")}; " +
                  $"без рамки: {c.BorderRemoved}, MinUpdateInterval: {c.MinUpdateIntervalSet}");

        Interlocked.Increment(ref p._keyRequests); // первый кадр — ключевой
        p._thread = new Thread(p.EncodeLoop) { IsBackground = true, Name = "SideDeck screen encode" };
        p._thread.Start();
        p._writer = Task.Run(p.WriteLoop);
        return p;
    }

    /// <summary>
    /// Пересоздать захват и кодировщик (например, после смены видеорежима). Делает это поток кодирования;
    /// вызов ждёт окончания (до 5 с), чтобы следующий выход в sink был уже от нового кодировщика (ключевой, с SPS/PPS).
    /// </summary>
    internal void Recreate()
    {
        int ticket;
        lock (_sync)
        {
            if (_stopping) return;
            ticket = ++_recreateRequested;
        }
        Wake();
        if (Thread.CurrentThread == _thread) return; // из самого потока кодирования ждать себя нельзя
        lock (_sync)
        {
            var deadline = Environment.TickCount64 + 5000;
            while (_recreateDone < ticket && !_stopping)
            {
                long left = deadline - Environment.TickCount64;
                if (left <= 0) break;
                Monitor.Wait(_sync, (int)left);
            }
        }
    }

    /// <summary>Обработчик WGC «монитор пропал» (internal — тест зовёт его напрямую).</summary>
    internal void OnCaptureClosed() => Stop("монитор пропал — захват закрыт Windows", PipelineStopKind.Capture);

    /// <summary>Для тестов: сделать вид, что монитор сменил размер (как событие SizeChanged от WGC).</summary>
    internal void SimulateSizeChange()
    {
        _forceSizeMismatch = true;
        _sizeChanged = true;
        Wake();
    }

    // ======================================================================================
    // Поток кодирования
    // ======================================================================================

    void EncodeLoop()
    {
        using var timer = new PreciseTimer();
        long tick = Math.Max(1, Stopwatch.Frequency / _o.Fps);  // длина тика в «тиках» Stopwatch
        long start = Stopwatch.GetTimestamp();
        long next = start + tick;
        long lastDeviceCheck = start;
        try
        {
            while (!_stopping)
            {
                timer.WaitUntil(next, _wake);
                if (_stopping) break;
                HandleRequests();
                if (_stopping) break;

                // Раз в секунду: жива ли видеокарта. Это дешёвый вызов (без ожидания GPU). Нужен для неподвижного
                // экрана в режимах Changes/RepeatOnce: кадров нет — D3D-вызовов нет — и сброс драйвера иначе
                // никто бы не заметил: телефон смотрел бы на замёрзшую картинку, пока что-нибудь не сдвинется.
                long nowCheck = Stopwatch.GetTimestamp();
                if (nowCheck - lastDeviceCheck >= Stopwatch.Frequency)
                {
                    lastDeviceCheck = nowCheck;
                    if (CheckDeviceRemoved()) break;
                }

                long now = Stopwatch.GetTimestamp();
                if (now < next) continue; // разбудили раньше тика (запрос) — кадр по расписанию ещё не положен
                next += tick;
                if (next < now) next = now + tick; // отстали (долгое пересоздание) — не «догоняем» пачкой кадров

                // Номер тика по сетке от старта. Таймер будит чуть позже срока на разную величину (дрожание),
                // и «живое» время между тиками бывает 33,2 мс при интервале 33,3 — FramePacer отбросил бы такой
                // тик как «слишком рано», и вместо 30 к/с выходило ~17. Время по сетке (номер × интервал)
                // ровно кратно интервалу, а отставание даёт больший номер — лимит частоты при этом сохраняется.
                EncodeTick((now - start) / tick);
            }
        }
        catch (Exception e)
        {
            Stop($"сбой потока кодирования: {e.Message}", PipelineStopKind.Other);
        }
        finally
        {
            ReleaseResources();
            // Дождаться, пока задача отправки допишет начатую пару «кадр + AUD» (не дольше 1 с): после
            // Completion ScreenStreamer может отдать тот же сокет новому конвейеру, и старая пара не должна
            // вклиниться в новый поток. Потом _closed — новых записей в sink не будет.
            try { _writer?.Wait(WriterWaitMs); } catch { /* ошибки отправки уже учтены в WriteLoop */ }
            _closed = true;
            Log.Write($"второй экран: остановлен ({StopReason}); {Stats}, {BytesSent / 1024} КБ");
            _wake.Dispose(); // поздние Wake() из других потоков ловят ObjectDisposedException
            _completion.TrySetResult();
        }
    }

    /// <summary>Один тик: спросить «темп», и если пора — сконвертировать и подать кадр кодировщику.</summary>
    void EncodeTick(long tickIndex)
    {
        var capture = _capture!;
        var encoder = _encoder!;
        var converter = _converter!;

        int keys = Volatile.Read(ref _keyRequests);
        bool hasNew = capture.HasNewFrame;
        // Нужен ключевой кадр (старт, пересоздание, переполнение очереди) — кодируем, даже если «темп» молчит
        // (в режиме Changes на статичном экране иначе телефон не получил бы картинку).
        Interlocked.Increment(ref _ticks);
        var pacerTime = TimeSpan.FromTicks(tickIndex * _pacerInterval.Ticks);
        if (!_pacer.ShouldEncode(pacerTime, hasNew) && keys == 0) return;

        Interlocked.Increment(ref _tries);
        long started = Stopwatch.GetTimestamp();
        bool submitted;
        try
        {
            // Время кадра — в единицах 100 нс (как TimeSpan.Ticks), растёт всегда, даже через пересоздания.
            submitted = encoder.EncodeWith(slot => FillFromCapture(capture, converter, slot),
                                           _clock.Elapsed.Ticks, forceKey: keys > 0);
        }
        catch (Exception e)
        {
            OnGpuError("ошибка захвата/конвертации", e);
            return;
        }
        finally { Interlocked.Add(ref _encodeTicks, Stopwatch.GetTimestamp() - started); }
        if (submitted) Interlocked.Increment(ref _submitted);
        // Запрос ключевого передан кодировщику (он сам помнит его, если кадр всё же пропустит) — снимаем.
        if (submitted && keys > 0) Interlocked.Add(ref _keyRequests, -keys);
    }

    /// <summary>
    /// Заполнить текстуру кодировщика: «последний кадр» захвата → NV12 прямо в slot (без промежуточных копий).
    /// Монитор уже сменил размер, а конвертер ещё старый (событие SizeChanged не обработано) — кадр не трогаем,
    /// просим пересоздание. false — кадра нет (или размер не тот): кодировщик ничего не подаёт.
    /// </summary>
    bool FillFromCapture(WgcCapture capture, Nv12Converter converter, ID3D11Texture2D slot)
    {
        bool sizeOk = true;
        bool got = capture.TryProcessLatest(latest =>
        {
            var d = latest.Description;
            // Сравниваем с ВХОДНЫМ размером конвертера (размер монитора): выход может быть меньше (OutputSize).
            if ((d.Width & ~1u) != (uint)converter.InputWidth || (d.Height & ~1u) != (uint)converter.InputHeight)
            {
                sizeOk = false;
                _sizeChanged = true;
                return;
            }
            converter.Convert(latest, slot);
        });
        return got && sizeOk;
    }

    /// <summary>Флаги от других потоков: отказ кодировщика, ошибка захвата, смена размера, Recreate.</summary>
    void HandleRequests()
    {
        if (_encoderFailure is { } reason)
        {
            _encoderFailure = null;
            if (CheckDeviceRemoved()) return;
            if (!CountFailure(reason, PipelineStopKind.Encoder)) return;
            Rebuild($"отказ кодировщика: {reason}", recreateCapture: false);
        }
        if (_stopping) return;

        if (_captureError is { } captureError)
        {
            // Захват несколько раз подряд не смог принять/скопировать кадр (WgcCapture.Error). Сначала —
            // не потеряна ли видеокарта (тогда стоп), иначе пересоздаём захват (и кодировщик вместе с ним).
            _captureError = null;
            if (CheckDeviceRemoved()) return;
            if (!CountFailure($"захват: {captureError}", PipelineStopKind.Capture)) return;
            Rebuild($"ошибка захвата: {captureError}", recreateCapture: true);
        }
        if (_stopping) return;

        if (_sizeChanged)
        {
            _sizeChanged = false;
            // Монитор сменил размер. Пересоздать кодировщик под новый размер мы бы могли, но телефон получил
            // {w,h} один раз в начале сеанса, а ScreenStreamer по старому размеру считает касания. Поэтому —
            // остановка с видом SizeChanged: ScreenStreamer закроет соединение, телефон переподключится сам
            // (~1 с) и получит новый заголовок и новую область касаний.
            var size = _capture!.Size;
            if (_forceSizeMismatch || size.Width / 2 * 2 != _converter!.InputWidth || size.Height / 2 * 2 != _converter.InputHeight)
            {
                Stop($"размер монитора изменился на {size.Width}×{size.Height}", PipelineStopKind.SizeChanged);
                return;
            }
        }
        if (_stopping) return;

        int requested;
        lock (_sync) requested = _recreateRequested;
        if (requested > _recreateDone)
        {
            Rebuild("по запросу", recreateCapture: true);
            lock (_sync)
            {
                _recreateDone = requested;
                Monitor.PulseAll(_sync);
            }
        }
    }

    /// <summary>Ошибка в захвате или конвертации: видеокарта потеряна → стоп; иначе пересоздаём всё.</summary>
    void OnGpuError(string what, Exception e)
    {
        Log.Write($"второй экран: {what}: {e.Message}");
        if (CheckDeviceRemoved()) return;
        if (!CountFailure($"{what}: {e.Message}", PipelineStopKind.Capture)) return;
        Rebuild($"{what}: {e.Message}", recreateCapture: true);
    }

    /// <summary>
    /// Отказ за окном 10 с. false — их уже MaxFailures, конвейер остановлен. kind — чей отказ (кодировщика
    /// или захвата): при остановке он становится StopKind, и ScreenStreamer по нему понимает, виноват ли
    /// кодировщик (тогда, возможно, пора на программный).
    /// </summary>
    bool CountFailure(string reason, PipelineStopKind kind)
    {
        var now = _clock.Elapsed;
        _failures.RemoveAll(t => now - t > FailureWindow);
        _failures.Add(now);
        if (_failures.Count < MaxFailures) return true;
        Stop($"{(kind == PipelineStopKind.Encoder ? "кодировщик" : "захват")} отказывает слишком часто " +
             $"({_failures.Count} раза за {FailureWindow.TotalSeconds:F0} с), последний раз: {reason}", kind);
        return false;
    }

    /// <summary>
    /// Видеокарта «потеряна» (сброс драйвера, отключение)? Тогда на этом устройстве ничего не пересоздать —
    /// останавливаемся, ScreenStreamer начнёт заново с новым устройством.
    /// </summary>
    bool CheckDeviceRemoved()
    {
        int hr;
        try { hr = InjectDeviceRemovedReason ?? _device!.DeviceRemovedReason.Code; }
        catch (Exception e) { hr = e.HResult; }
        if (hr >= 0) return false;
        Stop($"видеокарта потеряна (0x{hr:X8})", PipelineStopKind.Gpu);
        return true;
    }

    /// <summary>
    /// Пересоздать кодировщик и конвертер (и захват, если recreateCapture). Только из потока кодирования.
    /// Старый кодировщик освобождается здесь же — Encode в этот момент точно не идёт (тот же поток).
    /// </summary>
    void Rebuild(string reason, bool recreateCapture)
    {
        Log.Write($"второй экран: пересоздаю {(recreateCapture ? "захват и кодировщик" : "кодировщик")}: {reason}");

        // 1) Новое поколение: поздние выходы и отказы старого кодировщика больше не принимаются.
        int gen = Interlocked.Increment(ref _generation);
        // 2) Неотправленные кадры старого кодировщика не нужны: новый начнёт с ключевого. Очередь с этого
        //    момента сама отвергает кадры старых поколений (под своим замком — без гонки с потоком кодировщика).
        _queue.Clear(gen);
        // 3) Дождаться, пока допишется кадр, который отправляется прямо сейчас (не дольше 1 с), —
        //    чтобы следующий кусок в sink был уже от нового кодировщика. Кадр, который задача отправки
        //    успела взять из очереди до Clear, она сама выбросит: его поколение уже не текущее.
        if (_writeGate.Wait(1000)) _writeGate.Release();

        DisposeEncoder();
        try
        {
            if (recreateCapture)
            {
                _capture?.Dispose();
                _capture = null;
                StartCapture();
            }
            CreateEncoder();
        }
        catch (Exception e)
        {
            Stop($"не удалось пересоздать ({reason}): {e.Message}", PipelineStopKind.Other);
            return;
        }
        _pacer = new FramePacer(_o.Pacing, _o.Fps);
        Interlocked.Increment(ref _keyRequests);
        Log.Write($"второй экран: пересоздано, «{_encoder!.Name}» {_encoder.Width}×{_encoder.Height}");
    }

    void StartCapture()
    {
        var capture = WgcCapture.Start(_device!, _o.Monitor.Handle, _o.Fps);
        capture.Closed += OnCaptureClosed;
        capture.SizeChanged += _ => { _sizeChanged = true; Wake(); };
        capture.Error += message =>
        {
            // Ошибка старого (уже заменённого) захвата неважна.
            if (!ReferenceEquals(Volatile.Read(ref _capture), capture)) return;
            _captureError = message;
            Wake();
        };
        Volatile.Write(ref _capture, capture);
    }

    /// <summary>
    /// Новые кодировщик и конвертер под текущий размер захвата. Задан OutputSize — кодировщик на этом размере,
    /// а конвертер уменьшает кадр монитора до него (вход — размер захвата, выход — размер кодировщика).
    /// </summary>
    void CreateEncoder()
    {
        var size = _capture!.Size;
        var video = _o.OutputSize ?? size;
        var encoder = H264Encoder.Create(_device!, video.Width, video.Height, _o.Fps, _o.Mbps, _o.Encoder);
        Nv12Converter converter;
        try { converter = new Nv12Converter(_device!, size.Width, size.Height, encoder.Width, encoder.Height); }
        catch { encoder.Dispose(); throw; }

        int gen = Volatile.Read(ref _generation);
        encoder.Output += (data, key) => OnEncoderOutput(gen, data, key);
        encoder.Failed += reason =>
        {
            if (gen != Volatile.Read(ref _generation)) return; // отказ старого кодировщика — уже неважно
            _encoderFailure = reason;
            Wake();
        };

        _converter = converter;
        Volatile.Write(ref _encoder, encoder);
        lock (_sync)
        {
            _videoSize = new Size(encoder.Width, encoder.Height);
            _encoderName = encoder.Name;
            _isHardware = encoder.IsHardware;
        }
    }

    void DisposeEncoder()
    {
        var encoder = _encoder;
        Volatile.Write(ref _encoder, null);
        try { encoder?.Dispose(); } catch (Exception e) { Log.Write($"второй экран: освобождение кодировщика: {e.Message}"); }
        try { _converter?.Dispose(); } catch { }
        _converter = null;
    }

    void ReleaseResources()
    {
        Interlocked.Increment(ref _generation);
        DisposeEncoder();
        try { _capture?.Dispose(); } catch { }
        _capture = null;
        try { _device?.Dispose(); } catch { }
        _device = null;
    }

    // ======================================================================================
    // Выход кодировщика и отправка
    // ======================================================================================

    /// <summary>Выход кодировщика (из его потока событий или изнутри Encode): только в очередь, без ожидания.</summary>
    void OnEncoderOutput(int gen, byte[] data, bool key)
    {
        if (_stopping || gen != Volatile.Read(ref _generation)) return;
        if (_queue.Add(data, key, gen))
        {
            // Очередь переполнена (телефон не успевает принимать) — P-кадры выброшены, нужен ключевой.
            Interlocked.Increment(ref _keyRequests);
        }
    }

    /// <summary>
    /// Задача отправки: кадр, затем AUD — под _writeGate, чтобы пара никогда не разрывалась и порядок сохранялся.
    /// Ошибка sink (сокет закрыт) — остановка конвейера.
    /// </summary>
    async Task WriteLoop()
    {
        try
        {
            while (!_stopping)
            {
                var item = await _queue.TakeAsync(_cts.Token).ConfigureAwait(false);
                await _writeGate.WaitAsync(_cts.Token).ConfigureAwait(false);
                try
                {
                    if (_stopping || _closed) break;
                    // Кадр взят до пересоздания (Rebuild) — он от старого кодировщика, после нового IDR не нужен.
                    if (item.Generation != Volatile.Read(ref _generation)) continue;
                    await CallSink(item.Data).ConfigureAwait(false);
                    // Между кадром и AUD проверяем только _closed: остановку дописываем парой, чтобы поток не рвался
                    // посреди кадра, а вот после Completion в sink уже нельзя ничего.
                    if (_closed) break;
                    await CallSink(H264Stream.Aud).ConfigureAwait(false);
                    Interlocked.Increment(ref _framesSent);
                    Interlocked.Add(ref _bytesSent, item.Data.Length + H264Stream.Aud.Length);
                }
                finally { _writeGate.Release(); }
            }
        }
        catch (OperationCanceledException) when (_stopping) { /* остановка — нормально */ }
        catch (Exception e)
        {
            Stop($"ошибка отправки: {e.GetType().Name}: {e.Message}", PipelineStopKind.Sink);
        }
    }

    /// <summary>Вызов sink с пометкой «этот поток внутри sink» (для Dispose из самого sink).</summary>
    ValueTask CallSink(byte[] data)
    {
        t_inSink = true;
        try { return _sink(data); }
        finally { t_inSink = false; }
    }

    // ======================================================================================
    // Остановка
    // ======================================================================================

    /// <summary>Остановить (один раз запоминаем первую причину и её вид). Освобождение делает поток кодирования.</summary>
    void Stop(string reason, PipelineStopKind kind)
    {
        lock (_sync)
        {
            if (_stopping) return;
            _stopReason = reason;
            _stopKind = kind;
            _stopping = true;
            Monitor.PulseAll(_sync); // разбудить ждущий Recreate
        }
        Log.Write($"второй экран: остановка — {reason}");
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        Wake();
        // Поток ещё не запущен (ошибка в Start) — завершать некому, кроме нас.
        if (_thread == null) _completion.TrySetResult();
    }

    void Wake()
    {
        try { _wake.Set(); } catch (ObjectDisposedException) { }
    }

    /// <summary>Остановить и дождаться освобождения (до 5 с). Повторный вызов безопасен.</summary>
    public void Dispose()
    {
        Stop("остановлен (Dispose)", PipelineStopKind.Disposed);
        var t = _thread;
        // Из потока кодирования или из самого sink ждать нельзя (взаимное ожидание) — только остановка.
        if (t != null && t != Thread.CurrentThread && !t_inSink && !t.Join(5000))
            Log.Write("второй экран: поток кодирования не завершился за 5 с");
    }

    // ======================================================================================
    // Точный таймер тиков
    // ======================================================================================

    /// <summary>
    /// Ожидание до момента времени с точностью ~1 мс. Обычный Thread.Sleep в Windows «округляет» до 15,6 мс —
    /// для 60 к/с (16,7 мс на кадр) это рваный темп. Таймер с флагом HIGH_RESOLUTION (Windows 10 1803+)
    /// точный и при этом не меняет частоту системного таймера для всех программ (как timeBeginPeriod).
    /// Нет такого — откатываемся на обычное ожидание.
    /// </summary>
    sealed class PreciseTimer : IDisposable
    {
        const uint CreateWaitableTimerHighResolution = 0x2;
        const uint TimerAllAccess = 0x1F0003;

        readonly WaitHandle? _handle;
        WaitHandle[]? _pair; // { таймер, wake } — один массив на всё время, без выделения памяти каждый тик

        public PreciseTimer()
        {
            var h = CreateWaitableTimerExW(IntPtr.Zero, null, CreateWaitableTimerHighResolution, TimerAllAccess);
            if (h.IsInvalid) { h.Dispose(); return; }
            _handle = new TimerWaitHandle(h);
        }

        /// <summary>Ждать до timestamp (Stopwatch.GetTimestamp) или пока не сработает wake.</summary>
        public void WaitUntil(long timestamp, WaitHandle wake)
        {
            long left = timestamp - Stopwatch.GetTimestamp();
            if (left <= 0) return;
            long due100ns = left * 10_000_000 / Stopwatch.Frequency;
            if (_handle != null)
            {
                long relative = -Math.Max(1, due100ns); // отрицательное = «через столько», в единицах 100 нс
                if (SetWaitableTimer(_handle.SafeWaitHandle, ref relative, 0, IntPtr.Zero, IntPtr.Zero, false))
                {
                    if (_pair == null || _pair[1] != wake) _pair = new[] { _handle, wake };
                    WaitHandle.WaitAny(_pair);
                    return;
                }
            }
            wake.WaitOne((int)Math.Max(1, (due100ns + 9_999) / 10_000));
        }

        public void Dispose() => _handle?.Dispose();

        sealed class TimerWaitHandle : WaitHandle
        {
            public TimerWaitHandle(SafeWaitHandle h) { SafeWaitHandle = h; }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeWaitHandle CreateWaitableTimerExW(IntPtr attributes, string? name, uint flags, uint access);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long dueTime, int period, IntPtr completion, IntPtr arg, bool resume);
    }
}
