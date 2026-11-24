package com.sidedeck.app.ui

import androidx.compose.foundation.layout.Spacer
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.MutableFloatState
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.withFrameNanos
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.drawWithCache
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.LinearGradientShader
import androidx.compose.ui.graphics.ShaderBrush
import androidx.compose.ui.graphics.graphicsLayer
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.launch

private const val BARS = 40
internal class SpectrumFrame {
    val levels = FloatArray(BARS)
    val tick = mutableIntStateOf(0)
}

private const val FALL_PER_SEC = 0.9f          // падение: 0,9 полной высоты в секунду
private const val SILENCE_NS = 300_000_000L    // пакетов нет 0,3 с — считаем, что звука нет (столбики опускаются)

/**
 * Эквалайзер: 40 столбиков от общей линии вверх + бледное отражение вниз. Данные — спектр звука Windows с ПК
 * (40 байт 0..255, ~30 раз/с).
 *
 * Почему так устроено (телефон не должен греться):
 *  - спектр собирается ТОЛЬКО здесь, а не на уровне экрана — 30 пакетов/с не перерисовывают весь интерфейс;
 *  - между пакетами столбики двигаются на каждом кадре экрана (withFrameNanos), но меняется только счётчик tick,
 *    который читается в рисовании — Compose перерисовывает один Canvas, без перекомпоновки;
 *  - массивы, кисти и градиенты создаются один раз (remember / drawWithCache), в кадре — ноль новых объектов;
 *  - цикл кадров спит, когда всё по нулям (пауза, тишина): просыпается только от ненулевого пакета.
 * bass — сюда пишется средний уровень первых 4 полос (0..1), его читает свечение рамки обложки.
 */
@Composable
internal fun Equalizer(frame: SpectrumFrame, spectrum: StateFlow<ByteArray?>, accent: Color, modifier: Modifier, bass: MutableFloatState? = null) {
    val target = remember { FloatArray(BARS) } // куда тянется столбик (последний пакет), 0..1
    val cur = frame.levels    // что сейчас нарисовано, 0..1
    val tick = frame.tick // «кадр изменился» — читается только в рисовании

    LaunchedEffect(spectrum) {
        val wake = Channel<Unit>(Channel.CONFLATED)
        var lastPacket = 0L
        // Оба корутина — в главном потоке Compose, поэтому массивы без блокировок.
        launch {
            spectrum.collect { b ->
                if (b == null) target.fill(0f)
                else for (i in 0 until BARS) target[i] = if (i < b.size) (b[i].toInt() and 0xFF) / 255f else 0f
                lastPacket = System.nanoTime()
                wake.trySend(Unit)
            }
        }
        var prev = 0L
        while (true) {
            // Всё по нулям — спим до пакета со звуком (пакеты тишины цикл не будят зря).
            while (isZero(cur) && isZero(target)) { prev = 0L; wake.receive() }
            withFrameNanos { t ->
                val dt = if (prev == 0L) 1f / 60 else ((t - prev) / 1e9f).coerceIn(0f, 0.1f)
                prev = t
                if (System.nanoTime() - lastPacket > SILENCE_NS) target.fill(0f) // ПК замолчал — опускаемся
                val fall = FALL_PER_SEC * dt
                for (i in 0 until BARS) {
                    // Подъём — сразу к цели (удар баса виден мгновенно), падение — плавное.
                    cur[i] = if (target[i] >= cur[i]) target[i] else maxOf(target[i], cur[i] - fall)
                }
                if (bass != null) {
                    val raw = (cur[0] + cur[1] + cur[2] + cur[3]) / 4f
                    // Прилипание к нулю: иначе бас мог зависнуть на 0,001–0,004 и цикл пульсации не засыпал бы.
                    val nb = if (raw < 0.004f) 0f else raw
                    if (nb != bass.floatValue && (nb == 0f || kotlin.math.abs(nb - bass.floatValue) > 0.004f)) bass.floatValue = nb
                }
                tick.intValue++
            }
        }
    }
    // Ушли с экрана — свечение рамки не должно застыть на последнем басе.
    DisposableEffect(bass) { onDispose { bass?.floatValue = 0f; cur.fill(0f); tick.intValue++ } }

    Spacer(
        modifier
            .graphicsLayer() // свой слой: перерисовка эквалайзера не трогает остальной экран
            .drawWithCache {
                // Всё, что зависит только от размера и цвета, — один раз здесь.
                val w = size.width
                val h = size.height
                val base = h * 0.74f                 // общая линия: вверх 74% высоты, отражение — 26%
                val step = w / BARS
                val bw = step * 0.62f                // столбик и зазор
                val pad = (step - bw) / 2
                val minH = 1.5f
                val radius = CornerRadius(bw / 2, bw / 2)
                // Один градиент на все столбики, в координатах холста: высокий столбик ярче наверху.
                val up = ShaderBrush(LinearGradientShader(Offset(0f, 0f), Offset(0f, base), listOf(accent, accent.copy(alpha = 0.35f))))
                val down = ShaderBrush(LinearGradientShader(Offset(0f, base), Offset(0f, h), listOf(accent.copy(alpha = 0.25f), Color.Transparent)))
                val line = accent.copy(alpha = 0.35f)
                onDrawBehind {
                    tick.intValue // подписка на кадры: меняется — перерисовываем только этот слой
                    drawRect(line, Offset(0f, base - 0.5f), Size(w, 1f))
                    for (i in 0 until BARS) {
                        val v = cur[i]
                        val x = i * step + pad
                        val hu = maxOf(v * (base - 2f), minH)
                        drawRoundRect(up, Offset(x, base - hu), Size(bw, hu), radius)
                        val hd = v * (h - base)
                        if (hd > 1f) drawRoundRect(down, Offset(x, base + 1f), Size(bw, hd), radius)
                    }
                }
            },
    )
}

private fun isZero(a: FloatArray): Boolean {
    for (v in a) if (v > 0.001f) return false
    return true
}
