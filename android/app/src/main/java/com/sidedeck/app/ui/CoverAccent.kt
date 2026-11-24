package com.sidedeck.app.ui

import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.os.Build
import androidx.compose.animation.Crossfade
import androidx.compose.animation.core.tween
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.runtime.Composable
import androidx.compose.runtime.produceState
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.blur
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.FilterQuality
import androidx.compose.ui.graphics.ImageBitmap
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.unit.dp
import androidx.core.graphics.ColorUtils
import androidx.palette.graphics.Palette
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
)

/**
 * Акцентный цвет обложки: Vibrant → LightVibrant → Dominant (androidx.palette), затем поднимаем яркость и
 * насыщенность, чтобы цвет читался на тёмном (HSL: L ≥ 0,6, S ≥ 0,5). Сверху яркость ограничена L ≤ 0,8 —
 * у светлых обложек иначе акцент почти белый и неотличим от остального текста. Нет картинки — бирюзовый.
 * Почти серая обложка (S < 0,1: чёрно-белое фото) — тоже бирюзовый: «поднять насыщенность» серого дало бы
 * случайный оттенок (у серого тон 0° — получился бы красный).
 * Тяжёлая функция (Palette считает гистограмму) — звать только в фоне и на маленькой картинке.
 */
fun accentFrom(bitmap: Bitmap?): Color {
    if (bitmap == null) return DefaultAccent
    val p = Palette.from(bitmap).maximumColorCount(16).generate()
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
    val small = scaled(160)           // по ней же считаем цвет — Palette на 160 px быстрая
    val accent = accentFrom(small)
    val backdrop = if (Build.VERSION.SDK_INT >= 31) small else scaled(24)
    return Cover(key, full.asImageBitmap(), backdrop.asImageBitmap(), accent, veilFor(small))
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
 * Фон экрана «Медиа»: размытая обложка + тёмная вуаль 45–60% (по яркости обложки), смена — перекрёстным затуханием 600 мс.
 * Нет обложки — обычный фон приложения (fallback).
 * Android 12+: настоящее размытие blur(48.dp) маленькой копии. Ниже размытия нет — берём копию 24 px и
 * растягиваем на весь экран с билинейным сглаживанием (FilterQuality.Low): получается то же «мыло», бесплатно.
 */
@Composable
fun MediaBackdrop(cover: Cover?, fallback: @Composable () -> Unit) {
    Crossfade(cover, animationSpec = tween(600), label = "mediaBackdrop") { c ->
        if (c == null) fallback()
        else Box(Modifier.fillMaxSize().background(Color(0xFF070A16))) {
            val mod = if (Build.VERSION.SDK_INT >= 31) Modifier.fillMaxSize().blur(48.dp) else Modifier.fillMaxSize()
            Image(c.backdrop, null, mod, contentScale = ContentScale.Crop, filterQuality = FilterQuality.Low)
            Box(Modifier.fillMaxSize().background(Color.Black.copy(alpha = c.veil)))
        }
    }
}
