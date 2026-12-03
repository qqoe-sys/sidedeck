package com.sidedeck.app.ui

import android.os.SystemClock
import androidx.compose.animation.AnimatedContent
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.animateColorAsState
import androidx.compose.animation.core.FastOutSlowInEasing
import androidx.compose.animation.core.RepeatMode
import androidx.compose.animation.core.animateFloat
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.infiniteRepeatable
import androidx.compose.animation.core.rememberInfiniteTransition
import androidx.compose.animation.core.tween
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.scaleIn
import androidx.compose.animation.scaleOut
import androidx.compose.animation.togetherWith
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.interaction.collectIsPressedAsState
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.pager.HorizontalPager
import androidx.compose.foundation.pager.rememberPagerState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.rounded.VolumeOff
import androidx.compose.material.icons.automirrored.rounded.VolumeUp
import androidx.compose.material.icons.rounded.MusicNote
import androidx.compose.material.icons.rounded.Pause
import androidx.compose.material.icons.rounded.PlayArrow
import androidx.compose.material.icons.rounded.SkipNext
import androidx.compose.material.icons.rounded.SkipPrevious
import androidx.compose.material3.Slider
import androidx.compose.material3.SliderDefaults
import androidx.compose.material3.Text
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.drawBehind
import androidx.compose.ui.draw.drawWithCache
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.drawscope.withTransform
import androidx.compose.ui.graphics.drawscope.clipPath
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.sidedeck.app.Connection
import com.sidedeck.app.MediaInfo
import com.sidedeck.app.UiState
import com.sidedeck.app.positionNow
import com.sidedeck.app.lyricsFor
import com.sidedeck.app.CONTROLS_SHOW_MS
import com.sidedeck.app.Page2Content
import com.sidedeck.app.page2Content
import com.sidedeck.app.trackInfoFor
import androidx.compose.animation.Crossfade
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.first

/**
 * Медиа: листалка из двух страниц — «Плеер» (PlayerPage) и страница 2. Что на ней — выбирает пользователь
 * (page2 = настройка media.page2): "lyrics" — текст песни (LyricsPage; текста нет — надпись NoLyricsPage),
 * "analyzer" — анализатор звука с BPM (AnalyzerPage). Под карточкой точки страниц.
 * Интерфейс страницы 2 (⏯, полоса времени, точки, пилюля «Текст | BPM») спрятан и появляется по касанию
 * на CONTROLS_SHOW_MS; каждое касание продлевает. На «Плеере» точки видны всегда.
 * cover — уже раскодированная обложка (её же рисует фон, см. App.kt и CoverAccent.kt).
 * vinyl — показывать виниловую пластинку за обложкой (переключатель «Винил» в шестерёнке).
 */
@Composable
fun MediaMode(
    state: UiState, conn: Connection, cover: Cover?, bassGlow: Boolean, bassPulse: Boolean, vinyl: Boolean,
    page2: String, onPage2: (String) -> Unit,
    onPage: (Int) -> Unit,
) {
    MediaOnEffect(state.link, conn) // спектр с ПК идёт, только пока этот экран открыт (на любой его странице)
    // Листалка из двух страниц: 0 — «Плеер», 1 — текст песни / анализатор. Состояние не сохраняется:
    // при каждом открытии «Медиа» начинаем с плеера.
    val pager = rememberPagerState { 2 }
    val onPageNow by rememberUpdatedState(onPage)
    LaunchedEffect(pager) { snapshotFlow { pager.currentPage }.collect { onPageNow(it) } }
    val accent by animateColorAsState(cover?.accent ?: DefaultAccent, tween(600), label = "pageAccent")

    // Интерфейс страницы 2: показан ли сейчас. shows растёт с каждым касанием — таймер перезапускается.
    var controls by remember { mutableStateOf(false) }
    var shows by remember { mutableIntStateOf(0) }
    val showControls: () -> Unit = { controls = true; shows++ }
    // Один отложенный «спрятать» на касание (не тикающий таймер) — телефон не греется.
    LaunchedEffect(shows) { if (controls) { delay(CONTROLS_SHOW_MS); controls = false } }
    // Ушли со страницы 2 — интерфейс прячем, чтобы при возврате он был спрятан.
    val onPage2Now = pager.currentPage == 1
    LaunchedEffect(onPage2Now) { if (!onPage2Now) controls = false }

    // Когда телефон впервые увидел этот трек — для «Ищу текст…» (первые 8 с). Протокол не меняется.
    val trackKey = state.media.artKey.ifBlank { "${state.media.title}\n${state.media.artist}" }
    val trackSeenAt = remember(trackKey) { SystemClock.elapsedRealtime() }

    Box(Modifier.fillMaxSize()) {
        HorizontalPager(pager, Modifier.fillMaxSize()) { page ->
            if (page == 0) PlayerPage(state, conn, cover, bassGlow, bassPulse, vinyl)
            else Box(
                // Касание любого места страницы 2 (мимо кнопок и строк) показывает интерфейс. Кнопки и строки
                // ловят касание сами (clickable), сюда оно тогда не доходит. Листанию не мешает.
                Modifier.fillMaxSize().pointerInput(Unit) { detectTapGestures { showControls() } },
            ) {
                val lines = lyricsFor(state.media, state.lyrics)
                val content = page2Content(page2, lines != null)
                // Смена содержимого — плавный переход. Работает (позиция, анализатор) только целевая страница:
                // уходящая при затухании уже не активна — лишнего «analyzer on» не будет.
                Crossfade(content, animationSpec = tween(400), label = "page2") { c ->
                    val active = onPage2Now && c == content
                    when (c) {
                        Page2Content.Lyrics -> {
                            // При затухании строки могут уже пропасть (новый трек) — держим последние.
                            val keep = remember { mutableStateOf(lines) }
                            if (lines != null) keep.value = lines
                            keep.value?.let {
                                LyricsPage(state.media, it, conn, cover, accent, active, controls, showControls)
                            }
                        }
                        Page2Content.Analyzer -> AnalyzerPage(state, conn, accent, active)
                        Page2Content.NoLyrics -> NoLyricsPage(
                            state.media, state.lyricsLookup, trackSeenAt, conn, cover, accent, controls, showControls,
                        ) { onPage2("analyzer") }
                    }
                }
            }
        }
        // Пилюля «Текст | BPM»: сверху по центру, только на странице 2 вместе с остальным интерфейсом.
        // Наверху здесь свободно: пристыкованные часы на странице 2 спрятаны, кнопки «назад»/шестерёнка — по углам.
        AnimatedVisibility(
            visible = onPage2Now && controls,
            enter = fadeIn(tween(200)), exit = fadeOut(tween(200)),
            modifier = Modifier.align(Alignment.TopCenter).windowInsetsPadding(WindowInsets.displayCutout).padding(top = 8.dp),
        ) {
            Page2Pill(page2, accent) { onPage2(it); showControls() }
        }
        // Точки страниц: снизу по центру, ровно посередине промежутка под карточкой (меньший из её нижних
        // отступов), поэтому ползунок громкости они не закрывают. Отступ считается из тех же констант, что
        // у карточки: поменяешь отступ карточки — точки сдвинутся сами и не наедут на неё.
        // На «Плеере» видны всегда, на странице 2 — только вместе с интерфейсом (затухание слоем, без перекомпоновки).
        val dotsAlpha by animateFloatAsState(if (!onPage2Now || controls) 1f else 0f, tween(200), label = "dots")
        val dotsGap = minOf(CardInsets.Landscape.bottom, CardInsets.Portrait.bottom)
        Row(
            Modifier.align(Alignment.BottomCenter).padding(bottom = (dotsGap - DOT_ACTIVE) / 2).graphicsLayer { alpha = dotsAlpha },
            horizontalArrangement = Arrangement.spacedBy(6.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            repeat(2) { i ->
                val active = pager.currentPage == i
                Box(Modifier.size(if (active) DOT_ACTIVE else 6.dp).background(if (active) accent else Glass.TextFaint, CircleShape))
            }
        }
    }
}

/** Стеклянная «пилюля» «Текст | BPM»: выбранный вариант подсвечен акцентом. */
@Composable
private fun Page2Pill(choice: String, accent: Color, onChoose: (String) -> Unit) {
    val bpm = choice == "analyzer"
    Row(Modifier.height(34.dp).glass(CircleShape).padding(3.dp), verticalAlignment = Alignment.CenterVertically) {
        PillOption("Текст", !bpm, accent) { onChoose("lyrics") }
        PillOption("BPM", bpm, accent) { onChoose("analyzer") }
    }
}

@Composable
private fun PillOption(text: String, selected: Boolean, accent: Color, onClick: () -> Unit) {
    Box(
        Modifier.fillMaxHeight().clip(CircleShape)
            .background(if (selected) accent.copy(alpha = 0.35f) else Color.Transparent)
            .clickable(onClick = onClick).padding(horizontal = 16.dp),
        contentAlignment = Alignment.Center,
    ) {
        Text(text, color = if (selected) Glass.Text else Glass.TextDim, fontSize = 14.sp, fontWeight = FontWeight.SemiBold)
    }
}

/**
 * Внешние отступы стеклянной карточки — общие для «Плеера» и «Анализатора», чтобы страницы совпадали.
 * Горизонтально (низкий экран, Galaxy M21 ≈ 780×360 dp) карточка должна обойти:
 * - кнопку «назад» слева (14 отступ + 44 кнопка) → start 66;
 * - шестерёнку справа сверху (круг 44 dp, занимает 14…58 dp от правого и верхнего края). Угол карточки
 *   скруглён радиусом 28: при end 44 и top 50 центр скругления в (72; 78) dp от угла экрана, до центра
 *   шестерёнки (36; 36) ≈ 55 dp, а касание было бы при 28 + 22 = 50 — зазор ~5 dp;
 * - пристыкованные часы сверху (их верх 8 dp, высота ~34, покачивание ±3) → низ ~45, top 50 даёт ~5 dp.
 * Высоту бережём: она на M21 нужнее всего (кнопки и громкость), поэтому сдвинули вниз всего на 4 dp,
 * а остальное взяли шириной (справа от обложки места хватает).
 * Вертикально сверху 66 dp — и кнопки (до 58), и часы помещаются над карточкой.
 */
internal class CardInsets(val start: Dp, val end: Dp, val top: Dp, val bottom: Dp) {
    companion object {
        val Landscape = CardInsets(start = 66.dp, end = 44.dp, top = 50.dp, bottom = 12.dp)
        val Portrait = CardInsets(start = 16.dp, end = 16.dp, top = 66.dp, bottom = 16.dp)
    }
}

internal fun Modifier.cardPadding(i: CardInsets) = padding(start = i.start, end = i.end, top = i.top, bottom = i.bottom)

/** Диаметр активной точки страниц (неактивная — 6 dp). */
private val DOT_ACTIVE = 8.dp

// Винил за обложкой: диаметр — 90% стороны обложки, выглядывает справа на 32% своего диаметра.
// При 90% выезд «под обложку» на 0,4 диаметра (Vinyl.kt) прячет пластинку целиком: правый край
// уходит на 0,08 диаметра левее края обложки, левый не вылезает за её левый край (запас ~3%).
private const val VINYL_SIZE = 0.90f
private const val VINYL_PEEK = 0.32f

/**
 * Страница «Плеер»: всё в одной стеклянной карточке. Горизонтально — [обложка + винил] слева,
 * справа статус, название (белым), артист, альбом, время и полоса прогресса, эквалайзер (настоящий звук
 * Windows), кнопки и громкость; вертикально — обложка с винилом по центру сверху, остальное под ней.
 * Акцентный цвет берётся из обложки.
 *
 * Отступы карточки (CardInsets): слева/сверху — место под кнопки «назад» и шестерёнку (14 + 44 dp) и
 * пристыкованные часы, плюс отступ выреза камеры. Размер обложки считается так, чтобы справа (или снизу) осталось
 * место под кнопки и громкость.
 */
@Composable
internal fun PlayerPage(state: UiState, conn: Connection, cover: Cover?, bassGlow: Boolean, bassPulse: Boolean, vinyl: Boolean) {
    val m = state.media
    // Цвет плавно перетекает при смене трека (600 мс).
    val accent by animateColorAsState(cover?.accent ?: DefaultAccent, tween(600), label = "accent")
    val frame = remember { SpectrumFrame() }
    val bass = remember { mutableFloatStateOf(0f) } // уровень баса из эквалайзера → свечение рамки
    // Ключ трека для «смены пластинки». Старый ПК artKey не присылает — тогда по названию и артисту.
    val trackKey = m.artKey.ifBlank { "${m.title}\n${m.artist}" }
    // Доля ширины обложки, на которую выглядывает винил (0 — винила нет, место не резервируем).
    val peek = if (vinyl) VINYL_SIZE * VINYL_PEEK else 0f
    // Сведения о треке (кнопка (i)): только про этот трек; при смене трека панель закрывается сама.
    val info = trackInfoFor(m, state.trackInfo)
    var showInfo by remember(m.artKey) { mutableStateOf(false) }
    val onInfo: (() -> Unit)? = if (info != null) ({ showInfo = !showInfo }) else null

    BoxWithConstraints(Modifier.fillMaxSize().windowInsetsPadding(WindowInsets.displayCutout)) {
        val landscape = maxWidth > maxHeight
        val eqHeight = (if (landscape) maxHeight * 0.25f else maxHeight * 0.2f).coerceIn(56.dp, 170.dp)
        if (landscape) {
            // Внешние отступы — CardInsets.Landscape. Внутренние: 18 по бокам, 12 сверху и снизу.
            // Ниже — то, что остаётся под содержимое.
            val out = CardInsets.Landscape
            val contentW = maxWidth - out.start - out.end - (2 * 18).dp
            val contentH = maxHeight - out.top - out.bottom - (2 * 12).dp
            // Справа нужно не меньше 360 dp: кнопки (200) + громкость с заметным ползунком.
            val infoMin = maxOf(360.dp, contentW * 0.5f)
            val coverSize = minOf(contentH, (contentW - 22.dp - infoMin) / (1f + peek)).coerceAtLeast(64.dp)
            // Низкий экран (Galaxy M21 горизонтально ~360 dp): название в одну строку, иначе не влезут кнопки.
            val titleLines = if (contentH < 320.dp) 1 else 2
            PlayerCard(accent, Modifier.fillMaxSize().cardPadding(out)) {
                Row(
                    Modifier.fillMaxSize().padding(horizontal = 18.dp, vertical = 12.dp),
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    CoverWithVinyl(cover, accent, m.playing, trackKey, frame, bass, coverSize, bassGlow, bassPulse, vinyl)
                    Spacer(Modifier.width(22.dp))
                    Info(m, conn, accent, eqHeight, frame, bass, landscape = true, titleLines, Modifier.weight(1f).fillMaxHeight(), onInfo)
                }
            }
            InfoOverlay(showInfo && info != null, info, accent, Modifier.cardPadding(out).padding(12.dp).fillMaxHeight().width(340.dp)) { showInfo = false }
        } else {
            // Внешние отступы — CardInsets.Portrait (сверху 66 dp: кнопки «назад»/шестерёнка и часы).
            val out = CardInsets.Portrait
            val contentW = maxWidth - out.start - out.end - (2 * 16).dp
            val contentH = maxHeight - out.top - out.bottom - (2 * 18).dp
            // Под обложкой нужно ~410 dp: тексты, время, кнопки, громкость и хоть немного эквалайзера.
            val coverSize = minOf(contentW / (1f + peek), contentH * 0.40f, contentH - 410.dp).coerceAtLeast(80.dp)
            PlayerCard(accent, Modifier.fillMaxSize().cardPadding(out)) {
                Column(
                    Modifier.fillMaxSize().padding(horizontal = 16.dp, vertical = 18.dp),
                    horizontalAlignment = Alignment.CenterHorizontally,
                ) {
                    CoverWithVinyl(cover, accent, m.playing, trackKey, frame, bass, coverSize, bassGlow, bassPulse, vinyl)
                    Spacer(Modifier.height(20.dp))
                    Info(m, conn, accent, eqHeight, frame, bass, landscape = false, titleLines = 2, Modifier.fillMaxWidth().weight(1f), onInfo)
                }
            }
            InfoOverlay(showInfo && info != null, info, accent, Modifier.cardPadding(out).padding(12.dp).fillMaxWidth().heightIn(max = 420.dp)) { showInfo = false }
        }
    }
}

/**
 * Панель сведений поверх карточки (справа или снизу) + прозрачная подложка на весь экран: касание мимо
 * панели закрывает её. Появление — затухание и небольшой сдвиг, 200 мс.
 */
@Composable
private fun BoxScope.InfoOverlay(visible: Boolean, info: com.sidedeck.app.TrackInfo?, accent: Color, panel: Modifier, onClose: () -> Unit) {
    if (visible) Box(Modifier.matchParentSize().clickable(remember { MutableInteractionSource() }, indication = null, onClick = onClose))
    androidx.compose.animation.AnimatedVisibility(
        visible = visible,
        enter = fadeIn(tween(200)) + androidx.compose.animation.slideInHorizontally(tween(200)) { it / 12 },
        exit = fadeOut(tween(150)),
        modifier = Modifier.align(Alignment.CenterEnd),
    ) {
        // info здесь не null (visible требует его); на время исчезновения держим последнее значение.
        val last = remember { mutableStateOf(info) }
        if (info != null) last.value = info
        last.value?.let { TrackInfoPanel(it, accent, onClose, panel) }
    }
}

/**
 * Стеклянная карточка плеера: стекло + лёгкий оттенок цвета обложки + мягкая тень.
 * Фон — отдельный слой под содержимым, само содержимое НЕ обрезается: свечение обложки может выйти за край.
 *
 * Тень — своя (softOuterShadow), а не системная Modifier.shadow: системная считает карточку непрозрачной и
 * не рисует тень под её серединой, а сквозь полупрозрачное стекло видна полоса тени у краёв — внутри
 * получался светлый прямоугольник с прямыми углами (найдено на Galaxy M21 по скриншоту).
 */
@Composable
internal fun PlayerCard(accent: Color, modifier: Modifier, content: @Composable () -> Unit) {
    val shape = RoundedCornerShape(28.dp)
    Box(modifier) {
        Box(
            Modifier.matchParentSize()
                .softOuterShadow(28.dp)
                .glass(shape, fill = Color.White.copy(alpha = 0.08f))
                .background(accent.copy(alpha = 0.06f)),
        )
        content()
    }
}

/**
 * Мягкая тень ТОЛЬКО снаружи скруглённого прямоугольника: несколько расширяющихся полупрозрачных слоёв,
 * сдвинутых чуть вниз, а сама карточка вырезана (ClipOp.Difference) — сквозь стекло тень не видна.
 * Без размытия (RenderEffect есть только с Android 12) — работает на всех версиях, рисуется один раз.
 */
private fun Modifier.softOuterShadow(radius: Dp): Modifier = drawWithCache {
    val r = radius.toPx()
    val card = androidx.compose.ui.graphics.Path().apply {
        addRoundRect(androidx.compose.ui.geometry.RoundRect(0f, 0f, size.width, size.height, CornerRadius(r, r)))
    }
    val step = 3.dp.toPx()
    val dy = 4.dp.toPx()
    onDrawBehind {
        clipPath(card, androidx.compose.ui.graphics.ClipOp.Difference) {
            for (k in 1..8) {
                val grow = k * step
                drawRoundRect(
                    Color.Black.copy(alpha = 0.045f * (1f - k / 9f)),
                    topLeft = Offset(-grow, -grow + dy), size = Size(size.width + 2 * grow, size.height + 2 * grow),
                    cornerRadius = CornerRadius(r + grow, r + grow),
                )
            }
        }
    }
}

/**
 * Обложка и винил за ней. Пластинка рисуется раньше обложки (ниже по слоям) и выглядывает справа;
 * ширина под выглядывание входит в размер блока — Info не наезжает. vinyl = false — только обложка.
 */
@Composable
private fun CoverWithVinyl(
    cover: Cover?, accent: Color, playing: Boolean, trackKey: String, frame: SpectrumFrame, bass: FloatState,
    coverSize: Dp, bassGlow: Boolean, bassPulse: Boolean, vinyl: Boolean,
) {
    val disc = coverSize * VINYL_SIZE
    Box(
        Modifier.width(if (vinyl) coverSize + disc * VINYL_PEEK else coverSize).height(coverSize),
        contentAlignment = Alignment.CenterStart,
    ) {
        if (vinyl) {
            Vinyl(cover, accent, playing, trackKey, disc, Modifier.align(Alignment.CenterEnd))
            // Непрозрачная подложка под обложкой: заглушка «нет обложки» полупрозрачная, и при смене трека
            // обложки перетекают через прозрачность — пластинка под обложкой не должна просвечивать.
            Box(Modifier.size(coverSize).clip(RoundedCornerShape(24.dp)).background(Color(0xFF111116)))
        }
        MediaCover(cover, accent, playing, frame, bass, coverSize, bassGlow, bassPulse)
    }
}

/**
 * Правая (или нижняя) часть: статус, название, артист, альбом, время, эквалайзер, кнопки, громкость.
 * landscape — горизонтальная раскладка: отступы плотнее, кнопки и громкость одной строкой.
 * titleLines — сколько строк отдать названию (на низком экране одну).
 */
@Composable
private fun Info(
    m: MediaInfo, conn: Connection, accent: Color, eqHeight: Dp, frame: SpectrumFrame, bass: MutableFloatState,
    landscape: Boolean, titleLines: Int, modifier: Modifier, onInfo: (() -> Unit)? = null,
) {
    Column(modifier, verticalArrangement = Arrangement.Center) {
        if (!m.has) {
            Text("Сейчас ничего не играет", color = Glass.Text, fontSize = 24.sp, fontWeight = FontWeight.Light)
            Text("Включите музыку или видео на компьютере — здесь появится управление.", color = Glass.TextDim,
                fontSize = 14.sp, modifier = Modifier.padding(top = 6.dp))
            return@Column
        }
        // Статус и справа на той же линии — кнопка (i), если ПК прислал сведения об этом треке.
        Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
            NowPlayingStatus(m.playing, accent, Modifier.weight(1f))
            if (onInfo != null) InfoButton(onInfo)
        }
        Spacer(Modifier.height(4.dp))
        // Вертикальная акцентная черта слева от названия — рисуется сама, не перекомпоновывая текст.
        Box(Modifier.drawBehind { drawRect(accent, size = Size(3.dp.toPx(), size.height)) }.padding(start = 14.dp)) {
            // Смена трека — перекрёстное затухание названия, артиста и альбома.
            AnimatedContent(
                Triple(m.title, m.artist, m.album),
                transitionSpec = { fadeIn(tween(400)) togetherWith fadeOut(tween(250)) },
                label = "title",
            ) { (title, artist, album) ->
                Column {
                    Text(
                        title.ifBlank { "Без названия" }, color = Glass.Text, fontSize = 26.sp, fontWeight = FontWeight.SemiBold,
                        lineHeight = 30.sp, maxLines = titleLines, overflow = TextOverflow.Ellipsis,
                    )
                    if (artist.isNotBlank()) Text(
                        artist, color = Glass.Text, fontSize = 18.sp, fontWeight = FontWeight.Medium,
                        maxLines = 1, overflow = TextOverflow.Ellipsis, modifier = Modifier.padding(top = 2.dp),
                    )
                    if (album.isNotBlank()) Text(
                        album, color = Glass.TextDim, fontSize = 14.sp,
                        maxLines = 1, overflow = TextOverflow.Ellipsis, modifier = Modifier.padding(top = 2.dp),
                    )
                }
            }
        }
        // Горизонтально места по высоте мало — промежутки плотнее.
        val gapTimeline = if (landscape) 8.dp else 14.dp
        val gapEq = if (landscape) 6.dp else 12.dp
        val gapControls = if (landscape) 6.dp else 10.dp
        // Таймлайн есть не у всех плееров (и у старого ПК его нет) — тогда время и полосу прячем.
        // Нет длительности или позиции — таймлайна нет: прячем и время, и полосу.
        if (m.durMs != null && m.durMs > 0 && m.posMs != null) {
            Spacer(Modifier.height(gapTimeline))
            key(m.artKey, m.canSeek) { Timeline(m, conn, accent) }
        }
        Spacer(Modifier.height(gapEq))
        // weight(fill = false): эквалайзер хочет eqHeight, но уступает место, если экран низкий.
        Equalizer(frame, conn.spectrum, accent, Modifier.fillMaxWidth().weight(1f, fill = false).height(eqHeight), bass)
        Spacer(Modifier.height(gapControls))
        if (landscape) {
            // Горизонтально места по высоте мало: кнопки и громкость — одной строкой.
            Row(verticalAlignment = Alignment.CenterVertically) {
                Controls(m, conn, accent)
                Spacer(Modifier.width(18.dp))
                VolumeSlider(m, conn, Modifier.weight(1f), accent)
            }
        } else {
            Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.Center) { Controls(m, conn, accent) }
            Spacer(Modifier.height(8.dp))
            VolumeSlider(m, conn, Modifier.fillMaxWidth(), accent)
        }
    }
}

/**
 * Обложка с тонким контуром и свечением в цвет трека. Свечение реагирует на спектр, а рамка пульсирует на басах.
 */
@Composable
private fun MediaCover(
    cover: Cover?, accent: Color, playing: Boolean, frame: SpectrumFrame, bass: FloatState, size: Dp,
    bassGlow: Boolean, bassPulse: Boolean,
) {
    // Сглаженный бас для пульсации: подъём мгновенный, спад ~250 мс. Считается раз в кадр в корутине
    // (пока включено и играет), а читается только в graphicsLayer — экран не перекомпонуется.
    val pulse = remember { mutableFloatStateOf(0f) }
    LaunchedEffect(bassPulse, playing) {
        if (!(bassPulse && playing)) { pulse.floatValue = 0f; return@LaunchedEffect }
        while (true) {
            // Тишина: покадровый цикл не крутим — ждём, пока бас станет > 0 (snapshotFlow следит за состоянием).
            snapshotFlow { bass.floatValue }.first { it > 0f }
            var last = 0L // при каждом пробуждении — заново, чтобы первый dt не был «древним»
            while (true) {
                val now = withFrameNanos { it }
                val dt = if (last == 0L) 0f else (now - last) / 1e9f
                last = now
                val target = bass.floatValue.let { if (it < 0.004f) 0f else it } // крошечный бас = тишина
                val cur = pulse.floatValue
                // Подъём мгновенный; спад экспоненциальный: за 250 мс остаётся ~6% разницы (tau 90 мс).
                val next = if (target >= cur) target else cur + (target - cur) * (1f - kotlin.math.exp(-dt / 0.09f))
                val fixed = if (target == 0f && next < 0.002f) 0f else next
                if (fixed != cur) pulse.floatValue = fixed
                if (fixed == 0f && target == 0f) break // улеглось — снова ждём бас
            }
        }
    }
    val breath: State<Float>? = if (playing) {
        rememberInfiniteTransition(label = "breath").animateFloat(
            0f, 1f, infiniteRepeatable(tween(1500, easing = FastOutSlowInEasing), RepeatMode.Reverse), label = "breath",
        )
    } else null
    val shape = RoundedCornerShape(24.dp)
    Box(
        // Свой слой: дыхание и бас перерисовывают каждый кадр ТОЛЬКО рамку с обложкой, а не весь экран
        // (тексты, кнопки, ползунок). clip по умолчанию выключен — свечение за краями не обрезается.
        Modifier.size(size).graphicsLayer {
            val sc = 1f + 0.03f * pulse.floatValue // пульсация рамки вместе с обложкой
            scaleX = sc; scaleY = sc
        }.drawWithCache {
            val cr = CornerRadius(24.dp.toPx())
            val line = Stroke(1.dp.toPx())
            val w = this.size.width
            val h = this.size.height
            // Каждый источник лежит на контуре; поворот следует касательной даже в углах.
            val outline = android.graphics.Path().apply {
                addRoundRect(0f, 0f, w, h, cr.x, cr.y, android.graphics.Path.Direction.CW)
            }
            val measure = android.graphics.PathMeasure(outline, true)
            val count = frame.levels.size
            val spacing = measure.length / count
            val angles = FloatArray(count)
            val pos = FloatArray(2)
            val tangent = FloatArray(2)
            val origins = Array(count) { i ->
                measure.getPosTan((i + 0.5f) * spacing, pos, tangent)
                angles[i] = Math.toDegrees(kotlin.math.atan2(tangent[1], tangent[0]).toDouble()).toFloat()
                Offset(pos[0], pos[1])
            }
            val light = Brush.radialGradient(
                0f to accent.copy(alpha = 0.95f), 0.22f to accent.copy(alpha = 0.68f),
                0.55f to accent.copy(alpha = 0.23f), 1f to accent.copy(alpha = 0f),
                center = Offset.Zero, radius = 1f,
            )
            val reach = 28.dp.toPx()
            onDrawWithContent {
                val reactive = playing && bassGlow
                if (reactive) frame.tick.intValue
                val ambient = 0.12f + 0.05f * (breath?.value ?: 0.4f)
                for (i in origins.indices) {
                    val v = if (reactive) frame.levels[i] else 0f
                    val origin = origins[i]
                    // Соседние пятна перекрываются у основания. На пике свет вытягивается наружу.
                    withTransform({
                        translate(origin.x, origin.y)
                        rotate(angles[i], Offset.Zero)
                        scale(spacing * (0.98f - 0.32f * v), reach * (0.20f + v), Offset.Zero)
                    }) {
                        drawCircle(light, radius = 1f, center = Offset.Zero, alpha = ambient + 0.78f * v)
                    }
                }
                drawContent()
                drawRoundRect(accent.copy(alpha = 0.72f), cornerRadius = cr, style = line)
            }
        },
    ) {
        // Смена обложки: старая тает, новая проявляется с лёгким увеличением 0,96 → 1 (400 мс).
        AnimatedContent(
            cover,
            transitionSpec = {
                if (initialState != null && targetState != null && initialState?.key == targetState?.key) {
                    // Та же песня, пришла картинка получше (из интернета) — просто перекрёстное затухание.
                    fadeIn(tween(400)) togetherWith fadeOut(tween(400))
                } else {
                    // Новый трек: старая тает, новая проявляется с увеличением 0,96 → 1.
                    (fadeIn(tween(400)) + scaleIn(tween(400), initialScale = 0.96f)) togetherWith
                        (fadeOut(tween(300)) + scaleOut(tween(300), targetScale = 1.02f))
                }
            },
            label = "cover",
        ) { c ->
            if (c != null) {
                Image(c.full, null, Modifier.fillMaxSize().clip(shape), contentScale = ContentScale.Crop)
            } else {
                Box(Modifier.fillMaxSize().clip(shape).background(Color.Black.copy(alpha = 0.35f)), contentAlignment = Alignment.Center) {
                    AppIcon("music", Icons.Rounded.MusicNote, size * 0.3f, accent.copy(alpha = 0.6f))
                }
            }
        }
    }
}

/**
 * Время «0:30 – 1:47» и полоса прогресса. Позиция «едет» сама: раз в 250 мс пересчитываем по времени ПК
 * (MediaLogic.positionNow). Тикает только этот кусочек экрана и только пока трек играет.
 */
@Composable
private fun Timeline(m: MediaInfo, conn: Connection, accent: Color) {
    var now by remember { mutableLongStateOf(System.currentTimeMillis()) }
    LaunchedEffect(m.playing, m.posMs, m.atMs, m.rate) {
        now = System.currentTimeMillis()
        if (m.playing) while (true) { delay(250); now = System.currentTimeMillis() }
    }
    val dur = m.durMs ?: return
    val pos = m.positionNow(conn.pcClockOffsetMs, now) ?: 0L
    // Без анимации: за 250 мс полоса сдвигается меньше чем на пиксель, а анимация крутила бы кадры 60 раз/с.
    var preview by remember(m.artKey, m.canSeek) { mutableStateOf<Float?>(null) }
    val frac = preview ?: (pos.toFloat() / dur).coerceIn(0f, 1f)
    val shown = preview?.let { (it.toDouble() * dur).toLong() } ?: pos
    // Свой слой и постоянная ширина текста: смена цифр 4 раза/с перерисовывает только этот кусочек.
    Column(Modifier.fillMaxWidth().graphicsLayer()) {
    Text(
        "${fmtTime(shown)} – ${fmtTime(dur)}", color = Glass.Text.copy(alpha = 0.88f), fontSize = 15.sp,
        fontWeight = FontWeight.Medium, letterSpacing = 1.sp, maxLines = 1, modifier = Modifier.fillMaxWidth(),
        style = TextStyle(fontFeatureSettings = "tnum"), // цифры одной ширины — время не «дрожит»
    )
    Box(Modifier.fillMaxWidth().height(if (m.canSeek) 48.dp else 14.dp), contentAlignment = Alignment.Center) {
        Box(Modifier.fillMaxWidth().padding(horizontal = 5.dp).height(2.dp).drawBehind {
            val y = size.height / 2
            val x = size.width * if (layoutDirection == androidx.compose.ui.unit.LayoutDirection.Rtl) 1f - frac else frac
            val start = if (layoutDirection == androidx.compose.ui.unit.LayoutDirection.Rtl) size.width else 0f
            drawLine(Color.White.copy(alpha = 0.16f), Offset(0f, y), Offset(size.width, y), size.height)
            drawLine(accent, Offset(start, y), Offset(x, y), size.height)
            if (preview != null) drawCircle(accent, 4.dp.toPx(), Offset(x, y))
        })
        if (m.canSeek) {
            Slider(
                value = frac,
                onValueChange = { preview = it },
                onValueChangeFinished = {
                    preview?.let { conn.seek(m.artKey, (it.toDouble() * dur).toLong()) }
                    preview = null
                },
                modifier = Modifier.fillMaxSize().graphicsLayer { alpha = 0f },
            )
        }
    }
    }
}

/** m:ss, а для длинных — h:mm:ss. */
private fun fmtTime(ms: Long): String {
    val s = ms / 1000
    val h = s / 3600
    val mm = (s % 3600) / 60
    val ss = s % 60
    return if (h > 0) "%d:%02d:%02d".format(h, mm, ss) else "%d:%02d".format(mm, ss)
}

/** ⏮ ⏯ ⏭. «Играть/пауза» — в акцентном кольце, иконка меняется с затуханием и масштабом. */
@Composable
private fun Controls(m: MediaInfo, conn: Connection, accent: Color) {
    Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(10.dp)) {
        PressButton(56.dp, { conn.media("prev") }) { AppIcon("prev", Icons.Rounded.SkipPrevious, 34.dp, Glass.Text) }
        PressButton(
            68.dp, { conn.media("toggle") },
            Modifier.background(accent.copy(alpha = 0.16f), CircleShape).border(2.dp, accent, CircleShape),
        ) {
            AnimatedContent(
                m.playing,
                transitionSpec = {
                    (fadeIn(tween(220)) + scaleIn(tween(220), initialScale = 0.6f)) togetherWith
                        (fadeOut(tween(150)) + scaleOut(tween(150), targetScale = 0.6f))
                },
                label = "playPause",
            ) { playing ->
                if (playing) AppIcon("pause", Icons.Rounded.Pause, 36.dp, Glass.Text)
                else AppIcon("play", Icons.Rounded.PlayArrow, 40.dp, Glass.Text)
            }
        }
        PressButton(56.dp, { conn.media("next") }) { AppIcon("next", Icons.Rounded.SkipNext, 34.dp, Glass.Text) }
    }
}

/** Круглая кнопка с «нажатием»: пока палец на ней — масштаб 0,92 (только слой, без перекомпоновки). */
@Composable
private fun PressButton(size: Dp, onClick: () -> Unit, modifier: Modifier = Modifier, content: @Composable () -> Unit) {
    val source = remember { MutableInteractionSource() }
    val pressed by source.collectIsPressedAsState()
    val scale by animateFloatAsState(if (pressed) 0.92f else 1f, tween(110), label = "press")
    Box(
        Modifier.size(size).graphicsLayer { scaleX = scale; scaleY = scale }.clip(CircleShape).then(modifier)
            .clickable(interactionSource = source, indication = null, onClick = onClick),
        contentAlignment = Alignment.Center,
    ) { content() }
}

/**
 * Ползунок громкости Windows. Пока тянешь — значение своё (не дёргается от ответов ПК),
 * на ПК уходит не чаще раза в 60 мс; отпустил — снова показываем то, что сообщает ПК.
 * accent — цвет ползунка (по умолчанию белый, на «Медиа» — цвет обложки).
 */
@OptIn(androidx.compose.material3.ExperimentalMaterial3Api::class) // свои thumb/track у Slider — пока «экспериментальные»
@Composable
fun VolumeSlider(m: MediaInfo, conn: Connection, modifier: Modifier, accent: Color = Color.White) {
    val pcVolume = m.volume ?: return
    var dragging by remember { mutableStateOf(false) }
    var dragValue by remember { mutableFloatStateOf(pcVolume) }
    var lastSent by remember { mutableLongStateOf(0L) }
    val local = if (dragging) dragValue else pcVolume
    Row(modifier, verticalAlignment = Alignment.CenterVertically) {
        AppIcon(
            if (m.muted || local == 0f) "volume_off" else "volume",
            if (m.muted || local == 0f) Icons.AutoMirrored.Rounded.VolumeOff else Icons.AutoMirrored.Rounded.VolumeUp,
            22.dp, Glass.TextDim,
        )
        Slider(
            value = local,
            onValueChange = { v ->
                dragging = true; dragValue = v
                val t = System.currentTimeMillis()
                if (t - lastSent > 60) { conn.volume(v); lastSent = t }
            },
            onValueChangeFinished = { conn.volume(dragValue); dragging = false },
            colors = SliderDefaults.colors(thumbColor = accent, activeTrackColor = accent.copy(alpha = 0.9f), inactiveTrackColor = Color.White.copy(0.2f)),
            modifier = Modifier.weight(1f).padding(start = 8.dp),
            // Свой вид вместо стандартного Material 3 (там «палочка» вместо кружка и толстая дорожка):
            // круглый бегунок цвета акцента и тонкая дорожка 4 dp.
            thumb = { Box(Modifier.size(18.dp).background(accent, CircleShape)) },
            track = { st ->
                val span = st.valueRange.endInclusive - st.valueRange.start
                val f = if (span > 0f) ((st.value - st.valueRange.start) / span).coerceIn(0f, 1f) else 0f
                Box(Modifier.fillMaxWidth().height(4.dp).clip(CircleShape).background(Color.White.copy(0.2f))) {
                    Box(Modifier.fillMaxWidth(f).fillMaxHeight().background(accent.copy(alpha = 0.9f)))
                }
            },
        )
        Text("${(local * 100).toInt()}", color = Glass.TextDim, fontSize = 13.sp, modifier = Modifier.width(34.dp).padding(start = 6.dp))
    }
}
