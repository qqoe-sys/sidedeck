using System.Diagnostics;
using System.Globalization;
using System.Security.Principal;
using System.Text;

namespace SideDeck.Pc;

/// <summary>
/// Команды установки: «SideDeck.exe --setup &lt;действие&gt; [--sid S-1-5-… | --user DOMAIN\имя]».
/// Их вызывает установщик (Inno Setup) — каждый раз отдельным запуском, уже с правами админа.
/// Ничего не показывают на экране: всё пишут в setup.log и в стандартный вывод (см. SetupLog).
/// Коды возврата: 0 — успех, 1 — ошибка, 2 — неизвестное действие (или действие не указано),
/// 3010 — успех, но нужна перезагрузка ПК (стандартный код Windows ERROR_SUCCESS_REBOOT_REQUIRED;
/// его возвращают действия драйверов, например vdd-install/vdd-uninstall, — установщик предложит перезагрузку).
/// </summary>
static class SetupCommands
{
    /// <summary>
    /// Таблица действий: имя → обработчик (получает все аргументы, возвращает код).
    /// Действия драйверов (vdd-install, pawnio-install …) добавят следующие задачи — просто новой строкой здесь.
    /// </summary>
    static readonly Dictionary<string, Func<string[], int>> Actions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["autostart-on"] = AutostartOn,
        ["autostart-off"] = _ => NeedsAdmin(() => { Autostart.Disable(); return 0; }),
        ["firewall-add"] = _ => NeedsAdmin(FirewallAdd),
        // Удаление: наши правила по имени + все правила Windows для этого SideDeck.exe (см. Firewall.RemoveArgs).
        ["firewall-remove"] = _ => NeedsAdmin(() => Firewall.Apply(Firewall.RemoveArgs(Environment.ProcessPath))),
        // Драйвер виртуального монитора: INF лежит рядом с exe в drivers\vdd (кладёт сборка/установщик).
        ["vdd-install"] = _ => NeedsAdmin(() => VddInstaller.Install(VddInstaller.DefaultInfPath)),
        ["vdd-uninstall"] = _ => NeedsAdmin(VddInstaller.Uninstall),
        // Драйвер датчиков PawnIO: официальный установщик лежит в drivers\pawnio.
        ["pawnio-install"] = _ => NeedsAdmin(() => PawnIoInstaller.Install(PawnIoInstaller.DefaultSetupPath)),
    };

    /// <summary>Есть ли такое действие (для тестов: действие зарегистрировано, а не «неизвестное»).</summary>
    internal static bool HasAction(string action) => Actions.ContainsKey(action);

    public static int Run(string[] args)
    {
        var action = args.Length > 1 ? args[1] : "";
        if (!Actions.TryGetValue(action, out var handler))
        {
            SetupLog.Write($"Неизвестное действие установки: «{action}». Есть: {string.Join(", ", Actions.Keys)}");
            return 2;
        }
        SetupLog.Write($"--setup {action}: начало (админ: {(Elevation.IsAdmin ? "да" : "нет")})");
        try
        {
            var code = handler(args);
            SetupLog.Write($"--setup {action}: " + code switch
            {
                0 => "готово",
                VddInstaller.RebootRequired => "готово, нужна перезагрузка (код 3010)",
                _ => "ошибка, код " + code,
            });
            return code;
        }
        catch (Exception e)
        {
            // Любое исключение — это код 1 и строка в логе, а не окно «программа перестала работать».
            SetupLog.Write($"--setup {action}: ошибка — {e.Message}");
            return 1;
        }
    }

    /// <summary>Значение опции «--имя значение» из аргументов, или null, если опции (или значения) нет.</summary>
    internal static string? OptionValue(string[] args, string option)
    {
        var i = Array.FindIndex(args, a => string.Equals(a, option, StringComparison.OrdinalIgnoreCase));
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    /// <summary>
    /// Пользователь для автозапуска. Значение --user обрезаем по краям: установщик берёт его из файла
    /// с выводом whoami, а там в конце перевод строки (CR/LF). --user есть, но значение пустое или отсутствует —
    /// ошибка (null + текст в error): лучше честно упасть, чем создать задачу для другого аккаунта.
    /// Без --user — текущий пользователь процесса.
    /// </summary>
    internal static string? ResolveUser(string[] args, out string? error) => ResolveUser(args, out error, SidToAccount);

    /// <summary>
    /// То же, но перевод SID → имя передаётся параметром (тест подставляет свой, без обращения к Windows).
    /// Порядок: «--sid S-1-5-…» (так делает установщик 0.6.0+) → «--user ДОМЕН\имя» (старый способ, оставлен для
    /// совместимости и ручного запуска) → текущий пользователь процесса.
    /// Почему SID: установщик узнаёт пользователя через файл, а Inno Setup читает файлы в кодировке ANSI —
    /// кириллическое имя («ПК\Иван») превратилось бы в «кракозябры», и задача создалась бы не для того аккаунта (или
    /// не создалась). SID — только латиница, цифры и дефисы, его не испортит никакая кодировка.
    /// </summary>
    internal static string? ResolveUser(string[] args, out string? error, Func<string, string> sidToAccount)
    {
        error = null;
        if (args.Contains("--sid", StringComparer.OrdinalIgnoreCase))
        {
            var sid = OptionValue(args, "--sid")?.Trim();
            if (!IsValidSidText(sid))
            {
                error = "Опция --sid задана без SID или с неправильным SID (ожидается вида S-1-5-21-…)";
                return null;
            }
            try { return sidToAccount(sid!); }
            catch (Exception e)
            {
                error = $"Не удалось найти пользователя по SID {sid}: {e.Message}";
                return null;
            }
        }
        if (!args.Contains("--user", StringComparer.OrdinalIgnoreCase)) return Autostart.CurrentUser;
        var user = OptionValue(args, "--user")?.Trim();
        if (string.IsNullOrEmpty(user))
        {
            error = "Опция --user задана без имени пользователя (ожидается «ДОМЕН\\имя», например вывод whoami)";
            return null;
        }
        return user;
    }

    /// <summary>
    /// Похоже ли на SID в текстовом виде: «S-1-» и дальше только цифры и дефисы, не длиннее 184 символов
    /// (самый длинный возможный SID — 15 частей по 10 цифр — короче). Строгая проверка: значение пришло из файла,
    /// который мог подменить кто угодно, — ничего лишнего (пробелов, кавычек, букв) не пропускаем.
    /// Принимаем только SID учётной записи пользователя: S-1-5-21-&lt;три числа компьютера/домена&gt;-&lt;номер пользователя&gt;.
    /// Встроенные (S-1-5-18 — SYSTEM, S-1-5-19/20 — службы) и группы (S-1-5-32-544 — Администраторы) отклоняем:
    /// задача «при входе» для них бессмысленна, а SYSTEM дал бы SideDeck права выше администратора.
    /// </summary>
    internal static bool IsValidSidText(string? s) =>
        s is { Length: >= 5 and <= 184 } &&
        System.Text.RegularExpressions.Regex.IsMatch(s, @"^S-1-5-21-[0-9]+-[0-9]+-[0-9]+-[0-9]+\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// SID → «ДОМЕН\имя» средствами Windows. Задачу Планировщика регистрируем по имени (как и раньше), а не по SID:
    /// имя уходит в PowerShell внутри -EncodedCommand (UTF-16), поэтому кириллица там не портится.
    /// Если такого пользователя нет — исключение IdentityNotMappedException (→ ошибка с понятным текстом).
    /// </summary>
    static string SidToAccount(string sid) =>
        new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value;

    // Задача Планировщика для пользователя, который запустил установщик (его передаёт --user).
    // Без --user — текущий пользователь процесса (например, запуск руками из командной строки администратора).
    static int AutostartOn(string[] args) => NeedsAdmin(() =>
    {
        if (ResolveUser(args, out var error) is not { } user) { SetupLog.Write(error!); return 1; }
        var exe = Environment.ProcessPath ?? throw new Exception("не удалось узнать путь к SideDeck.exe");
        Autostart.Enable(exe, user, elevateWithUac: false);
        SetupLog.Write($"Автозапуск: задача «SideDeck» для {user} → {exe}");
        return 0;
    });

    // Сначала удаляем старые правила (по имени): повторная установка не плодит дубликаты,
    // а правило от старой папки (например, out\SideDeck) заменяется новым путём.
    static int FirewallAdd()
    {
        var exe = Environment.ProcessPath ?? throw new Exception("не удалось узнать путь к SideDeck.exe");
        // С путём exe: заодно удаляем правила, которые Windows создала сама (в том числе блокирующее после «Отмена»),
        // иначе блок сильнее нашего разрешения и Wi-Fi не заработал бы.
        var removed = Firewall.Apply(Firewall.RemoveArgs(exe));
        return Firewall.Apply(Firewall.AddArgs(exe)) | removed;
    }

    // Планировщик и брандмауэр без прав админа менять нельзя. Установщик всегда админ, поэтому
    // здесь не просим UAC, а честно отвечаем ошибкой — так сразу видно, что вызвали неправильно.
    static int NeedsAdmin(Func<int> action)
    {
        if (Elevation.IsAdmin) return action();
        SetupLog.Write("Нужны права администратора: запустите команду из установщика или из окна «от имени администратора»");
        return 1;
    }
}

/// <summary>Запущена ли программа с правами администратора (после UAC или из задачи Планировщика «наивысшие права»).</summary>
static class Elevation
{
    public static bool IsAdmin
    {
        get
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }
}

/// <summary>Запуск консольной программы (netsh, schtasks, powershell) без окна, с захватом вывода.</summary>
static class SetupProcess
{
    // Консольные программы Windows пишут в OEM-кодировке (в русской Windows — 866), а не в UTF-8.
    // Без этой кодировки вместо русских сообщений netsh в логе были бы «кракозябры».
    static readonly Encoding Oem = GetOem();

    static Encoding GetOem()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); // .NET по умолчанию знает только UTF-*
            return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
        }
        catch { return Encoding.UTF8; }
    }

    public static (int Code, string Output) Run(string exe, string args, int timeoutMs = 60_000)
    {
        // exe — полный путь (SysTools.*), не просто «netsh.exe»: см. SysTools, почему.
        var psi = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Oem, StandardErrorEncoding = Oem,
        };
        using var p = Process.Start(psi) ?? throw new Exception("не удалось запустить " + exe);
        // Читаем оба потока асинхронно: если читать по очереди, программа может зависнуть, заполнив второй.
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(timeoutMs))
        {
            try { p.Kill(true); } catch { }
            return (-1, $"{exe} не ответил за {timeoutMs / 1000} с");
        }
        return (p.ExitCode, stdout.Result + stderr.Result);
    }
}
