package com.sidedeck.app.ui

import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.os.Build
import androidx.compose.animation.Crossfade
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.tween
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.produceState
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.blur
import androidx.compose.ui.draw.drawBehind
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.FilterQuality
import androidx.compose.ui.graphics.ImageBitmap
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.graphics.toArgb
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.unit.dp
import androidx.core.graphics.ColorUtils
import androidx.palette.graphics.Palette
import com.sidedeck.app.BackdropMode
import com.sidedeck.app.backdropMode
import com.sidedeck.app.silkColors
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext

/** Акцент, когда обложки нет (или она серая): бирюзовый, как на образце. */
val DefaultAccent = Color(0xFF4DEBE5)

/**
 * Всё, что экрану «Медиа» нужно от одной обложки, — готовится ОДИН раз на каждую новую картинку и не на
 * главном потоке: сама обложка, маленькая копия для фона и акцентный цвет.
 */
class Cover(
    val key: String,            // ключ трека (artKey): по нему экран отличает «новый трек» от «та же песня, картинка получше»
    val full: ImageBitmap,      // для рамки (не больше ~1024 px по большей стороне)
    val backdrop: ImageBitmap,  // для фона: ≥ Android 12 — ~160 px (размоет blur), ниже — 24 px (растянем с билинейным сглаживанием)
    val accent: Color,
    val veil: Float,            // затемнение фона 0,45…0,6: на светлой обложке темнее, чтобы белый текст читался
    val silk: IntArray,         // 4 тёмных ARGB-цвета для живого фона «шёлк» (см. silkColors в MediaStyle.kt)
)

/**
 * Акцентный цвет обложки: Vibrant → LightVibrant → Dominant (androidx.palette), затем поднимаем яркость и
 * насыщенность, чтобы цвет читался на тёмном (HSL: L ≥ 0,6, S ≥ 0,5). Сверху яркость ограничена L ≤ 0,8 —
 * у светлых обложек иначе акцент почти белый и неотличим от остального текста. Нет подходящего цвета — бирюзовый.
 * Почти серая обложка (S < 0,1: чёрно-белое фото) — тоже бирюзовый: «поднять насыщенность» серого дало бы
 * случайный оттенок (у серого тон 0° — получился бы красный).
 * Палитру (Palette — тяжёлая, считает гистограмму) строит decodeCover один раз в фоне на маленькой картинке.
 */
fun accentFrom(p: Palette): Color {
    val swatch = p.vibrantSwatch ?: p.lightVibrantSwatch ?: p.dominantSwatch ?: return DefaultAccent
    val hsl = FloatArray(3)
    ColorUtils.colorToHSL(swatch.rgb, hsl)
    if (hsl[1] < 0.1f) return DefaultAccent
    hsl[1] = hsl[1].coerceAtLeast(0.5f)
    hsl[2] = hsl[2].coerceIn(0.6f, 0.8f)
    return Color(ColorUtils.HSLToColor(hsl))
}

/** Раскодировать обложку и всё посчитать (вызывать в фоне). Битая картинка — null. */
fun decodeCover(bytes: ByteArray, key: String): Cover? {
    // Сначала только размеры: огромную картинку раскодируем сразу уменьшенной (inSampleSize — степень двойки).
    val bounds = BitmapFactory.Options().apply { inJustDecodeBounds = true }
    BitmapFactory.decodeByteArray(bytes, 0, bytes.size, bounds)
    if (bounds.outWidth <= 0 || bounds.outHeight <= 0) return null
    var sample = 1
    while (maxOf(bounds.outWidth, bounds.outHeight) / (sample * 2) >= 1024) sample *= 2
    val decoded = BitmapFactory.decodeByteArray(bytes, 0, bytes.size, BitmapFactory.Options().apply { inSampleSize = sample })
        ?: return null
    // inSampleSize уменьшает только в 2, 4, 8… раз — дожимаем точно до 1024 по большей стороне.
    val big = maxOf(decoded.width, decoded.height)
    val full = if (big <= 1024) decoded else {
        val k = 1024f / big
        Bitmap.createScaledBitmap(decoded, (decoded.width * k).toInt().coerceAtLeast(1), (decoded.height * k).toInt().coerceAtLeast(1), true)
            .also { if (it !== decoded) decoded.recycle() }
    }
    full.prepareToDraw() // подсказка системе: загрузить в видеопамять заранее, а не на первом кадре

    fun scaled(w: Int): Bitmap {
        val h = (full.height.toLong() * w / full.width).toInt().coerceAtLeast(1)
        return Bitmap.createScaledBitmap(full, w, h, true) // true — со сглаживанием
    }
    val small = scaled(160)           // по ней же считаем цвета — Palette на 160 px быстрая
    val palette = Palette.from(small).maximumColorCount(16).generate()
    val accent = accentFrom(palette)
    // Цвета шёлка — из тех же «образцов» палитры (по порядку: яркий, тёмный яркий, приглушённый, основной);
    // каких-то нет (null) — silkColors достроит их из акцента.
    val swatches = listOf(palette.vibrantSwatch, palette.darkVibrantSwatch, palette.mutedSwatch, palette.dominantSwatch)
    val silk = silkColors(swatches.map { it?.rgb }, accent.toArgb())
    val backdrop = if (Build.VERSION.SDK_INT >= 31) small else scaled(24)
    return Cover(key, full.asImageBitmap(), backdrop.asImageBitmap(), accent, veilFor(small), silk)
}

/**
 * Обложка для экрана «Медиа». Пока новая картинка готовится, остаётся прежняя (без мигания пустотой);
 * пропала картинка совсем — сразу null. Пересчёт — только когда пришёл другой массив байт.
 */
@Composable
fun rememberCover(bytes: ByteArray?, key: String): Cover? =
    produceState<Cover?>(null, bytes) {
        // key берём вместе с bytes: они приходят в одном обновлении состояния (см. Connection, сообщение media/art).
        value = if (bytes == null) null
        else withContext(Dispatchers.Default) { runCatching { decodeCover(bytes, key) }.getOrNull() }
    }.value

/**
 * Насколько затемнить фон: средняя яркость маленькой копии (0..1) → вуаль 0,45 (тёмная обложка) … 0,6 (светлая).
 * Яркость — по формуле Rec. 709 (зелёный «светлее» синего), переход плавный между 0,3 и 0,75.
 */
private fun veilFor(small: Bitmap): Float {
    val px = IntArray(small.width * small.height)
    small.getPixels(px, 0, small.width, 0, 0, small.width, small.height)
    var sum = 0.0
    for (c in px) sum += 0.2126 * ((c shr 16) and 0xFF) + 0.7152 * ((c shr 8) and 0xFF) + 0.0722 * (c and 0xFF)
    val lum = (sum / px.size / 255.0).toFloat()
    val t = ((lum - 0.3f) / 0.45f).coerceIn(0f, 1f)
    return 0.45f + 0.15f * t
}

/**
 * Фон экрана «Медиа». Нет обложки — обычный фон приложения (fallback).
 * - silk = true (переключатель «Живой фон»): переливающийся «шёлк» в цветах обложки (OpenGL, см. SilkBackground)
 *   + вуаль втрое слабее обычной (у шёлка свои тени и блики). При смене трека шёлк НЕ пересоздаётся и НЕ мигает: тот же
 *   рисовальщик получает новые цвета и сам плавно перетекает в них за 1 с.
 * - иначе (или если OpenGL на этом телефоне не завёлся) — размытая обложка + тёмная вуаль 45–60% (по яркости обложки).
 *   Android 12+: настоящее размытие blur(48.dp) маленькой копии. Ниже размытия нет — берём копию 24 px и
 *   растягиваем на весь экран с билинейным сглаживанием (FilterQuality.Low): получается то же «мыло», бесплатно.
 * Смена режима (шёлк ↔ размытая обложка ↔ обычный фон) и смена картинки у размытой обложки — перекрёстным
 * затуханием 600 мс.
 * playing — играет ли трек: на паузе шёлк замирает и не тратит батарею.
 */
@Composable
fun MediaBackdrop(cover: Cover?, silk: Boolean, playing: Boolean, blurred: Boolean, fallback: @Composable () -> Unit) {
    // OpenGL отказал один раз — дальше до ухода с экрана не пробуем (remember переживает смену трека).
    var glFailed by remember { mutableStateOf(false) }
    // Содержимое Crossfade может быть «старым» замыканием — читаем «играет» через State, чтобы оно всегда было свежим.
    val playingNow by rememberUpdatedState(playing)
    // Последняя НЕпустая обложка (тот же приём, что у rememberUpdatedState: State обновляется при каждой
    // перекомпоновке). Шёлк берёт цвета отсюда: так он видит самую свежую обложку, а если обложка пропала
    // и шёлк ещё 600 мс тает поверх обычного фона, ему всё равно есть что рисовать (null не придёт).
    val silkCover = remember { mutableStateOf(cover) }
    if (cover != null) silkCover.value = cover
    // Ключ для Crossfade. Важно: Crossfade сравнивает ключи на равенство, и пока ключ тот же, ничего не
    // перерисовывает «с нуля». В режиме шёлка ключ один на все треки (SILK_KEY) — смена трека или замена
    // картинки Windows на обложку 1000 px НЕ запускает затухание: тот же SilkBackground остаётся полностью
    // видимым и только перетекает в новые цвета. У размытой обложки ключ — сама обложка (Cover сравнивается
    // как объект: новая картинка = новый ключ), там это настоящее затухание одной картинки в другую.
    val key: Any? = when (backdropMode(cover != null, silk, glFailed)) {
        BackdropMode.Fallback -> null
        BackdropMode.Silk -> SILK_KEY
        BackdropMode.Blur -> cover
    }
    Crossfade(key, animationSpec = tween(600), label = "mediaBackdrop") { k ->
        when (k) {
            null -> fallback()
            SILK_KEY -> Box(Modifier.fillMaxSize()) {
                val c = silkCover.value ?: return@Box // на деле не бывает: в шёлк попадаем только с обложкой
                SilkBackground(c.silk, playingNow, Modifier.fillMaxSize(), onGlFailed = { glFailed = true })
                // Вуаль плавно меняется 1 с. Значение читаем только в drawBehind (при рисовании), а не здесь:
                // иначе каждый кадр анимации перекомпоновывал бы весь фон, а так — лишь перерисовывает слой.
                // Вуаль у шёлка втрое слабее обычной: у него свои тени, а сильная вуаль гасила блики складок.
                val veil = animateFloatAsState(c.veil * 0.33f, tween(1000), label = "silkVeil")
                Box(Modifier.fillMaxSize().drawBehind { drawRect(Color.Black, alpha = veil.value) })
            }
            is Cover -> Box(Modifier.fillMaxSize().background(Color(0xFF070A16))) {
                val mod = if (blurred && Build.VERSION.SDK_INT >= 31) Modifier.fillMaxSize().blur(48.dp) else Modifier.fillMaxSize()
                Image(if (blurred) k.backdrop else k.full, null, mod, contentScale = ContentScale.Crop, filterQuality = FilterQuality.Low)
                Box(Modifier.fillMaxSize().background(Color.Black.copy(alpha = k.veil)))
            }
        }
    }
}

private const val SILK_KEY = "silk"
