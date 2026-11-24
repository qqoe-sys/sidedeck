using System.Drawing;
using System.Runtime.InteropServices;

namespace SideDeck.Pc;

/// <summary>Один монитор Windows: имя (\\.\DISPLAY6), прямоугольник в общих координатах, основной ли, HMONITOR.</summary>
public sealed record MonitorInfo(string DeviceName, Rectangle Bounds, bool Primary, IntPtr Handle);

/// <summary>
/// Режим второго экрана, который выбрал телефон: Extend — «Расширить» (отдельный виртуальный монитор),
/// Mirror — «Дублировать» (телефон показывает основной монитор, виртуальный не нужен).
/// </summary>
public enum ScreenMode { Extend, Mirror }

/// <summary>Выбор монитора для захвата и перечисление мониторов системы.</summary>
public static class MonitorPicker
{
    /// <summary>
    /// Mirror → всегда основной монитор (номер из настроек и виртуальный не важны; основного нет — null).
    /// Extend: screenMonitor задан → монитор по номеру (основной тоже можно, например для теста);
    /// иначе по имени виртуального; иначе null.
    /// </summary>
    public static MonitorInfo? Pick(IReadOnlyList<MonitorInfo> monitors, string? virtualDeviceName, int? screenMonitor,
                                    ScreenMode mode = ScreenMode.Extend)
    {
        if (mode == ScreenMode.Mirror) return monitors.FirstOrDefault(m => m.Primary);
        if (screenMonitor is int idx)
            return idx >= 0 && idx < monitors.Count ? monitors[idx] : null;
        return monitors.FirstOrDefault(m => string.Equals(m.DeviceName, virtualDeviceName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Все подключённые мониторы (EnumDisplayMonitors + GetMonitorInfo).</summary>
    public static IReadOnlyList<MonitorInfo> Enumerate()
    {
        var list = new List<MonitorInfo>();
        MonitorEnumProc cb = (IntPtr hMon, IntPtr hdc, ref RECT rc, IntPtr data) =>
        {
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfo(hMon, ref mi))
            {
                var r = mi.rcMonitor;
                list.Add(new MonitorInfo(mi.szDevice, new Rectangle(r.left, r.top, r.right - r.left, r.bottom - r.top),
                    (mi.dwFlags & 1) != 0 /* MONITORINFOF_PRIMARY */, hMon));
            }
            return true;
        };
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, cb, IntPtr.Zero);
        GC.KeepAlive(cb);
        return list;
    }

    delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref RECT rc, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int left, top, right, bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor, rcWork;
        public int dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }

    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr hMon, ref MONITORINFOEX mi);
}
