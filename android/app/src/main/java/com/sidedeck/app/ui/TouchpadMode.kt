package com.sidedeck.app.ui

import com.sidedeck.app.R
import androidx.compose.ui.res.stringResource
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.core.Animatable
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.tween
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.scaleIn
import androidx.compose.animation.scaleOut
import androidx.compose.foundation.gestures.detectDragGestures
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.foundation.gestures.detectVerticalDragGestures
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.rounded.SwapVert
import androidx.compose.material.icons.rounded.Tune
import androidx.compose.material3.Slider
import androidx.compose.material3.SliderDefaults
import androidx.compose.material3.Text
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.drawBehind
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.sidedeck.app.MainViewModel
import kotlinx.coroutines.launch

/**
 * Тачпад: вести пальцем — курсор, тап — левый клик, удержание — правый.
 * Полоса справа — колесо прокрутки. Скорость — в шестерёнке справа сверху.
 */
@Composable
fun TouchpadMode(vm: MainViewModel) {
    val conn = vm.conn
    val speed by vm.touchSpeed.collectAsStateWithLifecycle()
    var settings by remember { mutableStateOf(false) }
    val scope = rememberCoroutineScope()
    val clickPulse = remember { Animatable(1f) }
    var clickCenter by remember { mutableStateOf(Offset.Zero) }
    var secondaryClick by remember { mutableStateOf(false) }
    var scrolling by remember { mutableStateOf(false) }
    var scrollY by remember { mutableFloatStateOf(0f) }
    val scrollGlow = animateFloatAsState(if (scrolling) 1f else 0f, tween(if (scrolling) 100 else 260), label = "scrollGlow")

    fun click(point: Offset, secondary: Boolean) {
        conn.click(if (secondary) "right" else "left")
        clickCenter = point
        secondaryClick = secondary
        scope.launch {
            clickPulse.snapTo(0f)
            clickPulse.animateTo(1f, tween(330))
        }
    }

    Box(Modifier.fillMaxSize()) {
        Row(
            Modifier.fillMaxSize().padding(start = 16.dp, end = 16.dp, top = 70.dp, bottom = 16.dp),
            horizontalArrangement = Arrangement.spacedBy(12.dp),
        ) {
            // Дробные остатки копим, чтобы медленное движение не терялось при округлении до пикселя.
            var rx by remember { mutableFloatStateOf(0f) }
            var ry by remember { mutableFloatStateOf(0f) }
            Box(
                Modifier.weight(1f).fillMaxHeight().glass(RoundedCornerShape(30.dp))
                    .drawBehind {
                        val progress = clickPulse.value
                        if (progress < 1f) {
                            val tint = if (secondaryClick) Color(0xFFF4B46C) else Color(0xFF82DAD3)
                            val radius = (8f + progress * 28f).dp.toPx()
                            drawCircle(tint.copy(alpha = (1f - progress) * 0.15f), radius, clickCenter)
                            drawCircle(tint.copy(alpha = (1f - progress) * 0.90f), radius, clickCenter, style = Stroke(1.5.dp.toPx()))
                        }
                    }
                    .pointerInput(speed, conn) {
                        detectDragGestures { change, d ->
                            change.consume()
                            // Ускорение: быстрые движения уводят курсор дальше.
                            val accel = 1f + (kotlin.math.hypot(d.x, d.y) / 40f).coerceAtMost(1.5f)
                            rx += d.x * speed * accel; ry += d.y * speed * accel
                            val ix = rx.toInt(); val iy = ry.toInt()
                            if (ix != 0 || iy != 0) { conn.mouse(ix.toFloat(), iy.toFloat()); rx -= ix; ry -= iy }
                        }
                    }
                    .pointerInput(conn) {
                        detectTapGestures(onTap = { click(it, false) }, onLongPress = { click(it, true) })
                    },
                contentAlignment = Alignment.Center,
            ) {
                Text(
                    stringResource(R.string.sd_touchpad_hint),
                    color = Glass.TextDim, fontSize = 13.sp, textAlign = TextAlign.Center, modifier = Modifier.padding(16.dp),
                )
            }

            var acc by remember { mutableFloatStateOf(0f) }
            Box(
                Modifier.width(66.dp).fillMaxHeight().glass(RoundedCornerShape(30.dp))
                    .drawBehind {
                        val glow = scrollGlow.value
                        val tint = Color(0xFF82DAD3)
                        val margin = minOf(20.dp.toPx(), size.height / 2f)
                        val x = size.width - 11.dp.toPx()
                        drawLine(tint.copy(alpha = 0.18f + 0.34f * glow),
                            Offset(x, margin), Offset(x, size.height - margin), 2.dp.toPx(), StrokeCap.Round)
                        if (glow > 0f) {
                            val y = scrollY.coerceIn(margin, size.height - margin)
                            drawCircle(tint.copy(alpha = 0.16f * glow), 7.dp.toPx(), Offset(x, y))
                            drawCircle(tint.copy(alpha = glow), 3.dp.toPx(), Offset(x, y))
                        }
                    }
                    .pointerInput(conn) {
                        detectVerticalDragGestures(
                            onDragStart = { scrollY = it.y; scrolling = true },
                            onDragEnd = { scrolling = false },
                            onDragCancel = { scrolling = false },
                        ) { change, dy ->
                            change.consume()
                            scrollY = change.position.y
                            acc += dy
                            val steps = (acc / 40f).toInt() // 40 px пальца = один щелчок колеса
                            if (steps != 0) { conn.scroll(steps); acc -= steps * 40f }
                        }
                    },
                contentAlignment = Alignment.Center,
            ) { AppIcon("scroll", Icons.Rounded.SwapVert, 26.dp, Glass.TextFaint) }
        }

        GlassIconButton("settings_small", Icons.Rounded.Tune, Modifier.align(Alignment.TopEnd).padding(14.dp)) { settings = !settings }

        // Всплывающая стеклянная панель настроек.
        AnimatedVisibility(
            settings, enter = fadeIn() + scaleIn(initialScale = 0.9f), exit = fadeOut() + scaleOut(targetScale = 0.9f),
            modifier = Modifier.align(Alignment.TopEnd).padding(top = 66.dp, end = 14.dp),
        ) {
            Column(Modifier.width(300.dp).glass(RoundedCornerShape(24.dp), Color(0xFF1B1F33).copy(0.85f)).padding(18.dp)) {
                Text(stringResource(R.string.sd_cursor_speed), color = Glass.Text, fontSize = 15.sp, fontWeight = FontWeight.SemiBold)
                Row(verticalAlignment = Alignment.CenterVertically) {
                    Slider(
                        speed, { vm.setTouchSpeed(it) }, valueRange = 0.5f..4f, modifier = Modifier.weight(1f),
                        colors = SliderDefaults.colors(thumbColor = Color.White, activeTrackColor = Glass.Accent, inactiveTrackColor = Color.White.copy(0.2f)),
                    )
                    Text("%.1f×".format(speed), color = Glass.TextDim, fontSize = 13.sp, modifier = Modifier.padding(start = 10.dp))
                }
            }
        }
    }
}
