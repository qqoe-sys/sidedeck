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
        // Показано: доля 2, фаза 0,98 (позиция 2,98). Оценка ПК чуть позади: 2,95 → стоим на 2,98.
        assertEquals(2.98f, holdBeatPos(2.95f, 2.98f), 1e-6f)
        // Через круг: показано 0,02, ПК 3,99 (позади на 0,03 через границу такта) → тоже стоим.
        assertEquals(0.02f, holdBeatPos(3.99f, 0.02f), 1e-6f)
        // ПК впереди — берём её. Скачок назад на ≥ пол-доли — принимаем сразу.
        assertEquals(3.05f, holdBeatPos(3.05f, 2.98f), 1e-6f)
        assertEquals(2.40f, holdBeatPos(2.40f, 2.98f), 1e-6f)
        assertEquals(1.98f, holdBeatPos(1.98f, 2.98f), 1e-6f) // позади на целую долю
        // Показанного нет / темп потерян — как есть.
        assertEquals(2.95f, holdBeatPos(2.95f, Float.NaN), 1e-6f)
        assertTrue(holdBeatPos(Float.NaN, 2.98f).isNaN())
    }

    @Test fun beatDisplay_convergesToPc() {
        // 120 уд/мин: доля = 500 мс. ПК на момент 1000 мс: позиция 2,0; показано было 2,2 (впереди на 0,2 доли).
        val t = TempoMsg(120f, 0.9f, 0.0f, 2, 1000)
        var shown = 2.2f
        shown = holdBeatPos(beatPos(t, 1000), shown); assertEquals(2.2f, shown, 1e-5f)       // держим
        shown = holdBeatPos(beatPos(t, 1100), shown); assertEquals(2.2f, shown, 1e-5f)       // ПК 2,2 ещё не прошла — ровно догнала
        val atCatch = beatPos(t, 1100)
        assertEquals(atCatch, shown, 1e-4f)                                                  // через 0,2 доли равны
        // Дальше идём ровно по ПК, без постоянного сдвига.
        for (ms in longArrayOf(1150, 1300, 1700, 2500)) {
            shown = holdBeatPos(beatPos(t, ms), shown)
            assertEquals(beatPos(t, ms), shown, 1e-5f)
        }
        // beatPos согласован с beatNow.
        val bn = beatNow(t, 1700)!!
        assertEquals(bn.beat + bn.phase, beatPos(t, 1700), 1e-4f)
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
