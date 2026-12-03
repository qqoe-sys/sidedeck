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

private val NUMBER = Regex("[-−]?\\d+(?:[.,]\\d+)?")

/**
 * Первое число в строке: «67 °C» → 67, «−3,5 LUFS» → −3.5, «—» → null.
 * По нему «перекатывающиеся» цифры понимают, выросло значение или уменьшилось.
 */
fun leadingNumber(s: String): Float? =
    NUMBER.find(s)?.value?.replace('−', '-')?.replace(',', '.')?.toFloatOrNull()

/** Сколько последних замеров нагрузки GPU держать для мини-графика на плитке «Датчики» (1 замер в секунду). */
const val GPU_TREND_SIZE = 24

/** Добавить замер в хвост истории, отбросив самые старые сверх size. */
fun <T> appendCapped(history: List<T>, value: T, size: Int): List<T> =
    if (history.size < size) history + value else history.drop(history.size - size + 1) + value
