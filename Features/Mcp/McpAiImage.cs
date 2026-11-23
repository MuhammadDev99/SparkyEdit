namespace SparkyEdit.Mcp;

using Newtonsoft.Json.Linq;
using SparkyEdit.AssetPanel;
using SparkyEdit.Features;
using SparkyEdit.ImageGenPanel;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.ScriptPanel.Api;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TimelinePanel.Features;
using SparkyEdit.TtsPanel;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetCore = global::SparkyEdit.AssetPanel.Core;
using AssetPlacement = global::SparkyEdit.TimelinePanel.Features.AssetPlacement;
using TlTimeline = global::SparkyEdit.TimelinePanel.Core.Timeline;

/// <summary>
/// AI image generation tool for SparkyEdit's MCP server: exposes local Krea-2-Turbo (W4A4 Nunchaku)
/// as <c>generate_ai_image</c>, importing the generated PNG into Assets and optionally placing it on the timeline.
/// </summary>
internal static class McpAiImage
{
    public static void Register(McpTools tools)
    {
        tools.AddExternal(
            "generate_ai_image",
            "Generates a photorealistic or artistic AI image locally on GPU using Krea-2-Turbo (W4A4 Nunchaku), saves it as a PNG in the project's Images folder, imports it into the asset panel, optionally places it on the timeline, and returns the image + asset metadata.",
            """
            {
              "type": "object",
              "properties": {
                "prompt": { "type": "string", "description": "Detailed text description of the image to generate." },
                "width": { "type": "integer", "description": "Image width in pixels (256-1536, rounded to multiple of 16; default 768)." },
                "height": { "type": "integer", "description": "Image height in pixels (256-1536, rounded to multiple of 16; default 768)." },
                "steps": { "type": "integer", "description": "Inference steps (2-8; default 4 for fast ~10s generation)." },
                "seed": { "type": "integer", "description": "Random seed (-1 for random, default -1)." },
                "name": { "type": "string", "description": "Optional asset name (defaults to a sanitized snippet of prompt)." },
                "place": {
                  "description": "Optional: pass true (or {}) to place at playhead, or { \"track\": 1, \"start\": 0, \"duration\": 5, \"x\": 50, \"y\": 50, \"width\": 100 }."
                }
              },
              "required": ["prompt"]
            }
            """,
            (a, ct) => GenerateAiImageAsync(tools, a, ct));
    }

    private static async Task<McpResult> GenerateAiImageAsync(McpTools tools, JObject a, CancellationToken ct)
    {
        string prompt = (Args.Str(a, "prompt") ?? string.Empty).Trim();
        if (prompt.Length == 0)
            return McpResult.Error("prompt is required.");

        if (Krea2Client.FindVenvDir() == null)
            return McpResult.Error(@"Krea-2 environment not found at D:\krea2_venv (or SPARKY_KREA2_PYTHON).");

        int width = Round16(Math.Clamp(Args.Int(a, "width") ?? 768, 256, 1536));
        int height = Round16(Math.Clamp(Args.Int(a, "height") ?? 768, 256, 1536));
        int steps = Math.Clamp(Args.Int(a, "steps") ?? 4, 2, 8);
        long seed = Args.Int(a, "seed") ?? -1;

        (bool hasProject, string destFolder) = await McpCreate.OnUiAsync(() =>
        {
            if (TimelineContext.Instance.ActiveTimeline == null)
                return Task.FromResult((false, string.Empty));
            return Task.FromResult((true, AiPanelUi.ProjectSubfolder("Images")));
        });
        if (!hasProject)
            return McpResult.Error("No project is open in SparkyEdit.");

        JToken? placeToken = a["place"];
        bool wantsPlace = placeToken != null && placeToken.Type != JTokenType.Null &&
                          !(placeToken.Type == JTokenType.Boolean && !(bool)placeToken);

        string clipName = (Args.Str(a, "name") ?? string.Empty).Trim();
        if (clipName.Length == 0)
        {
            string snippet = prompt.Length > 36 ? prompt[..36].Trim() : prompt;
            clipName = SparkyPaths.SanitizeName(snippet);
            if (string.IsNullOrWhiteSpace(clipName))
                clipName = "AI Image";
        }

        string tempPng = Path.Combine(AiPanelUi.WorkTempFolder(), $"mcp_krea2_{Guid.NewGuid():N}.png");
        try
        {
            ImageGenResponse resp = await Krea2Client.GenerateAsync(new ImageGenRequest
            {
                Prompt = prompt,
                OutputPath = tempPng,
                Width = width,
                Height = height,
                Steps = steps,
                Seed = seed,
            }, ct);

            if (!resp.Ok || !File.Exists(tempPng))
                return McpResult.Error(resp.Error ?? "Krea-2 image generation failed.");

            byte[] pngBytes = await File.ReadAllBytesAsync(tempPng, ct);

            (ImageAsset? asset, string destPng, string? importErr) = await McpCreate.OnUiAsync(async () =>
            {
                if (TimelineContext.Instance.ActiveTimeline == null)
                    return ((ImageAsset?)null, string.Empty, "Project was closed before the generated image could be imported.");

                Directory.CreateDirectory(destFolder);
                string finalPath = UniquePngPath(destFolder, clipName);
                File.Copy(tempPng, finalPath, overwrite: false);

                AssetsResult loaded = await AssetCore.Instance.LoadMediaAsync([finalPath]);
                ImageAsset? made = loaded.Images.FirstOrDefault();
                return made == null
                    ? ((ImageAsset?)null, finalPath, "Image PNG was saved, but AssetCore could not import it.")
                    : (made, finalPath, null);
            });

            if (asset == null)
                return McpResult.Error(importErr!);

            var resultJson = new JObject
            {
                ["assetId"] = asset.Id,
                ["assetName"] = asset.Name,
                ["path"] = destPng,
                ["width"] = resp.Width,
                ["height"] = resp.Height,
                ["steps"] = resp.Steps,
                ["seed"] = resp.Seed,
                ["elapsedSeconds"] = resp.ElapsedSec,
            };

            if (wantsPlace)
            {
                string placeSummary = await PlaceGeneratedImageAsync(tools, asset, resp.Width, resp.Height, placeToken!, ct);
                resultJson["placed"] = true;
                resultJson["placementNote"] = placeSummary;
            }
            else
            {
                resultJson["placed"] = false;
            }

            return McpResult.Text(resultJson.ToString(Newtonsoft.Json.Formatting.Indented)).AddImage(pngBytes);
        }
        finally
        {
            if (File.Exists(tempPng))
            {
                try { File.Delete(tempPng); } catch { }
            }
        }
    }

    private static async Task<string> PlaceGeneratedImageAsync(
        McpTools tools,
        ImageAsset asset,
        int pixelsW,
        int pixelsH,
        JToken placeToken,
        CancellationToken ct)
    {
        if (placeToken is JObject place && place.HasValues)
        {
            (bool ok, string? problem, double cw, double ch, double playheadSec) = await McpCreate.OnUiAsync(() =>
            {
                TlTimeline? timeline = TimelineContext.Instance.ActiveTimeline;
                if (timeline == null)
                    return Task.FromResult<(bool, string?, double, double, double)>((false, "No project is open in the editor.", 0, 0, 0));
                if (ExportJob.IsRunning)
                    return Task.FromResult<(bool, string?, double, double, double)>((false, "An export is running.", 0, 0, 0));
                (int w, int h) = ExportJob.CanvasSize(timeline.Width, timeline.Height);
                double fps = timeline.FrameRate.ToFps();
                if (fps <= 0)
                    fps = 30.0;
                return Task.FromResult<(bool, string?, double, double, double)>((true, null, w, h, timeline.PlayheadPosition / fps));
            });
            if (!ok)
                throw new InvalidOperationException(problem!);

            double fit = ScenePolicy.ScaleHundredIsFitToCanvas ? Math.Min(cw / pixelsW, ch / pixelsH) : 1.0;
            double scalePercent = 100.0;
            if (Args.Num(place, "width") is { } widthPct && widthPct > 0)
                scalePercent = widthPct / 100.0 * cw / (pixelsW * fit) * 100.0;
            else if (Args.Num(place, "height") is { } heightPct && heightPct > 0)
                scalePercent = heightPct / 100.0 * ch / (pixelsH * fit) * 100.0;
            else if (Args.Num(place, "scale") is { } raw && raw > 0)
                scalePercent = raw;

            double x = Args.Num(place, "x") ?? 50;
            double y = Args.Num(place, "y") ?? 50;
            double posX = (x - 50.0) / ScenePolicy.PositionPercentOfCanvas;
            double posY = (y - 50.0) / ScenePolicy.PositionPercentOfCanvas * (ScenePolicy.PositionYPointsDown ? 1.0 : -1.0);
            int track = Math.Max(0, Args.Int(place, "track") ?? 1);
            double start = Math.Max(0, Args.Num(place, "start") ?? playheadSec);
            double duration = Args.Num(place, "duration") is { } d && d > 0 ? d : 5.0;
            double rotation = Args.Num(place, "rotation") ?? 0.0;
            double opacity = Args.Num(place, "opacity") ?? 100.0;

            var script = new StringBuilder();
            script.AppendLine($"var c = Sparky.Timeline.AddClip(Sparky.Assets.Get({asset.Id})!, track: {track}, start: {N(start)}, duration: {N(duration)});");
            script.AppendLine($"c.SetPosition({N(posX)}, {N(posY)});");
            script.AppendLine($"c.SetScale({N(scalePercent)});");
            if (Math.Abs(rotation) > 1e-6)
                script.AppendLine($"c.SetRotation({N(rotation)});");
            if (opacity < 99.999)
                script.AppendLine($"c.SetOpacity({N(Math.Clamp(opacity, 0, 100))});");
            if (Args.Str(place, "blend_mode")?.Replace("\\", string.Empty).Replace("\"", string.Empty) is { Length: > 0 } blend)
                script.AppendLine($"c.SetBlendMode(\"{blend}\");");
            script.AppendLine($"Log($\"Placed clip #{{c.Id}} on track {{c.Track}} at {{c.Start:0.###}}s\");");

            McpResult res = await tools.RunScriptCodeAsync(script.ToString(), null, ct);
            string text = string.Join("\n", res.ToJson()["content"]?.OfType<JObject>().Select(c => (string?)c["text"]).Where(t => t != null) ?? []);
            if (res.IsError)
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(text) ? "Could not place generated image on timeline." : text);
            return text;
        }

        await McpCreate.OnUiAsync(() =>
        {
            using var _ = ChangeTracker.Track(label: "MCP Place Generated AI Image");
            AssetPlacement.PlaceAtPlayhead([asset]);
            return Task.FromResult(true);
        });
        return $"Placed \"{asset.Name}\" at playhead (one undo step).";
    }

    private static int Round16(int v) => Math.Max(16, (v + 8) / 16 * 16);

    private static string N(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    private static string UniquePngPath(string folder, string rawName)
    {
        string safe = SparkyPaths.SanitizeName(rawName);
        if (string.IsNullOrWhiteSpace(safe))
            safe = "AI Image";
        string path = Path.Combine(folder, safe + ".png");
        for (int n = 2; File.Exists(path) && n < 10_000; n++)
            path = Path.Combine(folder, $"{safe} ({n}).png");
        return path;
    }
}
