namespace SideDeck.Pc;

/// <summary>
/// Почему остановился конвейер второго экрана (вид причины; текст — ScreenPipeline.StopReason).
/// По виду ScreenStreamer решает, что делать дальше: перезапустить, перейти на программный кодировщик
/// или закрыть соединение, чтобы телефон переподключился.
/// </summary>
public enum PipelineStopKind
{
    /// <summary>Кодировщик отказывает слишком часто (MEError, зависание, ProcessInput не принимает кадры…).</summary>
    Encoder,
    /// <summary>Захват: монитор пропал, WGC раз за разом не отдаёт кадры, ошибка захвата/конвертации.</summary>
    Capture,
    /// <summary>Видеокарта «потеряна» (сброс драйвера, DeviceRemoved).</summary>
    Gpu,
    /// <summary>Ошибка записи в sink (обычно телефон закрыл соединение).</summary>
    Sink,
    /// <summary>Монитор сменил размер — у телефона устарели {w,h} и область касаний.</summary>
    SizeChanged,
    /// <summary>Конвейер остановили снаружи (Dispose).</summary>
    Disposed,
    /// <summary>Всё остальное (сбой потока кодирования, не удалось пересоздать).</summary>
    Other,
}

/// <summary>
/// Решение «аппаратный кодировщик ненадёжен — дальше только программный». Чистая логика (без видеокарты),
/// поэтому её легко проверить тестами.
///
/// Зачем: H264Encoder.Create переходит на программный кодировщик, только если аппаратный не СОЗДАЛСЯ.
/// А бывает, что он создаётся нормально, но потом раз за разом отказывает во время работы — конвейер
/// останавливается, ScreenStreamer запускает его снова с тем же аппаратным, и так по кругу без картинки.
///
/// Правило: StopsToFallback (2) остановки ПОДРЯД по вине аппаратного кодировщика → переключаемся на
/// программный до конца работы процесса. «По вине кодировщика» — вид Encoder, или конвейер с аппаратным
/// кодировщиком не отправил ни одного кадра и остановился по «непонятной» причине (Gpu/Other).
/// Нормально поработавший конвейер, остановившийся по другой причине, сбрасывает счёт.
/// Захват, телефон, смена размера, Dispose — не вина кодировщика и не считаются никогда.
/// Потокобезопасный: сеансы (телефоны) могут меняться из разных потоков.
/// </summary>
public sealed class HardwareEncoderFallback
{
    /// <summary>Сколько остановок подряд по вине аппаратного кодировщика терпим.</summary>
    public const int StopsToFallback = 2;

    readonly object _gate = new();
    int _streak;
    volatile bool _software;

    /// <summary>Аппаратному кодировщику больше не доверяем — брать сразу программный.</summary>
    public bool UseSoftware => _software;

    /// <summary>
    /// Учесть остановку конвейера. kind — вид причины (null — конвейер не остановился, ничего не делаем),
    /// wasHardware — у него был аппаратный кодировщик, framesSent — сколько кадров он успел отправить.
    /// true — переключились на программный ИМЕННО сейчас (чтобы записать это в лог один раз).
    /// </summary>
    public bool RecordStop(PipelineStopKind? kind, bool wasHardware, long framesSent)
    {
        if (kind is not { } k) return false;
        lock (_gate)
        {
            if (_software) return false; // уже переключились — решение не отменяется
            if (BlamesEncoder(k, wasHardware, framesSent))
            {
                _streak++;
                if (_streak >= StopsToFallback)
                {
                    _software = true;
                    return true;
                }
            }
            else if (framesSent > 0 && wasHardware)
            {
                // Аппаратный кодировщик нормально поработал — прошлые отказы не «подряд».
                _streak = 0;
            }
            return false;
        }
    }

    /// <summary>Виноват ли в остановке аппаратный кодировщик.</summary>
    static bool BlamesEncoder(PipelineStopKind kind, bool wasHardware, long framesSent)
    {
        if (!wasHardware) return false; // программный «на программный» не заменишь
        return kind switch
        {
            PipelineStopKind.Encoder => true,
            // Ни одного кадра и непонятная причина: подозреваем кодировщик (например, драйвер сбрасывается
            // при каждой его попытке). Захват/телефон/размер/Dispose — сюда не попадают.
            PipelineStopKind.Gpu or PipelineStopKind.Other => framesSent == 0,
            _ => false,
        };
    }
}
