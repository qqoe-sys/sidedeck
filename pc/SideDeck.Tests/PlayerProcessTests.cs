using SideDeck.Pc;
using Xunit;

namespace SideDeck.Tests;

/// <summary>Сопоставление программы медиа-сеанса Windows (AUMID) с процессом, звук которого слушает эквалайзер.</summary>
public class PlayerProcessTests
{
    static AudioSessionInfo S(int pid, string name, string? exe = null, int parent = 0) =>
        new(pid, name, exe ?? $@"C:\Apps\{name}.exe", parent);

    [Fact]
    public void MatchesExeName() =>
        Assert.Equal(10, PlayerProcess.Resolve("Spotify.exe", [S(10, "Spotify")]));

    [Fact]
    public void MatchesChromeRoot() =>
        // Звук играет дочерний процесс chrome — поднимаемся до корневого chrome (дальше explorer — другой exe).
        Assert.Equal(20, PlayerProcess.Resolve("Chrome",
            [S(30, "chrome", parent: 20), S(20, "chrome", parent: 5), S(5, "explorer")]));

    [Fact]
    public void MatchesYandexMusicLike()
    {
        Assert.Equal(40, PlayerProcess.Resolve("ru.yandex.desktop.music",
            [S(7, "chrome"), S(40, "Яндекс Музыка", @"C:\Users\u\AppData\Local\Programs\YandexMusic\YandexMusic.exe")]));
        Assert.Equal(40, PlayerProcess.Resolve("ru.yandex.desktop.music",
            [S(40, "YandexMusic", @"C:\Users\u\AppData\Local\Programs\YandexMusic\YandexMusic.exe")]));
    }

    [Fact]
    public void MatchesByStartMenuExe()
    {
        // Вживую: AUMID «ru.yandex.desktop.music», exe «Яндекс Музыка.exe» — по имени не сопоставить, только по ярлыку.
        const string exe = @"C:\Users\u\AppData\Local\Programs\YandexMusic\Яндекс Музыка.exe";
        AudioSessionInfo[] ss = [S(7, "chrome"), S(41, "Яндекс Музыка", exe, parent: 40), S(40, "Яндекс Музыка", exe, parent: 3)];
        Assert.Null(PlayerProcess.Resolve("ru.yandex.desktop.music", ss));
        Assert.Equal(40, PlayerProcess.Resolve("ru.yandex.desktop.music", ss, exe.ToUpperInvariant()));
        Assert.Equal(7, PlayerProcess.Resolve("Chrome", ss, exeHint: null));
    }

    [Fact]
    public void NoMatchIsNull() =>
        Assert.Null(PlayerProcess.Resolve("Spotify.exe", [S(30, "chrome", parent: 20), S(20, "chrome")]));

    [Fact]
    public void IgnoresGame() =>
        Assert.Equal(20, PlayerProcess.Resolve("Chrome", [S(50, "cs2"), S(20, "chrome")]));

    [Fact]
    public void EmptyAumidIsNull() =>
        Assert.Null(PlayerProcess.Resolve("", [S(20, "chrome")]));

    [Fact]
    public void MatchesPackagedAndPathAumids()
    {
        // AUMID магазинных программ: «семейство!приложение»; у некоторых Win32 — полный путь к exe.
        Assert.Equal(60, PlayerProcess.Resolve("SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify", [S(60, "Spotify")]));
        Assert.Equal(70, PlayerProcess.Resolve(@"C:\Program Files\AIMP\AIMP.exe", [S(70, "AIMP")]));
        Assert.Equal(80, PlayerProcess.Resolve("MSEdge", [S(80, "msedge")]));
    }

    [Fact]
    public void ShortSegmentAloneDoesNotMatch() =>
        // Имя процесса должно целиком собираться из частей AUMID; «AppleMusic» лишь содержит «music» — не совпадение.
        Assert.Null(PlayerProcess.Resolve("ru.yandex.desktop.music", [S(90, "AppleMusic")]));

    [Fact]
    public void ParentCycleDoesNotHang() =>
        Assert.Contains(PlayerProcess.Resolve("chrome", [S(1, "chrome", parent: 2), S(2, "chrome", parent: 1)]), new int?[] { 1, 2 });

    /// <summary>Вживую (не входит в обычный прогон): сеансы звука читаются, текущий плеер (если есть) находится.</summary>
    [Fact, Trait("Needs", "Audio")]
    public void ResolvesCurrentPlayerIfAny()
    {
        var sessions = PlayerProcess.Sessions();
        foreach (var s in sessions) Console.WriteLine($"{s.Pid} {s.ProcessName} parent={s.ParentPid} {s.ExePath}");
        var media = new Media().ReadAsync().GetAwaiter().GetResult();
        if (!media.Has) return; // плеера нет — проверять нечего
        var hint = PlayerProcess.ExeForAumid(media.App);
        Console.WriteLine($"ярлык {media.App} → {hint}");
        var pid = PlayerProcess.Resolve(media.App, sessions, hint);
        Console.WriteLine($"плеер {media.App} → {pid}");
        if (pid is { } p) Assert.True(PlayerProcess.IsAlive(p));
    }

    /// <summary>
    /// Вживую: захват звука процесса открывается и закрывается (на своём процессе — он молчит, пачек нет);
    /// если сейчас играет плеер — за 1,5 с приходят отсчёты именно его звука.
    /// </summary>
    [Fact, Trait("Needs", "Audio")]
    public void ProcessLoopbackOpensAndCapturesPlayer()
    {
        // Свой процесс ничего не играет: даже если сейчас играет музыка, в его захват она попасть не должна.
        int ownPackets = 0;
        using (var own = new ProcessLoopbackSource(Environment.ProcessId))
        {
            own.Samples += (_, _, _) => Interlocked.Increment(ref ownPackets);
            own.Start();
            Thread.Sleep(500);
        }
        Assert.Equal(0, ownPackets);

        var media = new Media().ReadAsync().GetAwaiter().GetResult();
        if (!media.Has || !media.Playing) return;
        if (PlayerProcess.Resolve(media.App, PlayerProcess.Sessions(), PlayerProcess.ExeForAumid(media.App)) is not { } pid) return;
        int packets = 0;
        Exception? stopped = null;
        using var src = new ProcessLoopbackSource(pid);
        src.Samples += (_, _, sr) => { Interlocked.Increment(ref packets); Assert.Equal(48000, sr); };
        src.Stopped += e => stopped = e;
        src.Start();
        Thread.Sleep(1500);
        Console.WriteLine($"плеер {media.App} ({pid}): пачек {packets}");
        Assert.Null(stopped);
        Assert.True(packets > 0, "играет, но звука процесса нет");
    }
}
