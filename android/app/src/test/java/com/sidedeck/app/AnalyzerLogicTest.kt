package com.sidedeck.app

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/** Чистая логика анализатора звука: доля такта, кольцо громкости, шкалы, пик, лампа перегруза. */
class AnalyzerLogicTest {
    @Test fun beatNow_extrapolatesAndWraps() {
        val t = TempoMsg(bpm = 120f, conf = 0.9f, phase = 0.75f, beat = 3, atMs = 1000)
        assertEquals(BeatNow(3, 0.75f), beatNow(t, 1000))
        val b = beatNow(t, 1250)!! // +0,5 доли → 1,25 → следующая доля 0 (3+1 mod 4)
        assertEquals(0, b.beat); assertEquals(0.25f, b.phase, 1e-4f)
        assertEquals(BeatNow(3, 0.75f), beatNow(t, 900)) // часы «назад» — фаза не уходит назад
        assertNull(beatNow(TempoMsg(null, 0.1f, 0f, 0, 0), 500))
    }

    @Test fun beatDisplay_neverStepsBack() {
        // Показано: доля 2, фаза 0,98 (на момент 1000). Новая оценка ПК у того же места, но чуть позади: доля 2, фаза 0,95.
        val shown = TempoMsg(120f, 0.9f, 0.98f, 2, 1000)
        val behind = TempoMsg(120f, 0.9f, 0.95f, 2, 1000)
        val r = rebaseTempo(shown, behind, 1000)
        val b = beatNow(r, 1000)!!
        assertEquals(2, b.beat); assertTrue(b.phase >= 0.98f - 1e-4f)
        // Дальше отсчёт идёт вперёд, не назад: +10 мс → ещё не следующая доля, потом доля 3.
        val later = beatNow(r, 1030)!!
        assertEquals(3, later.beat)
        // Оценка впереди — берём её.
        val ahead = TempoMsg(120f, 0.9f, 0.99f, 2, 1000)
        assertEquals(0.99f, beatNow(rebaseTempo(TempoMsg(120f, 0.9f, 0.9f, 2, 1000), ahead, 1000), 1000)!!.phase, 1e-4f)
        // Скачок назад на ≥ пол-доли (и на целую долю) — настоящая смена, принимаем.
        val jump = TempoMsg(120f, 0.9f, 0.40f, 2, 1000) // позади на 0,58 доли
        assertEquals(0.40f, beatNow(rebaseTempo(shown, jump, 1000), 1000)!!.phase, 1e-4f)
        val prevBeat = TempoMsg(120f, 0.9f, 0.98f, 1, 1000) // позади на ~1 долю
        assertEquals(1, beatNow(rebaseTempo(shown, prevBeat, 1000), 1000)!!.beat)
        // Темпа не было / потерян — новое как есть.
        assertEquals(behind, rebaseTempo(null, behind, 1000))
        val lost = TempoMsg(null, 0.1f, 0f, 0, 1000)
        assertEquals(lost, rebaseTempo(shown, lost, 1000))
    }

    @Test fun loudHistory_ringKeepsLast() {
        val h = LoudHistory(3); h.add(-10f); h.add(null); h.add(-12f); h.add(-14f)
        assertEquals(3, h.size); assertTrue(h[0].isNaN()); assertEquals(-14f, h[2], 1e-4f)
    }

    @Test fun lufsToUnit_clamps() {
        assertEquals(0f, lufsToUnit(-80f), 1e-4f); assertEquals(1f, lufsToUnit(3f), 1e-4f); assertEquals(0.75f, lufsToUnit(-15f), 1e-4f)
    }

    @Test fun holdPeak_holdsThenFalls() {
        val p = holdPeak(Peak(0f, 0), 0.9f, 0)
        assertEquals(Peak(0.9f, 0), p)
        assertEquals(p, holdPeak(p, 0.1f, 900)); assertEquals(0.9f, peakShown(p, 900), 1e-4f)
        assertEquals(0.3f, peakShown(p, 1500), 1e-4f) // 0,9 − 1,2·0,5
        assertEquals(Peak(0.1f, 5000), holdPeak(p, 0.1f, 5000)) // показанный пик упал до 0 → новый берётся
    }

    @Test fun clipLamp() { assertFalse(clipLampOn(0, 100)); assertTrue(clipLampOn(1000, 2900)); assertFalse(clipLampOn(1000, 3100)) }

    @Test fun analyzerShouldRun_onlyVisibleWithoutLyrics() {
        assertTrue(analyzerShouldRun(true, 1, false)); assertFalse(analyzerShouldRun(true, 0, false))
        assertFalse(analyzerShouldRun(true, 1, true)); assertFalse(analyzerShouldRun(false, 1, false))
    }

    @Test fun spectroArgb_zeroTransparent() {
        assertEquals(0, spectroArgb(0f, 0xFF3366FF.toInt()) ushr 24)
        assertTrue((spectroArgb(1f, 0xFF3366FF.toInt()) ushr 24) > 200)
    }

    @Test fun formatLufs_commaAndMinus() {
        assertEquals("−14,2 LUFS", formatLufs(-14.2f))
        assertEquals("−9,0 LUFS", formatLufs(-8.96f))   // округление до десятых
        assertEquals("0,0 LUFS", formatLufs(-0.04f))    // «минус ноль» не пишем
        assertEquals("1,5 LUFS", formatLufs(1.5f))
        assertEquals("—", formatLufs(null)); assertEquals("—", formatLufs(Float.NaN))
    }
}
