using System.Runtime.InteropServices;

namespace SideDeck.Pc;

/// <summary>Разбор сочетаний вида "ctrl+shift+m" в коды клавиш Windows.</summary>
public static class KeyCombo
{
    static readonly Dictionary<string, ushort> Named = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = 0x11, ["control"] = 0x11, ["shift"] = 0x10, ["alt"] = 0x12, ["win"] = 0x5B,
        ["enter"] = 0x0D, ["esc"] = 0x1B, ["escape"] = 0x1B, ["tab"] = 0x09, ["space"] = 0x20,
        ["backspace"] = 0x08, ["delete"] = 0x2E, ["del"] = 0x2E, ["insert"] = 0x2D,
        ["home"] = 0x24, ["end"] = 0x23, ["pageup"] = 0x21, ["pagedown"] = 0x22,
        ["up"] = 0x26, ["down"] = 0x28, ["left"] = 0x25, ["right"] = 0x27,
        ["printscreen"] = 0x2C, ["prtsc"] = 0x2C, ["pause"] = 0x13,
        ["volup"] = 0xAF, ["voldown"] = 0xAE, ["mute"] = 0xAD,
        ["next"] = 0xB0, ["prev"] = 0xB1, ["playpause"] = 0xB3,
    };

    /// <returns>Список виртуальных кодов клавиш или null, если строка непонятна.</returns>
    public static List<ushort>? Parse(string combo)
    {
        if (string.IsNullOrWhiteSpace(combo)) return null;
        var result = new List<ushort>();
        foreach (var raw in combo.Split('+'))
        {
            var k = raw.Trim();
            if (k.Length == 0) return null;
            if (Named.TryGetValue(k, out var vk)) result.Add(vk);
            else if (k.Length == 1 && char.IsAsciiLetterOrDigit(k[0])) result.Add(char.ToUpperInvariant(k[0])); // A-Z, 0-9 = их ASCII-код
            else if ((k[0] is 'f' or 'F') && int.TryParse(k[1..], out var n) && n is >= 1 and <= 24) result.Add((ushort)(0x70 + n - 1));
            else return null;
        }
        return result.Count is > 0 and <= 5 ? result : null;
    }
}

/// <summary>Имитация клавиатуры и мыши через WinAPI SendInput.</summary>
public static class Input
{
    public static void PressCombo(IReadOnlyList<ushort> vks)
    {
        var inputs = new List<INPUT>();
        foreach (var vk in vks) inputs.Add(Key(vk, false));                 // нажать по порядку
        for (int i = vks.Count - 1; i >= 0; i--) inputs.Add(Key(vks[i], true)); // отпустить в обратном
        Send(inputs);
    }

    public static void Media(string cmd)
    {
        ushort vk = cmd switch
        {
            "toggle" => 0xB3, "next" => 0xB0, "prev" => 0xB1,
            "volup" => 0xAF, "voldown" => 0xAE, "mute" => 0xAD, _ => 0,
        };
        if (vk != 0) PressCombo(new[] { vk });
    }

    public static void Move(int dx, int dy) =>
        Send(new() { Mouse(MOUSEEVENTF_MOVE, dx, dy, 0) });

    public static void Click(string btn)
    {
        var (down, up) = btn switch
        {
            "right" => (MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP),
            "middle" => (MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP),
            _ => (MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP),
        };
        Send(new() { Mouse(down, 0, 0, 0), Mouse(up, 0, 0, 0) });
    }

    /// <param name="dy">В «щелчках» колеса; положительное — вверх.</param>
    public static void Scroll(int dy) =>
        Send(new() { Mouse(MOUSEEVENTF_WHEEL, 0, 0, dy * 120) });

    /// <summary>Курсор в точку экрана (пиксели виртуального рабочего стола, все мониторы).</summary>
    public static void MoveAbsolute(int x, int y)
    {
        var vs = SystemInformation.VirtualScreen;
        // ABSOLUTE+VIRTUALDESK: координаты 0..65535 на весь рабочий стол из нескольких мониторов.
        int nx = (int)Math.Round((x - vs.Left) * 65535.0 / Math.Max(1, vs.Width - 1));
        int ny = (int)Math.Round((y - vs.Top) * 65535.0 / Math.Max(1, vs.Height - 1));
        Send(new() { Mouse(MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, nx, ny, 0) });
    }

    public static void Button(bool down) =>
        Send(new() { Mouse(down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP, 0, 0, 0) });

    /// <summary>Печать текста с телефона: каждая буква как Unicode-символ — раскладка Windows не важна.</summary>
    public static void TypeText(string text)
    {
        var inputs = new List<INPUT>();
        foreach (var ch in text.Take(500))
        {
            if (ch == '\n') { inputs.Add(Key(0x0D, false)); inputs.Add(Key(0x0D, true)); continue; }
            inputs.Add(Unicode(ch, false));
            inputs.Add(Unicode(ch, true));
        }
        if (inputs.Count > 0) Send(inputs);
    }

    static INPUT Unicode(char ch, bool up) => new()
    {
        type = INPUT_KEYBOARD,
        U = new InputUnion { ki = new KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = KEYEVENTF_UNICODE | (up ? KEYEVENTF_KEYUP : 0) } },
    };

    // --- WinAPI ---
    const uint INPUT_MOUSE = 0, INPUT_KEYBOARD = 1, KEYEVENTF_KEYUP = 0x2, KEYEVENTF_EXTENDEDKEY = 0x1, KEYEVENTF_UNICODE = 0x4;
    const uint MOUSEEVENTF_ABSOLUTE = 0x8000, MOUSEEVENTF_VIRTUALDESK = 0x4000;
    const uint MOUSEEVENTF_MOVE = 0x1, MOUSEEVENTF_LEFTDOWN = 0x2, MOUSEEVENTF_LEFTUP = 0x4,
        MOUSEEVENTF_RIGHTDOWN = 0x8, MOUSEEVENTF_RIGHTUP = 0x10, MOUSEEVENTF_MIDDLEDOWN = 0x20,
        MOUSEEVENTF_MIDDLEUP = 0x40, MOUSEEVENTF_WHEEL = 0x800;

    static readonly HashSet<ushort> Extended = new() { 0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x2D, 0x2E, 0x5B };

    static INPUT Key(ushort vk, bool up) => new()
    {
        type = INPUT_KEYBOARD,
        U = new InputUnion { ki = new KEYBDINPUT { wVk = vk, dwFlags = (up ? KEYEVENTF_KEYUP : 0) | (Extended.Contains(vk) ? KEYEVENTF_EXTENDEDKEY : 0) } },
    };

    static INPUT Mouse(uint flags, int dx, int dy, int data) => new()
    {
        type = INPUT_MOUSE,
        U = new InputUnion { mi = new MOUSEINPUT { dx = dx, dy = dy, mouseData = data, dwFlags = flags } },
    };

    static void Send(List<INPUT> inputs)
    {
        var arr = inputs.ToArray();
        SendInput((uint)arr.Length, arr, Marshal.SizeOf<INPUT>());
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [StructLayout(LayoutKind.Sequential)]
    struct INPUT { public uint type; public InputUnion U; }

    [StructLayout(LayoutKind.Explicit)]
    struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MOUSEINPUT { public int dx, dy, mouseData; public uint dwFlags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }
}
