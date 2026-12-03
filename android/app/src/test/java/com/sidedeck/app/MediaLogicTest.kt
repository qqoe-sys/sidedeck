package com.sidedeck.app

import org.junit.Assert.assertEquals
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
    @Test fun page2Content_followsChoice() {
        // выбран BPM — анализатор, даже если текст есть
        assertEquals(Page2Content.Analyzer, page2Content("analyzer", true))
        assertEquals(Page2Content.Analyzer, page2Content("analyzer", false))
        // выбран текст: есть строки — текст, нет — надпись
        assertEquals(Page2Content.Lyrics, page2Content("lyrics", true))
        assertEquals(Page2Content.NoLyrics, page2Content("lyrics", false))
        // неизвестное значение — как «lyrics»
        assertEquals(Page2Content.Lyrics, page2Content("???", true))
        assertEquals(Page2Content.NoLyrics, page2Content("", false))
    }

    @Test fun controlsTap_firstTapOnlyShows() {
        // интерфейс спрятан — касание только показывает его, перемотки нет
        assertFalse(controlsTap(false))
        // интерфейс показан — касание делает своё дело
        assertTrue(controlsTap(true))
        assertEquals(4000L, CONTROLS_SHOW_MS)
    }

    @Test fun noLyricsText_cases() {
        assertEquals("Ищу текст…", noLyricsText(true, 0))
        assertEquals("Ищу текст…", noLyricsText(true, 7999))
        assertEquals("Текста для этой песни нет", noLyricsText(true, 8000))
        assertEquals("Поиск текста выключен на компьютере", noLyricsText(false, 0))
        assertEquals("Обновите SideDeck на компьютере", noLyricsText(null, 0))
    }

    @Test fun lyricsWaitedMs_usesTrackPosition() {
        // только что открыли «Медиа», а трек играет уже минуту — ждать нечего, сразу «нет текста»
        assertEquals(60_000L, lyricsWaitedMs(0, 60_000))
        assertEquals("Текста для этой песни нет", noLyricsText(true, lyricsWaitedMs(0, 60_000)))
        // новый трек: позиция ~0 — считаем по времени с момента, как телефон его увидел
        assertEquals(3_000L, lyricsWaitedMs(3_000, 500))
        assertEquals("Ищу текст…", noLyricsText(true, lyricsWaitedMs(3_000, 500)))
        // у плеера нет позиции — только время с момента появления трека
        assertEquals(9_000L, lyricsWaitedMs(9_000, null))
    }
}
