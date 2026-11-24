package com.sidedeck.app.ui

import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.getValue
import androidx.compose.ui.platform.LocalLifecycleOwner
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.compose.currentStateAsState
import com.sidedeck.app.Connection
import com.sidedeck.app.LinkState

/**
 * Включено ли «слать данные» для открытого экрана: есть связь И приложение на виду (не меньше STARTED).
 * Связь живёт во ViewModel и переживает выключение экрана, поэтому без проверки жизненного цикла
 * ПК продолжал бы считать спектр/графики в пустоту.
 */
@Composable
fun rememberStreamOn(link: LinkState): Boolean {
    val life by LocalLifecycleOwner.current.lifecycle.currentStateAsState()
    return link == LinkState.Connected && life.isAtLeast(Lifecycle.State.STARTED)
}

/**
 * Просим ПК присылать спектр, пока экран «Медиа» открыт и виден. Эффект привязан к `on`:
 * при переподключении или возврате в приложение mediaOn(true) уходит заново,
 * при выходе с экрана, обрыве или ON_STOP — mediaOn(false).
 */
@Composable
fun MediaOnEffect(link: LinkState, conn: Connection) {
    val on = rememberStreamOn(link)
    DisposableEffect(on) {
        if (on) conn.mediaOn(true)
        onDispose { conn.mediaOn(false) }
    }
}
