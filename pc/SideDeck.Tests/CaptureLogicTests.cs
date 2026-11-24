using System.Drawing;
using SideDeck.Pc;
using Xunit;

namespace SideDeck.Tests;

public class H264StreamTests
{
    [Fact]
    public void AvccConvertsToAnnexB()
    {
        // Два блока: длина 2 (0x65,0xAA) и длина 1 (0x41) -> каждая длина заменяется на 00 00 00 01.
        var avcc = new byte[] { 0, 0, 0, 2, 0x65, 0xAA, 0, 0, 0, 1, 0x41 };
        Assert.Equal(new byte[] { 0, 0, 0, 1, 0x65, 0xAA, 0, 0, 0, 1, 0x41 }, H264Stream.AvccToAnnexB(avcc, 4));
    }

    [Theory]
    [InlineData(0)] [InlineData(5)]
    public void AvccRejectsBadLengthSize(int size) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => H264Stream.AvccToAnnexB(new byte[] { 0, 0, 0, 1, 0x41 }, size));

    [Fact]
    public void AvccTruncatedDoesNotHang()
    {
        // Второй блок заявляет длину 9, а байт осталось 1 — берём только первый, без падения и зависания.
        var avcc = new byte[] { 0, 0, 0, 1, 0x41, 0, 0, 0, 9, 0x42 };
        Assert.Equal(new byte[] { 0, 0, 0, 1, 0x41 }, H264Stream.AvccToAnnexB(avcc, 4));
        Assert.Empty(H264Stream.AvccToAnnexB(new byte[] { 0, 0 }, 4)); // даже поле длины не поместилось
    }

    [Fact]
    public void DetectsAnnexB()
    {
        Assert.True(H264Stream.IsAnnexB(new byte[] { 0, 0, 0, 1, 0x67 }));
        Assert.True(H264Stream.IsAnnexB(new byte[] { 0, 0, 1, 0x67 }));
        Assert.False(H264Stream.IsAnnexB(new byte[] { 0, 0, 0, 2, 0x65, 0 })); // это AVCC с длиной 2
    }

    static readonly byte[] Header = { 0, 0, 0, 1, 0x67, 9, 0, 0, 0, 1, 0x68, 8 };

    [Fact]
    public void KeyFrameWithoutSpsGetsHeaders()
    {
        var idr = new byte[] { 0, 0, 0, 1, 0x65, 1 };
        var r = H264Stream.EnsureHeaders(idr, Header, true);
        Assert.Equal(Header.Concat(idr).ToArray(), r);
        Assert.True(H264Stream.HasNal(r, 7));
        Assert.True(H264Stream.HasNal(r, 8));
    }

    [Fact]
    public void KeyFrameWithSpsUnchanged()
    {
        var frame = Header.Concat(new byte[] { 0, 0, 0, 1, 0x65, 1 }).ToArray();
        Assert.Equal(frame, H264Stream.EnsureHeaders(frame, Header, true));
    }

    [Fact]
    public void NonKeyUnchanged()
    {
        var p = new byte[] { 0, 0, 0, 1, 0x41, 2 };
        Assert.Equal(p, H264Stream.EnsureHeaders(p, Header, false));
    }

    [Fact] public void AudBytes() => Assert.Equal(new byte[] { 0, 0, 0, 1, 0x09, 0xF0 }, H264Stream.Aud);
}

public class FramePacerTests
{
    static TimeSpan Ms(double ms) => TimeSpan.FromMilliseconds(ms);

    [Fact]
    public void PacerChangesOnlyNew()
    {
        var p = new FramePacer(PacingMode.Changes, 60);
        Assert.True(p.ShouldEncode(Ms(0), true));
        Assert.False(p.ShouldEncode(Ms(20), false));  // нового кадра нет
        Assert.True(p.ShouldEncode(Ms(20), true));
        Assert.False(p.ShouldEncode(Ms(25), true));   // с прошлого прошло 5 мс < 16,7 мс
    }

    [Fact]
    public void PacerKeepsRateLimitedFrame()
    {
        var p = new FramePacer(PacingMode.Changes, 60);
        Assert.True(p.ShouldEncode(Ms(0), true));
        Assert.False(p.ShouldEncode(Ms(5), true));   // новый кадр, но рано — запоминаем
        Assert.True(p.ShouldEncode(Ms(17), false));  // интервал прошёл — кодируем отложенный кадр
        Assert.False(p.ShouldEncode(Ms(34), false)); // больше ничего не ждёт
    }

    [Fact]
    public void PacerRepeatOnceAfterIdle()
    {
        var p = new FramePacer(PacingMode.RepeatOnce, 60);
        Assert.True(p.ShouldEncode(Ms(0), true));
        Assert.False(p.ShouldEncode(Ms(50), false));
        Assert.True(p.ShouldEncode(Ms(110), false));  // 100 мс тишины -> один повтор
        Assert.False(p.ShouldEncode(Ms(300), false)); // больше повторов нет
    }

    [Fact]
    public void PacerConstant()
    {
        var p = new FramePacer(PacingMode.Constant, 60);
        Assert.True(p.ShouldEncode(Ms(0), false));
        Assert.False(p.ShouldEncode(Ms(10), false));
        Assert.True(p.ShouldEncode(Ms(17), false));   // без новых кадров, просто тик
    }
}

public class MonitorPickerTests
{
    static MonitorInfo M(string name, bool primary) => new(name, new Rectangle(0, 0, 100, 100), primary, IntPtr.Zero);
    static readonly MonitorInfo Main = M(@"\\.\DISPLAY1", true);
    static readonly MonitorInfo Second = M(@"\\.\DISPLAY2", false);
    static readonly MonitorInfo Virt = M(@"\\.\DISPLAY6", false);

    [Fact] public void PickerUsesVirtualByName() => Assert.Same(Virt, MonitorPicker.Pick(new[] { Main, Second, Virt }, @"\\.\DISPLAY6", null));
    [Theory]
    [InlineData(null)]
    [InlineData("missing")]
    public void AutomaticExtendRequiresVirtualMonitor(string? name) =>
        Assert.Null(MonitorPicker.Pick(new[] { Main, Second }, name, null));

    [Fact] public void ExplicitSecondaryIsAllowed() => Assert.Same(Second, MonitorPicker.Pick(new[] { Main, Second }, null, 1));
    [Fact] public void PickerManualIndexAllowsPrimary() => Assert.Same(Main, MonitorPicker.Pick(new[] { Main, Second }, @"\\.\DISPLAY2", 0));
    [Fact] public void PickerNoSecondReturnsNull() => Assert.Null(MonitorPicker.Pick(new[] { Main }, null, null));

    // «Дублировать»: всегда основной монитор, номер из настроек и виртуальный не важны.
    [Fact]
    public void MirrorPicksPrimary() =>
        Assert.Same(Main, MonitorPicker.Pick(new[] { Second, Virt, Main }, @"\\.\DISPLAY6", 1, ScreenMode.Mirror));

    [Fact]
    public void MirrorWithoutPrimaryReturnsNull() =>
        Assert.Null(MonitorPicker.Pick(new[] { Second, Virt }, @"\\.\DISPLAY6", null, ScreenMode.Mirror));

    // Тот же список мониторов, но режим «Расширить» — снова виртуальный по имени.
    [Fact]
    public void ModeSwitchPicksVirtual()
    {
        var list = new[] { Main, Second, Virt };
        Assert.Same(Main, MonitorPicker.Pick(list, @"\\.\DISPLAY6", null, ScreenMode.Mirror));
        Assert.Same(Virt, MonitorPicker.Pick(list, @"\\.\DISPLAY6", null, ScreenMode.Extend));
    }
}

public class ScreenFitTests
{
    [Theory]
    [InlineData(2560, 1440, 2340, 1080, 1920, 1080)] // 16:9 в 19.5:9 — упираемся в высоту
    [InlineData(1920, 1080, 2340, 1080, 1920, 1080)] // уже влезает — не растягиваем
    [InlineData(2560, 1440, 1080, 2340, 1080, 606)]  // телефон «стоя»: упираемся в ширину, 607.5 → 606 (чётное)
    [InlineData(1921, 1081, 4000, 4000, 1920, 1080)] // нечётный исходник — округляем вниз до чётного
    public void FitInside(int sw, int sh, int pw, int ph, int ew, int eh)
    {
        var r = ScreenStreamer.FitInside(new Size(sw, sh), new Size(pw, ph));
        Assert.Equal(new Size(ew, eh), r);
        Assert.True(r.Width % 2 == 0 && r.Height % 2 == 0, $"нечётный размер {r}");
        Assert.True(r.Width <= sw && r.Height <= sh, $"больше исходника: {r}");
        Assert.True(r.Width <= pw && r.Height <= ph, $"не влезает в телефон: {r}");
    }

    [Fact]
    public void FitInsideWithoutPhoneKeepsSource() =>
        Assert.Equal(new Size(2560, 1440), ScreenStreamer.FitInside(new Size(2560, 1440), null));

    [Theory]
    [InlineData("{\"token\":\"t\"}", ScreenMode.Extend, 0, 0)]                                   // старый телефон
    [InlineData("{\"token\":\"t\",\"mode\":\"extend\",\"vw\":2340,\"vh\":1080}", ScreenMode.Extend, 2340, 1080)]
    [InlineData("{\"token\":\"t\",\"mode\":\"mirror\",\"vw\":2340,\"vh\":1080}", ScreenMode.Mirror, 2340, 1080)]
    [InlineData("{\"token\":\"t\",\"mode\":\"mirror\"}", ScreenMode.Mirror, 0, 0)]             // без размера — без масштаба
    [InlineData("{\"token\":\"t\",\"mode\":\"what\",\"vw\":-5,\"vh\":\"x\"}", ScreenMode.Extend, 0, 0)] // мусор
    [InlineData("{\"token\":\"t\",\"mode\":\"mirror\",\"vw\":100,\"vh\":50}", ScreenMode.Mirror, 0, 0)]   // слишком мелко — как без размера — по-старому
    public void ParsesHello(string json, ScreenMode mode, int vw, int vh)
    {
        var (m, phone) = ScreenStreamer.ParseHello((System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(json)!);
        Assert.Equal(mode, m);
        Assert.Equal(vw == 0 ? null : new Size(vw, vh), phone);
    }
}

public class ScreenConfigTests
{
    [Fact]
    public void PacingFromLegacyConfig()
    {
        // По умолчанию — «изменения + один повтор» (RepeatOnce): страховка для кодировщиков, которые держат
        // последний кадр до прихода следующего (Intel/NVIDIA не проверены). Явно "changes" — только изменения.
        Assert.Equal(PacingMode.RepeatOnce, new AppConfig().EffectivePacing());
        Assert.Equal(PacingMode.RepeatOnce, new AppConfig { ScreenPacing = null }.EffectivePacing());
        Assert.Equal(PacingMode.Changes, new AppConfig { ScreenPacing = "changes" }.EffectivePacing());
        Assert.Equal(PacingMode.Changes, new AppConfig { ScreenPacing = "CHANGES" }.EffectivePacing());
        // Старая настройка ScreenOnlyChanges больше ни на что не влияет.
        Assert.Equal(PacingMode.RepeatOnce, new AppConfig { ScreenOnlyChanges = true }.EffectivePacing());
        Assert.Equal(PacingMode.RepeatOnce, new AppConfig { ScreenPacing = "repeat" }.EffectivePacing());
        Assert.Equal(PacingMode.Constant, new AppConfig { ScreenPacing = "constant" }.EffectivePacing());
        // Незнакомое значение — как по умолчанию.
        Assert.Equal(PacingMode.RepeatOnce, new AppConfig { ScreenPacing = "что-то" }.EffectivePacing());
    }

    [Fact]
    public void LegacyFfmpegEncoderMapsToAuto()
    {
        // Старый config.json с ScreenEncoder="ffmpeg" читается, а кодировщик выбирается как auto.
        Assert.Equal(EncoderKind.Auto, new AppConfig { ScreenEncoder = "ffmpeg" }.EffectiveEncoder());
        Assert.Equal(EncoderKind.Auto, new AppConfig { ScreenEncoder = "что-то" }.EffectiveEncoder());
        Assert.Equal(EncoderKind.Auto, new AppConfig().EffectiveEncoder());
        Assert.Equal(EncoderKind.Software, new AppConfig { ScreenEncoder = "software" }.EffectiveEncoder());
        Assert.Equal(EncoderKind.Software, new AppConfig { ScreenEncoder = "SOFTWARE" }.EffectiveEncoder());
    }

    [Fact]
    public void NewFieldsRoundTrip()
    {
        var cfg = new AppConfig { ScreenEncoder = "software", ScreenMonitor = 2, ScreenPacing = "repeat", ScreenLowGpuPriority = false };
        var back = System.Text.Json.JsonSerializer.Deserialize<AppConfig>(
            System.Text.Json.JsonSerializer.Serialize(cfg, ConfigStore.Options), ConfigStore.Options)!;
        Assert.Equal("software", back.ScreenEncoder);
        Assert.Equal(2, back.ScreenMonitor);
        Assert.Equal("repeat", back.ScreenPacing);
        Assert.False(back.ScreenLowGpuPriority);
    }
}

public class H264EncoderLogicTests
{
    [Fact]
    public void RemoveAudDropsOnlyAudNals()
    {
        // AUD (09 F0) + SPS (67 ..) + IDR с коротким стартовым кодом (00 00 01 65 ..)
        var input = new byte[] { 0, 0, 0, 1, 0x09, 0xF0, 0, 0, 0, 1, 0x67, 0x42, 0, 0, 1, 0x65, 0x88 };
        Assert.Equal(new byte[] { 0, 0, 0, 1, 0x67, 0x42, 0, 0, 1, 0x65, 0x88 }, H264Encoder.RemoveAud(input));
    }

    [Fact]
    public void RemoveAudWithoutAudReturnsSameArray()
    {
        var input = new byte[] { 0, 0, 0, 1, 0x41, 0x9A };
        Assert.Same(input, H264Encoder.RemoveAud(input));
    }

    [Fact]
    public void SequenceHeaderAnnexBIsKept()
    {
        var blob = new byte[] { 0, 0, 0, 1, 0x67, 0x42, 0, 0, 0, 1, 0x68, 0xCE };
        Assert.Equal(blob, H264Encoder.SequenceHeaderToAnnexB(blob));
    }

    [Fact]
    public void SequenceHeaderAvcCIsConverted()
    {
        // avcC: версия 1, профиль/совместимость/уровень, 0xFF (длина полей 4), 0xE1 (1 SPS),
        // длина 2 + SPS (67 42), 1 PPS, длина 2 + PPS (68 CE).
        var avcc = new byte[] { 1, 0x42, 0xC0, 0x1F, 0xFF, 0xE1, 0, 2, 0x67, 0x42, 1, 0, 2, 0x68, 0xCE };
        Assert.Equal(new byte[] { 0, 0, 0, 1, 0x67, 0x42, 0, 0, 0, 1, 0x68, 0xCE }, H264Encoder.SequenceHeaderToAnnexB(avcc));
    }
}

public class StallWatchTests
{
    // Таймаут 2 с, пауза больше 2 с между вызовами Encode — отсчёт заново (как в H264Encoder).
    static StallWatch Create() => new(2000, 2000);

    [Fact]
    public void LongPauseWithHeldFrameIsNotAFailure()
    {
        var w = Create();
        w.Call(0);
        w.Progress(0);            // кадр принят, кодировщик держит его до следующего входа
        // Статичный экран: Encode не зовут 60 с. Первый вызов после паузы не обслужен (кадр всё ещё у MFT).
        w.Call(60_000);
        Assert.False(w.ShouldFail(60_016));
        w.Call(60_033);
        Assert.False(w.ShouldFail(60_049));
    }

    [Fact]
    public void ContinuousUnservedCallsFor2500msFail()
    {
        var w = Create();
        w.Call(0);
        w.Progress(0);
        bool failed = false;
        // 60 к/с без перерывов, кодировщик ничего не принимает и не выдаёт.
        for (long t = 16; t <= 2500; t += 16)
        {
            w.Call(t);
            if (w.ShouldFail(t)) { failed = true; Assert.True(t > 2000, $"слишком рано: {t} мс"); break; }
        }
        Assert.True(failed);
    }

    [Fact]
    public void ProgressRestartsTheClock()
    {
        var w = Create();
        for (long t = 0; t <= 1900; t += 16) w.Call(t);
        w.Progress(1900);         // выход пришёл
        for (long t = 1916; t <= 3800; t += 16) { w.Call(t); Assert.False(w.ShouldFail(t)); }
    }

    [Fact]
    public void CallsJustUnderTheGapKeepCounting()
    {
        // Вызовы раз в 1,5 с (меньше паузы сброса) без прогресса — это не пауза, отказ после 2 с.
        var w = Create();
        w.Call(0);
        w.Call(1500);
        Assert.False(w.ShouldFail(1500));
        w.Call(3000);
        Assert.True(w.ShouldFail(3000));
    }
}

/// <summary>Очередь кадров на отправку: ограничена, при переполнении выбрасывает P-кадры до ключевого.</summary>
public class FrameQueueTests
{
    static byte[] F(byte id) => new[] { id };

    static List<byte> Drain(FrameQueue q)
    {
        var list = new List<byte>();
        while (q.TryTake(out var f)) list.Add(f.Data[0]);
        return list;
    }

    [Fact]
    public void StartsWaitingForKeyFrame()
    {
        // Телефону поток без SPS/IDR в начале бесполезен — P-кадры до первого ключевого не берём.
        var q = new FrameQueue(4);
        q.Add(F(1), key: false);
        q.Add(F(2), key: true);
        q.Add(F(3), key: false);
        Assert.Equal(new byte[] { 2, 3 }, Drain(q));
    }

    [Fact]
    public void OverflowDropsUntilKeyAndAsksForKey()
    {
        var q = new FrameQueue(2);
        Assert.False(q.Add(F(1), key: true));
        Assert.False(q.Add(F(2), key: false));
        Assert.True(q.Add(F(3), key: false));   // места нет → выброшен, просим ключевой
        Assert.False(q.Add(F(4), key: false));  // ждём ключевой — тоже выброшен (второй раз не просим)
        Assert.Equal(new byte[] { 1, 2 }, Drain(q));
        Assert.False(q.Add(F(5), key: false));  // место есть, но ключевого ещё не было — выброшен
        Assert.False(q.Add(F(6), key: true));
        Assert.False(q.Add(F(7), key: false));
        Assert.Equal(new byte[] { 6, 7 }, Drain(q));
        Assert.Equal(3, q.Dropped);
    }

    [Fact]
    public void KeyFrameOnFullQueueReplacesOldFrames()
    {
        var q = new FrameQueue(2);
        q.Add(F(1), key: true);
        q.Add(F(2), key: false);
        Assert.False(q.Add(F(3), key: true)); // ключевой важнее старых кадров — они уже не нужны
        Assert.Equal(new byte[] { 3 }, Drain(q));
    }

    [Fact]
    public void ClearWaitsForNextKey()
    {
        var q = new FrameQueue(4);
        q.Add(F(1), key: true);
        q.Clear();
        q.Add(F(2), key: false); // хвост старого кодировщика — выброшен
        q.Add(F(3), key: true);
        Assert.Equal(new byte[] { 3 }, Drain(q));
    }

    [Fact]
    public void RejectsOldGenerationAfterClear()
    {
        // Поздний выход старого кодировщика (поколение 4) после пересоздания (поколение 5) — не берём,
        // даже ключевой: он может быть старого размера.
        var q = new FrameQueue(4);
        q.Add(F(1), key: true, generation: 4);
        q.Clear(5);
        Assert.False(q.Add(F(2), key: true, generation: 4));
        q.Add(F(3), key: true, generation: 5);
        q.Add(F(4), key: false, generation: 4);
        Assert.True(q.TryTake(out var first));
        Assert.Equal((byte)3, first.Data[0]);
        Assert.Equal(5, first.Generation);
        Assert.False(q.TryTake(out _));
        q.Clear(3); // поколение не откатывается назад
        Assert.False(q.Add(F(5), key: true, generation: 4));
    }

    [Fact]
    public async Task TakeAsyncWaitsAndCancels()
    {
        var q = new FrameQueue(4);
        var take = q.TakeAsync(CancellationToken.None).AsTask();
        Assert.False(take.IsCompleted);
        q.Add(F(9), key: true);
        Assert.Equal(9, (await take.WaitAsync(TimeSpan.FromSeconds(1))).Data[0]);

        using var cts = new CancellationTokenSource();
        var waiting = q.TakeAsync(cts.Token).AsTask();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
    }
}
