namespace SparkyEdit.Mcp;

using Newtonsoft.Json.Linq;
using SparkyEdit.AssetPanel;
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
/// Detects coplanar / near-depth overlapping geometry (Z-fighting) on a 3D model or at a timeline time,
/// highlighting every conflicting pixel in bright red over a neutral grayscale render and listing the conflicting part pairs.
/// </summary>
internal static class McpZFighting
{
    private static readonly Vector3[] DefaultViews = [new(15, -20, 0), new(0, 0, 0), new(0, -90, 0), new(25, 35, 0)];

    public static void Register(McpTools tools)
    {
        tools.AddExternal(
            "check_z_fighting",
            "Checks a 3D model (by asset name/id or clip_id) for Z-fighting (coplanar or near-depth overlapping triangles from different parts) " +
            "and returns a multi-angle picture with Z-fighting pixels highlighted in BRIGHT RED over a neutral grayscale render, plus a list of conflicting part pairs.",
            """
            {
              "type": "object",
              "properties": {
                "clip_id": { "type": "integer", "description": "Timeline clip id of a 3D model clip." },
                "asset": { "type": "string", "description": "Asset name (or numeric id) of a 3D model in the asset pool, if not passing clip_id." },
                "threshold": { "type": "number", "description": "Depth tolerance in metres (default 0.01 = 1 cm). Two coplanar/parallel surfaces from different parts within this depth are flagged." },
                "views": { "type": "array", "description": "Optional camera angles [[rx, ry, rz], ...] in degrees (max 6; default 4 views).", "items": { "type": "array", "items": { "type": "number" } } },
                "cell": { "type": "integer", "description": "Pixel size of each view cell (128..640, default 380)." }
              }
            }
            """,
            (a, _) => CheckAsync(a),
            readOnly: true);
    }

    private static async Task<McpResult> CheckAsync(JObject a)
    {
        int? clipId = Args.Int(a, "clip_id");
        string? assetArg = Args.Str(a, "asset");

        (ModelAsset? asset, McpResult? err) = await McpCreate.OnUiAsync(() =>
        {
            TlTimeline? timeline = TimelineContext.Instance.ActiveTimeline;
            if (timeline == null)
                return Task.FromResult<(ModelAsset?, McpResult?)>((null, McpResult.Error("No project is open in the editor.")));

            if (clipId is int cid)
            {
                TlClip? clip = TimelineEditor.Clips.GetAll().FirstOrDefault(c => c.Id == cid);
                if (clip == null)
                    return Task.FromResult<(ModelAsset?, McpResult?)>((null, McpResult.Error($"There is no clip #{cid} on the timeline.")));
                if (clip.Asset is not ModelAsset m || clip.Type != ClipType.ThreeD)
                    return Task.FromResult<(ModelAsset?, McpResult?)>((null, McpResult.Error($"Clip #{cid} ({clip.Type}) is not a 3D model clip.")));
                return Task.FromResult<(ModelAsset?, McpResult?)>((m, null));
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
                    return Task.FromResult<(ModelAsset?, McpResult?)>((null, McpResult.Error($"There is no 3D model asset matching '{assetArg}'. Models: {(avail.Length > 0 ? avail : "(none)")}.")));
                }
                return Task.FromResult<(ModelAsset?, McpResult?)>((found, null));
            }

            var modelAssets = AssetsApi.Pool().OfType<ModelAsset>().Select(x => x.Name).Take(20);
            return Task.FromResult<(ModelAsset?, McpResult?)>((null, McpResult.Error($"Pass clip_id or asset. Model assets: [{string.Join(", ", modelAssets)}].")));
        });

        if (asset == null)
            return err!;

        ModelData? data = await Task.Run(() => ModelImporter.TryLoad(asset, out _) is { } d ? d : null);
        if (data == null)
            return McpResult.Error($"Model '{asset.Name}' could not be loaded.");

        float thresholdMetres = (float)Math.Clamp(Args.Num(a, "threshold") ?? 0.01, 0.0005, 0.25);
        int cell = Math.Clamp(Args.Int(a, "cell") ?? 380, 128, 640);
        List<Vector3> views = a["views"] is JArray { Count: > 0 } ? McpCreate.ReadViews(a) : [.. DefaultViews];

        (byte[] png, int totalFightPixels, int totalCoveredPixels, Dictionary<(int A, int B), int> pairCounts) = await Task.Run(() =>
            RenderAndAnalyze(data, views, cell, thresholdMetres));

        var sb = new StringBuilder();
        sb.AppendLine($"Z-fighting check for '{asset.Name}' ({data.Parts.Count} part(s), depth threshold {thresholdMetres * 1000f:0.#} mm):");
        if (totalFightPixels == 0)
        {
            sb.AppendLine("Result: CLEAN — no coplanar/overlapping Z-fighting pixels detected across the rendered views.");
        }
        else
        {
            double pct = totalCoveredPixels > 0 ? totalFightPixels * 100.0 / totalCoveredPixels : 0.0;
            sb.AppendLine($"Result: Z-FIGHTING DETECTED — {totalFightPixels} pixel(s) ({pct:0.00}% of rendered surface) highlighted in RED.");
            foreach (KeyValuePair<(int A, int B), int> kv in pairCounts.OrderByDescending(k => k.Value).Take(12))
                sb.AppendLine($"  - Part {kv.Key.A} <-> Part {kv.Key.B}: {kv.Value} pixel(s)");
        }
        sb.AppendLine("Views: left to right, then down.");

        return McpResult.Text(sb.ToString().TrimEnd()).AddImage(png);
    }

    private static (byte[] Png, int FightPixels, int CoveredPixels, Dictionary<(int A, int B), int> Pairs) RenderAndAnalyze(
        ModelData model, IReadOnlyList<Vector3> views, int cell, float thresholdMetres)
    {
        int cols = views.Count <= 1 ? 1 : 2;
        int rows = (views.Count + cols - 1) / cols;
        int w = cols * cell, h = rows * cell;
        var rgb = new byte[w * h * 3];
        for (int y = 0; y < h; y++)
        {
            byte shade = (byte)(0x42 + 0x14 * y / Math.Max(1, h - 1));
            for (int x = 0; x < w; x++)
            {
                int d = (y * w + x) * 3;
                rgb[d] = rgb[d + 1] = rgb[d + 2] = shade;
            }
        }

        int totalFight = 0;
        int totalCovered = 0;
        var pairs = new Dictionary<(int A, int B), int>();

        float scale = model.Radius > 1e-9f ? ModelRasterizer.FitRadius / model.Radius : 1f;
        float thresholdView = thresholdMetres * scale;
        Vector3 center = model.Center;
        float camera = (float)SceneProjection.CameraDistance;
        const float Deg2Rad = MathF.PI / 180f;

        for (int v = 0; v < views.Count; v++)
        {
            Vector3 rotDeg = views[v];
            float rz = rotDeg.Z * Deg2Rad * (ScenePolicy.RotationZClockwise ? -1f : 1f);
            Matrix4x4 rotation = Matrix4x4.CreateRotationZ(rz)
                * Matrix4x4.CreateRotationX(rotDeg.X * Deg2Rad)
                * Matrix4x4.CreateRotationY(rotDeg.Y * Deg2Rad);

            int partCount = model.Parts.Count;
            Vector3[][] viewPos = new Vector3[partCount][];
            float[][] sx = new float[partCount][];
            float[][] sy = new float[partCount][];

            for (int p = 0; p < partCount; p++)
            {
                ModelPart part = model.Parts[p];
                int count = part.Positions.Length;
                var vp = new Vector3[count];
                var px = new float[count];
                var py = new float[count];
                for (int i = 0; i < count; i++)
                {
                    Vector3 q = Vector3.Transform((part.Positions[i] - center) * scale, rotation);
                    vp[i] = q;
                    float pw = MathF.Max(0.05f, 1f - q.Z / camera);
                    float iw = 1f / pw;
                    px[i] = (q.X * iw * 0.5f + 0.5f) * cell;
                    py[i] = (0.5f - q.Y * iw * 0.5f) * cell;
                }
                viewPos[p] = vp;
                sx[p] = px;
                sy[p] = py;
            }

            int n = cell * cell;
            float[] bestZ = new float[n];
            Array.Fill(bestZ, float.NegativeInfinity);
            int[] bestPart = new int[n];
            Array.Fill(bestPart, -1);
            Vector3[] bestNorm = new Vector3[n];
            byte[] gray = new byte[n];
            bool[] fight = new bool[n];

            // Pass 1: find true front-most surface per pixel
            for (int p = 0; p < partCount; p++)
            {
                int[] indices = model.Parts[p].Indices;
                Vector3[] vp = viewPos[p];
                float[] px = sx[p], py = sy[p];
                for (int t = 0; t < indices.Length; t += 3)
                {
                    int i0 = indices[t], i1 = indices[t + 1], i2 = indices[t + 2];
                    RasterTrianglePass1(i0, i1, i2, p, vp, px, py, cell, bestZ, bestPart, bestNorm, gray);
                }
            }

            // Pass 2: flag pixels where another part is coplanar/parallel within thresholdView of bestZ
            for (int p = 0; p < partCount; p++)
            {
                int[] indices = model.Parts[p].Indices;
                Vector3[] vp = viewPos[p];
                float[] px = sx[p], py = sy[p];
                for (int t = 0; t < indices.Length; t += 3)
                {
                    int i0 = indices[t], i1 = indices[t + 1], i2 = indices[t + 2];
                    RasterTrianglePass2(i0, i1, i2, p, vp, px, py, cell, thresholdView, bestZ, bestPart, bestNorm, fight, pairs);
                }
            }

            int ox = (v % cols) * cell, oy = (v / cols) * cell;
            for (int y = 0; y < cell; y++)
            {
                for (int x = 0; x < cell; x++)
                {
                    int idx = y * cell + x;
                    if (bestPart[idx] < 0)
                        continue;
                    totalCovered++;
                    int d = ((oy + y) * w + ox + x) * 3;
                    if (fight[idx])
                    {
                        totalFight++;
                        rgb[d] = 255;
                        rgb[d + 1] = 24;
                        rgb[d + 2] = 24;
                    }
                    else
                    {
                        byte g = gray[idx];
                        rgb[d] = g;
                        rgb[d + 1] = g;
                        rgb[d + 2] = g;
                    }
                }
            }
        }

        return (Png.EncodeRgb(rgb, w, h), totalFight, totalCovered, pairs);
    }

    private static void RasterTrianglePass1(int i0, int i1, int i2, int part, Vector3[] vp, float[] sx, float[] sy, int cell,
        float[] bestZ, int[] bestPart, Vector3[] bestNorm, byte[] gray)
    {
        float x0 = sx[i0], y0 = sy[i0], x1 = sx[i1], y1 = sy[i1], x2 = sx[i2], y2 = sy[i2];
        float area = (x1 - x0) * (y2 - y0) - (x2 - x0) * (y1 - y0);
        if (!float.IsFinite(area) || MathF.Abs(area) < 1e-6f)
            return;
        float invArea = 1f / area;

        int minX = Math.Max(0, (int)MathF.Floor(MathF.Min(x0, MathF.Min(x1, x2))));
        int maxX = Math.Min(cell - 1, (int)MathF.Ceiling(MathF.Max(x0, MathF.Max(x1, x2))));
        int minY = Math.Max(0, (int)MathF.Floor(MathF.Min(y0, MathF.Min(y1, y2))));
        int maxY = Math.Min(cell - 1, (int)MathF.Ceiling(MathF.Max(y0, MathF.Max(y1, y2))));
        if (minX > maxX || minY > maxY)
            return;

        Vector3 a = vp[i0], b = vp[i1], c = vp[i2];
        Vector3 cross = Vector3.Cross(b - a, c - a);
        Vector3 fn = cross.LengthSquared() > 1e-20f ? Vector3.Normalize(cross) : Vector3.UnitZ;
        float ndl = MathF.Abs(Vector3.Dot(fn, Vector3.Normalize(new Vector3(0.3f, 0.5f, 0.8f))));
        byte shade = (byte)Math.Clamp((int)(70 + 135 * ndl), 45, 220);

        for (int y = minY; y <= maxY; y++)
        {
            float py = y + 0.5f;
            for (int x = minX; x <= maxX; x++)
            {
                float px = x + 0.5f;
                float l0 = ((x1 - px) * (y2 - py) - (x2 - px) * (y1 - py)) * invArea;
                float l1 = ((x2 - px) * (y0 - py) - (x0 - px) * (y2 - py)) * invArea;
                float l2 = 1f - l0 - l1;
                if (l0 < -1e-4f || l1 < -1e-4f || l2 < -1e-4f)
                    continue;

                float z = l0 * a.Z + l1 * b.Z + l2 * c.Z;
                int idx = y * cell + x;
                if (z > bestZ[idx])
                {
                    bestZ[idx] = z;
                    bestPart[idx] = part;
                    bestNorm[idx] = fn;
                    gray[idx] = shade;
                }
            }
        }
    }

    private static void RasterTrianglePass2(int i0, int i1, int i2, int part, Vector3[] vp, float[] sx, float[] sy, int cell,
        float thresholdView, float[] bestZ, int[] bestPart, Vector3[] bestNorm, bool[] fight, Dictionary<(int A, int B), int> pairs)
    {
        float x0 = sx[i0], y0 = sy[i0], x1 = sx[i1], y1 = sy[i1], x2 = sx[i2], y2 = sy[i2];
        float area = (x1 - x0) * (y2 - y0) - (x2 - x0) * (y1 - y0);
        if (!float.IsFinite(area) || MathF.Abs(area) < 1e-6f)
            return;
        float invArea = 1f / area;

        int minX = Math.Max(0, (int)MathF.Floor(MathF.Min(x0, MathF.Min(x1, x2))));
        int maxX = Math.Min(cell - 1, (int)MathF.Ceiling(MathF.Max(x0, MathF.Max(x1, x2))));
        int minY = Math.Max(0, (int)MathF.Floor(MathF.Min(y0, MathF.Min(y1, y2))));
        int maxY = Math.Min(cell - 1, (int)MathF.Ceiling(MathF.Max(y0, MathF.Max(y1, y2))));
        if (minX > maxX || minY > maxY)
            return;

        Vector3 a = vp[i0], b = vp[i1], c = vp[i2];
        Vector3 cross = Vector3.Cross(b - a, c - a);
        Vector3 fn = cross.LengthSquared() > 1e-20f ? Vector3.Normalize(cross) : Vector3.UnitZ;

        for (int y = minY; y <= maxY; y++)
        {
            float py = y + 0.5f;
            for (int x = minX; x <= maxX; x++)
            {
                float px = x + 0.5f;
                float l0 = ((x1 - px) * (y2 - py) - (x2 - px) * (y1 - py)) * invArea;
                float l1 = ((x2 - px) * (y0 - py) - (x0 - px) * (y2 - py)) * invArea;
                float l2 = 1f - l0 - l1;
                if (l0 < -1e-4f || l1 < -1e-4f || l2 < -1e-4f)
                    continue;

                int idx = y * cell + x;
                int bp = bestPart[idx];
                if (bp < 0 || bp == part)
                    continue;

                float z = l0 * a.Z + l1 * b.Z + l2 * c.Z;
                if (MathF.Abs(z - bestZ[idx]) <= thresholdView && MathF.Abs(Vector3.Dot(fn, bestNorm[idx])) >= 0.85f)
                {
                    if (!fight[idx])
                    {
                        fight[idx] = true;
                        var key = bp < part ? (bp, part) : (part, bp);
                        pairs[key] = pairs.GetValueOrDefault(key) + 1;
                    }
                }
            }
        }
    }
}
