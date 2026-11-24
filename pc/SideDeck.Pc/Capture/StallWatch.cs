namespace SideDeck.Pc;

/// <summary>
/// Сторож «кодировщик завис». Чистая логика без видеокарты, поэтому её легко проверить тестами.
///
/// Зависанием считаем только одно: Encode зовут без перерывов, а кодировщик ничего не принимает
/// и ничего не выдаёт дольше timeoutMs. Часы голодания запускаются с первого вызова Encode, на котором
/// не было прогресса, а не с последней подачи кадра. Иначе статичный экран давал бы ложный отказ:
/// кадр подан, кодировщик держит его до следующего входа, а Encode не зовут минуту. Первый вызов
/// после такой паузы не должен считаться «уже 60 с без выхода».
///
/// Потокобезопасный: Call/ShouldFail зовёт поток Encode, Progress — поток событий кодировщика.
/// </summary>
internal sealed class StallWatch
{
    readonly long _timeoutMs;
    readonly long _gapResetMs;
    readonly object _gate = new();
    bool _started;
    long _lastCallMs;
    long _sinceMs;   // с какого момента идут вызовы без прогресса (опора отсчёта)

    /// <param name="timeoutMs">Сколько голодания при непрерывных вызовах считать отказом.</param>
    /// <param name="gapResetMs">Если между вызовами Encode прошло больше этого, это пауза конвейера, и отсчёт начинается заново.</param>
    public StallWatch(long timeoutMs, long gapResetMs)
    {
        _timeoutMs = timeoutMs;
        _gapResetMs = gapResetMs;
    }

    public long TimeoutMs => _timeoutMs;

    /// <summary>В начале каждого Encode. После паузы (или самого первого вызова) отсчёт начинается с этого момента.</summary>
    public void Call(long nowMs)
    {
        lock (_gate)
        {
            if (!_started || nowMs - _lastCallMs > _gapResetMs) _sinceMs = nowMs;
            _started = true;
            _lastCallMs = nowMs;
        }
    }

    /// <summary>Кодировщик что-то сделал: попросил кадр, принял кадр или выдал результат.</summary>
    public void Progress(long nowMs)
    {
        lock (_gate) _sinceMs = Math.Max(_sinceMs, nowMs);
    }

    /// <summary>Пора ли признать кодировщик зависшим. Звать на вызове Encode, который не удалось обслужить.</summary>
    public bool ShouldFail(long nowMs)
    {
        lock (_gate) return _started && nowMs - _sinceMs > _timeoutMs;
    }
}
