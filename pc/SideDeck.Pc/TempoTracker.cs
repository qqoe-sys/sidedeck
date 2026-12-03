namespace SideDeck.Pc;

/// <summary>Оценка темпа: bpm (null — темпа нет), уверенность 0..1, фаза (доля, прошедшая с последнего удара) и номер доли 0..3.</summary>
public sealed record TempoEstimate(double? Bpm, double Conf, double Phase, int Beat);

/// <summary>
/// Темп по огибающей начал звуков (onset envelope) + автокорреляция.
/// Не потокобезопасен (зовётся под замком AudioSpectrum); в Push ничего не выделяет — все буферы в конструкторе.
/// </summary>
sealed class TempoTracker
{
    const int Hop = 512;          // шаг огибающей, отсчётов
    const int Win = 1024;         // окно БПФ
    const double EnvSeconds = 8;  // сколько секунд огибающей храним
    const double MinSeconds = 6;  // меньше — темп не оцениваем
    const double MinBpm = 70, MaxBpm = 180;
    const double MinConf = 0.25;  // ниже — считаем, что темпа нет

    readonly double _fps;
    readonly int _bins;           // верхний бин (≈8 кГц), включительно
    readonly float[] _window = new float[Win];
    readonly float[] _recent = new float[Win];   // кольцо последних отсчётов
    readonly float[] _re = new float[Win], _im = new float[Win];
    readonly float[] _prevMag, _mag;
    readonly float[] _env;                       // кольцо огибающей
    readonly float[] _smooth;                    // сглаженная огибающая по порядку времени
    readonly float[] _lin;                       // она же без среднего
    readonly double[] _ac;
    readonly int _lagMin, _lagMax;

    int _recentPos, _sinceHop, _envPos, _envCount;
    bool _havePrev;
    long _framesTotal;

    // Единственное состояние, которое меняет Estimate: счёт долей идёт шаг за шагом от прошлого вызова.
    long _prevBeatFrame;
    int _prevBeat;
    double _lockBpm;
    bool _locked;

    public TempoTracker(int sampleRate)
    {
        _fps = (double)sampleRate / Hop;
        _bins = Math.Clamp((int)(8000.0 * Win / sampleRate), 2, Win / 2 - 1);
        for (int i = 0; i < Win; i++) _window[i] = (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (Win - 1)));
        _prevMag = new float[_bins + 1];
        _mag = new float[_bins + 1];
        int n = (int)(EnvSeconds * _fps);
        _env = new float[n];
        _smooth = new float[n];
        _lin = new float[n];
        _lagMin = Math.Max(2, (int)Math.Ceiling(60 * _fps / MaxBpm)); // границы внутри 70..180
        _lagMax = (int)Math.Floor(60 * _fps / MinBpm);
        _ac = new double[Math.Min(n, 4 * _lagMax + 2)];
    }

    public void Reset()
    {
        Array.Clear(_recent); Array.Clear(_prevMag); Array.Clear(_env);
        _recentPos = _sinceHop = _envPos = _envCount = 0;
        _havePrev = false; _framesTotal = 0;
        _locked = false; _prevBeatFrame = 0; _prevBeat = 0; _lockBpm = 0;
    }

    public void Push(ReadOnlySpan<float> mono)
    {
        foreach (float x in mono)
        {
            _recent[_recentPos] = x;
            _recentPos = (_recentPos + 1) % Win;
            if (++_sinceHop == Hop) { _sinceHop = 0; Frame(); }
        }
    }

    // Один шаг: окно Ханна → БПФ → логарифм спектра → сумма положительных приростов.
    void Frame()
    {
        for (int i = 0; i < Win; i++)
        {
            _re[i] = _recent[(_recentPos + i) % Win] * _window[i]; // _recentPos — самый старый отсчёт
            _im[i] = 0;
        }
        Fft.Forward(_re, _im);
        double onset = 0;
        for (int k = 1; k <= _bins; k++)
        {
            float mag = (float)Math.Log(1 + 100 * Math.Sqrt(_re[k] * _re[k] + _im[k] * _im[k]));
            _mag[k] = mag;
            if (_havePrev) onset += Math.Max(0, mag - _prevMag[k]);
        }
        Array.Copy(_mag, _prevMag, _bins + 1);
        if (_havePrev)
        {
            _env[_envPos] = (float)onset;
            _envPos = (_envPos + 1) % _env.Length;
            if (_envCount < _env.Length) _envCount++;
        }
        _havePrev = true;
        _framesTotal++;
    }

    public TempoEstimate Estimate()
    {
        int n = _envCount;
        if (n < MinSeconds * _fps) return new TempoEstimate(null, 0, 0, 0);

        // Огибающая по порядку времени (самое старое первым) без среднего.
        int start = _envCount == _env.Length ? _envPos : 0;
        // Сглаживаем фильтром [¼, ½, ¼]: начало звука шириной в кадр иначе «промахивается» мимо дробного периода.
        double mean = 0;
        for (int i = 0; i < n; i++)
        {
            float c0 = _env[(start + i) % _env.Length];
            float l0 = i > 0 ? _env[(start + i - 1) % _env.Length] : c0;
            float r0 = i < n - 1 ? _env[(start + i + 1) % _env.Length] : c0;
            float v = 0.25f * l0 + 0.5f * c0 + 0.25f * r0;
            _smooth[i] = v; mean += v;
        }
        mean /= n;
        for (int i = 0; i < n; i++) _lin[i] = _smooth[i] - (float)mean;

        // Смещённая автокорреляция (без деления на число пар): длинные лаги слабее — это отсекает «половинный» темп.
        int maxLag = Math.Min(_ac.Length - 1, n - 1);
        for (int lag = 0; lag <= maxLag; lag++)
        {
            double s = 0;
            for (int i = lag; i < n; i++) s += (double)_lin[i] * _lin[i - lag];
            _ac[lag] = s;
        }
        double ac0 = _ac[0];
        if (ac0 < 1e-9) { Unlock(); return new TempoEstimate(null, 0, 0, 0); }

        int best = -1; double bestScore = double.MinValue;
        for (int lag = _lagMin; lag <= _lagMax && lag + 1 <= maxLag; lag++)
        {
            double score = 0;
            for (int h = 1; h <= 4 && h * lag <= maxLag; h++) score += _ac[h * lag] / h;
            double bpm = 60 * _fps / lag;
            double lg = Math.Log2(bpm / 120);
            score *= Math.Exp(-0.5 * lg * lg); // мягкое предпочтение ~120
            if (score > bestScore) { bestScore = score; best = lag; }
        }
        if (best < 0) { Unlock(); return new TempoEstimate(null, 0, 0, 0); }

        // Уточнение вершины параболой по трём соседним значениям.
        double L = best;
        double a = _ac[best - 1], b = _ac[best], c = _ac[best + 1];
        double den = a - 2 * b + c;
        if (den < 0) L = best + Math.Clamp(0.5 * (a - c) / den, -0.5, 0.5);
        double bpmOut = Math.Clamp(60 * _fps / L, MinBpm, MaxBpm); // после параболы не выходим за 70..180
        double conf = Math.Clamp(_ac[best] / ac0, 0, 1);
        if (conf < MinConf) { Unlock(); return new TempoEstimate(null, conf, 0, 0); }

        // Фаза: на какой сдвиг назад от конца лучше всего ложится «гребёнка» ударов.
        int period = (int)Math.Round(L);
        int bestPhi = 0; double bestSum = double.MinValue;
        for (int phi = 0; phi < period; phi++)
        {
            double s = 0;
            for (int k = 0; ; k++)
            {
                int idx = n - 1 - phi - (int)Math.Round(k * L);
                if (idx < 0) break;
                s += _smooth[idx]; // фаза — по сглаженной огибающей
            }
            if (s > bestSum) { bestSum = s; bestPhi = phi; }
        }
        double phase = bestPhi / L;

        // Номер доли: шаг за шагом от прошлого вызова (ошибка L не копится за десятки ударов).
        long lastBeatFrame = _framesTotal - 1 - bestPhi;
        int beat;
        if (!_locked || Math.Abs(bpmOut - _lockBpm) / _lockBpm > 0.03)
        {
            _locked = true; _lockBpm = bpmOut; beat = 0;
        }
        else
        {
            long steps = (long)Math.Round((lastBeatFrame - _prevBeatFrame) / L);
            beat = (int)((((_prevBeat + steps) % 4) + 4) % 4);
        }
        _prevBeat = beat; _prevBeatFrame = lastBeatFrame;
        return new TempoEstimate(bpmOut, conf, phase, beat);
    }

    void Unlock() { _locked = false; }
}
