namespace SparkyEdit.Mcp;

using Newtonsoft.Json.Linq;
using SparkyEdit.AssetPanel;
using SparkyEdit.EffectsPanel;
using SparkyEdit.Features;
using SparkyEdit.ScriptPanel.Api;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;
using TlTimeline = global::SparkyEdit.TimelinePanel.Core.Timeline;

/// <summary>
/// The agent's eyes for MOTION. <c>screenshot_strip</c> renders several frames into ONE picture with their times written on it, so an animation can be checked in one call
/// instead of ten screenshots. <c>motion_report</c> reads each clip's position, scale, rotation and opacity over time from the keyframes (no rendering) and flags what is
/// wrong: clips that never move, never show, leave the frame, or cover each other. The checks themselves are in <see cref="MotionAnalysis"/>.
/// </summary>
internal static class McpMotion
{
    private const int MaxStripFrames = 16;
    private const int MaxStripWidth = 2400;
    private const int MaxClipsListed = 80;

    public static void Register(McpTools tools)
    {
        tools.AddExternal("screenshot_strip",
            "A FILMSTRIP: renders the timeline at several times (evenly spaced from start to end, or the exact times you list) and returns them as ONE picture, each frame labelled with its time. " +
            "Use it to check an animation, a transition or a cut in a single call instead of many screenshot_frame calls. Rendered exactly like an export; does not move the playhead. " +
            "Frames are small (cell_width, default 480), so use screenshot_frame for fine detail.",
            """
            {
              "type": "object",
              "properties": {
                "start": { "type": "number", "description": "First time in seconds (default 0)." },
                "end": { "type": "number", "description": "Last time in seconds (default: the end of the last clip). The last frame is always inside the timeline." },
                "n": { "type": "integer", "minimum": 1, "maximum": 16, "description": "How many frames (default 8)." },
                "times": { "type": "array", "items": { "type": "number" }, "description": "Exact times in seconds instead of start / end / n (at most 16)." },
                "cell_width": { "type": "integer", "description": "Width of one frame in pixels (default 480). Made smaller if the whole picture would be wider than 2400." },
                "columns": { "type": "integer", "minimum": 1, "maximum": 8, "description": "Frames per row (default: all in one row up to 4, then 4 per row)." },
                "use_proxy": { "type": "boolean", "description": "Use the lower resolution proxy media (faster). Default false." },
                "show_beats": { "type": "boolean", "description": "Overlay an audio energy + beat-tick bar at the bottom when timeline has audio (default false)." }
              }
            }
            """,
            StripAsync,
            readOnly: true);

        tools.AddExternal("motion_report",
            "Reads the MOTION of the clips from their keyframes, without rendering: position (percent of the canvas from the centre, Y down, +-50 is the frame edge), scale, rotation and opacity, " +
            "sampled over time, one line per clip. Flags clips that never move (STATIC), never show (INVISIBLE), leave or cross the frame (OFFSCREEN / CLIPPED) and text that covers other text (TEXT_OVERLAP). " +
            "Text sizes are estimated from the font size, so those flags are hints. It cannot see what a clip's pixels look like: follow up with screenshot_strip. " +
            "Pass clip_ids and detail=true for a table of the samples.",
            """
            {
              "type": "object",
              "properties": {
                "start": { "type": "number", "description": "Seconds (default 0)." },
                "end": { "type": "number", "description": "Seconds (default: the end of the last clip)." },
                "samples": { "type": "integer", "minimum": 2, "maximum": 60, "description": "Samples per clip inside the range (default 12)." },
                "clip_ids": { "type": "array", "items": { "type": "integer" }, "description": "Only these clips (default: every visual clip)." },
                "detail": { "type": "boolean", "description": "Also print the sample table of up to 6 clips (default false)." }
              }
            }
            """,
            (a, _) => ReportAsync(a),
            readOnly: true);
    }

    // ------------------------------------------------------------------ screenshot_strip

    private static async Task<McpResult> StripAsync(JObject a, CancellationToken ct)
    {
        (List<int>? frames, double fps, string? problem) = await McpCreate.OnUiAsync(() => Task.FromResult(PlanStrip(a)));
        if (frames == null)
            return McpResult.Error(problem ?? "The strip could not be planned.");

        bool proxy = Args.Bool(a, "use_proxy") ?? false;
        int cellWidth = Math.Clamp(Args.Int(a, "cell_width") ?? 480, 96, 1280);
        int columns = Args.Int(a, "columns") is int c ? Math.Clamp(c, 1, 8) : StripComposer.AutoColumns(frames.Count);
        columns = Math.Min(columns, frames.Count);
        while (columns * (cellWidth + 4) + 4 > MaxStripWidth && cellWidth > 96)
            cellWidth -= 8;

        var cells = new List<StripCell>(frames.Count);
        var notes = new List<string>();
        string? size = null;
        foreach (int frame in frames)
        {
            ct.ThrowIfCancellationRequested();
            double seconds = frame / fps;
            RawShot shot = await FrameCapture.CaptureRawAsync(seconds, cellWidth, proxy);
            if (shot.Rgb == null)
            {
                notes.Add($"{Fmt(seconds)} s: {shot.Error}");
                continue;
            }
            // Same size for every cell: the first frame decides (a later one differing would only happen if the project size changed during the call)
            if (cells.Count > 0 && (shot.Width != cells[0].Width || shot.Height != cells[0].Height))
            {
                notes.Add($"{Fmt(seconds)} s: skipped, its size changed during the call.");
                continue;
            }
            cells.Add(new StripCell(shot.Rgb, shot.Width, shot.Height, $"{Fmt(seconds)}s f{frame}"));
            size ??= $"{shot.Width}x{shot.Height}";
            int warn = shot.Description.IndexOf("Warning:", StringComparison.Ordinal);
            if (warn >= 0)
                notes.Add($"{Fmt(seconds)} s: {shot.Description[warn..]}");
            if (shot.Description.Contains("Nothing is on the timeline", StringComparison.Ordinal))
                notes.Add($"{Fmt(seconds)} s: nothing on the timeline (black).");
        }

        if (cells.Count == 0)
            return McpResult.Error("No frame could be rendered. " + string.Join(" ", notes));

        double first = frames[0] / fps, last = frames[^1] / fps;
        BeatOverlay? beatOverlay = null;
        if (Args.Bool(a, "show_beats") == true)
        {
            try
            {
                double bEnd = Math.Max(last, first + 0.5);
                MixdownPlan? plan = await McpCreate.OnUiAsync(() => Task.FromResult(AudioHooks.PlanMixdown(first, bEnd)));
                if (plan != null)
                {
                    MixdownResult mix = await Task.Run(() => AudioHooks.RenderMixdown(plan, ct), ct);
                    if (mix.Mono.Length > 0)
                    {
                        BeatResult br = await Task.Run(() => BeatAnalysis.AnalyzeCached(mix.Mono, mix.SampleRate, new BeatOptions(EnergyStep: 0.1), mix.StartSeconds), ct);
                        double[] energy = br.EnergyDb.Select(db => Math.Clamp((db + 60.0) / 60.0, 0.0, 1.0)).ToArray();
                        beatOverlay = new BeatOverlay(first, bEnd, br.Beats, energy);
                        if (br.Bpm is { } bpm)
                            notes.Add($"Beat overlay: {bpm:0.#} BPM ({br.Beats.Length} beats).");
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                notes.Add("Beat overlay skipped: " + ex.Message);
            }
        }

        byte[] rgb = StripComposer.Compose(cells, columns, out int w, out int h, beatOverlay);
        byte[] png = Png.EncodeRgb(rgb, w, h);

        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"Filmstrip of {cells.Count} frame(s), {Fmt(first)} s to {Fmt(last)} s, {size} each, {columns} per row, read left to right then down. Times are written above each frame: ");
        sb.Append(string.Join(", ", cells.Select(x => x.Label)));
        sb.Append('.');
        foreach (string n in notes.Take(10))
            sb.Append("\nNote: ").Append(n);
        return McpResult.Text(sb.ToString()).AddImage(png);
    }

    /// <summary>UI thread: which frames to render.</summary>
    private static (List<int>? Frames, double Fps, string? Problem) PlanStrip(JObject a)
    {
        TlTimeline? timeline = TimelineContext.Instance.ActiveTimeline;
        if (timeline == null)
            return (null, 0, "No project is open in the editor.");

        double fps = ApiUtil.Fps();
        int lastFrame = Math.Max(0, EndOfTimeline() - 1);
        var frames = new List<int>();

        if (a["times"] is JArray list && list.Count > 0)
        {
            if (list.Count > MaxStripFrames)
                return (null, fps, $"times has {list.Count} entries; at most {MaxStripFrames}. Use two calls.");
            foreach (JToken t in list)
            {
                if (t.Type is not (JTokenType.Integer or JTokenType.Float) || !double.IsFinite((double)t) || (double)t < 0)
                    return (null, fps, "times has to be a list of seconds, 0 or more.");
                frames.Add(Math.Min(ApiUtil.ToFrames((double)t), lastFrame));
            }
        }
        else
        {
            double start = Args.Num(a, "start") ?? 0.0;
            double end = Args.Num(a, "end") ?? (lastFrame + 1) / fps;
            if (!double.IsFinite(start) || !double.IsFinite(end) || start < 0)
                return (null, fps, "start and end have to be seconds, start 0 or more.");
            if (end < start)
                return (null, fps, "end is before start.");
            int n = Math.Clamp(Args.Int(a, "n") ?? 8, 1, MaxStripFrames);
            int f0 = Math.Min(ApiUtil.ToFrames(start), lastFrame), f1 = Math.Min(ApiUtil.ToFrames(end), lastFrame);
            for (int i = 0; i < n; i++)
                frames.Add(n == 1 ? f0 : f0 + (int)Math.Round((double)(f1 - f0) * i / (n - 1)));
        }

        List<int> distinct = frames.Distinct().ToList(); // a short range at a low frame rate can ask for the same frame twice
        return (distinct, fps, null);
    }

    /// <summary>UI thread: the first frame after the last clip.</summary>
    private static int EndOfTimeline()
    {
        int end = 0;
        foreach (TlClip clip in TimelineEditor.Clips.GetAll())
            end = Math.Max(end, clip.End);
        return end;
    }

    // ------------------------------------------------------------------ motion_report

    private static Task<McpResult> ReportAsync(JObject a) => McpCreate.OnUiAsync(() =>
    {
        TlTimeline? timeline = TimelineContext.Instance.ActiveTimeline;
        if (timeline == null)
            return Task.FromResult(McpResult.Error("No project is open in the editor."));

        double fps = ApiUtil.Fps();
        (int cw, int ch) = ExportJob.CanvasSize(timeline.Width, timeline.Height);
        int endFrame = EndOfTimeline();
        if (endFrame <= 0)
            return Task.FromResult(McpResult.Text("The timeline is empty."));

        double startSec = Args.Num(a, "start") ?? 0.0, endSec = Args.Num(a, "end") ?? endFrame / fps;
        if (!double.IsFinite(startSec) || !double.IsFinite(endSec) || startSec < 0 || endSec <= startSec)
            return Task.FromResult(McpResult.Error("start and end have to be seconds with start 0 or more and end after start."));
        int f0 = ApiUtil.ToFrames(startSec), f1 = Math.Min(ApiUtil.ToFrames(endSec), endFrame); // frames [f0, f1)
        int count = Math.Clamp(Args.Int(a, "samples") ?? 12, 2, 60);
        bool detail = Args.Bool(a, "detail") ?? false;
        HashSet<int>? only = a["clip_ids"] is JArray ids ? ids.Where(x => x.Type == JTokenType.Integer).Select(x => (int)x).ToHashSet() : null;

        var clips = new List<MotionClip>();
        foreach (TlClip clip in TimelineEditor.Clips.GetAll().OrderBy(x => x.TrackIndex).ThenBy(x => x.Start))
        {
            if (only != null && !only.Contains(clip.Id))
                continue;
            MotionClip? m = Sample(clip, f0, f1, count, fps, cw, ch);
            if (m != null)
                clips.Add(m);
        }

        if (clips.Count == 0)
            return Task.FromResult(McpResult.Text($"No visual clips between {Fmt(f0 / fps)} s and {Fmt(f1 / fps)} s" + (only != null ? " among those ids." : ".")));

        var sb = new StringBuilder();
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
            "Motion of {0} clip(s), {1:0.###}-{2:0.###} s, {3} samples per clip, canvas {4}x{5}. Position: percent of the canvas from the centre, Y down (+-50 = frame edge). Scale and opacity in percent, rotation in degrees (Z).",
            clips.Count, f0 / fps, f1 / fps, count, cw, ch));
        foreach (MotionClip c in clips.Take(MaxClipsListed))
            sb.AppendLine("  " + MotionAnalysis.Describe(c));
        if (clips.Count > MaxClipsListed)
            sb.AppendLine($"  ... and {clips.Count - MaxClipsListed} more (pass clip_ids to see them).");

        List<MotionIssue> issues = MotionAnalysis.Analyze(clips);
        sb.AppendLine();
        sb.AppendLine(issues.Count == 0
            ? "No static, invisible, off-screen or overlapping problems found."
            : $"Problems ({issues.Count}):\n" + string.Join("\n", issues.Take(40).Select(i => "  " + i.Text)));
        if (issues.Count > 40)
            sb.AppendLine($"  ... {issues.Count - 40} more.");
        sb.AppendLine("This reads the numbers only. How a move FEELS (easing, timing against the music) needs screenshot_strip.");

        if (detail)
        {
            foreach (MotionClip c in clips.Take(6))
            {
                sb.AppendLine();
                sb.AppendLine($"#{c.Id} {c.Name}:   time      x        y     scale   rot   opacity");
                foreach (MotionSample s in c.Samples)
                    sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "  {0,8:0.###} {1,8:0.##} {2,8:0.##} {3,7:0.#} {4,6:0.#} {5,7:0.#}", s.Time, s.X, s.Y, s.ScaleX, s.Rotation, s.Opacity));
            }
        }
        return Task.FromResult(McpResult.Text(sb.ToString().TrimEnd()));
    });

    private static readonly HashSet<ClipType> Visual = [ClipType.Video, ClipType.Project, ClipType.Image, ClipType.Text, ClipType.ThreeD, ClipType.Vector, ClipType.Particles, ClipType.Sequence];

    /// <summary>UI thread. The clip's motion inside frames [f0, f1), or null when it is not a visual clip or is not there at that time.</summary>
    private static MotionClip? Sample(TlClip clip, int f0, int f1, int count, double fps, int canvasW, int canvasH)
    {
        if (!clip.IsEnabled || !Visual.Contains(clip.Type) || clip.Asset is PrimitiveAsset { Shape: PrimitiveShape.Camera or PrimitiveShape.Sky })
            return null;

        int a = Math.Max(clip.Start, f0), b = Math.Min(clip.End, f1) - 1; // inclusive
        if (b < a)
            return null;

        EffectRef transform = EffectRegistry.Transform.Ref, opacity = EffectRegistry.Opacity.Ref;
        var samples = new List<MotionSample>(count);
        var seen = new HashSet<int>();
        for (int i = 0; i < count; i++)
        {
            int frame = count == 1 ? a : a + (int)Math.Round((double)(b - a) * i / (count - 1));
            if (!seen.Add(frame))
                continue;
            int local = frame - clip.Start;
            ParamValue pos = Read(clip, transform, "position", local), scale = Read(clip, transform, "scale", local), rot = Read(clip, transform, "rotation", local);
            double op = Read(clip, opacity, "opacity", local).X;
            samples.Add(new MotionSample(frame / fps, pos.X, pos.Y, scale.X, scale.Y, rot.Z, op));
        }

        bool is3D = clip.Type == ClipType.ThreeD || Read(clip, transform, "mode3d", Math.Max(0, a - clip.Start)).X > 0.5;
        double? bw = null, bh = null;
        string name = clip.Asset?.Name ?? clip.Type.ToString();
        if (clip.Asset is TextAsset text)
        {
            (double w, double h) = MotionAnalysis.EstimateTextBox(text.Text, text.FontSize, text.LineSpacing, text.Bold, canvasW, canvasH);
            bw = w;
            bh = h;
            string flat = (text.Text ?? string.Empty).Replace("\r", " ").Replace("\n", " ");
            name = flat.Length > 28 ? flat[..28] + "..." : flat;
        }

        return new MotionClip
        {
            Id = clip.Id,
            Name = name,
            Kind = clip.Type.ToString(),
            Track = clip.TrackIndex,
            Start = clip.Start / fps,
            End = clip.End / fps,
            Is3D = is3D,
            Samples = samples,
            BoxWidthPct = bw,
            BoxHeightPct = bh,
        };
    }

    /// <summary>A parameter at a clip-local frame, or its default when the clip's effects (or this one) are switched off.</summary>
    private static ParamValue Read(TlClip clip, EffectRef fx, string key, int localFrame)
    {
        if (!clip.FxEnabled || !ClipEffects.IsEnabled(clip.Effects, fx))
            return EffectRegistry.FindParam(fx.DefId, key)?.Default ?? default;
        return ClipEffects.Get(clip.Effects, fx, key, localFrame);
    }

    private static string Fmt(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
}
