using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wasapi.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace SideDeck.Pc;

/// <summary>
/// Источник звука только одного процесса и его дочерних (process loopback, Windows 10 2004+): игры, Discord и
/// системные звуки в эквалайзер не попадают. Прав админа не нужно.
///
/// Как получен из NAudio 2.4.0: готового класса захвата процесса там нет (WasapiCapture умеет только MMDevice,
/// а NativeMethods.ActivateAudioInterfaceAsync и AudioClientActivationType — internal). Поэтому:
/// свой P/Invoke ActivateAudioInterfaceAsync (mmdevapi) на виртуальное устройство «VAD\Process_Loopback»
/// с параметрами AUDIOCLIENT_ACTIVATION_PARAMS, а дальше — только типы NAudio: его интерфейсы
/// IActivateAudioInterfaceCompletionHandler/IAsyncOperation/IAudioClient и обёртки AudioClient/AudioCaptureClient.
/// Своих [ComImport]-классов (coclass) нет — правило Core Audio у DefaultDeviceWatcher соблюдено.
/// </summary>
sealed class ProcessLoopbackSource : ILoopbackSource
{
    const string VirtualDevice = "VAD\\Process_Loopback"; // VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK
    const long BufferHns = 1_000_000;                    // буфер 100 мс (в единицах по 100 нс)
    static readonly Guid IidAudioClient = typeof(IAudioClient).GUID;

    readonly int _pid;
    // Формат задаём сами: у process loopback нет «формата микшера» (GetMixFormat не работает),
    // а AutoConvertPcm просит Windows перевести звук процесса в него. 48 кГц, стерео, float.
    readonly WaveFormat _format = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
    AudioClient? _client;
    AudioCaptureClient? _capture;
    EventWaitHandle? _ready;
    Thread? _thread;
    volatile bool _disposed;

    public event Action<float[], float[], int>? Samples;
    public event Action<Exception?>? Stopped;

    public ProcessLoopbackSource(int pid) => _pid = pid;

    public void Start()
    {
        var iface = Activate(_pid);
        _client = new AudioClient((IAudioClient)iface);
        _client.Initialize(AudioClientShareMode.Shared,
            AudioClientStreamFlags.Loopback | AudioClientStreamFlags.EventCallback | AudioClientStreamFlags.AutoConvertPcm,
            BufferHns, 0, _format, Guid.Empty);
        _ready = new AutoResetEvent(false);
        _client.SetEventHandle(_ready.SafeWaitHandle.DangerousGetHandle());
        _capture = _client.AudioCaptureClient;
        _client.Start();
        // Свой поток: Windows будит его событием, когда готова очередная пачка (~раз в 10 мс), пока процесс играет.
        _thread = new Thread(Loop) { IsBackground = true, Name = "SideDeck: звук плеера" };
        _thread.Start();
    }

    void Loop()
    {
        var bytesPerFrame = _format.BlockAlign;
        var buf = Array.Empty<byte>();
        try
        {
            while (!_disposed)
            {
                if (!_ready!.WaitOne(500)) continue; // тишина — Windows пачек не шлёт, просто ждём дальше
                if (_disposed) break;
                int packet = _capture!.GetNextPacketSize();
                while (packet != 0 && !_disposed)
                {
                    var ptr = _capture.GetBuffer(out int frames, out var flags);
                    int bytes = frames * bytesPerFrame;
                    // Пачка с флагом «тишина» — не звук: не шлём, чтобы эквалайзер честно погас и замолчал.
                    if (frames > 0 && (flags & AudioClientBufferFlags.Silent) == 0)
                    {
                        if (buf.Length < bytes) buf = new byte[bytes];
                        Marshal.Copy(ptr, buf, 0, bytes);
                        var st = WasapiLoopbackSource.ToStereo(buf, bytes, _format);
                        // Сплошные нули в обоих каналах (плеер на паузе, но поток открыт) — тоже тишина.
                        if (st is { } x && (Array.Exists(x.L, v => v != 0) || (!ReferenceEquals(x.L, x.R) && Array.Exists(x.R, v => v != 0))))
                            Samples?.Invoke(x.L, x.R, _format.SampleRate);
                    }
                    _capture.ReleaseBuffer(frames);
                    packet = _capture.GetNextPacketSize();
                }
            }
        }
        catch (Exception e)
        {
            if (!_disposed) Stopped?.Invoke(e); // свою остановку за сбой не считаем
        }
    }

    /// <summary>
    /// ActivateAudioInterfaceAsync с параметрами «захват процесса pid с деревом» и ожидание ответа (обычно мс).
    /// Ответ приходит в поток Windows; обработчик «гибкий» (IAgileObject), поэтому ждать можно из любого потока.
    /// </summary>
    static object Activate(int pid)
    {
        // AUDIOCLIENT_ACTIVATION_PARAMS: тип активации, номер процесса, режим (3 × 4 байта).
        var args = Marshal.AllocHGlobal(12);
        // PROPVARIANT с VT_BLOB: vt (2 байта) + 6 резервных, затем BLOB { ULONG cbSize; BYTE* pBlobData } —
        // на x64 размер по смещению 8, указатель (выровнен) по смещению 16; всего 24 байта.
        var pv = Marshal.AllocHGlobal(24);
        try
        {
            Marshal.WriteInt32(args, 0, 1);       // AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK
            Marshal.WriteInt32(args, 4, pid);     // TargetProcessId
            Marshal.WriteInt32(args, 8, 0);       // PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE
            for (int i = 0; i < 24; i += 8) Marshal.WriteInt64(pv, i, 0);
            Marshal.WriteInt16(pv, 0, 65);        // VT_BLOB
            Marshal.WriteInt32(pv, 8, 12);        // cbSize
            Marshal.WriteIntPtr(pv, IntPtr.Size == 8 ? 16 : 12, args); // pBlobData

            var done = new ActivationDone();
            ActivateAudioInterfaceAsync(VirtualDevice, IidAudioClient, pv, done, out _);
            if (!done.Result.Wait(TimeSpan.FromSeconds(3)))
                throw new TimeoutException("Windows не ответил на запрос захвата звука процесса");
            return done.Result.Result;
        }
        catch (AggregateException e) when (e.InnerException is not null) { throw e.InnerException; }
        finally
        {
            // Параметры Windows копирует при вызове — после ответа (или отказа) их можно освободить.
            Marshal.FreeHGlobal(pv);
            Marshal.FreeHGlobal(args);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        try { _ready?.Set(); } catch { }
        _thread?.Join(1000); // поток сам выйдет из ожидания: _disposed уже true
        try { _client?.Stop(); } catch { }
        try { _capture?.Dispose(); } catch { }
        try { _client?.Dispose(); } catch { }
        try { _ready?.Dispose(); } catch { }
    }

    /// <summary>Ответ на активацию: Windows зовёт ActivateCompleted из своего потока.</summary>
    sealed class ActivationDone : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        readonly TaskCompletionSource<object> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<object> Result => _tcs.Task;

        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation op)
        {
            try
            {
                op.GetActivateResult(out int hr, out object iface);
                if (hr < 0) _tcs.TrySetException(Marshal.GetExceptionForHR(hr) ?? new COMException("активация", hr));
                else _tcs.TrySetResult(iface);
            }
            catch (Exception e) { _tcs.TrySetException(e); }
        }
    }

    /// <summary>
    /// Пометка «объект можно звать из любого потока»: Windows требует от обработчика ActivateAudioInterfaceAsync
    /// быть «гибким» (agile), иначе отказывает в активации.
    /// В NAudio этот интерфейс internal, поэтому свой. Это интерфейс, а не COM-класс, — RCW-конфликта не будет.
    /// </summary>
    [ComImport, Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAgileObject { }

    [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = false)]
    static extern void ActivateAudioInterfaceAsync([MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        [MarshalAs(UnmanagedType.LPStruct)] Guid riid, IntPtr activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler, out IActivateAudioInterfaceAsyncOperation activationOperation);
}
