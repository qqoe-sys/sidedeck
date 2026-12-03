package com.sidedeck.app.ui

import com.sidedeck.app.R
import androidx.compose.ui.res.stringResource
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.clickable
import androidx.compose.animation.animateColorAsState
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.tween
import androidx.compose.ui.graphics.drawscope.clipRect
import com.sidedeck.app.FrameRing
import kotlinx.coroutines.flow.StateFlow
import androidx.compose.foundation.layout.*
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
import androidx.compose.ui.unit.TextUnit
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.sidedeck.app.Connection
import com.sidedeck.app.GameInfo

/** Цвет FPS: бирюзовый от 60, янтарный 30–60, коралловый ниже 30. */
private fun fpsColor(v: Float?) = when {
    v == null || !v.isFinite() -> Glass.TextDim
    v >= 60 -> Color(0xFF87E1D2)
    v >= 30 -> Color(0xFFFFCE84)
    else -> Color(0xFFFF9B89)
}

/**
 * Наименьшая высота блока FPS (без учёта крупного системного шрифта): горизонталь — цифры и график в ряд.
 * 84 = отступы 6+6 + строка названия 18 + цифры 50 (36+14) = 80, плюс 4 запаса. Было 104 — на M21 в горизонтали
 * «Датчики» с FPS не помещались (см. SensorsMode).
 */
val FPS_PANEL_MIN_LANDSCAPE = 84.dp
/** В вертикали цифры сверху, график под ними. */
val FPS_PANEL_MIN_PORTRAIT = 240.dp

/**
 * Блок FPS для экрана «Датчики»: FPS, 1% и 0,1% low, время кадра и график за 5 секунд.
 * P99 / P99.9 — в окне по кнопке (i), чтобы не тратить высоту. Данные о кадрах присылает ПК
 * (ETW, MSI Afterburner или RivaTuner), пока телефон держит gameOn(true) — это делает SensorsMode.
 * landscape — цифры слева, график справа; иначе цифры сверху, график под ними.
 */
@Composable
fun FpsPanel(g: GameInfo, conn: Connection, landscape: Boolean, modifier: Modifier) {
    var showInfo by remember { mutableStateOf(false) } // пояснение про 1% low и P99
    if (showInfo && g.source == "etw") {
        val p99 = g.p1?.let { "%.0f".format(it) } ?: "—"
        val p999 = g.p01?.let { "%.0f".format(it) } ?: "—"
        AlertDialog(
            onDismissRequest = { showInfo = false },
            title = { Text(stringResource(R.string.sd_fps_info_title)) },
            text = {
                Text(
                    stringResource(R.string.sd_fps_info_body) +
                        stringResource(R.string.sd_fps_info_now, p99, p999),
                )
            },
            confirmButton = { TextButton(onClick = { showInfo = false }) { Text(stringResource(R.string.sd_understood)) } },
        )
    }
    // Порог «пика» на графике: вдвое дольше обычного кадра, но не меньше 12 мс.
    val spikeMs = maxOf(12f, 2f * (g.frameTime?.takeIf { it.isFinite() && it > 0f } ?: 16.7f))
    if (landscape) {
        Row(modifier, horizontalArrangement = Arrangement.spacedBy(12.dp)) {
            FpsNumbers(g, { showInfo = true }, compact = true, Modifier.weight(1.25f).fillMaxHeight())
            FrameGraph(conn.frames, conn.frameTick, spikeMs, Modifier.weight(1f).fillMaxHeight())
        }
    } else {
        Column(modifier, verticalArrangement = Arrangement.spacedBy(12.dp)) {
            FpsNumbers(g, { showInfo = true }, compact = false, Modifier.fillMaxWidth())
            FrameGraph(conn.frames, conn.frameTick, spikeMs, Modifier.weight(1f).fillMaxWidth())
        }
    }
}

/**
 * Цифры: строка с названием игры и кнопкой (i), под ней FPS, 1% low, 0.1% low и время кадра в один ряд.
 * compact (горизонталь) — строка названия низкая (18 dp вместо 32) и отступы меньше: экономим высоту,
 * чтобы на M21 в горизонтали под блоком FPS поместились карточки и полоса ОЗУ без прокрутки.
 */
@Composable
private fun FpsNumbers(g: GameInfo, onInfo: () -> Unit, compact: Boolean, modifier: Modifier) {
    val fpsTint by animateColorAsState(fpsColor(g.fps), tween(350), label = "fpsColor")
    // Откуда цифры — дописываем к названию игры, чтобы не занимать отдельную строку
    val source = when (g.source) {
        "afterburner" -> " · MSI Afterburner"
        "rtss" -> stringResource(R.string.sd_rivatuner_unavailable)
        else -> ""
    }
    BoxWithConstraints(modifier.glass(fill = Color(0xFF161F29)).padding(horizontal = 12.dp, vertical = if (compact) 6.dp else 8.dp)) {
        val narrow = maxWidth < 330.dp // узкая вертикаль: цифры чуть мельче, чтобы «16.7 мс» не обрезалось
        val value: TextUnit = if (narrow) 18.sp else 20.sp
        // По центру по высоте: в горизонтали блок выше своих цифр (вровень с графиком)
        Column(Modifier.fillMaxWidth().align(Alignment.CenterStart)) {
            Row(Modifier.heightIn(min = if (compact) 18.dp else 32.dp), verticalAlignment = Alignment.CenterVertically) {
                AppIcon("mode_game", Icons.Rounded.SportsEsports, 16.dp, fpsTint)
                Text(
                    (g.game ?: stringResource(R.string.sd_game)) + source, color = Glass.TextDim, fontSize = 12.sp, lineHeight = 16.sp, maxLines = 1,
                    overflow = TextOverflow.Ellipsis, modifier = Modifier.weight(1f).padding(start = 6.dp),
                )
                if (g.source == "etw") {
                    if (compact) {
                        // Низкая кнопка: IconButton сам растягивается до 48 dp и съел бы сэкономленную высоту.
                        // Ширина 40 dp — чтобы всё же было удобно попасть пальцем.
                        Box(
                            Modifier.size(width = 40.dp, height = 18.dp).clickable(onClick = onInfo),
                            contentAlignment = Alignment.Center,
                        ) {
                            Icon(Icons.Rounded.Info, contentDescription = stringResource(R.string.sd_fps_info_desc), tint = Glass.TextDim, modifier = Modifier.size(16.dp))
                        }
                    } else IconButton(onClick = onInfo, modifier = Modifier.size(32.dp)) {
                        Icon(Icons.Rounded.Info, contentDescription = stringResource(R.string.sd_fps_info_desc), tint = Glass.TextDim, modifier = Modifier.size(16.dp))
                    }
                }
            }
            Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(10.dp), verticalAlignment = Alignment.Bottom) {
                Column(Modifier.weight(1.2f)) {
                    Text(
                        g.fps?.let { "%.0f".format(it) } ?: "—",
                        color = fpsTint, fontFamily = Manrope, fontSize = if (narrow) 30.sp else 34.sp,
                        lineHeight = if (narrow) 32.sp else 36.sp, fontWeight = FontWeight.Light,
                        style = LocalTextStyle.current.copy(fontFeatureSettings = "tnum"), maxLines = 1, softWrap = false,
                    )
                    Text("FPS", color = Glass.TextDim, fontSize = 11.sp, lineHeight = 14.sp)
                }
                Metric("1% low", g.low1?.let { "%.0f".format(it) }, fpsColor(g.low1), value, Modifier.weight(1f))
                Metric("0.1% low", g.low01?.let { "%.0f".format(it) }, fpsColor(g.low01), value, Modifier.weight(1f))
                Metric(stringResource(R.string.sd_frame), g.frameTime?.let { frameTimeText(it) }, Glass.Text, value, Modifier.weight(1.15f))
            }
        }
    }
}

@Composable
private fun Metric(label: String, value: String?, color: Color, size: TextUnit, modifier: Modifier) {
    Column(modifier) {
        Text(label, color = Glass.TextDim, fontSize = 11.sp, lineHeight = 14.sp, maxLines = 1, softWrap = false)
        Text(
            value ?: "—", color = if (value == null) Glass.TextDim else color, fontSize = size,
            lineHeight = 24.sp, fontWeight = FontWeight.SemiBold, maxLines = 1, softWrap = false,
            overflow = TextOverflow.Ellipsis, // в узкой колонке лучше «…», чем молча обрезанная цифра
        )
    }
}

/** Время кадра для подписи: от 100 мс без десятых («120 мс», а не «120.5 мс») — так влезает в узкую колонку. */
@Composable
private fun frameTimeText(ms: Float): String = if (ms >= 100f) stringResource(R.string.sd_frame_ms_whole, ms) else stringResource(R.string.sd_frame_ms_fraction, ms)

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
private fun FrameGraph(ring: FrameRing, ticks: StateFlow<Long>, spikeMs: Float, modifier: Modifier) {
    val tick by ticks.collectAsState() // перерисовка подписи на каждую пачку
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
    // Просыпаемся на каждой новой пачке (tick); без данных цикла нет вовсе.
    LaunchedEffect(tick, hasData) {
        if (!hasData) return@LaunchedEffect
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

    Column(modifier.glass(fill = Color(0xFF131C24)).padding(horizontal = 12.dp, vertical = 8.dp)) {
        Row {
            Text(stringResource(R.string.sd_frame_time), color = Glass.TextDim, fontSize = 12.sp, lineHeight = 16.sp, modifier = Modifier.weight(1f), maxLines = 1)
            if (hasData) Text(stringResource(R.string.sd_max_ms, maxMs), color = Glass.TextDim, fontSize = 11.sp, lineHeight = 16.sp, maxLines = 1)
        }
        Canvas(Modifier.weight(1f).fillMaxWidth().padding(vertical = 4.dp)) {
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
        if (hasData) Text(stringResource(R.string.sd_spikes_ms, spikeMs), color = spikeColor, fontSize = 11.sp, lineHeight = 13.sp, maxLines = 1)
    }
}
