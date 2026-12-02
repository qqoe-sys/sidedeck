using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SideDeck.Pc;

/// <summary>Одна строка синхронного текста: с какой миллисекунды трека она звучит и что в ней.</summary>
public sealed record LyricLine(long Ms, string Text);

/// <summary>
/// Чистые функции для текста песни: разбор формата LRC и ответов Яндекс Музыки и lrclib.net.
/// Сети здесь нет — только строки на входе, поэтому всё легко проверяется тестами.
/// </summary>
public static partial class LyricsParsing
{
    // [mm:ss], [mm:ss.x], [mm:ss.xx], [mm:ss.xxx] — метка времени строки.
    [GeneratedRegex(@"\[(\d{1,3}):(\d{1,2})(?:[.:](\d{1,3}))?\]")]
    private static partial Regex TimeTagRx();
    // <mm:ss.xx> — метки отдельных слов («караоке»): по строкам они не нужны, вырезаем.
    [GeneratedRegex(@"<\d{1,3}:\d{1,2}(?:[.:]\d{1,3})?>")]
    private static partial Regex WordTagRx();
    // [offset:+500] — сдвиг всего текста в мс (положительный — текст раньше).
    [GeneratedRegex(@"^\[offset:\s*([+-]?\d+)\s*\]", RegexOptions.IgnoreCase)]
    private static partial Regex OffsetRx();

    /// <summary>
    /// LRC → строки по времени. Строка может нести несколько меток («припев повторяется») — тогда она
    /// попадает в список несколько раз. Метаданные ([ar:], [ti:] …) пропускаются, пустые строки-паузы
    /// сохраняются (на телефоне это «♪»). Нет ни одной метки — пустой список (несинхронный текст не берём).
    /// </summary>
    public static IReadOnlyList<LyricLine> ParseLrc(string lrc)
    {
        long offset = 0;
        var res = new List<LyricLine>();
        foreach (var raw in (lrc ?? "").Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (OffsetRx().Match(line) is { Success: true } om) { long.TryParse(om.Groups[1].Value, out offset); continue; }

            // Все метки подряд в начале строки; после них — сам текст.
            var times = new List<long>();
            int pos = 0;
            while (TimeTagRx().Match(line, pos) is { Success: true } m && m.Index == pos)
            {
                long min = long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                long sec = long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                // Дробная часть: «5» = 0,5 с, «34» = 0,34 с, «345» = 0,345 с — дополняем нулями до трёх цифр.
                var frac = m.Groups[3].Success ? m.Groups[3].Value.PadRight(3, '0') : "000";
                times.Add(min * 60_000 + sec * 1000 + long.Parse(frac, CultureInfo.InvariantCulture));
                pos = m.Index + m.Length;
            }
            if (times.Count == 0) continue; // метаданные или строка без метки

            var text = WordTagRx().Replace(line[pos..], "").Trim();
            foreach (var t in times) res.Add(new LyricLine(t, text));
        }
        // Сдвиг применяем после чтения всего файла: [offset:] может стоять где угодно.
        // OrderBy стабильный — строки с одинаковой меткой остаются в порядке файла.
        return res.Select(l => l with { Ms = Math.Max(0, l.Ms - offset) }).OrderBy(l => l.Ms).ToList();
    }

    /// <summary>
    /// Подпись запроса текста к API Яндекс Музыки: Base64(HMAC-SHA256(секрет, id трека + время)).
    /// Так делает официальное приложение; без подписи сервер текст не отдаёт.
    /// </summary>
    public static string YandexSign(string trackId, long timeStamp, string secret) =>
        Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret),
            Encoding.UTF8.GetBytes(trackId + timeStamp.ToString(CultureInfo.InvariantCulture))));

    /// <summary>
    /// Из ответа поиска Яндекса (тот же, что для обложек) — id первого совпавшего трека.
    /// id бывает числом или строкой «трек:альбом» — берём часть до двоеточия.
    /// </summary>
    public static string? PickYandexTrackId(string searchJson, string artist, string title, long? durMs = null)
    {
        try
        {
            using var doc = JsonDocument.Parse(searchJson);
            if (!doc.RootElement.TryGetProperty("result", out var r) || !r.TryGetProperty("tracks", out var tr)
                || !tr.TryGetProperty("results", out var arr) || arr.ValueKind != JsonValueKind.Array) return null;
            var found = new List<(string id, long? ms)>();
            foreach (var t in arr.EnumerateArray())
            {
                var gotTitle = t.TryGetProperty("title", out var tt) ? tt.GetString() ?? "" : "";
                var names = t.TryGetProperty("artists", out var ar) && ar.ValueKind == JsonValueKind.Array
                    ? ar.EnumerateArray().Select(a => a.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "")
                    : Enumerable.Empty<string>();
                if (!CoverFinder.Matches(artist, title, string.Join(' ', names), gotTitle)) continue;
                if (!t.TryGetProperty("id", out var idEl)) continue;
                var id = idEl.ValueKind switch
                {
                    JsonValueKind.Number => idEl.GetRawText(),
                    JsonValueKind.String => idEl.GetString() ?? "",
                    _ => "",
                };
                id = id.Split(':')[0].Trim();
                long? ms = t.TryGetProperty("durationMs", out var d) && d.TryGetInt64(out var dv) ? dv : null;
                if (id.Length > 0 && id.All(char.IsAsciiDigit)) found.Add((id, ms));
            }
            return BestByDuration(found, durMs);
        }
        catch (JsonException) { }
        return null;
    }

    /// <summary>
    /// Из подходящих по названию версий трека выбрать ту, что совпадает по длительности. Иначе легко взять
    /// «Live» или ремастер с другой длиной — текст поедет не в такт, а это хуже, чем без текста.
    /// Длительность трека неизвестна — первая подходящая (как раньше). Известна — ближайшая не дальше 5 с;
    /// у кого длительности в ответе нет — только если версий с длительностью рядом не нашлось.
    /// </summary>
    static T? BestByDuration<T>(List<(T value, long? ms)> found, long? durMs) where T : class
    {
        if (found.Count == 0) return null;
        if (durMs is not > 0) return found[0].value;
        var near = found.Where(f => f.ms is { } m && Math.Abs(m - durMs.Value) <= 5000)
            .OrderBy(f => Math.Abs(f.ms!.Value - durMs.Value)).Select(f => f.value).FirstOrDefault();
        return near ?? found.Where(f => f.ms is null).Select(f => f.value).FirstOrDefault();
    }

    /// <summary>Ответ /tracks/{id}/lyrics → ссылка на файл LRC (result.downloadUrl) или null.</summary>
    public static string? YandexLyricsDownloadUrl(string lyricsJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(lyricsJson);
            return doc.RootElement.TryGetProperty("result", out var r) && r.TryGetProperty("downloadUrl", out var u)
                && u.GetString() is { Length: > 0 } url ? url : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// Ответ lrclib: /api/get отдаёт объект, /api/search — массив. Берём syncedLyrics первого совпавшего
    /// трека; инструментал или трек без синхронного текста — null.
    /// </summary>
    public static string? PickLrclibSynced(string json, string artist, string title, long? durMs = null)
    {
        var found = new List<(string lrc, long? ms)>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var items = doc.RootElement.ValueKind switch
            {
                JsonValueKind.Array => doc.RootElement.EnumerateArray().ToList(),
                JsonValueKind.Object => new List<JsonElement> { doc.RootElement },
                _ => new List<JsonElement>(),
            };
            foreach (var t in items)
            {
                var ga = t.TryGetProperty("artistName", out var a) ? a.GetString() ?? "" : "";
                var gt = t.TryGetProperty("trackName", out var n) ? n.GetString() ?? "" : "";
                if (!CoverFinder.Matches(artist, title, ga, gt)) continue;
                if (t.TryGetProperty("instrumental", out var ins) && ins.ValueKind == JsonValueKind.True) continue;
                if (t.TryGetProperty("syncedLyrics", out var s) && s.ValueKind == JsonValueKind.String
                    && s.GetString() is { Length: > 0 } synced)
                {
                    // У lrclib длительность — в секундах (дробное число).
                    long? ms = t.TryGetProperty("duration", out var d) && d.TryGetDouble(out var sec) ? (long)(sec * 1000) : null;
                    found.Add((synced, ms));
                }
            }
            return BestByDuration(found, durMs);
        }
        catch (JsonException) { }
        return null;
    }
}
