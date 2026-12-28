namespace SparkyEdit.Mcp.Simple;

using Avalonia.Threading;
using Newtonsoft.Json.Linq;
using SparkyEdit.AssetPanel;
using SparkyEdit.Features;
using SparkyEdit.Mcp.Creator;
using SparkyEdit.ScriptPanel.Api;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetCore = global::SparkyEdit.AssetPanel.Core;
using SparkyEdit.PlaybackPipeline.VideoAndImageDecoding;
using TlTimeline = global::SparkyEdit.TimelinePanel.Core.Timeline;

/// <summary>
/// The 10-tool "Fearless" MCP surface: generic, familiar verbs that hide SparkyEdit-specific quirks
/// and let AI build freely with HTML/Canvas/WebGL2, Shadertoy-style HLSL, AI media, and declarative timeline ops.
/// </summary>
internal static class SimpleMcpTools
{
    internal delegate void RegisterFn(string name, string description, string schemaJson, Func<JObject, CancellationToken, Task<McpResult>> handler, bool readOnly = false, bool destructive = false);

    public static void Register(McpTools tools, RegisterFn add)
    {
        add("state",
            "Inspect the open project in one call: projectDir (your unrestricted workspace folder), canvas size, fps, duration, playhead, tracks, clips, assets, and optional audio beats.",
            """
            {
              "type": "object",
              "properties": {
                "include_beats": { "type": "boolean", "description": "Also analyze timeline audio tempo and beats (default false)." }
              }
            }
            """,
            (a, ct) => StateAsync(tools, a, ct), readOnly: true);

        add("import",
            "Load or hot-reload any file from your project folder (or absolute path) into SparkyEdit. Supports media (.mp4, .mov, .webm, .png, .jpg, .wav, .mp3, .glb) AND shaders (.hlsl, .glsl, .speffect). If an asset with the same path is already in the project, it hot-reloads in-place without breaking timeline clips! Optionally pass 'place' to put it on the timeline.",
            """
            {
              "type": "object",
              "properties": {
                "path": { "type": "string", "description": "File path (relative to projectDir or absolute)." },
                "id": { "type": "string", "description": "Optional shader id (for .hlsl/.glsl files)." },
                "name": { "type": "string", "description": "Optional display name (for shaders)." },
                "description": { "type": "string", "description": "Optional description (for shaders)." },
                "place": { "type": "object", "description": "Optional: { track, start, duration, x, y, scale, blend_mode }." }
              },
              "required": ["path"]
            }
            """,
            (a, ct) => ImportAsync(tools, a, ct));

        add("place",
            "Declarative JSON timeline editor (1 atomic undo step). Add, move, trim, delete, animate, keyframe, blend, or apply effects using standard pixels (0,0 = center by default, or origin:'top-left'), timeline seconds, and CSS easings (ease-out, cubic-bezier(...), spring).",
            """
            {
              "type": "object",
              "properties": {
                "ops": {
                  "type": "array",
                  "description": "List of ops: { op:'add'|'text'|'move'|'trim'|'delete'|'transform'|'animate'|'keyframe'|'effect'|'blend'|'transition', ... }",
                  "items": { "type": "object" }
                },
                "preview_at": { "type": "number", "description": "Optional: return a rendered frame at this timeline second after applying." }
              },
              "required": ["ops"]
            }
            """,
            (a, ct) => PlaceAsync(tools, a, ct));

        add("create_visual",
            "Universal visual generator. kind='web': HTML/CSS/Canvas/SVG/WebGL2 (pass duration>0 with window.renderFrame({t,frame,fps,duration,width,height}) for animated video clips, or omit duration for static PNG); kind='shader': HLSL or Shadertoy mainImage generator (auto-places on a Quad if 'place' is given); kind='code': opt-in python/node clip (--mcp-allow-code); kind='ai_image': local GPU image generation; kind='web_image': search Bing/DuckDuckGo/GIFs (returns numbered 4×4 contact sheets) or download/place by index/id/url; kind='3d': Sketchfab search/download or procedural 3D model/scene.",
            """
            {
              "type": "object",
              "properties": {
                "kind": { "type": "string", "enum": ["web", "shader", "code", "ai_image", "web_image", "3d"] },
                "name": { "type": "string" },
                "html": { "type": "string", "description": "For kind='web'." },
                "duration": { "type": "number", "description": "For animated kind='web' or 'code' clips (seconds)." },
                "fps": { "type": "integer", "description": "For animated kind='web' or 'code' (default 24)." },
                "width": { "type": "integer" },
                "height": { "type": "integer" },
                "transparent": { "type": "boolean", "description": "Default true." },
                "animated": { "type": "boolean", "description": "Force animated web clip even if duration omitted." },
                "audio_reactive": { "type": "boolean", "description": "Pass timeline audio { energy, beatPhase, isBeat, bpm } into window.renderFrame (default true when timeline has audio)." },
                "id": { "type": "string", "description": "For kind='shader'." },
                "hlsl": { "type": "string", "description": "For kind='shader' (native HLSL or Shadertoy mainImage)." },
                "passes": { "type": "array", "items": { "type": "object" }, "description": "Optional multipass DAG for kind='shader'." },
                "language": { "type": "string", "enum": ["python", "node"], "description": "For kind='code'." },
                "code": { "type": "string", "description": "For kind='code'." },
                "description": { "type": "string" },
                "prompt": { "type": "string", "description": "For kind='ai_image'." },
                "query": { "type": "string", "description": "For kind='3d' Sketchfab search or kind='web_image' search." },
                "provider": { "type": "string", "enum": ["bing", "duckduckgo", "gifs"], "description": "For kind='web_image' search (default bing)." },
                "filter": { "type": "string", "enum": ["all", "transparent", "photo", "clipart"], "description": "For kind='web_image' search (default all)." },
                "limit": { "type": "integer", "description": "For kind='web_image' search (1-32, default 16 = one 4×4 sheet)." },
                "more": { "type": "boolean", "description": "For kind='web_image' next page." },
                "index": { "type": "integer", "description": "For kind='web_image' add by #index from last contact sheet." },
                "url": { "type": "string", "description": "For kind='web_image' direct image/GIF URL." },
                "uid": { "type": "string", "description": "For kind='3d' Sketchfab download." },
                "spec": { "type": "object", "description": "For kind='3d' procedural model." },
                "scene": { "type": "object", "description": "For kind='3d' build_scene." },
                "place": { "type": "object", "description": "Optional: place on timeline ({ track, start, duration, x, y, scale, blend_mode })." }
              },
              "required": ["kind"]
            }
            """,
            (a, ct) => CreateVisualAsync(tools, a, ct));

        add("create_audio",
            "Generate or transcribe audio. kind='dsp' (JS audio synth script defining render(L,R,sr,duration) or sample(t,sr,i) -> 48kHz WAV), 'tts' (speech), 'voice_design' (invent voice), 'voices' (list speakers), or 'transcribe' (ASR + optional captions).",
            """
            {
              "type": "object",
              "properties": {
                "kind": { "type": "string", "enum": ["dsp", "tts", "voice_design", "voices", "transcribe"] },
                "code": { "type": "string", "description": "For kind='dsp': JS defining render(L, R, sr, duration) or sample(t, sr, i)." },
                "duration": { "type": "number", "description": "For kind='dsp' (seconds, 0.05..60)." },
                "sample_rate": { "type": "integer", "description": "For kind='dsp' (default 48000)." },
                "text": { "type": "string" },
                "voice": { "type": "string" },
                "prompt": { "type": "string" },
                "name": { "type": "string" },
                "source": { "type": "string" },
                "create_text_clips": { "type": "boolean" },
                "format": { "type": "string", "enum": ["json", "words"] },
                "engine": { "type": "string", "enum": ["qwen", "crisper"], "description": "For transcribe: crisper keeps ums and stutters for cleanup." },
                "place": { "type": "object" }
              },
              "required": ["kind"]
            }
            """,
            (a, ct) => CreateAudioAsync(tools, a, ct));

        add("cut_ranges",
            "Remove time ranges (ums, fumbles) from all tracks and close the holes, in sync, one undo step. First get word times with create_audio kind='transcribe' format='words'. Use dry_run first.",
            """
            {
              "type": "object",
              "properties": {
                "ranges": { "type": "array", "items": { "type": "array", "items": { "type": "number" } } },
                "dry_run": { "type": "boolean" }
              },
              "required": ["ranges"]
            }
            """,
            (a, ct) => tools.CallInternalAsync("cut_ranges", a, ct), destructive: true);

        add("speech_edit",
            "Source-cached boolean-toggle speech editing (no re-transcription on edits). action='prepare' (transcribe once + write .edit.json with fillers/stutters/repeats pre-marked false), action='preview' (clean/diff/summary coherence check), action='apply' (map source spans onto current timeline + cut all tracks in sync, 1 undo step).",
            """
            {
              "type": "object",
              "properties": {
                "action": { "type": "string", "enum": ["prepare", "preview", "apply"] },
                "asset": { "type": "string" },
                "engine": { "type": "string", "enum": ["crisper", "qwen"] },
                "language": { "type": "string" },
                "force": { "type": "boolean" },
                "path": { "type": "string" },
                "mode": { "type": "string", "enum": ["clean", "diff", "summary"] },
                "segments": { "type": "string" },
                "search": { "type": "string" },
                "dry_run": { "type": "boolean" }
              },
              "required": ["action"]
            }
            """,
            (a, ct) => tools.CallInternalAsync("speech_edit", a, ct));

        add("preview",
            "Your eyes and sandbox. Test 'web' or 'shader' code without touching the timeline, OR inspect a timeline frame (with optional 1:1 crop) or contact strip (with optional beat ticks).",
            """
            {
              "type": "object",
              "properties": {
                "kind": { "type": "string", "enum": ["timeline", "web", "shader"], "description": "Default 'timeline'." },
                "time": { "type": "number", "description": "Single timeline frame in seconds." },
                "crop": { "type": "object", "description": "Optional 1:1 pixel crop { x, y, width, height } for single frame." },
                "start": { "type": "number" },
                "end": { "type": "number" },
                "frames": { "type": "integer", "description": "Number of frames in strip (default 8, max 16)." },
                "times": { "type": "array", "items": { "type": "number" } },
                "show_beats": { "type": "boolean", "description": "Overlay beat ticks on timeline strip (default false)." },
                "html": { "type": "string", "description": "For sandbox kind='web'." },
                "duration": { "type": "number", "description": "For animated sandbox kind='web'." },
                "fps": { "type": "integer" },
                "width": { "type": "integer" },
                "height": { "type": "integer" },
                "transparent": { "type": "boolean" },
                "audio_reactive": { "type": "boolean", "description": "Pass timeline audio into window.renderFrame for sandbox kind='web' (default true when timeline has audio)." },
                "hlsl": { "type": "string", "description": "For sandbox kind='shader'." }
              }
            }
            """,
            (a, ct) => PreviewAsync(tools, a, ct), readOnly: true);

        add("listen",
            "Hear the timeline audio (or solo clips) as WAV, plus optional tempo/beat analysis.",
            """
            {
              "type": "object",
              "properties": {
                "source": { "type": "string", "enum": ["timeline", "in_out", "clips"] },
                "clip_ids": { "type": "array", "items": { "type": "integer" } },
                "start": { "type": "number" },
                "end": { "type": "number" },
                "max_seconds": { "type": "number" },
                "quality": { "type": "string", "enum": ["speech", "full"] },
                "beats": { "type": "boolean", "description": "Also return beat/tempo analysis." }
              }
            }
            """,
            (a, ct) => ListenAsync(tools, a, ct), readOnly: true);

        add("script",
            "Optional C# escape hatch (Sparky API, 1 undo step) or on-demand reference docs via help='script'|'creator'|'catalog'.",
            """
            {
              "type": "object",
              "properties": {
                "code": { "type": "string", "description": "C# top-level statements against Sparky API." },
                "preview_at": { "type": "number" },
                "help": { "type": "string", "enum": ["script", "creator", "catalog"], "description": "Return reference docs instead of running code." }
              }
            }
            """,
            (a, ct) => ScriptAsync(tools, a, ct));

        add("roto",
            McpRoto.ToolDescription,
            McpRoto.ToolSchema,
            McpRoto.RunAsync);

        add("track",
            McpTrack.ToolDescription,
            McpTrack.ToolSchema,
            McpTrack.RunAsync);

        add("undo",
            "Undo or redo timeline edits (1 call = 1 step). Experiment freely.",
            """
            {
              "type": "object",
              "properties": {
                "action": { "type": "string", "enum": ["undo", "redo"], "description": "Default 'undo'." },
                "steps": { "type": "integer", "minimum": 1, "maximum": 50 }
              }
            }
            """,
            (a, ct) =>
            {
                var copy = (JObject)a.DeepClone();
                copy["action"] ??= "undo";
                return tools.CallInternalAsync("history", copy, ct);
            }, destructive: true);

        add("export",
            "Save the project, render the final video (Documents\\SparkyEdit\\MCP Exports), or capture an offscreen UI video.",
            """
            {
              "type": "object",
              "properties": {
                "action": { "type": "string", "enum": ["save", "start", "status", "cancel", "ui_video", "timeline_view"], "description": "Default 'start'." },
                "filename": { "type": "string" },
                "out_path": { "type": "string" },
                "start": { "type": "number" },
                "end": { "type": "number" },
                "fps": { "type": "integer" },
                "fit_tracks": { "type": "boolean" },
                "scroll_x": { "type": "number" },
                "scroll_y": { "type": "number" },
                "codec": { "type": "string", "enum": ["h264", "h265", "prores", "vp9"] },
                "quality": { "type": "string", "enum": ["high", "medium", "low"] },
                "include_audio": { "type": "boolean" }
              }
            }
            """,
            (a, ct) =>
            {
                string action = (Args.Str(a, "action") ?? "start").ToLowerInvariant();
                if (action == "save")
                    return tools.CallInternalAsync("save_project", new JObject(), ct);
                if (action == "ui_video")
                    return UiVideoCapture.CaptureAsync(a, ct);
                if (action == "timeline_view")
                    return UiVideoCapture.SetTimelineViewAsync(a, ct);
                return tools.CallInternalAsync("export_video", a, ct);
            });
    }

    // ---------------------------------------------------------------- handlers

    private static async Task<McpResult> StateAsync(McpTools tools, JObject a, CancellationToken ct)
    {
        McpResult s = await tools.CallInternalAsync("get_state", new JObject(), ct);
        McpResult d = await tools.CallInternalAsync("describe_project", new JObject(), ct);
        var sb = new StringBuilder();
        try
        {
            JObject stateObj = JObject.Parse(s.TextContent());
            string? pPath = (string?)stateObj["projectPath"];
            if (!string.IsNullOrWhiteSpace(pPath))
                stateObj["projectDir"] = Path.GetDirectoryName(pPath);
            sb.AppendLine(stateObj.ToString(Newtonsoft.Json.Formatting.Indented));
        }
        catch
        {
            sb.AppendLine(s.TextContent());
        }
        if (!d.IsError)
        {
            sb.AppendLine();
            sb.AppendLine(d.TextContent());
        }
        if (Args.Bool(a, "include_beats") == true && tools.HasInternal("analyze_audio"))
        {
            McpResult b = await tools.CallInternalAsync("analyze_audio", new JObject(), ct);
            sb.AppendLine();
            sb.AppendLine(b.TextContent());
        }
        return McpResult.Text(sb.ToString().TrimEnd());
    }

    internal static string ResolveProjectPath(string rawPath, string? projectFilePath)
    {
        string trimmed = rawPath.Trim();
        if (Path.IsPathRooted(trimmed))
            return Path.GetFullPath(trimmed);
        string? dir = string.IsNullOrWhiteSpace(projectFilePath) ? null : Path.GetDirectoryName(projectFilePath);
        return Path.GetFullPath(Path.Combine(dir ?? Environment.CurrentDirectory, trimmed));
    }

    private static async Task<McpResult> ImportAsync(McpTools tools, JObject a, CancellationToken ct)
    {
        string rawPath = Args.Str(a, "path") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(rawPath))
            return McpResult.Error("path is required.");

        string? projFile = await Dispatcher.UIThread.InvokeAsync(() => ProjectContext.Instance.Path);
        string fullPath = ResolveProjectPath(rawPath, projFile);
        if (!File.Exists(fullPath))
            return McpResult.Error("File not found: " + fullPath);

        string ext = Path.GetExtension(fullPath).ToLowerInvariant();
        if (ext is ".hlsl" or ".glsl" or ".speffect")
        {
            string id = (Args.Str(a, "id") ?? Path.GetFileNameWithoutExtension(fullPath)).Trim().ToLowerInvariant().Replace(' ', '-');
            string name = Args.Str(a, "name") ?? Path.GetFileNameWithoutExtension(fullPath);
            string desc = Args.Str(a, "description") ?? $"Custom shader imported from {Path.GetFileName(fullPath)}";
            JObject fxArgs;
            if (ext == ".speffect")
            {
                fxArgs = JObject.Parse(await File.ReadAllTextAsync(fullPath, ct));
                if (Args.Str(fxArgs, "shader") is { Length: > 0 } shRel && fxArgs["hlsl"] == null)
                {
                    string shPath = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(fullPath)!, shRel));
                    if (File.Exists(shPath))
                        fxArgs["hlsl"] = ShadertoyAdapter.Translate(await File.ReadAllTextAsync(shPath, ct));
                }
                fxArgs["id"] ??= id;
                fxArgs["name"] ??= name;
                fxArgs["description"] ??= desc;
            }
            else
            {
                string hlsl = ShadertoyAdapter.Translate(await File.ReadAllTextAsync(fullPath, ct));
                fxArgs = new JObject { ["id"] = id, ["name"] = name, ["description"] = desc, ["hlsl"] = hlsl };
            }

            McpResult res = await tools.CallInternalAsync("create_effect", fxArgs, ct);
            if (!res.IsError && a["place"] is JObject placeObj)
            {
                int track = Math.Max(0, Args.Int(placeObj, "track") ?? 1);
                double start = Math.Max(0, Args.Num(placeObj, "start") ?? 0);
                double duration = Math.Max(0.1, Args.Num(placeObj, "duration") ?? 5.0);
                string escId = ((string?)fxArgs["id"] ?? id).Replace("\\", "\\\\").Replace("\"", "\\\"");
                string sc = $"var _q = Sparky.Timeline.AddShape(\"Quad\", {start.ToString("0.###", CultureInfo.InvariantCulture)}, {duration.ToString("0.###", CultureInfo.InvariantCulture)}, {track});\n_q.Effect(\"{escId}\");\nLog(\"Placed shader Quad clip #\" + _q.Id);";
                McpResult placed = await tools.RunScriptCodeAsync(sc, null, ct);
                return McpResult.Text(res.TextContent() + "\n" + placed.TextContent());
            }
            return res;
        }

        // Media import or in-place hot-reload
        (Asset? existing, string? err) = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (TimelineContext.Instance.ActiveTimeline == null)
                return ((Asset?)null, "No project is open in the editor.");
            Asset? hit = AssetsApi.Pool().FirstOrDefault(x =>
                x.SourcePath.Length > 0 && string.Equals(Path.GetFullPath(x.SourcePath), fullPath, StringComparison.OrdinalIgnoreCase));
            return (hit, (string?)null);
        });
        if (err != null)
            return McpResult.Error(err);

        Asset? asset = existing;
        bool reloaded = false;
        if (existing != null)
        {
            if (existing is CustomAsset existingCustom)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    existingCustom.ReloadManifest();
                    CustomClipHost.Instance.Invalidate(fullPath);
#pragma warning disable CA1416
                    CustomTextureCache.Instance.Invalidate(fullPath);
#pragma warning restore CA1416
                });
            }
            else
            {
                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    VideoDecoderService.Instance.ForgetFailures();
                    ImageTextureService.Instance.ForgetFailures();
                    await AssetCore.Instance.RegenerateAsync([existing]);
                });
            }
            reloaded = true;
        }
        else
        {
            asset = await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                AssetsResult loaded = await AssetCore.Instance.LoadMediaAsync([fullPath]);
                return (Asset?)loaded.Customs.FirstOrDefault()
                    ?? (Asset?)loaded.Videos.FirstOrDefault()
                    ?? (Asset?)loaded.Images.FirstOrDefault()
                    ?? (Asset?)loaded.Audios.FirstOrDefault()
                    ?? loaded.Models.FirstOrDefault();
            });
            if (asset == null)
                return McpResult.Error("SparkyEdit could not import: " + fullPath);
        }

        var outSb = new StringBuilder($"{(reloaded ? "Hot-reloaded" : "Imported")} '{asset.Name}' (asset #{asset.Id}): {fullPath}");
        if (a["place"] is JObject pObj)
        {
            var addOp = (JObject)pObj.DeepClone();
            addOp["op"] = "add";
            addOp["asset_id"] = asset.Id;
            McpResult placed = await PlaceAsync(tools, new JObject { ["ops"] = new JArray(addOp) }, ct);
            outSb.AppendLine().Append(placed.TextContent());
        }
        return McpResult.Text(outSb.ToString());
    }

    private static async Task<McpResult> PlaceAsync(McpTools tools, JObject a, CancellationToken ct)
    {
        if (a["ops"] is not JArray ops)
            return McpResult.Error("ops must be a JSON array.");

        (double w, double h, string? err) = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            TlTimeline? tl = TimelineContext.Instance.ActiveTimeline;
            if (tl == null)
                return (0.0, 0.0, "No project is open in the editor.");
            (int cw, int ch) = ExportJob.CanvasSize(tl.Width, tl.Height);
            return ((double)cw, (double)ch, (string?)null);
        });
        if (err != null)
            return McpResult.Error(err);

        return await PlaceExecutor.ExecuteAsync(tools, ops, w, h, Args.Num(a, "preview_at"), ct);
    }

    private static async Task<McpResult> CreateVisualAsync(McpTools tools, JObject a, CancellationToken ct)
    {
        string kind = (Args.Str(a, "kind") ?? string.Empty).Trim().ToLowerInvariant();
        switch (kind)
        {
            case "web":
            {
                bool isAnimated = Args.Bool(a, "animated") == true || (Args.Num(a, "duration") ?? 0) > 0;
                if (!isAnimated)
                    return await tools.CallInternalAsync("create_html_image", a, ct);

                string html = Args.Str(a, "html") ?? string.Empty;
                if (string.IsNullOrWhiteSpace(html))
                    return McpResult.Error("html is required for kind='web'.");

                double dur = Args.Num(a, "duration") ?? 3.0;
                double placeStart = (a["place"] as JObject) is { } po ? Math.Max(0.0, Args.Num(po, "start") ?? 0.0) : 0.0;
                AudioReactiveTrack? audioTrack = Args.Bool(a, "audio_reactive") != false
                    ? await TryBuildAudioTrackAsync(placeStart, dur, ct)
                    : null;

                var opts = new AnimatedHtmlOptions
                {
                    Html = html,
                    Name = Args.Str(a, "name") ?? "WebClip",
                    Width = Args.Int(a, "width") ?? 1280,
                    Height = Args.Int(a, "height") ?? 720,
                    Fps = Args.Int(a, "fps") ?? 24,
                    Duration = dur,
                    Transparent = Args.Bool(a, "transparent") ?? true,
                    Audio = audioTrack,
                };

                AnimatedWebVideo video;
                try
                {
                    video = await HtmlAnimator.RenderVideoAsync(opts, ct);
                }
                catch (HtmlRenderException ex)
                {
                    return McpResult.Error("Animated web clip failed: " + ex.Message);
                }

                Asset? imported = await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    AssetsResult loaded = await AssetCore.Instance.LoadMediaAsync([video.Path]);
                    return (Asset?)loaded.Videos.FirstOrDefault() ?? loaded.Images.FirstOrDefault();
                });
                if (imported == null)
                    return McpResult.Error($"Rendered {video.Path}, but SparkyEdit could not import it into Assets.");

                var sb = new StringBuilder();
                sb.AppendLine($"Animated web clip '{imported.Name}' (asset #{imported.Id}) ready: {video.Width}x{video.Height} @ {video.Fps} fps ({video.TotalFrames} frames, {(video.CacheHit ? "cache hit" : "rendered")}).");
                sb.AppendLine("File: " + video.Path);
                foreach (string w in video.Warnings)
                    sb.AppendLine("Warning: " + w);

                if (a["place"] is JObject placeObj)
                {
                    var addOp = (JObject)placeObj.DeepClone();
                    addOp["op"] = "add";
                    addOp["asset_id"] = imported.Id;
                    McpResult placed = await PlaceAsync(tools, new JObject { ["ops"] = new JArray(addOp) }, ct);
                    sb.AppendLine(placed.TextContent());
                }
                return McpResult.Text(sb.ToString().TrimEnd());
            }
            case "shader":
            {
                var copy = (JObject)a.DeepClone();
                if (Args.Str(copy, "hlsl") is { Length: > 0 } hlsl)
                    copy["hlsl"] = ShadertoyAdapter.Translate(hlsl);

                McpResult created = await tools.CallInternalAsync("create_effect", copy, ct);
                if (created.IsError || a["place"] is not JObject placeObj)
                    return created;

                string? fxId = Args.Str(copy, "id");
                if (string.IsNullOrWhiteSpace(fxId))
                    return created;

                int track = Math.Max(0, Args.Int(placeObj, "track") ?? 1);
                double start = Math.Max(0, Args.Num(placeObj, "start") ?? 0);
                double duration = Math.Max(0.1, Args.Num(placeObj, "duration") ?? 5.0);
                string escId = fxId.Replace("\\", "\\\\").Replace("\"", "\\\"");
                string placeScript = $"var _q = Sparky.Timeline.AddShape(\"Quad\", {start.ToString("0.###", CultureInfo.InvariantCulture)}, {duration.ToString("0.###", CultureInfo.InvariantCulture)}, {track});\n_q.Effect(\"{escId}\");\nLog(\"Placed shader Quad clip #\" + _q.Id);";
                McpResult placed = await tools.RunScriptCodeAsync(placeScript, null, ct);
                return McpResult.Text(created.TextContent() + "\n" + placed.TextContent());
            }
            case "code":
            {
                if (!tools.Options.AllowCode)
                    return McpResult.Error("Code-backed clips are disabled by default. Restart SparkyEdit with --mcp-allow-code (or SPARKY_MCP_ALLOW_CODE=1) to enable python/node clips.");

                string lang = Args.Str(a, "language") ?? "python";
                string code = Args.Str(a, "code") ?? string.Empty;
                if (string.IsNullOrWhiteSpace(code))
                    return McpResult.Error("code is required for kind='code'.");

                var opts = new CodeClipOptions
                {
                    Language = lang,
                    Code = code,
                    Name = Args.Str(a, "name") ?? "CodeClip",
                    Width = Args.Int(a, "width") ?? 1280,
                    Height = Args.Int(a, "height") ?? 720,
                    Fps = Args.Int(a, "fps") ?? 24,
                    Duration = Args.Num(a, "duration") ?? 3.0,
                };
                CodeClipResult clipRes;
                try
                {
                    clipRes = await CodeClipRunner.RunAsync(opts, ct);
                }
                catch (Exception ex)
                {
                    return McpResult.Error(ex.Message);
                }

                Asset? imported = await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    AssetsResult loaded = await AssetCore.Instance.LoadMediaAsync([clipRes.Path]);
                    return (Asset?)loaded.Videos.FirstOrDefault() ?? (Asset?)loaded.Images.FirstOrDefault() ?? loaded.Audios.FirstOrDefault();
                });
                if (imported == null)
                    return McpResult.Error($"Generated {clipRes.Path}, but SparkyEdit could not import it into Assets.");

                var sb = new StringBuilder($"Code clip '{imported.Name}' (asset #{imported.Id}) ready ({(clipRes.CacheHit ? "cache hit" : "rendered")}): {clipRes.Path}");
                if (a["place"] is JObject placeObj)
                {
                    var addOp = (JObject)placeObj.DeepClone();
                    addOp["op"] = "add";
                    addOp["asset_id"] = imported.Id;
                    McpResult placed = await PlaceAsync(tools, new JObject { ["ops"] = new JArray(addOp) }, ct);
                    sb.AppendLine().Append(placed.TextContent());
                }
                return McpResult.Text(sb.ToString());
            }
            case "ai_image":
                return await tools.CallInternalAsync("generate_ai_image", a, ct);
            case "web_image":
                if (Args.Int(a, "index") != null || !string.IsNullOrWhiteSpace(Args.Str(a, "id")) || !string.IsNullOrWhiteSpace(Args.Str(a, "url")))
                    return await tools.CallInternalAsync("web_image_add", a, ct);
                return await tools.CallInternalAsync("web_image_search", a, ct);
            case "3d":
                if (!string.IsNullOrWhiteSpace(Args.Str(a, "query")))
                    return await tools.CallInternalAsync("sketchfab_search", a, ct);
                if (!string.IsNullOrWhiteSpace(Args.Str(a, "uid")))
                    return await tools.CallInternalAsync("sketchfab_download", a, ct);
                if (a["scene"] != null)
                    return await tools.CallInternalAsync("build_scene", a["scene"] as JObject ?? a, ct);
                return await tools.CallInternalAsync("create_model", a, ct);
            default:
                return McpResult.Error($"Unknown visual kind '{kind}'. Valid: web, shader, code, ai_image, web_image, 3d.");
        }
    }

    private static async Task<McpResult> CreateAudioAsync(McpTools tools, JObject a, CancellationToken ct)
    {
        string kind = (Args.Str(a, "kind") ?? string.Empty).Trim().ToLowerInvariant();
        if (kind == "dsp")
        {
            string code = Args.Str(a, "code") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(code))
                return McpResult.Error("code is required for kind='dsp'. Define render(L, R, sr, duration) or sample(t, sr, i).");

            var opts = new AudioDspOptions
            {
                Code = code,
                Name = Args.Str(a, "name") ?? "DspAudio",
                Duration = Args.Num(a, "duration") ?? 2.0,
                SampleRate = Args.Int(a, "sample_rate") ?? 48000,
            };
            AudioDspResult wav;
            try
            {
                wav = await AudioDspRunner.RenderWavAsync(opts, ct);
            }
            catch (Exception ex)
            {
                return McpResult.Error(ex.Message);
            }

            Asset? imported = await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                AssetsResult loaded = await AssetCore.Instance.LoadMediaAsync([wav.Path]);
                return (Asset?)loaded.Audios.FirstOrDefault();
            });
            if (imported == null)
                return McpResult.Error($"Generated {wav.Path}, but SparkyEdit could not import it into Assets.");

            var sb = new StringBuilder($"DSP audio '{imported.Name}' (asset #{imported.Id}) ready: {wav.Duration:0.###}s @ {wav.SampleRate} Hz ({(wav.CacheHit ? "cache hit" : "rendered")}).\nFile: {wav.Path}");
            if (a["place"] is JObject placeObj)
            {
                var addOp = (JObject)placeObj.DeepClone();
                addOp["op"] = "add";
                addOp["asset_id"] = imported.Id;
                McpResult placed = await PlaceAsync(tools, new JObject { ["ops"] = new JArray(addOp) }, ct);
                sb.AppendLine().Append(placed.TextContent());
            }
            return McpResult.Text(sb.ToString());
        }

        return kind switch
        {
            "tts" => await tools.CallInternalAsync("generate_speech", a, ct),
            "voice_design" => await tools.CallInternalAsync("design_voice", a, ct),
            "voices" => await tools.CallInternalAsync("list_tts_voices", a, ct),
            "transcribe" => await tools.CallInternalAsync("transcribe_audio", a, ct),
            _ => McpResult.Error($"Unknown audio kind '{kind}'. Valid: dsp, tts, voice_design, voices, transcribe."),
        };
    }

    private static async Task<McpResult> PreviewAsync(McpTools tools, JObject a, CancellationToken ct)
    {
        string kind = (Args.Str(a, "kind") ?? "timeline").Trim().ToLowerInvariant();
        if (kind == "web")
        {
            bool isAnimated = Args.Bool(a, "animated") == true || (Args.Num(a, "duration") ?? 0) > 0;
            if (!isAnimated)
                return await tools.CallInternalAsync("preview_html", a, ct);

            string html = Args.Str(a, "html") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(html))
                return McpResult.Error("html is required for sandbox kind='web'.");

            double dur = Args.Num(a, "duration") ?? 3.0;
            double startAt = Math.Max(0.0, Args.Num(a, "start") ?? 0.0);
            AudioReactiveTrack? audioTrack = Args.Bool(a, "audio_reactive") != false
                ? await TryBuildAudioTrackAsync(startAt, dur, ct)
                : null;

            var opts = new AnimatedHtmlOptions
            {
                Html = html,
                Width = Args.Int(a, "width") ?? 1280,
                Height = Args.Int(a, "height") ?? 720,
                Fps = Args.Int(a, "fps") ?? 24,
                Duration = dur,
                Transparent = Args.Bool(a, "transparent") ?? true,
                Audio = audioTrack,
            };
            try
            {
                (byte[] png, List<string> warnings) = await HtmlAnimator.PreviewStripAsync(opts, Args.Int(a, "frames") ?? 8, ct);
                var text = new StringBuilder($"Sandbox animated web preview ({opts.Width}x{opts.Height}, {opts.Duration:0.##}s @ {opts.Fps}fps).");
                foreach (string w in warnings)
                    text.AppendLine().Append("Warning: ").Append(w);
                return McpResult.Text(text.ToString()).AddImage(png);
            }
            catch (HtmlRenderException ex)
            {
                return McpResult.Error("Sandbox web preview failed: " + ex.Message);
            }
        }

        if (kind == "shader")
        {
            var copy = (JObject)a.DeepClone();
            if (Args.Str(copy, "hlsl") is { Length: > 0 } hlsl)
                copy["hlsl"] = ShadertoyAdapter.Translate(hlsl);
            return await tools.CallInternalAsync("preview_effect", copy, ct);
        }

        // Timeline single-frame (with optional 1:1 crop)
        if (a["time"] != null && a["times"] == null && a["start"] == null && a["end"] == null && a["frames"] == null)
        {
            CropRect? crop = null;
            if (a["crop"] is JObject c)
            {
                crop = new CropRect(
                    Args.Int(c, "x") ?? 0,
                    Args.Int(c, "y") ?? 0,
                    Math.Max(16, Args.Int(c, "width") ?? Args.Int(c, "w") ?? 512),
                    Math.Max(16, Args.Int(c, "height") ?? Args.Int(c, "h") ?? 512));
            }
            int maxWidth = Math.Clamp(Args.Int(a, "max_width") ?? 1280, 64, 4096);
            ShotResult shot = await FrameCapture.CaptureAsync(Args.Num(a, "time"), maxWidth, Args.Bool(a, "use_proxy") ?? false, crop);
            if (shot.Png == null)
                return McpResult.Error(shot.Error ?? "The frame could not be captured.");
            return McpResult.Text(shot.Description).AddImage(shot.Png);
        }

        var stripArgs = (JObject)a.DeepClone();
        if (stripArgs["n"] == null && stripArgs["frames"] != null)
            stripArgs["n"] = stripArgs["frames"];
        return await tools.CallInternalAsync("screenshot_strip", stripArgs, ct);
    }

    private static async Task<McpResult> ListenAsync(McpTools tools, JObject a, CancellationToken ct)
    {
        McpResult res = await tools.CallInternalAsync("listen", a, ct);
        if (Args.Bool(a, "beats") == true && tools.HasInternal("analyze_audio"))
        {
            McpResult b = await tools.CallInternalAsync("analyze_audio", a, ct);
            res.AddText("\n" + b.TextContent());
        }
        return res;
    }

    private static Task<McpResult> ScriptAsync(McpTools tools, JObject a, CancellationToken ct)
    {
        string? help = Args.Str(a, "help")?.Trim().ToLowerInvariant();
        if (help == "script")
            return Task.FromResult(McpResult.Text(McpGuide.Text));
        if (help == "creator")
            return Task.FromResult(McpResult.Text(CreatorGuide.Text));
        if (help == "catalog")
            return tools.CallInternalAsync("get_catalog", new JObject(), ct);
        return tools.CallInternalAsync("run_script", a, ct);
    }

    private static async Task<AudioReactiveTrack?> TryBuildAudioTrackAsync(double startSec, double durationSec, CancellationToken ct)
    {
        try
        {
            double endSec = startSec + Math.Max(0.1, durationSec);
            MixdownPlan? plan = await McpCreate.OnUiAsync(() => Task.FromResult(AudioHooks.PlanMixdown(startSec, endSec)));
            if (plan == null)
                return null;
            MixdownResult mix = await Task.Run(() => AudioHooks.RenderMixdown(plan, ct), ct);
            if (mix.Mono.Length == 0)
                return null;
            BeatResult br = await Task.Run(() => BeatAnalysis.AnalyzeCached(mix.Mono, mix.SampleRate, new BeatOptions(EnergyStep: 0.05), mix.StartSeconds), ct);
            double[] energy = br.EnergyDb.Select(db => Math.Clamp((db + 60.0) / 60.0, 0.0, 1.0)).ToArray();
            return new AudioReactiveTrack(startSec, endSec, br.Bpm ?? 0.0, br.Beats, energy);
        }
        catch (Exception)
        {
            return null;
        }
    }
}
