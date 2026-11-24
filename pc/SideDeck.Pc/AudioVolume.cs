using NAudio.CoreAudioApi;

namespace SideDeck.Pc;

/// <summary>
/// Общая громкость Windows через Core Audio (то же, что ползунок громкости в трее).
/// Только через NAudio — свои [ComImport]-классы Core Audio заводить нельзя: правило и причина — у DefaultDeviceWatcher
/// в AudioSpectrum.cs (два класса с одним CLSID ломали друг друга ошибкой «Specified cast is not valid»).
/// </summary>
public static class AudioVolume
{
    /// <returns>(громкость 0..1, выключен ли звук) или null, если устройства вывода нет.</returns>
    public static (float level, bool muted)? Get()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = Default(enumerator);
            if (device is null) return null;
            var ep = device.AudioEndpointVolume;
            return (MathF.Round(ep.MasterVolumeLevelScalar, 3), ep.Mute);
        }
        catch (Exception e) { Log.Write("Громкость: " + e.Message); return null; }
    }

    public static void Set(float level)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = Default(enumerator);
            if (device is null) return;
            var ep = device.AudioEndpointVolume;
            ep.MasterVolumeLevelScalar = Math.Clamp(level, 0f, 1f);
            if (level > 0) ep.Mute = false; // подвинули ползунок — значит, звук нужен
        }
        catch (Exception e) { Log.Write("Громкость: " + e.Message); }
    }

    /// <summary>Устройство вывода «по умолчанию» для музыки и видео (Render + Multimedia) или null, если его нет.</summary>
    static MMDevice? Default(MMDeviceEnumerator enumerator) =>
        enumerator.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
            ? enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
            : null;
}
