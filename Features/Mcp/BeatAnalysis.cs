namespace SparkyEdit.Mcp;

using System;
using System.Collections.Generic;

/// <summary>What the caller may tune. Defaults suit most music; narrow the tempo range when the result is half or double what you hear.</summary>
internal sealed record BeatOptions(double MinBpm = 55.0, double MaxBpm = 200.0, double EnergyStep = 0.5, int BeatsPerBar = 4);

internal sealed record BeatOnset(double Time, double Strength);

/// <summary>A big change in loudness, brightness or onset activity. Kind is "up" (louder), "down" (quieter) or "change".</summary>
internal sealed record BeatSection(double Time, string Kind, double Novelty);

/// <summary>Everything <see cref="BeatAnalysis"/> found. All times are in seconds, already shifted by the start of the analysed range (timeline time).</summary>
internal sealed class BeatResult
{
    public double StartSeconds { get; init; }
    public double Duration { get; init; }

    /// <summary>Tempo, or null when no steady pulse was found.</summary>
    public double? Bpm { get; set; }

    /// <summary>0 to 1. Below about 0.4 the beats are a guess (noise, sustained sounds, free time).</summary>
    public double Confidence { get; set; }

    /// <summary>Half and double the tempo when they are inside the allowed range: the usual other readings of the same music.</summary>
    public double[] Alternatives { get; set; } = [];

    public double[] Beats { get; set; } = [];
    public double[] BeatStrengths { get; set; } = [];

    /// <summary>Which beat of <see cref="BeatsPerBar"/> starts a bar (index of the first bar start inside <see cref="Beats"/>, 0..BeatsPerBar-1). A guess from where the strongest hits fall.</summary>
    public int DownbeatPhase { get; set; }

    public int BeatsPerBar { get; set; } = 4;
    public List<BeatOnset> Onsets { get; set; } = [];
    public double[] EnergyDb { get; set; } = [];
    public double EnergyStep { get; set; }
    public List<BeatSection> Sections { get; set; } = [];

    /// <summary>Why nothing (or little) was found, when that is the case.</summary>
    public string? Note { get; set; }

    public double[] Downbeats()
    {
        var list = new List<double>();
        for (int i = DownbeatPhase; i < Beats.Length; i += Math.Max(1, BeatsPerBar))
            list.Add(Beats[i]);
        return list.ToArray();
    }
}

/// <summary>
/// Beat, onset, loudness and section analysis of mono audio: pure maths on a float[] (no editor, no files, no GPU), so it can be self-tested with <c>--beat-test</c>.
/// Method: log-compressed spectral flux -> onset envelope; tempo from its autocorrelation with a gentle prior around 125 BPM; beats by dynamic programming
/// (Ellis 2007): every beat should land on an onset and be one period after the previous one. This file mirrors the Python reference the numbers were tuned with, step by step.
/// </summary>
internal static class BeatAnalysis
{
    private const double HopSeconds = 0.010;   // 100 envelope frames per second
    private const double Latency = 0.69;       // where a flux peak sits in its window (fraction of the window), measured with synthetic kicks: turns "frame number" into "when the sound started"
    private const double Tight = 100.0;        // how strictly beats follow the tempo (higher = straighter grid)
    private const int SectionWindow = 4;       // seconds on each side of a candidate section change
    private const int SectionMinGap = 8;       // seconds between two section changes
    private const double SectionThreshold = 1.0;

    public static int FftSize(int sampleRate) => sampleRate <= 24000 ? 1024 : 2048;

    private static int HopOf(int sampleRate) => Math.Max(1, (int)Math.Round(sampleRate * HopSeconds));

    /// <summary>Seconds (from the start of the audio) a flux frame stands for.</summary>
    public static double FrameTime(int frame, int sampleRate) => (frame * (double)HopOf(sampleRate) + Latency * FftSize(sampleRate)) / sampleRate;

    // ------------------------------------------------------------------ cache (scripts and tools often ask for the same range twice)

    private static readonly object CacheLock = new();
    private static readonly List<(string Key, BeatResult Result)> Cache = [];

    /// <summary>Same as <see cref="Analyze"/>, but remembers the last few results (keyed by the audio itself, so an edited mix is analysed again).</summary>
    public static BeatResult AnalyzeCached(float[] mono, int sampleRate, BeatOptions? options = null, double startSeconds = 0.0)
    {
        options ??= new BeatOptions();
        string key = $"{Fingerprint(mono)}|{sampleRate}|{options}|{startSeconds:R}";
        lock (CacheLock)
        {
            foreach ((string k, BeatResult r) in Cache)
                if (k == key)
                    return r;
        }
        BeatResult result = Analyze(mono, sampleRate, options, startSeconds);
        lock (CacheLock)
        {
            Cache.Add((key, result));
            if (Cache.Count > 6)
                Cache.RemoveAt(0);
        }
        return result;
    }

    private static ulong Fingerprint(float[] x)
    {
        ulong h = 1469598103934665603UL ^ (ulong)x.Length;
        for (int i = 0; i < x.Length; i++)   // every sample: a small edit (one muted hit) must change the key; 10 minutes of audio hashes in tens of milliseconds
            h = (h ^ (uint)BitConverter.SingleToInt32Bits(x[i])) * 1099511628211UL;
        return h;
    }

    // ------------------------------------------------------------------ main entry

    public static BeatResult Analyze(float[] x, int sampleRate, BeatOptions? options = null, double startSeconds = 0.0)
    {
        options ??= new BeatOptions();
        if (sampleRate < 8000)
            throw new ArgumentException("The sample rate has to be at least 8000 Hz.", nameof(sampleRate));
        double lo = Math.Clamp(options.MinBpm, 30.0, 300.0), hi = Math.Clamp(options.MaxBpm, lo + 10.0, 400.0);
        int perBar = Math.Clamp(options.BeatsPerBar, 2, 12);
        double step = Math.Clamp(options.EnergyStep, 0.05, 10.0);

        var result = new BeatResult
        {
            StartSeconds = startSeconds,
            Duration = x.Length / (double)sampleRate,
            EnergyStep = step,
            BeatsPerBar = perBar,
            EnergyDb = Energy(x, sampleRate, step),
        };

        double[] raw = OnsetEnvelope(x, sampleRate, out double rate);
        if (raw.Length < (int)(rate * 3))
        {
            result.Note = "The audio is shorter than 3 seconds: too little to find a tempo.";
            return result;
        }

        double[] env = Normalise(raw, rate);
        (double bpm, double conf) = Tempo(env, rate, lo, hi);

        // Noise and sustained tones have no peaks to count: their onset envelope is flat, so a "tempo" would be an accident
        double peaky = Max(raw) / Math.Max(1e-9, Mean(raw));
        conf *= Math.Clamp((peaky - 1.8) / 2.0, 0.0, 1.0);

        if (bpm > 0)
        {
            List<int> frames = RefineBeats(TrackBeats(env, rate, bpm), env);
            result.Bpm = bpm;
            result.Beats = new double[frames.Count];
            result.BeatStrengths = new double[frames.Count];
            for (int i = 0; i < frames.Count; i++)
            {
                result.Beats[i] = startSeconds + FrameTime(frames[i], sampleRate);
                result.BeatStrengths[i] = env[frames[i]];
            }
            result.DownbeatPhase = DownbeatPhase(result.BeatStrengths, perBar);

            var alts = new List<double>();
            foreach (double v in new[] { bpm / 2.0, bpm * 2.0 })
                if (v >= lo * 0.9 && v <= hi * 1.1)
                    alts.Add(Math.Round(v, 1));
            result.Alternatives = alts.ToArray();
        }
        result.Confidence = conf;
        if (bpm <= 0)
            result.Note = "No steady pulse found.";
        else if (conf < 0.4)
            result.Note = "Low confidence: the beats may not be real (free time, noise, sustained sounds, or too quiet).";

        foreach ((int frame, double strength) in Onsets(env, rate))
            result.Onsets.Add(new BeatOnset(startSeconds + FrameTime(frame, sampleRate), strength));

        foreach (BeatSection s in Sections(x, sampleRate, env, rate))
            result.Sections.Add(s with { Time = s.Time + startSeconds });

        return result;
    }

    // ------------------------------------------------------------------ onset envelope

    /// <summary>Spectral flux per 10 ms frame: how much the (log) spectrum below 8 kHz rose since the frame before.</summary>
    public static double[] OnsetEnvelope(float[] x, int sampleRate, out double frameRate)
    {
        int fft = FftSize(sampleRate), hop = HopOf(sampleRate);
        frameRate = sampleRate / (double)hop;
        int frames = x.Length >= fft ? (x.Length - fft) / hop + 1 : 0;
        var env = new double[frames];
        if (frames == 0)
            return env;

        int kmax = Math.Min(fft / 2, (int)(8000.0 * fft / sampleRate));
        var plan = new FftPlan(fft);
        var window = new double[fft];
        for (int i = 0; i < fft; i++)
            window[i] = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * i / fft);

        var re = new double[fft];
        var im = new double[fft];
        var prev = new double[kmax];
        var cur = new double[kmax];
        for (int f = 0; f < frames; f++)
        {
            int at = f * hop;
            for (int i = 0; i < fft; i++)
            {
                re[i] = x[at + i] * window[i];
                im[i] = 0.0;
            }
            plan.Transform(re, im);
            for (int k = 0; k < kmax; k++)
                cur[k] = Math.Log(1.0 + 100.0 * Math.Sqrt(re[k] * re[k] + im[k] * im[k]) / fft * 4.0);
            if (f > 0)
            {
                double sum = 0.0;
                for (int k = 0; k < kmax; k++)
                {
                    double d = cur[k] - prev[k];
                    if (d > 0.0)
                        sum += d;
                }
                env[f] = sum;
            }
            (prev, cur) = (cur, prev);
        }
        return env;
    }

    /// <summary>Removes the slowly moving average (so only peaks are left) and scales to unit spread.</summary>
    public static double[] Normalise(double[] env, double rate)
    {
        double[] mean = MovingMean(env, Math.Max(3, (int)(rate * 0.5)));
        var e = new double[env.Length];
        for (int i = 0; i < e.Length; i++)
            e[i] = Math.Max(env[i] - mean[i], 0.0);
        double m = Mean(e), sq = 0.0;
        foreach (double v in e)
            sq += (v - m) * (v - m);
        double sd = e.Length == 0 ? 0.0 : Math.Sqrt(sq / e.Length);
        if (sd > 1e-9)
            for (int i = 0; i < e.Length; i++)
                e[i] /= sd;
        return e;
    }

    /// <summary>Centred moving average whose window shrinks at the ends.</summary>
    public static double[] MovingMean(double[] v, int window)
    {
        int n = v.Length, h = window / 2;
        var c = new double[n + 1];
        for (int i = 0; i < n; i++)
            c[i + 1] = c[i] + v[i];
        var o = new double[n];
        for (int i = 0; i < n; i++)
        {
            int a = Math.Max(0, i - h), b = Math.Min(n, i + h + 1);
            o[i] = (c[b] - c[a]) / (b - a);
        }
        return o;
    }

    // ------------------------------------------------------------------ tempo

    /// <summary>BPM (0 when none) and a 0..1 confidence from the autocorrelation of the onset envelope.</summary>
    public static (double Bpm, double Confidence) Tempo(double[] env, double rate, double lo, double hi)
    {
        int n = env.Length;
        if (n < 8)
            return (0.0, 0.0);
        double mean = Mean(env);
        int m = 1;
        while (m < 2 * n)
            m <<= 1;
        var re = new double[m];
        var im = new double[m];
        for (int i = 0; i < n; i++)
            re[i] = env[i] - mean;
        var plan = new FftPlan(m);
        plan.Transform(re, im);
        for (int i = 0; i < m; i++)
        {
            re[i] = re[i] * re[i] + im[i] * im[i];   // power spectrum: real and symmetric, so a forward transform of it is m * the autocorrelation
            im[i] = 0.0;
        }
        plan.Transform(re, im);
        if (re[0] <= 0.0)
            return (0.0, 0.0);
        var ac = new double[n];
        for (int i = 0; i < n; i++)
            ac[i] = re[i] / re[0];

        int first = (int)(rate * 60.0 / hi), last = Math.Min(n - 1, (int)(rate * 60.0 / lo));
        first = Math.Max(first, 1);
        int count = last - first + 1;
        if (count < 3)
            return (0.0, 0.0);

        int best = 0;
        double bestScore = double.NegativeInfinity;
        for (int i = 0; i < count; i++)
        {
            int lag = first + i;
            double bpm = 60.0 * rate / lag;
            double prior = Math.Exp(-0.5 * Math.Pow(Math.Log2(bpm / 125.0) / 1.5, 2.0));
            double s = ac[lag];
            if (2 * lag < n)
                s += 0.5 * ac[2 * lag];   // a real beat repeats at twice its lag too: this lets it beat its own sub-multiples
            s *= prior;
            if (s > bestScore)
            {
                bestScore = s;
                best = i;
            }
        }

        double l = first + best;
        if (best > 0 && best < count - 1)
        {
            double a = ac[first + best - 1], b = ac[first + best], c = ac[first + best + 1];
            double den = a - 2.0 * b + c;
            if (Math.Abs(den) > 1e-12)
                l += 0.5 * (a - c) / den;   // parabola through the peak: finer than one frame
        }
        double conf = Math.Clamp((ac[first + best] - 0.15) / 0.35, 0.0, 1.0);
        return (60.0 * rate / l, conf);
    }

    // ------------------------------------------------------------------ beats

    /// <summary>Dynamic programming: best chain of frames, each on a strong onset and one period after the one before. Returns frame numbers.</summary>
    public static List<int> TrackBeats(double[] env, double rate, double bpm)
    {
        int n = env.Length;
        double period = 60.0 * rate / bpm;
        var score = (double[])env.Clone();
        var back = new int[n];
        Array.Fill(back, -1);
        int lo = Math.Max(1, (int)Math.Round(period * 0.5)), hi = (int)Math.Round(period * 2.0);
        for (int t = 0; t < n; t++)
        {
            double best = 0.0;
            int arg = -1;
            for (int p = Math.Max(0, t - hi); p <= t - lo; p++)
            {
                double lg = Math.Log((t - p) / period);
                double v = score[p] - Tight * lg * lg;
                if (arg < 0 || v > best)
                {
                    best = v;
                    arg = p;
                }
            }
            if (arg >= 0 && best > 0.0)
            {
                score[t] = env[t] + best;
                back[t] = arg;
            }
        }

        int tail = Math.Max(0, n - (int)period);
        int end = tail;
        for (int t = tail; t < n; t++)
            if (score[t] > score[end])
                end = t;

        var beats = new List<int>();
        for (int t = end; t >= 0; t = back[t])
            beats.Add(t);
        beats.Reverse();
        return beats;
    }

    /// <summary>Moves every beat to the strongest frame within 2 frames (20 ms); beats that collapse onto one frame are kept once.</summary>
    public static List<int> RefineBeats(List<int> beats, double[] env)
    {
        var o = new List<int>(beats.Count);
        foreach (int b in beats)
        {
            int a = Math.Max(0, b - 2), z = Math.Min(env.Length, b + 3), arg = a;
            for (int i = a; i < z; i++)
                if (env[i] > env[arg])
                    arg = i;
            if (o.Count == 0 || o[^1] != arg)
                o.Add(arg);
        }
        return o;
    }

    /// <summary>The position inside a bar (0..perBar-1) whose beats are on average the strongest: where the first bar starts, counted from the first beat found.</summary>
    public static int DownbeatPhase(double[] strengths, int perBar)
    {
        if (perBar < 2 || strengths.Length < 2 * perBar)
            return 0;
        int best = 0;
        double bestMean = double.NegativeInfinity;
        for (int p = 0; p < perBar; p++)
        {
            double sum = 0.0;
            int c = 0;
            for (int i = p; i < strengths.Length; i += perBar)
            {
                sum += strengths[i];
                c++;
            }
            double mean = sum / c;
            if (mean > bestMean)
            {
                bestMean = mean;
                best = p;
            }
        }
        return best;
    }

    // ------------------------------------------------------------------ onsets

    /// <summary>Peaks of the onset envelope that stand out from their surroundings, at least 50 ms apart. (frame, strength)</summary>
    public static List<(int Frame, double Strength)> Onsets(double[] env, double rate)
    {
        double[] mean = MovingMean(env, Math.Max(3, (int)(rate * 0.3)));
        var res = new List<(int, double)>();
        double last = -1e9;
        for (int i = 1; i < env.Length - 1; i++)
        {
            if (env[i] >= env[i - 1] && env[i] > env[i + 1] && env[i] > mean[i] + 0.5 && (i - last) / rate >= 0.05)
            {
                res.Add((i, env[i]));
                last = i;
            }
        }
        return res;
    }

    // ------------------------------------------------------------------ loudness and sections

    /// <summary>RMS loudness in dB per <paramref name="step"/> seconds (0 dB = full scale, floor -120).</summary>
    public static double[] Energy(float[] x, int sampleRate, double step)
    {
        int n = Math.Max(1, (int)(sampleRate * step));
        int count = x.Length / n;
        var db = new double[count];
        for (int i = 0; i < count; i++)
        {
            double sum = 0.0;
            for (int j = i * n; j < (i + 1) * n; j++)
                sum += (double)x[j] * x[j];
            db[i] = 20.0 * Math.Log10(Math.Max(Math.Sqrt(sum / n), 1e-6));
        }
        return db;
    }

    /// <summary>
    /// Section changes. Per second: loudness (dB), brightness (zero crossings) and onset activity, each scaled to a fixed unit (4 dB, x1.5, x1.7).
    /// Novelty at a second = distance between the average of the 4 seconds before and the 4 after; peaks above 1.0 and at least 8 s apart count.
    /// </summary>
    public static List<BeatSection> Sections(float[] x, int sampleRate, double[] env, double rate)
    {
        var res = new List<BeatSection>();
        int block = sampleRate, count = x.Length / block, win = SectionWindow;
        if (count < 2 * win + 2)
            return res;

        var feat = new double[count][];
        for (int i = 0; i < count; i++)
        {
            double sum = 0.0;
            int cross = 0;
            for (int j = i * block; j < (i + 1) * block; j++)
            {
                sum += (double)x[j] * x[j];
                if (j > i * block && (x[j] < 0f) != (x[j - 1] < 0f))
                    cross++;
            }
            double db = 20.0 * Math.Log10(Math.Max(1e-6, Math.Sqrt(sum / block)));
            double zc = cross / (double)(block - 1) * 100.0;
            int a = (int)(i * rate), b = Math.Min(env.Length, (int)((i + 1) * rate));
            double act = 0.0;
            if (b > a)
            {
                for (int k = a; k < b; k++)
                    act += env[k];
                act /= b - a;
            }
            feat[i] = [Math.Max(db, -70.0) / 4.0, Math.Log2(zc + 0.2) / 0.6, Math.Log2(act + 0.05) / 0.8];
        }

        var nov = new double[count];
        for (int i = win; i <= count - win; i++)
        {
            double d2 = 0.0;
            for (int d = 0; d < 3; d++)
            {
                double after = 0.0, before = 0.0;
                for (int k = 0; k < win; k++)
                {
                    after += feat[i + k][d];
                    before += feat[i - win + k][d];
                }
                double diff = (after - before) / win;
                d2 += diff * diff;
            }
            nov[i] = Math.Sqrt(d2);
        }

        var peaks = new List<int>();
        for (int i = 1; i < count - 1; i++)
            if (nov[i] >= nov[i - 1] && nov[i] > nov[i + 1] && nov[i] > SectionThreshold)
                peaks.Add(i);
        peaks.Sort((p, q) => nov[q] != nov[p] ? nov[q].CompareTo(nov[p]) : p.CompareTo(q));

        var chosen = new List<int>();
        foreach (int p in peaks)
        {
            bool free = true;
            foreach (int c in chosen)
                if (Math.Abs(p - c) < SectionMinGap)
                {
                    free = false;
                    break;
                }
            if (free)
                chosen.Add(p);
        }
        chosen.Sort();

        foreach (int p in chosen)
        {
            double after = 0.0, before = 0.0;
            for (int k = 0; k < win; k++)
            {
                after += feat[p + k][0];
                before += feat[p - win + k][0];
            }
            double dDb = (after - before) / win * 4.0;
            res.Add(new BeatSection(p, dDb > 2.0 ? "up" : dDb < -2.0 ? "down" : "change", nov[p]));
        }
        return res;
    }

    private static double Mean(double[] v)
    {
        if (v.Length == 0)
            return 0.0;
        double s = 0.0;
        foreach (double d in v)
            s += d;
        return s / v.Length;
    }

    private static double Max(double[] v)
    {
        double m = 0.0;
        foreach (double d in v)
            if (d > m)
                m = d;
        return m;
    }
}

/// <summary>Radix-2 complex FFT of a fixed power-of-two size (twiddles and bit reversal computed once).</summary>
internal sealed class FftPlan
{
    private readonly int _n;
    private readonly double[] _cos, _sin;
    private readonly int[] _rev;

    public FftPlan(int n)
    {
        if (n < 2 || (n & (n - 1)) != 0)
            throw new ArgumentException("The FFT size has to be a power of two.", nameof(n));
        _n = n;
        _cos = new double[n / 2];
        _sin = new double[n / 2];
        for (int i = 0; i < n / 2; i++)
        {
            _cos[i] = Math.Cos(2.0 * Math.PI * i / n);
            _sin[i] = -Math.Sin(2.0 * Math.PI * i / n);
        }
        _rev = new int[n];
        int bits = 0;
        while ((1 << bits) < n)
            bits++;
        for (int i = 0; i < n; i++)
        {
            int r = 0;
            for (int b = 0; b < bits; b++)
                if ((i & (1 << b)) != 0)
                    r |= 1 << (bits - 1 - b);
            _rev[i] = r;
        }
    }

    /// <summary>In place, forward (e^-i...), not normalised.</summary>
    public void Transform(double[] re, double[] im)
    {
        for (int i = 0; i < _n; i++)
        {
            int j = _rev[i];
            if (j > i)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }
        for (int size = 2; size <= _n; size <<= 1)
        {
            int half = size / 2, stride = _n / size;
            for (int start = 0; start < _n; start += size)
            {
                for (int k = 0; k < half; k++)
                {
                    double wr = _cos[k * stride], wi = _sin[k * stride];
                    int a = start + k, b = a + half;
                    double tr = re[b] * wr - im[b] * wi, ti = re[b] * wi + im[b] * wr;
                    re[b] = re[a] - tr;
                    im[b] = im[a] - ti;
                    re[a] += tr;
                    im[a] += ti;
                }
            }
        }
    }
}
