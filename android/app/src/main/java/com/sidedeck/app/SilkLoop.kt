package com.sidedeck.app

// Чистая логика цикла живого фона «шёлк» (сам рисовальщик — ui/SilkBackground.kt).
// Без android.* — правило «когда рисовать» проверяется обычными JVM-тестами.

/** Не чаще одного кадра за 33 мс (~30 к/с): шёлк медленный, 60 к/с только грели бы телефон. */
const val SILK_FRAME_MS = 33L

/**
 * Рисовать ли следующий кадр шёлка.
 * - appVisible — приложение на экране (жизненный цикл не ниже STARTED); свернули — не рисуем вовсе;
 * - surfaceReady — у TextureView есть живая поверхность (после сворачивания её нет, пока не вернут);
 * - playing — трек играет: только тогда шёлк «течёт»;
 * - needsFirstFrame — нужен кадр, даже если пауза: новая поверхность пустая (её надо один раз закрасить)
 *   или идёт плавная смена цветов (1 с).
 */
fun shouldRenderSilk(appVisible: Boolean, surfaceReady: Boolean, playing: Boolean, needsFirstFrame: Boolean): Boolean =
    appVisible && surfaceReady && (playing || needsFirstFrame)
