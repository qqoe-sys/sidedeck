using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace SideDeck.Pc;

/// <summary>
/// Обои Windows основного монитора как картинка для фона телефона.
/// Берём именно картинку, выбранную в «Персонализации» Windows, а не то, что рисует поверх неё
/// Wallpaper Engine: его окно растянуто на все мониторы, и при разных обоях на мониторах на телефон
/// приходила склейка из двух картинок.
/// Путь к обоям каждого монитора Windows отдаёт через COM-интерфейс IDesktopWallpaper.
/// Запасной способ — кэш Windows «TranscodedWallpaper» (общие обои рабочего стола).
/// </summary>
public static class Wallpaper
{
    /// <summary>Монитор и его обои. Bounds = null — монитор сейчас отключён от рабочего стола.</summary>
    public sealed record MonitorWallpaper(Rectangle? Bounds, string? Path);

    /// <summary>JPEG (base64) не шире 1280 px — телефон его всё равно размоет. null — не получилось.</summary>
    public static string? CaptureJpegBase64()
    {
        try
        {
            using var bmp = LoadFile(PrimaryWallpaperPath()) ?? LoadFile(TranscodedPath());
            if (bmp is null) return null;
            using var small = Shrink(bmp, 1280);
            using var ms = new MemoryStream();
            var enc = ImageCodecInfo.GetImageEncoders().First(e => e.FormatID == ImageFormat.Jpeg.Guid);
            using var p = new EncoderParameters(1);
            p.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 80L);
            small.Save(ms, enc, p);
            return Convert.ToBase64String(ms.ToArray());
        }
        catch (Exception e) { Log.Write("Обои: " + e.Message); return null; }
    }

    /// <summary>
    /// «Ключ» обоев: меняется, когда человек выбрал другие обои (или сменился кадр слайд-шоу —
    /// у файла меняется путь или время записи). Сервер сравнивает ключ раз в 30 с.
    /// </summary>
    public static string ChangeKey()
    {
        var path = PrimaryWallpaperPath() ?? TranscodedPath();
        try { return path + "|" + File.GetLastWriteTimeUtc(path).Ticks; } catch { return path; }
    }

    /// <summary>
    /// Обои основного монитора. Основной монитор в Windows всегда начинается в точке (0,0)
    /// рабочего стола — так его и узнаём, не сравнивая размеры (они зависят от масштаба DPI).
    /// Пустой путь (фон — сплошной цвет) и отключённые мониторы пропускаем.
    /// </summary>
    public static string? PickPrimary(IReadOnlyList<MonitorWallpaper> monitors) =>
        monitors.FirstOrDefault(m => m.Bounds is { X: 0, Y: 0 } && !string.IsNullOrWhiteSpace(m.Path))?.Path;

    /// <summary>Путь к обоям основного монитора через IDesktopWallpaper. null — не удалось узнать.</summary>
    static string? PrimaryWallpaperPath()
    {
        object? com = null;
        try
        {
            com = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("C2CF3110-460E-4fc1-B9D0-8A1C0C9CC4BD"))!);
            var dw = (IDesktopWallpaper)com!;
            var list = new List<MonitorWallpaper>();
            uint n = dw.GetMonitorDevicePathCount();
            for (uint i = 0; i < n; i++)
            {
                var id = dw.GetMonitorDevicePathAt(i);
                Rectangle? bounds = null;
                try { var r = dw.GetMonitorRECT(id); bounds = Rectangle.FromLTRB(r.L, r.T, r.R, r.B); }
                catch { } // монитор отключён (например, виртуальный, пока второй экран закрыт)
                string? path = null;
                try { path = dw.GetWallpaper(id); } catch { }
                list.Add(new MonitorWallpaper(bounds, path));
            }
            var found = PickPrimary(list);
            return found is not null && File.Exists(found) ? found : null;
        }
        catch (Exception e) { Log.Write("Обои: IDesktopWallpaper — " + e.Message); return null; }
        finally { if (com is not null) Marshal.ReleaseComObject(com); }
    }

    /// <summary>Кэш Windows с текущими обоями (жив, даже если исходный файл удалили).</summary>
    static string TranscodedPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Microsoft", "Windows", "Themes", "TranscodedWallpaper");

    static Bitmap? LoadFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        // Читаем в память и сразу закрываем файл: Bitmap из потока держит его открытым,
        // а Windows может захотеть перезаписать кэш обоев.
        try { using var ms = new MemoryStream(File.ReadAllBytes(path)); using var tmp = new Bitmap(ms); return new Bitmap(tmp); }
        catch { return null; }
    }

    static Bitmap Shrink(Bitmap src, int maxW)
    {
        if (src.Width <= maxW) return new Bitmap(src);
        int w = maxW, h = (int)Math.Round(src.Height * (double)maxW / src.Width);
        var dst = new Bitmap(w, h);
        using var g = Graphics.FromImage(dst);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.DrawImage(src, 0, 0, w, h);
        return dst;
    }

    // --- COM: IDesktopWallpaper (shobjidl_core.h). Порядок методов важен — это таблица функций COM. ---
    [ComImport, Guid("B92B56A9-8B55-4E14-9A89-0199BBB6F93B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDesktopWallpaper
    {
        void SetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string monitorId, [MarshalAs(UnmanagedType.LPWStr)] string wallpaper);
        [return: MarshalAs(UnmanagedType.LPWStr)] string GetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string monitorId);
        [return: MarshalAs(UnmanagedType.LPWStr)] string GetMonitorDevicePathAt(uint index);
        uint GetMonitorDevicePathCount();
        RECT GetMonitorRECT([MarshalAs(UnmanagedType.LPWStr)] string monitorId);
    }
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
}
