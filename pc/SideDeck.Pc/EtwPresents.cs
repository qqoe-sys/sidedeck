using System.Diagnostics;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;

namespace SideDeck.Pc;

/// <summary>
/// Свой счётчик кадров на событиях Windows (ETW). Каждый раз, когда игра выводит кадр,
/// DirectX пишет системное событие «Present начат». Мы подписываемся на эти события
/// (как это делает PresentMon от Intel) и по промежуткам между ними считаем FPS.
/// В игру ничего не внедряется — античитам нечего замечать. Нужны права администратора.
///
/// Источники: Microsoft-Windows-DXGI (DirectX 10/11/12) и Microsoft-Windows-D3D9 (старые игры).
/// Vulkan/OpenGL выводят кадры мимо DXGI — их этот способ пока не видит.
/// </summary>
public sealed class EtwPresents : IDisposable
{
    static readonly Guid DxgiProvider = new("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
    static readonly Guid D3D9Provider = new("783ACA0A-790E-4D7F-8451-AA850511C6B9");
    const int DxgiPresentStart = 42, D3D9PresentStart = 1;
    const string SessionName = "SideDeck-FPS";

    public FrameStats Stats { get; } = new();
    public bool Running { get; private set; }
    public string? Error { get; private set; }

    TraceEventSession? _session;
    // «Сейчас» в шкале времени событий. События приходят пачками (с задержкой до ~1 с),
    // поэтому сравниваем не с часами, а с временем самого свежего события.
    double _latestEventMs;
    readonly Stopwatch _sinceLatest = new();

    public bool Start()
    {
        if (TraceEventSession.IsElevated() != true)
        {
            Error = "нужны права администратора";
            Log.Write("FPS (ETW): SideDeck запущен без прав администратора — счётчик FPS недоступен");
            return false;
        }
        try
        {
            // Если с прошлого запуска осталась сессия с тем же именем (SideDeck упал), Create её заменит.
            _session = new TraceEventSession(SessionName, TraceEventSessionOptions.Create) { StopOnDispose = true };
            _session.EnableProvider(DxgiProvider, TraceEventLevel.Informational, ulong.MaxValue);
            _session.EnableProvider(D3D9Provider, TraceEventLevel.Informational, ulong.MaxValue);
            _session.Source.AllEvents += OnEvent;
            var t = new Thread(() =>
            {
                try { _session.Source.Process(); } // крутится, пока сессию не остановят
                catch (Exception e) { Error = e.Message; Log.Write("FPS (ETW): " + e.Message); }
                Running = false;
            }) { IsBackground = true, Name = "SideDeck ETW" };
            t.Start();
            Running = true;
            Log.Write("FPS (ETW): счётчик запущен");
            return true;
        }
        catch (Exception e)
        {
            Error = e.Message;
            Log.Write("FPS (ETW) не запущен: " + e.Message);
            return false;
        }
    }

    void OnEvent(TraceEvent e)
    {
        int id = (int)e.ID;
        bool present = (id == DxgiPresentStart && e.ProviderGuid == DxgiProvider) || (id == D3D9PresentStart && e.ProviderGuid == D3D9Provider);
        if (!present) return;
        var t = e.TimeStampRelativeMSec;
        Stats.AddPresent(e.ProcessID, t);
        if (t > _latestEventMs) { _latestEventMs = t; _sinceLatest.Restart(); }
    }

    /// <summary>
    /// Текущий момент в шкале событий: время последнего события плюс сколько прошло с его прихода.
    /// Так «последняя секунда» считается правильно и когда события идут пачками, и когда их нет совсем.
    /// </summary>
    public double NowMs => _latestEventMs + (_sinceLatest.IsRunning ? Math.Max(0, _sinceLatest.Elapsed.TotalMilliseconds - 1200) : 0);

    public void Dispose()
    {
        try { _session?.Dispose(); } catch { }
        Running = false;
    }
}
