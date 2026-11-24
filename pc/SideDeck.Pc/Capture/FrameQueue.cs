namespace SideDeck.Pc;

/// <summary>
/// Очередь готовых кадров H.264 между кодировщиком и отправкой на телефон (сокетом).
///
/// Зачем: кодировщик выдаёт кадры в своём потоке, а сокет может «тормозить» (USB занят, Wi-Fi плохой).
/// Ждать сокет в потоке кодировщика нельзя — встанет весь конвейер. Поэтому кадры кладутся сюда,
/// а отдельная задача отправки забирает их по одному.
///
/// Очередь ограничена (capacity кадров), чтобы при медленной сети не копилась задержка и память.
/// Если места нет — новый обычный кадр (P-кадр) выбрасывается. Но P-кадр — это «разница с предыдущим»:
/// после выброшенного кадра все следующие P-кадры декодер нарисует с ошибками. Поэтому после
/// выброса выбрасываем ВСЕ P-кадры до следующего ключевого (он рисуется с нуля) и просим кодировщик
/// сделать ключевой кадр поскорее (Add возвращает true).
///
/// Поколение (generation): у каждого кодировщика конвейера свой номер. Clear(n) запоминает «теперь поколение n»,
/// и кадры старших поколений (то есть старых кодировщиков, которые ещё досылают выход из своего потока)
/// отвергаются ПОД ЗАМКОМ очереди — так поздний кадр старого кодировщика не проскочит после Clear.
/// Взятый кадр несёт своё поколение: отправка ещё раз сверяет его перед записью в сокет.
/// </summary>
internal sealed class FrameQueue
{
    /// <summary>Кадр в очереди: байты Annex-B и поколение кодировщика, который его выдал.</summary>
    public readonly record struct Item(byte[] Data, int Generation);

    readonly int _capacity;
    readonly Queue<Item> _queue = new();
    readonly object _lock = new();
    // Счётчик «в очереди что-то появилось». Может быть больше, чем кадров (после Clear) — TakeAsync это учитывает.
    readonly SemaphoreSlim _items = new(0);
    // Ждём ключевой кадр: в начале (телефону поток нужен с SPS/IDR), после переполнения и после Clear.
    bool _waitKey = true;
    int _generation;           // текущее поколение; кадры с меньшим номером отвергаются

    public FrameQueue(int capacity)
    {
        if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity));
        _capacity = capacity;
    }

    /// <summary>Сколько кадров выброшено (переполнение или ожидание ключевого).</summary>
    public int Dropped { get; private set; }

    public int Count { get { lock (_lock) return _queue.Count; } }

    /// <summary>
    /// Положить кадр поколения generation. Возвращает true, если кадр выброшен из-за переполнения и нужно
    /// попросить кодировщик о ключевом кадре (просим один раз на серию выбросов).
    /// Кадр устаревшего поколения молча отвергается (false).
    /// </summary>
    public bool Add(byte[] frame, bool key, int generation = 0)
    {
        lock (_lock)
        {
            if (generation < _generation) { Dropped++; return false; } // выход старого кодировщика
            var item = new Item(frame, generation);
            if (key)
            {
                _waitKey = false;
                // Ключевой кадр рисуется с нуля: если места нет, старые кадры уже не нужны.
                if (_queue.Count >= _capacity)
                {
                    Dropped += _queue.Count;
                    _queue.Clear();
                }
                _queue.Enqueue(item);
            }
            else
            {
                if (_waitKey) { Dropped++; return false; } // без ключевого этот кадр не нарисовать
                if (_queue.Count >= _capacity)
                {
                    _waitKey = true;
                    Dropped++;
                    return true;
                }
                _queue.Enqueue(item);
            }
        }
        _items.Release();
        return false;
    }

    /// <summary>
    /// Выбросить всё, что не отправлено, и ждать следующий ключевой кадр (так делает пересоздание кодировщика).
    /// generation — новое поколение: кадры более ранних с этого момента отвергаются (номер только растёт).
    /// </summary>
    public void Clear(int generation = int.MinValue)
    {
        lock (_lock)
        {
            if (generation > _generation) _generation = generation;
            Dropped += _queue.Count;
            _queue.Clear();
            _waitKey = true;
        }
    }

    /// <summary>Забрать кадр без ожидания. false — очередь пуста.</summary>
    public bool TryTake(out Item frame)
    {
        lock (_lock)
        {
            if (_queue.Count > 0) { frame = _queue.Dequeue(); return true; }
        }
        frame = default;
        return false;
    }

    /// <summary>Дождаться и забрать кадр. Отмена токена — OperationCanceledException.</summary>
    public async ValueTask<Item> TakeAsync(CancellationToken ct)
    {
        while (true)
        {
            await _items.WaitAsync(ct).ConfigureAwait(false);
            if (TryTake(out var frame)) return frame;
            // Сигнал остался от кадра, который убрал Clear (или уже забрал TryTake) — ждём следующий.
        }
    }
}
