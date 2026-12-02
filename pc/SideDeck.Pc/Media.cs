using Windows.Media.Control;
using Windows.Storage.Streams;

namespace SideDeck.Pc;

/// <summary>Позиция трека на момент AtUnixMs (по часам ПК). Rate = 0 на паузе, иначе скорость воспроизведения.</summary>
public sealed record MediaTimeline(long PosMs, long DurMs, long AtUnixMs, double Rate);

/// <param name="PosMs">Позиция, мс (null — приложение не даёт длительность).</param>
/// <param name="DurMs">Длительность, мс.</param>
/// <param name="AtUnixMs">Момент, к которому относится позиция (Unix-мс ПК).</param>
/// <param name="Rate">Скорость хода позиции: 1.0 обычно, 0 на паузе.</param>
public sealed record MediaState(bool Has, string Title, string Artist, string App, bool Playing, string? ArtBase64, string? ArtKey,
    long? PosMs = null, long? DurMs = null, long? AtUnixMs = null, double Rate = 1.0, bool CanSeek = false,
    string Album = "");

/// <summary>Новый трек: ключ, по которому телефон отличает треки, и всё, что нужно для поиска текста.</summary>
public sealed record TrackKey(string ArtKey, string Artist, string Title, string Album, long? DurMs, string App);

/// <summary>
/// Что сейчас играет на ПК — через системные медиа-элементы Windows
/// (то же, что показывает всплывашка громкости): Spotify, браузер, Яндекс Музыка и т. д.
/// </summary>
public sealed class Media
{
    GlobalSystemMediaTransportControlsSessionManager? _mgr;
    string? _lastArtKey;
    string? _lastArt;
    DateTime _trackChangedAt = DateTime.UtcNow; // когда сменился трек — от этого считаем окно перечитывания обложки
    string? _hqSentKey;                         // ключ трека, для которого уже ушла обложка из сети (hq): картинкой Windows её не затираем
    CancellationTokenSource? _coverCts;         // текущий поиск обложки; новый трек его отменяет
    readonly CoverFinder _covers = new();
    readonly object _artLock = new(); // _lastArtKey/_lastArt/_hqSentKey трогают и опрос, и фоновый поиск обложки

    /// <summary>Разрешён ли поиск обложек в интернете (настройка coverLookup). Server подставляет чтение из конфига.</summary>
    public Func<bool> CoverLookupEnabled { get; set; } = () => true;

    /// <summary>
    /// Обложка изменилась (Windows дочитал картинку позже, hq=false; или найдена в сети, hq=true).
    /// Аргументы: ключ трека, JPEG/PNG в base64, «хорошего качества» ли.
    /// </summary>
    public event Action<string, string, bool>? ArtUpdated;

    /// <summary>
    /// Сменилась программа текущего медиа-сеанса (AUMID; "" — сеанса нет). Поднимается из ReadAsync (опрос раз в секунду),
    /// первый раз — при первом чтении. Server по нему ищет процесс плеера для эквалайзера.
    /// </summary>
    public event Action<string>? AppChanged;
    string? _lastApp;

    /// <summary>Сменился трек (новый artKey). Server по нему ищет текст песни и сведения о треке.</summary>
    public event Action<TrackKey>? TrackChanged;

    void NoteApp(string app)
    {
        if (app == _lastApp) return;
        _lastApp = app;
        try { AppChanged?.Invoke(app); }
        catch (Exception e) { Log.Write("Медиа: смена программы: " + e.Message); }
    }

    /// <summary>Поднять событие обложки снаружи (поиск в сети — Task 5).</summary>
    public void RaiseArtUpdated(string artKey, string base64, bool hq) => ArtUpdated?.Invoke(artKey, base64, hq);

    /// <summary>
    /// Слать ли обновлённую картинку Windows (hq=false)? Нет, если для этого трека уже отправлена
    /// обложка из сети — иначе плохая картинка «перебила» бы хорошую.
    /// </summary>
    public static bool ShouldRaiseThumb(string artKey, string? hqSentKey) => artKey != hqSentKey;

    /// <summary>
    /// Фоновый поиск обложки в интернете для нового трека. Не ждём его: media уже ушло с картинкой Windows,
    /// найденная придёт отдельным сообщением art. Новый трек отменяет предыдущий поиск.
    /// </summary>
    void StartCoverSearch(string artKey, string artist, string title, string app)
    {
        _coverCts?.Cancel();
        _coverCts = null;
        if (!CoverLookupEnabled() || string.IsNullOrWhiteSpace(title) || !CoverFinder.IsLookupAllowedApp(app)) return;
        var cts = _coverCts = new CancellationTokenSource();
        var fromBrowser = CoverFinder.IsBrowserApp(app);
        _ = Task.Run(async () =>
        {
            try
            {
                var b64 = await _covers.FindAsync(artist, title, fromBrowser, cts.Token);
                if (cts.IsCancellationRequested) return;
                if (b64 is null) { Log.Write($"Обложка: windows для {artist} — {title}"); return; }
                lock (_artLock)
                {
                    if (_lastArtKey != artKey) return; // трек уже сменился
                    _hqSentKey = artKey;
                    _lastArt = b64; // новому телефону media тоже отдаст хорошую обложку
                }
                RaiseArtUpdated(artKey, b64, true);
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { Log.Write("Обложка: " + e.Message); }
        });
    }

    /// <summary>
    /// Таймлайн для телефона. null, если длительности нет (end − start ≤ 0) — тогда ползунок не рисуем.
    /// Позиция считается от начала шкалы (start), у большинства приложений он 0.
    /// </summary>
    public static MediaTimeline? Timeline(TimeSpan pos, TimeSpan start, TimeSpan end, DateTimeOffset updated, double rate)
    {
        var dur = end - start;
        if (dur <= TimeSpan.Zero) return null;
        var p = Math.Clamp((long)(pos - start).TotalMilliseconds, 0, (long)dur.TotalMilliseconds);
        return new MediaTimeline(p, (long)dur.TotalMilliseconds, updated.ToUnixTimeMilliseconds(), rate);
    }

    /// <summary>
    /// Отметка времени от приложения бывает мусорной: MinValue/нулевая или из будущего.
    /// Тогда телефон «улетел» бы в бессмысленную позицию — подставляем текущее время ПК.
    /// now передаём снаружи, чтобы тест был детерминированным.
    /// </summary>
    public static DateTimeOffset SafeUpdated(DateTimeOffset updated, DateTimeOffset now) =>
        updated.Year < 2000 || updated > now + TimeSpan.FromSeconds(5) ? now : updated;

    /// <summary>Скорость хода позиции: на паузе 0; на ходу — из Windows, а null/≤0 считаем нормальной (1.0).</summary>
    public static double EffectiveRate(bool playing, double? playbackRate) =>
        !playing ? 0.0 : playbackRate is > 0 ? playbackRate.Value : 1.0;

    /// <summary>Где должна быть позиция в момент nowUnixMs, если идёт «как по часам».</summary>
    static double Extrapolate(MediaTimeline t, long nowUnixMs) => t.PosMs + (nowUnixMs - t.AtUnixMs) * t.Rate;

    /// <summary>
    /// Скачок позиции (перемотка, смена длительности/скорости, появление/пропажа шкалы) — тогда медиа шлём сразу.
    /// Обычное воспроизведение даёт расхождение ≈ 0, и хватает 5-секундного повтора.
    /// Обе позиции приводим к «сейчас», поэтому приложение, которое не обновляет отметку, скачком не считается.
    /// </summary>
    public static bool IsTimelineJump(MediaTimeline? prev, MediaTimeline? cur, long nowUnixMs)
    {
        if (prev is null && cur is null) return false;
        if (prev is null || cur is null) return true;
        if (prev.DurMs != cur.DurMs || prev.Rate != cur.Rate) return true;
        return Math.Abs(Extrapolate(cur, nowUnixMs) - Extrapolate(prev, nowUnixMs)) > 1500;
    }

    /// <summary>
    /// Windows часто отдаёт обложку не сразу после смены трека, а через 1–3 с.
    /// Поэтому первые 5 с раз в секунду перечитываем картинку.
    /// </summary>
    public static bool ShouldRecheckThumb(TimeSpan sinceTrackChange) =>
        sinceTrackChange >= TimeSpan.FromSeconds(1) && sinceTrackChange <= TimeSpan.FromSeconds(5);

    public async Task<bool> SeekAsync(string? track, long posMs)
    {
        var session = _mgr?.GetCurrentSession();
        if (session is null || !session.GetPlaybackInfo().Controls.IsPlaybackPositionEnabled) return false;
        var props = await session.TryGetMediaPropertiesAsync();
        if (track != $"{session.SourceAppUserModelId}|{props.Title}|{props.Artist}") return false;
        var t = session.GetTimelineProperties();
        if (t.EndTime <= t.StartTime) return false;
        var relative = Math.Clamp(posMs, 0L, (long)(t.EndTime - t.StartTime).TotalMilliseconds);
        var absolute = t.StartTime + TimeSpan.FromMilliseconds(relative);
        if (t.MaxSeekTime > t.MinSeekTime)
            absolute = TimeSpan.FromTicks(Math.Clamp(absolute.Ticks, t.MinSeekTime.Ticks, t.MaxSeekTime.Ticks));
        return await session.TryChangePlaybackPositionAsync(absolute.Ticks);
    }

    public async Task<MediaState> ReadAsync()
    {
        try
        {
            _mgr ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            var s = _mgr.GetCurrentSession();
            if (s is null) { NoteApp(""); return new MediaState(false, "", "", "", false, null, null); }

            var props = await s.TryGetMediaPropertiesAsync();
            var info = s.GetPlaybackInfo();
            var playing = info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            var app = s.SourceAppUserModelId ?? "";
            NoteApp(app);

            var artKey = $"{app}|{props.Title}|{props.Artist}";
            bool newTrack = artKey != _lastArtKey;
            if (newTrack)
            {
                // Смена трека: читаем обложку и запускаем отсчёт окна перечитывания.
                lock (_artLock)
                {
                    _lastArtKey = artKey;
                    _trackChangedAt = DateTime.UtcNow;
                    _lastArt = null;
                    _hqSentKey = null;
                }
                var thumb = props.Thumbnail is null ? null : await ReadThumb(props.Thumbnail);
                lock (_artLock)
                {
                    // Пока читали картинку, поиск мог уже принести обложку из сети — её не затираем.
                    if (_lastArtKey == artKey && _hqSentKey != artKey) _lastArt = thumb;
                }
                StartCoverSearch(artKey, props.Artist ?? "", props.Title ?? "", app);
            }
            else if (props.Thumbnail is not null && ShouldRecheckThumb(DateTime.UtcNow - _trackChangedAt))
            {
                // Тот же трек: проверяем, не подставил ли Windows картинку позже. Изменились байты — шлём отдельным сообщением.
                // Своя защита: сбой чтения картинки не должен гасить всю медиа-панель (Has=false) до 5 раз за трек.
                try
                {
                    var fresh = await ReadThumb(props.Thumbnail);
                    bool raise = false;
                    lock (_artLock)
                    {
                        if (fresh is not null && fresh != _lastArt && _lastArtKey == artKey && ShouldRaiseThumb(artKey, _hqSentKey))
                        {
                            _lastArt = fresh;
                            raise = true;
                        }
                    }
                    if (raise) ArtUpdated?.Invoke(artKey, fresh!, false);
                }
                catch (Exception e) { Log.Write("Медиа: перечитывание обложки: " + e.Message); }
            }

            MediaTimeline? tl = null;
            try
            {
                var t = s.GetTimelineProperties();
                // На паузе позиция стоит (rate 0); на ходу — скорость из Windows (обычно 1).
                tl = Timeline(t.Position, t.StartTime, t.EndTime,
                    SafeUpdated(t.LastUpdatedTime, DateTimeOffset.UtcNow), EffectiveRate(playing, info.PlaybackRate));
            }
            catch (Exception e) { Log.Write("Медиа: таймлайн: " + e.Message); }

            // Новый трек — поиск текста и сведений (Server). Здесь, а не выше: длительность уже известна (нужна lrclib).
            if (newTrack)
                try { TrackChanged?.Invoke(new TrackKey(artKey, props.Artist ?? "", props.Title ?? "", props.AlbumTitle ?? "", tl?.DurMs, app)); }
                catch (Exception e) { Log.Write("Медиа: смена трека: " + e.Message); }

            string? artNow;
            lock (_artLock) artNow = _lastArt;
            return new MediaState(true, props.Title ?? "", props.Artist ?? "", app, playing, artNow, artKey,
                tl?.PosMs, tl?.DurMs, tl?.AtUnixMs, tl?.Rate ?? 1.0, tl is not null && info.Controls.IsPlaybackPositionEnabled,
                props.AlbumTitle ?? "");
        }
        catch (Exception e)
        {
            Log.Write("Медиа: " + e.Message);
            return new MediaState(false, "", "", "", false, null, null);
        }
    }

    static async Task<string?> ReadThumb(IRandomAccessStreamReference r)
    {
        using var stream = await r.OpenReadAsync();
        if (stream.Size is 0 or > 1_500_000) return null; // огромные обложки не шлём
        var buf = new byte[stream.Size];
        using var reader = new DataReader(stream);
        await reader.LoadAsync((uint)stream.Size);
        reader.ReadBytes(buf);
        return Convert.ToBase64String(buf);
    }
}
