using NAudio.Wave;
using SideDeck.Pc;
using Xunit;

namespace SideDeck.Tests;

/// <summary>Фальшивый источник звука: настоящих устройств тесты не открывают.</summary>
sealed class FakeSource : ILoopbackSource
{
    public event Action<float[], float[], int>? Samples;
    public event Action<Exception?>? Stopped;
    public bool Started, Disposed;
    public int Pid; // для какого процесса создан источник
    public void Start() => Started = true;
    public void Dispose() => Disposed = true;
    public void Push(float[] mono, int sr = 48000) => Samples?.Invoke(mono, mono, sr);
    public void PushStereo(float[] l, float[] r, int sr = 48000) => Samples?.Invoke(l, r, sr);
    public void Fail() => Stopped?.Invoke(new InvalidOperationException("устройство пропало"));
}

public class AudioSpectrumTests
{
    static float[] Sine(double hz, int n, int sr = 48000, double amp = 1.0)
    {
        var s = new float[n];
        for (int i = 0; i < n; i++) s[i] = (float)(amp * Math.Sin(2 * Math.PI * hz * i / sr));
        return s;
    }

    [Fact]
    public void SineLandsInRightBand()
    {
        var b = AudioSpectrum.Bands(Sine(1000, 2048), 48000);
        var edges = AudioSpectrum.Edges(40, 40, 16000);
        int expected = Enumerable.Range(0, 40).First(i => edges[i] <= 1000 && 1000 < edges[i + 1]);
        int max = Array.IndexOf(b, b.Max());
        Assert.Equal(expected, max);
        Assert.True(b[max] > 200, $"значение {b[max]}");
        foreach (var far in new[] { max - 3, max + 3 })
            Assert.True(b[far] < b[max] - 60, $"полоса {far}: {b[far]}");
    }

    [Fact]
    public void SilenceIsZero() =>
        Assert.All(AudioSpectrum.Bands(new float[2048], 48000), v => Assert.Equal(0, v));

    [Fact]
    public void BandsAreLogSpaced()
    {
        var e = AudioSpectrum.Edges(40, 40, 16000);
        Assert.Equal(41, e.Length);
        Assert.Equal(40, e[0], 3);
        Assert.Equal(16000, e[^1], 3);
        // Отношение соседних границ одинаково — шкала логарифмическая.
        Assert.Equal(e[1] / e[0], e[40] / e[39], 6);
    }

    [Fact]
    public void FftFindsSineBin()
    {
        var re = Sine(48000.0 * 10 / 64, 64); // ровно 10-й отсчёт частоты из 64
        var im = new float[64];
        Fft.Forward(re, im);
        var mag = Enumerable.Range(0, 32).Select(i => Math.Sqrt(re[i] * re[i] + im[i] * im[i])).ToArray();
        Assert.Equal(10, Array.IndexOf(mag, mag.Max()));
        Assert.Equal(32, mag[10], 2); // амплитуда 1 × N/2
    }

    /// <summary>Часы, которыми тест управляет сам, и счётчик созданных источников.</summary>
    sealed class Rig
    {
        public long Now;
        public readonly List<FakeSource> Sources = new();
        public readonly List<SpecFrame> Frames = new();   // все кадры
        public readonly List<byte[]> Published = new();   // только b (полосы) из кадров
        public readonly AudioSpectrum Spec;
        public readonly HashSet<int> Broken = new(); // для этих процессов фабрика падает
        public int Attempts;                          // сколько раз фабрику звали (в т.ч. неудачно)
        public Rig(int? target = 1)
        {
            Spec = new AudioSpectrum(pid =>
                {
                    Attempts++;
                    if (Broken.Contains(pid)) throw new InvalidOperationException("процесс недоступен");
                    var s = new FakeSource { Pid = pid }; Sources.Add(s); return s;
                },
                f => { Frames.Add(f); if (f.B != null) Published.Add(f.B); }, () => Now, autoTimer: false, deviceWatcher: null);
            Spec.SetTarget(target); // до SetListening — только запоминает процесс, захват не открывает
            Assert.Empty(Sources);
        }
    }

    [Fact]
    public void NoTargetNoCapture()
    {
        var r = new Rig(target: null);
        r.Spec.SetListening(true);
        r.Now += 5000; r.Spec.Tick(); r.Now += 5000; r.Spec.Tick();
        Assert.Equal(0, r.Attempts);  // плеер не найден — звук не захватываем
        Assert.Empty(r.Published);    // и ничего не шлём: линия уже ровная
    }

    [Fact]
    public void RetargetsOnPlayerChange()
    {
        var r = new Rig();
        r.Spec.SetListening(true);
        Assert.Single(r.Sources);
        Assert.Equal(1, r.Sources[0].Pid);
        r.Spec.SetTarget(1);          // тот же процесс — ничего не пересоздаём
        Assert.Single(r.Sources);
        r.Now += 100;                 // смена плеера не ждёт 2 с — это не отказ
        r.Spec.SetTarget(2);
        Assert.Equal(2, r.Sources.Count);
        Assert.True(r.Sources[0].Disposed);
        Assert.Equal(2, r.Sources[1].Pid);
        Assert.True(r.Sources[1].Started);
        r.Sources[0].Push(Sine(1000, 2048)); // звук старого источника — мимо
        r.Spec.Tick();
        Assert.Empty(r.Published);
    }

    [Fact]
    public void PlayerGoneStopsCapture()
    {
        var r = new Rig();
        r.Spec.SetListening(true);
        r.Sources[0].Push(Sine(1000, 2048));
        r.Spec.Tick();
        Assert.True(r.Published[^1].Max() > 200);

        r.Spec.SetTarget(null);
        Assert.True(r.Sources[0].Disposed);
        int guard = 0;
        while (r.Published[^1].Any(v => v != 0) && guard++ < 100) { r.Now += 33; r.Spec.Tick(); }
        Assert.All(r.Published[^1], v => Assert.Equal(0, v)); // линия ушла в ноль
        int count = r.Published.Count;
        r.Now += 5000; r.Spec.Tick(); r.Now += 33; r.Spec.Tick();
        Assert.Equal(count, r.Published.Count);               // дальше молчим
        Assert.Single(r.Sources);                             // и захват не перезапускаем
    }

    [Fact]
    public void RetargetFailureRetriesAtMostEvery2s()
    {
        var r = new Rig();
        r.Broken.Add(3);
        r.Spec.SetListening(true);
        r.Now = 10_000;
        r.Spec.SetTarget(3);          // первая попытка — сразу, падает
        Assert.Equal(2, r.Attempts);
        r.Now += 1000; r.Spec.Tick();
        Assert.Equal(2, r.Attempts);  // рано
        r.Now += 1100; r.Spec.Tick();
        Assert.Equal(3, r.Attempts);  // 2,1 с — повтор
        r.Broken.Clear();
        r.Now += 2100; r.Spec.Tick();
        Assert.Equal(3, r.Sources[^1].Pid);
        Assert.True(r.Sources[^1].Started);
    }

    [Fact]
    public void StopsWhenNoListeners()
    {
        var r = new Rig();
        r.Spec.SetListening(true);
        var src = r.Sources[0];
        Assert.True(src.Started);
        src.Push(Sine(1000, 2048));
        r.Spec.Tick();
        Assert.Single(r.Published);
        Assert.Equal(40, r.Published[0].Length);

        r.Spec.SetListening(false);
        Assert.True(src.Disposed);
        r.Now += 100;
        src.Push(Sine(1000, 2048)); // запоздалый звук от уже закрытого источника не должен ничего слать
        r.Spec.Tick();
        Assert.Single(r.Published);
    }

    [Fact]
    public void RestartsOnDeviceChange()
    {
        var r = new Rig();
        r.Now = 10_000;
        r.Spec.SetListening(true);
        r.Now += 500;
        r.Sources[0].Fail();      // устройство пропало через 0,5 с после старта
        r.Spec.Tick();
        Assert.Single(r.Sources);  // рано: не чаще раза в 2 с
        r.Now += 1000;             // 1,5 с с запуска
        r.Spec.Tick();
        Assert.Single(r.Sources);
        r.Now += 600;              // 2,1 с
        r.Spec.Tick();
        Assert.Equal(2, r.Sources.Count);
        Assert.True(r.Sources[0].Disposed);
        Assert.True(r.Sources[1].Started);
    }

    [Fact]
    public void RestartsOnFactoryFailure()
    {
        var r = new Rig();
        r.Spec.SetListening(true);
        r.Now += 5000;
        r.Spec.RequestRestart(); // сменилось устройство по умолчанию
        r.Spec.Tick();           // с прошлого запуска прошло больше 2 с — сразу
        Assert.Equal(2, r.Sources.Count);
    }

    [Fact]
    public void SilenceDecaysThenStopsSending()
    {
        var r = new Rig();
        r.Spec.SetListening(true);
        r.Sources[0].Push(Sine(1000, 2048));
        r.Spec.Tick();
        var loud = r.Published[^1].Max();
        Assert.True(loud > 200);

        r.Now += 150; r.Spec.Tick();             // пока меньше 200 мс — звук ещё «живой»
        Assert.Equal(2, r.Published.Count);
        r.Now += 100;                            // 250 мс тишины
        r.Spec.Tick();
        Assert.Equal((byte)(loud * 0.7), r.Published[^1].Max()); // ×0,7 за тик
        int guard = 0;
        while (r.Published[^1].Any(v => v != 0) && guard++ < 100) { r.Now += 33; r.Spec.Tick(); }
        Assert.All(r.Published[^1], v => Assert.Equal(0, v));
        int count = r.Published.Count;
        r.Now += 33; r.Spec.Tick(); r.Now += 33; r.Spec.Tick();
        Assert.Equal(count, r.Published.Count);  // нули отправлены один раз, дальше молчим

        r.Sources[0].Push(Sine(1000, 2048));      // звук вернулся
        r.Now += 33; r.Spec.Tick();
        Assert.Equal(count + 1, r.Published.Count);
        Assert.True(r.Published[^1].Max() > 200);
    }

    [Fact] public void AnalyzerOff_OnlyMono() {
        var r = new Rig(); r.Spec.SetListening(true); r.Sources[0].Push(Sine(1000, 2048)); r.Spec.Tick();
        var f = r.Frames.Last(); Assert.Null(f.Stereo); Assert.Null(f.Loud); Assert.Null(f.Tempo);
    }
    [Fact] public void LeftOnly_RightBandsEmpty_MonoUnchanged() {
        var r = new Rig(); r.Spec.SetListening(true); r.Spec.SetAnalyzer(true);
        var s = Sine(1000, 2048); r.Sources[0].PushStereo(s, new float[2048]); r.Spec.Tick();
        var f = r.Frames.Last();
        Assert.True(f.Stereo!.L.Max() > 200); Assert.All(f.Stereo.R, v => Assert.Equal(0, v));
        Assert.Equal(AudioSpectrum.Bands(s.Select(v => v / 2).ToArray(), 48000), f.B); // b — среднее каналов, как раньше
        Assert.Equal(-1f, f.Stereo.Balance, 2);
    }
    [Fact] public void Peak_And_Clip_PerTick() {
        var r = new Rig(); r.Spec.SetListening(true); r.Spec.SetAnalyzer(true);
        var loud = Sine(1000, 2048, amp: 1.0); var soft = Sine(1000, 2048, amp: 0.5);
        r.Sources[0].PushStereo(loud, soft); r.Spec.Tick();
        var st = r.Frames.Last().Stereo!; Assert.True(st.ClipL); Assert.False(st.ClipR); Assert.InRange(st.PeakR, 232, 234);
        r.Now += 33; r.Sources[0].PushStereo(soft, soft); r.Spec.Tick();
        Assert.False(r.Frames.Last().Stereo!.ClipL);              // пик и перегруз — только с прошлого кадра
    }
    [Fact] public void Loud_Every250ms_Tempo_EverySecond() {
        var r = new Rig(); r.Spec.SetListening(true); r.Spec.SetAnalyzer(true);
        for (int i = 0; i < 40; i++) { r.Sources[0].Push(Sine(1000, 1584)); r.Spec.Tick(); r.Now += 33; } // тики 0..1287 мс
        Assert.Equal(4, r.Frames.Count(f => f.Loud != null));   // 264, 528, 792, 1056 мс
        Assert.Equal(1, r.Frames.Count(f => f.Tempo != null));
    }
    [Fact] public void Silence_ResetsLoudnessAndTempo() {
        var r = new Rig(); r.Spec.SetListening(true); r.Spec.SetAnalyzer(true);
        // Скармливаем сигнал пачками по 1584 отсчёта (как тик в 33 мс).
        void Feed(float[] sig) {
            for (int o = 0; o + 1584 <= sig.Length; o += 1584) {
                r.Sources[0].Push(sig.AsSpan(o, 1584).ToArray()); r.Spec.Tick(); r.Now += 33;
            }
        }
        // 8 с щелчков 120 уд/мин (каждые 0,5 с короткий затухающий синус), затем 3,5 с громкого синуса.
        var clicks = new float[8 * 48000];
        for (int c = 0; c < 16; c++)
            for (int i = 0; i < 2400; i++) clicks[c * 24000 + i] = (float)(0.5 * Math.Sin(2 * Math.PI * 1000 * i / 48000) * (1 - i / 2400.0));
        Feed(clicks);
        Assert.Contains(r.Frames, f => f.Tempo?.Bpm != null);        // до тишины темп найден
        Feed(Sine(1000, 3 * 48000 + 24000, amp: 0.5));
        // Тишина: пакетов нет, темп и громкость должны забыться.
        r.Now += 1000; r.Spec.Tick();
        for (int i = 0; i < 31; i++) { r.Spec.Tick(); r.Now += 33; }
        Assert.Null(r.Frames.Last(f => f.Loud != null).Loud!.Lufs);
        // Звук вернулся: тихий синус 1,2 с. Громкость — только по новому звуку (а не смесь с громким), темп — с нуля.
        int mark = r.Frames.Count;
        var quiet = Sine(1000, 57000, amp: 0.05);
        Feed(quiet);
        var reference = new Loudness(48000); reference.Push(quiet, quiet);
        var lufs = r.Frames.Skip(mark).Where(f => f.Loud?.Lufs != null).Select(f => f.Loud!.Lufs!.Value).ToList();
        Assert.NotEmpty(lufs);
        Assert.All(lufs, v => Assert.InRange(v, reference.ShortTermLufs()!.Value - 0.5, reference.ShortTermLufs()!.Value + 0.5));
        var tempo = r.Frames.Skip(mark).Where(f => f.Tempo != null).ToList();
        Assert.NotEmpty(tempo);
        Assert.All(tempo, f => Assert.Null(f.Tempo!.Bpm));            // меньше 6 с нового звука — темпа ещё нет
    }
    [Fact] public void NaNSamples_DoNotBreakFrames() {
        var r = new Rig(); r.Spec.SetListening(true); r.Spec.SetAnalyzer(true);
        var l = Sine(1000, 2048, amp: 0.5); var rr = Sine(1000, 2048, amp: 0.5);
        l[100] = float.NaN; rr[200] = float.PositiveInfinity; // «плохой» пакет от плеера
        r.Sources[0].PushStereo(l, rr); r.Spec.Tick();
        // Следом обычные пакеты: метры не должны остаться отравленными.
        for (int i = 0; i < 40; i++) { r.Now += 33; r.Sources[0].PushStereo(Sine(1000, 1584, amp: 0.5), Sine(1000, 1584, amp: 0.5)); r.Spec.Tick(); }
        Assert.NotEmpty(r.Frames);
        foreach (var f in r.Frames) {
            var st = f.Stereo!;
            Assert.True(float.IsFinite(st.Balance) && float.IsFinite(st.Width));
            if (f.Loud?.Lufs is { } lu) Assert.True(double.IsFinite(lu));
            if (f.Tempo is { } t) Assert.True(double.IsFinite(t.Conf) && double.IsFinite(t.Phase) && (t.Bpm is null || double.IsFinite(t.Bpm.Value)));
            var json = System.Text.Json.JsonSerializer.Serialize(Server.MessagesFor(f, true).Select(m => m.Msg).ToList(), ConfigStore.Wire);
            Assert.NotEmpty(json);
        }
        Assert.True(r.Frames[0].Stereo!.L.Max() > 100); // сигнал дошёл, а не обнулился целиком
    }
    [Fact] public void AnalyzerOffAgain_StopsExtras() {
        var r = new Rig(); r.Spec.SetListening(true); r.Spec.SetAnalyzer(true); r.Spec.SetAnalyzer(false);
        r.Sources[0].Push(Sine(1000, 2048)); r.Spec.Tick(); Assert.Null(r.Frames.Last().Stereo);
    }
    [Fact] public void ToStereo_SplitsChannels() {
        var wf = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        var buf = new byte[16]; BitConverter.GetBytes(0.5f).CopyTo(buf, 0); BitConverter.GetBytes(-0.25f).CopyTo(buf, 4);
        BitConverter.GetBytes(0.1f).CopyTo(buf, 8); BitConverter.GetBytes(0.2f).CopyTo(buf, 12);
        var (l, rr) = WasapiLoopbackSource.ToStereo(buf, 16, wf)!.Value;
        Assert.Equal(new[] { 0.5f, 0.1f }, l); Assert.Equal(new[] { -0.25f, 0.2f }, rr);
    }
}

/// <summary>
/// Причина «Specified cast is not valid» в эквалайзере и громкости (0.7.0): в программе было ДВА управляемых
/// COM-класса с одним CLSID MMDeviceEnumerator — свой в AudioVolume и NAudio.MMDeviceEnumeratorComObject.
/// Windows отдаёт один и тот же объект-перечислитель, .NET кэширует для него одну обёртку (RCW) того класса,
/// которым его создали первым, и «чужой» new падает приведением типа. Пока обёртка жива — падает всегда,
/// после сборки мусора «выигрывает» тот, кто успел первым, — отсюда «то работает, то нет».
/// </summary>
public class CoreAudioComTests
{
    /// <summary>Без устройств: в SideDeck нет своих [ComImport]-классов с CLSID, который уже объявлен в NAudio.</summary>
    [Fact]
    public void NoDuplicateComClassesWithNAudio()
    {
        static IEnumerable<Type> ComClasses(System.Reflection.Assembly a) =>
            a.GetTypes().Where(t => t.IsClass && t.IsImport);
        var naudio = ComClasses(typeof(NAudio.CoreAudioApi.MMDeviceEnumerator).Assembly).Select(t => t.GUID).ToHashSet();
        var dup = ComClasses(typeof(AudioVolume).Assembly).Where(t => naudio.Contains(t.GUID)).Select(t => t.FullName).ToList();
        Assert.True(dup.Count == 0, "Свои COM-классы с CLSID из NAudio: " + string.Join(", ", dup));
    }

    /// <summary>
    /// С настоящим устройством вывода (не входит в обычный прогон: --filter "Needs!=QuietScreen&amp;Needs!=Audio"):
    /// громкость, слежение за устройством и захват по очереди, в любом порядке, работают с первого раза.
    /// </summary>
    [Fact, Trait("Needs", "Audio")]
    public void VolumeWatcherAndCaptureCoexist()
    {
        for (int i = 0; i < 3; i++)
        {
            Assert.NotNull(AudioVolume.Get());
            new DefaultDeviceWatcher(() => { }).Dispose();
            var s = new WasapiLoopbackSource(); s.Start(); s.Dispose();
            Assert.NotNull(AudioVolume.Get());
            GC.Collect(); GC.WaitForPendingFinalizers(); // обёртки COM освобождаются — порядок «кто первый» меняется
        }
    }
}
