namespace SparkyEdit.Dev.SelfTests;

using SparkyEdit.Mcp;
using SparkyEdit.ScriptPanel.Api;
using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// <c>SparkyEdit.exe --beat-test</c> checks <c>analyze_audio</c> / <c>Sparky.Audio.Beats</c> without media files, a project or a GPU: the FFT, then the tempo, beat times,
/// bar starts, loudness and section changes on synthetic music (kicks, hats, noise) of known tempo, and the <see cref="BeatGrid"/> helpers. Exit code 0 = all passed.
/// The same cases pass in the Python reference the numbers were tuned with.
/// </summary>
public static class BeatSelfTest
{
    public const string Flag = "--beat-test";

    private const int Sr = 22050;
    private static int _failures;

    public static int Run(string[] args)
    {
        _ = args;
        TestFft();
        TestTempoAndBeats();
        TestDownbeats();
        TestSections();
        TestEdgeCases();
        TestGrid();

        Console.WriteLine(_failures == 0 ? "beat-test: all passed" : $"beat-test: {_failures} FAILED");
        return _failures == 0 ? 0 : 1;
    }

    private static void Check(string what, bool ok, string extra = "")
    {
        if (!ok)
            _failures++;
        Console.WriteLine((ok ? "  ok   " : "  FAIL ") + what + (extra.Length > 0 ? "  " + extra : string.Empty));
    }

    // ---------------------------------------------------------------- synthetic music

    private static double Gauss(Random rng) => Math.Sqrt(-2.0 * Math.Log(1.0 - rng.NextDouble())) * Math.Cos(2.0 * Math.PI * rng.NextDouble());

    private static void AddKick(float[] x, double time, double amp, int sr)
    {
        int start = (int)(time * sr), len = (int)(sr * 0.15);
        for (int i = 0; i < len && start + i < x.Length; i++)
        {
            double t = i / (double)sr;
            x[start + i] += (float)(amp * Math.Sin(2.0 * Math.PI * (140.0 * Math.Exp(-t * 25.0) + 40.0) * t) * Math.Exp(-t * 22.0));
        }
    }

    private static void AddHat(float[] x, double time, double amp, int sr, Random rng)
    {
        int start = (int)(time * sr), len = (int)(sr * 0.04);
        for (int i = 0; i < len && start + i < x.Length; i++)
            x[start + i] += (float)(amp * Gauss(rng) * Math.Exp(-i / (double)sr * 120.0));
    }

    /// <summary>A kick on every beat from <paramref name="offset"/>; quiet (x0.25) until <paramref name="loudAfter"/>; optional off-beat hats; every 4th kick extra loud from <paramref name="accentFirst"/>.</summary>
    private static (float[] Audio, List<double> Beats) Track(double bpm, double seconds, double offset, int sr = Sr, double loudAfter = 0.0, bool hats = false, int accentFirst = -1, int seed = 1)
    {
        var rng = new Random(seed);
        var x = new float[(int)(seconds * sr)];
        for (int i = 0; i < x.Length; i++)
            x[i] = (float)(0.01 * Gauss(rng));
        double period = 60.0 / bpm;
        var beats = new List<double>();
        int k = 0;
        for (double t = offset; t < seconds - 0.2; t += period, k++)
        {
            double amp = t >= loudAfter ? 1.0 : 0.25;
            AddKick(x, t, amp, sr);
            if (accentFirst >= 0 && (k - accentFirst) % 4 == 0)
                AddKick(x, t, 0.9, sr);
            if (hats && t >= loudAfter)
                AddHat(x, t + period / 2.0, 0.3, sr, rng);
            beats.Add(t);
        }
        return (x, beats);
    }

    private static double P95Error(IReadOnlyList<double> found, IReadOnlyList<double> truth)
    {
        if (found.Count == 0)
            return double.PositiveInfinity;
        double[] errs = truth.Select(t => found.Min(f => Math.Abs(f - t))).OrderBy(v => v).ToArray();
        return errs[(int)Math.Floor(0.95 * (errs.Length - 1))];
    }

    // ---------------------------------------------------------------- fft

    private static void TestFft()
    {
        const int n = 16;
        var rng = new Random(5);
        var re = new double[n];
        var im = new double[n];
        for (int i = 0; i < n; i++)
        {
            re[i] = rng.NextDouble() - 0.5;
            im[i] = rng.NextDouble() - 0.5;
        }
        var wantRe = new double[n];
        var wantIm = new double[n];
        for (int k = 0; k < n; k++)
            for (int j = 0; j < n; j++)
            {
                double ang = -2.0 * Math.PI * k * j / n;
                wantRe[k] += re[j] * Math.Cos(ang) - im[j] * Math.Sin(ang);
                wantIm[k] += re[j] * Math.Sin(ang) + im[j] * Math.Cos(ang);
            }
        new FftPlan(n).Transform(re, im);
        double worst = 0.0;
        for (int k = 0; k < n; k++)
            worst = Math.Max(worst, Math.Max(Math.Abs(re[k] - wantRe[k]), Math.Abs(im[k] - wantIm[k])));
        Check("fft: matches the direct DFT (16 points)", worst < 1e-9, $"worst {worst:0.#e+0}");

        bool threw = false;
        try { _ = new FftPlan(12); } catch (ArgumentException) { threw = true; }
        Check("fft: a size that is not a power of two is refused", threw);
    }

    // ---------------------------------------------------------------- tempo and beats

    private static void TestTempoAndBeats()
    {
        foreach ((double bpm, double offset) in new[] { (120.0, 0.23), (90.0, 0.5), (140.0, 0.1), (75.0, 0.0), (60.0, 0.4), (100.0, 0.0), (174.0, 0.31) })
        {
            (float[] audio, List<double> truth) = Track(bpm, 30.0, offset);
            BeatResult r = BeatAnalysis.Analyze(audio, Sr);
            bool half = Math.Abs(bpm - 174.0) < 0.1;   // 174 is read as 87 by default (a real half-time reading); the other reading must be offered
            bool tempoOk = r.Bpm is double b && (Math.Abs(b - bpm) / bpm < 0.01 || (half && Math.Abs(b - 87.0) < 1.5 && r.Alternatives.Any(a => Math.Abs(a - 174.0) < 2.0)));
            Check($"{bpm} BPM: tempo found", tempoOk, $"got {r.Bpm:0.##}, confidence {r.Confidence:0.##}");
            Check($"{bpm} BPM: confident", r.Confidence >= 0.8);

            if (half)
            {
                r = BeatAnalysis.Analyze(audio, Sr, new BeatOptions(MinBpm: 120.0));
                Check("174 BPM: min_bpm 120 gives the fast reading", r.Bpm is double f && Math.Abs(f - 174.0) < 2.0, $"got {r.Bpm:0.##}");
            }

            double p95 = P95Error(r.Beats, truth);
            Check($"{bpm} BPM: beats within 20 ms of the truth (95%)", p95 < 0.020, $"p95 {p95 * 1000:0} ms, {r.Beats.Length} beats for {truth.Count}");
        }

        // off-beat hats must not change the tempo
        (float[] hatAudio, _) = Track(128.0, 30.0, 0.2, hats: true);
        BeatResult withHats = BeatAnalysis.Analyze(hatAudio, Sr);
        Check("128 BPM with off-beat hats", withHats.Bpm is double h && Math.Abs(h - 128.0) < 1.5, $"got {withHats.Bpm:0.##}");

        // 44.1 kHz uses the larger FFT; timing must hold
        (float[] hi, List<double> truth441) = Track(120.0, 20.0, 0.23, 44100);
        BeatResult r441 = BeatAnalysis.Analyze(hi, 44100);
        double p441 = P95Error(r441.Beats, truth441);
        Check("44.1 kHz: tempo and timing", r441.Bpm is double v && Math.Abs(v - 120.0) < 1.2 && p441 < 0.020, $"got {r441.Bpm:0.##}, p95 {p441 * 1000:0} ms");

        // starting later: times are timeline times
        (float[] part, List<double> truthPart) = Track(120.0, 12.0, 0.2);
        BeatResult shifted = BeatAnalysis.Analyze(part, Sr, startSeconds: 10.0);
        double p = P95Error(shifted.Beats, truthPart.Select(t => t + 10.0).ToList());
        Check("start offset: beat times include it", p < 0.020, $"p95 {p * 1000:0} ms");
    }

    private static void TestDownbeats()
    {
        foreach (int first in new[] { 0, 2 })
        {
            (float[] audio, List<double> truth) = Track(120.0, 30.0, 0.2, accentFirst: first);
            BeatResult r = BeatAnalysis.Analyze(audio, Sr);
            int accentIndex = Array.FindIndex(r.Beats, b => Math.Abs(b - truth[first]) < 0.03);
            Check($"bar starts follow the accent (accent on beat {first})", accentIndex >= 0 && (accentIndex - r.DownbeatPhase) % 4 == 0, $"phase {r.DownbeatPhase}, accent at list index {accentIndex}");
        }
    }

    // ---------------------------------------------------------------- sections

    private static void TestSections()
    {
        (float[] audio, _) = Track(120.0, 40.0, 0.0, loudAfter: 20.0, hats: true);
        BeatResult r = BeatAnalysis.Analyze(audio, Sr);
        Check("section: the louder second half is found near 20 s", r.Sections.Any(s => Math.Abs(s.Time - 20.0) <= 2.5), string.Join(", ", r.Sections.Select(s => $"{s.Time:0} {s.Kind}")));
        Check("section: it is called 'up'", r.Sections.Any(s => Math.Abs(s.Time - 20.0) <= 2.5 && s.Kind == "up"));

        (float[] steady, _) = Track(120.0, 40.0, 0.0);
        Check("section: a steady track has none", BeatAnalysis.Analyze(steady, Sr).Sections.Count == 0);

        // loudness: the quiet half is far below the loud half
        double[] db = r.EnergyDb;
        double quiet = db.Take(db.Length / 4).Average(), loud = db.Skip(3 * db.Length / 4).Average();
        Check("loudness: the loud half is at least 6 dB above the quiet half", loud - quiet > 6.0, $"{quiet:0.#} dB -> {loud:0.#} dB");
    }

    // ---------------------------------------------------------------- edge cases

    private static void TestEdgeCases()
    {
        BeatResult silence = BeatAnalysis.Analyze(new float[Sr * 10], Sr);
        Check("silence: no tempo, no beats", silence.Bpm == null && silence.Beats.Length == 0);

        BeatResult tiny = BeatAnalysis.Analyze(new float[Sr / 2], Sr);
        Check("half a second: does not crash, says why", tiny.Bpm == null && tiny.Note != null);

        BeatResult empty = BeatAnalysis.Analyze([], Sr);
        Check("no samples: does not crash", empty.Bpm == null && empty.EnergyDb.Length == 0);

        var rng = new Random(3);
        var noise = new float[Sr * 15];
        for (int i = 0; i < noise.Length; i++)
            noise[i] = (float)(0.1 * Gauss(rng));
        BeatResult n = BeatAnalysis.Analyze(noise, Sr);
        Check("noise: low confidence", n.Confidence < 0.3, $"confidence {n.Confidence:0.##}");

        var pad = new float[Sr * 20];
        for (int i = 0; i < pad.Length; i++)
        {
            double t = i / (double)Sr;
            pad[i] = (float)(0.3 * Math.Sin(2.0 * Math.PI * 220.0 * t) + 0.2 * Math.Sin(2.0 * Math.PI * 330.0 * t));
        }
        Check("sustained tones: low confidence", BeatAnalysis.Analyze(pad, Sr).Confidence < 0.3);

        bool threw = false;
        try { BeatAnalysis.Analyze(new float[100], 4000); } catch (ArgumentException) { threw = true; }
        Check("a sample rate under 8000 Hz is refused", threw);

        (float[] audio, _) = Track(120.0, 12.0, 0.2);
        BeatResult a1 = BeatAnalysis.AnalyzeCached(audio, Sr), a2 = BeatAnalysis.AnalyzeCached(audio, Sr);
        Check("cache: the same audio gives the same result object", ReferenceEquals(a1, a2));
        audio[Sr + 37] += 0.5f;   // one sample
        Check("cache: edited audio is analysed again", !ReferenceEquals(a1, BeatAnalysis.AnalyzeCached(audio, Sr)));
    }

    // ---------------------------------------------------------------- BeatGrid

    private static BeatGrid Grid(params double[] times) => new(120.0, 0.9, times, times.Where((_, i) => i % 4 == 0).ToArray(), [], [], [], 30.0, null);

    private static void TestGrid()
    {
        BeatGrid g = Grid(1.0, 1.5, 2.0, 2.5, 3.0, 3.5, 4.0, 4.5);
        Check("grid: count, period, reliable", g.Count == 8 && Math.Abs(g.Period - 0.5) < 1e-9 && g.Reliable);
        Check("grid: Every(2) is the 1st, 3rd, 5th...", g.Every(2).SequenceEqual(new[] { 1.0, 2.0, 3.0, 4.0 }));
        Check("grid: Every(2, 1) is the 2nd, 4th...", g.Every(2, 1).SequenceEqual(new[] { 1.5, 2.5, 3.5, 4.5 }));
        Check("grid: Nearest", g.Nearest(2.2) == 2.0 && g.Nearest(2.3) == 2.5 && g.Nearest(0.0) == 1.0 && g.Nearest(99.0) == 4.5);
        Check("grid: Snap leaves far times alone", g.Snap(2.2) == 2.0 && g.Snap(2.25, 0.1) == 2.25);
        Check("grid: Next / Previous are strict", g.Next(2.0) == 2.5 && g.Previous(2.0) == 1.5 && double.IsNaN(g.Next(4.5)) && double.IsNaN(g.Previous(1.0)));
        Check("grid: Between is [from, to)", g.Between(2.0, 3.5).SequenceEqual(new[] { 2.0, 2.5, 3.0 }));
        Check("grid: Frames at 30 fps", g.Frames.SequenceEqual(new[] { 30, 45, 60, 75, 90, 105, 120, 135 }));
        Check("grid: Downbeats", g.Downbeats.SequenceEqual(new[] { 1.0, 3.0 }));

        IReadOnlyList<BeatSpan> spans = g.Spans(every: 2, endTime: 5.0);
        Check("grid: Spans(2) run beat to beat, the last one to endTime", spans.Count == 4 && spans[0] == new BeatSpan(0, 1.0, 2.0) && spans[3] == new BeatSpan(3, 4.0, 5.0));
        Check("grid: Spans without endTime leave the last beat open", g.Spans(every: 2).Count == 3);
        Check("grid: Spans stop at endTime", g.Spans(1, 0, 2.2).Count == 3 && g.Spans(1, 0, 2.2)[2].End == 2.2);

        bool threw = false;
        try { _ = g.Every(0); } catch (ArgumentOutOfRangeException) { threw = true; }
        Check("grid: Every(0) is refused", threw);
        threw = false;
        try { _ = g[99]; } catch (ArgumentOutOfRangeException) { threw = true; }
        Check("grid: an index past the end is refused", threw);

        BeatGrid none = new(0, 0, [], [], [], [], [], 30.0, "No steady pulse found.");
        Check("grid: an empty grid is safe", none.Count == 0 && !none.Reliable && double.IsNaN(none.Nearest(1.0)) && none.Spans().Count == 0 && none.Every(2).Count == 0);
    }
}
