using System.Drawing;
using System.Runtime.InteropServices;
using SideDeck.Pc;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Xunit;
using Xunit.Abstractions;

namespace SideDeck.Tests;

/// <summary>
/// Тесты на настоящей видеокарте и настоящем рабочем столе (нужен вход в Windows, не служба).
/// Запуск только их: dotnet test pc/SideDeck.Tests --filter Category=Gpu
/// </summary>
public class CaptureGpuTests(ITestOutputHelper output)
{
    [Fact]
    [Trait("Category", "Gpu")]
    public void CapturesPrimaryMonitor()
    {
        // SideDeck.exe объявлен PerMonitorV2 (app.manifest) и видит мониторы в настоящих пикселях,
        // а процесс тестов — нет: при масштабе 125% Windows «подменила» бы 2560×1440 на 2048×1152.
        // Включаем тот же режим для потока теста, чтобы размеры совпадали с тем, что отдаёт WGC.
        var oldDpi = SetThreadDpiAwarenessContext(DpiPerMonitorAwareV2);
        MonitorInfo primary;
        try { primary = MonitorPicker.Enumerate().Single(m => m.Primary); }
        finally { SetThreadDpiAwarenessContext(oldDpi); }

        using var device = D3D.CreateDeviceForMonitor(primary.Handle, lowGpuPriority: true);
        using var capture = WgcCapture.Start(device, primary.Handle, 60);

        // Первый кадр WGC присылает сразу после старта (даже на статичном экране) — ждём до 2 с.
        using var arrived = new ManualResetEventSlim();
        capture.FrameArrived += () => arrived.Set();
        // Кадр мог прийти ещё до подписки — тогда флаг «новый» уже стоит.
        Assert.True(capture.HasNewFrame || arrived.Wait(TimeSpan.FromSeconds(2)), "за 2 с не пришло ни одного кадра");

        Assert.Equal(primary.Bounds.Size, capture.Size);
        output.WriteLine($"Монитор {primary.DeviceName} {capture.Size}; без рамки: {capture.BorderRemoved}, MinUpdateInterval: {capture.MinUpdateIntervalSet}");

        // Своя текстура того же размера, куда копируется «последний кадр».
        using var target = device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)capture.Size.Width,
            Height = (uint)capture.Size.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource,
        });
        // (HasNewFrame после копирования не проверяем: на живых обоях следующий кадр может прийти сразу.)
        Assert.True(capture.TryGetLatest(target));
    }

    // ===== Конвертер NV12 + кодировщик H.264 (Media Foundation) =====

    [Fact]
    [Trait("Category", "Gpu")]
    public void HardwareEncoderProducesStream()
    {
        var outputs = EncodeColors(EncoderKind.Auto, 1280, 720, frames: 10, out var name, out var hw, out _);
        output.WriteLine($"Кодировщик: {name}, аппаратный: {hw}, выходов: {outputs.Count}; {Report}");
        AssertStream(outputs);
        Assert.True(hw, $"на этом ПК ожидался аппаратный кодировщик, а выбран «{name}»");
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void SoftwareEncoderProducesStream()
    {
        var outputs = EncodeColors(EncoderKind.Software, 1280, 720, frames: 10, out var name, out var hw, out _);
        output.WriteLine($"Кодировщик: {name}, аппаратный: {hw}, выходов: {outputs.Count}; {Report}");
        AssertStream(outputs);
        Assert.False(hw);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void OddSizeIsRoundedToEven()
    {
        var outputs = EncodeColors(EncoderKind.Auto, 1366, 767, frames: 3, out _, out _, out var size);
        Assert.Equal(new Size(1366, 766), size);
        Assert.NotEmpty(outputs);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void ForceKeyGivesHeadersAgain()
    {
        using var device = CreateTestDevice();
        using var enc = H264Encoder.Create(device, 1280, 720, 60, 10, EncoderKind.Auto);
        using var conv = new Nv12Converter(device, enc.Width, enc.Height);
        using var bgra = CreateBgra(device, enc.Width, enc.Height);
        var outputs = new System.Collections.Concurrent.ConcurrentQueue<(byte[] data, bool key)>();
        enc.Output += (d, k) => outputs.Enqueue((d, k));

        long t = 0;
        for (int i = 0; i < 10; i++) EncodeOne(device, conv, enc, bgra, i, ref t, forceKey: false);
        Assert.True(WaitFor(() => outputs.Count >= 1, 3000), "нет выхода после 10 кадров");
        Thread.Sleep(300); // даём досыпаться всем выходам первых 10 кадров
        int before = outputs.Count;

        // Принудительный ключевой кадр + ещё несколько обычных (кодировщику может понадобиться «толчок»).
        EncodeOne(device, conv, enc, bgra, 10, ref t, forceKey: true);
        for (int i = 11; i < 16; i++) EncodeOne(device, conv, enc, bgra, i, ref t, forceKey: false);
        Assert.True(WaitFor(() => outputs.Skip(before).Any(o => o.key), 3000), "после forceKey не пришёл ключевой кадр");

        var key = outputs.Skip(before).First(o => o.key).data;
        output.WriteLine($"{enc.Name}: выходов до forceKey {before}, ключевой кадр {key.Length} байт, SPS/PPS дописано {enc.HeadersPrepended}");
        Assert.True(H264Stream.HasNal(key, 7), "в ключевом кадре нет SPS");
        Assert.True(H264Stream.HasNal(key, 8), "в ключевом кадре нет PPS");
    }

    [Theory]
    [Trait("Category", "Gpu")]
    [InlineData(EncoderKind.Auto, (int)Vortice.MediaFoundation.MediaEventTypes.Error, unchecked((int)0x887A0005))]        // MEError, DXGI_ERROR_DEVICE_REMOVED
    [InlineData(EncoderKind.Auto, (int)Vortice.MediaFoundation.MediaEventTypes.TransformHaveOutput, unchecked((int)0x80004005))] // «есть выход», но Status = E_FAIL
    [InlineData(EncoderKind.Software, (int)Vortice.MediaFoundation.MediaEventTypes.Error, unchecked((int)0x80004005))]
    public void ErrorEventMarksEncoderFailed(EncoderKind kind, int eventType, int status)
    {
        using var device = CreateTestDevice();
        using var enc = H264Encoder.Create(device, 1280, 720, 60, 10, kind);
        using var conv = new Nv12Converter(device, enc.Width, enc.Height);
        using var bgra = CreateBgra(device, enc.Width, enc.Height);
        string? reason = null;
        using var failed = new ManualResetEventSlim();
        enc.Failed += r => { reason = r; failed.Set(); };
        int outputs = 0;
        enc.Output += (_, _) => Interlocked.Increment(ref outputs);

        long t = 0;
        for (int i = 0; i < 3; i++) EncodeOne(device, conv, enc, bgra, i, ref t, forceKey: i == 0);
        Assert.False(enc.HasFailed);

        // Имитируем событие асинхронного MFT (так же его обработал бы поток событий).
        Assert.False(enc.HandleEvent((Vortice.MediaFoundation.MediaEventTypes)eventType, status));
        Assert.True(failed.Wait(1000), "событие Failed не пришло");
        Assert.True(enc.HasFailed);
        output.WriteLine($"{enc.Name}: Failed: {reason}");

        // После отказа Encode не бросает и не ждёт.
        Thread.Sleep(100);
        int before = Volatile.Read(ref outputs);
        var nv12 = conv.Convert(bgra);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 20; i++) enc.Encode(nv12, t += 166_666, forceKey: i == 0);
        Assert.True(sw.ElapsedMilliseconds < 20, $"Encode после отказа занял {sw.ElapsedMilliseconds} мс");
        Thread.Sleep(200);
        Assert.Equal(before, Volatile.Read(ref outputs)); // новых кадров нет
    }

    /// <summary>Кодирует frames кадров сплошного цвета (цвет меняется от кадра к кадру), ждёт выходы.</summary>
    static List<(byte[] data, bool key)> EncodeColors(EncoderKind kind, int width, int height, int frames,
                                                      out string name, out bool hardware, out Size size)
    {
        using var device = CreateTestDevice();
        using var enc = H264Encoder.Create(device, width, height, 60, 10, kind);
        name = enc.Name; hardware = enc.IsHardware; size = new Size(enc.Width, enc.Height);
        Report = $"{enc.SettingsReport}";
        using var conv = new Nv12Converter(device, enc.Width, enc.Height);
        using var bgra = CreateBgra(device, enc.Width, enc.Height);
        var outputs = new System.Collections.Concurrent.ConcurrentQueue<(byte[] data, bool key)>();
        enc.Output += (d, k) => outputs.Enqueue((d, k));

        long t = 0;
        for (int i = 0; i < frames; i++) EncodeOne(device, conv, enc, bgra, i, ref t, forceKey: i == 0);
        WaitFor(() => outputs.Count >= 1, 3000);
        Thread.Sleep(200); // остальные выходы (могут прийти из потока событий кодировщика)
        Report += $" | SPS/PPS дописано: {enc.HeadersPrepended}, AUD убрано: {enc.AudsRemoved}, ключевых: {outputs.Count(o => o.key)}";
        return outputs.ToList();
    }

    internal static void EncodeOne(ID3D11Device device, Nv12Converter conv, H264Encoder enc, ID3D11Texture2D bgra,
                          int i, ref long time, bool forceKey)
    {
        // Сплошной цвет: «очищаем» текстуру нужным цветом через render target view.
        using (var rtv = device.CreateRenderTargetView(bgra))
            device.ImmediateContext.ClearRenderTargetView(rtv, new Vortice.Mathematics.Color4((i * 37 % 255) / 255f, (i * 91 % 255) / 255f, (i * 53 % 255) / 255f, 1f));
        var nv12 = conv.Convert(bgra);
        enc.Encode(nv12, time, forceKey);
        time += 10_000_000 / 60;
        Thread.Sleep(16); // как настоящий конвейер на 60 к/с
    }

    [ThreadStatic] static string? Report;

    static void AssertStream(List<(byte[] data, bool key)> outputs)
    {
        Assert.NotEmpty(outputs);
        var first = outputs[0];
        Assert.True(first.key, "первый выход должен быть ключевым кадром");
        Assert.True(H264Stream.IsAnnexB(first.data), "выход не в формате Annex-B");
        Assert.True(H264Stream.HasNal(first.data, 7), "нет SPS (NAL 7)");
        Assert.True(H264Stream.HasNal(first.data, 8), "нет PPS (NAL 8)");
        Assert.True(H264Stream.HasNal(first.data, 5), "нет IDR (NAL 5)");
        Assert.False(H264Stream.HasNal(first.data, 9), "AUD добавляет конвейер, не кодировщик");
        // Ключевой кадр раз в 2 с (GOP) — за 10 кадров остальные должны быть обычными (P-кадрами).
        Assert.Contains(outputs.Skip(1), o => !o.key);
    }

    internal static ID3D11Device CreateTestDevice()
    {
        var primary = MonitorPicker.Enumerate().Single(m => m.Primary);
        return D3D.CreateDeviceForMonitor(primary.Handle, lowGpuPriority: true);
    }

    internal static ID3D11Texture2D CreateBgra(ID3D11Device device, int width, int height) =>
        device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget,
        });

    internal static bool WaitFor(Func<bool> condition, int timeoutMs)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) return false;
            Thread.Sleep(10);
        }
        return true;
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void ConvertsLatestFrameInPlace()
    {
        // Конвейер конвертирует «последний кадр» WGC прямо на месте (TryProcessLatest), без копии в свою текстуру.
        // Раньше «последний кадр» был только ShaderResource — и драйвер AMD отказывал видеопроцессору (E_INVALIDARG).
        using var device = CreateTestDevice();
        var primary = MonitorPicker.Enumerate().Single(m => m.Primary);
        using var capture = WgcCapture.Start(device, primary.Handle, 30);
        Assert.True(WaitFor(() => capture.HasNewFrame, 2000), "за 2 с не пришло ни одного кадра");
        using var conv = new Nv12Converter(device, capture.Size.Width, capture.Size.Height);
        using var enc = H264Encoder.Create(device, capture.Size.Width, capture.Size.Height, 30, 10, EncoderKind.Auto);
        using var target = device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)conv.Width, Height = (uint)conv.Height, MipLevels = 1, ArraySize = 1, Format = Format.NV12,
            SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default, BindFlags = BindFlags.RenderTarget,
        });

        Assert.True(capture.TryProcessLatest(latest => conv.Convert(latest)));          // в свою NV12-текстуру
        Assert.True(capture.TryProcessLatest(latest => conv.Convert(latest, target)));  // в чужую (как в текстуру кодировщика)
        Assert.Throws<ArgumentException>(() => conv.Convert(target, CreateBgra(device, 64, 64))); // не NV12 и не тот размер

        // Прямо в свободную текстуру кодировщика: подан ли кадр (аппаратный ещё может не попросить его — тогда false).
        bool any = false;
        for (int i = 0; i < 5 && !any; i++)
            any = enc.EncodeWith(slot => capture.TryProcessLatest(l => conv.Convert(l, slot)), i * 333_333L, forceKey: i == 0);
        Assert.True(any, "EncodeWith ни разу не подал кадр");
        Assert.False(enc.HasFailed);
    }

    // ===== Конвейер ScreenPipeline: захват → темп → NV12 → H.264 → sink =====

    /// <summary>Что получил sink: копии кусков по порядку (кадр, AUD, кадр, AUD…).</summary>
    internal sealed class Recorder
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<byte[]> Chunks = new();
        public Func<int, Exception?>? FailOnCall; // номер вызова (с 1) → исключение, которое бросить
        int _calls;

        public ValueTask Sink(ReadOnlyMemory<byte> data)
        {
            int n = Interlocked.Increment(ref _calls);
            if (FailOnCall?.Invoke(n) is { } e) throw e;
            Chunks.Enqueue(data.ToArray());
            return ValueTask.CompletedTask;
        }

        public int Frames => Chunks.Count(c => !c.AsSpan().SequenceEqual(H264Stream.Aud));
    }

    internal static PipelineOptions PrimaryOptions(PacingMode pacing, int fps = 30, EncoderKind encoder = EncoderKind.Auto)
    {
        var primary = MonitorPicker.Enumerate().Single(m => m.Primary);
        return new PipelineOptions(primary, fps, 10, encoder, pacing, LowGpuPriority: true);
    }

    [Theory]
    [Trait("Category", "Gpu")]
    [InlineData(EncoderKind.Auto)]
    [InlineData(EncoderKind.Software)]
    public void StreamsHeadersAndAud(EncoderKind kind)
    {
        var rec = new Recorder();
        using var p = ScreenPipeline.Start(PrimaryOptions(PacingMode.Constant, 30, kind), rec.Sink);
        Thread.Sleep(2000);
        var chunks = rec.Chunks.ToArray();
        long bytes = chunks.Sum(c => (long)c.Length);
        output.WriteLine($"{p.EncoderName} {p.VideoSize}: кусков {chunks.Length}, кадров {chunks.Length / 2}, " +
                         $"{chunks.Length / 2 / 2.0:F1} к/с, {bytes / 2.0 / 1024:F0} КБ/с; {p.Stats}");

        Assert.False(p.Completion.IsCompleted, $"конвейер остановился: {p.StopReason}");
        Assert.True(chunks.Length >= 2, "нет ни одного кадра");
        Assert.True(H264Stream.HasNal(chunks[0], 7), "первый кусок не начинается с SPS");
        Assert.True(H264Stream.HasNal(chunks[0], 8), "в первом куске нет PPS");
        // Чётные куски — кадры, нечётные — AUD сразу после своего кадра (последний кадр мог ещё не получить свой AUD).
        for (int i = 0; i < chunks.Length; i++)
        {
            bool isAud = chunks[i].AsSpan().SequenceEqual(H264Stream.Aud);
            Assert.True(isAud == (i % 2 == 1), $"кусок {i}: {(isAud ? "лишний AUD" : "кадр без AUD перед ним")}");
        }
        Assert.True(chunks.Length / 2 >= 30, $"за 2 с при 30 к/с всего {chunks.Length / 2} кадров");
    }

    /// <summary>
    /// «Дублировать»: видеопроцессор уменьшает кадр монитора прямо при переводе в NV12, кодировщик
    /// создаётся на уменьшенном размере. 1280×720 меньше любого разумного основного монитора.
    /// </summary>
    [Fact]
    [Trait("Category", "Gpu")]
    public void OutputSizeScalesVideo()
    {
        var rec = new Recorder();
        var o = PrimaryOptions(PacingMode.Constant, 30) with { OutputSize = new Size(1280, 720) };
        using var p = ScreenPipeline.Start(o, rec.Sink);
        Thread.Sleep(1500);
        var chunks = rec.Chunks.ToArray();
        output.WriteLine($"{p.EncoderName}: монитор {o.Monitor.Bounds.Size} → видео {p.VideoSize}, кадров {rec.Frames}; {p.Stats}");

        Assert.False(p.Completion.IsCompleted, $"конвейер остановился: {p.StopReason}");
        Assert.Equal(new Size(1280, 720), p.VideoSize);
        Assert.True(chunks.Length >= 2 && H264Stream.HasNal(chunks[0], 7), "поток не начинается с SPS");
        Assert.True(rec.Frames >= 20, $"за 1,5 с при 30 к/с всего {rec.Frames} кадров");
    }

    [Fact]
    [Trait("Category", "Gpu")]
    [Trait("Needs", "QuietScreen")] // зависит от тишины на основном мониторе (живые обои, видео — провалят тест)
    public void ChangesModeIsQuietOnStaticTexture()
    {
        var rec = new Recorder();
        using var p = ScreenPipeline.Start(PrimaryOptions(PacingMode.Changes, 60), rec.Sink);
        Thread.Sleep(1000);
        output.WriteLine($"{p.EncoderName}: за 1 с в режиме Changes кадров {rec.Frames}");
        Assert.True(rec.Frames >= 1, "даже стартового кадра нет");
        Assert.True(rec.Frames <= 5, $"на неизменном экране {rec.Frames} кадров за 1 с");
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void RecreateEmitsNewHeaders()
    {
        var rec = new Recorder();
        using var p = ScreenPipeline.Start(PrimaryOptions(PacingMode.Constant, 30), rec.Sink);
        Thread.Sleep(500);
        Assert.True(rec.Frames >= 1, "до Recreate нет кадров");

        p.Recreate();
        int mark = rec.Chunks.Count;
        Assert.True(WaitFor(() => rec.Chunks.Count > mark, 3000), "после Recreate нет выхода");
        var next = rec.Chunks.Skip(mark).First();
        Assert.True(H264Stream.HasNal(next, 7) && H264Stream.HasNal(next, 8), "первый выход после Recreate без SPS/PPS");
        Assert.True(H264Stream.HasNal(next, 5), "первый выход после Recreate не ключевой (нет IDR)");
        Assert.False(p.Completion.IsCompleted, $"конвейер остановился: {p.StopReason}");
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void CaptureClosedCompletesQuietly()
    {
        var rec = new Recorder();
        var p = ScreenPipeline.Start(PrimaryOptions(PacingMode.Constant, 30), rec.Sink);
        Thread.Sleep(300);
        p.OnCaptureClosed(); // так же его вызывает WGC, когда монитор пропадает
        Assert.True(p.Completion.Wait(1000), "Completion не завершился за 1 с");
        Assert.True(p.Completion.IsCompletedSuccessfully);
        Assert.False(string.IsNullOrEmpty(p.StopReason));
        output.WriteLine($"StopReason: {p.StopReason}");
        p.Dispose();
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void SinkFailureStopsPipeline()
    {
        var rec = new Recorder { FailOnCall = n => n == 3 ? new IOException("сокет закрыт") : null };
        var p = ScreenPipeline.Start(PrimaryOptions(PacingMode.Constant, 30), rec.Sink);
        Assert.True(p.Completion.Wait(3000), "Completion не завершился после ошибки sink"); // старт + 2 кадра
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.True(p.Completion.IsCompletedSuccessfully);
        Assert.Contains("сокет закрыт", p.StopReason);
        output.WriteLine($"StopReason: {p.StopReason}");
        p.Dispose();
        p.Dispose(); // повторный — без исключений
        Assert.True(sw.ElapsedMilliseconds < 1000);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void SinkFailureCompletesWithinOneSecond()
    {
        // Отдельно меряем время от ошибки sink до Completion (требование ≤ 1 с).
        long failedAt = 0;
        var rec = new Recorder
        {
            FailOnCall = n =>
            {
                if (n != 3) return null;
                Interlocked.Exchange(ref failedAt, Environment.TickCount64);
                return new IOException("сокет закрыт");
            },
        };
        using var p = ScreenPipeline.Start(PrimaryOptions(PacingMode.Constant, 30), rec.Sink);
        Assert.True(p.Completion.Wait(3000));
        long took = Environment.TickCount64 - Interlocked.Read(ref failedAt);
        output.WriteLine($"от ошибки sink до Completion: {took} мс");
        Assert.True(took <= 1000, $"Completion через {took} мс после ошибки sink");
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void NoSinkCallsAfterCompletion()
    {
        // Медленный sink (300 мс на кусок) и Dispose посреди записи кадра: начатая пара «кадр + AUD»
        // дописывается до Completion, а после Completion sink больше не вызывается ни разу —
        // иначе старый кадр вклинился бы в поток нового конвейера на том же сокете.
        ScreenPipeline? p = null;
        int callsAfterCompletion = 0;
        var chunks = new System.Collections.Concurrent.ConcurrentQueue<byte[]>();
        using var writing = new ManualResetEventSlim();
        async ValueTask Sink(ReadOnlyMemory<byte> data)
        {
            if (Volatile.Read(ref p)?.Completion.IsCompleted == true) Interlocked.Increment(ref callsAfterCompletion);
            chunks.Enqueue(data.ToArray());
            writing.Set();
            await Task.Delay(300);
        }

        Volatile.Write(ref p, ScreenPipeline.Start(PrimaryOptions(PacingMode.Constant, 30), Sink));
        Assert.True(writing.Wait(3000), "sink ни разу не вызван");
        p!.Dispose(); // первый кадр ещё пишется (300 мс)
        Assert.True(p.Completion.IsCompleted, "после Dispose Completion не завершён");
        int atCompletion = chunks.Count;
        Thread.Sleep(1000);

        output.WriteLine($"кусков к Completion: {atCompletion}, через 1 с: {chunks.Count}");
        Assert.Equal(atCompletion, chunks.Count);
        Assert.Equal(0, Volatile.Read(ref callsAfterCompletion));
        Assert.True(atCompletion % 2 == 0, "пара «кадр + AUD» разорвана");
        Assert.Equal(H264Stream.Aud, chunks.Last());
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void DisposeFromSinkDoesNotDeadlock()
    {
        ScreenPipeline? p = null;
        long disposeMs = -1;
        ValueTask Sink(ReadOnlyMemory<byte> data)
        {
            var self = Volatile.Read(ref p);
            if (self != null && Interlocked.Read(ref disposeMs) < 0)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                self.Dispose(); // как ScreenStreamer, решивший остановиться прямо при отправке
                Interlocked.Exchange(ref disposeMs, sw.ElapsedMilliseconds);
            }
            return ValueTask.CompletedTask;
        }

        Volatile.Write(ref p, ScreenPipeline.Start(PrimaryOptions(PacingMode.Constant, 30), Sink));
        Assert.True(p!.Completion.Wait(3000), "Completion не завершился после Dispose из sink");
        output.WriteLine($"Dispose из sink занял {Interlocked.Read(ref disposeMs)} мс");
        Assert.InRange(Interlocked.Read(ref disposeMs), 0, 200); // не ждал поток кодирования
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void EncoderFailureRecreatesThenStopsWhenRepeated()
    {
        var rec = new Recorder();
        using var p = ScreenPipeline.Start(PrimaryOptions(PacingMode.Constant, 30), rec.Sink);
        Thread.Sleep(300);

        // Отказ №1: конвейер сам пересоздаёт кодировщик и продолжает слать кадры.
        var first = p.CurrentEncoder!;
        first.Fail("тест: отказ 1");
        Assert.True(WaitFor(() => p.CurrentEncoder != null && !ReferenceEquals(p.CurrentEncoder, first), 3000), "кодировщик не пересоздан");
        int mark = rec.Chunks.Count;
        Assert.True(WaitFor(() => rec.Chunks.Count > mark + 2, 3000), "после пересоздания нет кадров");
        Assert.False(p.Completion.IsCompleted);

        // Отказы №2 и №3 подряд (за 10 с) — конвейер сдаётся и завершается с причиной.
        var prev = p.CurrentEncoder!;
        for (int i = 2; i <= 3; i++)
        {
            prev.Fail($"тест: отказ {i}");
            // Ждём новый кодировщик (во время пересоздания CurrentEncoder ненадолго null) или остановку.
            var old = prev;
            WaitFor(() => p.Completion.IsCompleted || (p.CurrentEncoder is { } e && !ReferenceEquals(e, old)), 3000);
            if (p.Completion.IsCompleted) break;
            prev = p.CurrentEncoder!;
        }
        Assert.True(p.Completion.Wait(3000), "после 3 отказов за 10 с конвейер не остановился");
        Assert.Contains("отказ 3", p.StopReason);
        output.WriteLine($"StopReason: {p.StopReason}");
    }

    static readonly IntPtr DpiPerMonitorAwareV2 = new(-4); // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2

    [DllImport("user32.dll")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
}
