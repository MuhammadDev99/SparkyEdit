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

    // Scrub audio: short grains of the audio under the playhead (length chosen by the caller). Every grain is shaped by a raised-cosine (Hann) window over
    // its WHOLE length, so it starts and ends at exactly zero and never clicks, and overlapping grains blend into each other. A grain is never cut short.
    private const float ScrubMakeup = 1.6f; // a Hann window averages half its peak, so scrub grains get this much back (the soft limiter below catches loud peaks)
    private const int PlayFadeIn = 240;     // 5 ms: playback (and a seek while playing) starts from silence instead of from the middle of a waveform
    private const int StopFadeOut = 240;    // 5 ms: stopping playback carries on for this long, fading to silence, instead of cutting the waveform off
    private const int MaxGrains = 8;        // already this many sounding: a new trigger is skipped (cutting a grain would click)

    private sealed class Grain
    {
        public long Pos;    // timeline sample of the next frame to play (moves backwards when Dir < 0)
        public int Dir;     // +1 forward, -1 backwards (scrubbing backwards plays the snippet reversed, like tape)
        public long Left;   // frames still to play
        public long Age;    // frames already played
        public long Total;  // length of the grain: the window spans all of it
        public float Gain;  // less than 1 when triggers come so fast that many grains overlap
        public long ReleaseLen;     // > 0: the grain is being faded out quickly (playback starts) from ReleaseLevel to 0 over this many frames
        public float ReleaseLevel;
    }

    private readonly object _sync = new();
    private WasapiOut? _out;
    private IWavePosition? _position;
    private NativeAudioOutput? _nativeOut;
    private volatile bool _deviceLost;
    private string _openedDeviceName = string.Empty;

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
    private float[]? _tail;          // the fade-out after a stop (interleaved stereo, StopFadeOut frames), played by the audio thread
    private int _tailPos;
    private int _fadeInLeft;         // frames of the playback fade-in still to apply
    private long _lastScrubTs;       // Stopwatch time of the last accepted scrub trigger
    private float[] _scratch = new float[4096];

    private AudioEngine()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Dispose();
        SparkyEdit.Features.SettingsStore.Instance.Changed += s =>
        {
            string preferred = s.AudioOutputDevice ?? string.Empty;
            if (preferred != _openedDeviceName)
            {
                _deviceLost = true;
                bool idle;
                lock (_sync)
                    idle = !_playing;
                if (idle)
                    CloseDevice();
            }
        };
    }

    /// <summary>Opens the audio device if needed. False when there is none (playback then falls back to a wall clock without sound).</summary>
    public bool EnsureOpen()
    {
        string preferred = SparkyEdit.Features.SettingsStore.Instance.Current.AudioOutputDevice ?? string.Empty;
        bool deviceChanged = preferred != _openedDeviceName;

        if (!OperatingSystem.IsWindows())
        {
            if (_nativeOut != null && !_deviceLost && !deviceChanged)
                return true;
            CloseDevice();
            try
            {
                _deviceLost = false;
                string? devName = string.IsNullOrEmpty(preferred) ? null : preferred;
                var nativeOut = new NativeAudioOutput(devName, SampleRate, 2, LatencyMs, OnNativeRender);
                nativeOut.Start();
                _nativeOut = nativeOut;
                _openedDeviceName = preferred;
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Audio device could not be opened: " + ex.Message);
                CloseDevice();
                return false;
            }
        }

        if (_out != null && !_deviceLost && !deviceChanged)
            return true;

        CloseDevice();
        try
        {
            _deviceLost = false;
            Pump pump = new(this);
            WasapiOut device;
            if (!string.IsNullOrEmpty(preferred))
            {
                MMDevice? chosen = null;
                using (var enumerator = new MMDeviceEnumerator())
                {
                    foreach (MMDevice d in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
                    {
                        if (string.Equals(d.FriendlyName, preferred, StringComparison.Ordinal))
                        {
                            chosen = d;
                            break;
                        }
                        d.Dispose();
                    }
                }
                device = chosen != null
                    ? new WasapiOut(chosen, AudioClientShareMode.Shared, true, LatencyMs)
                    : new WasapiOut(AudioClientShareMode.Shared, true, LatencyMs);
            }
            else
            {
                device = new WasapiOut(AudioClientShareMode.Shared, true, LatencyMs);
            }
            device.PlaybackStopped += (_, e) =>
            {
                if (e.Exception != null)
                    _deviceLost = true;
            };
            device.Init(pump);
            device.Play();
            _out = device;
            _position = device as IWavePosition;
            _openedDeviceName = preferred;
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
        NativeAudioOutput? nativeOut = _nativeOut;
        _nativeOut = null;
        try { nativeOut?.Dispose(); } catch { }
        lock (_sync)
        {
            _writtenFrames = 0;
            _lastRaw = -1;
            _smoothValid = false;
        }
    }

    private bool IsDeviceReady => (_out != null || _nativeOut != null) && !_deviceLost;

    /// <summary>Hands over a new plan (after an edit, or before playing). Safe while playing.</summary>
    public void SetPlan(AudioPlan plan)
    {
        lock (_sync)
        {
            plan.AdoptStatesFrom(_plan); // an edit while playing: the effects keep their memory (a reverb tail is not cut off)
            plan.PrepareStates();        // the rest get theirs here, not on the audio thread
            SpatialLive.SetPlan(plan);   // its 3D speakers are live GPU streams; one that runs already carries on with the edited description
            _plan = plan;
        }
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
        if (!IsDeviceReady)
            return;

        lock (_sync)
        {
            if (_playing)
                return;

            // Earlier grains play out their own window (no cut, no click); too many at once: skip this trigger
            if (_grains.Count >= MaxGrains)
                return;

            frames = Math.Max(1, frames);
            long now = Stopwatch.GetTimestamp();
            double sinceLast = _lastScrubTs == 0 ? double.PositiveInfinity : (now - _lastScrubTs) / (double)Stopwatch.Frequency;
            _lastScrubTs = now;

            // Hann windows overlapped by half add up to 1; triggers closer together than that would be louder, so they are turned down
            double lengthSec = frames / (double)SampleRate;
            float gain = (float)Math.Clamp(2.0 * sinceLast / lengthSec, 0.4, 1.0) * ScrubMakeup;

            long start = Math.Max(0, (long)Math.Round(timelineSeconds * SampleRate));
            int dir = direction >= 0 ? 1 : -1;
            _grains.Add(new Grain
            {
                Pos = dir > 0 ? start : start + frames - 1, // reversed: the same span, played from its end
                Dir = dir,
                Left = frames,
                Total = frames,
                Gain = gain,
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
        SpatialLive.SetPlan(AudioPlan.Empty);   // idle: the GPU streams of the last plan go back
        WavCache.Clear();
        return true;
    }

    /// <summary>Starts (or re-anchors after a seek) audio at the given timeline time. The clock reads that time once it is heard.</summary>
    public bool Start(double timelineSeconds)
    {
        if (!IsDeviceReady)
            return false;

        // The 3D speakers (live GPU streams) restart at this point first, and the first hops are waited for (<= ~200 ms), so the speaker does not start silent. Not under the lock: the audio thread keeps going meanwhile.
        long startSample = Math.Max(0, (long)Math.Round(timelineSeconds * SampleRate));
        try
        {
            SpatialLive.Prime(startSample);
        }
        catch (Exception ex)
        {
            Debug.WriteLine("3D speaker: priming failed: " + ex.Message);
        }

        lock (_sync)
        {
            _renderSample = startSample;
            SpatialLive.ReleaseHold(_renderSample);
            _startSec = timelineSeconds;
            _startWrittenSec = _writtenFrames / (double)SampleRate;
            _lastRaw = -1;
            _smoothValid = false;
            _lastClock = timelineSeconds;
            _fadeInLeft = PlayFadeIn;
            ReleaseGrains(PlayFadeIn); // a scrub grain still sounding is the same audio as the playback that starts now: it would play twice (an echo, a "beat")
            _playing = true;
        }
        return true;
    }

    /// <summary>Fades every scrub grain that is still sounding out over <paramref name="frames"/> (from the level it has right now), then it ends. Under _sync.</summary>
    private void ReleaseGrains(int frames)
    {
        foreach (Grain g in _grains)
        {
            if (g.ReleaseLen > 0)
                continue;
            float x = (g.Age + 0.5f) / g.Total;
            g.ReleaseLevel = (0.5f - 0.5f * MathF.Cos(2f * MathF.PI * Math.Clamp(x, 0f, 1f))) * g.Gain;
            g.ReleaseLen = frames;
            g.Left = Math.Min(g.Left, frames);
        }
    }

    public void Stop()
    {
        lock (_sync)
        {
            if (_playing)
            {
                // What is in the device's buffer ends at _renderSample. Cutting there leaves the waveform wherever it happens to be: a click, loud with
                // the system volume up. So the next 5 ms are mixed now (the plan and the WAV files are still here) and faded to silence; the audio thread plays them.
                float[] tail = new float[StopFadeOut * 2];
                Mix(tail, _renderSample, StopFadeOut);
                for (int i = 0; i < StopFadeOut; i++)
                {
                    float g = 1f - (i + 1) / (float)(StopFadeOut + 1);
                    tail[i * 2] *= g;
                    tail[i * 2 + 1] *= g;
                }
                _tail = tail;
                _tailPos = 0;
            }

            _playing = false;
            _grains.Clear();
            _plan = AudioPlan.Empty; // the audio thread no longer references any WavSource after this
        }
        SpatialLive.Stop();   // the streams stay (a quick restart / seek is common); ReleaseIfIdle gives them back
        WavCache.Clear();
    }

    /// <summary>
    /// The timeline time that is audible right now. False when audio is not running or the device stalled / vanished: the caller then
    /// continues on its wall clock.
    /// </summary>
    public bool TryGetClock(out double timelineSeconds)
    {
        timelineSeconds = 0.0;
        if (!IsDeviceReady)
            return false;

        double raw = DevicePlayedSeconds();
        long now = Stopwatch.GetTimestamp();

        lock (_sync)
        {
            if (!_playing)
                return false;

            if (_position != null || _nativeOut != null)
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

    private unsafe void OnNativeRender(IntPtr dstPtr, int frames)
    {
        if (frames <= 0 || dstPtr == IntPtr.Zero)
            return;
        var span = new Span<float>((void*)dstPtr, frames * 2);
        span.Clear();
        lock (_sync)
        {
            Render(span, frames);
            _writtenFrames += frames;
        }
    }

    private double DevicePlayedSeconds()
    {
        if (_nativeOut != null)
            return _nativeOut.PlayedFrames / (double)SampleRate;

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
            SpatialLive.PublishPlayhead(_renderSample);   // where the live 3D speakers must be (lock free)
            Mix(dst, _renderSample, frames);
            _renderSample += frames;
            if (_fadeInLeft > 0)
            {
                int n = Math.Min(frames, _fadeInLeft);
                for (int i = 0; i < n; i++)
                {
                    float g = (PlayFadeIn - _fadeInLeft + i + 1) / (float)(PlayFadeIn + 1);
                    dst[i * 2] *= g;
                    dst[i * 2 + 1] *= g;
                }
                _fadeInLeft -= n;
            }
        }

        if (_grains.Count > 0)
            RenderGrains(dst, frames);

        if (_tail != null)
        {
            int n = Math.Min(frames, StopFadeOut - _tailPos);
            for (int i = 0; i < n; i++)
            {
                dst[i * 2] += _tail[(_tailPos + i) * 2];
                dst[i * 2 + 1] += _tail[(_tailPos + i) * 2 + 1];
            }
            _tailPos += n;
            if (_tailPos >= StopFadeOut)
                _tail = null;
        }

        // Scrub grains of loud audio add up past full scale: a hard clamp turns that into harsh distortion, so bend it softly above 0.8 first
        if (_grains.Count > 0)
        {
            for (int i = 0; i < frames * 2; i++)
            {
                float v = dst[i];
                float a = Math.Abs(v);
                if (a > 0.8f)
                    dst[i] = MathF.CopySign(0.8f + 0.2f * MathF.Tanh((a - 0.8f) / 0.2f), v);
            }
        }

        for (int i = 0; i < frames * 2; i++)
            dst[i] = Math.Clamp(dst[i], -1f, 1f);
    }

    /// <summary>Adds the timeline's audio for samples [n0, n0 + frames) to <paramref name="dst"/> (interleaved stereo, starts at index 0). The mixing itself is <see cref="AudioMixer"/> (shared with the export).</summary>
    private void Mix(Span<float> dst, long n0, int frames, bool scrub = false) => AudioMixer.Mix(_plan, dst, n0, frames, scrub);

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
                Mix(tmp, from, count, scrub: true);

                for (int i = 0; i < count; i++)
                {
                    int src = grain.Dir > 0 ? i : count - 1 - i;
                    float env;
                    if (grain.ReleaseLen > 0)
                        env = grain.ReleaseLevel * (grain.Left - i) / grain.ReleaseLen; // being faded out: straight down to 0
                    else
                    {
                        float x = (grain.Age + i + 0.5f) / grain.Total;
                        env = (0.5f - 0.5f * MathF.Cos(2f * MathF.PI * x)) * grain.Gain; // Hann window: 0 at both ends, 1 in the middle
                    }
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
        SpatialLive.Stop();
        SpatialLive.SetPlan(AudioPlan.Empty);
        CloseDevice();
        WavCache.Clear();
    }
}
