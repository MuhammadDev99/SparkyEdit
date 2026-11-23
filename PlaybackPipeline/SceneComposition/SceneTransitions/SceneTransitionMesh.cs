namespace SparkyEdit.SceneTransitions;

using System;
using System.Collections.Generic;
using System.Numerics;

/// <summary>Generated 3D triangle mesh (pos3, normal3, uv2) ready for <see cref="SceneTransitionContext.AddMesh"/>.</summary>
public sealed record SceneMeshData(float[] Vertices, uint[] Indices, Vector3 Centroid = default);

/// <summary>One extruded Voronoi shard returned by <see cref="Mesh.VoronoiShards"/>.</summary>
public sealed record VoronoiShard(SceneMeshData Mesh, Vector3 Centroid, Vector2 NormalizedCenter, float Area);

/// <summary>
/// Geometry helpers available to Stage 11 3D scene transition templates (<c>Mesh.Plane</c>, <c>Mesh.Grid</c>, <c>Mesh.Cube</c>, <c>Mesh.Prism</c>, <c>Mesh.VoronoiShards</c>).
/// Coordinate convention matches SparkyEdit's world space: +X right, +Y up, +Z toward viewer, UV origin top-left (u=0..1 left->right, v=0..1 top->bottom).
/// </summary>
public static class Mesh
{
    /// <summary>Builds a flat or subdivided rectangular plane facing +Z with exact 0..1 UVs.</summary>
    public static SceneMeshData Plane(float width, float height, int cols = 1, int rows = 1, bool flipU = false, bool flipV = false)
    {
        cols = Math.Clamp(cols, 1, 128);
        rows = Math.Clamp(rows, 1, 128);
        return Grid(width, height, cols, rows, (u, v) =>
        {
            float x = (u - 0.5f) * width;
            float y = (0.5f - v) * height;
            return (new Vector3(x, y, 0f), Vector3.UnitZ);
        }, flipU: flipU, flipV: flipV);
    }

    /// <summary>
    /// Builds a subdivided grid where <paramref name="deform"/> maps each normalized UV <c>(u, v)</c> in 0..1 (top-left origin) to a 3D position and normal.
    /// When <paramref name="backOffset"/> &gt; 0, emits a second back-facing sheet offset along <c>-normal</c> with flipped normals for shaded two-sided surfaces (e.g. page curl).
    /// </summary>
    public static SceneMeshData Grid(
        float width,
        float height,
        int cols,
        int rows,
        Func<float, float, (Vector3 Pos, Vector3 Normal)> deform,
        bool doubleSided = false,
        float backOffset = 0.015f,
        bool flipU = false,
        bool flipV = false)
    {
        cols = Math.Clamp(cols, 1, 128);
        rows = Math.Clamp(rows, 1, 128);
        int vx = cols + 1;
        int vy = rows + 1;
        int sheetVerts = vx * vy;
        int totalVerts = doubleSided ? sheetVerts * 2 : sheetVerts;
        int sheetIndices = cols * rows * 6;
        int totalIndices = doubleSided ? sheetIndices * 2 : sheetIndices;

        float[] verts = new float[totalVerts * 8];
        uint[] indices = new uint[totalIndices];

        for (int r = 0; r < vy; r++)
        {
            float v = (float)r / rows;
            float uvV = flipV ? 1f - v : v;
            for (int c = 0; c < vx; c++)
            {
                float u = (float)c / cols;
                float uvU = flipU ? 1f - u : u;
                (Vector3 p, Vector3 n) = deform(u, v);
                if (n.LengthSquared() < 1e-8f)
                    n = Vector3.UnitZ;
                else
                    n = Vector3.Normalize(n);

                int idx = (r * vx + c) * 8;
                verts[idx + 0] = p.X;
                verts[idx + 1] = p.Y;
                verts[idx + 2] = p.Z;
                verts[idx + 3] = n.X;
                verts[idx + 4] = n.Y;
                verts[idx + 5] = n.Z;
                verts[idx + 6] = uvU;
                verts[idx + 7] = uvV;

                if (doubleSided)
                {
                    int bIdx = (sheetVerts + r * vx + c) * 8;
                    Vector3 bp = p - n * backOffset;
                    verts[bIdx + 0] = bp.X;
                    verts[bIdx + 1] = bp.Y;
                    verts[bIdx + 2] = bp.Z;
                    verts[bIdx + 3] = -n.X;
                    verts[bIdx + 4] = -n.Y;
                    verts[bIdx + 5] = -n.Z;
                    verts[bIdx + 6] = uvU;
                    verts[bIdx + 7] = uvV;
                }
            }
        }

        int wi = 0;
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                uint tl = (uint)(r * vx + c);
                uint tr = tl + 1;
                uint bl = tl + (uint)vx;
                uint br = bl + 1;
                // CCW front-facing (+Z)
                indices[wi++] = tl;
                indices[wi++] = bl;
                indices[wi++] = tr;
                indices[wi++] = tr;
                indices[wi++] = bl;
                indices[wi++] = br;
            }
        }

        if (doubleSided)
        {
            uint off = (uint)sheetVerts;
            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    uint tl = off + (uint)(r * vx + c);
                    uint tr = tl + 1;
                    uint bl = tl + (uint)vx;
                    uint br = bl + 1;
                    // Reversed winding for back sheet
                    indices[wi++] = tl;
                    indices[wi++] = tr;
                    indices[wi++] = bl;
                    indices[wi++] = tr;
                    indices[wi++] = br;
                    indices[wi++] = bl;
                }
            }
        }

        return new SceneMeshData(verts, indices);
    }

    /// <summary>
    /// Builds a 3D rectangular prism/cube as 6 separate face meshes (Front, Right, Back, Left, Top, Bottom), each with outward normals and 0..1 UVs.
    /// Useful for 3D cube/box rotation transitions where Front displays <c>From</c> and Right/Left/Top/Bottom displays <c>To</c>.
    /// </summary>
    public static Dictionary<string, SceneMeshData> CubeFaces(float width, float height, float depth)
    {
        float hx = width * 0.5f;
        float hy = height * 0.5f;
        float hz = depth * 0.5f;

        return new Dictionary<string, SceneMeshData>(StringComparer.OrdinalIgnoreCase)
        {
            ["front"] = Quad(new(-hx, hy, hz), new(hx, hy, hz), new(hx, -hy, hz), new(-hx, -hy, hz), Vector3.UnitZ),
            ["right"] = Quad(new(hx, hy, hz), new(hx, hy, -hz), new(hx, -hy, -hz), new(hx, -hy, hz), Vector3.UnitX),
            ["back"] = Quad(new(hx, hy, -hz), new(-hx, hy, -hz), new(-hx, -hy, -hz), new(hx, -hy, -hz), -Vector3.UnitZ),
            ["left"] = Quad(new(-hx, hy, -hz), new(-hx, hy, hz), new(-hx, -hy, hz), new(-hx, -hy, -hz), -Vector3.UnitX),
            ["top"] = Quad(new(-hx, hy, -hz), new(hx, hy, -hz), new(hx, hy, hz), new(-hx, hy, hz), Vector3.UnitY),
            ["bottom"] = Quad(new(-hx, -hy, hz), new(hx, -hy, hz), new(hx, -hy, -hz), new(-hx, -hy, -hz), -Vector3.UnitY),
        };
    }

    /// <summary>
    /// Partitions the canvas rectangle <c>[-width/2, +width/2] x [-height/2, +height/2]</c> into <paramref name="count"/> exact convex Voronoi polygons,
    /// extruded by <paramref name="thickness"/> into solid 3D shards centered at each shard's centroid, with exact 0..1 UVs into the source clip and outward side normals for specular edge highlights.
    /// </summary>
    public static List<VoronoiShard> VoronoiShards(float width, float height, int count, int seed, float thickness = 0.12f)
    {
        count = Math.Clamp(count, 4, 200);
        thickness = Math.Clamp(thickness, 0.01f, 1.0f);
        float hw = width * 0.5f;
        float hh = height * 0.5f;
        float ht = thickness * 0.5f;

        // Stratified jittered seed distribution so shards have organic variety without degenerate slivers
        var rng = new Random(seed == 0 ? 1337 : seed);
        int cols = Math.Max(2, (int)MathF.Round(MathF.Sqrt(count * (width / MathF.Max(0.1f, height)))));
        int rows = Math.Max(2, (int)MathF.Ceiling((float)count / cols));
        var sites = new List<Vector2>(cols * rows);
        for (int r = 0; r < rows && sites.Count < count; r++)
        {
            for (int c = 0; c < cols && sites.Count < count; c++)
            {
                float u = (c + 0.15f + (float)rng.NextDouble() * 0.70f) / cols;
                float v = (r + 0.15f + (float)rng.NextDouble() * 0.70f) / rows;
                sites.Add(new Vector2((u - 0.5f) * width, (0.5f - v) * height));
            }
        }

        // Base rectangle CCW
        Vector2[] rect =
        [
            new(-hw, -hh),
            new(hw, -hh),
            new(hw, hh),
            new(-hw, hh),
        ];

        var shards = new List<VoronoiShard>(sites.Count);
        var poly = new List<Vector2>(16);
        var next = new List<Vector2>(16);

        for (int i = 0; i < sites.Count; i++)
        {
            poly.Clear();
            poly.AddRange(rect);
            Vector2 si = sites[i];

            for (int j = 0; j < sites.Count; j++)
            {
                if (i == j || poly.Count < 3)
                    continue;
                Vector2 sj = sites[j];
                Vector2 mid = (si + sj) * 0.5f;
                Vector2 dir = sj - si; // keep points where dot(p - mid, dir) <= 0
                ClipPolygonHalfPlane(poly, mid, dir, next);
                (poly, next) = (next, poly);
            }

            if (poly.Count < 3)
                continue;

            // Compute polygon centroid & area
            float area2 = 0f;
            float cx = 0f, cy = 0f;
            for (int k = 0; k < poly.Count; k++)
            {
                Vector2 a = poly[k];
                Vector2 b = poly[(k + 1) % poly.Count];
                float cross = a.X * b.Y - b.X * a.Y;
                area2 += cross;
                cx += (a.X + b.X) * cross;
                cy += (a.Y + b.Y) * cross;
            }
            float area = MathF.Abs(area2) * 0.5f;
            if (area < 1e-4f)
                continue;
            cx /= (3f * area2);
            cy /= (3f * area2);
            var centroid = new Vector3(cx, cy, 0f);

            int n = poly.Count;
            // Front cap (n verts) + Back cap (n verts) + Side bevel walls (4 * n verts for crisp flat edge normals)
            var verts = new List<float>((2 * n + 4 * n) * 8);
            var indices = new List<uint>((n - 2) * 6 + n * 6);

            // Front face (+Z)
            for (int k = 0; k < n; k++)
            {
                Vector2 p = poly[k];
                float u = Math.Clamp((p.X + hw) / width, 0f, 1f);
                float v = Math.Clamp((hh - p.Y) / height, 0f, 1f);
                AddVert(verts, p.X - cx, p.Y - cy, ht, 0f, 0f, 1f, u, v);
            }
            for (int k = 1; k < n - 1; k++)
            {
                indices.Add(0);
                indices.Add((uint)k);
                indices.Add((uint)(k + 1));
            }

            // Back face (-Z)
            uint backBase = (uint)n;
            for (int k = 0; k < n; k++)
            {
                Vector2 p = poly[k];
                float u = Math.Clamp((p.X + hw) / width, 0f, 1f);
                float v = Math.Clamp((hh - p.Y) / height, 0f, 1f);
                AddVert(verts, p.X - cx, p.Y - cy, -ht, 0f, 0f, -1f, u, v);
            }
            for (int k = 1; k < n - 1; k++)
            {
                indices.Add(backBase);
                indices.Add(backBase + (uint)(k + 1));
                indices.Add(backBase + (uint)k);
            }

            // Extruded side walls with crisp outward normals
            for (int k = 0; k < n; k++)
            {
                Vector2 a = poly[k];
                Vector2 b = poly[(k + 1) % n];
                Vector2 edge = b - a;
                Vector3 en = new(edge.Y, -edge.X, 0f);
                float elen = en.Length();
                en = elen > 1e-6f ? en / elen : Vector3.UnitX;

                float ua = Math.Clamp((a.X + hw) / width, 0f, 1f);
                float va = Math.Clamp((hh - a.Y) / height, 0f, 1f);
                float ub = Math.Clamp((b.X + hw) / width, 0f, 1f);
                float vb = Math.Clamp((hh - b.Y) / height, 0f, 1f);

                uint sBase = (uint)(verts.Count / 8);
                AddVert(verts, a.X - cx, a.Y - cy, ht, en.X, en.Y, 0f, ua, va);
                AddVert(verts, a.X - cx, a.Y - cy, -ht, en.X, en.Y, 0f, ua, va);
                AddVert(verts, b.X - cx, b.Y - cy, -ht, en.X, en.Y, 0f, ub, vb);
                AddVert(verts, b.X - cx, b.Y - cy, ht, en.X, en.Y, 0f, ub, vb);

                indices.Add(sBase + 0);
                indices.Add(sBase + 1);
                indices.Add(sBase + 2);
                indices.Add(sBase + 0);
                indices.Add(sBase + 2);
                indices.Add(sBase + 3);
            }

            var normCenter = new Vector2((cx + hw) / width, (hh - cy) / height);
            shards.Add(new VoronoiShard(new SceneMeshData([.. verts], [.. indices], centroid), centroid, normCenter, area));
        }

        return shards;
    }

    private static SceneMeshData Quad(Vector3 tl, Vector3 tr, Vector3 br, Vector3 bl, Vector3 n)
    {
        float[] v =
        [
            tl.X, tl.Y, tl.Z, n.X, n.Y, n.Z, 0f, 0f,
            tr.X, tr.Y, tr.Z, n.X, n.Y, n.Z, 1f, 0f,
            br.X, br.Y, br.Z, n.X, n.Y, n.Z, 1f, 1f,
            bl.X, bl.Y, bl.Z, n.X, n.Y, n.Z, 0f, 1f,
        ];
        uint[] idx = [0, 3, 1, 1, 3, 2];
        return new SceneMeshData(v, idx);
    }

    private static void AddVert(List<float> list, float x, float y, float z, float nx, float ny, float nz, float u, float v)
    {
        list.Add(x);
        list.Add(y);
        list.Add(z);
        list.Add(nx);
        list.Add(ny);
        list.Add(nz);
        list.Add(u);
        list.Add(v);
    }

    private static void ClipPolygonHalfPlane(List<Vector2> input, Vector2 mid, Vector2 outwardDir, List<Vector2> output)
    {
        output.Clear();
        int n = input.Count;
        if (n < 3)
            return;

        Vector2 prev = input[n - 1];
        float prevD = Vector2.Dot(prev - mid, outwardDir);
        bool prevIn = prevD <= 1e-6f;

        for (int i = 0; i < n; i++)
        {
            Vector2 curr = input[i];
            float currD = Vector2.Dot(curr - mid, outwardDir);
            bool currIn = currD <= 1e-6f;

            if (currIn)
            {
                if (!prevIn)
                {
                    float t = prevD / (prevD - currD);
                    output.Add(Vector2.Lerp(prev, curr, t));
                }
                output.Add(curr);
            }
            else if (prevIn)
            {
                float t = prevD / (prevD - currD);
                output.Add(Vector2.Lerp(prev, curr, t));
            }

            prev = curr;
            prevD = currD;
            prevIn = currIn;
        }
    }
}
