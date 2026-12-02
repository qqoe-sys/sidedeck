using System.Security.Cryptography;
using System.Text;
using SideDeck.Pc;
using Xunit;

namespace SideDeck.Tests;

/// <summary>Текст песни: разбор LRC и ответов Яндекса/lrclib. Сети нет — ответы прямо в тестах.</summary>
public class LyricsParsingTests
{
    [Fact]
    public void ParseLrc_Basic()
    {
        var l = LyricsParsing.ParseLrc("[00:12.34]Первая\n[00:15.80]Вторая");
        Assert.Equal(new[] { new LyricLine(12340, "Первая"), new LyricLine(15800, "Вторая") }, l);
    }

    [Fact]
    public void ParseLrc_EdgeCases()
    {
        var lrc = "[ar:Кто-то]\n[offset:+500]\n[00:20]Без сотых\n[00:10.5][00:30.00]Повтор\n[00:25.00]\n[00:26.00]<00:26.10>Сло<00:26.40>ва";
        var l = LyricsParsing.ParseLrc(lrc);
        // offset +500 → все метки на 500 мс РАНЬШЕ (по стандарту LRC положительный offset сдвигает текст раньше)
        Assert.Equal(new long[] { 10000, 19500, 24500, 25500, 29500 }, l.Select(x => x.Ms));
        Assert.Equal("Повтор", l[0].Text);
        Assert.Equal("", l[2].Text);       // пауза — пустая строка сохраняется
        Assert.Equal("Слова", l[3].Text);  // словесные метки <..> вырезаны
    }

    [Fact]
    public void ParseLrc_NoTags_IsEmpty() => Assert.Empty(LyricsParsing.ParseLrc("просто текст\nбез меток"));

    [Fact]
    public void ParseLrc_CrLfAndThreeDigitMs()
    {
        var l = LyricsParsing.ParseLrc("[01:02.345]Раз\r\n[01:03.00]Два\r\n");
        Assert.Equal(new long[] { 62345, 63000 }, l.Select(x => x.Ms));
        Assert.Equal("Раз", l[0].Text);
    }

    [Fact]
    public void YandexSign_KnownVector() =>
        Assert.Equal(Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes("k"), Encoding.UTF8.GetBytes("1231700000000"))),
            LyricsParsing.YandexSign("123", 1700000000, "k"));

    const string YandexSearch = """
        {"result":{"tracks":{"results":[
          {"id":11,"title":"Другая","artists":[{"name":"Кто-то"}]},
          {"id":"77:9","title":"Группа крови","artists":[{"name":"Кино"}]}
        ]}}}
        """;

    [Fact]
    public void PickYandexTrackId_MatchesAndSplitsColon() =>
        Assert.Equal("77", LyricsParsing.PickYandexTrackId(YandexSearch, "Кино", "Группа крови"));

    [Fact]
    public void PickYandexTrackId_NumericId() =>
        Assert.Equal("11", LyricsParsing.PickYandexTrackId(YandexSearch, "Кто-то", "Другая"));

    [Fact]
    public void PickYandexTrackId_NoMatch_IsNull() =>
        Assert.Null(LyricsParsing.PickYandexTrackId(YandexSearch, "Ария", "Беспечный ангел"));

    [Fact]
    public void YandexLyricsDownloadUrl_ReadsResult()
    {
        Assert.Equal("https://x/y.lrc", LyricsParsing.YandexLyricsDownloadUrl("""{"result":{"downloadUrl":"https://x/y.lrc"}}"""));
        Assert.Null(LyricsParsing.YandexLyricsDownloadUrl("""{"error":"no"}"""));
        Assert.Null(LyricsParsing.YandexLyricsDownloadUrl("не json"));
    }

    [Fact]
    public void PickLrclibSynced_GetObject() =>
        Assert.Equal("[00:01.00]a", LyricsParsing.PickLrclibSynced(
            """{"artistName":"Кино","trackName":"Группа крови","syncedLyrics":"[00:01.00]a","instrumental":false}""", "Кино", "Группа крови"));

    const string LrclibSearch = """
        [{"artistName":"Чужой","trackName":"Группа крови","syncedLyrics":"[00:01.00]a"},
         {"artistName":"Кино","trackName":"Группа крови","syncedLyrics":"[00:02.00]b"}]
        """;

    [Fact]
    public void PickLrclibSynced_SearchArray_SkipsForeign() =>
        Assert.Equal("[00:02.00]b", LyricsParsing.PickLrclibSynced(LrclibSearch, "Кино", "Группа крови"));

    const string LrclibVersions = """
        [{"artistName":"Кино","trackName":"Группа крови - Live","duration":312.0,"syncedLyrics":"[00:01.00]live"},
         {"artistName":"Кино","trackName":"Группа крови","duration":285.4,"syncedLyrics":"[00:01.00]studio"}]
        """;

    [Fact]
    public void PickLrclibSynced_PrefersMatchingDuration() =>
        Assert.Equal("[00:01.00]studio", LyricsParsing.PickLrclibSynced(LrclibVersions, "Кино", "Группа крови", 286_000));

    [Fact]
    public void PickLrclibSynced_RejectsFarDuration() =>
        Assert.Null(LyricsParsing.PickLrclibSynced(LrclibVersions, "Кино", "Группа крови", 200_000));

    [Fact]
    public void PickYandexTrackId_PrefersMatchingDuration() =>
        Assert.Equal("2", LyricsParsing.PickYandexTrackId("""
            {"result":{"tracks":{"results":[
              {"id":1,"title":"Группа крови (Live)","durationMs":312000,"artists":[{"name":"Кино"}]},
              {"id":2,"title":"Группа крови","durationMs":285000,"artists":[{"name":"Кино"}]}
            ]}}}
            """, "Кино", "Группа крови", 286_000));

    [Fact]
    public void PickLrclibSynced_Instrumental_IsNull() =>
        Assert.Null(LyricsParsing.PickLrclibSynced(
            """{"artistName":"Кино","trackName":"Группа крови","syncedLyrics":"[00:01.00]a","instrumental":true}""", "Кино", "Группа крови"));

    [Fact]
    public void PickLrclibSynced_NoSynced_IsNull() =>
        Assert.Null(LyricsParsing.PickLrclibSynced(
            """{"artistName":"Кино","trackName":"Группа крови","syncedLyrics":null,"plainLyrics":"текст"}""", "Кино", "Группа крови"));
}
