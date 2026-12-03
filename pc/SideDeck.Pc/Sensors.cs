using LibreHardwareMonitor.Hardware;

namespace SideDeck.Pc;

/// <summary>Снимок датчиков. null — датчик не найден или нет прав.</summary>
public sealed record SensorSnapshot(
    string? CpuName, float? CpuTemp, float? CpuLoad, float? CpuClock, float? CpuPower,
    string? GpuName, float? GpuTemp, float? GpuHotspot, float? GpuLoad, float? GpuClock, float? GpuPower,
    float? VramUsed, float? VramTotal, float? RamUsed, float? RamTotal,
    float? VramTemp = null, float? RamTemp = null);

/// <summary>Чтение датчиков через LibreHardwareMonitor. Обновляется раз в секунду.</summary>
public sealed partial class Sensors : IDisposable
{
    readonly Computer _pc = new() { IsCpuEnabled = true, IsGpuEnabled = true, IsMemoryEnabled = true };
    bool _opened;

    public SensorSnapshot Read()
    {
        try
        {
            if (!_opened) { _pc.Open(); _opened = true; }
            foreach (var hw in _pc.Hardware) Update(hw);

            var cpu = _pc.Hardware.FirstOrDefault(h => h.HardwareType == HardwareType.Cpu);
            // Дискретная видеокарта приоритетнее встроенной.
            var gpu = _pc.Hardware.FirstOrDefault(h => h.HardwareType is HardwareType.GpuAmd or HardwareType.GpuNvidia &&
                                                      !h.Name.Contains("Radeon(TM) Graphics", StringComparison.OrdinalIgnoreCase))
                      ?? _pc.Hardware.FirstOrDefault(h => h.HardwareType is HardwareType.GpuAmd or HardwareType.GpuNvidia or HardwareType.GpuIntel);
            var memory = _pc.Hardware.Where(h => h.HardwareType == HardwareType.Memory).SelectMany(All);

            var (ramUsed, ramTotal) = Ram();

            return new SensorSnapshot(
                cpu?.Name,
                Pick(cpu, SensorType.Temperature, "Tctl", "Tdie", "Package", "Core (Tctl/Tdie)", "CPU") ,
                Pick(cpu, SensorType.Load, "CPU Total"),
                AvgClock(cpu),
                Pick(cpu, SensorType.Power, "Package"),
                gpu?.Name,
                Pick(gpu, SensorType.Temperature, "GPU Core", "Core"),
                Pick(gpu, SensorType.Temperature, "Hot Spot"),
                Pick(gpu, SensorType.Load, "GPU Core", "Core"),
                Pick(gpu, SensorType.Clock, "GPU Core", "Core"),
                Pick(gpu, SensorType.Power, "GPU Package", "Package", "Total"),
                Pick(gpu, SensorType.SmallData, "GPU Memory Used", "Memory Used"),
                Pick(gpu, SensorType.SmallData, "GPU Memory Total", "Memory Total"),
                ramUsed,
                ramTotal,
                VramTemperature(gpu),
                MaxDimmTemperature(memory));
        }
        catch (Exception e)
        {
            Log.Write("Датчики: " + e.Message);
            return new SensorSnapshot(null, null, null, null, null, null, null, null, null, null, null, null, null, null, null);
        }
    }

    static float? VramTemperature(IHardware? gpu) => gpu is null ? null :
        PickVramTemperature(All(gpu).Where(s => s.SensorType == SensorType.Temperature).Select(s => (s.Name, s.Value)));

    // Датчики планок DDR4/DDR5 (термодатчик в SPD-хабе) библиотека отдаёт как отдельные устройства типа Memory
    // (читаются через SMBus — нужны права админа и драйвер PawnIO). Берём самую горячую планку.
    static float? MaxDimmTemperature(IEnumerable<ISensor> memory) =>
        DimmTemperature(memory.Where(s => s.SensorType == SensorType.Temperature).Select(s => (s.Name, s.Value)));

    /// <summary>
    /// Температура ОЗУ: самая горячая из текущих температур планок «DIMM #N». У той же планки библиотека
    /// заводит ещё датчики-ПОРОГИ того же типа Temperature («Thermal Sensor High Limit», «… Critical High Limit»
    /// и т. п., обычно 85 °C и выше) — их брать нельзя, иначе вместо температуры покажем порог.
    /// </summary>
    public static float? DimmTemperature(IEnumerable<(string Name, float? Value)> temperatures) =>
        HottestPlausible(temperatures.Where(s => DimmCurrent().IsMatch(s.Name)).Select(s => s.Value));

    [System.Text.RegularExpressions.GeneratedRegex(@"^DIMM #\d+$")]
    private static partial System.Text.RegularExpressions.Regex DimmCurrent();

    /// <summary>
    /// Температура видеопамяти: «GPU Memory Junction» (NVIDIA) или «GPU Memory» (AMD, проверено на RX 9070 XT).
    /// Нули и явный мусор (≥ 150 °C) — «нет датчика».
    /// </summary>
    public static float? PickVramTemperature(IEnumerable<(string Name, float? Value)> temperatures)
    {
        var list = temperatures.ToList();
        foreach (var name in new[] { "GPU Memory Junction", "GPU Memory" })
            if (HottestPlausible(list.Where(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(s => s.Value)) is { } t)
                return t;
        return null;
    }

    /// <summary>Самое большое правдоподобное значение (0 &lt; t &lt; 150 °C), округлённое до 0,1; нет таких — null.</summary>
    public static float? HottestPlausible(IEnumerable<float?> values) => values
        .Where(v => v is { } t && float.IsFinite(t) && t > 0 && t < 150)
        .Select(v => (float?)MathF.Round(v!.Value, 1))
        .DefaultIfEmpty().Max();

    /// <summary>ОЗУ прямо у Windows (ГБ): точнее датчиков библиотеки и не требует прав.</summary>
    static (float? used, float? total) Ram()
    {
        var st = new MEMORYSTATUSEX { dwLength = (uint)System.Runtime.InteropServices.Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref st)) return (null, null);
        const float gb = 1024f * 1024 * 1024;
        return (MathF.Round((st.ullTotalPhys - st.ullAvailPhys) / gb, 1), MathF.Round(st.ullTotalPhys / gb, 1));
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX st);

    static void Update(IHardware hw)
    {
        hw.Update();
        foreach (var sub in hw.SubHardware) Update(sub);
    }

    static IEnumerable<ISensor> All(IHardware hw) => hw.Sensors.Concat(hw.SubHardware.SelectMany(All));

    /// <summary>Первый датчик нужного типа, чьё имя содержит одно из слов (по порядку приоритета).</summary>
    static float? Pick(IHardware? hw, SensorType type, params string[] names)
    {
        if (hw is null) return null;
        var list = All(hw).Where(s => s.SensorType == type && s.Value.HasValue).ToList();
        foreach (var n in names)
        {
            // Сначала точное имя: иначе «Memory Used» поймал бы «Virtual Memory Used».
            var s = list.FirstOrDefault(x => x.Name.Equals(n, StringComparison.OrdinalIgnoreCase))
                    ?? list.FirstOrDefault(x => x.Name.Contains(n, StringComparison.OrdinalIgnoreCase) &&
                                                !x.Name.StartsWith("Virtual", StringComparison.OrdinalIgnoreCase));
            if (s?.Value is { } v && !float.IsNaN(v))
            {
                // Без драйвера PawnIO датчики CPU отдают 0 — это «нет данных», а не 0 °C.
                if (v == 0 && type is SensorType.Temperature or SensorType.Power) return null;
                return MathF.Round(v, 1);
            }
        }
        return null;
    }

    static float? AvgClock(IHardware? cpu)
    {
        if (cpu is null) return null;
        var cores = All(cpu).Where(s => s.SensorType == SensorType.Clock && s.Name.StartsWith("Core", StringComparison.OrdinalIgnoreCase) && s.Value > 0)
                            .Select(s => s.Value!.Value).ToList();
        return cores.Count == 0 ? null : MathF.Round(cores.Max(), 0); // максимум по ядрам — так видно буст
    }

    public void Dispose()
    {
        if (_opened) _pc.Close();
    }
}
