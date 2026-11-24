namespace SideDeck.Pc;

/// <summary>Показатели кадров за последние секунды.</summary>
/// P1 / P01 — FPS на 99-м / 99,9-м перцентиле времени кадра (обычное определение, не «среднее худших»).
public sealed record FpsSnapshot(float Fps, float? Low1, float? Low01, float FrameTime, float? P1, float? P01);

/// <summary>
/// Считает FPS по моментам вывода кадров (Present). Время кадра = промежуток между двумя
/// соседними Present одного процесса (как «MsBetweenPresents» в PresentMon).
///
/// • FPS и время кадра — среднее за последнюю секунду.
/// • 1% low / 0.1% low — средний FPS худших 1% / 0,1% кадров за последние 30 секунд
///   (так «фризы» заметны сильнее, чем при обычном перцентиле).
/// Потокобезопасен: кадры добавляет поток ETW, читает — таймер отправки на телефон.
/// </summary>
public sealed class FrameStats
{
    const double WindowMs = 30_000;   // окно для 1% / 0.1% low
    const double RecentMs = 1_000;    // окно для FPS
    const double MaxFrameMs = 1_000;  // промежуток длиннее — это пауза (свернули игру), а не кадр
    /// <summary>Длина корзины графика: 60 точек в секунду.</summary>
    public const double BinMs = 1000.0 / 60;
    const int MaxClosedBins = 600;    // запас закрытых корзин (10 с): процессы, которых график не читает, не копят память
    const int MaxFillBins = 60;       // пустых корзин подряд — не больше секунды
    const int MinFramesLow1 = 100, MinFramesLow01 = 1_000;

    sealed class Proc
    {
        public double LastPresent = double.NaN;
        public readonly Queue<(double t, float ft)> Frames = new();
        public long CurBin = -1;            // номер открытой корзины (-1 — отсчёт ещё не начат)
        public float CurPeak;               // худший промежуток в открытой корзине (0 — кадров не было)
        public float LastFt;                // последний нормальный промежуток между Present
        public readonly List<float> Closed = new(); // закрытые корзины, ещё не отданные графику
    }

    readonly Dictionary<int, Proc> _procs = new();
    readonly object _gate = new();

    /// <summary>Процесс вывел кадр в момент tMs (миллисекунды, любая монотонная шкала).</summary>
    public void AddPresent(int pid, double tMs)
    {
        lock (_gate)
        {
            if (!_procs.TryGetValue(pid, out var p)) _procs[pid] = p = new Proc();
            var dt = tMs - p.LastPresent;
            var prevPresent = p.LastPresent;
            p.LastPresent = tMs;
            long bin = (long)Math.Floor(tMs / BinMs);
            if (double.IsNaN(dt) || dt <= 0 || dt > MaxFrameMs)
            {   // первый кадр или после паузы: график начинается заново с этой корзины
                p.CurBin = bin; p.CurPeak = 0; p.LastFt = 0; p.Closed.Clear();
                return;
            }
            if (p.CurBin < 0) { p.CurBin = bin; p.CurPeak = 0; }
            CloseBinsBefore(p, bin, prevPresent);
            p.CurPeak = Math.Max(p.CurPeak, (float)dt);
            p.LastFt = (float)dt;
            p.Frames.Enqueue((tMs, (float)dt));
            while (p.Frames.Count > 0 && p.Frames.Peek().t < tMs - WindowMs) p.Frames.Dequeue();
        }
    }

    /// <summary>Показатели процесса на момент nowMs. null — за последнюю секунду он не выводил кадров.</summary>
    public FpsSnapshot? Snapshot(int pid, double nowMs)
    {
        lock (_gate)
        {
            if (!_procs.TryGetValue(pid, out var p) || nowMs - p.LastPresent > RecentMs || p.Frames.Count == 0) return null;
            var recent = p.Frames.Where(f => f.t >= nowMs - RecentMs).Select(f => f.ft).ToList();
            if (recent.Count == 0) return null;
            float avg = recent.Average();
            var all = p.Frames.Select(f => f.ft).OrderByDescending(x => x).ToList(); // от худших к лучшим
            return new FpsSnapshot(
                MathF.Round(1000f / avg, 1),
                all.Count >= MinFramesLow1 ? LowFps(all, 0.01) : null,
                all.Count >= MinFramesLow01 ? LowFps(all, 0.001) : null,
                MathF.Round(avg, 2),
                all.Count >= MinFramesLow1 ? PercentileFps(all, 0.99) : null,
                all.Count >= MinFramesLow01 ? PercentileFps(all, 0.999) : null);
        }
    }

    /// <summary>Средний FPS худшей доли кадров (список уже отсортирован от худших).</summary>
    static float LowFps(List<float> worstFirst, double share)
    {
        int n = Math.Max(1, (int)Math.Ceiling(worstFirst.Count * share));
        return MathF.Round(1000f / worstFirst.Take(n).Average(), 1);
    }

    /// <summary>
    /// FPS на перцентиле q времени кадра (метод «ближайшего ранга»: от лучших — ceil(count·q)-й кадр).
    /// Список отсортирован от худших, поэтому индекс считаем с конца.
    /// </summary>
    static float PercentileFps(List<float> worstFirst, double q)
    {
        int rank = (int)Math.Ceiling(worstFirst.Count * q);          // 1..count, от лучших
        int idx = Math.Clamp(worstFirst.Count - rank, 0, worstFirst.Count - 1);
        return MathF.Round(1000f / worstFirst[idx], 1);
    }

    /// <summary>
    /// Закрыть корзины открытой до target (не включая её). Закрытая корзина = худший промежуток в ней;
    /// пустая — max(последний промежуток, сколько прошло с последнего Present до конца корзины),
    /// так что фриз виден растущим пиком, а не провалом. lastPresent — момент последнего Present до сейчас.
    /// </summary>
    static void CloseBinsBefore(Proc p, long target, double lastPresent)
    {
        if (target - p.CurBin > MaxFillBins) { p.CurBin = target - MaxFillBins; p.CurPeak = 0; } // не больше секунды пустых; пик пропущенной корзины не переносим
        while (p.CurBin < target)
        {
            float v = p.CurPeak > 0
                ? p.CurPeak
                : (float)Math.Max(p.LastFt, (p.CurBin + 1) * BinMs - lastPresent);
            p.Closed.Add(v);
            if (p.Closed.Count > MaxClosedBins) p.Closed.RemoveRange(0, p.Closed.Count - MaxClosedBins);
            p.CurBin++; p.CurPeak = 0;
        }
    }

    /// <summary>
    /// Значения всех корзин по 1/60 с, закрывшихся с прошлого вызова (для графика на телефоне).
    /// Пауза дольше MaxFrameMs — график стоит, отдаём пустой массив. Первый вызов — отсчёт с текущей корзины.
    /// </summary>
    public float[] TakeGraphBins(int pid, double nowMs)
    {
        lock (_gate)
        {
            if (!_procs.TryGetValue(pid, out var p)) return [];
            long target = (long)Math.Floor(nowMs / BinMs);
            if (nowMs - p.LastPresent > MaxFrameMs)
            {   // игра свернута: забываем всё, после новых кадров начнём заново
                p.CurBin = -1; p.CurPeak = 0; p.Closed.Clear();
                return [];
            }
            if (p.CurBin < 0) { p.CurBin = target; p.CurPeak = 0; return []; }
            CloseBinsBefore(p, target, p.LastPresent);
            var res = p.Closed.ToArray();
            p.Closed.Clear();
            return res;
        }
    }

    /// <summary>
    /// Процесс, выводивший больше всех кадров за последнюю секунду. Нужен, когда окно в фокусе само
    /// кадров не выводит (например, в фокусе оверлей или окно Discord поверх игры).
    /// </summary>
    public int? BusiestPid(double nowMs, Func<int, bool>? skip = null)
    {
        lock (_gate)
        {
            int? best = null; int bestCount = 0;
            foreach (var (pid, p) in _procs)
            {
                if (skip?.Invoke(pid) == true) continue; // например, обои Wallpaper Engine
                int c = p.Frames.Count(f => f.t >= nowMs - RecentMs);
                if (c > bestCount) { best = pid; bestCount = c; }
            }
            return best;
        }
    }

    /// <summary>Забыть процессы, которые давно не выводили кадры (закрытые игры).</summary>
    public void Prune(double nowMs)
    {
        lock (_gate)
        {
            foreach (var pid in _procs.Where(kv => nowMs - kv.Value.LastPresent > WindowMs).Select(kv => kv.Key).ToList())
                _procs.Remove(pid);
        }
    }
}
