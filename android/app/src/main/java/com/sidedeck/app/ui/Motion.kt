package com.sidedeck.app.ui

import androidx.compose.animation.AnimatedContent
import androidx.compose.animation.SizeTransform
import androidx.compose.animation.core.Animatable
import androidx.compose.animation.core.FastOutSlowInEasing
import androidx.compose.animation.core.LinearEasing
import androidx.compose.animation.core.RepeatMode
import androidx.compose.animation.core.animateFloat
import androidx.compose.animation.core.infiniteRepeatable
import androidx.compose.animation.core.rememberInfiniteTransition
import androidx.compose.animation.core.spring
import androidx.compose.animation.core.tween
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.slideInVertically
import androidx.compose.animation.slideOutVertically
import androidx.compose.animation.togetherWith
import androidx.compose.foundation.interaction.InteractionSource
import androidx.compose.foundation.interaction.PressInteraction
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxScope
import androidx.compose.foundation.layout.Row
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.SideEffect
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.drawBehind
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.unit.dp
import com.sidedeck.app.leadingNumber
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch

// Анимации интерфейса. Все они запускаются событием (касание, новое значение, вход на экран)
// и сами останавливаются — постоянно перерисовывается только радар поиска ПК и эквалайзер на плитке
// «Медиа», пока играет музыка (это маленькие слои, а не весь экран).

/**
 * «Пружинка» на нажатие: пока палец на элементе — сжатие до pressedScale, отпустил — пружинит обратно
 * с лёгким перелётом. Короткий тап (нажатие и отпускание в одном кадре) всё равно даёт заметное сжатие:
 * возврат ждёт, пока сжатие дойдёт до конца. Меняется только слой (graphicsLayer) — без перекомпоновки.
 * Модификатор ставить ДО clip/glass, чтобы сжималась вся карточка вместе с рамкой.
 */
@Composable
fun Modifier.springPress(source: InteractionSource, pressedScale: Float = 0.95f): Modifier {
    val scale = remember { Animatable(1f) }
    LaunchedEffect(source) {
        var job: Job? = null
        source.interactions.collect { interaction ->
            when (interaction) {
                is PressInteraction.Press -> {
                    job?.cancel()
                    job = launch { scale.animateTo(pressedScale, tween(90, easing = FastOutSlowInEasing)) }
                }
                is PressInteraction.Release, is PressInteraction.Cancel -> {
                    val pressing = job
                    job = launch {
                        pressing?.join()
                        scale.animateTo(1f, spring(dampingRatio = 0.42f, stiffness = 480f))
                    }
                }
            }
        }
    }
    return graphicsLayer { scaleX = scale.value; scaleY = scale.value }
}

/**
 * Каскад: элемент номер index выплывает снизу с задержкой index × 40 мс (прозрачность, сдвиг, лёгкий масштаб).
 * Срабатывает один раз — при появлении элемента на экране.
 */
@Composable
fun Modifier.cascadeIn(index: Int, baseDelayMs: Long = 60L): Modifier {
    val progress = remember { Animatable(0f) }
    LaunchedEffect(Unit) {
        delay(baseDelayMs + index * 40L)
        progress.animateTo(1f, tween(420, easing = FastOutSlowInEasing))
    }
    return graphicsLayer {
        val p = progress.value
        alpha = p
        translationY = (1f - p) * 20.dp.toPx()
        val s = 0.95f + 0.05f * p
        scaleX = s; scaleY = s
    }
}

/**
 * Текст, у которого меняющиеся символы «перекатываются», как на счётчике: число выросло — новые цифры
 * въезжают снизу, уменьшилось — сверху. Неизменные символы стоят на месте. Символы сопоставляются справа
 * («67 °C» → «102 °C»: единицы над единицами). Цифры одной ширины (tnum) — строка не дрожит.
 */
@Composable
fun RollingText(text: String, style: TextStyle, modifier: Modifier = Modifier) {
    val number = leadingNumber(text)
    val previous = remember { mutableStateOf<Float?>(null) }
    // Направление считаем от прошлого числа до текущего (до SideEffect, который запомнит текущее).
    val up = remember(text) { val p = previous.value; p == null || number == null || number >= p }
    SideEffect { previous.value = number }
    val digitStyle = remember(style) { style.merge(TextStyle(fontFeatureSettings = "tnum")) }
    Row(modifier) {
        val n = text.length
        for (i in 0 until n) {
            key(n - i) {
                AnimatedContent(
                    targetState = text[i],
                    transitionSpec = {
                        val dir = if (up) 1 else -1
                        (slideInVertically(tween(260)) { it * dir } + fadeIn(tween(200)))
                            .togetherWith(slideOutVertically(tween(260)) { -it * dir } + fadeOut(tween(160)))
                            .using(SizeTransform(clip = true))
                    },
                    label = "rollingChar",
                ) { ch -> Text(ch.toString(), style = digitStyle, maxLines = 1, softWrap = false) }
            }
        }
    }
}

/** Три полоски «эквалайзера» для плитки «Медиа»: прыгают, пока играет, и тихо лежат на паузе. */
@Composable
fun MiniEqualizer(playing: Boolean, color: Color, modifier: Modifier) {
    if (!playing) {
        Box(modifier.drawBehind { drawBars(color, floatArrayOf(0.22f, 0.22f, 0.22f)) })
        return
    }
    val t = rememberInfiniteTransition(label = "miniEq")
    // Разные периоды — полоски не синхронны и не выглядят как одна пила.
    val a = t.animateFloat(0.25f, 1f, infiniteRepeatable(tween(520, easing = FastOutSlowInEasing), RepeatMode.Reverse), label = "eqA")
    val b = t.animateFloat(0.9f, 0.3f, infiniteRepeatable(tween(410, easing = FastOutSlowInEasing), RepeatMode.Reverse), label = "eqB")
    val c = t.animateFloat(0.4f, 0.95f, infiniteRepeatable(tween(640, easing = FastOutSlowInEasing), RepeatMode.Reverse), label = "eqC")
    // Значения читаются в отрисовке — перерисовывается только этот слой, а не плитка целиком.
    Box(modifier.drawBehind { drawBars(color, floatArrayOf(a.value, b.value, c.value)) })
}

private fun androidx.compose.ui.graphics.drawscope.DrawScope.drawBars(color: Color, heights: FloatArray) {
    val gap = size.width * 0.18f
    val w = (size.width - gap * (heights.size - 1)) / heights.size
    heights.forEachIndexed { i, h ->
        val barH = size.height * h.coerceIn(0.1f, 1f)
        drawRoundRect(
            color, topLeft = Offset(i * (w + gap), size.height - barH), size = Size(w, barH),
            cornerRadius = CornerRadius(w / 2, w / 2),
        )
    }
}

/**
 * Радар поиска: от центра расходятся три тонких кольца и тают. Живёт, только пока показан
 * (экран поиска/подключения к ПК).
 */
@Composable
fun RadarPulse(color: Color, modifier: Modifier, content: @Composable BoxScope.() -> Unit) {
    val t = rememberInfiniteTransition(label = "radar")
    val phase = t.animateFloat(0f, 1f, infiniteRepeatable(tween(2100, easing = LinearEasing)), label = "radarPhase")
    Box(
        modifier.drawBehind {
            val maxR = size.minDimension / 2f
            val stroke = Stroke(width = 1.5.dp.toPx())
            for (k in 0 until 3) {
                val f = (phase.value + k / 3f) % 1f
                drawCircle(color.copy(alpha = (1f - f) * 0.55f), radius = maxR * (0.22f + 0.78f * f), style = stroke)
            }
            drawCircle(color.copy(alpha = 0.16f), radius = maxR * 0.22f)
        },
        contentAlignment = Alignment.Center,
        content = content,
    )
}
