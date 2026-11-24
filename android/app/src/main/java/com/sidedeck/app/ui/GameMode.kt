package com.sidedeck.app.ui

import androidx.compose.foundation.Canvas
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.animation.animateColorAsState
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.tween
import androidx.compose.ui.graphics.drawscope.clipRect
import androidx.compose.ui.platform.LocalDensity
import com.sidedeck.app.FrameRing
import kotlinx.coroutines.flow.StateFlow
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.rounded.SportsEsports
import androidx.compose.material.icons.rounded.Info
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.LocalTextStyle
import androidx.compose.material3.TextButton
import androidx.compose.material3.Text
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.PathEffect
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.sidedeck.app.Connection
import com.sidedeck.app.LinkState
import com.sidedeck.app.UiState

/** Цвет FPS: бирюзовый от 60, янтарный 30–60, коралловый ниже 30. */
private fun fpsColor(v: Float?) = when {
    v == null || !v.isFinite() -> Glass.TextDim
    v >= 60 -> Color(0xFF87E1D2)
    v >= 30 -> Color(0xFFFFCE84)
    else -> Color(0xFFFF9B89)
}

/**
 * Игровой монитор: FPS, 1% и 0,1% low, время кадра с графиком за 5 секунд, температуры и нагрузка.
 * Данные о кадрах приходят от ETW, MSI Afterburner или RivaTuner. Температуры берём и из датчиков SideDeck.
 */
@Composable
fun GameMode(state: UiState, conn: Connection) {
    // Просим ПК присылать игровые данные, пока этот экран открыт (и заново — после переподключения).
    // Только пока связь есть и приложение на виду (иначе ПК слал бы данные при погашенном экране).
    val on = rememberStreamOn(state.link)
    DisposableEffect(on) {
        if (on) conn.gameOn(true)
        onDispose { conn.gameOn(false) }
    }
    val g = state.game
    val s = state.sensors
    var showInfo by remember { mutableStateOf(false) } // пояснение про 1% low и P99

    val fpsTint by animateColorAsState(fpsColor(g.fps), tween(350), label = "fpsColor")
    if (showInfo && g.source == "etw") {
        AlertDialog(
            onDismissRequest = { showInfo = false },
            title = { Text("Как читать 1% low") },
            text = { Text("1% low — средний FPS худшего 1% кадров за 30 с. P99 — FPS на границе этого 1%.") },
            confirmButton = { TextButton(onClick = { showInfo = false }) { Text("Понятно") } },
        )
    }

    BoxWithConstraints(Modifier.fillMaxSize().padding(start = 16.dp, end = 16.dp, top = 65.dp, bottom = 12.dp)) {
        val landscape = maxWidth > maxHeight
        val fontScale = LocalDensity.current.fontScale.coerceAtLeast(1f)
        val compact = landscape && (maxWidth < 600.dp * fontScale || maxHeight < 235.dp * fontScale)
        val oneHardwareRow = maxWidth >= 700.dp * fontScale
        val minPageHeight = when {
            !landscape -> 445.dp
            oneHardwareRow -> 235.dp
            else -> 325.dp
        }
        val scrollPage = maxHeight < minPageHeight * fontScale
        val scrollPanelsHeight = (if (landscape) 170.dp else 350.dp) * fontScale
        val fpsBlock = @Composable { mod: Modifier ->
            val scrolling = if (landscape) Modifier.verticalScroll(rememberScrollState()) else Modifier
            Column(
                mod.glass(fill = Color(0xFF161F29)).then(scrolling).padding(if (compact) 10.dp else 14.dp),
                verticalArrangement = Arrangement.Center,
            ) {
                Row(verticalAlignment = Alignment.CenterVertically) {
                    AppIcon("mode_game", Icons.Rounded.SportsEsports, 17.dp, fpsTint)
                    Text(
                        g.game ?: "Игра не запущена", color = Glass.TextDim, fontSize = 12.sp, maxLines = 1,
                        overflow = TextOverflow.Ellipsis, modifier = Modifier.weight(1f).padding(start = 6.dp),
                    )
                    if (g.source == "etw") IconButton(
                        onClick = { showInfo = true }, modifier = Modifier.size(44.dp),
                    ) { Icon(Icons.Rounded.Info, contentDescription = "Что означает 1% low", tint = Glass.TextDim, modifier = Modifier.size(18.dp)) }
                }
                Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(12.dp), verticalAlignment = Alignment.CenterVertically) {
                    Column(Modifier.weight(1f)) {
                        Text(
                            g.fps?.let { "%.0f".format(it) } ?: "—",
                            color = fpsTint, fontFamily = Manrope, fontSize = if (compact) 32.sp else 62.sp,
                            lineHeight = if (compact) 34.sp else 64.sp, fontWeight = FontWeight.Light,
                            style = LocalTextStyle.current.copy(fontFeatureSettings = "tnum"), maxLines = 1, softWrap = false,
                        )
                        Text("FPS", color = Glass.TextDim, fontSize = 12.sp, lineHeight = 14.sp)
                    }
                    Metric("1% low", g.low1?.let { "%.0f".format(it) }, fpsColor(g.low1), g.p1?.let { "P99 %.0f".format(it) })
                }
                Spacer(Modifier.height(6.dp))
                Row(horizontalArrangement = Arrangement.spacedBy(14.dp)) {
                    Metric("0.1% low", g.low01?.let { "%.0f".format(it) }, fpsColor(g.low01), g.p01?.let { "P99.9 %.0f".format(it) })
                    Metric("Кадр", g.frameTime?.let { "%.1f мс".format(it) }, Glass.Text, null)
                }
                if (g.source == "afterburner") Text("По данным MSI Afterburner", color = Glass.TextDim, fontSize = 11.sp)
                if (g.source == "rtss") Text("RivaTuner · без 1% low", color = Glass.TextDim, fontSize = 11.sp)
            }
        }
        // Пока данных о кадрах нет, на месте графика — подсказка, откуда их взять.
        val hint = when {
            g.source == "none" -> "Счётчик FPS работает, когда SideDeck на компьютере запущен от имени администратора."
            g.fps == null -> "Запустите игру — FPS и график появятся, когда она начнёт выводить кадры.\nПоддерживаются игры на DirectX 9–12; Vulkan и OpenGL пока нет."
            else -> null
        }
        val spikeMs = maxOf(12f, 2f * (g.frameTime?.takeIf { it.isFinite() && it > 0f } ?: 16.7f))
        val graph = @Composable { mod: Modifier -> FrameGraph(conn.frames, conn.frameTick, hint, spikeMs, mod) }
        val stats = @Composable { mod: Modifier ->
            // Температуры: из Afterburner, если он их отдаёт, иначе — из датчиков SideDeck.
            val cpuT = g.cpuTemp ?: s.cpuTemp
            val gpuT = g.gpuTemp ?: s.gpuTemp
            val ram = g.ramUsed?.let { "%.1f ГБ".format(it / 1024) } ?: s.ramUsed?.let { "%.1f ГБ".format(it) }
            val vram = g.vramUsed?.let { "%.1f ГБ".format(it / 1024) } ?: s.vramUsed?.let { "%.1f ГБ".format(it / 1024) }
            val cpu = @Composable { m: Modifier ->
                Chip("CPU", fmt(cpuT, "°"), tempColor(cpuT), m,
                    fmt(g.cpuLoad ?: s.cpuLoad, "%"), fmt(s.cpuClock, " МГц"))
            }
            val gpu = @Composable { m: Modifier ->
                Chip("GPU", fmt(gpuT, "°"), tempColor(gpuT), m,
                    fmt(g.gpuLoad ?: s.gpuLoad, "%"), fmt(g.gpuClock ?: s.gpuClock, " МГц"))
            }
            val extra = @Composable { m: Modifier ->
                Row(m, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    Chip("Мощность GPU", fmt(g.gpuPower ?: s.gpuPower, " Вт"), Glass.Text, Modifier.weight(1.2f))
                    Chip("ОЗУ", ram ?: "—", Glass.Text, Modifier.weight(1f))
                    Chip("VRAM", vram ?: "—", Glass.Text, Modifier.weight(1f))
                }
            }
            if (oneHardwareRow) Row(mod, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                cpu(Modifier.weight(1.25f))
                gpu(Modifier.weight(1.25f))
                extra(Modifier.weight(3.4f))
            } else Column(mod, verticalArrangement = Arrangement.spacedBy(8.dp)) {
                Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    cpu(Modifier.weight(1f))
                    gpu(Modifier.weight(1f))
                }
                extra(Modifier.fillMaxWidth())
            }
        }

        val panels = @Composable { modifier: Modifier ->
            if (landscape) {
                Row(modifier, horizontalArrangement = Arrangement.spacedBy(12.dp)) {
                    fpsBlock(Modifier.weight(0.85f).fillMaxHeight())
                    graph(Modifier.weight(1.65f).fillMaxHeight())
                }
            } else {
                Column(modifier, verticalArrangement = Arrangement.spacedBy(12.dp)) {
                    fpsBlock(Modifier.fillMaxWidth())
                    graph(Modifier.weight(1f).fillMaxWidth())
                }
            }
        }
        if (scrollPage) {
            // В низком окне и при крупном системном шрифте показываем датчики первыми,
            // затем весь график и FPS в прокручиваемой области.
            Column(Modifier.fillMaxSize().verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(12.dp)) {
                stats(Modifier.fillMaxWidth())
                panels(Modifier.fillMaxWidth().height(scrollPanelsHeight))
            }
        } else {
            Column(Modifier.fillMaxSize(), verticalArrangement = Arrangement.spacedBy(12.dp)) {
                panels(Modifier.weight(1f).fillMaxWidth())
                stats(Modifier.fillMaxWidth())
            }
        }
    }
}

@Composable
private fun Metric(label: String, value: String?, color: Color, sub: String?) {
    Column {
        Text(label, color = Glass.TextDim, fontSize = 12.sp)
        Text(value ?: "—", color = if (value == null) Glass.TextDim else color, fontSize = 22.sp, fontWeight = FontWeight.SemiBold)
        if (sub != null) Text(sub, color = Glass.TextFaint, fontSize = 11.sp)
    }
}

@OptIn(ExperimentalLayoutApi::class)
@Composable
private fun Chip(label: String, main: String, color: Color, modifier: Modifier, vararg details: String) {
    Column(
        modifier.defaultMinSize(minHeight = 60.dp).glass(RoundedCornerShape(20.dp)).padding(horizontal = 10.dp, vertical = 6.dp),
        verticalArrangement = Arrangement.Center,
    ) {
        Text(label, color = Glass.TextDim, fontSize = 11.sp, lineHeight = 14.sp)
        Text(main, color = color, fontSize = 19.sp, fontWeight = FontWeight.SemiBold, lineHeight = 24.sp)
        if (details.isNotEmpty()) {
            FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                details.forEach { value ->
                    Text(value, color = Glass.TextDim, fontSize = 12.sp, lineHeight = 16.sp)
                }
            }
        }
    }
}

// Шаг сетки графика: 1 точка = 1/60 с
private const val BIN_NANOS = 16_666_667f

/** Кэш градиента заливки: пересоздаём только при смене высоты холста, а не на каждый кадр. */
private class FillCache { var h = -1f; var brush: Brush? = null }

/**
 * График времени кадра за 5 с (300 точек по 1/60 с). Чем ниже линия, тем быстрее; пики вверх — фризы/статтеры.
 * Пунктиры — 60 и 144 FPS (16,7 и 6,9 мс).
 * Перерисовывается каждый кадр экрана (withFrameNanos), пока идут свежие данные (иначе замирает): пачки точек приходят 20 раз в секунду,
 * а между пачками график плавно едет влево на время, прошедшее с прихода пачки (не больше 3 точек).
 * Пока composable не в композиции — цикл кадров не работает. Path и кисть переиспользуются, в кадре нет аллокаций.
 */
@Composable
private fun FrameGraph(ring: FrameRing, ticks: StateFlow<Long>, hint: String?, spikeMs: Float, modifier: Modifier) {
    val tick by ticks.collectAsState() // перерисовка подписи и подсказки на каждую пачку
    // Максимум окна для подписи и верха шкалы; пересчёт только на новой пачке
    val maxMs = remember(tick) {
        var mx = 0f
        for (i in 0 until ring.count) mx = maxOf(mx, ring.get(i))
        mx
    }
    val hasData = remember(tick) { ring.count >= 2 }
    val topAnim = animateFloatAsState(maxOf(20f, maxMs * 1.2f), label = "graphTop") // верх шкалы меняется плавно
    // Время текущего кадра экрана: читается только внутри рисования, поэтому перерисовка идёт без рекомпозиции
    val frameNow = remember { mutableLongStateOf(0L) }
    // Кадры нужны, только пока идут свежие пачки (сдвиг ограничен 3 точками = 50 мс; берём запас 100 мс).
    // Просыпаемся на каждой новой пачке (tick); при подсказке без данных цикла нет вовсе.
    LaunchedEffect(tick, hasData) {
        if (hint != null && !hasData) return@LaunchedEffect
        while (System.nanoTime() - ring.lastPushNanos < 100_000_000L) withFrameNanos { frameNow.longValue = it }
        withFrameNanos { frameNow.longValue = it } // последний кадр: график замирает на предельном сдвиге
    }
    val line = remember { Path() }
    val fill = remember { Path() }
    val spikes = remember { Path() }
    val dash = remember { PathEffect.dashPathEffect(floatArrayOf(10f, 10f)) }
    val cache = remember { FillCache() }
    val lineColor = Color(0xFF87E1D2)
    val spikeColor = Color(0xFFFF9B89)
    val guide = Color.White.copy(0.18f)

    Column(modifier.glass(fill = Color(0xFF131C24)).padding(12.dp)) {
        Row {
            Text("Время кадра", color = Glass.TextDim, fontSize = 13.sp, modifier = Modifier.weight(1f))
            if (hasData) Text("макс. %.1f мс".format(maxMs), color = Glass.TextDim, fontSize = 12.sp)
        }
        if (hint != null && !hasData) {
            Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) {
                Text(hint, color = Glass.TextDim, fontSize = 14.sp, textAlign = androidx.compose.ui.text.style.TextAlign.Center, modifier = Modifier.padding(16.dp))
            }
            return@Column
        }
        Canvas(Modifier.weight(1f).fillMaxWidth().padding(vertical = 5.dp)) {
            frameNow.longValue // подписка на кадры: при каждом кадре экрана рисуем заново
            val n = ring.count
            if (n < 2) return@Canvas
            val top = topAnim.value
            val h = size.height
            val step = size.width / (ring.capacity - 1)
            // Сдвиг влево: сколько 1/60 с прошло с пачки, но не больше 3 точек
            val elapsed = (System.nanoTime() - ring.lastPushNanos) / BIN_NANOS
            val shift = minOf(3f, maxOf(0f, elapsed)) * step
            // y в пикселях: ms=0 — низ, ms=top — верх
            if (16.7f < top) { val y = h * (1f - 16.7f / top); drawLine(guide, Offset(0f, y), Offset(size.width, y), 2f, pathEffect = dash) }
            if (6.9f < top) { val y = h * (1f - 6.9f / top); drawLine(guide, Offset(0f, y), Offset(size.width, y), 2f, pathEffect = dash) }
            line.rewind(); fill.rewind(); spikes.rewind()
            var first = true
            var xFirst = 0f
            var xLast = 0f
            for (i in 0 until n) {
                val x = size.width - step * (n - 1 - i) - shift
                if (x < -step) continue // левее экрана — не рисуем
                val sample = ring.get(i)
                val y = h * (1f - (sample / top).coerceIn(0f, 1f))
                if (sample >= spikeMs) {
                    spikes.moveTo(x, y)
                    spikes.lineTo(x, (y + 7.dp.toPx()).coerceAtMost(h))
                }
                if (first) { line.moveTo(x, y); fill.moveTo(x, h); fill.lineTo(x, y); xFirst = x; first = false }
                else { line.lineTo(x, y); fill.lineTo(x, y) }
                xLast = x
            }
            if (first) return@Canvas
            fill.lineTo(xLast, h); fill.lineTo(xFirst, h); fill.close()
            if (cache.h != h || cache.brush == null) {
                cache.h = h
                cache.brush = Brush.verticalGradient(listOf(lineColor.copy(0.35f), Color.Transparent), startY = 0f, endY = h)
            }
            clipRect {
                drawPath(fill, cache.brush!!)
                drawPath(line, lineColor, style = Stroke(1.7.dp.toPx(), cap = StrokeCap.Round))
                drawPath(spikes, spikeColor, style = Stroke(2.4.dp.toPx(), cap = StrokeCap.Round))
            }
        }
        if (hasData) Text("Пики ≥ %.0f мс".format(spikeMs), color = spikeColor, fontSize = 11.sp)
    }
}
