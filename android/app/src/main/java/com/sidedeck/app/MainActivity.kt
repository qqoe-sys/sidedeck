package com.sidedeck.app

import android.app.Application
import android.content.Context
import android.content.Intent
import android.content.pm.ActivityInfo
import androidx.activity.viewModels
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.view.WindowManager
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.compose.runtime.*
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.WindowInsetsControllerCompat
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewModelScope
import androidx.lifecycle.viewmodel.compose.viewModel
import com.sidedeck.app.ui.ProvideSideDeckLanguage
import com.sidedeck.app.ui.SideDeckApp
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.launch
import java.io.File

/** Живёт дольше экрана (переживает поворот), держит связь с ПК и настройки. */
class MainViewModel(app: Application) : AndroidViewModel(app) {
    val conn = Connection(app, viewModelScope).also { it.start() }
    private val prefs = app.getSharedPreferences("sidedeck", Context.MODE_PRIVATE)
    private val bgFile = File(app.filesDir, "background.jpg")

    private val bgLock = Mutex()
    val background = MutableStateFlow<Bitmap?>(null)
    val orientation = MutableStateFlow(prefs.getString("orientation", "auto") ?: "auto")

    init { viewModelScope.launch(Dispatchers.IO) { bgLock.withLock { background.value = loadBg(bgFile) } } }

    fun setOrientation(o: String) { orientation.value = o; prefs.edit().putString("orientation", o).apply() }

    /** Откуда фон: "windows" — обои рабочего стола ПК (по умолчанию), "custom" — своя картинка, "gradient". */
    val bgMode = MutableStateFlow(prefs.getString("bgMode", "windows") ?: "windows")
    fun setBgMode(m: String) { bgMode.value = m; prefs.edit().putString("bgMode", m).apply() }

    /** Режим, который попросили открыть при запуске (--es mode …); экран забирает его и сбрасывает в null. */
    val openMode = MutableStateFlow<String?>(null)

    /** Язык интерфейса: выбранный в настройках, а до выбора — по языку телефона. */
    val language = MutableStateFlow(savedUiLanguage(prefs))
    fun setLanguage(tag: String) {
        if (tag != "en" && tag != "ru") return
        language.value = tag
        prefs.edit().putString("ui.language", tag).commit() // commit: sendLanguage ниже читает уже новое значение
        conn.sendLanguage() // трей и сообщения ПК — на том же языке
    }

    val backgroundBlur = MutableStateFlow(prefs.getBoolean("backgroundBlur", true))
    fun setBackgroundBlur(enabled: Boolean) {
        backgroundBlur.value = enabled
        prefs.edit().putBoolean("backgroundBlur", enabled).apply()
    }

    /** Скорость курсора тачпада — запоминаем между запусками. */
    val touchSpeed = MutableStateFlow(prefs.getFloat("touchSpeed", 1.6f))
    fun setTouchSpeed(v: Float) { touchSpeed.value = v; prefs.edit().putFloat("touchSpeed", v).apply() }

    // ---------- Настройки экранов (шестерёнка в углу режима) — все по умолчанию включены ----------
    /** Флаг из prefs: читаем при запуске, по умолчанию true. */
    private fun flag(key: String, default: Boolean = true) = MutableStateFlow(prefs.getBoolean(key, default))
    /** Меняем флаг и сразу сохраняем, чтобы выбор пережил перезапуск. */
    private fun save(flow: MutableStateFlow<Boolean>, key: String, v: Boolean) {
        flow.value = v; prefs.edit().putBoolean(key, v).apply()
    }

    /** Медиа: «Свечение под басы» — обложка светится в такт басам. */
    val autoMedia = flag("media.autoSwitch")
    fun setAutoMedia(v: Boolean) = save(autoMedia, "media.autoSwitch", v)
    /** Медиа: «Живой фон» — переливающийся «шёлк» в цветах обложки вместо размытой картинки. */
    val mediaSilk = flag("media.silk")
    fun setMediaSilk(v: Boolean) = save(mediaSilk, "media.silk", v)
    /** Медиа: «Винил» — пластинка за обложкой, вращается, пока играет музыка. */
    val mediaVinyl = flag("media.vinyl")
    fun setMediaVinyl(v: Boolean) = save(mediaVinyl, "media.vinyl", v)
    /** Медиа: что на странице 2 — "lyrics" (текст песни, по умолчанию) или "analyzer" (BPM и анализатор звука). */
    private val _mediaPage2 = MutableStateFlow(prefs.getString("media.page2", "lyrics") ?: "lyrics")
    val mediaPage2: StateFlow<String> = _mediaPage2
    fun setMediaPage2(v: String) { _mediaPage2.value = v; prefs.edit().putString("media.page2", v).apply() }
    val mediaBassGlow = flag("media.bassGlow")
    fun setMediaBassGlow(v: Boolean) = save(mediaBassGlow, "media.bassGlow", v)
    /** Медиа: «Пульсация рамки» — рамка обложки чуть «дышит» под басы. */
    val mediaBassPulse = flag("media.bassPulse")
    fun setMediaBassPulse(v: Boolean) = save(mediaBassPulse, "media.bassPulse", v)
    /** Часы: «Секунды». */
    val clockSeconds = flag("clock.seconds")
    fun setClockSeconds(v: Boolean) = save(clockSeconds, "clock.seconds", v)
    /** Часы: «24-часовой формат». */
    val clockH24 = flag("clock.h24")
    fun setClockH24(v: Boolean) = save(clockH24, "clock.h24", v)
    /** Часы: «Покачивание». */
    val clockSway = flag("clock.sway")
    fun setClockSway(v: Boolean) = save(clockSway, "clock.sway", v)
    /** Часы: «Пылинки». */
    val clockDust = flag("clock.dust")
    fun setClockDust(v: Boolean) = save(clockDust, "clock.dust", v)
    val clockAmbient = flag("clock.ambient", false)
    fun setClockAmbient(v: Boolean) = save(clockAmbient, "clock.ambient", v)

    /** Копируем картинку к себе: не нужны вечные права на галерею, и фон переживёт удаление оригинала. */
    fun setBackground(uri: Uri?) = viewModelScope.launch(Dispatchers.IO) {
        bgLock.withLock {
            if (uri == null) {
                if (!bgFile.exists() || bgFile.delete()) {
                    background.value = null
                    setBgMode("windows")
                }
                return@withLock
            }
            var temp: File? = null
            try {
                val file = File.createTempFile("background-", ".tmp", bgFile.parentFile)
                temp = file
                val resolver = getApplication<Application>().contentResolver
                resolver.openInputStream(uri)?.use { input ->
                    file.outputStream().use { output ->
                        input.copyTo(output)
                        output.fd.sync()
                    }
                } ?: return@withLock
                val bitmap = loadBg(file) ?: return@withLock
                ensureActive()
                android.system.Os.rename(file.path, bgFile.path)
                background.value = bitmap
                setBgMode("custom")
            } catch (e: Exception) {
                if (e is kotlinx.coroutines.CancellationException) throw e
                android.util.Log.w("SideDeck", "Не удалось заменить фон", e)
            } finally {
                temp?.delete()
            }
        }
    }

    /** Декодируем с уменьшением до ~1600 px: полноразмерное фото съело бы память старого телефона. */
    private fun loadBg(file: File): Bitmap? {
        if (!file.exists()) return null
        val bounds = BitmapFactory.Options().apply { inJustDecodeBounds = true }
        BitmapFactory.decodeFile(file.path, bounds)
        var sample = 1
        while (maxOf(bounds.outWidth, bounds.outHeight) / (sample * 2) >= 1600) sample *= 2
        return BitmapFactory.decodeFile(file.path, BitmapFactory.Options().apply { inSampleSize = sample })
    }
}

class MainActivity : ComponentActivity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        // Показываться поверх экрана блокировки и включать экран, когда ПК открыл нас по adb.
        if (Build.VERSION.SDK_INT >= 27) { setShowWhenLocked(true); setTurnScreenOn(true) }
        // Рисовать и в области выреза камеры: без этого Android оставляет чёрную полосу
        // по короткому краю (в горизонтальном положении — сбоку), где стоит фронталка.
        if (Build.VERSION.SDK_INT >= 28) {
            window.attributes = window.attributes.apply {
                layoutInDisplayCutoutMode = if (Build.VERSION.SDK_INT >= 30)
                    WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_ALWAYS
                else WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES
            }
        }
        hideSystemBars()
        applyLaunchExtras(intent)

        setContent {
            val vm: MainViewModel = viewModel()
            val state by vm.conn.state.collectAsStateWithLifecycle()
            val orientation by vm.orientation.collectAsStateWithLifecycle()

            // Пока ПК на связи — экран не гаснет. Связь пропала (ПК выключен) — гаснет по таймауту системы.
            LaunchedEffect(state.link) {
                if (state.link == LinkState.Connected) window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
                else window.clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
            }
            LaunchedEffect(orientation) {
                requestedOrientation = when (orientation) {
                    "portrait" -> ActivityInfo.SCREEN_ORIENTATION_SENSOR_PORTRAIT
                    "landscape" -> ActivityInfo.SCREEN_ORIENTATION_SENSOR_LANDSCAPE
                    else -> ActivityInfo.SCREEN_ORIENTATION_FULL_SENSOR
                }
            }
            val language by vm.language.collectAsStateWithLifecycle()
            ProvideSideDeckLanguage(language) { SideDeckApp(vm, state) }
        }
    }

    private val model: MainViewModel by viewModels()

    // Приложение уже открыто (singleTask) — новый запуск приходит сюда, а не в onCreate.
    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        applyLaunchExtras(intent)
    }

    /**
     * Запуск с параметрами — для ярлыков и проверки по adb (на MIUI adb не может нажимать на экран):
     *   adb shell am start -n com.sidedeck.app/.MainActivity --es mode sensors --es lang en
     * mode — имя режима (clock, media, sensors, tiles, touchpad, screen, settings) или home; lang — ru / en.
     * Ничего опасного: только переход между экранами и язык, как если бы человек нажал сам.
     */
    private fun applyLaunchExtras(intent: Intent?) {
        intent ?: return
        intent.getStringExtra("lang")?.let(model::setLanguage)
        intent.getStringExtra("mode")?.let { model.openMode.value = it.lowercase() }
    }

    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (hasFocus) hideSystemBars()
    }

    /** Полноэкранный режим: панели Android прячутся, вызываются свайпом от края. */
    private fun hideSystemBars() {
        WindowCompat.setDecorFitsSystemWindows(window, false)
        WindowCompat.getInsetsController(window, window.decorView).apply {
            hide(WindowInsetsCompat.Type.systemBars())
            systemBarsBehavior = WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
        }
    }
}
