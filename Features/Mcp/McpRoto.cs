namespace SparkyEdit.Mcp;

using Avalonia.Threading;
using Newtonsoft.Json.Linq;
using SparkyEdit.AssetPanel;
using SparkyEdit.EffectsPanel;
using SparkyEdit.Features;
using SparkyEdit.PlaybackPipeline.FrameScheduling;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.RotoPanel;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.ViewerPanel;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;
using TlTimeline = global::SparkyEdit.TimelinePanel.Core.Timeline;

/// <summary>
/// Native MCP rotoscoping tool (<c>roto</c>): runs SparkyEdit's own SAM-MT / Smart Brush engine
/// directly on a timeline Video or Image clip and attaches native <c>fx.__roto</c> (<see cref="RotoMask"/>)
/// contours + a saved <see cref="RotoAsset"/> card in <see cref="RotoLibrary"/>.
/// </summary>
internal static class McpRoto
{
    public const string ToolDescription =
        "Run SparkyEdit's native AI rotoscoping (SAM-MT / Smart Brush) directly on a timeline Video or Image clip, " +
        "creating a native Rotoscope (fx.__roto) cutout and (for videos) a saved RotoAsset card. " +
        "Pass normalized 0..1 UV coordinates (top-left origin, y down) for fg_points (subject) and bg_points (background).";

    public const string ToolSchema = """
        {
          "type": "object",
          "properties": {
            "clip_id": { "type": "integer", "description": "Timeline clip ID (Video or Image)." },
            "fg_points": {
              "type": "array",
              "description": "Subject points in normalized 0..1 UV space, e.g. [[0.5, 0.4], [0.5, 0.7]].",
              "items": { "type": "array", "items": { "type": "number" }, "minItems": 2, "maxItems": 2 }
            },
            "bg_points": {
              "type": "array",
              "description": "Optional background points in normalized 0..1 UV space, e.g. [[0.08, 0.08], [0.92, 0.08]].",
              "items": { "type": "array", "items": { "type": "number" }, "minItems": 2, "maxItems": 2 }
            },
            "start": { "type": "number", "description": "Optional start time in source video seconds (defaults to clip visible start)." },
            "end": { "type": "number", "description": "Optional end time in source video seconds (defaults to clip visible end)." },
            "fps": { "type": "number", "description": "Tracking grid FPS for video clips (default 30, range 5..60)." },
            "feather": { "type": "number", "description": "Matte feather % (default 0.3, range 0..50)." },
            "expansion": { "type": "number", "description": "Matte expansion % (default 0.0, range -50..50)." },
            "invert": { "type": "boolean", "description": "Invert cutout (default false)." },
            "smooth": { "type": "boolean", "description": "Smooth contour curve (default true)." },
            "name": { "type": "string", "description": "Optional name for the saved RotoAsset." }
          },
          "required": ["clip_id", "fg_points"]
        }
        """;

    public static void Register(McpTools tools) =>
        tools.AddExternal("roto", ToolDescription, ToolSchema, RunAsync);

    public static async Task<McpResult> RunAsync(JObject args, CancellationToken ct)
    {
        int? clipId = args["clip_id"]?.Value<int?>();
        if (clipId == null)
            return McpResult.Error("clip_id is required.");

        if (!TryParsePoints(args["fg_points"] as JArray, out List<Vector2> fgPts) || fgPts.Count == 0)
            return McpResult.Error("fg_points must be a non-empty array of [x, y] normalized 0..1 coordinates.");

        TryParsePoints(args["bg_points"] as JArray, out List<Vector2> bgPts);

        double gridFps = Math.Clamp(args["fps"]?.Value<double?>() ?? 30.0, 5.0, 60.0);
        double feather = Math.Clamp(args["feather"]?.Value<double?>() ?? 0.3, 0.0, 50.0);
        double expansion = Math.Clamp(args["expansion"]?.Value<double?>() ?? 0.0, -50.0, 50.0);
        bool invert = args["invert"]?.Value<bool?>() ?? false;
        bool smooth = args["smooth"]?.Value<bool?>() ?? true;
        double? reqStart = args["start"]?.Value<double?>();
        double? reqEnd = args["end"]?.Value<double?>();
        string? customName = args["name"]?.Value<string?>();

        // Build BrushStrokes: all fg points in one stroke; each bg point in its own stroke so SAM-MT treats distinct regions separately.
        var strokes = new List<BrushStroke>(1 + bgPts.Count)
        {
            new BrushStroke([.. fgPts], 0.015f, true),
        };
        foreach (Vector2 bp in bgPts)
            strokes.Add(new BrushStroke([bp], 0.015f, false));

        // 1. Inspect clip & viewer on UI thread
        var setup = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            TlTimeline? timeline = TimelineContext.Instance.ActiveTimeline;
            if (timeline == null)
                return (Error: "No project is open.", Timeline: (TlTimeline?)null, Clip: (TlClip?)null, Viewer: (CameraViewerWindow?)null, Surface: (VideoSurface?)null,
                    IsVideo: false, SourceAssetId: 0, SrcW: 0, SrcH: 0, FirstFrame: 0, LastFrame: 0, MaxSeconds: 0.0, Name: string.Empty);

            TlClip? clip = FindClip(timeline, clipId.Value);
            if (clip == null)
                return ("Clip #" + clipId.Value + " not found.", null, null, null, null, false, 0, 0, 0, 0, 0, 0.0, string.Empty);

            if (clip.Type != ClipType.Video && clip.Type != ClipType.Image)
                return ($"Clip #{clip.Id} is {clip.Type}; roto only supports Video and Image clips.", null, null, null, null, false, 0, 0, 0, 0, 0, 0.0, string.Empty);

            CameraViewerWindow? viewer = CameraViewerWindow.Current;
            VideoSurface? surface = viewer?.Surface;
            if (viewer == null || surface == null || surface.State != SurfaceState.Ready)
                return ("The video viewer surface is not ready.", null, null, null, null, false, 0, 0, 0, 0, 0, 0.0, string.Empty);

            bool isVideo = clip.Type == ClipType.Video;
            int srcAssetId = clip.Asset?.Id ?? 0;
            int srcW = timeline.Width, srcH = timeline.Height;
            double maxSec = 0.0;
            if (clip.Asset is VideoAsset va)
            {
                srcW = va.Metadata?.Width > 0 ? va.Metadata.Width : srcW;
                srcH = va.Metadata?.Height > 0 ? va.Metadata.Height : srcH;
                maxSec = Math.Max(0.0, va.Metadata?.Duration.TotalSeconds ?? 0.0);
            }
            else if (clip.Asset is ImageAsset ia)
            {
                srcW = ia.Metadata?.Width > 0 ? ia.Metadata.Width : srcW;
                srcH = ia.Metadata?.Height > 0 ? ia.Metadata.Height : srcH;
            }

            int firstFrame = 0, lastFrame = 0;
            if (isVideo)
            {
                double tlFps = Math.Max(1.0, timeline.FrameRate.ToFps());
                double minSrc = double.MaxValue, maxSrc = 0.0;
                for (int f = 0; f < clip.Duration; f++)
                {
                    double s = Math.Max(0.0, ClipResolver.SourceFrameAt(clip, clip.Start + f) / tlFps);
                    if (s < minSrc) minSrc = s;
                    if (s > maxSrc) maxSrc = s;
                }
                if (minSrc == double.MaxValue)
                    minSrc = 0.0;

                double s0 = Math.Clamp(reqStart ?? minSrc, 0.0, maxSec > 0 ? maxSec : double.MaxValue);
                double s1 = Math.Clamp(reqEnd ?? (maxSrc + 1.0 / gridFps), s0, maxSec > 0 ? maxSec : double.MaxValue);
                firstFrame = Math.Max(0, (int)Math.Floor(s0 * gridFps));
                lastFrame = Math.Max(firstFrame, (int)Math.Ceiling(s1 * gridFps));
                if (maxSec > 0)
                    lastFrame = Math.Min(lastFrame, (int)Math.Floor(maxSec * gridFps));
            }

            string baseName = string.IsNullOrWhiteSpace(customName) ? (clip.Asset?.Name ?? $"Clip {clip.Id}") + " Roto" : customName.Trim();
            return (null, timeline, clip, viewer, surface, isVideo, srcAssetId, srcW, srcH, firstFrame, lastFrame, maxSec, baseName);
        });

        if (setup.Error != null || setup.Timeline == null || setup.Clip == null || setup.Viewer == null || setup.Surface == null)
            return McpResult.Error(setup.Error ?? "Could not initialize roto.");

        // 2. Warm up SAM-MT on background thread
        await Task.Run(() =>
        {
            SamMtClient.WarmUp();
            SamMtClient.ForgetFollower();
        }, ct);
        ct.ThrowIfCancellationRequested();

        // 3. Solve frame 0 (unmasked)
        double firstSec = setup.IsVideo ? Math.Clamp(setup.FirstFrame / gridFps, 0.0, setup.MaxSeconds > 0 ? setup.MaxSeconds : double.MaxValue) : 0.0;
        FrameRgb? frame0 = await CaptureAsync(setup.Viewer, setup.Surface, setup.Timeline, setup.Clip, ct, setup.IsVideo ? firstSec : null);
        if (frame0 == null)
            return McpResult.Error("Failed to capture unmasked frame 0.");

        SmartBrushResult? result0 = await Task.Run(() => SmartBrushSolver.Solve(frame0, strokes), ct);
        if (result0 == null || result0.Contour.Length < 3)
            return McpResult.Error("SmartBrushSolver failed to segment subject on frame 0.");

        if (!setup.IsVideo)
        {
            // Image clip: apply contour directly to clip's fx.__roto effect
            EffectRef? appliedFx = await Dispatcher.UIThread.InvokeAsync(() =>
                ApplyImageMatte(setup.Timeline, setup.Clip, result0.Contour, feather, expansion, invert, smooth));

            return McpResult.Text(new JObject
            {
                ["clipId"] = setup.Clip.Id,
                ["type"] = "Image",
                ["effectInstance"] = appliedFx?.Instance ?? 0,
                ["vertices"] = result0.Contour.Length,
                ["feather"] = feather,
                ["expansion"] = expansion,
                ["invert"] = invert,
                ["smooth"] = smooth,
            }.ToString(Newtonsoft.Json.Formatting.Indented));
        }

        // 4. Video clip: prefer MatAnyone-E soft alpha matte video propagation when available; otherwise fall back to SAM-MT polygon propagation
        int totalFrames = Math.Max(1, setup.LastFrame - setup.FirstFrame + 1);
        var contours = new Vector2[]?[totalFrames];
        contours[0] = result0.Contour;
        int covered = 1;
        string backend = "SAM-MT";
        string? matteVideoPath = null;

        string? srcVideoPath = SparkyEdit.DepthPanel.DepthRanges.SourcePathOf(setup.Clip.Asset);
        if (MatAnyoneEClient.IsAvailable && !string.IsNullOrEmpty(srcVideoPath))
        {
            double lastSec = Math.Clamp(setup.LastFrame / gridFps, firstSec + 0.05, setup.MaxSeconds > 0 ? setup.MaxSeconds : double.MaxValue);
            MatAnyoneEClient.MatteVideoResult? matteRes = await MatAnyoneEClient.PropagateAsync(
                srcVideoPath, frame0, result0.AlphaMask, firstSec, lastSec, gridFps, ct);
            if (matteRes is { } mr)
            {
                backend = "MatAnyone-E";
                matteVideoPath = mr.MattePath;
                covered = mr.Frames > 0 ? mr.Frames : totalFrames;
                totalFrames = covered;
            }
        }

        if (matteVideoPath == null)
        {
            FrameRgb prevRgb = frame0;
            SmartBrushResult prevRes = result0;
            for (int g = setup.FirstFrame + 1; g <= setup.LastFrame; g++)
            {
                ct.ThrowIfCancellationRequested();
                double sec = Math.Clamp(g / gridFps, 0.0, setup.MaxSeconds > 0 ? setup.MaxSeconds : double.MaxValue);
                FrameRgb? nextRgb = await CaptureAsync(setup.Viewer, setup.Surface, setup.Timeline, setup.Clip, ct, sec);
                if (nextRgb == null)
                    continue;

                SmartBrushResult? stepRes = await Task.Run(() =>
                    SmartBrushSolver.PropagateStep(prevRgb, prevRes.AlphaMask, nextRgb, prevRes.FgHist, prevRes.BgHist), ct);
                if (stepRes == null || stepRes.Contour.Length < 3)
                    break;

                contours[g - setup.FirstFrame] = stepRes.Contour;
                covered++;
                prevRgb = nextRgb;
                prevRes = stepRes;
            }
        }

        // 5. Save RotoAsset & apply to clip via RotoLinks.Apply
        var matte = new RotoMatte(feather, expansion, 100.0, invert, smooth);
        var saved = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            RotoAsset asset = RotoLibrary.Add(setup.Name, setup.SourceAssetId, setup.Clip.Id, setup.SrcW, setup.SrcH, gridFps, setup.FirstFrame, contours, matte);
            RotoApplyResult res = RotoLinks.Apply([setup.Clip], asset);
            return (Asset: asset, Result: res);
        });

        if (saved.Result.Applied == 0)
            return McpResult.Error(saved.Result.Problem ?? "RotoAsset was saved but could not be applied to the clip.");

        return McpResult.Text(new JObject
        {
            ["clipId"] = setup.Clip.Id,
            ["type"] = "Video",
            ["backend"] = backend,
            ["matteVideo"] = matteVideoPath,
            ["rotoAssetId"] = saved.Asset.Id,
            ["rotoAssetName"] = saved.Asset.Name,
            ["gridFps"] = gridFps,
            ["firstFrame"] = setup.FirstFrame,
            ["lastFrame"] = setup.LastFrame,
            ["coveredFrames"] = covered,
            ["totalFrames"] = totalFrames,
            ["verticesFrame0"] = result0.Contour.Length,
            ["feather"] = feather,
            ["expansion"] = expansion,
            ["invert"] = invert,
            ["smooth"] = smooth,
        }.ToString(Newtonsoft.Json.Formatting.Indented));
    }

    private static EffectRef? ApplyImageMatte(TlTimeline timeline, TlClip clip, Vector2[] contour, double feather, double expansion, bool invert, bool smooth)
    {
        EffectRef? fx = RotoSession.Instance.ApplyContour(clip, null, contour, 0, ensureAnimated: false, label: "MCP Rotoscope");
        if (fx != null)
        {
            using (ChangeTracker.Track(timeline, "MCP Rotoscope Matte"))
            {
                ClipEffects? next = clip.Effects;
                next = ClipEffects.WithValue(next, fx.Value, EffectMask.Prefix + "feather", new ParamValue(feather), Components.X, 0, Interpolation.Linear);
                next = ClipEffects.WithValue(next, fx.Value, EffectMask.Prefix + "expand", new ParamValue(expansion), Components.X, 0, Interpolation.Linear);
                next = ClipEffects.WithValue(next, fx.Value, EffectMask.Prefix + "invert", ParamValue.Of(invert), Components.X, 0, Interpolation.Linear);
                next = ClipEffects.WithValue(next, fx.Value, EffectMask.SmoothKey, ParamValue.Of(smooth), Components.X, 0, Interpolation.Linear);
                if (!Equals(next, clip.Effects))
                    clip.Effects = next;
            }
        }
        return fx;
    }

    private static Task<FrameRgb?> CaptureAsync(CameraViewerWindow viewer, VideoSurface surface, TlTimeline timeline, TlClip clip, CancellationToken ct, double? sourceSeconds) =>
        Dispatcher.UIThread.InvokeAsync(() =>
            viewer.CaptureUnmaskedFrameAsync(surface, timeline, clip, 0, ct, sourceSeconds));

    private static TlClip? FindClip(TlTimeline timeline, int id)
    {
        foreach (Track tr in timeline.Tracks)
        {
            foreach (TlClip c in tr.Clips)
            {
                if (c.Id == id)
                    return c;
            }
        }
        return null;
    }

    private static bool TryParsePoints(JArray? arr, out List<Vector2> points)
    {
        points = [];
        if (arr == null)
            return false;
        foreach (JToken item in arr)
        {
            if (item is JArray pair && pair.Count >= 2)
            {
                float x = Math.Clamp(pair[0].Value<float>(), 0f, 1f);
                float y = Math.Clamp(pair[1].Value<float>(), 0f, 1f);
                points.Add(new Vector2(x, y));
            }
        }
        return true;
    }
}
