package com.sidedeck.app.ui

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
        Text("Настройки", color = Glass.Text, fontSize = 28.sp, fontWeight = FontWeight.Light)

        Section("Поворот экрана") {
            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                listOf("auto" to "Авто", "portrait" to "Вертикально", "landscape" to "Горизонтально").forEach { (k, n) ->
                    FilterChip(orientation == k, { vm.setOrientation(k) }, label = { Text(n) })
                }
            }
        }

        Section("Фон") {
            val bgMode by vm.bgMode.collectAsStateWithLifecycle()
            Row(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalAlignment = Alignment.CenterVertically) {
                FilterChip(bgMode == "windows", { vm.setBgMode("windows") }, label = { Text("Обои компьютера") })
                FilterChip(bgMode == "custom", { if (bg != null) vm.setBgMode("custom") else pick.launch("image/*") }, label = { Text("Своя картинка") })
                FilterChip(bgMode == "gradient", { vm.setBgMode("gradient") }, label = { Text("Градиент") })
            }
            Text(
                when (bgMode) {
                    "windows" -> "Текущие обои рабочего стола компьютера (в том числе Wallpaper Engine), размытые. Меняются сами, когда меняете обои."
                    "custom" -> "Картинка с телефона. На часах — чёткая, на остальных экранах — размытая."
                    else -> "Цветной градиент без картинки."
                },
                color = Glass.TextFaint, fontSize = 12.sp,
            )
            if (bgMode == "custom") Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                Button(onClick = { pick.launch("image/*") }) { Text("Выбрать другую") }
                TextButton(onClick = { vm.setBackground(null) }) { Text("Убрать") }
            }
        }

        // Только при связи: значение берётся из welcome ПК (null — не подключены или старая версия ПК).
        val st = vm.conn.state.collectAsStateWithLifecycle().value
        val cover = st.coverLookup
        Section("Медиа") {
            val autoMedia = vm.autoMedia.collectAsStateWithLifecycle().value
            Row(verticalAlignment = Alignment.CenterVertically) {
                Text("Автоматически переходить с часов в медиа", modifier = Modifier.weight(1f), color = Glass.Text)
                Switch(autoMedia, vm::setAutoMedia)
            }
            if (cover != null && st.link == com.sidedeck.app.LinkState.Connected)
            Row(verticalAlignment = Alignment.CenterVertically) {
                Column(Modifier.weight(1f)) {
                    Text("Искать обложки в интернете", color = Glass.Text, fontSize = 15.sp)
                    Text("Названия треков уходят в Яндекс Музыку и Apple", color = Glass.TextFaint, fontSize = 12.sp)
                }
                Switch(cover, { vm.conn.setCoverLookup(it) })
            }
            val lyricsOn = st.lyricsLookup
            if (lyricsOn != null && st.link == com.sidedeck.app.LinkState.Connected)
            Row(verticalAlignment = Alignment.CenterVertically) {
                Column(Modifier.weight(1f)) {
                    Text("Текст песен и сведения о треке", color = Glass.Text, fontSize = 15.sp)
                    Text(
                        if (st.yandex == true) "Названия треков уходят в Яндекс Музыку (от вашего аккаунта), lrclib.net, Apple и Deezer"
                        else "Названия треков уходят в lrclib.net, Apple и Deezer",
                        color = Glass.TextFaint, fontSize = 12.sp,
                    )
                }
                Switch(lyricsOn, { vm.conn.setLyricsLookup(it) })
            }
        }

        val autoOpen = st.autoOpen
        if (autoOpen != null && st.link == com.sidedeck.app.LinkState.Connected) Section("Компьютер") {
            Row(verticalAlignment = Alignment.CenterVertically) {
                Column(Modifier.weight(1f)) {
                    Text("Открывать SideDeck на телефоне при запуске на ПК", color = Glass.Text, fontSize = 15.sp)
                    Text("Через USB или сопряжённую отладку по Wi-Fi", color = Glass.TextFaint, fontSize = 12.sp)
                }
                Switch(autoOpen, { vm.conn.setAutoOpen(it) })
            }
        }

        Section("Адрес компьютера (если по Wi-Fi он не находится сам)") {
            Row(verticalAlignment = Alignment.CenterVertically) {
                OutlinedTextField(host, { host = it; hostError = false }, isError = hostError, placeholder = { Text("192.168.1.10") }, singleLine = true, modifier = Modifier.weight(1f))
                Spacer(Modifier.width(8.dp))
                Button(onClick = { hostError = !vm.conn.setManualHost(host) }) { Text("OK") }
            }
            if (hostError) Text("Введите IP или имя ПК без порта и пути.", color = Glass.Danger)
        }

        Section("Подключение") {
            OutlinedButton(onClick = { vm.conn.forgetPc() }) { Text("Забыть компьютер и подключиться заново") }
        }

        Text(
            "Совет: если телефон постоянно стоит на зарядке, включите в настройках батареи ограничение заряда " +
                "(например, до 85 %), если оно есть. Так аккумулятор прослужит дольше.",
            color = Glass.TextFaint, fontSize = 13.sp,
        )
        Text("Шрифты Manrope, Orbitron — SIL Open Font License 1.1. Иконки — Material Icons, androidx.palette (Apache 2.0).", color = Glass.TextFaint, fontSize = 11.sp)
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
