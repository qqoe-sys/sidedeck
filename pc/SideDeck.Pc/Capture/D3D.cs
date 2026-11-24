using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace SideDeck.Pc;

/// <summary>
/// Создание D3D11-устройства (Direct3D 11 — «вход» в видеокарту) для захвата, конвертации и кодирования.
/// Одно устройство на весь конвейер: текстуры разных устройств друг другу копировать нельзя.
/// </summary>
public static class D3D
{
    /// <summary>
    /// Устройство на той видеокарте (адаптере DXGI), к которой подключён монитор hmonitor.
    /// Захват с «чужого» адаптера тоже работает, но через лишнюю копию между видеокартами.
    /// </summary>
    /// <param name="lowGpuPriority">Понизить приоритет нашей работы в планировщике GPU, чтобы игра получала видеокарту первой.</param>
    public static ID3D11Device CreateDeviceForMonitor(IntPtr hmonitor, bool lowGpuPriority)
    {
        using var adapter = FindAdapter(hmonitor);

        // BgraSupport — нужен для текстур B8G8R8A8 (формат кадров WGC);
        // VideoSupport — нужен ID3D11VideoProcessor (BGRA → NV12) и аппаратному кодировщику.
        var flags = DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport;
        FeatureLevel[] levels = { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 };

        // С конкретным адаптером тип драйвера обязан быть Unknown (так требует D3D11CreateDevice).
        // Не нашли адаптер монитора — берём видеокарту по умолчанию (Hardware).
        ID3D11Device? device = null;
        if (adapter != null)
        {
            var hr = D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, flags, levels, out var created);
            if (hr.Success) device = created;
            else
            {
                // Видеокарта монитора не дала устройство (например, у виртуального монитора «адаптер» без
                // поддержки видео, или драйвер как раз перезапускается). Не сдаёмся — пробуем видеокарту
                // по умолчанию: захват с «чужого» адаптера работает, просто через лишнюю копию.
                created?.Dispose();
                Log.Write($"D3D: устройство на видеокарте монитора не создалось (0x{hr.Code:X8}) — пробую видеокарту по умолчанию");
            }
        }
        device ??= D3D11.D3D11CreateDevice(DriverType.Hardware, flags, levels);

        // WGC присылает кадры из пула потоков, а конвейер работает в своём потоке — один контекст
        // устройства из нескольких потоков. Многопоточная защита: D3D сам ставит блокировку на каждый вызов.
        using (var mt = device.QueryInterface<ID3D11Multithread>())
            mt.SetMultithreadProtected(true);

        if (lowGpuPriority)
        {
            try
            {
                // Диапазон −7…+7, −7 — самый низкий. Не везде разрешено (может требовать прав) —
                // тогда просто работаем с обычным приоритетом.
                using var dxgi = device.QueryInterface<IDXGIDevice>();
                dxgi.SetGPUThreadPriority(-7);
            }
            catch (Exception) { /* приоритет — пожелание, не обязательное условие */ }
        }
        return device;
    }

    /// <summary>Адаптер, у одного из выходов (мониторов) которого HMONITOR совпадает с нашим; иначе null.</summary>
    static IDXGIAdapter1? FindAdapter(IntPtr hmonitor)
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint a = 0; factory.EnumAdapters1(a, out var adapter).Success; a++)
        {
            for (uint o = 0; adapter.EnumOutputs(o, out var output).Success; o++)
            {
                bool match = output.Description.Monitor == hmonitor;
                output.Dispose();
                if (match) return adapter; // этот адаптер отдаём наружу — не освобождаем
            }
            adapter.Dispose();
        }
        return null;
    }
}
