package com.sidedeck.app.ui

import com.sidedeck.app.R
import androidx.compose.ui.res.stringResource
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.remember
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.sidedeck.app.TrackInfo

/** Круглая стеклянная кнопка (i) — открывает сведения о треке. */
@Composable
fun InfoButton(onClick: () -> Unit, modifier: Modifier = Modifier) {
    Box(
        modifier.size(28.dp).glass(CircleShape).clickable(onClick = onClick),
        contentAlignment = Alignment.Center,
    ) { Text("i", color = Glass.Text, fontSize = 14.sp, fontWeight = FontWeight.SemiBold) }
}

/**
 * Панель «О треке»: только непустые строки «подпись — значение». Закрывается касанием по ней самой
 * (касание вне — ловит прозрачная подложка в PlayerPage).
 */
@Composable
fun TrackInfoPanel(info: TrackInfo, accent: Color, onClose: () -> Unit, modifier: Modifier = Modifier) {
    val resources = androidx.compose.ui.platform.LocalResources.current
    val rows = buildList {
        info.album?.let { add(resources.getString(R.string.sd_album) to it) }
        add(resources.getString(R.string.sd_track_type) to (info.kind ?: resources.getString(R.string.sd_album)))
        info.date?.let { add(resources.getString(R.string.sd_release_date) to formatDate(it)) }
        info.genre?.let { add(resources.getString(R.string.sd_genre) to it) }
        info.track?.let { t -> add(resources.getString(R.string.sd_track_number) to (info.tracks?.let { resources.getString(R.string.sd_track_of, t, it) } ?: "$t")) }
        info.label?.let { add(resources.getString(R.string.sd_label) to it) }
        info.isrc?.let { add("ISRC" to it) }
        info.bpm?.let { add(resources.getString(R.string.sd_tempo) to "$it BPM") }
    }
    Column(
        modifier.glass(RoundedCornerShape(24.dp), fill = Color(0xE6141821)) // почти непрозрачно: поверх текста карточки
            .clickable(remember { MutableInteractionSource() }, indication = null, onClick = onClose)
            .verticalScroll(rememberScrollState())
            .padding(18.dp),
        verticalArrangement = Arrangement.spacedBy(8.dp),
    ) {
        Row(verticalAlignment = Alignment.CenterVertically) {
            Text(stringResource(R.string.sd_track_info), color = Glass.Text, fontSize = 18.sp, fontWeight = FontWeight.SemiBold)
            if (info.explicit == true) Box(
                Modifier.padding(start = 8.dp).clip(RoundedCornerShape(4.dp)).background(accent.copy(alpha = 0.85f))
                    .padding(horizontal = 5.dp, vertical = 1.dp),
            ) { Text("E", color = Color.Black, fontSize = 11.sp, fontWeight = FontWeight.Bold) }
        }
        rows.forEach { (k, v) ->
            Row {
                Text(k, color = Glass.TextFaint, fontSize = 13.sp, modifier = Modifier.width(110.dp))
                Text(v, color = Glass.Text, fontSize = 13.sp, maxLines = 2, overflow = TextOverflow.Ellipsis)
            }
        }
    }
}

/** «2024-05-10» → «10.05.2024»; непонятный формат оставляем как есть. */
private fun formatDate(d: String): String {
    val p = d.split("-")
    return if (p.size == 3) "${p[2]}.${p[1]}.${p[0]}" else d
}
