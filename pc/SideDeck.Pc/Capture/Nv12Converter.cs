using Vortice.Direct3D11;
using Vortice.DXGI;

namespace SideDeck.Pc;

/// <summary>
/// Перевод кадра BGRA (так отдаёт захват) в NV12 (так хочет кодировщик H.264) — целиком на видеокарте.
///
/// NV12 — формат «яркость отдельно, цвет отдельно»: сначала плоскость Y (яркость, 1 байт на пиксель),
/// затем плоскость UV (цвет, один байт U и один V на квадрат 2×2 пикселя). Он в 2,7 раза меньше BGRA
/// и родной для кодировщиков. Перевод делает ID3D11VideoProcessor — специальный блок видеокарты
/// (тот же, что масштабирует видео в плеерах), без своих шейдеров.
///
/// Выходная NV12-текстура одна и переиспользуется: Convert каждый раз пишет в неё же и возвращает её.
/// Значит, результат действителен только до следующего Convert (кодировщик копирует его к себе).
///
/// Экономия видеокарты: Convert(bgra, target) пишет сразу в чужую NV12-текстуру (например, в свободную
/// текстуру кодировщика) — тогда копия «NV12 конвертера → текстура кодировщика» вообще не нужна.
///
/// Уменьшение (режим «Дублировать»): если выход меньше входа, видеопроцессор масштабирует кадр в том же
/// проходе (Blt): берёт весь входной прямоугольник и рисует его в выходной. Пропорции сохраняет вызывающий
/// (ScreenStreamer.FitInside), поэтому полей внутри видео нет.
/// </summary>
public sealed class Nv12Converter : IDisposable
{
    readonly ID3D11Device _device;
    readonly ID3D11VideoDevice _videoDevice;
    readonly ID3D11VideoContext _videoContext;
    readonly ID3D11VideoProcessorEnumerator _enumerator;
    readonly ID3D11VideoProcessor _processor;
    readonly ID3D11Texture2D _output;
    readonly ID3D11VideoProcessorOutputView _outputView;
    readonly int _width, _height;        // выход (размер видео)
    readonly int _inWidth, _inHeight;    // вход (размер кадра захвата)

    // Входной вид (input view) — «как видеоблок смотрит на текстуру». Создавать его каждый кадр незачем:
    // конвейер обычно подаёт одну и ту же текстуру «последнего кадра». Запоминаем последнюю.
    // Сравниваем по адресу COM-объекта: обёртка Vortice может быть новой, а текстура — та же.
    IntPtr _lastInput;
    ID3D11VideoProcessorInputView? _inputView;
    // Массив из одного «потока» для Blt — заводим один раз, чтобы не выделять память каждый кадр.
    readonly VideoProcessorStream[] _streams = new VideoProcessorStream[1];

    // Выходные виды для чужих текстур (Convert(bgra, target)). Их немного (у кодировщика 4 текстуры),
    // поэтому храним по адресу COM-объекта. Вид держит ссылку на текстуру, так что адрес не «переедет»
    // к другой текстуре, пока вид жив. Больше MaxTargets — значит, текстуры сменились: забываем все.
    const int MaxTargets = 8;
    readonly Dictionary<IntPtr, ID3D11VideoProcessorOutputView> _targetViews = new();

    /// <summary>Размер выхода (NV12, видео).</summary>
    public int Width => _width;
    public int Height => _height;
    /// <summary>Размер входа (BGRA, кадр захвата), чётный. Без масштаба равен выходу.</summary>
    public int InputWidth => _inWidth;
    public int InputHeight => _inHeight;

    /// <summary>Без масштаба: вход и выход одного размера.</summary>
    public Nv12Converter(ID3D11Device device, int width, int height) : this(device, width, height, width, height) { }

    /// <summary>Вход inWidth×inHeight → выход outWidth×outHeight (масштаб делает видеопроцессор).</summary>
    public Nv12Converter(ID3D11Device device, int inWidth, int inHeight, int outWidth, int outHeight)
    {
        if (inWidth < 2 || inHeight < 2 || outWidth < 2 || outHeight < 2)
            throw new ArgumentOutOfRangeException(nameof(inWidth), "размер кадра слишком мал");
        _device = device;
        // NV12 требует чётных размеров (цвет хранится на квадрат 2×2) — округляем вниз, как кодировщик.
        // Вход тоже округляем: нечётный край кадра отрезается (как раньше), а не «размазывается» масштабом.
        _width = outWidth & ~1;
        _height = outHeight & ~1;
        _inWidth = inWidth & ~1;
        _inHeight = inHeight & ~1;

        _videoDevice = device.QueryInterface<ID3D11VideoDevice>();
        _videoContext = device.ImmediateContext.QueryInterface<ID3D11VideoContext>();

        // Описание работы: прогрессивные кадры (не чересстрочные); вход — размер захвата, выход — размер видео.
        // Usage = OptimalSpeed — просим драйвер выбрать самый быстрый путь (экономия видеокарты).
        var content = new VideoProcessorContentDescription
        {
            InputFrameFormat = VideoFrameFormat.Progressive,
            InputFrameRate = new Rational(60, 1),
            InputWidth = (uint)_inWidth,
            InputHeight = (uint)_inHeight,
            OutputFrameRate = new Rational(60, 1),
            OutputWidth = (uint)_width,
            OutputHeight = (uint)_height,
            Usage = VideoUsage.OptimalSpeed,
        };
        _enumerator = _videoDevice.CreateVideoProcessorEnumerator(content);
        _processor = _videoDevice.CreateVideoProcessor(_enumerator, 0);

        // Своя NV12-текстура. RenderTarget — обязательно для выходного вида видеопроцессора.
        _output = device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)_width,
            Height = (uint)_height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.NV12,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget,
        });
        _outputView = _videoDevice.CreateVideoProcessorOutputView(_output, _enumerator, new VideoProcessorOutputViewDescription
        {
            ViewDimension = VideoProcessorOutputViewDimension.Texture2D,
        });

        SetupProcessor();
    }

    /// <summary>Настройки видеопроцессора — один раз: цветовые пространства, без «улучшайзеров».</summary>
    void SetupProcessor()
    {
        // Вход — обычный экран: RGB полного диапазона 0–255. Выход — YCbCr BT.709 «студийного» диапазона
        // 16–235 (стандарт HD-видео; так же сигналим кодировщику, см. H264Encoder) — иначе цвета на телефоне
        // «поплывут» (тёмное станет серым или яркое пережжётся).
        var vc1 = _videoContext.QueryInterfaceOrNull<ID3D11VideoContext1>();
        if (vc1 != null)
        {
            using (vc1)
            {
                vc1.VideoProcessorSetStreamColorSpace1(_processor, 0, ColorSpaceType.RgbFullG22NoneP709);
                vc1.VideoProcessorSetOutputColorSpace1(_processor, ColorSpaceType.YcbcrStudioG22LeftP709);
            }
        }
        else
        {
            // Старый способ (Windows без ID3D11VideoContext1): битовые поля.
            // Usage 0 = воспроизведение, RGB_Range 0 = полный, YCbCr_Matrix 1 = BT.709, Nominal_Range 1 = 16–235.
            _videoContext.VideoProcessorSetStreamColorSpace(_processor, 0, new VideoProcessorColorSpace { RGB_Range = 0 });
            _videoContext.VideoProcessorSetOutputColorSpace(_processor, new VideoProcessorColorSpace { YCbCr_Matrix = 1, Nominal_Range = 1 });
        }

        _videoContext.VideoProcessorSetStreamFrameFormat(_processor, 0, VideoFrameFormat.Progressive);
        // Автообработка — это «улучшения» драйвера (шумодав, резкость и т.п.): лишняя работа видеокарты.
        _videoContext.VideoProcessorSetStreamAutoProcessingMode(_processor, 0, false);
        // Откуда брать (весь вход) и куда рисовать (весь выход). Размеры разные — видеопроцессор масштабирует.
        var src = new Vortice.RawRect(0, 0, _inWidth, _inHeight);
        var dst = new Vortice.RawRect(0, 0, _width, _height);
        _videoContext.VideoProcessorSetStreamSourceRect(_processor, 0, true, src);
        _videoContext.VideoProcessorSetStreamDestRect(_processor, 0, true, dst);
        _videoContext.VideoProcessorSetOutputTargetRect(_processor, true, dst);
    }

    /// <summary>
    /// BGRA → NV12. Работа ставится в очередь видеокарты (не ждём её окончания — следующий, кто
    /// воспользуется текстурой на том же устройстве, D3D сам подождёт). Возвращает свою NV12-текстуру.
    /// Если входная текстура больше выходной, кадр масштабируется под размер выхода (отрезается только нечётный край).
    /// </summary>
    public ID3D11Texture2D Convert(ID3D11Texture2D bgra)
    {
        Blt(bgra, _outputView);
        return _output;
    }

    /// <summary>
    /// BGRA → NV12 прямо в target: NV12-текстура этого же устройства, ровно Width×Height, с флагом RenderTarget
    /// (так создаёт свои текстуры H264Encoder). Своя выходная текстура конвертера при этом не трогается.
    /// </summary>
    public void Convert(ID3D11Texture2D bgra, ID3D11Texture2D target)
    {
        Blt(bgra, TargetView(target));
    }

    ID3D11VideoProcessorOutputView TargetView(ID3D11Texture2D target)
    {
        if (_targetViews.TryGetValue(target.NativePointer, out var view)) return view;

        var d = target.Description;
        if (d.Width != (uint)_width || d.Height != (uint)_height || d.Format != Format.NV12)
            throw new ArgumentException($"целевая текстура {d.Width}×{d.Height} {d.Format}, а нужна {_width}×{_height} NV12", nameof(target));

        if (_targetViews.Count >= MaxTargets) ForgetTargets();
        view = _videoDevice.CreateVideoProcessorOutputView(target, _enumerator, new VideoProcessorOutputViewDescription
        {
            ViewDimension = VideoProcessorOutputViewDimension.Texture2D,
        });
        _targetViews[target.NativePointer] = view;
        return view;
    }

    void ForgetTargets()
    {
        foreach (var v in _targetViews.Values) v.Dispose();
        _targetViews.Clear();
    }

    /// <summary>Сама конвертация: входной вид для bgra (переиспользуется) → видеопроцессор → выходной вид.</summary>
    void Blt(ID3D11Texture2D bgra, ID3D11VideoProcessorOutputView outputView)
    {
        if (bgra.NativePointer != _lastInput || _inputView == null)
        {
            _inputView?.Dispose();
            _inputView = _videoDevice.CreateVideoProcessorInputView(bgra, _enumerator, new VideoProcessorInputViewDescription
            {
                FourCC = 0, // 0 = взять формат из самой текстуры
                ViewDimension = VideoProcessorInputViewDimension.Texture2D,
            });
            _lastInput = bgra.NativePointer; // вид держит ссылку на текстуру — адрес не освободится, пока вид жив
        }

        _streams[0] = new VideoProcessorStream { Enable = true, InputSurface = _inputView };
        _videoContext.VideoProcessorBlt(_processor, outputView, 0, 1, _streams).CheckError();
    }

    public void Dispose()
    {
        ForgetTargets();
        _inputView?.Dispose();
        _outputView.Dispose();
        _output.Dispose();
        _processor.Dispose();
        _enumerator.Dispose();
        _videoContext.Dispose();
        _videoDevice.Dispose();
    }
}
