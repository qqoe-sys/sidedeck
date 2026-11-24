using SideDeck.Pc;
using Xunit;

namespace SideDeck.Tests;

/// <summary>Поиск обложек: чистка названий, проверка совпадения, разбор ответов, кэш. Сетевых запросов в тестах нет.</summary>
public class CoverFinderTests
{
    [Theory]
    [InlineData("KINO - Topic", "Группа крови", "KINO", "Группа крови")]
    [InlineData("Macan", "MACAN - ASPHALT 8 (Official Video)", "MACAN", "ASPHALT 8")]
    [InlineData("ArtistVEVO", "Song [4K]", "Artist", "Song")]
    [InlineData("Канал", "Скриптонит — Положение (премьера клипа, 2026)", "Скриптонит", "Положение")]
    [InlineData("Band", "Song (Lyrics)", "Band", "Song")]
    [InlineData("Band", "Song (Official Audio)", "Band", "Song")]
    [InlineData("Band", "Song | Visualizer", "Band", "Song")]
    [InlineData("Band", "Song (mood video)", "Band", "Song")]
    [InlineData("Band", "Song HD", "Band", "Song")]
    [InlineData("Band", "Song HQ", "Band", "Song")]
    [InlineData("Band", "Song [Official Music Video] [4K]", "Band", "Song")]
    [InlineData("Band", "Song (Remastered)", "Band", "Song (Remastered)")] // не мусор — оставляем
    public void CleanYoutubeTitles(string artist, string title, string wantArtist, string wantTitle)
    {
        Assert.Equal((wantArtist, wantTitle), CoverFinder.CleanQuery(artist, title, fromBrowser: true));
    }

    [Fact]
    public void NonBrowserTitleIsNotSplit()
    {
        // Не браузер: « - » в названии — часть названия, артиста из него не берём.
        Assert.Equal(("Artist", "Part - One"), CoverFinder.CleanQuery("Artist", "Part - One", fromBrowser: false));
    }

    [Fact]
    public void NormalizeFoldsYoAndPunctuation()
    {
        Assert.Equal("еж и ты 2", CoverFinder.Normalize("  Ёж,  и (ТЫ)!  2 "));
    }

    [Fact]
    public void RejectsCoverByOtherArtist()
    {
        Assert.False(CoverFinder.Matches("КИНО", "Группа крови", "Ленинград", "Группа крови"));
        Assert.True(CoverFinder.Matches("КИНО", "Группа крови", "КИНО", "Группа крови"));
        Assert.True(CoverFinder.Matches("Кино", "группа крови", "КИНО", "Группа крови (Remastered)"));
        Assert.False(CoverFinder.Matches("КИНО", "Группа крови", "КИНО", "Звезда по имени Солнце")); // другое название
    }

    [Theory]
    [InlineData("Song", "Song 2", false)]            // лишнее слово не в скобках
    [InlineData("Song", "Songbird", false)]          // нет границы слова
    [InlineData("Song", "Song (Remastered)", true)]
    [InlineData("Song", "Song - Live", true)]
    [InlineData("Группа крови", "Группа", false)]    // найденное короче искомого
    [InlineData("Song (Remastered)", "Song (Remastered)", true)]
    [InlineData("Song (feat. X)", "Song", true)]      // feat. в искомом названии отбрасываем
    [InlineData("Song feat. X", "Song", true)]
    public void TitleMatchIsWholeWord(string want, string got, bool expected)
    {
        Assert.Equal(expected, CoverFinder.Matches("Artist", want, "Artist", got));    }

    [Theory]
    [InlineData("Chrome", true)]
    [InlineData("Spotify.exe_zpdnekdrzrea0!Spotify", true)]
    [InlineData("TelegramMessengerLLP.TelegramDesktop_t4vj0pshhgkwm!Telegram", false)]
    [InlineData("5319275A.WhatsAppDesktop_cv1g1gvanyjgm!App", false)]
    [InlineData("Discord", false)]
    [InlineData("MSTeams_8wekyb3d8bbwe!MSTeams", false)]
    public void LookupAllowedApp(string aumid, bool expected) => Assert.Equal(expected, CoverFinder.IsLookupAllowedApp(aumid));

    const string YandexJson = """
    {"invocationInfo":{"hostname":"x"},"result":{"tracks":{"results":[
      {"title":"Группа крови","artists":[{"name":"Ленинград"}],"coverUri":"avatars.yandex.net/get-music-content/15142616/459ba99a.a.113948-3/%%"},
      {"title":"Группа крови","artists":[{"name":"КИНО"}],"coverUri":"avatars.yandex.net/get-music-content/95061/4f3808a0.a.5307396-3/%%"},
      {"title":"Группа крови","artists":[{"name":"КИНО"}]}
    ]}}}
    """;

    [Fact]
    public void PickYandexSkipsCover()
    {
        var url = CoverFinder.PickYandex(YandexJson, "КИНО", "Группа крови");
        Assert.Equal("https://avatars.yandex.net/get-music-content/95061/4f3808a0.a.5307396-3/1000x1000", url);
    }

    [Fact]
    public void PickYandexNullWhenNoMatchOrBadJson()
    {
        Assert.Null(CoverFinder.PickYandex(YandexJson, "Другой", "Группа крови"));
        Assert.Null(CoverFinder.PickYandex("не json", "КИНО", "Группа крови"));
        Assert.Null(CoverFinder.PickYandex("""{"result":{}}""", "КИНО", "Группа крови"));
    }

    [Fact]
    public void PickItunesUpsizes()
    {
        const string json = """
        {"resultCount":2,"results":[
          {"artistName":"Ленинград","trackName":"Группа крови","artworkUrl100":"https://is1.mzstatic.com/a/100x100bb.jpg"},
          {"artistName":"Кино","trackName":"Группа крови","artworkUrl100":"https://is1.mzstatic.com/b/100x100bb.jpg"}]}
        """;
        Assert.Equal("https://is1.mzstatic.com/b/1000x1000bb.jpg", CoverFinder.PickItunes(json, "КИНО", "Группа крови"));
        Assert.Null(CoverFinder.PickItunes(json, "Земфира", "Группа крови"));
    }

    [Fact]
    public void CacheEvictsOldest()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sd-covers-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            for (int i = 0; i < 4; i++)
            {
                var f = Path.Combine(dir, $"{i}.jpg");
                File.WriteAllText(f, "x");
                File.SetLastWriteTimeUtc(f, t0.AddMinutes(i));
            }
            CoverFinder.EvictOldest(dir, 3);
            var left = Directory.GetFiles(dir).Select(Path.GetFileName).OrderBy(x => x).ToArray();
            Assert.Equal(new[] { "1.jpg", "2.jpg", "3.jpg" }, left);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task FindUsesYandexThenCachesAndRemembersMisses()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sd-covers-" + Guid.NewGuid().ToString("N"));
        try
        {
            var calls = new List<string>();
            var jpeg = new byte[] { 0xFF, 0xD8, 1, 2, 3 };
            var finder = new CoverFinder(dir,
                fetch: (url, _) =>
                {
                    calls.Add(url);
                    if (url.StartsWith("https://api.music.yandex.net/search")) return Task.FromResult<byte[]?>(System.Text.Encoding.UTF8.GetBytes(YandexJson));
                    if (url.EndsWith("1000x1000")) return Task.FromResult<byte[]?>(jpeg);
                    return Task.FromResult<byte[]?>(null);
                },
                resize: b => Task.FromResult<byte[]?>(b)); // уменьшение в тесте не нужно

            var a = await finder.FindAsync("КИНО", "Группа крови", false, CancellationToken.None);
            Assert.Equal(Convert.ToBase64String(jpeg), a);
            var n = calls.Count;

            // Повтор — из кэша на диске (новый экземпляр, как после перезапуска), сеть не трогаем.
            var finder2 = new CoverFinder(dir, fetch: (u, _) => { calls.Add(u); return Task.FromResult<byte[]?>(System.Text.Encoding.UTF8.GetBytes("{}")); }, resize: b => Task.FromResult<byte[]?>(b));
            Assert.Equal(a, await finder2.FindAsync("КИНО", "Группа крови", false, CancellationToken.None));
            Assert.Equal(n, calls.Count);

            // Оба источника ответили, совпадения нет → «не найдено» запоминается в памяти: второй запрос сеть не трогает.
            Assert.Null(await finder2.FindAsync("Nobody", "Nothing", false, CancellationToken.None));
            var m = calls.Count;
            Assert.Null(await finder2.FindAsync("Nobody", "Nothing", false, CancellationToken.None));
            Assert.Equal(m, calls.Count);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("Chrome", true)]
    [InlineData("MSEdge", true)]
    [InlineData("firefox.exe", true)]
    [InlineData("Opera.GX", true)]
    [InlineData("Yandex.Browser.123", true)]
    [InlineData("Yandex.Music", false)]          // приложение Яндекс Музыки — не браузер
    [InlineData("A025D3AE.YandexMusic_x!App", false)]
    [InlineData("Spotify.exe", false)]
    public void FromBrowserDetectsByAumid(string app, bool expected) =>
        Assert.Equal(expected, CoverFinder.IsBrowserApp(app));

    [Fact]
    public void HighQualityCoverIsNotDowngradedByWindowsThumb()
    {
        Assert.False(Media.ShouldRaiseThumb("a|t|x", "a|t|x")); // hq уже отправлена — картинку Windows не шлём
        Assert.True(Media.ShouldRaiseThumb("a|t|x", null));
        Assert.True(Media.ShouldRaiseThumb("a|t|x", "other"));  // hq была от прошлого трека
    }

    [Fact]
    public async Task ResizeShrinksBigPngToJpegKeepingAspect()
    {
        // Настоящее уменьшение через Windows.Graphics.Imaging на сгенерированной картинке 2000x1000 (сети нет).
        using var bmp = new System.Drawing.Bitmap(2000, 1000);
        using (var g = System.Drawing.Graphics.FromImage(bmp)) g.Clear(System.Drawing.Color.SteelBlue);
        using var png = new MemoryStream();
        bmp.Save(png, System.Drawing.Imaging.ImageFormat.Png);

        var jpg = await CoverFinder.ResizeJpegAsync(png.ToArray());
        Assert.NotNull(jpg);
        Assert.Equal(new byte[] { 0xFF, 0xD8 }, jpg![..2]); // JPEG
        using var res = System.Drawing.Image.FromStream(new MemoryStream(jpg));
        Assert.Equal((1000, 500), (res.Width, res.Height));
    }

    static string TempDir() => Path.Combine(Path.GetTempPath(), "sd-covers-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task NetworkFailureIsNotRemembered()
    {
        var dir = TempDir();
        try
        {
            bool down = true;
            var jpeg = new byte[] { 0xFF, 0xD8, 9 };
            var f = new CoverFinder(dir,
                fetch: (url, _) =>
                {
                    if (down) return Task.FromResult<byte[]?>(null); // сети нет
                    if (url.StartsWith("https://api.music.yandex.net/search")) return Task.FromResult<byte[]?>(System.Text.Encoding.UTF8.GetBytes(YandexJson));
                    return Task.FromResult<byte[]?>(url.EndsWith("1000x1000") ? jpeg : null);
                },
                resize: b => Task.FromResult<byte[]?>(b));
            Assert.Null(await f.FindAsync("КИНО", "Группа крови", false, CancellationToken.None));
            down = false; // сеть вернулась — второй запрос обязан искать заново
            Assert.Equal(Convert.ToBase64String(jpeg), await f.FindAsync("КИНО", "Группа крови", false, CancellationToken.None));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task CorruptCacheFileIsDeletedAndRefetched()
    {
        var dir = TempDir();
        try
        {
            var jpeg = new byte[] { 0xFF, 0xD8, 7, 7 };
            var f = new CoverFinder(dir,
                fetch: (url, _) => Task.FromResult<byte[]?>(url.StartsWith("https://api.music.yandex.net/search")
                    ? System.Text.Encoding.UTF8.GetBytes(YandexJson) : url.EndsWith("1000x1000") ? jpeg : null),
                resize: b => Task.FromResult<byte[]?>(b));
            Assert.NotNull(await f.FindAsync("КИНО", "Группа крови", false, CancellationToken.None));
            var file = Directory.GetFiles(dir, "*.jpg").Single();
            File.WriteAllBytes(file, new byte[] { 1, 2, 3 }); // испортили кэш
            Assert.Equal(Convert.ToBase64String(jpeg), await f.FindAsync("КИНО", "Группа крови", false, CancellationToken.None));
            Assert.Equal(jpeg, File.ReadAllBytes(file)); // перезаписан хорошим
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
}
