namespace SparkyEdit.PlaybackPipeline.AudioOutput;

using System;
using System.Threading;

public readonly record struct AudioMeterSnapshot(
    float PeakL,
    float PeakR,
    float RmsL,
    float RmsR,
    float MomentaryLufs,
    float TruePeakDb);

/// <summary>
/// Allocation-free ITU-R BS.1770 K-weighted momentary loudness (400 ms window) + peak/RMS meter at 48 kHz.
/// </summary>
internal sealed class LoudnessMeter
{
    private const int WindowSamples = 48000 * 400 / 1000; // 400 ms @ 48 kHz = 19,200 frames

    // BS.1770 Stage 1 (pre-filter high-shelf +4 dB @ ~1.68 kHz, 48 kHz)
    private const double B10 = 1.53512485958697, B11 = -2.69169618940638, B12 = 1.19839281085285;
    private const double A11 = -1.69065929318241, A12 = 0.73248077421585;

    // BS.1770 Stage 2 (RLB high-pass @ ~38 Hz, 48 kHz)
    private const double B20 = 1.0, B21 = -2.0, B22 = 1.0;
    private const double A21 = -1.99004745483398, A22 = 0.99007225036621;

    private readonly float[] _energyRing = new float[WindowSamples];
    private int _ringPos;
    private int _ringCount;
    private double _ringSum;

    private double _l1x1, _l1x2, _l1y1, _l1y2, _l2x1, _l2x2, _l2y1, _l2y2;
    private double _r1x1, _r1x2, _r1y1, _r1y2, _r2x1, _r2x2, _r2y1, _r2y2;

    public AudioMeterSnapshot Process(ReadOnlySpan<float> interleavedStereo)
    {
        int frames = interleavedStereo.Length / 2;
        if (frames <= 0)
            return new AudioMeterSnapshot(0f, 0f, 0f, 0f, -70f, -100f);

        float peakL = 0f, peakR = 0f;
        double sumSqL = 0, sumSqR = 0;

        for (int i = 0; i < frames; i++)
        {
            float l = interleavedStereo[i * 2];
            float r = interleavedStereo[i * 2 + 1];

            float al = MathF.Abs(l);
            float ar = MathF.Abs(r);
            if (al > peakL) peakL = al;
            if (ar > peakR) peakR = ar;
            sumSqL += l * (double)l;
            sumSqR += r * (double)r;

            double kl = FilterK(l, ref _l1x1, ref _l1x2, ref _l1y1, ref _l1y2, ref _l2x1, ref _l2x2, ref _l2y1, ref _l2y2);
            double kr = FilterK(r, ref _r1x1, ref _r1x2, ref _r1y1, ref _r1y2, ref _r2x1, ref _r2x2, ref _r2y1, ref _r2y2);
            float e = (float)(kl * kl + kr * kr);

            if (_ringCount == WindowSamples)
                _ringSum -= _energyRing[_ringPos];
            else
                _ringCount++;

            _energyRing[_ringPos] = e;
            _ringSum += e;
            _ringPos = (_ringPos + 1) % WindowSamples;
        }

        float rmsL = MathF.Sqrt((float)(sumSqL / frames));
        float rmsR = MathF.Sqrt((float)(sumSqR / frames));
        double meanEnergy = _ringCount > 0 ? Math.Max(1e-12, _ringSum / _ringCount) : 1e-12;
        float lufs = (float)(-0.691 + 10.0 * Math.Log10(meanEnergy));
        float maxPeak = MathF.Max(peakL, peakR);
        float peakDb = maxPeak > 1e-6f ? 20f * MathF.Log10(maxPeak) : -100f;

        return new AudioMeterSnapshot(peakL, peakR, rmsL, rmsR, Math.Clamp(lufs, -70f, 6f), peakDb);
    }

    public void Reset()
    {
        Array.Clear(_energyRing);
        _ringPos = 0;
        _ringCount = 0;
        _ringSum = 0;
        _l1x1 = _l1x2 = _l1y1 = _l1y2 = _l2x1 = _l2x2 = _l2y1 = _l2y2 = 0;
        _r1x1 = _r1x2 = _r1y1 = _r1y2 = _r2x1 = _r2x2 = _r2y1 = _r2y2 = 0;
    }

    private static double FilterK(
        double x,
        ref double x1, ref double x2, ref double y1, ref double y2,
        ref double hx1, ref double hx2, ref double hy1, ref double hy2)
    {
        double y = B10 * x + B11 * x1 + B12 * x2 - A11 * y1 - A12 * y2;
        x2 = x1; x1 = x; y2 = y1; y1 = y;

        double hy = B20 * y + B21 * hx1 + B22 * hx2 - A21 * hy1 - A22 * hy2;
        hx2 = hx1; hx1 = y; hy2 = hy1; hy1 = hy;
        return hy;
    }
}

/// <summary>Thread-safe hub publishing the latest Master meter snapshot from the audio thread to the UI.</summary>
internal static class AudioMeterHub
{
    private static readonly LoudnessMeter MasterMeter = new();
    private static readonly object Gate = new();
    private static AudioMeterSnapshot _latest = new(0f, 0f, 0f, 0f, -70f, -100f);
    private static long _lastTicks;

    public static void ReportMaster(ReadOnlySpan<float> interleavedStereo)
    {
        lock (Gate)
        {
            _latest = MasterMeter.Process(interleavedStereo);
            Volatile.Write(ref _lastTicks, Environment.TickCount64);
        }
    }

    // ---- per-track peaks (linear, post fader / pan / effects) ----

    public const int MaxMeteredTracks = 64;
    private static readonly float[] TrackAccum = new float[MaxMeteredTracks * 2]; // filled while one Mix call runs
    private static readonly float[] TrackPub = new float[MaxMeteredTracks * 2];   // max since the UI last read
    private static long _trackTicks;

    /// <summary>Audio thread: raises the running peak of one track inside the current Mix call. Allocation-free.</summary>
    public static void AccumulateTrack(int track, float peakL, float peakR)
    {
        if ((uint)track >= MaxMeteredTracks)
            return;
        int i = track * 2;
        if (peakL > TrackAccum[i]) TrackAccum[i] = peakL;
        if (peakR > TrackAccum[i + 1]) TrackAccum[i + 1] = peakR;
    }

    /// <summary>Audio thread: end of a Mix call, publishes the accumulated peaks (keeping the max until the UI reads) and clears them.</summary>
    public static void CommitTracks()
    {
        lock (Gate)
        {
            for (int i = 0; i < TrackAccum.Length; i++)
            {
                if (TrackAccum[i] > TrackPub[i])
                    TrackPub[i] = TrackAccum[i];
                TrackAccum[i] = 0f;
            }
            Volatile.Write(ref _trackTicks, Environment.TickCount64);
        }
    }

    /// <summary>UI thread: the loudest sample of each track since the previous call (linear, L/R interleaved in <paramref name="peaks"/>), then resets them.</summary>
    public static void TakeTrackPeaks(Span<float> peaks)
    {
        lock (Gate)
        {
            bool stale = Environment.TickCount64 - Volatile.Read(ref _trackTicks) > 500;
            int n = Math.Min(peaks.Length, TrackPub.Length);
            for (int i = 0; i < n; i++)
            {
                peaks[i] = stale ? 0f : TrackPub[i];
                TrackPub[i] = 0f;
            }
        }
    }

    public static AudioMeterSnapshot GetMasterSnapshot()
    {
        lock (Gate)
        {
            if (Environment.TickCount64 - Volatile.Read(ref _lastTicks) > 500)
                return new AudioMeterSnapshot(0f, 0f, 0f, 0f, -70f, -100f);
            return _latest;
        }
    }
}
