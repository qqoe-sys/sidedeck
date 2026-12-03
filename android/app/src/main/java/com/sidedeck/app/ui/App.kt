package com.sidedeck.app.ui

import com.sidedeck.app.R
import androidx.compose.ui.res.stringResource
import androidx.activity.compose.BackHandler
import androidx.compose.animation.AnimatedContent
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.Crossfade
import androidx.compose.animation.EnterExitState
import androidx.compose.animation.animateColorAsState
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.ui.text.TextStyle
import androidx.compose.animation.core.FastOutSlowInEasing
import androidx.compose.animation.core.animateFloat
import androidx.compose.animation.core.tween
import androidx.compose.animation.core.updateTransition
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.scaleIn
import androidx.compose.animation.slideInVertically
import androidx.compose.animation.togetherWith
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.foundation.clickable
import androidx.compose.foundation.gestures.awaitEachGesture
import androidx.compose.foundation.gestures.awaitFirstDown
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.rounded.ArrowBack
import androidx.compose.material.icons.rounded.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.drawWithCache
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Rect
import androidx.compose.ui.geometry.RoundRect
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.drawscope.clipPath
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.input.pointer.PointerEventPass
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.layout.boundsInRoot
import androidx.compose.ui.layout.onGloballyPositioned
import androidx.compose.ui.layout.onSizeChanged
import androidx.compose.ui.layout.positionInRoot
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.IntSize
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.sidedeck.app.AUTO_LEAVE_MS
import com.sidedeck.app.LinkState
import com.sidedeck.app.MainViewModel
import com.sidedeck.app.UiState
import com.sidedeck.app.shouldLeaveMedia
import kotlinx.coroutines.delay
import android.os.SystemClock

/**
 * Режимы-экраны. icon — имя картинки (ic_mode_<icon>.png, если положишь свою), vector — заглушка,
 * tint — цвет свечения плитки на главном.
 */
enum class Mode(val titleRes: Int, val icon: String, val vector: ImageVector, val tint: Color) {
    Clock(R.string.sd_mode_clock, "mode_clock", Icons.Rounded.Schedule, Color(0xFF818CF8)),
    Media(R.string.sd_mode_media, "mode_media", Icons.Rounded.MusicNote, Color(0xFFA78BFA)),
    // Бывший режим «Игры · FPS»: теперь FPS — часть «Датчиков». Оставлен, чтобы сохранённый Game открывал «Датчики».
    Game(R.string.sd_mode_game, "mode_game", Icons.Rounded.SportsEsports, Color(0xFF4ADE80)),
    Sensors(R.string.sd_mode_sensors, "mode_sensors", Icons.Rounded.Thermostat, Color(0xFFFB923C)),
    Tiles(R.string.sd_mode_tiles, "mode_tiles", Icons.Rounded.GridView, Color(0xFF38BDF8)),
    Touchpad(R.string.sd_mode_touchpad, "mode_touchpad", Icons.Rounded.TouchApp, Color(0xFF34D399)),
    Screen(R.string.sd_mode_screen, "mode_screen", Icons.Rounded.DesktopWindows, Color(0xFFF472B6)),
    Settings(R.string.sd_mode_settings, "mode_settings", Icons.Rounded.Settings, Color(0xFFCBD5E1)),
}

@Composable
fun SideDeckApp(vm: MainViewModel, state: UiState) {
    MaterialTheme(
        colorScheme = darkColorScheme(primary = Glass.Accent, onPrimary = Color(0xFF1E1B4B), surface = Color(0xFF1B1F33)),
        typography = AppTypography,
    ) {
        var mode by rememberSaveable { mutableStateOf<Mode?>(Mode.Clock) } // null = главный экран
        // Сохранённый старый режим «Игры · FPS» (после обновления) открывает объединённые «Датчики»
        LaunchedEffect(mode) { if (mode == Mode.Game) mode = Mode.Sensors }
        // Запуск с --es mode … (ярлык, проверка по adb): открыть этот режим и забыть просьбу.
        val requested by vm.openMode.collectAsStateWithLifecycle()
        LaunchedEffect(requested) {
            val name = requested ?: return@LaunchedEffect
            if (name == "home") mode = null
            else Mode.entries.firstOrNull { it.name.equals(name, ignoreCase = true) }?.let { mode = it }
            vm.openMode.value = null
        }
        val autoMedia by vm.autoMedia.collectAsStateWithLifecycle()
        var sawSession by rememberSaveable { mutableStateOf(false) }
        // Свежее значение «плеер есть» для долгого ожидания внутри эффекта (state в нём устарел бы)
        val hasNow by rememberUpdatedState(state.media.has)
        var wasConnected by rememberSaveable { mutableStateOf(false) }
        var offlineSettings by rememberSaveable { mutableStateOf(false) }
        val connected = state.link == LinkState.Connected
        LaunchedEffect(connected) {
            if (connected) {
                wasConnected = true
                offlineSettings = false
            }
        }
        LaunchedEffect(autoMedia, state.link, state.media.has, state.media.playing) {
            if (!autoMedia || state.link != LinkState.Connected) {
                sawSession = false
            } else {
                if (mode == Mode.Clock && state.media.has && state.media.playing) mode = Mode.Media
                else if (mode == Mode.Media && !state.media.has && sawSession) {
                    // Плеера нет: не уходим сразу (трек мог просто грузиться). Ждём 5 с;
                    // если сеанс вернётся, эффект перезапустится и ожидание отменится.
                    val since = SystemClock.elapsedRealtime()
                    delay(AUTO_LEAVE_MS)
                    // Уходим, только если за это время пользователь не открыл другой режим
                    if (mode == Mode.Media && shouldLeaveMedia(hasNow, true, since, SystemClock.elapsedRealtime())) mode = Mode.Clock
                }
                sawSession = state.media.has
            }
        }
        val custom by vm.background.collectAsStateWithLifecycle()
        val bgMode by vm.bgMode.collectAsStateWithLifecycle()
        val backgroundBlur by vm.backgroundBlur.collectAsStateWithLifecycle()
        // Обои ПК приходят JPEG-ом — раскодируем один раз на каждую новую картинку.
        val wallpaper = remember(state.wallpaper) {
            state.wallpaper?.let { android.graphics.BitmapFactory.decodeByteArray(it, 0, it.size) }
        }
        val bg = when (bgMode) { "windows" -> wallpaper; "custom" -> custom; else -> null }
        // Обложка трека: раскодируется и красится (акцент, копия для фона) в фоне, один раз на новую картинку.
        val cover = rememberCover(state.media.art, state.media.artKey)
        val mediaSilk by vm.mediaSilk.collectAsStateWithLifecycle()
        val tileBounds = remember { mutableMapOf<Mode, ModeTileOrigin>() }
        var rootPosition by remember { mutableStateOf(Offset.Zero) }
        var viewport by remember { mutableStateOf(IntSize.Zero) }
        var revealOrigin by remember { mutableStateOf<ModeTileOrigin?>(null) }
        fun returnHome() {
            revealOrigin = mode?.let(tileBounds::get)
            mode = null
        }
        Box(Modifier.fillMaxSize().onSizeChanged { viewport = it }.onGloballyPositioned { rootPosition = it.positionInRoot() }) {
            // Обои ПК — всегда размыты (как стекло поверх рабочего стола). Своя картинка на часах — чёткая.
            // Второй экран сам закрывает фон видео — там фон не рисуем вовсе.
            // На «Медиа» фон — живой «шёлк» в цветах обложки или размытая обложка; переход между фонами — плавный.
            if (mode != Mode.Screen) Crossfade(mode == Mode.Media && connected, animationSpec = tween(600), label = "backdrop") { media ->
                val normal = @Composable { Backdrop(bg, blurred = backgroundBlur && (bgMode == "windows" || mode != Mode.Clock)) }
                if (media) MediaBackdrop(cover, silk = mediaSilk, playing = state.media.playing, blurred = backgroundBlur, fallback = normal) else normal()
            }
            when {
                offlineSettings -> ModeFrame({ offlineSettings = false }, autoHide = false) { SettingsMode(vm) }
                mode == Mode.Settings && !connected -> ModeFrame(::returnHome, autoHide = false) { SettingsMode(vm) }
                connected -> {
                    val navigation = updateTransition(mode, label = "mode")
                    Box(Modifier.fillMaxSize()) {
                        navigation.AnimatedContent(
                            modifier = Modifier.fillMaxSize(),
                            transitionSpec = {
                                (fadeIn(tween(MODE_REVEAL_MS)) togetherWith fadeOut(tween(MODE_REVEAL_MS))).apply {
                                    targetContentZIndex = if (targetState == null) -1f else 0f
                                }
                            },
                            // Game и Sensors — один экран: без второй копии «Датчиков» (иначе её уход прислал бы gameOn(false))
                            contentKey = { when (it) { Mode.Media -> Mode.Clock; Mode.Game -> Mode.Sensors; else -> it } },
                        ) { current ->
                            if (current == null) {
                                HomeScreen(
                                    state, cover?.takeIf { it.key == state.media.artKey },
                                    onTilePositioned = { tile, bounds ->
                                        tileBounds[tile] = ModeTileOrigin(tile, bounds.translate(-rootPosition), viewport)
                                    },
                                    open = { tile ->
                                        if (mode == null) {
                                            revealOrigin = tileBounds[tile]
                                            mode = tile
                                        }
                                    },
                                )
                            } else {
                                val origin = revealOrigin?.takeIf { it.mode == current && it.viewport == viewport && current != Mode.Screen }
                                val reveal = transition.animateFloat(
                                    transitionSpec = { tween(MODE_REVEAL_MS, easing = FastOutSlowInEasing) },
                                    label = "modeReveal",
                                ) { if (it == EnterExitState.Visible) 1f else 0f }
                                Box(Modifier.fillMaxSize().revealFromTile(origin?.bounds, current.tint, reveal)) {
                                    when (current) {
                                        Mode.Clock, Mode.Media -> ClockMediaMode(
                                            media = current == Mode.Media, vm = vm, state = state, cover = cover, onBack = ::returnHome,
                                        )
                                        Mode.Game, Mode.Sensors -> {
                                            val controls = rememberAutoHide()
                                            ModeFrame(::returnHome, autoHideState = controls) {
                                                SensorsMode(state, vm.conn, controls.visible)
                                            }
                                        }
                                        Mode.Tiles -> ModeFrame(::returnHome) { TilesMode(state, vm.conn) }
                                        Mode.Touchpad -> ModeFrame(::returnHome) { TouchpadMode(vm) }
                                        Mode.Screen -> ModeFrame(::returnHome) { ScreenMode(vm.conn, ::returnHome) }
                                        Mode.Settings -> ModeFrame(::returnHome, autoHide = false) { SettingsMode(vm) }
                                    }
                                }
                            }
                        }
                        val involvesHome = navigation.currentState == null || navigation.targetState == null
                        if (involvesHome && (navigation.isRunning || navigation.currentState != navigation.targetState)) {
                            // Отрисовка уже обрезана рамкой плитки, область касания — ещё нет.
                            Box(Modifier.matchParentSize().pointerInput(Unit) {
                                awaitPointerEventScope {
                                    while (true) {
                                        awaitPointerEvent(PointerEventPass.Initial).changes.forEach { it.consume() }
                                    }
                                }
                            })
                        }
                    }
                }
            }
            AnimatedVisibility(
                visible = !connected && !offlineSettings && mode != Mode.Settings,
                enter = fadeIn(tween(220)), exit = fadeOut(tween(380)),
            ) {
                ConnectScreen(state, wasConnected, vm.conn::sendCode) { offlineSettings = true }
            }
        }
    }
}

private const val MODE_REVEAL_MS = 380
private data class ModeTileOrigin(val mode: Mode, val bounds: Rect, val viewport: IntSize)

private fun Modifier.revealFromTile(tile: Rect?, accent: Color, progress: State<Float>): Modifier {
    if (tile == null || tile.isEmpty) return this
    return drawWithCache {
        val outline = Path()
        val tileRadius = 24.dp.toPx()
        onDrawWithContent {
            val fraction = progress.value
            if (fraction >= 1f) {
                drawContent()
            } else {
                val remaining = 1f - fraction
                val bounds = Rect(
                    left = tile.left * remaining,
                    top = tile.top * remaining,
                    right = tile.right * remaining + size.width * fraction,
                    bottom = tile.bottom * remaining + size.height * fraction,
                )
                outline.rewind()
                outline.addRoundRect(RoundRect(bounds, CornerRadius(tileRadius * remaining)))
                clipPath(outline) {
                    drawRect(Color(0xFF202637).copy(alpha = remaining * 0.88f))
                    drawRect(accent.copy(alpha = remaining * 0.18f))
                    this@onDrawWithContent.drawContent()
                }
            }
        }
    }
}

@Composable
private fun ClockMediaMode(media: Boolean, vm: MainViewModel, state: UiState, cover: Cover?, onBack: () -> Unit) {
    val seconds by vm.clockSeconds.collectAsStateWithLifecycle()
    val h24 by vm.clockH24.collectAsStateWithLifecycle()
    val sway by vm.clockSway.collectAsStateWithLifecycle()
    val dust by vm.clockDust.collectAsStateWithLifecycle()
    val ambient by vm.clockAmbient.collectAsStateWithLifecycle()
    val glow by vm.mediaBassGlow.collectAsStateWithLifecycle()
    val pulse by vm.mediaBassPulse.collectAsStateWithLifecycle()
    val silk by vm.mediaSilk.collectAsStateWithLifecycle()
    val vinyl by vm.mediaVinyl.collectAsStateWithLifecycle()
    val page2 by vm.mediaPage2.collectAsStateWithLifecycle()

    // Страница листалки «Медиа» (0 — плеер, 1 — текст песни / анализатор). Вне «Медиа» всегда 0.
    var page by remember { mutableIntStateOf(0) }
    LaunchedEffect(media) { if (!media) page = 0 }

    val hideState = rememberAutoHide()
    ModeFrame(onBack, autoHideState = hideState, settings = {
        if (media) {
            SettingSwitch(stringResource(R.string.sd_live_bg), silk, vm::setMediaSilk)
            SettingSwitch(stringResource(R.string.sd_vinyl), vinyl, vm::setMediaVinyl)
            SettingSwitch(stringResource(R.string.sd_bpm_page), page2 == "analyzer") { vm.setMediaPage2(if (it) "analyzer" else "lyrics") }
            SettingSwitch(stringResource(R.string.sd_bass_glow), glow, vm::setMediaBassGlow)
            SettingSwitch(stringResource(R.string.sd_bass_pulse), pulse, vm::setMediaBassPulse)
        } else {
            SettingSwitch(stringResource(R.string.sd_seconds), seconds, vm::setClockSeconds)
            SettingSwitch(stringResource(R.string.sd_clock_h24), h24, vm::setClockH24)
            SettingSwitch(stringResource(R.string.sd_sway), sway, vm::setClockSway)
            SettingSwitch(stringResource(R.string.sd_dust), dust, vm::setClockDust)
            SettingSwitch(stringResource(R.string.sd_dim_30), ambient, vm::setClockAmbient)
        }
    }) {
        ClockMode(
            seconds, h24, sway, dust, docked = media, dockHidden = media && page == 1, ambientEnabled = ambient, touchActivity = hideState.activity,
        ) {
            AnimatedVisibility(
                visible = media,
                enter = fadeIn(tween(320, delayMillis = 140)) + scaleIn(tween(420, delayMillis = 100), initialScale = 0.98f),
                exit = fadeOut(tween(180)),
            ) { MediaMode(state, vm.conn, cover, glow, pulse, vinyl, page2, vm::setMediaPage2) { page = it } }
        }
    }
}

/**
 * Круглая стеклянная кнопка с иконкой.
 * enabled = false — кнопка вообще не ловит касания (обработчик не ставится), и они достаются экрану под ней.
 */
@Composable
fun GlassIconButton(
    icon: String, vector: ImageVector, modifier: Modifier = Modifier, size: Int = 44,
    enabled: Boolean = true, onClick: () -> Unit,
) {
    val source = remember { MutableInteractionSource() }
    Box(
        modifier.size(size.dp).springPress(source, 0.88f).glass(CircleShape)
            .then(if (enabled) Modifier.clickable(interactionSource = source, indication = ripple(), onClick = onClick) else Modifier),
        contentAlignment = Alignment.Center,
    ) { AppIcon(icon, vector, size = (size * 0.5f).dp) }
}

/**
 * Обёртка режима: системная «Назад» и стеклянная кнопка ← в углу возвращают на главный.
 * settings != null — справа сверху шестерёнка с выпадающей панелью (строки — SettingSwitch).
 * Кнопки прячутся через 4 с без касаний и появляются от любого касания; само касание при этом
 * доходит до экрана как обычно.
 */
@Composable
fun ModeFrame(
    onBack: () -> Unit,
    settings: (@Composable ColumnScope.() -> Unit)? = null,
    autoHide: Boolean = true, // false — кнопка «назад» не прячется (экран настроек)
    autoHideState: AutoHideState? = null,
    content: @Composable () -> Unit,
) {
    BackHandler(onBack = onBack)
    val hideState = autoHideState ?: rememberAutoHide()
    // Здесь visible НЕ читаем — иначе каждое появление/скрытие перерисовывало бы весь экран режима.
    Box(Modifier.fillMaxSize().autoHideTouches(hideState)) {
        content()
        FrameButtons(hideState, onBack, settings, alwaysShow = !autoHide)
    }
}

/** Слой кнопок рамки: только он зависит от видимости и от того, открыта ли панель. */
@Composable
private fun FrameButtons(autoHide: AutoHideState, onBack: () -> Unit, settings: (@Composable ColumnScope.() -> Unit)?, alwaysShow: Boolean = false) {
    var panelOpen by remember { mutableStateOf(false) }
    // Пока панель открыта — кнопки не прячем. Закрыли — отсчёт 4 с начинается заново.
    val shown = alwaysShow || autoHide.visible || panelOpen
    fun closePanel() { panelOpen = false; autoHide.poke() }
    // «Назад» при открытой панели сначала закрывает панель (последний BackHandler главнее).
    BackHandler(enabled = panelOpen) { closePanel() }

    Box(Modifier.fillMaxSize()) {
        if (panelOpen) {
            // Тап мимо видимой панели закрывает её и дальше не идёт — единственное место, где касание
            // «съедается», потому что панель на экране и человек явно хочет её убрать.
            Box(
                Modifier.fillMaxSize().pointerInput(Unit) {
                    awaitEachGesture {
                        awaitFirstDown(requireUnconsumed = false).consume()
                        closePanel()
                    }
                },
            )
        }
        FadingButton(shown, Modifier.align(Alignment.TopStart)) { enabled ->
            GlassIconButton("back", Icons.AutoMirrored.Rounded.ArrowBack, Modifier.padding(14.dp), enabled = enabled, onClick = onBack)
        }
        if (settings != null) {
            FadingButton(shown, Modifier.align(Alignment.TopEnd)) { enabled ->
                GlassIconButton(
                    "settings", Icons.Rounded.Settings, Modifier.padding(14.dp), enabled = enabled,
                    onClick = { if (panelOpen) closePanel() else panelOpen = true },
                )
            }
            AnimatedVisibility(
                panelOpen,
                // Под шестерёнкой: 14 отступ + 44 кнопка + 6 зазор.
                Modifier.align(Alignment.TopEnd).padding(top = 64.dp, end = 14.dp, bottom = 14.dp),
                enter = fadeIn(tween(AUTO_HIDE_FADE_MS)) + slideInVertically(tween(AUTO_HIDE_FADE_MS)) { -it / 8 },
                exit = fadeOut(tween(AUTO_HIDE_FADE_MS)),
            ) { ScreenSettingsPanel(content = settings) }
        }
    }
}

/**
 * Кнопка, которая плавно (300 мс) появляется и исчезает. Как только кнопка начала прятаться,
 * enabled = false — полупрозрачную исчезающую кнопку уже не нажать, касание уходит экрану.
 */
@Composable
internal fun FadingButton(shown: Boolean, modifier: Modifier, button: @Composable (enabled: Boolean) -> Unit) {
    AnimatedVisibility(
        shown, modifier,
        enter = fadeIn(tween(AUTO_HIDE_FADE_MS)), exit = fadeOut(tween(AUTO_HIDE_FADE_MS)),
    ) { button(shown) }
}

/** Главный экран: стеклянные плитки режимов. Колонок 3 горизонтально, 2 вертикально. */
private val homeModes = listOf(Mode.Media, Mode.Sensors, Mode.Clock, Mode.Tiles, Mode.Touchpad, Mode.Screen, Mode.Settings)

@Composable
private fun HomeScreen(
    state: UiState, cover: Cover?, onTilePositioned: (Mode, Rect) -> Unit, open: (Mode) -> Unit,
) {
    BoxWithConstraints(Modifier.fillMaxSize().padding(16.dp)) {
        val landscape = maxWidth > maxHeight
        val cols = if (landscape) 4 else 2
        Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
            Row(
                Modifier.cascadeIn(0, baseDelayMs = 0).glass(CircleShape).padding(horizontal = 12.dp, vertical = 6.dp),
                verticalAlignment = Alignment.CenterVertically,
            ) {
                Box(Modifier.size(7.dp).clip(CircleShape).background(Color(0xFF4ADE80)))
                Spacer(Modifier.width(8.dp))
                AppIcon(if (state.via == "USB") "usb" else "wifi", if (state.via == "USB") Icons.Rounded.Usb else Icons.Rounded.Wifi, 16.dp, Glass.TextDim)
                Spacer(Modifier.width(6.dp))
                Text(state.pcName, color = Glass.TextDim, fontSize = 13.sp, fontWeight = FontWeight.Medium, maxLines = 1, overflow = TextOverflow.Ellipsis)
            }
            Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(10.dp)) {
                homeModes.chunked(cols).forEachIndexed { index, row ->
                    Row(Modifier.weight(if (index == 0) 1.30f else 1f), horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                        row.forEachIndexed { column, item ->
                            val liveTile = item == Mode.Media || item == Mode.Sensors
                            val weight = if (landscape && index == 0) { if (liveTile) 1.22f else 0.78f } else 1f
                            // Каскад — по диагонали: строка + столбец, чтобы плитки «волной» шли из левого верхнего угла.
                            // Он стоит ПОСЛЕ onGloballyPositioned: сдвиг слоя не искажает рамку плитки для перехода в режим.
                            ModeTile(
                                item, state, cover,
                                Modifier.weight(weight).fillMaxHeight().onGloballyPositioned { onTilePositioned(item, it.boundsInRoot()) }
                                    .cascadeIn(1 + index + column),
                            ) { open(item) }
                        }
                    }
                }
            }
        }
    }
}

@Composable
private fun ModeTile(mode: Mode, state: UiState, cover: Cover?, modifier: Modifier, onClick: () -> Unit) {
    val activeTrack = mode == Mode.Media && state.media.has
    val tint = if (activeTrack) cover?.accent ?: mode.tint else mode.tint
    val shape = androidx.compose.foundation.shape.RoundedCornerShape(24.dp)
    val source = remember { MutableInteractionSource() }
    BoxWithConstraints(
        modifier.springPress(source).glass(shape)
            .background(Brush.verticalGradient(listOf(tint.copy(alpha = 0.18f), Color.Transparent)))
            .clickable(interactionSource = source, indication = ripple(), onClick = onClick)
            .padding(12.dp),
    ) {
        val showSummary = maxHeight >= 66.dp
        val titleSize = if (maxWidth < 120.dp) 14.sp else 17.sp
        val iconSize = if (showSummary) 32.dp else 24.dp
        AppIcon(mode.icon, mode.vector, iconSize, tint)
        // Живые плитки: у «Медиа» прыгает эквалайзер, пока играет музыка; у «Датчиков» — мини-график загрузки GPU.
        // Справа сверху, где у «Медиа» может стоять обложка, — поэтому эквалайзер смещаем левее неё.
        if (mode == Mode.Media && activeTrack && state.media.playing && maxWidth > 84.dp) {
            val withCover = cover != null && maxHeight > 88.dp
            MiniEqualizer(
                state.media.playing, tint,
                Modifier.align(Alignment.TopEnd).padding(top = 6.dp, end = if (withCover) 56.dp else 4.dp).size(width = 18.dp, height = 16.dp),
            )
        }
        if (mode == Mode.Sensors && showSummary && maxWidth > 110.dp && state.gpuTrend.size >= 2) {
            LoadTrace(
                state.gpuTrend, tint,
                Modifier.align(Alignment.TopEnd).padding(top = 4.dp).size(width = (maxWidth * 0.45f).coerceAtMost(120.dp), height = 30.dp),
                capacity = com.sidedeck.app.GPU_TREND_SIZE,
            )
        }
        if (activeTrack && cover != null && maxWidth > 84.dp && maxHeight > 88.dp) {
            Image(
                cover.full, contentDescription = null,
                modifier = Modifier.align(Alignment.TopEnd).size(44.dp).clip(androidx.compose.foundation.shape.RoundedCornerShape(11.dp)),
                contentScale = ContentScale.Crop,
            )
        }
        Column(Modifier.align(Alignment.BottomStart)) {
            Text(stringResource(mode.titleRes), color = Glass.Text, fontSize = titleSize,
                fontWeight = FontWeight.SemiBold, maxLines = 1, overflow = TextOverflow.Ellipsis)
            if (showSummary) {
                when (mode) {
                    Mode.Media -> Text(
                        if (activeTrack) state.media.title.ifBlank { stringResource(R.string.sd_untitled) } else stringResource(R.string.sd_no_track),
                        color = Glass.TextDim, fontSize = 12.sp, maxLines = 1, overflow = TextOverflow.Ellipsis,
                    )
                    Mode.Sensors -> {
                        val color by animateColorAsState(tempColor(state.sensors.gpuTemp), tween(450), label = "tileTemp")
                        RollingText(
                            "GPU " + fmt(state.sensors.gpuTemp, " °C"),
                            TextStyle(color = color, fontSize = 13.sp, fontWeight = FontWeight.Medium, fontFamily = Manrope),
                        )
                    }
                    else -> Unit
                }
            }
        }
    }
}

/** Экран связи остаётся поверх прежнего режима, пока завершается переход. */
@Composable
private fun ConnectScreen(state: UiState, reconnecting: Boolean, sendCode: (String) -> Unit, openSettings: () -> Unit) {
    var code by remember { mutableStateOf("") }
    val link = state.link
    Box(
        Modifier.fillMaxSize().background(Color(0xFF0F1722).copy(alpha = 0.97f)).padding(14.dp),
        contentAlignment = Alignment.Center,
    ) {
        Column(
            Modifier.widthIn(max = 470.dp).glass(fill = Color(0xFF182333))
                .verticalScroll(rememberScrollState()).padding(horizontal = 22.dp, vertical = 14.dp),
            horizontalAlignment = Alignment.CenterHorizontally,
        ) {
            AnimatedContent(
                targetState = link,
                transitionSpec = { fadeIn(tween(230, delayMillis = 70)) togetherWith fadeOut(tween(130)) },
                label = "connectionPhase",
            ) { phase ->
                Column(Modifier.fillMaxWidth(), horizontalAlignment = Alignment.CenterHorizontally) {
                    when (phase) {
                        LinkState.NeedCode -> {
                            AppIcon("pair", Icons.Rounded.Key, 32.dp, Glass.Accent)
                            Spacer(Modifier.height(8.dp))
                            Text(stringResource(R.string.sd_enter_code), color = Glass.Text, fontSize = 20.sp, fontWeight = FontWeight.SemiBold)
                            Text(
                                stringResource(R.string.sd_code_hint),
                                color = Glass.TextDim, fontSize = 13.sp, textAlign = TextAlign.Center,
                            )
                            Spacer(Modifier.height(12.dp))
                            OutlinedTextField(
                                code, { v -> code = v.filter(Char::isDigit).take(6) }, singleLine = true,
                                label = { Text(stringResource(R.string.sd_pairing_code)) },
                                textStyle = LocalTextStyle.current.copy(fontSize = 24.sp, color = Glass.Text, textAlign = TextAlign.Center, letterSpacing = 5.sp),
                                keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.NumberPassword),
                            )
                            Spacer(Modifier.height(8.dp))
                            Button(onClick = { sendCode(code) }, enabled = code.length == 6 && link == LinkState.NeedCode) {
                                Text(stringResource(R.string.sd_connect))
                            }
                            val error = when (state.errorCode) {
                                "bad_code" -> stringResource(R.string.sd_bad_code)
                                "locked" -> stringResource(R.string.sd_code_locked)
                                else -> state.error
                            }
                            error?.let { Text(it, color = Glass.Danger, textAlign = TextAlign.Center, modifier = Modifier.padding(top = 8.dp)) }
                        }
                        else -> {
                            val ready = phase == LinkState.Connected
                            // Пока ищем ПК — радар: от значка расходятся кольца. Нашли — галочка.
                            if (ready) AppIcon("connected", Icons.Rounded.CheckCircle, 34.dp, Color(0xFF87E1D2))
                            else RadarPulse(Color(0xFF87E1D2), Modifier.size(84.dp)) {
                                AppIcon(if (state.via == "USB") "usb" else "wifi",
                                    if (state.via == "USB") Icons.Rounded.Usb else Icons.Rounded.Wifi, 22.dp, Color(0xFF87E1D2))
                            }
                            Spacer(Modifier.height(if (ready) 12.dp else 4.dp))
                            val title = when {
                                ready -> stringResource(R.string.sd_pc_connected)
                                reconnecting -> stringResource(R.string.sd_reconnecting)
                                phase == LinkState.Connecting -> stringResource(R.string.sd_connecting)
                                else -> stringResource(R.string.sd_discovering)
                            }
                            Text(title, color = Glass.Text, fontSize = 20.sp, fontWeight = FontWeight.SemiBold, textAlign = TextAlign.Center)
                            val detail = when {
                                ready -> state.pcName
                                reconnecting -> stringResource(R.string.sd_reconnect_hint)
                                phase == LinkState.Connecting -> stringResource(R.string.sd_waiting_pc)
                                else -> stringResource(R.string.sd_find_pc_hint)
                            }
                            if (detail.isNotBlank()) Text(
                                detail, color = Glass.TextDim, fontSize = 13.sp, textAlign = TextAlign.Center,
                                modifier = Modifier.padding(top = 6.dp),
                            )
                        }
                    }
                }
            }
            if (link != LinkState.Connected) TextButton(onClick = openSettings) { Text(stringResource(R.string.sd_mode_settings), color = Glass.Accent) }
        }
    }
}
