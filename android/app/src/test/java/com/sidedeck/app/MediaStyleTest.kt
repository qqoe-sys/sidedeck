package com.sidedeck.app

import kotlin.math.abs
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class MediaStyleTest {
    @Test fun hsl_roundTrip() {
        for (c in intArrayOf(0xFFFF0000.toInt(), 0xFF336699.toInt(), 0xFF808080.toInt(), 0xFF000000.toInt())) {
            val hsl = rgbToHsl(c)
            val back = hslToRgb(hsl[0], hsl[1], hsl[2])
            for (shift in intArrayOf(16, 8, 0)) // поканально, допуск ±1 на округление
                assertTrue(abs(((c shr shift) and 0xFF) - ((back shr shift) and 0xFF)) <= 1)
            assertEquals(0xFF, (back ushr 24) and 0xFF)
        }
    }
    @Test fun silkColors_alwaysFourDarkColors() {
        val out = silkColors(listOf(0xFFE91E63.toInt(), null, 0xFF3F51B5.toInt(), 0xFFFFEB3B.toInt()), 0xFF4DEBE5.toInt())
        assertEquals(4, out.size)
        for (c in out) { val l = rgbToHsl(c)[2]; assertTrue(l in 0.10f..0.40f) }
    }
    @Test fun silkColors_allNull_derivedFromAccent() {
        val out = silkColors(listOf(null, null, null, null), 0xFF4DEBE5.toInt())
        assertEquals(4, out.toSet().size) // все разные
        for (c in out) assertTrue(abs(hueDist(rgbToHsl(c)[0], rgbToHsl(0xFF4DEBE5.toInt())[0])) <= 40f)
    }
    @Test fun silkColors_grayAccent_stillDarkAndDistinct() {
        val out = silkColors(listOf(null, null, null, null), 0xFF808080.toInt())
        assertEquals(4, out.toSet().size)
        for (c in out) assertTrue(rgbToHsl(c)[2] in 0.10f..0.40f)
    }
    @Test fun vinylSpeed_rampsUpInAboutHalfSecond() {
        var v = 0f; repeat(36) { v = vinylSpeedStep(v, true, 1 / 60f) } // 0,6 с
        assertTrue(v >= VINYL_DEG_PER_SEC * 0.95f)
    }
    @Test fun vinylSpeed_stopsInAboutOnePointTwoSeconds() {
        var v = VINYL_DEG_PER_SEC; repeat(72) { v = vinylSpeedStep(v, false, 1 / 60f) } // 1,2 с
        assertEquals(0f, v, 0.001f)
    }
    @Test fun vinylSpeed_reversesSmoothlyFromCurrent() {
        val half = VINYL_DEG_PER_SEC / 2
        val next = vinylSpeedStep(half, true, 1 / 60f)
        assertTrue(next > half && next - half < VINYL_DEG_PER_SEC * 0.05f) // без скачка
    }
    @Test fun vinylAngle_wrapsAt360() {
        assertEquals(10f, vinylAngleStep(350f, 200f, 0.1f), 0.001f)
    }
    @Test fun nowPlayingLabel_texts() {
        assertEquals("СЕЙЧАС ИГРАЕТ", nowPlayingLabel(true))
        assertEquals("ПАУЗА", nowPlayingLabel(false))
    }
    @Test fun parseAlbum_missingOrNull_isEmpty() {
        assertEquals("", parseAlbum(null))
        assertEquals("", parseAlbum(Any()))   // JSONObject.NULL и прочее не-String (org.json в JVM-тестах — заглушка, его не трогаем)
        assertEquals("The Album", parseAlbum("The Album"))
    }
    private fun hueDist(a: Float, b: Float) = ((a - b + 540f) % 360f) - 180f
    @Test fun backdropMode_byCoverSilkAndGl() {
        // Нет обложки — всегда обычный фон, что бы ни было включено.
        assertEquals(BackdropMode.Fallback, backdropMode(hasCover = false, silkOn = true, glFailed = false))
        assertEquals(BackdropMode.Fallback, backdropMode(hasCover = false, silkOn = false, glFailed = true))
        assertEquals(BackdropMode.Silk, backdropMode(hasCover = true, silkOn = true, glFailed = false))
        // Шёлк выключен или OpenGL отказал — размытая обложка.
        assertEquals(BackdropMode.Blur, backdropMode(hasCover = true, silkOn = false, glFailed = false))
        assertEquals(BackdropMode.Blur, backdropMode(hasCover = true, silkOn = true, glFailed = true))
    }
}
