using SideDeck.Pc;
using Xunit;

namespace SideDeck.Tests;

public class TempoTrackerTests
{
    // Щелчки: каждые 60/bpm с — 5 мс белого шума (амплитуда 0,8, экспоненциальный спад), между ними тишина.
    static float[] Clicks(double bpm, double seconds, int sr = 48000)
    {
        var s = new float[(int)(seconds * sr)];
        var r = new Random(1);
        double step = 60.0 / bpm;
        int len = (int)(0.005 * sr);
        for (double t = 0; ; t += step)
        {
            int start = (int)Math.Round(t * sr);
            if (start >= s.Length) break;
            for (int i = 0; i < len && start + i < s.Length; i++)
                s[start + i] = (float)((r.NextDouble() * 2 - 1) * 0.8 * Math.Exp(-5.0 * i / len));
        }
        return s;
    }

    // Подаём пачками по 480 отсчётов, как это делает поток захвата.
    static void Feed(TempoTracker t, float[] data)
    {
        for (int i = 0; i < data.Length; i += 480)
            t.Push(data.AsSpan(i, Math.Min(480, data.Length - i)));
    }

    [Theory]
    [InlineData(120)] [InlineData(90)] [InlineData(160)] [InlineData(75)] [InlineData(174)]
    public void Clicks_GiveTheirTempo(double bpm)
    {
        var t = new TempoTracker(48000); Feed(t, Clicks(bpm, 10));
        var e = t.Estimate();
        Assert.NotNull(e.Bpm); Assert.InRange(e.Bpm!.Value, bpm - 1, bpm + 1); // не половинный и не двойной
        Assert.True(e.Conf >= 0.5, $"conf {e.Conf}");
    }

    [Fact]
    public void Clicks_120_PhaseAndBeat()
    {
        // Щелчки каждые 0,5 с до 10,0 с, сигнал кончается на 10,125 с: после последнего щелчка прошла 1/4 доли.
        var t = new TempoTracker(48000); Feed(t, Clicks(120, 10.125));
        var e = t.Estimate();
        Assert.InRange(e.Phase, 0.15, 0.35);
        Assert.InRange(e.Beat, 0, 3);
    }

    [Fact]
    public void Noise_HasNoTempo()
    {
        var r = new Random(2); var n = new float[48000 * 10];
        for (int i = 0; i < n.Length; i++) n[i] = (float)(r.NextDouble() * 2 - 1) * 0.3f;
        var t = new TempoTracker(48000); Feed(t, n); Assert.Null(t.Estimate().Bpm);
    }

    [Fact]
    public void TooShort_HasNoTempo()
    {
        var t = new TempoTracker(48000); Feed(t, Clicks(120, 4)); Assert.Null(t.Estimate().Bpm);
    }

    [Fact]
    public void Beat_CountsFromLock()
    {
        // Темп пойман: beat растёт на 1 за каждую долю (по модулю 4).
        var t = new TempoTracker(48000); var c = Clicks(120, 12);
        Feed(t, c.AsSpan(0, 48000 * 8).ToArray()); int b0 = t.Estimate().Beat;
        Feed(t, c.AsSpan(48000 * 8, 24000).ToArray()); int b1 = t.Estimate().Beat; // +0,5 с = +1 доля
        Assert.Equal((b0 + 1) % 4, b1);
    }

    [Fact]
    public void Reset_ForgetsTempo()
    {
        var t = new TempoTracker(48000); Feed(t, Clicks(120, 10)); t.Reset(); Assert.Null(t.Estimate().Bpm);
    }

    [Theory]
    [InlineData(90)] [InlineData(100)]
    public void Clicks_HalfIntegerPeriod_ConfStaysHigh(double bpm)
    {
        // Период между кадрами огибающей дробный — уверенность не должна падать вдвое.
        var t = new TempoTracker(48000); Feed(t, Clicks(bpm, 10));
        var e = t.Estimate();
        Assert.NotNull(e.Bpm);
        Assert.True(e.Conf >= 0.6, $"conf {e.Conf}");
    }

    [Fact]
    public void Beat_StaysConsistentOverMinutes()
    {
        // 200 с щелчков по 1 с: после захвата номер доли растёт ровно на 2 (две доли за секунду) по модулю 4.
        var t = new TempoTracker(48000); var c = Clicks(120, 200);
        int prev = -1, checks = 0;
        for (int s = 0; s < 200; s++)
        {
            Feed(t, c.AsSpan(s * 48000, 48000).ToArray());
            var e = t.Estimate();
            if (e.Bpm is null) { prev = -1; continue; }
            if (prev >= 0) { Assert.Equal((prev + 2) % 4, e.Beat); checks++; }
            prev = e.Beat;
        }
        Assert.True(checks > 150, $"checks {checks}");
    }
}
