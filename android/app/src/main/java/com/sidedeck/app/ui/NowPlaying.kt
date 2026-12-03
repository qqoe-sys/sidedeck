package com.sidedeck.app.ui

import com.sidedeck.app.R
import androidx.compose.ui.res.stringResource
import androidx.compose.animation.core.LinearEasing
import androidx.compose.animation.core.RepeatMode
import androidx.compose.animation.core.animateFloat
import androidx.compose.animation.core.infiniteRepeatable
import androidx.compose.animation.core.rememberInfiniteTransition
import androidx.compose.animation.core.tween
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.State
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import kotlin.math.PI
import kotlin.math.sin

/**
 * Строка «• • • СЕЙЧАС ИГРАЕТ» над названием. Пока играет — три точки цвета обложки «прыгают» по очереди,
 * на паузе стоят и подпись меняется на «ПАУЗА».
 *
 * Расход: фаза анимации читается только в graphicsLayer точек — текст не перекомпоновывается;
 * на паузе бесконечной анимации нет вовсе.
 */
@Composable
fun NowPlayingStatus(playing: Boolean, accent: Color, modifier: Modifier = Modifier) {
    // Фаза 0..1 за 1,2 с. Только пока играет: на паузе анимация не создаётся и кадры не крутятся.
    val phase: State<Float>? = if (playing) {
        rememberInfiniteTransition(label = "nowPlaying").animateFloat(
            0f, 1f, infiniteRepeatable(tween(1200, easing = LinearEasing), RepeatMode.Restart), label = "dots",
        )
    } else null
    Row(modifier, verticalAlignment = Alignment.CenterVertically) {
        Row(horizontalArrangement = Arrangement.spacedBy(3.dp)) {
            repeat(3) { i ->
                Box(
                    Modifier.size(4.dp)
                        .graphicsLayer { translationY = -3.dp.toPx() * dotJump(phase?.value, i) }
                        .background(accent, CircleShape),
                )
            }
        }
        Spacer(Modifier.width(9.dp))
        Text(
            stringResource(if (playing) R.string.sd_now_playing else R.string.sd_paused), color = Glass.TextDim, fontSize = 11.sp, fontWeight = FontWeight.SemiBold,
            letterSpacing = 2.5.sp, maxLines = 1,
        )
    }
}

/**
 * Высота прыжка точки i (0..1) при фазе phase. Каждая точка прыгает в своё окно длиной 30% цикла,
 * окна сдвинуты на 18% — «волна» слева направо, потом короткая пауза. phase == null — стоим.
 */
private fun dotJump(phase: Float?, i: Int): Float {
    if (phase == null) return 0f
    val t = phase - i * 0.18f
    if (t < 0f || t > 0.3f) return 0f
    return sin(PI.toFloat() * t / 0.3f)
}
