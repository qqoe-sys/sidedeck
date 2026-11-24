using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace SideDeck.Pc;

/// <summary>
/// Установка и удаление драйвера виртуального монитора VDD (Virtual Display Driver от MikeTheTech, MIT)
/// для «SideDeck.exe --setup vdd-install | vdd-uninstall». Файлы драйвера (MttVDD.inf/.dll/.cat) лежат
/// рядом с exe в drivers\vdd\ (их туда кладёт сборка из tools\vdd).
///
/// Правила (из спецификации установщика):
///   • VDD уже стоит (кто бы его ни ставил: VDD Control, сам человек, прошлый SideDeck) — ничего не делаем;
///   • ставим сами — пишем метку HKLM\Software\SideDeck\InstalledVdd = 1;
///   • удаляем ТОЛЬКО если метка = 1, то есть драйвер ставил именно SideDeck. Чужой драйвер не трогаем;
///   • C:\VirtualDisplayDriver\vdd_settings.xml создаём только если его нет и никогда не удаляем.
/// </summary>
static class VddInstaller
{
    /// <summary>
    /// Аппаратный ID VDD — первый ID из секции моделей MttVDD.inf (тест сверяет его с настоящим INF).
    /// Нужен при удалении: INF к тому времени может уже не лежать рядом с exe.
    /// </summary>
    public const string HardwareId = @"Root\MttVDD";

    const string MarkerKey = @"Software\SideDeck";
    const string MarkerValue = "InstalledVdd";
    const string InstanceValue = "VddInstanceId";
    const string InfNameValue = "VddInfName"; // имя пакета в хранилище Windows (oemNN.inf) — запасной путь для удаления

    /// <summary>Путь к MttVDD.inf рядом с exe: &lt;папка SideDeck.exe&gt;\drivers\vdd\MttVDD.inf.</summary>
    public static string DefaultInfPath =>
        Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory, "drivers", "vdd", "MttVDD.inf");

    // ---------- Разбор INF (чистые функции) ----------

    /// <summary>
    /// Первый аппаратный ID из секции моделей INF для архитектуры этого ПК.
    /// Как устроен INF: в [Manufacturer] строка «%Имя%=Standard,NTamd64» — секция моделей «Standard»
    /// с «украшением» под архитектуру (NTamd64 = 64-бит x86). В секции [Standard.NTamd64] строки
    /// «%Устройство%=СекцияУстановки, ID1, ID2 …» — берём ID1 из первой строки (у VDD это Root\MttVDD).
    /// null — если INF не такой или драйвер не для этой архитектуры.
    /// </summary>
    public static string? HardwareIdFromInf(string infText) => HardwareIdFromInf(infText, ArchDecoration());

    /// <summary>То же, но архитектура задана явно (для тестов): «NTamd64», «NTarm64», «NTx86».</summary>
    internal static string? HardwareIdFromInf(string infText, string arch)
    {
        var sections = ParseSections(infText);
        if (!sections.TryGetValue("Manufacturer", out var manufacturer) || manufacturer.Count == 0) return null;

        // «%ManufacturerName%=Standard,NTamd64» → модели «Standard», украшения [NTamd64]
        var right = manufacturer[0].Split('=', 2) is { Length: 2 } kv ? kv[1] : manufacturer[0];
        var parts = right.Split(',').Select(p => p.Trim()).Where(p => p.Length > 0).ToArray();
        if (parts.Length == 0) return null;
        var models = parts[0];

        // Украшение может быть «NTamd64» или с версией Windows («NTamd64.10.0…»); подходит то, что начинается с arch.
        var decoration = parts.Skip(1).FirstOrDefault(d => d.Equals(arch, StringComparison.OrdinalIgnoreCase) ||
                                                           d.StartsWith(arch + ".", StringComparison.OrdinalIgnoreCase));
        var sectionName = decoration != null ? $"{models}.{decoration}" : models;
        if (!sections.TryGetValue(sectionName, out var lines) || lines.Count == 0) return null;

        // «%DeviceName%=MyDevice_Install, Root\MttVDD» → ["MyDevice_Install", "Root\MttVDD"] → второй элемент
        var entry = lines[0].Split('=', 2);
        if (entry.Length < 2) return null;
        var fields = entry[1].Split(',').Select(f => f.Trim()).ToArray();
        return fields.Length >= 2 && fields[1].Length > 0 ? fields[1] : null;
    }

    /// <summary>Украшение INF для архитектуры Windows этого ПК.</summary>
    static string ArchDecoration() => RuntimeInformation.OSArchitecture switch
    {
        Architecture.Arm64 => "NTarm64",
        Architecture.X86 => "NTx86",
        _ => "NTamd64",
    };

    /// <summary>
    /// INF → {имя секции: строки}. Комментарии (после «;») и пустые строки выкидываем; имена секций без учёта регистра.
    /// Упрощение: «;» внутри кавычек тоже считается началом комментария — для секций Manufacturer/моделей это не важно.
    /// </summary>
    static Dictionary<string, List<string>> ParseSections(string infText)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        List<string>? current = null;
        foreach (var raw in infText.Split('\n'))
        {
            var line = raw.Split(';', 2)[0].Trim();
            if (line.Length == 0) continue;
            if (Regex.Match(line, @"^\[(.+)\]$") is { Success: true } m)
            {
                var name = m.Groups[1].Value.Trim();
                if (!result.TryGetValue(name, out current)) result[name] = current = [];
                continue;
            }
            current?.Add(line);
        }
        return result;
    }

    // ---------- Решения (чистые функции) ----------

    /// <summary>Удалять драйвер можно только если его ставил SideDeck (метка InstalledVdd = 1).</summary>
    public static bool ShouldUninstall(bool installedBySideDeck, string? instanceId) =>
        installedBySideDeck && instanceId != null &&
        Regex.IsMatch(instanceId, @"\AROOT\\SIDEDECKVDD\\[0-9a-f]{32}\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Похоже ли имя на пакет драйвера в хранилище Windows (oem67.inf). Защита: в pnputil уходит только такое.</summary>
    internal static bool IsDriverStoreInfName(string? name) => name != null && Regex.IsMatch(name, @"^oem\d+\.inf$", RegexOptions.IgnoreCase);

    /// <summary>Что делать при vdd-install, глядя на узлы устройства в системе.</summary>
    internal enum InstallPlan
    {
        /// <summary>Есть узел С драйвером — VDD уже стоит (кто бы ни ставил): ничего не делаем.</summary>
        Skip,
        /// <summary>Узлы есть, но ни на одном нет драйвера (прерванная установка, «код 28»): оставить для ручного восстановления.</summary>
        LeaveBroken,
        /// <summary>Узлов нет — создать новый.</summary>
        CreateNew,
    }

    /// <summary>
    /// Решение по списку узлов: для каждого — имя пакета драйвера (oemNN.inf) или null («без драйвера»).
    /// </summary>
    internal static InstallPlan Decide(IReadOnlyCollection<string?> nodeDrivers) =>
        nodeDrivers.Any(d => d != null) ? InstallPlan.Skip
        : nodeDrivers.Count > 0 ? InstallPlan.LeaveBroken
        : InstallPlan.CreateNew;

    /// <summary>
    /// Разбор вывода «pnputil /enum-drivers» → {опубликованное имя (oemNN.inf): исходное имя (mttvdd.inf)}.
    /// Вывод локализован (в английской Windows «Published Name:» / «Original Name:», в других языках — свои
    /// подписи), поэтому подписи НЕ сравниваем. Опираемся на порядок полей, одинаковый во всех языках: пакеты
    /// разделены пустой строкой, первое поле пакета — опубликованное имя, второе — исходное. Дополнительно:
    /// значение первого поля должно выглядеть как oemNN.inf, иначе блок пропускаем (заголовок «Microsoft PnP Utility»
    /// и прочее). Значение поля — всё после первого «:».
    /// </summary>
    internal static Dictionary<string, string> ParseEnumDrivers(string output)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var block = new List<string>();
        foreach (var raw in (output + "\n\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length > 0) { block.Add(line); continue; }
            if (block.Count >= 2)
            {
                var published = FieldValue(block[0]);
                var original = FieldValue(block[1]);
                if (IsDriverStoreInfName(published) && !string.IsNullOrEmpty(original)) result[published!] = original!;
            }
            block.Clear();
        }
        return result;

        static string? FieldValue(string line) => line.IndexOf(':') is var i and >= 0 ? line[(i + 1)..].Trim() : null;
    }

    /// <summary>Можно ли удалять пакет oemNN.inf: по данным pnputil его исходный INF — mttvdd.inf (без учёта регистра).</summary>
    internal static bool IsOurPackage(IReadOnlyDictionary<string, string> enumDrivers, string publishedName) =>
        enumDrivers.TryGetValue(publishedName, out var original) && original.Equals("mttvdd.inf", StringComparison.OrdinalIgnoreCase);

    // ---------- Работа с системой ----------

    /// <summary>Код «готово, нужна перезагрузка» (ERROR_SUCCESS_REBOOT_REQUIRED) — Inno Setup предложит перезагрузить ПК.</summary>
    public const int RebootRequired = 3010;

    /// <summary>
    /// Стоит ли VDD: есть узел устройства с этим ID И с драйвером — неважно, кто его поставил.
    /// Считаются и отключённые/«фантомные» узлы (перечисление без DIGCF_PRESENT): узел с драйвером записан
    /// в системе — второй виртуальный монитор не нужен. Узел БЕЗ драйвера (прерванная установка) — «не стоит».
    /// Только чтение, права админа не нужны. Эту же функцию должен звать трей (показывать ли пункт установки).
    /// </summary>
    public static bool IsInstalled(string hardwareId) => Decide(DeviceSetup.NodeDrivers(hardwareId)) == InstallPlan.Skip;

    /// <summary>
    /// vdd-install. Порядок:
    ///   1) аппаратный ID из INF; узел с драйвером уже есть → «уже стоит», 0, метку НЕ ставим (драйвер чужой);
    ///   2) vdd_settings.xml, если его нет (до создания устройства: драйвер читает его при первом запуске);
    ///   3) pnputil /add-driver &lt;inf&gt; — кладём пакет в хранилище драйверов (без /install: устройства ещё нет);
    ///   4) при наличии узлов без драйвера установка требует ручного восстановления;
    ///   5) создаём корневое устройство и ставим на него драйвер (DeviceSetup.CreateRootDevice);
    ///   6) метка InstalledVdd = 1 и ID созданного экземпляра.
    /// Код: 0 — готово, 3010 — готово, но нужна перезагрузка, 1 — ошибка.
    /// </summary>
    public static int Install(string infPath)
    {
        if (!File.Exists(infPath)) { SetupLog.Write($"VDD: нет файла драйвера {infPath}"); return 1; }
        var hardwareId = HardwareIdFromInf(File.ReadAllText(infPath));
        if (hardwareId == null) { SetupLog.Write($"VDD: в {infPath} не найден аппаратный ID для этой архитектуры"); return 1; }

        var plan = Decide(DeviceSetup.NodeDrivers(hardwareId));
        if (plan == InstallPlan.Skip)
        {
            SetupLog.Write($"VDD: устройство {hardwareId} с драйвером уже стоит — ничего не ставим (и не удалим при удалении SideDeck)");
            return 0;
        }

        if (plan == InstallPlan.LeaveBroken)
        {
            SetupLog.Write("VDD: найден узел без драйвера. Проверьте его в диспетчере устройств перед установкой.");
            return 1;
        }

        if (VddSettingsFile.WriteIfMissing(VddSettingsFile.DefaultPath))
            SetupLog.Write($"VDD: создан {VddSettingsFile.DefaultPath} (разрешения телефонов, 60 Гц)");
        else
            SetupLog.Write($"VDD: {VddSettingsFile.DefaultPath} уже есть — не трогаем");

        var fullInf = Path.GetFullPath(infPath);
        var (code, output) = SetupProcess.Run(SysTools.Pnputil, $"/add-driver \"{fullInf}\"", 120_000);
        SetupLog.Write($"pnputil /add-driver — код {code}: {output.Trim()}");
        if (code is not (0 or RebootRequired)) return 1;
        var reboot = code == RebootRequired;

        // Уникальное имя задаём при создании. Windows не переиспользует его для обычных ROOT\DISPLAY устройств.
        var instanceId = $@"ROOT\SIDEDECKVDD\{Guid.NewGuid():N}";
        reboot |= DeviceSetup.CreateRootDevice(fullInf, hardwareId, instanceId);
        WriteMarker(instanceId);
        SetupLog.Write($"VDD: установлен экземпляр {instanceId}");
        return Finish(reboot);
    }

    /// <summary>
    /// vdd-uninstall. Только если метка InstalledVdd = 1: удаляем экземпляр с записанным ID, затем пакет драйвера
    /// (pnputil /delete-driver oemNN.inf — только если по «pnputil /enum-drivers» его исходный INF = mttvdd.inf),
    /// затем метку. vdd_settings.xml не трогаем. Код: 0, 3010 (нужна перезагрузка) или 1.
    /// </summary>
    public static int Uninstall()
    {
        var (installedBySideDeck, instanceId) = ReadMarker();
        if (!ShouldUninstall(installedBySideDeck, instanceId))
        {
            SetupLog.Write("VDD: нет метки с точным ID экземпляра SideDeck — не удаляем");
            return 0;
        }

        var (infNames, errors, reboot) = DeviceSetup.RemoveDevice(HardwareId, instanceId!);
        SetupLog.Write($"VDD: удаление устройств {HardwareId} — ошибок {errors}");

        if (infNames.Count > 0)
        {
            var (enumCode, enumOutput) = SetupProcess.Run(SysTools.Pnputil, "/enum-drivers", 120_000);
            if (enumCode != 0) { SetupLog.Write($"pnputil /enum-drivers — код {enumCode}: {enumOutput.Trim()}"); errors++; }
            var packages = enumCode == 0 ? ParseEnumDrivers(enumOutput) : new Dictionary<string, string>();

            foreach (var inf in infNames)
            {
                if (!IsDriverStoreInfName(inf)) { SetupLog.Write($"VDD: странное имя пакета «{inf}» — пропускаем"); continue; }
                if (!IsOurPackage(packages, inf))
                {
                    // Пакета нет в списке (уже удалён / pnputil не ответил) или это не mttvdd.inf — не удаляем.
                    var original = packages.TryGetValue(inf, out var o) ? o : "нет в списке pnputil";
                    SetupLog.Write($"VDD: пакет {inf} — исходный INF «{original}», не mttvdd.inf — не удаляем");
                    continue;
                }
                // Без /force: если пакетом всё ещё пользуется какое-то устройство, Windows откажет — и правильно.
                var (code, output) = SetupProcess.Run(SysTools.Pnputil, $"/delete-driver {inf}", 120_000);
                SetupLog.Write($"pnputil /delete-driver {inf} — код {code}: {output.Trim()}");
                if (code == RebootRequired) reboot = true;
                else if (code != 0) errors++;
            }
        }

        if (errors > 0) return 1; // метку оставляем: можно повторить удаление
        ClearMarker();
        SetupLog.Write("VDD: удалён, метка снята (vdd_settings.xml оставлен)");
        return Finish(reboot);
    }

    // Перезагрузка нужна (так ответили SetupAPI/pnputil) → код 3010 и подсказка в логе.
    static int Finish(bool reboot)
    {
        if (!reboot) return 0;
        SetupLog.Write("VDD: Windows просит перезагрузку — изменения драйвера вступят в силу после перезагрузки ПК (код 3010)");
        return RebootRequired;
    }

    // ---------- Метка в реестре ----------
    // Явно 64-битный вид реестра: иначе 32-битный процесс писал бы в Wow6432Node, и метки «не было бы».

    static RegistryKey Hklm() => RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);

    static void WriteMarker(string instanceId)
    {
        using var hklm = Hklm();
        using var key = hklm.CreateSubKey(MarkerKey, writable: true);
        key.SetValue(InstanceValue, instanceId, RegistryValueKind.String);
        key.SetValue(MarkerValue, 1, RegistryValueKind.DWord);
    }

    static (bool InstalledBySideDeck, string? InstanceId) ReadMarker()
    {
        using var hklm = Hklm();
        using var key = hklm.OpenSubKey(MarkerKey);
        return (key?.GetValue(MarkerValue) is int v && v == 1, key?.GetValue(InstanceValue) as string);
    }

    static void ClearMarker()
    {
        using var hklm = Hklm();
        using var key = hklm.OpenSubKey(MarkerKey, writable: true);
        key?.DeleteValue(MarkerValue, throwOnMissingValue: false);
        key?.DeleteValue(InstanceValue, throwOnMissingValue: false);
        key?.DeleteValue(InfNameValue, throwOnMissingValue: false);
    }
}
