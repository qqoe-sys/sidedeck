using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Box = Vortice.Mathematics.Box;
using Size = System.Drawing.Size;
using Timer = System.Threading.Timer;
using Windows.Foundation.Metadata;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace SideDeck.Pc;

/// <summary>
/// Захват целого монитора через Windows Graphics Capture (WGC) — тот же механизм, что у «Ножниц» и OBS.
/// Кадры приходят текстурами прямо на видеокарте (BGRA), без копирования в обычную память.
/// WGC присылает кадр только когда картинка на мониторе изменилась.
///
/// Как устроено: пришедший кадр (не чаще maxFps) копируется на GPU в свою текстуру «последний кадр»
/// и сразу возвращается в пул. Кадры, пришедшие раньше, не копируются: держим только самый свежий
/// (один буфер пула) до конца интервала, остальные сразу отдаём обратно. Конвейер работает с «последним кадром»
/// прямо на месте через TryProcessLatest (без лишней копии); TryGetLatest копирует его в чужую текстуру.
/// </summary>
public sealed class WgcCapture : IDisposable
{
    const int PoolBuffers = 2; // сколько кадров WGC может держать готовыми (больше — лишняя видеопамять)
    /// <summary>
    /// После стольких ошибок приёма/копирования кадра ПОДРЯД сообщаем Error: значит, это не разовый сбой,
    /// а захват сломан (например, видеокарта сброшена) — конвейеру пора его пересоздать.
    /// </summary>
    internal const int ErrorsBeforeEvent = 5;
    const DirectXPixelFormat PoolFormat = DirectXPixelFormat.B8G8R8A8UIntNormalized;

    readonly ID3D11Device _device;
    readonly ID3D11DeviceContext _context;
    readonly IDirect3DDevice _winrtDevice;     // то же устройство, но «в обёртке» WinRT — его просит WGC
    readonly GraphicsCaptureItem _item;
    readonly Direct3D11CaptureFramePool _pool;
    readonly GraphicsCaptureSession _session;
    readonly TimeSpan _interval;               // минимальный промежуток между копиями = 1/maxFps
    readonly Stopwatch _clock = Stopwatch.StartNew();
    readonly Timer _deferTimer;                // забрать отложенный кадр, когда лимит частоты позволит
    readonly object _gate = new();

    ID3D11Texture2D? _latest;                  // «последний кадр» — наша копия
    bool _hasAny;                              // в _latest уже лежит хоть один кадр
    bool _deferred;                            // таймер взведён: _held ждёт, пока лимит частоты позволит копию
    Direct3D11CaptureFrame? _held;             // самый свежий кадр, отложенный лимитом частоты (занимает 1 буфер пула)
    TimeSpan? _lastCopy;
    Size _size;
    bool _disposed;
    int _errorStreak;                          // ошибок приёма/копирования подряд (под _gate)
    long _errorsTotal;                         // всего ошибок (под _gate) — для редкого лога
    bool _errorReported;                       // Error в этой серии уже отправлен (под _gate)

    /// <summary>Новый кадр скопирован в «последний кадр». Вызывается из пула потоков.</summary>
    public event Action? FrameArrived;
    /// <summary>Монитор пропал (отключён) — захват дальше не пойдёт, нужно пересоздать.</summary>
    public event Action? Closed;
    /// <summary>Размер монитора изменился (пул уже пересоздан под новый размер).</summary>
    public event Action<Size>? SizeChanged;
    /// <summary>
    /// Захват ErrorsBeforeEvent раз подряд не смог принять или скопировать кадр (текст — последняя ошибка).
    /// Один раз на серию; серия кончается первым удачным кадром. Вызывается из пула потоков.
    /// </summary>
    public event Action<string>? Error;

    /// <summary>Текущий размер захвата (размер монитора) в пикселях.</summary>
    public Size Size { get { lock (_gate) return _size; } }

    /// <summary>С прошлого TryGetLatest пришёл новый кадр.</summary>
    public bool HasNewFrame => _hasNew;
    volatile bool _hasNew; // volatile: пишется в потоке WGC, читается в потоке конвейера

    WgcCapture(ID3D11Device device, IntPtr hmonitor, int maxFps)
    {
        _device = device;
        _context = device.ImmediateContext;
        _interval = TimeSpan.FromSeconds(1.0 / Math.Max(1, maxFps));
        _deferTimer = new Timer(_ => OnDeferTimer());

        _item = CreateItemForMonitor(hmonitor);
        _item.Closed += OnItemClosed;
        _winrtDevice = CreateWinRtDevice(device);

        var s = _item.Size;
        _size = new Size(s.Width, s.Height);
        _latest = CreateLatest(_size);

        // FreeThreaded — кадры приходят в пул потоков, без очереди сообщений (DispatcherQueue) и окна.
        _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(_winrtDevice, PoolFormat, PoolBuffers, s);
        _pool.FrameArrived += OnFrameArrived;

        _session = _pool.CreateCaptureSession(_item);
        _session.IsCursorCaptureEnabled = true; // курсор рисует сам WGC прямо в кадр
        ApplyOptional(_session, _interval);
    }

    /// <summary>Начать захват монитора hmonitor на устройстве device (оно должно быть многопоточно-защищённым, см. D3D).</summary>
    public static WgcCapture Start(ID3D11Device device, IntPtr hmonitor, int maxFps)
    {
        var capture = new WgcCapture(device, hmonitor, maxFps);
        try { capture._session.StartCapture(); }
        catch { capture.Dispose(); throw; }
        return capture;
    }

    /// <summary>
    /// Скопировать «последний кадр» в target (BGRA-текстура этого же устройства) и сбросить флаг «новый».
    /// Копируется общая часть, если размеры отличаются (например, сразу после смены размера монитора).
    /// false — кадров ещё не было.
    /// </summary>
    public bool TryGetLatest(ID3D11Texture2D target)
    {
        lock (_gate)
        {
            if (_disposed || !_hasAny || _latest is null) return false;
            CopyCommon(_latest, target);
            _hasNew = false;
            return true;
        }
    }

    /// <summary>
    /// Дать use поработать прямо с текстурой «последнего кадра» (под блокировкой захвата) и сбросить флаг «новый».
    /// Экономия видеокарты: конвейер так конвертирует кадр в NV12 сразу из «последнего кадра», без промежуточной
    /// копии, которую делает TryGetLatest. Текстуру нельзя запоминать — после выхода из use она может смениться
    /// (смена размера монитора). Пока use работает, новые кадры WGC ждут блокировку, поэтому use должен быть быстрым
    /// (поставить работу в очередь видеокарты, не ждать её). false — кадров ещё не было (use не вызывался).
    /// Исключение из use выходит наружу, флаг «новый» при этом не сбрасывается.
    /// </summary>
    public bool TryProcessLatest(Action<ID3D11Texture2D> use)
    {
        lock (_gate)
        {
            if (_disposed || !_hasAny || _latest is null) return false;
            use(_latest);
            _hasNew = false;
            return true;
        }
    }

    // ---------- приём кадров ----------

    void OnFrameArrived(Direct3D11CaptureFramePool pool, object _)
    {
        bool copied;
        Size? resized = null;
        string? error;
        lock (_gate)
        {
            if (_disposed) return;
            TakeFromPool();
            copied = TryCopyHeld(out resized);
            error = TakePendingError();
        }
        Raise(copied, resized, error);
    }

    void OnDeferTimer()
    {
        bool copied;
        Size? resized = null;
        string? error;
        lock (_gate)
        {
            if (_disposed) return;
            _deferred = false;
            TakeFromPool(); // вдруг за это время пришло что-то свежее
            copied = TryCopyHeld(out resized);
            error = TakePendingError();
        }
        Raise(copied, resized, error);
    }

    /// <summary>
    /// События — вне блокировки: подписчик может сразу позвать TryGetLatest или даже Dispose,
    /// а ошибка в подписчике не должна ломать приём кадров.
    /// </summary>
    void Raise(bool copied, Size? resized, string? error = null)
    {
        try
        {
            if (resized is { } size) SizeChanged?.Invoke(size);
            if (copied) FrameArrived?.Invoke();
            if (error != null) Error?.Invoke(error);
        }
        catch (Exception e) { Log.Write("WGC: ошибка в обработчике кадра: " + e.Message); }
    }

    // ---------- учёт ошибок ----------

    string? _pendingError; // сообщение для Error, которое ещё не отправлено (под _gate)

    /// <summary>
    /// Ошибка приёма/копирования кадра (вызывать под _gate). Лог — не на каждую: 1-я ошибка серии и
    /// дальше каждая 100-я (иначе при сломанном захвате на 60 к/с лог рос бы на 60 строк в секунду).
    /// На ErrorsBeforeEvent-й подряд — готовим событие Error (отправит Raise, вне блокировки).
    /// </summary>
    void NoteError(string what, Exception e)
    {
        _errorStreak++;
        _errorsTotal++;
        if (_errorStreak == 1 || _errorsTotal % 100 == 0)
            Log.Write($"WGC: {what}: {e.Message} (подряд {_errorStreak}, всего {_errorsTotal})");
        if (_errorStreak >= ErrorsBeforeEvent && !_errorReported)
        {
            _errorReported = true;
            _pendingError = $"{what}: {e.Message} ({_errorStreak} раз подряд)";
        }
    }

    /// <summary>Кадр принят и скопирован — серия ошибок закончилась (вызывать под _gate).</summary>
    void NoteSuccess()
    {
        _errorStreak = 0;
        _errorReported = false;
    }

    string? TakePendingError()
    {
        var e = _pendingError;
        _pendingError = null;
        return e;
    }

    /// <summary>
    /// Для тестов: сделать вид, что приём кадра count раз подряд упал с ошибкой e (как в TakeFromPool).
    /// Все count — под одной блокировкой, чтобы настоящий кадр не «вклинился» и не сбросил серию.
    /// </summary>
    internal void InjectFailures(int count, Exception e)
    {
        string? error = null;
        lock (_gate)
        {
            if (_disposed) return;
            for (int i = 0; i < count; i++)
            {
                NoteError("тестовая ошибка", e);
                error ??= TakePendingError();
            }
        }
        Raise(false, null, error);
    }

    /// <summary>
    /// Опустошить пул WGC (вызывать под _gate): самый свежий кадр держим в _held, все более старые
    /// (и прежний _held) сразу отдаём обратно в пул. Так у WGC всегда свободен хотя бы один буфер из двух,
    /// и он не пропускает изменения экрана, пока мы ждём лимит частоты. Копирования здесь нет.
    /// </summary>
    void TakeFromPool()
    {
        try
        {
            while (_pool.TryGetNextFrame() is { } f)
            {
                _held?.Dispose();
                _held = f;
            }
        }
        catch (Exception e)
        {
            // Например, видеокарта «потерялась» (сброс драйвера). Несколько раз подряд — событие Error,
            // и конвейер пересоздаст захват (или остановится, если видеокарта потеряна).
            NoteError("ошибка при приёме кадра", e);
        }
    }

    /// <summary>
    /// Скопировать удержанный кадр в «последний кадр», если лимит частоты позволяет (вызывать под _gate).
    /// Экономия GPU: если с прошлой копии прошло меньше 1/maxFps, кадр НЕ копируем, а взводим таймер
    /// на оставшееся время. Лишние кадры (монитор 144–240 Гц, а нам 60) так ничего не стоят видеокарте —
    /// их просто вытесняет более свежий, а последний кадр серии таймер скопирует чуть позже.
    /// </summary>
    bool TryCopyHeld(out Size? resized)
    {
        resized = null;
        if (_held is null) return false;

        var now = _clock.Elapsed;
        if (_lastCopy is { } last && now - last < _interval)
        {
            if (!_deferred)
            {
                _deferred = true;
                _deferTimer.Change(_interval - (now - last), Timeout.InfiniteTimeSpan);
            }
            return false;
        }

        var frame = _held;
        _held = null;
        try
        {
            // Размер монитора сменился — сначала новый «последний кадр» и пул, потом копия кадра.
            var cs = frame.ContentSize;
            var contentSize = new Size(cs.Width, cs.Height);
            if (contentSize != _size && contentSize.Width > 0 && contentSize.Height > 0)
            {
                Resize(contentSize);
                resized = contentSize;
            }

            CopyFrame(frame);
            _lastCopy = now;
            _hasAny = true;
            _hasNew = true;
            NoteSuccess();
            return true;
        }
        catch (Exception e)
        {
            NoteError("ошибка при копировании кадра", e);
            return false;
        }
        finally
        {
            frame.Dispose(); // скопировали — буфер сразу обратно в пул
        }
    }

    /// <summary>Кадр WGC → ID3D11Texture2D → копия в _latest (на GPU, без участия процессора).</summary>
    void CopyFrame(Direct3D11CaptureFrame frame)
    {
        using var surface = frame.Surface;
        using var source = GetTexture(surface);
        CopyCommon(source, _latest!);
    }

    /// <summary>
    /// Монитор сменил разрешение: пул пересоздаётся под новый размер, «последний кадр» тоже.
    /// Текущий кадр ещё из старого пула — его скопируем общей частью, следующие придут уже нового размера.
    /// </summary>
    void Resize(Size size)
    {
        var fresh = CreateLatest(size);
        _latest?.Dispose();
        _latest = fresh;
        _size = size;
        _pool.Recreate(_winrtDevice, PoolFormat, PoolBuffers, new Windows.Graphics.SizeInt32 { Width = size.Width, Height = size.Height });
    }

    void OnItemClosed(GraphicsCaptureItem sender, object _)
    {
        lock (_gate) if (_disposed) return;
        try { Closed?.Invoke(); }
        catch (Exception e) { Log.Write("WGC: ошибка в обработчике Closed: " + e.Message); }
    }

    /// <summary>Копия левого верхнего прямоугольника, общего для обеих текстур.</summary>
    void CopyCommon(ID3D11Texture2D src, ID3D11Texture2D dst)
    {
        var s = src.Description;
        var d = dst.Description;
        uint w = Math.Min(s.Width, d.Width), h = Math.Min(s.Height, d.Height);
        if (w == 0 || h == 0) return;
        _context.CopySubresourceRegion(dst, 0, 0, 0, 0, src, 0, new Box(0, 0, 0, (int)w, (int)h, 1));
    }

    ID3D11Texture2D CreateLatest(Size size) => _device.CreateTexture2D(new Texture2DDescription
    {
        Width = (uint)size.Width,
        Height = (uint)size.Height,
        MipLevels = 1,
        ArraySize = 1,
        Format = Format.B8G8R8A8_UNorm,
        SampleDescription = new SampleDescription(1, 0),
        Usage = ResourceUsage.Default,
        // ShaderResource — чтобы «последний кадр» можно было читать видеопроцессору (BGRA → NV12).
        // RenderTarget тоже обязателен: без него драйвер AMD отказывает во входном виде видеопроцессора
        // (CreateVideoProcessorInputView → E_INVALIDARG; проверено на RX 9070 XT). Лишней памяти это не стоит.
        BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget,
    });

    /// <summary>
    /// Необязательные свойства — есть не во всех версиях Windows. Проверяем через ApiInformation,
    /// а исключения глотаем: свойство может «быть», но отказать (например, без разрешения на снятие рамки).
    /// </summary>
    void ApplyOptional(GraphicsCaptureSession session, TimeSpan interval)
    {
        const string type = "Windows.Graphics.Capture.GraphicsCaptureSession";
        if (ApiInformation.IsPropertyPresent(type, "IsBorderRequired"))
        {
            // Без жёлтой рамки вокруг захватываемого монитора (Windows 11 / 10 20348+).
            try { session.IsBorderRequired = false; BorderRemoved = true; }
            catch (Exception) { /* рамка останется — не страшно */ }
        }
        if (ApiInformation.IsPropertyPresent(type, "MinUpdateInterval"))
        {
            // WGC сам не будет присылать кадры чаще maxFps (Windows 11 24H2+) — меньше работы и нам, и DWM.
            try { SetMinUpdateInterval(session, interval); MinUpdateIntervalSet = true; }
            catch (Exception) { /* тогда лимит держит наш таймер (TryCopyHeld) */ }
        }
    }

    /// <summary>Удалось убрать жёлтую рамку (IsBorderRequired = false) — для лога/диагностики.</summary>
    public bool BorderRemoved { get; private set; }
    /// <summary>WGC сам ограничивает частоту кадров (MinUpdateInterval) — для лога/диагностики.</summary>
    public bool MinUpdateIntervalSet { get; private set; }

    /// <summary>
    /// MinUpdateInterval есть в Windows 11 24H2+, но в нашем SDK (22621) его ещё нет в C#-обёртке.
    /// Поэтому зовём напрямую: интерфейс IGraphicsCaptureSession5 (GUID из Windows.Graphics.winmd),
    /// слот 7 — put_MinUpdateInterval(TimeSpan). TimeSpan в WinRT — 64-битное число «тиков» по 100 нс,
    /// как и TimeSpan.Ticks в .NET.
    /// </summary>
    static void SetMinUpdateInterval(GraphicsCaptureSession session, TimeSpan interval)
    {
        var thisPtr = ((IWinRTObject)session).NativeObject.ThisPtr; // без +1 ссылки, session жив, пока жив вызов
        var iid = IID_IGraphicsCaptureSession5;
        Check(Marshal.QueryInterface(thisPtr, in iid, out var s5), "QueryInterface(IGraphicsCaptureSession5)");
        try { Check(VtableMethod<PutTimeSpanFn>(s5, 7)(s5, interval.Ticks), "put_MinUpdateInterval"); }
        finally { Marshal.Release(s5); }
        GC.KeepAlive(session);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            // Удержанный кадр отдаём до закрытия пула (после _disposed его больше никто не тронет).
            try { _held?.Dispose(); } catch { }
            _held = null;
        }
        _deferTimer.Dispose();
        _item.Closed -= OnItemClosed;
        _pool.FrameArrived -= OnFrameArrived;
        // Сначала сессия (остановить захват), потом пул и устройство-обёртка.
        try { _session.Dispose(); } catch { }
        try { _pool.Dispose(); } catch { }
        try { _winrtDevice.Dispose(); } catch { }
        lock (_gate)
        {
            _latest?.Dispose();
            _latest = null;
        }
    }

    // ---------- WinRT ↔ COM: склейка WGC (WinRT) с Direct3D 11 (COM, Vortice) ----------

    static readonly Guid IID_IGraphicsCaptureItemInterop = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    static readonly Guid IID_IGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    static readonly Guid IID_IDirect3DDxgiInterfaceAccess = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
    static readonly Guid IID_IGraphicsCaptureSession5 = new("67C0EA62-1F85-5061-925A-239BE0AC09CB");
    static readonly Guid IID_ID3D11Texture2D = new("6F15AAF2-D208-4E89-9AB4-489535D34F9C");
    const int CO_E_NOTINITIALIZED = unchecked((int)0x800401F0);

    // Методы COM-интерфейсов вызываем по номеру в таблице (vtable): 0–2 — IUnknown, дальше — свои.
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int CreateForMonitorFn(IntPtr self, IntPtr hmonitor, ref Guid iid, out IntPtr result);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int GetInterfaceFn(IntPtr self, ref Guid iid, out IntPtr result);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int PutTimeSpanFn(IntPtr self, long ticks);

    static T VtableMethod<T>(IntPtr comObject, int slot) where T : Delegate
    {
        var vtable = Marshal.ReadIntPtr(comObject);
        return Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(vtable, slot * IntPtr.Size));
    }

    /// <summary>
    /// GraphicsCaptureItem для монитора: у фабрики класса GraphicsCaptureItem есть «скрытый» интерфейс
    /// IGraphicsCaptureItemInterop с методом CreateForMonitor(HMONITOR) — в обычном WinRT его нет.
    /// </summary>
    static GraphicsCaptureItem CreateItemForMonitor(IntPtr hmonitor)
    {
        const string cls = "Windows.Graphics.Capture.GraphicsCaptureItem";
        Check(WindowsCreateString(cls, cls.Length, out var hstring), "WindowsCreateString");
        IntPtr factory;
        try
        {
            var iid = IID_IGraphicsCaptureItemInterop;
            int hr = RoGetActivationFactory(hstring, ref iid, out factory);
            if (hr == CO_E_NOTINITIALIZED)
            {
                // Поток ещё не подключён к COM — подключаем процесс к общей «многопоточной квартире» (MTA).
                CoIncrementMTAUsage(out _);
                hr = RoGetActivationFactory(hstring, ref iid, out factory);
            }
            Check(hr, "RoGetActivationFactory(GraphicsCaptureItem)");
        }
        finally { WindowsDeleteString(hstring); }

        try
        {
            var iidItem = IID_IGraphicsCaptureItem;
            // слот 3 — CreateForWindow, слот 4 — CreateForMonitor
            Check(VtableMethod<CreateForMonitorFn>(factory, 4)(factory, hmonitor, ref iidItem, out var itemPtr),
                "CreateForMonitor");
            try { return GraphicsCaptureItem.FromAbi(itemPtr); } // обёртка сама берёт свою ссылку (AddRef)
            finally { Marshal.Release(itemPtr); }
        }
        finally { Marshal.Release(factory); }
    }

    /// <summary>Обернуть D3D11-устройство в WinRT-IDirect3DDevice (его принимает пул кадров WGC).</summary>
    static IDirect3DDevice CreateWinRtDevice(ID3D11Device device)
    {
        using var dxgi = device.QueryInterface<IDXGIDevice>();
        Check(CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out var ptr), "CreateDirect3D11DeviceFromDXGIDevice");
        try { return MarshalInterface<IDirect3DDevice>.FromAbi(ptr); }
        finally { Marshal.Release(ptr); }
    }

    /// <summary>Поверхность кадра WGC → ID3D11Texture2D (та же память на GPU, без копии).</summary>
    static ID3D11Texture2D GetTexture(IDirect3DSurface surface)
    {
        var surfacePtr = MarshalInterface<IDirect3DSurface>.FromManaged(surface); // +1 ссылка, вернём в finally
        try
        {
            var iidAccess = IID_IDirect3DDxgiInterfaceAccess;
            Check(Marshal.QueryInterface(surfacePtr, in iidAccess, out var access), "QueryInterface(IDirect3DDxgiInterfaceAccess)");
            try
            {
                var iidTex = IID_ID3D11Texture2D;
                // слот 3 — GetInterface(riid, out p)
                Check(VtableMethod<GetInterfaceFn>(access, 3)(access, ref iidTex, out var tex), "GetInterface(ID3D11Texture2D)");
                return new ID3D11Texture2D(tex); // Vortice-обёртка забирает эту ссылку и отпустит её в Dispose
            }
            finally { Marshal.Release(access); }
        }
        finally { Marshal.Release(surfacePtr); }
    }

    static void Check(int hr, string what)
    {
        if (hr < 0) throw new COMException($"{what}: 0x{hr:X8}", hr);
    }

    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    static extern int WindowsCreateString(string sourceString, int length, out IntPtr hstring);
    [DllImport("combase.dll")]
    static extern int WindowsDeleteString(IntPtr hstring);
    [DllImport("combase.dll")]
    static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);
    [DllImport("combase.dll")]
    static extern int CoIncrementMTAUsage(out IntPtr cookie);
    [DllImport("d3d11.dll", ExactSpelling = true)]
    static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);
}
