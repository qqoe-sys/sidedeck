using System.ComponentModel;
using System.Diagnostics;

namespace SideDeck.Pc;

/// <summary>
/// Помощники для пунктов трея «Установить драйвер монитора / датчиков» (для тех, кто взял zip без установщика).
/// Установка драйвера требует админа, а трей работает без прав, поэтому запускаем сам SideDeck.exe
/// с «--setup vdd-install|pawnio-install» через ShellExecute с глаголом runas (окно UAC) и ждём его код.
/// </summary>
static class DriverTray
{
    /// <summary>Лежат ли файлы драйвера монитора рядом с exe (иначе пункт бессмыслен — скрываем).</summary>
    public static bool VddFilesPresent() => File.Exists(VddInstaller.DefaultInfPath);

    /// <summary>Лежит ли установщик PawnIO рядом с exe.</summary>
    public static bool PawnIoFilesPresent() => File.Exists(PawnIoInstaller.DefaultSetupPath);

    /// <summary>Показывать ли пункт установки драйвера монитора: файлы есть и сам драйвер ещё не стоит.</summary>
    public static bool ShowVdd() => VddFilesPresent() && !VddInstaller.IsInstalled(VddInstaller.HardwareId);

    /// <summary>Показывать ли пункт установки драйвера датчиков.</summary>
    public static bool ShowPawnIo() => PawnIoFilesPresent() && !PawnIoInstaller.IsInstalled();

    /// <summary>
    /// Запускает «SideDeck.exe --setup &lt;action&gt;» с запросом прав админа и ждёт завершения.
    /// Возвращает код процесса; null — человек нажал «Нет» в окне UAC (Win32Exception 1223): тогда молчим.
    /// Блокирует поток до конца установки (до пары минут) — вызывать не из потока интерфейса.
    /// </summary>
    public static int? RunElevated(string action)
    {
        var exe = Environment.ProcessPath ?? throw new Exception("не удалось узнать путь к SideDeck.exe");
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe, $"--setup {action}")
            {
                UseShellExecute = true, // нужно для Verb = runas
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            });
            if (p == null) return 1;
            p.WaitForExit();
            return p.ExitCode;
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223) { return null; } // ERROR_CANCELLED: UAC «Нет»
    }

    /// <summary>Короткий текст результата для всплывающего сообщения.</summary>
    public static string ResultText(int code) => code switch
    {
        0 => Lang.T("Готово.", "Done."),
        VddInstaller.RebootRequired => Lang.T("Готово, нужна перезагрузка ПК.", "Done, please restart the PC."),
        _ => Lang.T($"Не получилось (код {code}). Подробности в ", $"Failed (code {code}). Details in ") + $"{Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SideDeck", "setup.log")}",
    };
}
