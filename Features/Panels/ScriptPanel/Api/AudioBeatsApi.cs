namespace SparkyEdit.ScriptPanel.Api;

using SparkyEdit.Mcp;
using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// <c>Sparky.Audio.Beats(...)</c>: the beats of the timeline's audio for scripts. The methods of this class belong on the script API's existing audio object
/// (or expose this class as <c>Sparky.Audio</c> if there is none); see Stage3/README_STAGE3.md.
/// Runs on the thread the script runs on and takes about a second per 3 minutes of audio; the result is cached, so asking twice is free.
/// </summary>
public sealed class AudioBeatsApi
{
    /// <summary>
    /// Finds the beats of what is audible between <paramref name="start"/> and <paramref name="end"/> (timeline seconds; default: the whole timeline, up to 10 minutes).
    /// If the tempo comes out half or double what you hear, narrow <paramref name="minBpm"/> / <paramref name="maxBpm"/>: the grid's <c>Alternatives</c> lists the other readings.
    /// Returns an empty grid (Count 0, Reliable false) when the audio has no steady pulse; read its <c>Note</c>.
    /// </summary>
    public BeatGrid Beats(double? start = null, double? end = null, double minBpm = 55.0, double maxBpm = 200.0, int beatsPerBar = 4)
    {
        double s = start ?? 0.0;
        double e = end ?? Ui.Run(AudioHooks.TimelineEndSeconds);
        if (!double.IsFinite(s) || !double.IsFinite(e) || s < 0 || e <= s)
            throw new ArgumentException("start and end have to be seconds with start 0 or more and end after start (the timeline may be empty).");
        if (e - s > 600.0)
            throw new ArgumentException($"At most 600 seconds of audio at once; ask for a part with start / end ({e - s:0} s requested).");

        MixdownPlan? plan = Ui.Run(() => AudioHooks.PlanMixdown(s, e));
        MixdownResult? mix = plan == null ? null : AudioHooks.RenderMixdown(plan, Ui.Cancel);
        if (mix == null || mix.Mono.Length == 0)
            return new BeatGrid(0, 0, [], [], [], [], [], ApiUtil.Fps(), "Nothing is audible in that range.");

        BeatResult r = BeatAnalysis.AnalyzeCached(mix.Mono, mix.SampleRate, new BeatOptions(minBpm, maxBpm, 0.5, beatsPerBar), mix.StartSeconds);
        return new BeatGrid(
            r.Bpm ?? 0.0,
            r.Confidence,
            r.Beats,
            r.Downbeats(),
            r.Onsets.Select(o => o.Time).ToArray(),
            r.Sections.Select(x => x.Time).ToArray(),
            r.Alternatives,
            ApiUtil.Fps(),
            r.Note);
    }

    /// <summary>Puts a timeline marker on every <paramref name="every"/>th beat (or bar start when <paramref name="bars"/>), in the script's undo step. Returns how many were added.</summary>
    public int AddBeatMarkers(BeatGrid grid, int every = 1, string label = "beat", bool bars = false)
    {
        if (grid == null)
            throw new ArgumentNullException(nameof(grid));
        if (every < 1)
            throw new ArgumentOutOfRangeException(nameof(every), "every has to be 1 or more.");
        double[] source = bars ? grid.Downbeats : grid.Times;
        var times = new List<double>();
        for (int i = 0; i < source.Length && times.Count < 500; i += every)
            times.Add(source[i]);
        return times.Count == 0 ? 0 : Ui.Run(() => AudioHooks.AddMarkers(times, label));
    }
}
