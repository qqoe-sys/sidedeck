using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace SideDeck.Pc;

/// <summary>Сведения о треке для панели (i) на телефоне. Любое поле может отсутствовать.</summary>
public sealed record TrackInfo(string? Album, string? Date, string? Genre, int? Track, int? Tracks, string? Kind,
    string? Label, string? Isrc, int? Bpm, bool? Explicit);

/// <summary>
/// Ищет сведения о треке: iTunes (альбом, дата, жанр, номер трека) + Deezer (лейбл, ISRC, темп).
/// Совпадение проверяется так же строго, как у обложек. Кэш — только в памяти (200 записей).
/// </summary>
public sealed class TrackInfoFinder(LookupFetch? fetch = null)
{
    readonly LookupFetch _fetch = fetch ?? LookupHttp.FetchAsync;
    readonly ConcurrentDictionary<string, TrackInfo?> _cache = new();

    public async Task<TrackInfo?> FindAsync(string artist, string title, bool fromBrowser, CancellationToken ct)
    {
        (artist, title) = CoverFinder.CleanQuery(artist, title, fromBrowser);
        var key = CoverFinder.Normalize(artist) + "|" + CoverFinder.Normalize(title);
        if (key.StartsWith('|') || key.EndsWith('|')) return null;
        if (_cache.TryGetValue(key, out var hit)) return hit;

        try
        {
            var it = await FromItunes(artist, title, ct);
            var dz = await FromDeezer(artist, title, ct);
            TrackInfo? info = it is null && dz is null ? null : new TrackInfo(
                it?.Album, it?.Date, it?.Genre, it?.Track, it?.Tracks, it?.Kind,
                dz?.Label, dz?.Isrc, dz?.Bpm, it?.Explicit ?? dz?.Explicit);
            if (_cache.Count > 200) _cache.Clear(); // простое ограничение памяти
            _cache[key] = info;
            return info;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) { Log.Write("Сведения о треке: " + e.Message); return null; }
    }

    async Task<string?> Json(string url, CancellationToken ct)
    {
        var (s, body) = await _fetch(url, null, ct);
        return s == 200 && body is not null ? Encoding.UTF8.GetString(body) : null;
    }

    static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;
    static int? Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && d > 0 ? (int)Math.Round(d) : null;

    /// <summary>iTunes: «Альбом - Single» → альбом «Альбом», тип Single (так iTunes помечает синглы и EP).</summary>
    async Task<TrackInfo?> FromItunes(string artist, string title, CancellationToken ct)
    {
        var json = await Json("https://itunes.apple.com/search?term=" + Uri.EscapeDataString(artist + " " + title) + "&entity=song&limit=5&country=ru", ct);
        if (json is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("results", out var arr) || arr.ValueKind != JsonValueKind.Array) return null;
            foreach (var t in arr.EnumerateArray())
            {
                if (!CoverFinder.Matches(artist, title, Str(t, "artistName") ?? "", Str(t, "trackName") ?? "")) continue;
                var album = Str(t, "collectionName");
                string? kind = null;
                foreach (var k in new[] { "Single", "EP" })
                    if (album is not null && album.EndsWith(" - " + k, StringComparison.Ordinal)) { kind = k; album = album[..^(k.Length + 3)]; }
                var date = Str(t, "releaseDate") is { Length: >= 10 } d ? d[..10] : null;
                bool? expl = Str(t, "trackExplicitness") switch { "explicit" => true, "notExplicit" or "cleaned" => false, _ => null };
                return new TrackInfo(album, date, Str(t, "primaryGenreName"), Int(t, "trackNumber"), Int(t, "trackCount"), kind, null, null, null, expl);
            }
        }
        catch (JsonException) { }
        return null;
    }

    /// <summary>Deezer: поиск → трек (ISRC, темп, «explicit») → альбом (лейбл).</summary>
    async Task<TrackInfo?> FromDeezer(string artist, string title, CancellationToken ct)
    {
        var json = await Json("https://api.deezer.com/search?q=" + Uri.EscapeDataString($"artist:\"{artist}\" track:\"{title}\""), ct);
        if (json is null) return null;
        long? trackId = null, albumId = null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("data", out var arr) && arr.ValueKind == JsonValueKind.Array)
                foreach (var t in arr.EnumerateArray())
                {
                    var ga = t.TryGetProperty("artist", out var a) ? Str(a, "name") ?? "" : "";
                    if (!CoverFinder.Matches(artist, title, ga, Str(t, "title") ?? "")) continue;
                    if (t.TryGetProperty("id", out var id) && id.TryGetInt64(out var tid)) trackId = tid;
                    if (t.TryGetProperty("album", out var al) && al.TryGetProperty("id", out var aid) && aid.TryGetInt64(out var a2)) albumId = a2;
                    break;
                }
        }
        catch (JsonException) { }
        if (trackId is null) return null;

        string? isrc = null; int? bpm = null; bool? expl = null; string? label = null;
        if (await Json("https://api.deezer.com/track/" + trackId.Value.ToString(CultureInfo.InvariantCulture), ct) is { } tj)
            try
            {
                using var doc = JsonDocument.Parse(tj);
                var r = doc.RootElement;
                isrc = Str(r, "isrc"); bpm = Int(r, "bpm");
                if (r.TryGetProperty("explicit_lyrics", out var e) && e.ValueKind is JsonValueKind.True or JsonValueKind.False) expl = e.GetBoolean();
            }
            catch (JsonException) { }
        if (albumId is not null && await Json("https://api.deezer.com/album/" + albumId.Value.ToString(CultureInfo.InvariantCulture), ct) is { } aj)
            try { using var doc = JsonDocument.Parse(aj); label = Str(doc.RootElement, "label"); }
            catch (JsonException) { }
        return new TrackInfo(null, null, null, null, null, null, label, isrc, bpm, expl);
    }
}
