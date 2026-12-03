using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace SideDeck.Pc;

/// <summary>Источник звука для эквалайзера: присылает пачки отсчётов левого и правого каналов.</summary>
interface ILoopbackSource : IDisposable
{
    /// <summary>Новая пачка: левый и правый канал (-1..1) и частота дискретизации. Моно-источник шлёт один массив дважды.</summary>
    event Action<float[], float[], int> Samples;
    /// <summary>Захват остановился сам (устройство пропало и т.п.); аргумент — ошибка, если была.</summary>
    event Action<Exception?> Stopped;
    void Start();
}

/// <summary>
/// WASAPI loopback устройства вывода по умолчанию (NAudio) — звук ВСЕЙ Windows. С 0.8.0 эквалайзер его не использует
/// (слушает только плеер — ProcessLoopbackSource); остался для теста сосуществования Core Audio и общего ToStereo.
/// </summary>
sealed class WasapiLoopbackSource : ILoopbackSource
{
    readonly WasapiLoopbackCapture _cap = new();
    bool _disposed;
    public event Action<float[], float[], int>? Samples;
    public event Action<Exception?>? Stopped;

    public void Start()
    {
        _cap.DataAvailable += (_, e) =>
        {
            var wf = _cap.WaveFormat;
            if (ToStereo(e.Buffer, e.BytesRecorded, wf) is { } st) Samples?.Invoke(st.L, st.R, wf.SampleRate);
        };
        _cap.RecordingStopped += (_, e) => { if (!_disposed) Stopped?.Invoke(e.Exception); };
        _cap.StartRecording();
    }

    /// <summary>
    /// Пачка байтов WASAPI → левый и правый канал, -1..1 (null — формат не понят или пачка пустая).
    /// Один канал → L и R — один и тот же массив; два и больше → берём каналы 0 и 1. Общая с ProcessLoopbackSource.
    /// </summary>
    internal static (float[] L, float[] R)? ToStereo(byte[] buffer, int length, WaveFormat wf)
    {
        int ch = Math.Max(1, wf.Channels), bytes = wf.BitsPerSample / 8;
        if (bytes is not (2 or 3 or 4)) return null;
        int frames = length / (bytes * ch);
        if (frames == 0) return null;
        bool isFloat = wf.BitsPerSample == 32 && IsFloat(wf);
        var l = new float[frames];
        var r = ch >= 2 ? new float[frames] : l;
        for (int f = 0; f < frames; f++)
        {
            l[f] = Read(buffer, (f * ch) * bytes, bytes, isFloat);
            if (ch >= 2) r[f] = Read(buffer, (f * ch + 1) * bytes, bytes, isFloat);
        }
        return (l, r);
    }

    static float Read(byte[] buffer, int o, int bytes, bool isFloat) => bytes switch
    {
        4 when isFloat => BitConverter.ToSingle(buffer, o),
        4 => BitConverter.ToInt32(buffer, o) / 2147483648f,
        3 => ((buffer[o] << 8 | buffer[o + 1] << 16 | buffer[o + 2] << 24) >> 8) / 8388608f,
        _ => BitConverter.ToInt16(buffer, o) / 32768f,
    };

    static bool IsFloat(WaveFormat wf) =>
        wf.Encoding == WaveFormatEncoding.IeeeFloat ||
        (wf is WaveFormatExtensible ext && ext.SubFormat == new Guid("00000003-0000-0010-8000-00aa00389b71") /* IEEE float */);

    public void Dispose()
    {
        _disposed = true; // свою остановку за сбой не считаем
        try { _cap.StopRecording(); } catch { }
        _cap.Dispose();
    }
}

/// <summary>
/// Следит за сменой устройства вывода по умолчанию и зовёт onChange (вызывается из потока Windows).
///
/// ПРАВИЛО для всего Core Audio в SideDeck (эквалайзер, громкость, будущий захват по процессу):
/// 1) COM-объекты Core Audio создаём ТОЛЬКО через типы NAudio (MMDeviceEnumerator, WasapiLoopbackCapture,
///    MMDevice.AudioEndpointVolume и т.п.). Своих [ComImport]-классов с CLSID, который уже есть в NAudio, не заводим.
///    Почему: Windows отдаёт на CLSID MMDeviceEnumerator один и тот же объект, а .NET держит для него одну обёртку
///    (RCW) того класса, которым его создали первым. Второй класс с тем же CLSID получает «чужую» обёртку и падает
///    InvalidCastException («Specified cast is not valid» в выпускной сборке). Так в 0.7.0 AudioVolume (свой класс)
///    и NAudio ломали друг друга: эквалайзер не стартовал, пока сборщик мусора не уберёт обёртку громкости.
///    Тест: CoreAudioComTests.NoDuplicateComClassesWithNAudio.
/// 2) Поток и COM-квартира значения НЕ имеют (проверено: STA, MTA, пул потоков, поток WebSocket — всё работает):
///    MMDeviceEnumerator зарегистрирован ThreadingModel=Both, объекты Core Audio свободнопоточные. Отдельный поток
///    для захвата не нужен. Создание, Start и Dispose источника и слежения делаем под замком AudioSpectrum._gate
///    (из потока WebSocket в SetListening или из таймера в Tick) — так они не пересекаются между собой.
///    Обратные вызовы (DataAvailable из потока захвата NAudio, OnDefaultDeviceChanged из потока Windows)
///    трогают только кольцо отсчётов под _data и флаг перезапуска — сами COM-объекты в них не создаём и не освобождаем.
/// </summary>
sealed class DefaultDeviceWatcher : IMMNotificationClient, IDisposable
{
    readonly MMDeviceEnumerator _enum = new();
    readonly Action _onChange;

    public DefaultDeviceWatcher(Action onChange)
    {
        _onChange = onChange;
        _enum.RegisterEndpointNotificationCallback(this);
    }

    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (flow == DataFlow.Render && role is Role.Console or Role.Multimedia) _onChange();
    }
    public void OnDeviceStateChanged(string deviceId, DeviceState newState) { }
    public void OnDeviceAdded(string pwstrDeviceId) { }
    public void OnDeviceRemoved(string deviceId) { }
    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }

    public void Dispose()
    {
        try { _enum.UnregisterEndpointNotificationCallback(this); } catch { }
        _enum.Dispose();
    }
}

/// <summary>Стерео-часть кадра анализатора: 40 полос на канал, пики за кадр (0..255), перегруз, баланс и ширина.</summary>
public sealed record StereoInfo(byte[] L, byte[] R, byte PeakL, byte PeakR, bool ClipL, bool ClipR, float Balance, float Width);
/// <summary>Громкость (кратковременная, LUFS); null — измерять нечего (тишина).</summary>
public sealed record LoudInfo(double? Lufs);
/// <summary>
/// Один тик эквалайзера. B == null — в этот тик «spec» не шлём (тишина, нули уже отданы), в кадре только Loud/Tempo.
/// Stereo/Loud/Tempo — только при включённом анализаторе (Loud и Tempo — реже, не каждый тик).
/// </summary>
public sealed record SpecFrame(byte[]? B, StereoInfo? Stereo, LoudInfo? Loud, TempoEstimate? Tempo);

/// <summary>
/// Эквалайзер: слушает звук процесса плеера (SetTarget) и 30 раз в секунду отдаёт 40 полос спектра (байты 0..255).
/// Пока слушать некому (SetListening(false)) — ни таймера, ни захвата, ЦП ≈ 0.
/// Плеер не найден (SetTarget(null)) — звук не захватываем вовсе, линия гаснет как при тишине.
/// Анализатор (SetAnalyzer) добавляет в кадр стерео-полосы, пики, громкость и темп.
/// Правило «какие потоки и какие COM-классы Core Audio» — у DefaultDeviceWatcher выше.
/// </summary>
sealed class AudioSpectrum : IDisposable
{
    public const int Fft_N = 2048;      // окно анализа — последние 2048 отсчётов
    const int Bands_N = 40;
    const int TickMs = 33;              // ~30 кадров в секунду
    const long SilenceMs = 200;         // столько без пакетов — считаем тишиной
    const long MinRestartGapMs = 2000;  // источник пересоздаём не чаще раза в 2 с
    const long LoudEveryMs = 250, TempoEveryMs = 1000; // как часто в кадр идут громкость и темп

    readonly Func<int, ILoopbackSource> _factory; // номер процесса плеера → источник его звука
    readonly Action<SpecFrame> _publish;
    readonly Func<long> _now;
    readonly bool _autoTimer;
    readonly Func<Action, IDisposable>? _deviceWatcher;

    // _gate — управление (старт/стоп/перезапуск), _data — кольцо отсчётов (его пишет поток захвата).
    readonly object _gate = new(), _data = new();
    bool _listening;
    int? _target;                       // процесс плеера; null — плеер не найден, звук не берём
    ILoopbackSource? _src;
    System.Threading.Timer? _timer;
    IDisposable? _watcher;
    long _lastStartMs;
    volatile bool _restartPending;

    readonly float[] _ringL = new float[Fft_N], _ringR = new float[Fft_N];
    int _write, _filled;
    long _lastSampleMs;
    int _rate = 48000;

    // Анализатор. _analyzer читает поток захвата, остальное в этом блоке — под _data (кроме двух «часов»: они под _gate).
    volatile bool _analyzer;
    float _peakL, _peakR;               // макс. |x| по каналам с прошлого тика
    Loudness? _loud; TempoTracker? _tempo; int _anRate; // пересоздаются при смене частоты
    float[] _monoBuf = new float[4096]; // моно для темпа — без новых массивов на каждый пакет
    bool _anFed;                        // в громкость/темп что-то поступило (нужен Reset при тишине)
    long _lastLoudMs, _lastTempoMs;     // «последняя отправка» (под _gate)

    byte[] _last = new byte[Bands_N];
    bool _sentZeros = true;             // true — слушателям уже отдан «ноль» и слать больше нечего

    /// <summary>Рабочий вариант: настоящие часы, таймер 33 мс и слежение за устройством по умолчанию.</summary>
    public AudioSpectrum(Func<int, ILoopbackSource> factory, Action<SpecFrame> publish)
        : this(factory, publish, () => Environment.TickCount64, true, onChange => new DefaultDeviceWatcher(onChange)) { }

    /// <summary>Для тестов: свои часы, без таймера (тест сам зовёт Tick) и без слежения за устройствами.</summary>
    internal AudioSpectrum(Func<int, ILoopbackSource> factory, Action<SpecFrame> publish, Func<long> nowMs,
        bool autoTimer, Func<Action, IDisposable>? deviceWatcher)
    {
        _factory = factory; _publish = publish; _now = nowMs;
        _autoTimer = autoTimer; _deviceWatcher = deviceWatcher;
    }

    public void SetListening(bool on)
    {
        lock (_gate)
        {
            if (on == _listening) return;
            _listening = on;
            if (on)
            {
                _restartPending = false;
                StartSource();
                try { _watcher = _deviceWatcher?.Invoke(RequestRestart); }
                catch (Exception e) { Log.Write("Эквалайзер: слежение за устройством не запустилось: " + e.Message); }
                if (_autoTimer) _timer = new System.Threading.Timer(_ => Tick(), null, TickMs, TickMs);
            }
            else
            {
                _timer?.Dispose(); _timer = null;
                _watcher?.Dispose(); _watcher = null;
                StopSource();
                lock (_data) { _filled = 0; _write = 0; ResetAnalyzerLocked(); }
                _last = new byte[Bands_N];
                _sentZeros = true;
                _restartPending = false;
            }
        }
    }

    /// <summary>
    /// Сменился процесс плеера: старый источник закрываем, новый открываем сразу (смена плеера — не отказ, 2 с не ждём;
    /// а если новый не открылся — повтор не чаще раза в 2 с, как раньше). null — источник закрыт, линия гаснет.
    /// Пока не слушаем — только запоминаем: источник откроет SetListening(true).
    /// </summary>
    public void SetTarget(int? pid)
    {
        lock (_gate)
        {
            if (pid == _target) return;
            _target = pid;
            if (!_listening) return;
            StopSource();
            lock (_data) { _filled = 0; _write = 0; ResetAnalyzerLocked(); } // отсчёты старого плеера не нужны
            StartSource();
        }
    }

    /// <summary>Включить/выключить анализатор (стерео, пики, громкость, темп). Выключение сбрасывает громкость, темп и пики.</summary>
    public void SetAnalyzer(bool on)
    {
        lock (_gate)
        {
            if (on == _analyzer) return;
            lock (_data) ResetAnalyzerLocked();
            _lastLoudMs = _lastTempoMs = _now(); // первые отправки — через 250 мс и 1 с после включения
            _analyzer = on;
        }
    }

    /// <summary>Сбросить пики, громкость и темп. Звать под _data.</summary>
    void ResetAnalyzerLocked()
    {
        _peakL = _peakR = 0;
        _loud?.Reset(); _tempo?.Reset();
        _anFed = false;
    }

    /// <summary>Устройство по умолчанию сменилось (или другая причина): пересоздать источник на ближайшем тике, но не чаще раза в 2 с.</summary>
    internal void RequestRestart() => _restartPending = true;

    void StartSource()
    {
        _lastStartMs = _now();
        _restartPending = false;
        if (_target is not { } pid) return; // плеера нет — захватывать нечего
        ILoopbackSource? src = null;
        try
        {
            src = _factory(pid);
            _src = src; // присваиваем до Start: события «чужих» источников отсекаем по ссылке
            src.Samples += (l, r, sr) => { if (ReferenceEquals(src, _src)) OnSamples(l, r, sr); };
            src.Stopped += _ => { if (ReferenceEquals(src, _src)) RequestRestart(); };
            // Заметка: зависит ли спектр от громкости Windows (упали ли столбики при убавлении), ещё надо проверить вживую.
            src.Start();
        }
        catch (Exception e)
        {
            Log.Write("Эквалайзер: захват звука не запустился: " + e.Message);
            if (src is not null) { _src = null; try { src.Dispose(); } catch { } }
            _restartPending = true; // попробуем ещё раз, но не раньше чем через 2 с
        }
    }

    void StopSource()
    {
        var s = _src;
        _src = null;
        if (s is null) return;
        try { s.Dispose(); } catch { }
    }

    /// <summary>Нечисловые отсчёты (NaN, ±∞) → 0. Копия делается, только если такие нашлись: обычный пакет не аллоцируется.</summary>
    static float[] Finite(float[] a)
    {
        int bad = -1;
        for (int i = 0; i < a.Length; i++) if (!float.IsFinite(a[i])) { bad = i; break; }
        if (bad < 0) return a;
        var c = (float[])a.Clone(); // чужой массив не трогаем
        for (int i = bad; i < c.Length; i++) if (!float.IsFinite(c[i])) c[i] = 0;
        return c;
    }

    void OnSamples(float[] l, float[] r, int sampleRate)
    {
        // Один NaN от плеера отравил бы пики, фильтры громкости и темп до тишины и ломал бы JSON (кадр spec не уходил бы).
        l = Finite(l); r = Finite(r);
        long now = _now();
        lock (_data)
        {
            int n = Math.Min(l.Length, r.Length);
            for (int i = 0; i < n; i++)
            {
                _ringL[_write] = l[i]; _ringR[_write] = r[i];
                _write = (_write + 1) % Fft_N;
            }
            _filled = Math.Min(Fft_N, _filled + n);
            _lastSampleMs = now;
            _rate = sampleRate;

            if (_analyzer && n > 0)
            {
                if (_loud is null || _tempo is null || _anRate != sampleRate)
                {
                    _loud = new Loudness(sampleRate); _tempo = new TempoTracker(sampleRate); _anRate = sampleRate;
                }
                float pl = _peakL, pr = _peakR;
                if (_monoBuf.Length < n) _monoBuf = new float[n];
                for (int i = 0; i < n; i++)
                {
                    pl = Math.Max(pl, Math.Abs(l[i])); pr = Math.Max(pr, Math.Abs(r[i]));
                    _monoBuf[i] = (l[i] + r[i]) / 2;
                }
                _peakL = pl; _peakR = pr;
                _loud.Push(l.AsSpan(0, n), r.AsSpan(0, n));
                _tempo.Push(_monoBuf.AsSpan(0, n));
                _anFed = true;
            }
        }
    }

    // Не даём тику наложиться на самого себя, если один затянулся.
    readonly object _tickLock = new();

    /// <summary>Один кадр: посчитать полосы и отдать (или плавно погасить при тишине).</summary>
    internal void Tick()
    {
        if (!Monitor.TryEnter(_tickLock)) return;
        try
        {
            SpecFrame? send = null;
            lock (_gate)
            {
                if (!_listening) return;
                long now = _now();
                if (_restartPending && now - _lastStartMs >= MinRestartGapMs)
                {
                    StopSource();
                    lock (_data) { _filled = 0; _write = 0; ResetAnalyzerLocked(); } // отсчёты старого устройства не нужны
                    StartSource();
                }

                bool an = _analyzer;
                float[]? snapL = null, snapR = null; int rate; bool live;
                float peakL = 0, peakR = 0; double? lufs = null; TempoEstimate? tempo = null;
                bool sendLoud = an && now - _lastLoudMs >= LoudEveryMs;
                bool sendTempo = an && now - _lastTempoMs >= TempoEveryMs;
                lock (_data)
                {
                    rate = _rate;
                    live = _filled > 0 && now - _lastSampleMs <= SilenceMs;
                    if (live)
                    {
                        snapL = new float[_filled]; snapR = new float[_filled]; // самые свежие отсчёты в порядке времени
                        for (int i = 0; i < _filled; i++)
                        {
                            int k = (_write - _filled + i + Fft_N) % Fft_N;
                            snapL[i] = _ringL[k]; snapR[i] = _ringR[k];
                        }
                    }
                    if (an)
                    {
                        if (live) { peakL = _peakL; peakR = _peakR; }
                        _peakL = _peakR = 0; // пик и перегруз — только с прошлого кадра
                        if (!live && _anFed) { _loud?.Reset(); _tempo?.Reset(); _anFed = false; } // тишина: новая песня считается с нуля
                        if (sendLoud) lufs = live ? _loud?.ShortTermLufs() : null;
                        if (sendTempo) tempo = _tempo?.Estimate() ?? new TempoEstimate(null, 0, 0, 0);
                    }
                }

                byte[]? b = null; StereoInfo? stereo = null;
                if (live)
                {
                    var mono = new float[snapL!.Length];
                    for (int i = 0; i < mono.Length; i++) mono[i] = (snapL[i] + snapR![i]) / 2; // b — среднее каналов
                    _last = Bands(mono, rate);
                    _sentZeros = false;
                    b = _last;
                    if (an)
                    {
                        var (balance, width) = StereoMeter.Measure(snapL, snapR!);
                        stereo = new StereoInfo(Bands(snapL, rate), Bands(snapR!, rate),
                            StereoMeter.PeakByte(peakL), StereoMeter.PeakByte(peakR),
                            peakL >= StereoMeter.ClipLevel, peakR >= StereoMeter.ClipLevel, balance, width);
                    }
                }
                else if (!_sentZeros)
                {
                    // Тишина: loopback пакетов не шлёт, поэтому гасим прошлую картинку ×0,7 за тик, потом нули один раз.
                    var d = new byte[Bands_N];
                    bool any = false;
                    for (int i = 0; i < Bands_N; i++) { d[i] = (byte)(_last[i] * 0.7); any |= d[i] != 0; }
                    _last = d;
                    if (!any) _sentZeros = true;
                    b = d;
                }

                LoudInfo? loud = null;
                if (sendLoud) { loud = new LoudInfo(lufs); _lastLoudMs = now; }
                if (sendTempo) _lastTempoMs = now;
                if (b is not null || loud is not null || tempo is not null)
                    send = new SpecFrame(b, stereo, loud, tempo);
            }
            if (send is not null) _publish(send);
        }
        finally { Monitor.Exit(_tickLock); }
    }

    public void Dispose() => SetListening(false);

    // Коэффициенты одинаковы для каждого кадра спектра. Готовим их один раз.
    static readonly float[] HannWindow = Enumerable.Range(0, Fft_N)
        .Select(i => (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (Fft_N - 1)))).ToArray();
    static readonly double[] DefaultEdges = Edges(40, 40, 16000);

    /// <summary>Границы полос (bands+1 чисел, Гц), равномерные по логарифму частоты.</summary>
    internal static double[] Edges(int bands, double fMin, double fMax)
    {
        var e = new double[bands + 1];
        for (int i = 0; i <= bands; i++) e[i] = fMin * Math.Pow(fMax / fMin, (double)i / bands);
        return e;
    }

    /// <summary>
    /// Спектр в полосах: окно Ханна → FFT 2048 → в каждой полосе максимум амплитуды → дБ → 0..255
    /// (dbFloor и ниже — 0, 0 дБ — 255). Амплитуда нормирована так, что синус с размахом 1 даёт 0 дБ.
    /// </summary>
    public static byte[] Bands(ReadOnlySpan<float> mono, int sampleRate, int bands = 40,
        double fMin = 40, double fMax = 16000, double dbFloor = -70)
    {
        const int N = Fft_N;
        var re = new float[N]; var im = new float[N];
        int take = Math.Min(N, mono.Length);
        var src = mono[^take..]; // берём самые свежие отсчёты; если их меньше окна — добиваем нулями
        for (int i = 0; i < take; i++)
            re[i] = src[i] * HannWindow[i]; // окно Ханна
        Fft.Forward(re, im);

        var edges = bands == 40 && fMin == 40 && fMax == 16000 ? DefaultEdges : Edges(bands, fMin, fMax);
        double binHz = (double)sampleRate / N;
        var res = new byte[bands];
        for (int b = 0; b < bands; b++)
        {
            int lo = (int)Math.Ceiling(edges[b] / binHz), hi = (int)Math.Ceiling(edges[b + 1] / binHz) - 1;
            if (hi < lo) lo = hi = (int)Math.Round((edges[b] + edges[b + 1]) / 2 / binHz); // узкая полоса — ближайший бин
            lo = Math.Clamp(lo, 1, N / 2 - 1); hi = Math.Clamp(hi, lo, N / 2 - 1);
            double peak = 0;
            for (int k = lo; k <= hi; k++) peak = Math.Max(peak, Math.Sqrt((double)re[k] * re[k] + (double)im[k] * im[k]));
            // Окно Ханна гасит амплитуду вдвое, а вещественный сигнал делит её между +f и −f: итого |X| = N/4 · A.
            double amp = peak * 4 / N;
            double db = amp > 1e-9 ? 20 * Math.Log10(amp) : double.NegativeInfinity;
            res[b] = (byte)Math.Clamp(Math.Round((db - dbFloor) / -dbFloor * 255), 0, 255);
        }
        return res;
    }
}
