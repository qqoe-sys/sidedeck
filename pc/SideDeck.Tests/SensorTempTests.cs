using SideDeck.Pc;
using Xunit;

namespace SideDeck.Tests;

/// <summary>Выбор температуры видеопамяти и планок ОЗУ из датчиков LibreHardwareMonitor.</summary>
public class SensorTempTests
{
    [Fact]
    public void VramPrefersJunctionThenMemory()
    {
        Assert.Equal(56f, Sensors.PickVramTemperature(new (string, float?)[] { ("GPU Core", 52), ("GPU Memory", 56), ("GPU Hot Spot", 53) }));
        Assert.Equal(78f, Sensors.PickVramTemperature(new (string, float?)[] { ("GPU Memory Junction", 78), ("GPU Memory", 60) }));
    }

    [Fact]
    public void VramMissingOrZeroIsNull()
    {
        Assert.Null(Sensors.PickVramTemperature(new (string, float?)[] { ("GPU Core", 52) }));
        Assert.Null(Sensors.PickVramTemperature(new (string, float?)[] { ("GPU Memory", 0) }));
        Assert.Null(Sensors.PickVramTemperature(new (string, float?)[] { ("GPU Memory", null) }));
    }

    [Fact]
    public void HottestPlausibleSkipsGarbage()
    {
        Assert.Equal(44.5f, Sensors.HottestPlausible(new float?[] { 41.25f, 44.5f, null, 0, float.NaN, 255 }));
        Assert.Null(Sensors.HottestPlausible(Array.Empty<float?>()));
        Assert.Null(Sensors.HottestPlausible(new float?[] { 0, 200 }));
    }
}
