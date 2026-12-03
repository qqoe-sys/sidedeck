package com.sidedeck.app

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

/** Текст песни на телефоне: какая строка сейчас и чей это текст. */
class LyricsLogicTest {
    private val L = listOf(LyricLine(1000, "a"), LyricLine(3000, "b"), LyricLine(3000, "c"), LyricLine(7000, "d"))

    @Test fun currentLineIndex_edges() {
        assertEquals(-1, currentLineIndex(L, 0))
        assertEquals(0, currentLineIndex(L, 1000))
        assertEquals(2, currentLineIndex(L, 3500))   // одинаковые метки — последняя из них
        assertEquals(3, currentLineIndex(L, 999_999))
        assertEquals(-1, currentLineIndex(emptyList(), 5000))
    }

    @Test fun lyricsFor_otherArtKey_isNull() {
        val m = MediaInfo(has = true, artKey = "A")
        val ly = Lyrics("B", L, "lrclib")
        assertNull(lyricsFor(m, ly))
        assertEquals(L, lyricsFor(m, ly.copy(artKey = "A")))
        assertNull(lyricsFor(m, Lyrics("A", emptyList(), "lrclib")))
        assertNull(lyricsFor(m, null))
    }

    @Test fun trackInfoFor_sameRule() {
        val m = MediaInfo(has = true, artKey = "A")
        val info = TrackInfo("A", "Альбом", null, null, null, null, null, null, null, null, null)
        assertEquals(info, trackInfoFor(m, info))
        assertNull(trackInfoFor(m, info.copy(artKey = "B")))
    }
}
