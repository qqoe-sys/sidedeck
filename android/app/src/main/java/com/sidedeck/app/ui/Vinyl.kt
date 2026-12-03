package com.sidedeck.app.ui

import androidx.compose.animation.core.Animatable
import androidx.compose.animation.core.FastOutSlowInEasing
import androidx.compose.animation.core.tween
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.size
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.withFrameNanos
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.drawWithCache
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Rect
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.drawscope.clipPath
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.IntOffset
import androidx.compose.ui.unit.IntSize
import androidx.compose.ui.unit.dp
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.compose.LocalLifecycleOwner
import androidx.lifecycle.compose.currentStateAsState
import com.sidedeck.app.vinylAngleStep
import com.sidedeck.app.vinylSpeedStep

/**
 * Виниловая пластинка за обложкой. Диск (бороздки и наклейка) вращается, пока играет музыка; блик лежит
 * отдельным слоем и НЕ вращается: свет падает всегда с одной стороны. При смене трека пластинка уезжает
 * под обложку и выезжает обратно («меняем пластинку»).
 *
 * Расход: угол и скорость — состояния, которые читаются только внутри graphicsLayer (перекомпоновки нет);
 * кисти и пути строятся один раз в drawWithCache; покадровый цикл спит, когда пластинка стоит.
 */
@Composable
fun Vinyl(
    cover: Cover?, accent: Color, playing: Boolean, trackKey: String, diameter: Dp, modifier: Modifier = Modifier,
) {
    val angle = remember { mutableFloatStateOf(0f) }
    val speed = remember { mutableFloatStateOf(0f) }
    val started = LocalLifecycleOwner.current.lifecycle.currentStateAsState().value.isAtLeast(Lifecycle.State.STARTED)

    // Покадровый цикл: только пока приложение на экране и (играет или ещё не остановилась).
    LaunchedEffect(playing, started) {
        if (!started || (!playing && speed.floatValue == 0f)) return@LaunchedEffect
        var last = 0L
        while (true) {
            val now = withFrameNanos { it }
            // У первого кадра после пробуждения dt нет (иначе скачок), а долгую паузу обрезаем.
            val dt = if (last == 0L) 0f else ((now - last) / 1e9f).coerceAtMost(0.1f)
            last = now
            val s = vinylSpeedStep(speed.floatValue, playing, dt)
            speed.floatValue = s
            angle.floatValue = vinylAngleStep(angle.floatValue, s, dt)
            if (s == 0f && !playing) break // остановилась — снова спим
        }
    }

    // Смена трека: смещение в долях (0 — на месте, 1 — максимально под обложкой).
    val slide = remember { Animatable(0f) }
    val seenKey = remember { arrayOfNulls<String>(1) } // ключ, с которым пластинка уже показана
    LaunchedEffect(trackKey) {
        val first = seenKey[0] == null
        seenKey[0] = trackKey
        if (first) return@LaunchedEffect // первый показ — без «смены пластинки»
        slide.animateTo(1f, tween(350, easing = FastOutSlowInEasing))
        slide.animateTo(0f, tween(450, easing = FastOutSlowInEasing))
    }

    Box(modifier.size(diameter).graphicsLayer { translationX = -slide.value * size.width * 0.4f }) {
        // Вращающийся диск.
        Box(
            Modifier.size(diameter)
                .graphicsLayer { rotationZ = angle.floatValue }
                .drawWithCache {
                    val r = size.minDimension / 2f
                    val c = Offset(size.width / 2f, size.height / 2f)
                    val body = Brush.radialGradient(
                        0f to Color(0xFF26262A), 0.6f to Color(0xFF0E0E10), 1f to Color(0xFF050506),
                        center = c, radius = r,
                    )
                    val groove = Color.White.copy(alpha = 0.06f)
                    val step = 2.5.dp.toPx()
                    val grooveStroke = Stroke(0.7.dp.toPx())
                    val labelR = r * 0.36f // наклейка — 36% диаметра
                    val labelPath = Path().apply { addOval(Rect(c, labelR)) }
                    val labelSize = IntSize((labelR * 2f).toInt().coerceAtLeast(1), (labelR * 2f).toInt().coerceAtLeast(1))
                    val labelOffset = IntOffset((c.x - labelR).toInt(), (c.y - labelR).toInt())
                    val holeR = r * 0.035f
                    onDrawBehind {
                        drawCircle(body, r, c)
                        // Бороздки — от края до наклейки.
                        var rr = r - step
                        while (rr > labelR + step) {
                            drawCircle(groove, rr, c, style = grooveStroke)
                            rr -= step
                        }
                        // Наклейка: центр обложки, обрезанный по кругу, либо заливка акцентом.
                        if (cover != null) {
                            val img = cover.full
                            val side = minOf(img.width, img.height)
                            clipPath(labelPath) {
                                drawImage(
                                    img,
                                    srcOffset = IntOffset((img.width - side) / 2, (img.height - side) / 2),
                                    srcSize = IntSize(side, side),
                                    dstOffset = labelOffset,
                                    dstSize = labelSize,
                                )
                            }
                        } else {
                            drawCircle(accent, labelR, c)
                        }
                        drawCircle(Color(0xFF050506), holeR, c) // отверстие
                    }
                },
        )
        // Блик поверх диска: два светлых сектора напротив друг друга. Слой не вращается.
        Box(
            Modifier.size(diameter).drawWithCache {
                val c = Offset(size.width / 2f, size.height / 2f)
                val r = size.minDimension / 2f
                val sheen = Brush.sweepGradient(
                    0.00f to Color.Transparent, 0.08f to Color.White.copy(alpha = 0.10f), 0.16f to Color.Transparent,
                    0.50f to Color.Transparent, 0.58f to Color.White.copy(alpha = 0.10f), 0.66f to Color.Transparent,
                    1.00f to Color.Transparent,
                    center = c,
                )
                onDrawBehind { drawCircle(sheen, r, c) }
            },
        )
    }
}
