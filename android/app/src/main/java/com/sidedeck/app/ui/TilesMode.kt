package com.sidedeck.app.ui

import com.sidedeck.app.R
import androidx.compose.ui.res.stringResource
import androidx.activity.compose.BackHandler
import androidx.compose.animation.core.Animatable
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.tween
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.interaction.collectIsPressedAsState
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyRow
import androidx.compose.foundation.lazy.grid.GridCells
import androidx.compose.foundation.lazy.grid.LazyVerticalGrid
import androidx.compose.foundation.lazy.grid.items
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.rounded.KeyboardArrowLeft
import androidx.compose.material.icons.automirrored.rounded.KeyboardArrowRight
import androidx.compose.material.icons.automirrored.rounded.VolumeDown
import androidx.compose.material.icons.automirrored.rounded.VolumeOff
import androidx.compose.material.icons.automirrored.rounded.VolumeUp
import androidx.compose.material.icons.rounded.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.drawWithCache
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Rect
import androidx.compose.ui.geometry.RoundRect
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.ImageBitmap
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.PathMeasure
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.sidedeck.app.Connection
import com.sidedeck.app.Tile
import com.sidedeck.app.UiState
import java.util.UUID
import kotlinx.coroutines.launch

fun parseColor(hex: String): Color =
    runCatching { Color(android.graphics.Color.parseColor(hex)) }.getOrDefault(Color(0xFF64748B))

/** Готовое действие: что нажать на ПК и как выглядит кнопка. */
data class Preset(val key: String, val title: String, val type: String, val value: String, val vector: ImageVector, val color: String)

val Presets = listOf(
    Preset("act_playpause", "Пауза / играть", "media", "toggle", Icons.Rounded.PlayCircle, "#8B5CF6"),
    Preset("act_next", "Следующий трек", "media", "next", Icons.Rounded.SkipNext, "#8B5CF6"),
    Preset("act_prev", "Предыдущий трек", "media", "prev", Icons.Rounded.SkipPrevious, "#8B5CF6"),
    Preset("act_mute", "Выключить звук", "media", "mute", Icons.AutoMirrored.Rounded.VolumeOff, "#EF4444"),
    Preset("act_volup", "Громче", "media", "volup", Icons.AutoMirrored.Rounded.VolumeUp, "#06B6D4"),
    Preset("act_voldown", "Тише", "media", "voldown", Icons.AutoMirrored.Rounded.VolumeDown, "#06B6D4"),
    Preset("act_taskmgr", "Диспетчер задач", "keys", "ctrl+shift+esc", Icons.Rounded.QueryStats, "#0F766E"),
    Preset("act_desktop", "Свернуть всё", "keys", "win+d", Icons.Rounded.Minimize, "#6366F1"),
    Preset("act_screenshot", "Скриншот области", "keys", "win+shift+s", Icons.Rounded.Screenshot, "#F59E0B"),
    Preset("act_explorer", "Проводник", "keys", "win+e", Icons.Rounded.Folder, "#EAB308"),
    Preset("act_discordmic", "Микрофон в Discord", "keys", "ctrl+shift+m", Icons.Rounded.MicOff, "#5865F2"),
)
private val PresetByKey = Presets.associateBy { it.key }
private val LinkVector = Icons.Rounded.Link
private val KeysVector = Icons.Rounded.Keyboard

/** Картинка кнопки: иконка программы из Windows, значок действия или эмодзи (у старых кнопок). */
@Composable
fun TileIcon(t: Tile, size: Dp) {
    val img: ImageBitmap? = remember(t.image) {
        t.image?.let { runCatching { android.util.Base64.decode(it, 0) }.getOrNull() }
            ?.let { android.graphics.BitmapFactory.decodeByteArray(it, 0, it.size)?.asImageBitmap() }
    }
    when {
        img != null -> Image(img, null, Modifier.size(size))
        PresetByKey[t.icon] != null -> AppIcon(t.icon, PresetByKey.getValue(t.icon).vector, size * 0.8f, Glass.Text)
        t.icon == "act_link" || t.type == "url" -> AppIcon("act_link", LinkVector, size * 0.8f, Glass.Text)
        t.icon == "act_keys" -> AppIcon("act_keys", KeysVector, size * 0.8f, Glass.Text)
        t.icon.isNotBlank() -> Text(t.icon, fontSize = (size.value * 0.75f).sp)
        else -> AppIcon("app", Icons.Rounded.Apps, size * 0.8f, Glass.Text)
    }
}

/**
 * Кнопки. Тап — выполнить на ПК. Последняя плитка-шестерёнка открывает настройку:
 * программы Windows, готовые действия, ссылки, порядок и удаление.
 */
@Composable
fun TilesMode(state: UiState, conn: Connection) {
    var setup by remember { mutableStateOf(false) }
    if (setup) { TilesSetup(state, conn) { setup = false }; return }

    BoxWithConstraints(Modifier.fillMaxSize().padding(start = 16.dp, end = 16.dp, top = 70.dp, bottom = 16.dp)) {
        val cols = (maxWidth / 150.dp).toInt().coerceIn(2, 6)
        LazyVerticalGrid(GridCells.Fixed(cols), horizontalArrangement = Arrangement.spacedBy(12.dp), verticalArrangement = Arrangement.spacedBy(12.dp)) {
            items(state.tiles, key = { it.id }) { tile ->
                DeckKey(tile, Modifier.animateItem()) { conn.press(tile.id) }
            }
        }
        if (state.tiles.isEmpty()) Text(
            stringResource(R.string.sd_tiles_empty),
            color = Glass.TextDim, fontSize = 15.sp, textAlign = TextAlign.Center, modifier = Modifier.align(Alignment.Center).padding(24.dp),
        )
        state.error?.let { Text(it, color = Glass.Danger, modifier = Modifier.align(Alignment.BottomCenter).glass(CircleShape).padding(horizontal = 16.dp, vertical = 8.dp)) }
    }
    // Настройка кнопок — шестерёнка в правом верхнем углу (как в тачпаде).
    Box(Modifier.fillMaxSize()) {
        GlassIconButton("settings_tiles", Icons.Rounded.Settings, Modifier.align(Alignment.TopEnd).padding(14.dp)) { setup = true }
    }
}

@Composable
private fun DeckKey(tile: Tile, modifier: Modifier, onClick: () -> Unit) {
    val shape = RoundedCornerShape(22.dp)
    val tint = remember(tile.color) { parseColor(tile.color) }
    val interaction = remember { MutableInteractionSource() }
    val pressed by interaction.collectIsPressedAsState()
    val travel = animateFloatAsState(if (pressed) 1f else 0f, tween(if (pressed) 80 else 170), label = "keyTravel")
    val flash = remember { Animatable(1f) }
    val scope = rememberCoroutineScope()

    Box(
        modifier.aspectRatio(1f)
            .clip(shape)
            .background(Color(0xFF10131B))
            .clickable(interactionSource = interaction, indication = null, role = Role.Button) {
                onClick()
                scope.launch {
                    flash.snapTo(0f)
                    flash.animateTo(1f, tween(340))
                }
            },
    ) {
        Column(
            Modifier.fillMaxSize().padding(bottom = 4.dp)
                .graphicsLayer {
                    // LazyGrid может послать нажатие и отпускание в одном кадре при коротком тапе.
                    val progress = flash.value
                    val tapTravel = minOf(progress / 0.12f, (0.58f - progress) / 0.46f).coerceIn(0f, 1f)
                    translationY = 4.dp.toPx() * maxOf(travel.value, tapTravel)
                }
                .glass(shape, Color(0xFF242937))
                .background(Brush.verticalGradient(listOf(tint.copy(alpha = 0.28f), Color.Transparent)))
                .drawWithCache {
                    val path = Path()
                    val outline = PathMeasure()
                    val inset = 2.dp.toPx()
                    val radius = CornerRadius(20.dp.toPx())
                    path.addRoundRect(RoundRect(Rect(inset, inset, size.width - inset, size.height - inset), radius))
                    outline.setPath(path, true)
                    val segment = Path()
                    val stroke = Stroke(width = 2.dp.toPx(), cap = StrokeCap.Round)
                    onDrawWithContent {
                        drawContent()
                        val progress = flash.value
                        val length = outline.length
                        if (progress < 1f && length > 0f) {
                            val start = progress * length
                            val end = start + length * 0.28f
                            segment.rewind()
                            outline.getSegment(start, minOf(end, length), segment, startWithMoveTo = true)
                            if (end > length) outline.getSegment(0f, end - length, segment, startWithMoveTo = true)
                            drawPath(segment, tint, alpha = 1f - progress * 0.8f, style = stroke)
                        }
                    }
                }
                .padding(10.dp),
            horizontalAlignment = Alignment.CenterHorizontally,
            verticalArrangement = Arrangement.Center,
        ) {
            TileIcon(tile, 46.dp)
            Spacer(Modifier.height(7.dp))
            Text(
                presetTitle(tile.icon, tile.title), color = Glass.Text, fontSize = 14.sp, fontWeight = FontWeight.SemiBold,
                textAlign = TextAlign.Center, maxLines = 2, overflow = TextOverflow.Ellipsis,
            )
        }
    }
}

/** Экран настройки кнопок. Любое изменение сразу сохраняется на ПК. */
@Composable
private fun TilesSetup(state: UiState, conn: Connection, onDone: () -> Unit) {
    BackHandler(onBack = onDone)
    var tab by remember { mutableIntStateOf(0) }
    val tiles = state.tiles
    fun save(list: List<Tile>) = conn.saveTiles(list)
    fun add(t: Tile) = save(tiles + t)
    fun newId() = UUID.randomUUID().toString().take(8)

    Column(Modifier.fillMaxSize().padding(start = 16.dp, end = 16.dp, top = 14.dp, bottom = 12.dp)) {
        // Заголовок (слева место под кнопку «назад» режима).
        Row(Modifier.fillMaxWidth().padding(start = 60.dp), verticalAlignment = Alignment.CenterVertically) {
            Text(stringResource(R.string.sd_tiles_setup), color = Glass.Text, fontSize = 22.sp, fontWeight = FontWeight.Light, modifier = Modifier.weight(1f))
            Text(stringResource(R.string.sd_done), color = Glass.Accent, fontSize = 16.sp, fontWeight = FontWeight.SemiBold,
                modifier = Modifier.clip(CircleShape).clickable(onClick = onDone).glass(CircleShape).padding(horizontal = 18.dp, vertical = 8.dp))
        }
        Spacer(Modifier.height(10.dp))

        // Текущие кнопки: порядок стрелками, удаление крестиком.
        if (tiles.isEmpty()) Text(stringResource(R.string.sd_tiles_choose), color = Glass.TextDim, fontSize = 13.sp)
        LazyRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            itemsIndexed(tiles, key = { _, t -> t.id }) { i, t ->
                Row(Modifier.animateItem().glass(RoundedCornerShape(18.dp)).padding(6.dp), verticalAlignment = Alignment.CenterVertically) {
                    SmallBtn(Icons.AutoMirrored.Rounded.KeyboardArrowLeft, enabled = i > 0) {
                        save(tiles.toMutableList().apply { add(i - 1, removeAt(i)) })
                    }
                    TileIcon(t, 28.dp)
                    Text(presetTitle(t.icon, t.title), color = Glass.Text, fontSize = 13.sp, maxLines = 1, overflow = TextOverflow.Ellipsis,
                        modifier = Modifier.widthIn(max = 120.dp).padding(horizontal = 6.dp))
                    SmallBtn(Icons.AutoMirrored.Rounded.KeyboardArrowRight, enabled = i < tiles.lastIndex) {
                        save(tiles.toMutableList().apply { add(i + 1, removeAt(i)) })
                    }
                    SmallBtn(Icons.Rounded.Close, tint = Glass.Danger) { save(tiles.filter { it.id != t.id }) }
                }
            }
        }
        Spacer(Modifier.height(10.dp))

        // Вкладки источников.
        Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            listOf(stringResource(R.string.sd_apps), stringResource(R.string.sd_actions), stringResource(R.string.sd_link)).forEachIndexed { i, name ->
                Text(name, color = if (tab == i) Color(0xFF111827) else Glass.Text, fontSize = 14.sp, fontWeight = FontWeight.SemiBold,
                    modifier = Modifier.clip(CircleShape)
                        .then(if (tab == i) Modifier.background(Color.White.copy(0.9f)) else Modifier.glass(CircleShape))
                        .clickable { tab = i }.padding(horizontal = 16.dp, vertical = 8.dp))
            }
        }
        Spacer(Modifier.height(10.dp))

        Box(Modifier.weight(1f).fillMaxWidth()) {
            when (tab) {
                0 -> AppsPicker(state, conn) { app -> add(Tile(newId(), app.name, "", "#64748B", "app", app.id)) }
                1 -> ActionsPicker { p -> add(Tile(newId(), p.title, p.key, p.color, p.type, p.value)) }
                else -> LinkForm { title, url -> add(Tile(newId(), title, "act_link", "#0EA5E9", "url", url)) }
            }
        }
    }
}

@Composable
private fun SmallBtn(v: ImageVector, enabled: Boolean = true, tint: Color = Glass.Text, onClick: () -> Unit) {
    Box(
        Modifier.size(30.dp).clip(CircleShape).clickable(enabled = enabled, onClick = onClick),
        contentAlignment = Alignment.Center,
    ) { Icon(v, null, Modifier.size(20.dp), tint = if (enabled) tint else Glass.TextFaint.copy(0.2f)) }
}

/** Программы Windows из «Пуска» с поиском. Список запрашиваем у ПК при первом открытии. */
@Composable
private fun AppsPicker(state: UiState, conn: Connection, onPick: (com.sidedeck.app.PcApp) -> Unit) {
    LaunchedEffect(Unit) { if (state.apps == null) conn.requestApps() }
    var query by remember { mutableStateOf("") }
    var added by remember { mutableStateOf<String?>(null) }
    LaunchedEffect(added) { if (added != null) { kotlinx.coroutines.delay(1200); added = null } }

    val apps = state.apps
    if (apps == null) {
        Column(Modifier.fillMaxSize(), horizontalAlignment = Alignment.CenterHorizontally, verticalArrangement = Arrangement.Center) {
            CircularProgressIndicator(color = Glass.Accent)
            Text(stringResource(R.string.sd_apps_loading), color = Glass.TextDim, modifier = Modifier.padding(top = 12.dp))
        }
        return
    }
    Column {
        OutlinedTextField(
            query, { query = it }, singleLine = true, placeholder = { Text(stringResource(R.string.sd_search_app)) },
            leadingIcon = { Icon(Icons.Rounded.Search, null) }, modifier = Modifier.fillMaxWidth(),
        )
        added?.let { Text(stringResource(R.string.sd_added, it), color = Glass.Accent, fontSize = 13.sp, modifier = Modifier.padding(top = 6.dp)) }
        val shown = remember(apps, query) { apps.filter { query.isBlank() || it.name.contains(query.trim(), ignoreCase = true) } }
        LazyVerticalGrid(GridCells.Adaptive(104.dp), Modifier.padding(top = 8.dp), verticalArrangement = Arrangement.spacedBy(8.dp), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            items(shown, key = { it.id }) { app ->
                Column(
                    Modifier.glass(RoundedCornerShape(20.dp)).clickable { onPick(app); added = app.name }.padding(10.dp),
                    horizontalAlignment = Alignment.CenterHorizontally,
                ) {
                    TileIcon(Tile("", app.name, "", "", "app", app.id, app.icon), 44.dp)
                    Text(app.name, color = Glass.Text, fontSize = 12.sp, textAlign = TextAlign.Center, maxLines = 2, overflow = TextOverflow.Ellipsis,
                        modifier = Modifier.padding(top = 6.dp).height(32.dp))
                }
            }
        }
    }
}

/** Готовые действия + своё сочетание клавиш. */
@Composable
private fun ActionsPicker(onPick: (Preset) -> Unit) {
    var combo by remember { mutableStateOf("") }
    var comboTitle by remember { mutableStateOf("") }
    LazyVerticalGrid(GridCells.Adaptive(185.dp), verticalArrangement = Arrangement.spacedBy(8.dp), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
        items(Presets, key = { it.key }) { p ->
            Row(
                Modifier.glass(RoundedCornerShape(20.dp)).clickable { onPick(p) }.padding(12.dp),
                verticalAlignment = Alignment.CenterVertically,
            ) {
                Box(Modifier.size(36.dp).clip(CircleShape).background(parseColor(p.color).copy(0.35f)), contentAlignment = Alignment.Center) {
                    AppIcon(p.key, p.vector, 20.dp, Glass.Text)
                }
                Text(presetTitle(p.key, p.title), color = Glass.Text, fontSize = 13.sp, maxLines = 2, modifier = Modifier.padding(start = 10.dp))
            }
        }
        item(span = { androidx.compose.foundation.lazy.grid.GridItemSpan(maxLineSpan) }) {
            Column(Modifier.glass(RoundedCornerShape(20.dp)).padding(14.dp)) {
                Text(stringResource(R.string.sd_custom_shortcut), color = Glass.TextDim, fontSize = 13.sp)
                Row(verticalAlignment = Alignment.CenterVertically) {
                    OutlinedTextField(comboTitle, { comboTitle = it.take(40) }, singleLine = true, label = { Text(stringResource(R.string.sd_name)) }, modifier = Modifier.weight(1f))
                    Spacer(Modifier.width(8.dp))
                    OutlinedTextField(combo, { combo = it }, singleLine = true, label = { Text(stringResource(R.string.sd_shortcut_example)) }, modifier = Modifier.weight(1f))
                    Spacer(Modifier.width(8.dp))
                    Button(enabled = comboTitle.isNotBlank() && combo.isNotBlank(), onClick = {
                        onPick(Preset("act_keys", comboTitle.trim(), "keys", combo.trim().lowercase(), KeysVector, "#475569"))
                        combo = ""; comboTitle = ""
                    }) { Text(stringResource(R.string.sd_add)) }
                }
            }
        }
    }
}

/** Своя ссылка: сайт или ссылка программы (steam://, discord://…). */
@Composable
private fun LinkForm(onAdd: (String, String) -> Unit) {
    var title by remember { mutableStateOf("") }
    var url by remember { mutableStateOf("") }
    Column(Modifier.glass(RoundedCornerShape(20.dp)).padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
        Text(stringResource(R.string.sd_link_hint), color = Glass.TextDim, fontSize = 13.sp)
        Row(verticalAlignment = Alignment.CenterVertically) {
            OutlinedTextField(title, { title = it.take(40) }, singleLine = true, label = { Text(stringResource(R.string.sd_name)) }, modifier = Modifier.weight(1f))
            Spacer(Modifier.width(8.dp))
            OutlinedTextField(url, { url = it }, singleLine = true, label = { Text(stringResource(R.string.sd_link_example)) }, modifier = Modifier.weight(1.4f))
            Spacer(Modifier.width(8.dp))
            Button(enabled = title.isNotBlank() && url.contains(":"), onClick = { onAdd(title.trim(), url.trim()); title = ""; url = "" }) { Text(stringResource(R.string.sd_add)) }
        }
    }
}

@Composable
private fun presetTitle(key: String, fallback: String): String {
    if (PresetByKey[key]?.title != fallback) return fallback
    val resource = when (key) {
        "act_playpause" -> R.string.sd_tile_play
        "act_next" -> R.string.sd_tile_next
        "act_prev" -> R.string.sd_tile_prev
        "act_mute" -> R.string.sd_tile_mute
        "act_volup" -> R.string.sd_tile_volup
        "act_voldown" -> R.string.sd_tile_voldown
        "act_taskmgr" -> R.string.sd_tile_taskmgr
        "act_desktop" -> R.string.sd_tile_desktop
        "act_screenshot" -> R.string.sd_tile_screenshot
        "act_explorer" -> R.string.sd_tile_explorer
        "act_discordmic" -> R.string.sd_tile_discordmic
        else -> return fallback
    }
    return stringResource(resource)
}
