package com.sidedeck.app

// Чистая логика медиа без Android: её проверяют JVM-тесты в src/test (MediaStyleTest).

/**
 * Альбом из сообщения media. Поля может не быть (старый ПК) или там JSON null —
 * в обоих случаях это не строка, и мы берём пустую строку вместо падения.
 */
fun parseAlbum(raw: Any?): String = (raw as? String) ?: ""

/**
 * Текущая позиция трека на телефоне. ПК прислал pos (мс) в момент at (его Unix-время, мс).
 * Часы телефона и ПК разные, поэтому к времени телефона добавляем pcClockOffsetMs (= ПК − телефон).
 * Пока играет — позиция «едет» со скоростью rate, на паузе (rate 0) стоит на pos.
 * Результат зажимаем в 0..dur. null — позиции нет (у плеера нет таймлайна).
 */
fun MediaInfo.positionNow(pcClockOffsetMs: Long, nowMs: Long): Long? {
    val p = posMs ?: return null
    val at = atMs
    val moved = if (playing && rate > 0.0 && at != null) p + ((nowMs + pcClockOffsetMs - at) * rate).toLong() else p
    val d = durMs
    return if (d != null && d >= 0) moved.coerceIn(0L, d) else moved.coerceAtLeast(0L)
}

/** Обложка с ключом трека и признаком «из интернета» (hq). */
class ArtEntry(val key: String?, val bytes: ByteArray?, val hq: Boolean)

/**
 * Можно ли заменить текущую обложку того же трека (тот же artKey) пришедшей.
 * Правило: hq (из интернета) всегда побеждает; обычная картинка Windows не затирает уже полученную hq.
 */
fun shouldReplaceArt(currentHq: Boolean, incomingHq: Boolean): Boolean = incomingHq || !currentHq

/**
 * Какую обложку взять, когда пришло сообщение media с ключом key (inline — картинка из самого media, если была).
 * Сообщение art могло прийти РАНЬШЕ media: оно лежит в запасном слоте pending (там только последняя).
 *  - pending с этим ключом есть и (он hq или своей картинки в media нет) → берём его;
 *  - иначе своя картинка из media (это картинка Windows, hq = false);
 *  - иначе для нового ключа пусто, для прежнего — оставляем что было.
 * Везде соблюдается правило shouldReplaceArt для того же ключа.
 */
fun pickArtForMedia(current: ArtEntry, pending: ArtEntry?, key: String, inline: ByteArray?): ArtEntry {
    val p = pending?.takeIf { it.key == key }
    return when {
        p != null && (p.hq || inline == null) ->
            if (current.key == key && !shouldReplaceArt(current.hq, p.hq)) current else p
        inline != null ->
            if (current.key == key && !shouldReplaceArt(current.hq, false)) current else ArtEntry(key, inline, false)
        current.key == key -> current
        else -> ArtEntry(key, null, false)
    }
}

/** Сколько плеера не должно быть подряд, чтобы «Медиа» сам ушёл на часы (смена трека не в счёт). */
const val AUTO_LEAVE_MS = 5000L

/**
 * Пора ли уйти с «Медиа» на часы. Только если сеанс плеера был, а теперь его нет
 * непрерывно с момента noSinceMs уже не меньше AUTO_LEAVE_MS (nowMs — тот же отсчёт времени).
 */
fun shouldLeaveMedia(has: Boolean, sawSession: Boolean, noSessionSinceMs: Long, nowMs: Long): Boolean =
    !has && sawSession && noSessionSinceMs > 0 && nowMs - noSessionSinceMs >= AUTO_LEAVE_MS

/** Что показать на странице 2 «Медиа»: текст песни, анализатор (BPM) или надпись «текста нет». */
enum class Page2Content { Lyrics, Analyzer, NoLyrics }

/**
 * Содержимое страницы 2 по выбору пользователя (настройка media.page2) и наличию строк текста.
 * "analyzer" — анализатор всегда, даже если текст пришёл. Всё остальное (в т. ч. неизвестное значение) —
 * как "lyrics": есть строки — текст, нет — надпись (анализатор при этом не работает).
 */
fun page2Content(choice: String, hasLines: Boolean): Page2Content = when {
    choice == "analyzer" -> Page2Content.Analyzer
    hasLines -> Page2Content.Lyrics
    else -> Page2Content.NoLyrics
}

/** Сколько интерфейс страницы 2 (⏯, полоса времени, точки, пилюля) виден после касания. */
const val CONTROLS_SHOW_MS = 4000L

/**
 * Выполнять ли действие касания (например, перемотку по строке текста). visible — был ли интерфейс показан
 * ДО этого касания. Спрятан — касание только показывает интерфейс, чтобы случайно не перемотать трек.
 */
fun controlsTap(visible: Boolean): Boolean = visible

/** Сколько с начала трека ещё пишем «Ищу текст…» (ПК ищет текст в интернете). */
const val LYRICS_WAIT_MS = 8000L

/**
 * Сколько ПК уже мог искать текст этого трека. msSinceSeen — сколько прошло с тех пор, как телефон увидел трек
 * (при открытии «Медиа» посреди песни это ~0), positionMs — где сейчас трек (null — плеер позицию не даёт).
 * Берём большее: если песня играет уже минуту, ПК давно закончил поиск (при неудаче он ничего не шлёт),
 * и «Ищу текст…» на 8 с было бы враньём — сразу пишем «Текста для этой песни нет».
 */
fun lyricsWaitedMs(msSinceSeen: Long, positionMs: Long?): Long = maxOf(msSinceSeen, positionMs ?: 0L)

/**
 * Надпись на странице 2, когда выбран «Текст», а строк нет.
 * lyricsLookup — настройка поиска на ПК (null — ПК старый и про текст не знает).
 * msSinceTrackStart — сколько уже ждём текст для этого трека (см. lyricsWaitedMs).
 */
fun noLyricsText(lyricsLookup: Boolean?, msSinceTrackStart: Long): String = when (lyricsLookup) {
    null -> "Обновите SideDeck на компьютере"
    false -> "Поиск текста выключен на компьютере"
    true -> if (msSinceTrackStart < LYRICS_WAIT_MS) "Ищу текст…" else "Текста для этой песни нет"
}
