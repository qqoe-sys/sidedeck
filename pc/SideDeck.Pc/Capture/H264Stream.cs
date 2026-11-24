namespace SideDeck.Pc;

/// <summary>
/// Помощники для потока H.264. Телефон ждёт формат Annex-B: NAL-блоки, разделённые стартовым кодом 00 00 00 01.
/// Кодировщик Media Foundation может отдавать AVCC (перед блоком — его длина), поэтому нужен переводчик.
/// </summary>
public static class H264Stream
{
    /// <summary>Access Unit Delimiter — «метка начала кадра» (NAL тип 9). Декодер Exynos любит её видеть.</summary>
    public static readonly byte[] Aud = { 0, 0, 0, 1, 0x09, 0xF0 };

    /// <summary>Начинается ли поток со стартового кода (00 00 01 или 00 00 00 01).</summary>
    public static bool IsAnnexB(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 4 && data[0] == 0 && data[1] == 0 && data[2] == 0 && data[3] == 1) return true;
        return data.Length >= 3 && data[0] == 0 && data[1] == 0 && data[2] == 1;
    }

    /// <summary>
    /// AVCC → Annex-B: каждое поле длины (lengthSize байт, big-endian) заменяем стартовым кодом 00 00 00 01.
    /// При битых данных (длина выходит за конец) отдаём то, что успели перевести.
    /// </summary>
    public static byte[] AvccToAnnexB(ReadOnlySpan<byte> data, int lengthSize)
    {
        // Длина поля — 1..4 байта (так устроен AVCC); иначе цикл ниже не двигался бы с места.
        if (lengthSize < 1 || lengthSize > 4) throw new ArgumentOutOfRangeException(nameof(lengthSize), "lengthSize должен быть 1..4");

        // Проход 1: считаем размер результата, останавливаясь на оборванном блоке.
        int total = 0, pos = 0;
        while (pos + lengthSize <= data.Length)
        {
            int len = ReadLength(data, pos, lengthSize);
            pos += lengthSize;
            if (len < 0 || len > data.Length - pos) break; // данные оборваны или испорчены
            total += 4 + len;
            pos += len;
        }

        // Проход 2: копируем блоки целиком (Span.CopyTo), без побайтовых добавлений.
        var result = new byte[total];
        int w = 0; pos = 0;
        while (w < total)
        {
            int len = ReadLength(data, pos, lengthSize);
            pos += lengthSize;
            result[w + 3] = 1; // стартовый код 00 00 00 01 (первые три байта уже нули)
            data.Slice(pos, len).CopyTo(result.AsSpan(w + 4));
            w += 4 + len;
            pos += len;
        }
        return result;
    }

    static int ReadLength(ReadOnlySpan<byte> data, int pos, int lengthSize)
    {
        int len = 0;
        for (int i = 0; i < lengthSize; i++) len = (len << 8) | data[pos + i];
        return len;
    }

    /// <summary>Есть ли в потоке NAL заданного типа (тип — младшие 5 бит байта после стартового кода).</summary>
    public static bool HasNal(ReadOnlySpan<byte> annexB, int nalType)
    {
        for (int i = 0; i + 3 < annexB.Length; i++)
        {
            // Ищем 00 00 01 — он есть и внутри 00 00 00 01.
            if (annexB[i] == 0 && annexB[i + 1] == 0 && annexB[i + 2] == 1)
            {
                if ((annexB[i + 3] & 0x1F) == nalType) return true;
                i += 2;
            }
        }
        return false;
    }

    /// <summary>
    /// На ключевом кадре без SPS (тип 7) дописывает в начало заголовок последовательности (SPS+PPS):
    /// без него телефон, подключившийся посреди потока, не сможет начать декодирование.
    /// Остальные кадры возвращает как есть.
    /// </summary>
    public static byte[] EnsureHeaders(ReadOnlySpan<byte> annexB, ReadOnlySpan<byte> sequenceHeaderAnnexB, bool isKeyFrame)
    {
        if (!isKeyFrame || HasNal(annexB, 7) || sequenceHeaderAnnexB.IsEmpty) return annexB.ToArray();
        var result = new byte[sequenceHeaderAnnexB.Length + annexB.Length];
        sequenceHeaderAnnexB.CopyTo(result);
        annexB.CopyTo(result.AsSpan(sequenceHeaderAnnexB.Length));
        return result;
    }
}
