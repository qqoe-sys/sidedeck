using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace SideDeck.Pc;

/// <summary>Одна кнопка на телефоне. Действие выполняется на ПК.</summary>
public sealed class Tile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Title { get; set; } = "";
    /// <summary>Ключ иконки действия (act_…) или эмодзи — если картинки программы нет.</summary>
    public string Icon { get; set; } = "";
    public string Color { get; set; } = "#3B82F6";
    public string Type { get; set; } = "app";      // app | run | url | keys | media
    public string Value { get; set; } = "";
    /// <summary>Иконка программы из Windows (PNG в base64). Заполняет ПК сам, телефон её только показывает.</summary>
    public string? Image { get; set; }
}

/// <summary>Настройки программы. Лежат в %APPDATA%\SideDeck\config.json.</summary>
public sealed class AppConfig
{
    public int Port { get; set; } = 47800;
    public bool AllowWifi { get; set; } = true;
    public string? AdbPath { get; set; }
    /// <summary>Искать обложки в интернете (названия треков уходят в Яндекс Музыку и Apple). Переключатель на телефоне.</summary>
    public bool CoverLookup { get; set; } = true;
    /// <summary>
    /// Искать текст песни и сведения о треке (названия уходят в Яндекс Музыку — только если подключён токен,
    /// в lrclib.net, Apple и Deezer). Переключатель на телефоне.
    /// </summary>
    public bool LyricsLookup { get; set; } = true;
    /// <summary>Открывать приложение на телефоне (adb am start) при подключении и после обновления APK. Переключатель на телефоне.</summary>
    public string? LastWirelessAdbEndpoint { get; set; }
    public bool AutoOpen { get; set; } = true;
    /// <summary>Язык интерфейса ПК: "ru", "en" или null — по языку Windows. Выбирается на телефоне.</summary>
    public string? Language { get; set; }

    // --- Второй экран ---
    /// <summary>Устарело, не используется: раньше путь к ffmpeg.exe. Свойство оставлено, чтобы старые config.json читались.</summary>
    public string? FfmpegPath { get; set; }
    /// <summary>Устарело, не используется: раньше номер выхода DXGI для ffmpeg. Монитор теперь выбирает ScreenMonitor.</summary>
    public int? ScreenOutput { get; set; }
    public int ScreenFps { get; set; } = 60;
    public int ScreenBitrateMbps { get; set; } = 20;
    /// <summary>Устарело, не используется: темп кадров теперь задаёт только ScreenPacing. Свойство оставлено для старых config.json.</summary>
    public bool ScreenOnlyChanges { get; set; } = false;
    /// <summary>
    /// Кодировщик второго экрана (свой конвейер: захват Windows Graphics Capture + H.264 Media Foundation):
    /// auto — на видеокарте (AMD/NVIDIA/Intel), нет аппаратного — процессором | software — сразу процессором.
    /// Любое другое значение (в том числе старое "ffmpeg") считается auto.
    /// </summary>
    public string ScreenEncoder { get; set; } = "auto";
    /// <summary>Итоговый кодировщик: только "software" включает программный, всё остальное — auto.</summary>
    public EncoderKind EffectiveEncoder() =>
        string.Equals(ScreenEncoder, "software", StringComparison.OrdinalIgnoreCase) ? EncoderKind.Software : EncoderKind.Auto;
    /// <summary>
    /// Номер монитора для захвата (по списку Windows; основной тоже можно — режим «зеркало»);
    /// null — виртуальный монитор, при его отсутствии захват недоступен.
    /// </summary>
    public int? ScreenMonitor { get; set; }
    /// <summary>
    /// Темп кадров: changes | repeat | constant. null → repeat: кадр уходит при изменении экрана и ещё
    /// один раз после последнего изменения. Этот «повтор» — страховка для кодировщиков, которые держат кадр
    /// у себя, пока не придёт следующий (у AMD проверено, Intel/NVIDIA — нет): без него последний кадр
    /// серии мог бы не дойти до телефона. На неподвижной картинке после повтора кодировщик отдыхает.
    /// </summary>
    public string? ScreenPacing { get; set; }
    /// <summary>Понижать приоритет GPU у захвата/кодирования, чтобы не мешать играм.</summary>
    public bool ScreenLowGpuPriority { get; set; } = true;
    /// <summary>Итоговый режим темпа кадров: repeat (по умолчанию) | changes | constant.</summary>
    public PacingMode EffectivePacing() => ScreenPacing?.ToLowerInvariant() switch
    {
        "changes" => PacingMode.Changes,
        "constant" => PacingMode.Constant,
        _ => PacingMode.RepeatOnce, // "repeat", null и любое незнакомое значение
    };
    /// <summary>Подключать виртуальный монитор только пока телефон в режиме «Второй экран».</summary>
    public bool ScreenAutoToggle { get; set; } = true;
    /// <summary>Подбирать режим виртуального монитора по экрану Android в режиме «Расширить».</summary>
    public bool ScreenAutoResolution { get; set; } = true;
    /// <summary>Запомненный режим виртуального монитора (позиция/размер/частота) — для повторного подключения.</summary>
    public VirtualMode? VirtualMode { get; set; }
    /// <summary>Токены спаренных телефонов: токен → имя телефона. Читать/менять из потоков сервера — через методы ниже.</summary>
    public Dictionary<string, string> Devices { get; set; } = new();
    readonly object _devicesGate = new();
    /// <summary>Снимок токенов (сервер и второй экран читают их из разных потоков, пока спаривание добавляет новый).</summary>
    public string[] DeviceTokens() { lock (_devicesGate) return Devices.Keys.ToArray(); }
    public string? DeviceName(string token) { lock (_devicesGate) return Devices.TryGetValue(token, out var n) ? n : null; }
    public void AddDevice(string token, string name) { lock (_devicesGate) Devices[token] = name; }
    public List<Tile> Tiles { get; set; } = DefaultTiles();

    /// <summary>Для первого запуска — пара полезных действий. Программы человек добавит сам через шестерёнку.</summary>
    static List<Tile> DefaultTiles() => new()
    {
        new() { Title = "Диспетчер задач", Icon = "act_taskmgr", Color = "#0F766E", Type = "keys", Value = "ctrl+shift+esc" },
        new() { Title = "Свернуть всё", Icon = "act_desktop", Color = "#6366F1", Type = "keys", Value = "win+d" },
    };
}

public static class ConfigStore
{
    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // кириллица и эмодзи как есть
    };

    // SIDEDECK_HOME — своя папка настроек (портативный режим, тесты). С правами админа её НЕ слушаем:
    // переменные пользователя (HKCU\Environment) меняет сам пользователь без прав, а SideDeck из задачи
    // Планировщика работает от админа — он писал бы config.json и лог туда, куда укажут (как в SetupLog).
    public static string Dir { get; set; } =
        ResolveDir(Environment.GetEnvironmentVariable("SIDEDECK_HOME"), Elevation.IsAdmin);

    internal static string ResolveDir(string? home, bool elevated) =>
        !elevated && home is { Length: > 0 } ? home :
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SideDeck");
    static string FilePath => Path.Combine(Dir, "config.json");
    static readonly object Gate = new();

    public static AppConfig Load()
    {
        lock (Gate)
        {
            try
            {
                if (File.Exists(FilePath))
                    return JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(FilePath), Json) ?? new AppConfig();
            }
            catch (Exception e)
            {
                // Битый файл не затираем молча — откладываем копию рядом. Копия тоже может не получиться
                // (файл занят другой программой) — тогда просто работаем с настройками по умолчанию, не падаем.
                Log.Write($"config.json не читается ({e.Message}), сохраняю копию как config.broken.json");
                try
                {
                    var broken = Path.Combine(Dir, "config.broken.json");
                    SafeFiles.PrepareTarget(broken);
                    File.Copy(FilePath, broken, true);
                }
                catch (Exception copyError) { Log.Write("Копия config.json не сделана: " + copyError.Message); }
            }
            return new AppConfig();
        }
    }

    public static void Save(AppConfig cfg)
    {
        lock (Gate)
        {
            SafeFiles.EnsureDir(Dir);
            // Пишем во временный файл и подменяем — при сбое старый конфиг цел.
            var tmp = FilePath + ".tmp";
            SafeFiles.PrepareTarget(tmp); // подложенная ссылка на чужой файл — удаляем её, а не пишем сквозь неё
            File.WriteAllText(tmp, JsonSerializer.Serialize(cfg, Json));
            File.Move(tmp, FilePath, true);
        }
    }

    public static JsonSerializerOptions Options => Json;

    /// <summary>Для сообщений телефону: без отступов — меньше байт по сети.</summary>
    public static JsonSerializerOptions Wire { get; } = new(Json) { WriteIndented = false };
}

/// <summary>Проверка кнопок, присланных с телефона, перед сохранением.</summary>
public static partial class TileRules
{
    static readonly HashSet<string> Types = new() { "app", "run", "url", "keys", "media" };
    static readonly HashSet<string> MediaCmds = new() { "toggle", "next", "prev", "volup", "voldown", "mute" };

    [GeneratedRegex("^#[0-9A-Fa-f]{6}$")] private static partial Regex ColorRx();
    [GeneratedRegex("^[a-z][a-z0-9+.-]*:")] private static partial Regex SchemeRx();

    /// <returns>null если кнопка годится, иначе текст ошибки.</returns>
    public static string? Validate(Tile t)
    {
        if (string.IsNullOrWhiteSpace(t.Id) || t.Id.Length > 32) return Lang.T("плохой id", "bad id");
        if (string.IsNullOrWhiteSpace(t.Title) || t.Title.Length > 40) return Lang.T("название 1–40 символов", "name must be 1–40 characters");
        if (t.Icon.Length > 32) return Lang.T("иконка слишком длинная", "icon is too long");
        if (t.Image is { Length: > 400_000 }) return Lang.T("картинка слишком большая", "image is too large");
        if (!ColorRx().IsMatch(t.Color)) return Lang.T("цвет должен быть в виде #RRGGBB", "color must look like #RRGGBB");
        if (!Types.Contains(t.Type)) return Lang.T("неизвестный тип", "unknown type");
        if (t.Value.Length > 500) return Lang.T("значение слишком длинное", "value is too long");
        return t.Type switch
        {
            "media" when !MediaCmds.Contains(t.Value) => Lang.T("медиа: toggle/next/prev/volup/voldown/mute", "media: toggle/next/prev/volup/voldown/mute"),
            "keys" when KeyCombo.Parse(t.Value) is null => Lang.T("клавиши вида ctrl+shift+m", "keys like ctrl+shift+m"),
            "url" when !SchemeRx().IsMatch(t.Value.ToLowerInvariant()) => Lang.T("ссылка вида https://… или steam://…", "link like https://… or steam://…"),
            "run" when string.IsNullOrWhiteSpace(t.Value) => Lang.T("укажите путь к программе", "enter the program path"),
            "app" when string.IsNullOrWhiteSpace(t.Value) => Lang.T("не выбрана программа", "no program selected"),
            _ => null,
        };
    }
}

public static class Log
{
    static readonly object Gate = new();
    public static void Write(string msg)
    {
        try
        {
            lock (Gate)
            {
                SafeFiles.EnsureDir(ConfigStore.Dir);
                var path = Path.Combine(ConfigStore.Dir, "sidedeck.log");
                SafeFiles.PrepareTarget(path);
                if (File.Exists(path) && new FileInfo(path).Length > 1_000_000) File.Delete(path); // не даём логу расти
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {msg}{Environment.NewLine}");
            }
        }
        catch { /* лог не должен ронять программу */ }
    }
}

/// <summary>
/// Запись в папку пользователя из процесса с правами админа. %APPDATA%\SideDeck принадлежит обычному пользователю:
/// любая его программа может заменить папку ссылкой (junction) на системную или положить вместо файла ссылку
/// (символическую или жёсткую) на чужой файл — тогда SideDeck-админ дописал бы/перезаписал бы системный файл.
/// Правила: папка — не ссылка; файл-ссылку (или файл с несколькими жёсткими ссылками) удаляем перед записью:
/// удаление убирает саму ссылку, а не файл, на который она указывает.
/// </summary>
static class SafeFiles
{
    public static void EnsureDir(string dir)
    {
        var info = new DirectoryInfo(dir);
        if (!info.Exists) { info.Create(); info.Refresh(); }
        if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException($"папка {dir} — ссылка на другую папку, писать в неё небезопасно");
    }

    public static void PrepareTarget(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return;
        if (info.Attributes.HasFlag(FileAttributes.ReparsePoint) || HardLinkCount(path) > 1) File.Delete(path);
    }

    /// <summary>Сколько имён у файла (жёстких ссылок). Не удалось узнать — 1 (обычный файл).</summary>
    static uint HardLinkCount(string path)
    {
        try
        {
            using var h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return GetFileInformationByHandle(h, out var fi) ? fi.NumberOfLinks : 1;
        }
        catch { return 1; }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct BY_HANDLE_FILE_INFORMATION
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, LastAccessTime, LastWriteTime;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle h, out BY_HANDLE_FILE_INFORMATION info);
}
