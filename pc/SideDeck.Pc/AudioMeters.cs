namespace SideDeck.Pc;

/// <summary>Стерео-метрики кусочка звука: уровень пика в байт, баланс L/R и ширина образа.</summary>
static class StereoMeter
{
    /// <summary>Порог «клиппинга»: −0,1 дБFS.</summary>
    public const float ClipLevel = 0.98855f;

    /// <summary>Пик (0..1) → байт по дБ-шкале полос: −70 дБ = 0, 0 дБ = 255.</summary>
    public static byte PeakByte(float peakAbs)
    {
        if (peakAbs <= 1e-9f) return 0;
        double v = (20 * Math.Log10(peakAbs) + 70) / 70 * 255;
        return (byte)Math.Clamp(Math.Round(v), 0, 255);
    }

    /// <summary>Баланс (−1 левый … +1 правый) и ширина (0 моно … 1 максимально широко). Тишина → (0, 0).</summary>
    public static (float Balance, float Width) Measure(ReadOnlySpan<float> l, ReadOnlySpan<float> r)
    {
        int n = Math.Min(l.Length, r.Length);
        double sl = 0, sr = 0, sm = 0, ss = 0;
        for (int i = 0; i < n; i++)
        {
            double a = l[i], b = r[i];
            sl += a * a; sr += b * b;
            double m = (a + b) / 2, s = (a - b) / 2; // середина и бока
            sm += m * m; ss += s * s;
        }
        if (sl + sr < 1e-12) return (0, 0);
        double rl = Math.Sqrt(sl / n), rr = Math.Sqrt(sr / n);
        float bal = (float)((rr - rl) / (rr + rl));
        float wid = (float)Math.Clamp(2 * ss / (sm + ss), 0, 1);
        return (bal, wid);
    }
}

/// <summary>
/// Краткосрочная громкость (LUFS, окно 3 с) с K-взвешиванием по BS.1770.
/// Не потокобезопасна (зовётся под замком) и не выделяет память на Push.
/// </summary>
sealed class Loudness
{
    const int RingBlocks = 30; // 30 блоков по 100 мс = 3 с

    /// <summary>Один биквад (прямая форма I) со своим состоянием.</summary>
    struct Biquad
    {
        public double B0, B1, B2, A1, A2, X1, X2, Y1, Y2;
        public double Process(double x)
        {
            double y = B0 * x + B1 * X1 + B2 * X2 - A1 * Y1 - A2 * Y2;
            X2 = X1; X1 = x; Y2 = Y1; Y1 = y;
            return y;
        }
    }

    readonly int _blockLen;
    readonly Biquad[] _shelfCh = new Biquad[2], _hpCh = new Biquad[2]; // [0]=L, [1]=R
    readonly double[] _ring = new double[RingBlocks]; // msL+msR каждого завершённого блока
    int _ringCount, _ringPos;
    double _accL, _accR; // суммы квадратов текущего блока
    int _inBlock;

    public Loudness(int sampleRate)
    {
        _blockLen = Math.Max(1, sampleRate / 10);
        // Коэффициенты считаем по формулам RBJ для любой частоты дискретизации.
        double fs = sampleRate;
        // Полка высоких: +4 дБ от 1500 Гц.
        {
            double A = Math.Pow(10, 4.0 / 40), w0 = 2 * Math.PI * 1500 / fs, c = Math.Cos(w0);
            double al = Math.Sin(w0) / (2 * (1 / Math.Sqrt(2))), sA = 2 * Math.Sqrt(A) * al;
            double b0 = A * ((A + 1) + (A - 1) * c + sA), b1 = -2 * A * ((A - 1) + (A + 1) * c), b2 = A * ((A + 1) + (A - 1) * c - sA);
            double a0 = (A + 1) - (A - 1) * c + sA, a1 = 2 * ((A - 1) - (A + 1) * c), a2 = (A + 1) - (A - 1) * c - sA;
            for (int k = 0; k < 2; k++) _shelfCh[k] = new Biquad { B0 = b0 / a0, B1 = b1 / a0, B2 = b2 / a0, A1 = a1 / a0, A2 = a2 / a0 };
        }
        // Срез низов: 38 Гц, Q = 0,5.
        {
            double w0 = 2 * Math.PI * 38 / fs, c = Math.Cos(w0), al = Math.Sin(w0) / (2 * 0.5);
            double b0 = (1 + c) / 2, b1 = -(1 + c), b2 = (1 + c) / 2, a0 = 1 + al, a1 = -2 * c, a2 = 1 - al;
            for (int k = 0; k < 2; k++) _hpCh[k] = new Biquad { B0 = b0 / a0, B1 = b1 / a0, B2 = b2 / a0, A1 = a1 / a0, A2 = a2 / a0 };
        }
    }

    /// <summary>Добавить пачку отсчётов обоих каналов (длины берутся по меньшему).</summary>
    public void Push(ReadOnlySpan<float> l, ReadOnlySpan<float> r)
    {
        int n = Math.Min(l.Length, r.Length);
        for (int i = 0; i < n; i++)
        {
            double yl = _hpCh[0].Process(_shelfCh[0].Process(l[i]));
            double yr = _hpCh[1].Process(_shelfCh[1].Process(r[i]));
            _accL += yl * yl; _accR += yr * yr;
            if (++_inBlock == _blockLen)
            {
                _ring[_ringPos] = (_accL + _accR) / _blockLen;
                _ringPos = (_ringPos + 1) % RingBlocks;
                if (_ringCount < RingBlocks) _ringCount++;
                _accL = _accR = 0; _inBlock = 0;
            }
        }
    }

    /// <summary>Громкость за последние ≤3 с по завершённым блокам; null — блоков нет или тише −70 LUFS.</summary>
    public double? ShortTermLufs()
    {
        if (_ringCount == 0) return null;
        double sum = 0;
        for (int i = 0; i < _ringCount; i++) sum += _ring[i];
        double mean = sum / _ringCount;
        if (mean <= 0) return null;
        double lufs = -0.691 + 10 * Math.Log10(mean);
        return lufs < -70 ? null : lufs;
    }

    /// <summary>Забыть всё: окно, недобранный блок и память фильтров.</summary>
    public void Reset()
    {
        for (int k = 0; k < 2; k++)
        {
            _shelfCh[k].X1 = _shelfCh[k].X2 = _shelfCh[k].Y1 = _shelfCh[k].Y2 = 0;
            _hpCh[k].X1 = _hpCh[k].X2 = _hpCh[k].Y1 = _hpCh[k].Y2 = 0;
        }
        Array.Clear(_ring);
        _ringCount = _ringPos = _inBlock = 0;
        _accL = _accR = 0;
    }
}
