using SideDeck.Pc;
using Xunit;

namespace SideDeck.Tests;

/// <summary>
/// Команды установки (SideDeck.exe --setup …) и сигнал выхода (--exit).
/// Здесь проверяется только «чистая» логика: построение скрипта/аргументов и разбор команд.
/// Настоящие действия (Планировщик, брандмауэр) тесты НЕ запускают — они меняют систему.
/// </summary>
public class SetupTests
{
    const string Exe = @"C:\Program Files\SideDeck\SideDeck.exe";

    [Fact]
    public void AutostartScriptEscapes()
    {
        var s = Autostart.BuildScript(Exe, @"PC\ТестовыйПользователь O'Neil");
        Assert.Contains(@"'C:\Program Files\SideDeck\SideDeck.exe'", s);
        Assert.Contains(@"'PC\ТестовыйПользователь O''Neil'", s); // одинарная кавычка внутри '…' в PowerShell удваивается
        Assert.Contains("-ExecutionTimeLimit 0", s);
        Assert.Contains("-RunLevel Highest", s);
        Assert.Contains("-TaskName 'SideDeck'", s);
    }

    [Fact]
    public void FirewallArgsQuotePath()
    {
        var lines = Firewall.AddArgs(Exe);
        Assert.Equal(3, lines.Count);
        Assert.All(lines, l =>
        {
            Assert.Contains($"program=\"{Exe}\"", l);
            Assert.Contains("profile=private", l);
            Assert.Contains("dir=in action=allow", l);
            Assert.StartsWith("advfirewall firewall add rule name=\"SideDeck", l);
        });
        Assert.Contains(lines, l => l.Contains("protocol=TCP localport=47800"));
        Assert.Contains(lines, l => l.Contains("protocol=TCP localport=47802"));
        Assert.Contains(lines, l => l.Contains("protocol=UDP localport=47801"));
    }

    [Fact]
    public void FirewallRemoveIsIdempotentArgs()
    {
        var lines = Firewall.RemoveArgs();
        Assert.Equal(3, lines.Count);
        Assert.All(lines, l =>
        {
            Assert.StartsWith("advfirewall firewall delete rule name=\"SideDeck", l);
            Assert.DoesNotContain("program=", l); // удаление не зависит от пути exe
        });
        // Удаляем ровно те правила, что добавляем: имена совпадают.
        var addNames = Firewall.AddArgs(Exe).Select(Firewall.RuleName).ToHashSet();
        var removeNames = lines.Select(Firewall.RuleName).ToHashSet();
        Assert.Equal(addNames, removeNames);
    }

    [Fact]
    public void UnknownSetupActionReturns2()
    {
        Assert.Equal(2, SetupCommands.Run(["--setup", "nope"]));
        Assert.Equal(2, SetupCommands.Run(["--setup"]));
    }

    [Fact]
    public void ParsesUserOption()
    {
        Assert.Equal(@"PC\ТестовыйПользователь", SetupCommands.OptionValue(["--setup", "autostart-on", "--user", @"PC\ТестовыйПользователь"], "--user"));
        Assert.Null(SetupCommands.OptionValue(["--setup", "autostart-on"], "--user"));
        Assert.Null(SetupCommands.OptionValue(["--setup", "autostart-on", "--user"], "--user")); // значения нет
    }

    [Fact]
    public void SetupLogWritesToOverriddenDir()
    {
        SetupLog.Write("проверка лога");
        Assert.StartsWith(Path.GetTempPath(), SetupLog.Dir, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("проверка лога", File.ReadAllText(Path.Combine(SetupLog.Dir, "setup.log")));
    }

    [Fact]
    public void ExitSignalStopsWaiter()
    {
        var name = @"Local\SideDeck.Exit.Test-" + Guid.NewGuid();
        using var fired = new ManualResetEventSlim();
        Assert.Equal(ExitSignal.Result.NotRunning, ExitSignal.Signal(name)); // слушателя ещё нет
        using (var listener = new ExitListener(name, fired.Set))
        {
            Assert.Equal(ExitSignal.Result.Sent, ExitSignal.Signal(name));
            Assert.True(fired.Wait(TimeSpan.FromSeconds(1)));
        }
        Assert.Equal(ExitSignal.Result.NotRunning, ExitSignal.Signal(name)); // после Dispose событие закрыто
    }

    // --- Исправления после ревью ---

    [Theory]
    [InlineData("O’Neil")] // U+2019 — PowerShell считает его одинарной кавычкой
    [InlineData("O‘Neil")] // U+2018
    [InlineData("O‚Neil")] // U+201A
    [InlineData("O‛Neil")] // U+201B
    public void AutostartScriptEscapesUnicodeQuotes(string name)
    {
        var q = name[1];
        var s = Autostart.BuildScript($@"C:\Apps{q}\SideDeck.exe", $@"PC\{name}");
        Assert.Contains($@"'C:\Apps{q}{q}\SideDeck.exe'", s);
        Assert.Contains($@"'PC\O{q}{q}Neil'", s);
    }

    [Fact]
    public void SetupLogTrustsOnlyAdminsOrSystem()
    {
        var ba = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid, null);
        var sy = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.LocalSystemSid, null);
        var users = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinUsersSid, null);
        var me = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
        Assert.True(SetupLog.IsTrustedOwner(ba));
        Assert.True(SetupLog.IsTrustedOwner(sy));
        Assert.False(SetupLog.IsTrustedOwner(users));
        Assert.False(SetupLog.IsTrustedOwner(me)); // обычный пользователь — даже тот же самый — не доверенный владелец
        Assert.False(SetupLog.IsTrustedOwner(null));

        // Папка: доверенный владелец, не ссылка, наш ACL. Файл: если есть — тоже доверенный владелец и не ссылка.
        // Одинаково для «папку только что создали мы» и «папка уже была»: решение принимается по фактическому состоянию.
        Assert.True(SetupLog.CanWriteFile(false, ba, true, false, false, null));
        Assert.True(SetupLog.CanWriteFile(false, sy, true, true, false, ba));
        Assert.False(SetupLog.CanWriteFile(false, me, true, false, false, null));   // папку создал пользователь
        Assert.False(SetupLog.CanWriteFile(true, ba, true, false, false, null));    // папка — ссылка (junction)
        Assert.False(SetupLog.CanWriteFile(false, ba, false, false, false, null));  // ACL не наш — не чиним, не пишем
        Assert.False(SetupLog.CanWriteFile(false, ba, true, true, true, ba));       // setup.log — ссылка
        Assert.False(SetupLog.CanWriteFile(false, ba, true, true, false, me));      // setup.log подложил пользователь
    }

    [Fact]
    public void SetupLogAclMustMatchExactly()
    {
        // Всё в памяти, без настоящих папок: DirectorySecurity — просто объект с правилами.
        Assert.True(SetupLog.AclMatches(SetupLog.SecureAcl()));

        var users = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinUsersSid, null);
        const System.Security.AccessControl.InheritanceFlags inh =
            System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit;

        var writable = SetupLog.SecureAcl(); // Пользователям добавили запись — уже не наш ACL
        writable.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(users,
            System.Security.AccessControl.FileSystemRights.Modify, inh, System.Security.AccessControl.PropagationFlags.None,
            System.Security.AccessControl.AccessControlType.Allow));
        Assert.False(SetupLog.AclMatches(writable));

        var inherits = SetupLog.SecureAcl(); // наследование от ProgramData включено
        inherits.SetAccessRuleProtection(false, false);
        Assert.False(SetupLog.AclMatches(inherits));

        var missing = SetupLog.SecureAcl(); // нет правила для Пользователей — тоже «не наш»
        missing.PurgeAccessRules(users);
        Assert.False(SetupLog.AclMatches(missing));

        Assert.False(SetupLog.AclMatches(new System.Security.AccessControl.DirectorySecurity())); // пустой/чужой
    }

    [Fact]
    public void ExitAccessDeniedIsCode3()
    {
        Assert.Equal(0, ExitSignal.ExitCode(ExitSignal.Result.Sent));
        Assert.Equal(1, ExitSignal.ExitCode(ExitSignal.Result.NotRunning));
        Assert.Equal(3, ExitSignal.ExitCode(ExitSignal.Result.AccessDenied));

        // Настоящий отказ доступа: событие, которое может ставить только SYSTEM.
        var name = @"Local\SideDeck.Exit.Test-" + Guid.NewGuid();
        var sec = new System.Security.AccessControl.EventWaitHandleSecurity();
        sec.AddAccessRule(new System.Security.AccessControl.EventWaitHandleAccessRule(
            new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.LocalSystemSid, null),
            System.Security.AccessControl.EventWaitHandleRights.FullControl, System.Security.AccessControl.AccessControlType.Allow));
        using var ev = System.Threading.EventWaitHandleAcl.Create(false, EventResetMode.AutoReset, name, out _, sec);
        Assert.Equal(ExitSignal.Result.AccessDenied, ExitSignal.Signal(name));
    }

    [Fact]
    public void UserOptionIsTrimmedAndRequired()
    {
        Assert.Equal(@"PC\ТестовыйПользователь", SetupCommands.ResolveUser(["--setup", "autostart-on", "--user", "  PC\\ТестовыйПользователь\r\n"], out var err));
        Assert.Null(err);
        Assert.Null(SetupCommands.ResolveUser(["--setup", "autostart-on", "--user", " \r\n"], out err));
        Assert.NotNull(err);
        Assert.Null(SetupCommands.ResolveUser(["--setup", "autostart-on", "--user"], out err)); // --user без значения
        Assert.NotNull(err);
        Assert.Equal(Autostart.CurrentUser, SetupCommands.ResolveUser(["--setup", "autostart-on"], out err)); // без --user
        Assert.Null(err);
    }

    [Fact]
    public void TaskQueryTimeoutIsError()
    {
        Assert.True(Autostart.TaskExists(0));
        Assert.False(Autostart.TaskExists(1)); // schtasks: задачи нет
        Assert.Throws<Exception>(() => Autostart.TaskExists(-1)); // schtasks не ответил — не «задачи нет»
    }

    // ---------- Драйвер виртуального монитора (VDD) ----------

    [Fact]
    public void HardwareIdFromInfModels()
    {
        const string text = """
            [Version]
            Class=Display

            [Manufacturer]
            %Vendor%=Models,NTamd64.10.0

            [Models.NTamd64.10.0]
            %Display%=ExampleInstall, Root\MttVDD ; комментарий после ID
            """;
        Assert.Equal(@"Root\MttVDD", VddInstaller.HardwareIdFromInf(text, "NTamd64"));
        Assert.Equal(VddInstaller.HardwareId, VddInstaller.HardwareIdFromInf(text, "NTamd64"));
        Assert.Null(VddInstaller.HardwareIdFromInf(text, "NTarm64"));
        Assert.Null(VddInstaller.HardwareIdFromInf("[Version]\r\nClass=Display\r\n", "NTamd64"));
    }

    [Fact]
    public void VddSettingsWrittenOnlyWhenMissing()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "sidedeck-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(tmp, "VirtualDisplayDriver", "vdd_settings.xml");
            Assert.True(VddSettingsFile.WriteIfMissing(path));            // файла нет — создан (вместе с папкой)
            Assert.Contains("<width>2340</width>", File.ReadAllText(path));

            File.WriteAllText(path, "X");                                 // файл человека — не трогаем
            Assert.False(VddSettingsFile.WriteIfMissing(path));
            Assert.Equal("X", File.ReadAllText(path));
        }
        finally { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); }
    }

    [Fact]
    public void DefaultXmlIsValidXml()
    {
        var doc = System.Xml.Linq.XDocument.Parse(VddSettingsFile.DefaultXml());
        var root = doc.Root!;
        Assert.Equal("vdd_settings", root.Name.LocalName);
        Assert.Equal("1", root.Element("monitors")!.Element("count")!.Value);
        Assert.Equal("default", root.Element("gpu")!.Element("friendlyname")!.Value);
        Assert.Equal(["60", "90", "120", "144"], root.Element("global")!.Elements("g_refresh_rate").Select(e => e.Value));
        var res = root.Element("resolutions")!.Elements("resolution")
            .Select(r => (r.Element("width")!.Value, r.Element("height")!.Value, r.Element("refresh_rate")!.Value)).ToList();
        Assert.Equal(14, res.Count);
        Assert.Contains(("2560", "1600", "60"), res);
        Assert.Contains(("2048", "1536", "60"), res);
        Assert.Contains(("2340", "1080", "60"), res);
        Assert.Contains(("2560", "1440", "60"), res);
        Assert.All(res, r => Assert.Equal("60", r.Item3));
        Assert.NotNull(root.Element("options"));
    }

    [Fact]
    public void UninstallSkipsForeignVdd()
    {
        const string owned = @"ROOT\SIDEDECKVDD\0123456789abcdef0123456789abcdef";
        Assert.False(VddInstaller.ShouldUninstall(false, owned));
        Assert.False(VddInstaller.ShouldUninstall(true, null));
        Assert.False(VddInstaller.ShouldUninstall(true, @"ROOT\DISPLAY\0000"));
        Assert.True(VddInstaller.ShouldUninstall(true, owned));
    }

    [Fact]
    public void InstallPlanByNodes()
    {
        Assert.Equal(VddInstaller.InstallPlan.CreateNew, VddInstaller.Decide([]));
        Assert.Equal(VddInstaller.InstallPlan.Skip, VddInstaller.Decide(["oem67.inf"]));
        Assert.Equal(VddInstaller.InstallPlan.Skip, VddInstaller.Decide([null, "oem67.inf"])); // есть узел с драйвером — рабочий VDD
        Assert.Equal(VddInstaller.InstallPlan.LeaveBroken, VddInstaller.Decide([null]));     // прерванная установка («код 28»)
        Assert.Equal(VddInstaller.InstallPlan.LeaveBroken, VddInstaller.Decide([null, null]));
    }

    [Fact]
    public void ParsesPnputilEnumDrivers()
    {
        // Синтетический пример английского вывода pnputil с CRLF.
        const string en = "Microsoft PnP Utility\r\n\r\n" +
            "Published Name:     oem72.inf\r\nOriginal Name:      amd3dvcache.inf\r\n\r\n" +
            "Published Name:     oem67.inf\r\nOriginal Name:      mttvdd.inf\r\nProvider Name:      MikeTheTech\r\n" +
            "Class Name:         Display\r\nDriver Version:     12/24/2024 11.30.4.434\r\n\r\n";
        var p = VddInstaller.ParseEnumDrivers(en);
        Assert.Equal(2, p.Count);
        Assert.Equal("mttvdd.inf", p["oem67.inf"]);
        Assert.Equal("amd3dvcache.inf", p["OEM72.INF"]); // без учёта регистра
        Assert.True(VddInstaller.IsOurPackage(p, "oem67.inf"));
        Assert.False(VddInstaller.IsOurPackage(p, "oem72.inf")); // чужой пакет
        Assert.False(VddInstaller.IsOurPackage(p, "oem99.inf")); // нет в списке

        // Локализованные подписи — разбор по порядку полей, подписи не важны.
        const string ru = "Служебная программа PnP (Майкрософт)\n\n" +
            "Опубликованное имя:     oem67.inf\nИсходное имя:      MttVDD.inf\nПоставщик:     MikeTheTech\n";
        Assert.True(VddInstaller.IsOurPackage(VddInstaller.ParseEnumDrivers(ru), "oem67.inf"));

        // Блок, где первое поле — не oemNN.inf, пропускается.
        Assert.Empty(VddInstaller.ParseEnumDrivers("Name: something\nOriginal: mttvdd.inf\n"));
    }

    [Fact]
    public void DeviceHelpersParseSafely()
    {
        // REG_MULTI_SZ туда и обратно
        var bytes = DeviceSetup.ToMultiSz(@"Root\MttVDD", "MttVDD");
        Assert.Equal([@"Root\MttVDD", "MttVDD"], DeviceSetup.ParseMultiSz(bytes, bytes.Length));
        // в pnputil /delete-driver уходит только имя пакета хранилища
        Assert.True(VddInstaller.IsDriverStoreInfName("oem67.inf"));
        Assert.False(VddInstaller.IsDriverStoreInfName(@"C:\Windows\inf\display.inf"));
        Assert.False(VddInstaller.IsDriverStoreInfName("oem1.inf /force"));
        Assert.False(VddInstaller.IsDriverStoreInfName(null));
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void DetectsInstalledVddOnThisPc()
    {
        // Проверка для ПК с установленным VDD. Права администратора не нужны.
        Assert.True(VddInstaller.IsInstalled(@"Root\MttVDD"));
        Assert.False(VddInstaller.IsInstalled(@"Root\SideDeckNoSuchDevice"));
    }

    [Fact]
    public void VddActionsRegistered()
    {
        // Без прав админа действия отвечают 1 («нужны права»), но не 2 («неизвестное действие»).
        Assert.True(SetupCommands.HasAction("vdd-install"));
        Assert.True(SetupCommands.HasAction("vdd-uninstall"));
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void DetectsPawnIoOnThisPc() =>
        // Проверка для ПК с установленным PawnIO.
        Assert.True(PawnIoInstaller.IsInstalled());

    [Fact]
    public void PawnIoInstallSkipsWhenInstalled()
    {
        var started = false;
        var code = PawnIoInstaller.Install(@"C:\нет\PawnIO_setup.exe", () => true, (_, _, _) => { started = true; return (0, ""); });
        Assert.Equal(0, code);
        Assert.False(started); // уже стоит — установщик не запускается
    }

    [Fact]
    public void PawnIoInstallRunsSilentSetupWhenMissing()
    {
        var setup = Path.GetTempFileName(); // файл должен существовать
        try
        {
            string? gotArgs = null;
            var code = PawnIoInstaller.Install(setup, () => false, (_, a, _) => { gotArgs = a; return (0, ""); });
            Assert.Equal(0, code);
            Assert.Equal(PawnIoInstaller.SilentArgs, gotArgs);
            Assert.DoesNotContain("-unrestricted", gotArgs);
            // код установщика, отличный от 0, — ошибка; 3010 пробрасывается
            Assert.Equal(1, PawnIoInstaller.Install(setup, () => false, (_, _, _) => (5, "x")));
            Assert.Equal(3010, PawnIoInstaller.Install(setup, () => false, (_, _, _) => (3010, "")));
            // нет файла — ошибка, процесс не запускается
            Assert.Equal(1, PawnIoInstaller.Install(setup + ".нет", () => false, (_, _, _) => (0, "")));
        }
        finally { File.Delete(setup); }
    }

    [Fact]
    public void PawnIoActionRegistered() => Assert.True(SetupCommands.HasAction("pawnio-install"));

    // ---------- Исправления итогового ревью ----------

    [Theory]
    [InlineData("S-1-5-21-1004336348-1177238915-682003330-1001", true)]
    [InlineData("S-1-5-21-1-2-3-4", true)]                      // самый короткий SID пользователя
    [InlineData("S-1-5-18", false)]                             // SYSTEM — встроенная, не пользователь
    [InlineData("S-1-5-19", false)]                             // LOCAL SERVICE
    [InlineData("S-1-5-32-544", false)]                         // группа «Администраторы»
    [InlineData("S-1-5-21-1-2-3", false)]                       // нет номера пользователя
    [InlineData("S-1-5-21-1-2-3-4-5", false)]                   // лишняя часть
    [InlineData("S-1-12-1-1-2-3-4", false)]                     // не S-1-5-21
    [InlineData("S-1-5-21-1-2-3-1001\n", false)]   // перевод строки в конце — не пропускаем ($ в .NET его бы пропустил)
    [InlineData("S-1-5-21 -1001", false)]
    [InlineData("S-1-5-21-1001\"", false)]
    [InlineData("S-1-5-", false)]
    [InlineData("S-1-", false)]
    [InlineData("s-1-5-18", false)]               // Windows пишет «S» заглавной
    [InlineData("S-2-5-18", false)]
    [InlineData("PC\\ТестовыйПользователь", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void SidTextValidatedStrictly(string? sid, bool ok) => Assert.Equal(ok, SetupCommands.IsValidSidText(sid));

    [Fact]
    public void SidTooLongRejected() =>
        Assert.False(SetupCommands.IsValidSidText("S-1-5-21-1-2-3-" + new string('1', 180)));

    [Fact]
    public void SidOptionResolvesToAccount()
    {
        string? asked = null;
        string Fake(string s) { asked = s; return @"PC\Иван Петров"; } // имя на кириллице — именно его портил ANSI
        Assert.Equal(@"PC\Иван Петров", SetupCommands.ResolveUser(["--setup", "autostart-on", "--sid", " S-1-5-21-1-2-3-1001\r\n"], out var err, Fake));
        Assert.Null(err);
        Assert.Equal("S-1-5-21-1-2-3-1001", asked);                    // пробелы и CR/LF по краям обрезаны

        // --sid главнее --user
        Assert.Equal(@"PC\Иван Петров", SetupCommands.ResolveUser(["--setup", "autostart-on", "--user", @"PC\Другой", "--sid", "S-1-5-21-9-8-7-500"], out err, Fake));

        // Плохой SID — ошибка, перевод даже не вызывается
        asked = null;
        Assert.Null(SetupCommands.ResolveUser(["--setup", "autostart-on", "--sid", "S-1-5-21-1-2-3-1001 & calc"], out err, Fake));
        Assert.NotNull(err); Assert.Null(asked);
        Assert.Null(SetupCommands.ResolveUser(["--setup", "autostart-on", "--sid"], out err, Fake));
        Assert.NotNull(err);

        // Такого пользователя нет — ошибка с текстом, а не исключение
        Assert.Null(SetupCommands.ResolveUser(["--setup", "autostart-on", "--sid", "S-1-5-21-1-2-3-4242"], out err, _ => throw new System.Security.Principal.IdentityNotMappedException("нет")));
        Assert.Contains("S-1-5-21-1-2-3-4242", err);

        // Встроенная учётная запись SYSTEM и группа «Администраторы» — отказ, перевод не вызывается
        asked = null;
        Assert.Null(SetupCommands.ResolveUser(["--setup", "autostart-on", "--sid", "S-1-5-18"], out err, Fake));
        Assert.NotNull(err); Assert.Null(asked);
        Assert.Null(SetupCommands.ResolveUser(["--setup", "autostart-on", "--sid", "S-1-5-32-544"], out err, Fake));
        Assert.NotNull(err); Assert.Null(asked);
    }

    [Fact]
    public void RealSidOfCurrentUserTranslates()
    {
        // Только чтение: SID текущего пользователя → «ДОМЕН\имя» через Windows.
        var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
        Assert.True(SetupCommands.IsValidSidText(sid));
        var user = SetupCommands.ResolveUser(["--setup", "autostart-on", "--sid", sid], out var err);
        Assert.Null(err);
        Assert.Equal(System.Security.Principal.WindowsIdentity.GetCurrent().Name, user, ignoreCase: true);
    }

    [Fact]
    public void FirewallRemoveAlsoDeletesWindowsRulesForProgram()
    {
        var lines = Firewall.RemoveArgs(Exe);
        Assert.Equal(4, lines.Count);
        Assert.Equal($"advfirewall firewall delete rule name=all program=\"{Exe}\"", lines[3]);
        Assert.Equal(3, Firewall.RemoveArgs().Count);        // без пути — только наши правила по имени
        Assert.Equal(3, Firewall.RemoveArgs("").Count);
    }

    [Fact]
    public void SystemToolsUseFullPaths()
    {
        var sys = Environment.SystemDirectory;
        Assert.Equal(Path.Combine(sys, "netsh.exe"), SysTools.Netsh);
        Assert.Equal(Path.Combine(sys, "schtasks.exe"), SysTools.Schtasks);
        Assert.Equal(Path.Combine(sys, "pnputil.exe"), SysTools.Pnputil);
        Assert.Equal(Path.Combine(sys, "WindowsPowerShell", "v1.0", "powershell.exe"), SysTools.PowerShell);
        Assert.True(File.Exists(SysTools.PowerShell));
        Assert.True(File.Exists(SysTools.Netsh));
    }

    [Fact]
    public void SetupLogDirEnvIgnoredWhenElevated()
    {
        var def = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SideDeck");
        Assert.Equal(@"D:\mylog", SetupLog.ResolveDir(@"D:\mylog", elevated: false));
        Assert.Equal(def, SetupLog.ResolveDir(@"D:\mylog", elevated: true)); // с правами админа — только защищённая папка
        Assert.Equal(def, SetupLog.ResolveDir(null, elevated: false));
        Assert.Equal(def, SetupLog.ResolveDir("", elevated: false));
    }

    [Fact]
    public void ConfiguredAdbIgnoredWhenElevated()
    {
        // С правами админа adbPath из config.json не используется совсем — даже из папок Windows:
        // в C:\Windows\Temp, Tasks, spool\drivers\color обычный пользователь может положить свой adb.exe.
        const string user = @"C:\Users\x\adb\adb.exe", winTemp = @"C:\Windows\Temp\adb.exe", pf = @"C:\Program Files\Android\adb.exe";
        Assert.Equal(user, AdbWatcher.TrustedConfiguredAdb(user, elevated: false, out var ign)); Assert.False(ign);
        Assert.Null(AdbWatcher.TrustedConfiguredAdb(user, elevated: true, out ign)); Assert.True(ign);
        Assert.Null(AdbWatcher.TrustedConfiguredAdb(winTemp, elevated: true, out ign)); Assert.True(ign);
        Assert.Null(AdbWatcher.TrustedConfiguredAdb(pf, elevated: true, out ign)); Assert.True(ign);
        Assert.Null(AdbWatcher.TrustedConfiguredAdb(null, elevated: true, out ign)); Assert.False(ign);
    }

    [Fact]
    public void SecondInstanceWithForeignMutexDoesNotCrash()
    {
        // Мьютекс, который может открыть только SYSTEM, — как мьютекс SideDeck, запущенного с правами админа,
        // глазами обычного процесса. new Mutex на нём бросает UnauthorizedAccessException; TryAcquire — нет.
        var name = @"Local\SideDeck.Pc.Test-" + Guid.NewGuid();
        var sec = new System.Security.AccessControl.MutexSecurity();
        sec.AddAccessRule(new System.Security.AccessControl.MutexAccessRule(
            new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.LocalSystemSid, null),
            System.Security.AccessControl.MutexRights.FullControl, System.Security.AccessControl.AccessControlType.Allow));
        using var foreign = System.Threading.MutexAcl.Create(false, name, out _, sec);
        Assert.Throws<UnauthorizedAccessException>(() => new Mutex(true, name, out _)); // так падал старый код

        var m = SingleInstance.TryAcquire(name, out var first);
        Assert.False(first);
        Assert.Null(m);

        // Обычный случай: свободное имя — мы первые.
        using var mine = SingleInstance.TryAcquire(@"Local\SideDeck.Pc.Test-" + Guid.NewGuid(), out first);
        Assert.True(first);
        Assert.NotNull(mine);
    }

    [Fact]
    public void AppVersionFormatting()
    {
        Assert.Equal("0.6.0", AppVersion.Format("0.6.0+3f2a1b", null));
        Assert.Equal("0.6.0", AppVersion.Format("0.6.0", new Version(9, 9, 9, 9)));
        Assert.Equal("0.6.0", AppVersion.Format(null, new Version(0, 6, 0, 0)));
        Assert.Equal("1.2.0", AppVersion.Format("  ", new Version(1, 2)));
        Assert.Equal("?", AppVersion.Format(null, null));
        // Настоящая версия сборки совпадает с <Version> в csproj (число в тексте — как в build.ps1).
        Assert.Matches(@"^\d+\.\d+\.\d+$", AppVersion.Text);
    }
}
