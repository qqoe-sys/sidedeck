using System.Security.AccessControl;
using System.Security.Principal;

namespace SideDeck.Pc;

/// <summary>
/// Лог команд установки (SideDeck.exe --setup …): файл %ProgramData%\SideDeck\setup.log + стандартный вывод.
/// ProgramData, а не %APPDATA%: установщик работает от админа, и его %APPDATA% может быть чужим
/// (если при повышении прав ввели другой аккаунт). ProgramData — общая папка для всех пользователей.
/// Стандартный вывод нужен установщику (Inno Setup): у WinExe нет окна консоли, но если родительский процесс
/// перенаправил вывод, строки до него доходят.
///
/// Безопасность. В ProgramData обычный пользователь может создавать папки. Если бы он заранее создал
/// ProgramData\SideDeck (тогда он её владелец) и положил туда setup.log-ссылку на системный файл, то наш
/// админский процесс дописал бы текст в чужой файл, а при обрезке лога (>1 МБ) — удалил бы его.
/// Поэтому в стандартную папку пишем только:
///   • с правами админа (без них — только stdout);
///   • если папки нет — создаём её сами: владелец «Администраторы», полный доступ у Администраторов и SYSTEM,
///     у Пользователей только чтение, без наследования прав от ProgramData (там «Пользователи» могут создавать файлы);
///   • затем (и для созданной, и для уже существующей папки) проверяем: не ссылка (junction), владелец
///     Администраторы или SYSTEM, права ровно наши. Права НЕ чиним — если они другие, в файл не пишем;
///   • файл setup.log (если уже есть) — тоже не ссылка и с доверенным владельцем.
/// Иначе — только stdout и строка-предупреждение.
/// </summary>
static class SetupLog
{
    static readonly object Gate = new();
    static readonly string DefaultDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SideDeck");

    static readonly SecurityIdentifier Admins = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
    static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);

    /// <summary>
    /// Папка лога. SIDEDECK_SETUP_LOG_DIR — своя папка (отладка); тесты подменяют свойство напрямую.
    /// Проверки владельца действуют только для стандартной папки в ProgramData: свою папку выбрал тот, кто запускает.
    /// </summary>
    internal static string Dir { get; set; } =
        ResolveDir(Environment.GetEnvironmentVariable("SIDEDECK_SETUP_LOG_DIR"), Elevation.IsAdmin);

    /// <summary>
    /// Чистая функция выбора папки (её проверяет тест). Переменную SIDEDECK_SETUP_LOG_DIR слушаем ТОЛЬКО без прав админа.
    /// Почему: переменные окружения пользователя (HKCU\Environment) может задать сам пользователь без админа, а с ними
    /// запускается и SideDeck из задачи Планировщика «с наивысшими правами». Своя папка обходит все проверки владельца
    /// и прав (см. выше) — значит, процесс-админ дописывал бы текст туда, куда укажет пользователь (например, через
    /// ссылку на системный файл). С правами админа — всегда защищённая папка в ProgramData.
    /// </summary>
    internal static string ResolveDir(string? envDir, bool elevated) =>
        !elevated && envDir is { Length: > 0 } ? envDir : DefaultDir;

    public static void Write(string line)
    {
        var text = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}";
        WriteStdout(text);
        try
        {
            lock (Gate)
            {
                var isDefault = string.Equals(Path.GetFullPath(Dir), Path.GetFullPath(DefaultDir), StringComparison.OrdinalIgnoreCase);
                if (isDefault && !PrepareSecureDir(out var why))
                {
                    WriteStdout($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} (setup.log не пишется: {why})");
                    return;
                }
                Directory.CreateDirectory(Dir);
                var path = Path.Combine(Dir, "setup.log");
                if (File.Exists(path) && new FileInfo(path).Length > 1_000_000) File.Delete(path); // не даём логу расти
                if (isDefault && !File.Exists(path)) CreateOwnedFile(path);
                File.AppendAllText(path, text + Environment.NewLine);
            }
        }
        catch { /* лог не должен ронять установку */ }
    }

    static void WriteStdout(string text)
    {
        try { Console.Out.WriteLine(text); Console.Out.Flush(); } catch { /* вывода может не быть */ }
    }

    /// <summary>Доверенный владелец — только группа «Администраторы» или SYSTEM (обычный пользователь — нет, даже тот же самый).</summary>
    internal static bool IsTrustedOwner(SecurityIdentifier? owner) => owner != null && (owner == Admins || owner == LocalSystem);

    /// <summary>
    /// Можно ли писать в setup.log (чистая функция, её проверяют тесты):
    /// папка — не ссылка, с доверенным владельцем и ровно с нашим ACL (aclMatches);
    /// файл, если он уже есть, — тоже не ссылка и с доверенным владельцем.
    /// </summary>
    internal static bool CanWriteFile(bool dirIsLink, SecurityIdentifier? dirOwner, bool aclMatches,
        bool fileExists, bool fileIsLink, SecurityIdentifier? fileOwner) =>
        !dirIsLink && IsTrustedOwner(dirOwner) && aclMatches && (!fileExists || (!fileIsLink && IsTrustedOwner(fileOwner)));

    /// <summary>
    /// Совпадают ли права папки с теми, что ставит SecureAcl (чистая функция над объектом в памяти):
    /// наследование выключено, ни одного унаследованного правила, ровно три разрешающих правила —
    /// Администраторы и SYSTEM полный доступ, Пользователи чтение (с наследованием на вложенные папки и файлы).
    /// Любое отличие (например, Пользователям разрешили запись) — «не наш ACL», и мы туда не пишем.
    /// </summary>
    internal static bool AclMatches(DirectorySecurity sec)
    {
        if (!sec.AreAccessRulesProtected) return false;
        var rules = sec.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>().ToList();
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        (SecurityIdentifier Sid, FileSystemRights Rights)[] expected =
            [(Admins, FileSystemRights.FullControl), (LocalSystem, FileSystemRights.FullControl), (Users, FileSystemRights.ReadAndExecute)];
        return rules.Count == expected.Length && expected.All(e => rules.Any(r =>
            !r.IsInherited && r.AccessControlType == AccessControlType.Allow &&
            // Windows сама добавляет право Synchronize к разрешающим правилам (ReadAndExecute → ReadAndExecute, Synchronize),
            // поэтому сравниваем без него.
            (SecurityIdentifier)r.IdentityReference == e.Sid &&
            (r.FileSystemRights | FileSystemRights.Synchronize) == (e.Rights | FileSystemRights.Synchronize) &&
            r.InheritanceFlags == inherit && r.PropagationFlags == PropagationFlags.None));
    }

    // Права папки: Администраторы и SYSTEM — полный доступ, Пользователи — чтение; наследование от ProgramData выключено.
    internal static DirectorySecurity SecureAcl()
    {
        var sec = new DirectorySecurity();
        sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        sec.SetOwner(Admins);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        sec.AddAccessRule(new FileSystemAccessRule(Admins, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        sec.AddAccessRule(new FileSystemAccessRule(LocalSystem, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        sec.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
        return sec;
    }

    /// <summary>
    /// Готовит стандартную папку. Если её нет — создаём с безопасными правами (ACL ставится ТОЛЬКО здесь, при создании).
    /// Затем — и для только что созданной, и для уже существующей — проверяем фактическое состояние:
    /// Create не падает, если папку успели создать до нас (гонка: обычный пользователь мог в этот миг сделать
    /// junction в защищённую папку), и тогда наш ACL не применён. Поэтому «создали» ≠ «можно писать».
    /// Права существующей папки НЕ чиним: если они не точно наши — пишем только в stdout.
    /// </summary>
    static bool PrepareSecureDir(out string why)
    {
        why = "";
        if (!Elevation.IsAdmin) { why = "нет прав администратора"; return false; }
        var dir = new DirectoryInfo(DefaultDir);
        if (!dir.Exists) dir.Create(SecureAcl()); // FileSystemAclExtensions: папка сразу с нужным владельцем и правами
        dir.Refresh();                             // DirectoryInfo кэширует атрибуты — перечитываем после Create

        var dirIsLink = dir.Attributes.HasFlag(FileAttributes.ReparsePoint);
        var dirSec = dirIsLink ? null : dir.GetAccessControl(); // у ссылки владельца/права не читаем — она и так отвергается
        var dirOwner = dirSec?.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        var aclMatches = dirSec != null && AclMatches(dirSec);
        var file = new FileInfo(Path.Combine(DefaultDir, "setup.log"));
        var fileIsLink = file.Exists && file.Attributes.HasFlag(FileAttributes.ReparsePoint);
        var fileOwner = file.Exists && !fileIsLink ? file.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier : null;
        if (!CanWriteFile(dirIsLink, dirOwner, aclMatches, file.Exists, fileIsLink, fileOwner))
        {
            why = $"у папки {DefaultDir} или setup.log чужой владелец, не наши права или это ссылка";
            return false;
        }
        return true;
    }

    // Новый setup.log сразу с владельцем «Администраторы»: по политике Windows владельцем мог бы стать сам
    // пользователь-админ, и при следующем запуске проверка владельца отвергла бы наш же файл.
    static void CreateOwnedFile(string path)
    {
        var sec = new FileSecurity();
        sec.SetOwner(Admins);
        sec.AddAccessRule(new FileSystemAccessRule(Admins, FileSystemRights.FullControl, AccessControlType.Allow));
        sec.AddAccessRule(new FileSystemAccessRule(LocalSystem, FileSystemRights.FullControl, AccessControlType.Allow));
        sec.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.ReadAndExecute, AccessControlType.Allow));
        using var _ = new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.AppendData | FileSystemRights.Synchronize,
            FileShare.Read, 4096, FileOptions.None, sec);
    }
}
