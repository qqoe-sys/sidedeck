using System.Collections.Concurrent;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;

namespace SideDeck.Pc;

/// <summary>
/// Скачивание для поиска текстов и сведений: (код ответа, тело). Код 0 — сеть не ответила (таймаут, нет связи).
/// Подменяется в тестах словарём «URL → ответ», поэтому тесты не ходят в интернет.
/// </summary>
public delegate Task<(int status, byte[]? body)> LookupFetch(string url, IReadOnlyDictionary<string, string>? headers, CancellationToken ct);

/// <summary>Общий HTTP для поиска текстов и сведений — те же правила, что у обложек: 3 с, без cookies.</summary>
static class LookupHttp
{
    static readonly HttpClient Http = MakeClient();
    static HttpClient MakeClient()
    {
        var c = new HttpClient(new SocketsHttpHandler { UseCookies = false }) { Timeout = TimeSpan.FromSeconds(3) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("SideDeck/0.7");
        return c;
    }

    public static async Task<(int, byte[]?)> FetchAsync(string url, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (headers is not null) foreach (var (k, v) in headers) req.Headers.TryAddWithoutValidation(k, v);
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode) return ((int)resp.StatusCode, null);
            if (resp.Content.Headers.ContentLength is > 2_000_000) return (413, null); // огромное — не нужно
            return (200, await resp.Content.ReadAsByteArrayAsync(ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return (0, null); } // таймаут или нет связи
    }
}

/// <summary>
/// Ищет синхронный текст песни: сначала Яндекс Музыка (только если подключён токен), потом lrclib.net.
/// Находку кладёт в кэш на диск (%APPDATA%\SideDeck\lyrics, *.lrc), «не нашли» помнит в памяти —
/// но только если оба источника честно ответили (при сбое сети пробуем снова в следующий раз).
/// </summary>
public sealed class LyricsFinder
{
    /// <summary>
    /// Ключ подписи запросов текста — тот же, что у приложения Яндекс Музыки для Android.
    /// Источник: открытая библиотека MarshalX/yandex-music-api, yandex_music/utils/sign_request.py (DEFAULT_SIGN_KEY).
    /// </summary>
    public const string YandexSignKey = "p93jhgh689SBReK6ghtw62";
    const int CacheLimit = 300;

    readonly string _dir;
    readonly LookupFetch _fetch;
    readonly Func<string?> _token;
    readonly Func<long> _nowUnix;
    readonly Action<string> _log;
    readonly ConcurrentDictionary<string, byte> _misses = new();
    static int _tokenRejectedLogged; // «Яндекс отклонил токен» — в лог один раз за запуск

    /// <param name="token">Токен Яндекса или null (не подключён — Яндекс не спрашиваем).</param>
    public LyricsFinder(string? cacheDir = null, LookupFetch? fetch = null, Func<string?>? token = null,
        Func<long>? nowUnix = null, Action<string>? log = null)
    {
        _dir = cacheDir ?? Path.Combine(ConfigStore.Dir, "lyrics");
        _fetch = fetch ?? LookupHttp.FetchAsync;
        _token = token ?? (() => null);
        _nowUnix = nowUnix ?? (() => DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        _log = log ?? Log.Write;
    }

    static string CacheName(string artist, string title) =>
        Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(CoverFinder.Normalize(artist) + "|" + CoverFinder.Normalize(title)))).ToLowerInvariant() + ".lrc";

    /// <summary>Строки текста и откуда они («yandex» | «lrclib» | «cache») или null, если синхронного текста нет.</summary>
    public async Task<(IReadOnlyList<LyricLine> lines, string source)?> FindAsync(
        string artist, string title, string album, long? durMs, bool fromBrowser, CancellationToken ct)
    {
        (artist, title) = CoverFinder.CleanQuery(artist, title, fromBrowser);
        if (CoverFinder.Normalize(artist).Length == 0 || CoverFinder.Normalize(title).Length == 0) return null;
        var name = CacheName(artist, title);
        var path = Path.Combine(_dir, name);
        try
        {
            if (File.Exists(path))
            {
                var cached = LyricsParsing.ParseLrc(await File.ReadAllTextAsync(path, ct));
                if (cached.Count > 0)
                {
                    File.SetLastWriteTimeUtc(path, DateTime.UtcNow); // «открыт недавно» — для вытеснения старых
                    return (cached, "cache");
                }
                try { File.Delete(path); } catch { } // битый файл — ищем заново
            }
            if (_misses.ContainsKey(name)) return null;

            bool failed = false; // был сбой сети — тогда «не нашли» не запоминаем
            string? lrc = null, source = null;

            if (_token() is { } token)
            {
                var (y, yFailed) = await FromYandex(artist, title, durMs, token, ct);
                failed |= yFailed;
                if (y is not null) { lrc = y; source = "yandex"; }
            }
            if (lrc is null)
            {
                var (l, lFailed) = await FromLrclib(artist, title, album, durMs, ct);
                failed |= lFailed;
                if (l is not null) { lrc = l; source = "lrclib"; }
            }

            var lines = lrc is null ? Array.Empty<LyricLine>() : LyricsParsing.ParseLrc(lrc);
            if (lines.Count == 0)
            {
                if (!failed) _misses[name] = 0;
                return null;
            }
            SafeFiles.EnsureDir(_dir);
            var tmp = path + ".tmp"; // временный файл и подмена — обрыв записи не оставит битый кэш
            SafeFiles.PrepareTarget(tmp);
            await File.WriteAllTextAsync(tmp, lrc, ct);
            SafeFiles.PrepareTarget(path);
            File.Move(tmp, path, true);
            EvictOldest();
            _log($"Текст: {source} для {artist} — {title}");
            return (lines, source!);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) { _log("Текст: поиск: " + e.Message); return null; }
    }

    /// <summary>Яндекс: поиск id трека → подписанный запрос текста (с токеном) → скачать LRC.</summary>
    async Task<(string? lrc, bool failed)> FromYandex(string artist, string title, long? durMs, string token, CancellationToken ct)
    {
        var (s, body) = await _fetch("https://api.music.yandex.net/search?text=" + Uri.EscapeDataString(artist + " " + title) + "&type=track&page=0", null, ct);
        if (s == 0) return (null, true);
        if (s != 200 || body is null || LyricsParsing.PickYandexTrackId(Encoding.UTF8.GetString(body), artist, title, durMs) is not { } id) return (null, false);

        long ts = _nowUnix();
        var sign = LyricsParsing.YandexSign(id, ts, YandexSignKey);
        var url = $"https://api.music.yandex.net/tracks/{id}/lyrics?format=LRC&timeStamp={ts}&sign={Uri.EscapeDataString(sign)}";
        var (ls, lbody) = await _fetch(url, new Dictionary<string, string> { ["Authorization"] = "OAuth " + token }, ct);
        if (ls == 0) return (null, true);
        if (ls is 401 or 403)
        {
            if (Interlocked.Exchange(ref _tokenRejectedLogged, 1) == 0)
                _log($"Текст: Яндекс отклонил токен (код {ls}) — переподключите аккаунт в трее");
            return (null, false);
        }
        if (ls != 200 || lbody is null || LyricsParsing.YandexLyricsDownloadUrl(Encoding.UTF8.GetString(lbody)) is not { } dl) return (null, false);
        var (fs, file) = await _fetch(dl, null, ct);
        if (fs == 0) return (null, true);
        return (fs == 200 && file is not null ? Encoding.UTF8.GetString(file) : null, false);
    }

    /// <summary>lrclib: точный /api/get (с альбомом и длительностью, если есть), иначе /api/search.</summary>
    async Task<(string? lrc, bool failed)> FromLrclib(string artist, string title, string album, long? durMs, CancellationToken ct)
    {
        var q = "artist_name=" + Uri.EscapeDataString(artist) + "&track_name=" + Uri.EscapeDataString(title);
        var get = "https://lrclib.net/api/get?" + q
            + (string.IsNullOrWhiteSpace(album) ? "" : "&album_name=" + Uri.EscapeDataString(album))
            + (durMs is > 0 ? "&duration=" + (durMs.Value / 1000) : "");
        var (s, body) = await _fetch(get, null, ct);
        if (s == 0) return (null, true);
        if (s == 200 && body is not null && LyricsParsing.PickLrclibSynced(Encoding.UTF8.GetString(body), artist, title, durMs) is { } lrc) return (lrc, false);

        var (s2, body2) = await _fetch("https://lrclib.net/api/search?" + q, null, ct);
        if (s2 == 0) return (null, true);
        return (s2 == 200 && body2 is not null ? LyricsParsing.PickLrclibSynced(Encoding.UTF8.GetString(body2), artist, title, durMs) : null, false);
    }

    /// <summary>Оставляет в кэше не больше CacheLimit самых свежих файлов.</summary>
    void EvictOldest()
    {
        try
        {
            foreach (var f in new DirectoryInfo(_dir).GetFiles("*.lrc").OrderByDescending(f => f.LastWriteTimeUtc).Skip(CacheLimit))
                try { f.Delete(); } catch { }
        }
        catch { /* кэш — удобство, из-за него ничего не роняем */ }
    }
}
