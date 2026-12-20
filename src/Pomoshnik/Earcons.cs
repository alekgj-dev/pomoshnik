using NAudio.Wave;

namespace Pomoshnik;

/// <summary>Short generated sine tones (no asset files). Playback is fire-and-forget.</summary>
static class Earcons
{
    const int SampleRate = 44100;

    static volatile int _volumePercent = 100;

    /// <summary>0–100: master volume for earcons (0 = muted).</summary>
    public static int VolumePercent
    {
        get => _volumePercent;
        set => _volumePercent = Math.Clamp(value, 0, 100);
    }

    static readonly byte[] RisingTone = Sweep(520, 880, 140, 0.35);
    static readonly byte[] FallingTone = Sweep(880, 520, 140, 0.35);
    static readonly byte[] TickTone = Sweep(1600, 1600, 25, 0.12);
    static readonly byte[] ChimeTone = Concat(Sweep(660, 660, 110, 0.25), Sweep(990, 990, 160, 0.25));
    static readonly byte[] QuestionTone = Concat(Sweep(660, 660, 100, 0.25), Sweep(880, 1180, 220, 0.25));
    static readonly byte[] PulseTone = Sweep(440, 440, 60, 0.08);
    static readonly byte[] ErrorTone = Concat(Sweep(330, 330, 140, 0.3), Silence(40), Sweep(250, 250, 220, 0.3));
    static readonly byte[] ConfirmTone = Concat(Sweep(880, 880, 90, 0.28), Silence(60), Sweep(880, 880, 90, 0.28), Silence(60), Sweep(1320, 1320, 160, 0.28));
    static readonly byte[] ReadyToListenTone = Concat(Sweep(580, 580, 60, 0.22), Silence(30), Sweep(780, 780, 80, 0.22));

    /// <summary>Recording started.</summary>
    public static void Rising() => Play(RisingTone);
    /// <summary>Recording stopped.</summary>
    public static void Falling() => Play(FallingTone);
    /// <summary>The agent called a tool.</summary>
    public static void Tick() => Play(TickTone);
    /// <summary>The turn finished.</summary>
    public static void Chime() => Play(ChimeTone);
    /// <summary>The turn finished with a question to the user (rising second note).</summary>
    public static void Question() => Play(QuestionTone);
    /// <summary>Soft heartbeat during a long silent turn.</summary>
    public static void Pulse() => Play(PulseTone);
    /// <summary>Something failed (two low notes).</summary>
    public static void Error() => Play(ErrorTone);
    /// <summary>The app needs a yes or no before a risky action (three high notes).</summary>
    public static void Confirm() => Play(ConfirmTone);
    /// <summary>Gentle soft rising double-blip (auto-listen / subtle cue).</summary>
    public static void ReadyToListen() => Play(ReadyToListenTone);

    static void Play(byte[] pcm)
    {
        int volume = _volumePercent;
        if (volume <= 0) return;
        byte[] data = volume >= 100 ? pcm : ScalePcm16(pcm, volume / 100.0);
        try
        {
            var stream = new RawSourceWaveStream(new MemoryStream(data), new WaveFormat(SampleRate, 16, 1));
            var output = new WaveOutEvent();
            output.PlaybackStopped += (_, _) => { output.Dispose(); stream.Dispose(); };
            output.Init(stream);
            output.Play();
        }
        catch (Exception ex)
        {
            Logger.Error("Earcon playback failed", ex);
        }
    }

    static byte[] ScalePcm16(byte[] pcm, double scale)
    {
        var scaled = new byte[pcm.Length];
        for (int i = 0; i + 1 < pcm.Length; i += 2)
        {
            short sample = (short)(pcm[i] | (pcm[i + 1] << 8));
            int value = (int)Math.Round(sample * scale);
            short clamped = (short)Math.Clamp(value, short.MinValue, short.MaxValue);
            scaled[i] = (byte)(clamped & 0xFF);
            scaled[i + 1] = (byte)((clamped >> 8) & 0xFF);
        }
        return scaled;
    }

    /// <summary>16-bit mono PCM of a sine sweeping from startHz to endHz, with a short fade in and out.</summary>
    static byte[] Sweep(double startHz, double endHz, int milliseconds, double volume)
    {
        int count = SampleRate * milliseconds / 1000;
        int fade = Math.Min(count / 4, SampleRate * 8 / 1000);
        var bytes = new byte[count * 2];
        double phase = 0;
        for (int i = 0; i < count; i++)
        {
            double t = (double)i / count;
            double freq = startHz + (endHz - startHz) * t;
            phase += 2 * Math.PI * freq / SampleRate;
            double envelope = Math.Min(1.0, Math.Min(i, count - 1 - i) / (double)Math.Max(1, fade));
            short sample = (short)(Math.Sin(phase) * envelope * volume * short.MaxValue);
            bytes[2 * i] = (byte)(sample & 0xFF);
            bytes[2 * i + 1] = (byte)((sample >> 8) & 0xFF);
        }
        return bytes;
    }

    static byte[] Silence(int milliseconds) => new byte[SampleRate * milliseconds / 1000 * 2];

    static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();
}
