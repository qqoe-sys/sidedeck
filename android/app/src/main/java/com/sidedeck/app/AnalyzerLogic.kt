package com.sidedeck.app

import kotlin.math.floor
import kotlin.math.max
import kotlin.math.min

// Анализатор звука на телефоне — данные от ПК и чистая логика без Android (тесты: AnalyzerLogicTest).

/**
 * Один кадр стерео-анализатора: 40 полос слева (l) и справа (r) по 0..255, пики и перегруз по каналам,
 * баланс (−1..1) и ширина стерео (0..1). Обычный класс (не data): каждый кадр — новый объект,
 * StateFlow сравнивает по ссылке, и одинаковые значения не склеиваются.
 */
class StereoFrame(
    val l: ByteArray, val r: ByteArray, val peakL: Int, val peakR: Int,
    val clipL: Boolean, val clipR: Boolean, val bal: Float, val wid: Float,
)

/** Замер громкости в LUFS (null — тишина). Обычный класс по той же причине, что и StereoFrame. */
class LoudSample(val lufs: Float?)

/** Темп от ПК: bpm (null — не определён), уверенность, фаза доли 0..1 и номер доли 0..3 на момент atMs (SystemClock.elapsedRealtime приёма). */
class TempoMsg(val bpm: Float?, val conf: Float, val phase: Float, val beat: Int, val atMs: Long)

/** Какая доля такта и на каком месте внутри неё. */
data class BeatNow(val beat: Int, val phase: Float)

/**
 * Где мы в такте сейчас: от последнего сообщения ПК продолжаем отсчёт по bpm.
 * Часы «назад» (nowMs < atMs) считаем нулём — фаза назад не уходит.
 */
fun beatNow(t: TempoMsg, nowMs: Long): BeatNow? {
    val bpm = t.bpm ?: return null
    val dt = max(0L, nowMs - t.atMs)
    val p = t.phase + dt / 1000f * bpm / 60f
    val whole = floor(p)
    val beat = ((t.beat + whole.toInt()) % 4 + 4) % 4
    return BeatNow(beat, p - whole)
}

/**
 * Непрерывное положение в такте, в долях: beat + phase, по кругу 0..4 (NaN — темпа нет). Без аллокаций —
 * годится для кадра. Часы «назад» считаются нулём, как в beatNow.
 */
fun beatPos(t: TempoMsg, nowMs: Long): Float {
    val bpm = t.bpm ?: return Float.NaN
    val dt = max(0L, nowMs - t.atMs)
    val p = (t.beat + t.phase + dt / 1000f * bpm / 60f) % 4f
    return if (p < 0f) p + 4f else p
}

/**
 * Что показать: оценка ПК (pc) дрожит на ±10–30 мс, и у границы доли точка могла вернуться на прошлую долю
 * и вспыхнуть второй раз. Если pc отстала от уже показанного (last) меньше чем на пол-доли — точки стоят
 * на месте, пока экстраполяция ПК их не догонит, и дальше идут ровно по ней (постоянного сдвига нет).
 * Отстала на ≥ пол-доли, опережает, показанного нет (NaN) или темп потерян (pc NaN) — берём pc сразу.
 * Положения по кругу из 4 долей: разность — через кратчайшую со знаком.
 */
fun holdBeatPos(pc: Float, last: Float): Float {
    if (pc.isNaN() || last.isNaN()) return pc
    var d = pc - last
    d -= 4f * Math.round(d / 4f) // в (−2, 2]
    return if (d < 0f && d > -0.5f) last else pc
}

/** Кольцо последних значений громкости для графика: NaN — тишина, индекс 0 — самое старое. */
class LoudHistory(val capacity: Int = 120) {
    private val buf = FloatArray(capacity)
    private var start = 0
    var size = 0
        private set

    fun add(v: Float?) {
        val x = v ?: Float.NaN
        if (size < capacity) {
            buf[(start + size) % capacity] = x
            size++
        } else {
            buf[start] = x               // кольцо полное: затираем самое старое
            start = (start + 1) % capacity
        }
    }

    operator fun get(i: Int): Float {
        require(i in 0 until size) { "index $i, size $size" }
        return buf[(start + i) % capacity]
    }

    fun clear() { start = 0; size = 0 }
}

/** Шкала графика громкости: −60 LUFS → 0, 0 LUFS → 1, за пределами обрезаем. */
fun lufsToUnit(lufs: Float): Float = min(1f, max(0f, (lufs + 60f) / 60f))

/** Число громкости для экрана: «−14,2 LUFS» (настоящий минус, запятая); нет значения — «—». */
fun formatLufs(lufs: Float?): String {
    if (lufs == null || lufs.isNaN()) return "—"
    val tenths = Math.round(lufs * 10f)  // в десятых долях целым числом — без «−0,0» и хвостов float
    val a = kotlin.math.abs(tenths)
    return (if (tenths < 0) "−" else "") + "${a / 10},${a % 10} LUFS"
}

/**
 * Цвет ячейки спектрограммы: 0 — прозрачный, середина — акцент, 1 — почти белый (акцент + 80% белого).
 * Альфа растёт вместе с v, чтобы тихое тонуло в фоне.
 */
fun spectroArgb(v: Float, accentArgb: Int): Int {
    val x = min(1f, max(0f, v))
    val a = (x * 255f + 0.5f).toInt()
    val w = if (x > 0.5f) 0.8f * (x - 0.5f) / 0.5f else 0f  // доля белого
    fun ch(shift: Int): Int {
        val c = (accentArgb ushr shift) and 0xFF
        return (c + (255 - c) * w + 0.5f).toInt().coerceIn(0, 255)
    }
    return (a shl 24) or (ch(16) shl 16) or (ch(8) shl 8) or ch(0)
}

/** Пик индикатора: значение и момент, когда он был взят. */
data class Peak(val value: Float, val atMs: Long)

/** Показанный пик: 1 с держится, потом падает на 1,2 в секунду (от момента пика, а не накоплением по кадрам). */
fun peakShown(p: Peak, nowMs: Long): Float {
    val dt = nowMs - p.atMs
    return if (dt <= 1000) p.value else max(0f, p.value - 1.2f * (dt - 1000) / 1000f)
}

/** Новое значение берётся, если оно не ниже того, что сейчас показано; иначе пик остаётся прежним. */
fun holdPeak(p: Peak, newVal: Float, nowMs: Long): Peak =
    if (newVal >= peakShown(p, nowMs)) Peak(newVal, nowMs) else p

/** Лампа перегруза горит 2 с после последнего клипа (lastClipMs == 0 — клипа не было). */
fun clipLampOn(lastClipMs: Long, nowMs: Long): Boolean = lastClipMs != 0L && nowMs - lastClipMs <= 2000

/** Нужен ли ПК поток анализатора: поток включён, открыта страница 1 и текста песни нет. */
fun analyzerShouldRun(streamOn: Boolean, currentPage: Int, hasLyrics: Boolean): Boolean =
    streamOn && currentPage == 1 && !hasLyrics
