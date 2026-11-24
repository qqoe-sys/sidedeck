using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SideDeck.Pc;

/// <summary>
/// Поиск по Wi-Fi: телефон шлёт широковещательный UDP «SIDEDECK?» на порт 47801,
/// ПК отвечает «SIDEDECK|имя|порт». Так телефону не нужно вводить IP вручную.
/// </summary>
public sealed class Discovery(int wsPort) : IDisposable
{
    public const int Port = 47801;
    readonly CancellationTokenSource _cts = new();
    UdpClient? _udp;

    public void Start()
    {
        try
        {
            _udp = new UdpClient(new IPEndPoint(IPAddress.Any, Port));
            _ = Task.Run(Loop);
        }
        catch (Exception e) { Log.Write("Поиск по Wi-Fi не запущен: " + e.Message); }
    }

    async Task Loop()
    {
        var reply = Encoding.UTF8.GetBytes($"SIDEDECK|{Environment.MachineName}|{wsPort}");
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                var r = await _udp!.ReceiveAsync(_cts.Token);
                if (Encoding.UTF8.GetString(r.Buffer) == "SIDEDECK?")
                    await _udp.SendAsync(reply, r.RemoteEndPoint, _cts.Token);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e) { Log.Write("Поиск: " + e.Message); await Task.Delay(1000); }
        }
    }

    public void Dispose() { _cts.Cancel(); _udp?.Dispose(); }
}
