namespace SparkyEdit.SilencePanel;

using SparkyEdit.PlaybackPipeline.AudioOutput;
using System;
using System.Collections.Generic;

/// <summary>One stretch of silence to remove, in timeline frames: [StartFrame, EndFrame).</summary>
internal readonly record struct SilenceCut(int StartFrame, int EndFrame);

/// <summary>What the sliders of the Silence tab say.</summary>
/// <param name="ThresholdDb">Anything quieter than this (dBFS, RMS of a 10 ms window) counts as silence.</param>
/// <param name="MinSilenceMs">A quiet stretch must last at least this long before it is cut (measured before the padding is taken off).</param>
/// <param name="PaddingMs">Silence kept on each side of a sound, so words do not start / stop abruptly.</param>
/// <param name="MinSoundMs">A sound shorter than this (a click, a breath) counts as silence too.</param>
internal sealed record SilenceSettings(double ThresholdDb, double MinSilenceMs, double PaddingMs, double MinSoundMs);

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
}
