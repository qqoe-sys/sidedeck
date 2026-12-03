package com.sidedeck.app.ui

import com.sidedeck.app.R
import androidx.compose.ui.res.stringResource
import android.app.Activity
import android.content.Context
import android.util.DisplayMetrics
import android.view.WindowManager
import android.content.pm.ActivityInfo
import android.view.SurfaceHolder
import android.view.SurfaceView
import androidx.compose.animation.AnimatedContent
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.core.tween
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.togetherWith
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material.icons.rounded.Close
import androidx.compose.material.icons.rounded.DesktopWindows
import androidx.compose.material.icons.rounded.Keyboard
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Text
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.input.pointer.PointerId
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalSoftwareKeyboardController
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.viewinterop.AndroidView
import com.sidedeck.app.Connection
import com.sidedeck.app.VideoClient
import kotlinx.coroutines.delay

private enum class ScreenPhase { Opening, FirstFrame, Reconnecting, Playing }

/**
 * Второй экран: видео монитора ПК + касания как настоящий тачскрин Windows.
 * Режимы: «Расширить» — свой виртуальный монитор; «Дублировать» — копия основного монитора
 * (ПК уменьшает картинку до вписанной в экран телефона, по краям — чёрные поля).
 * Кнопки (режим, ⌨, ✕) прячутся через 4 с без касаний, как кнопки рамки; касание при этом не теряется.
 */
@Composable
fun ScreenMode(conn: Connection, onClose: () -> Unit) {
    val ctx = LocalContext.current
    val prefs = remember { ctx.getSharedPreferences("sidedeck", Context.MODE_PRIVATE) }
    // Режим запоминается: в следующий раз второй экран откроется так же.
    var mode by remember { mutableStateOf(prefs.getString("screen.mode", "extend") ?: "extend") }
    var error by remember { mutableStateOf<String?>(null) }
    var attempt by remember { mutableIntStateOf(0) }
    val autoHide = rememberAutoHide()
    // Настоящий размер экрана телефона в пикселях (вместе с полосами системы), всегда «горизонтально».
    val display = LocalConfiguration.current
    val (vw, vh) = remember(ctx, display.screenWidthDp, display.screenHeightDp, display.densityDpi) {
        realScreenLandscape(ctx)
    }
    var size by remember(vw, vh) { mutableStateOf<Pair<Int, Int>?>(null) }
    var phase by remember(vw, vh) { mutableStateOf(ScreenPhase.Opening) }
    var badgeVisible by remember(vw, vh) { mutableStateOf(false) }
    var activeClient by remember { mutableStateOf<VideoClient?>(null) }
    LaunchedEffect(phase, attempt, mode, vw, vh, error) {
        if (phase == ScreenPhase.FirstFrame && error == null) {
            delay(12_000)
            error = "Первый кадр не получен. Попробуйте подключиться ещё раз."
            activeClient?.close()
        }
    }
    LaunchedEffect(phase, size) {
        badgeVisible = phase == ScreenPhase.Playing && size != null
        if (badgeVisible) {
            delay(3500)
            badgeVisible = false
        }
    }
    fun retry() {
        error = null
        size = null
        phase = ScreenPhase.Opening
        attempt++
    }

    // На время второго экрана — горизонтально (монитор широкий), потом вернуть как было.
    val activity = ctx as? Activity
    DisposableEffect(Unit) {
        val prev = activity?.requestedOrientation
        activity?.requestedOrientation = ActivityInfo.SCREEN_ORIENTATION_SENSOR_LANDSCAPE
        onDispose { if (prev != null) activity.requestedOrientation = prev }
    }

    Box(Modifier.fillMaxSize().background(Color.Black).autoHideTouches(autoHide), contentAlignment = Alignment.Center) {
        // Пропорции видео — из заголовка ПК; пока его нет — как у экрана телефона.
        val ratio = size?.let { it.first.toFloat() / it.second } ?: (vw.toFloat() / vh)
        // aspectRatio выбирает самый большой прямоугольник с такими пропорциями, который влезает в экран,
        // а внешний Box ставит его по центру — остаток по краям остаётся чёрным.
        // touchToPc висит только на этом прямоугольнике: касания по полям до ПК не доходят.
        val touch = if (phase == ScreenPhase.Playing && error == null) Modifier.touchToPc(conn) else Modifier
        Box(Modifier.aspectRatio(ratio).fillMaxSize().then(touch)) {
            // Повтор, смена режима или размеров дисплея пересоздают SurfaceView и соединение
            // (surfaceDestroyed закрывает старый VideoClient, surfaceCreated подключается с новым режимом).
            key(attempt, mode, vw, vh) {
                AndroidView(factory = { c ->
                    SurfaceView(c).apply {
                        var client: VideoClient? = null
                        holder.addCallback(object : SurfaceHolder.Callback {
                            override fun surfaceCreated(h: SurfaceHolder) {
                                val host = conn.currentHost; val token = conn.token()
                                if (host == null || token == null) { error = "Нет связи с компьютером"; return }
                                error = null
                                phase = ScreenPhase.Opening
                                var self: VideoClient? = null
                                self = VideoClient(host, token, h.surface, mode, vw, vh,
                                    // Размер принимаем только от текущего клиента: заголовок от только что
                                    // закрытого (старый режим) мог ещё лететь и перебил бы пропорции нового.
                                    onSize = { w, hh -> post {
                                        if (self != null && client === self) {
                                            size = w to hh
                                            if (phase != ScreenPhase.Playing) phase = ScreenPhase.FirstFrame
                                        }
                                    } },
                                    onFirstFrame = { post {
                                        if (self != null && client === self && phase == ScreenPhase.FirstFrame && error == null)
                                            phase = ScreenPhase.Playing
                                    } },
                                    onError = { msg -> post { if (self != null && client === self) error = msg } },
                                    // Оборвалось — через секунду пересоздаём экран и подключаемся заново,
                                    // вместо того чтобы стоять на последнем кадре.
                                    onEnded = {
                                        post { if (self != null && client === self) phase = ScreenPhase.Reconnecting }
                                        postDelayed({ if (self != null && client === self) retry() }, 1000)
                                    })
                                client = self
                                activeClient = self
                                self.start()
                            }
                            override fun surfaceChanged(h: SurfaceHolder, f: Int, w: Int, hh: Int) {}
                            override fun surfaceDestroyed(h: SurfaceHolder) {
                                if (activeClient === client) activeClient = null
                                client?.close()
                                client = null
                            }
                        })
                    }
                }, modifier = Modifier.fillMaxSize())
            }
        }

        AnimatedVisibility(
            visible = phase != ScreenPhase.Playing || error != null,
            enter = fadeIn(tween(180)), exit = fadeOut(tween(350)),
        ) {
            Box(Modifier.fillMaxSize().background(Color(0xFF101721)), contentAlignment = Alignment.Center) {
                if (error == null) ScreenWaiting(phase, mode)
            }
        }
        AnimatedVisibility(
            visible = badgeVisible && error == null,
            modifier = Modifier.align(Alignment.BottomCenter).padding(bottom = 16.dp),
            enter = fadeIn(tween(180)), exit = fadeOut(tween(240)),
        ) {
            size?.let { (w, h) ->
                Column(
                    Modifier.glass(RoundedCornerShape(18.dp), Color(0xFF151D29).copy(alpha = 0.92f))
                        .padding(horizontal = 14.dp, vertical = 7.dp),
                    horizontalAlignment = Alignment.CenterHorizontally,
                ) {
                    Text(stringResource(R.string.sd_stream_size, w, h), color = Glass.Text, fontSize = 14.sp, fontWeight = FontWeight.SemiBold)
                    if (mode == "extend" && (w != vw || h != vh)) {
                        Text(stringResource(R.string.sd_display_size, vw, vh), color = Glass.TextDim, fontSize = 12.sp)
                    }
                }
            }
        }
        error?.let {
            Column(Modifier.widthIn(max = 460.dp).glass(RoundedCornerShape(24.dp), Color(0xFF1B1F33).copy(0.9f)).padding(24.dp), horizontalAlignment = Alignment.CenterHorizontally) {
                AppIcon("mode_screen", androidx.compose.material.icons.Icons.Rounded.DesktopWindows, 40.dp, Glass.Accent)
                Text(localizeVideoError(it), color = Glass.Text, fontSize = 16.sp, modifier = Modifier.padding(vertical = 12.dp))
                Text(stringResource(R.string.sd_retry), color = Glass.Accent, fontSize = 16.sp, modifier = Modifier.clickable(onClick = ::retry).padding(8.dp))
            }
        }
        ScreenButtons(conn, autoHide, mode, onMode = { m ->
            // size = null: пока новый ПК-заголовок не пришёл, видео в пропорциях телефона, а не старого режима.
            if (m != mode) {
                mode = m
                retry()
                prefs.edit().putString("screen.mode", m).apply()
            }
        }, onClose = onClose)
    }
}

@Composable
private fun ScreenWaiting(phase: ScreenPhase, mode: String) {
    Column(horizontalAlignment = Alignment.CenterHorizontally, modifier = Modifier.padding(16.dp)) {
        CircularProgressIndicator(Modifier.size(36.dp), color = Color(0xFF87E1D2), strokeWidth = 2.dp)
        Spacer(Modifier.height(14.dp))
        // На выходе заставки сохраняем текст ожидания до завершения fadeOut.
        val title = when (phase) {
            ScreenPhase.Opening -> if (mode == "extend") stringResource(R.string.sd_opening_virtual_display) else stringResource(R.string.sd_opening_main_display)
            ScreenPhase.Reconnecting -> stringResource(R.string.sd_reconnecting_stream)
            ScreenPhase.FirstFrame, ScreenPhase.Playing -> stringResource(R.string.sd_waiting_first_frame)
        }
        AnimatedContent(
            targetState = title,
            transitionSpec = { fadeIn(tween(180)) togetherWith fadeOut(tween(140)) },
            label = "videoOpeningPhase",
        ) { label ->
            Text(label, color = Glass.Text, fontSize = 19.sp, fontWeight = FontWeight.SemiBold)
        }
    }
}

/**
 * Слой кнопок второго экрана — только он читает видимость (видео при появлении кнопок не перерисовывается).
 * Пока открыта клавиатура, кнопки не прячем: иначе ⌨ исчезла бы, а закрыть клавиатуру было бы нечем.
 */
@Composable
private fun BoxScope.ScreenButtons(conn: Connection, autoHide: AutoHideState, mode: String, onMode: (String) -> Unit, onClose: () -> Unit) {
    var kbOpen by remember { mutableStateOf(false) }
    val shown = autoHide.visible || kbOpen
    FadingButton(shown, Modifier.align(Alignment.TopCenter).padding(top = 14.dp)) { enabled ->
        ModeToggle(mode, enabled, onMode)
    }
    // Поле ввода живёт вне исчезающей кнопки — клавиатура не закрывается вместе с ней.
    KeyboardField(conn, kbOpen)
    FadingButton(shown, Modifier.align(Alignment.BottomEnd).padding(12.dp)) { enabled ->
        GlassIconButton("keyboard", androidx.compose.material.icons.Icons.Rounded.Keyboard, size = 48, enabled = enabled) {
            kbOpen = !kbOpen; autoHide.poke()
        }
    }
    // Закрыть второй экран: трансляция останавливается, а ПК через 3 с отключает виртуальный монитор.
    FadingButton(shown, Modifier.align(Alignment.TopEnd)) { enabled ->
        GlassIconButton("close", androidx.compose.material.icons.Icons.Rounded.Close, Modifier.padding(14.dp), enabled = enabled, onClick = onClose)
    }
}

/** Стеклянный сегмент-переключатель «Расширить | Дублировать». enabled = false — уже прячется, не нажимается. */
@Composable
private fun ModeToggle(mode: String, enabled: Boolean, onMode: (String) -> Unit) {
    Row(Modifier.glass(RoundedCornerShape(22.dp)).padding(4.dp)) {
        listOf("extend" to stringResource(R.string.sd_extend), "mirror" to stringResource(R.string.sd_mirror)).forEach { (k, name) ->
            val active = mode == k
            Text(
                name, color = if (active) Glass.Text else Glass.TextDim, fontSize = 14.sp,
                modifier = Modifier.clip(RoundedCornerShape(18.dp))
                    .background(if (active) Glass.FillStrong else Color.Transparent)
                    .then(if (enabled) Modifier.clickable { onMode(k) } else Modifier)
                    .padding(horizontal = 16.dp, vertical = 8.dp),
            )
        }
    }
}

/** Настоящие пиксели экрана телефона (с системными полосами) в горизонтальном виде: (большая, меньшая) сторона. */
private fun realScreenLandscape(ctx: Context): Pair<Int, Int> {
    val dm = DisplayMetrics()
    @Suppress("DEPRECATION") // getRealMetrics работает на всех версиях, начиная с Android 7 (minSdk 24)
    (ctx.getSystemService(Context.WINDOW_SERVICE) as WindowManager).defaultDisplay.getRealMetrics(dm)
    val w = maxOf(dm.widthPixels, dm.heightPixels); val h = minOf(dm.widthPixels, dm.heightPixels)
    return if (w > 0 && h > 0) w to h else 2340 to 1080
}

/**
 * Все пальцы → на ПК. Координаты делим на размер картинки: 0..1, ПК сам переведёт в пиксели монитора.
 * Android-идентификаторы пальцев длинные — сжимаем их в 0..9.
 */
private fun Modifier.touchToPc(conn: Connection) = pointerInput(Unit) {
    val ids = HashMap<PointerId, Int>()
    awaitPointerEventScope {
        while (true) {
            val ev = awaitPointerEvent()
            val pts = ArrayList<IntArray>(); val xs = ArrayList<Float>(); val ys = ArrayList<Float>()
            for (ch in ev.changes) {
                val state = when {
                    ch.pressed && !ch.previousPressed -> 0
                    !ch.pressed && ch.previousPressed -> 2
                    ch.pressed && ch.position != ch.previousPosition -> 1
                    else -> continue
                }
                val id = ids.getOrPut(ch.id) { (0..9).firstOrNull { it !in ids.values } ?: continue }
                if (state == 2) ids.remove(ch.id)
                pts.add(intArrayOf(id, state))
                // Палец начал на видео и уехал на поле — прижимаем к краю, чтобы ПК не получил точку за монитором.
                xs.add((ch.position.x / size.width).coerceIn(0f, 1f)); ys.add((ch.position.y / size.height).coerceIn(0f, 1f))
                ch.consume()
            }
            if (pts.isNotEmpty()) conn.touch(pts, xs, ys)
        }
    }
}

/**
 * Клавиатура: невидимое поле с «невидимым символом» внутри. Ввод букв — шлём их на ПК,
 * символ пропал — значит нажали Backspace. Поле сразу очищается обратно.
 * open — показывать ли клавиатуру (переключает кнопка ⌨ в ScreenButtons).
 */
@Composable
private fun KeyboardField(conn: Connection, open: Boolean) {
    val sentinel = "\u200B"
    var value by remember { mutableStateOf(sentinel) }
    val focus = remember { FocusRequester() }
    val kb = LocalSoftwareKeyboardController.current

    if (open) {
        BasicTextField(
            value, { v ->
                when {
                    v.isEmpty() || !v.startsWith(sentinel) && v.length < value.length -> conn.key("backspace")
                    v.length > sentinel.length -> conn.text(v.removePrefix(sentinel))
                }
                value = sentinel
            },
            singleLine = true,
            keyboardOptions = KeyboardOptions(imeAction = ImeAction.Send, autoCorrectEnabled = false),
            keyboardActions = KeyboardActions(onSend = { conn.key("enter") }),
            modifier = Modifier.size(1.dp).focusRequester(focus),
        )
        LaunchedEffect(Unit) { focus.requestFocus(); kb?.show() }
    } else {
        LaunchedEffect(Unit) { kb?.hide() }
    }
}

@Composable
private fun localizeVideoError(message: String): String = when (message) {
    "Нет связи с компьютером" -> stringResource(R.string.sd_pc_offline)
    "Первый кадр не получен. Попробуйте подключиться ещё раз." -> stringResource(R.string.sd_missing_first_frame)
    "ПК закрыл соединение" -> stringResource(R.string.sd_video_pc_closed)
    "ПК отказал" -> stringResource(R.string.sd_video_pc_refused)
    "ПК старой версии — обновите SideDeck на компьютере" -> stringResource(R.string.sd_video_old_pc)
    "Некорректный размер видеопотока" -> stringResource(R.string.sd_video_invalid_size)
    else -> if (message.startsWith("Декодер: ")) stringResource(R.string.sd_video_decoder, message.removePrefix("Декодер: ")) else message
}
