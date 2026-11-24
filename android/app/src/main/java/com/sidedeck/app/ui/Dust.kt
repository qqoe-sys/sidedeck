package com.sidedeck.app.ui

import androidx.compose.foundation.Canvas
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.mutableLongStateOf
import androidx.compose.runtime.remember
import androidx.compose.ui.Modifier
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.layout.onSizeChanged
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.runtime.withFrameNanos
import kotlin.math.PI
import kotlin.math.sin
import kotlin.random.Random

/** Сколько пылинок на экране. */
private const val DUST_COUNT = 36

/**
 * Состояние пылинок: всё в простых массивах FloatArray, заведённых один раз.
 * В кадре только меняем числа внутри массивов — новых объектов не создаём (сборщик мусора не просыпается).
 */
private class DustField(private val dp: Float) {
    val x = FloatArray(DUST_COUNT)      // позиция, px
    val y = FloatArray(DUST_COUNT)
    val vy = FloatArray(DUST_COUNT)     // скорость вниз, px/с (3–12 dp/с)
    val vx = FloatArray(DUST_COUNT)     // постоянный боковой дрейф, px/с
    val r = FloatArray(DUST_COUNT)      // радиус, px (размер 1–3 dp → радиус 0,5–1,5 dp)
    val alpha = FloatArray(DUST_COUNT)  // базовая прозрачность 0,08–0,35
    val phase = FloatArray(DUST_COUNT)  // своя фаза мерцания и покачивания, чтобы не мигали хором
    val flick = FloatArray(DUST_COUNT)  // частота мерцания, рад/с
    var w = 0f
    var h = 0f
    var t = 0f                          // время с запуска, с
    private var ready = false

    /** Новая пылинка: скорость, размер, яркость — случайные в заданных пределах. */
    private fun spawn(i: Int, anywhere: Boolean) {
        x[i] = Random.nextFloat() * w
        // При первом запуске раскидываем по всему экрану, дальше — рождаем чуть выше верхнего края.
        y[i] = if (anywhere) Random.nextFloat() * h else -2f * dp - Random.nextFloat() * 8f * dp
        vy[i] = (3f + Random.nextFloat() * 9f) * dp
        vx[i] = (Random.nextFloat() * 2f - 1f) * 3f * dp
        r[i] = (0.5f + Random.nextFloat()) * dp
        alpha[i] = 0.08f + Random.nextFloat() * 0.27f
        phase[i] = Random.nextFloat() * (2f * PI.toFloat())
        flick[i] = 0.6f + Random.nextFloat() * 1.8f
    }

    /** Шаг симуляции на dt секунд. */
    fun step(dt: Float) {
        if (w <= 0f || h <= 0f) return
        if (!ready) { for (i in 0 until DUST_COUNT) spawn(i, anywhere = true); ready = true }
        t += dt
        for (i in 0 until DUST_COUNT) {
            // Вниз + боковой дрейф + плавное «виляние» (до 4 dp/с), как пыль в луче света.
            y[i] += vy[i] * dt
            x[i] += (vx[i] + 4f * dp * sin(phase[i] + t * 0.5f)) * dt
            // Улетела за низ или далеко вбок — перерождается сверху.
            if (y[i] > h + r[i] * 2f || x[i] < -10f * dp || x[i] > w + 10f * dp) spawn(i, anywhere = false)
        }
    }

    /** Прозрачность с мерцанием, не выходя за 0,08–0,35. */
    fun alphaAt(i: Int): Float = 0.08f + (alpha[i] - 0.08f) * (0.5f + 0.5f * sin(phase[i] + t * flick[i]))
}

/**
 * Пылинки: один Canvas в своём слое (graphicsLayer) — перерисовка пылинок не трогает текст часов.
 * active = false (экран не виден / приложение свёрнуто) — кадры не запрашиваем, пылинки замирают.
 * Покадровая работа: 36 частиц × несколько умножений и один drawCircle; аллокаций в кадре нет
 * (Offset и Color — value-классы, упакованы в Long).
 */
@Composable
fun Dust(active: Boolean, modifier: Modifier = Modifier) {
    val dp = LocalDensity.current.density
    val field = remember(dp) { DustField(dp) }
    // Счётчик кадров: Canvas читает его в рисовании, поэтому смена значения = только перерисовка, без компоновки и разметки.
    val frame = remember { mutableLongStateOf(0L) }

    LaunchedEffect(active, field) {
        if (!active) return@LaunchedEffect
        var last = withFrameNanos { it }
        while (true) {
            withFrameNanos { now ->
                // После паузы dt может быть большим — ограничиваем, чтобы пылинки не «прыгали».
                val dt = ((now - last) / 1e9f).coerceIn(0f, 0.1f)
                last = now
                field.step(dt)
                frame.longValue = now
            }
        }
    }

    Canvas(
        modifier
            .graphicsLayer() // отдельный слой: перерисовка пылинок не перерисовывает то, что под ними и над ними
            .onSizeChanged { field.w = it.width.toFloat(); field.h = it.height.toFloat() },
    ) {
        frame.longValue // подписка на кадр
        for (i in 0 until DUST_COUNT) {
            drawCircle(Color.White.copy(alpha = field.alphaAt(i)), field.r[i], Offset(field.x[i], field.y[i]))
        }
    }
}
