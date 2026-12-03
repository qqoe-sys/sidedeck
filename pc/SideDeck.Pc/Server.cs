using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace SideDeck.Pc;

/// <summary>Один подключённый телефон.</summary>
sealed class Client(WebSocket ws, bool isLocal)
{
    public WebSocket Ws { get; } = ws;
    public bool IsLocal { get; } = isLocal;        // пришёл через USB (127.0.0.1)
    public volatile bool Authed;
    /// <summary>Случайный вызов для этого соединения: телефон доказывает знание токена через HMAC (DeviceAuth).</summary>
    public string Nonce { get; } = DeviceAuth.NewNonce();
    /// <summary>id токена, которым вошёл телефон (уходит в welcome — телефон помнит, чей токен «забыть»).</summary>
    public string? TokenId;
    public string Name { get; set; } = "телефон";
    /// <summary>Телефон сейчас в режиме «Игровой монитор» — ему нужны частые игровые данные.</summary>
    public volatile bool GameOn;
    /// <summary>Телефон сейчас на экране «Медиа» — ему нужен эквалайзер (спектр звука).</summary>
    public volatile bool MediaOn;
    /// <summary>Телефон открыл страницу анализатора (стерео, громкость, темп) — обычный спектр ему мало.</summary>
    public volatile bool AnalyzerOn;
    /// <summary>1 — прошлый кадр спектра этому телефону ещё отправляется: следующий пропускаем, таймер не ждёт.</summary>
    public int SpecBusy;
    readonly SemaphoreSlim _sendLock = new(1, 1);  // WebSocket не любит параллельную отправку

    public Task GameWrite = Task.CompletedTask;
    public Task StatusWrite = Task.CompletedTask;
    public string? DeliveredMediaKey;
    public string? DeliveredArtKey;
    /// <summary>Для какого трека этому телефону уже ушли текст песни и сведения (как DeliveredArtKey у обложки).</summary>
    public string? DeliveredLyricsKey, DeliveredInfoKey;

    public async Task<bool> SendAsync(object msg)
    {
        if (Ws.State != WebSocketState.Open) return false;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(msg, ConfigStore.Wire);
        await _sendLock.WaitAsync();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await Ws.SendAsync(bytes, WebSocketMessageType.Text, true, timeout.Token);
            return true;
        }
        catch { return false; }
        finally { _sendLock.Release(); }
    }
}

/// <summary>WebSocket-сервер: принимает телефоны, рассылает датчики и медиа, выполняет команды.</summary>
public sealed class Server : IAsyncDisposable
{
    readonly ConcurrentDictionary<Client, byte> _clients = new();
    readonly Pairing _pairing = new();
    readonly Sensors _sensors = new();
    readonly Media _media = new();
    readonly AudioSpectrum _spectrum;
    readonly CancellationTokenSource _cts = new();
    AppConfig _cfg;
    WebApplication? _app;
    MediaTimeline? _lastTimeline; // таймлайн из последнего отправленного media — для поиска скачков позиции

    readonly ScreenStreamer? _screen;
    readonly Lazy<TouchInjector> _touch = new(() => new TouchInjector());

    public Server(AppConfig cfg, ScreenStreamer? screen = null)
    {
        _cfg = cfg;
        _media.CoverLookupEnabled = () => _cfg.CoverLookup;
        // Эквалайзер слушает только процесс плеера (звук всей Windows больше не берём).
        _spectrum = new AudioSpectrum(pid => new ProcessLoopbackSource(pid), PublishFrame);
        _media.AppChanged += OnPlayerAppChanged;
        _lyricsFinder = new LyricsFinder(token: () => Yandex.Load());
        _media.TrackChanged += OnTrackChanged;
        _screen = screen;
        if (screen is not null) screen.Stopped += () => { if (_touch.IsValueCreated) _touch.Value.ReleaseAll(); };
    }

    public string PairCode => _pairing.CurrentCode;
    public int ClientCount => _clients.Keys.Count(c => c.Authed);
    public event Action? ClientsChanged;

    public async Task StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o =>
        {
            // Без Wi-Fi слушаем только 127.0.0.1 — тогда доступ есть лишь по USB.
            if (_cfg.AllowWifi) o.ListenAnyIP(_cfg.Port); else o.Listen(IPAddress.Loopback, _cfg.Port);
        });
        _media.ArtUpdated += OnArtUpdated;
        _app = builder.Build();
        _app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(10) });
        _app.MapGet("/", () => "SideDeck");
        _app.Map("/ws", HandleAsync);
        await _app.StartAsync();
        Log.Write($"Сервер запущен на порту {_cfg.Port}, Wi-Fi: {_cfg.AllowWifi}");
        _ = Task.Run(() => PushLoop(_cts.Token));
        _ = Task.Run(() => GameLoop(_cts.Token));
        WarmApps(); // список программ — заранее, в фоне
    }

    async Task HandleAsync(HttpContext ctx)
    {
        if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
        // Браузер всегда ставит заголовок Origin при WebSocket-подключении, и JS-код страницы убрать его не может.
        // Приложение SideDeck (OkHttp) его не шлёт. Значит, Origin есть — это веб-страница: без проверки любой сайт
        // подключился бы к ws://127.0.0.1:47800, вошёл бы «как USB» без кода и нажимал бы клавиши на ПК.
        if (IsBrowserRequest(ctx.Request.Headers.Origin.ToString()))
        {
            Log.Write($"Отклонено подключение из браузера (Origin: {Clean(ctx.Request.Headers.Origin.ToString())})");
            ctx.Response.StatusCode = 403;
            return;
        }
        using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
        var client = new Client(ws, ctx.Connection.RemoteIpAddress is { } ip && IPAddress.IsLoopback(ip));
        _clients[client] = 0;
        try
        {
            // Первым делом — вызов: телефон ответит HMAC от токена, а не самим токеном.
            await client.SendAsync(new { t = "challenge", n = client.Nonce });
            await ReceiveLoop(client);
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException) { }
        finally
        {
            _clients.TryRemove(client, out _);
            UpdateSpectrumListening(); // отвалился последний «Медиа»-телефон — захват звука выключаем
            if (client.Authed) { Log.Write($"Отключился: {client.Name}"); ClientsChanged?.Invoke(); }
        }
    }

    /// <summary>Подключение пришло из браузера (есть заголовок Origin) — такие не пускаем (чистая функция для теста).</summary>
    internal static bool IsBrowserRequest(string? origin) => !string.IsNullOrEmpty(origin);

    async Task ReceiveLoop(Client c)
    {
        var buf = new byte[64 * 1024];
        while (c.Ws.State == WebSocketState.Open)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult r;
            do
            {
                r = await c.Ws.ReceiveAsync(buf, _cts.Token);
                if (r.MessageType == WebSocketMessageType.Close) return;
                ms.Write(buf, 0, r.Count);
                if (ms.Length > 256 * 1024) return; // защита от огромных сообщений
            } while (!r.EndOfMessage);

            JsonObject? msg;
            try { msg = JsonNode.Parse(ms.ToArray()) as JsonObject; } catch { continue; }
            if (msg is null) continue;
            try { await OnMessage(c, msg); }
            catch (Exception e) { Log.Write($"Ошибка команды {msg["t"]}: {e.Message}"); await c.SendAsync(new { t = "error", msg = e.Message }); }
        }
    }

    async Task OnMessage(Client c, JsonObject m)
    {
        var type = (string?)m["t"];

        if (!c.Authed)
        {
            switch (type)
            {
                case "hello" when FindDevice(c, m) is { } known:
                    c.Name = _cfg.DeviceName(known) ?? "телефон";
                    c.TokenId = DeviceAuth.TokenId(known);
                    await Welcome(c);
                    return;
                case "hello" when c.IsLocal:
                case "pair" when c.IsLocal || _pairing.TryCode((string?)m["code"]):
                    var token = Pairing.NewToken();
                    c.Name = Clean((string?)m["device"]) ?? Lang.T("телефон", "phone");
                    c.TokenId = DeviceAuth.TokenId(token);
                    _cfg.AddDevice(token, c.Name);
                    ConfigStore.Save(_cfg);
                    await c.SendAsync(new { t = "paired", token });
                    await Welcome(c);
                    return;
                case "pair":
                    await c.SendAsync(_pairing.IsLocked
                        ? new { t = "error", code = "locked", msg = Lang.T("Слишком много неверных кодов — подождите 30 секунд и откройте новый код в трее", "Too many wrong codes — wait 30 seconds and open a new code in the tray") }
                        : new { t = "error", code = "bad_code", msg = Lang.T("Неверный код", "Wrong code") });
                    return;
                default:
                    await c.SendAsync(new { t = "need_pair", local = c.IsLocal });
                    return;
            }
        }

        switch (type)
        {
            case "press": await Press(c, (string?)m["id"]); break;
            case "seek":
                if (m["pos"] is JsonValue value && value.TryGetValue<long>(out var pos))
                    await _media.SeekAsync((string?)m["track"], pos);
                break;
            case "media": Input.Media((string?)m["cmd"] ?? ""); break;
            case "mouse": Input.Move(Clamp(m["dx"]), Clamp(m["dy"])); break;
            case "click": Input.Click((string?)m["btn"] ?? "left"); break;
            case "scroll": Input.Scroll(Math.Clamp(Clamp(m["dy"]), -20, 20)); break;
            case "tiles_save": await SaveTiles(c, m["tiles"] as JsonArray); break;
            case "ping": await c.SendAsync(new { t = "pong" }); break;
            case "touch": Touch(m["p"] as JsonArray); break;
            case "volume" when m["v"] is { } v: AudioVolume.Set((float)(double)v); break;
            case "apps": await SendApps(c); break;
            case "settings":
                if (ApplySettings(_cfg, m)) ConfigStore.Save(_cfg);
                break;
            case "game": c.GameOn = (bool?)m["on"] ?? false; break;
            case "mediaOn": c.MediaOn = (bool?)m["on"] ?? false; UpdateSpectrumListening(); break;
            case "analyzer": c.AnalyzerOn = (bool?)m["on"] ?? false; UpdateSpectrumListening(); break;
            case "wallpaper_get": _ = Task.Run(() => SendWallpaper(new[] { c })); break;
            case "text": Input.TypeText((string?)m["s"] ?? ""); break;
            case "key":
                if (KeyCombo.Parse((string?)m["k"] ?? "") is { } k) Input.PressCombo(k);
                break;
        }
    }

    /// <summary>
    /// Каким токеном входит телефон. Новый телефон присылает proofs: [{id, p}] — ответы на вызов для каждого
    /// своего токена (у телефона может быть несколько ПК). Старый телефон присылает сам token — его тоже принимаем
    /// (для ПК это не опаснее, чем раньше), чтобы приложение старой версии успело обновиться по USB.
    /// </summary>
    string? FindDevice(Client c, JsonObject m)
    {
        var tokens = _cfg.DeviceTokens();
        if (m["proofs"] is JsonArray proofs)
            foreach (var item in proofs.Take(16))
                if (item is JsonObject o && DeviceAuth.Verify(tokens, (string?)o["id"], (string?)o["p"], c.Nonce) is { } t)
                    return t;
        if ((string?)m["token"] is { } legacy && tokens.Contains(legacy)) return legacy;
        return null;
    }

    /// <summary>
    /// Применяет настройки из сообщения телефона к конфигу (без сохранения). Поля необязательны и независимы:
    /// coverLookup — «Искать обложки в интернете», autoOpen — «Открывать приложение при подключении».
    /// Возвращает true, если что-то прислали (тогда вызывающий сохраняет конфиг).
    /// </summary>
    public static bool ApplySettings(AppConfig cfg, JsonObject m)
    {
        bool any = false;
        if (m["coverLookup"] is JsonValue cl && cl.TryGetValue<bool>(out var cover)) { cfg.CoverLookup = cover; any = true; }
        if (m["autoOpen"] is JsonValue ao && ao.TryGetValue<bool>(out var open)) { cfg.AutoOpen = open; any = true; }
        if (m["lyricsLookup"] is JsonValue ll && ll.TryGetValue<bool>(out var lyr)) { cfg.LyricsLookup = lyr; any = true; }
        // Язык интерфейса ПК — тот же, что выбран на телефоне. Сохраняем, только если изменился.
        if (m["lang"] is JsonValue lg && lg.TryGetValue<string>(out var tag) && tag is "ru" or "en")
        {
            if (cfg.Language != tag) { cfg.Language = tag; any = true; }
            Lang.Set(tag);
        }
        return any;
    }

    async Task Welcome(Client c)
    {
        c.Authed = true;
        Log.Write($"Подключился: {c.Name} ({(c.IsLocal ? "USB" : "Wi-Fi")})");
        ClientsChanged?.Invoke();
        // now — часы ПК (Unix-мс): телефон по ним считает, сколько прошло с отметки позиции трека, не доверяя своим часам.
        await c.SendAsync(new { t = "welcome", name = Environment.MachineName, version = AppVersion.Text, tid = c.TokenId, now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), coverLookup = _cfg.CoverLookup, autoOpen = _cfg.AutoOpen, lyricsLookup = _cfg.LyricsLookup, yandex = Yandex.IsConnected, analyzer = true }); // версия из сборки (csproj), не вписанная руками
        await c.SendAsync(new { t = "tiles", tiles = _cfg.Tiles });
        _ = Task.Run(() => SendWallpaper(new[] { c }));
    }

    /// <summary>Токен Яндекс Музыки (только на ПК, зашифрован). Трей подключает/отключает его через этот же объект.</summary>
    public YandexToken Yandex { get; } = new();

    /// <summary>
    /// Состояние переключателей изменилось на ПК (подключили/отключили Яндекс) — сообщить всем телефонам,
    /// чтобы подпись «куда уходят названия треков» в настройках была честной.
    /// </summary>
    public void BroadcastSettings()
    {
        var msg = new { t = "settings_state", coverLookup = _cfg.CoverLookup, autoOpen = _cfg.AutoOpen, lyricsLookup = _cfg.LyricsLookup, yandex = Yandex.IsConnected };
        foreach (var c in _clients.Keys.Where(x => x.Authed))
            _ = Task.Run(async () => { try { await c.SendAsync(msg); } catch { } });
    }

    async Task Press(Client c, string? id)
    {
        var tile = _cfg.Tiles.FirstOrDefault(t => t.Id == id);
        if (tile is null) return;
        Log.Write($"Кнопка «{tile.Title}» ({tile.Type})");
        switch (tile.Type)
        {
            // Запуск через explorer.exe: он передаёт команду уже работающему Проводнику, а тот — от имени
            // обычного пользователя. Иначе из SideDeck с правами админа программы тоже стартовали бы «от администратора».
            case "app":
                Process.Start(new ProcessStartInfo("explorer.exe", $"shell:AppsFolder\\{tile.Value}") { UseShellExecute = false });
                break;
            case "run":
            case "url":
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{tile.Value}\"") { UseShellExecute = false });
                break;
            case "keys":
                if (KeyCombo.Parse(tile.Value) is { } keys) Input.PressCombo(keys);
                break;
            case "media":
                Input.Media(tile.Value);
                break;
        }
        await c.SendAsync(new { t = "pressed", id });
    }

    /// <summary>Слушаем звук, только пока хоть один подключённый телефон открыл «Медиа».</summary>
    void UpdateSpectrumListening()
    {
        lock (_spectrumLock) // проверка и включение — под одним замком
        {
            bool on = _clients.Keys.Any(c => c.Authed && c.MediaOn);
            if (on && !_spectrumOn) RetargetSpectrum(); // открыли «Медиа» — сначала найти плеер, потом открыть захват
            _spectrumOn = on;
            _spectrum.SetListening(on);
            _spectrum.SetAnalyzer(AnalyzerListening(_clients.Keys.Select(c => (c.Authed, c.MediaOn, c.AnalyzerOn))));
        }
    }
    readonly object _spectrumLock = new();
    // Всё ниже — под _spectrumLock.
    bool _spectrumOn;           // слушаем ли сейчас (хоть один «Медиа»-телефон)
    string _playerApp = "";     // AUMID программы текущего медиа-сеанса
    int? _spectrumTarget;       // процесс плеера, который слушает эквалайзер
    string? _targetLogKey;      // что уже записано в лог — пишем один раз на смену
    int _targetTick;            // счётчик секунд для проверки раз в 2 с (трогает только PushLoop, без замка)

    /// <summary>Сменилась программа медиа-сеанса (зовёт Media из опроса раз в секунду) — ищем её процесс заново.</summary>
    void OnPlayerAppChanged(string aumid)
    {
        lock (_spectrumLock)
        {
            _playerApp = aumid;
            if (_spectrumOn) RetargetSpectrum(); // «Медиа» закрыт — найдём при открытии
        }
    }

    /// <summary>
    /// Раз в 2 с, пока «Медиа» открыт: плеер не найден (запустили позже, звук ещё не играл) или его процесс
    /// завершился — ищем снова. Пока процесс жив, ничего не делаем (одна проверка OpenProcess — копейки).
    /// </summary>
    void CheckSpectrumTarget()
    {
        lock (_spectrumLock)
        {
            if (!_spectrumOn) return;
            if (_spectrumTarget is { } p && PlayerProcess.IsAlive(p)) return;
            RetargetSpectrum();
        }
    }

    /// <summary>AUMID плеера → процесс (сеансы звука Windows) → эквалайзеру. Только под _spectrumLock.</summary>
    void RetargetSpectrum()
    {
        int? pid = null;
        string name = "", error = "";
        if (_playerApp.Length > 0)
        {
            try
            {
                var sessions = PlayerProcess.Sessions();
                pid = PlayerProcess.Resolve(_playerApp, sessions, PlayerProcess.ExeForAumid(_playerApp));
                name = sessions.FirstOrDefault(x => x.Pid == pid)?.ProcessName ?? "";
            }
            catch (Exception e) { error = e.Message; }
        }
        // Лог — один раз на смену (повтор поиска раз в 2 с лог не засоряет). Пустой AUMID — сеанса нет, не пишем.
        var key = $"{_playerApp}|{pid}|{error}";
        if (key != _targetLogKey)
        {
            _targetLogKey = key;
            if (_playerApp.Length > 0)
                Log.Write(pid is { } p
                    ? $"Эквалайзер: плеер {_playerApp} → процесс {name} ({p})"
                    : $"Эквалайзер: плеер {_playerApp} → не найден" + (error.Length > 0 ? $" ({error})" : ""));
        }
        _spectrumTarget = pid;
        _spectrum.SetTarget(pid);
    }

    /// <summary>Анализатор считаем, только если хоть один вошедший «Медиа»-телефон открыл его страницу.</summary>
    internal static bool AnalyzerListening(IEnumerable<(bool Authed, bool MediaOn, bool AnalyzerOn)> clients)
        => clients.Any(c => c.Authed && c.MediaOn && c.AnalyzerOn);

    /// <summary>Спектр (и стерео-поля, если телефону они нужны). l/r — по 40 полос, pk — пики, clip — перегруз.</summary>
    internal static object SpecMessage(SpecFrame f, bool withStereo)
    {
        if (withStereo && f.Stereo is { } s)
            return new
            {
                t = "spec",
                b = Convert.ToBase64String(f.B ?? []),
                l = Convert.ToBase64String(s.L),
                r = Convert.ToBase64String(s.R),
                pk = new[] { (int)s.PeakL, (int)s.PeakR },
                clip = new[] { s.ClipL ? 1 : 0, s.ClipR ? 1 : 0 },
                bal = Math.Round((double)s.Balance, 2),
                wid = Math.Round((double)s.Width, 2),
            };
        return new { t = "spec", b = Convert.ToBase64String(f.B ?? []) };
    }

    internal static object LoudMessage(LoudInfo l) => new { t = "loud", v = l.Lufs is { } v ? Math.Round(v, 1) : (double?)null };

    internal static object TempoMessage(TempoEstimate t) => new
    {
        t = "tempo",
        bpm = t.Bpm is { } b ? Math.Round(b, 1) : (double?)null,
        conf = Math.Round(t.Conf, 2),
        phase = Math.Round(t.Phase, 2),
        beat = t.Beat,
    };

    /// <summary>Что отправить одному «Медиа»-телефону за этот кадр. Droppable — можно пропустить, если прошлый spec ещё уходит.</summary>
    internal static List<(object Msg, bool Droppable)> MessagesFor(SpecFrame f, bool analyzerOn)
    {
        var list = new List<(object, bool)>();
        if (f.B != null) list.Add((SpecMessage(f, analyzerOn && f.Stereo != null), true));
        if (analyzerOn)
        {
            if (f.Loud is { } l) list.Add((LoudMessage(l), false));
            if (f.Tempo is { } t) list.Add((TempoMessage(t), false));
        }
        return list;
    }

    /// <summary>Кадр от таймера эквалайзера → всем «Медиа»-телефонам. Таймер никогда не ждёт сеть.</summary>
    void PublishFrame(SpecFrame f)
    {
        foreach (var c in _clients.Keys)
        {
            if (!c.Authed || !c.MediaOn) continue;
            foreach (var (msg, droppable) in MessagesFor(f, c.AnalyzerOn))
            {
                if (!droppable) { _ = Task.Run(() => c.SendAsync(msg)); continue; } // loud/tempo редкие — не пропускаем
                if (Interlocked.Exchange(ref c.SpecBusy, 1) == 1) continue;         // прошлый spec ещё уходит — этот пропускаем
                _ = Task.Run(async () =>
                {
                    try { await c.SendAsync(msg); }
                    finally { Volatile.Write(ref c.SpecBusy, 0); }
                });
            }
        }
    }

    string? _wallKey;
    int _wallTick;

    /// <summary>Снять текущие обои и отправить телефонам (картинка ~100–200 КБ).</summary>
    async Task SendWallpaper(IEnumerable<Client> to)
    {
        _wallKey = Wallpaper.ChangeKey();
        var jpg = Wallpaper.CaptureJpegBase64();
        if (jpg is null) return;
        foreach (var c in to.Where(x => x.Authed)) await c.SendAsync(new { t = "wallpaper", jpg });
    }

    /// <summary>
    /// Игровые данные: каждые 50 мс уходит пачка точек графика {t:"game", ft:[…]} (до ~3 корзин по 1/60 с),
    /// а каждый 5-й тик (4 раза в секунду) к ней добавляются показатели g (FPS, low, перцентили…).
    /// Работает только пока хоть один телефон открыл «Игровой монитор» — иначе ничего не читаем.
    /// </summary>
    async Task GameLoop(CancellationToken ct)
    {
        int tick = 0;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
        while (await timer.WaitForNextTickAsync(ct))
        {
            var watchers = _clients.Keys.Where(c => c.Authed && c.GameOn).ToList();
            if (watchers.Count == 0) { tick = 0; continue; }
            var msg = GameTick(++tick, GameMonitor.Read, GameMonitor.TakeGraphPoints);
            if (msg is null) continue;
            foreach (var c in watchers)
                if (c.GameWrite.IsCompleted) c.GameWrite = c.SendAsync(msg);
        }
    }

    /// <summary>
    /// Что слать на этом тике (чистая функция — легко тестировать). Каждый тик — точки графика ft;
    /// каждый 5-й — ещё и показатели g. null — слать нечего (нет точек и не 5-й тик).
    /// </summary>
    internal static object? GameTick(int tick, Func<GameStats> read, Func<float[]> points)
    {
        var ft = points();
        if (tick % 5 != 0) return ft.Length == 0 ? null : new { t = "game", ft };
        return new { t = "game", g = read(), ft };
    }

    // Список программ с иконками собирается 10–20 с (замер: 222 программы) — поэтому готовим его
    // в фоне сразу при запуске SideDeck и обновляем раз в 10 минут, если его снова попросили.
    Task<List<(AppEntry app, string? icon)>>? _appsTask;
    DateTime _appsAt;

    void WarmApps()
    {
        _appsAt = DateTime.UtcNow;
        _appsTask = AppCatalog.ListWithIconsAsync(64);
    }

    /// <summary>Программы из «Пуска» с иконками 64 px — для выбора на телефоне.</summary>
    async Task SendApps(Client c)
    {
        if (_appsTask is null || (_appsTask.IsCompleted && DateTime.UtcNow - _appsAt > TimeSpan.FromMinutes(10))) WarmApps();
        var apps = await _appsTask!;
        await c.SendAsync(new { t = "apps", apps = apps.Select(a => new { id = a.app.Id, name = a.app.Name, icon = a.icon }) });
    }

    async Task SaveTiles(Client c, JsonArray? arr)
    {
        if (arr is null || arr.Count > 60) { await c.SendAsync(new { t = "error", msg = Lang.T("Слишком много кнопок", "Too many buttons") }); return; }
        var tiles = arr.Deserialize<List<Tile>>(ConfigStore.Options) ?? new();
        foreach (var t in tiles)
        {
            // Картинки программ делает только ПК: от телефона их не принимаем.
            var old = _cfg.Tiles.FirstOrDefault(o => o.Id == t.Id && o.Type == t.Type && o.Value == t.Value);
            t.Image = old?.Image ?? t.Type switch
            {
                "app" => await AppCatalog.IconForAppAsync(t.Value, 128),
                "run" => await AppCatalog.IconForPathAsync(t.Value, 128),
                _ => null,
            };
            if (TileRules.Validate(t) is { } err) { await c.SendAsync(new { t = "error", msg = $"«{t.Title}»: {err}" }); return; }
        }
        _cfg.Tiles = tiles;
        ConfigStore.Save(_cfg);
        foreach (var other in _clients.Keys.Where(x => x.Authed)) await other.SendAsync(new { t = "tiles", tiles });
    }

    /// <summary>Раз в секунду — датчики; медиа — только при изменении (и раз в 5 с на всякий случай).</summary>
    async Task PushLoop(CancellationToken ct)
    {
        int tick = 0;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(ct))
        {
            var authed = _clients.Keys.Where(c => c.Authed).ToList();
            if (authed.Count == 0) continue; // никого нет — датчики не читаем, ПК не грузим

            // Сменились обои (в Windows или Wallpaper Engine) — раз в 30 с проверяем ключ, шлём новую картинку.
            if (++_wallTick % 30 == 0 && Wallpaper.ChangeKey() != _wallKey) _ = Task.Run(() => SendWallpaper(authed));

            var s = _sensors.Read();
            var media = await _media.ReadAsync(); // заодно поднимает AppChanged, если сменилась программа плеера
            if (++_targetTick % 2 == 0) CheckSpectrumTarget();
            var vol = AudioVolume.Get();
            // Громкость в ключе: сменили на ПК — ползунок на телефоне сразу подвинется.
            var mediaKey = $"{media.Has}|{media.Playing}|{media.ArtKey}|{media.CanSeek}|{vol}";
            var timeline = media.PosMs is { } pm && media.DurMs is { } dm && media.AtUnixMs is { } at
                ? new MediaTimeline(pm, dm, at, media.Rate) : null;
            // Перемотка на ПК — шлём сразу, не ждём 5-секундного повтора.
            var jump = Media.IsTimelineJump(_lastTimeline, timeline, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var refresh = ++tick % 5 == 0 || jump;
            _lastTimeline = timeline;
            foreach (var c in authed)
                if (c.StatusWrite.IsCompleted) c.StatusWrite = SendStatus(c);

            async Task SendStatus(Client c)
            {
                if (!await c.SendAsync(new { t = "sensors", s })) return;
                var sendArt = media.ArtBase64 is not null && media.ArtKey != c.DeliveredArtKey;
                if (refresh || sendArt || mediaKey != c.DeliveredMediaKey)
                {
                    var sent = await c.SendAsync(new
                    {
                        t = "media", has = media.Has, title = media.Title, artist = media.Artist, album = media.Album,
                        app = media.App, playing = media.Playing,
                        art = sendArt ? media.ArtBase64 : null, artKey = media.ArtKey,
                        volume = vol?.level, muted = vol?.muted ?? false,
                        canSeek = media.CanSeek, pos = media.PosMs, dur = media.DurMs, at = media.AtUnixMs, rate = media.Rate,
                    });
                    if (sent)
                    {
                        c.DeliveredMediaKey = mediaKey;
                        if (sendArt) c.DeliveredArtKey = media.ArtKey;
                        else if (media.ArtKey != c.DeliveredArtKey) c.DeliveredArtKey = null;
                    }
                }
                // Текст и сведения уже найдены для этого трека, а телефон их ещё не получал (подключился посреди песни).
                if (media.ArtKey is { } ak)
                {
                    if (LyricsFor(ak, c.DeliveredLyricsKey, _lyricsMsg) is { } lm && await c.SendAsync(lm)) c.DeliveredLyricsKey = ak;
                    if (LyricsFor(ak, c.DeliveredInfoKey, _infoMsg) is { } im && await c.SendAsync(im)) c.DeliveredInfoKey = ak;
                }
            }
        }
    }

    /// <summary>Обложка пришла позже самого media (Windows дочитал или нашли в сети) — отдельное сообщение всем телефонам.</summary>
    // ---------- Текст песни и сведения о треке ----------

    /// <summary>Готовое сообщение для конкретного трека (artKey) — его отдают и тем, кто подключится позже.</summary>
    public sealed record CachedMessage(string ArtKey, object Message);

    readonly LyricsFinder _lyricsFinder;
    readonly TrackInfoFinder _infoFinder = new();
    volatile CachedMessage? _lyricsMsg, _infoMsg;
    CancellationTokenSource? _lyricsCts;
    volatile string? _currentTrack;

    /// <summary>
    /// Что отправить телефону, у которого сейчас трек clientArtKey и которому уже доставлено deliveredKey:
    /// сообщение current, только если оно про этот же трек и ещё не доставлено. Чистая функция — для теста.
    /// </summary>
    internal static object? LyricsFor(string clientArtKey, string? deliveredKey, CachedMessage? current) =>
        current is not null && current.ArtKey == clientArtKey && deliveredKey != clientArtKey ? current.Message : null;

    /// <summary>Новый трек: прошлый поиск отменяем, старые находки забываем, ищем текст и сведения в фоне.</summary>
    void OnTrackChanged(TrackKey tk)
    {
        _currentTrack = tk.ArtKey;
        _lyricsCts?.Cancel();
        _lyricsCts = null;
        _lyricsMsg = null; _infoMsg = null;
        if (!_cfg.LyricsLookup || string.IsNullOrWhiteSpace(tk.Title) || !CoverFinder.IsLookupAllowedApp(tk.App)) return;
        var cts = _lyricsCts = new CancellationTokenSource();
        var fromBrowser = CoverFinder.IsBrowserApp(tk.App);
        _ = Task.Run(async () =>
        {
            try
            {
                if (await _lyricsFinder.FindAsync(tk.Artist, tk.Title, tk.Album, tk.DurMs, fromBrowser, cts.Token) is { } found
                    && !cts.IsCancellationRequested && _currentTrack == tk.ArtKey)
                {
                    var msg = new { t = "lyrics", artKey = tk.ArtKey, lines = found.lines.Select(l => new object[] { l.Ms, l.Text }), source = found.source };
                    _lyricsMsg = new CachedMessage(tk.ArtKey, msg);
                    await Broadcast(msg, tk.ArtKey, c => c.DeliveredLyricsKey = tk.ArtKey);
                }
                if (await _infoFinder.FindAsync(tk.Artist, tk.Title, fromBrowser, cts.Token) is { } i
                    && !cts.IsCancellationRequested && _currentTrack == tk.ArtKey)
                {
                    var msg = new
                    {
                        t = "trackinfo", artKey = tk.ArtKey, album = i.Album, date = i.Date, genre = i.Genre, track = i.Track,
                        tracks = i.Tracks, kind = i.Kind, label = i.Label, isrc = i.Isrc, bpm = i.Bpm, @explicit = i.Explicit,
                    };
                    _infoMsg = new CachedMessage(tk.ArtKey, msg);
                    await Broadcast(msg, tk.ArtKey, c => c.DeliveredInfoKey = tk.ArtKey);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { Log.Write("Текст/сведения: " + e.Message); }
        });
    }

    /// <summary>Разослать всем подключённым телефонам и отметить доставку.</summary>
    async Task Broadcast(object msg, string artKey, Action<Client> delivered)
    {
        foreach (var c in _clients.Keys.Where(x => x.Authed))
            try { if (await c.SendAsync(msg)) delivered(c); }
            catch (Exception e) { Log.Write("Текст: отправка: " + e.Message); }
    }

    void OnArtUpdated(string artKey, string art, bool hq)
    {
        foreach (var c in _clients.Keys.Where(x => x.Authed))
            _ = Task.Run(async () =>
            {
                try { await c.SendAsync(new { t = "art", artKey, art, hq }); }
                catch (Exception e) { Log.Write("Обложка: " + e.Message); }
            });
    }

    /// <summary>Касания второго экрана: [[id, x 0..1, y 0..1, 0=down|1=move|2=up], ...].</summary>
    void Touch(JsonArray? arr)
    {
        if (arr is null || _screen?.Area is not { } area) return; // экран не транслируется — касаться нечего
        var pts = new List<(int, float, float, int)>();
        foreach (var n in arr.Take(10))
            if (n is JsonArray a && a.Count == 4)
                pts.Add(((int)a[0]!, (float)(double)a[1]!, (float)(double)a[2]!, (int)a[3]!));
        _touch.Value.Apply(pts, area);
    }

    static int Clamp(JsonNode? n) => n is null ? 0 : Math.Clamp((int)Math.Round((double)n), -2000, 2000);
    static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : new string(s.Where(ch => !char.IsControl(ch)).Take(40).ToArray());

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _spectrum.Dispose();
        if (_app is not null) await _app.DisposeAsync();
        _sensors.Dispose();
    }
}
