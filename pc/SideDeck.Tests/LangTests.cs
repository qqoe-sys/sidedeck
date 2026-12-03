using System.Text.Json.Nodes;
using SideDeck.Pc;
using Xunit;

namespace SideDeck.Tests;

/// <summary>Язык ПК: приходит с телефона в settings {lang}, сохраняется в config.json, меняет строки Lang.T.</summary>
public class LangTests
{
    static JsonObject Msg(string json) => JsonNode.Parse(json)!.AsObject();

    [Fact]
    public void SettingsLangSwitchesAndIsSaved()
    {
        var before = Lang.Tag;
        try
        {
            var cfg = new AppConfig();
            Assert.True(Server.ApplySettings(cfg, Msg("{\"t\":\"settings\",\"lang\":\"en\"}")));
            Assert.Equal("en", cfg.Language);
            Assert.True(Lang.English);
            Assert.Equal("Exit", Lang.T("Выход", "Exit"));

            // Тот же язык ещё раз — менять в config.json нечего
            Assert.False(Server.ApplySettings(cfg, Msg("{\"t\":\"settings\",\"lang\":\"en\"}")));

            Assert.True(Server.ApplySettings(cfg, Msg("{\"t\":\"settings\",\"lang\":\"ru\"}")));
            Assert.Equal("ru", cfg.Language);
            Assert.Equal("Выход", Lang.T("Выход", "Exit"));
        }
        finally { Lang.Set(before); }
    }

    [Theory]
    [InlineData("{\"lang\":\"de\"}")]
    [InlineData("{\"lang\":5}")]
    [InlineData("{\"lang\":null}")]
    public void UnknownLangIsIgnored(string json)
    {
        var cfg = new AppConfig { Language = "ru" };
        Assert.False(Server.ApplySettings(cfg, Msg(json)));
        Assert.Equal("ru", cfg.Language);
    }

    [Fact]
    public void SetRejectsUnknownTag() => Assert.False(Lang.Set("fr"));

    [Fact]
    public void ChangedFiresOnlyOnRealChange()
    {
        var before = Lang.Tag;
        int fired = 0;
        void Count() => fired++;
        Lang.Changed += Count;
        try
        {
            Lang.Set("ru"); fired = 0;
            Lang.Set("ru");
            Assert.Equal(0, fired);
            Lang.Set("en");
            Assert.Equal(1, fired);
        }
        finally { Lang.Changed -= Count; Lang.Set(before); }
    }
}
