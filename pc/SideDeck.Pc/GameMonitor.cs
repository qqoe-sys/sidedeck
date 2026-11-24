using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;

namespace SideDeck.Pc;

/// <summary>Снимок игровых показателей. null — показатель недоступен.</summary>
public sealed record GameStats(
    string Source,          // "afterburner" | "rtss" | "none"
    string? Game,           // процесс игры (окно в фокусе)
    float? Fps, float? Low1, float? Low01, float? FrameTime,
    float? CpuTemp, float? CpuLoad, float? GpuTemp, float? GpuLoad, float? GpuClock, float? GpuPower,
    float? VramUsed, float? RamUsed,
    float? P1 = null, float? P01 = null); // FPS на 99-м / 99,9-м перцентиле времени кадра (только свой счётчик ETW)

/// <summary>
/// FPS и время кадра — из общей памяти программ, которые и так считают их в играх:
///  1) MSI Afterburner (MAHMSharedMemory) — все показатели, которые человек включил в Afterburner,
///     включая «1% low» и «0.1% low»;
///  2) RivaTuner Statistics Server (RTSSSharedMemoryV2) — только FPS и время кадра.
/// Свой перехватчик кадров не пишем: это сложно и игры с античитом его не любят.
/// </summary>
public static class GameMonitor
{
    const uint MAHM_SIGNATURE = 0x4D41484D; // 'MAHM'
    const uint RTSS_SIGNATURE = 0x52545353; // 'RTSS'

    /// <summary>Свой счётчик кадров (ETW). Запускается при старте SideDeck; null/не запущен — без прав админа.</summary>
    public static EtwPresents? Etw { get; set; }

    // Процессы, которые выводят кадры постоянно, но игрой не являются.
    static readonly HashSet<string> NotGames = new(StringComparer.OrdinalIgnoreCase)
        { "wallpaper32", "wallpaper64", "dwm", "explorer", "ffmpeg", "SideDeck", "Taskmgr" };
    static int? _targetPid;
    static float? _lastFrameTime;
    static readonly Dictionary<int, string?> _names = new();

    public static GameStats Read()
    {
        var g = ReadStats();
        _lastFrameTime = g.FrameTime; // для графика Afterburner/RTSS (обновляется 4 раза в секунду)
        return g;
    }

    static GameStats ReadStats()
    {
        if (Etw is { Running: true } etw) return ReadEtw(etw);
        // Без прав администратора ETW недоступен — берём FPS из Afterburner/RivaTuner, если они запущены.
        var game = ForegroundProcess();
        return ReadAfterburner(game) ?? ReadRtss(game) ?? new GameStats("none", game, null, null, null, null, null, null, null, null, null, null, null, null, null, null);
    }

    /// <summary>
    /// Игра — окно в фокусе, если оно выводит кадры. Если нет (в фокусе Discord или оверлей поверх
    /// игры) — процесс, выводящий больше всех кадров, кроме обоев и системных.
    /// </summary>
    static GameStats ReadEtw(EtwPresents etw)
    {
        var now = etw.NowMs;
        etw.Stats.Prune(now);
        int fg = (int)ForegroundPid();
        int? pid = etw.Stats.Snapshot(fg, now) != null && !NotGames.Contains(NameOf(fg) ?? "") ? fg : BusiestGame(etw, now);
        _targetPid = pid;
        var snap = pid is { } p ? etw.Stats.Snapshot(p, now) : null;
        return new GameStats("etw", pid is { } q ? NameOf(q) : null,
            snap?.Fps, snap?.Low1, snap?.Low01, snap?.FrameTime,
            null, null, null, null, null, null, null, null, // температуры телефон берёт из датчиков SideDeck
            snap?.P1, snap?.P01);
    }

    static int? BusiestGame(EtwPresents etw, double now) =>
        etw.Stats.BusiestPid(now, pid => NotGames.Contains(NameOf(pid) ?? ""));

    /// <summary>
    /// Точки графика за прошедший тик (50 мс). ETW — корзины по 1/60 с (худший кадр в каждой, фризы видны);
    /// Afterburner/RTSS отдают только текущее время кадра — повторяем его 3 раза (≈60 точек/с).
    /// Нет данных — пустой массив.
    /// </summary>
    public static float[] TakeGraphPoints()
    {
        if (Etw is { Running: true } etw) return _targetPid is { } pid ? etw.Stats.TakeGraphBins(pid, etw.NowMs) : [];
        return _lastFrameTime is { } ft ? [ft, ft, ft] : [];
    }

    static string? NameOf(int pid)
    {
        lock (_names)
        {
            if (_names.TryGetValue(pid, out var n)) return n;
            try { n = Process.GetProcessById(pid).ProcessName; } catch { n = null; }
            if (_names.Count > 500) _names.Clear();
            return _names[pid] = n;
        }
    }

    /// <summary>
    /// MSI Afterburner. Заголовок: подпись, версия, размер заголовка, число записей, размер записи.
    /// Запись: 5 строк по 260 байт (имя, единицы, локализованные имя и единицы, формат), затем float data.
    /// Размеры берём из заголовка — так формат не сломается, если Afterburner добавит поля.
    /// </summary>
    static GameStats? ReadAfterburner(string? game)
    {
        try
        {
            using var mmf = MemoryMappedFile.OpenExisting("MAHMSharedMemory", MemoryMappedFileRights.Read);
            using var v = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            if (v.ReadUInt32(0) != MAHM_SIGNATURE) return null; // 0xDEAD — Afterburner закрывается
            uint headerSize = v.ReadUInt32(8), count = v.ReadUInt32(12), entrySize = v.ReadUInt32(16);
            if (count is 0 or > 512 || entrySize < 5 * 260 + 4) return null;

            var values = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
            var buf = new byte[260];
            for (uint i = 0; i < count; i++)
            {
                long off = headerSize + i * entrySize;
                v.ReadArray(off, buf, 0, 260);
                var name = Encoding.ASCII.GetString(buf, 0, Math.Max(0, Array.IndexOf(buf, (byte)0)));
                float data = v.ReadSingle(off + 5 * 260);
                if (name.Length > 0 && !values.ContainsKey(name)) values[name] = data;
            }

            // Afterburner пишет огромное число (FLT_MAX), когда показателя нет (например, игра не запущена).
            float? Get(params string[] names)
            {
                foreach (var n in names)
                    if (values.TryGetValue(n, out var x) && float.IsFinite(x) && x < 1e6f) return MathF.Round(x, 1);
                return null;
            }

            return new GameStats("afterburner", game,
                Get("Framerate"), Get("Framerate 1% low"), Get("Framerate 0.1% low"), Get("Frametime"),
                Get("CPU temperature"), Get("CPU usage"), Get("GPU temperature"), Get("GPU usage"),
                Get("Core clock"), Get("Power"), Get("Memory usage"), Get("RAM usage"), null, null); // перцентилей у Afterburner нет
        }
        catch (FileNotFoundException) { return null; } // Afterburner не запущен
        catch (Exception e) { Log.Write("Afterburner: " + e.Message); return null; }
    }

    /// <summary>
    /// RivaTuner: массив записей по 3D-приложениям. В записи: PID, имя (260 байт), флаги,
    /// время начала/конца окна подсчёта (мс), число кадров за окно, время последнего кадра (мкс).
    /// </summary>
    static GameStats? ReadRtss(string? game)
    {
        try
        {
            using var mmf = MemoryMappedFile.OpenExisting("RTSSSharedMemoryV2", MemoryMappedFileRights.Read);
            using var v = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            if (v.ReadUInt32(0) != RTSS_SIGNATURE) return null;
            uint entrySize = v.ReadUInt32(8), arrOffset = v.ReadUInt32(12), arrSize = v.ReadUInt32(16);
            if (arrSize > 256 || entrySize < 4 + 260 + 4 * 6) return null;

            uint fg = ForegroundPid();
            (float fps, float ft, uint t1)? best = null;
            for (uint i = 0; i < arrSize; i++)
            {
                long off = arrOffset + i * entrySize;
                uint pid = v.ReadUInt32(off);
                if (pid == 0) continue;
                long p = off + 4 + 260;
                uint t0 = v.ReadUInt32(p + 4), t1 = v.ReadUInt32(p + 8), frames = v.ReadUInt32(p + 12), ftUs = v.ReadUInt32(p + 16);
                if (t1 <= t0 || frames == 0) continue;
                var cand = (1000f * frames / (t1 - t0), ftUs / 1000f, t1);
                // Предпочитаем игру в фокусе, иначе — ту, что обновлялась последней.
                if (pid == fg) { best = cand; break; }
                if (best is null || t1 > best.Value.t1) best = cand;
            }
            if (best is null) return new GameStats("rtss", game, null, null, null, null, null, null, null, null, null, null, null, null, null, null);
            return new GameStats("rtss", game, MathF.Round(best.Value.fps, 1), null, null, MathF.Round(best.Value.ft, 2),
                null, null, null, null, null, null, null, null, null, null); // перцентилей у RTSS нет
        }
        catch (FileNotFoundException) { return null; }
        catch (Exception e) { Log.Write("RTSS: " + e.Message); return null; }
    }

    static uint ForegroundPid() { GetWindowThreadProcessId(GetForegroundWindow(), out var pid); return pid; }

    static string? ForegroundProcess()
    {
        try { var pid = ForegroundPid(); return pid == 0 ? null : Process.GetProcessById((int)pid).ProcessName; }
        catch { return null; }
    }

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
}
