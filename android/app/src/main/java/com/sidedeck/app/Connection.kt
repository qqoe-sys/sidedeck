package com.sidedeck.app

import android.content.Context
import android.os.Build
import android.os.SystemClock
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import okhttp3.*
import org.json.JSONArray
import org.json.JSONObject
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.util.concurrent.TimeUnit

// ---------- Данные, которые приходят с ПК ----------

/**
 * Кнопка. icon — ключ действия (act_…) или эмодзи; image — иконка программы из Windows (PNG base64),
 * её делает ПК, телефон только показывает и обратно не отправляет.
 */
data class Tile(
    val id: String, val title: String, val icon: String,
    val color: String, val type: String, val value: String,
    val image: String? = null,
) {
    fun toJson() = JSONObject().put("id", id).put("title", title).put("icon", icon)
        .put("color", color).put("type", type).put("value", value)

    companion object {
        fun from(o: JSONObject) = Tile(
            o.optString("id"), o.optString("title"), o.optString("icon"),
            o.optString("color", "#3B82F6"), o.optString("type", "app"), o.optString("value"),
            if (o.isNull("image")) null else o.optString("image").ifEmpty { null },
        )
    }
}

/** Программа Windows для выбора на телефоне. */
data class PcApp(val id: String, val name: String, val icon: String?)

/** Игровые показатели с ПК (из MSI Afterburner или RivaTuner) + история времени кадра для графика. */
data class GameInfo(
    val source: String = "none", val game: String? = null,
    val fps: Float? = null, val low1: Float? = null, val low01: Float? = null, val frameTime: Float? = null,
    val cpuTemp: Float? = null, val cpuLoad: Float? = null, val gpuTemp: Float? = null, val gpuLoad: Float? = null,
    val gpuClock: Float? = null, val gpuPower: Float? = null, val vramUsed: Float? = null, val ramUsed: Float? = null,
    val p1: Float? = null, val p01: Float? = null, // FPS на границе худшего 1% / 0,1% кадров (P99 / P99.9), null — неизвестно
)

/**
 * Кольцо времени кадра для графика: 300 точек = 5 с по 60 точек в секунду (1 точка = 1/60 с, худший кадр, мс).
 * Лежит отдельно от GameInfo, чтобы состояние экрана не пересоздавалось 20 раз в секунду.
 * Пишет поток сети, читает поток интерфейса — поэтому методы под замком (он почти бесплатный без спора).
 */
class FrameRing(val capacity: Int = 300) {
    private val buf = FloatArray(capacity)
    private var head = 0 // индекс самой старой точки
    var count = 0
        private set
    /** Время (System.nanoTime) последней пачки — по нему график плавно сдвигается между пачками. */
    @Volatile var lastPushNanos = 0L
        private set

    /** Добавить любое число точек; если их больше ёмкости — остаются самые новые. */
    @Synchronized fun push(v: FloatArray) {
        val from = maxOf(0, v.size - capacity)
        for (i in from until v.size) {
            if (count < capacity) { buf[(head + count) % capacity] = v[i]; count++ }
            else { buf[head] = v[i]; head = (head + 1) % capacity } // кольцо полно: затираем самую старую
        }
        lastPushNanos = System.nanoTime()
    }

    /** Точка по номеру: 0 — самая старая. */
    @Synchronized fun get(i: Int): Float = buf[(head + i) % capacity]

    @Synchronized fun clear() { head = 0; count = 0 }
}

data class Sensors(
    val cpuName: String? = null, val cpuTemp: Float? = null, val cpuLoad: Float? = null,
    val cpuClock: Float? = null, val cpuPower: Float? = null,
    val gpuName: String? = null, val gpuTemp: Float? = null, val gpuHotspot: Float? = null,
    val gpuLoad: Float? = null, val gpuClock: Float? = null, val gpuPower: Float? = null,
    val vramUsed: Float? = null, val vramTotal: Float? = null,
    val ramUsed: Float? = null, val ramTotal: Float? = null,
    val vramTemp: Float? = null, val ramTemp: Float? = null,
) {
    companion object {
        private fun JSONObject.f(k: String): Float? = if (isNull(k) || !has(k)) null else optDouble(k).toFloat()
        private fun JSONObject.s(k: String): String? = if (isNull(k) || !has(k)) null else optString(k)
        fun from(o: JSONObject) = Sensors(
            o.s("cpuName"), o.f("cpuTemp"), o.f("cpuLoad"), o.f("cpuClock"), o.f("cpuPower"),
            o.s("gpuName"), o.f("gpuTemp"), o.f("gpuHotspot"), o.f("gpuLoad"), o.f("gpuClock"), o.f("gpuPower"),
            o.f("vramUsed"), o.f("vramTotal"), o.f("ramUsed"), o.f("ramTotal"),
            o.f("vramTemp"), o.f("ramTemp"),
        )
    }
}

data class MediaInfo(
    val has: Boolean = false, val title: String = "", val artist: String = "",
    val playing: Boolean = false, val art: ByteArray? = null,
    val volume: Float? = null, val muted: Boolean = false, // громкость Windows 0..1
    // Таймлайн: posMs на момент atMs (Unix-время ПК, мс); durMs null — таймлайна нет, полоску прячем.
    val posMs: Long? = null, val durMs: Long? = null, val atMs: Long? = null,
    val rate: Double = 1.0,          // скорость воспроизведения; 0 — пауза
    val artHq: Boolean = false,      // обложка из интернета (true) или картинка Windows
    // Ключ трека, к которому относится обложка: новый ключ — новый трек (большая анимация),
    // тот же ключ — та же песня, только картинка получше (просто перекрёстное затухание).
    val artKey: String = "",
    val canSeek: Boolean = false,
    val album: String = "",          // название альбома; пусто — ПК не прислал
)

enum class LinkState { Searching, Connecting, NeedCode, Connected }

/** Язык интерфейса из настроек; не выбран — русский для телефонов на русском (и соседних языках), иначе английский. */
fun savedUiLanguage(prefs: android.content.SharedPreferences): String =
    prefs.getString("ui.language", null) ?: defaultUiLanguage(java.util.Locale.getDefault().language)

fun defaultUiLanguage(systemLanguage: String): String =
    if (systemLanguage in setOf("ru", "be", "uk", "kk")) "ru" else "en"

data class UiState(
    val link: LinkState = LinkState.Searching,
    val via: String = "",            // "USB" или IP по Wi-Fi
    val pcName: String = "",
    val tiles: List<Tile> = emptyList(),
    val sensors: Sensors = Sensors(),
    /** Нагрузка GPU за последние GPU_TREND_SIZE секунд — мини-график на плитке «Датчики» главного экрана. */
    val gpuTrend: List<Float?> = emptyList(),
    val media: MediaInfo = MediaInfo(),
    val error: String? = null,
    /** Код ошибки от ПК (bad_code, locked) — текст по нему берётся на языке телефона. */
    val errorCode: String? = null,
    val apps: List<PcApp>? = null, // null — ещё не загружены
    val game: GameInfo = GameInfo(),
    val wallpaper: ByteArray? = null, // текущие обои рабочего стола ПК (JPEG)
    val coverLookup: Boolean? = null, // «искать обложки в интернете» на ПК; null — ПК не сообщил (старая версия)
    val autoOpen: Boolean? = null,    // «открывать SideDeck на телефоне при запуске на ПК»; null — ПК не сообщил
    val lyrics: Lyrics? = null,       // текст песни от ПК (для какого трека — в lyrics.artKey)
    val trackInfo: TrackInfo? = null, // сведения о треке для кнопки (i)
    val lyricsLookup: Boolean? = null, // «текст песен и сведения о треке» на ПК; null — ПК старый
    val analyzer: Boolean? = null,     // умеет ли ПК слать данные анализатора (welcome.analyzer); null — ПК старый
    val yandex: Boolean? = null,       // подключён ли на ПК аккаунт Яндекс Музыки (для честной подписи в настройках)
)

/**
 * Связь с ПК. Бесконечный цикл: пробуем USB (127.0.0.1 — работает, когда ПК сделал adb reverse),
 * потом ищем ПК по Wi-Fi, потом последний известный адрес. Отвалилось — через 2 с заново.
 */
class Connection(private val ctx: Context, private val scope: CoroutineScope) {
    private val prefs = ctx.getSharedPreferences("sidedeck", Context.MODE_PRIVATE)
    private val _state = MutableStateFlow(UiState())
    val state: StateFlow<UiState> = _state.asStateFlow()

    private val http = OkHttpClient.Builder()
        .connectTimeout(2, TimeUnit.SECONDS)
        .pingInterval(5, TimeUnit.SECONDS)   // мёртвое соединение заметим за ~5 с
        .build()

    @Volatile private var ws: WebSocket? = null
    /** Адрес ПК текущего соединения (127.0.0.1 по USB) — к нему же идёт видео второго экрана. */
    @Volatile var currentHost: String? = null
        private set
    /** id токена, которым вошли в текущий ПК (ПК присылает его в welcome). */
    @Volatile private var currentTokenId: String? = null

    /**
     * Токены всех ПК, с которыми телефон спаривался (раньше был один, и второй ПК затирал первый).
     * Хранятся строкой JSON-массива; старый ключ "token" переносится сюда при первом чтении.
     */
    @Synchronized private fun tokens(): List<String> {
        val raw = prefs.getString("tokens", null)
        val list = if (raw == null) emptyList() else runCatching {
            val a = JSONArray(raw); (0 until a.length()).map { a.getString(it) }
        }.getOrDefault(emptyList())
        val legacy = prefs.getString("token", null)
        if (legacy != null && legacy !in list) {
            val merged = list + legacy
            prefs.edit().putString("tokens", JSONArray(merged).toString()).remove("token").apply()
            return merged
        }
        return list
    }

    @Synchronized private fun saveTokens(list: List<String>) {
        prefs.edit().putString("tokens", JSONArray(list.takeLast(MAX_TOKENS)).toString()).remove("token").apply()
    }

    /** Токен текущего ПК — им второй экран отвечает на вызов ПК. null — ещё не вошли. */
    fun token(): String? = currentTokenId?.let { id -> tokens().firstOrNull { DeviceAuth.tokenId(it) == id } }
    private val socketLock = Any()
    // Текущая обложка и «запасной слот»: art может прийти раньше media с тем же ключом (держим только последнюю).
    private var artCache = ArtEntry(null, null, false)
    private var pendingArt: ArtEntry? = null

    /** Спектр для эквалайзера (40 полос 0..255), ~30 раз/с. Отдельно от state, чтобы не перерисовывать весь экран. */
    private val _spectrum = MutableStateFlow<ByteArray?>(null)
    val spectrum: StateFlow<ByteArray?> = _spectrum.asStateFlow()

    /** Стерео-анализатор (полосы L/R, пики, перегруз), ~30 раз/с — только пока ПК шлёт его. */
    private val _analyzer = MutableStateFlow<StereoFrame?>(null)
    val analyzer: StateFlow<StereoFrame?> = _analyzer.asStateFlow()

    /** Громкость в LUFS, раз в 250 мс. */
    private val _loud = MutableStateFlow<LoudSample?>(null)
    val loud: StateFlow<LoudSample?> = _loud.asStateFlow()

    /** Темп трека, раз в 1 с. */
    private val _tempo = MutableStateFlow<TempoMsg?>(null)
    val tempo: StateFlow<TempoMsg?> = _tempo.asStateFlow()

    /** Разница часов: время ПК минус время телефона (мс), из welcome.now. Нужна для бегущей позиции трека. */
    @Volatile var pcClockOffsetMs = 0L
        private set

    /** Точки графика времени кадра и счётчик «пришла новая пачка» (растёт на каждую пачку). */
    val frames = FrameRing()
    private val _frameTick = MutableStateFlow(0L)
    val frameTick: StateFlow<Long> = _frameTick.asStateFlow()

    fun start() = scope.launch(Dispatchers.IO) {
        while (isActive) {
            _state.update { it.copy(link = LinkState.Searching) }
            val hosts = buildList {
                add("127.0.0.1" to "USB")
                discover()?.let { add(it to it) }
                normalizedHost(prefs.getString("manualHost", null))?.let { add(it to it) }
                normalizedHost(prefs.getString("lastHost", null))?.let { add(it to it) }
            }.distinctBy { it.first }

            for ((host, label) in hosts) {
                ensureActive()
                if (connect(host, label)) break
            }
            delay(2000)
        }
    }

    /** Одна попытка владеет сокетом до закрытия, включая ожидание рукопожатия. */
    private suspend fun connect(host: String, label: String): Boolean = coroutineScope {
        val opened = CompletableDeferred<Boolean>()
        val closed = CompletableDeferred<Unit>()
        val url = HttpUrl.Builder().scheme("http").host(host).port(PORT).addPathSegment("ws").build()
        val listener = object : WebSocketListener() {
            override fun onOpen(webSocket: WebSocket, response: Response) {
                synchronized(socketLock) {
                    if (ws !== webSocket) return
                    currentHost = host
                    // Токен сам по сети не шлём: ждём вызов ПК ("challenge") и отвечаем HMAC (см. handle).
                    // ПК старой версии вызова не пришлёт — через 2 с здороваемся без токена (по USB он пустит сам).
                    scope.launch {
                        delay(2000)
                        synchronized(socketLock) {
                            if (ws === webSocket && !helloSent) {
                                helloSent = true
                                webSocket.send(JSONObject().put("t", "hello").put("device", deviceName()).toString())
                            }
                        }
                    }
                    _state.update { it.copy(via = label) }
                    if (label != "USB") prefs.edit().putString("lastHost", host).apply()
                    opened.complete(true)
                }
            }

            override fun onMessage(webSocket: WebSocket, text: String) {
                synchronized(socketLock) { if (ws === webSocket) handle(text) }
            }

            override fun onClosing(webSocket: WebSocket, code: Int, reason: String) {
                webSocket.close(1000, null)
                done(webSocket)
            }
            override fun onClosed(webSocket: WebSocket, code: Int, reason: String) = done(webSocket)
            override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) = done(webSocket)

            private fun done(socket: WebSocket) {
                synchronized(socketLock) { if (ws === socket) resetSession() }
                opened.complete(false)
                closed.complete(Unit)
            }
        }

        val socket = synchronized(socketLock) {
            _state.update { it.copy(link = LinkState.Connecting) }
            http.newWebSocket(Request.Builder().url(url).build(), listener).also { ws = it }
        }
        try {
            if (!opened.await()) return@coroutineScope false
            val usbWatch = if (label == "USB") null else launch {
                while (isActive) {
                    delay(5000)
                    if (usbAvailable()) { socket.close(1000, "switch to usb"); break }
                }
            }
            try { closed.await() } finally { usbWatch?.cancel() }
            true
        } finally {
            synchronized(socketLock) { if (ws === socket) resetSession() }
            socket.cancel()
        }
    }

    // Вызывается под socketLock: запоздавший ответ прошлого ПК больше не попадёт в UI.
    /** Приветствие в этом соединении уже ушло (ответ на вызов или запасное без токена). Под socketLock. */
    private var helloSent = false

    private fun resetSession() {
        ws = null
        currentHost = null
        currentTokenId = null
        helloSent = false
        artCache = ArtEntry(null, null, false)
        pendingArt = null
        pcClockOffsetMs = 0L
        frames.clear()
        _frameTick.update { it + 1 }
        _spectrum.value = null
        clearAnalyzer()
        _state.value = UiState()
    }

    private fun handle(text: String) {
        val m = runCatching { JSONObject(text) }.getOrNull() ?: return
        when (m.optString("t")) {
            "challenge" -> {
                // Вызов ПК: на каждый свой токен — id и HMAC от nonce. Чужой «ПК» получит только эти ответы,
                // а с ними к настоящему ПК не войти (у того другой nonce).
                val nonce = m.optString("n")
                if (nonce.isEmpty() || helloSent) return
                helloSent = true
                val proofs = JSONArray()
                for (t in tokens()) proofs.put(JSONObject().put("id", DeviceAuth.tokenId(t)).put("p", DeviceAuth.proof(t, nonce)))
                send(JSONObject().put("t", "hello").put("device", deviceName()).put("proofs", proofs))
            }
            "need_pair" -> _state.update { it.copy(link = LinkState.NeedCode) }
            "paired" -> {
                val t = m.optString("token")
                if (t.isNotEmpty()) saveTokens(tokens().filter { it != t } + t)
            }
            "welcome" -> {
                currentTokenId = if (m.isNull("tid")) null else m.optString("tid").ifEmpty { null }
                if (m.has("now") && !m.isNull("now")) pcClockOffsetMs = m.optLong("now") - System.currentTimeMillis()
                val cover = if (m.has("coverLookup") && !m.isNull("coverLookup")) m.optBoolean("coverLookup") else null
                val auto = if (m.has("autoOpen") && !m.isNull("autoOpen")) m.optBoolean("autoOpen") else null
                _state.update {
                    it.copy(link = LinkState.Connected, pcName = m.optString("name"), error = null, coverLookup = cover, autoOpen = auto,
                        lyricsLookup = optBool(m, "lyricsLookup"), yandex = optBool(m, "yandex"),
                        analyzer = optBool(m, "analyzer"), errorCode = null)
                }
                sendLanguage() // ПК показывает трей и сообщения на том же языке, что и телефон
            }
            // ПК поменял переключатели сам (подключили/отключили Яндекс в трее).
            "settings_state" -> _state.update {
                it.copy(coverLookup = optBool(m, "coverLookup") ?: it.coverLookup, autoOpen = optBool(m, "autoOpen") ?: it.autoOpen,
                    lyricsLookup = optBool(m, "lyricsLookup") ?: it.lyricsLookup, yandex = optBool(m, "yandex") ?: it.yandex)
            }
            "lyrics" -> parseLyrics(m)?.let { ly -> _state.update { it.copy(lyrics = ly) } }
            "trackinfo" -> {
                fun s(k: String) = if (!m.has(k) || m.isNull(k)) null else m.optString(k).ifBlank { null }
                fun i(k: String) = if (!m.has(k) || m.isNull(k)) null else m.optInt(k).takeIf { it > 0 }
                val info = TrackInfo(m.optString("artKey"), s("album"), s("date"), s("genre"), i("track"), i("tracks"),
                    s("kind"), s("label"), s("isrc"), i("bpm"), optBool(m, "explicit"))
                _state.update { it.copy(trackInfo = info) }
            }
            "spec" -> {
                // Каждый кадр — новый массив: StateFlow сравнивает массивы по ссылке, тот же объект не дал бы обновления.
                val b = runCatching { android.util.Base64.decode(m.optString("b"), 0) }.getOrNull()
                if (b != null && b.isNotEmpty()) _spectrum.value = b
                // Поля анализатора есть только у нового ПК и только когда он включён; без l и r — как раньше.
                if (m.has("l") && m.has("r")) parseStereo(m)?.let { _analyzer.value = it }
            }
            "loud" -> _loud.value = LoudSample(if (m.isNull("v")) null else m.optDouble("v").toFloat())
            "tempo" -> _tempo.value = TempoMsg(
                if (!m.has("bpm") || m.isNull("bpm")) null else m.optDouble("bpm").toFloat(),
                m.optDouble("conf").toFloat(), m.optDouble("phase").toFloat(), m.optInt("beat"), SystemClock.elapsedRealtime())
            "art" -> {
                val key = m.optString("artKey")
                val hq = m.optBoolean("hq")
                val bytes = runCatching { android.util.Base64.decode(m.optString("art"), 0) }.getOrNull() ?: return
                if (key == artCache.key) {
                    // Обложка текущего трека — применяем сразу (если не хуже уже имеющейся).
                    if (shouldReplaceArt(artCache.hq, hq)) {
                        artCache = ArtEntry(key, bytes, hq)
                        _state.update { it.copy(media = it.media.copy(art = bytes, artHq = hq)) }
                    }
                } else {
                    // Трек ещё не пришёл: кладём в запасной слот; hq не затираем обычной картинкой того же ключа.
                    val p = pendingArt
                    if (p == null || p.key != key || shouldReplaceArt(p.hq, hq)) pendingArt = ArtEntry(key, bytes, hq)
                }
            }
            "error" -> _state.update { it.copy(error = m.optString("msg"), errorCode = m.optString("code").ifEmpty { null }) }
            "tiles" -> {
                val arr = m.optJSONArray("tiles") ?: JSONArray()
                _state.update { it.copy(tiles = (0 until arr.length()).map { i -> Tile.from(arr.getJSONObject(i)) }) }
            }
            "sensors" -> m.optJSONObject("s")?.let { s ->
                _state.update {
                    val sensors = Sensors.from(s)
                    it.copy(sensors = sensors, gpuTrend = appendCapped(it.gpuTrend, sensors.gpuLoad, GPU_TREND_SIZE))
                }
            }
            "wallpaper" -> {
                val jpg = runCatching { android.util.Base64.decode(m.optString("jpg"), 0) }.getOrNull()
                if (jpg != null) _state.update { it.copy(wallpaper = jpg) }
            }
            "game" -> {
                // Точки графика приходят в каждом сообщении (может быть 0 или много после переподключения)
                val ft = m.optJSONArray("ft")
                if (ft != null && ft.length() > 0) {
                    frames.push(FloatArray(ft.length()) { ft.getDouble(it).toFloat() })
                    _frameTick.update { it + 1 }
                }
                // Сводка "g" — только в каждом 5-м сообщении; без неё GameInfo не трогаем
                val g = m.optJSONObject("g") ?: return
                fun f(k: String): Float? = if (g.isNull(k) || !g.has(k)) null else g.optDouble(k).toFloat()
                _state.update {
                    it.copy(game = GameInfo(
                        g.optString("source", "none"), if (g.isNull("game")) null else g.optString("game"),
                        f("fps"), f("low1"), f("low01"), f("frameTime"),
                        f("cpuTemp"), f("cpuLoad"), f("gpuTemp"), f("gpuLoad"), f("gpuClock"), f("gpuPower"),
                        f("vramUsed"), f("ramUsed"), f("p1"), f("p01"),
                    ))
                }
            }
            "apps" -> {
                val arr = m.optJSONArray("apps") ?: JSONArray()
                val list = (0 until arr.length()).map { i ->
                    val o = arr.getJSONObject(i)
                    PcApp(o.optString("id"), o.optString("name"), if (o.isNull("icon")) null else o.optString("icon"))
                }
                _state.update { it.copy(apps = list) }
            }
            "media" -> {
                val key = m.optString("artKey")
                val artB64 = if (m.isNull("art")) null else m.optString("art")
                val inline = artB64?.let { runCatching { android.util.Base64.decode(it, 0) }.getOrNull() }
                // Обложка приходит при смене трека (в media или отдельным art) — выбор по правилам из MediaLogic.kt.
                artCache = pickArtForMedia(artCache, pendingArt, key, inline)
                if (pendingArt?.key == key) pendingArt = null
                fun l(k: String): Long? = if (!m.has(k) || m.isNull(k)) null else m.optLong(k)
                _state.update {
                    it.copy(media = MediaInfo(m.optBoolean("has"), m.optString("title"), m.optString("artist"),
                        m.optBoolean("playing"), artCache.bytes,
                        if (m.isNull("volume") || !m.has("volume")) null else m.optDouble("volume").toFloat(),
                        m.optBoolean("muted"),
                        l("pos"), l("dur"), l("at"),
                        if (m.has("rate") && !m.isNull("rate")) m.optDouble("rate") else 1.0,
                        artCache.hq, key, m.optBoolean("canSeek"),
                        parseAlbum(if (m.has("album")) m.opt("album") else null)))
                }
            }
        }
    }

    // ---------- Команды на ПК ----------

    private fun send(o: JSONObject) { ws?.send(o.toString()) }

    /** Сообщить ПК язык интерфейса (выбранный на телефоне). Старый ПК незнакомое поле lang просто пропускает. */
    fun sendLanguage() {
        send(JSONObject().put("t", "settings").put("lang", savedUiLanguage(prefs)))
    }
    fun sendCode(code: String) {
        synchronized(socketLock) {
            if (_state.value.link != LinkState.NeedCode) return
            _state.update { it.copy(error = null) }
            send(JSONObject().put("t", "pair").put("code", code).put("device", deviceName()))
        }
    }
    fun press(id: String) = send(JSONObject().put("t", "press").put("id", id))
    fun seek(track: String, positionMs: Long) =
        send(JSONObject().put("t", "seek").put("track", track).put("pos", positionMs))

    fun media(cmd: String) = send(JSONObject().put("t", "media").put("cmd", cmd))
    fun mouse(dx: Float, dy: Float) = send(JSONObject().put("t", "mouse").put("dx", dx.toInt()).put("dy", dy.toInt()))
    fun click(btn: String) = send(JSONObject().put("t", "click").put("btn", btn))
    fun scroll(dy: Int) = send(JSONObject().put("t", "scroll").put("dy", dy))
    /** Касания второго экрана: id пальца, x/y в долях 0..1, state 0=down 1=move 2=up. */
    fun touch(points: List<IntArray>, xs: List<Float>, ys: List<Float>) {
        val arr = JSONArray()
        for (i in points.indices) arr.put(JSONArray().put(points[i][0]).put(xs[i].toDouble()).put(ys[i].toDouble()).put(points[i][1]))
        send(JSONObject().put("t", "touch").put("p", arr))
    }
    fun text(s: String) = send(JSONObject().put("t", "text").put("s", s))
    fun volume(v: Float) = send(JSONObject().put("t", "volume").put("v", v.toDouble()))
    /** Включить/выключить частые игровые данные (только пока открыт «Игровой монитор»). */
    fun gameOn(on: Boolean) {
        send(JSONObject().put("t", "game").put("on", on))
        if (!on) {
            frames.clear(); _frameTick.update { it + 1 }
            _state.update { it.copy(game = GameInfo()) }
        }
    }

    /** Включить/выключить спектр для эквалайзера (только пока открыт экран «Медиа»). */
    fun mediaOn(on: Boolean) {
        send(JSONObject().put("t", "mediaOn").put("on", on))
        if (!on) _spectrum.value = null
    }

    /** Включить/выключить анализатор на ПК (нужен, только пока открыта страница анализатора без текста песни). */
    fun analyzerOn(on: Boolean) {
        send(JSONObject().put("t", "analyzer").put("on", on))
        if (!on) clearAnalyzer()
    }

    private fun clearAnalyzer() {
        _analyzer.value = null
        _loud.value = null
        _tempo.value = null
    }

    /** Кадр анализатора из сообщения spec; null — если полосы не разобрались. pk/clip нет в сообщении — 0/false. */
    private fun parseStereo(m: JSONObject): StereoFrame? {
        val l = runCatching { android.util.Base64.decode(m.optString("l"), 0) }.getOrNull()
        val r = runCatching { android.util.Base64.decode(m.optString("r"), 0) }.getOrNull()
        if (l == null || r == null || l.isEmpty() || r.isEmpty()) return null
        val pk = m.optJSONArray("pk")
        val clip = m.optJSONArray("clip")
        return StereoFrame(l, r, pk?.optInt(0, 0) ?: 0, pk?.optInt(1, 0) ?: 0,
            (clip?.optInt(0, 0) ?: 0) != 0, (clip?.optInt(1, 0) ?: 0) != 0,
            m.optDouble("bal", 0.0).toFloat(), m.optDouble("wid", 0.0).toFloat())
    }

    /** Искать ли обложки в интернете (ПК запомнит); локально меняем сразу, не дожидаясь ответа. */
    fun setCoverLookup(on: Boolean) {
        send(JSONObject().put("t", "settings").put("coverLookup", on))
        _state.update { it.copy(coverLookup = on) }
    }

    /** «Текст песен и сведения о треке» — переключатель живёт на ПК (ищет ПК). */
    fun setLyricsLookup(on: Boolean) {
        send(JSONObject().put("t", "settings").put("lyricsLookup", on))
        _state.update { it.copy(lyricsLookup = on) }
    }

    /** Булево поле сообщения или null, если его нет (старый ПК). */
    private fun optBool(m: JSONObject, k: String): Boolean? = if (m.has(k) && !m.isNull(k)) m.optBoolean(k) else null

    /**
     * {t:"lyrics", artKey, lines:[[ms,"текст"],…], source} → Lyrics. Битые строки пропускаем, ничего не роняем;
     * пустой или битый список — null (тогда на стр. 2 остаётся анализатор).
     */
    private fun parseLyrics(m: JSONObject): Lyrics? {
        val arr = m.optJSONArray("lines") ?: return null
        val lines = ArrayList<LyricLine>(arr.length())
        for (i in 0 until arr.length()) {
            val pair = arr.optJSONArray(i) ?: continue
            if (pair.length() < 2) continue
            val ms = pair.optLong(0, -1)
            if (ms < 0) continue
            lines += LyricLine(ms, pair.optString(1))
        }
        return if (lines.isEmpty()) null else Lyrics(m.optString("artKey"), lines, m.optString("source"))
    }

    /** Открывать ли SideDeck на телефоне, когда ПК его находит (ПК запомнит в AutoOpen); локально — сразу. */
    fun setAutoOpen(on: Boolean) {
        send(JSONObject().put("t", "settings").put("autoOpen", on))
        _state.update { it.copy(autoOpen = on) }
    }

    /** Попросить у ПК список программ (ответ — сообщение "apps"). */
    fun requestApps() = send(JSONObject().put("t", "apps"))
    fun key(k: String) = send(JSONObject().put("t", "key").put("k", k))

    fun saveTiles(tiles: List<Tile>) =
        send(JSONObject().put("t", "tiles_save").put("tiles", JSONArray(tiles.map { it.toJson() })))

    fun forgetPc() {
        synchronized(socketLock) {
            // Забываем только токен этого ПК: остальные ПК, с которыми спаривались, остаются.
            currentTokenId?.let { id -> saveTokens(tokens().filter { DeviceAuth.tokenId(it) != id }) }
            prefs.edit().remove("lastHost").apply()
            val old = ws
            resetSession()
            old?.cancel()
        }
    }

    fun setManualHost(input: String): Boolean {
        val host = if (input.isBlank()) "" else normalizedHost(input) ?: return false
        prefs.edit().putString("manualHost", host).apply()
        return true
    }
    fun manualHost(): String = normalizedHost(prefs.getString("manualHost", null)).orEmpty()

    private fun normalizedHost(raw: String?): String? {
        val value = raw?.trim()?.takeIf { it.isNotEmpty() } ?: return null
        return try {
            val host = HttpUrl.Builder().scheme("http").host(value).build().host
            if (':' !in host) java.net.IDN.toASCII(value, java.net.IDN.USE_STD3_ASCII_RULES)
            host
        } catch (_: IllegalArgumentException) { null }
    }

    /** Отвечает ли ПК по кабелю: порт 47800 на самом телефоне ведёт на ПК, только пока работает adb reverse. */
    private fun usbAvailable(): Boolean = runCatching {
        java.net.Socket().use { it.connect(java.net.InetSocketAddress("127.0.0.1", PORT), 700); true }
    }.getOrDefault(false)

    /** UDP-поиск ПК в локальной сети. null — никто не ответил за 1,2 с. */
    private fun discover(): String? = runCatching {
        DatagramSocket().use { sock ->
            sock.broadcast = true
            sock.soTimeout = 1200
            val q = "SIDEDECK?".toByteArray()
            sock.send(DatagramPacket(q, q.size, InetAddress.getByName("255.255.255.255"), DISCOVERY_PORT))
            val buf = ByteArray(256)
            val p = DatagramPacket(buf, buf.size)
            sock.receive(p)
            val parts = String(p.data, 0, p.length).split('|')
            if (parts.size == 3 && parts[0] == "SIDEDECK") p.address.hostAddress else null
        }
    }.getOrNull()

    private fun deviceName() = "${Build.MANUFACTURER} ${Build.MODEL}".take(40)

    companion object {
        const val PORT = 47800
        const val DISCOVERY_PORT = 47801
        const val MAX_TOKENS = 8
    }
}

/**
 * Вход без передачи токена (то же, что DeviceAuth в Pairing.cs на ПК):
 * id = первые 16 hex SHA-256(токена), proof = HMAC-SHA256(ключ — токен, данные — nonce ПК), всё строчными hex.
 */
object DeviceAuth {
    private fun hex(b: ByteArray) = b.joinToString("") { "%02x".format(it) }

    fun tokenId(token: String): String =
        hex(java.security.MessageDigest.getInstance("SHA-256").digest(token.toByteArray(Charsets.UTF_8))).take(16)

    fun proof(token: String, nonce: String): String {
        val mac = javax.crypto.Mac.getInstance("HmacSHA256")
        mac.init(javax.crypto.spec.SecretKeySpec(token.toByteArray(Charsets.UTF_8), "HmacSHA256"))
        return hex(mac.doFinal(nonce.toByteArray(Charsets.UTF_8)))
    }
}
