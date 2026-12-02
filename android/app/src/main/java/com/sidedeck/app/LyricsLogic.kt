package com.sidedeck.app

// Текст песни и сведения о треке на телефоне — чистая логика без Android (тесты: LyricsLogicTest).

/** Строка синхронного текста: с какой миллисекунды трека она звучит. Пустой text — пауза (рисуем «♪»). */
data class LyricLine(val ms: Long, val text: String)

/** Текст для трека artKey; source — откуда ПК его взял: «yandex», «lrclib» или «cache». */
data class Lyrics(val artKey: String, val lines: List<LyricLine>, val source: String)

/** Сведения о треке для панели (i). Любое поле может отсутствовать. */
data class TrackInfo(
    val artKey: String, val album: String?, val date: String?, val genre: String?, val track: Int?, val tracks: Int?,
    val kind: String?, val label: String?, val isrc: String?, val bpm: Int?, val explicit: Boolean?,
)

/**
 * Какая строка звучит на позиции posMs: последняя, у которой метка ≤ posMs (при одинаковых метках — последняя
 * из них). До первой строки — −1. Двоичный поиск: строк бывает 100+, а считаем 6–7 раз в секунду.
 */
fun currentLineIndex(lines: List<LyricLine>, posMs: Long): Int {
    var lo = 0
    var hi = lines.size - 1
    var ans = -1
    while (lo <= hi) {
        val mid = (lo + hi) ushr 1
        if (lines[mid].ms <= posMs) { ans = mid; lo = mid + 1 } else hi = mid - 1
    }
    return ans
}

/** Строки текста, только если они про этот же трек (ПК мог прислать текст прошлой песни) и не пустые. */
fun lyricsFor(media: MediaInfo, lyrics: Lyrics?): List<LyricLine>? =
    lyrics?.takeIf { it.artKey == media.artKey && it.lines.isNotEmpty() }?.lines

/** Сведения, только если они про этот же трек. */
fun trackInfoFor(media: MediaInfo, info: TrackInfo?): TrackInfo? = info?.takeIf { it.artKey == media.artKey }
