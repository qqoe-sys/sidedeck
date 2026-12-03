package com.sidedeck.app.ui

import com.sidedeck.app.R
import androidx.compose.ui.res.stringResource
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Switch
import androidx.compose.material3.SwitchDefaults
import androidx.compose.material3.Text
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.input.pointer.PointerEventPass
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.collectLatest

/** Через сколько без касаний прячутся кнопки режима и сколько длится затухание. */
const val AUTO_HIDE_MS = 4000L
const val AUTO_HIDE_FADE_MS = 300

/**
 * Контроллер автоскрытия кнопок: visible = true сразу после касания и ещё 4 с.
 *
 * Сам по себе — State<Boolean>, поэтому его можно читать как `state.value` или `state.visible`.
 * Важно: читать visible нужно только там, где рисуются кнопки, — тогда при каждом касании
 * перерисовывается лишь слой кнопок, а не весь экран режима.
 */
@Stable
class AutoHideState internal constructor() : State<Boolean> {
    private val shown = mutableStateOf(true) // при входе в режим кнопки видны

    /** Видны ли кнопки сейчас. */
    val visible: Boolean get() = shown.value
    override val value: Boolean get() = shown.value

    // Счётчик касаний. StateFlow отдаёт подписчику текущее значение сразу (отсчёт начнётся с входа
    // в режим) и сливает частые изменения в одно. Это не Compose-состояние — экран от него не перерисуется.
    private val pokes = MutableStateFlow(0L)
    internal val activity: kotlinx.coroutines.flow.StateFlow<Long> get() = pokes

    /** Было касание: показать кнопки и начать отсчёт 4 с заново. Дёшево — можно звать на каждое событие. */
    fun poke() { pokes.value = pokes.value + 1 } // касания приходят в главном потоке — гонок нет

    /** Таймер: каждое новое касание отменяет прежний отсчёт (collectLatest) и запускает новый. */
    internal suspend fun run() {
        pokes.collectLatest {
            shown.value = true // если уже true — Compose ничего не перерисует
            delay(AUTO_HIDE_MS)
            shown.value = false
        }
    }
}

/** Создать контроллер автоскрытия; таймер живёт, пока экран на месте. */
@Composable
fun rememberAutoHide(): AutoHideState {
    val state = remember { AutoHideState() }
    LaunchedEffect(state) {
        state.run() // первый отсчёт — сразу с момента входа в режим
    }
    return state
}

/**
 * Следить за касаниями в этой области и будить кнопки.
 *
 * PointerEventPass.Initial — событие видим раньше дочерних элементов (идёт сверху вниз),
 * а consume() не вызываем — значит, касание дальше получает экран как обычно, ничего не «съедаем».
 */
fun Modifier.autoHideTouches(state: AutoHideState): Modifier = pointerInput(state) {
    awaitPointerEventScope {
        while (true) {
            awaitPointerEvent(PointerEventPass.Initial)
            state.poke()
        }
    }
}

/**
 * Стеклянная выпадающая панель настроек экрана. Ширина ~280 dp (телефон чаще лежит горизонтально),
 * высота ограничена экраном — если строк много, панель прокручивается.
 */
@Composable
fun ScreenSettingsPanel(modifier: Modifier = Modifier, content: @Composable ColumnScope.() -> Unit) {
    Column(
        modifier.width(280.dp)
            .glass(RoundedCornerShape(22.dp), Color(0xFF1B1F33).copy(alpha = 0.72f)) // плотнее обычного стекла — текст читается поверх любого фона
            .verticalScroll(rememberScrollState())
            .padding(vertical = 10.dp),
    ) {
        Text(
            stringResource(R.string.sd_screen_settings), color = Glass.TextDim, fontSize = 13.sp, fontWeight = FontWeight.Medium,
            modifier = Modifier.padding(horizontal = 18.dp, vertical = 6.dp),
        )
        content()
    }
}

/** Строка панели: подпись и переключатель. Нажать можно на всю строку, не только на переключатель. */
@Composable
fun SettingSwitch(title: String, checked: Boolean, onChange: (Boolean) -> Unit) {
    Row(
        Modifier.fillMaxWidth()
            .clickable { onChange(!checked) }
            .padding(horizontal = 18.dp, vertical = 6.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Text(title, color = Glass.Text, fontSize = 15.sp, modifier = Modifier.weight(1f))
        Spacer(Modifier.width(12.dp))
        Switch(
            checked, onChange,
            colors = SwitchDefaults.colors(checkedTrackColor = Glass.Accent, checkedThumbColor = Color(0xFF1E1B4B)),
        )
    }
}
