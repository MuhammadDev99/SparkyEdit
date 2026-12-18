namespace SparkyEdit.PlaybackPipeline.AudioOutput;

using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using System;
using System.Threading.Tasks;

/// <summary>
/// The sound of the "test" button of Settings > Audio: three short notes, the first only in the LEFT channel, the second only in the RIGHT channel, the third in both,
/// so the person hears at once that this is the device they meant AND that the channels are not swapped. Quiet on purpose (about -12 dB).
/// </summary>
public sealed class TestTone
{
    private const double Amplitude = 0.25;
    private const double NoteSeconds = 0.45;
    private const double GapSeconds = 0.15;
    private const double FadeSeconds = 0.01; // a short fade in and out of each note, so it does not click

    private static readonly (double Hz, bool Left, bool Right)[] Notes =
    [
        (523.25, true, false),  // C5, left
        (659.25, false, true),  // E5, right
        (783.99, true, true),   // G5, both
    ];

    private readonly int _rate;
    private readonly long _noteFrames;
    private readonly long _slotFrames; // a note and the gap after it
    private readonly long _fadeFrames;
    private readonly long _total;
    private long _pos;

    public TestTone(int sampleRate)
    {
        _rate = Math.Max(8000, sampleRate);
        _noteFrames = (long)(_rate * NoteSeconds);
        _slotFrames = _noteFrames + (long)(_rate * GapSeconds);
        _fadeFrames = Math.Max(1, (long)(_rate * FadeSeconds));
        _total = _slotFrames * Notes.Length;
    }

    /// <summary>Every note has been written.</summary>
    public bool Finished => _pos >= _total;

    public double Seconds => _total / (double)_rate;

    /// <summary>
    /// Writes up to <paramref name="frames"/> interleaved STEREO frames into <paramref name="dst"/> (silence after the end).
    /// Returns how many frames of the tone were written: 0 once it is finished.
    /// </summary>
    public int Fill(Span<float> dst, int frames)
    {
        int n = (int)Math.Clamp(_total - _pos, 0, frames);
        for (int f = 0; f < n; f++)
        {
            long p = _pos + f;
            long slot = p / _slotFrames;
            long into = p % _slotFrames;
            float l = 0f;
            float r = 0f;
            if (into < _noteFrames)
            {
                (double hz, bool left, bool right) = Notes[slot];
                double fadeIn = Math.Min(1.0, (into + 1) / (double)_fadeFrames);
                double fadeOut = Math.Min(1.0, (_noteFrames - into) / (double)_fadeFrames);
                float v = (float)(Math.Sin(2.0 * Math.PI * hz * into / _rate) * Amplitude * Math.Min(fadeIn, fadeOut));
                if (left)
                    l = v;
                if (right)
                    r = v;
            }
            dst[f * 2] = l;
            dst[(f * 2) + 1] = r;
        }

        if (n < frames)
            dst.Slice(n * 2, (frames - n) * 2).Clear();
        _pos += n;
        return n;
    }

    /// <summary>The tone as a NAudio sample provider (stereo 32 bit float); ends when the tone ends.</summary>
    internal sealed class Provider(TestTone tone, int sampleRate) : ISampleProvider
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 2);

        public int Read(float[] buffer, int offset, int count)
        {
            int frames = count / 2;
            return tone.Fill(buffer.AsSpan(offset, frames * 2), frames) * 2;
        }
    }
}

/// <summary>
/// Plays the <see cref="TestTone"/> on the output device that Settings > Audio has chosen, the same way the engine opens it (by name; the system default when the name is
/// empty or the device is not connected), so what the person hears IS what timeline playback will use.
/// </summary>
public sealed class OutputTest : IDisposable
{
    private WasapiOut? _out;
    private MMDevice? _device;
    private NativeAudioOutput? _native;

    /// <summary>Raised once when the tone played to its end (null) or the device failed (the exception). Can come from any thread.</summary>
    public event Action<Exception?>? Finished;

    public bool IsPlaying { get; private set; }

    /// <summary>Starts the tone on <paramref name="deviceName"/> (null or empty = the system default). Throws when the device cannot be opened.</summary>
    public void Start(string? deviceName)
    {
        Stop();
        if (string.IsNullOrEmpty(deviceName))
            deviceName = null;

        if (!OperatingSystem.IsWindows())
        {
            StartNative(deviceName);
            return;
        }

        MMDevice? chosen = null;
        using (var enumerator = new MMDeviceEnumerator())
        {
            if (deviceName != null)
            {
                foreach (MMDevice d in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
                {
                    if (chosen == null && string.Equals(d.FriendlyName, deviceName, StringComparison.Ordinal))
                        chosen = d;
                    else
                        d.Dispose();
                }
            }
            chosen ??= enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        }

        WasapiOut? output = null;
        try
        {
            int rate = chosen.AudioClient.MixFormat.SampleRate;
            var tone = new TestTone(rate);
            output = new WasapiOut(chosen, AudioClientShareMode.Shared, true, 100);
            output.Init(new SampleToWaveProvider(new TestTone.Provider(tone, rate)));
            WasapiOut started = output;
            output.PlaybackStopped += (_, e) =>
            {
                if (!ReferenceEquals(_out, started))
                    return; // stopped on purpose by Stop()
                IsPlaying = false;
                Finished?.Invoke(e.Exception);
            };
            _device = chosen;
            _out = output;
            IsPlaying = true;
            output.Play();
        }
        catch
        {
            _out = null;
            IsPlaying = false;
            _device = null;
            try { output?.Dispose(); } catch { }
            chosen.Dispose();
            throw;
        }
    }

    private unsafe void StartNative(string? deviceName)
    {
        const int Rate = 48000;
        var tone = new TestTone(Rate);
        int raised = 0;
        NativeAudioOutput? native = null;
        native = new NativeAudioOutput(deviceName, Rate, 2, 100, (dstPtr, frames) =>
        {
            tone.Fill(new Span<float>((void*)dstPtr, frames * 2), frames);
            if (tone.Finished && System.Threading.Interlocked.Exchange(ref raised, 1) == 0)
            {
                // the last buffer still has to be played before the device is closed
                NativeAudioOutput? self = native;
                _ = Task.Delay(400).ContinueWith(_ =>
                {
                    if (!ReferenceEquals(_native, self))
                        return;
                    IsPlaying = false;
                    Finished?.Invoke(null);
                });
            }
        });
        try
        {
            _native = native;
            IsPlaying = true;
            native.Start();
        }
        catch
        {
            _native = null;
            IsPlaying = false;
            native.Dispose();
            throw;
        }
    }

    public void Stop()
    {
        IsPlaying = false;

        WasapiOut? output = _out;
        _out = null;
        if (output != null)
        {
            try { output.Stop(); } catch { }
            try { output.Dispose(); } catch { }
        }

        MMDevice? device = _device;
        _device = null;
        try { device?.Dispose(); } catch { }

        NativeAudioOutput? native = _native;
        _native = null;
        if (native != null)
            try { native.Dispose(); } catch { }
    }

    public void Dispose() => Stop();
}
