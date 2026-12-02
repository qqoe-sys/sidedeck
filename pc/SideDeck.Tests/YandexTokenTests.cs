using System.Text;
using SideDeck.Pc;
using Xunit;

namespace SideDeck.Tests;

/// <summary>Токен Яндекс Музыки: хранится только зашифрованным (DPAPI), удаляется по «Отключить».</summary>
public sealed class YandexTokenTests : IDisposable
{
    const string Tok = "y0_AgAAAAAtestTOKEN123456";
    readonly string _dir = Path.Combine(Path.GetTempPath(), "sd-ytok-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public void SaveLoad_RoundTrip_FileIsNotPlainText()
    {
        new YandexToken(_dir).Save(Tok);
        Assert.Equal(Tok, new YandexToken(_dir).Load());
        Assert.DoesNotContain("testTOKEN", File.ReadAllText(Path.Combine(_dir, "yandex.token"), Encoding.Latin1));
    }

    [Fact]
    public void Delete_RemovesFile_AndIsConnectedFalse()
    {
        var t = new YandexToken(_dir);
        t.Save(Tok);
        Assert.True(t.IsConnected);
        t.Delete();
        Assert.Null(t.Load());
        Assert.False(t.IsConnected);
        Assert.False(File.Exists(Path.Combine(_dir, "yandex.token")));
    }

    [Fact]
    public void Corrupt_File_LoadsNull()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllBytes(Path.Combine(_dir, "yandex.token"), new byte[] { 1, 2, 3, 4, 5 });
        Assert.Null(new YandexToken(_dir).Load());
    }

    [Fact]
    public void Missing_File_LoadsNull() => Assert.Null(new YandexToken(_dir).Load());

    [Theory]
    [InlineData("short", false)]
    [InlineData(Tok, true)]
    [InlineData("  " + Tok + "  ", true)]
    [InlineData("has space inside token 12345", false)]
    public void LooksValid(string s, bool ok) => Assert.Equal(ok, YandexToken.LooksValid(s));

    [Fact]
    public void ToString_HidesToken()
    {
        var t = new YandexToken(_dir);
        t.Save(Tok);
        Assert.DoesNotContain("TOKEN", t.ToString());
    }

    [Fact]
    public void SettingsMessageSetsLyricsLookup()
    {
        var cfg = new AppConfig { CoverLookup = true, AutoOpen = true };
        Assert.True(cfg.LyricsLookup); // по умолчанию включено
        Assert.True(Server.ApplySettings(cfg, System.Text.Json.Nodes.JsonNode.Parse("{\"t\":\"settings\",\"lyricsLookup\":false}")!.AsObject()));
        Assert.False(cfg.LyricsLookup);
        Assert.True(cfg.CoverLookup);
    }
}
