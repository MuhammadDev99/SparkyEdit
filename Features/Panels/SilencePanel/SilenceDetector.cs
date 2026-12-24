namespace SparkyEdit.SilencePanel;

using SparkyEdit.PlaybackPipeline.AudioOutput;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

/// <summary>One stretch of silence to remove, in timeline frames: [StartFrame, EndFrame).</summary>
internal readonly record struct SilenceCut(int StartFrame, int EndFrame);

/// <summary>What the sliders of the Silence tab say.</summary>
/// <param name="ThresholdDb">Anything quieter than this (dBFS, RMS of a 10 ms window) counts as silence.</param>
/// <param name="MinSilenceMs">A quiet stretch must last at least this long before it is cut (measured before the padding is taken off).</param>
/// <param name="PaddingMs">Silence kept on each side of a sound, so words do not start / stop abruptly.</param>
/// <param name="MinSoundMs">A sound shorter than this (a click, a breath) counts as silence too.</param>
internal sealed record SilenceSettings(double ThresholdDb, double MinSilenceMs, double PaddingMs, double MinSoundMs);

/// <summary>One spoken word from an AI transcription worker, in seconds from the start of the clip.</summary>
internal readonly record struct SpeechWord(string Word, double StartSec, double EndSec);

/// <summary>Settings for the AI tab of Trim Silence.</summary>
internal sealed record AiSilenceSettings(double MinPauseMs, double PaddingMs, bool CutFillers);

/// <summary>
/// Finds the silent stretches of an audio clip. Two steps so the sliders stay instant: <see cref="Envelope"/> reads the audio once
/// (the level of every 10 ms of the clip, as the clip plays it: trimmed, sped up, reversed) and <see cref="FindCuts"/> works on
/// that envelope, which is cheap to repeat whenever a slider moves. No UI and no editor state in here.
/// </summary>
internal static class SilenceDetector
{
    public const double WindowSeconds = 0.010;
    public const double FloorDb = -120.0;

    /// <summary>
    /// RMS level in dBFS of every 10 ms window of the clip's timeline duration, from the conformed WAV of its asset.
    /// Window 0 is the clip's first 10 ms as it plays. Null when the WAV cannot be opened. Runs on any thread (it opens its own mapping).
    /// </summary>
    public static float[]? Envelope(string wavPath, int sourceIn, int duration, double speed, bool reversed, double fps)
    {
        if (duration <= 0 || fps <= 0)
            return [];
        if (speed <= 0 || double.IsNaN(speed) || double.IsInfinity(speed))
            speed = 1.0;

        WavSource? src = WavSource.Open(wavPath);
        if (src == null)
            return null;

        try
        {
            double durSec = duration / fps;
            int n = (int)Math.Ceiling((durSec / WindowSeconds) - 1e-9);
            if (n <= 0)
                return [];

            // Source seconds at t seconds into the clip (same mapping as AudioPlanBuilder.ClipMap)
            double origin = reversed ? (sourceIn + (duration * speed)) / fps : sourceIn / fps;
            double dir = reversed ? -speed : speed;
            double rate = src.SampleRate;

            var db = new float[n];
            for (int w = 0; w < n; w++)
            {
                double t0 = w * WindowSeconds;
                double t1 = Math.Min((w + 1) * WindowSeconds, durSec);
                double s0 = origin + (dir * t0);
                double s1 = origin + (dir * t1);
                if (s0 > s1)
                    (s0, s1) = (s1, s0);

                long p0 = (long)Math.Floor(s0 * rate);
                long p1 = (long)Math.Ceiling(s1 * rate);
                if (p1 <= p0)
                    p1 = p0 + 1;

                long stride = Math.Max(1L, (p1 - p0) / 480); // a sped up clip covers a lot of samples per window: a few hundred taps are plenty for a level
                double sum = 0.0;
                int count = 0;
                for (long p = p0; p < p1; p += stride)
                {
                    src.Read(p, out float l, out float r);
                    sum += 0.5 * (((double)l * l) + ((double)r * r));
                    count++;
                }

                double power = count > 0 ? sum / count : 0.0;
                db[w] = power <= 1e-12 ? (float)FloorDb : (float)(10.0 * Math.Log10(power));
            }

            return db;
        }
        finally
        {
            src.Dispose();
        }
    }

    /// <summary>
    /// The stretches to remove from a clip that starts at <paramref name="clipStart"/> and ends at <paramref name="clipEnd"/> (timeline frames),
    /// from its <paramref name="db"/> envelope. Silence at the head or tail of the clip is cut right up to the clip's edge; silence between sounds
    /// is cut but keeps <see cref="SilenceSettings.PaddingMs"/> on each side.
    /// </summary>
    public static List<SilenceCut> FindCuts(float[] db, int clipStart, int clipEnd, double fps, SilenceSettings s)
    {
        var cuts = new List<SilenceCut>();
        int n = db.Length;
        if (n == 0 || fps <= 0 || clipEnd <= clipStart)
            return cuts;

        double windowMs = WindowSeconds * 1000.0;
        var silent = new bool[n];
        for (int i = 0; i < n; i++)
            silent[i] = db[i] < s.ThresholdDb;

        // A sound shorter than the limit is not a sound (a click, a lip smack): it joins the silence around it
        int minSoundWin = (int)Math.Round(s.MinSoundMs / windowMs);
        if (minSoundWin > 1)
        {
            int i = 0;
            while (i < n)
            {
                if (silent[i])
                {
                    i++;
                    continue;
                }

                int a = i;
                while (i < n && !silent[i])
                    i++;
                if (i - a < minSoundWin)
                {
                    for (int k = a; k < i; k++)
                        silent[k] = true;
                }
            }
        }

        int minSilenceWin = Math.Max(1, (int)Math.Round(s.MinSilenceMs / windowMs));
        int padWin = Math.Max(0, (int)Math.Round(s.PaddingMs / windowMs));

        int j = 0;
        while (j < n)
        {
            if (!silent[j])
            {
                j++;
                continue;
            }

            int a = j;
            while (j < n && silent[j])
                j++;
            int b = j; // [a, b) is quiet

            if (b - a < minSilenceWin)
                continue;

            int ca = a == 0 ? 0 : a + padWin; // padding only where a sound is next to the silence
            int cb = b == n ? n : b - padWin;
            if (cb <= ca)
                continue;

            int fa = ca == 0 ? clipStart : clipStart + (int)Math.Ceiling((ca * WindowSeconds * fps) - 1e-6);
            int fb = cb == n ? clipEnd : clipStart + (int)Math.Floor((cb * WindowSeconds * fps) + 1e-6);
            fa = Math.Max(fa, clipStart);
            fb = Math.Min(fb, clipEnd);
            if (fb - fa < 1)
                continue;

            cuts.Add(new SilenceCut(fa, fb));
        }

        return cuts;
    }

    private static readonly HashSet<string> FillerBrackets = new(StringComparer.OrdinalIgnoreCase)
    {
        "[uh]", "[um]", "[lipsmack]", "[breath]", "[throatclearing]",
    };

    private static readonly Regex FillerRegex = new(
        @"^\[?(uh+|um+|umm+|erm+|hmm+|ah+|eh+|mm+)\]?[.,!?]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static bool IsFillerToken(string word)
    {
        string t = word.Trim();
        if (t.Length == 0)
            return true;
        if (FillerBrackets.Contains(t) || FillerRegex.IsMatch(t))
            return true;
        return t.Length > 1 && t.EndsWith('-');
    }

    /// <summary>
    /// Computes silence cuts from AI word timestamps or VAD speech islands. Keeps every non-filler word (plus <see cref="AiSilenceSettings.PaddingMs"/>
    /// on each side) and cuts any gap between kept words of at least <see cref="AiSilenceSettings.MinPauseMs"/>, plus leading/trailing silence.
    /// When <paramref name="snapToSilence"/> is true and <paramref name="db"/> is provided, speech runs are snapped outward to sustained silence
    /// (30 ms below auto-calibrated threshold, or deepest dB valley) so ASR timestamps do not chop trailing consonants.
    /// </summary>
    public static List<SilenceCut> FindSpeechCuts(
        IReadOnlyList<SpeechWord> words,
        float[]? db,
        int clipStart,
        int clipEnd,
        double fps,
        AiSilenceSettings s,
        bool snapToSilence = true)
    {
        var cuts = new List<SilenceCut>();
        if (words.Count == 0 || fps <= 0 || clipEnd <= clipStart)
            return cuts;

        double durSec = (clipEnd - clipStart) / fps;
        double minPauseSec = Math.Max(0.05, s.MinPauseMs / 1000.0);
        double padSec = Math.Max(0.0, s.PaddingMs / 1000.0);

        // 1. Collect words sorted by start time, tracking whether each word is kept
        var ordered = new List<(double Start, double End, bool Keep)>(words.Count);
        foreach (SpeechWord w in words)
        {
            bool keep = !s.CutFillers || !IsFillerToken(w.Word);
            double ws = Math.Clamp(w.StartSec, 0.0, durSec);
            double we = Math.Clamp(Math.Max(w.EndSec, ws), 0.0, durSec);
            if (we > ws || ws < durSec)
                ordered.Add((ws, Math.Max(we, Math.Min(durSec, ws + 0.02)), keep));
        }

        ordered.Sort((a, b) => a.Start.CompareTo(b.Start));
        if (!ordered.Any(x => x.Keep))
            return cuts;

        // 2. Group contiguous kept words into speech runs (merging when no filler was dropped between them and gap < minPauseSec)
        var runs = new List<(int First, int Last, double Start, double End)>();
        int rFirst = -1, rLast = -1;
        double rStart = 0, rEnd = 0;

        for (int i = 0; i < ordered.Count; i++)
        {
            if (!ordered[i].Keep)
                continue;

            if (rFirst < 0)
            {
                rFirst = rLast = i;
                rStart = ordered[i].Start;
                rEnd = ordered[i].End;
                continue;
            }

            bool droppedBetween = false;
            for (int m = rLast + 1; m < i; m++)
            {
                if (!ordered[m].Keep) { droppedBetween = true; break; }
            }

            if (!droppedBetween && (ordered[i].Start - rEnd) < minPauseSec)
            {
                rLast = i;
                rEnd = Math.Max(rEnd, ordered[i].End);
            }
            else
            {
                runs.Add((rFirst, rLast, rStart, rEnd));
                rFirst = rLast = i;
                rStart = ordered[i].Start;
                rEnd = ordered[i].End;
            }
        }
        if (rFirst >= 0)
            runs.Add((rFirst, rLast, rStart, rEnd));

        // 3. Optionally snap each run's start/end into sustained silence using the clip's 10 ms dB envelope
        var finalRuns = new List<(double Start, double End)>(runs.Count);
        bool doSnap = snapToSilence && db != null && db.Length >= 3;
        double silenceDb = -40.0;
        if (doSnap)
        {
            float[] sorted = (float[])db!.Clone();
            Array.Sort(sorted);
            float p10 = sorted[(int)(sorted.Length * 0.10)];
            float p90 = sorted[(int)(sorted.Length * 0.90)];
            silenceDb = Math.Clamp(Math.Max(p10 + 9.5, p90 - 22.0), -55.0, -28.0);
        }

        for (int r = 0; r < runs.Count; r++)
        {
            var run = runs[r];
            double s0 = run.Start;
            double e0 = run.End;

            if (doSnap)
            {
                bool droppedBefore = run.First > 0 && !ordered[run.First - 1].Keep;
                bool droppedAfter = run.Last + 1 < ordered.Count && !ordered[run.Last + 1].Keep;

                double safeLeft = 0.0;
                if (droppedBefore)
                {
                    var prev = ordered[run.First - 1];
                    safeLeft = Math.Max(0.0, Math.Max(prev.End - 0.02, (prev.Start + prev.End) * 0.5));
                }
                else if (r > 0)
                {
                    safeLeft = runs[r - 1].End;
                }

                double safeRight = durSec;
                if (droppedAfter)
                {
                    var nxt = ordered[run.Last + 1];
                    safeRight = Math.Min(durSec, Math.Min(nxt.Start + 0.02, (nxt.Start + nxt.End) * 0.5));
                }
                else if (r + 1 < runs.Count)
                {
                    safeRight = runs[r + 1].Start;
                }

                s0 = SnapDbStart(db!, s0, safeLeft, silenceDb);
                e0 = SnapDbEnd(db!, e0, safeRight, silenceDb);
            }

            if (e0 > s0)
                finalRuns.Add((s0, e0));
        }

        if (finalRuns.Count == 0)
            return cuts;

        // 4. Emit cuts for leading silence, gaps >= minPauseSec (skipping micro-cuts < 0.14s), and trailing silence
        const double MinMicroCutSec = 0.14;

        void AddCutSec(double a, double b, bool edgeStart, bool edgeEnd)
        {
            if (b - a < minPauseSec)
                return;
            double ca = edgeStart ? 0.0 : a + padSec;
            double cb = edgeEnd ? durSec : b - padSec;
            if (cb <= ca)
                return;
            if (!edgeStart && !edgeEnd && (cb - ca) < MinMicroCutSec)
                return;

            int fa = edgeStart ? clipStart : clipStart + (int)Math.Ceiling((ca * fps) - 1e-6);
            int fb = edgeEnd ? clipEnd : clipStart + (int)Math.Floor((cb * fps) + 1e-6);
            fa = Math.Max(fa, clipStart);
            fb = Math.Min(fb, clipEnd);
            if (fb - fa < 1)
                return;

            if (cuts.Count > 0 && fa <= cuts[^1].EndFrame)
                cuts[^1] = new SilenceCut(cuts[^1].StartFrame, Math.Max(cuts[^1].EndFrame, fb));
            else
                cuts.Add(new SilenceCut(fa, fb));
        }

        AddCutSec(0.0, finalRuns[0].Start, edgeStart: true, edgeEnd: false);

        double prevEnd = finalRuns[0].End;
        for (int i = 1; i < finalRuns.Count; i++)
        {
            if (finalRuns[i].Start > prevEnd)
                AddCutSec(prevEnd, finalRuns[i].Start, edgeStart: false, edgeEnd: false);
            if (finalRuns[i].End > prevEnd)
                prevEnd = finalRuns[i].End;
        }

        AddCutSec(prevEnd, durSec, edgeStart: false, edgeEnd: true);

        return cuts;
    }

    private static double SnapDbEnd(float[] db, double t, double maxRight, double silenceDb)
    {
        double limit = Math.Min(t + 1.0, maxRight);
        if (limit <= t)
            return Math.Max(0.0, maxRight);

        int i0 = Math.Clamp((int)Math.Round(t / WindowSeconds), 0, db.Length - 1);
        int i1 = Math.Clamp((int)Math.Round(limit / WindowSeconds), i0, db.Length - 1);

        for (int i = i0; i <= i1 - 2; i++)
        {
            if (db[i] <= silenceDb && db[i + 1] <= silenceDb && db[i + 2] <= silenceDb)
                return Math.Min(maxRight, i * WindowSeconds + 0.03);
        }

        int minIdx = i0;
        float minVal = db[i0];
        for (int i = i0 + 1; i <= i1; i++)
        {
            if (db[i] < minVal) { minVal = db[i]; minIdx = i; }
        }
        return Math.Min(maxRight, minIdx * WindowSeconds);
    }

    private static double SnapDbStart(float[] db, double t, double minLeft, double silenceDb)
    {
        double limit = Math.Max(t - 0.35, minLeft);
        if (limit >= t)
            return Math.Max(0.0, minLeft);

        int i1 = Math.Clamp((int)Math.Round(t / WindowSeconds), 0, db.Length - 1);
        int i0 = Math.Clamp((int)Math.Round(limit / WindowSeconds), 0, i1);

        for (int i = i1; i >= i0 + 2; i--)
        {
            if (db[i] <= silenceDb && db[i - 1] <= silenceDb && db[i - 2] <= silenceDb)
                return Math.Max(minLeft, i * WindowSeconds - 0.03);
        }

        int minIdx = i1;
        float minVal = db[i1];
        for (int i = i1 - 1; i >= i0; i--)
        {
            if (db[i] < minVal) { minVal = db[i]; minIdx = i; }
        }
        return Math.Max(minLeft, minIdx * WindowSeconds);
    }

    /// <summary>
    /// Hybrid Silero VAD + CrisperWhisper cut planner: Silero's 1 ms RMS-refined speech islands define
    /// the exact cut boundaries (guaranteeing zero mid-word cuts), and when <paramref name="crisperWords"/>
    /// is supplied with <see cref="AiSilenceSettings.CutFillers"/> enabled, any island whose assigned
    /// words are all fillers/stutters is dropped cleanly.
    /// </summary>
    public static List<SilenceCut> FindSileroHybridCuts(
        IReadOnlyList<SpeechWord> islands,
        IReadOnlyList<SpeechWord>? crisperWords,
        int clipStart,
        int clipEnd,
        double fps,
        AiSilenceSettings s)
    {
        if (islands.Count == 0 || fps <= 0 || clipEnd <= clipStart)
            return [];

        if (!s.CutFillers || crisperWords == null || crisperWords.Count == 0)
            return FindSpeechCuts(islands, db: null, clipStart, clipEnd, fps, s with { CutFillers = false }, snapToSilence: false);

        var assignedCount = new int[islands.Count];
        var hasRealWord = new bool[islands.Count];

        foreach (SpeechWord w in crisperWords)
        {
            double mid = (w.StartSec + w.EndSec) * 0.5;
            int bestIdx = -1;
            for (int i = 0; i < islands.Count; i++)
            {
                if (mid >= islands[i].StartSec && mid <= islands[i].EndSec)
                {
                    bestIdx = i;
                    break;
                }
            }
            if (bestIdx < 0)
            {
                double bestDist = 0.25;
                for (int i = 0; i < islands.Count; i++)
                {
                    double d = Math.Min(Math.Abs(mid - islands[i].StartSec), Math.Abs(mid - islands[i].EndSec));
                    if (d < bestDist)
                    {
                        bestDist = d;
                        bestIdx = i;
                    }
                }
            }
            if (bestIdx < 0)
                continue;

            assignedCount[bestIdx]++;
            if (!IsFillerToken(w.Word))
                hasRealWord[bestIdx] = true;
        }

        var keptIslands = new List<SpeechWord>(islands.Count);
        for (int i = 0; i < islands.Count; i++)
        {
            // Drop islands where CrisperWhisper found only fillers/stutters
            if (assignedCount[i] > 0 && !hasRealWord[i])
                continue;
            keptIslands.Add(islands[i]);
        }

        return FindSpeechCuts(keptIslands, db: null, clipStart, clipEnd, fps, s with { CutFillers = false }, snapToSilence: false);
    }
}
