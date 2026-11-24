using System.Drawing;
using SideDeck.Pc;
using Xunit;

namespace SideDeck.Tests;

public class VirtualResolutionTests
{
    static VirtualMode Mode(int width, int height, int hz = 60) => new(2560, -40, width, height, hz);

    [Theory]
    [InlineData(2340, 1080)]
    [InlineData(2400, 1080)]
    [InlineData(2560, 1600)]
    public void ExactResolutionUsesCurrentRefreshWhenAvailable(int width, int height)
    {
        var current = Mode(1920, 1080, 120);
        VirtualMode[] modes = [Mode(width, height), Mode(1920, 1200, 120), Mode(width, height, 120), current];
        Assert.Equal(Mode(width, height, 120), VirtualDisplay.RankModes(modes, new Size(width, height), current).First());
    }

    [Fact]
    public void ClosestAspectWinsWhenExactResolutionIsUnavailable()
    {
        var current = Mode(1920, 1080);
        VirtualMode[] modes = [current, Mode(2340, 1080), Mode(2400, 1080), Mode(2560, 1440)];
        Assert.Equal(Mode(2400, 1080), VirtualDisplay.RankModes(modes, new Size(2520, 1140), current).First());
    }

    [Fact]
    public void ClosestSizeWinsForModesWithTheSameAspect()
    {
        var current = Mode(1280, 800);
        VirtualMode[] modes = [current, Mode(1920, 1200), Mode(3840, 2400)];
        Assert.Equal(Mode(1920, 1200), VirtualDisplay.RankModes(modes, new Size(2400, 1500), current).First());
    }

    [Fact]
    public void InvalidCandidatesAreSkippedAndDuplicatesAreCollapsed()
    {
        var valid = Mode(1920, 1200);
        VirtualMode[] modes = [Mode(0, 1200), Mode(1200, 1920), Mode(2301, 1080), valid, valid, Mode(1920, 1200, 0)];
        Assert.Equal(valid, Assert.Single(VirtualDisplay.RankModes(modes, new Size(2400, 1500), valid)));
    }

    [Theory]
    [InlineData(true, null, 2340, 1080, 2340, 1080)]
    [InlineData(true, null, 1080, 2340, 2340, 1080)]
    [InlineData(false, null, 2340, 1080, 0, 0)]
    [InlineData(true, 0, 2340, 1080, 0, 0)]
    [InlineData(true, null, 0, 0, 0, 0)]
    public void AdaptiveResolutionHonorsManualSelection(bool auto, int? monitor, int width, int height, int expectedWidth, int expectedHeight)
    {
        var cfg = new AppConfig { ScreenAutoResolution = auto, ScreenMonitor = monitor };
        Size? phone = width > 0 ? new Size(width, height) : null;
        var target = ScreenStreamer.AutoResolutionTarget(cfg, phone);
        Size? expected = expectedWidth == 0 ? null : new Size(expectedWidth, expectedHeight);
        Assert.Equal(expected, target);
    }

    [Fact]
    public void TemporaryModePreservesOriginalResolutionAndCurrentPosition()
    {
        var baseline = Mode(1920, 1080, 60);
        var applied = Mode(2340, 1080, 120);
        var session = new VirtualDisplay.TemporaryMode("virtual", baseline, applied);
        Assert.Equal(baseline with { X = 2700, Y = 0 }, session.Baseline("VIRTUAL", applied with { X = 2700, Y = 0 }));
        Assert.Null(session.Baseline("other", applied));
        Assert.Null(session.Baseline("virtual", applied with { Hz = 144 }));
        Assert.Null(session.Baseline("virtual", applied with { Width = 2400 }));
    }

    // Стандартный список VDD (если человек ставил драйвер сам, без SideDeck) — 16:9 и 4:3, без телефонных режимов.
    static readonly VirtualMode[] StockVdd = [Mode(800, 600), Mode(1366, 768), Mode(1920, 1080), Mode(2560, 1440), Mode(3840, 2160)];

    // Список, который создаёт установщик SideDeck (VddSettingsFile).
    static readonly VirtualMode[] SideDeckVdd =
    [
        Mode(2340, 1080), Mode(2400, 1080), Mode(2408, 1080), Mode(2412, 1080), Mode(2460, 1080), Mode(2640, 1200),
        Mode(1280, 720), Mode(1600, 720), Mode(1920, 1080), Mode(2560, 1440),
        Mode(1920, 1200), Mode(2560, 1600), Mode(1920, 1280), Mode(2048, 1536),
    ];

    [Theory]
    [InlineData(2048, 1536, 2560, 1440)] // планшет 4:3: раньше 800×600
    [InlineData(2560, 1600, 2560, 1440)] // планшет 16:10
    [InlineData(2400, 1080, 1920, 1080)] // обычный телефон 20:9
    [InlineData(3200, 1440, 2560, 1440)] // большой телефон 20:9
    public void StockDriverListGivesUsableDesktop(int pw, int ph, int ew, int eh) =>
        Assert.Equal(Mode(ew, eh), VirtualDisplay.RankModes(StockVdd, new Size(pw, ph), StockVdd[2]).First());

    [Theory]
    [InlineData(2340, 1080, 2340, 1080)] // Galaxy M21 — точное совпадение
    [InlineData(2400, 1080, 2400, 1080)]
    [InlineData(3200, 1440, 2640, 1200)] // нет такого большого — тот же вид 20:9, ближе по размеру
    [InlineData(1600, 720, 1600, 720)]   // бюджетный телефон
    [InlineData(2048, 1536, 2048, 1536)] // iPad-подобный планшет 4:3
    [InlineData(2000, 1200, 1920, 1200)] // планшет 5:3 — ближайший 16:10
    public void SideDeckDriverListMatchesPhones(int pw, int ph, int ew, int eh) =>
        Assert.Equal(Mode(ew, eh), VirtualDisplay.RankModes(SideDeckVdd, new Size(pw, ph), SideDeckVdd[0]).First());
}
