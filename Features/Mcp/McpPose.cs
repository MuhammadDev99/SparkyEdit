namespace SparkyEdit.Mcp;

using Newtonsoft.Json.Linq;
using SparkyEdit.AssetPanel;
using SparkyEdit.EffectsPanel;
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
using System.Threading.Tasks;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;
using TlTimeline = global::SparkyEdit.TimelinePanel.Core.Timeline;

/// <summary>
/// Skeleton inspection and pose preview for rigged 3D models:
/// <c>get_skeleton</c> returns the bone hierarchy, exact names, <c>b0..b127</c> keys, rest positions and rest-axis directions in model space;
/// <c>preview_pose</c> skins the model with a test pose (or a clip's pose at a given time) and renders 4 views without touching the timeline.
/// </summary>
internal static class McpPose
{
    public static void Register(McpTools tools)
    {
        tools.AddExternal(
            "get_skeleton",
            "Returns the bone hierarchy of a rigged 3D model (by clip_id or asset name): bone indices, exact bone names, parent links, rest positions, " +
            "and each bone's local +X/+Y/+Z axes in model space (so you know which axis bends or turns a joint). " +
            "When clip_id and optional time (seconds) are given, also reports current Pose rotations at that time.",
            """
            {
              "type": "object",
              "properties": {
                "clip_id": { "type": "integer", "description": "Timeline clip id of a 3D model clip." },
                "asset": { "type": "string", "description": "Asset name (or numeric id) of a 3D model in the asset pool, if not passing clip_id." },
                "time": { "type": "number", "description": "Optional timeline time in seconds (when clip_id is given) to read current Pose rotations at that time." }
              }
            }
            """,
            (a, _) => GetSkeletonAsync(a),
            readOnly: true);

        tools.AddExternal(
            "preview_pose",
            "Renders a rigged 3D model in a test pose from 4 angles (3/4, front, side, top) without modifying the timeline. " +
            "Pass clip_id and/or asset, plus optional pose ({ \"BoneName\": [rx, ry, rz], ... } in degrees) and/or time (timeline seconds to sample clip_id's Pose keyframes). " +
            "Use this to check a pose before or after writing Pose keyframes in run_script.",
            """
            {
              "type": "object",
              "properties": {
                "clip_id": { "type": "integer", "description": "Timeline clip id of a 3D model clip." },
                "asset": { "type": "string", "description": "Asset name (or numeric id) of a 3D model in the asset pool, if not passing clip_id." },
                "pose": { "type": "object", "description": "Bone rotations in degrees: { \"BoneName\": [x, y, z], \"b12\": [x, y, z], ... }." },
                "time": { "type": "number", "description": "Optional timeline time in seconds (with clip_id) to read the clip's Pose keyframes at that time; entries in 'pose' override them." },
                "views": { "type": "array", "description": "Optional camera angles [[rx, ry, rz], ...] in degrees (max 6; default 4 views: 3/4, front, side, top).", "items": { "type": "array", "items": { "type": "number" } } },
                "cell": { "type": "integer", "description": "Pixel size of each view cell (128..640, default 360)." }
              }
            }
            """,
            (a, _) => PreviewPoseAsync(a),
            readOnly: true);
    }

    private sealed record Target(ModelAsset Asset, TlClip? Clip, int LocalFrame, double Fps);

    private static async Task<(Target?, McpResult?)> ResolveTargetAsync(JObject a)
    {
        int? clipId = Args.Int(a, "clip_id");
        string? assetArg = Args.Str(a, "asset");
        double? time = Args.Num(a, "time");

        return await McpCreate.OnUiAsync(() =>
        {
            TlTimeline? timeline = TimelineContext.Instance.ActiveTimeline;
            if (timeline == null)
                return Task.FromResult<(Target?, McpResult?)>((null, McpResult.Error("No project is open in the editor.")));

            double fps = ApiUtil.Fps();
            if (clipId is int cid)
            {
                TlClip? clip = TimelineEditor.Clips.GetAll().FirstOrDefault(c => c.Id == cid);
                if (clip == null)
                    return Task.FromResult<(Target?, McpResult?)>((null, McpResult.Error($"There is no clip #{cid} on the timeline.")));
                if (clip.Asset is not ModelAsset model || clip.Type != ClipType.ThreeD)
                    return Task.FromResult<(Target?, McpResult?)>((null, McpResult.Error($"Clip #{cid} ({clip.Type}) is not a 3D model clip.")));

                int localFrame = time != null ? Math.Clamp(ApiUtil.ToFrames(time.Value) - clip.Start, 0, Math.Max(0, clip.Duration - 1)) : 0;
                return Task.FromResult<(Target?, McpResult?)>((new Target(model, clip, localFrame, fps), null));
            }

            if (!string.IsNullOrWhiteSpace(assetArg))
            {
                ModelAsset? found = null;
                if (int.TryParse(assetArg, NumberStyles.Integer, CultureInfo.InvariantCulture, out int aid))
                    found = AssetsApi.Pool().OfType<ModelAsset>().FirstOrDefault(x => x.Id == aid);
                found ??= AssetsApi.Pool().OfType<ModelAsset>().FirstOrDefault(x => string.Equals(x.Name, assetArg, StringComparison.OrdinalIgnoreCase))
                    ?? AssetsApi.Pool().OfType<ModelAsset>().FirstOrDefault(x => x.Name.Contains(assetArg, StringComparison.OrdinalIgnoreCase));

                if (found == null)
                {
                    string avail = string.Join(", ", AssetsApi.Pool().OfType<ModelAsset>().Select(x => x.Name).Take(40));
                    return Task.FromResult<(Target?, McpResult?)>((null, McpResult.Error($"There is no 3D model asset matching '{assetArg}'. Models in project: {(avail.Length > 0 ? avail : "(none)")}.")));
                }

                return Task.FromResult<(Target?, McpResult?)>((new Target(found, null, 0, fps), null));
            }

            var modelClips = TimelineEditor.Clips.GetAll().Where(c => c.Asset is ModelAsset && c.Type == ClipType.ThreeD).Select(c => $"#{c.Id} \"{c.Asset!.Name}\"").Take(20);
            var modelAssets = AssetsApi.Pool().OfType<ModelAsset>().Select(x => x.Name).Take(20);
            return Task.FromResult<(Target?, McpResult?)>((null, McpResult.Error(
                $"Pass clip_id or asset. Model clips on timeline: [{string.Join(", ", modelClips)}]. Model assets: [{string.Join(", ", modelAssets)}].")));
        });
    }

    private static async Task<McpResult> GetSkeletonAsync(JObject a)
    {
        (Target? target, McpResult? err) = await ResolveTargetAsync(a);
        if (target == null)
            return err!;

        ModelData? data = await Task.Run(() => ModelImporter.TryLoad(target.Asset, out string? error) is { } d ? d : null);
        if (data == null)
            return McpResult.Error($"Model '{target.Asset.Name}' could not be loaded.");

        ModelSkeleton? sk = data.Skeleton;
        if (sk == null || sk.Count == 0)
            return McpResult.Text($"Model '{target.Asset.Name}' has no skeleton (it is a static 3D model, not rigged).");

        Vector3[]? clipPose = null;
        if (target.Clip != null)
        {
            clipPose = await McpCreate.OnUiAsync(() =>
            {
                var arr = new Vector3[sk.PosableCount];
                EffectRef poseRef = EffectRegistry.Pose.Ref;
                for (int i = 0; i < arr.Length; i++)
                {
                    ParamValue v = ClipEffects.Get(target.Clip.Effects, poseRef, EffectRegistry.PoseKey(i), target.LocalFrame);
                    arr[i] = new Vector3((float)v.X, (float)v.Y, (float)v.Z);
                }
                return Task.FromResult<Vector3[]?>(arr);
            });
        }

        Matrix4x4[] globals = new Matrix4x4[sk.Count];
        sk.ComputeGlobals(null, globals);
        float k = (float)Math.Max(1e-6, target.Asset.SizeMultiplier);

        var sb = new StringBuilder();
        sb.AppendLine($"Skeleton for '{target.Asset.Name}'{(target.Clip != null ? $" (clip #{target.Clip.Id})" : string.Empty)}: {sk.Count} bone(s), {sk.PosableCount} posable (max {ModelSkeleton.MaxPosable}).");
        sb.AppendLine("Model space: +X = right, +Y = up, +Z = toward viewer. Bone rotations (x, y, z degrees) apply in each bone's own rest axes shown below.");
        sb.AppendLine();

        for (int i = 0; i < sk.Count; i++)
        {
            int depth = sk.DepthOf(i);
            string indent = new string(' ', Math.Min(depth, 12) * 2);
            string key = i < ModelSkeleton.MaxPosable ? EffectRegistry.PoseKey(i) : "over-limit";
            int parent = sk.Parents[i];
            string parentText = parent >= 0 ? $"parent={sk.Names[parent]} ({parent})" : "root";

            Matrix4x4 g = globals[i];
            Vector3 pos = g.Translation * k;
            Vector3 ax = NormalizeOr(new Vector3(g.M11, g.M12, g.M13), Vector3.UnitX);
            Vector3 ay = NormalizeOr(new Vector3(g.M21, g.M22, g.M23), Vector3.UnitY);
            Vector3 az = NormalizeOr(new Vector3(g.M31, g.M32, g.M33), Vector3.UnitZ);

            string poseText = clipPose != null && i < clipPose.Length && clipPose[i] != Vector3.Zero
                ? $"  pose=({F(clipPose[i].X)}, {F(clipPose[i].Y)}, {F(clipPose[i].Z)})°"
                : string.Empty;

            sb.AppendLine($"{indent}[{i}] ({key}) \"{sk.Names[i]}\" | {parentText} | pos=({F(pos.X)}, {F(pos.Y)}, {F(pos.Z)})m | +X={Dir(ax)} +Y={Dir(ay)} +Z={Dir(az)}{poseText}");
        }

        sb.AppendLine();
        sb.AppendLine("Script usage: var pose = clip.Pose(); pose.Animate(\"BoneName\", t0, new[]{0.0,0,0}, t1, new[]{rx,ry,rz}, \"inOutSine\");");
        sb.AppendLine("Test a pose visually before or after scripting with preview_pose.");
        return McpResult.Text(sb.ToString().TrimEnd());
    }

    private static async Task<McpResult> PreviewPoseAsync(JObject a)
    {
        (Target? target, McpResult? err) = await ResolveTargetAsync(a);
        if (target == null)
            return err!;

        ModelData? data = await Task.Run(() => ModelImporter.TryLoad(target.Asset, out _) is { } d ? d : null);
        if (data == null)
            return McpResult.Error($"Model '{target.Asset.Name}' could not be loaded.");

        ModelSkeleton? sk = data.Skeleton;
        if (sk == null || sk.Count == 0)
            return McpResult.Error($"Model '{target.Asset.Name}' has no skeleton (static 3D model; use preview_model_asset instead).");

        Vector3[] euler = new Vector3[sk.PosableCount];
        if (target.Clip != null)
        {
            await McpCreate.OnUiAsync(() =>
            {
                EffectRef poseRef = EffectRegistry.Pose.Ref;
                for (int i = 0; i < euler.Length; i++)
                {
                    ParamValue v = ClipEffects.Get(target.Clip.Effects, poseRef, EffectRegistry.PoseKey(i), target.LocalFrame);
                    euler[i] = new Vector3((float)v.X, (float)v.Y, (float)v.Z);
                }
                return Task.FromResult(true);
            });
        }

        int overrides = 0;
        if (a["pose"] is JObject poseObj)
        {
            foreach (JProperty prop in poseObj.Properties())
            {
                int idx = ResolveBoneIndex(sk, prop.Name);
                if (idx < 0)
                    return McpResult.Error($"Unknown or non-posable bone '{prop.Name}'. Use get_skeleton to see exact bone names (max {ModelSkeleton.MaxPosable}).");
                if (prop.Value is not JArray arr || arr.Count < 1 || arr.Count > 3)
                    return McpResult.Error($"Bone '{prop.Name}' must be [rx, ry, rz] in degrees.");

                float x = (float)(arr[0]?.Type is JTokenType.Integer or JTokenType.Float ? (double)arr[0]! : 0.0);
                float y = arr.Count > 1 && arr[1]?.Type is JTokenType.Integer or JTokenType.Float ? (float)(double)arr[1]! : 0f;
                float z = arr.Count > 2 && arr[2]?.Type is JTokenType.Integer or JTokenType.Float ? (float)(double)arr[2]! : 0f;
                euler[idx] = new Vector3(x, y, z);
                overrides++;
            }
        }

        int cell = Math.Clamp(Args.Int(a, "cell") ?? 360, 128, 640);
        List<Vector3> views = McpCreate.ReadViews(a);
        ModelPose pose = new(euler);

        byte[] png = await Task.Run(() =>
        {
            ModelData posed = SkinCopy(data, sk, pose.IsRest ? null : pose);
            return McpCreate.ComposeViews(posed, views, cell);
        });

        int active = euler.Count(v => v != Vector3.Zero);
        string title = $"Pose preview for '{target.Asset.Name}'" +
            (target.Clip != null ? $" (clip #{target.Clip.Id}, local {F(target.LocalFrame / target.Fps)}s)" : string.Empty) +
            $": {active} posed bone(s)" + (overrides > 0 ? $", {overrides} override(s)" : string.Empty) +
            ". Views: 3/4, front, side, top (left to right, then down).";
        return McpResult.Text(title).AddImage(png);
    }

    private static int ResolveBoneIndex(ModelSkeleton sk, string key)
    {
        int limit = sk.PosableCount;
        for (int i = 0; i < limit; i++)
        {
            if (string.Equals(sk.Names[i], key, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        if (key.Length > 1 && (key[0] == 'b' || key[0] == 'B')
            && int.TryParse(key.AsSpan(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int bi)
            && bi >= 0 && bi < limit)
            return bi;

        string norm = ApiUtil.Norm(key);
        for (int i = 0; i < limit; i++)
        {
            if (ApiUtil.Norm(sk.Names[i]) == norm)
                return i;
        }
        return -1;
    }

    private static ModelData SkinCopy(ModelData source, ModelSkeleton sk, ModelPose? pose)
    {
        if (pose == null)
            return source;

        var ws = new SkinWorkspace(sk);
        ws.Update(sk, pose);
        var parts = new List<ModelPart>(source.Parts.Count);
        foreach (ModelPart part in source.Parts)
        {
            if (part.Skin is { } skin)
            {
                var pos = new Vector3[part.Positions.Length];
                Vector3[]? norm = part.Normals != null ? new Vector3[part.Normals.Length] : null;
                ModelSkinner.Skin(skin, ws.JointsOf(skin.Skin), pos, norm);
                parts.Add(new ModelPart
                {
                    Positions = pos,
                    Normals = norm,
                    Uvs = part.Uvs,
                    Colors = part.Colors,
                    Indices = part.Indices,
                    Material = part.Material,
                });
            }
            else
            {
                parts.Add(part);
            }
        }
        return new ModelData
        {
            Parts = parts,
            Min = source.Min,
            Max = source.Max,
            Radius = source.Radius,
            TriangleCount = source.TriangleCount,
            VertexCount = source.VertexCount,
            Skeleton = sk,
            Raw = source.Raw,
        };
    }

    private static Vector3 NormalizeOr(Vector3 v, Vector3 fallback)
    {
        float len = v.Length();
        return len > 1e-5f ? v / len : fallback;
    }

    private static string Dir(Vector3 d)
    {
        string best = string.Empty;
        float ax = MathF.Abs(d.X), ay = MathF.Abs(d.Y), az = MathF.Abs(d.Z);
        if (ax >= 0.9f) best = d.X > 0 ? "right" : "left";
        else if (ay >= 0.9f) best = d.Y > 0 ? "up" : "down";
        else if (az >= 0.9f) best = d.Z > 0 ? "fwd" : "back";
        return best.Length > 0 ? best : $"({F(d.X)},{F(d.Y)},{F(d.Z)})";
    }

    private static string F(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);
}
