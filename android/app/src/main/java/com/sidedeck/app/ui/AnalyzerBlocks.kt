package com.sidedeck.app.ui

import com.sidedeck.app.R
import androidx.compose.ui.res.stringResource
import android.os.SystemClock
import androidx.compose.foundation.layout.*
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.drawWithCache
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.FilterQuality
import androidx.compose.ui.graphics.LinearGradientShader
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.ShaderBrush
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.StrokeJoin
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.IntOffset
import androidx.compose.ui.unit.IntSize
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.sidedeck.app.beatPos
import com.sidedeck.app.holdBeatPos
import com.sidedeck.app.clipLampOn
import com.sidedeck.app.formatLufs
import com.sidedeck.app.lufsToUnit
import com.sidedeck.app.peakShown
import kotlin.math.roundToInt

// Блоки страницы «Анализатор» (AnalyzerPage.kt). Правило для всех холстов: свой слой (graphicsLayer),
// всё зависящее от размера и цвета — в drawWithCache, счётчик кадров читается только внутри onDrawBehind,
// в рисовании новых объектов не создаём.

private val ClipRed = Color(0xFFFF4D4D)   // лампа перегруза
private val Track = Color.White.copy(alpha = 0.10f) // пустая дорожка / негорящий сегмент

/** Подпись блока мелкими заглавными с разрядкой — как «СЕЙЧАС ИГРАЕТ» у плеера. */
@Composable
internal fun Caption(text: String, modifier: Modifier = Modifier) {
    Text(text, color = Glass.TextDim, fontSize = 11.sp, fontWeight = FontWeight.SemiBold, letterSpacing = 2.5.sp,
        maxLines = 1, overflow = TextOverflow.Ellipsis, modifier = modifier)
}

/** Подпись сверху (справа от неё — trailing), под ней холст на всю оставшуюся высоту блока. */
@Composable
private fun Block(title: String, modifier: Modifier, trailing: @Composable () -> Unit = {}, canvas: @Composable () -> Unit) {
    Column(modifier.fillMaxWidth()) {
        Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
            Caption(title, Modifier.weight(1f))
            trailing()
        }
        Spacer(Modifier.height(4.dp))
        Box(Modifier.fillMaxWidth().weight(1f)) { canvas() }
    }
}

// ---------- Стерео-спектр ----------

/** «СТЕРЕО-СПЕКТР»: 40 столбиков левого канала вверх от средней линии, правого — вниз (чуть бледнее). */
@Composable
internal fun SpectrumBlock(fs: AnalyzerFrameState, accent: Color, modifier: Modifier) {
    Block(stringResource(R.string.sd_stereo_spectrum), modifier, trailing = {
        Text("L ▲ · R ▼", color = Glass.TextFaint, fontSize = 11.sp, maxLines = 1)
    }) { StereoSpectrum(fs, accent, Modifier.fillMaxSize()) }
}

@Composable
private fun StereoSpectrum(fs: AnalyzerFrameState, accent: Color, modifier: Modifier) {
    val tick = fs.tick
    Spacer(
        modifier.graphicsLayer().drawWithCache {
            val w = size.width
            val mid = size.height / 2
            val step = w / BANDS
            val bw = step * 0.62f              // столбик и зазор — как у эквалайзера плеера
            val pad = (step - bw) / 2
            val radius = CornerRadius(bw / 2, bw / 2)
            val room = mid - 1f                // высота на каждый канал (1 px — зазор у линии)
            // L: ярче на кончике (сверху); R: зеркально, ярче внизу, но бледнее в целом.
            val up = ShaderBrush(LinearGradientShader(Offset(0f, 0f), Offset(0f, mid), listOf(accent, accent.copy(alpha = 0.35f))))
            val down = ShaderBrush(LinearGradientShader(Offset(0f, mid), Offset(0f, size.height), listOf(accent.copy(alpha = 0.25f), accent.copy(alpha = 0.7f))))
            val line = accent.copy(alpha = 0.35f)
            onDrawBehind {
                tick.intValue // подписка на кадры
                drawRect(line, Offset(0f, mid - 0.5f), Size(w, 1f))
                for (i in 0 until BANDS) {
                    val x = i * step + pad
                    val hu = maxOf(fs.curL[i] * room, 1.5f)
                    drawRoundRect(up, Offset(x, mid - 1f - hu), Size(bw, hu), radius)
                    val hd = maxOf(fs.curR[i] * room, 1.5f)
                    drawRoundRect(down, Offset(x, mid + 1f), Size(bw, hd), radius)
                }
            }
        },
    )
}

// ---------- Спектрограмма ----------

/** «СПЕКТРОГРАММА»: последние 8 с, новое справа, низ — низкие частоты. */
@Composable
internal fun SpectrogramBlock(fs: AnalyzerFrameState, modifier: Modifier) {
    Block(stringResource(R.string.sd_spectrogram), modifier) {
        Spacer(
            Modifier.fillMaxSize().graphicsLayer().drawWithCache {
                val w = size.width.roundToInt()
                val h = size.height.roundToInt()
                val bg = Color.White.copy(alpha = 0.04f)
                val cr = CornerRadius(6.dp.toPx(), 6.dp.toPx())
                onDrawBehind {
                    fs.spectroTick.intValue // подписка: новый столбец 20 раз/с
                    drawRoundRect(bg, cornerRadius = cr)
                    // Картинка — кольцо: от col до конца — старое (рисуем слева), от 0 до col — новое (справа).
                    val c = fs.col
                    val oldCols = SPECTRO_COLS - c
                    val x1 = oldCols * w / SPECTRO_COLS
                    drawImage(fs.image, IntOffset(c, 0), IntSize(oldCols, BANDS), IntOffset(0, 0), IntSize(x1, h),
                        filterQuality = FilterQuality.Low)
                    if (c > 0) drawImage(fs.image, IntOffset(0, 0), IntSize(c, BANDS), IntOffset(x1, 0), IntSize(w - x1, h),
                        filterQuality = FilterQuality.Low)
                }
            },
        )
    }
}

// ---------- Громкость ----------

/** «ГРОМКОСТЬ · 30 С»: график LUFS (−60…0) за 30 с с заливкой вниз, справа текущее число. */
@Composable
internal fun LoudnessBlock(fs: AnalyzerFrameState, accent: Color, modifier: Modifier) {
    Block(stringResource(R.string.sd_loudness_30), modifier, trailing = { LoudValue(fs) }) {
        Spacer(
            Modifier.fillMaxSize().graphicsLayer().drawWithCache {
                val w = size.width
                val h = size.height
                val cap = fs.history.capacity
                val dx = w / (cap - 1)
                val line = Path()   // переиспользуем: в кадре только reset()
                val fill = Path()
                val stroke = Stroke(width = 1.5.dp.toPx(), cap = StrokeCap.Round, join = StrokeJoin.Round)
                val grad = ShaderBrush(LinearGradientShader(Offset(0f, 0f), Offset(0f, h), listOf(accent.copy(alpha = 0.35f), accent.copy(alpha = 0f))))
                onDrawBehind {
                    fs.loudTick.intValue // подписка: новая точка 4 раза/с
                    line.reset(); fill.reset()
                    val hist = fs.history
                    val n = hist.size
                    val first = cap - n        // история прижата к правому краю (новое — справа)
                    var open = false           // идёт ли сейчас отрезок (NaN — тишина, разрыв)
                    var lastX = 0f
                    for (i in 0 until n) {
                        val v = hist[i]
                        val x = (first + i) * dx
                        if (v.isNaN()) {
                            if (open) { fill.lineTo(lastX, h); fill.close(); open = false }
                            continue
                        }
                        val y = h - 1f - lufsToUnit(v) * (h - 2f)
                        if (!open) { line.moveTo(x, y); fill.moveTo(x, h); fill.lineTo(x, y); open = true }
                        else { line.lineTo(x, y); fill.lineTo(x, y) }
                        lastX = x
                    }
                    if (open) { fill.lineTo(lastX, h); fill.close() }
                    drawPath(fill, grad)
                    drawPath(line, accent, style = stroke)
                }
            },
        )
    }
}

/** Текущее «−14,2 LUFS» — отдельная маленькая функция: 4 раза/с перекомпонуется только она. */
@Composable
private fun LoudValue(fs: AnalyzerFrameState) {
    Text(formatLufs(fs.loud.value), color = Glass.Text, fontSize = 13.sp, fontWeight = FontWeight.Medium, maxLines = 1,
        style = TextStyle(fontFeatureSettings = "tnum")) // цифры одной ширины — число не «дрожит»
}

// ---------- Темп ----------

/** «ТЕМП»: крупное число BPM, строка «по базе», 4 точки долей и полоса уверенности. */
@Composable
internal fun TempoBlock(fs: AnalyzerFrameState, accent: Color, baseBpm: Int?, modifier: Modifier) {
    Column(modifier) {
        Caption(stringResource(R.string.sd_tempo_upper))
        TempoNumber(fs)
        if (baseBpm != null) Text(stringResource(R.string.sd_bpm_database, baseBpm), color = Glass.TextFaint, fontSize = 12.sp, maxLines = 1)
        Spacer(Modifier.height(6.dp))
        BeatDots(fs, accent, Modifier.fillMaxWidth().height(22.dp))
    }
}

/** «122 BPM» или «— ловлю темп…». Читает темп сам — раз в секунду перекомпонуется только эта строка. */
@Composable
private fun TempoNumber(fs: AnalyzerFrameState) {
    val bpm = fs.tempo.value?.bpm
    Row {
        Text(bpm?.roundToInt()?.toString() ?: "—", color = Glass.Text, fontSize = 34.sp, fontWeight = FontWeight.Light,
            maxLines = 1, modifier = Modifier.alignByBaseline(), style = TextStyle(fontFeatureSettings = "tnum", lineHeight = 38.sp))
        Spacer(Modifier.width(6.dp))
        Text(if (bpm != null) "BPM" else stringResource(R.string.sd_tempo_detecting), color = Glass.TextDim, fontSize = 12.sp, maxLines = 1,
            modifier = Modifier.alignByBaseline())
    }
}

/**
 * Точки долей: текущая (beatPos/holdBeatPos — отсчёт ПК по часам телефона, не шагая назад) вспыхивает к началу доли
 * и гаснет к её концу (альфа 1 − phase); под ними тонкая полоса уверенности темпа.
 */
@Composable
private fun BeatDots(fs: AnalyzerFrameState, accent: Color, modifier: Modifier) {
    val tick = fs.tick
    Spacer(
        modifier.graphicsLayer().drawWithCache {
            val r = 4.dp.toPx()
            val gap = 14.dp.toPx()
            val cy = 7.dp.toPx()
            val barY = size.height - 3.dp.toPx()
            val barH = 3.dp.toPx()
            val barW = minOf(size.width, 4 * gap + 2 * r)
            val dim = Color.White.copy(alpha = 0.16f)
            onDrawBehind {
                tick.intValue // подписка на кадры (цикл не спит, пока есть темп)
                val t = fs.tempo.value
                // Положение в такте: оценка ПК по часам телефона, но без шага назад (holdBeatPos). Без аллокаций.
                val pos = holdBeatPos(if (t != null) beatPos(t, SystemClock.elapsedRealtime()) else Float.NaN, fs.shownBeatPos)
                fs.shownBeatPos = pos
                val has = !pos.isNaN()
                val whole = if (has) kotlin.math.floor(pos) else 0f
                val curBeat = whole.toInt() and 3
                val curPhase = pos - whole
                for (k in 0 until 4) {
                    val c = Offset(r * 1.4f + k * gap, cy)
                    if (has && curBeat == k) {
                        val a = 1f - curPhase
                        drawCircle(accent, radius = r * (1f + 0.35f * a), center = c, alpha = 0.45f + 0.55f * a)
                    } else drawCircle(dim, radius = r, center = c)
                }
                val conf = if (t == null || t.conf.isNaN()) 0f else t.conf.coerceIn(0f, 1f) // без Float? — без упаковки в кадре
                drawRoundRect(Track, Offset(0f, barY), Size(barW, barH), CornerRadius(barH / 2, barH / 2))
                if (conf > 0f) drawRoundRect(accent.copy(alpha = 0.8f), Offset(0f, barY), Size(barW * conf, barH), CornerRadius(barH / 2, barH / 2))
            }
        },
    )
}

// ---------- Уровни ----------

/** «УРОВНИ»: две полосы L/R из сегментов, тонкая черта удержания пика, справа лампы перегруза. */
@Composable
internal fun LevelMeters(fs: AnalyzerFrameState, accent: Color, modifier: Modifier) {
    val tick = fs.tick
    Column(modifier) {
        Caption(stringResource(R.string.sd_levels))
        Spacer(Modifier.height(4.dp))
        Row(verticalAlignment = Alignment.CenterVertically) {
            Column(Modifier.height(30.dp), verticalArrangement = Arrangement.SpaceAround) {
                Text("L", color = Glass.TextFaint, fontSize = 10.sp, lineHeight = 12.sp)
                Text("R", color = Glass.TextFaint, fontSize = 10.sp, lineHeight = 12.sp)
            }
            Spacer(Modifier.width(6.dp))
            Spacer(
                Modifier.weight(1f).height(30.dp).graphicsLayer().drawWithCache {
                    val segs = 24
                    val rowH = size.height / 2
                    val barH = minOf(rowH * 0.6f, 9.dp.toPx())
                    val lampR = barH / 2 + 1f
                    val barW = size.width - 2 * lampR - 6.dp.toPx()
                    val g = 2f                                   // зазор между сегментами, px
                    val segW = (barW - (segs - 1) * g) / segs
                    val hot = Color(0xFFFFC857)                  // жёлтый: громко (от 0,78 шкалы −70..0 дБ, ≈ −15 dBFS); красный — от 0,92 (≈ −5,6 dBFS)
                    val peakW = 2.dp.toPx()
                    val off = Color.White.copy(alpha = 0.12f)
                    onDrawBehind {
                        tick.intValue
                        val now = SystemClock.elapsedRealtime()
                        for (ch in 0..1) {
                            val y = rowH * ch + (rowH - barH) / 2
                            val lv = fs.level[ch]
                            for (s in 0 until segs) {
                                val f = (s + 0.5f) / segs
                                val color = when {
                                    f > lv -> Track
                                    f >= 0.92f -> ClipRed
                                    f >= 0.78f -> hot
                                    else -> accent
                                }
                                drawRect(color, Offset(s * (segW + g), y), Size(segW, barH))
                            }
                            // Удержание пика: 1 с стоит, потом опускается.
                            val pk = peakShown(if (ch == 0) fs.peakL else fs.peakR, now)
                            if (pk > 0.01f) drawRect(Glass.Text, Offset((pk * barW - peakW).coerceAtLeast(0f), y - 2f), Size(peakW, barH + 4f))
                            // Лампа перегруза: горит 2 с после последнего клипа.
                            val lit = clipLampOn(if (ch == 0) fs.lastClipL else fs.lastClipR, now)
                            drawCircle(if (lit) ClipRed else off, radius = lampR, center = Offset(size.width - lampR, y + barH / 2))
                        }
                    }
                },
            )
        }
    }
}

// ---------- Баланс и ширина ----------

/** «БАЛАНС»: линия от Л до П, центр отмечен, точка — где сейчас звук (−1 слева … 1 справа). */
@Composable
internal fun BalanceBar(fs: AnalyzerFrameState, accent: Color, modifier: Modifier) {
    val tick = fs.tick
    Column(modifier) {
        Caption(stringResource(R.string.sd_balance))
        Spacer(Modifier.height(4.dp))
        Spacer(
            Modifier.fillMaxWidth().height(14.dp).graphicsLayer().drawWithCache {
                val r = 5.dp.toPx()
                val y = size.height / 2
                val span = size.width - 2 * r
                val lineH = 2.dp.toPx()
                val mark = Color.White.copy(alpha = 0.45f)
                onDrawBehind {
                    tick.intValue
                    drawRect(Track, Offset(r, y - lineH / 2), Size(span, lineH))
                    drawRect(mark, Offset(size.width / 2 - 0.75f, 1f), Size(1.5f, size.height - 2f)) // центр
                    drawCircle(accent, radius = r, center = Offset(r + (fs.bal + 1f) / 2f * span, y))
                }
            },
        )
        EndLabels(stringResource(R.string.sd_left), stringResource(R.string.sd_right))
    }
}

/** «ШИРИНА»: заполненная доля 0 (моно) … 1 (широкое стерео). */
@Composable
internal fun WidthBar(fs: AnalyzerFrameState, accent: Color, modifier: Modifier) {
    val tick = fs.tick
    Column(modifier) {
        Caption(stringResource(R.string.sd_width))
        Spacer(Modifier.height(4.dp))
        Spacer(
            Modifier.fillMaxWidth().height(14.dp).graphicsLayer().drawWithCache {
                val barH = 6.dp.toPx()
                val y = (size.height - barH) / 2
                val cr = CornerRadius(barH / 2, barH / 2)
                val fillColor = accent.copy(alpha = 0.85f)
                onDrawBehind {
                    tick.intValue
                    drawRoundRect(Track, Offset(0f, y), Size(size.width, barH), cr)
                    val wv = fs.wid * size.width
                    if (wv > 0.5f) drawRoundRect(fillColor, Offset(0f, y), Size(wv, barH), cr)
                }
            },
        )
        EndLabels(stringResource(R.string.sd_mono), stringResource(R.string.sd_wide))
    }
}

/** Мелкие подписи по краям шкалы. */
@Composable
private fun EndLabels(left: String, right: String) {
    Row(Modifier.fillMaxWidth()) {
        Text(left, color = Glass.TextFaint, fontSize = 10.sp, lineHeight = 12.sp, maxLines = 1)
        Spacer(Modifier.weight(1f))
        Text(right, color = Glass.TextFaint, fontSize = 10.sp, lineHeight = 12.sp, maxLines = 1)
    }
}
