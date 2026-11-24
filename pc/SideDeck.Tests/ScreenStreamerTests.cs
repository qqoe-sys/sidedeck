using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using SideDeck.Pc;
using Xunit;
using Xunit.Abstractions;

namespace SideDeck.Tests;

/// <summary>
/// Тесты не должны трогать настоящую папку SideDeck (%APPDATA%\SideDeck: config.json, sidedeck.log).
/// Инициализатор модуля срабатывает до любого теста и переводит ConfigStore.Dir во временную папку
/// (если папка не задана явно через SIDEDECK_HOME).
/// </summary>
static class TestHome
{
    public static string Dir { get; private set; } = "";

    [ModuleInitializer]
    internal static void Init()
    {
        if (Environment.GetEnvironmentVariable("SIDEDECK_HOME") is not { Length: > 0 })
            ConfigStore.Dir = Path.Combine(Path.GetTempPath(), "SideDeck.Tests-" + Environment.ProcessId);
        Dir = ConfigStore.Dir;
        // Лог установки (по умолчанию %ProgramData%\SideDeck\setup.log) — всегда во временную папку.
        SetupLog.Dir = Path.Combine(Path.GetTempPath(), "SideDeck.Tests-setup-" + Environment.ProcessId);
    }
}

/// <summary>«Телефон» второго экрана: читает вызов ПК {nonce} и отвечает {id, proof} — как VideoClient.kt.</summary>
static class TestPhone
{
    public static async Task HelloAsync(NetworkStream net, string token)
    {
        var line = new List<byte>();
        var b = new byte[1];
        using (var t = new CancellationTokenSource(10_000))
            while (await net.ReadAsync(b, t.Token) == 1 && b[0] != '\n') line.Add(b[0]);
        var nonce = (string)JsonNode.Parse(Encoding.UTF8.GetString(line.ToArray()))!["nonce"]!;
        var hello = $"{{\"id\":\"{DeviceAuth.TokenId(token)}\",\"proof\":\"{DeviceAuth.Proof(token, nonce)}\"}}\n";
        await net.WriteAsync(Encoding.UTF8.GetBytes(hello));
    }
}

/// <summary>
/// Второй экран целиком, но без телефона: ScreenStreamer на свободном порту, «телефон» — TcpClient на 127.0.0.1.
/// Зеркалим основной монитор (ScreenMonitor = его номер), виртуальный монитор не трогаем (ScreenAutoToggle=false).
/// </summary>
public class ScreenStreamerTests(ITestOutputHelper output)
{
    [Fact]
    [Trait("Category", "Gpu")]
    public async Task LoopbackStreamsH264()
    {
        const string token = "test-token-loopback";
        var monitors = MonitorPicker.Enumerate();
        var primaryIdx = monitors.ToList().FindIndex(m => m.Primary);
        Assert.True(primaryIdx >= 0, "нет основного монитора");

        // Свободный порт: занимаем 0 → система даёт свободный, сразу отпускаем. ScreenStreamer слушает cfg.Port + 2.
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        var cfg = new AppConfig
        {
            Port = port - 2,
            AllowWifi = false,           // только 127.0.0.1 — никакого окна брандмауэра
            ScreenAutoToggle = false,    // виртуальный монитор не подключаем/не отключаем
            ScreenMonitor = primaryIdx,  // режим «зеркало» основного монитора
            ScreenEncoder = "auto",
            ScreenFps = 30,
            Devices = { [token] = "тест" },
        };

        var stopped = new TaskCompletionSource();
        using var streamer = new ScreenStreamer(cfg);
        streamer.Stopped += () => stopped.TrySetResult();
        streamer.Start();

        using (var client = new TcpClient())
        {
            await client.ConnectAsync(IPAddress.Loopback, streamer.Port);
            var net = client.GetStream();
            await TestPhone.HelloAsync(net, token);

            // Ответ — одна строка JSON, сразу за ней поток H.264.
            var buf = new MemoryStream();
            var chunk = new byte[64 * 1024];
            int nl = -1;
            using (var t = new CancellationTokenSource(10_000))
            {
                while (nl < 0)
                {
                    var n = await net.ReadAsync(chunk, t.Token);
                    Assert.True(n > 0, "соединение закрыто до ответа");
                    buf.Write(chunk, 0, n);
                    nl = Array.IndexOf(buf.GetBuffer(), (byte)'\n', 0, (int)buf.Length);
                }
            }
            var all = buf.ToArray();
            var header = Encoding.UTF8.GetString(all, 0, nl);
            output.WriteLine("Ответ: " + header);
            var json = JsonNode.Parse(header)!.AsObject();
            Assert.True((bool)json["ok"]!, "ok=false: " + (string?)json["msg"]);
            Assert.True((int)json["w"]! > 0 && (int)json["h"]! > 0, "нет размера видео");

            // ≥ 2 с потока.
            var stream = new MemoryStream();
            stream.Write(all, nl + 1, all.Length - nl - 1);
            var sw = Stopwatch.StartNew();
            using (var t = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
            {
                try
                {
                    int n;
                    while ((n = await net.ReadAsync(chunk, t.Token)) > 0) stream.Write(chunk, 0, n);
                }
                catch (OperationCanceledException) { }
            }
            var data = stream.ToArray();
            var auds = CountAud(data);
            output.WriteLine($"За {sw.Elapsed.TotalSeconds:F1} с: {data.Length} байт ({data.Length / sw.Elapsed.TotalSeconds / 1024:F0} КБ/с), AUD (кадров): {auds}");

            Assert.True(data.Length > 0, "поток пуст");
            // Начало потока — SPS (NAL 7): первый NAL после ответа.
            Assert.True(FirstNalType(data) == 7, $"поток начинается не с SPS (NAL {FirstNalType(data)})");
            Assert.True(H264Stream.HasNal(data, 7));
            Assert.True(auds >= 2, $"мало кадров: {auds}");
        } // телефон «ушёл» — закрыли соединение

        // Сеанс должен закончиться сам и чисто (Stopped, лог «остановлен»).
        var done = await Task.WhenAny(stopped.Task, Task.Delay(8000));
        Assert.True(done == stopped.Task, "сеанс не остановился за 8 с после закрытия соединения");

        var log = File.Exists(Path.Combine(TestHome.Dir, "sidedeck.log"))
            ? File.ReadAllLines(Path.Combine(TestHome.Dir, "sidedeck.log")) : [];
        var encLine = log.LastOrDefault(l => l.Contains("Второй экран: монитор"));
        output.WriteLine("Лог: " + encLine);
        Assert.NotNull(encLine);
        Assert.Contains("кодировщик", encLine);
        // Ошибок сеанса (catch с e.Message) быть не должно.
        Assert.DoesNotContain(log, l => l.Contains("Второй экран: ошибка"));
    }

    /// <summary>
    /// Телефон ушёл, пока конвейера нет (монитор пропал, ждём его): сеанс должен закончиться сразу,
    /// зритель — сняться со счёта (иначе виртуальный монитор так и останется подключён).
    /// </summary>
    [Fact]
    [Trait("Category", "Gpu")]
    public async Task PhoneLeavesWhileWaitingForMonitor()
    {
        const string token = "test-token-wait";
        var primaryIdx = MonitorPicker.Enumerate().ToList().FindIndex(m => m.Primary);
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var cfg = new AppConfig
        {
            Port = port - 2, AllowWifi = false, ScreenAutoToggle = false,
            ScreenMonitor = primaryIdx, ScreenFps = 30, Devices = { [token] = "тест" },
        };
        var stopped = new TaskCompletionSource();
        using var streamer = new ScreenStreamer(cfg);
        streamer.Stopped += () => stopped.TrySetResult();
        streamer.Start();

        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, streamer.Port);
        var net = client.GetStream();
        await TestPhone.HelloAsync(net, token);
        var b = new byte[1];
        using (var t = new CancellationTokenSource(10_000))
            while (await net.ReadAsync(b, t.Token) == 1 && b[0] != '\n') { } // ответ-заголовок
        Assert.Equal(1, streamer.Viewers);

        // «Монитор пропал»: номер монитора, которого нет, и остановка текущего конвейера.
        cfg.ScreenMonitor = 99;
        var sw0 = Stopwatch.StartNew();
        while (streamer.CurrentPipeline is null && sw0.ElapsedMilliseconds < 3000) await Task.Delay(20);
        streamer.CurrentPipeline!.Dispose();
        await Task.Delay(1200); // перезапуск через 0,5 с → монитора нет → сеанс ждёт

        Assert.False(stopped.Task.IsCompleted, "сеанс закончился раньше, чем ушёл телефон");
        Assert.Null(streamer.CurrentPipeline); // конвейера нет — сеанс ждёт монитор
        var sw = Stopwatch.StartNew();
        client.Dispose(); // телефон ушёл
        var done = await Task.WhenAny(stopped.Task, Task.Delay(3000));
        output.WriteLine($"Сеанс закончился через {sw.ElapsedMilliseconds} мс");
        Assert.True(done == stopped.Task, "сеанс не завершился за 3 с после ухода телефона");
        // Счётчик уменьшается в том же finally сразу после Stopped — даём ему мгновение.
        for (int i = 0; i < 50 && streamer.Viewers != 0; i++) await Task.Delay(10);
        Assert.Equal(0, streamer.Viewers);
    }

    static int CountAud(byte[] d)
    {
        int count = 0;
        for (int i = 0; i + 5 <= d.Length; i++)
            if (d[i] == 0 && d[i + 1] == 0 && d[i + 2] == 0 && d[i + 3] == 1 && (d[i + 4] & 0x1F) == 9) count++;
        return count;
    }

    static int FirstNalType(byte[] d)
    {
        for (int i = 0; i + 3 < d.Length; i++)
            if (d[i] == 0 && d[i + 1] == 0 && d[i + 2] == 1) return d[i + 3] & 0x1F;
        return -1;
    }
}
