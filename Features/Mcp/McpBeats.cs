namespace SparkyEdit.Mcp;

using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// The agent's EARS. <c>analyze_audio</c> mixes what is audible on the timeline, finds the tempo, the beat times, the strong hits, the loudness over time and the
/// big section changes (<see cref="BeatAnalysis"/>), and answers in plain numbers so "cut on every second beat" needs no guessing. Optionally drops markers on the beats.
/// The only editor-specific parts are the two methods of <see cref="AudioHooks"/>.
/// </summary>
internal static class McpBeats
{
    private const double MaxRangeSeconds = 600.0;
    private const int MaxBeatsListed = 240;
    private const int MaxOnsetsListed = 60;
    private const int MaxEnergyCells = 400;
    private const int MaxMarkers = 500;

    public static void Register(McpTools tools)
    {
        tools.AddExternal("analyze_audio",
            "Listens to the timeline's audio and returns its RHYTHM as numbers: tempo (BPM) with a confidence, every beat time, the first beat of each bar (a guess), strong hits that are not on the beat, " +
            "the loudness over time (digits 0-9, 9 = loudest) and big section changes (a drop, a breakdown) with 'up' / 'down'. Times are timeline seconds, so they can be used directly in run_script " +
            "(in a script the same data is Sparky.Audio.Beats()). Use it BEFORE cutting to music: place cuts on beats, not by eye. " +
            "If the BPM is half or double what you hear, pass min_bpm / max_bpm (the result lists the other readings). Confidence under 0.4 means the beats are a guess. " +
            "Changes nothing unless 'markers' is set. Whole-timeline audio only (up to 10 minutes per call); use start / end for a part.",
            """
            {
              "type": "object",
              "properties": {
                "start": { "type": "number", "description": "Seconds (default 0)." },
                "end": { "type": "number", "description": "Seconds (default: the end of the last clip). At most 600 s after start." },
                "min_bpm": { "type": "number", "description": "Lowest tempo to consider (default 55)." },
                "max_bpm": { "type": "number", "description": "Highest tempo to consider (default 200). Raise min_bpm to 100 to get 174 instead of 87; lower max_bpm to 110 to get 87 instead of 174." },
                "beats_per_bar": { "type": "integer", "minimum": 2, "maximum": 12, "description": "For the bar starts (default 4)." },
                "energy_step": { "type": "number", "description": "Seconds per loudness digit (default 0.5; made larger automatically for long ranges)." },
                "markers": { "type": "string", "enum": ["none", "beats", "bars"], "description": "Also add timeline markers on the beats or on the bar starts (default none). One undo step." },
                "marker_every": { "type": "integer", "minimum": 1, "maximum": 64, "description": "With markers: only every Nth beat / bar (default 1)." },
                "marker_label": { "type": "string", "description": "With markers: the marker name (default 'beat' or 'bar')." }
              }
            }
            """,
            (a, ct) => McpCreate.RunGated(() => AnalyzeAsync(a, ct), ct));
    }

    private static async Task<McpResult> AnalyzeAsync(JObject a, CancellationToken ct)
    {
        double start = Args.Num(a, "start") ?? 0.0;
        double? endArg = Args.Num(a, "end");
        if (!double.IsFinite(start) || start < 0 || (endArg != null && !double.IsFinite(endArg.Value)))
            return McpResult.Error("start and end have to be seconds, start 0 or more.");

        string markers = (Args.Str(a, "markers") ?? "none").ToLowerInvariant();
        if (markers is not ("none" or "beats" or "bars"))
            return McpResult.Error("markers has to be none, beats or bars.");

        double end = endArg ?? await McpCreate.OnUiAsync(() => Task.FromResult(AudioHooks.TimelineEndSeconds()));
        if (end <= start)
            return McpResult.Error(endArg == null ? "The timeline is empty, or start is after its end." : "end has to be after start.");
        if (end - start > MaxRangeSeconds)
            return McpResult.Error($"That is {Fmt(end - start, 0)} s of audio; at most {MaxRangeSeconds:0} s per call. Pass start and end for a part.");

        var options = new BeatOptions(
            MinBpm: Args.Num(a, "min_bpm") ?? 55.0,
            MaxBpm: Args.Num(a, "max_bpm") ?? 200.0,
            EnergyStep: Args.Num(a, "energy_step") ?? 0.5,
            BeatsPerBar: Args.Int(a, "beats_per_bar") ?? 4);

        MixdownResult? mix = null;
        try
        {
            MixdownPlan? plan = await McpCreate.OnUiAsync(() => Task.FromResult(AudioHooks.PlanMixdown(start, end)));
            if (plan != null)
                mix = await Task.Run(() => AudioHooks.RenderMixdown(plan, ct), ct);
        }
        catch (InvalidOperationException ex)
        {
            return McpResult.Error(ex.Message);
        }
        if (mix == null || mix.Mono.Length == 0)
            return McpResult.Error($"Nothing is audible on the timeline between {Fmt(start)} s and {Fmt(end)} s (no audio clips, muted, or silent).");

        BeatResult r = await Task.Run(() => BeatAnalysis.AnalyzeCached(mix.Mono, mix.SampleRate, options, mix.StartSeconds), ct);

        var sb = new StringBuilder();
        Describe(sb, r);

        if (markers != "none")
        {
            double[] source = markers == "bars" ? r.Downbeats() : r.Beats;
            if (source.Length == 0)
                sb.AppendLine().AppendLine("No markers added: there are no beats to mark.");
            else
            {
                int every = Math.Clamp(Args.Int(a, "marker_every") ?? 1, 1, 64);
                string label = Args.Str(a, "marker_label") is { Length: > 0 } l ? l : markers == "bars" ? "bar" : "beat";
                var times = new List<double>();
                for (int i = 0; i < source.Length && times.Count < MaxMarkers; i += every)
                    times.Add(source[i]);
                try
                {
                    int added = await McpCreate.OnUiAsync(() => Task.FromResult(AudioHooks.AddMarkers(times, label)));
                    sb.AppendLine().Append($"Added {added} marker(s) named \"{label}\" ({markers}, every {every}) as one undo step.");
                    if (r.Confidence < 0.4)
                        sb.Append(" Note: confidence is low, so check them with screenshot_strip / listen before relying on them.");
                    sb.AppendLine();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    sb.AppendLine().AppendLine("Markers NOT added: " + ex.Message);
                }
            }
        }
        return McpResult.Text(sb.ToString().TrimEnd());
    }

    // ------------------------------------------------------------------ text

    private static void Describe(StringBuilder sb, BeatResult r)
    {
        double end = r.StartSeconds + r.Duration;
        sb.AppendLine($"Audio {Fmt(r.StartSeconds)}-{Fmt(end)} s (mix of everything audible, timeline seconds).");

        if (r.Bpm is double bpm)
        {
            sb.AppendLine($"Tempo: {Fmt(bpm, 1)} BPM (one beat = {Fmt(60.0 / bpm, 3)} s), confidence {Fmt(r.Confidence, 2)}." +
                          (r.Alternatives.Length > 0 ? $" Other readings of the same music: {string.Join(" or ", r.Alternatives.Select(v => Fmt(v, 1)))} BPM (set min_bpm / max_bpm to choose)." : string.Empty));
        }
        else
            sb.AppendLine("Tempo: none found.");
        if (r.Note != null)
            sb.AppendLine("Note: " + r.Note);

        if (r.Beats.Length > 0)
        {
            sb.AppendLine($"Beats ({r.Beats.Length}), seconds: {List(r.Beats, MaxBeatsListed, 2)}");
            double[] bars = r.Downbeats();
            sb.AppendLine($"Bar starts ({bars.Length}, {r.BeatsPerBar} beats per bar, a guess from where the strongest hits fall; beat number {r.DownbeatPhase + 1} of the list above is the first): {List(bars, 80, 2)}");
        }

        if (r.Onsets.Count > 0)
        {
            List<BeatOnset> top = r.Onsets.OrderByDescending(o => o.Strength).Take(MaxOnsetsListed).OrderBy(o => o.Time).ToList();
            sb.AppendLine($"Strong hits ({r.Onsets.Count} found" + (top.Count < r.Onsets.Count ? $", the {top.Count} strongest shown" : string.Empty) + "), seconds: " + List(top.Select(o => o.Time).ToArray(), MaxOnsetsListed, 2));
        }

        if (r.Sections.Count == 0)
            sb.AppendLine(r.Duration >= 20 ? "Sections: no big change in loudness or density." : "Sections: too short to tell (needs about 20 s).");
        else
            sb.AppendLine("Sections (big changes): " + string.Join(", ", r.Sections.Select(s => $"{Fmt(s.Time, 0)} s {s.Kind}")));

        DescribeEnergy(sb, r);
    }

    /// <summary>Loudness as one digit per cell: 9 = the loudest cell, 0 = 45 dB or more below it. Rows of 20 cells with their start time.</summary>
    private static void DescribeEnergy(StringBuilder sb, BeatResult r)
    {
        double[] db = r.EnergyDb;
        if (db.Length == 0)
            return;
        int group = (db.Length + MaxEnergyCells - 1) / MaxEnergyCells;
        double step = r.EnergyStep * group;
        var cells = new List<double>();
        for (int i = 0; i < db.Length; i += group)
            cells.Add(db.Skip(i).Take(group).Max());
        double top = cells.Max();
        if (top < -80)
        {
            sb.AppendLine("Loudness: silent.");
            return;
        }
        sb.AppendLine($"Loudness ({Fmt(step, 2)} s per digit, 9 = loudest at {Fmt(top, 0)} dB, 0 = 45 dB lower or quieter), row start in seconds:");
        const int perRow = 20;
        for (int row = 0; row * perRow < cells.Count; row++)
        {
            var digits = new StringBuilder();
            foreach (double v in cells.Skip(row * perRow).Take(perRow))
                digits.Append((char)('0' + Math.Clamp((int)Math.Round((v - (top - 45.0)) / 45.0 * 9.0), 0, 9)));
            sb.AppendLine($"  {Fmt(r.StartSeconds + row * perRow * step, 1),7}  {digits}");
        }
    }

    private static string List(double[] values, int max, int decimals)
    {
        string text = string.Join(" ", values.Take(max).Select(v => Fmt(v, decimals)));
        return values.Length > max ? text + $" ... ({values.Length - max} more; use Sparky.Audio.Beats() in a script for all of them)" : text;
    }

    private static string Fmt(double v, int decimals = 3) => v.ToString(decimals <= 0 ? "0" : "0." + new string('#', decimals), CultureInfo.InvariantCulture);
}
