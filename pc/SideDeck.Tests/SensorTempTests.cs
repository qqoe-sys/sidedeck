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
    public void DimmIgnoresThresholdSensors()
    {
        // Так LibreHardwareMonitor описывает планку DDR5: текущая температура + пороги того же типа.
        var ddr5 = new (string, float?)[]
        {
            ("DIMM #1", 42.25f), ("Temperature Sensor Resolution", 0.25f), ("Thermal Sensor Low Limit", 0),
            ("Thermal Sensor High Limit", 85), ("Thermal Sensor Critical Low Limit", 0), ("Thermal Sensor Critical High Limit", 95),
            ("DIMM #2", 43.5f), ("Thermal Sensor High Limit", 85),
        };
        Assert.Equal(43.5f, Sensors.DimmTemperature(ddr5));
        Assert.Null(Sensors.DimmTemperature(new (string, float?)[] { ("Thermal Sensor High Limit", 85) }));
    }

    [Fact]
    public void HottestPlausibleSkipsGarbage()
    {
        Assert.Equal(44.5f, Sensors.HottestPlausible(new float?[] { 41.25f, 44.5f, null, 0, float.NaN, 255 }));
        Assert.Null(Sensors.HottestPlausible(Array.Empty<float?>()));
        Assert.Null(Sensors.HottestPlausible(new float?[] { 0, 200 }));
    }
}
