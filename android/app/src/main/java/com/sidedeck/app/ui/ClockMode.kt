package com.sidedeck.app.ui

import androidx.compose.animation.core.FastOutSlowInEasing
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.tween
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.layout.*
import androidx.compose.material3.Text
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Shadow
import androidx.compose.ui.graphics.TransformOrigin
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.layout.LastBaseline
import androidx.compose.ui.layout.Layout
import androidx.compose.ui.platform.LocalDensity
import androidx.lifecycle.compose.LocalLifecycleOwner
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.Font
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontVariation
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.rememberTextMeasurer
import androidx.compose.ui.unit.LayoutDirection
import androidx.compose.ui.unit.TextUnit
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.compose.currentStateAsState
import com.sidedeck.app.R
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.collectLatest
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale
import kotlin.math.PI
import kotlin.math.roundToInt
import kotlin.math.sin

/** Шрифт дня недели — Orbitron (выбран владельцем 2026-11-22), переменная толщина; берём лёгкую (400).
 *  На API 24–25 настройка толщины игнорируется — берётся основной вариант файла. */
@OptIn(androidx.compose.ui.text.ExperimentalTextApi::class)
private val weekdayFamily = FontFamily(
    Font(R.font.orbitron, FontWeight.Normal, variationSettings = FontVariation.Settings(FontVariation.weight(400)))
)

/** Лёгкая тень, чтобы текст читался на светлых обоях. */
private val clockShadow = Shadow(Color.Black.copy(0.35f), Offset.Zero, 12f)

/** Секунды — доля размера времени (из дизайна). */
private const val SECONDS_SCALE = 0.28f
/** AM/PM — чуть мельче секунд. */
private const val AMPM_SCALE = 0.2f
private const val CLOCK_IDLE_MS = 30_000L

/**
 * Общие часы для обоих режимов. В медиарежиме те же цифры перемещаются в верхний угол.
 */
@Composable
fun ClockMode(
    seconds: Boolean, h24: Boolean, sway: Boolean, dust: Boolean, docked: Boolean,
    dockHidden: Boolean, // пристыкованные цифры прячутся (страница «Анализатор» в «Медиа»)
    ambientEnabled: Boolean,
    touchActivity: StateFlow<Long>,
    mediaContent: @Composable () -> Unit,
) {
    // Приложение на виду? Свернули/выключили экран — анимации и тики секунд останавливаются.
    val life by LocalLifecycleOwner.current.lifecycle.currentStateAsState()
    val active = life.isAtLeast(Lifecycle.State.STARTED)
    val countIdle = ambientEnabled && !docked && active
    var dimmed by remember { mutableStateOf(false) }
    LaunchedEffect(countIdle, touchActivity) {
        dimmed = false
        if (!countIdle) return@LaunchedEffect
        touchActivity.collectLatest {
            dimmed = false
            delay(CLOCK_IDLE_MS)
            dimmed = true
        }
    }
    val isAmbient = countIdle && dimmed
    val ambient = animateFloatAsState(if (isAmbient) 1f else 0f, tween(if (isAmbient) 700 else 280), label = "clockAmbient")

    var now by remember { mutableLongStateOf(System.currentTimeMillis()) }
    LaunchedEffect(active) {
        if (!active) return@LaunchedEffect
        now = System.currentTimeMillis() // вернулись в приложение — сразу актуальное время
        while (true) { // просыпаемся ровно на смене минуты, а не крутим цикл зря
            delay(60_000 - System.currentTimeMillis() % 60_000)
            now = System.currentTimeMillis()
        }
    }
    val en = Locale.ENGLISH
    val minute = now / 60_000
    val weekday = remember(minute) { SimpleDateFormat("EEEE", en).format(Date(now)).uppercase(en) }
    val date = remember(minute) { SimpleDateFormat("d MMM yyyy", en).format(Date(now)).uppercase(en) }
    // 12-часовой: «h:mm» даёт «12:05» в полночь и в полдень, а AM/PM — отдельной мелкой подписью.
    val time = remember(minute, h24) { SimpleDateFormat(if (h24) "HH:mm" else "h:mm", en).format(Date(now)) }
    val ampm = remember(minute, h24) { if (h24) null else SimpleDateFormat("a", en).format(Date(now)) }

    // Время для покачивания (секунды). Читается ТОЛЬКО внутри graphicsLayer { } — смена значения
    // перерисовывает слой, но не перекомпоновывает и не перемеряет текст.
    val swayT = remember { mutableFloatStateOf(0f) }
    val swayOn = sway && active && !isAmbient
    LaunchedEffect(swayOn) {
        if (!swayOn) return@LaunchedEffect
        val start = withFrameNanos { it } - (swayT.floatValue * 1e9f).toLong() // продолжаем с того же места
        while (true) withFrameNanos { swayT.floatValue = (it - start) / 1e9f }
    }

    val measurer = rememberTextMeasurer()
    val density = LocalDensity.current

    // Покачивание: x = 6 dp·sin(2π t/24 с), y = 3 dp·sin(2π t/37 с). Модификатор слоя — только при sway,
    // считаем в px заранее, чтобы в кадре были одни умножения.
    val ampX = with(density) { 6.dp.toPx() }
    val ampY = with(density) { 3.dp.toPx() }
    val swayMod = if (sway) Modifier.graphicsLayer {
        val t = swayT.floatValue
        val motion = 1f - ambient.value
        translationX = ampX * motion * sin(2f * PI.toFloat() * t / 24f)
        translationY = ampY * motion * sin(2f * PI.toFloat() * t / 37f)
    } else Modifier

    val dockProgress = animateFloatAsState(
        targetValue = if (docked) 1f else 0f,
        animationSpec = tween(540, easing = FastOutSlowInEasing),
        label = "clockDock",
    )

    // Множитель прозрачности цифр; читается только в слое размещения — без перекомпоновки на кадр.
    val dockVisible = animateFloatAsState(if (dockHidden) 0f else 1f, tween(300), label = "clockDockHidden")

    BoxWithConstraints(Modifier.fillMaxSize()) {
        if (dust) Dust(active && !isAmbient, Modifier.fillMaxSize().graphicsLayer { alpha = 1f - ambient.value })
        if (ambientEnabled) Canvas(Modifier.fillMaxSize()) {
            val shade = ambient.value
            if (shade > 0f) drawRect(Color.Black.copy(alpha = shade * 0.82f))
        }
        // Цифры остаются видны над обложкой на всём пути в угол.
        mediaContent()
        val contentWidth = (maxWidth - 40.dp).coerceAtLeast(1.dp)
        val weekdayStyle = TextStyle(fontFamily = weekdayFamily, fontSize = 100.sp, letterSpacing = 12.sp)
        val weekdayWidth = remember(weekday, measurer) {
            measurer.measure(weekday, weekdayStyle, maxLines = 1, softWrap = false).size.width.coerceAtLeast(1)
        }
        val weekdaySp = minOf(26f, 100f * with(density) { contentWidth.toPx() } / weekdayWidth).sp
        val hasSuffix = seconds || ampm != null
        val timeDp = minOf(contentWidth / (if (hasSuffix) 3.6f else 3.1f), maxHeight * 0.44f, 180.dp).coerceAtLeast(1.dp)
        val heroSize = with(density) { timeDp.toSp() }
        val dockScale = (25f / heroSize.value).coerceAtMost(1f)

        Layout(
            modifier = Modifier.fillMaxSize().then(swayMod),
            content = {
                ClockDigits(time, ampm, seconds, active, heroSize)
                Column(
                    horizontalAlignment = Alignment.CenterHorizontally,
                    verticalArrangement = Arrangement.spacedBy(6.dp),
                ) {
                    Text(
                        weekday, color = Glass.Text, fontFamily = weekdayFamily, fontSize = weekdaySp,
                        letterSpacing = weekdaySp * 0.12f, maxLines = 1, softWrap = false,
                        style = TextStyle(shadow = clockShadow),
                    )
                    Text(
                        date, color = Glass.Text.copy(alpha = 0.78f), fontFamily = Manrope,
                        fontWeight = FontWeight.Medium, fontSize = 13.sp, letterSpacing = 2.sp,
                        style = TextStyle(shadow = clockShadow), maxLines = 1, softWrap = false,
                    )
                }
            },
        ) { measurables, constraints ->
            val childConstraints = constraints.copy(minWidth = 0, minHeight = 0)
            val digits = measurables[0].measure(childConstraints)
            val calendar = measurables[1].measure(childConstraints)
            val width = constraints.maxWidth
            val height = constraints.maxHeight
            val gap = 10.dp.roundToPx()
            val centerX = (width - digits.width) / 2f
            val centerY = (height - digits.height - gap - calendar.height) / 2f
            val inset = 70.dp.toPx()
            val dockX = if (layoutDirection == LayoutDirection.Ltr) width - inset - digits.width * dockScale else inset
            val dockY = 8.dp.toPx()

            layout(width, height) {
                // Читаем прогресс при размещении. На каждом кадре цифры не перемеряются.
                val progress = dockProgress.value
                val scale = 1f + (dockScale - 1f) * progress
                digits.placeWithLayer(
                    (centerX + (dockX - centerX) * progress).roundToInt(),
                    (centerY + (dockY - centerY) * progress).roundToInt(),
                ) {
                    transformOrigin = TransformOrigin(0f, 0f)
                    scaleX = scale
                    scaleY = scale
                    alpha = (1f - ambient.value * 0.42f) * dockVisible.value
                }
                val calendarAlpha = (1f - progress * 2.5f).coerceAtLeast(0f) * (1f - ambient.value)
                if (calendarAlpha > 0f) {
                    calendar.placeWithLayer(
                        (width - calendar.width) / 2,
                        (centerY + digits.height + gap + 8.dp.toPx() * progress).roundToInt(),
                    ) { alpha = calendarAlpha }
                }
            }
        }
    }
}

/**
 * Секунды — отдельная функция со своим State: тикает раз в секунду только этот Text,
 * день недели, дата и время не перекомпоновываются. Цифры моноширинные (tnum) и ширина
 * блока зафиксирована по «00», поэтому смена цифр не сдвигает время.
 * Когда секунды выключены, эта функция не вызывается вовсе — пробуждений раз в секунду нет.
 */
@Composable
private fun Seconds(size: TextUnit, active: Boolean) {
    var sec by remember { mutableIntStateOf(((System.currentTimeMillis() / 1000) % 60).toInt()) }
    LaunchedEffect(active) {
        if (!active) return@LaunchedEffect
        while (true) {
            val ms = System.currentTimeMillis()
            sec = ((ms / 1000) % 60).toInt()
            delay(1000 - ms % 1000) // просыпаемся ровно на смене секунды
        }
    }
    val style = remember(size) {
        TextStyle(
            color = Glass.TextDim, fontFamily = Manrope, fontWeight = FontWeight.Light, fontSize = size,
            fontFeatureSettings = "tnum", shadow = clockShadow,
        )
    }
    val measurer = rememberTextMeasurer()
    val density = LocalDensity.current
    // Ширина «00» — считается один раз на размер, не каждую секунду.
    val w = remember(size, density) { with(density) { measurer.measure("00", style).size.width.toDp() } }
    Text(if (sec < 10) "0$sec" else sec.toString(), style = style, maxLines = 1, softWrap = false, modifier = Modifier.width(w))
}

@Composable
private fun ClockDigits(time: String, ampm: String?, seconds: Boolean, active: Boolean, timeSp: TextUnit) {
    Row {
        Text(
            time, color = Glass.Text, fontFamily = Manrope, fontWeight = FontWeight.Light,
            fontSize = timeSp, lineHeight = timeSp,
            style = TextStyle(shadow = clockShadow, fontFeatureSettings = "tnum"),
            maxLines = 1, softWrap = false,
            modifier = Modifier.alignByBaseline(),
        )
        if (seconds || ampm != null) {
            // Колонка справа: AM/PM над секундами; низ последней строки — по низу цифр времени.
            Column(Modifier.padding(start = with(LocalDensity.current) { timeSp.toDp() } * 0.06f).alignBy(LastBaseline)) {
                if (ampm != null) Text(
                    ampm, color = Glass.TextDim, fontFamily = Manrope, fontWeight = FontWeight.Medium,
                    fontSize = timeSp * AMPM_SCALE, letterSpacing = (timeSp.value * AMPM_SCALE * 0.08f).sp,
                    style = TextStyle(shadow = clockShadow),
                )
                if (seconds) Seconds(timeSp * SECONDS_SCALE, active)
            }
        }
    }
}
