using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace SideDeck.Pc;

/// <summary>Программа из меню «Пуск». Id — её AppUserModelID (подходит и для обычных, и для Store-приложений).</summary>
public sealed record AppEntry(string Id, string Name);

/// <summary>
/// Программы из «Пуска» и их иконки. Источник — системная папка shell:AppsFolder
/// (то же, что список «Все приложения»). Запуск: explorer.exe shell:AppsFolder\&lt;Id&gt;.
/// </summary>
public static class AppCatalog
{
    static readonly string[] Junk = { "uninstall", "удал", "readme", "help", "справк", "documentation", "website", "release notes" };

    /// <summary>Список программ. COM оболочки Windows требует STA-поток — запускаем свой.</summary>
    public static Task<List<AppEntry>> ListAsync() => RunSta(() =>
    {
        var result = new List<AppEntry>();
        var shellType = Type.GetTypeFromProgID("Shell.Application")!;
        dynamic shell = Activator.CreateInstance(shellType)!;
        try
        {
            dynamic folder = shell.NameSpace("shell:AppsFolder");
            foreach (dynamic item in folder.Items())
            {
                string name = item.Name, id = item.Path;
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(id)) continue;
                if (Junk.Any(j => name.Contains(j, StringComparison.OrdinalIgnoreCase))) continue; // «Удалить …», справки
                if (id.StartsWith("http", StringComparison.OrdinalIgnoreCase)) continue;             // ярлыки-ссылки на сайты
                result.Add(new AppEntry(id, name));
            }
        }
        finally { Marshal.FinalReleaseComObject(shell); }
        return result.DistinctBy(a => a.Id).OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    });

    /// <summary>Иконка программы из «Пуска» как PNG (base64). null — не получилось.</summary>
    public static string? IconForApp(string id, int size) => IconForPath(@"shell:AppsFolder\" + id, size);

    /// <summary>Иконка любого объекта оболочки: файла, ярлыка, папки или «shell:AppsFolder\…».</summary>
    public static string? IconForPath(string parsingName, int size)
    {
        try
        {
            var iid = typeof(IShellItemImageFactory).GUID;
            if (SHCreateItemFromParsingName(parsingName, IntPtr.Zero, ref iid, out var factory) != 0) return null;
            try
            {
                // ICONONLY — именно значок, а не эскиз содержимого файла.
                if (factory.GetImage(new SIZE { cx = size, cy = size }, SIIGBF_ICONONLY | SIIGBF_BIGGERSIZEOK, out var hbmp) != 0) return null;
                try
                {
                    using var bmp = FromHBitmapWithAlpha(hbmp);
                    using var ms = new MemoryStream();
                    bmp.Save(ms, ImageFormat.Png);
                    return Convert.ToBase64String(ms.ToArray());
                }
                finally { DeleteObject(hbmp); }
            }
            finally { Marshal.ReleaseComObject(factory); }
        }
        catch (Exception e) { Log.Write($"Иконка {parsingName}: {e.Message}"); return null; }
    }

    /// <summary>
    /// Image.FromHbitmap теряет прозрачность (фон становится чёрным), поэтому копируем пиксели сами.
    /// Картинка от оболочки хранится «снизу вверх» — переворачиваем.
    /// </summary>
    static Bitmap FromHBitmapWithAlpha(IntPtr hbmp)
    {
        GetObject(hbmp, Marshal.SizeOf<BITMAP>(), out BITMAP bm);
        if (bm.bmBitsPixel != 32 || bm.bmBits == IntPtr.Zero) return Image.FromHbitmap(hbmp);
        var src = new Bitmap(bm.bmWidth, bm.bmHeight, bm.bmWidthBytes, PixelFormat.Format32bppPArgb, bm.bmBits);
        var copy = new Bitmap(src); // копия в своей памяти — HBITMAP сейчас удалят
        src.Dispose();
        if (bm.bmHeight > 0) copy.RotateFlip(RotateFlipType.RotateNoneFlipY);
        return copy;
    }

    static Task<T> RunSta<T>(Func<T> f)
    {
        var tcs = new TaskCompletionSource<T>();
        var t = new Thread(() => { try { tcs.SetResult(f()); } catch (Exception e) { tcs.SetException(e); } });
        t.SetApartmentState(ApartmentState.STA);
        t.IsBackground = true;
        t.Start();
        return tcs.Task;
    }

    /// <summary>Все программы сразу с иконками — одним STA-потоком (не плодим 200 потоков).</summary>
    public static Task<List<(AppEntry app, string? icon)>> ListWithIconsAsync(int size) => RunSta(() =>
        ListAsync().GetAwaiter().GetResult().Select(a => (a, IconForApp(a.Id, size))).ToList());

    /// <summary>Иконки тоже через STA (для Store-приложений оболочке это важно).</summary>
    public static Task<string?> IconForAppAsync(string id, int size) => RunSta(() => IconForApp(id, size));
    public static Task<string?> IconForPathAsync(string path, int size) => RunSta(() => IconForPath(path, size));

    // --- WinAPI ---
    const int SIIGBF_BIGGERSIZEOK = 0x1, SIIGBF_ICONONLY = 0x4;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    static extern int SHCreateItemFromParsingName(string path, IntPtr pbc, ref Guid riid, out IShellItemImageFactory factory);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr h);
    [DllImport("gdi32.dll")] static extern int GetObject(IntPtr h, int size, out BITMAP bm);

    [StructLayout(LayoutKind.Sequential)] struct SIZE { public int cx, cy; }

    [StructLayout(LayoutKind.Sequential)]
    struct BITMAP
    {
        public int bmType, bmWidth, bmHeight, bmWidthBytes;
        public ushort bmPlanes, bmBitsPixel;
        public IntPtr bmBits;
    }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(SIZE size, int flags, out IntPtr phbm);
    }
}
