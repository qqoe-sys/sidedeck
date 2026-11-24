using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace SideDeck.Pc;

/// <summary>Процесс, у которого есть сеанс звука Windows (или его предок с тем же exe — см. Sessions).</summary>
/// <param name="Pid">Номер процесса.</param>
/// <param name="ProcessName">Имя процесса (как в диспетчере задач, без .exe).</param>
/// <param name="ExePath">Полный путь к exe (null — Windows не дал прочитать).</param>
/// <param name="ParentPid">Родительский процесс (0 — неизвестен).</param>
sealed record AudioSessionInfo(int Pid, string ProcessName, string? ExePath, int ParentPid);

/// <summary>
/// Какой процесс играет музыку: программу медиа-сеанса Windows (AUMID) сопоставляем с процессами,
/// у которых есть сеанс звука, — эквалайзер слушает только этот процесс (и его дочерние).
/// </summary>
static class PlayerProcess
{
    /// <summary>
    /// Чистая функция (без Windows): AUMID → номер процесса плеера или null.
    /// AUMID бывает разным: «Spotify.exe», «Chrome», «MSEdge», «ru.yandex.desktop.music», «Семейство_хэш!Приложение»,
    /// «C:\...\AIMP.exe». Режем его на части (по «!», «.», «_», «\») и считаем совпадением процесс, чьё имя
    /// (или имя exe) ЦЕЛИКОМ собирается из частей AUMID по порядку, включая последнюю значимую часть:
    /// «ru.yandex.desktop.music» → «yandex»+«music» = «YandexMusic». Регистр, пробелы и знаки не важны.
    /// Затем поднимаемся по родителям, пока родитель с тем же именем процесса есть в списке, — у браузеров звук
    /// играет дочерний процесс, а захват корневого (с деревом) ловит все вкладки.
    /// </summary>
    public static int? Resolve(string aumid, IReadOnlyList<AudioSessionInfo> sessions) => Resolve(aumid, sessions, null);

    /// <summary>
    /// То же, но сначала — по exe из ярлыка «Пуска» с этим AUMID (exeHint, см. ExeForAumid): так находится
    /// Яндекс Музыка, у которой AUMID «ru.yandex.desktop.music», а exe — «Яндекс Музыка.exe» (проверено вживую).
    /// </summary>
    public static int? Resolve(string aumid, IReadOnlyList<AudioSessionInfo> sessions, string? exeHint)
    {
        var parts = Parts(aumid);
        if (parts.Count == 0) return null;

        AudioSessionInfo? hit = null;
        if (!string.IsNullOrEmpty(exeHint))
            hit = sessions.FirstOrDefault(s => string.Equals(s.ExePath, exeHint, StringComparison.OrdinalIgnoreCase));
        if (hit is null)
        {
            var names = Names(parts);
            hit = sessions.FirstOrDefault(s => names.Contains(Norm(s.ProcessName)) ||
                (s.ExePath is { } exe && names.Contains(Norm(Path.GetFileNameWithoutExtension(exe)))));
        }
        if (hit is null) return null;

        // Подъём к корню с тем же именем процесса; visited — защита от петли (номера процессов переиспользуются).
        var visited = new HashSet<int> { hit.Pid };
        while (true)
        {
            var cur = hit;
            var parent = sessions.FirstOrDefault(p => p.Pid == cur.ParentPid && p.Pid != 0 &&
                string.Equals(p.ProcessName, cur.ProcessName, StringComparison.OrdinalIgnoreCase));
            if (parent is null || !visited.Add(parent.Pid)) return hit.Pid;
            hit = parent;
        }
    }

    /// <summary>Значимые части AUMID по порядку: без «.exe», без хэша семейства пакета (после «_»), в нижнем регистре.</summary>
    static List<string> Parts(string aumid)
    {
        var res = new List<string>();
        var a = aumid.Trim();
        if (a.Length == 0) return res;
        if (a.Contains('\\') || a.Contains('/')) a = Path.GetFileName(a); // AUMID — путь к exe: берём имя файла
        if (a.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) a = a[..^4];
        foreach (var piece in a.Split('!'))
        {
            var p = piece;
            int us = p.IndexOf('_');
            if (us > 0) p = p[..us]; // «SpotifyAB.SpotifyMusic_zpdnekdrzrea0» — хвост после «_» это хэш издателя
            if (p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) p = p[..^4];
            foreach (var seg in p.Split('.', StringSplitOptions.RemoveEmptyEntries))
            {
                var n = Norm(seg);
                if (n.Length > 0) res.Add(n);
            }
        }
        return res;
    }

    /// <summary>
    /// Все имена, которые можно собрать из частей по порядку (подпоследовательности), обязательно с последней частью:
    /// у «ru.yandex.desktop.music» это «music», «yandexmusic», «desktopmusic», … — но не «yandex» или «desktop».
    /// Частей у AUMID мало (до ~8), поэтому перебор 2^n — копейки; больше 12 — берём хвост.
    /// </summary>
    static HashSet<string> Names(List<string> parts)
    {
        if (parts.Count > 12) parts = parts.GetRange(parts.Count - 12, 12);
        var res = new HashSet<string>();
        int last = parts.Count - 1;
        for (int mask = 0; mask < 1 << last; mask++) // каждый бит маски — брать ли часть i перед последней
        {
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < last; i++) if ((mask & 1 << i) != 0) sb.Append(parts[i]);
            sb.Append(parts[last]);
            res.Add(sb.ToString());
        }
        // Слишком короткие имена («ru», «app») — не имена программ: случайных совпадений не хотим.
        res.RemoveWhere(x => x.Length < 3);
        return res;
    }

    /// <summary>Только буквы и цифры, в нижнем регистре: «Яндекс Музыка» → «яндексмузыка».</summary>
    static string Norm(string s) => new(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    /// <summary>
    /// Настоящий список: процессы с сеансами звука на устройстве вывода по умолчанию (NAudio AudioSessionManager —
    /// по правилу Core Audio из AudioSpectrum.cs: только типы NAudio) плюс их предки с тем же именем процесса
    /// (корневой chrome сеанса звука не имеет, а захватывать нужно именно его — с деревом). Любой поток.
    /// </summary>
    public static IReadOnlyList<AudioSessionInfo> Sessions()
    {
        var pids = new List<int>();
        using (var en = new MMDeviceEnumerator())
        using (var dev = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia))
        {
            var mgr = dev.AudioSessionManager;
            mgr.RefreshSessions();
            var list = mgr.Sessions;
            for (int i = 0; i < list.Count; i++)
            {
                using var ctl = list[i];
                try
                {
                    if (ctl.IsSystemSoundsSession) continue;
                    int pid = (int)ctl.GetProcessID;
                    if (pid > 0 && !pids.Contains(pid)) pids.Add(pid);
                }
                catch { } // сеанс исчез, пока читали
            }
        }

        var res = new List<AudioSessionInfo>();
        var seen = new HashSet<int>();
        foreach (var pid in pids)
        {
            var info = Info(pid);
            if (info is null || !seen.Add(pid)) continue;
            res.Add(info);
            // Предки с тем же именем (не больше 8 шагов — на случай петли из переиспользованных номеров).
            for (int step = 0; step < 8 && info.ParentPid > 0 && !seen.Contains(info.ParentPid); step++)
            {
                var parent = Info(info.ParentPid);
                if (parent is null || !string.Equals(parent.ProcessName, info.ProcessName, StringComparison.OrdinalIgnoreCase)) break;
                seen.Add(parent.Pid);
                res.Add(parent);
                info = parent;
            }
        }
        return res;
    }

    // AUMID → (exe или null, когда искали). Найденное храним всегда; «не найдено» — 60 с: повтор поиска плеера
    // раз в 2 с не должен каждый раз поднимать оболочку Windows (это десятки мс ЦП).
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string? Exe, long AtMs)> ExeCache =
        new(StringComparer.OrdinalIgnoreCase);
    const long MissTtlMs = 60_000;

    /// <summary>
    /// exe программы по её AUMID — из ярлыка в «Пуске» (shell:AppsFolder, свойство System.Link.TargetParsingPath).
    /// null — ярлыка нет (магазинная программа, браузерный плеер без ярлыка и т.п.). Результат запоминаем (см. ExeCache).
    /// Оболочке Windows нужен STA-поток — делаем свой, ждём не дольше 2 с.
    /// </summary>
    public static string? ExeForAumid(string aumid)
    {
        if (string.IsNullOrWhiteSpace(aumid)) return null;
        if (ExeCache.TryGetValue(aumid, out var c) && (c.Exe is not null || Environment.TickCount64 - c.AtMs < MissTtlMs))
            return c.Exe;
        string? found = null;
        var t = new Thread(() =>
        {
            dynamic? shell = null;
            try
            {
                shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!)!;
                dynamic folder = shell.NameSpace("shell:AppsFolder");
                dynamic? item = folder.ParseName(aumid);
                if (item is not null)
                {
                    string? path = item.ExtendedProperty("System.Link.TargetParsingPath") as string;
                    if (!string.IsNullOrWhiteSpace(path) && path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) found = path;
                }
            }
            catch { } // нет ярлыка или оболочка недоступна — обойдёмся правилами по имени
            finally { if (shell is not null) Marshal.FinalReleaseComObject(shell); }
        }) { IsBackground = true, Name = "SideDeck: ярлык плеера" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        if (!t.Join(2000)) found = null; // оболочка зависла — считаем «не найдено» (тоже на 60 с)
        ExeCache[aumid] = (found, Environment.TickCount64);
        return found;
    }

    /// <summary>Жив ли процесс (для проверки «плеер закрыли» раз в 2 с). Без прав админа.</summary>
    public static bool IsAlive(int pid)
    {
        var h = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (h == IntPtr.Zero) return false;
        try { return GetExitCodeProcess(h, out uint code) && code == StillActive; }
        finally { CloseHandle(h); }
    }

    /// <summary>Имя, путь и родитель процесса. Права «ограниченный запрос» есть почти ко всем процессам без админа.</summary>
    static AudioSessionInfo? Info(int pid)
    {
        var h = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            string? exe = null;
            var buf = new char[1024];
            int len = buf.Length;
            if (QueryFullProcessImageNameW(h, 0, buf, ref len)) exe = new string(buf, 0, len);

            int parent = 0;
            // NtQueryInformationProcess(ProcessBasicInformation) — не Core Audio, обычный вызов ядра: номер родителя.
            if (NtQueryInformationProcess(h, 0, out var pbi, Marshal.SizeOf<ProcessBasicInformation>(), out _) == 0)
                parent = (int)pbi.InheritedFromUniqueProcessId;

            string name = exe is not null ? Path.GetFileNameWithoutExtension(exe) : "";
            if (name.Length == 0)
                try { using var p = System.Diagnostics.Process.GetProcessById(pid); name = p.ProcessName; }
                catch { return null; } // процесс уже завершился
            return new AudioSessionInfo(pid, name, exe, parent);
        }
        finally { CloseHandle(h); }
    }

    const uint ProcessQueryLimitedInformation = 0x1000;
    const uint StillActive = 259;

    [StructLayout(LayoutKind.Sequential)]
    struct ProcessBasicInformation
    {
        public IntPtr ExitStatus, PebBaseAddress, AffinityMask, BasePriority, UniqueProcessId, InheritedFromUniqueProcessId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")]
    static extern bool GetExitCodeProcess(IntPtr h, out uint code);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern bool QueryFullProcessImageNameW(IntPtr h, int flags, [Out] char[] name, ref int size);
    [DllImport("ntdll.dll")]
    static extern int NtQueryInformationProcess(IntPtr h, int infoClass, out ProcessBasicInformation info, int size, out int returned);
}
