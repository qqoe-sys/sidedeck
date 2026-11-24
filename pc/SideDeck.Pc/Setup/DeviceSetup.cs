using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace SideDeck.Pc;

/// <summary>
/// Работа с устройствами Windows через SetupAPI (setupapi.dll) и newdev.dll — то же, что делает devcon.exe,
/// только без отдельной программы. Нужна, чтобы создать «корневое» (программное) устройство для драйвера
/// виртуального монитора: у такого драйвера нет «железа», которое Windows нашла бы сама, поэтому устройство
/// создаём руками и ставим на него драйвер.
///
/// Словарь:
///   • «набор устройств» (device info set) — список устройств в памяти SetupAPI, его надо освобождать
///     (SetupDiDestroyDeviceInfoList) — здесь это делает класс DeviceInfoSet через using;
///   • SP_DEVINFO_DATA — «ссылка» на одно устройство внутри набора;
///   • аппаратный ID (hardware ID) — строка, по которой Windows подбирает драйвер (у VDD это Root\MttVDD).
/// Все функции, которые меняют систему, требуют прав администратора.
/// </summary>
static class DeviceSetup
{
    // ---------- Константы из заголовков Windows SDK (setupapi.h, newdev.h, cfgmgr32.h) ----------
    const uint DIGCF_ALLCLASSES = 0x4;       // все классы устройств (без DIGCF_PRESENT — и отключённые тоже)
    const uint SPDRP_HARDWAREID = 0x1;       // свойство «аппаратные ID» (REG_MULTI_SZ)
    const uint DIF_REGISTERDEVICE = 0x19;    // «зарегистрировать» созданное устройство (появится в диспетчере)
    const uint DIF_REMOVE = 0x5;             // удалить устройство (откат, если драйвер не встал)
    const uint DICS_FLAG_GLOBAL = 0x1;
    const uint DIREG_DRV = 0x2;              // ключ реестра драйвера устройства (там InfPath = oemNN.inf)
    const int KEY_READ = 0x20019;
    const int ERROR_INSUFFICIENT_BUFFER = 122;
    const int ERROR_NO_MORE_ITEMS = 259;
    static readonly IntPtr InvalidHandle = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "SetupDiGetClassDevsW")]
    static extern IntPtr SetupDiGetClassDevs(IntPtr classGuid, string? enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    static extern IntPtr SetupDiCreateDeviceInfoList(ref Guid classGuid, IntPtr hwndParent);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetupDiEnumDeviceInfo(IntPtr set, uint index, ref SP_DEVINFO_DATA data);

    [DllImport("setupapi.dll", SetLastError = true, EntryPoint = "SetupDiGetDeviceRegistryPropertyW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetupDiGetDeviceRegistryProperty(IntPtr set, ref SP_DEVINFO_DATA data, uint property,
        out uint regType, byte[]? buffer, uint size, out uint required);

    [DllImport("setupapi.dll", SetLastError = true, EntryPoint = "SetupDiSetDeviceRegistryPropertyW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetupDiSetDeviceRegistryProperty(IntPtr set, ref SP_DEVINFO_DATA data, uint property, byte[] buffer, uint size);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "SetupDiGetINFClassW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetupDiGetINFClass(string infName, out Guid classGuid, StringBuilder className, uint size, out uint required);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "SetupDiCreateDeviceInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetupDiCreateDeviceInfo(IntPtr set, string deviceName, ref Guid classGuid, string? description,
        IntPtr hwndParent, uint flags, ref SP_DEVINFO_DATA data);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetupDiCallClassInstaller(uint function, IntPtr set, ref SP_DEVINFO_DATA data);

    [DllImport("setupapi.dll", SetLastError = true)]
    static extern IntPtr SetupDiOpenDevRegKey(IntPtr set, ref SP_DEVINFO_DATA data, uint scope, uint hwProfile, uint keyType, int samDesired);

    [DllImport("newdev.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "UpdateDriverForPlugAndPlayDevicesW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool UpdateDriverForPlugAndPlayDevices(IntPtr hwndParent, string hardwareId, string fullInfPath,
        uint installFlags, [MarshalAs(UnmanagedType.Bool)] out bool rebootRequired);

    [DllImport("newdev.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool DiUninstallDevice(IntPtr hwndParent, IntPtr set, ref SP_DEVINFO_DATA data, uint flags,
        [MarshalAs(UnmanagedType.Bool)] out bool rebootRequired);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool SetupDiGetDeviceInstanceId(IntPtr set, ref SP_DEVINFO_DATA data, StringBuilder id, uint size, out uint required);

    /// <summary>Набор устройств SetupAPI, который сам освобождается в конце using.</summary>
    sealed class DeviceInfoSet(IntPtr handle) : IDisposable
    {
        public IntPtr Handle { get; } = handle;
        public void Dispose() => SetupDiDestroyDeviceInfoList(Handle);
    }

    static SP_DEVINFO_DATA NewData() => new() { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };

    /// <summary>
    /// Исключение «что не получилось: текст ошибки Windows (код)». Текст — от самой Windows (в русской — по-русски).
    /// Код читаем сразу: любой следующий вызов Windows его перезапишет.
    /// </summary>
    static Win32Exception Fail(string what)
    {
        var code = Marshal.GetLastWin32Error();
        return new Win32Exception(code, $"{what}: {new Win32Exception(code).Message} (код {code})");
    }

    /// <summary>
    /// Разбор REG_MULTI_SZ (несколько строк UTF-16, каждая заканчивается \0, в конце ещё \0) — чистая функция.
    /// </summary>
    internal static string[] ParseMultiSz(byte[] data, int length) =>
        Encoding.Unicode.GetString(data, 0, Math.Min(length, data.Length))
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Строки → REG_MULTI_SZ: «ID\0» и завершающий «\0».</summary>
    internal static byte[] ToMultiSz(params string[] items) =>
        Encoding.Unicode.GetBytes(string.Concat(items.Select(i => i + "\0")) + "\0");

    static string[] HardwareIds(IntPtr set, ref SP_DEVINFO_DATA data)
    {
        // Первый вызов с пустым буфером — узнать нужный размер, второй — прочитать.
        if (!SetupDiGetDeviceRegistryProperty(set, ref data, SPDRP_HARDWAREID, out _, null, 0, out var required))
        {
            // У части устройств аппаратных ID нет вообще (ERROR_INVALID_DATA) — это не ошибка, просто «не наше».
            if (Marshal.GetLastWin32Error() != ERROR_INSUFFICIENT_BUFFER) return [];
        }
        var buffer = new byte[required];
        return SetupDiGetDeviceRegistryProperty(set, ref data, SPDRP_HARDWAREID, out _, buffer, required, out var got)
            ? ParseMultiSz(buffer, (int)got) : [];
    }

    /// <summary>
    /// Перебирает ВСЕ устройства Windows (всех классов) и вызывает action для тех, у кого среди аппаратных ID
    /// есть hardwareId (без учёта регистра). Флаг DIGCF_PRESENT НЕ ставим, поэтому видны и «фантомы» —
    /// устройства, которые сейчас отключены/не подключены, но записаны в системе. Так «драйвер уже стоит»
    /// срабатывает, даже если человек выключил виртуальный монитор, и мы не создадим второй.
    /// </summary>
    static int ForEachDevice(string hardwareId, Action<IntPtr, SP_DEVINFO_DATA>? action)
    {
        var handle = SetupDiGetClassDevs(IntPtr.Zero, null, IntPtr.Zero, DIGCF_ALLCLASSES);
        if (handle == InvalidHandle) throw Fail("SetupDiGetClassDevs");
        using var set = new DeviceInfoSet(handle);
        var found = 0;
        for (uint i = 0; ; i++)
        {
            var data = NewData();
            if (!SetupDiEnumDeviceInfo(set.Handle, i, ref data))
            {
                if (Marshal.GetLastWin32Error() == ERROR_NO_MORE_ITEMS) break;
                throw Fail("SetupDiEnumDeviceInfo");
            }
            if (!HardwareIds(set.Handle, ref data).Contains(hardwareId, StringComparer.OrdinalIgnoreCase)) continue;
            found++;
            action?.Invoke(set.Handle, data);
        }
        return found;
    }

    /// <summary>
    /// Узлы устройств с этим аппаратным ID (включая отключённые «фантомы»): для каждого — имя пакета драйвера
    /// в хранилище (oemNN.inf) или null, если драйвера на узле нет (например, установку прервали после
    /// DIF_REGISTERDEVICE — в диспетчере это «код 28»). Только чтение, админ не нужен.
    /// </summary>
    public static List<string?> NodeDrivers(string hardwareId)
    {
        var nodes = new List<string?>();
        ForEachDevice(hardwareId, (set, data) => nodes.Add(DriverInfName(set, data)));
        return nodes;
    }

    /// <summary>
    /// Создаёт корневое устройство с аппаратным ID и ставит на него драйвер из INF (как «devcon install»):
    /// SetupDiGetINFClass (класс из INF, у VDD — Display) → SetupDiCreateDeviceInfoList → SetupDiCreateDeviceInfo
    /// (явный ID экземпляра) → SPDRP_HARDWAREID → DIF_REGISTERDEVICE → UpdateDriverForPlugAndPlayDevices.
    /// Если драйвер на устройство не встал — созданное устройство удаляем (DIF_REMOVE), чтобы не оставить
    /// в диспетчере «неизвестное устройство». Возвращает, нужна ли перезагрузка.
    /// </summary>
    public static bool CreateRootDevice(string infPath, string hardwareId, string instanceId)
    {
        var fullInf = Path.GetFullPath(infPath);
        var className = new StringBuilder(256);
        if (!SetupDiGetINFClass(fullInf, out var classGuid, className, (uint)className.Capacity, out _))
            throw Fail("SetupDiGetINFClass (класс устройства из INF)");

        var handle = SetupDiCreateDeviceInfoList(ref classGuid, IntPtr.Zero);
        if (handle == InvalidHandle) throw Fail("SetupDiCreateDeviceInfoList");
        using var set = new DeviceInfoSet(handle);

        var data = NewData();
        if (!SetupDiCreateDeviceInfo(set.Handle, instanceId, ref classGuid, null, IntPtr.Zero, 0, ref data))
            throw Fail("SetupDiCreateDeviceInfo");
        var ids = ToMultiSz(hardwareId);
        if (!SetupDiSetDeviceRegistryProperty(set.Handle, ref data, SPDRP_HARDWAREID, ids, (uint)ids.Length))
            throw Fail("SetupDiSetDeviceRegistryProperty (аппаратный ID)");
        // До этого шага устройство существует только в памяти; после — оно записано в систему.
        if (!SetupDiCallClassInstaller(DIF_REGISTERDEVICE, set.Handle, ref data))
            throw Fail("DIF_REGISTERDEVICE (регистрация устройства)");

        // Флаги 0 (без INSTALLFLAG_FORCE): Windows выберет лучший драйвер, как обычно.
        // Здесь на чистом ПК может появиться окно «Доверять издателю?» — драйвер подписан SignPath Foundation, не Microsoft.
        if (UpdateDriverForPlugAndPlayDevices(IntPtr.Zero, hardwareId, fullInf, 0, out var reboot)) return reboot;

        var error = Fail("UpdateDriverForPlugAndPlayDevices (установка драйвера на устройство)");
        if (!SetupDiCallClassInstaller(DIF_REMOVE, set.Handle, ref data))
            SetupLog.Write($"Не удалось убрать созданное устройство после ошибки: {Fail("DIF_REMOVE").Message}");
        throw error;
    }

    /// <summary>
    /// Удаляет устройства с этим аппаратным ID (DiUninstallDevice — как «Удалить устройство» в диспетчере).
    /// Удаляется только экземпляр с сохранённым instanceId.
    /// Возвращает имена пакетов драйвера в хранилище Windows (oemNN.inf), которые стояли на удалённых устройствах, —
    /// их потом удаляет «pnputil /delete-driver». Имя читаем ДО удаления: после него ключа драйвера уже нет.
    /// </summary>
    public static (List<string> InfNames, int Errors, bool Reboot) RemoveDevice(string hardwareId, string instanceId)
    {
        var infNames = new List<string>();
        var errors = 0;
        var reboot = false;
        ForEachDevice(hardwareId, (set, data) =>
        {
            var id = new StringBuilder(200); // MAX_DEVICE_ID_LEN
            if (!SetupDiGetDeviceInstanceId(set, ref data, id, (uint)id.Capacity, out _))
                throw Fail("SetupDiGetDeviceInstanceId");
            if (!id.ToString().Equals(instanceId, StringComparison.OrdinalIgnoreCase)) return;
            var driverInf = DriverInfName(set, data);
            if (driverInf != null && !infNames.Contains(driverInf, StringComparer.OrdinalIgnoreCase)) infNames.Add(driverInf);
            if (DiUninstallDevice(IntPtr.Zero, set, ref data, 0, out var r)) { reboot |= r; return; }
            SetupLog.Write($"Не удалось удалить устройство {hardwareId}: {Fail("DiUninstallDevice").Message}");
            errors++;
        });
        return (infNames, errors, reboot);
    }

    /// <summary>Имя INF драйвера устройства в хранилище (значение InfPath, например oem67.inf) или null.</summary>
    static string? DriverInfName(IntPtr set, SP_DEVINFO_DATA data)
    {
        var key = SetupDiOpenDevRegKey(set, ref data, DICS_FLAG_GLOBAL, 0, DIREG_DRV, KEY_READ);
        if (key == InvalidHandle) return null; // у устройства нет ключа драйвера — драйвер не ставился
        using var handle = new SafeRegistryHandle(key, ownsHandle: true);
        using var reg = RegistryKey.FromHandle(handle);
        // Ключ есть, а InfPath пустой — установка драйвера не дошла до конца: тоже «без драйвера».
        return reg.GetValue("InfPath") is string { Length: > 0 } inf ? inf : null;
    }
}
