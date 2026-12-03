package com.sidedeck.app.ui

import com.sidedeck.app.R
import androidx.compose.ui.res.stringResource
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.sidedeck.app.MainViewModel

@Composable
fun SettingsMode(vm: MainViewModel) {
    val orientation by vm.orientation.collectAsStateWithLifecycle()
    val bg by vm.background.collectAsStateWithLifecycle()
    val pick = rememberLauncherForActivityResult(ActivityResultContracts.GetContent()) { uri -> if (uri != null) vm.setBackground(uri) }
    var host by remember { mutableStateOf(vm.conn.manualHost()) }
    var hostError by remember { mutableStateOf(false) }

    Column(
        Modifier.fillMaxSize().verticalScroll(rememberScrollState()).padding(start = 24.dp, end = 24.dp, top = 76.dp, bottom = 24.dp),
        verticalArrangement = Arrangement.spacedBy(14.dp),
    ) {
        Text(stringResource(R.string.sd_mode_settings), color = Glass.Text, fontSize = 28.sp, fontWeight = FontWeight.Light)

        Section(stringResource(R.string.sd_language)) {
            val language by vm.language.collectAsStateWithLifecycle()
            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                FilterChip(language == "ru", { vm.setLanguage("ru") }, label = { Text("Русский") })
                FilterChip(language == "en", { vm.setLanguage("en") }, label = { Text("English") })
            }
        }

        Section(stringResource(R.string.sd_rotation)) {
            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                listOf("auto" to stringResource(R.string.sd_orientation_auto), "portrait" to stringResource(R.string.sd_orientation_portrait), "landscape" to stringResource(R.string.sd_orientation_landscape)).forEach { (k, n) ->
                    FilterChip(orientation == k, { vm.setOrientation(k) }, label = { Text(n) })
                }
            }
        }

        Section(stringResource(R.string.sd_background)) {
            val backgroundBlur by vm.backgroundBlur.collectAsStateWithLifecycle()
            SettingSwitch(stringResource(R.string.sd_blur), backgroundBlur, vm::setBackgroundBlur)
            val bgMode by vm.bgMode.collectAsStateWithLifecycle()
            Row(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalAlignment = Alignment.CenterVertically) {
                FilterChip(bgMode == "windows", { vm.setBgMode("windows") }, label = { Text(stringResource(R.string.sd_pc_wallpaper)) })
                FilterChip(bgMode == "custom", { if (bg != null) vm.setBgMode("custom") else pick.launch("image/*") }, label = { Text(stringResource(R.string.sd_custom_image)) })
                FilterChip(bgMode == "gradient", { vm.setBgMode("gradient") }, label = { Text(stringResource(R.string.sd_gradient)) })
            }
            Text(
                when (bgMode) {
                    "windows" -> stringResource(R.string.sd_pc_wallpaper_hint)
                    "custom" -> stringResource(R.string.sd_custom_image_hint)
                    else -> stringResource(R.string.sd_gradient_hint)
                },
                color = Glass.TextFaint, fontSize = 12.sp,
            )
            if (bgMode == "custom") Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                Button(onClick = { pick.launch("image/*") }) { Text(stringResource(R.string.sd_choose_another)) }
                TextButton(onClick = { vm.setBackground(null) }) { Text(stringResource(R.string.sd_remove)) }
            }
        }

        // Только при связи: значение берётся из welcome ПК (null — не подключены или старая версия ПК).
        val st = vm.conn.state.collectAsStateWithLifecycle().value
        val cover = st.coverLookup
        Section(stringResource(R.string.sd_mode_media)) {
            val autoMedia = vm.autoMedia.collectAsStateWithLifecycle().value
            Row(verticalAlignment = Alignment.CenterVertically) {
                Text(stringResource(R.string.sd_auto_media), modifier = Modifier.weight(1f), color = Glass.Text)
                Switch(autoMedia, vm::setAutoMedia)
            }
            if (cover != null && st.link == com.sidedeck.app.LinkState.Connected)
            Row(verticalAlignment = Alignment.CenterVertically) {
                Column(Modifier.weight(1f)) {
                    Text(stringResource(R.string.sd_cover_lookup), color = Glass.Text, fontSize = 15.sp)
                    Text(stringResource(R.string.sd_cover_lookup_hint), color = Glass.TextFaint, fontSize = 12.sp)
                }
                Switch(cover, { vm.conn.setCoverLookup(it) })
            }
            val lyricsOn = st.lyricsLookup
            if (lyricsOn != null && st.link == com.sidedeck.app.LinkState.Connected)
            Row(verticalAlignment = Alignment.CenterVertically) {
                Column(Modifier.weight(1f)) {
                    Text(stringResource(R.string.sd_lyrics_lookup), color = Glass.Text, fontSize = 15.sp)
                    Text(
                        if (st.yandex == true) stringResource(R.string.sd_lyrics_lookup_yandex)
                        else stringResource(R.string.sd_lyrics_lookup_hint),
                        color = Glass.TextFaint, fontSize = 12.sp,
                    )
                }
                Switch(lyricsOn, { vm.conn.setLyricsLookup(it) })
            }
        }

        val autoOpen = st.autoOpen
        if (autoOpen != null && st.link == com.sidedeck.app.LinkState.Connected) Section(stringResource(R.string.sd_computer)) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                Column(Modifier.weight(1f)) {
                    Text(stringResource(R.string.sd_auto_open), color = Glass.Text, fontSize = 15.sp)
                    Text(stringResource(R.string.sd_debugging_hint), color = Glass.TextFaint, fontSize = 12.sp)
                }
                Switch(autoOpen, { vm.conn.setAutoOpen(it) })
            }
        }

        Section(stringResource(R.string.sd_pc_addr)) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                OutlinedTextField(host, { host = it; hostError = false }, isError = hostError, placeholder = { Text("192.168.1.10") }, singleLine = true, modifier = Modifier.weight(1f))
                Spacer(Modifier.width(8.dp))
                Button(onClick = { hostError = !vm.conn.setManualHost(host) }) { Text("OK") }
            }
            if (hostError) Text(stringResource(R.string.sd_pc_addr_invalid), color = Glass.Danger)
        }

        Section(stringResource(R.string.sd_connection)) {
            OutlinedButton(onClick = { vm.conn.forgetPc() }) { Text(stringResource(R.string.sd_forget_pc)) }
        }

        Text(
            stringResource(R.string.sd_battery_tip),
            color = Glass.TextFaint, fontSize = 13.sp,
        )
        Text(stringResource(R.string.sd_licenses), color = Glass.TextFaint, fontSize = 11.sp)
    }
}

/** Раздел настроек — отдельная стеклянная карточка. */
@Composable
private fun Section(title: String, content: @Composable () -> Unit) {
    Column(Modifier.fillMaxWidth().glass(androidx.compose.foundation.shape.RoundedCornerShape(24.dp)).padding(18.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
        Text(title, color = Glass.TextDim, fontSize = 14.sp, fontWeight = FontWeight.Medium)
        content()
    }
}
