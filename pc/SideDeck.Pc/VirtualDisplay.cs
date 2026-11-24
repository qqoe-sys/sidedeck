using System.Drawing;
using System.Runtime.InteropServices;

namespace SideDeck.Pc;

/// <summary>
/// Подключение и отключение виртуального монитора (Virtual Display Driver) от рабочего стола Windows —
/// то же, что «Отключить этот дисплей» в Параметрах. Драйвер не трогаем, права админа не нужны.
/// Отключённый монитор для Windows как будто выдернут: окна переезжают на основной.
/// </summary>
public static class VirtualDisplay
{
    /// <summary>Подстрока в названии видеоадаптера драйвера.</summary>
    const string AdapterName = "Virtual Display";

    public sealed record Info(string DeviceName, bool Attached, bool Primary);
    static TemporaryMode? _temporaryMode;
    static string? _manuallyResizedDevice;

    internal sealed record TemporaryMode(string DeviceName, VirtualMode Original, VirtualMode Applied)
    {
        public VirtualMode? Baseline(string deviceName, VirtualMode current) =>
            string.Equals(DeviceName, deviceName, StringComparison.OrdinalIgnoreCase) && SameResolution(current, Applied)
                ? Original with { X = current.X, Y = current.Y }
                : null;
    }

    /// <summary>Найти виртуальный монитор. null — драйвер не установлен.</summary>
    public static Info? Find()
    {
        var dd = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
        for (uint i = 0; EnumDisplayDevices(null, i, ref dd, 0); i++, dd.cb = Marshal.SizeOf<DISPLAY_DEVICE>())
            if (dd.DeviceString.Contains(AdapterName, StringComparison.OrdinalIgnoreCase))
                return new Info(dd.DeviceName, (dd.StateFlags & DISPLAY_DEVICE_ATTACHED_TO_DESKTOP) != 0,
                    (dd.StateFlags & DISPLAY_DEVICE_PRIMARY_DEVICE) != 0);
        return null;
    }

    /// <summary>Где монитор на рабочем столе сейчас (в пикселях). null — отключён.</summary>
    public static Rectangle? Bounds(string deviceName)
    {
        var dm = NewDevMode();
        if (!EnumDisplaySettings(deviceName, ENUM_CURRENT_SETTINGS, ref dm) || dm.dmPelsWidth == 0) return null;
        return new Rectangle(dm.dmPositionX, dm.dmPositionY, (int)dm.dmPelsWidth, (int)dm.dmPelsHeight);
    }

    /// <summary>Отключить монитор. Перед этим запоминаем его режим, чтобы потом вернуть как было.</summary>
    public static bool Detach(AppConfig cfg)
    {
        var info = Find();
        if (info is not { Attached: true, Primary: false }) return true;
        var cur = NewDevMode();
        if (EnumDisplaySettings(info.DeviceName, ENUM_CURRENT_SETTINGS, ref cur) && cur.dmPelsWidth > 0)
        {
            var current = ToMode(cur);
            cfg.VirtualMode = _temporaryMode?.Baseline(info.DeviceName, current) ?? current;
            ConfigStore.Save(cfg);
        }
        // Нулевой размер и позиция = «отключить от рабочего стола».
        var dm = NewDevMode();
        dm.dmFields = DM_POSITION | DM_PELSWIDTH | DM_PELSHEIGHT;
        var detached = Apply(info.DeviceName, dm, "отключить");
        if (detached) ClearTracking();
        return detached;
    }

    /// <summary>Подключить монитор в запомненном режиме (по умолчанию — справа от основного, 2340×1080, 60 Гц).</summary>
    public static bool Attach(AppConfig cfg, Size? phone = null)
    {
        var info = Find();
        if (info is null) return false;
        if (info.Attached) return true;
        if (info.Primary) return false;
        ClearTracking();
        var saved = cfg.VirtualMode ?? new VirtualMode(Screen.PrimaryScreen?.Bounds.Right ?? 2560, 0, 2340, 1080, 60);
        if (Apply(info.DeviceName, ToDevMode(saved, position: true), "подключить")) return true;
        if (phone is not { } target) return false;

        // Например, установленный драйвер предлагает 1920×1080, но не поддерживает стартовые 2340×1080.
        var supported = EnumerateModes(info.DeviceName).Select(ToMode);
        foreach (var mode in RankModes(supported, target, saved).Where(m => !SameResolution(m, saved)).Take(8))
        {
            var fallback = mode with { X = saved.X, Y = saved.Y };
            if (Apply(info.DeviceName, ToDevMode(fallback, position: true), "подключить в поддерживаемом режиме"))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Насколько режим монитора не подходит экрану телефона (меньше — лучше). Пропорции важнее размера
    /// (вес 3: неверные пропорции — это чёрные полосы по краям), но размер тоже учитывается. Раньше пропорции
    /// решали всё: планшет 4:3 при стандартном списке VDD получал 800×600 — крошечный рабочий стол,
    /// растянутый в мыло, хотя 2560×1440 с полосами смотрится лучше.
    /// Оба слагаемых — логарифмы отношений, поэтому «в 2 раза больше» и «в 2 раза меньше» штрафуются одинаково.
    /// </summary>
    internal static double ModePenalty(VirtualMode m, Size target) =>
        3 * Math.Abs(Math.Log((double)m.Width * target.Height / ((double)m.Height * target.Width))) +
        Math.Abs(Math.Log((double)m.Width / target.Width)) + Math.Abs(Math.Log((double)m.Height / target.Height));

    internal static IEnumerable<VirtualMode> RankModes(IEnumerable<VirtualMode> modes, Size target, VirtualMode current) =>
        modes.Where(m => m.Width >= m.Height && m.Height >= 160 && (m.Width & 1) == 0 && (m.Height & 1) == 0 && m.Hz > 0)
            .DistinctBy(m => (m.Width, m.Height, m.Hz))
            .OrderBy(m => Math.Round(ModePenalty(m, target), 9)) // округление: тот же размер с другой частотой — честная ничья
            .ThenBy(m => Math.Abs((long)m.Hz - current.Hz))
            .ThenBy(m => m.Hz)
            .ThenBy(m => m.Width)
            .ThenBy(m => m.Height);

    /// <summary>Подобрать временный режим только для подключённого виртуального монитора.</summary>
    internal static Size? MatchPhone(Size target)
    {
        var info = Find();
        if (info is not { Attached: true, Primary: false } || ReadCurrent(info.DeviceName) is not { } current)
            return null;
        if (string.Equals(_manuallyResizedDevice, info.DeviceName, StringComparison.OrdinalIgnoreCase))
            return null;
        var existing = _temporaryMode;
        var baseline = existing?.Baseline(info.DeviceName, current);
        if (existing is not null && baseline is null &&
            string.Equals(existing.DeviceName, info.DeviceName, StringComparison.OrdinalIgnoreCase))
        {
            // Windows переподключает захват после ручной смены режима. Оставляем выбор до конца сеанса.
            _temporaryMode = null;
            _manuallyResizedDevice = info.DeviceName;
            return null;
        }
        baseline ??= current;
        var supported = EnumerateModes(info.DeviceName)
            .DistinctBy(dm => (dm.dmPelsWidth, dm.dmPelsHeight, dm.dmDisplayFrequency))
            .ToDictionary(ToMode);
        foreach (var mode in RankModes(supported.Keys.Append(current), target, current))
        {
            if (SameResolution(mode, current)) break;
            if (!ApplyTemporary(info.DeviceName, supported[mode])) continue;
            _temporaryMode = new TemporaryMode(info.DeviceName, baseline, mode);
            Log.Write($"Виртуальный монитор: авторазрешение {mode.Width}x{mode.Height} @ {mode.Hz} Гц");
            return new Size(mode.Width, mode.Height);
        }
        _temporaryMode = new TemporaryMode(info.DeviceName, baseline, current);
        return null;
    }

    /// <summary>Вернуть исходное разрешение только если с тех пор пользователь сам его не сменил.</summary>
    internal static Size? RestoreTemporaryMode()
    {
        _manuallyResizedDevice = null;
        if (_temporaryMode is not { } temporary) return null;
        var info = Find();
        if (info is { Attached: true, Primary: false } && ReadCurrent(info.DeviceName) is { } current &&
            temporary.Baseline(info.DeviceName, current) is { } baseline && !SameResolution(baseline, current))
        {
            var dm = EnumerateModes(info.DeviceName).FirstOrDefault(candidate => SameResolution(ToMode(candidate), baseline));
            if (dm.dmSize == 0) dm = ToDevMode(baseline, position: false);
            if (!ApplyTemporary(info.DeviceName, dm))
            {
                Log.Write("Виртуальный монитор: не удалось вернуть прежнее разрешение");
                return null;
            }
            Log.Write($"Виртуальный монитор: восстановлено {baseline.Width}x{baseline.Height} @ {baseline.Hz} Гц");
            _temporaryMode = null;
            return new Size(baseline.Width, baseline.Height);
        }
        _temporaryMode = null;
        return null;
    }

    static void ClearTracking()
    {
        _temporaryMode = null;
        _manuallyResizedDevice = null;
    }

    static bool SameResolution(VirtualMode left, VirtualMode right) =>
        (left.Width, left.Height, left.Hz) == (right.Width, right.Height, right.Hz);

    static VirtualMode? ReadCurrent(string device)
    {
        var dm = NewDevMode();
        return EnumDisplaySettings(device, ENUM_CURRENT_SETTINGS, ref dm) && dm.dmPelsWidth > 0 && dm.dmPelsHeight > 0
            ? ToMode(dm) : null;
    }

    static IEnumerable<DEVMODE> EnumerateModes(string device)
    {
        for (var index = 0; ; index++)
        {
            var dm = NewDevMode();
            if (!EnumDisplaySettings(device, index, ref dm)) yield break;
            yield return dm;
        }
    }

    static VirtualMode ToMode(DEVMODE dm) =>
        new(dm.dmPositionX, dm.dmPositionY, (int)dm.dmPelsWidth, (int)dm.dmPelsHeight, (int)dm.dmDisplayFrequency);

    static DEVMODE ToDevMode(VirtualMode mode, bool position)
    {
        var dm = NewDevMode();
        dm.dmFields = DM_PELSWIDTH | DM_PELSHEIGHT | DM_DISPLAYFREQUENCY;
        dm.dmPelsWidth = (uint)mode.Width;
        dm.dmPelsHeight = (uint)mode.Height;
        dm.dmDisplayFrequency = (uint)mode.Hz;
        if (position)
        {
            dm.dmFields |= DM_POSITION;
            dm.dmPositionX = mode.X;
            dm.dmPositionY = mode.Y;
        }
        return dm;
    }

    static bool ApplyTemporary(string device, DEVMODE dm)
    {
        // Берём режим из драйвера, изменяем только размеры и частоту.
        dm.dmFields = DM_PELSWIDTH | DM_PELSHEIGHT | DM_DISPLAYFREQUENCY;
        return ChangeDisplaySettingsEx(device, ref dm, IntPtr.Zero, CDS_TEST, IntPtr.Zero) == 0 &&
            ChangeDisplaySettingsEx(device, ref dm, IntPtr.Zero, 0, IntPtr.Zero) == 0;
    }

    /// <summary>Записать режим в реестр (NORESET — пока не применять), затем применить всё разом.</summary>
    static bool Apply(string device, DEVMODE dm, string what)
    {
        int r1 = ChangeDisplaySettingsEx(device, ref dm, IntPtr.Zero, CDS_UPDATEREGISTRY | CDS_NORESET, IntPtr.Zero);
        int r2 = r1 == 0 ? ChangeDisplaySettingsEx(null, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero) : r1;
        var ok = r1 == 0 && r2 == 0;
        Log.Write($"Виртуальный монитор: {what} — {(ok ? "OK" : $"ошибка {r1}/{r2}")}");
        return ok;
    }

    static DEVMODE NewDevMode() => new() { dmSize = (ushort)Marshal.SizeOf<DEVMODE>(), dmDeviceName = "", dmFormName = "" };

    // --- WinAPI ---
    const int ENUM_CURRENT_SETTINGS = -1;
    const uint DISPLAY_DEVICE_ATTACHED_TO_DESKTOP = 0x1, DISPLAY_DEVICE_PRIMARY_DEVICE = 0x4;
    const uint DM_POSITION = 0x20, DM_PELSWIDTH = 0x80000, DM_PELSHEIGHT = 0x100000, DM_DISPLAYFREQUENCY = 0x400000;
    const uint CDS_UPDATEREGISTRY = 0x1, CDS_TEST = 0x2, CDS_NORESET = 0x10000000;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool EnumDisplayDevices(string? device, uint devNum, ref DISPLAY_DEVICE dd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool EnumDisplaySettings(string device, int modeNum, ref DEVMODE dm);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int ChangeDisplaySettingsEx(string? device, ref DEVMODE dm, IntPtr hwnd, uint flags, IntPtr param);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int ChangeDisplaySettingsEx(string? device, IntPtr dm, IntPtr hwnd, uint flags, IntPtr param);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    /// <summary>DEVMODE в «дисплейном» варианте: на месте настроек принтера — позиция монитора.</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public ushort dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public uint dmFields;
        public int dmPositionX, dmPositionY;
        public uint dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public uint dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }
}

/// <summary>Запомненный режим виртуального монитора: позиция, размер, частота.</summary>
public sealed record VirtualMode(int X, int Y, int Width, int Height, int Hz);
