namespace SparkyEdit.Mcp;

using Avalonia.Threading;
using Newtonsoft.Json.Linq;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.Tracking;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;
using TlTimeline = global::SparkyEdit.TimelinePanel.Core.Timeline;

/// <summary>
/// Native MCP point-tracking tool (<c>track</c>): drives <see cref="TrackingSession"/>, <see cref="TrackLibrary"/>,
/// and <see cref="TrackLinks"/> directly (inspect, add_marker, move_marker, track/retrack, save, apply) using the exact
/// same non-destructive multi-clip tracking and merge paths as the Track panel UI.
/// </summary>
internal static class McpTrack
{
    public const string ToolDescription =
        "Drive SparkyEdit's native 1-point / 2-point motion tracker (TrackingSession + TrackLibrary + TrackLinks). " +
        "Actions: 'inspect', 'add_marker', 'move_marker', 'track' / 'retrack', 'save', 'apply'. " +
        "Coordinates (u1, v1, u2, v2) are normalized 0..1 UV (top-left origin, y down). " +
        "Retracking a subset of clips merges cleanly without overwriting good tracking on other clips.";

    public const string ToolSchema = """
        {
          "type": "object",
          "properties": {
            "action": {
              "type": "string",
              "enum": ["inspect", "add_marker", "move_marker", "track", "retrack", "save", "apply"],
              "description": "Default 'inspect'."
            },
            "clip_id": { "type": "integer", "description": "Target video clip ID (for add_marker / move_marker)." },
            "clip_ids": {
              "type": "array",
              "items": { "type": "integer" },
              "description": "Video clip IDs (for track/retrack span, inspect stats, or apply targets)."
            },
            "check_clip_ids": {
              "type": "array",
              "items": { "type": "integer" },
              "description": "Optional additional clip IDs to include in the returned per-clip tracking stats."
            },
            "time": { "type": "number", "description": "Timeline time in seconds (for add_marker / move_marker)." },
            "local_frame": { "type": "integer", "description": "Clip-local frame index (alternative to 'time')." },
            "u1": { "type": "number", "description": "Point 1 normalized X (0..1)." },
            "v1": { "type": "number", "description": "Point 1 normalized Y (0..1)." },
            "u2": { "type": "number", "description": "Optional Point 2 normalized X (0..1) for 2-point markers." },
            "v2": { "type": "number", "description": "Optional Point 2 normalized Y (0..1) for 2-point markers." },
            "patch": { "type": "integer", "description": "Optional patch size (16..64, snapped to multiple of 4)." },
            "name": { "type": "string", "description": "Optional base name when saving a new track." },
            "track_id": { "type": "integer", "description": "Saved TrackAsset ID (for action='apply')." },
            "match_source": { "type": "boolean", "description": "Match source video timing when applying (default true)." },
            "forward_only": { "type": "boolean", "description": "For action='track'/'retrack': track only forward from the marker's current frame, keeping earlier tracked frames intact." }
          }
        }
        """;

    public static void Register(McpTools tools) =>
        tools.AddExternal("track", ToolDescription, ToolSchema, RunAsync);

    public static async Task<McpResult> RunAsync(JObject args, CancellationToken ct)
    {
        string action = (args["action"]?.Value<string?>() ?? "inspect").Trim().ToLowerInvariant();
        return action switch
        {
            "inspect" => await InspectAsync(args),
            "add_marker" => await AddMarkerAsync(args),
            "move_marker" => await MoveMarkerAsync(args),
            "track" or "retrack" => await TrackAsync(args, ct),
            "save" => await SaveAsync(args),
            "apply" => await ApplyAsync(args),
            _ => McpResult.Error($"Unknown action '{action}'. Valid: inspect, add_marker, move_marker, track, retrack, save, apply."),
        };
    }

    private static async Task<McpResult> InspectAsync(JObject args)
    {
        var ids = CollectIds(args["clip_ids"] as JArray, args["check_clip_ids"] as JArray);
        string json = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            TlTimeline? tl = TimelineContext.Instance.ActiveTimeline;
            if (tl == null)
                return new JObject { ["error"] = "No project is open." }.ToString();
            return BuildStateJson(tl, TrackingSession.Instance, ids).ToString();
        });
        return McpResult.Text(json);
    }

    private static async Task<McpResult> AddMarkerAsync(JObject args)
    {
        int? clipId = args["clip_id"]?.Value<int?>();
        float? u1 = args["u1"]?.Value<float?>();
        float? v1 = args["v1"]?.Value<float?>();
        float? u2 = args["u2"]?.Value<float?>();
        float? v2 = args["v2"]?.Value<float?>();
        int? patch = args["patch"]?.Value<int?>();
        if (clipId == null || u1 == null || v1 == null)
            return McpResult.Error("add_marker requires clip_id, u1, v1 (and optional u2, v2, time/local_frame, patch).");
        if ((u2 == null) != (v2 == null))
            return McpResult.Error("Specify both u2 and v2 for a 2-point marker, or omit both for a 1-point marker.");

        var res = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            TlTimeline? tl = TimelineContext.Instance.ActiveTimeline;
            if (tl == null)
                return (Error: "No project is open.", Json: (JObject?)null);
            TlClip? clip = FindClip(tl, clipId.Value);
            if (clip == null || clip.Type != ClipType.Video)
                return (Error: $"Video clip #{clipId.Value} not found.", Json: (JObject?)null);

            int frame = ResolveLocalFrame(tl, clip, args);
            TrackingSession session = TrackingSession.Instance;
            bool twoPoint = u2 != null && v2 != null;
            session.AddMarker(clip, frame, Math.Clamp(u1.Value, 0f, 1f), Math.Clamp(v1.Value, 0f, 1f), twoPoint);
            if (twoPoint)
                session.MoveAnchors(u1.Value, v1.Value, u2!.Value, v2!.Value, commit: true);
            if (patch != null)
                session.SetPatchSize(patch.Value, commit: true);

            return (Error: (string?)null, Json: BuildStateJson(tl, session, [clip.Id]));
        });

        return res.Error != null ? McpResult.Error(res.Error) : McpResult.Text(res.Json!.ToString());
    }

    private static async Task<McpResult> MoveMarkerAsync(JObject args)
    {
        int? clipId = args["clip_id"]?.Value<int?>();
        float? u1 = args["u1"]?.Value<float?>();
        float? v1 = args["v1"]?.Value<float?>();
        float? u2 = args["u2"]?.Value<float?>();
        float? v2 = args["v2"]?.Value<float?>();
        int? patch = args["patch"]?.Value<int?>();
        if (clipId == null || u1 == null || v1 == null)
            return McpResult.Error("move_marker requires clip_id, u1, v1 (and optional u2, v2, time/local_frame, patch).");

        var res = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            TlTimeline? tl = TimelineContext.Instance.ActiveTimeline;
            if (tl == null)
                return (Error: "No project is open.", Json: (JObject?)null);
            TrackingSession session = TrackingSession.Instance;
            if (session.Active == null)
                return (Error: "No active marker. Call add_marker first.", Json: (JObject?)null);
            TlClip? clip = FindClip(tl, clipId.Value);
            if (clip == null || clip.Type != ClipType.Video)
                return (Error: $"Video clip #{clipId.Value} not found.", Json: (JObject?)null);

            int frame = ResolveLocalFrame(tl, clip, args);
            session.RebaseActiveToFrame(clip, frame);
            if (session.HasSecond && u2 != null && v2 != null)
                session.MoveAnchors(u1.Value, v1.Value, u2.Value, v2.Value, commit: true);
            else
                session.MovePick(u1.Value, v1.Value, commit: true);

            if (patch != null)
                session.SetPatchSize(patch.Value, commit: true);

            var ids = CollectIds(args["clip_ids"] as JArray, args["check_clip_ids"] as JArray);
            if (!ids.Contains(clip.Id))
                ids.Add(clip.Id);
            return (Error: (string?)null, Json: BuildStateJson(tl, session, ids));
        });

        return res.Error != null ? McpResult.Error(res.Error) : McpResult.Text(res.Json!.ToString());
    }

    private static async Task<McpResult> TrackAsync(JObject args, CancellationToken ct)
    {
        var reqIds = ParseIntArray(args["clip_ids"] as JArray);
        var checkIds = CollectIds(args["clip_ids"] as JArray, args["check_clip_ids"] as JArray);

        string? startErr = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            TlTimeline? tl = TimelineContext.Instance.ActiveTimeline;
            if (tl == null)
                return "No project is open.";
            TrackingSession session = TrackingSession.Instance;
            if (session.Active == null)
                return "No active marker. Call add_marker first.";
            if (session.IsRunning)
                return "Tracking is already running.";

            List<TlClip>? span = null;
            if (reqIds.Count > 0)
            {
                span = [];
                foreach (int id in reqIds)
                {
                    if (FindClip(tl, id) is { Type: ClipType.Video } c)
                        span.Add(c);
                }
                if (span.Count == 0)
                    return "None of the requested clip_ids are valid Video clips.";
            }

            bool forwardOnly = args["forward_only"]?.Value<bool>() ?? false;
            session.Start(span, forwardOnly);
            return (string?)null;
        });

        if (startErr != null)
            return McpResult.Error(startErr);

        while (!ct.IsCancellationRequested)
        {
            bool running = await Dispatcher.UIThread.InvokeAsync(() => TrackingSession.Instance.IsRunning);
            if (!running)
                break;
            await Task.Delay(50, ct);
        }

        if (ct.IsCancellationRequested)
        {
            await Dispatcher.UIThread.InvokeAsync(() => TrackingSession.Instance.Cancel());
            return McpResult.Error("Tracking cancelled.");
        }

        string json = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            TlTimeline? tl = TimelineContext.Instance.ActiveTimeline;
            return tl == null
                ? new JObject { ["error"] = "No project is open." }.ToString()
                : BuildStateJson(tl, TrackingSession.Instance, checkIds).ToString();
        });
        return McpResult.Text(json);
    }

    private static async Task<McpResult> SaveAsync(JObject args)
    {
        string? customName = args["name"]?.Value<string?>();
        var res = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            TrackingSession session = TrackingSession.Instance;
            if (session.Active == null)
                return (Error: "No active marker.", Json: (JObject?)null);
            try
            {
                string baseName = !string.IsNullOrWhiteSpace(customName)
                    ? customName.Trim()
                    : (session.Source?.Asset?.Name is { Length: > 0 } n ? Path.GetFileNameWithoutExtension(n) + " track" : "Track");
                TrackAsset saved = session.SaveAsTrack(baseName);
                return (Error: (string?)null, Json: new JObject
                {
                    ["id"] = saved.Id,
                    ["name"] = saved.Name,
                    ["isPair"] = saved.IsPair,
                    ["frameCount"] = saved.FrameCount,
                    ["goodFrames"] = saved.GoodFrames,
                    ["sourceClipId"] = saved.SourceClipId,
                });
            }
            catch (Exception ex)
            {
                return (Error: ex.Message, Json: (JObject?)null);
            }
        });

        return res.Error != null ? McpResult.Error(res.Error) : McpResult.Text(res.Json!.ToString());
    }

    private static async Task<McpResult> ApplyAsync(JObject args)
    {
        int? trackId = args["track_id"]?.Value<int?>();
        var ids = ParseIntArray(args["clip_ids"] as JArray);
        bool matchSource = args["match_source"]?.Value<bool?>() ?? true;
        if (trackId == null || ids.Count == 0)
            return McpResult.Error("apply requires track_id and a non-empty clip_ids array.");

        var res = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            TlTimeline? tl = TimelineContext.Instance.ActiveTimeline;
            if (tl == null)
                return (Error: "No project is open.", Json: (JObject?)null);
            TrackAsset? asset = TrackLibrary.Find(trackId.Value);
            if (asset == null)
                return (Error: $"TrackAsset #{trackId.Value} not found.", Json: (JObject?)null);

            var targets = new List<TlClip>();
            foreach (int id in ids)
            {
                if (FindClip(tl, id) is { } c)
                    targets.Add(c);
            }
            if (targets.Count == 0)
                return (Error: "No matching clips found.", Json: (JObject?)null);

            TrackApplyResult r = TrackLinks.Apply(targets, asset, matchSource);
            return (Error: (string?)null, Json: new JObject
            {
                ["applied"] = r.Applied,
                ["keys"] = r.Keys,
                ["problem"] = r.Problem,
            });
        });

        return res.Error != null ? McpResult.Error(res.Error) : McpResult.Text(res.Json!.ToString());
    }

    private static JObject BuildStateJson(TlTimeline tl, TrackingSession session, List<int> clipIds)
    {
        var root = new JObject
        {
            ["isRunning"] = session.IsRunning,
            ["message"] = session.Message,
        };

        if (session.Active is { } a)
        {
            var marker = new JObject
            {
                ["clipId"] = a.Source.Id,
                ["frame"] = a.Frame,
                ["sourceSeconds"] = Math.Round(a.SourceSeconds, 4),
                ["u1"] = Math.Round(a.U, 4),
                ["v1"] = Math.Round(a.V, 4),
                ["patch1"] = a.Patch,
                ["isPair"] = a.Partner != null,
                ["needsRetrack"] = a.NeedsRetrack,
                ["savedAssetId"] = a.SavedAssetId,
                ["rawClipLocal"] = a.Raw?.ClipLocal,
                ["rawFrames"] = a.Raw?.FrameCount,
                ["rawGood"] = a.Raw?.GoodFrames,
                ["rawLost"] = a.Raw?.LostFrames,
            };
            if (a.Partner is { } b)
            {
                marker["u2"] = Math.Round(b.U, 4);
                marker["v2"] = Math.Round(b.V, 4);
                marker["patch2"] = b.Patch;
                marker["raw2Good"] = b.Raw?.GoodFrames;
                marker["raw2Lost"] = b.Raw?.LostFrames;
            }
            root["marker"] = marker;

            if (clipIds.Count > 0)
            {
                var clipsArr = new JArray();
                foreach (int id in clipIds)
                {
                    if (FindClip(tl, id) is not { } clip)
                        continue;
                    clipsArr.Add(BuildClipStats(clip, a));
                }
                root["clips"] = clipsArr;
            }
        }
        else
        {
            root["marker"] = null;
        }

        var libArr = new JArray();
        foreach (TrackAsset item in TrackLibrary.Items)
        {
            libArr.Add(new JObject
            {
                ["id"] = item.Id,
                ["name"] = item.Name,
                ["isPair"] = item.IsPair,
                ["sourceClipId"] = item.SourceClipId,
                ["frameCount"] = item.FrameCount,
                ["goodFrames"] = item.GoodFrames,
            });
        }
        root["library"] = libArr;
        return root;
    }

    private static string FormatLostRanges(PointTrack track)
    {
        var ranges = new List<string>();
        int start = -1;
        for (int i = 0; i < track.FrameCount; i++)
        {
            if (track.State[i] == SampleState.Lost)
            {
                if (start < 0) start = i;
            }
            else if (start >= 0)
            {
                ranges.Add(start == i - 1 ? $"{start}" : $"{start}-{i - 1}");
                start = -1;
            }
        }
        if (start >= 0)
            ranges.Add(start == track.FrameCount - 1 ? $"{start}" : $"{start}-{track.FrameCount - 1}");
        return ranges.Count == 0 ? "" : string.Join(", ", ranges);
    }

    private static JObject BuildClipStats(TlClip clip, TrackPoint active)
    {
        var obj = new JObject { ["clipId"] = clip.Id, ["duration"] = clip.Duration };
        PointTrack? v1 = active.Source.Id == clip.Id ? active.Result : active.ViewFor(clip);
        if (v1 != null)
        {
            obj["p1Good"] = v1.GoodFrames;
            obj["p1Lost"] = v1.LostFrames;
            obj["p1Total"] = v1.FrameCount;
            string lr1 = FormatLostRanges(v1);
            if (lr1.Length > 0) obj["p1LostRanges"] = lr1;
            int mid = v1.FrameCount / 2;
            obj["p1MidX"] = Math.Round(v1.X[mid], 2);
            obj["p1MidY"] = Math.Round(v1.Y[mid], 2);
            obj["p1MidState"] = v1.State[mid].ToString();
        }
        if (active.Partner is { } b)
        {
            PointTrack? v2 = b.Source.Id == clip.Id ? b.Result : b.ViewFor(clip);
            if (v2 != null)
            {
                obj["p2Good"] = v2.GoodFrames;
                obj["p2Lost"] = v2.LostFrames;
                obj["p2Total"] = v2.FrameCount;
                string lr2 = FormatLostRanges(v2);
                if (lr2.Length > 0) obj["p2LostRanges"] = lr2;
                int mid = v2.FrameCount / 2;
                obj["p2MidX"] = Math.Round(v2.X[mid], 2);
                obj["p2MidY"] = Math.Round(v2.Y[mid], 2);
                obj["p2MidState"] = v2.State[mid].ToString();
            }
        }
        return obj;
    }

    private static int ResolveLocalFrame(TlTimeline tl, TlClip clip, JObject args)
    {
        if (args["local_frame"]?.Value<int?>() is { } lf)
            return Math.Clamp(lf, 0, Math.Max(0, clip.Duration - 1));
        if (args["time"]?.Value<double?>() is { } t)
        {
            double fps = Math.Max(1.0, tl.FrameRate.ToFps());
            return Math.Clamp((int)Math.Round(t * fps) - clip.Start, 0, Math.Max(0, clip.Duration - 1));
        }
        return Math.Clamp(tl.PlayheadPosition - clip.Start, 0, Math.Max(0, clip.Duration - 1));
    }

    private static TlClip? FindClip(TlTimeline tl, int id) =>
        tl.Clips.FirstOrDefault(c => c.Id == id);

    private static List<int> ParseIntArray(JArray? arr)
    {
        var list = new List<int>();
        if (arr == null)
            return list;
        foreach (JToken tok in arr)
        {
            if (tok.Type == JTokenType.Integer)
                list.Add(tok.Value<int>());
        }
        return list;
    }

    private static List<int> CollectIds(JArray? a, JArray? b)
    {
        var list = new List<int>();
        var seen = new HashSet<int>();
        foreach (int id in ParseIntArray(a).Concat(ParseIntArray(b)))
        {
            if (seen.Add(id))
                list.Add(id);
        }
        return list;
    }
}
