namespace SparkyEdit.SceneViewerPanel;

using SparkyEdit.PlaybackPipeline.SceneComposition;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

/// <summary>
/// Picks an imported glTF model by its REAL triangles instead of by its bounding box. A big model (a Minecraft map, a city) has a box that covers
/// everything standing in or behind it, so a box pick makes the clips inside it impossible to click.
///
/// One bounding volume hierarchy is built per <see cref="ModelData"/> on a background thread the first time the model is seen (<see cref="Prepare"/>);
/// until it is ready <see cref="Raycast"/> falls back to the box, so the viewer never stalls. The hierarchy stores only triangle ids: it reads the
/// positions straight out of the model's parts (no copy of the geometry).
///
/// What does NOT count as a hit, because it is not what the person sees as solid: the see-through parts (water, glass) and the texels an alpha tested
/// material cuts out (leaves, fences, ...).
/// </summary>
internal static class MeshPicker
{
    private sealed class Entry
    {
        public volatile MeshBvh? Bvh;
        public volatile bool Failed;
    }

    private static readonly ConditionalWeakTable<ModelData, Entry> Cache = new();

    /// <summary>Starts building the hierarchy of the model when that has not happened yet (cheap to call every frame).</summary>
    public static void Prepare(ModelData model)
    {
        if (Cache.TryGetValue(model, out _))
            return;
        Entry entry = new();
        try
        {
            Cache.Add(model, entry);
        }
        catch (ArgumentException)
        {
            return; // another thread added it first
        }
        Task.Run(() =>
        {
            try
            {
                entry.Bvh = new MeshBvh(model);
            }
            catch (Exception)
            {
                entry.Failed = true; // out of memory or a malformed model: the box pick stays
            }
        });
    }

    /// <summary>true when the exact (triangle) pick is available for the model.</summary>
    public static bool IsReady(ModelData model) => Cache.TryGetValue(model, out Entry? e) && e.Bvh != null;

    /// <summary>
    /// Ray (world space, <paramref name="dir"/> a unit vector) against the model drawn with <paramref name="world"/> (the clip's MeshWorld: unit box -> world).
    /// <paramref name="distance"/> is along the ray. While the hierarchy is still being built the model's bounding box is used.
    /// </summary>
    public static bool Raycast(ModelData model, Matrix4x4 world, Vector3 origin, Vector3 dir, out float distance)
    {
        distance = 0f;
        Prepare(model);
        if (!Cache.TryGetValue(model, out Entry? entry) || entry.Bvh is not { } bvh)
            return SceneMath.RayBox(origin, dir, world, out distance);

        if (!Matrix4x4.Invert(world, out Matrix4x4 inv))
            return false;

        // The renderer uploads the model centred and fitted to a sphere of diameter 1 (DiligentRenderer.EnsureModel): unit = (raw - center) * scale.
        // The hierarchy lives in RAW model space, so the ray goes unit -> raw. The map is linear, so a distance along the ray stays a distance along it.
        float scale = model.Radius > 1e-9f ? 0.5f / model.Radius : 1f;
        Vector3 o = Vector3.Transform(origin, inv) / scale + model.Center;
        Vector3 d = Vector3.TransformNormal(dir, inv) / scale;
        return bvh.Raycast(o, d, out distance);
    }
}

/// <summary>Bounding volume hierarchy over the triangles of a model (midpoint split, 4 triangles per leaf).</summary>
internal sealed class MeshBvh
{
    private const int LeafSize = 4;

    private struct Node
    {
        public Vector3 Min;
        public Vector3 Max;
        public int Left;   // inner node: index of the left child (the right child is Left + 1)
        public int Start;  // leaf: first triangle (in the sorted order)
        public int Count;  // leaf: number of triangles; 0 for an inner node
    }

    private readonly IReadOnlyList<ModelPart> _parts;
    private readonly int[] _triPart;   // sorted order: which part the triangle belongs to
    private readonly int[] _triIndex;  // sorted order: index of its first index in the part's index list
    private Node[] _nodes;
    private int _nodeCount;

    public MeshBvh(ModelData model)
    {
        _parts = model.Parts;

        int total = 0;
        for (int p = 0; p < _parts.Count; p++)
        {
            if (Pickable(_parts[p]))
                total += _parts[p].Indices.Length / 3;
        }

        _triPart = new int[total];
        _triIndex = new int[total];
        int n = 0;
        for (int p = 0; p < _parts.Count; p++)
        {
            ModelPart part = _parts[p];
            if (!Pickable(part))
                continue;
            int vertexCount = part.Positions.Length;
            int[] indices = part.Indices;
            for (int k = 0; k + 2 < indices.Length; k += 3)
            {
                if ((uint)indices[k] >= (uint)vertexCount || (uint)indices[k + 1] >= (uint)vertexCount || (uint)indices[k + 2] >= (uint)vertexCount)
                    continue; // the renderer skips a malformed part, a malformed triangle is simply not pickable
                _triPart[n] = p;
                _triIndex[n] = k;
                n++;
            }
        }
        if (n < total)
        {
            Array.Resize(ref _triPart, n);
            Array.Resize(ref _triIndex, n);
        }

        _nodes = new Node[Math.Max(16, n / 2)];
        if (n == 0)
        {
            _nodeCount = 1;
            _nodes[0] = new Node { Min = Vector3.Zero, Max = Vector3.Zero, Count = 0, Left = 0 };
            _empty = true;
            return;
        }
        _nodeCount = 1;
        Build(0, 0, n);
    }

    private readonly bool _empty;

    /// <summary>Water and glass are see-through, they must not stop a click on what is behind them.</summary>
    private static bool Pickable(ModelPart part) => !part.Material.SeeThrough && part.Positions.Length > 0 && part.Indices.Length >= 3;

    // ---------------------------------------------------------------- build ----------------------------------------------------------------

    private Vector3 Centroid(int t)
    {
        ModelPart part = _parts[_triPart[t]];
        int k = _triIndex[t];
        return (part.Positions[part.Indices[k]] + part.Positions[part.Indices[k + 1]] + part.Positions[part.Indices[k + 2]]) * (1f / 3f);
    }

    private void Build(int nodeIndex, int start, int count)
    {
        Vector3 bmin = new(float.MaxValue), bmax = new(float.MinValue);
        Vector3 cmin = new(float.MaxValue), cmax = new(float.MinValue);
        for (int t = start; t < start + count; t++)
        {
            ModelPart part = _parts[_triPart[t]];
            int k = _triIndex[t];
            Vector3 a = part.Positions[part.Indices[k]], b = part.Positions[part.Indices[k + 1]], c = part.Positions[part.Indices[k + 2]];
            bmin = Vector3.Min(bmin, Vector3.Min(a, Vector3.Min(b, c)));
            bmax = Vector3.Max(bmax, Vector3.Max(a, Vector3.Max(b, c)));
            Vector3 m = (a + b + c) * (1f / 3f);
            cmin = Vector3.Min(cmin, m);
            cmax = Vector3.Max(cmax, m);
        }

        Node node = new() { Min = bmin, Max = bmax };
        if (count <= LeafSize)
        {
            node.Start = start;
            node.Count = count;
            _nodes[nodeIndex] = node;
            return;
        }

        // split the longest side of the centroids at its middle; when that puts everything on one side, split by count instead
        Vector3 extent = cmax - cmin;
        int axis = extent.X >= extent.Y && extent.X >= extent.Z ? 0 : extent.Y >= extent.Z ? 1 : 2;
        float mid = (Axis(cmin, axis) + Axis(cmax, axis)) * 0.5f;

        int i = start, j = start + count - 1;
        while (i <= j)
        {
            if (Axis(Centroid(i), axis) < mid)
                i++;
            else
            {
                Swap(i, j);
                j--;
            }
        }
        int split = i;
        if (split == start || split == start + count)
            split = start + count / 2;

        int left = _nodeCount;
        _nodeCount += 2;
        if (_nodeCount > _nodes.Length)
            Array.Resize(ref _nodes, Math.Max(_nodeCount, _nodes.Length * 2));

        node.Left = left;
        node.Count = 0;
        _nodes[nodeIndex] = node;
        Build(left, start, split - start);
        Build(left + 1, split, start + count - split);
    }

    private static float Axis(Vector3 v, int axis) => axis == 0 ? v.X : axis == 1 ? v.Y : v.Z;

    private void Swap(int a, int b)
    {
        if (a == b)
            return;
        (_triPart[a], _triPart[b]) = (_triPart[b], _triPart[a]);
        (_triIndex[a], _triIndex[b]) = (_triIndex[b], _triIndex[a]);
    }

    // ---------------------------------------------------------------- ray ----------------------------------------------------------------

    /// <summary>Nearest triangle hit by the ray (model space; <paramref name="dir"/> need not be a unit vector, the distance is in its units).</summary>
    public bool Raycast(Vector3 origin, Vector3 dir, out float distance)
    {
        distance = 0f;
        if (_empty)
            return false;

        Vector3 inv = new(SafeInverse(dir.X), SafeInverse(dir.Y), SafeInverse(dir.Z));
        float best = float.MaxValue;
        bool found = false;

        Span<int> stack = stackalloc int[96];
        int sp = 0;
        stack[sp++] = 0;
        while (sp > 0)
        {
            Node node = _nodes[stack[--sp]];
            if (!HitsBox(node.Min, node.Max, origin, inv, best))
                continue;

            if (node.Count > 0)
            {
                for (int t = node.Start; t < node.Start + node.Count; t++)
                {
                    if (HitTriangle(t, origin, dir, out float d, out float u, out float v) && d < best && PassesAlpha(t, u, v))
                    {
                        best = d;
                        found = true;
                    }
                }
            }
            else if (sp + 2 <= stack.Length)
            {
                stack[sp++] = node.Left;
                stack[sp++] = node.Left + 1;
            }
        }

        distance = best;
        return found;
    }

    private static float SafeInverse(float v) => MathF.Abs(v) < 1e-20f ? (v < 0f ? -1e20f : 1e20f) : 1f / v;

    private static bool HitsBox(Vector3 min, Vector3 max, Vector3 o, Vector3 inv, float tmax)
    {
        float t1 = (min.X - o.X) * inv.X, t2 = (max.X - o.X) * inv.X;
        float lo = MathF.Min(t1, t2), hi = MathF.Max(t1, t2);
        t1 = (min.Y - o.Y) * inv.Y;
        t2 = (max.Y - o.Y) * inv.Y;
        lo = MathF.Max(lo, MathF.Min(t1, t2));
        hi = MathF.Min(hi, MathF.Max(t1, t2));
        t1 = (min.Z - o.Z) * inv.Z;
        t2 = (max.Z - o.Z) * inv.Z;
        lo = MathF.Max(lo, MathF.Min(t1, t2));
        hi = MathF.Min(hi, MathF.Max(t1, t2));
        return hi >= MathF.Max(lo, 0f) && lo <= tmax;
    }

    /// <summary>Moller - Trumore, both sides. u / v are the barycentric weights of the 2nd and 3rd corner.</summary>
    private bool HitTriangle(int t, Vector3 o, Vector3 dir, out float distance, out float u, out float v)
    {
        distance = 0f;
        u = v = 0f;
        ModelPart part = _parts[_triPart[t]];
        int k = _triIndex[t];
        Vector3 a = part.Positions[part.Indices[k]];
        Vector3 e1 = part.Positions[part.Indices[k + 1]] - a, e2 = part.Positions[part.Indices[k + 2]] - a;
        Vector3 p = Vector3.Cross(dir, e2);
        float det = Vector3.Dot(e1, p);
        if (MathF.Abs(det) < 1e-18f)
            return false;
        float invDet = 1f / det;
        Vector3 s = o - a;
        u = Vector3.Dot(s, p) * invDet;
        if (u < 0f || u > 1f)
            return false;
        Vector3 q = Vector3.Cross(s, e1);
        v = Vector3.Dot(dir, q) * invDet;
        if (v < 0f || u + v > 1f)
            return false;
        float d = Vector3.Dot(e2, q) * invDet;
        if (d < 0f)
            return false;
        distance = d;
        return true;
    }

    // ---------------------------------------------------------------- cut-out texels ----------------------------------------------------------------

    /// <summary>false when the material is alpha tested and the texel under the hit is cut out (a gap between leaves is not part of the tree).</summary>
    private bool PassesAlpha(int t, float u, float v)
    {
        ModelPart part = _parts[_triPart[t]];
        ModelMaterial material = part.Material;
        if (!material.AlphaTested)
            return true;

        int k = _triIndex[t];
        int i0 = part.Indices[k], i1 = part.Indices[k + 1], i2 = part.Indices[k + 2];
        float w0 = 1f - u - v;
        float alpha = material.BaseColor.W;

        if (part.Colors is { } colors && colors.Length == part.Positions.Length)
            alpha *= colors[i0].W * w0 + colors[i1].W * u + colors[i2].W * v;

        ModelTexture? texture = material.Texture;
        if (texture != null && part.Uvs is { } uvs && uvs.Length == part.Positions.Length
            && texture.Width > 0 && texture.Height > 0 && texture.Rgba.Length >= texture.Width * texture.Height * 4)
        {
            Vector2 uv = uvs[i0] * w0 + uvs[i1] * u + uvs[i2] * v;
            int px = Math.Clamp((int)(Wrap(uv.X, texture.WrapS) * texture.Width), 0, texture.Width - 1);
            int py = Math.Clamp((int)(Wrap(uv.Y, texture.WrapT) * texture.Height), 0, texture.Height - 1); // row 0 = top, like the glTF UV origin
            alpha *= texture.Rgba[(py * texture.Width + px) * 4 + 3] / 255f;
        }
        return alpha >= material.AlphaCutoff;
    }

    private static float Wrap(float c, int mode)
    {
        if (mode == ModelTexture.WrapClamp)
            return Math.Clamp(c, 0f, 1f);
        if (mode == ModelTexture.WrapMirror)
        {
            float f = c - 2f * MathF.Floor(c / 2f);
            return f > 1f ? 2f - f : f;
        }
        return c - MathF.Floor(c);
    }
}
