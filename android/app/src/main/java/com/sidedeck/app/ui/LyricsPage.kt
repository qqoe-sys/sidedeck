package com.sidedeck.app.ui

import android.os.SystemClock
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.tween
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.interaction.DragInteraction
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.rounded.Pause
import androidx.compose.material.icons.rounded.PlayArrow
import androidx.compose.material3.Text
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.drawBehind
import androidx.compose.ui.draw.drawWithContent
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.BlendMode
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.CompositingStrategy
import androidx.compose.ui.graphics.Shadow
import androidx.compose.ui.graphics.TransformOrigin
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.sidedeck.app.Connection
import com.sidedeck.app.LYRICS_WAIT_MS
import com.sidedeck.app.LyricLine
import com.sidedeck.app.MediaInfo
import com.sidedeck.app.controlsTap
import com.sidedeck.app.currentLineIndex
import com.sidedeck.app.lyricsWaitedMs
import com.sidedeck.app.noLyricsText
import com.sidedeck.app.positionNow
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch

/** Сколько ждём после ручного листания, прежде чем текст снова сам вернётся к текущей строке. */
private const val RESUME_AUTOSCROLL_MS = 4_000L
/** Текущая строка крупнее остальных: 30 sp против 26 sp (масштаб слоя — без перемера текста). */
private const val CURRENT_SCALE = 30f / 26f

/**
 * Страница текста песни — как в Spotify / Яндекс Музыке: строки прямо на шёлке, текущая белая и крупнее,
 * следующие полупрозрачные, прошлые тусклые. Текст сам плавно прокручивается так, чтобы текущая строка была
 * на трети высоты. Касание строки — перемотка на неё (если плеер умеет). Листнул пальцем — автопрокрутка
 * ждёт 4 с. Сверху — мини-обложка, название и ⏯, снизу — тонкая полоса времени.
 * active — страница на экране: только тогда тикает позиция и работает автопрокрутка (экономим батарею).
 * controls — интерфейс страницы показан: ⏯ и полоса времени видны только тогда (мини-обложка и название — всегда).
 * Пока интерфейс спрятан, касание строки только показывает его (onShow), не перематывая трек.
 */
@Composable
fun LyricsPage(
    m: MediaInfo, lines: List<LyricLine>, conn: Connection, cover: Cover?, accent: Color, active: Boolean,
    controls: Boolean, onShow: () -> Unit,
) {
    // Свежее значение для обработчиков касания строк (они могли быть созданы до показа интерфейса).
    val controlsNow by rememberUpdatedState(controls)
    val barAlpha by animateFloatAsState(if (controls) 1f else 0f, tween(200), label = "lyricsBar")
    // Позиция трека «едет» сама (по часам ПК): тик 150 мс, только пока страница видна и трек играет.
    var now by remember { mutableLongStateOf(System.currentTimeMillis()) }
    LaunchedEffect(active, m.playing, m.posMs, m.atMs, m.rate) {
        now = System.currentTimeMillis()
        if (active && m.playing) while (true) { delay(150); now = System.currentTimeMillis() }
    }
    val pos = m.positionNow(conn.pcClockOffsetMs, now) ?: 0L
    // Индекс меняется ~раз в несколько секунд. Строки (LyricRow) получают одинаковые параметры между тиками,
    // поэтому Compose их пропускает — перерисовывается только полоса времени.
    val index = currentLineIndex(lines, pos)

    val list = rememberLazyListState()
    // Ручное листание: пока палец на тексте и ещё 4 с после — автопрокрутку не трогаем.
    var userHold by remember { mutableStateOf(false) }
    LaunchedEffect(list) {
        var release: Job? = null
        list.interactionSource.interactions.collect { i ->
            when (i) {
                is DragInteraction.Start -> { release?.cancel(); userHold = true }
                is DragInteraction.Stop, is DragInteraction.Cancel -> {
                    release?.cancel()
                    release = launch { delay(RESUME_AUTOSCROLL_MS); userHold = false }
                }
            }
        }
    }
    // Автопрокрутка к текущей строке (верхний отступ списка = треть высоты, поэтому строка встаёт на 1/3).
    LaunchedEffect(index, userHold, active, lines) {
        if (active && !userHold) list.animateScrollToItem(index.coerceAtLeast(0))
    }

    BoxWithConstraints(Modifier.fillMaxSize().windowInsetsPadding(WindowInsets.displayCutout)) {
        val insets = if (maxWidth > maxHeight) CardInsets.Landscape else CardInsets.Portrait
        val dur = m.durMs
        Column(Modifier.fillMaxSize().cardPadding(insets)) {
            TopBar(m, conn, cover, accent, controls, onShow)
            BoxWithConstraints(Modifier.weight(1f).fillMaxWidth()) {
                val third = maxHeight / 3
                LazyColumn(
                    state = list,
                    contentPadding = PaddingValues(top = third, bottom = maxHeight - third),
                    modifier = Modifier.fillMaxSize()
                        // Мягкое затухание сверху и снизу: строки не обрезаются резко о край.
                        .graphicsLayer { compositingStrategy = CompositingStrategy.Offscreen }
                        .drawWithContent {
                            drawContent()
                            val fade = 32.dp.toPx() / size.height
                            drawRect(
                                Brush.verticalGradient(
                                    0f to Color.Transparent, fade to Color.Black, 1f - fade to Color.Black, 1f to Color.Transparent,
                                ),
                                blendMode = BlendMode.DstIn,
                            )
                        },
                ) {
                    itemsIndexed(lines, key = { i, _ -> i }) { i, line ->
                        LyricRow(line, i, index, accent, m.canSeek) {
                            // Первое касание при спрятанном интерфейсе только показывает его — без перемотки.
                            if (controlsTap(controlsNow)) conn.seek(m.artKey, line.ms)
                            onShow()
                        }
                    }
                }
            }
            // Тонкая полоса времени (без ползунка — перематывают касанием строки). Видна вместе с интерфейсом;
            // место под неё есть всегда, прячется только прозрачностью слоя — строки не прыгают.
            if (dur != null && dur > 0) {
                val frac = (pos.toFloat() / dur).coerceIn(0f, 1f)
                Box(Modifier.fillMaxWidth().padding(top = 6.dp).height(2.dp).graphicsLayer { alpha = barAlpha }.drawBehind {
                    val y = size.height / 2
                    drawLine(Color.White.copy(alpha = 0.16f), Offset(0f, y), Offset(size.width, y), size.height)
                    drawLine(accent, Offset(0f, y), Offset(size.width * frac, y), size.height)
                })
            }
        }
    }
}

/** Одна строка текста. Вид меняется только когда меняется «текущая строка», с анимацией 250 мс. */
@Composable
private fun LyricRow(line: LyricLine, i: Int, current: Int, accent: Color, canSeek: Boolean, onTap: () -> Unit) {
    val isCurrent = i == current
    val alpha by animateFloatAsState(
        when { isCurrent -> 1f; i > current -> 0.55f; else -> 0.30f }, tween(250), label = "lyricAlpha",
    )
    val scale by animateFloatAsState(if (isCurrent) CURRENT_SCALE else 1f, tween(250), label = "lyricScale")
    val tappable = canSeek && line.text.isNotBlank()
    Text(
        line.text.ifBlank { "♪" },
        color = Glass.Text, fontSize = 26.sp, lineHeight = 32.sp, fontWeight = FontWeight.SemiBold,
        // Свечение акцентом — только у текущей строки.
        style = if (isCurrent) TextStyle(shadow = Shadow(accent.copy(alpha = 0.55f), blurRadius = 18f)) else TextStyle.Default,
        modifier = Modifier
            // Строка верстается на 1/1,15 ширины: текущая увеличивается слоем в 1,15 раза от левого края
            // и как раз заполняет ширину, не вылезая за правый край (иначе её обрезал бы список).
            .fillMaxWidth(1f / CURRENT_SCALE)
            .then(if (tappable) Modifier.clickable(remember { MutableInteractionSource() }, indication = null, onClick = onTap) else Modifier)
            .padding(start = 8.dp, end = 8.dp, top = 6.dp, bottom = 6.dp)
            // Слой: увеличение от левого края, без перемера текста и соседних строк.
            .graphicsLayer {
                this.alpha = alpha
                scaleX = scale; scaleY = scale
                transformOrigin = TransformOrigin(0f, 0.5f)
            },
    )
}

/**
 * Верхняя полоса: мини-обложка, «название · артист», ⏯. Обложка и название видны всегда, ⏯ — только вместе
 * с интерфейсом страницы (controls); место под него остаётся, чтобы название не прыгало.
 */
@Composable
internal fun TopBar(m: MediaInfo, conn: Connection, cover: Cover?, accent: Color, controls: Boolean, onShow: () -> Unit) {
    Row(Modifier.fillMaxWidth().height(44.dp), verticalAlignment = Alignment.CenterVertically) {
        val shape = RoundedCornerShape(8.dp)
        if (cover != null) Image(cover.full, null, Modifier.size(32.dp).clip(shape), contentScale = ContentScale.Crop)
        else Box(Modifier.size(32.dp).clip(shape).background(accent.copy(alpha = 0.25f)))
        Text(
            listOf(m.title, m.artist).filter { it.isNotBlank() }.joinToString(" · "),
            color = Glass.TextDim, fontSize = 14.sp, maxLines = 1, overflow = TextOverflow.Ellipsis,
            modifier = Modifier.weight(1f).padding(horizontal = 12.dp),
        )
        Box(Modifier.size(36.dp)) {
            // Спрятанная кнопка убирается целиком (после затухания) — касание идёт мимо неё, на страницу.
            androidx.compose.animation.AnimatedVisibility(controls, enter = fadeIn(tween(200)), exit = fadeOut(tween(200))) {
                Box(
                    Modifier.size(36.dp).clip(CircleShape).background(accent.copy(alpha = 0.16f))
                        .clickable { conn.media("toggle"); onShow() },
                    contentAlignment = Alignment.Center,
                ) {
                    if (m.playing) AppIcon("pause", Icons.Rounded.Pause, 22.dp, Glass.Text)
                    else AppIcon("play", Icons.Rounded.PlayArrow, 24.dp, Glass.Text)
                }
            }
        }
    }
}

/**
 * Страница 2, когда выбран «Текст», а текста для трека нет: та же верхняя полоса, по центру надпись
 * (noLyricsText) и подсказка; касание надписи переключает страницу на BPM (onToAnalyzer).
 * Анализатор здесь не работает. trackSeenAt — когда телефон увидел этот трек (elapsedRealtime).
 */
@Composable
fun NoLyricsPage(
    m: MediaInfo, lyricsLookup: Boolean?, trackSeenAt: Long, conn: Connection, cover: Cover?, accent: Color,
    controls: Boolean, onShow: () -> Unit, onToAnalyzer: () -> Unit,
) {
    // «Ищу текст…» должно смениться на «нет текста» ровно через 8 с: одна отложенная перекомпоновка, без тиканья.
    // 8 с считаем от начала трека, а не от открытия экрана: трек, играющий уже давно, сразу «без текста».
    var now by remember(trackSeenAt) { mutableLongStateOf(SystemClock.elapsedRealtime()) }
    val waited = lyricsWaitedMs(now - trackSeenAt, m.positionNow(conn.pcClockOffsetMs, System.currentTimeMillis()))
    LaunchedEffect(trackSeenAt, lyricsLookup) {
        val left = LYRICS_WAIT_MS - waited
        if (left > 0) { delay(left); now = SystemClock.elapsedRealtime() }
    }
    val text = noLyricsText(lyricsLookup, waited)
    BoxWithConstraints(Modifier.fillMaxSize().windowInsetsPadding(WindowInsets.displayCutout)) {
        val insets = if (maxWidth > maxHeight) CardInsets.Landscape else CardInsets.Portrait
        Column(Modifier.fillMaxSize().cardPadding(insets)) {
            TopBar(m, conn, cover, accent, controls, onShow)
            Box(Modifier.weight(1f).fillMaxWidth(), contentAlignment = Alignment.Center) {
                Column(
                    Modifier.clip(RoundedCornerShape(16.dp))
                        .clickable(remember { MutableInteractionSource() }, indication = null, onClick = onToAnalyzer)
                        .padding(horizontal = 20.dp, vertical = 12.dp),
                    horizontalAlignment = Alignment.CenterHorizontally,
                ) {
                    Text(text, color = Glass.Text, fontSize = 24.sp, fontWeight = FontWeight.SemiBold)
                    Text("Нажмите, чтобы переключить на BPM", color = Glass.TextDim, fontSize = 14.sp,
                        modifier = Modifier.padding(top = 6.dp))
                }
            }
        }
    }
}
