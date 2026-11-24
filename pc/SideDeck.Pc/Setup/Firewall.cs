using System.Text.RegularExpressions;

namespace SideDeck.Pc;

/// <summary>
/// Правила брандмауэра Windows для SideDeck через «netsh advfirewall firewall».
/// Входящие соединения разрешаем только программе SideDeck.exe и только в профиле «Частная сеть»
/// (домашний Wi-Fi). В «Общедоступной» сети (кафе, гостиница) Wi-Fi-подключение работать не будет — так безопаснее.
/// Порты: TCP 47800 — сервер (WebSocket), UDP 47801 — поиск ПК телефоном, TCP 47802 — видео второго экрана.
/// По USB брандмауэр не участвует (adb reverse идёт через 127.0.0.1).
/// Почему netsh, а не COM HNetCfg.FwPolicy2: netsh есть в любой Windows, его аргументы — просто строки,
/// которые легко проверить тестом, а вывод сразу попадает в лог.
/// </summary>
static class Firewall
{
    // Все правила начинаются со «SideDeck» — так их легко найти в «Мониторе брандмауэра» и удалить по имени.
    static readonly (string Name, string Proto, int Port)[] Rules =
    [
        ("SideDeck (TCP 47800)", "TCP", 47800),
        ("SideDeck (UDP 47801)", "UDP", 47801),
        ("SideDeck (TCP 47802)", "TCP", 47802),
    ];

    /// <summary>Аргументы netsh для добавления правил (одна строка = один запуск netsh).</summary>
    public static IReadOnlyList<string> AddArgs(string exePath) =>
        Rules.Select(r =>
            $"advfirewall firewall add rule name=\"{r.Name}\" dir=in action=allow program=\"{exePath}\" " +
            $"protocol={r.Proto} localport={r.Port} profile=private enable=yes").ToList();

    /// <summary>
    /// Аргументы netsh для удаления наших правил — по имени, без пути к exe: так удалятся и правила от старой
    /// копии из другой папки.
    /// Если передан exePath — ещё одна строка: удалить ВСЕ правила для этой программы, как бы они ни назывались.
    /// Зачем: при первом запуске без нашего правила Windows сама спрашивает «Разрешить доступ?» и создаёт СВОИ
    /// правила для SideDeck.exe (разрешающие, а после «Отмена» — блокирующие). Они не удалились бы по нашему имени,
    /// пережили бы удаление программы, а блокирующее правило в брандмауэре сильнее разрешающего — Wi-Fi не заработал бы
    /// даже после повторной установки с галочкой.
    /// </summary>
    public static IReadOnlyList<string> RemoveArgs(string? exePath = null)
    {
        var list = Rules.Select(r => $"advfirewall firewall delete rule name=\"{r.Name}\"").ToList();
        if (!string.IsNullOrEmpty(exePath)) list.Add(ProgramRemoveArgs(exePath));
        return list;
    }

    /// <summary>«delete rule name=all program=…» — все правила (входящие и исходящие) с этим путём программы.</summary>
    internal static string ProgramRemoveArgs(string exePath) =>
        $"advfirewall firewall delete rule name=all program=\"{exePath}\"";

    /// <summary>Имя правила из строки аргументов (значение name="…"), иначе null.</summary>
    internal static string? RuleName(string netshArgs) =>
        Regex.Match(netshArgs, "name=\"([^\"]*)\"") is { Success: true } m ? m.Groups[1].Value : null;

    /// <summary>
    /// Запускает netsh для каждой строки. 0 — всё получилось, 1 — была ошибка (остальные строки всё равно выполняются).
    /// Удаление отсутствующего правила — не ошибка: netsh в этом случае возвращает 1 с текстом «No rules match…»,
    /// но текст зависит от языка Windows, поэтому проверяем иначе — спрашиваем «show rule» с тем же именем:
    /// если и его нет, значит правила просто не было.
    /// </summary>
    public static int Apply(IEnumerable<string> netshArgs)
    {
        var result = 0;
        foreach (var args in netshArgs)
        {
            // Полный путь C:\Windows\System32\netsh.exe — см. SysTools (команды идут с правами админа).
            var (code, output) = SetupProcess.Run(SysTools.Netsh, args);
            if (code == 0) { SetupLog.Write($"netsh {args} — OK"); continue; }

            // «Удалить все правила программы»: netsh отвечает ошибкой и тогда, когда таких правил просто нет
            // (обычный случай), а «show rule» по пути программы искать не умеет. Поэтому это не ошибка — только строка в логе.
            if (args.StartsWith("advfirewall firewall delete rule name=all program=", StringComparison.OrdinalIgnoreCase))
            {
                SetupLog.Write($"netsh {args} — правил для программы нет (код {code})");
                continue;
            }

            var isDelete = args.StartsWith("advfirewall firewall delete rule", StringComparison.OrdinalIgnoreCase);
            if (isDelete && RuleName(args) is { } name &&
                SetupProcess.Run(SysTools.Netsh, $"advfirewall firewall show rule name=\"{name}\"").Code != 0)
            {
                SetupLog.Write($"Правила «{name}» нет — удалять нечего");
                continue;
            }
            SetupLog.Write($"netsh {args} — ошибка {code}: {output.Trim()}");
            result = 1;
        }
        return result;
    }
}
