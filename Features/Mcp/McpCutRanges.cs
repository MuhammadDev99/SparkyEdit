namespace SparkyEdit.Mcp;

using Newtonsoft.Json.Linq;
using SparkyEdit.Features;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;
using TlTimeline = global::SparkyEdit.TimelinePanel.Core.Timeline;

/// <summary>
/// <c>cut_ranges</c>: removes time ranges (ums, fumbles) from EVERY track and closes the holes, as one undo step.
/// All tracks are cut at the same frames and shifted by the same amount, so camera, screen and mic stay in sync.
/// </summary>
internal static class McpCutRanges
{
    public static Task<McpResult> RunAsync(JObject a) => McpCreate.OnUiAsync(() =>
    {
        TlTimeline? tl = TimelineContext.Instance.ActiveTimeline;
        if (tl == null)
            return Task.FromResult(McpResult.Error("No project is open in the editor."));
        if (ExportJob.IsRunning)
            return Task.FromResult(McpResult.Error("An export is running: the project cannot be edited until it finishes."));
        double fps = tl.FrameRate.ToFps();
        if (fps <= 0)
            fps = 30.0;

        var raw = new List<(int Start, int End)>();
        foreach (JToken t in a["ranges"] as JArray ?? [])
        {
            if (t is not JArray { Count: 2 } r)
                return Task.FromResult(McpResult.Error("Each range must be [start_seconds, end_seconds]."));
            int s = Math.Max(0, (int)Math.Round((double)r[0] * fps));
            int e = (int)Math.Round((double)r[1] * fps);
            if (e > s)
                raw.Add((s, e));
        }
        if (raw.Count == 0)
            return Task.FromResult(McpResult.Error("ranges is empty."));

        var ranges = new List<(int Start, int End)>();
        foreach ((int s, int e) in raw.OrderBy(r => r.Start))
        {
            if (ranges.Count > 0 && s <= ranges[^1].End)
                ranges[^1] = (ranges[^1].Start, Math.Max(ranges[^1].End, e));
            else
                ranges.Add((s, e));
        }

        // A locked track cannot be cut, so everything else would drift against it
        if (tl.Tracks.Any(t => t.IsLocked && t.Clips.Any(c => c.End > ranges[0].Start)))
            return Task.FromResult(McpResult.Error("A locked track has content after the first cut. Unlock it, or the tracks would go out of sync."));

        var report = new StringBuilder($"{ranges.Count} cuts, {ranges.Sum(r => r.End - r.Start) / fps:0.00}s removed from all tracks.");
        if (a.Value<bool?>("dry_run") ?? false)
        {
            foreach ((int s, int e) in ranges)
                report.AppendLine().Append($"{s / fps:0.00} - {e / fps:0.00}");
            return Task.FromResult(McpResult.Text("DRY RUN, nothing changed. " + report));
        }

        using var scope = ChangeTracker.Track(tl, "Cut Ranges");

        // Last boundary first: the original clip stays the left piece, so it still holds the earlier boundaries
        foreach (int frame in ranges.SelectMany(r => new[] { r.Start, r.End }).Distinct().OrderByDescending(f => f))
        {
            List<SplitClip> splits = [.. tl.Clips.Where(c => c.Start < frame && c.End > frame).Select(c => new SplitClip(c, frame))];
            if (splits.Count > 0)
                TimelineEditor.Clips.Split(splits);
        }

        List<TlClip> doomed = [.. tl.Clips.Where(c => ranges.Any(r => c.Start >= r.Start && c.End <= r.End))];
        if (doomed.Count > 0)
            TimelineEditor.Clips.Delete(doomed, false);

        // Shift by hand: a ripple delete leaves a track with no clip inside a range where it was
        foreach (var track in tl.Tracks)
        {
            if (track.IsLocked)
                continue;
            foreach (TlClip clip in track.Clips)
                clip.Start -= ranges.Where(r => r.End <= clip.Start).Sum(r => r.End - r.Start);
            ClipOperations.UpdateTransitionsForTrack(track);
        }

        return Task.FromResult(McpResult.Text(report + " Later times have moved: transcribe again before cutting more."));
    });
}
