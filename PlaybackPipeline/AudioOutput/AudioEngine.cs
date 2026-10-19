namespace SparkyEdit.PlaybackPipeline.AudioOutput;

using NAudio.CoreAudioApi;
using NAudio.Wave;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

/// <summary>
/// Plays the timeline's audio and is the MASTER CLOCK of playback: the video follows the audio, not the other way round.
///
/// The WASAPI stream is opened once and runs all the time (silence while stopped), so starting playback has no device start-up
/// delay. Every block handed to the device is counted. When playback starts, the engine remembers how many frames had been
/// written so far; the device's own play position (IAudioClock) tells how many of them have actually been HEARD, so
///     timeline time = start time + (heard - written at start)
/// is exactly what comes out of the speakers, buffer latency included. <see cref="TryGetClock"/> returns that time.
/// </summary>
internal sealed class AudioEngine : IDisposable
{
    public static AudioEngine Instance { get; } = new();

    public const int SampleRate = 48000;
    // Output buffer. Everything written now is heard this much later, so it is also how long a scrub burst lags the picture.
    // 30 ms is safe on most machines; raise it with SPARKYEDIT_AUDIO_LATENCY_MS if you hear crackling (10..200).
    private static readonly int LatencyMs = Math.Clamp(int.TryParse(Environment.GetEnvironmentVariable("SPARKYEDIT_AUDIO_LATENCY_MS"), out int ms) ? ms : 30, 10, 200);

    // Manual sync trim for outputs that add delay the OS does not report (Bluetooth...). Positive = the picture is shown later.
    private static readonly double AvOffsetSec = (double.TryParse(Environment.GetEnvironmentVariable("SPARKYEDIT_AV_OFFSET_MS"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double off) ? off : 0.0) / 1000.0;
    private const int FadeFrames = 96; // 2 ms at a cut, so clip edges do not click

    // Scrub audio: a short burst of exactly the audio of the frame under the playhead (length chosen by the caller)
    private const int ScrubFadeIn = 48;     // 1 ms: just enough to avoid a click, the start of the frame stays intact
    private const int ScrubFadeOut = 96;    // 2 ms
    private const int MaxGrains = 4;

    private sealed class Grain
    {
        public long Pos;    // timeline sample of the next frame to play (moves backwards when Dir < 0)
        public int Dir;     // +1 forward, -1 backwards (scrubbing backwards plays the snippet reversed, like tape)
        public long Left;   // frames still to play
        public long Age;    // frames already played
    }

    private readonly object _sync = new();
    private WasapiOut? _out;
    private IWavePosition? _position;
    private volatile bool _deviceLost;

    // ---- guarded by _sync (the audio thread renders under the same lock) ----
    private AudioPlan _plan = AudioPlan.Empty;
    private bool _playing;
    private long _renderSample;      // next timeline sample to render
    private long _writtenFrames;     // frames handed to the device since it was opened (silence included)
    private double _startSec;        // timeline time playback (re)started at
    private double _startWrittenSec; // _writtenFrames / rate at that moment
    private double _lastRaw = -1;    // last device position seen, and when it last changed (device clock is coarse)
    private long _lastRawTs;
    private double _lastClock;
    private double _smooth;          // smoothed device play position (see TryGetClock)
    private long _smoothTs;
    private bool _smoothValid;
    private readonly List<Grain> _grains = [];
    private float[] _scratch = new float[4096];

    private AudioEngine()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Dispose();
    }

    /// <summary>Opens the audio device if needed. False when there is none (playback then falls back to a wall clock without sound).</summary>
    public bool EnsureOpen()
    {
        if (_out != null && !_deviceLost)
            return true;

        CloseDevice();
        try
        {
            _deviceLost = false;
            Pump pump = new(this);
            WasapiOut device = new(AudioClientShareMode.Shared, true, LatencyMs);
            device.PlaybackStopped += (_, e) =>
            {
                if (e.Exception != null)
                    _deviceLost = true;
            };
            device.Init(pump);
            device.Play();
            _out = device;
            _position = device as IWavePosition;
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine("Audio device could not be opened: " + ex.Message);
            CloseDevice();
            return false;
        }
    }

    private void CloseDevice()
    {
        WasapiOut? device = _out;
        _out = null;
        _position = null;
        try { device?.Dispose(); } catch { /* the device may already be gone */ }
    }

    /// <summary>Hands over a new plan (after an edit, or before playing). Safe while playing.</summary>
    public void SetPlan(AudioPlan plan)
    {
        lock (_sync)
            _plan = plan;
    }

    /// <summary>The plan the audio thread is using right now (so a caller can tell whether its own plan is still in place).</summary>
    public AudioPlan CurrentPlan
    {
        get
        {
            lock (_sync)
                return _plan;
        }
    }

    /// <summary>
    /// Plays the timeline's audio of the span [timelineSeconds, timelineSeconds + frames / 48000) once (scrubbing / stepping), forward or
    /// reversed. A burst still playing is cut short with a 2 ms fade. Ignored while playing. Needs a plan (<see cref="SetPlan"/>).
    /// </summary>
    public void Scrub(double timelineSeconds, int direction, int frames)
    {
        if (_out == null || _deviceLost)
            return;

        lock (_sync)
        {
            if (_playing)
                return;

            foreach (Grain old in _grains)
                old.Left = Math.Min(old.Left, ScrubFadeOut); // the previous burst fades out while the new one fades in
            while (_grains.Count >= MaxGrains)
                _grains.RemoveAt(0);

            frames = Math.Max(1, frames);
            long start = Math.Max(0, (long)Math.Round(timelineSeconds * SampleRate));
            int dir = direction >= 0 ? 1 : -1;
            _grains.Add(new Grain
            {
                Pos = dir > 0 ? start : start + frames - 1, // reversed: the same span, played from its end
                Dir = dir,
                Left = frames,
            });
        }
    }

    /// <summary>Drops the plan and unlocks the WAV files once nothing is playing or fading out. False = still busy, ask again later.</summary>
    public bool ReleaseIfIdle()
    {
        lock (_sync)
        {
            if (_playing || _grains.Count > 0)
                return false;
            _plan = AudioPlan.Empty;
        }
        WavCache.Clear();
        return true;
    }

    /// <summary>Starts (or re-anchors after a seek) audio at the given timeline time. The clock reads that time once it is heard.</summary>
    public bool Start(double timelineSeconds)
    {
        if (_out == null || _deviceLost)
            return false;

        lock (_sync)
        {
            _renderSample = Math.Max(0, (long)Math.Round(timelineSeconds * SampleRate));
            _startSec = timelineSeconds;
            _startWrittenSec = _writtenFrames / (double)SampleRate;
            _lastRaw = -1;
            _smoothValid = false;
            _lastClock = timelineSeconds;
            _playing = true;
        }
        return true;
    }

    public void Stop()
    {
        lock (_sync)
        {
            _playing = false;
            _grains.Clear();
            _plan = AudioPlan.Empty; // the audio thread no longer references any WavSource after this
        }
        WavCache.Clear();
    }

    /// <summary>
    /// The timeline time that is audible right now. False when audio is not running or the device stalled / vanished: the caller then
    /// continues on its wall clock.
    /// </summary>
    public bool TryGetClock(out double timelineSeconds)
    {
        timelineSeconds = 0.0;
        if (_out == null || _deviceLost)
            return false;

        double raw = DevicePlayedSeconds();
        long now = Stopwatch.GetTimestamp();

        lock (_sync)
        {
            if (!_playing)
                return false;

            if (_position != null)
            {
                if (raw != _lastRaw)
                {
                    _lastRaw = raw;
                    _lastRawTs = now;
                }
                double sinceChange = (now - _lastRawTs) / (double)Stopwatch.Frequency;
                if (sinceChange > 0.25)
                    return false;                       // the device clock froze
                // The device position moves in chunks (10-30 ms), so on its own it is a staircase: the playhead stalls, then jumps two
                // frames, and a 60 fps timeline shows only ~50 pictures a second. Extrapolate with the high resolution clock between
                // chunks and steer gently toward the device, so the clock moves smoothly yet cannot drift from what is heard.
                double target = raw + Math.Min(sinceChange, 0.1);
                if (!_smoothValid || Math.Abs(target - _smooth) > 0.05)
                {
                    _smooth = target;                   // first call, or the device jumped (seek, stall): follow it at once
                    _smoothValid = true;
                }
                else
                {
                    _smooth += (now - _smoothTs) / (double)Stopwatch.Frequency; // run on with the wall clock...
                    _smooth += (target - _smooth) * 0.1;                        // ...and pull 10% of the error back to the device
                }
                _smoothTs = now;
                raw = _smooth;
            }
            raw -= AvOffsetSec;

            double clock = _startSec + Math.Max(0.0, raw - _startWrittenSec);
            if (clock < _lastClock)
                clock = _lastClock;                     // never go backwards
            _lastClock = clock;
            timelineSeconds = clock;
            return true;
        }
    }

    private double DevicePlayedSeconds()
    {
        IWavePosition? position = _position;
        if (position != null)
        {
            try
            {
                int bytesPerSecond = position.OutputWaveFormat.AverageBytesPerSecond;
                if (bytesPerSecond > 0)
                    return position.GetPosition() / (double)bytesPerSecond;
            }
            catch
            {
                // fall through to the estimate
            }
        }

        // No device clock: assume everything written except one buffer of latency has been heard
        return Math.Max(0.0, _writtenFrames / (double)SampleRate - LatencyMs / 1000.0);
    }

    // ---------------------------------------------------------------- audio thread

    private void Render(Span<float> dst, int frames)
    {
        if (_playing)
        {
            Mix(dst, _renderSample, frames);
            _renderSample += frames;
        }

        if (_grains.Count > 0)
            RenderGrains(dst, frames);

        for (int i = 0; i < frames * 2; i++)
            dst[i] = Math.Clamp(dst[i], -1f, 1f);
    }

    /// <summary>Adds the timeline's audio for samples [n0, n0 + frames) to <paramref name="dst"/> (interleaved stereo, starts at index 0).</summary>
    private void Mix(Span<float> dst, long n0, int frames)
    {
        long n1 = n0 + frames;
        AudioSegment[] segments = _plan.Segments;

        foreach (AudioSegment s in segments)
        {
            if (s.N0 >= n1)
                break;              // sorted by start
            if (s.N1 <= n0)
                continue;

            long a = Math.Max(s.N0, n0);
            long b = Math.Min(s.N1, n1);
            for (long n = a; n < b; n++)
            {
                s.Source.Read(s.Pos0 + s.Step * (n - s.N0), out float l, out float r);

                float g = 1f;
                long fromStart = n - s.N0;
                long fromEnd = s.N1 - 1 - n;
                if (s.FadeIn && fromStart < FadeFrames)
                    g = (fromStart + 1) / (float)(FadeFrames + 1);
                if (s.FadeOut && fromEnd < FadeFrames)
                    g = Math.Min(g, (fromEnd + 1) / (float)(FadeFrames + 1));

                int i = (int)(n - n0) * 2;
                dst[i] += l * g;
                dst[i + 1] += r * g;
            }
        }
    }

    private void RenderGrains(Span<float> dst, int frames)
    {
        for (int gi = _grains.Count - 1; gi >= 0; gi--)
        {
            Grain grain = _grains[gi];
            int count = (int)Math.Min(frames, grain.Left);
            if (count > 0)
            {
                if (_scratch.Length < count * 2)
                    _scratch = new float[count * 2];
                Span<float> tmp = _scratch.AsSpan(0, count * 2);
                tmp.Clear();

                // Backwards: mix the range ending at Pos, then read it back to front
                long from = grain.Dir > 0 ? grain.Pos : grain.Pos - count + 1;
                Mix(tmp, from, count);

                for (int i = 0; i < count; i++)
                {
                    int src = grain.Dir > 0 ? i : count - 1 - i;
                    float env = Math.Min(Math.Min(1f, (grain.Age + i + 1) / (float)ScrubFadeIn), (grain.Left - i) / (float)ScrubFadeOut);
                    dst[i * 2] += tmp[src * 2] * env;
                    dst[i * 2 + 1] += tmp[src * 2 + 1] * env;
                }

                grain.Pos += grain.Dir * count;
                grain.Age += count;
                grain.Left -= count;
            }

            if (grain.Left <= 0)
                _grains.RemoveAt(gi);
        }
    }

    /// <summary>What the device pulls from: 48 kHz stereo float.</summary>
    private sealed class Pump : IWaveProvider
    {
        private readonly AudioEngine _engine;

        public Pump(AudioEngine engine) => _engine = engine;

        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 2);

        public int Read(byte[] buffer, int offset, int count)
        {
            int frames = count / 8;
            Span<float> span = MemoryMarshal.Cast<byte, float>(buffer.AsSpan(offset, frames * 8));
            span.Clear();

            lock (_engine._sync)
            {
                _engine.Render(span, frames); // playback and / or scrub bursts; silence when neither
                _engine._writtenFrames += frames;
            }
            return frames * 8;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _playing = false;
            _grains.Clear();
            _plan = AudioPlan.Empty;
        }
        CloseDevice();
        WavCache.Clear();
    }
}
