package com.sidedeck.app

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class SensorsLogicTest {
    @Test fun fpsVisible_hysteresis() {
        assertTrue(fpsVisible(true, 0, 100))    // FPS идёт — блок виден
        assertTrue(fpsVisible(false, 1000, 3500)) // FPS пропал 2,5 с назад (Alt+Tab) — ещё держим
        assertFalse(fpsVisible(false, 1000, 4100)) // пропал 3,1 с назад — прячем
        assertFalse(fpsVisible(false, 0, 100))   // FPS не было вовсе — блока нет
    }
}
