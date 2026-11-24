namespace SideDeck.Pc;

/// <summary>Быстрое преобразование Фурье (радикс-2, «бабочки»), на месте.</summary>
static class Fft
{
    /// <summary>
    /// re — действительная часть, im — мнимая (для обычного звука заполнить нулями).
    /// Длина — степень двойки. Результат остаётся в тех же массивах.
    /// </summary>
    public static void Forward(Span<float> re, Span<float> im)
    {
        int n = re.Length;
        if (n < 2 || (n & (n - 1)) != 0 || im.Length != n)
            throw new ArgumentException("Длина должна быть степенью двойки, re и im одной длины");

        // 1) Перестановка «с обращением битов»: отсчёт i переезжает на место с перевёрнутыми битами номера.
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }

        // 2) Объединяем пары, четвёрки, восьмёрки… Поворотный множитель w = e^(-2πik/len).
        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = -2 * Math.PI / len;
            int half = len >> 1;
            for (int k = 0; k < half; k++)
            {
                float wr = (float)Math.Cos(ang * k), wi = (float)Math.Sin(ang * k);
                for (int i = k; i < n; i += len)
                {
                    int j = i + half;
                    float tr = re[j] * wr - im[j] * wi;
                    float ti = re[j] * wi + im[j] * wr;
                    re[j] = re[i] - tr; im[j] = im[i] - ti;
                    re[i] += tr; im[i] += ti;
                }
            }
        }
    }
}
