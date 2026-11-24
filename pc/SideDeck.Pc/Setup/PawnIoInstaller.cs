using Microsoft.Win32;

namespace SideDeck.Pc;

/// <summary>
/// Установка драйвера датчиков PawnIO (нужен LibreHardwareMonitor для температуры CPU) для
/// «SideDeck.exe --setup pawnio-install». Ставим официальным установщиком PawnIO_setup.exe 2.2.0
/// (namazso/PawnIO.Setup), он лежит рядом с exe в drivers\pawnio\ (его туда кладёт сборка из tools\pawnio).
/// Сами драйвер не распаковываем и не подписываем — всё делает официальный установщик.
/// Удаление не делаем: PawnIO общий (его используют и другие программы), чужое не трогаем.
/// </summary>
static class PawnIoInstaller
{
    /// <summary>
    /// Ключи тихой установки из справки PawnIO_setup.exe: «-install» — поставить,
    /// «-silent» — без окон, даже при ошибке. «-unrestricted» (снимает ограничение на доступ к драйверу
    /// для всех программ) НЕ используем — это ослабляет безопасность.
    /// </summary>
    public const string SilentArgs = "-install -silent";

    /// <summary>Сколько ждём установщик, мс (по заданию — до 120 с).</summary>
    const int TimeoutMs = 120_000;

    /// <summary>Путь к установщику рядом с exe: &lt;папка SideDeck.exe&gt;\drivers\pawnio\PawnIO_setup.exe.</summary>
    public static string DefaultSetupPath =>
        Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory, "drivers", "pawnio", "PawnIO_setup.exe");

    /// <summary>
    /// Стоит ли PawnIO: есть драйверная служба «PawnIO» ИЛИ ключ удаления «PawnIO». Только чтение, права админа не нужны.
    /// Служба-драйвер НЕ видна через Get-Service/GetServices() (там только Win32-службы), а пакета ServiceController
    /// в проекте нет — поэтому смотрим прямо её ключ HKLM\SYSTEM\CurrentControlSet\Services\PawnIO
    /// (так хранятся все службы и драйверы). Реестр — в 64-битном виде.
    /// </summary>
    public static bool IsInstalled() =>
        KeyExists(@"SYSTEM\CurrentControlSet\Services\PawnIO") ||
        KeyExists(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO");

    static bool KeyExists(string path)
    {
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = hklm.OpenSubKey(path);
            return key != null;
        }
        catch { return false; }
    }

    /// <summary>
    /// pawnio-install: уже стоит — 0 без запуска; нет файла — 1; иначе запускаем установщик тихо.
    /// Код: 0 — готово, 3010 — готово, нужна перезагрузка, остальное — 1 (ошибка).
    /// </summary>
    public static int Install(string setupPath) => Install(setupPath, IsInstalled, SetupProcess.Run);

    /// <summary>То же, но «стоит ли» и «запуск процесса» подставляются (для тестов — без настоящей установки).</summary>
    internal static int Install(string setupPath, Func<bool> isInstalled, Func<string, string, int, (int Code, string Output)> run)
    {
        if (isInstalled())
        {
            SetupLog.Write("PawnIO: уже стоит — ничего не ставим");
            return 0;
        }
        if (!File.Exists(setupPath)) { SetupLog.Write($"PawnIO: нет установщика {setupPath}"); return 1; }

        var (code, output) = run(setupPath, SilentArgs, TimeoutMs);
        SetupLog.Write($"PawnIO_setup {SilentArgs} — код {code}: {output.Trim()}");
        return code switch
        {
            0 => 0,
            VddInstaller.RebootRequired => VddInstaller.RebootRequired,
            _ => 1,
        };
    }
}
