using System.Drawing;
using System.Net;
using System.Net.Sockets;
using System.Text;
using SideDeck.Pc;
using Xunit;
using Xunit.Abstractions;
using static SideDeck.Tests.CaptureGpuTests;

namespace SideDeck.Tests;

/// <summary>
/// Логика «когда переходить на программный кодировщик» — без видеокарты.
/// Правило: 2 остановки конвейера подряд по вине аппаратного кодировщика → дальше в этом процессе
/// только программный.
/// </summary>
public class EncoderFallbackTests
{
    [Fact]
    public void TwoEncoderStopsSwitchToSoftware()
    {
        var f = new HardwareEncoderFallback();
        Assert.False(f.UseSoftware);
        Assert.False(f.RecordStop(PipelineStopKind.Encoder, wasHardware: true, framesSent: 100));
        Assert.False(f.UseSoftware);
        Assert.True(f.RecordStop(PipelineStopKind.Encoder, wasHardware: true, framesSent: 50)); // переключились именно сейчас
        Assert.True(f.UseSoftware);
        // Дальше «переключились» больше не сообщается (лог — один раз), а решение не отменяется.
        Assert.False(f.RecordStop(PipelineStopKind.Encoder, wasHardware: true, framesSent: 0));
        Assert.False(f.RecordStop(PipelineStopKind.Capture, wasHardware: false, framesSent: 10));
        Assert.True(f.UseSoftware);
    }

    [Fact]
    public void HardwarePipelineWithZeroFramesCountsAsEncoderFault()
    {
        // Конвейер с аппаратным кодировщиком ни разу ничего не отправил и остановился «непонятно почему».
        var f = new HardwareEncoderFallback();
        f.RecordStop(PipelineStopKind.Other, wasHardware: true, framesSent: 0);
        Assert.True(f.RecordStop(PipelineStopKind.Gpu, wasHardware: true, framesSent: 0));
        Assert.True(f.UseSoftware);
    }

    [Fact]
    public void HealthyStopResetsTheStreak()
    {
        var f = new HardwareEncoderFallback();
        f.RecordStop(PipelineStopKind.Encoder, wasHardware: true, framesSent: 100);
        // Между отказами кодировщика конвейер нормально поработал и остановился по другой причине — счёт заново.
        f.RecordStop(PipelineStopKind.Capture, wasHardware: true, framesSent: 500);
        Assert.False(f.RecordStop(PipelineStopKind.Encoder, wasHardware: true, framesSent: 100));
        Assert.False(f.UseSoftware);
    }

    [Theory]
    [InlineData(PipelineStopKind.Sink)]
    [InlineData(PipelineStopKind.Disposed)]
    [InlineData(PipelineStopKind.SizeChanged)]
    [InlineData(PipelineStopKind.Capture)]
    public void NonEncoderStopsNeverCount(PipelineStopKind kind)
    {
        // Телефон ушёл, сеанс закрыт, монитор сменил размер / пропал — кодировщик не виноват, даже без кадров.
        var f = new HardwareEncoderFallback();
        for (int i = 0; i < 5; i++) f.RecordStop(kind, wasHardware: true, framesSent: 0);
        Assert.False(f.UseSoftware);
    }

    [Fact]
    public void SoftwareStopsDoNotCount()
    {
        var f = new HardwareEncoderFallback();
        for (int i = 0; i < 5; i++) f.RecordStop(PipelineStopKind.Encoder, wasHardware: false, framesSent: 0);
        Assert.False(f.UseSoftware);
    }

    [Fact]
    public void NullKindIsIgnored()
    {
        var f = new HardwareEncoderFallback();
        f.RecordStop(PipelineStopKind.Encoder, wasHardware: true, framesSent: 1);
        f.RecordStop(null, wasHardware: true, framesSent: 0); // конвейер ещё работает — не считается
        Assert.True(f.RecordStop(PipelineStopKind.Encoder, wasHardware: true, framesSent: 1));
    }
}

/// <summary>Решения ScreenStreamer «закончить сеанс, чтобы телефон переподключился» — без видеокарты.</summary>
public class SessionEndLogicTests
{
    [Fact]
    public void SizeChangeEndsSession() => Assert.True(ScreenStreamer.MustEndSession(PipelineStopKind.SizeChanged));

    [Theory]
    [InlineData(PipelineStopKind.Encoder)]
    [InlineData(PipelineStopKind.Capture)]
    [InlineData(PipelineStopKind.Gpu)]
    [InlineData(PipelineStopKind.Other)]
    public void OtherStopsRestartInsideSession(PipelineStopKind kind) => Assert.False(ScreenStreamer.MustEndSession(kind));

    [Fact]
    public void RestartWithOtherSizeEndsSession()
    {
        // Заголовок {w,h} телефон получил один раз; новый конвейер другого размера — только через переподключение.
        Assert.True(ScreenStreamer.SizeDiffers(new Size(2340, 1080), new Size(1170, 540)));
        Assert.False(ScreenStreamer.SizeDiffers(new Size(2340, 1080), new Size(2340, 1080)));
    }
}

/// <summary>Исправления финального ревью на настоящей видеокарте.</summary>
public class CaptureFixGpuTests(ITestOutputHelper output)
{
    static string[] LogLines() =>
        File.Exists(Path.Combine(TestHome.Dir, "sidedeck.log")) ? File.ReadAllLines(Path.Combine(TestHome.Dir, "sidedeck.log")) : [];

    /// <summary>
    /// ProcessInput отказывает каждый раз (имитация): кодировщик должен сам признать отказ (Failed) не позже
    /// ~30 попыток подряд, а строк лога про ProcessInput — единицы, а не по строке на кадр.
    /// </summary>
    [Theory]
    [Trait("Category", "Gpu")]
    [InlineData(EncoderKind.Auto)]
    [InlineData(EncoderKind.Software)]
    public void PersistentProcessInputErrorsBecomeFailed(EncoderKind kind)
    {
        var marker = "тест-инъекция-" + Guid.NewGuid().ToString("N")[..8];
        using var device = CreateTestDevice();
        using var enc = H264Encoder.Create(device, 640, 360, 60, 5, kind);
        using var conv = new Nv12Converter(device, enc.Width, enc.Height);
        using var bgra = CreateBgra(device, enc.Width, enc.Height);
        using var failed = new ManualResetEventSlim();
        string? reason = null;
        enc.Failed += r => { reason = r; failed.Set(); };

        long t = 0;
        EncodeOne(device, conv, enc, bgra, 0, ref t, forceKey: true); // сначала один нормальный кадр
        enc.InjectProcessInputError = new InvalidOperationException(marker);

        int calls = 0;
        while (!enc.HasFailed && calls < 60) { EncodeOne(device, conv, enc, bgra, calls + 1, ref t, forceKey: false); calls++; }
        Assert.True(failed.Wait(1000), $"после {calls} отказов ProcessInput событие Failed не пришло");
        output.WriteLine($"{enc.Name}: Failed после {calls} вызовов: {reason}");
        Assert.InRange(calls, 1, 31);

        int lines = LogLines().Count(l => l.Contains(marker));
        output.WriteLine($"строк лога с ошибкой ProcessInput: {lines}");
        Assert.InRange(lines, 1, 3); // первая ошибка серии + строка отказа, а не 30 строк
    }

    /// <summary>MF_E_TRANSFORM_STREAM_CHANGE без конца (имитация): не больше 3 повторов, потом отказ, а не вечный цикл.</summary>
    [Fact]
    [Trait("Category", "Gpu")]
    public void EndlessStreamChangeFailsEncoder()
    {
        using var device = CreateTestDevice();
        using var enc = H264Encoder.Create(device, 640, 360, 60, 5, EncoderKind.Software);
        using var conv = new Nv12Converter(device, enc.Width, enc.Height);
        using var bgra = CreateBgra(device, enc.Width, enc.Height);
        using var failed = new ManualResetEventSlim();
        string? reason = null;
        enc.Failed += r => { reason = r; failed.Set(); };

        enc.InjectEndlessStreamChange = true;
        long t = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        EncodeOne(device, conv, enc, bgra, 0, ref t, forceKey: true);
        Assert.True(failed.Wait(1000), "бесконечная смена типа не привела к отказу");
        output.WriteLine($"отказ за {sw.ElapsedMilliseconds} мс: {reason}");
        Assert.Contains("смена", reason);
        Assert.Equal(3, enc.StreamChangeRetries);
    }

    /// <summary>Захват 5 раз подряд не смог принять/скопировать кадр → событие Error (один раз).</summary>
    [Fact]
    [Trait("Category", "Gpu")]
    public void RepeatedCaptureErrorsRaiseErrorOnce()
    {
        using var device = CreateTestDevice();
        var primary = MonitorPicker.Enumerate().Single(m => m.Primary);
        using var capture = WgcCapture.Start(device, primary.Handle, 30);
        int errors = 0;
        capture.Error += _ => Interlocked.Increment(ref errors);

        capture.InjectFailures(4, new InvalidOperationException("тест: сбой захвата"));
        Assert.Equal(0, Volatile.Read(ref errors)); // 4 подряд — ещё не повод
        // Ещё 11 подряд: серия дошла до 5 (даже если между пачками успел прийти настоящий кадр и сбросил
        // счёт, 5 наберётся внутри этой пачки) — событие ровно одно на серию.
        capture.InjectFailures(11, new InvalidOperationException("тест: сбой захвата"));
        Assert.Equal(1, Volatile.Read(ref errors));
    }

    /// <summary>Ошибка захвата (событие Error) → конвейер пересоздаёт захват и продолжает работать.</summary>
    [Fact]
    [Trait("Category", "Gpu")]
    public void CaptureErrorRecreatesCapture()
    {
        var rec = new Recorder();
        using var p = ScreenPipeline.Start(PrimaryOptions(PacingMode.Constant, 30), rec.Sink);
        Assert.True(WaitFor(() => rec.Frames >= 1, 3000), "нет кадров");
        var first = p.CurrentCapture!;
        first.InjectFailures(WgcCapture.ErrorsBeforeEvent, new InvalidOperationException("тест: сбой захвата"));
        Assert.True(WaitFor(() => p.CurrentCapture is { } c && !ReferenceEquals(c, first), 3000), "захват не пересоздан");
        int mark = rec.Frames;
        Assert.True(WaitFor(() => rec.Frames > mark, 3000), "после пересоздания нет кадров");
        Assert.False(p.Completion.IsCompleted, $"конвейер остановился: {p.StopReason}");
    }

    /// <summary>
    /// Видеокарта «потеряна» на неподвижном экране (режим Changes — D3D-вызовов нет): конвейер сам проверяет
    /// DeviceRemovedReason раз в секунду и останавливается с видом Gpu.
    /// </summary>
    [Fact]
    [Trait("Category", "Gpu")]
    public void LostGpuIsNoticedWithoutFrames()
    {
        var rec = new Recorder();
        using var p = ScreenPipeline.Start(PrimaryOptions(PacingMode.Changes, 30), rec.Sink);
        Thread.Sleep(300);
        p.InjectDeviceRemovedReason = unchecked((int)0x887A0005); // DXGI_ERROR_DEVICE_REMOVED
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.True(p.Completion.Wait(2500), "потерю видеокарты не заметили за 2,5 с");
        output.WriteLine($"остановка через {sw.ElapsedMilliseconds} мс: {p.StopReason}");
        Assert.Equal(PipelineStopKind.Gpu, p.StopKind);
    }

    /// <summary>Монитор сменил размер → конвейер не пересоздаётся молча, а останавливается с видом SizeChanged.</summary>
    [Fact]
    [Trait("Category", "Gpu")]
    public void SizeChangeStopsPipeline()
    {
        var rec = new Recorder();
        using var p = ScreenPipeline.Start(PrimaryOptions(PacingMode.Constant, 30), rec.Sink);
        Assert.True(WaitFor(() => rec.Frames >= 1, 3000), "нет кадров");
        p.SimulateSizeChange();
        Assert.True(p.Completion.Wait(2000), "после смены размера конвейер не остановился");
        output.WriteLine($"StopReason: {p.StopReason}");
        Assert.Equal(PipelineStopKind.SizeChanged, p.StopKind);
    }

    /// <summary>
    /// Смена размера посреди сеанса: ScreenStreamer закрывает соединение (телефон переподключится и получит
    /// новый {w,h} и область касаний), а не продолжает слать видео другого размера.
    /// </summary>
    [Fact]
    [Trait("Category", "Gpu")]
    public async Task SizeChangeEndsStreamerSession()
    {
        const string token = "test-token-resize";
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

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, streamer.Port);
        var net = client.GetStream();
        await TestPhone.HelloAsync(net, token);
        var b = new byte[64 * 1024];
        using (var t = new CancellationTokenSource(10_000))
        {
            var one = new byte[1];
            while (await net.ReadAsync(one, t.Token) == 1 && one[0] != '\n') { } // заголовок
        }
        var sw0 = System.Diagnostics.Stopwatch.StartNew();
        while (streamer.CurrentPipeline is null && sw0.ElapsedMilliseconds < 3000) await Task.Delay(20);
        streamer.CurrentPipeline!.SimulateSizeChange();

        // Сервер должен закрыть соединение: чтение вернёт 0 (или ошибку), а не поток без конца.
        var sw = System.Diagnostics.Stopwatch.StartNew();
        bool closed = false;
        using (var t = new CancellationTokenSource(5000))
        {
            try { while (await net.ReadAsync(b, t.Token) > 0) { } closed = true; }
            catch (IOException) { closed = true; }
            catch (OperationCanceledException) { }
        }
        output.WriteLine($"соединение закрыто через {sw.ElapsedMilliseconds} мс");
        Assert.True(closed, "после смены размера сервер не закрыл соединение за 5 с");
        var done = await Task.WhenAny(stopped.Task, Task.Delay(3000));
        Assert.True(done == stopped.Task, "сеанс не завершился");
        Assert.Contains(LogLines(), l => l.Contains("размер видео изменился"));
    }
}
