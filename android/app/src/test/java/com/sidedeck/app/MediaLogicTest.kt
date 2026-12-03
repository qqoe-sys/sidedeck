package com.sidedeck.app

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class MediaLogicTest {
    @Test fun autoLeave_waitsForSteadyAbsence() {
        // плеера нет меньше 5 с — остаёмся на «Медиа»
        assertFalse(shouldLeaveMedia(false, true, 1000, 5999))
        // ровно 5 с — уходим
        assertTrue(shouldLeaveMedia(false, true, 1000, 6000))
        // сеанс вернулся — не уходим
        assertFalse(shouldLeaveMedia(true, true, 1000, 9000))
        // сеанса никогда не было — не уходим
        assertFalse(shouldLeaveMedia(false, false, 1000, 9000))
    }
}
