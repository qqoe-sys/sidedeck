using System.Drawing;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SideDeck.Pc;

/// <summary>
/// Второй экран. Телефон открывает TCP на порт (основной + 2). ПК сразу шлёт строку {"nonce":…}, телефон отвечает
/// строкой JSON {id, proof, mode, vw, vh}: proof — HMAC токена от nonce (DeviceAuth), сам токен по сети не ходит.
/// Старый телефон вместо id/proof присылает token — тоже принимаем.
/// После заголовка телефон может прислать байт 'K' — «потерял кадр, нужен ключевой» (пересоздаём кодировщик).
/// ПК находит виртуальный монитор и отвечает строкой JSON {ok,msg,w,h}, дальше — сырой поток H.264.
/// Видео делает свой конвейер (ScreenPipeline): захват монитора через Windows Graphics Capture →
/// H.264 Media Foundation на видеокарте (AMD/NVIDIA/Intel), а нет аппаратного кодировщика — процессором.
/// Аппаратный кодировщик дважды подряд «уронил» конвейер — до конца работы SideDeck берём программный.
/// Монитор сменил размер — закрываем соединение: телефон переподключится сам и получит новые {w,h}.
/// Отключился телефон — захват гасим.
///
/// Режимы (поле mode в приветствии): «extend» — «Расширить» (виртуальный монитор, как раньше) и
/// «mirror» — «Дублировать»: телефон показывает основной монитор, виртуальный не подключаем.
/// Размер vw×vh позволяет вписать видеопоток, а в «Расширить» подобрать режим виртуального монитора.
/// Старый телефон присылает только {token} — это «extend» без автоподбора. При смене режима телефон переподключается.
/// </summary>
public sealed class ScreenStreamer(AppConfig cfg) : IDisposable
{
    public int Port => cfg.Port + 2;
    readonly CancellationTokenSource _cts = new();
    readonly object _displayGate = new();
    TcpListener? _listener;
    CancellationTokenSource? _session;   // текущий зритель (один за раз)

    /// <summary>Где на рабочем столе ПК монитор, который сейчас транслируется (для касаний).</summary>
    public Rectangle? Area { get; private set; }
    public event Action? Stopped;

    long _viewerGeneration; // меняется при каждом новом сеансе «Расширить», под _displayGate
    int _viewers; // сколько телефонов сейчас смотрят второй экран
    int _sessionGen; // номер последнего (текущего) сеанса; растёт с каждым новым подключением

    /// <summary>Для тестов: сколько зрителей сейчас считается.</summary>
    internal int Viewers => Volatile.Read(ref _viewers);
    /// <summary>Для тестов: текущий конвейер своего пути (null — не запущен).</summary>
    internal ScreenPipeline? CurrentPipeline => Volatile.Read(ref _pipeline);
    ScreenPipeline? _pipeline;

    /// <summary>
    /// Решение «аппаратному кодировщику больше не доверяем». static — на весь процесс (все сеансы, все
    /// переподключения телефона): если видеокарта кодирует с отказами, нет смысла снова и снова пробовать
    /// её при каждом подключении. Перезапуск SideDeck даёт аппаратному новый шанс (вдруг обновили драйвер).
    /// </summary>
    static readonly HardwareEncoderFallback Fallback = new();

    /// <summary>
    /// Нужно ли после такой остановки конвейера закончить сеанс (закрыть соединение), а не перезапускать
    /// конвейер внутри него. Да — при смене размера монитора: телефон получил {w,h} один раз, а касания
    /// считаются по старой области; переподключившись (~1 с), он получит свежий заголовок.
    /// </summary>
    internal static bool MustEndSession(PipelineStopKind? kind) => kind == PipelineStopKind.SizeChanged;

    /// <summary>Размер видео нового конвейера не тот, что телефон получил в заголовке.</summary>
    internal static bool SizeDiffers(Size header, Size video) => header != video;

    public void Start()
    {
        _listener = new TcpListener(cfg.AllowWifi ? IPAddress.Any : IPAddress.Loopback, Port);
        _listener.Start();
        // Пока никто не смотрит — виртуальный монитор отключён, у Windows только основной экран.
        if (cfg.ScreenAutoToggle) _ = Task.Run(() => CleanupVirtualIfIdle(0));
        _ = Task.Run(AcceptLoop);
        Log.Write($"Второй экран: порт {Port}");
    }

    async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener!.AcceptTcpClientAsync(_cts.Token); }
            catch { return; }
            // Старого зрителя выгоняет только новый, прошедший проверку (см. Serve, после проверки): иначе любой,
            // кто постучался на порт без токена, обрывал бы второй экран.
            var session = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            _ = Task.Run(() => Serve(client, session));
        }
    }

    static string NoMonitorMsg => Lang.T("На компьютере нет виртуального монитора. Установите Virtual Display Driver — подробнее в инструкции к SideDeck.",
        "There is no virtual monitor on the PC. Install Virtual Display Driver — see the SideDeck instructions.");
    static string NoPrimaryMsg => Lang.T("Не найден основной монитор компьютера.", "The PC's primary monitor was not found.");

    /// <summary>
    /// Режим и размер экрана телефона из приветствия {token, mode, vw, vh}. Нет mode или он незнакомый — Extend
    /// (старые телефоны). vw/vh — физические пиксели экрана телефона; нет или меньше 160 — null (без масштаба).
    /// </summary>
    internal static (ScreenMode mode, Size? phone) ParseHello(JsonObject req)
    {
        var mode = req["mode"] is JsonValue mv && mv.TryGetValue<string>(out var ms) &&
                   string.Equals(ms, "mirror", StringComparison.OrdinalIgnoreCase)
            ? ScreenMode.Mirror : ScreenMode.Extend;
        static int Int(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : 0;
        int vw = Int(req["vw"]), vh = Int(req["vh"]);
        return (mode, vw >= 160 && vh >= 160 ? new Size(vw, vh) : null);
    }

    internal static Size? AutoResolutionTarget(AppConfig cfg, Size? phone) =>
        cfg.ScreenAutoResolution && cfg.ScreenMonitor is null && phone is { Width: >= 160, Height: >= 160 } size
            ? new Size(Math.Max(size.Width, size.Height), Math.Min(size.Width, size.Height))
            : null;

    /// <summary>
    /// Вписать src в phone с сохранением пропорций: обе стороны чётные (так требует NV12/H.264) и не больше
    /// исходника (увеличивать незачем — телефон растянет сам). phone == null — src (только округлить до чётного).
    /// Пример: монитор 2560×1440 в телефон 2340×1080 → 1920×1080.
    /// Считаем в целых числах: при делении с плавающей точкой 1440·(1080/1440) могло бы дать 1079,999 → 1078.
    /// </summary>
    public static Size FitInside(Size src, Size? phone)
    {
        static Size Even(int w, int h) => new(Math.Max(2, w & ~1), Math.Max(2, h & ~1));
        if (phone is not { Width: > 0, Height: > 0 } p) return Even(src.Width, src.Height);
        long sw = src.Width, sh = src.Height, pw = p.Width, ph = p.Height;
        int w, h;
        // Сравниваем пропорции без деления: sw/sh > pw/ph ⇔ sw·ph > sh·pw — тогда упираемся в ширину телефона.
        if (sw * ph > sh * pw) { w = (int)pw; h = (int)(sh * pw / sw); }
        else { h = (int)ph; w = (int)(sw * ph / sh); }
        // Исходник и так меньше телефона — не растягиваем.
        if (w > sw || h > sh) return Even(src.Width, src.Height);
        return Even(w, h);
    }

    /// <summary>
    /// Один сеанс «второго экрана» с одним телефоном. Здесь — общее для сеанса:
    /// проверка токена, счётчик зрителей, подключение виртуального монитора, а в конце — сброс Area,
    /// событие Stopped и отложенное отключение монитора. Само видео делает ServeOwn.
    /// </summary>
    async Task Serve(TcpClient client, CancellationTokenSource session)
    {
        var counted = false;
        var gen = 0; // 0 — сеанс не прошёл проверку и ни на что общее не влияет
        var ct = session.Token;
        using (session)
        using (client)
        {
            try
            {
                client.NoDelay = true; // без задержки Нейгла — кадры уходят сразу
                var net = client.GetStream();
                var nonce = DeviceAuth.NewNonce();
                await net.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { nonce }, ConfigStore.Wire) + "\n"), ct);
                var hello = await ReadLine(net, ct);
                var req = hello is null ? null : JsonNode.Parse(hello) as JsonObject;
                if (req is null || !IsAuthorized(req, cfg.DeviceTokens(), nonce)) return;

                // Проверка пройдена — этот телефон становится текущим зрителем, прошлый сеанс закрываем.
                // Прошлый сеанс мог как раз завершаться и освободить свой CTS — тогда отменять уже нечего.
                try { Interlocked.Exchange(ref _session, session)?.Cancel(); } catch (ObjectDisposedException) { }
                gen = Interlocked.Increment(ref _sessionGen); // номер этого сеанса: «я ещё текущий?»
                var (mode, phone) = ParseHello(req);
                var videoTarget = mode == ScreenMode.Mirror ? phone : AutoResolutionTarget(cfg, phone);

                // «Дублировать» виртуальный монитор не использует: не подключаем его и не считаем такого
                // зрителя. Если монитор остался от прошлого сеанса «Расширить», его отключит штатная
                // отложенная отвязка того сеанса (зрителей «Расширить» стало 0).
                if (mode == ScreenMode.Extend)
                {
                    lock (_displayGate)
                    {
                        ct.ThrowIfCancellationRequested();
                        Interlocked.Increment(ref _viewers);
                        _viewerGeneration++;
                        counted = true;
                    }
                    await PrepareVirtualDisplay(videoTarget, ct);
                }
                Log.Write($"Второй экран: режим {(mode == ScreenMode.Mirror ? "«Дублировать»" : "«Расширить»")}" +
                          (phone is { } ps ? $", экран телефона {ps.Width}x{ps.Height}" : ""));

                await ServeOwn(net, mode, videoTarget, ct);
            }
            // Телефон ушёл (сокет закрыт/сломан) или сеанс отменён — это нормальный конец, не ошибка.
            catch (Exception e) when (IsPhoneGone(e)) { }
            catch (Exception e) { Log.Write("Второй экран: ошибка сеанса: " + e.Message); }
            finally
            {
                // Телефон мог переподключиться: тогда уже идёт НОВЫЙ сеанс, а этот (старый) завершается позже
                // (Dispose конвейера ждёт до 5 с). Area и Stopped трогаем, только если мы всё ещё текущий сеанс,
                // иначе обнулили бы область нового сеанса и касания перестали бы работать.
                Interlocked.CompareExchange(ref _session, null, session); // наш CTS сейчас освободится
                if (gen != 0 && Volatile.Read(ref _sessionGen) == gen)
                {
                    Area = null;
                    Stopped?.Invoke();
                }
                if (gen != 0) Log.Write("Второй экран: остановлен");
                if (counted)
                {
                    lock (_displayGate)
                    {
                        if (Interlocked.Decrement(ref _viewers) == 0)
                            _ = CleanupVirtualLater(_viewerGeneration);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Пускать ли телефон (чистая функция для теста): ответ на вызов {id, proof} подходит к одному из токенов,
    /// или старый телефон прислал сам token из списка.
    /// </summary>
    internal static bool IsAuthorized(JsonObject req, IReadOnlyCollection<string> tokens, string nonce) =>
        DeviceAuth.Verify(tokens, (string?)req["id"], (string?)req["proof"], nonce) is not null ||
        ((string?)req["token"] is { } legacy && tokens.Contains(legacy));

    /// <summary>Исключения «телефон ушёл / сеанс отменён» — нормальный конец сеанса, а не ошибка.</summary>
    static bool IsPhoneGone(Exception e) =>
        e is IOException or OperationCanceledException or SocketException or ObjectDisposedException;

    async Task PrepareVirtualDisplay(Size? target, CancellationToken ct, bool onlyOnReattach = false)
    {
        var attached = await AttachVirtualIfNeeded(ct, target);
        if (onlyOnReattach && !attached) return;
        Size? changed;
        lock (_displayGate)
        {
            ct.ThrowIfCancellationRequested();
            changed = target is { } size ? VirtualDisplay.MatchPhone(size) : VirtualDisplay.RestoreTemporaryMode();
        }
        if (changed is not { } expected) return;

        // WGC и координаты касаний должны использовать одну геометрию.
        for (var attempt = 0; attempt < 15; attempt++)
        {
            await Task.Delay(100, ct);
            if (VirtualDisplay.Find() is { Attached: true } info &&
                MonitorPicker.Enumerate().Any(monitor => monitor.DeviceName == info.DeviceName && monitor.Bounds.Size == expected))
                return;
        }
        Log.Write($"Второй экран: Windows не подтвердила {expected.Width}x{expected.Height}, пробуем текущий режим");
    }

    async Task<bool> AttachVirtualIfNeeded(CancellationToken ct, Size? target)
    {
        bool attached;
        lock (_displayGate)
        {
            ct.ThrowIfCancellationRequested();
            attached = cfg.ScreenAutoToggle && VirtualDisplay.Find() is { Attached: false } &&
                VirtualDisplay.Attach(cfg, target);
        }
        if (attached) await Task.Delay(2000, ct); // дать Windows подключить монитор, а захвату — увидеть его
        return attached;
    }

    /// <summary>
    /// Следит, жив ли телефон. После приветствия он шлёт только байт 'K' — «декодер потерял кусок, нужен ключевой
    /// кадр». ReadAsync вернул 0 байт — телефон закрыл соединение (или чтение упало) — задача завершается.
    /// </summary>
    static Task WatchClose(NetworkStream net, Action onKeyRequest, CancellationToken ct) => Task.Run(async () =>
    {
        var b = new byte[16];
        int n;
        while (!ct.IsCancellationRequested && (n = await net.ReadAsync(b, ct)) > 0)
            if (b.AsSpan(0, n).Contains((byte)'K')) onKeyRequest();
    }, ct);

    /// <summary>
    /// Пауза перед перезапуском захвата: 0,5 с, 1 с, … до 3 с. Если прошлый захват проработал дольше 10 с,
    /// счёт попыток начинается заново (значит, это был разовый сбой, а не «падает сразу»).
    /// </summary>
    static int NextRestartDelay(ref int restarts, DateTime started)
    {
        if (DateTime.UtcNow - started > TimeSpan.FromSeconds(10)) restarts = 0;
        restarts++;
        var wait = Math.Min(500 * restarts, 3000);
        Log.Write($"Второй экран: захват прервался, перезапуск через {wait} мс (попытка {restarts})");
        return wait;
    }

    // ======================================================================================
    // Захват (WGC) + кодировщик (Media Foundation)
    // ======================================================================================

    /// <summary>
    /// Можно ли ещё писать в сокет от этого конвейера. Когда конвейер завершился, флаг снимаем ДО запуска
    /// следующего: если старый ещё дописывает кадр (он ждёт до 1 с), его поздние байты не попадут
    /// в середину потока нового конвейера.
    /// </summary>
    sealed class SinkSlot { public volatile bool Valid = true; }

    /// <summary>
    /// Какой монитор захватывать. «Дублировать» — основной. «Расширить» — номер из настроек → виртуальный
    /// по имени.
    /// </summary>
    MonitorInfo? PickMonitor(ScreenMode mode) =>
        mode == ScreenMode.Mirror
            ? MonitorPicker.Pick(MonitorPicker.Enumerate(), null, null, mode) // виртуальный не ищем — он не нужен
            : MonitorPicker.Pick(MonitorPicker.Enumerate(), VirtualDisplay.Find()?.DeviceName, cfg.ScreenMonitor, mode);

    int Fps => Math.Clamp(cfg.ScreenFps, 15, 120);

    PipelineOptions OptionsFor(MonitorInfo m, Size? outputSize) => new(
        m,
        Fps,
        Math.Clamp(cfg.ScreenBitrateMbps, 2, 100),
        // Аппаратный уже дважды подряд отказывал во время работы — сразу программный (см. HardwareEncoderFallback).
        Fallback.UseSoftware ? EncoderKind.Software : cfg.EffectiveEncoder(),
        cfg.EffectivePacing(),
        cfg.ScreenLowGpuPriority,
        outputSize);

    async Task ServeOwn(NetworkStream net, ScreenMode mode, Size? videoTarget, CancellationToken ct)
    {
        var monitor = PickMonitor(mode);
        if (monitor is null) { await Reply(net, false, mode == ScreenMode.Mirror ? NoPrimaryMsg : NoMonitorMsg, ct); return; }
        // Касания приходят долями 0..1 от картинки — переводим их в этот прямоугольник (в «Дублировать» —
        // основной монитор целиком: картинка уменьшена, но пропорции те же).
        Area = monitor.Bounds;

        // Один «замок» на запись в сокет на весь сеанс. Через него пишут и ответ-заголовок, и кадры всех
        // конвейеров по очереди — байты двух записей никогда не перемешаются.
        using var gate = new SemaphoreSlim(1, 1);
        var phoneGone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lastWasAud = true; // последнее записанное — AUD (граница кадра); меняется только под gate
        var headerSize = Size.Empty; // размер видео, который телефон получил в заголовке {w,h}

        // sink для конкретного конвейера: пишет в сокет, только пока его «слот» действителен.
        Func<ReadOnlyMemory<byte>, ValueTask> SinkFor(SinkSlot slot) => async data =>
        {
            await gate.WaitAsync(ct);
            try
            {
                if (!slot.Valid) return; // конвейер уже заменён — молча выбрасываем
                await net.WriteAsync(data, ct);
                lastWasAud = data.Span.SequenceEqual(H264Stream.Aud);
            }
            catch (Exception e) when (IsPhoneGone(e))
            {
                // Телефон ушёл: отмечаем это для сеанса, а исключение пусть остановит конвейер.
                phoneGone.TrySetResult();
                throw;
            }
            finally { gate.Release(); }
        };

        // Запустить конвейер под замком: никто не пишет в сокет, пока мы его создаём (и, для первого, — пока
        // пишем ответ). Если прошлый конвейер оборвался посреди кадра (кадр без AUD), ставим AUD сами —
        // телефон делит поток на кадры по AUD, и SPS нового не «прилипнет» к хвосту старого кадра.
        async Task<(ScreenPipeline p, SinkSlot slot)> StartLocked(MonitorInfo m, bool first)
        {
            var slot = new SinkSlot();
            await gate.WaitAsync(ct);
            try
            {
                if (!lastWasAud) { await net.WriteAsync(H264Stream.Aud, ct); lastWasAud = true; }
                Size? outputSize = videoTarget is { } target ? FitInside(m.Bounds.Size, target) : null;
                var p = ScreenPipeline.Start(OptionsFor(m, outputSize), SinkFor(slot));
                try
                {
                    var size = p.VideoSize;
                    // Размер в ответе — от ПЕРВОГО конвейера. Если после перезапуска размер другой, сеанс
                    // закроем (см. главный цикл): у телефона устарели и {w,h}, и область касаний.
                    if (first)
                    {
                        await Reply(net, true, null, ct, size.Width, size.Height);
                        headerSize = size;
                    }
                    Log.Write($"Второй экран: монитор {m.DeviceName}, {size.Width}x{size.Height} @ {Fps}, " +
                              $"кодировщик {p.EncoderName} ({(p.IsHardware ? "аппаратный" : "программный")}), темп {cfg.EffectivePacing()}");
                }
                catch { slot.Valid = false; p.Dispose(); throw; }
                Volatile.Write(ref _pipeline, p); // для тестов (CurrentPipeline)
                return (p, slot);
            }
            finally { gate.Release(); }
        }

        ScreenPipeline? pipe = null;
        SinkSlot? current = null;
        try
        {
            try { (pipe, current) = await StartLocked(monitor, first: true); }
            catch (Exception e) when (!IsPhoneGone(e))
            {
                // Видеокарта/захват не завелись — сообщаем телефону понятным текстом, подробности — в лог.
                Log.Write("Второй экран: не удалось запустить захват: " + e.Message);
                await Reply(net, false, Lang.T("Не удалось запустить захват экрана. Подробности — в журнале SideDeck (sidedeck.log).",
                    "Could not start screen capture. Details are in the SideDeck log (sidedeck.log)."), ct);
                return;
            }

            // Просьба телефона о ключевом кадре: пересоздаём кодировщик (новый поток начнётся с SPS/PPS + IDR).
            // Не чаще раза в секунду — на случай телефона, который просит без остановки.
            long lastKeyRequest = 0;
            void OnKeyRequest()
            {
                var now = Environment.TickCount64;
                if (now - Interlocked.Read(ref lastKeyRequest) < 1000) return;
                Interlocked.Exchange(ref lastKeyRequest, now);
                if (Volatile.Read(ref pipe) is not { } current) return;
                Log.Write("Второй экран: телефон просит ключевой кадр");
                _ = Task.Run(() => { try { current.Recreate(); } catch (Exception e) { Log.Write("Ключевой кадр: " + e.Message); } });
            }
            var watchClose = WatchClose(net, OnKeyRequest, ct);
            // Пока конвейера нет, в сокет никто не пишет — и уход телефона не даст ошибки записи.
            // Поэтому любое ожидание в цикле прерывается уходом телефона (watchClose / phoneGone).
            bool PhoneGone() => watchClose.IsCompleted || phoneGone.Task.IsCompleted;
            Task Pause(int ms) => Task.WhenAny(Task.Delay(ms, ct), watchClose, phoneGone.Task);

            var restarts = 0;
            var started = DateTime.UtcNow;
            // Главный цикл сеанса: если конвейер остановился сам (захват отобрали, монитор
            // пропал, кодировщик отказал), а телефон на месте — ждём и запускаем заново.
            while (!ct.IsCancellationRequested && !PhoneGone())
            {
                if (pipe is null)
                {
                    if (mode == ScreenMode.Extend)
                        await PrepareVirtualDisplay(videoTarget, ct, onlyOnReattach: true);
                    // После смены режима мониторы могли поменяться — выбираем заново.
                    var m = PickMonitor(mode);
                    if (m is null) { await Pause(2000); continue; }
                    Area = m.Bounds;
                    try { (pipe, current) = await StartLocked(m, first: false); started = DateTime.UtcNow; }
                    catch (Exception e) when (!IsPhoneGone(e))
                    {
                        Log.Write("Второй экран: перезапуск захвата не удался: " + e.Message);
                        // Неудачный старт проработал 0 с — передаём «сейчас», чтобы пауза росла (0,5 → 1 → … 3 с),
                        // а не сбрасывалась на 0,5 с из-за того, что прошлый конвейер когда-то работал долго.
                        await Pause(NextRestartDelay(ref restarts, DateTime.UtcNow));
                        continue;
                    }
                    // Монитор после перезапуска другого размера (сменили разрешение, пока захвата не было) —
                    // заголовок у телефона устарел. Закрываем сеанс; finally ниже освободит новый конвейер.
                    if (SizeDiffers(headerSize, pipe.VideoSize))
                    {
                        Log.Write($"Второй экран: размер видео изменился ({headerSize.Width}x{headerSize.Height} → " +
                                  $"{pipe.VideoSize.Width}x{pipe.VideoSize.Height}) — закрываю соединение, телефон переподключится");
                        break;
                    }
                }

                var done = await Task.WhenAny(pipe.Completion, watchClose, phoneGone.Task);
                if (done != pipe.Completion) break; // телефон закрыл соединение или запись в сокет упала

                // Конвейер завершился. Сначала «гасим» его sink (до запуска следующего!), потом освобождаем.
                current!.Valid = false;
                var stopKind = pipe.StopKind;
                Log.Write($"Второй экран: конвейер остановился ({stopKind}): {pipe.StopReason}");
                // Виноват аппаратный кодировщик (уже второй раз подряд)? Тогда дальше — программный.
                if (Fallback.RecordStop(stopKind, pipe.IsHardware, pipe.FramesSent))
                    Log.Write($"Второй экран: аппаратный кодировщик «{pipe.EncoderName}» {HardwareEncoderFallback.StopsToFallback} раза подряд " +
                              "остановил конвейер — до перезапуска SideDeck кодирую процессором (программный H.264)");
                Interlocked.CompareExchange(ref _pipeline, null, pipe);
                pipe.Dispose();
                pipe = null;
                if (PhoneGone()) break; // остановился из-за ухода телефона
                if (MustEndSession(stopKind))
                {
                    // Сменился размер монитора: закрываем соединение (выход из ServeOwn → Serve закроет сокет),
                    // телефон сам переподключится ~через 1 с и получит новые {w,h} и область касаний.
                    Log.Write("Второй экран: размер видео изменился — закрываю соединение, телефон переподключится");
                    break;
                }
                await Pause(NextRestartDelay(ref restarts, started));
            }
        }
        finally
        {
            if (current != null) current.Valid = false;
            if (pipe != null)
            {
                Interlocked.CompareExchange(ref _pipeline, null, pipe); // только свой, не конвейер нового сеанса
                pipe.Dispose();
            }
        }
    }

    /// <summary>
    /// Вернуть режим и при необходимости отключить монитор через 3 с, если никто не переподключился.
    /// </summary>
    async Task CleanupVirtualLater(long generation)
    {
        try { await Task.Delay(3000, _cts.Token); } catch (OperationCanceledException) { return; }
        CleanupVirtualIfIdle(generation);
    }

    void CleanupVirtualIfIdle(long generation)
    {
        lock (_displayGate)
        {
            if (_cts.IsCancellationRequested || _viewerGeneration != generation || Volatile.Read(ref _viewers) != 0) return;
            CleanupVirtualDisplay();
        }
    }

    void CleanupVirtualDisplay()
    {
        VirtualDisplay.RestoreTemporaryMode();
        if (cfg.ScreenAutoToggle) VirtualDisplay.Detach(cfg);
    }

    static async Task Reply(NetworkStream s, bool ok, string? msg, CancellationToken ct, int w = 0, int h = 0)
    {
        var line = JsonSerializer.Serialize(new { ok, msg, w, h }, ConfigStore.Wire) + "\n";
        await s.WriteAsync(Encoding.UTF8.GetBytes(line), ct);
    }

    static async Task<string?> ReadLine(NetworkStream s, CancellationToken ct)
    {
        var bytes = new List<byte>();
        var one = new byte[1];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(5000);
        while (bytes.Count < 4096 && await s.ReadAsync(one, timeout.Token) == 1)
        {
            if (one[0] == '\n') return Encoding.UTF8.GetString(bytes.ToArray());
            bytes.Add(one[0]);
        }
        return null;
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener?.Stop();
        // Сначала — конвейер (Dispose ждёт его поток до 5 с): кодировщик Media Foundation должен закрыться
        // штатно, ПОКА монитор ещё есть. Если сначала отключить монитор, захват оборвётся на полуслове, а
        // процесс может завершиться раньше, чем MFT освободит видеокарту.
        try { Volatile.Read(ref _pipeline)?.Dispose(); }
        catch (Exception e) { Log.Write("Второй экран: остановка конвейера при выходе: " + e.Message); }
        // SideDeck закрывается — второй экран больше никто не показывает, отключаем монитор.
        lock (_displayGate) CleanupVirtualDisplay();
    }
}
