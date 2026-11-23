namespace SparkyEdit.Mcp;

using Newtonsoft.Json.Linq;
using SparkyEdit.AssetPanel;
using SparkyEdit.EffectsPanel;
using SparkyEdit.Features;
using SparkyEdit.Mcp.Creator;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.ScriptPanel.Api;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;
using TlTimeline = global::SparkyEdit.TimelinePanel.Core.Timeline;

/// <summary>
/// Whole scenes in few calls. <c>build_scene</c> builds / finds the models, puts one 3D clip per item on the timeline and places it in METRES (Y up, 0,0,0 = the middle of the frame at the
/// floor level you choose); the whole call is one undo step. <c>scene_report</c> reads the placed models back (position, size, bounding box) and flags floating, sunken and overlapping ones.
/// <para>
/// Units: one unit of a model file is one metre; the frame at z = 0 is <see cref="ScenePolicy.CanvasHeightMetres"/> metres tall. A clip's Position is in percent of the canvas
/// (X of the width, Y of the height, positive Y = DOWN) and in 0.02 world units for Z; a model's centre of its bounding box sits at the Position. This class converts both ways.
/// </para>
/// </summary>
internal static class McpScene
{
    private const float Rad = MathF.PI / 180f;

    public static void Register(McpTools tools)
    {
        McpPose.Register(tools);
        McpZFighting.Register(tools);

        tools.AddExternal("build_scene",
            "Builds a whole 3D scene in one call and puts it on the timeline as ONE undo step (rolled back completely when anything fails). Each item is a model (a spec object as in create_model, the name of an existing " +
            "model asset, or the name of an entry of the top level \"models\" object) with a position in METRES (x right, y up, z toward the viewer; the point of the model named by \"anchor\", default \"bottom\", goes there), " +
            "rotation (degrees), scale (1 = natural size) and optional track / start / duration. Models are built once per name. Use scene_report afterwards to check placement. Read get_creator_guide first.",
            """
            {
              "type": "object",
              "properties": {
                "name": { "type": "string", "description": "Only used in the reply." },
                "models": { "type": "object", "description": "Optional library: { \"book\": <spec>, ... }. Items refer to an entry by name with \"model\": \"book\"." },
                "start": { "type": "number", "description": "Default start (seconds) of every item (default 0)." },
                "duration": { "type": "number", "description": "Default duration (seconds, default 10)." },
                "items": {
                  "type": "array",
                  "description": "[{ \"model\": <spec object | asset name | models key>, \"name\": \"desk\", \"position\": [x,y,z], \"rotation\": [x,y,z], \"scale\": 1 or [x,y,z], \"anchor\": \"bottom\", \"track\": 1, \"start\": 0, \"duration\": 10 }, ...]",
                  "items": { "type": "object" }
                }
              },
              "required": ["items"]
            }
            """,
            (a, ct) => McpCreate.RunGated(() => BuildSceneAsync(tools, a, ct), ct));

        tools.AddExternal("scene_report",
            "Reads the 3D models on the timeline back in metres: name, centre, size, bounding box, rotation, scale. Flags models that float above or sink below the floor, and pairs that overlap. " +
            "Use it to fix placement without guessing. Boxes are axis aligned (a turned model has a bigger box than it looks), so overlaps are hints, not proof.",
            """
            {
              "type": "object",
              "properties": {
                "floor_y": { "type": "number", "description": "Height of the floor in metres (default 0)." },
                "tolerance": { "type": "number", "description": "Metres of slack before something counts as floating / sunken / overlapping (default 0.02)." },
                "time": { "type": "number", "description": "Seconds on the timeline to read (default: each clip at its own start)." }
              }
            }
            """,
            (a, _) => SceneReportAsync(a));
    }

    // ------------------------------------------------------------------ unit mapping

    private static (double W, double H) Canvas(TlTimeline timeline)
    {
        (int w, int h) = ExportJob.CanvasSize(timeline.Width, timeline.Height);
        return (w, h);
    }

    /// <summary>Metres (x right, y up, z toward the viewer) to the clip's Position numbers.</summary>
    private static Vector3 ToPosition(Vector3 metres, double canvasW, double canvasH)
    {
        double k = ScenePolicy.ModelUnitWorld;                                   // world units per metre
        double worldW = ScenePolicy.CanvasWorldHeight * canvasW / canvasH;
        double x = metres.X * k / worldW * 100.0 / ScenePolicy.PositionPercentOfCanvas;
        double y = metres.Y * k / ScenePolicy.CanvasWorldHeight * 100.0 / ScenePolicy.PositionPercentOfCanvas * (ScenePolicy.PositionYPointsDown ? -1.0 : 1.0);
        double z = metres.Z * k / ScenePolicy.PositionZWorldPerUnit;
        return new Vector3((float)x, (float)y, (float)z);
    }

    private static Vector3 ToMetres(Vector3 position, double canvasW, double canvasH)
    {
        double k = ScenePolicy.ModelUnitWorld;
        double worldW = ScenePolicy.CanvasWorldHeight * canvasW / canvasH;
        double x = position.X * ScenePolicy.PositionPercentOfCanvas / 100.0 * worldW / k;
        double y = position.Y * ScenePolicy.PositionPercentOfCanvas / 100.0 * ScenePolicy.CanvasWorldHeight / k * (ScenePolicy.PositionYPointsDown ? -1.0 : 1.0);
        double z = position.Z * ScenePolicy.PositionZWorldPerUnit / k;
        return new Vector3((float)x, (float)y, (float)z);
    }

    /// <summary>The same turn the clip's Transform applies: Z (clockwise on screen), then X, then Y.</summary>
    private static Matrix4x4 RotationOf(Vector3 degrees)
        => Matrix4x4.CreateRotationZ(degrees.Z * Rad * (ScenePolicy.RotationZClockwise ? -1f : 1f))
         * Matrix4x4.CreateRotationX(degrees.X * Rad)
         * Matrix4x4.CreateRotationY(degrees.Y * Rad);

    private static string F(float v) => v.ToString("0.#####", CultureInfo.InvariantCulture);

    private static Vector3 Vec(JToken? t, Vector3 fallback, string what, int item)
    {
        if (t == null || t.Type == JTokenType.Null)
            return fallback;
        if (t.Type is JTokenType.Integer or JTokenType.Float)
            return new Vector3((float)t);
        if (t is JArray { Count: 3 } a && a.All(x => x.Type is JTokenType.Integer or JTokenType.Float))
            return new Vector3((float)a[0], (float)a[1], (float)a[2]);
        throw new ModelSpecException($"Item {item}: \"{what}\" has to be [x, y, z] numbers" + (what == "scale" ? " (or one number)." : "."));
    }

    // ------------------------------------------------------------------ build_scene

    private sealed class Resolved
    {
        public required int AssetId { get; init; }
        public required string AssetName { get; init; }
        public required Vector3 Min { get; init; }
        public required Vector3 Max { get; init; }
        public required Dictionary<string, Vector3> Anchors { get; init; }
        public List<string> Warnings { get; } = [];
    }

    private static async Task<McpResult> BuildSceneAsync(McpTools tools, JObject a, CancellationToken ct)
    {
        if (a["items"] is not JArray items || items.Count == 0)
            return McpResult.Error("items has to be a list of { model, position, ... } objects.");
        if (items.Count > 400)
            return McpResult.Error("At most 400 items per build_scene call. Split the scene over several calls.");

        double defaultStart = Args.Num(a, "start") ?? 0;
        double defaultDuration = Args.Num(a, "duration") ?? 10;
        JObject library = a["models"] as JObject ?? new JObject();

        (bool ok, string? canvasProblem, double cw, double ch) = await McpCreate.OnUiAsync(() => Task.FromResult(ReadCanvas()));
        if (!ok)
            return McpResult.Error(canvasProblem!);

        // 1. models: built / found once per name or per identical spec
        var byKey = new Dictionary<string, Resolved>(StringComparer.OrdinalIgnoreCase);
        var resolved = new Resolved[items.Count];
        var notes = new List<string>();
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is not JObject item)
                return McpResult.Error($"Item {i} has to be an object.");
            JToken? modelToken = item["model"];
            if (modelToken == null)
                return McpResult.Error($"Item {i} ({Str(item["name"]) ?? "unnamed"}) has no \"model\".");

            string key;
            JObject? spec = null;
            string? assetName = null;
            if (modelToken is JObject direct)
            {
                spec = direct;
                key = "spec:" + direct.ToString(Newtonsoft.Json.Formatting.None);
            }
            else if (Str(modelToken) is { Length: > 0 } text)
            {
                if (library[text] is JObject fromLibrary)
                {
                    spec = fromLibrary;
                    key = "lib:" + text;
                }
                else
                {
                    assetName = text;
                    key = "asset:" + text;
                }
            }
            else
            {
                return McpResult.Error($"Item {i}: \"model\" has to be a spec object, the name of a model asset or a key of \"models\".");
            }

            if (!byKey.TryGetValue(key, out Resolved? model))
            {
                McpResult? failure;
                (model, failure) = spec != null ? await FromSpecAsync(spec, i) : await FromAssetAsync(assetName!, i);
                if (model == null)
                    return failure!;
                byKey[key] = model;
                notes.AddRange(model.Warnings);
            }
            resolved[i] = model;
        }

        // 2. the script: one clip per item, transform set from metres
        var script = new StringBuilder();
        var summary = new StringBuilder();
        for (int i = 0; i < items.Count; i++)
        {
            var item = (JObject)items[i];
            Resolved m = resolved[i];
            string label = Str(item["name"]) ?? m.AssetName;
            try
            {
                Vector3 target = Vec(item["position"], Vector3.Zero, "position", i);
                Vector3 rot = Vec(item["rotation"], Vector3.Zero, "rotation", i);
                Vector3 scale = Vec(item["scale"], Vector3.One, "scale", i);
                if (scale.X <= 0 || scale.Y <= 0 || scale.Z <= 0)
                    throw new ModelSpecException($"Item {i}: \"scale\" has to be above zero.");

                string anchorName = Str(item["anchor"]) ?? "bottom";
                if (!m.Anchors.TryGetValue(anchorName, out Vector3 anchor))
                    throw new ModelSpecException($"Item {i} ({label}): the model has no anchor \"{anchorName}\". Anchors: {string.Join(", ", m.Anchors.Keys)}.");

                // the clip's Position is where the bounding box CENTRE goes: shift so that the anchor lands on the target
                Vector3 center = (m.Min + m.Max) * 0.5f;
                Vector3 offset = Vector3.Transform((anchor - center) * scale, RotationOf(rot));
                Vector3 centerMetres = target - offset;
                Vector3 pos = ToPosition(centerMetres, cw, ch);

                int track = (int)(Args.Num(item, "track") ?? (1 + i));
                double start = Args.Num(item, "start") ?? defaultStart;
                double duration = Args.Num(item, "duration") ?? defaultDuration;

                script.AppendLine($"{{ var c = Sparky.Timeline.AddClip(Sparky.Assets.Get({m.AssetId})!, track: {track}, start: {start.ToString("0.###", CultureInfo.InvariantCulture)}, duration: {duration.ToString("0.###", CultureInfo.InvariantCulture)});");
                script.AppendLine($"  var t = c.Effect(\"transform\"); t.Set(\"scale\", {F(scale.X * 100f)}, {F(scale.Y * 100f)}, {F(scale.Z * 100f)}); t.Set(\"rotation\", {F(rot.X)}, {F(rot.Y)}, {F(rot.Z)}); t.Set(\"position\", {F(pos.X)}, {F(pos.Y)}, {F(pos.Z)}); }}");
                summary.AppendLine($"  {label}: \"{m.AssetName}\" at ({F(target.X)}, {F(target.Y)}, {F(target.Z)}) m, track {track}");
            }
            catch (ModelSpecException ex)
            {
                return McpResult.Error(ex.Message);
            }
        }

        McpResult run = await tools.RunScriptCodeAsync(script.ToString(), null, ct);
        if (run.IsError)
            return run;

        var text2 = new StringBuilder();
        text2.AppendLine($"Scene '{Str(a["name"]) ?? "scene"}': {items.Count} item(s) placed with {byKey.Count} model(s), as ONE undo step (history tool undoes all of it).");
        text2.Append(summary);
        foreach (string w in notes.Distinct())
            text2.AppendLine("Warning: " + w);
        text2.AppendLine("Next: scene_report to check floating / overlapping items, then screenshot_frame.");
        return McpResult.Text(text2.ToString().TrimEnd());
    }

    private static string? Str(JToken? t) => t?.Type == JTokenType.String ? (string?)t : null;

    private static (bool, string?, double, double) ReadCanvas()
    {
        TlTimeline? timeline = TimelineContext.Instance.ActiveTimeline;
        if (timeline == null)
            return (false, "No project is open in the editor.", 0, 0);
        if (ExportJob.IsRunning)
            return (false, "An export is running: the project cannot be edited until it is finished.", 0, 0);
        (double w, double h) = Canvas(timeline);
        return (true, null, w, h);
    }

    private static async Task<(Resolved?, McpResult?)> FromSpecAsync(JObject spec, int item)
    {
        McpResult? error = null;
        BuiltModel? built = await Task.Run(() => McpCreate.TryBuild(spec, out error));
        if (built == null)
            return (null, error ?? McpResult.Error($"Item {item}: the model description could not be built."));

        McpCreate.ImportOutcome imported = await McpCreate.ImportModelAsync(built);
        if (imported.Asset == null)
            return (null, McpResult.Error($"Item {item}: " + (imported.Problem ?? "the model could not be added.")));

        var result = new Resolved { AssetId = imported.Asset.Id, AssetName = imported.Asset.Name, Min = built.Min, Max = built.Max, Anchors = built.Anchors };
        result.Warnings.AddRange(built.Warnings);
        return (result, null);
    }

    private static async Task<(Resolved?, McpResult?)> FromAssetAsync(string name, int item)
    {
        return await McpCreate.OnUiAsync(() =>
        {
            ModelAsset? found = AssetsApi.Pool().OfType<ModelAsset>().FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))
                ?? AssetsApi.Pool().OfType<ModelAsset>().FirstOrDefault(x => x.Name.Contains(name, StringComparison.OrdinalIgnoreCase));
            if (found == null)
                return Task.FromResult<(Resolved?, McpResult?)>((null, McpResult.Error($"Item {item}: there is no model asset (or entry of \"models\") called '{name}'. Models in the project: " +
                    string.Join(", ", AssetsApi.Pool().OfType<ModelAsset>().Select(x => x.Name).Take(40)) + ".")));

            ModelData? data = ModelImporter.TryLoad(found, out string? error);
            if (data == null)
                return Task.FromResult<(Resolved?, McpResult?)>((null, McpResult.Error($"Item {item}: model '{found.Name}' could not be read: {error}")));

            Vector3 c = data.Center;
            var anchors = new Dictionary<string, Vector3>(StringComparer.OrdinalIgnoreCase)
            {
                ["top"] = new Vector3(c.X, data.Max.Y, c.Z),
                ["bottom"] = new Vector3(c.X, data.Min.Y, c.Z),
                ["center"] = c,
                ["front"] = new Vector3(c.X, c.Y, data.Max.Z),
                ["back"] = new Vector3(c.X, c.Y, data.Min.Z),
                ["left"] = new Vector3(data.Min.X, c.Y, c.Z),
                ["right"] = new Vector3(data.Max.X, c.Y, c.Z),
            };
            // an imported asset's own size multiplier changes its metres
            float k = (float)Math.Max(1e-6, found.SizeMultiplier);
            Resolved r = new() { AssetId = found.Id, AssetName = found.Name, Min = data.Min * k, Max = data.Max * k, Anchors = anchors.ToDictionary(p => p.Key, p => p.Value * k, StringComparer.OrdinalIgnoreCase) };
            return Task.FromResult<(Resolved?, McpResult?)>((r, null));
        });
    }

    // ------------------------------------------------------------------ scene_report

    private sealed record Box(string Name, int ClipId, Vector3 Center, Vector3 Size, Vector3 Min, Vector3 Max, Vector3 Rotation, Vector3 Scale);

    private static Task<McpResult> SceneReportAsync(JObject a) => McpCreate.OnUiAsync(() =>
    {
        TlTimeline? timeline = TimelineContext.Instance.ActiveTimeline;
        if (timeline == null)
            return Task.FromResult(McpResult.Error("No project is open in the editor."));

        float floor = (float)(Args.Num(a, "floor_y") ?? 0);
        float tol = (float)Math.Max(0.0, Args.Num(a, "tolerance") ?? 0.02);
        double? at = Args.Num(a, "time");
        (double cw, double ch) = Canvas(timeline);
        double fps = ApiUtil.Fps();

        var cache = new Dictionary<ModelAsset, (Vector3 Min, Vector3 Max)?>();
        var boxes = new List<Box>();
        var problems = new List<string>();
        foreach (TlClip clip in TimelineEditor.Clips.GetAll())
        {
            if (clip.Asset is not ModelAsset model)
                continue;
            if (!cache.TryGetValue(model, out (Vector3, Vector3)? bounds))
            {
                ModelData? data = ModelImporter.TryLoad(model, out _);
                float k = (float)Math.Max(1e-6, model.SizeMultiplier);
                bounds = data == null ? null : (data.Min * k, data.Max * k);
                cache[model] = bounds;
            }
            if (bounds == null)
            {
                problems.Add($"'{model.Name}' (clip {clip.Id}) could not be read.");
                continue;
            }

            int frame = at != null ? ApiUtil.ToFrames(at.Value) - clip.Start : 0;
            EffectRef transform = EffectRegistry.Transform.Ref;
            ParamValue p = ClipEffects.Get(clip.Effects, transform, "position", frame);
            ParamValue r = ClipEffects.Get(clip.Effects, transform, "rotation", frame);
            ParamValue s = ClipEffects.Get(clip.Effects, transform, "scale", frame);
            Vector3 scale = new((float)(s.X / 100.0), (float)(s.Y / 100.0), (float)(s.Z / 100.0));
            Vector3 rot = new((float)r.X, (float)r.Y, (float)r.Z);
            Vector3 center = ToMetres(new Vector3((float)p.X, (float)p.Y, (float)p.Z), cw, ch);

            (Vector3 lo, Vector3 hi) = bounds.Value;
            Vector3 mid = (lo + hi) * 0.5f, half = (hi - lo) * 0.5f;
            Matrix4x4 rotation = RotationOf(rot);
            Vector3 min = new(float.MaxValue), max = new(float.MinValue);
            for (int corner = 0; corner < 8; corner++)
            {
                var c = new Vector3((corner & 1) == 0 ? -half.X : half.X, (corner & 2) == 0 ? -half.Y : half.Y, (corner & 4) == 0 ? -half.Z : half.Z);
                Vector3 w = center + Vector3.Transform(c * scale, rotation);
                min = Vector3.Min(min, w);
                max = Vector3.Max(max, w);
            }
            boxes.Add(new Box(model.Name, clip.Id, center, max - min, min, max, rot, scale));
        }

        if (boxes.Count == 0)
            return Task.FromResult(McpResult.Text("There are no 3D models on the timeline."));

        var sb = new StringBuilder();
        sb.AppendLine($"{boxes.Count} model clip(s). Metres; x right, y up, z toward the viewer. Floor at y = {F(floor)}, tolerance {F(tol)} m. Boxes are axis aligned.");
        foreach (Box b in boxes.Take(120))
            sb.AppendLine($"  #{b.ClipId} {b.Name}: centre ({F(b.Center.X)}, {F(b.Center.Y)}, {F(b.Center.Z)}) size ({F(b.Size.X)} x {F(b.Size.Y)} x {F(b.Size.Z)}) y {F(b.Min.Y)}..{F(b.Max.Y)} rot ({F(b.Rotation.X)}, {F(b.Rotation.Y)}, {F(b.Rotation.Z)}) scale ({F(b.Scale.X)}, {F(b.Scale.Y)}, {F(b.Scale.Z)})");
        if (boxes.Count > 120)
            sb.AppendLine($"  ... and {boxes.Count - 120} more");

        var issues = new List<string>();
        foreach (Box b in boxes)
        {
            if (b.Min.Y < floor - tol)
                issues.Add($"SUNK: #{b.ClipId} {b.Name} goes {F(floor - b.Min.Y)} m below the floor (raise it by that much).");
            else if (b.Min.Y > floor + tol)
            {
                // resting on something? another box right under it that overlaps in x / z
                Box? support = boxes.Where(o => o.ClipId != b.ClipId && MathF.Abs(o.Max.Y - b.Min.Y) <= tol * 2 && Overlap(b.Min.X, b.Max.X, o.Min.X, o.Max.X) > tol && Overlap(b.Min.Z, b.Max.Z, o.Min.Z, o.Max.Z) > tol).FirstOrDefault();
                if (support == null)
                    issues.Add($"FLOATING: #{b.ClipId} {b.Name} has its bottom at y = {F(b.Min.Y)}, {F(b.Min.Y - floor)} m above the floor with nothing under it (fine for wall items, lamps hanging from the ceiling).");
            }
        }

        var pairs = new List<(float Depth, string Text)>();
        for (int i = 0; i < boxes.Count; i++)
        {
            for (int j = i + 1; j < boxes.Count; j++)
            {
                Box p = boxes[i], q = boxes[j];
                float dx = Overlap(p.Min.X, p.Max.X, q.Min.X, q.Max.X), dy = Overlap(p.Min.Y, p.Max.Y, q.Min.Y, q.Max.Y), dz = Overlap(p.Min.Z, p.Max.Z, q.Min.Z, q.Max.Z);
                if (dx > tol && dy > tol && dz > tol)
                {
                    float depth = MathF.Min(dx, MathF.Min(dy, dz));
                    pairs.Add((depth, $"OVERLAP: #{p.ClipId} {p.Name} and #{q.ClipId} {q.Name} overlap by {F(dx)} x {F(dy)} x {F(dz)} m (smallest push-out {F(depth)} m)."));
                }
            }
        }
        issues.AddRange(pairs.OrderByDescending(x => x.Depth).Take(40).Select(x => x.Text));
        if (pairs.Count > 40)
            issues.Add($"... {pairs.Count - 40} more overlapping pairs not listed.");

        sb.AppendLine();
        sb.AppendLine(issues.Count == 0 ? "No floating, sunken or overlapping models found." : string.Join("\n", issues));
        foreach (string pr in problems)
            sb.AppendLine("Note: " + pr);
        return Task.FromResult(McpResult.Text(sb.ToString().TrimEnd()));
    });

    private static float Overlap(float aMin, float aMax, float bMin, float bMax) => MathF.Min(aMax, bMax) - MathF.Max(aMin, bMin);
}
