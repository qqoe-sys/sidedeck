package com.sidedeck.app

import android.media.MediaCodec
import android.media.MediaFormat
import android.os.Build
import android.view.Surface
import org.json.JSONObject
import java.io.InputStream
import java.net.InetSocketAddress
import java.net.Socket

/**
 * Приём видео второго экрана: TCP → поток H.264 (Annex-B) → режем на NAL-блоки →
 * аппаратный декодер MediaCodec рисует прямо на Surface (без копий через память приложения).
 * Работает в своём потоке; close() из любого потока останавливает всё.
 */
class VideoClient(
    private val host: String,
    private val token: String,
    private val surface: Surface,
    /** "extend" — свой виртуальный монитор; "mirror" — копия основного монитора ПК. */
    private val mode: String,
    /** Настоящий размер экрана телефона в пикселях (горизонтально): ПК подгоняет под него картинку. */
    private val vw: Int,
    private val vh: Int,
    private val onSize: (Int, Int) -> Unit,
    private val onFirstFrame: () -> Unit = {},
    private val onError: (String) -> Unit,
    /** Поток закончился сам (ПК закрыл соединение), хотя экран ещё открыт — пора переподключиться. */
    private val onEnded: () -> Unit = {},
) {
    @Volatile private var running = true
    @Volatile private var socket: Socket? = null
    private var codec: MediaCodec? = null
    private var callbackThread: android.os.HandlerThread? = null
    /** Номера свободных входных буферов декодера — их присылает колбэк. */
    private val freeInputs = java.util.concurrent.LinkedBlockingQueue<Int>()

    fun start() = Thread({ runCatching { loop() }.onFailure { if (running) onError(it.message ?: it.toString()) }; cleanup() }, "video").start()

    fun close() { running = false; runCatching { socket?.close() } }

    private fun loop() {
        val s = Socket()
        socket = s
        if (!running) return
        s.tcpNoDelay = true
        s.receiveBufferSize = 1 shl 20
        s.connect(InetSocketAddress(host, Connection.PORT + 2), 3000)
        s.soTimeout = 12_000 // ждём заголовок; после него поток может простаивать на статичном экране
        val input = s.getInputStream()
        output = s.getOutputStream()
        // Сначала ПК присылает вызов {nonce}; отвечаем id токена и HMAC от nonce — сам токен по сети не идёт.
        val challenge = JSONObject(readLine(input) ?: error("ПК закрыл соединение"))
        val nonce = challenge.optString("nonce")
        if (nonce.isEmpty()) error("ПК старой версии — обновите SideDeck на компьютере")
        val hello = JSONObject().put("id", DeviceAuth.tokenId(token)).put("proof", DeviceAuth.proof(token, nonce))
            .put("mode", mode).put("vw", vw).put("vh", vh)
        output?.apply { write((hello.toString() + "\n").toByteArray()); flush() }

        val header = JSONObject(readLine(input) ?: error("ПК закрыл соединение"))
        if (!header.optBoolean("ok")) error(header.optString("msg", "ПК отказал"))
        val w = header.getInt("w"); val h = header.getInt("h")
        require(w > 0 && h > 0) { "Некорректный размер видеопотока" }
        s.soTimeout = 0
        onSize(w, h)

        val c = MediaCodec.createDecoderByType("video/avc")
        codec = c
        val fmt = MediaFormat.createVideoFormat("video/avc", w, h)
        // Проверено на Galaxy M21: на нагрузку эти флаги не влияют (65–71% ядра с ними и без), задержку снижают.
        if (Build.VERSION.SDK_INT >= 30) fmt.setInteger(MediaFormat.KEY_LOW_LATENCY, 1) // режим минимальной задержки
        // Буфер входа под самый крупный ключевой кадр: иначе у части декодеров он меньше IDR, и IDR отбрасывался бы.
        fmt.setInteger(MediaFormat.KEY_MAX_INPUT_SIZE, maxOf(w * h, 1 shl 20))
        fmt.setInteger(MediaFormat.KEY_PRIORITY, 0) // 0 = реальное время

        // Событийный режим: декодер САМ сообщает «есть свободный буфер» и «кадр готов».
        // Раньше мы опрашивали его по кругу — служебные потоки Android постоянно просыпались (~50% ядра).
        val cbThread = android.os.HandlerThread("video-cb").also { it.start() }
        callbackThread = cbThread
        val callbackHandler = android.os.Handler(cbThread.looper)
        var firstFrameQueued = false
        var firstFrameReported = false
        fun reportFirstFrame() {
            if (!running || firstFrameReported) return
            firstFrameReported = true
            runCatching { c.setOnFrameRenderedListener(null, null) }
            onFirstFrame()
        }
        c.setCallback(object : MediaCodec.Callback() {
            override fun onInputBufferAvailable(codec: MediaCodec, index: Int) { freeInputs.offer(index) }
            override fun onOutputBufferAvailable(codec: MediaCodec, index: Int, info: MediaCodec.BufferInfo) {
                val render = info.size > 0 && (info.flags and MediaCodec.BUFFER_FLAG_CODEC_CONFIG) == 0
                if (runCatching { codec.releaseOutputBuffer(index, true) }.isSuccess &&
                    render && !firstFrameQueued && !firstFrameReported
                ) {
                    firstFrameQueued = true
                    // Часть декодеров присылает уведомление о показе кадра с задержкой или пропускает его.
                    callbackHandler.postDelayed({ reportFirstFrame() }, 650)
                }
            }
            override fun onError(codec: MediaCodec, e: MediaCodec.CodecException) { if (running) onError("Декодер: ${e.diagnosticInfo}") ; close() }
            override fun onOutputFormatChanged(codec: MediaCodec, format: MediaFormat) {}
        }, callbackHandler)
        c.configure(fmt, surface, null, 0)
        c.setOnFrameRenderedListener({ _, _, _ -> reportFirstFrame() }, callbackHandler)
        c.start()

        val parser = NalParser { arr, off, len -> feed(c, arr, off, len) }
        val buf = ByteArray(256 * 1024)
        while (running) {
            val n = input.read(buf)
            if (n < 0) break
            parser.push(buf, n)
        }
        // Конец потока, а мы его не закрывали — значит, оборвалось на стороне ПК.
        if (running) onEnded()
    }

    private var pts = 0L
    @Volatile private var output: java.io.OutputStream? = null
    /** Кусок потока потерян: до ключевого кадра (IDR/SPS) остальное декодеру не даём — он только размазал бы картинку. */
    private var needKey = false
    private var lastKeyAsk = 0L

    /** Попросить у ПК ключевой кадр (байт 'K' по тому же соединению) — не чаще раза в секунду. */
    private fun askKeyFrame() {
        needKey = true
        val now = android.os.SystemClock.elapsedRealtime()
        if (now - lastKeyAsk < 1000) return
        lastKeyAsk = now
        runCatching { output?.apply { write('K'.code); flush() } }
    }

    /** Блок лежит в общем буфере парсера (arr, off, len) — копируем его сразу в буфер декодера, без лишней копии. */
    private fun feed(c: MediaCodec, nal: ByteArray, off: Int, len: Int) {
        // Тип NAL — в младших 5 битах байта после стартового кода.
        val sc = if (len > 3 && nal[off + 2].toInt() == 1) 3 else 4
        if (len <= sc) return
        val type = nal[off + sc].toInt() and 0x1F
        if (type == 9) return // AUD — разделитель кадров, декодеру не нужен
        if (needKey) {
            if (type == 7 || type == 5) needKey = false // пришёл ключевой (SPS перед IDR или сам IDR) — снова декодируем
            else { askKeyFrame(); return }
        }
        // Ждём свободный буфер. Раньше ждали 50 мс и молча выбрасывали блок — после этого картинка оставалась
        // испорченной до следующего ключевого кадра. Теперь ждём дольше, а если всё-таки не дождались — просим ключевой.
        var idx: Int? = null
        val deadline = android.os.SystemClock.elapsedRealtime() + 500
        while (running && idx == null && android.os.SystemClock.elapsedRealtime() < deadline)
            idx = freeInputs.poll(50, java.util.concurrent.TimeUnit.MILLISECONDS)
        if (idx == null) { askKeyFrame(); return }
        val ib = c.getInputBuffer(idx)
        if (ib == null) { askKeyFrame(); return }
        ib.clear()
        if (len > ib.capacity()) { c.queueInputBuffer(idx, 0, 0, 0, 0); askKeyFrame(); return }
        ib.put(nal, off, len)
        val flags = if (type == 7 || type == 8) MediaCodec.BUFFER_FLAG_CODEC_CONFIG else 0
        pts += 16_666
        c.queueInputBuffer(idx, 0, len, pts, flags)
    }

    private fun cleanup() {
        running = false
        runCatching { socket?.close() }
        runCatching { codec?.stop() }
        runCatching { codec?.release() }
        callbackThread?.quitSafely()
    }

    private fun readLine(inp: InputStream): String? {
        val sb = StringBuilder()
        while (sb.length < 4096) {
            val b = inp.read()
            if (b < 0) return null
            if (b == '\n'.code) return String(sb.toString().toByteArray(Charsets.ISO_8859_1), Charsets.UTF_8)
            sb.append(b.toChar())
        }
        return null
    }
}

/**
 * Режет поток Annex-B на NAL-блоки по стартовым кодам 00 00 01 / 00 00 00 01.
 * Блок отдаётся, когда найден начальный код СЛЕДУЮЩЕГО блока.
 */
class NalParser(private val emit: (ByteArray, Int, Int) -> Unit) {
    private var data = ByteArray(1 shl 20)
    private var size = 0
    private var scanFrom = 0

    fun push(src: ByteArray, n: Int) {
        if (size + n > data.size) data = data.copyOf(maxOf(data.size * 2, size + n))
        System.arraycopy(src, 0, data, size, n)
        size += n

        val first = findStart(0)
        if (first == null) {
            if (size > 8 shl 20) { size = 0; scanFrom = 0 } // мусор без стартового кода — выбрасываем (и позицию поиска тоже)
            return
        }
        var start: Int = first
        var i = maxOf(start + 3, scanFrom)
        while (true) {
            val next = findStart(i) ?: break
            emit(data, start, next - start) // без копии: ссылка на кусок общего буфера
            start = next
            i = next + 3
        }
        // Хвост (незаконченный блок) сдвигаем в начало буфера.
        System.arraycopy(data, start, data, 0, size - start)
        size -= start
        scanFrom = maxOf(3, size - 3)
    }

    /** Позиция стартового кода (с учётом 4-байтового варианта) или null. */
    private fun findStart(from: Int): Int? {
        var i = from
        while (i + 2 < size) {
            if (data[i].toInt() == 0 && data[i + 1].toInt() == 0 && data[i + 2].toInt() == 1)
                return if (i > 0 && data[i - 1].toInt() == 0) i - 1 else i
            i++
        }
        return null
    }
}
