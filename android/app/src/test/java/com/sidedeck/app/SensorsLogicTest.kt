package com.sidedeck.app

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class SensorsLogicTest {
    @Test fun fpsVisible_hysteresis() {
        assertTrue(fpsVisible(true, 0, 100))    // FPS идёт — блок виден
        assertTrue(fpsVisible(false, 1000, 3500)) // FPS пропал 2,5 с назад (Alt+Tab) — ещё держим
        assertFalse(fpsVisible(false, 1000, 4100)) // пропал 3,1 с назад — прячем
        assertFalse(fpsVisible(false, 0, 100))   // FPS не было вовсе — блока нет
    }

    @Test fun leadingNumber_parsesFirstNumber() {
        assertEquals(67f, leadingNumber("67 °C")!!, 0f)
        assertEquals(-3.5f, leadingNumber("−3,5 LUFS")!!, 1e-6f)
        assertEquals(12.4f, leadingNumber("12.4 / 32 GB")!!, 1e-6f)
        assertEquals(2450f, leadingNumber("Clock 2450 MHz")!!, 0f)
        assertNull(leadingNumber("—"))
        assertNull(leadingNumber(""))
    }

    @Test fun appendCapped_keepsNewestTail() {
        assertEquals(listOf(1), appendCapped(emptyList(), 1, 3))
        assertEquals(listOf(1, 2, 3), appendCapped(listOf(1, 2), 3, 3))
        assertEquals(listOf(2, 3, 4), appendCapped(listOf(1, 2, 3), 4, 3))
        assertEquals(listOf(4, 5, 6), appendCapped(listOf(1, 2, 3, 4, 5), 6, 3)) // длиннее предела — режем до size
    }

    @Test fun defaultUiLanguage_followsPhone() {
        assertEquals("ru", defaultUiLanguage("ru"))
        assertEquals("ru", defaultUiLanguage("uk"))
        assertEquals("en", defaultUiLanguage("en"))
        assertEquals("en", defaultUiLanguage("de"))
    }
}
