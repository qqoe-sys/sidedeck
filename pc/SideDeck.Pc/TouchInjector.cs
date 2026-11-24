using System.Drawing;
using System.Runtime.InteropServices;

namespace SideDeck.Pc;

/// <summary>
/// Настоящий мультитач Windows (InjectTouchInput): для программ это касания сенсорного экрана,
/// поэтому в браузере и Discord работает прокрутка пальцем и щипок-масштаб.
/// Каждый вызов должен перечислять ВСЕ пальцы, которые сейчас касаются экрана.
/// </summary>
public sealed class TouchInjector
{
    public const int Down = 0, Move = 1, Up = 2;
    readonly Dictionary<int, Point> _active = new(); // id пальца → последняя точка
    readonly object _gate = new();
    readonly bool _ready;
    bool _mouseHeld;

    public TouchInjector()
    {
        // До 10 пальцев; TOUCH_FEEDBACK_DEFAULT (1) — Windows рисует кружки касаний.
        _ready = InitializeTouchInjection(10, 1);
        if (!_ready) Log.Write($"Touch Injection недоступен (ошибка {Marshal.GetLastWin32Error()}) — касания пойдут как мышь");
    }

    /// <summary>Пальцы с телефона: x,y — доли 0..1 внутри картинки; area — прямоугольник монитора на ПК.</summary>
    public void Apply(IEnumerable<(int id, float x, float y, int state)> points, Rectangle area)
    {
        lock (_gate)
        {
            var changes = points.ToDictionary(p => Math.Clamp(p.id, 0, 9), p => p);
            if (!_ready) { if (changes.TryGetValue(0, out var first)) Fallback(first, area); return; }

            var list = new List<POINTER_TOUCH_INFO>();
            foreach (var (id, p) in changes)
            {
                var pt = ToScreen(p.x, p.y, area);
                if (p.state == Down && _active.ContainsKey(id)) continue; // повтор «вниз» — игнор
                if (p.state != Down && !_active.ContainsKey(id)) continue; // палец, которого мы не знаем
                uint flags = p.state switch
                {
                    Down => POINTER_FLAG_DOWN | POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT,
                    Move => POINTER_FLAG_UPDATE | POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT,
                    _ => POINTER_FLAG_UP,
                };
                list.Add(Info(id, pt, flags));
                if (p.state == Up) _active.Remove(id); else _active[id] = pt;
            }
            // Остальные пальцы, которые лежат на экране, тоже перечисляем — так требует Windows.
            foreach (var (id, pt) in _active.Where(a => !changes.ContainsKey(a.Key)))
                list.Add(Info(id, pt, POINTER_FLAG_UPDATE | POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT));

            if (list.Count == 0) return;
            if (!InjectTouchInput((uint)list.Count, list.ToArray()))
            {
                Log.Write($"InjectTouchInput: ошибка {Marshal.GetLastWin32Error()}, сбрасываю касания");
                _active.Clear();
            }
        }
    }

    /// <summary>Отпустить все пальцы (телефон отключился посреди касания).</summary>
    public void ReleaseAll()
    {
        lock (_gate)
        {
            if (_mouseHeld)
            {
                Input.Button(false);
                _mouseHeld = false;
            }
            if (_ready && _active.Count > 0)
                InjectTouchInput((uint)_active.Count, _active.Select(a => Info(a.Key, a.Value, POINTER_FLAG_UP)).ToArray());
            _active.Clear();
        }
    }

    static Point ToScreen(float x, float y, Rectangle a) => new(
        a.Left + (int)Math.Round(Math.Clamp(x, 0, 1) * (a.Width - 1)),
        a.Top + (int)Math.Round(Math.Clamp(y, 0, 1) * (a.Height - 1)));

    /// <summary>Запасной вариант без мультитача: первый палец = левая кнопка мыши.</summary>
    void Fallback((int id, float x, float y, int state) p, Rectangle area)
    {
        var pt = ToScreen(p.x, p.y, area);
        Input.MoveAbsolute(pt.X, pt.Y);
        if ((p.state == Down && !_mouseHeld) || (p.state == Up && _mouseHeld))
        {
            Input.Button(p.state == Down);
            _mouseHeld = p.state == Down;
        }
    }

    static POINTER_TOUCH_INFO Info(int id, Point pt, uint flags) => new()
    {
        pointerInfo = new POINTER_INFO
        {
            pointerType = PT_TOUCH,
            pointerId = (uint)id,
            pointerFlags = flags,
            ptPixelLocation = new POINT { x = pt.X, y = pt.Y },
        },
        touchFlags = 0,
        touchMask = TOUCH_MASK_CONTACTAREA,
        // Пятно касания 8×8 px вокруг точки.
        rcContact = new RECT { left = pt.X - 4, top = pt.Y - 4, right = pt.X + 4, bottom = pt.Y + 4 },
    };

    // --- WinAPI ---
    const uint PT_TOUCH = 2;
    const uint POINTER_FLAG_INRANGE = 0x2, POINTER_FLAG_INCONTACT = 0x4,
        POINTER_FLAG_DOWN = 0x10000, POINTER_FLAG_UPDATE = 0x20000, POINTER_FLAG_UP = 0x40000;
    const uint TOUCH_MASK_CONTACTAREA = 0x1;

    [DllImport("user32.dll", SetLastError = true)] static extern bool InitializeTouchInjection(uint maxCount, uint feedbackMode);
    [DllImport("user32.dll", SetLastError = true)] static extern bool InjectTouchInput(uint count, [In] POINTER_TOUCH_INFO[] contacts);

    [StructLayout(LayoutKind.Sequential)] struct POINT { public int x, y; }
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int left, top, right, bottom; }

    [StructLayout(LayoutKind.Sequential)]
    struct POINTER_INFO
    {
        public uint pointerType, pointerId, frameId, pointerFlags;
        public IntPtr sourceDevice, hwndTarget;
        public POINT ptPixelLocation, ptHimetricLocation, ptPixelLocationRaw, ptHimetricLocationRaw;
        public uint dwTime, historyCount;
        public int InputData;
        public uint dwKeyStates;
        public ulong PerformanceCount;
        public int ButtonChangeType;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct POINTER_TOUCH_INFO
    {
        public POINTER_INFO pointerInfo;
        public uint touchFlags, touchMask;
        public RECT rcContact, rcContactRaw;
        public uint orientation, pressure;
    }
}
