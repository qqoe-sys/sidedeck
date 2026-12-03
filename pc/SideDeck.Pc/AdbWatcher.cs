using System.Diagnostics;

namespace SideDeck.Pc;

/// <summary>
/// Следит за телефонами по USB через adb. Новый телефон:
///  1) adb reverse — порт телефона 47800 ведёт на ПК (трафик по кабелю, без Wi-Fi);
///  2) будит экран и открывает приложение SideDeck.
/// Требует «Отладку по USB» на телефоне. adb (Android SDK platform-tools) идёт вместе с SideDeck
/// в папке platform-tools рядом с exe, поэтому Android Studio на ПК не нужна.
/// </summary>
public sealed class AdbWatcher(AppConfig cfg) : IDisposable
{
    public const string AppActivity = "com.sidedeck.app/.MainActivity";
    readonly CancellationTokenSource _cts = new();
    readonly HashSet<string> _ready = new();
    public string? AdbPath { get; private set; }
    public string Status { get; private set; } = Lang.T("adb не найден", "adb not found");
    public event Action? StatusChanged;
    /// <summary>Текст для уведомления в трее (поставили APK, конфликт подписи). Вызывается из фонового потока.</summary>
    public event Action<string>? Notice;
    /// <summary>Телефоны, для которых в этом подключении уже пробовали поставить APK.</summary>
    readonly HashSet<string> _apkTried = new();
    /// <summary>Телефоны, которые не ответили, стоит ли приложение (служба пакетов не готова): серийник → число сделанных повторов.</summary>
    readonly Dictionary<string, int> _apkPending = new();

    /// <summary>adb, найденный при старте (свой из папки программы, если он есть).</summary>
    string? _preferred;
    /// <summary>Номер протокола adb (41 у всех adb 1.0.41) для каждого adb.exe — узнаём один раз.</summary>
    readonly Dictionary<string, int?> _clientVersions = new(StringComparer.OrdinalIgnoreCase);
    bool _warnedForeign;

    /// <summary>Открывать ли приложение на телефоне само (настройка AutoOpen; телефон меняет её на лету).</summary>
    public static bool ShouldOpenApp(AppConfig cfg) => cfg.AutoOpen;

    /// <summary>Путь из config.json (adbPath), который мы готовы запускать. С правами админа — см. TrustedConfiguredAdb.</summary>
    string? _configured;

    public void Start()
    {
        _configured = TrustedConfiguredAdb(cfg.AdbPath, Elevation.IsAdmin, out var ignored);
        if (ignored)
            Log.Write("adb: adbPath из config.json не используется при запуске от администратора " +
                      "(этот файл может подменить обычный пользователь) — работает свой adb");
        AdbPath = _preferred = FindAdb(_configured);
        if (AdbPath is null) { Log.Write("adb не найден — USB недоступен, работает только Wi-Fi"); return; }
        Log.Write($"adb: {AdbPath}");
        Status = Lang.T("USB: телефона нет", "USB: no phone");
        _ = Task.Run(Loop);
    }

    /// <summary>
    /// Можно ли запускать adbPath из config.json (чистая функция, её проверяет тест).
    /// config.json лежит в %APPDATA% — его меняет сам пользователь без прав админа. Но SideDeck часто работает
    /// с правами админа (задача Планировщика «наивысшие права»), и тогда указанный там exe запустился бы от админа:
    /// любая программа пользователя могла бы вписать свой «adb» и получить права администратора.
    /// Проверять «папка только для админов» ненадёжно: даже внутри C:\Windows есть папки, куда пишет обычный
    /// пользователь (Temp, Tasks, spool\drivers\color…). Поэтому с правами админа путь из config.json не используется
    /// СОВСЕМ (ignored=true, дальше обычный поиск: свой adb и т. д.); без прав админа — как раньше.
    /// </summary>
    internal static string? TrustedConfiguredAdb(string? configured, bool elevated, out bool ignored)
    {
        ignored = false;
        if (string.IsNullOrWhiteSpace(configured)) return null;
        if (!elevated) return configured;
        ignored = true;
        return null;
    }


    public static string? FindAdb(string? configured) => FindAdb(
        configured,
        AppContext.BaseDirectory,
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Environment.GetEnvironmentVariable("ANDROID_HOME"),
        Environment.GetEnvironmentVariable("PATH"),
        File.Exists);

    /// <summary>
    /// Порядок поиска adb.exe (берётся первый существующий):
    ///  1) путь из config.json (adbPath) — если человек сам указал, его слово главнее;
    ///  2) свой adb в папке программы: &lt;папка SideDeck.exe&gt;\platform-tools — есть на любом ПК, версия известна;
    ///  3) Android SDK (Android Studio): %LOCALAPPDATA%\Android\Sdk\platform-tools;
    ///  4) %ANDROID_HOME%\platform-tools;  5) папки из PATH.
    /// Пути приходят параметрами, чтобы порядок проверялся тестом без настоящих файлов.
    /// </summary>
    public static string? FindAdb(string? configured, string baseDir, string localAppData,
                                  string? androidHome, string? pathEnv, Func<string, bool> exists)
    {
        var candidates = new List<string?>
        {
            configured,
            Path.Combine(baseDir, "platform-tools", "adb.exe"),
            Path.Combine(localAppData, "Android", "Sdk", "platform-tools", "adb.exe"),
            string.IsNullOrWhiteSpace(androidHome) ? null : Path.Combine(androidHome, "platform-tools", "adb.exe"),
        };
        candidates.AddRange((pathEnv ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)
                                           .Select(p => Path.Combine(p.Trim(), "adb.exe")));
        return candidates.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && exists(p!));
    }

    // ---------- Совместимость с чужим сервером adb ----------
    // Все adb.exe на ПК работают через ОДИН фоновый сервер на 127.0.0.1:5037. Клиент перед командой
    // спрашивает у сервера номер протокола (host:version); если он не равен своему — убивает сервер и
    // запускает свой. Две программы с adb разных протоколов тогда бесконечно перезапускают сервер друг
    // друга, а вместе с ним пропадают adb reverse. Свой порт (ANDROID_ADB_SERVER_PORT) не спасает: два
    // сервера дерутся за сам USB-телефон. Поэтому: если уже работает сервер ДРУГОГО протокола —
    // пользуемся его adb.exe. Один и тот же протокол (41) у разных сборок совместим — проверено:
    // клиент r37.0.3 работает с сервером r37.0.1 без перезапуска.

    /// <summary>Номер протокола из «adb version»: «Android Debug Bridge version 1.0.41» → 41.</summary>
    public static int? ParseClientVersion(string text)
    {
        var m = System.Text.RegularExpressions.Regex.Match(text, @"Android Debug Bridge version \d+\.\d+\.(\d+)");
        return m.Success ? int.Parse(m.Groups[1].Value) : null;
    }

    /// <summary>Ответ сервера на host:version: «OKAY» + 4 hex-цифры длины + 4 hex-цифры версии («OKAY00040029» → 41).</summary>
    public static int? ParseServerVersion(string reply)
    {
        if (reply.Length < 12 || !reply.StartsWith("OKAY")) return null;
        return int.TryParse(reply.AsSpan(8, 4), System.Globalization.NumberStyles.HexNumber, null, out var v) ? v : null;
    }

    static int ServerPort =>
        int.TryParse(Environment.GetEnvironmentVariable("ANDROID_ADB_SERVER_PORT"), out var p) ? p : 5037;

    /// <summary>Спрашивает у работающего сервера adb его протокол. null — сервер не запущен или не ответил.</summary>
    static async Task<int?> QueryServerVersion()
    {
        try
        {
            using var tcp = new System.Net.Sockets.TcpClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await tcp.ConnectAsync("127.0.0.1", ServerPort, cts.Token);
            var s = tcp.GetStream();
            await s.WriteAsync("000chost:version"u8.ToArray(), cts.Token); // 000c = длина «host:version» (12) в hex
            var buf = new byte[12];
            int n = 0;
            while (n < buf.Length)
            {
                int r = await s.ReadAsync(buf.AsMemory(n), cts.Token);
                if (r == 0) break;
                n += r;
            }
            return ParseServerVersion(System.Text.Encoding.ASCII.GetString(buf, 0, n));
        }
        catch { return null; }
    }

    async Task<int?> ClientVersion(string exe)
    {
        if (_clientVersions.TryGetValue(exe, out var v)) return v;
        try { var (_, text) = await Run("version", exe); v = ParseClientVersion(text); }
        catch { v = null; }
        return _clientVersions[exe] = v;
    }

    /// <summary>Путь к adb.exe, который держит сервер: самый давно запущенный процесс adb (сервер живёт долго,
    /// клиенты — доли секунды). Если прав не хватает (чужой процесс от админа), вернёт null.</summary>
    static string? RunningServerExe()
    {
        string? best = null; var bestStart = DateTime.MaxValue;
        foreach (var p in Process.GetProcessesByName("adb"))
        {
            try
            {
                if (p.StartTime < bestStart && p.MainModule?.FileName is { } f) { best = f; bestStart = p.StartTime; }
            }
            catch { }
            finally { p.Dispose(); }
        }
        return best;
    }

    /// <summary>Перед каждым кругом выбираем adb, который не станет перезапускать уже работающий сервер.</summary>
    async Task EnsureCompatibleAdb()
    {
        if (!string.IsNullOrWhiteSpace(_configured) || _preferred is null) return; // путь задан вручную (и принят) — не трогаем
        var server = await QueryServerVersion();
        if (server is null || server == await ClientVersion(_preferred))
        {
            // Сервера нет или он нашего протокола — работаем своим adb.
            if (!string.Equals(AdbPath, _preferred, StringComparison.OrdinalIgnoreCase))
            {
                AdbPath = _preferred;
                Log.Write($"adb: снова свой ({AdbPath})");
            }
            _warnedForeign = false;
            return;
        }
        if (AdbPath is not null && server == await ClientVersion(AdbPath)) return; // уже пользуемся подходящим

        // С правами админа чужой adb.exe НЕ запускаем: его путь мы взяли у любого процесса «adb», а такой процесс
        // (и даже «сервер» на порту 5037, который отвечает нужным протоколом) может поднять обычная программа
        // пользователя из своей папки — и SideDeck запустил бы её файл от администратора. По той же причине
        // с правами админа игнорируется adbPath из config.json (TrustedConfiguredAdb).
        var foreign = UseForeignAdb(Elevation.IsAdmin) ? RunningServerExe() : null;
        if (!UseForeignAdb(Elevation.IsAdmin) && !_warnedForeign)
        {
            _warnedForeign = true;
            Log.Write($"adb: работает чужой сервер adb протокола {server}; SideDeck запущен от администратора и чужой adb.exe " +
                      "не запускает — свой adb его перезапустит (другая программа с adb может делать так же)");
            return;
        }
        if (foreign is not null && await ClientVersion(foreign) == server)
        {
            AdbPath = foreign;
            Log.Write($"adb: уже работает сервер adb протокола {server} — пользуемся его adb ({foreign}), чтобы не перезапускать его");
        }
        else if (!_warnedForeign)
        {
            _warnedForeign = true;
            Log.Write($"adb: работает чужой сервер adb протокола {server}, его adb.exe не найден — свой adb его перезапустит " +
                      "(другая программа может делать так же). Тогда укажите adbPath в config.json");
        }
    }

    /// <summary>Можно ли переключаться на adb.exe чужой программы (чистая функция для теста): только без прав админа.</summary>
    internal static bool UseForeignAdb(bool elevated) => !elevated;

    async Task Loop()
    {
        var nextDiscovery = DateTime.MinValue;
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await EnsureCompatibleAdb();
                var (_, outText) = await Run("devices");
                var devices = ParseDevices(outText);
                if (cfg.AutoOpen && devices.Count == 0 && DateTime.UtcNow >= nextDiscovery)
                {
                    nextDiscovery = DateTime.UtcNow.AddSeconds(30);
                    var (_, services) = await Run("mdns services");
                    var endpoints = new HashSet<System.Net.IPEndPoint>();
                    foreach (var line in services.Split('\n'))
                    {
                        var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                        if (fields.Length != 3 || fields[1].TrimEnd('.') != "_adb-tls-connect._tcp") continue;
                        if (System.Net.IPEndPoint.TryParse(fields[2], out var endpoint) && endpoint.Port > 0)
                            endpoints.Add(endpoint);
                    }
                    if (endpoints.Count == 0 && cfg.LastWirelessAdbEndpoint is { } cached &&
                        System.Net.IPEndPoint.TryParse(cached, out var last) && last.Port > 0)
                        endpoints.Add(last);
                    foreach (var endpoint in endpoints)
                        await Run($"connect {endpoint}");
                }
                foreach (var serial in devices.Where(d => !_ready.Contains(d)))
                {
                    if (!IsWireless(serial))
                    {
                        var (code, _) = await Run($"-s {serial} reverse tcp:{cfg.Port} tcp:{cfg.Port}");
                        if (code != 0) continue; // ещё не разрешили отладку на телефоне — попробуем снова
                        await Run($"-s {serial} reverse tcp:{cfg.Port + 2} tcp:{cfg.Port + 2}"); // видео второго экрана
                    }
                    await EnsureApk(serial); // до запуска: откроется уже свежая версия
                    if (!_apkTried.Contains(serial) && File.Exists(ApkPath)) _apkPending[serial] = 0; // телефон не ответил про приложение — повторим позже
                    if (ShouldOpenApp(cfg)) // AutoOpen читаем из живого конфига; выключено — телефон не будим и не открываем
                    {
                        await Run($"-s {serial} shell input keyevent KEYCODE_WAKEUP");
                        await Run($"-s {serial} shell am start -n {AppActivity}");
                    }
                    if (System.Net.IPEndPoint.TryParse(serial, out var connected) && connected.Port > 0 &&
                        cfg.LastWirelessAdbEndpoint != connected.ToString())
                    {
                        cfg.LastWirelessAdbEndpoint = connected.ToString();
                        ConfigStore.Save(cfg);
                    }
                    _ready.Add(serial);
                    Log.Write($"{(IsWireless(serial) ? "Wi-Fi" : "USB")}: телефон {serial} подключён");
                }
                foreach (var gone in _apkPending.Keys.Where(k => !devices.Contains(k)).ToList()) _apkPending.Remove(gone);
                _apkTried.IntersectWith(devices); // отключили — при возврате попробуем снова
                _ready.IntersectWith(devices); // отключённые забываем, чтобы при возврате снова разбудить

                // Проброс мог пропасть, хотя телефон никуда не отключался: при перезапуске службы adb
                // все reverse стираются. Проверяем каждый раз и молча восстанавливаем (экран не будим).
                foreach (var serial in _ready.Where(s => !IsWireless(s)))
                {
                    var (_, list) = await Run($"-s {serial} reverse --list");
                    if (HasReverse(list, cfg.Port)) continue;
                    await Run($"-s {serial} reverse tcp:{cfg.Port} tcp:{cfg.Port}");
                    await Run($"-s {serial} reverse tcp:{cfg.Port + 2} tcp:{cfg.Port + 2}");
                    Log.Write($"USB: проброс для {serial} пропал (перезапуск adb?) — восстановлен");
                }
                // Повтор установки для уже подключённых телефонов, которые не ответили про приложение (каждый круг, не более 10 раз).
                foreach (var serial in _apkPending.Keys.ToList())
                {
                    if (!_ready.Contains(serial)) continue;
                    var attempts = _apkPending[serial] + 1;
                    bool installed = await EnsureApk(serial, quiet: true);
                    if (_apkTried.Contains(serial))
                    {
                        _apkPending.Remove(serial);
                        if (installed && ShouldOpenApp(cfg)) await Run($"-s {serial} shell am start -n {AppActivity}"); // открыть свежую версию
                    }
                    else if (!ApkUpdater.ShouldRetry(attempts))
                    {
                        _apkPending.Remove(serial);
                        Log.Write($"APK: телефон {serial}: телефон так и не ответил про приложение за {attempts} попыток — до переподключения не пробую");
                    }
                    else _apkPending[serial] = attempts;
                }
                var wireless = devices.Count(IsWireless);
                var st = wireless > 0 ? $"USB: {devices.Count - wireless}, Wi-Fi: {wireless}" : devices.Count == 0 ? Lang.T("USB: телефона нет", "USB: no phone") : Lang.T($"USB: {devices.Count} подкл.", $"USB: {devices.Count} connected");
                if (st != Status) { Status = st; StatusChanged?.Invoke(); }
            }
            catch (Exception e) { Log.Write("adb: " + e.Message); }
            try { await Task.Delay(3000, _cts.Token); } catch (OperationCanceledException) { return; }
        }
    }

    static bool IsWireless(string serial) =>
        serial.Contains(':') || serial.TrimEnd('.').EndsWith("._adb-tls-connect._tcp", StringComparison.OrdinalIgnoreCase);

    /// <summary>Разбор вывода «adb devices»: только строки в состоянии device (unauthorized/offline пропускаем).</summary>
    public static List<string> ParseDevices(string text) =>
        text.Split('\n')
            .Skip(1)
            .Select(l => l.Trim().Split('\t'))
            .Where(p => p.Length == 2 && p[1] == "device" && p[0].All(ch => char.IsLetterOrDigit(ch) || ch is '.' or ':' or '-' or '_'))
            .Select(p => p[0])
            .ToList();

    /// <summary>Есть ли в выводе «adb reverse --list» проброс нашего порта (строка вида «UsbFfs tcp:47800 tcp:47800»).</summary>
    public static bool HasReverse(string list, int port) =>
        list.Split('\n').Any(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains($"tcp:{port}"));

    /// <summary>
    /// Ставит/обновляет приложение на телефоне, если рядом с exe лежит android\SideDeck.apk (+ .version).
    /// Нет файлов — молча пропускаем (сборка для разработки). Приложение никогда не удаляем.
    /// </summary>
    static string ApkPath => Path.Combine(AppContext.BaseDirectory, "android", "SideDeck.apk");

    /// <summary>true — APK только что установлен/обновлён (значит, приложение надо открыть заново).</summary>
    async Task<bool> EnsureApk(string serial, bool quiet = false)
    {
        bool installed = false;
        try
        {
            var apk = ApkPath;
            int? bundled = File.Exists(apk) ? ApkUpdater.ReadBundledVersion(apk + ".version") : null;
            await ApkUpdater.EnsureOnceAsync(serial, _apkTried, bundled,
                // Стоит ли приложение — по коду возврата «pm path» (adb передаёт код команды с телефона, Android 7+).
                () => Run($"-s {serial} shell pm path {ApkUpdater.Package}", withStderr: true),
                // Какой версии — из dumpsys (спрашиваем, только если стоит).
                async () => (await Run($"-s {serial} shell dumpsys package {ApkUpdater.Package}", withStderr: true)).output,
                // install -r (с сохранением данных); APK по USB может лететь долго — свой таймаут 120 с.
                async () =>
                {
                    var (code, text) = await Run($"-s {serial} install -r \"{apk}\"", withStderr: true, timeoutSec: 120);
                    if (code == -1) Log.Write("установка APK: превышено время ожидания (120 с)");
                    installed = text.Contains("Success", StringComparison.Ordinal);
                    return text;
                },
                text => Notice?.Invoke(text), quiet, AppVersion.Text);
        }
        catch (Exception e) { Log.Write("APK: " + e.Message); }
        return installed;
    }

    async Task<(int code, string output)> Run(string args, string? exe = null, bool withStderr = false, int timeoutSec = 15)
    {
        var psi = new ProcessStartInfo(exe ?? AdbPath!, args)
        {
            RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true,
        };
        using var p = Process.Start(psi)!;
        // Оба потока читаем одновременно (иначе при полном буфере stderr процесс зависнет), таймаут — на всё ожидание.
        var outTask = p.StandardOutput.ReadToEndAsync();
        var errTask = p.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSec));
        try { await p.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { try { p.Kill(); } catch { } return (-1, ""); }
        var output = await outTask;
        var err = await errTask;
        return (p.ExitCode, withStderr ? output + "\n" + err : output); // stderr — только где просим (иначе собьёт ParseDevices)
    }

    public void Dispose() => _cts.Cancel();
}
