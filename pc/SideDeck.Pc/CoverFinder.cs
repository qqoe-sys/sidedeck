using System.Collections.Concurrent;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace SideDeck.Pc;

/// <summary>
/// Ищет обложку трека хорошего качества в интернете (Яндекс Музыка, затем iTunes), кэширует на диск.
/// Принимаем картинку только если артист и название совпали с тем, что играет, — иначе вернём null
/// и телефон останется с картинкой от Windows. Токены/ключи не используем.
/// </summary>
public sealed partial class CoverFinder
{
    const int MaxSide = 1000;           // большая сторона уменьшенной обложки, px
    const int CacheLimit = 300;         // сколько файлов держим в кэше
    const int MaxDownload = 4_000_000;  // скачивать картинки крупнее не будем

    readonly string _dir;
    readonly Func<string, CancellationToken, Task<byte[]?>> _fetch;
    readonly Func<byte[], Task<byte[]?>> _resize;
    // «Не нашли» помним в памяти, чтобы повторы того же трека не долбили сервер.
    readonly ConcurrentDictionary<string, byte> _misses = new();

    static readonly HttpClient Http = MakeClient();
    static HttpClient MakeClient()
    {
        // Куки выключены: сервер не должен узнавать нас между запросами
        var c = new HttpClient(new SocketsHttpHandler { UseCookies = false }) { Timeout = TimeSpan.FromSeconds(3) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("SideDeck/0.7");
        return c;
    }

    /// <param name="cacheDir">Папка кэша (по умолчанию %APPDATA%\SideDeck\covers).</param>
    /// <param name="fetch">Скачать URL → байты (null при ошибке). В тестах подменяется — сети нет.</param>
    /// <param name="resize">Уменьшить картинку до ≤ 1000 px и перекодировать в JPEG q90.</param>
    public CoverFinder(string? cacheDir = null,
        Func<string, CancellationToken, Task<byte[]?>>? fetch = null,
        Func<byte[], Task<byte[]?>>? resize = null)
    {
        _dir = cacheDir ?? Path.Combine(ConfigStore.Dir, "covers");
        _fetch = fetch ?? HttpFetch;
        _resize = resize ?? ResizeJpegAsync;
    }

    // ---------- чистые функции (их и тестируем) ----------

    /// <summary>Нижний регистр, ё→е, только буквы/цифры/пробелы, пробелы схлопнуты.</summary>
    public static string Normalize(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s.ToLowerInvariant().Replace('ё', 'е'))
            sb.Append(char.IsLetterOrDigit(ch) ? ch : ' ');
        return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    const string JunkWords = @"official|music video|video|audio|lyrics?|lyric video|4k|hd|hq|visuali[sz]er|премьера|клип|mood";
    // (Official Video), [4K], (премьера клипа, 2026) — скобки, где есть слово-мусор.
    [GeneratedRegex(@"\s*[\(\[][^\)\]]*\b(" + JunkWords + @")\b[^\)\]]*[\)\]]", RegexOptions.IgnoreCase)]
    private static partial Regex JunkBracketsRx();
    // «Song | Visualizer» — хвост после «|».
    [GeneratedRegex(@"\s*\|[^|]*\b(" + JunkWords + @")\b.*$", RegexOptions.IgnoreCase)]
    private static partial Regex JunkPipeRx();
    // «Song HD» — одинокий хвост.
    [GeneratedRegex(@"\s+(hd|hq|4k)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex JunkTailRx();
    [GeneratedRegex(@"\s+[-–—]\s+Topic\s*$|VEVO\s*$|\bOfficial\b", RegexOptions.IgnoreCase)]
    private static partial Regex ArtistJunkRx();
    [GeneratedRegex(@"\s+[-–—]\s+")]
    private static partial Regex SplitRx();
    // Скобки и хвост после « - » в найденном названии: «Song (Remastered)», «Song - Live».
    [GeneratedRegex(@"\s*[\(\[][^\)\]]*[\)\]]|\s+[-–—]\s+.*$")]
    private static partial Regex ExtrasRx();
    // feat./ft. — для iTunes из запроса убираем (Яндексу оставляем).
    [GeneratedRegex(@"\s*[\(\[]\s*(feat|ft)\b[^\)\]]*[\)\]]|\s+(feat|ft)\.?\s.*$", RegexOptions.IgnoreCase)]
    private static partial Regex FeatRx();

    /// <summary>
    /// Можно ли искать обложку для этого приложения? Мессенджеры кладут в «артист» имя собеседника
    /// (голосовые сообщения) — такое в интернет отправлять нельзя. AUMID в нижнем регистре сверяем со списком запретов.
    /// </summary>
    public static bool IsLookupAllowedApp(string aumid)
    {
        var a = (aumid ?? "").ToLowerInvariant();
        string[] deny = { "telegram", "whatsapp", "discord", "viber", "skype", "teams", "zoom", "slack", "signal" };
        return !deny.Any(a.Contains);
    }

    /// <summary>
    /// Чистит артиста и название от мусора YouTube. Для браузера, если в названии есть « - »/« — »,
    /// артист берётся из названия («Артист - Трек»): имя канала артистом не считается.
    /// </summary>
    public static (string artist, string title) CleanQuery(string artist, string title, bool fromBrowser)
    {
        title = JunkBracketsRx().Replace(title, "");
        title = JunkPipeRx().Replace(title, "");
        title = JunkTailRx().Replace(title, "").Trim();

        if (fromBrowser)
        {
            var parts = SplitRx().Split(title, 2);
            if (parts.Length == 2 && parts[0].Trim().Length > 0 && parts[1].Trim().Length > 0)
            {
                artist = parts[0].Trim();
                title = parts[1].Trim();
            }
        }
        artist = ArtistJunkRx().Replace(artist, "").Trim();
        return (artist, title);
    }

    /// <summary>
    /// Нашли ту самую песню? Артист: одно содержит другое или есть общее слово ≥ 3 букв.
    /// Название: одно начинается с другого (так проходит «… (Remastered)»).
    /// </summary>
    public static bool Matches(string wantArtist, string wantTitle, string gotArtist, string gotTitle)
    {
        var wa = Normalize(wantArtist); var ga = Normalize(gotArtist);
        var wt = Normalize(FeatRx().Replace(wantTitle, "")); // «Трек (feat. X)» → «Трек»: у Яндекса название без feat.
        var gt = Normalize(gotTitle);
        if (wa.Length == 0 || ga.Length == 0 || wt.Length == 0 || gt.Length == 0) return false;

        bool artistOk = ga.Contains(wa) || wa.Contains(ga)
            || wa.Split(' ').Any(tok => tok.Length >= 3 && ga.Split(' ').Contains(tok));
        // Название — целиком, по словам. Найденное не бывает короче искомого; лишнее допустимо только
        // в скобках или после « - » («(Remastered)», «- Live»), но не «Song 2» к «Song» и не «Songbird».
        bool titleOk = gt == wt || Normalize(ExtrasRx().Replace(gotTitle, "")) == wt;
        return artistOk && titleOk;
    }

    /// <summary>Из ответа Яндекса берёт обложку первого подходящего трека (с %% → 1000x1000), иначе null.</summary>
    public static string? PickYandex(string json, string artist, string title)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("result", out var r) || !r.TryGetProperty("tracks", out var tr)
                || !tr.TryGetProperty("results", out var arr) || arr.ValueKind != JsonValueKind.Array) return null;
            foreach (var t in arr.EnumerateArray())
            {
                if (!t.TryGetProperty("coverUri", out var cu) || cu.GetString() is not { Length: > 0 } cover) continue; // без обложки — пропускаем
                var gotTitle = t.TryGetProperty("title", out var tt) ? tt.GetString() ?? "" : "";
                var names = t.TryGetProperty("artists", out var ar) && ar.ValueKind == JsonValueKind.Array
                    ? ar.EnumerateArray().Select(a => a.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "")
                    : Enumerable.Empty<string>();
                if (!Matches(artist, title, string.Join(' ', names), gotTitle)) continue;
                var url = cover.Replace("%%", "1000x1000");
                return url.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? url : "https://" + url;
            }
        }
        catch (JsonException) { }
        return null;
    }

    /// <summary>Из ответа iTunes берёт artworkUrl100 первого подходящего трека, увеличив до 1000x1000bb.</summary>
    public static string? PickItunes(string json, string artist, string title)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("results", out var arr) || arr.ValueKind != JsonValueKind.Array) return null;
            foreach (var t in arr.EnumerateArray())
            {
                if (!t.TryGetProperty("artworkUrl100", out var au) || au.GetString() is not { Length: > 0 } art) continue;
                var ga = t.TryGetProperty("artistName", out var a) ? a.GetString() ?? "" : "";
                var gt = t.TryGetProperty("trackName", out var n) ? n.GetString() ?? "" : "";
                if (!Matches(artist, title, ga, gt)) continue;
                return art.Replace("100x100bb", "1000x1000bb");
            }
        }
        catch (JsonException) { }
        return null;
    }

    /// <summary>
    /// Источник — браузер? AUMID содержит chrome/msedge/firefox/opera/browser, но не music
    /// («music» отсекает приложение Яндекс Музыки, чей точный AUMID заранее неизвестен).
    /// </summary>
    public static bool IsBrowserApp(string app)
    {
        var a = app.ToLowerInvariant();
        if (a.Contains("music")) return false;
        return a.Contains("chrome") || a.Contains("msedge") || a.Contains("firefox") || a.Contains("opera") || a.Contains("browser");
    }

    /// <summary>Оставляет в кэше не больше limit самых свежих файлов (по времени записи — оно обновляется при каждом попадании).</summary>
    public static void EvictOldest(string dir, int limit)
    {
        try
        {
            var files = new DirectoryInfo(dir).GetFiles("*.jpg").OrderByDescending(f => f.LastWriteTimeUtc).ToList();
            foreach (var f in files.Skip(limit)) { try { f.Delete(); } catch { } }
        }
        catch { /* кэш — удобство, не ломаем из-за него */ }
    }

    static string CacheName(string artist, string title) =>
        Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(Normalize(artist) + "|" + Normalize(title)))).ToLowerInvariant() + ".jpg";

    // ---------- поиск ----------

    /// <summary>
    /// base64 JPEG (≤ 1000 px, q90) или null, если уверенного совпадения нет. Пишет в лог источник.
    /// Исключения сети/картинки проглатывает (кроме отмены) — поиск не должен ничего ронять.
    /// </summary>
    public async Task<string?> FindAsync(string artist, string title, bool fromBrowser, CancellationToken ct)
    {
        (artist, title) = CleanQuery(artist, title, fromBrowser);
        if (Normalize(artist).Length == 0 || Normalize(title).Length == 0) return null;

        var name = CacheName(artist, title);
        var path = Path.Combine(_dir, name);
        try
        {
            if (File.Exists(path))
            {
                var bytes = await File.ReadAllBytesAsync(path, ct);
                if (bytes.Length > 2 && bytes[0] == 0xFF && bytes[1] == 0xD8)
                {
                    File.SetLastWriteTimeUtc(path, DateTime.UtcNow); // «открыт недавно» — для вытеснения старых
                    Log.Write($"Обложка: кэш для {artist} — {title}");
                    return Convert.ToBase64String(bytes);
                }
                try { File.Delete(path); } catch { } // битый файл — удаляем и ищем заново
            }
            if (_misses.ContainsKey(name)) return null;

            var iTitle = FeatRx().Replace(title, "").Trim();      // iTunes — без feat., Яндексу оставляем как есть
            byte[]? jpeg; string source = "";
            var failed = new StrongBox<bool>(); // true — был сбой сети/картинки: «не нашли» тогда не запоминаем

            var yUrl = "https://api.music.yandex.net/search?text=" + Uri.EscapeDataString(artist + " " + title) + "&type=track&page=0";
            jpeg = await TryUrl(await Json(yUrl, ct), j => PickYandex(j, artist, title), failed, ct);
            if (jpeg is not null) source = "яндекс";
            else
            {
                var iUrl = "https://itunes.apple.com/search?term=" + Uri.EscapeDataString(artist + " " + iTitle) + "&entity=song&limit=5&country=ru";
                jpeg = await TryUrl(await Json(iUrl, ct), j => PickItunes(j, artist, title), failed, ct);
                if (jpeg is not null) source = "itunes";
            }

            if (jpeg is null)
            {
                if (!failed.Value) _misses[name] = 0; // запоминаем, только если оба источника ответили и совпадения нет
                return null;
            }

            Directory.CreateDirectory(_dir);
            var tmp = path + ".tmp"; // пишем во временный файл и подменяем — обрыв не оставит битый кэш
            await File.WriteAllBytesAsync(tmp, jpeg, ct);
            File.Move(tmp, path, true);
            EvictOldest(_dir, CacheLimit);
            Log.Write($"Обложка: {source} для {artist} — {title}");
            return Convert.ToBase64String(jpeg);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) { Log.Write("Обложка: поиск: " + e.Message); return null; }
    }

    async Task<string?> Json(string url, CancellationToken ct) =>
        await _fetch(url, ct) is { } b ? Encoding.UTF8.GetString(b) : null;

    /// <summary>json ответа → URL картинки → скачать → уменьшить. null на любом шаге = «не вышло».</summary>
    async Task<byte[]?> TryUrl(string? json, Func<string, string?> pick, StrongBox<bool> failed, CancellationToken ct)
    {
        if (json is null) { failed.Value = true; return null; }   // запрос не удался
        if (pick(json) is not { } imgUrl) return null;            // ответ пришёл, совпадения нет
        var raw = await _fetch(imgUrl, ct);
        var res = raw is null ? null : await _resize(raw);
        if (res is null) failed.Value = true;                      // картинка не скачалась/не уменьшилась
        return res;
    }

    static async Task<byte[]?> HttpFetch(string url, CancellationToken ct)
    {
        try
        {
            using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
            {
                LogHttpFailure(url, (int)resp.StatusCode);
                return null;
            }
            if (resp.Content.Headers.ContentLength > MaxDownload) return null;
            return await resp.Content.ReadAsByteArrayAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return null; } // таймаут 3 с, нет сети и т. п. — просто «не нашли»
    }

    // Не чаще раза в минуту на хост пишем в лог неуспешный HTTP-статус (например, Яндекс закрыл API без токена).
    static readonly ConcurrentDictionary<string, DateTime> LastHttpLog = new();
    static void LogHttpFailure(string url, int status)
    {
        var host = Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : "?";
        var now = DateTime.UtcNow;
        if (LastHttpLog.TryGetValue(host, out var prev) && now - prev < TimeSpan.FromMinutes(1)) return;
        LastHttpLog[host] = now;
        Log.Write($"Обложка: {host} ответил {status}");
    }

    // ---------- картинка ----------

    /// <summary>
    /// Уменьшает до ≤ 1000 px по большей стороне (пропорции сохраняются) и кодирует в JPEG качества 90
    /// через Windows.Graphics.Imaging. JPEG, который уже не больше 1000 px, отдаём как есть.
    /// </summary>
    public static async Task<byte[]?> ResizeJpegAsync(byte[] src)
    {
        try
        {
            using var inStream = new InMemoryRandomAccessStream();
            using (var w = new DataWriter(inStream))
            {
                w.WriteBytes(src);
                await w.StoreAsync();
                w.DetachStream();
            }
            inStream.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(inStream);
            uint w0 = decoder.PixelWidth, h0 = decoder.PixelHeight;
            if (w0 == 0 || h0 == 0) return null;
            if (Math.Max(w0, h0) <= MaxSide && decoder.DecoderInformation.CodecId == BitmapDecoder.JpegDecoderId) return src;

            double k = Math.Min(1.0, (double)MaxSide / Math.Max(w0, h0));
            var transform = new BitmapTransform
            {
                ScaledWidth = Math.Max(1, (uint)Math.Round(w0 * k)),
                ScaledHeight = Math.Max(1, (uint)Math.Round(h0 * k)),
                InterpolationMode = BitmapInterpolationMode.Fant,
            };
            var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, transform,
                ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);

            using var outStream = new InMemoryRandomAccessStream();
            var props = new BitmapPropertySet { { "ImageQuality", new BitmapTypedValue(0.9f, Windows.Foundation.PropertyType.Single) } };
            var enc = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, outStream, props);
            enc.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, transform.ScaledWidth, transform.ScaledHeight, 96, 96, pixels.DetachPixelData());
            await enc.FlushAsync();

            outStream.Seek(0);
            var buf = new byte[outStream.Size];
            using var reader = new DataReader(outStream);
            await reader.LoadAsync((uint)outStream.Size);
            reader.ReadBytes(buf);
            return buf;
        }
        catch (Exception e) { Log.Write("Обложка: уменьшение: " + e.Message); return null; }
    }
}
