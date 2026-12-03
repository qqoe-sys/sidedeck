using SideDeck.Pc;
using Xunit;

namespace SideDeck.Tests;

public class KeyComboTests
{
    [Fact] public void ParsesCombo() => Assert.Equal(new ushort[] { 0x11, 0x10, (ushort)'M' }, KeyCombo.Parse("ctrl+shift+m"));
    [Fact] public void ParsesFunctionKey() => Assert.Equal(new ushort[] { 0x12, 0x73 }, KeyCombo.Parse("Alt+F4"));
    [Theory]
    [InlineData("")] [InlineData("ctrl+")] [InlineData("ctrl+шифт")] [InlineData("f25")] [InlineData("a+b+c+d+e+f")]
    public void RejectsGarbage(string s) => Assert.Null(KeyCombo.Parse(s));
}

public class TileRulesTests
{
    static Tile T(string type, string value) => new() { Title = "x", Type = type, Value = value };

    [Fact] public void DefaultsAreValid() => Assert.All(new AppConfig().Tiles, t => Assert.Null(TileRules.Validate(t)));
    [Fact] public void BadColor() => Assert.NotNull(TileRules.Validate(new Tile { Title = "x", Color = "red", Value = "a.exe" }));
    [Fact] public void BadMedia() => Assert.NotNull(TileRules.Validate(T("media", "format_c")));
    [Fact] public void BadUrl() => Assert.NotNull(TileRules.Validate(T("url", "просто текст")));
    [Fact] public void GoodUrl() => Assert.Null(TileRules.Validate(T("url", "https://youtube.com")));
    [Fact] public void EmptyRun() => Assert.NotNull(TileRules.Validate(T("run", " ")));
    [Fact] public void UnknownType() => Assert.NotNull(TileRules.Validate(T("shell", "rm")));
}

public class PairingTests
{
    [Fact]
    public void CodeWorksOnceThenChanges()
    {
        var p = new Pairing();
        var code = p.CurrentCode;
        Assert.True(p.TryCode(code));
        Assert.NotEqual(code, p.CurrentCode); // одноразовый
    }

    [Fact]
    public void FiveWrongAttemptsRotateCode()
    {
        var p = new Pairing();
        var code = p.CurrentCode;
        for (int i = 0; i < 5; i++) p.TryCode(code == "000000" ? "111111" : "000000");
        Assert.False(p.TryCode(code)); // старый код после перебора уже не подходит
    }

    [Fact]
    public void CodeExpiresAfter5Minutes()
    {
        var now = DateTime.UtcNow;
        var p = new Pairing(() => now);
        var code = p.CurrentCode;
        now = now.AddMinutes(6);
        Assert.False(p.TryCode(code));
    }

    [Fact] public void TokenIsLong() => Assert.Equal(64, Pairing.NewToken().Length);

    [Fact]
    public void FiveWrongAttemptsLockEvenRightCode()
    {
        var now = DateTime.UtcNow;
        var p = new Pairing(() => now);
        for (int i = 0; i < Pairing.MaxFailures; i++) p.TryCode("abc");
        Assert.True(p.IsLocked);
        Assert.False(p.TryCode(p.CurrentCode)); // во время паузы не пускает даже верный код
        now += Pairing.Lockout + TimeSpan.FromSeconds(1);
        Assert.False(p.IsLocked);
        Assert.True(p.TryCode(p.CurrentCode));
    }

    [Fact]
    public void BruteForceIsSlow()
    {
        // Минута «сети без задержек», попытка каждую 1 мс: проверено не больше 2 пауз × 5 кодов (было — все 60 000).
        var now = DateTime.UtcNow;
        var p = new Pairing(() => now);
        int tried = 0;
        for (int step = 0; step < 60_000; step++)
        {
            if (!p.IsLocked) tried++;
            p.TryCode("000000");
            now += TimeSpan.FromMilliseconds(1);
        }
        Assert.True(tried <= 15, $"проверено кодов за минуту: {tried}");
    }
}

public class DeviceAuthTests
{
    [Fact]
    public void ProofMatchesOnlyItsToken()
    {
        var a = Pairing.NewToken(); var b = Pairing.NewToken();
        var nonce = DeviceAuth.NewNonce();
        Assert.Equal(a, DeviceAuth.Verify([a, b], DeviceAuth.TokenId(a), DeviceAuth.Proof(a, nonce), nonce));
        Assert.Null(DeviceAuth.Verify([b], DeviceAuth.TokenId(a), DeviceAuth.Proof(a, nonce), nonce));
    }

    [Fact]
    public void ProofForOtherNonceIsUseless()
    {
        var t = Pairing.NewToken();
        var stolen = DeviceAuth.Proof(t, "nonce-of-fake-pc");
        Assert.Null(DeviceAuth.Verify([t], DeviceAuth.TokenId(t), stolen, DeviceAuth.NewNonce()));
    }

    // Тот же расчёт делает телефон (DeviceAuth в Connection.kt) — фиксируем формат, чтобы стороны не разошлись.
    [Fact]
    public void KnownVectors()
    {
        Assert.Equal("ba7816bf8f01cfea", DeviceAuth.TokenId("abc"));                     // SHA-256("abc")
        Assert.Equal("9c196e32dc0175f86f4b1cb89289d6619de6bee699e4c378e68309ed97a1a6ab",  // HMAC-SHA256("key", "abc")
            DeviceAuth.Proof("key", "abc"));
    }

    [Theory]
    [InlineData("https://evil.example", true)] [InlineData("null", true)] [InlineData("", false)] [InlineData(null, false)]
    public void BrowserOriginIsRejected(string? origin, bool browser) => Assert.Equal(browser, Server.IsBrowserRequest(origin));

    [Fact]
    public void StreamerAcceptsProofOrLegacyToken()
    {
        var t = Pairing.NewToken();
        var nonce = DeviceAuth.NewNonce();
        var ok = new System.Text.Json.Nodes.JsonObject { ["id"] = DeviceAuth.TokenId(t), ["proof"] = DeviceAuth.Proof(t, nonce) };
        Assert.True(ScreenStreamer.IsAuthorized(ok, [t], nonce));
        Assert.True(ScreenStreamer.IsAuthorized(new() { ["token"] = t }, [t], nonce));
        Assert.False(ScreenStreamer.IsAuthorized(new() { ["token"] = "x" }, [t], nonce));
        Assert.False(ScreenStreamer.IsAuthorized(new() { ["id"] = DeviceAuth.TokenId(t), ["proof"] = new string('0', 64) }, [t], nonce));
    }
}

public class ElevatedSafetyTests
{
    [Fact]
    public void ForeignAdbOnlyWithoutAdmin()
    {
        Assert.True(AdbWatcher.UseForeignAdb(elevated: false));
        Assert.False(AdbWatcher.UseForeignAdb(elevated: true));
    }

    [Fact]
    public void HomeVariableIgnoredUnderAdmin()
    {
        Assert.Equal(@"D:\x", ConfigStore.ResolveDir(@"D:\x", elevated: false));
        Assert.NotEqual(@"D:\x", ConfigStore.ResolveDir(@"D:\x", elevated: true));
    }
}

public class AdbParseTests
{
    [Fact]
    public void OnlyReadyDevices()
    {
        var text = "List of devices attached\nR58N123\tdevice\nABC\tunauthorized\n192.168.1.5:5555\tdevice\nbad;rm\tdevice\n\n";
        Assert.Equal(new[] { "R58N123", "192.168.1.5:5555" }, AdbWatcher.ParseDevices(text));
    }
}

public class AudioVolumeTests
{
    [Fact]
    public void ReadsSystemVolume()
    {
        // На машине без звуковых устройств (CI) вернётся null — это не ошибка.
        var v = AudioVolume.Get();
        if (Environment.GetEnvironmentVariable("CI") is null) Assert.NotNull(v); // на своём ПК звук есть
        if (v is { } x) Assert.InRange(x.level, 0f, 1f);
    }
}

public class AdbReverseTests
{
    [Fact]
    public void DetectsMissingReverse()
    {
        Assert.True(AdbWatcher.HasReverse("UsbFfs tcp:47800 tcp:47800\nUsbFfs tcp:47802 tcp:47802\n", 47800));
        Assert.False(AdbWatcher.HasReverse("", 47800));                                   // после перезапуска adb — пусто
        Assert.False(AdbWatcher.HasReverse("UsbFfs tcp:47802 tcp:47802\n", 47800));       // только видео
        Assert.False(AdbWatcher.HasReverse("UsbFfs tcp:478000 tcp:478000\n", 47800));     // похожий, но другой порт
    }

    // Порядок поиска: config → свой (рядом с exe) → Android SDK → ANDROID_HOME → PATH.
    const string Cfg = @"D:\my\adb.exe", Own = @"C:\SD\platform-tools\adb.exe", Sdk = @"C:\LA\Android\Sdk\platform-tools\adb.exe",
                 Home = @"E:\sdk\platform-tools\adb.exe", InPath = @"F:\tools\adb.exe";
    static string? Find(string? cfg, params string[] existing) =>
        AdbWatcher.FindAdb(cfg, @"C:\SD", @"C:\LA", @"E:\sdk", @"C:\Windows;F:\tools", existing.Contains);

    [Fact] public void AdbConfigWins() => Assert.Equal(Cfg, Find(Cfg, Cfg, Own, Sdk, Home, InPath));
    [Fact] public void AdbOwnBeforeSdk() => Assert.Equal(Own, Find(null, Own, Sdk, Home, InPath));
    [Fact] public void AdbMissingConfigFallsBackToOwn() => Assert.Equal(Own, Find(Cfg, Own, Sdk));
    [Fact] public void AdbSdkThenHomeThenPath()
    {
        Assert.Equal(Sdk, Find(null, Sdk, Home, InPath));
        Assert.Equal(Home, Find(null, Home, InPath));
        Assert.Equal(InPath, Find(null, InPath));
        Assert.Null(Find(null));
    }

    [Fact]
    public void ParsesAdbVersions()
    {
        Assert.Equal(41, AdbWatcher.ParseClientVersion("Android Debug Bridge version 1.0.41\r\nVersion 37.0.3-16887417\r\n"));
        Assert.Equal(39, AdbWatcher.ParseClientVersion("Android Debug Bridge version 1.0.39\n"));
        Assert.Null(AdbWatcher.ParseClientVersion("garbage"));
        Assert.Equal(41, AdbWatcher.ParseServerVersion("OKAY00040029"));
        Assert.Null(AdbWatcher.ParseServerVersion("FAIL0004xxxx"));
        Assert.Null(AdbWatcher.ParseServerVersion("OKAY"));
    }
}

public class WallpaperAndGameTests
{
    [Fact]
    public void CapturesWallpaper()
    {
        if (Environment.GetEnvironmentVariable("CI") is not null) return;
        var jpg = Wallpaper.CaptureJpegBase64();
        Assert.NotNull(jpg);
        File.WriteAllBytes(Path.Combine(Path.GetTempPath(), "sd_wallpaper.jpg"), Convert.FromBase64String(jpg!));
    }

    // Обои основного монитора: основной — тот, что начинается в точке (0,0) рабочего стола.
    [Fact]
    public void PicksPrimaryMonitorWallpaper()
    {
        var mons = new List<Wallpaper.MonitorWallpaper>
        {
            new(new Rectangle(2560, 351, 2340, 1080), @"D:\phone.jpg"),
            new(new Rectangle(0, 0, 2560, 1440), @"D:\main.jpg"),
        };
        Assert.Equal(@"D:\main.jpg", Wallpaper.PickPrimary(mons));
    }

    [Fact]
    public void PrimaryWallpaperSkipsDetachedAndEmpty()
    {
        // Отключённый монитор (нет прямоугольника) и пустой путь (сплошной цвет) не годятся.
        Assert.Null(Wallpaper.PickPrimary(new List<Wallpaper.MonitorWallpaper> { new(null, @"D:\a.jpg"), new(new Rectangle(0, 0, 10, 10), "") }));
        Assert.Null(Wallpaper.PickPrimary(new List<Wallpaper.MonitorWallpaper>()));
    }

    [Fact]
    public void GameMonitorNeverThrows()
    {
        // Без Afterburner и RTSS — источник "none", а не исключение.
        var g = GameMonitor.Read();
        Assert.Contains(g.Source, new[] { "afterburner", "rtss", "none" });
    }
}

public class AppCatalogTests
{
    [Fact]
    public async Task ListsAppsWithIcons()
    {
        if (Environment.GetEnvironmentVariable("CI") is not null) return;
        var apps = await AppCatalog.ListAsync();
        Assert.True(apps.Count > 10, $"программ найдено: {apps.Count}");
        // Несколько иконок — в файлы, чтобы посмотреть глазами (прозрачность, ориентация).
        var dir = Path.Combine(Path.GetTempPath(), "sd_icons");
        Directory.CreateDirectory(dir);
        var pick = apps.Where(a => new[] { "Steam", "Discord", "Telegram", "Проводник", "File Explorer", "Калькулятор", "Calculator", "Chrome", "Edge" }
            .Any(n => a.Name.Contains(n, StringComparison.OrdinalIgnoreCase))).Take(6).ToList();
        var lines = new List<string> { $"всего: {apps.Count}" };
        foreach (var a in pick)
        {
            var png = await AppCatalog.IconForAppAsync(a.Id, 96);
            lines.Add($"{a.Name} | {a.Id} | {(png is null ? "НЕТ ИКОНКИ" : png.Length + " b64")}");
            if (png != null) File.WriteAllBytes(Path.Combine(dir, string.Concat(a.Name.Split(Path.GetInvalidFileNameChars())) + ".png"), Convert.FromBase64String(png));
        }
        File.WriteAllLines(Path.Combine(dir, "list.txt"), lines);
    }
}

public class VirtualDisplayTests
{
    [Fact]
    public void FindsVirtualMonitorReadOnly()
    {
        // Только чтение: ищем адаптер Virtual Display Driver и его положение, ничего не переключая.
        var info = VirtualDisplay.Find();
        if (Environment.GetEnvironmentVariable("CI") is not null || info is null) return;
        Assert.StartsWith(@"\\.\DISPLAY", info.DeviceName);
        if (info.Attached) Assert.NotNull(VirtualDisplay.Bounds(info.DeviceName));
        File.WriteAllText(Path.Combine(Path.GetTempPath(), "sd_vdd.txt"), $"{info} {VirtualDisplay.Bounds(info.DeviceName)}");
    }
}

public class ApkUpdaterTests
{
    [Fact]
    public void ParsesVersionCode()
    {
        Assert.Equal(8, ApkUpdater.ParseVersionCode("    versionCode=8 minSdk=24 targetSdk=36"));
        Assert.Null(ApkUpdater.ParseVersionCode("Unable to find package"));
    }

    [Fact]
    public void DecidesApkAction()
    {
        Assert.Equal(ApkAction.Install, ApkUpdater.Decide(null, 9));
        Assert.Equal(ApkAction.Update, ApkUpdater.Decide(8, 9));
        Assert.Equal(ApkAction.Skip, ApkUpdater.Decide(9, 9));
        Assert.Equal(ApkAction.Skip, ApkUpdater.Decide(10, 9));
        Assert.Equal(ApkAction.Skip, ApkUpdater.Decide(8, null));
    }

    [Fact]
    public void DetectsIncompatibleSignature()
    {
        Assert.True(ApkUpdater.IsIncompatibleSignature("adb: failed to install x.apk: Failure [INSTALL_FAILED_UPDATE_INCOMPATIBLE: Package signatures do not match]"));
        Assert.False(ApkUpdater.IsIncompatibleSignature("Success"));
    }

    // Ответы «adb shell pm path com.sidedeck.app»: (код возврата, вывод).
    static Task<(int, string)> PmAbsent() => Task.FromResult((1, ""));                                       // пакета нет
    static Task<(int, string)> PmPresent() => Task.FromResult((0, "package:/data/app/~~x/com.sidedeck.app/base.apk\n"));
    static Task<string> NoDump() => Task.FromResult("");

    [Fact]
    public async Task IncompatibleSignatureIsReportedOnce()
    {
        var tried = new HashSet<string>();
        var notices = new List<string>();
        int installs = 0;
        Task<string> Install() { installs++; return Task.FromResult("Failure [INSTALL_FAILED_UPDATE_INCOMPATIBLE: x]"); }

        Assert.True(await ApkUpdater.EnsureOnceAsync("S1", tried, 9, PmAbsent, NoDump, Install, notices.Add));
        Assert.False(await ApkUpdater.EnsureOnceAsync("S1", tried, 9, PmAbsent, NoDump, Install, notices.Add));
        Assert.Equal(1, installs);
        Assert.Single(notices);

        // Телефон отключили и подключили снова (AdbWatcher убрал серийник из набора) — пробуем ещё раз.
        tried.Clear();
        Assert.True(await ApkUpdater.EnsureOnceAsync("S1", tried, 9, PmAbsent, NoDump, Install, notices.Add));
        Assert.Equal(2, installs);
    }

    [Fact]
    public async Task SuccessNoticesAndSkipsWhenUpToDateOrNoApk()
    {
        var notices = new List<string>();
        int installs = 0;
        Task<string> Install() { installs++; return Task.FromResult("Performing Streamed Install\nSuccess"); }

        await ApkUpdater.EnsureOnceAsync("A", new HashSet<string>(), 9, PmPresent, () => Task.FromResult("versionCode=8 minSdk=24"), Install, notices.Add);
        Assert.Equal(1, installs); Assert.Single(notices);

        await ApkUpdater.EnsureOnceAsync("B", new HashSet<string>(), 9, PmPresent, () => Task.FromResult("versionCode=9 minSdk=24"), Install, notices.Add);
        await ApkUpdater.EnsureOnceAsync("C", new HashSet<string>(), null, PmAbsent, NoDump, Install, notices.Add);
        Assert.Equal(1, installs); Assert.Single(notices);
    }

    [Fact]
    public async Task UnknownPresenceSkipsWithoutMarking()
    {
        var tried = new HashSet<string>();
        int installs = 0;
        Task<string> Install() { installs++; return Task.FromResult("Success"); }
        var notices = new List<string>();

        // adb не ответил вовремя (код -1) — не ставим и не помечаем: повтор на следующем круге.
        Assert.False(await ApkUpdater.EnsureOnceAsync("S", tried, 9, () => Task.FromResult((-1, "")), NoDump, Install, notices.Add));
        // Служба пакетов ещё не готова.
        Assert.False(await ApkUpdater.EnsureOnceAsync("S", tried, 9, () => Task.FromResult((20, "cmd: Can't find service: package\n")), NoDump, Install, notices.Add));
        // Стоит, но версию прочитать не удалось — ставить вслепую нельзя.
        Assert.False(await ApkUpdater.EnsureOnceAsync("S", tried, 9, PmPresent, NoDump, Install, notices.Add));
        Assert.Empty(tried); Assert.Equal(0, installs); Assert.Empty(notices);

        // Следующий круг: pm path ответил «нет пакета» (код 1, пусто) — ставим. Фраза «Unable to find package» больше не нужна.
        Assert.True(await ApkUpdater.EnsureOnceAsync("S", tried, 9, PmAbsent, NoDump, Install, notices.Add));
        Assert.Equal(1, installs); Assert.Contains("S", tried);
    }

    [Fact]
    public void PresenceFromPmPathExitCode()
    {
        Assert.Equal(PackagePresence.Installed, ApkUpdater.ParsePresence(0, "package:/data/app/com.sidedeck.app-1/base.apk\r\n"));
        Assert.Equal(PackagePresence.Absent, ApkUpdater.ParsePresence(1, ""));                    // Android 14+: просто код 1
        Assert.Equal(PackagePresence.Absent, ApkUpdater.ParsePresence(1, "\n"));
        Assert.Equal(PackagePresence.Absent, ApkUpdater.ParsePresence(0, ""));                    // код 0, но пусто — нет пакета
        Assert.Equal(PackagePresence.Unknown, ApkUpdater.ParsePresence(-1, ""));                  // таймаут adb
        Assert.Equal(PackagePresence.Unknown, ApkUpdater.ParsePresence(1, "error: device offline\n"));
        Assert.Equal(PackagePresence.Unknown, ApkUpdater.ParsePresence(1, "adb: device 'X' not found\n"));
        Assert.Equal(PackagePresence.Unknown, ApkUpdater.ParsePresence(20, "cmd: Can't find service: package"));
    }

    [Fact]
    public async Task OtherInstallFailureNoticesWithApkName()
    {
        var notices = new List<string>();
        Task<string> Install() => Task.FromResult("adb: failed to install x.apk: Failure [INSTALL_FAILED_INSUFFICIENT_STORAGE]");
        Assert.True(await ApkUpdater.EnsureOnceAsync("S", new HashSet<string>(), 9, PmAbsent, NoDump, Install, notices.Add, version: "0.6.0"));
        var n = Assert.Single(notices);
        Assert.Contains("SideDeck-0.6.0.apk", n);
        Assert.Contains(Lang.T("журнале", "log"), n); // текст на языке ПК (на раннере GitHub Windows английская)
    }

    [Fact]
    public void RetryRuleStopsAfterTenAttempts()
    {
        Assert.True(ApkUpdater.ShouldRetry(0));
        Assert.True(ApkUpdater.ShouldRetry(9));
        Assert.False(ApkUpdater.ShouldRetry(10));
        Assert.False(ApkUpdater.ShouldRetry(11));
        Assert.True(ApkUpdater.ShouldRetry(2, 3));
        Assert.False(ApkUpdater.ShouldRetry(3, 3));
    }

    [Fact]
    public void ReadsBundledVersionWithBomAndNewline()
    {
        var f = Path.GetTempFileName();
        try
        {
            File.WriteAllText(f, "\uFEFF12\r\n");
            Assert.Equal(12, ApkUpdater.ReadBundledVersion(f));
            File.WriteAllText(f, "мусор");
            Assert.Null(ApkUpdater.ReadBundledVersion(f));
            Assert.Null(ApkUpdater.ReadBundledVersion(f + ".нет"));
        }
        finally { File.Delete(f); }
    }
}

public class GameMessageCadenceTests
{
    static GameStats Stats() => new("etw", "game", 100, null, null, 10, null, null, null, null, null, null, null, null, 90, null);

    [Fact]
    public void GameMessageCadence()
    {
        int reads = 0;
        GameStats Read() { reads++; return Stats(); }
        float[] Points() => [1f, 2f, 3f];

        // тики 1–4: только пачка точек графика, статистику не читаем
        for (int tick = 1; tick <= 4; tick++)
        {
            var m = Server.GameTick(tick, Read, Points);
            Assert.NotNull(m);
            Assert.Equal(0, reads);
            Assert.Equal(new[] { 1f, 2f, 3f }, (float[])m!.GetType().GetProperty("ft")!.GetValue(m)!);
            Assert.Null(m.GetType().GetProperty("g"));
        }
        // 5-й тик: статистика читается ровно раз и уходит вместе с ft
        var m5 = Server.GameTick(5, Read, Points);
        Assert.Equal(1, reads);
        Assert.NotNull(m5!.GetType().GetProperty("g")!.GetValue(m5));
        Assert.Equal(3, ((float[])m5.GetType().GetProperty("ft")!.GetValue(m5)!).Length);
    }

    [Fact]
    public void NothingToSendIsNull()
    {   // нет точек и не 5-й тик — слать нечего; на 5-м тике статистика уходит и без точек
        Assert.Null(Server.GameTick(1, Stats, () => []));
        Assert.NotNull(Server.GameTick(5, Stats, () => []));
    }
}

public class MediaTimelineTests
{
    static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeMilliseconds(1_000_000);

    [Fact] public void TimelineZeroDurationOmitted() =>
        Assert.Null(Media.Timeline(TimeSpan.FromSeconds(5), TimeSpan.Zero, TimeSpan.Zero, T0, 1.0));

    [Fact] public void TimelineConverts()
    {
        var t = Media.Timeline(TimeSpan.FromSeconds(30), TimeSpan.Zero, TimeSpan.FromSeconds(107), T0, 1.0)!;
        Assert.Equal(30000, t.PosMs);
        Assert.Equal(107000, t.DurMs);
        Assert.Equal(1_000_000, t.AtUnixMs);
        Assert.Equal(1.0, t.Rate);
    }

    [Fact] public void TimelineSubtractsStart()
    {
        // У части приложений шкала начинается не с нуля: длительность = end − start, позиция — от start.
        var t = Media.Timeline(TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(110), T0, 1.0)!;
        Assert.Equal(30000, t.PosMs);
        Assert.Equal(100000, t.DurMs);
    }

    [Theory]
    [InlineData(0.0, false)] [InlineData(0.9, false)] [InlineData(1.0, true)] [InlineData(3.0, true)]
    [InlineData(5.0, true)] [InlineData(5.5, false)] [InlineData(60, false)]
    public void ThumbRecheckSchedule(double sec, bool expected) =>
        Assert.Equal(expected, Media.ShouldRecheckThumb(TimeSpan.FromSeconds(sec)));

    [Fact] public void NoJumpWhenPlayingNormally()
    {
        var prev = new MediaTimeline(30000, 100000, 1_000_000, 1.0);
        var cur = new MediaTimeline(35000, 100000, 1_005_000, 1.0); // обновление «как по часам»
        Assert.False(Media.IsTimelineJump(prev, cur, 1_005_000));
    }

    [Fact] public void NoJumpWhenAppDoesNotUpdateTimeline()
    {
        var prev = new MediaTimeline(30000, 100000, 1_000_000, 1.0);
        Assert.False(Media.IsTimelineJump(prev, prev, 1_008_000)); // та же отметка — экстраполяция совпадает
    }

    [Fact] public void JumpOnSeek()
    {
        var prev = new MediaTimeline(30000, 100000, 1_000_000, 1.0);
        var cur = new MediaTimeline(80000, 100000, 1_002_000, 1.0); // перемотали вперёд
        Assert.True(Media.IsTimelineJump(prev, cur, 1_002_000));
    }

    [Fact] public void JumpOnDurationOrRateChange()
    {
        var prev = new MediaTimeline(30000, 100000, 1_000_000, 1.0);
        Assert.True(Media.IsTimelineJump(prev, prev with { DurMs = 200000 }, 1_000_000));
        Assert.True(Media.IsTimelineJump(prev, prev with { Rate = 0.0 }, 1_000_000));
    }

    [Fact] public void JumpWhenTimelineAppearsOrDisappears()
    {
        var t = new MediaTimeline(0, 1000, 1, 1.0);
        Assert.True(Media.IsTimelineJump(null, t, 1));
        Assert.True(Media.IsTimelineJump(t, null, 1));
        Assert.False(Media.IsTimelineJump(null, null, 1));
    }

    static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_000);

    [Fact] public void SafeUpdatedReplacesMinValue() => Assert.Equal(Now, Media.SafeUpdated(DateTimeOffset.MinValue, Now));
    [Fact] public void SafeUpdatedReplacesAncient() => Assert.Equal(Now, Media.SafeUpdated(new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero), Now));
    [Fact] public void SafeUpdatedReplacesFuture() => Assert.Equal(Now, Media.SafeUpdated(Now.AddMinutes(10), Now));
    [Fact] public void SafeUpdatedKeepsNormal()
    {
        var u = Now.AddSeconds(-3);
        Assert.Equal(u, Media.SafeUpdated(u, Now));
        Assert.Equal(Now.AddSeconds(2), Media.SafeUpdated(Now.AddSeconds(2), Now)); // небольшой разнобой часов допустим
    }

    [Theory]
    [InlineData(false, 1.0, 0.0)] [InlineData(true, 1.0, 1.0)] [InlineData(true, 1.5, 1.5)]
    [InlineData(true, 0.0, 1.0)] [InlineData(true, -1.0, 1.0)] [InlineData(true, null, 1.0)]
    public void EffectiveRateRules(bool playing, double? rate, double expected) =>
        Assert.Equal(expected, Media.EffectiveRate(playing, rate));
}

public class AutoOpenTests
{
    [Fact]
    public void AutoOpenRespectsConfig()
    {
        Assert.True(new AppConfig().AutoOpen);                                  // по умолчанию включено
        Assert.True(AdbWatcher.ShouldOpenApp(new AppConfig { AutoOpen = true }));
        Assert.False(AdbWatcher.ShouldOpenApp(new AppConfig { AutoOpen = false }));
    }

    [Fact]
    public void SettingsMessageSetsAutoOpenOnly()
    {
        var cfg = new AppConfig { CoverLookup = true, AutoOpen = true };
        Assert.True(Server.ApplySettings(cfg, System.Text.Json.Nodes.JsonNode.Parse("{\"t\":\"settings\",\"autoOpen\":false}")!.AsObject()));
        Assert.False(cfg.AutoOpen);
        Assert.True(cfg.CoverLookup);                                           // второе поле не тронуто
    }

    [Fact]
    public void SettingsMessageSetsCoverLookupOnly()
    {
        var cfg = new AppConfig { CoverLookup = true, AutoOpen = true };
        Assert.True(Server.ApplySettings(cfg, System.Text.Json.Nodes.JsonNode.Parse("{\"t\":\"settings\",\"coverLookup\":false}")!.AsObject()));
        Assert.False(cfg.CoverLookup);
        Assert.True(cfg.AutoOpen);
    }

    [Fact]
    public void SettingsMessageWithBothFieldsAndEmpty()
    {
        var cfg = new AppConfig();
        Assert.True(Server.ApplySettings(cfg, System.Text.Json.Nodes.JsonNode.Parse("{\"autoOpen\":false,\"coverLookup\":false}")!.AsObject()));
        Assert.False(cfg.AutoOpen); Assert.False(cfg.CoverLookup);
        Assert.False(Server.ApplySettings(cfg, System.Text.Json.Nodes.JsonNode.Parse("{\"t\":\"settings\"}")!.AsObject())); // нечего менять
    }
}
