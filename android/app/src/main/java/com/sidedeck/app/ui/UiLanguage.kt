package com.sidedeck.app.ui

import android.content.res.Configuration
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.remember
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalResources
import java.util.Locale

/** Overrides app strings without recreating the activity or changing the phone's language. */
@Composable
internal fun ProvideSideDeckLanguage(tag: String, content: @Composable () -> Unit) {
    val context = LocalContext.current
    val current = LocalConfiguration.current
    val resources = remember(context, current, tag) {
        val configuration = Configuration(current).apply { setLocale(Locale.forLanguageTag(tag)) }
        context.createConfigurationContext(configuration).resources
    }
    CompositionLocalProvider(LocalResources provides resources, content = content)
}
