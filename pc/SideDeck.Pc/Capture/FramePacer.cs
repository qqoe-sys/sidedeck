namespace SideDeck.Pc;

/// <summary>Как часто кодировать кадры второго экрана.</summary>
public enum PacingMode
{
    /// <summary>Только когда экран изменился.</summary>
    Changes,
    /// <summary>Новые кадры + один повтор через 100 мс тишины (чтобы декодер телефона выпустил последний кадр).</summary>
    RepeatOnce,
    /// <summary>Каждый тик 1/fps, даже если картинка не менялась.</summary>
    Constant,
}

/// <summary>
/// Решает «кодировать ли кадр прямо сейчас». Время — TimeSpan с начала сеанса.
/// Во всех режимах кадры идут не чаще fps (минимальный интервал 1/fps между кодированиями).
/// </summary>
public sealed class FramePacer
{
    static readonly TimeSpan RepeatDelay = TimeSpan.FromMilliseconds(100);

    readonly PacingMode _mode;
    readonly TimeSpan _interval;
    TimeSpan? _lastEncode;   // когда кодировали в последний раз
    TimeSpan? _lastNew;      // когда пришёл последний новый кадр
    bool _repeatDone;        // повтор после него уже сделан
    bool _pending;           // новый кадр пришёл, но был отброшен лимитом частоты — кодируем при первой возможности

    public FramePacer(PacingMode mode, int fps)
    {
        _mode = mode;
        _interval = TimeSpan.FromSeconds(1.0 / Math.Max(1, fps));
    }

    public bool ShouldEncode(TimeSpan now, bool hasNewFrame)
    {
        // Новый кадр сбрасывает «повтор уже был» — после него снова положен один повтор.
        if (hasNewFrame) { _lastNew = now; _repeatDone = false; _pending = true; }

        // Слишком рано после прошлого кодирования — ждём, в любом режиме.
        if (_lastEncode is { } last && now - last < _interval) return false;

        bool encode = _mode switch
        {
            PacingMode.Changes => _pending,
            PacingMode.RepeatOnce => _pending || (!_repeatDone && _lastNew is { } n && now - n >= RepeatDelay),
            _ => true, // Constant
        };
        if (!encode) return false;

        if (!_pending) _repeatDone = true; // это был повтор (не новый кадр) — второго не будет
        _pending = false;
        _lastEncode = now;
        return true;
    }
}
