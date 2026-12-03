package com.sidedeck.app

/** Сколько держать блок FPS после того, как ПК перестал присылать FPS (Alt+Tab не должен мигать блоком). */
const val FPS_HIDE_MS = 3000L

/**
 * Показывать ли блок FPS на экране «Датчики».
 * hasFps — ПК сейчас присылает FPS; lastFpsAtMs — когда FPS был в последний раз (0 — не было вовсе);
 * nowMs — текущее время по тем же часам (SystemClock.elapsedRealtime).
 * FPS идёт — показываем; пропал — держим ещё FPS_HIDE_MS, потом прячем.
 */
fun fpsVisible(hasFps: Boolean, lastFpsAtMs: Long, nowMs: Long): Boolean =
    hasFps || (lastFpsAtMs > 0 && nowMs - lastFpsAtMs < FPS_HIDE_MS)
