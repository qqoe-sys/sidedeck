using System.Text.Json;
using System.Text.Json.Nodes;
using SideDeck.Pc;
using Xunit;

namespace SideDeck.Tests;

/// <summary>Сообщения анализатора: что и в каком виде уходит «Медиа»-телефону.</summary>
public class AnalyzerProtocolTests
{
    // Те же опции, что у Client.SendAsync, — проверяем ровно то, что уйдёт по сети.
    static JsonNode Ser(object o) => JsonSerializer.SerializeToNode(o, ConfigStore.Wire)!;

    [Fact] public void AnalyzerListening_AnyClient()
    {
        Assert.False(Server.AnalyzerListening(new[] { (true, true, false), (true, false, true), (false, true, true) }));
        Assert.True(Server.AnalyzerListening(new[] { (true, true, false), (true, true, true) }));
    }

    [Fact] public void SpecMessage_WithAndWithoutStereo()
    {
        var f = new SpecFrame(new byte[40], new StereoInfo(new byte[40], new byte[40], 10, 20, true, false, -0.5f, 0.25f), null, null);
        var plain = Ser(Server.SpecMessage(f, false));
        Assert.Null(plain["l"]); Assert.Equal("spec", (string?)plain["t"]);
        var full = Ser(Server.SpecMessage(f, true));
        Assert.Equal(40, Convert.FromBase64String((string)full["l"]!).Length);
        Assert.Equal(new[] { 10, 20 }, full["pk"]!.AsArray().Select(x => (int)x!));
        Assert.Equal(new[] { 1, 0 }, full["clip"]!.AsArray().Select(x => (int)x!));
        Assert.Equal(-0.5, (double)full["bal"]!, 2);
    }

    [Fact] public void LoudAndTempoMessages()
    {
        var l = Ser(Server.LoudMessage(new LoudInfo(-14.26)));
        Assert.Equal("loud", (string?)l["t"]); Assert.Equal(-14.3, (double)l["v"]!, 3);
        Assert.Null(Ser(Server.LoudMessage(new LoudInfo(null)))["v"]);
        var t = Ser(Server.TempoMessage(new TempoEstimate(121.94, 0.876, 0.333, 2)));
        Assert.Equal(121.9, (double)t["bpm"]!, 3); Assert.Equal(2, (int)t["beat"]!);
        Assert.Equal(0.88, (double)t["conf"]!, 3); Assert.Equal(0.33, (double)t["phase"]!, 3);
    }

    [Fact] public void LoudAndTempo_NotDroppedWhenSpecBusy()
    {
        var st = new StereoInfo(new byte[40], new byte[40], 0, 0, false, false, 0, 0);
        var f = new SpecFrame(new byte[40], st, new LoudInfo(-10), new TempoEstimate(120, 0.9, 0.5, 1));
        var a = Server.MessagesFor(f, analyzerOn: true);
        Assert.Equal(3, a.Count); Assert.Equal(new[] { true, false, false }, a.Select(x => x.Droppable));
        var plain = Server.MessagesFor(f, analyzerOn: false);
        Assert.Single(plain); Assert.Null(Ser(plain[0].Msg)["l"]);
        Assert.Equal(2, Server.MessagesFor(f with { B = null }, analyzerOn: true).Count);
    }
}
