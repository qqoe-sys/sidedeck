using System.Text;

namespace SideDeck.Pc;

/// <summary>
/// Файл настроек драйвера виртуального монитора: C:\VirtualDisplayDriver\vdd_settings.xml.
/// Драйвер читает его при запуске: сколько мониторов, какие разрешения и частоты предлагать Windows.
/// Формат — как у файла, который кладёт сам VDD (и VDD Control), только список разрешений — под телефоны.
///
/// Главное правило: СУЩЕСТВУЮЩИЙ файл не трогаем никогда — там могут быть настройки человека
/// (это «анти-цель» установщика). Пишем только если файла нет.
/// </summary>
static class VddSettingsFile
{
    /// <summary>Где драйвер ищет настройки (путь зашит в сам драйвер).</summary>
    public const string DefaultPath = @"C:\VirtualDisplayDriver\vdd_settings.xml";

    /// <summary>Глобальные частоты: драйвер добавляет каждую ко всем разрешениям.</summary>
    static readonly int[] GlobalRefreshRates = [60, 90, 120, 144];

    /// <summary>
    /// Типичные разрешения экранов телефонов (альбомная ориентация, ширина × высота) + обычные мониторные.
    /// Частота в самом разрешении — 60 Гц.
    /// </summary>
    static readonly (int W, int H)[] Resolutions =
    [
        (2340, 1080), (2400, 1080), (2408, 1080), (2412, 1080), (2460, 1080), (2640, 1200),
        (1280, 720), (1600, 720), (1920, 1080), (2560, 1440),
        (1920, 1200), (2560, 1600), (1920, 1280), (2048, 1536),
    ];

    /// <summary>Текст vdd_settings.xml по умолчанию: 1 монитор, видеокарта «default» (драйвер выберет сам).</summary>
    public static string DefaultXml()
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version='1.0' encoding='utf-8'?>\r\n");
        sb.Append("<vdd_settings>\r\n");
        sb.Append("    <monitors>\r\n        <count>1</count>\r\n    </monitors>\r\n");
        sb.Append("    <gpu>\r\n        <friendlyname>default</friendlyname>\r\n    </gpu>\r\n");
        sb.Append("    <global>\r\n");
        sb.Append("        <!--These are global refreshrates, any you add in here, will be replicated to all resolutions-->\r\n");
        foreach (var hz in GlobalRefreshRates) sb.Append($"        <g_refresh_rate>{hz}</g_refresh_rate>\r\n");
        sb.Append("    </global>\r\n");
        sb.Append("    <resolutions>\r\n");
        foreach (var (w, h) in Resolutions)
            sb.Append($"        <resolution>\r\n            <width>{w}</width>\r\n            <height>{h}</height>\r\n" +
                      "            <refresh_rate>60</refresh_rate>\r\n        </resolution>\r\n");
        sb.Append("    </resolutions>\r\n");
        // Опции — значения по умолчанию из файла самого VDD 25.7.23.
        sb.Append("    <options>\r\n");
        sb.Append("        <CustomEdid>false</CustomEdid>\r\n");
        sb.Append("        <PreventSpoof>false</PreventSpoof>\r\n");
        sb.Append("        <EdidCeaOverride>false</EdidCeaOverride>\r\n");
        sb.Append("        <HardwareCursor>true</HardwareCursor>\r\n");
        sb.Append("        <SDR10bit>false</SDR10bit>\r\n");
        sb.Append("        <HDRPlus>false</HDRPlus>\r\n");
        sb.Append("        <logging>false</logging>\r\n");
        sb.Append("        <debuglogging>false</debuglogging>\r\n");
        sb.Append("    </options>\r\n");
        sb.Append("</vdd_settings>\r\n");
        return sb.ToString();
    }

    /// <summary>
    /// Создаёт файл с DefaultXml, только если его нет (папку создаёт при необходимости).
    /// true — создали, false — файл уже был (не тронут).
    /// FileMode.CreateNew — проверка «нет ли файла» и создание одной операцией Windows:
    /// даже если файл появится в ту же миллисекунду, мы его не перезапишем.
    /// </summary>
    public static bool WriteIfMissing(string path)
    {
        if (File.Exists(path)) return false;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        try
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(DefaultXml());
            stream.Write(bytes);
            return true;
        }
        catch (IOException) when (File.Exists(path))
        {
            return false; // файл успели создать между проверкой и созданием — он чужой, не трогаем
        }
    }
}
