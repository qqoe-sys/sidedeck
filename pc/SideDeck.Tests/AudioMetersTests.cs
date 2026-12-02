using SideDeck.Pc;
using Xunit;

namespace SideDeck.Tests;

public class AudioMetersTests
{
    // Тот же помощник, что в AudioSpectrumTests: синус нужной частоты и амплитуды.
    static float[] Sine(double hz, int n, int sr = 48000, double amp = 1.0)
    {
        var s = new float[n];
        for (int i = 0; i < n; i++) s[i] = (float)(amp * Math.Sin(2 * Math.PI * hz * i / sr));
        return s;
    }

    [Fact] public void PeakByte_Scale() {
        Assert.Equal(255, StereoMeter.PeakByte(1f));
        Assert.Equal(233, StereoMeter.PeakByte(0.5f));   // −6,02 дБ
        Assert.Equal(0, StereoMeter.PeakByte(0f));
    }
    [Fact] public void LeftOnly_BalanceMinusOne() {
        var (bal, wid) = StereoMeter.Measure(Sine(1000, 4800), new float[4800]);
        Assert.Equal(-1f, bal, 3); Assert.Equal(1f, wid, 3); // L=1·x, R=0 → M=S → ширина 1
    }
    [Fact] public void Mono_BalanceZeroWidthZero() {
        var s = Sine(1000, 4800); var (bal, wid) = StereoMeter.Measure(s, s);
        Assert.Equal(0f, bal, 3); Assert.Equal(0f, wid, 3);
    }
    [Fact] public void Antiphase_WidthOne() {
        var s = Sine(1000, 4800); var (_, wid) = StereoMeter.Measure(s, s.Select(v => -v).ToArray());
        Assert.Equal(1f, wid, 3);
    }
    [Fact] public void Silence_NoNaN() {
        var (bal, wid) = StereoMeter.Measure(new float[2048], new float[2048]);
        Assert.Equal(0f, bal); Assert.Equal(0f, wid);
    }
    [Fact] public void Lufs_SineMinus20_BothChannels() {
        var s = Sine(1000, 48000 * 3, amp: 0.1); var lu = new Loudness(48000);
        for (int i = 0; i < s.Length; i += 480) lu.Push(s.AsSpan(i, 480), s.AsSpan(i, 480));
        Assert.InRange(lu.ShortTermLufs()!.Value, -20.3, -19.7);
    }
    [Fact] public void Lufs_SineMinus20_OneChannel_ThreeDbLower() {
        var s = Sine(1000, 48000 * 3, amp: 0.1); var z = new float[s.Length]; var lu = new Loudness(48000);
        lu.Push(s, z);
        Assert.InRange(lu.ShortTermLufs()!.Value, -23.3, -22.7);
    }
    [Fact] public void Lufs_LowBassWeightedDown() {  // K-фильтр режет 20 Гц: громкость заметно ниже, чем у 1 кГц той же амплитуды
        var lu = new Loudness(48000); var s = Sine(20, 48000 * 3, amp: 0.1); lu.Push(s, s);
        Assert.True(lu.ShortTermLufs()!.Value < -25);
    }
    [Fact] public void Lufs_SilenceOrEmpty_IsNull() {
        var lu = new Loudness(48000); Assert.Null(lu.ShortTermLufs());
        lu.Push(new float[48000], new float[48000]); Assert.Null(lu.ShortTermLufs());
    }
    [Fact] public void Lufs_OldBlocksLeaveWindow() {  // громко 3 с, потом 3 с тишины → окно 3 с видит только тишину
        var lu = new Loudness(48000); var s = Sine(1000, 48000 * 3, amp: 0.5); lu.Push(s, s);
        // 3,1 с, а не 3: хвост K-фильтра звенит в первом блоке тишины, и он должен выйти из кольца.
        lu.Push(new float[48000 * 31 / 10], new float[48000 * 31 / 10]); Assert.Null(lu.ShortTermLufs());
    }
}
