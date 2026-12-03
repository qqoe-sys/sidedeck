package com.sidedeck.app

// Чистая логика нового стиля экрана «Медиа»: цвета «шёлка» и вращение винила.
// Здесь нет android.* — поэтому всё проверяется обычными JVM-тестами без эмулятора.

import kotlin.math.abs
import kotlin.math.max
import kotlin.math.min

/** Скорость винила: 33⅓ об/мин = 200°/с. */
const val VINYL_DEG_PER_SEC = 200f

private const val SPIN_UP_SEC = 0.5f    // разгон до полной скорости
private const val SPIN_DOWN_SEC = 1.2f  // остановка, как у настоящей пластинки

/** ARGB → [оттенок 0..360, насыщенность 0..1, светлота 0..1]. */
fun rgbToHsl(argb: Int): FloatArray {
    val r = ((argb shr 16) and 0xFF) / 255f
    val g = ((argb shr 8) and 0xFF) / 255f
    val b = (argb and 0xFF) / 255f
    val mx = max(r, max(g, b))
    val mn = min(r, min(g, b))
    val l = (mx + mn) / 2f
    val d = mx - mn
    if (d == 0f) return floatArrayOf(0f, 0f, l) // серый: оттенка нет
    val s = d / (1f - abs(2f * l - 1f))
    val h = when (mx) {
        r -> ((g - b) / d) % 6f
        g -> (b - r) / d + 2f
        else -> (r - g) / d + 4f
    } * 60f
    return floatArrayOf(if (h < 0f) h + 360f else h, s, l)
}

/** HSL → непрозрачный ARGB. Оттенок можно давать любой (приводится в 0..360). */
fun hslToRgb(h: Float, s: Float, l: Float): Int {
    val hh = ((h % 360f) + 360f) % 360f
    val c = (1f - abs(2f * l - 1f)) * s
    val x = c * (1f - abs((hh / 60f) % 2f - 1f))
    val m = l - c / 2f
    val (r, g, b) = when {
        hh < 60f -> Triple(c, x, 0f)
        hh < 120f -> Triple(x, c, 0f)
        hh < 180f -> Triple(0f, c, x)
        hh < 240f -> Triple(0f, x, c)
        hh < 300f -> Triple(x, 0f, c)
        else -> Triple(c, 0f, x)
    }
    fun ch(v: Float) = Math.round((v + m) * 255f).coerceIn(0, 255)
    return (0xFF shl 24) or (ch(r) shl 16) or (ch(g) shl 8) or ch(b)
}

/**
 * Четыре тёмных цвета для шейдера «шёлка».
 * swatches — цвета обложки по порядку (vibrant, darkVibrant, muted, dominant), null = не нашлось.
 * Недостающие достраиваем из акцента, чтобы всегда было ровно 4 разных цвета.
 */
fun silkColors(swatches: List<Int?>, accentArgb: Int): IntArray {
    val acc = rgbToHsl(accentArgb)
    val taken = swatches.filterNotNull().take(4).toMutableList()
    // Запасные цвета из акцента: он сам, потом сдвиги тона -25°, +25°, +12°.
    val fallback = listOf(0f, -25f, 25f, 12f).map { hslToRgb(acc[0] + it, acc[1], acc[2]) }
    for (f in fallback) {
        if (taken.size >= 4) break
        if (f !in taken) taken += f
    }
    // Если акцент серый, все запасные совпали бы — добиваем чем есть, различие дадут тона ниже.
    while (taken.size < 4) taken += accentArgb

    // Серым цветам (почти нет насыщенности) тон берём от акцента с шагом, иначе все получатся одинаковыми.
    val grayHue = floatArrayOf(-12f, 0f, 12f, 24f)
    val out = IntArray(4)
    for (i in 0 until 4) {
        val hsl = rgbToHsl(taken[i])
        var h = hsl[0]
        var s = hsl[1]
        if (s < 0.08f) { s = 0.12f; h = acc[0] + grayHue[i] } else s = s.coerceIn(0.35f, 0.85f)
        val l = (hsl[2] * 0.55f).coerceIn(0.12f, 0.38f) // затемняем: фон не должен спорить с текстом
        var c = hslToRgb(h, s, l)
        // Совпавшие после ограничений цвета разводим сдвигом тона на +8°.
        var guard = 0
        while ((0 until i).any { out[it] == c } && guard++ < 45) {
            h += 8f
            c = hslToRgb(h, s, l)
        }
        out[i] = c
    }
    return out
}

/** Плавное изменение скорости к цели: разгон за 0,5 с, торможение за 1,2 с; всегда 0..VINYL_DEG_PER_SEC. */
fun vinylSpeedStep(cur: Float, playing: Boolean, dtSec: Float): Float {
    val next = if (playing) cur + VINYL_DEG_PER_SEC / SPIN_UP_SEC * dtSec
    else cur - VINYL_DEG_PER_SEC / SPIN_DOWN_SEC * dtSec
    return next.coerceIn(0f, VINYL_DEG_PER_SEC)
}

/** Новый угол пластинки, всегда в 0..<360. */
fun vinylAngleStep(angle: Float, speed: Float, dtSec: Float): Float {
    val a = (angle + speed * dtSec) % 360f
    return if (a < 0f) a + 360f else a
}

fun nowPlayingLabel(playing: Boolean): String = if (playing) "СЕЙЧАС ИГРАЕТ" else "ПАУЗА"

/** Что рисует фон «Медиа»: обычный фон приложения, живой шёлк или размытую обложку. */
enum class BackdropMode { Fallback, Silk, Blur }

/**
 * Какой фон показать. Обложки нет — обычный фон. Есть и включён «Живой фон», а OpenGL не отказал — шёлк.
 * Иначе — размытая обложка. Смена РЕЖИМА — повод для перекрёстного затухания; смена трека внутри шёлка — нет
 * (тот же шёлк просто перетекает в новые цвета, см. MediaBackdrop).
 */
fun backdropMode(hasCover: Boolean, silkOn: Boolean, glFailed: Boolean): BackdropMode = when {
    !hasCover -> BackdropMode.Fallback
    silkOn && !glFailed -> BackdropMode.Silk
    else -> BackdropMode.Blur
}
