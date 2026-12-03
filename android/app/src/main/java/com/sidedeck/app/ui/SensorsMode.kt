package com.sidedeck.app.ui

import android.os.SystemClock
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.animateColorAsState
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.tween
import androidx.compose.animation.expandVertically
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.shrinkVertically
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.ui.platform.LocalDensity
import com.sidedeck.app.Connection
import com.sidedeck.app.UiState
import com.sidedeck.app.fpsVisible
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.rounded.DeveloperBoard
import androidx.compose.material.icons.rounded.Memory
import androidx.compose.material.icons.rounded.Storage
import androidx.compose.material3.Text
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.drawWithCache
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.compose.LocalLifecycleOwner
import androidx.lifecycle.compose.currentStateAsState
import com.sidedeck.app.Sensors
import kotlinx.coroutines.delay

/** Цвет по температуре: зелёный → жёлтый → оранжевый → красный. */
fun tempColor(t: Float?) = when {
    t == null || !t.isFinite() -> Color(0xFF94A3B8)
    t < 60 -> Color(0xFF4ADE80)
    t < 75 -> Color(0xFFFACC15)
    t < 85 -> Color(0xFFFB923C)
    else -> Color(0xFFF87171)
}

fun fmt(v: Float?, unit: String, digits: Int = 0) =
    if (v == null || !v.isFinite()) "—" else "%.${digits}f".format(v) + unit

// Наименьшая высота карточек «Процессор»/«Видеокарта», при которой у видеокарты влезают все 4 строки
private val CARDS_MIN_LANDSCAPE = 126.dp
private val CARDS_MIN_PORTRAIT = 126.dp * 2 + 12.dp // в вертикали карточки друг под другом
private val RAM_BAR_HEIGHT = 40.dp // полоса ОЗУ: отступы 10+10 + строка 20 (высота строки задана в RamBar явно)
// Сколько максимум отдать блоку FPS, если места с запасом (остальное — карточкам датчиков)
private val FPS_PANEL_MAX_LANDSCAPE = 180.dp
private val FPS_PANEL_MAX_PORTRAIT = 320.dp

/**
 * «Датчики»: карточки процессора и видеокарты, полоса ОЗУ, а сверху — блок FPS, когда на ПК идёт игра
 * (или любая программа выводит кадры). Блок появляется и прячется сам, плавно.
 */
@Composable
fun SensorsMode(state: UiState, conn: Connection) {
    // Просим ПК считать FPS, пока экран открыт и виден (и заново — после переподключения).
    // Уход с экрана, обрыв связи или сворачивание → gameOn(false): ПК не считает FPS впустую.
    val on = rememberStreamOn(state.link)
    DisposableEffect(on) {
        if (on) conn.gameOn(true)
        onDispose { conn.gameOn(false) }
    }
    val g = state.game
    val hasFps = g.fps != null
    // Когда FPS был в последний раз. Обычный массив, а не состояние: его смена не должна перерисовывать экран.
    val lastFpsAt = remember { longArrayOf(0L) }
    SideEffect { if (hasFps) lastFpsAt[0] = SystemClock.elapsedRealtime() }
    // «Держим» блок ещё FPS_HIDE_MS после пропажи FPS, чтобы Alt+Tab не мигал им.
    // Таймер (раз в 500 мс) работает только эти несколько секунд, пока блок ещё виден.
    var holding by remember { mutableStateOf(false) }
    LaunchedEffect(hasFps) {
        if (hasFps) {
            holding = true
            return@LaunchedEffect
        }
        while (fpsVisible(false, lastFpsAt[0], SystemClock.elapsedRealtime())) delay(500)
        holding = false
    }
    val showFps = hasFps || holding

    val s = state.sensors
    val history = rememberLoadHistory(s)
    val cpuTrace = remember(history) { history.map { it.cpu } }
    val gpuTrace = remember(history) { history.map { it.gpu } }
    val scrollState = rememberScrollState()
    BoxWithConstraints(Modifier.fillMaxSize().padding(start = 16.dp, end = 16.dp, top = 70.dp, bottom = 16.dp)) {
        val landscape = maxWidth > maxHeight
        // Делим высоту: при крупном системном шрифте всё выше — учитываем его.
        val fs = LocalDensity.current.fontScale.coerceAtLeast(1f)
        // В горизонтали зазоры чуть меньше (10 вместо 12): вместе с низким блоком FPS это даёт M21 место без прокрутки.
        // M21 горизонталь, шрифт 1.0: высота 360 − 70 − 16 = 274; нужно FPS 84 + 10 + карточки 126 + 10 + ОЗУ 40 = 270.
        val gap = if (landscape) 10.dp else 12.dp
        val fpsMin = (if (landscape) FPS_PANEL_MIN_LANDSCAPE else FPS_PANEL_MIN_PORTRAIT) * fs
        val fpsMax = (if (landscape) FPS_PANEL_MAX_LANDSCAPE else FPS_PANEL_MAX_PORTRAIT) * fs
        val cardsMin = (if (landscape) CARDS_MIN_LANDSCAPE else CARDS_MIN_PORTRAIT) * fs
        val spare = maxHeight - fpsMin - cardsMin - RAM_BAR_HEIGHT * fs - gap * 2
        // Не влезает (крупный системный шрифт, очень низкий экран) — страница прокручивается, блоки в наименьшей высоте.
        val scroll = showFps && spare < 0.dp
        // Запас высоты делим пополам между FPS и карточками (FPS — не выше fpsMax)
        val fpsHeight = if (spare > 0.dp) minOf(fpsMin + spare * 0.5f, maxOf(fpsMin, fpsMax)) else fpsMin
        val cpu: @Composable (Modifier) -> Unit = { m ->
            HwCard(m, "Процессор", "cpu", Icons.Rounded.Memory, s.cpuName, s.cpuTemp, s.cpuLoad, listOf(
                "Частота" to fmt(s.cpuClock, " МГц"), "Мощность" to fmt(s.cpuPower, " Вт"),
            ), cpuTrace, Color(0xFFF4B46C))
        }
        val gpu: @Composable (Modifier) -> Unit = { m ->
            HwCard(m, "Видеокарта", "gpu", Icons.Rounded.DeveloperBoard, s.gpuName, s.gpuTemp, s.gpuLoad, listOf(
                "Hot Spot" to fmt(s.gpuHotspot, " °C"), "Частота" to fmt(s.gpuClock, " МГц"),
                "Мощность" to fmt(s.gpuPower, " Вт"),
                "Видеопамять" to if (s.vramUsed != null && s.vramTotal != null) "%.1f / %.0f ГБ".format(s.vramUsed / 1024, s.vramTotal / 1024) else fmt(s.vramUsed?.div(1024), " ГБ", 1),
            ), gpuTrace, Color(0xFF8CB8F8))
        }
        // Одно и то же дерево при прокрутке и без неё (меняются только модификаторы) — анимация блока FPS не обрывается.
        Column(
            Modifier.fillMaxSize().then(if (scroll) Modifier.verticalScroll(scrollState) else Modifier),
            verticalArrangement = Arrangement.spacedBy(gap),
        ) {
            AnimatedVisibility(
                visible = showFps,
                enter = fadeIn(tween(300)) + expandVertically(tween(300)),
                exit = fadeOut(tween(300)) + shrinkVertically(tween(300)),
            ) {
                FpsPanel(g, conn, landscape, Modifier.fillMaxWidth().height(fpsHeight))
            }
            // В прокрутке weight нельзя — там карточкам задаём наименьшую высоту
            val cardsMod = if (scroll) Modifier.fillMaxWidth().height(cardsMin) else Modifier.fillMaxWidth().weight(1f)
            if (landscape) Row(cardsMod, horizontalArrangement = Arrangement.spacedBy(gap)) {
                cpu(Modifier.weight(1f).fillMaxHeight()); gpu(Modifier.weight(1f).fillMaxHeight())
            } else Column(cardsMod, verticalArrangement = Arrangement.spacedBy(gap)) {
                cpu(Modifier.weight(1f).fillMaxWidth()); gpu(Modifier.weight(1f).fillMaxWidth())
            }
            RamBar(s.ramUsed, s.ramTotal)
        }
    }
}

/** Полоса ОЗУ во всю ширину: занято / всего. */
@Composable
private fun RamBar(used: Float?, total: Float?) {
    val frac by animateFloatAsState(if (used != null && total != null && used.isFinite() && total.isFinite() && total > 0) (used / total).coerceIn(0f, 1f) else 0f, label = "ram")
    Row(Modifier.fillMaxWidth().glass(CircleShape).padding(horizontal = 18.dp, vertical = 10.dp), verticalAlignment = Alignment.CenterVertically) {
        AppIcon("ram", Icons.Rounded.Storage, 20.dp, Glass.TextDim)
        Text("ОЗУ", color = Glass.TextDim, fontSize = 14.sp, lineHeight = 20.sp, modifier = Modifier.padding(start = 8.dp, end = 12.dp))
        Canvas(Modifier.weight(1f).height(8.dp)) {
            drawRoundRect(Color.White.copy(0.12f), cornerRadius = androidx.compose.ui.geometry.CornerRadius(size.height / 2))
            drawRoundRect(
                Brush.horizontalGradient(listOf(Color(0xFF818CF8), Color(0xFFF472B6))),
                size = size.copy(width = size.width * frac), cornerRadius = androidx.compose.ui.geometry.CornerRadius(size.height / 2),
            )
        }
        Text(
            if (used != null && total != null) "%.1f / %.0f ГБ".format(used, total) else "—",
            color = Glass.Text, fontSize = 14.sp, lineHeight = 20.sp, fontWeight = FontWeight.SemiBold, modifier = Modifier.padding(start = 12.dp),
        )
    }
}

private const val LOAD_HISTORY_SIZE = 32
private data class LoadPoint(val cpu: Float?, val gpu: Float?)

@Composable
private fun rememberLoadHistory(sensors: Sensors): List<LoadPoint> {
    val latest by rememberUpdatedState(LoadPoint(sensors.cpuLoad, sensors.gpuLoad))
    val lifecycle by LocalLifecycleOwner.current.lifecycle.currentStateAsState()
    val active = lifecycle.isAtLeast(Lifecycle.State.STARTED)
    var history by remember { mutableStateOf(emptyList<LoadPoint>()) }

    LaunchedEffect(active) {
        if (!active) return@LaunchedEffect
        if (history.isNotEmpty()) history = (history + LoadPoint(null, null)).takeLast(LOAD_HISTORY_SIZE)
        while (true) {
            history = (history + latest).takeLast(LOAD_HISTORY_SIZE)
            delay(1_000)
        }
    }
    return history
}

@Composable
private fun HwCard(
    modifier: Modifier, title: String, icon: String, vector: ImageVector, name: String?,
    temp: Float?, load: Float?, rows: List<Pair<String, String>>, trace: List<Float?>, traceColor: Color,
) {
    val temperature = temp?.takeIf { it.isFinite() }
    val color = animateColorAsState(tempColor(temperature), tween(450), label = "temperatureColor")
    val fill = animateFloatAsState(((temperature ?: 0f) / 100f).coerceIn(0f, 1f), tween(450), label = "temperatureFill")

    BoxWithConstraints(modifier.glass().padding(horizontal = 14.dp, vertical = 12.dp)) {
        val compact = maxHeight < 115.dp
        val smallDigits = compact || maxWidth < 320.dp
        val showGraph = maxHeight >= 83.dp
        Row(Modifier.fillMaxSize(), verticalAlignment = Alignment.CenterVertically) {
            Column(
                Modifier.weight(0.43f).padding(end = 12.dp),
                verticalArrangement = Arrangement.spacedBy(if (compact) 3.dp else 6.dp),
            ) {
                Text(
                    fmt(temperature, "°"), color = Glass.Text, fontFamily = Manrope,
                    fontSize = if (smallDigits) 38.sp else 48.sp,
                    lineHeight = if (smallDigits) 40.sp else 50.sp,
                    fontWeight = FontWeight.Light, maxLines = 1, softWrap = false,
                )
                Canvas(Modifier.fillMaxWidth().height(3.dp)) {
                    val radius = CornerRadius(size.height / 2f)
                    drawRoundRect(Color.White.copy(alpha = 0.12f), cornerRadius = radius)
                    drawRoundRect(color.value, size = size.copy(width = size.width * fill.value), cornerRadius = radius)
                }
                Text("Нагрузка " + fmt(load, "%"), color = Glass.TextDim, fontSize = 12.sp, maxLines = 1)
                if (showGraph) LoadTrace(trace, traceColor, Modifier.fillMaxWidth().height(if (compact) 16.dp else 27.dp))
            }
            Column(Modifier.weight(0.57f)) {
                Row(verticalAlignment = Alignment.CenterVertically) {
                    AppIcon(icon, vector, 18.dp, traceColor)
                    Text(
                        title, color = Glass.Text, fontSize = if (compact) 15.sp else 17.sp,
                        fontWeight = FontWeight.SemiBold, maxLines = 1, overflow = TextOverflow.Ellipsis,
                        modifier = Modifier.padding(start = 6.dp),
                    )
                }
                if (!name.isNullOrBlank()) Text(
                    name, color = Glass.TextDim, fontSize = 11.sp, lineHeight = 13.sp,
                    maxLines = 1, overflow = TextOverflow.Ellipsis,
                )
                Spacer(Modifier.height(5.dp))
                rows.forEach { (label, value) ->
                    Row(Modifier.fillMaxWidth()) {
                        Text(
                            label, color = Glass.TextDim, fontSize = 12.sp, lineHeight = 15.sp,
                            modifier = Modifier.weight(1f).padding(end = 4.dp), maxLines = 1, overflow = TextOverflow.Ellipsis,
                        )
                        Text(value, color = Glass.Text, fontSize = 12.sp, lineHeight = 15.sp, maxLines = 1, softWrap = false)
                    }
                }
            }
        }
    }
}

@Composable
private fun LoadTrace(samples: List<Float?>, color: Color, modifier: Modifier) {
    Box(modifier.drawWithCache {
        val line = Path()
        val inset = 2.dp.toPx()
        val graphWidth = (size.width - inset * 2).coerceAtLeast(0f)
        val graphHeight = (size.height - inset * 2).coerceAtLeast(0f)
        val step = graphWidth / (LOAD_HISTORY_SIZE - 1)
        var previousValid = false
        var lastPoint: Offset? = null
        samples.forEachIndexed { index, sample ->
            if (sample == null || !sample.isFinite()) {
                previousValid = false
                lastPoint = null
            } else {
                val point = Offset(
                    inset + (LOAD_HISTORY_SIZE - samples.size + index) * step,
                    inset + graphHeight * (1f - sample.coerceIn(0f, 100f) / 100f),
                )
                if (previousValid) line.lineTo(point.x, point.y) else line.moveTo(point.x, point.y)
                previousValid = true
                lastPoint = point
            }
        }
        val stroke = Stroke(width = 1.5.dp.toPx(), cap = StrokeCap.Round)
        onDrawBehind {
            drawLine(color.copy(alpha = 0.22f), Offset(inset, size.height - inset), Offset(size.width - inset, size.height - inset))
            drawPath(line, color, style = stroke)
            lastPoint?.let { drawCircle(color, radius = inset, center = it) }
        }
    })
}
