﻿﻿using System.Diagnostics;

namespace SideDeck.Pc;

static class Program
{
    /// <summary>Имя мьютекса «одна копия SideDeck». По нему же --exit ждёт, пока SideDeck действительно закроется.</summary>
    internal const string MutexName = @"Local\SideDeck.Pc";

    [STAThread]
    static int Main(string[] args)
    {
        // Служебные команды разбираем ДО мьютекса и до запуска сервера/трея: их вызывает установщик,
        // пока обычный SideDeck может работать (иначе вторая копия просто молча вышла бы).
        if (args.Length > 0 && args[0] == "--setup") return SetupCommands.Run(args);
        if (args.Length > 0 && args[0] == "--exit") return ExitSignal.RequestExit();

        // Защита от второй копии: две программы не поделят порт 47800.
        using var mutex = SingleInstance.TryAcquire(MutexName, out var first);
        if (!first) return 0;

        ApplicationConfiguration.Initialize();
        var cfg = ConfigStore.Load();
        Lang.Set(cfg.Language); // язык трея и окон: выбранный на телефоне или язык Windows
        ConfigStore.Save(cfg); // создаём config.json с кнопками по умолчанию при первом запуске

        using var screen = new ScreenStreamer(cfg);
        try { screen.Start(); }
        catch (Exception e) { Log.Write("Второй экран не запущен: " + e.Message); }
        // Свой счётчик FPS (события Windows). Без прав админа не запустится — тогда FPS из Afterburner, если он есть.
        using var etw = new EtwPresents();
        etw.Start();
        GameMonitor.Etw = etw;
        var server = new Server(cfg, screen);
        try { server.StartAsync().GetAwaiter().GetResult(); }
        catch (Exception e)
        {
            MessageBox.Show(Lang.T($"Не удалось запустить сервер на порту {cfg.Port}:\n{e.Message}",
                $"Could not start the server on port {cfg.Port}:\n{e.Message}"), "SideDeck", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
        using var discovery = new Discovery(cfg.Port);
        if (cfg.AllowWifi) discovery.Start();
        using var adb = new AdbWatcher(cfg);
        adb.Start();

        using var tray = new Tray(server, adb);
        // «SideDeck.exe --exit» (его запускает установщик перед заменой файлов) ставит событие —
        // выходим так же, как по пункту «Выход»: Application.Run вернётся, и ниже всё закроется по порядку
        // (сервер, затем using: трей, adb, Wi-Fi-поиск, FPS, второй экран — он же отключит виртуальный монитор).
        // Если событие создать не удалось (например, имя занято объектом с чужими правами) — SideDeck всё равно работает,
        // просто установщик закроет его через taskkill. Падать из-за этого нельзя.
        ExitListener? exitListener = null;
        try { exitListener = new ExitListener(ExitSignal.Name, tray.RequestExit); }
        catch (Exception e) { Log.Write("Сигнал выхода (--exit) недоступен: " + e.Message); }
        using var _exitListener = exitListener; // using с null допустим: Dispose просто не вызовется
        Application.Run();
        server.DisposeAsync().AsTask().Wait(2000);
        return 0;
    }
}

/// <summary>Мьютекс «одна копия SideDeck».</summary>
static class SingleInstance
{
    /// <summary>
    /// Пытается стать единственной копией. first=true — мы первые (вернули мьютекс, держать до выхода);
    /// first=false — SideDeck уже работает (просто выходим).
    /// Подвох: если первая копия запущена с правами админа (задача Планировщика), её мьютекс обычному процессу
    /// открыть нельзя — new Mutex бросает UnauthorizedAccessException. Раньше это роняло программу окном ошибки
    /// .NET при двойном щелчке по ярлыку; теперь это значит «уже запущен».
    /// </summary>
    internal static Mutex? TryAcquire(string name, out bool first)
    {
        try { return new Mutex(true, name, out first); }
        catch (UnauthorizedAccessException)
        {
            Log.Write("SideDeck уже запущен с правами администратора — вторая копия не нужна, выхожу");
            first = false;
            return null;
        }
    }
}

/// <summary>
/// Сигнал «закройся» для уже работающего SideDeck — именованное событие Windows.
/// Почему «Local\»: это пространство имён текущего сеанса входа (не всего компьютера). Установщик с правами
/// админа и SideDeck, запущенный Планировщиком «с наивысшими правами», работают в одном сеансе пользователя,
/// поэтому видят одно и то же событие. «Global\» не нужен (и требовал бы особых прав).
/// Права: событие создаёт сам SideDeck; если он запущен от админа, обычный (не админ) процесс может не получить
/// доступ — тогда --exit ответит 3. Установщик всегда админ, ему доступ есть.
///
/// Коды «SideDeck.exe --exit»:
///   0 — SideDeck был запущен и получил сигнал (ждём до 5 с, пока закроется; не успел — всё равно 0,
///       дальше установщик сам завершит процесс);
///   1 — SideDeck не запущен;
///   3 — SideDeck запущен, но нет прав поставить сигнал (он от админа, мы — нет).
/// </summary>
static class ExitSignal
{
    internal const string Name = @"Local\SideDeck.Exit";

    internal enum Result { Sent, NotRunning, AccessDenied }

    internal static int ExitCode(Result r) => r switch { Result.Sent => 0, Result.NotRunning => 1, _ => 3 };

    /// <summary>Ставит событие: Sent — событие было и поставлено, NotRunning — события нет, AccessDenied — нет прав.</summary>
    internal static Result Signal(string name)
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(name, out var ev)) return Result.NotRunning;
            using (ev) ev.Set();
            return Result.Sent;
        }
        catch (UnauthorizedAccessException) { return Result.AccessDenied; }
    }

    /// <summary>Обработчик «SideDeck.exe --exit»: сигнал + ожидание до 5 с, пока SideDeck закроется (пропадёт его мьютекс).</summary>
    internal static int RequestExit()
    {
        var r = Signal(Name);
        switch (r)
        {
            case Result.NotRunning: Note("--exit: SideDeck не запущен"); break;
            case Result.AccessDenied: Note("--exit: SideDeck запущен с правами администратора — нужен запуск --exit от имени администратора"); break;
            default:
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (DateTime.UtcNow < deadline && IsRunning()) Thread.Sleep(100);
                Note(IsRunning() ? "--exit: сигнал отправлен, но SideDeck ещё закрывается" : "--exit: SideDeck закрыт");
                break;
        }
        return ExitCode(r);
    }

    // Куда писать: с правами админа (установщик) — в setup.log; без них — в обычный лог SideDeck и stdout.
    // Неадминский процесс в ProgramData не пишет (см. SetupLog — защита от подложенных файлов).
    static void Note(string msg)
    {
        if (Elevation.IsAdmin) { SetupLog.Write(msg); return; }
        Log.Write(msg);
        try { Console.Out.WriteLine(msg); Console.Out.Flush(); } catch { }
    }

    // Работает ли SideDeck: существует ли его мьютекс «одна копия» (он исчезает, когда процесс завершился).
    static bool IsRunning()
    {
        try
        {
            if (!Mutex.TryOpenExisting(Program.MutexName, out var m)) return false;
            m.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException) { return true; } // мьютекс есть, просто чужие права
    }
}

/// <summary>
/// Слушатель сигнала выхода: создаёт событие и ждёт его в фоновом потоке. Когда событие поставят — вызывает onExit
/// (один раз). Dispose останавливает ожидание и закрывает событие.
/// </summary>
sealed class ExitListener : IDisposable
{
    readonly EventWaitHandle _event;
    readonly ManualResetEvent _stop = new(false);
    readonly Thread _thread;

    public ExitListener(string name, Action onExit)
    {
        // AutoReset: событие само сбрасывается, когда наш поток его «поймал».
        _event = new EventWaitHandle(false, EventResetMode.AutoReset, name);
        _thread = new Thread(() =>
        {
            // WaitAny ждёт любое из двух: 0 — пришёл сигнал выхода, 1 — нас самих закрывают (Dispose).
            if (WaitHandle.WaitAny([_event, _stop]) != 0) return;
            Log.Write("Получен сигнал выхода (--exit)");
            try { onExit(); } catch (Exception e) { Log.Write("Ошибка при выходе по сигналу: " + e.Message); }
        }) { IsBackground = true, Name = "SideDeck.ExitListener" }; // фоновый поток не держит программу открытой
        _thread.Start();
    }

    public void Dispose()
    {
        _stop.Set();
        _thread.Join(1000);
        _event.Dispose();
        _stop.Dispose();
    }
}

/// <summary>Значок в трее: статус, код спаривания, автозапуск, выход.</summary>
sealed class Tray : IDisposable
{
    readonly NotifyIcon _icon;
    readonly Server _server;
    readonly AdbWatcher _adb;
    readonly ToolStripMenuItem _status = new() { Enabled = false };
    readonly ToolStripMenuItem _usb = new() { Enabled = false };
    // Подписи пунктов ставит Refresh() — на текущем языке (Lang), и заново при его смене.
    readonly ToolStripMenuItem _autostart = new();
    readonly ToolStripMenuItem _vddDriver = new();
    readonly ToolStripMenuItem _sensorDriver = new();
    readonly ToolStripMenuItem _yandex = new(); // токен для текстов песен
    readonly ToolStripMenuItem _code = new(), _folder = new(), _exit = new();
    readonly SynchronizationContext _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();

    public Tray(Server server, AdbWatcher adb)
    {
        _server = server; _adb = adb;
        var menu = new ContextMenuStrip();
        menu.Items.Add(_status);
        menu.Items.Add(_usb);
        menu.Items.Add(new ToolStripSeparator());
        _code.Click += (_, _) => ShowCode();
        menu.Items.Add(_code);
        menu.Items.Add(_autostart);
        menu.Items.Add(_vddDriver);
        menu.Items.Add(_sensorDriver);
        menu.Items.Add(_yandex);
        _yandex.Click += (_, _) =>
        {
            using var dlg = new YandexDialog(_server.Yandex, _server.BroadcastSettings);
            dlg.ShowDialog();
            Refresh();
        };
        _folder.Click += (_, _) => Process.Start("explorer.exe", ConfigStore.Dir);
        menu.Items.Add(_folder);
        menu.Items.Add(new ToolStripSeparator());
        _exit.Click += (_, _) => Application.Exit();
        menu.Items.Add(_exit);
        _autostart.Click += (_, _) => ToggleAutostart();
        _vddDriver.Click += (_, _) => InstallDriver("vdd-install", _vddDriver);
        _sensorDriver.Click += (_, _) => InstallDriver("pawnio-install", _sensorDriver);
        menu.Opening += (_, _) => Refresh();

        _icon = new NotifyIcon
        {
            Icon = TrayIcon(),
            Text = "SideDeck",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.DoubleClick += (_, _) => ShowCode();
        server.ClientsChanged += () => _ui.Post(_ => Refresh(), null);
        adb.StatusChanged += () => _ui.Post(_ => Refresh(), null);
        Lang.Changed += () => _ui.Post(_ => Refresh(), null); // язык выбрали на телефоне
        adb.Notice += text => _ui.Post(_ => _icon.ShowBalloonTip(6000, "SideDeck", text, ToolTipIcon.Info), null);
        Refresh();
        RefreshDrivers(); // пункты драйверов появятся, когда фоновая проверка закончится
    }

    /// <summary>
    /// Иконка SideDeck для трея из ресурсов сборки. Размер — какой просит Windows для маленьких значков
    /// (16 px при 100 %, 20 при 125 %, 24 при 150 %): из .ico берётся готовая картинка этого размера, без мыла.
    /// Ресурса нет (странная сборка) — стандартный значок, падать из-за этого нельзя.
    /// </summary>
    static Icon TrayIcon()
    {
        try
        {
            using var s = typeof(Tray).Assembly.GetManifestResourceStream("SideDeck.ico");
            if (s is not null) return new Icon(s, SystemInformation.SmallIconSize);
        }
        catch (Exception e) { Log.Write("Иконка трея: " + e.Message); }
        return SystemIcons.Application;
    }

    void Refresh()
    {
        var n = _server.ClientCount;
        _status.Text = n == 0 ? Lang.T("Телефон не подключён", "No phone connected") : Lang.T($"Подключено телефонов: {n}", $"Phones connected: {n}");
        _usb.Text = _adb.Status;
        _code.Text = Lang.T("Код для телефона (Wi-Fi)…", "Pairing code (Wi-Fi)…");
        _autostart.Text = Lang.T("Автозапуск с Windows (с правами админа)", "Start with Windows (as admin)");
        _vddDriver.Text = Lang.T("Установить драйвер монитора", "Install display driver");
        _sensorDriver.Text = Lang.T("Установить драйвер датчиков", "Install sensor driver");
        _folder.Text = Lang.T("Открыть папку настроек", "Open settings folder");
        _exit.Text = Lang.T("Выход", "Exit");
        _icon.Text = $"SideDeck — {_status.Text}";
        _autostart.Checked = Autostart.IsEnabled();
        // Пункты установки драйверов видны, только пока драйвера нет и его файлы лежат рядом с exe.
        // Значения — из кэша (RefreshDrivers): перебор устройств Windows медленный, на каждом открытии меню
        // в потоке интерфейса он подвешивал бы трей.
        _vddDriver.Visible = _showVdd;
        _sensorDriver.Visible = _showPawnIo;
        _yandex.Text = _server.Yandex.IsConnected
            ? Lang.T("Яндекс Музыка: подключено ✓ — отключить…", "Yandex Music: connected ✓ — disconnect…")
            : Lang.T("Яндекс Музыка: подключить…", "Yandex Music: connect…");
    }

    // Кэш «показывать ли пункты драйверов». volatile — пишет фоновый поток, читает поток интерфейса.
    volatile bool _showVdd, _showPawnIo;

    /// <summary>
    /// Пересчитать в фоне, стоят ли драйверы, и обновить меню. Вызывается при старте и после установки драйвера из трея.
    /// Любая ошибка проверки (сбой SetupAPI, реестра) — только строка в журнале и «пункт скрыт»: трей из-за неё
    /// не должен падать, тем более при запуске программы.
    /// </summary>
    void RefreshDrivers() => Task.Run(() =>
    {
        bool vdd = false, pawn = false;
        try { vdd = DriverTray.ShowVdd(); } catch (Exception e) { Log.Write("Трей: проверка драйвера монитора не удалась: " + e.Message); }
        try { pawn = DriverTray.ShowPawnIo(); } catch (Exception e) { Log.Write("Трей: проверка драйвера датчиков не удалась: " + e.Message); }
        _showVdd = vdd; _showPawnIo = pawn;
        _ui.Post(_ => { try { Refresh(); } catch { } }, null);
    });

    /// <summary>
    /// Ставит драйвер отдельным процессом с правами админа (окно UAC). Ждём его в фоне, чтобы трей не завис,
    /// затем показываем всплывающее сообщение с результатом. «Нет» в UAC — тихо ничего.
    /// </summary>
    void InstallDriver(string action, ToolStripMenuItem item)
    {
        item.Enabled = false; // защита от второго клика, пока идёт установка
        Task.Run(() =>
        {
            int? code = null;
            try { code = DriverTray.RunElevated(action); }
            catch (Exception e) { code = 1; SetupLog.Write($"Трей: запуск «{action}» не удался: {e.Message}"); }
            _ui.Post(_ =>
            {
                item.Enabled = true;
                if (code is { } c)
                    _icon.ShowBalloonTip(5000, "SideDeck", DriverTray.ResultText(c), c is 0 or 3010 ? ToolTipIcon.Info : ToolTipIcon.Error);
                RefreshDrivers(); // драйвер мог встать — пересчитать, показывать ли пункт
            }, null);
        });
    }

    void ShowCode() =>
        MessageBox.Show(Lang.T($"Код для подключения по Wi-Fi:\n\n{_server.PairCode}\n\nДействует 5 минут. По USB код не нужен.",
                $"Wi-Fi pairing code:\n\n{_server.PairCode}\n\nValid for 5 minutes. No code is needed over USB."),
            "SideDeck", MessageBoxButtons.OK, MessageBoxIcon.Information);

    void ToggleAutostart()
    {
        try
        {
            if (Autostart.IsEnabled()) Autostart.Disable(); else Autostart.Enable();
        }
        catch (Exception e) { MessageBox.Show(Lang.T("Не получилось: ", "Failed: ") + e.Message, "SideDeck"); }
        Refresh();
    }

    /// <summary>
    /// Выход «как по пункту меню», но из любого потока (сигнал --exit приходит в фоновом потоке):
    /// Application.Exit отправляем в поток интерфейса.
    /// </summary>
    public void RequestExit() => _ui.Post(_ => Application.Exit(), null);

    public void Dispose() { _icon.Visible = false; _icon.Dispose(); }
}

/// <summary>
/// Автозапуск через Планировщик заданий: при входе в Windows, с наивысшими правами
/// (нужно для температуры CPU), без окна UAC при каждом входе.
/// Создание задачи само требует админа: из трея без прав Windows один раз спросит через UAC,
/// а установщик (уже админ) вызывает «--setup autostart-on» — там окна UAC нет.
/// </summary>
static class Autostart
{
    const string TaskName = "SideDeck";

    /// <summary>Текущий пользователь в виде «ДОМЕН\имя» (на домашнем ПК домен = имя компьютера).</summary>
    public static string CurrentUser => $"{Environment.UserDomainName}\\{Environment.UserName}";

    public static bool IsEnabled() => SetupProcess.Run(SysTools.Schtasks, $"/Query /TN \"{TaskName}\"", 15000).Code == 0;

    // В PowerShell строка в одинарных кавычках берётся «как есть», а сама кавычка внутри пишется дважды: O'Neil → 'O''Neil'.
    // Важно: PowerShell считает одинарной кавычкой не только ', но и типографские ‘ ’ ‚ ‛ (U+2018–U+201B).
    // Если удвоить только ', имя «O’Neil» или папка установки с ’ оборвут строку, и остаток выполнится как
    // команда — от админа. Поэтому удваиваем каждую из пяти (как CodeGeneration.EscapeSingleQuotedStringContent).
    static string Quote(string s) =>
        "'" + System.Text.RegularExpressions.Regex.Replace(s, "['‘’‚‛]", "$0$0") + "'";

    /// <summary>
    /// Есть ли задача, по коду «schtasks /Query»: 0 — есть, другой положительный — нет.
    /// Отрицательный (−1: schtasks не ответил вовремя) — ошибка, а не «задачи нет»:
    /// иначе удаление программы молча оставило бы задачу.
    /// </summary>
    internal static bool TaskExists(int queryCode) =>
        queryCode < 0 ? throw new Exception($"schtasks не ответил (код {queryCode})") : queryCode == 0;

    /// <summary>
    /// PowerShell-скрипт регистрации задачи. Через PowerShell, а не schtasks: только так можно снять лимит
    /// «работать не дольше 3 дней» (ExecutionTimeLimit 0) — иначе Windows убила бы программу на долго включённом ПК.
    /// -Force перезаписывает существующую задачу (например, со старым путём out\SideDeck).
    /// $ErrorActionPreference = 'Stop' — любая ошибка обрывает скрипт с кодом ≠ 0 (иначе PowerShell
    /// мог бы напечатать ошибку и всё равно вернуть 0).
    /// </summary>
    public static string BuildScript(string exePath, string user) => $@"
$ErrorActionPreference = 'Stop'
$a = New-ScheduledTaskAction -Execute {Quote(exePath)}
$t = New-ScheduledTaskTrigger -AtLogOn -User {Quote(user)}
$p = New-ScheduledTaskPrincipal -UserId {Quote(user)} -LogonType Interactive -RunLevel Highest
$s = New-ScheduledTaskSettingsSet -ExecutionTimeLimit 0 -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
Register-ScheduledTask -TaskName {Quote(TaskName)} -Action $a -Trigger $t -Principal $p -Settings $s -Force | Out-Null";

    /// <summary>Вариант для трея: этот exe, текущий пользователь; окно UAC — только если ещё не админ.</summary>
    public static void Enable() => Enable(Environment.ProcessPath!, CurrentUser, elevateWithUac: !Elevation.IsAdmin);

    /// <summary>
    /// Создаёт (или перезаписывает) задачу «SideDeck» для exePath и пользователя user.
    /// elevateWithUac=true — PowerShell через «runas» (окно UAC; его вывод тогда не прочитать),
    /// false — обычный запуск (процесс уже админ), вывод PowerShell попадает в текст ошибки.
    /// </summary>
    public static void Enable(string exePath, string user, bool elevateWithUac)
    {
        // -EncodedCommand = скрипт в Base64 (UTF-16): не нужно экранировать кавычки для командной строки.
        var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(BuildScript(exePath, user)));
        var psArgs = $"-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand {encoded}";
        if (elevateWithUac)
        {
            var psi = new ProcessStartInfo(SysTools.PowerShell, psArgs)
            {
                UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden, // runas = окно UAC
            };
            using var p = Process.Start(psi)!;
            p.WaitForExit(30000);
            if (p.ExitCode != 0) throw new Exception("PowerShell вернул " + p.ExitCode);
            return;
        }
        var (code, output) = SetupProcess.Run(SysTools.PowerShell, psArgs, 30000);
        if (code != 0) throw new Exception($"PowerShell вернул {code}: {output.Trim()}");
    }

    /// <summary>
    /// Удаляет задачу «SideDeck». Если задачи нет — ничего не делает (удаление программы не должно падать);
    /// если schtasks не ответил — ошибка (TaskExists).
    /// Уже админ — schtasks напрямую; иначе через «runas» (окно UAC), как раньше в трее.
    /// </summary>
    public static void Disable()
    {
        if (!TaskExists(SetupProcess.Run(SysTools.Schtasks, $"/Query /TN \"{TaskName}\"", 15000).Code)) return;
        var args = $"/Delete /TN \"{TaskName}\" /F";
        if (Elevation.IsAdmin)
        {
            var (code, output) = SetupProcess.Run(SysTools.Schtasks, args, 15000);
            if (code != 0) throw new Exception($"schtasks вернул {code}: {output.Trim()}");
            return;
        }
        var psi = new ProcessStartInfo(SysTools.Schtasks, args)
        {
            UseShellExecute = true, Verb = "runas", // runas работает только через ShellExecute
            CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
        };
        using var p = Process.Start(psi)!;
        p.WaitForExit(15000);
        if (p.ExitCode != 0) throw new Exception("schtasks вернул " + p.ExitCode);
    }
}
