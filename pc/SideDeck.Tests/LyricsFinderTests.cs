using System.Text;
using SideDeck.Pc;
using Xunit;

namespace SideDeck.Tests;

/// <summary>
/// Поиск текста песни и сведений о треке с подменённой «сетью»: словарь «начало URL → (код, тело)».
/// Настоящих запросов нет. Проверяем порядок источников, подпись Яндекса, кэш, отказы.
/// </summary>
public sealed class LyricsFinderTests : IDisposable
{
    const string Tok = "y0_AgAAAAAtestTOKEN123456";
    readonly string _dir = Path.Combine(Path.GetTempPath(), "sd-lyr-" + Guid.NewGuid().ToString("N"));
    readonly List<(string url, IReadOnlyDictionary<string, string>? headers)> _calls = new();
    readonly List<string> _log = new();
    readonly Dictionary<string, (int, string?)> _net = new();

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    Task<(int, byte[]?)> Fetch(string url, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
    {
        _calls.Add((url, headers));
        foreach (var (prefix, (code, body)) in _net)
            if (url.StartsWith(prefix, StringComparison.Ordinal))
                return Task.FromResult((code, body is null ? null : Encoding.UTF8.GetBytes(body)));
        return Task.FromResult((404, (byte[]?)null));
    }

    LyricsFinder Finder(string? token) => new(_dir, Fetch, () => token, () => 1700000000, _log.Add);

    const string YSearch = """{"result":{"tracks":{"results":[{"id":77,"title":"Группа крови","artists":[{"name":"Кино"}]}]}}}""";
    const string LrcY = "[00:01.00]из яндекса";
    const string LrcL = "[00:02.00]из lrclib";
    static string LrclibObj(string lrc) =>
        "{\"artistName\":\"Кино\",\"trackName\":\"Группа крови\",\"syncedLyrics\":\"" + lrc + "\",\"instrumental\":false}";

    [Fact]
    public async Task NoToken_UsesLrclib()
    {
        _net["https://lrclib.net/api/get"] = (200, LrclibObj(LrcL));
        var r = await Finder(null).FindAsync("Кино", "Группа крови", "", 290_000, false, default);
        Assert.Equal("lrclib", r!.Value.source);
        Assert.Equal("из lrclib", r.Value.lines[0].Text);
        Assert.DoesNotContain(_calls, c => c.url.Contains("music.yandex"));
        Assert.Contains(_calls, c => c.url.Contains("duration=290"));
    }

    [Fact]
    public async Task Token_UsesYandexFirst_WithSignAndAuthHeader()
    {
        _net["https://api.music.yandex.net/search"] = (200, YSearch);
        _net["https://api.music.yandex.net/tracks/77/lyrics"] = (200, """{"result":{"downloadUrl":"https://lyr.example/77.lrc"}}""");
        _net["https://lyr.example/77.lrc"] = (200, LrcY);
        var r = await Finder(Tok).FindAsync("Кино", "Группа крови", "", null, false, default);
        Assert.Equal("yandex", r!.Value.source);
        var call = _calls.Single(c => c.url.Contains("/tracks/77/lyrics"));
        Assert.Contains("format=LRC", call.url);
        Assert.Contains("timeStamp=1700000000", call.url);
        Assert.Contains("sign=" + Uri.EscapeDataString(LyricsParsing.YandexSign("77", 1700000000, LyricsFinder.YandexSignKey)), call.url);
        Assert.Equal("OAuth " + Tok, call.headers!["Authorization"]);
        Assert.DoesNotContain(_calls, c => c.url.Contains("lrclib"));
    }

    [Fact]
    public async Task Yandex401_FallsBackToLrclib_AndLogHasNoToken()
    {
        _net["https://api.music.yandex.net/search"] = (200, YSearch);
        _net["https://api.music.yandex.net/tracks/77/lyrics"] = (401, "{}");
        _net["https://lrclib.net/api/get"] = (200, LrclibObj(LrcL));
        var r = await Finder(Tok).FindAsync("Кино", "Группа крови", "", null, false, default);
        Assert.Equal("lrclib", r!.Value.source);
        Assert.Contains(_log, l => l.Contains("401"));
        Assert.DoesNotContain(_log, l => l.Contains(Tok));
    }

    [Fact]
    public async Task LrclibGet404_ThenSearch()
    {
        _net["https://lrclib.net/api/get"] = (404, null);
        _net["https://lrclib.net/api/search"] = (200, "[" + LrclibObj(LrcL) + "]");
        var r = await Finder(null).FindAsync("Кино", "Группа крови", "", null, false, default);
        Assert.Equal("из lrclib", r!.Value.lines[0].Text);
    }

    [Fact]
    public async Task SecondCall_FromDiskCache_NoNetwork()
    {
        _net["https://lrclib.net/api/get"] = (200, LrclibObj(LrcL));
        await Finder(null).FindAsync("Кино", "Группа крови", "", null, false, default);
        _calls.Clear();
        var r = await Finder(null).FindAsync("Кино", "Группа крови", "", null, false, default);
        Assert.Equal("cache", r!.Value.source);
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task NetworkFailure_IsNotRememberedAsMiss()
    {
        _net["https://lrclib.net/"] = (0, null); // 0 — сеть не ответила
        var f = Finder(null);
        Assert.Null(await f.FindAsync("Кино", "Группа крови", "", null, false, default));
        _calls.Clear();
        Assert.Null(await f.FindAsync("Кино", "Группа крови", "", null, false, default));
        Assert.NotEmpty(_calls); // снова спросили сеть
    }

    [Fact]
    public async Task ConfirmedMiss_IsRemembered()
    {
        _net["https://lrclib.net/api/search"] = (200, "[]"); // get → 404 по умолчанию, search пусто
        var f = Finder(null);
        Assert.Null(await f.FindAsync("Кино", "Группа крови", "", null, false, default));
        _calls.Clear();
        Assert.Null(await f.FindAsync("Кино", "Группа крови", "", null, false, default));
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task TrackInfo_ItunesAndDeezerMerged()
    {
        _net["https://itunes.apple.com/search"] = (200, """
            {"results":[{"artistName":"Кино","trackName":"Группа крови","collectionName":"Группа крови - Single",
              "releaseDate":"2024-05-10T07:00:00Z","primaryGenreName":"Рок","trackNumber":1,"trackCount":1,"trackExplicitness":"notExplicit"}]}
            """);
        _net["https://api.deezer.com/search"] = (200, """{"data":[{"id":5,"title":"Группа крови","artist":{"name":"Кино"},"album":{"id":9}}]}""");
        _net["https://api.deezer.com/track/5"] = (200, """{"isrc":"RUA000000001","bpm":122.0,"explicit_lyrics":false,"album":{"id":9}}""");
        _net["https://api.deezer.com/album/9"] = (200, """{"label":"Мороз Рекордс"}""");
        var info = await new TrackInfoFinder(Fetch).FindAsync("Кино", "Группа крови", false, default);
        Assert.NotNull(info);
        Assert.Equal("Группа крови", info!.Album);
        Assert.Equal("Single", info.Kind);
        Assert.Equal("2024-05-10", info.Date);
        Assert.Equal("Рок", info.Genre);
        Assert.Equal("Мороз Рекордс", info.Label);
        Assert.Equal("RUA000000001", info.Isrc);
        Assert.Equal(122, info.Bpm);
        Assert.False(info.Explicit);
    }

    [Fact]
    public async Task TrackInfo_NothingFound_IsNull() =>
        Assert.Null(await new TrackInfoFinder(Fetch).FindAsync("Кино", "Группа крови", false, default));

    [Fact]
    public void Lyrics_StaleTrackResultIsDropped() =>
        Assert.Null(Server.LyricsFor("A", null, new Server.CachedMessage("B", new { t = "lyrics" })));

    [Fact]
    public void NewClient_GetsCurrentLyrics()
    {
        var cur = new Server.CachedMessage("A", new { t = "lyrics" });
        Assert.Same(cur.Message, Server.LyricsFor("A", null, cur));
        Assert.Null(Server.LyricsFor("A", "A", cur)); // уже доставлено — второй раз не шлём
        Assert.Null(Server.LyricsFor("A", null, null));
    }
}
