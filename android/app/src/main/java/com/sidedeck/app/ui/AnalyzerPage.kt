package com.sidedeck.app.ui

import com.sidedeck.app.R
import androidx.compose.ui.res.stringResource
import android.graphics.Bitmap
import android.os.SystemClock
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.SideEffect
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.withFrameNanos
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.ImageBitmap
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.graphics.toArgb
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.sidedeck.app.Connection
import com.sidedeck.app.LinkState
import com.sidedeck.app.LoudHistory
import com.sidedeck.app.Peak
import com.sidedeck.app.StereoFrame
import com.sidedeck.app.TempoMsg
import com.sidedeck.app.UiState
import com.sidedeck.app.analyzerShouldRun
import com.sidedeck.app.clipLampOn
import com.sidedeck.app.holdPeak
import com.sidedeck.app.peakShown
import com.sidedeck.app.spectroArgb
import com.sidedeck.app.trackInfoFor
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.flow.drop
import kotlinx.coroutines.launch
import kotlin.math.exp
import kotlin.math.max

internal const val BANDS = 40                 // полос спектра (как у эквалайзера)
internal const val SPECTRO_COLS = 160         // столбцов спектрограммы: 20 в секунду × 8 с
private const val COL_SEC = 0.05f             // новый столбец спектрограммы раз в 50 мс
private const val FALL_PER_SEC = 0.9f         // падение столбиков и уровней: 0,9 полной высоты в секунду
private const val SILENCE_NS = 300_000_000L   // кадров нет 0,3 с — звука нет, всё опускается
private const val SMOOTH_SEC = 0.15f          // баланс и ширина плывут к цели с постоянной ~150 мс
private const val TEMPO_STALE_MS = 3_000L     // темп старше 3 с — как будто его нет

/**
 * Страница «Анализатор» (стр. 2 «Медиа», когда выбран «BPM» — пилюля «Текст | BPM» или шестерёнка): стерео-спектр,
 * спектрограмма за 8 с, громкость за 30 с, темп с долями, уровни L/R с пиками и перегрузом, баланс и ширина стерео.
 * active — страница текущая в листалке и выбрана (MediaMode снимает его сразу при переключении на «Текст»,
 * не дожидаясь конца затухания). Поток с ПК идёт, только пока страницу реально смотрят
 * (связь есть, приложение на виду, страница текущая) — иначе ПК не считает лишнего.
 * Касание страницы показывает интерфейс (пилюлю и точки) — его ловит обёртка в MediaMode.
 *
 * Почему телефон не греется (как в Equalizer.kt):
 *  - кадры с ПК (~30/с) пишутся в массивы AnalyzerFrameState, а не в Compose-состояние — экран не перекомпонуется;
 *  - каждый блок — свой слой (graphicsLayer) и читает счётчик кадров только в рисовании → перерисовывается один блок;
 *  - тяжёлое (массивы, Bitmap спектрограммы, Path графика, кисти) создаётся один раз; в кадре остаются лишь
 *    мелкие временные объекты (BeatNow, лямбда кадра) — их стоимость ничтожна;
 *  - цикл кадров спит, когда всё улеглось (тишина, пауза): столбики на нуле, пики упали, лампы погасли,
 *    спектрограмма пустая и темпа нет. Будит его только новый кадр или темп от ПК.
 *  Перекомпоновываются лишь два числа: громкость (4 раза/с) и темп (раз в секунду).
 */
@Composable
fun AnalyzerPage(state: UiState, conn: Connection, accent: Color, active: Boolean) {
    // Старый ПК анализатор не умеет — карточка с подсказкой, поток не включаем.
    if (state.analyzer != true) { AnalyzerUnavailable(state.link == LinkState.Connected); return }

    // Свайп на плеер, выбор «Текст» (Crossfade убирает эту страницу), сворачивание, обрыв → off.
    val on = analyzerShouldRun(rememberStreamOn(state.link), if (active) 1 else 0, hasLyrics = false)
    DisposableEffect(on) {
        if (on) conn.analyzerOn(true)
        onDispose { if (on) conn.analyzerOn(false) } // выключаем, только если включали: лишнего off не шлём
    }

    val fs = remember { AnalyzerFrameState() }
    val accentArgb = accent.toArgb()
    SideEffect { fs.accentArgb = accentArgb } // цвет новых столбцов спектрограммы
    LaunchedEffect(on) { runAnalyzer(fs, conn, on) }
    val baseBpm = trackInfoFor(state.media, state.trackInfo)?.bpm

    // Те же внешние отступы и карточка, что у плеера: страницы при листании совпадают.
    BoxWithConstraints(Modifier.fillMaxSize().windowInsetsPadding(WindowInsets.displayCutout)) {
        val landscape = maxWidth > maxHeight
        val insets = if (landscape) CardInsets.Landscape else CardInsets.Portrait
        PlayerCard(accent, Modifier.fillMaxSize().cardPadding(insets)) {
            if (landscape) LandscapeLayout(fs, accent, baseBpm) else PortraitLayout(fs, accent, baseBpm)
        }
    }
}

/**
 * Горизонтально: слева ~62% ширины — спектр (≈40% высоты), спектрограмма и громкость (по ≈30%);
 * справа — темп, уровни, баланс, ширина, распределены по высоте.
 */
@Composable
private fun LandscapeLayout(fs: AnalyzerFrameState, accent: Color, baseBpm: Int?) {
    Row(Modifier.fillMaxSize().padding(horizontal = 18.dp, vertical = 12.dp)) {
        Column(Modifier.weight(0.62f).fillMaxHeight()) {
            SpectrumBlock(fs, accent, Modifier.weight(0.4f))
            Spacer(Modifier.height(8.dp))
            SpectrogramBlock(fs, Modifier.weight(0.3f))
            Spacer(Modifier.height(8.dp))
            LoudnessBlock(fs, accent, Modifier.weight(0.3f))
        }
        Spacer(Modifier.width(20.dp))
        // Правая колонка: места ≈ 270 dp; при крупном шрифте блоки не должны обрезаться. Колонка не ниже
        // доступной высоты (на обычном шрифте блоки разнесены SpaceBetween и не двигаются), а если не помещается —
        // прокручивается. Прокрутка даёт бесконечную высоту, поэтому минимальную берём из BoxWithConstraints.
        BoxWithConstraints(Modifier.weight(0.38f).fillMaxHeight()) {
            Column(
                Modifier.fillMaxWidth().heightIn(min = maxHeight).verticalScroll(rememberScrollState()),
                verticalArrangement = Arrangement.SpaceBetween,
            ) {
                TempoBlock(fs, accent, baseBpm, Modifier.fillMaxWidth())
                LevelMeters(fs, accent, Modifier.fillMaxWidth())
                BalanceBar(fs, accent, Modifier.fillMaxWidth())
                WidthBar(fs, accent, Modifier.fillMaxWidth())
            }
        }
    }
}

/** Вертикально — те же блоки друг под другом: спектр, спектрограмма, темп+уровни, громкость, баланс+ширина. */
@Composable
private fun PortraitLayout(fs: AnalyzerFrameState, accent: Color, baseBpm: Int?) {
    Column(Modifier.fillMaxSize().padding(horizontal = 16.dp, vertical = 18.dp)) {
        SpectrumBlock(fs, accent, Modifier.weight(0.3f))
        Spacer(Modifier.height(14.dp))
        SpectrogramBlock(fs, Modifier.weight(0.22f))
        Spacer(Modifier.height(14.dp))
        Row(Modifier.fillMaxWidth()) {
            TempoBlock(fs, accent, baseBpm, Modifier.weight(1f))
            Spacer(Modifier.width(16.dp))
            LevelMeters(fs, accent, Modifier.weight(1f))
        }
        Spacer(Modifier.height(14.dp))
        LoudnessBlock(fs, accent, Modifier.weight(0.22f))
        Spacer(Modifier.height(14.dp))
        Row(Modifier.fillMaxWidth()) {
            BalanceBar(fs, accent, Modifier.weight(1f))
            Spacer(Modifier.width(16.dp))
            WidthBar(fs, accent, Modifier.weight(1f))
        }
    }
}

/** ПК старый (или связи нет) — та же стеклянная карточка, что была у заглушки, с подсказкой. */
@Composable
private fun AnalyzerUnavailable(connected: Boolean) {
    BoxWithConstraints(Modifier.fillMaxSize().windowInsetsPadding(WindowInsets.displayCutout)) {
        val insets = if (maxWidth > maxHeight) CardInsets.Landscape else CardInsets.Portrait
        Box(Modifier.fillMaxSize().cardPadding(insets).glass(RoundedCornerShape(28.dp), fill = Color.White.copy(alpha = 0.08f)),
            contentAlignment = Alignment.Center) {
            Column(horizontalAlignment = Alignment.CenterHorizontally) {
                Text(stringResource(R.string.sd_analyzer), color = Glass.Text, fontSize = 26.sp, fontWeight = FontWeight.SemiBold)
                Text(if (connected) stringResource(R.string.sd_update_pc) else stringResource(R.string.sd_pc_offline),
                    color = Glass.TextDim, fontSize = 14.sp, modifier = Modifier.padding(top = 6.dp))
            }
        }
    }
}

/**
 * Всё, что меняется от кадра к кадру. Правится только в главном потоке (корутины LaunchedEffect и рисование —
 * в одном потоке), поэтому без блокировок. Обычные поля, а не Compose-состояние: их изменение не вызывает
 * перекомпоновку; перерисовку блоков запускают счётчики tick / spectroTick / loudTick.
 */
internal class AnalyzerFrameState {
    // Стерео-спектр: что нарисовано (cur) и куда тянется (target), 0..1. Индекс 0 — низкие частоты.
    val curL = FloatArray(BANDS)
    val curR = FloatArray(BANDS)
    val targetL = FloatArray(BANDS)
    val targetR = FloatArray(BANDS)
    // Уровни L/R (пик отсчётов кадра в той же дБ-шкале, 0..1): нарисовано и цель. 0 — L, 1 — R.
    val level = FloatArray(2)
    val levelTarget = FloatArray(2)
    var peakL = Peak(0f, 0L)       // удержание пика (тонкая черта)
    var peakR = Peak(0f, 0L)
    var lastClipL = 0L             // когда был перегруз (elapsedRealtime), 0 — не было
    var lastClipR = 0L
    var bal = 0f; var balTarget = 0f   // баланс −1..1
    var wid = 0f; var widTarget = 0f   // ширина 0..1
    private var lastPacketNs = 0L

    val history = LoudHistory()    // 120 точек по 250 мс = 30 с

    // Спектрограмма: 1 пиксель на ячейку, пишется по столбцу «по кольцу» (col — следующий = самый старый).
    val bitmap: Bitmap = Bitmap.createBitmap(SPECTRO_COLS, BANDS, Bitmap.Config.ARGB_8888)
    val image: ImageBitmap = bitmap.asImageBitmap()
    private val column = IntArray(BANDS)
    var col = 0
        private set
    private var blankCols = SPECTRO_COLS // сколько последних столбцов пустые; все — картинка чистая
    private var colAcc = 0f
    var accentArgb = 0

    val tick = mutableIntStateOf(0)        // каждый кадр цикла: спектр, уровни, баланс, ширина, доли
    val spectroTick = mutableIntStateOf(0) // новый столбец спектрограммы (20 раз/с)
    val loudTick = mutableIntStateOf(0)    // новая точка громкости (4 раза/с)
    val loud = mutableStateOf<Float?>(null)     // число LUFS под графиком — Compose-состояние, 4 раза/с
    val tempo = mutableStateOf<TempoMsg?>(null) // последний свежий темп — раз в 1 с
    var shownBeatPos = Float.NaN                // показанное положение в такте (доли 0..4), NaN — темпа нет; пишет рисование точек

    /** Всё в ноль: страница (пере)открылась — старые данные не показываем. */
    fun reset() {
        curL.fill(0f); curR.fill(0f); targetL.fill(0f); targetR.fill(0f)
        level.fill(0f); levelTarget.fill(0f)
        peakL = Peak(0f, 0L); peakR = Peak(0f, 0L); lastClipL = 0L; lastClipR = 0L
        bal = 0f; balTarget = 0f; wid = 0f; widTarget = 0f
        lastPacketNs = 0L
        history.clear()
        bitmap.eraseColor(0); col = 0; blankCols = SPECTRO_COLS; colAcc = 0f
        loud.value = null; tempo.value = null; shownBeatPos = Float.NaN
        tick.intValue++; spectroTick.intValue++; loudTick.intValue++
    }

    /** Кадр с ПК: только цели и пики (сами столбики двигает цикл кадров). */
    fun take(f: StereoFrame, nowMs: Long) {
        for (i in 0 until BANDS) {
            targetL[i] = if (i < f.l.size) (f.l[i].toInt() and 0xFF) / 255f else 0f
            targetR[i] = if (i < f.r.size) (f.r[i].toInt() and 0xFF) / 255f else 0f
        }
        val pl = (f.peakL / 255f).coerceIn(0f, 1f)
        val pr = (f.peakR / 255f).coerceIn(0f, 1f)
        levelTarget[0] = pl; levelTarget[1] = pr
        peakL = holdPeak(peakL, pl, nowMs); peakR = holdPeak(peakR, pr, nowMs)
        if (f.clipL) lastClipL = nowMs
        if (f.clipR) lastClipR = nowMs
        balTarget = if (f.bal.isNaN()) 0f else f.bal.coerceIn(-1f, 1f)
        widTarget = if (f.wid.isNaN()) 0f else f.wid.coerceIn(0f, 1f)
        lastPacketNs = System.nanoTime()
    }

    /** Новая точка громкости (null — тишина, на графике разрыв). */
    fun addLoud(lufs: Float?) {
        history.add(lufs)
        loud.value = lufs
        loudTick.intValue++
    }

    /** Один кадр экрана: dt — секунд с прошлого кадра. */
    fun step(dt: Float, nowMs: Long) {
        if (System.nanoTime() - lastPacketNs > SILENCE_NS) { // ПК замолчал — всё опускается
            targetL.fill(0f); targetR.fill(0f); levelTarget.fill(0f); balTarget = 0f; widTarget = 0f
        }
        val fall = FALL_PER_SEC * dt
        for (i in 0 until BANDS) {
            curL[i] = approach(curL[i], targetL[i], fall)
            curR[i] = approach(curR[i], targetR[i], fall)
        }
        level[0] = approach(level[0], levelTarget[0], fall)
        level[1] = approach(level[1], levelTarget[1], fall)
        val k = 1f - exp(-dt / SMOOTH_SEC)
        bal = settle(bal + (balTarget - bal) * k, balTarget)
        wid = settle(wid + (widTarget - wid) * k, widTarget)
        // Спектрограмма — ровно 20 столбцов в секунду, независимо от частоты кадров (dt ≤ 0,1 → не больше 2 за кадр).
        colAcc += dt
        while (colAcc >= COL_SEC) { colAcc -= COL_SEC; writeColumn() }
        // ПК перестал слать темп (или он остался с прошлого открытия) — не показываем старый.
        val t = tempo.value
        if (t != null && nowMs - t.atMs > TEMPO_STALE_MS) tempo.value = null
        tick.intValue++
    }

    /** Новый столбец справа: ячейка = громче из каналов, низ картинки — низкие частоты. */
    private fun writeColumn() {
        var any = false
        for (i in 0 until BANDS) {
            val v = max(curL[i], curR[i])
            val lit = v > 0.001f
            if (lit) any = true
            column[BANDS - 1 - i] = if (lit) spectroArgb(v, accentArgb) else 0
        }
        bitmap.setPixels(column, 0, 1, col, 0, 1, BANDS)
        col = (col + 1) % SPECTRO_COLS
        blankCols = if (any) 0 else minOf(blankCols + 1, SPECTRO_COLS)
        spectroTick.intValue++
    }

    /** Всё улеглось — цикл кадров можно усыпить (рисовать нечего). */
    fun isIdle(nowMs: Long): Boolean =
        allZero(curL) && allZero(curR) && allZero(targetL) && allZero(targetR) &&
            allZero(level) && allZero(levelTarget) &&
            peakShown(peakL, nowMs) <= 0f && peakShown(peakR, nowMs) <= 0f &&
            !clipLampOn(lastClipL, nowMs) && !clipLampOn(lastClipR, nowMs) &&
            bal == balTarget && wid == widTarget &&
            blankCols >= SPECTRO_COLS &&
            tempo.value?.bpm == null // есть темп — точки долей мигают, спать нельзя
}

/**
 * Работа страницы, пока она открыта: сборщики трёх потоков с ПК и цикл кадров.
 * drop(1): то, что лежит в потоке в момент подписки, — старое (пришло до нашего on:true, например «в полёте»
 * после прошлого off), его не берём.
 */
private suspend fun runAnalyzer(fs: AnalyzerFrameState, conn: Connection, on: Boolean) = coroutineScope {
    fs.reset()
    if (!on) return@coroutineScope
    val wake = Channel<Unit>(Channel.CONFLATED)
    launch {
        conn.analyzer.drop(1).collect { f ->
            if (f != null) { fs.take(f, SystemClock.elapsedRealtime()); wake.trySend(Unit) }
        }
    }
    launch { conn.loud.drop(1).collect { s -> if (s != null) fs.addLoud(s.lufs) } }
    launch {
        conn.tempo.drop(1).collect { t ->
            fs.tempo.value = t?.takeIf { SystemClock.elapsedRealtime() - it.atMs <= TEMPO_STALE_MS }
            wake.trySend(Unit)
        }
    }
    var prev = 0L
    while (true) {
        // Крутим кадры, пока есть что двигать; решение «спать» принимается по тому же кадру, что нарисован.
        var idle = false
        while (!idle) {
            idle = withFrameNanos { t ->
                val dt = if (prev == 0L) 1f / 60 else ((t - prev) / 1e9f).coerceIn(0f, 0.1f)
                prev = t
                val now = SystemClock.elapsedRealtime()
                fs.step(dt, now)
                fs.isIdle(now)
            }
        }
        prev = 0L
        wake.receive() // спим до кадра с ПК или нового темпа
    }
}

/** Подъём — сразу к цели (удар виден мгновенно), падение — не быстрее fall за кадр. */
private fun approach(cur: Float, target: Float, fall: Float): Float =
    if (target >= cur) target else maxOf(target, cur - fall)

/** Почти дошли — встаём ровно в цель, иначе экспонента «ползла» бы вечно и цикл не засыпал. */
private fun settle(v: Float, target: Float): Float = if (kotlin.math.abs(v - target) < 0.002f) target else v

private fun allZero(a: FloatArray): Boolean {
    for (v in a) if (v > 0.001f) return false
    return true
}
