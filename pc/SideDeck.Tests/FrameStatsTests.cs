using SideDeck.Pc;
using Xunit;

namespace SideDeck.Tests;

public class FrameStatsTests
{
    /// <summary>Подать кадры процессу pid с заданными интервалами (мс), начиная с момента start.</summary>
    static double Feed(FrameStats s, int pid, double start, IEnumerable<double> intervals)
    {
        double t = start;
        s.AddPresent(pid, t);
        foreach (var dt in intervals) { t += dt; s.AddPresent(pid, t); }
        return t;
    }

    [Fact]
    public void SteadyHundredFps()
    {
        var s = new FrameStats();
        var end = Feed(s, 1, 0, Enumerable.Repeat(10.0, 300)); // 3 с по 10 мс
        var snap = s.Snapshot(1, end)!;
        Assert.InRange(snap.Fps, 99, 101);
        Assert.InRange(snap.FrameTime, 9.9f, 10.1f);
    }

    [Fact]
    public void OnePercentLowIsAverageOfWorstOnePercent()
    {
        var s = new FrameStats();
        // 990 кадров по 10 мс и 10 «фризов» по 50 мс: худший 1% = 10 кадров по 50 мс → 20 FPS.
        var frames = Enumerable.Repeat(10.0, 990).Concat(Enumerable.Repeat(50.0, 10));
        var end = Feed(s, 1, 0, frames);
        var snap = s.Snapshot(1, end)!;
        Assert.NotNull(snap.Low1);
        Assert.InRange(snap.Low1!.Value, 19.9f, 20.1f);
        Assert.InRange(snap.Low01!.Value, 19.9f, 20.1f); // худший 0,1% (1 кадр) — тоже 50 мс
    }

    [Fact]
    public void LowsNeedEnoughFrames()
    {
        var s = new FrameStats();
        var end = Feed(s, 1, 0, Enumerable.Repeat(10.0, 50)); // мало кадров — 1% low считать рано
        var snap = s.Snapshot(1, end)!;
        Assert.Null(snap.Low1);
        Assert.Null(snap.Low01);
    }

    [Fact]
    public void LongPauseIsNotAFrame()
    {
        var s = new FrameStats();
        var t = Feed(s, 1, 0, Enumerable.Repeat(10.0, 200));
        // Свернули игру на 5 с — это не «кадр в 5000 мс», статистику не портим.
        t = Feed(s, 1, t + 5000, Enumerable.Repeat(10.0, 200));
        var snap = s.Snapshot(1, t)!;
        Assert.InRange(snap.Fps, 99, 101);
    }

    [Fact]
    public void NoRecentFramesMeansNoSnapshot()
    {
        var s = new FrameStats();
        var end = Feed(s, 1, 0, Enumerable.Repeat(10.0, 100));
        Assert.Null(s.Snapshot(1, end + 3000)); // игра 3 с не рисует — данных нет
        Assert.Null(s.Snapshot(2, end));        // другой процесс вообще не рисовал
    }

    [Fact]
    public void BusiestProcessWins()
    {
        var s = new FrameStats();
        Feed(s, 1, 0, Enumerable.Repeat(100.0, 10)); // 10 FPS (например, обои)
        var end = Feed(s, 2, 0, Enumerable.Repeat(5.0, 200)); // 200 FPS — игра
        Assert.Equal(2, s.BusiestPid(end));
        Assert.Equal(1, s.BusiestPid(end, pid => pid == 2)); // «не игру» пропускаем
    }

    [Fact]
    public void PercentilesMatchDefinition()
    {   // 1000 кадров: 980 по 10 мс, 20 по 40 мс → 99-й перцентиль = 40 мс → 25 FPS; среднее худших 1% тоже 25
        var s = new FrameStats();
        var iv = Enumerable.Repeat(10.0, 980).Concat(Enumerable.Repeat(40.0, 20));
        var end = Feed(s, 1, 0, iv);
        var snap = s.Snapshot(1, end)!;
        Assert.InRange(snap.P1!.Value, 24.9f, 25.1f);
        Assert.InRange(snap.P01!.Value, 24.9f, 25.1f); // ровно 1000 кадров = порог MinFramesLow01
    }

    [Fact]
    public void PercentileHigherThanAverageOfWorst()
    {   // 980×10, 10×20, 10×100 → среднее худших 1% = 100 мс (10 FPS), 99-й перцентиль = 20 мс (50 FPS)
        var s = new FrameStats();
        var iv = Enumerable.Repeat(10.0, 980).Concat(Enumerable.Repeat(20.0, 10)).Concat(Enumerable.Repeat(100.0, 10));
        var end = Feed(s, 1, 0, iv);
        var snap = s.Snapshot(1, end)!;
        Assert.InRange(snap.Low1!.Value, 9.9f, 10.1f);
        Assert.InRange(snap.P1!.Value, 49.9f, 50.1f);
    }

    [Fact]
    public void PercentilesNeedEnoughFrames()
    {
        var s = new FrameStats();
        var snap = s.Snapshot(1, Feed(s, 1, 0, Enumerable.Repeat(10.0, 50)));
        Assert.Null(snap!.P1);
        Assert.Null(snap.P01);
    }

    [Fact]
    public void SixtyBinsPerSecondAt240Fps()
    {   // 240 FPS ровно 1 с → ≈60 значений, каждое ≈ 4,17
        var s = new FrameStats();
        var end = Feed(s, 1, 0, Enumerable.Repeat(1000.0 / 240, 240));
        var bins = s.TakeGraphBins(1, end);
        Assert.InRange(bins.Length, 59, 61);
        Assert.All(bins.Skip(1), v => Assert.InRange(v, 4.0f, 4.4f));
    }

    [Fact]
    public void EmptyBinGrowsDuringFreeze()
    {   // 60 FPS, затем пауза 200 мс без кадров → последние корзины растут, последняя ≥ 180
        var s = new FrameStats();
        var end = Feed(s, 1, 0, Enumerable.Repeat(1000.0 / 60, 60));
        s.TakeGraphBins(1, end);
        var bins = s.TakeGraphBins(1, end + 200);
        Assert.True(bins.Length >= 10);
        Assert.True(bins[^1] >= 180f, $"последняя корзина {bins[^1]}");
        Assert.True(bins[^1] > bins[^3]);
    }

    [Fact]
    public void NoBinsAfterLongPause()
    {   // пауза 1500 мс → пусто; после новых кадров — снова значения
        var s = new FrameStats();
        var end = Feed(s, 1, 0, Enumerable.Repeat(10.0, 100));
        Assert.Empty(s.TakeGraphBins(1, end + 1500));
        var end2 = Feed(s, 1, end + 1500, Enumerable.Repeat(10.0, 100));
        Assert.NotEmpty(s.TakeGraphBins(1, end2));
    }

    [Fact]
    public void FirstCallStartsFromCurrentBin()
    {   // процесс, которого мы ещё не видели, и повторный запрос в ту же корзину — пусто
        var s = new FrameStats();
        Assert.Empty(s.TakeGraphBins(7, 1000));
        var end = Feed(s, 1, 0, Enumerable.Repeat(10.0, 10));
        s.TakeGraphBins(1, end);
        Assert.Empty(s.TakeGraphBins(1, end));
    }

    [Fact]
    public void BinPeakKeepsWorstFrame()
    {   // в одной корзине (100–116,7 мс) кадры 5 и 12 мс → значение корзины 12
        var s = new FrameStats();
        Feed(s, 1, 96, new[] { 5.0, 12.0 });
        var bins = s.TakeGraphBins(1, 120);
        Assert.Equal(12f, bins[^1]);
    }

    [Fact]
    public void ClosedBinsAreCapped()
    {   // 30 с кадров, график никто не читает → первый запрос отдаёт не больше 600 значений (нет утечки)
        var s = new FrameStats();
        var end = Feed(s, 1, 0, Enumerable.Repeat(1000.0 / 240, 240 * 30));
        var bins = s.TakeGraphBins(1, end);
        Assert.InRange(bins.Length, 1, 600);
    }
}
