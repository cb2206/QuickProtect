using System.Runtime.InteropServices;
using QuickProtect.App.Video;
using QuickProtect.Core.Services;

namespace QuickProtect.App.Platform;

/// <summary>
/// A short sound for alerts that come without one: live windows, and
/// notifications on a Linux desktop that plays none. Windows has a sound for
/// it, which follows the user's sound scheme; Linux has no such thing that is
/// always there, so a soft two-note chime is played.
/// </summary>
internal static class AlertSound
{
    private const int SampleRate = 48_000;
    private const int Channels = 2;
    private static int _playing;

    public static void Play()
    {
        if (OperatingSystem.IsWindows())
        {
            MessageBeep(IconAsterisk);
            return;
        }
        // One at a time: several cameras at once are one sound.
        if (!OperatingSystem.IsLinux() || Interlocked.Exchange(ref _playing, 1) == 1) return;
        _ = Task.Run(() =>
        {
            try
            {
                using var sink = AudioSink.Create(SampleRate, Channels);
                var chime = Chime();
                sink?.Write(chime, chime.Length);
            }
            catch (Exception ex)
            {
                Log.Line($"[Alerts] no sound: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _playing, 0);
            }
        });
    }

    /// <summary>
    /// S16 stereo: two notes, fading out. Ends in silence longer than the
    /// device's buffer, because closing it drops what hasn't been played yet.
    /// </summary>
    internal static byte[] Chime()
    {
        const double length = 0.7, silence = 0.3, volume = 0.22;
        (double Frequency, double Start)[] notes = [(880, 0), (1318.5, 0.13)];
        var samples = new short[(int)((length + silence) * SampleRate) * Channels];
        for (var i = 0; i < (int)(length * SampleRate); i++)
        {
            var t = (double)i / SampleRate;
            var value = 0.0;
            foreach (var (frequency, start) in notes)
            {
                var since = t - start;
                if (since < 0) continue;
                // 5 ms to come up and the last 50 ms down to nothing, or it clicks.
                var envelope = Math.Min(1, since / 0.005) * Math.Exp(-7 * since) * Math.Min(1, (length - t) / 0.05);
                value += Math.Sin(2 * Math.PI * frequency * since) * envelope;
            }
            var sample = (short)(value * volume * short.MaxValue);
            samples[i * Channels] = samples[i * Channels + 1] = sample;
        }
        return MemoryMarshal.AsBytes(samples.AsSpan()).ToArray();
    }

    private const uint IconAsterisk = 0x40;

    [DllImport("user32.dll")]
    private static extern bool MessageBeep(uint type);
}
