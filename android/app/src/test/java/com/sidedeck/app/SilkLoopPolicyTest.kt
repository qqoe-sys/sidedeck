package com.sidedeck.app

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/** Когда живой фон «шёлк» имеет право рисовать кадр (экономия батареи и видеокарты). */
class SilkLoopPolicyTest {
    @Test fun hidden_neverRenders() = assertFalse(shouldRenderSilk(false, true, true, true))
    @Test fun noSurface_neverRenders() = assertFalse(shouldRenderSilk(true, false, true, true))
    @Test fun playing_renders() = assertTrue(shouldRenderSilk(true, true, true, false))
    @Test fun paused_rendersOnlyFirstFrame() {
        assertTrue(shouldRenderSilk(true, true, false, true))   // новая поверхность/цвета — один кадр
        assertFalse(shouldRenderSilk(true, true, false, false)) // дальше стоим
    }
}
