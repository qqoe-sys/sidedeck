using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.MediaFoundation;

namespace SideDeck.Pc;

/// <summary>Какой кодировщик брать: Auto — аппаратный (видеокарта), если есть, иначе программный; Software — сразу программный.</summary>
public enum EncoderKind { Auto, Software }

/// <summary>
/// Кодировщик H.264 на Media Foundation (MFT — «transform», кирпичик конвейера Windows для видео).
///
/// Два режима:
/// 1) Аппаратный (AMD/NVIDIA/Intel). Такие MFT асинхронные: сами говорят событиями «дай кадр»
///    (METransformNeedInput) и «забери результат» (METransformHaveOutput). Кадр подаётся прямо
///    текстурой видеокарты через IMFDXGIDeviceManager — без копии в оперативную память.
/// 2) Программный (CLSID_MSH264EncoderMFT, на процессоре). Синхронный: кадр отдаём — результат
///    сразу забираем. Ему нужен кадр в оперативной памяти: только здесь NV12 копируется с видеокарты.
///
/// Потоки (важно для конвейера):
/// - Encode зовётся из одного потока конвейера.
/// - Событие Output в аппаратном режиме приходит из СВОЕГО потока событий кодировщика
///   («SideDeck H264 events»), в программном — из потока, вызвавшего Encode (внутри Encode).
///   Подписчик не должен надолго задерживать Output: пока он работает, следующий кадр не забирается.
///
/// Что делает Encode, если аппаратный кодировщик не просит кадр: ждёт просьбу не дольше одного
/// кадрового интервала (1000/fps мс), иначе кадр пропускается (на экране просто повторится прошлый).
/// Если пропущенный кадр должен был быть ключевым — ключевым станет следующий принятый.
///
/// Выход: Annex-B (стартовые коды), SPS/PPS перед каждым ключевым кадром, без AUD (AUD добавляет конвейер).
///
/// Отказ: Encode не бросает исключений после создания. Любая фатальная ошибка (MEError от MFT, исключение
/// в потоке событий, ошибка программного MFT, Encode зовут без пауз, а кодировщик дольше 2 с ничего не
/// принимает и не выдаёт — см. StallWatch; ProcessInput отказывает 30 раз подряд или 2 с; смена выходного
/// типа повторяется больше 3 раз подряд) → HasFailed = true и один раз событие
/// Failed (из пула потоков); дальше Encode сразу возвращается. Конвейер по Failed пересоздаёт кодировщик.
/// </summary>
public sealed class H264Encoder : IDisposable
{
    // ===== Константы Windows (codecapi.h, mferror.h, mftransform.h) =====
    static readonly Guid CodecApiIid = new("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");          // ICodecAPI
    static readonly Guid TransformIid = new("bf94c121-5b05-4e6f-8000-ba598961414d");         // IMFTransform
    static readonly Guid MsH264EncoderClsid = new("6ca50344-051a-4ded-9779-a43305165e35");   // CLSID_MSH264EncoderMFT
    static readonly Guid AVLowLatencyMode = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");     // он же атрибут MF_LOW_LATENCY
    static readonly Guid AVEncCommonRateControlMode = new("1c0608e9-370c-4710-8a58-cb6181c42423");
    static readonly Guid AVEncCommonMeanBitRate = new("f7222374-2144-4815-b550-a37f8e12ee52");
    static readonly Guid AVEncMPVGOPSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");
    static readonly Guid AVEncMPVDefaultBPictureCount = new("8d390aac-dc5c-4200-b57f-814d04babab2");
    static readonly Guid AVEncCommonQualityVsSpeed = new("98332df8-03cd-476b-89fa-3f9e442dec9f");
    static readonly Guid AVEncVideoForceKeyFrame = new("398c1b98-8353-475a-9ef2-8f265d260345");
    // MFT_ENUM_ADAPTER_LUID: «покажи аппаратные MFT только этой видеокарты» (для MFTEnum2, Windows 10 1703+).
    static readonly Guid MftEnumAdapterLuid = new("1d39518c-e220-4da8-a07f-ba172552d6b1");

    const uint MftEnumHardware = 0x04, MftEnumSortAndFilter = 0x40;
    const int MF_E_NOTACCEPTING = unchecked((int)0xC00D36B5);
    const int MF_E_TRANSFORM_NEED_MORE_INPUT = unchecked((int)0xC00D6D72);
    const int MF_E_TRANSFORM_STREAM_CHANGE = unchecked((int)0xC00D6D61);
    const int MF_E_SHUTDOWN = unchecked((int)0xC00D3E85);
    const uint RateControlCbr = 0;                  // eAVEncCommonRateControlMode_CBR
    const uint ProfileConstrainedBase = 256, ProfileBase = 66, ProfileMain = 77; // eAVEncH264VProfile_*
    const ushort VT_BOOL = 11, VT_UI4 = 19;

    /// <summary>
    /// Сколько своих NV12-текстур (и, значит, кадров «в работе» у кодировщика) максимум. 6, а не 4: у части
    /// аппаратных MFT конвейер внутри глубже (держат 4–5 кадров до первого выхода), и с 4 текстурами они
    /// упирались бы в «все текстуры заняты» и пропускали кадры.
    /// </summary>
    const int PoolSize = 6;

    /// <summary>
    /// ProcessInput отказывает подряд столько раз (или столько миллисекунд) — кодировщик признаём отказавшим
    /// (Failed → конвейер пересоздаст его). Разовые ошибки просто пропускают кадр.
    /// </summary>
    const int MaxInputFailures = 30;
    const int MaxInputFailureMs = 2000;

    /// <summary>
    /// Сколько раз подряд терпим MF_E_TRANSFORM_STREAM_CHANGE в одном заборе выхода. Обычно бывает один раз
    /// при старте; бесконечная смена типа — сломанный кодировщик, иначе поток кодирования застрял бы в цикле.
    /// </summary>
    const int MaxStreamChanges = 3;

    /// <summary>Сколько ждать выход поданного кадра, прежде чем признать кодировщик зависшим.</summary>
    const int StallTimeoutMs = 2000;

    public string Name { get; }
    public bool IsHardware { get; }
    public int Width { get; }
    public int Height { get; }

    /// <summary>Готовый кусок потока: Annex-B байты одного кадра и «ключевой ли он».</summary>
    public event Action<byte[], bool>? Output;

    /// <summary>
    /// Кодировщик отказал (MEError, ошибка в потоке событий, ошибка программного MFT или зависание: Encode зовут
    /// без пауз, а кодировщик дольше 2 с ничего не принимает и не выдаёт — см. StallWatch).
    /// Дальше Encode ничего не делает (не бросает и не ждёт) — кодировщик нужно пересоздать.
    /// (Свойство не называется Failed: в C# у свойства и события не может быть одного имени.)
    /// </summary>
    public bool HasFailed => _failed;

    /// <summary>Сообщение об отказе (причина текстом). Приходит один раз, из пула потоков.</summary>
    public event Action<string>? Failed;

    /// <summary>Какие настройки ICodecAPI кодировщик принял, а какие нет (для лога и отчёта).</summary>
    internal string SettingsReport { get; private set; } = "";

    /// <summary>Диагностика: сколько раз SPS/PPS дописаны из типа (не было в потоке) и сколько AUD убрано.</summary>
    internal int HeadersPrepended { get; private set; }
    internal int AudsRemoved { get; private set; }

    readonly ID3D11Device _device;
    readonly IMFTransform _mft;
    readonly IMFActivate? _activate;           // «фабрика» аппаратного MFT — её надо закрыть в конце
    readonly IntPtr _codecApi;                 // ICodecAPI (сырой COM-указатель, у Vortice его нет)
    readonly CodecSetValue? _setValue;
    readonly ProcessOutputFn _processOutput;
    readonly int _fps;
    readonly long _frameDuration;              // длительность кадра в единицах 100 нс
    readonly object _mftLock = new();          // ProcessInput/ProcessOutput/SetValue — по одному за раз
    volatile bool _failed;
    int _failedFlag;                           // для Interlocked: Failed сообщается ровно один раз
    // Сторож зависания: отказ, только если Encode зовут без пауз, а кодировщик дольше 2 с ничего не просит,
    // не принимает и не выдаёт. Пауза между вызовами больше 2 с (статичный экран) начинает отсчёт заново.
    readonly StallWatch _stall = new(StallTimeoutMs, gapResetMs: StallTimeoutMs);
    volatile bool _disposed;                   // volatile: читается из потока событий без блокировки
    bool _pendingKey;                          // нужен ключевой кадр, но кадр с просьбой был пропущен
    byte[] _sequenceHeader = Array.Empty<byte>(); // SPS+PPS из выходного типа (если MFT не кладёт их в поток)
    bool _sequenceHeaderLoaded;
    int _dropped;
    int _inputFailStreak;                      // ошибок ProcessInput подряд (только поток Encode, под _mftLock)
    long _inputFailSinceMs;                    // когда началась эта серия ошибок

    /// <summary>Для тестов: вместо настоящего ProcessInput бросить это исключение (null — работать как обычно).</summary>
    internal Exception? InjectProcessInputError { get; set; }
    /// <summary>Для тестов: ProcessOutput в программном режиме «всегда» отвечает MF_E_TRANSFORM_STREAM_CHANGE.</summary>
    internal bool InjectEndlessStreamChange { get; set; }
    /// <summary>Для тестов: сколько смен типа подряд было в последнем заборе выхода (программный режим).</summary>
    internal int StreamChangeRetries { get; private set; }

    // --- Аппаратный режим ---
    readonly IMFDXGIDeviceManager? _manager;
    readonly IMFMediaEventGenerator? _events;
    readonly Thread? _eventThread;
    readonly SemaphoreSlim _needInput = new(0); // сколько раз кодировщик попросил кадр
    readonly ID3D11Texture2D[] _poolTextures = Array.Empty<ID3D11Texture2D>();
    readonly IMFSample[] _poolSamples = Array.Empty<IMFSample>();
    int _poolNext;
    // Кадры «в работе»: время кадра и момент отправки. Слот свободен, когда кодировщик выдал кадр с
    // тем же или более поздним временем (кадры выходят по порядку — B-кадров нет).
    readonly Queue<(long time, long submittedMs)> _inFlight = new();

    // --- Программный режим ---
    readonly ID3D11Texture2D? _staging;        // текстура, которую процессор может читать
    ID3D11Texture2D? _softInput;               // своя NV12-текстура для EncodeWith (создаётся при первом вызове)
    readonly bool _providesSamples;            // MFT сам выделяет выходные буферы
    readonly IMFSample? _outSample;            // наш выходной буфер (если MFT их не выделяет)
    readonly IMFMediaBuffer? _outBuffer;

    // ======================================================================================

    /// <summary>
    /// Создаёт кодировщик. Auto: перебирает аппаратные MFT (лучшие первыми), при любой ошибке — следующий,
    /// в конце — программный Microsoft. Размеры округляются вниз до чётных.
    /// </summary>
    public static H264Encoder Create(ID3D11Device device, int width, int height, int fps, int mbps, EncoderKind kind)
    {
        if (width < 2 || height < 2) throw new ArgumentOutOfRangeException(nameof(width), "размер кадра слишком мал");
        if (fps < 1) throw new ArgumentOutOfRangeException(nameof(fps));
        if (mbps < 1) throw new ArgumentOutOfRangeException(nameof(mbps));
        EnsureMediaFoundation();
        int w = width & ~1, h = height & ~1;

        if (kind == EncoderKind.Auto)
        {
            var list = EnumerateHardware(device);
            try
            {
                foreach (var activate in list)
                {
                    string name = ReadFriendlyName(activate);
                    try
                    {
                        // Своя ссылка на фабрику: ссылки из списка освобождаются в finally ниже.
                        var own = activate.QueryInterface<IMFActivate>();
                        IMFTransform mft;
                        try { mft = own.ActivateObject<IMFTransform>(); }
                        catch
                        {
                            try { own.ShutdownObject(); } catch { }
                            own.Dispose();
                            throw;
                        }
                        // При ошибке конструктор сам освобождает и MFT, и фабрику (ReleaseAll) — здесь не трогаем.
                        return new H264Encoder(device, mft, own, name, hardware: true, w, h, fps, mbps);
                    }
                    catch (Exception e)
                    {
                        Log.Write($"кодировщик: «{name}» не подошёл: {e.Message}");
                    }
                }
            }
            finally
            {
                foreach (var a in list) a.Dispose();
            }
            Log.Write("кодировщик: аппаратного H.264 нет — беру программный (процессор)");
        }

        int hr = CoCreateInstance(MsH264EncoderClsid, IntPtr.Zero, 1 /*CLSCTX_INPROC_SERVER*/, TransformIid, out var ptr);
        Marshal.ThrowExceptionForHR(hr);
        return new H264Encoder(device, new IMFTransform(ptr), null, "Microsoft H264 Video Encoder MFT", hardware: false, w, h, fps, mbps);
    }

    /// <summary>
    /// Аппаратные H.264-кодировщики (NV12 → H.264), лучшие первыми. Сначала — только той видеокарты, на которой
    /// наше D3D-устройство (MFTEnum2 + MFT_ENUM_ADAPTER_LUID): кодировщик чужой видеокарты (например, встроенной
    /// в процессор, когда монитор на дискретной) не может читать наши текстуры, создался бы, но отказывал бы.
    /// MFTEnum2 нет (Windows старше 10 1703) или он не сработал — старый способ MFTEnumEx (все видеокарты).
    /// Каждый элемент списка — своя ссылка; освобождает вызывающий.
    /// </summary>
    static List<IMFActivate> EnumerateHardware(ID3D11Device device)
    {
        var input = new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = VideoFormatGuids.NV12 };
        var output = new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = VideoFormatGuids.H264 };
        var result = new List<IMFActivate>();

        try
        {
            // LUID — «номер» видеокарты в этом сеансе Windows (8 байт). Берём его у адаптера нашего устройства.
            byte[] luid = new byte[8];
            using (var dxgi = device.QueryInterface<IDXGIDevice>())
            {
                dxgi.GetAdapter(out var adapter).CheckError();
                using (adapter)
                {
                    var id = adapter!.Description.Luid;
                    MemoryMarshal.Write(luid, in id);
                }
            }
            using var attrs = MediaFactory.MFCreateAttributes(1);
            attrs.SetBlob(MftEnumAdapterLuid, luid);
            MediaFactory.MFTEnum2(TransformCategoryGuids.VideoEncoder, MftEnumHardware | MftEnumSortAndFilter,
                                  input, output, attrs, out IntPtr array, out uint count); // ошибка → исключение
            try
            {
                // Массив указателей IMFActivate*, выделенный CoTaskMemAlloc: каждую ссылку забирает своя обёртка,
                // сам массив освобождаем здесь.
                for (int i = 0; i < count; i++)
                    result.Add(new IMFActivate(Marshal.ReadIntPtr(array, i * IntPtr.Size)));
            }
            finally { if (array != IntPtr.Zero) Marshal.FreeCoTaskMem(array); }
            Log.Write($"кодировщик: аппаратных H.264 на видеокарте устройства (LUID 0x{BitConverter.ToInt64(luid):X}): {count}");
            return result;
        }
        catch (Exception e)
        {
            foreach (var a in result) a.Dispose();
            result.Clear();
            Log.Write($"кодировщик: поиск по видеокарте (MFTEnum2) не удался ({e.Message}) — ищу на всех видеокартах (MFTEnumEx)");
        }

        try
        {
            using var list = MediaFactory.MFTEnumEx(TransformCategoryGuids.VideoEncoder, MftEnumHardware | MftEnumSortAndFilter, input, output);
            foreach (var a in list) result.Add(a.QueryInterface<IMFActivate>()); // своя ссылка: коллекция освободит свои
        }
        catch (Exception e) { Log.Write($"кодировщик: поиск аппаратных H.264 не удался: {e.Message}"); }
        return result;
    }

    H264Encoder(ID3D11Device device, IMFTransform mft, IMFActivate? activate, string name, bool hardware,
                int width, int height, int fps, int mbps)
    {
        _device = device;
        _mft = mft;
        _activate = activate;
        Name = name;
        IsHardware = hardware;
        Width = width;
        Height = height;
        _fps = fps;
        _frameDuration = 10_000_000L / fps;
        _processOutput = GetVtableFn<ProcessOutputFn>(mft.NativePointer, 25); // IMFTransform::ProcessOutput

        try
        {
            using var attrs = mft.Attributes;
            if (hardware)
            {
                // Асинхронный MFT заблокирован, пока его явно не «разблокировать» (защита от старых программ).
                if (!attrs.GetUInt32(TransformAttributeKeys.TransformAsync, out var isAsync).Success || isAsync == 0)
                    throw new InvalidOperationException("MFT не асинхронный — такой аппаратный путь не поддерживаем");
                attrs.Set(TransformAttributeKeys.TransformAsyncUnlock, 1u).CheckError();

                // Умеет ли он принимать текстуры D3D11 напрямую.
                if (!attrs.GetUInt32(TransformAttributeKeys.D3D11Aware, out var aware).Success || aware == 0)
                    throw new InvalidOperationException("MFT не принимает текстуры D3D11");

                // Менеджер устройства — «пропуск» кодировщика к нашему D3D11-устройству (то же, где кадры).
                _manager = MediaFactory.MFCreateDXGIDeviceManager();
                _manager.ResetDevice(device).CheckError();
                mft.ProcessMessage(TMessageType.MessageSetD3DManager, (UIntPtr)(ulong)_manager.NativePointer);
            }
            attrs.Set(AVLowLatencyMode, 1u); // MF_LOW_LATENCY (тот же GUID) — пожелание, ошибку не проверяем

            // ICodecAPI — настройки кодировщика. Ставим ДО типов: часть кодировщиков читает их при SetOutputType.
            if (Marshal.QueryInterface(mft.NativePointer, CodecApiIid, out _codecApi) >= 0 && _codecApi != IntPtr.Zero)
                _setValue = GetVtableFn<CodecSetValue>(_codecApi, 9); // ICodecAPI::SetValue
            ApplyCodecSettings(mbps);

            SetTypes(mbps);

            var info = mft.GetOutputStreamInfo(0);
            _providesSamples = (info.Flags & ((int)OutputStreamInfoFlags.OutputStreamProvidesSamples | (int)OutputStreamInfoFlags.OutputStreamCanProvideSamples)) != 0;
            if (!_providesSamples)
            {
                // Буфер под один сжатый кадр; размер подсказывает сам MFT (запас — размер несжатого кадра).
                int size = Math.Max(info.Size, width * height * 3 / 2);
                _outBuffer = MediaFactory.MFCreateMemoryBuffer(size);
                _outSample = MediaFactory.MFCreateSample();
                _outSample.AddBuffer(_outBuffer);
            }

            if (hardware)
            {
                (_poolTextures, _poolSamples) = CreatePool(device, width, height);
                _events = mft.QueryInterface<IMFMediaEventGenerator>();
            }
            else
            {
                _staging = device.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)width,
                    Height = (uint)height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.NV12,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Staging,
                    CPUAccessFlags = CpuAccessFlags.Read,
                });
            }

            mft.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
            mft.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);

            if (hardware)
            {
                _eventThread = new Thread(EventLoop) { IsBackground = true, Name = "SideDeck H264 events" };
                _eventThread.Start();
            }
            Log.Write($"кодировщик: {Name} ({(IsHardware ? "аппаратный" : "программный")}), {Width}×{Height}, {fps} к/с, {mbps} Мбит/с; {SettingsReport}");
        }
        catch
        {
            ReleaseAll();
            throw;
        }
    }

    // ===== Настройка =====

    void ApplyCodecSettings(int mbps)
    {
        var ok = new List<string>();
        var refused = new List<string>();
        void Try(string label, Guid api, uint value, ushort vt = VT_UI4)
        {
            int hr = SetCodecValue(api, value, vt);
            if (hr < 0 && vt == VT_BOOL) hr = SetCodecValue(api, value, VT_UI4); // некоторые ждут число, а не BOOL
            if (hr >= 0) ok.Add(label); else refused.Add($"{label} (0x{hr:X8})");
        }

        if (_setValue == null)
        {
            SettingsReport = "ICodecAPI нет — настройки по умолчанию, битрейт только через тип";
            return;
        }
        Try("LowLatency", AVLowLatencyMode, 1, VT_BOOL);                 // без задержки на «подумать» над кадрами
        Try("CBR", AVEncCommonRateControlMode, RateControlCbr);         // постоянный битрейт — ровный поток по сети
        Try("MeanBitRate", AVEncCommonMeanBitRate, (uint)(mbps * 1_000_000));
        Try("GOP", AVEncMPVGOPSize, (uint)(_fps * 2));                   // ключевой кадр раз в 2 с
        Try("BFrames=0", AVEncMPVDefaultBPictureCount, 0);               // B-кадры = задержка, не нужны
        Try("QualityVsSpeed=0", AVEncCommonQualityVsSpeed, 0);           // 0 = максимум скорости, меньше работы GPU
        SettingsReport = $"ICodecAPI принято: {string.Join(", ", ok)}" + (refused.Count > 0 ? $"; отказ: {string.Join(", ", refused)}" : "");
    }

    void SetTypes(int mbps)
    {
        ulong size = ((ulong)(uint)Width << 32) | (uint)Height;   // MF пакует «ширина:высота» в одно 64-битное число
        ulong rate = ((ulong)(uint)_fps << 32) | 1u;              // и частоту — как дробь fps/1
        ulong par = (1UL << 32) | 1u;                             // квадратные пиксели

        // Сначала выходной тип (H.264), потом входной (NV12) — так требуют кодировщики.
        Exception? last = null;
        bool outputSet = false;
        foreach (var profile in new[] { ProfileConstrainedBase, ProfileBase, ProfileMain })
        {
            using var output = MediaFactory.MFCreateMediaType();
            output.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
            output.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.H264);
            output.Set(MediaTypeAttributeKeys.AvgBitrate, (uint)(mbps * 1_000_000));
            output.Set(MediaTypeAttributeKeys.FrameSize, size);
            output.Set(MediaTypeAttributeKeys.FrameRate, rate);
            output.Set(MediaTypeAttributeKeys.PixelAspectRatio, par);
            output.Set(MediaTypeAttributeKeys.InterlaceMode, 2u);       // MFVideoInterlace_Progressive
            output.Set(MediaTypeAttributeKeys.Mpeg2Profile, profile);
            output.Set(MediaTypeAttributeKeys.YuvMatrix, 1u);           // BT.709 — как делает Nv12Converter
            output.Set(MediaTypeAttributeKeys.VideoNominalRange, 2u);   // 16–235
            try
            {
                _mft.SetOutputType(0, output, 0);
                outputSet = true;
                SettingsReport += $"; профиль {ProfileName(profile)}";
                break;
            }
            catch (Exception e) { last = e; }
        }
        if (!outputSet) throw new InvalidOperationException($"кодировщик не принял выходной тип H.264: {last?.Message}", last);

        using var input = MediaFactory.MFCreateMediaType();
        input.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
        input.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.NV12);
        input.Set(MediaTypeAttributeKeys.FrameSize, size);
        input.Set(MediaTypeAttributeKeys.FrameRate, rate);
        input.Set(MediaTypeAttributeKeys.PixelAspectRatio, par);
        input.Set(MediaTypeAttributeKeys.InterlaceMode, 2u);
        input.Set(MediaTypeAttributeKeys.YuvMatrix, 1u);
        input.Set(MediaTypeAttributeKeys.VideoNominalRange, 2u);
        _mft.SetInputType(0, input, 0);
    }

    static string ProfileName(uint p) => p switch { ProfileConstrainedBase => "Constrained Baseline", ProfileBase => "Baseline", ProfileMain => "Main", _ => p.ToString() };

    /// <summary>Свои NV12-текстуры + готовые IMFSample над ними. Создаются один раз, потом только переиспользуются.</summary>
    static (ID3D11Texture2D[], IMFSample[]) CreatePool(ID3D11Device device, int width, int height)
    {
        var textures = new ID3D11Texture2D[PoolSize];
        var samples = new IMFSample[PoolSize];
        for (int i = 0; i < PoolSize; i++)
        {
            textures[i] = device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.NV12,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            });
            // Буфер MF «поверх» текстуры видеокарты: данные никуда не копируются.
            using var buffer = MediaFactory.MFCreateDXGISurfaceBuffer(typeof(ID3D11Texture2D).GUID, textures[i], 0, false);
            // Некоторые кодировщики проверяют длину данных в буфере — ставим полный размер кадра.
            using (var b2 = buffer.QueryInterfaceOrNull<IMF2DBuffer>())
                buffer.CurrentLength = b2?.ContiguousLength ?? width * height * 3 / 2;
            samples[i] = MediaFactory.MFCreateSample();
            samples[i].AddBuffer(buffer);
        }
        return (textures, samples);
    }

    // ===== Кодирование =====

    /// <summary>
    /// Отдать кадр кодировщику. nv12 — текстура того же устройства и размера Width×Height
    /// (обычно результат Nv12Converter.Convert). time100ns — время кадра (растущее), forceKey — сделать
    /// этот кадр ключевым (с SPS/PPS). Не блокирует дольше одного кадрового интервала (аппаратный режим).
    /// </summary>
    public void Encode(ID3D11Texture2D nv12, long time100ns, bool forceKey)
    {
        if (_disposed || _failed) return; // после отказа — молча ничего (конвейер узнал по Failed)
        if (forceKey) _pendingKey = true;
        if (IsHardware)
        {
            // Копия на видеокарте в свою текстуру: Nv12Converter перезапишет свою на следующем кадре,
            // а кодировщик может читать кадр позже (он асинхронный).
            EncodeHardware(slot => { _device.ImmediateContext.CopyResource(slot, nv12); return true; }, time100ns);
        }
        else EncodeSoftware(nv12, time100ns);
    }

    /// <summary>
    /// Как Encode, но кадр NV12 пишет сам вызывающий — функция fill получает свободную NV12-текстуру
    /// кодировщика (Width×Height, RenderTarget) и заполняет её (обычно Nv12Converter.Convert(bgra, target)).
    /// Экономия видеокарты: нет копии «NV12 конвертера → текстура кодировщика».
    ///
    /// fill зовётся только когда кодировщик действительно готов принять кадр, — значит, конвертация не
    /// тратится на кадры, которые всё равно были бы пропущены. fill вернул false (кадра нет) — ничего не
    /// подаётся. Возвращает true, если кадр подан кодировщику.
    /// Исключение из fill выходит наружу (это ошибка захвата/конвертации, а не кодировщика); состояние
    /// кодировщика при этом не портится. Звать из того же единственного потока, что и Encode.
    /// </summary>
    internal bool EncodeWith(Func<ID3D11Texture2D, bool> fill, long time100ns, bool forceKey)
    {
        if (_disposed || _failed) return false;
        if (forceKey) _pendingKey = true;
        if (IsHardware) return EncodeHardware(fill, time100ns);

        // Программный режим всё равно копирует кадр в оперативную память (через staging) — заполняем
        // свою NV12-текстуру и кодируем её обычным путём.
        _softInput ??= _device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)Width,
            Height = (uint)Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.NV12,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget,
        });
        if (!fill(_softInput)) return false;
        EncodeSoftware(_softInput, time100ns);
        return !_failed;
    }

    bool EncodeHardware(Func<ID3D11Texture2D, bool> fill, long time)
    {
        _stall.Call(Environment.TickCount64);

        // 1) Есть ли свободная текстура? Если кодировщик держит PoolSize кадров — он не успевает, пропускаем.
        //    Учёт кадров в работе никогда не сбрасываем: текстуру, которую кодировщик, может быть, ещё читает,
        //    перезаписывать нельзя — слот освобождает только настоящий выход.
        int busy;
        lock (_inFlight) busy = _inFlight.Count;
        if (busy >= PoolSize) { Unserved($"все {PoolSize} текстур заняты, выходов нет"); return false; }

        // 2) Просил ли кодировщик кадр? Ждём просьбу не дольше одного кадра.
        int waitMs = Math.Max(1, 1000 / _fps);
        if (!_needInput.Wait(waitMs)) { Unserved($"кодировщик не просит кадры (в работе {busy})"); return false; }

        lock (_mftLock)
        {
            if (_disposed) return false;
            int slot = _poolNext;

            // 3) Заполнить свободную текстуру. Не заполнили (нет кадра / ошибка) — просьбу кодировщика
            //    возвращаем, а номер слота НЕ сдвигаем: слоты идут строго по кругу в порядке подачи,
            //    и пропуск номера сломал бы учёт «какие текстуры ещё у кодировщика».
            bool filled;
            try { filled = fill(_poolTextures[slot]); }
            catch { _needInput.Release(); throw; }
            if (!filled) { _needInput.Release(); return false; }
            _poolNext = (_poolNext + 1) % PoolSize;

            var sample = _poolSamples[slot];
            sample.SampleTime = time;
            sample.SampleDuration = _frameDuration;
            if (_pendingKey) ForceKeyFrame();

            lock (_inFlight) _inFlight.Enqueue((time, Environment.TickCount64));
            try
            {
                ProcessInputChecked(sample);
                _stall.Progress(Environment.TickCount64); // кадр принят
                InputOk();
                return true;
            }
            catch (Exception e)
            {
                // Кадр не принят — просьба кодировщика всё ещё в силе, возвращаем её.
                lock (_inFlight) RemoveLast(_inFlight);
                _poolNext = slot; // слот так и не ушёл кодировщику — следующий кадр займёт его же
                _needInput.Release();
                InputFailed(e); // много раз подряд — отказ (Failed); лог — только первая ошибка серии
                return false;
            }
        }
    }

    void EncodeSoftware(ID3D11Texture2D nv12, long time)
    {
        var outputs = new List<(byte[], bool)>();
        try { EncodeSoftwareLocked(nv12, time, outputs); }
        catch (Exception e)
        {
            // Ошибка копирования/ProcessOutput (например, потеряно устройство D3D) — отказ, а не исключение
            // наружу: конвейер узнаёт об этом по Failed, как и в аппаратном режиме.
            Fail($"программный кодировщик: {e.Message}");
            return;
        }
        foreach (var (data, key) in outputs) RaiseOutput(data, key); // вне блокировки
    }

    void EncodeSoftwareLocked(ID3D11Texture2D nv12, long time, List<(byte[], bool)> outputs)
    {
        lock (_mftLock)
        {
            if (_disposed) return;
            using var sample = MediaFactory.MFCreateSample();
            using (var buffer = MediaFactory.MFCreateMemoryBuffer(Width * Height * 3 / 2))
            {
                CopyToSystemMemory(nv12, buffer);
                sample.AddBuffer(buffer);
            }
            sample.SampleTime = time;
            sample.SampleDuration = _frameDuration;
            if (_pendingKey) ForceKeyFrame();

            bool accepted = false;
            try { ProcessInputChecked(sample); accepted = true; }
            catch (SharpGenException e) when (e.ResultCode.Code == MF_E_NOTACCEPTING)
            {
                // Кодировщик полон — сначала забираем готовое, потом пробуем ещё раз.
                PullAllSync(outputs);
                if (_failed) return;
                try { ProcessInputChecked(sample); accepted = true; }
                catch (Exception e2) { if (InputFailed(e2)) return; Drop(); }
            }
            catch (Exception e) { if (InputFailed(e)) return; Drop(); }
            if (accepted) InputOk();
            if (_failed) return;
            PullAllSync(outputs);
        }
    }

    /// <summary>Программный режим: NV12 с видеокарты → staging → буфер в оперативной памяти (плотно, без отступов).</summary>
    void CopyToSystemMemory(ID3D11Texture2D nv12, IMFMediaBuffer buffer)
    {
        var ctx = _device.ImmediateContext;
        ctx.CopyResource(_staging!, nv12);
        var mapped = ctx.Map(_staging!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None); // ждёт, пока GPU закончит
        try
        {
            buffer.Lock(out var dst, out _, out _);
            try
            {
                int pitch = (int)mapped.RowPitch;
                // Плоскость Y: Height строк по Width байт; сразу за ней в staging — плоскость UV (Height/2 строк).
                MFCopyImage(dst, Width, mapped.DataPointer, pitch, (uint)Width, (uint)Height);
                MFCopyImage(dst + Width * Height, Width, mapped.DataPointer + pitch * Height, pitch, (uint)Width, (uint)(Height / 2));
            }
            finally { buffer.Unlock(); }
            buffer.CurrentLength = Width * Height * 3 / 2;
        }
        finally { ctx.Unmap(_staging!, 0); }
    }

    /// <summary>ProcessInput (с подменой для тестов: InjectProcessInputError).</summary>
    void ProcessInputChecked(IMFSample sample)
    {
        if (InjectProcessInputError is { } injected) throw injected;
        _mft.ProcessInput(0, sample, 0);
    }

    /// <summary>Кадр принят — серия ошибок ProcessInput закончилась.</summary>
    void InputOk() => _inputFailStreak = 0;

    /// <summary>
    /// ProcessInput не принял кадр. Разовая ошибка — просто пропуск кадра. Но если ошибки идут подряд
    /// MaxInputFailures раз или дольше MaxInputFailureMs — кодировщик сломан, отказ (Failed), и конвейер
    /// пересоздаст его (а после повторов — перейдёт на программный). В лог — только первая ошибка серии
    /// (иначе при сломанном кодировщике было бы по строке на каждый кадр, 60 строк в секунду).
    /// true — кодировщик признан отказавшим.
    /// </summary>
    bool InputFailed(Exception e)
    {
        long now = Environment.TickCount64;
        if (_inputFailStreak++ == 0)
        {
            _inputFailSinceMs = now;
            Log.Write($"кодировщик: ProcessInput не принял кадр: {e.Message} (такие же ошибки подряд в лог не пишутся)");
        }
        long lasted = now - _inputFailSinceMs;
        if (_inputFailStreak < MaxInputFailures && lasted < MaxInputFailureMs) return false;
        Fail($"ProcessInput отказывает {_inputFailStreak} раз подряд ({lasted} мс), последняя ошибка: {e.Message}");
        return true;
    }

    void ForceKeyFrame()
    {
        _pendingKey = false;
        int hr = SetCodecValue(AVEncVideoForceKeyFrame, 1, VT_UI4);
        if (hr < 0) Log.Write($"кодировщик: не принял запрос ключевого кадра (0x{hr:X8})");
    }

    /// <summary>Вызов Encode не обслужен: пропуск кадра, а если так длится дольше 2 с без пауз — отказ.</summary>
    void Unserved(string why)
    {
        if (_stall.ShouldFail(Environment.TickCount64)) Fail($"{why} дольше {StallTimeoutMs / 1000} с при непрерывных вызовах");
        else Drop();
    }

    void Drop()
    {
        // Пишем в лог не каждый пропуск, а 1-й, 100-й, 200-й… — чтобы лог не разрастался.
        if (_dropped++ % 100 == 0) Log.Write($"кодировщик: кадр пропущен (кодировщик занят), всего пропусков {_dropped}");
    }

    // ===== Выход =====

    /// <summary>Поток событий аппаратного кодировщика: «дай кадр» → разрешение для Encode; «забери» → ProcessOutput.</summary>
    void EventLoop()
    {
        while (!_disposed && !_failed)
        {
            IMFMediaEvent ev;
            try { ev = _events!.GetEvent(0); } // 0 = ждать события
            catch (SharpGenException e)
            {
                if (e.ResultCode.Code != MF_E_SHUTDOWN && !_disposed) Fail($"поток событий остановлен: {e.Message}");
                return;
            }
            catch (Exception e)
            {
                if (!_disposed) Fail($"поток событий остановлен: {e.Message}");
                return;
            }

            MediaEventTypes type;
            int status;
            using (ev)
            {
                try { type = ev.EventType; status = ev.Status.Code; }
                catch (Exception e) { Fail($"не прочитать событие: {e.Message}"); return; }
            }
            if (!HandleEvent(type, status)) return;
        }
    }

    /// <summary>
    /// Обработка одного события асинхронного MFT. false — дальше события не читать (отказ или закрытие).
    /// Любое исключение здесь — отказ кодировщика (Failed), а не падение процесса: необработанное
    /// исключение в своём потоке убило бы всю программу.
    /// internal — тесты подают сюда «поддельные» события (например MEError).
    /// </summary>
    internal bool HandleEvent(MediaEventTypes type, int status)
    {
        try
        {
            // MEError — фатальная ошибка MFT (потеря устройства, сброс драйвера). Неуспешный Status у любого
            // события — тоже. После такого кодировщик больше не попросит кадр — нужен новый.
            if (type == MediaEventTypes.Error || status < 0)
            {
                Fail($"событие {type} с ошибкой 0x{status:X8}");
                return false;
            }
            switch (type)
            {
                case MediaEventTypes.TransformNeedInput:
                    _stall.Progress(Environment.TickCount64);
                    _needInput.Release();
                    break;
                case MediaEventTypes.TransformHaveOutput:
                    (byte[] data, bool key)? result;
                    lock (_mftLock)
                    {
                        if (_disposed || _failed) return false;
                        result = PullOne(out int hr);
                        if (result == null && hr < 0 && hr != MF_E_TRANSFORM_STREAM_CHANGE && hr != MF_E_TRANSFORM_NEED_MORE_INPUT)
                            Log.Write($"кодировщик: ProcessOutput 0x{hr:X8}");
                    }
                    if (result != null) _stall.Progress(Environment.TickCount64);
                    if (result is { } r) RaiseOutput(r.data, r.key);
                    break;
            }
            return true;
        }
        catch (Exception e)
        {
            Fail($"ошибка при обработке события {type}: {e.Message}");
            return false;
        }
    }

    /// <summary>
    /// Отметить кодировщик отказавшим (один раз): лог + событие Failed. После этого Encode сразу
    /// возвращается, ничего не делая. Конвейер по Failed должен пересоздать кодировщик.
    /// </summary>
    internal void Fail(string reason)
    {
        if (Interlocked.Exchange(ref _failedFlag, 1) != 0) return; // уже отказал — второй раз не сообщаем
        _failed = true;
        Log.Write($"кодировщик: ОТКАЗ «{Name}»: {reason}");
        var handler = Failed;
        if (handler == null) return;
        // Из пула потоков, а не отсюда: Fail зовётся под блокировкой и из потока событий, а обработчик
        // захочет вызвать Dispose (он ждёт поток событий — из самого потока событий это тупик).
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { handler(reason); }
            catch (Exception e) { Log.Write($"кодировщик: ошибка в обработчике Failed: {e.Message}"); }
        });
    }

    void RaiseOutput(byte[] data, bool key)
    {
        try { Output?.Invoke(data, key); }
        catch (Exception e) { Log.Write($"кодировщик: ошибка в обработчике Output: {e.Message}"); }
    }

    /// <summary>
    /// Синхронный режим: забирать, пока кодировщик не скажет «нужен ещё кадр». Смену выходного типа
    /// (MF_E_TRANSFORM_STREAM_CHANGE) терпим не больше MaxStreamChanges раз подряд — дальше отказ,
    /// а не вечный цикл в потоке кодирования.
    /// </summary>
    void PullAllSync(List<(byte[], bool)> outputs)
    {
        int changes = 0;
        while (true)
        {
            int hr;
            (byte[], bool)? r;
            if (InjectEndlessStreamChange) { r = null; hr = MF_E_TRANSFORM_STREAM_CHANGE; } // тест
            else r = PullOne(out hr);
            if (r is { } x) { outputs.Add(x); changes = 0; continue; }
            if (hr == MF_E_TRANSFORM_STREAM_CHANGE)
            {
                if (changes >= MaxStreamChanges)
                {
                    Fail($"смена выходного типа повторяется больше {MaxStreamChanges} раз подряд (MF_E_TRANSFORM_STREAM_CHANGE)");
                    return;
                }
                changes++;
                StreamChangeRetries = changes;
                continue; // тип пересогласован — пробуем снова
            }
            if (hr != MF_E_TRANSFORM_NEED_MORE_INPUT && hr < 0) Log.Write($"кодировщик: ProcessOutput 0x{hr:X8}");
            return;
        }
    }

    /// <summary>Один вызов ProcessOutput (под _mftLock). Возвращает кадр или null (hr — почему).</summary>
    (byte[] data, bool key)? PullOne(out int hr)
    {
        var buf = new MftOutputDataBuffer { StreamId = 0, Sample = _providesSamples ? IntPtr.Zero : _outSample!.NativePointer };
        if (!_providesSamples) _outBuffer!.CurrentLength = 0;

        hr = _processOutput(_mft.NativePointer, 0, 1, ref buf, out _);
        if (buf.Events != IntPtr.Zero) Marshal.Release(buf.Events); // события формата нам не нужны

        if (hr == MF_E_TRANSFORM_STREAM_CHANGE)
        {
            // Кодировщик хочет другой выходной тип (бывает при старте): берём первый предложенный.
            using var t = _mft.GetOutputAvailableType(0, 0);
            _mft.SetOutputType(0, t, 0);
            _sequenceHeaderLoaded = false;
            return null;
        }
        if (hr < 0)
        {
            if (_providesSamples && buf.Sample != IntPtr.Zero) Marshal.Release(buf.Sample);
            return null;
        }
        if (buf.Sample == IntPtr.Zero) return null;

        // Свой буфер не освобождаем; буфер, выделенный кодировщиком, — освобождаем после чтения.
        IMFSample sample = _providesSamples ? new IMFSample(buf.Sample) : _outSample!;
        try { return ReadSample(sample); }
        finally { if (_providesSamples) sample.Dispose(); }
    }

    (byte[] data, bool key) ReadSample(IMFSample sample)
    {
        byte[] data;
        using (var buffer = sample.ConvertToContiguousBuffer())
        {
            buffer.Lock(out var ptr, out _, out int length);
            try
            {
                data = new byte[length];
                Marshal.Copy(ptr, data, 0, length);
            }
            finally { buffer.Unlock(); }
        }

        // Ключевой ли кадр: метка CleanPoint; нет метки — ищем в данных IDR (NAL 5).
        bool key = sample.GetUInt32(SampleAttributeKeys.CleanPoint, out var clean).Success
            ? clean != 0
            : H264Stream.HasNal(data, 5);

        if (!H264Stream.IsAnnexB(data)) data = H264Stream.AvccToAnnexB(data, 4); // длины → стартовые коды
        if (H264Stream.HasNal(data, 9)) { data = RemoveAud(data); AudsRemoved++; }
        if (key && !H264Stream.HasNal(data, 7)) { data = H264Stream.EnsureHeaders(data, SequenceHeader(), true); HeadersPrepended++; }

        // Освобождаем слоты пула: все кадры со временем ≤ времени этого выхода уже закодированы.
        if (IsHardware)
        {
            long time = TryGetTime(sample);
            lock (_inFlight)
            {
                if (time == long.MinValue) { if (_inFlight.Count > 0) _inFlight.Dequeue(); }
                else while (_inFlight.Count > 0 && _inFlight.Peek().time <= time) _inFlight.Dequeue();
            }
        }
        return (data, key);
    }

    static long TryGetTime(IMFSample sample)
    {
        try { return sample.SampleTime; } catch { return long.MinValue; }
    }

    /// <summary>SPS+PPS (Annex-B) из MF_MT_MPEG_SEQUENCE_HEADER выходного типа; пусто, если его нет.</summary>
    byte[] SequenceHeader()
    {
        if (_sequenceHeaderLoaded) return _sequenceHeader;
        _sequenceHeaderLoaded = true;
        try
        {
            using var type = _mft.GetOutputCurrentType(0);
            var blob = type.GetBlob(MediaTypeAttributeKeys.MpegSequenceHeader);
            _sequenceHeader = SequenceHeaderToAnnexB(blob);
        }
        catch (Exception e)
        {
            _sequenceHeader = Array.Empty<byte>();
            Log.Write($"кодировщик: нет SPS/PPS ни в потоке, ни в типе ({e.Message})");
        }
        return _sequenceHeader;
    }

    // ===== Чистая логика (тестируется без видеокарты) =====

    /// <summary>
    /// Заголовок последовательности → Annex-B. Бывает уже Annex-B (тогда как есть) или «avcC»-запись
    /// (как в MP4: версия 1, …, число SPS, [длина 2 байта + SPS]…, число PPS, [длина + PPS]…).
    /// </summary>
    internal static byte[] SequenceHeaderToAnnexB(ReadOnlySpan<byte> blob)
    {
        if (blob.IsEmpty) return Array.Empty<byte>();
        if (H264Stream.IsAnnexB(blob)) return blob.ToArray();
        if (blob[0] != 1 || blob.Length < 7) return H264Stream.AvccToAnnexB(blob, 2); // не avcC — пробуем «длина 2 байта»

        var result = new List<byte>();
        int pos = 5;
        for (int set = 0; set < 2 && pos < blob.Length; set++)
        {
            int count = set == 0 ? blob[pos] & 0x1F : blob[pos];
            pos++;
            for (int i = 0; i < count && pos + 2 <= blob.Length; i++)
            {
                int len = (blob[pos] << 8) | blob[pos + 1];
                pos += 2;
                if (len > blob.Length - pos) return result.ToArray(); // оборвано
                result.AddRange(new byte[] { 0, 0, 0, 1 });
                result.AddRange(blob.Slice(pos, len).ToArray());
                pos += len;
            }
        }
        return result.ToArray();
    }

    /// <summary>Убирает из Annex-B все AUD (NAL 9): их добавляет конвейер, двойные AUD декодеру ни к чему.</summary>
    internal static byte[] RemoveAud(byte[] annexB)
    {
        if (!H264Stream.HasNal(annexB, 9)) return annexB; // частый случай — без копирования

        // Находим начала NAL (позиция стартового кода) и копируем все, кроме типа 9.
        var starts = new List<(int codeStart, int nalStart)>();
        for (int i = 0; i + 3 <= annexB.Length; i++)
        {
            if (annexB[i] == 0 && annexB[i + 1] == 0 && annexB[i + 2] == 1)
            {
                int codeStart = i > 0 && annexB[i - 1] == 0 ? i - 1 : i; // 00 00 00 01 или 00 00 01
                starts.Add((codeStart, i + 3));
                i += 2;
            }
        }
        // Проход 1 — размер результата, проход 2 — копирование кусками (одно выделение памяти на кадр).
        bool IsAud(int n) => starts[n].nalStart < annexB.Length && (annexB[starts[n].nalStart] & 0x1F) == 9;
        int End(int n) => n + 1 < starts.Count ? starts[n + 1].codeStart : annexB.Length;
        int total = 0;
        for (int n = 0; n < starts.Count; n++) if (!IsAud(n)) total += End(n) - starts[n].codeStart;
        var result = new byte[total];
        int w = 0;
        for (int n = 0; n < starts.Count; n++)
        {
            if (IsAud(n)) continue;
            int len = End(n) - starts[n].codeStart;
            Buffer.BlockCopy(annexB, starts[n].codeStart, result, w, len);
            w += len;
        }
        return result;
    }

    static void RemoveLast<T>(Queue<T> queue)
    {
        // У Queue нет «убрать последний» — пересобираем (бывает только при ошибке ProcessInput).
        var items = queue.ToArray();
        queue.Clear();
        for (int i = 0; i < items.Length - 1; i++) queue.Enqueue(items[i]);
    }

    // ===== Освобождение =====

    /// <summary>Сколько поток конвейера ждёт остановку аппаратного MFT (EndOfStream + Shutdown), прежде чем уйти.</summary>
    const int ShutdownTimeoutMs = 500;

    /// <summary>
    /// Кто освобождает ресурсы после остановки MFT (меняется только через Interlocked): 0 — ещё не решено;
    /// 1 — поток остановки успел, освобождает Dispose; 2 — Dispose не дождался, освобождает поток остановки.
    /// </summary>
    int _shutdownState;

    /// <summary>
    /// Остановить и освободить кодировщик. Звать после того, как поток конвейера перестал вызывать Encode
    /// (одновременный Encode из другого потока не поддерживается). Аппаратный: ждём остановку MFT до 0,5 с,
    /// поток событий — до 2 с.
    /// </summary>
    public void Dispose()
    {
        lock (_mftLock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        if (!IsHardware)
        {
            ReleaseAll();
            return;
        }

        // Остановку MFT (она же будит поток событий: после Shutdown GetEvent вернёт MF_E_SHUTDOWN) делаем
        // в отдельном потоке и ждём не дольше ShutdownTimeoutMs. Замечено на AMD (RX 9070 XT), когда видеокарту
        // одновременно используют несколько кодировщиков: IMFShutdown.Shutdown иногда «висит» несколько секунд.
        // Ждать его в потоке конвейера нельзя: конвейер не завершится (Completion), а второй экран не перезапустится.
        // Не успел — поток конвейера уходит, а ресурсы освободит сам поток остановки, когда Shutdown вернётся
        // (освобождать их раньше нельзя: драйвер, возможно, ещё ими пользуется).
        var stopper = new Thread(() =>
        {
            try { _mft.ProcessMessage(TMessageType.MessageNotifyEndOfStream, UIntPtr.Zero); } catch { }
            using (var shutdown = _mft.QueryInterfaceOrNull<IMFShutdown>())
            {
                try { shutdown?.Shutdown(); } catch { }
            }
            // Успели (0 → 1) — освободит Dispose. Dispose уже ушёл (состояние 2) — освобождаем здесь, с опозданием.
            if (Interlocked.CompareExchange(ref _shutdownState, 1, 0) == 2) FinishRelease(late: true);
        }) { IsBackground = true, Name = "SideDeck H264 shutdown" };
        stopper.Start();

        if (!stopper.Join(ShutdownTimeoutMs) && Interlocked.CompareExchange(ref _shutdownState, 2, 0) == 0)
        {
            // Не дождались, и поток остановки ещё не закончил: освобождать будет он (состояние 2).
            Log.Write($"кодировщик: «{Name}» останавливается дольше {ShutdownTimeoutMs} мс (драйвер занят) — не жду, освобожу позже");
            return;
        }
        // Поток остановки закончил (состояние 1) — пусть совсем выйдет, и освобождаем здесь.
        stopper.Join();
        FinishRelease(late: false);
    }

    /// <summary>Дождаться поток событий и освободить всё. late — освобождаем из потока остановки, с опозданием.</summary>
    void FinishRelease(bool late)
    {
        if (_eventThread != null && _eventThread != Thread.CurrentThread && !_eventThread.Join(2000))
            Log.Write("кодировщик: поток событий не завершился за 2 с");
        ReleaseAll();
        if (late) Log.Write($"кодировщик: «{Name}» наконец остановлен и освобождён");
    }

    void ReleaseAll()
    {
        _events?.Dispose();
        foreach (var s in _poolSamples) s.Dispose();
        foreach (var t in _poolTextures) t.Dispose();
        _outSample?.Dispose();
        _outBuffer?.Dispose();
        _staging?.Dispose();
        _softInput?.Dispose();
        if (_codecApi != IntPtr.Zero) Marshal.Release(_codecApi);
        _mft.Dispose();
        if (_activate != null)
        {
            try { _activate.ShutdownObject(); } catch { }
            _activate.Dispose();
        }
        _manager?.Dispose();
        // _needInput (SemaphoreSlim) не освобождаем: без AvailableWaitHandle у него нет системных ресурсов,
        // а так случайный поздний Encode/событие не упадёт с ObjectDisposedException.
    }

    // ===== Взаимодействие с COM напрямую (того, чего нет в Vortice) =====

    static readonly object StartupLock = new();
    static bool _mfStarted;

    static void EnsureMediaFoundation()
    {
        lock (StartupLock)
        {
            if (_mfStarted) return;
            MediaFactory.MFStartup(true).CheckError(); // «лёгкий» запуск MF (без сетевых источников); один раз на процесс
            _mfStarted = true;
        }
    }

    static string ReadFriendlyName(IMFActivate activate)
    {
        try { return activate.GetString(TransformAttributeKeys.MftFriendlyNameAttribute); }
        catch { return "аппаратный H.264"; }
    }

    int SetCodecValue(Guid api, uint value, ushort vt)
    {
        if (_setValue == null) return unchecked((int)0x80004001); // E_NOTIMPL
        var v = new Variant24 { Vt = vt, Value = vt == VT_BOOL ? (value != 0 ? 0xFFFFUL : 0) : value }; // VARIANT_TRUE = -1
        lock (_mftLock) return _setValue(_codecApi, ref api, ref v);
    }

    static T GetVtableFn<T>(IntPtr comObject, int index) where T : Delegate
    {
        IntPtr vtable = Marshal.ReadIntPtr(comObject);
        return Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(vtable, index * IntPtr.Size));
    }

    /// <summary>VARIANT (24 байта в 64-битном процессе): тип в начале, значение со смещения 8.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    struct Variant24
    {
        [FieldOffset(0)] public ushort Vt;
        [FieldOffset(8)] public ulong Value;
    }

    /// <summary>MFT_OUTPUT_DATA_BUFFER — описание одного выходного буфера для ProcessOutput.</summary>
    [StructLayout(LayoutKind.Sequential)]
    struct MftOutputDataBuffer
    {
        public uint StreamId;
        public IntPtr Sample;   // IMFSample*
        public uint Status;
        public IntPtr Events;   // IMFCollection*
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int CodecSetValue(IntPtr self, ref Guid api, ref Variant24 value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int ProcessOutputFn(IntPtr self, uint flags, uint count, ref MftOutputDataBuffer buffers, out uint status);

    [DllImport("ole32.dll")]
    static extern int CoCreateInstance(in Guid clsid, IntPtr outer, uint context, in Guid iid, out IntPtr ppv);

    [DllImport("mfplat.dll")]
    static extern int MFCopyImage(IntPtr dest, int destStride, IntPtr src, int srcStride, uint widthInBytes, uint lines);
}
