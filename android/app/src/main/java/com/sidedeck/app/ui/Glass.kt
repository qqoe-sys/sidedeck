package com.sidedeck.app.ui

import android.annotation.SuppressLint
import android.graphics.Bitmap
import android.os.Build
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.Icon
import androidx.compose.material3.Typography
import androidx.compose.runtime.Composable
import androidx.compose.runtime.remember
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.blur
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Shape
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.Font
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontVariation
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import com.sidedeck.app.R

// ---------- Шрифт ----------

/** Manrope — один файл с переменной толщиной (200–800). Под каждую толщину — своя «настройка» файла. */
@OptIn(androidx.compose.ui.text.ExperimentalTextApi::class) // variationSettings ещё помечен как экспериментальный
private fun manrope(w: Int) = Font(
    R.font.manrope, FontWeight(w),
    variationSettings = FontVariation.Settings(FontVariation.weight(w)),
)

val Manrope = FontFamily(manrope(200), manrope(300), manrope(400), manrope(500), manrope(600), manrope(700), manrope(800))

val AppTypography = Typography().run {
    // Во всех стилях Material меняем только семейство шрифта.
    fun TextStyle.m() = copy(fontFamily = Manrope)
    copy(
        displayLarge = displayLarge.m(), displayMedium = displayMedium.m(), displaySmall = displaySmall.m(),
        headlineLarge = headlineLarge.m(), headlineMedium = headlineMedium.m(), headlineSmall = headlineSmall.m(),
        titleLarge = titleLarge.m(), titleMedium = titleMedium.m(), titleSmall = titleSmall.m(),
        bodyLarge = bodyLarge.m(), bodyMedium = bodyMedium.m(), bodySmall = bodySmall.m(),
        labelLarge = labelLarge.m(), labelMedium = labelMedium.m(), labelSmall = labelSmall.m(),
    )
}

// ---------- Цвета ----------

object Glass {
    val Text = Color.White
    val TextDim = Color.White.copy(alpha = 0.62f)
    val TextFaint = Color.White.copy(alpha = 0.38f)
    val Fill = Color.White.copy(alpha = 0.10f)       // «стекло»
    val FillStrong = Color.White.copy(alpha = 0.18f) // нажатое / активное стекло
    val Accent = Color(0xFFA5B4FC)
    val Danger = Color(0xFFFCA5A5)
}

/**
 * Стеклянная поверхность: полупрозрачная заливка + тонкая светлая кромка
 * (сверху ярче, снизу тусклее — как блик на стекле).
 */
fun Modifier.glass(shape: Shape = RoundedCornerShape(28.dp), fill: Color = Glass.Fill): Modifier =
    this.clip(shape)
        .background(fill)
        .border(1.dp, Brush.verticalGradient(listOf(Color.White.copy(0.32f), Color.White.copy(0.06f))), shape)

/**
 * Фон за всем приложением: своя картинка или цветной градиент.
 * blurred — размыть (на Android 12+ настоящее размытие, ниже — просто сильнее затемняем).
 */
@Composable
fun Backdrop(bitmap: Bitmap?, blurred: Boolean) {
    Box(Modifier.fillMaxSize().background(Color(0xFF070A16))) {
        val img = remember(bitmap) { bitmap?.asImageBitmap() }
        val blur = if (blurred && Build.VERSION.SDK_INT >= 31) Modifier.blur(36.dp) else Modifier
        if (img != null) {
            Image(img, null, Modifier.fillMaxSize().then(blur), contentScale = ContentScale.Crop)
        } else {
            // Свой фон по умолчанию: три мягких цветных пятна на тёмно-синем.
            Canvas(Modifier.fillMaxSize().then(blur)) {
                fun blob(c: Color, x: Float, y: Float, r: Float) = drawCircle(
                    Brush.radialGradient(listOf(c, Color.Transparent), center = Offset(size.width * x, size.height * y), radius = size.maxDimension * r),
                    radius = size.maxDimension * r, center = Offset(size.width * x, size.height * y),
                )
                blob(Color(0xFF6D28D9).copy(0.55f), 0.15f, 0.2f, 0.55f)
                blob(Color(0xFF0EA5E9).copy(0.40f), 0.85f, 0.35f, 0.5f)
                blob(Color(0xFFDB2777).copy(0.35f), 0.55f, 1.0f, 0.55f)
            }
        }
        // Затемнение — чтобы белый текст читался на любой картинке.
        Box(Modifier.fillMaxSize().background(Color.Black.copy(alpha = if (blurred) 0.38f else 0.22f)))
    }
}

/**
 * Иконка по имени. Если в проекте есть картинка res/drawable-nodpi/ic_<name>.png (например, от ИИ) —
 * берём её как есть, в цвете. Нет — рисуем векторную иконку-заглушку.
 */
@SuppressLint("DiscouragedApi")
@Composable
fun AppIcon(name: String, fallback: ImageVector, size: Dp = 24.dp, tint: Color = Glass.Text, modifier: Modifier = Modifier) {
    val ctx = LocalContext.current
    val id = remember(name) { ctx.resources.getIdentifier("ic_$name", "drawable", ctx.packageName) }
    if (id != 0) Image(painterResource(id), null, modifier.size(size))
    else Icon(fallback, null, modifier.size(size), tint = tint)
}
