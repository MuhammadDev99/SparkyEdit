namespace SparkyEdit.Mcp.Creator;

using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;

/// <summary>The problem is in the spec the AI sent: the message says which part and what to change.</summary>
internal sealed class ModelSpecException(string message) : Exception(message);

/// <summary>A finished model: the .glb file's bytes and what the AI should know about it.</summary>
internal sealed class BuiltModel
{
    public byte[] Glb { get; init; } = [];
    public string Name { get; init; } = "AI model";
    public Vector3 Min { get; init; }
    public Vector3 Max { get; init; }
    public int Triangles { get; init; }
    public int Vertices { get; init; }
    public int Materials { get; init; }
    public int Parts { get; init; }
    public int Textures { get; init; }
    public long TextureBytes { get; init; }
    public List<string> Warnings { get; init; } = [];

    /// <summary>Named points in the model's own coordinates: "anchors" from the spec plus top, bottom, center, front, back, left, right.</summary>
    public Dictionary<string, Vector3> Anchors { get; init; } = [];

    /// <summary>Heights (Y) of the biggest upward facing surfaces with their area, biggest first: where something can be put down on this model.</summary>
    public List<(float Y, float Area)> TopSurfaces { get; init; } = [];

    public Vector3 Size => Max - Min;
}

/// <summary>
/// Turns a declarative JSON description of a 3D object into a .glb file, which SparkyEdit imports like any other model.
/// Parts: box, sphere, cylinder, cone, capsule, torus, plane, extrude, lathe, sweep, mesh, group; fields size, position, rotation, scale, color, opacity, texture, deform,
/// children, repeat (with jitter), instances, use (a component) and mirror. See <see cref="CreatorGuide"/>.
/// Y is up, the front faces +Z. Everything is baked into a few meshes, one per distinct (colour, texture, unlit). Colours are written as given (sRGB).
/// </summary>
internal sealed partial class ModelBuilder
{
    private const int MaxParts = 20000;
    private const int MaxTriangles = 1_500_000;
    private const int MaxDepth = 16;

    private static readonly HashSet<string> KnownKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "name", "type", "size", "position", "rotation", "scale", "color", "colour", "opacity", "pivot", "children", "parts", "instances", "repeat", "mirror",
        "bevel", "segments", "topScale", "openEnded", "radius", "length", "tube", "points", "height", "profile", "smooth", "positions", "indices", "normals", "flat", "comment",
        "texture", "uvs", "use", "components", "anchors", "deform", "path", "radii", "steps", "caps", "smoothNormals", "_tint", "unlit",
    };

    private sealed class Geo
    {
        public readonly List<Vector3> P = [];
        public readonly List<Vector3> N = [];
        public readonly List<Vector2> UV = [];
        public readonly List<int> I = [];
    }

    private sealed class Batch
    {
        public Vector4 Color;
        public TextureImage? Image;
        public bool Unlit;
        public readonly List<Vector3> P = [];
        public readonly List<Vector3> N = [];
        public readonly List<Vector2> UV = [];
        public readonly List<int> I = [];
    }

    /// <summary>What a part passes down to its children: colour (and whether anybody chose one), texture and the unlit switch.</summary>
    private readonly record struct Inherit(Vector4 Color, bool ColorSet, TextureSpec? Texture, bool Unlit);

    private readonly Dictionary<string, Batch> _batches = [];
    private readonly Dictionary<string, JObject> _components = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<long, float> _upFacing = [];
    private readonly List<string> _warnings = [];
    private readonly HashSet<string> _warnedKeys = [];
    private int _parts;
    private int _triangles;
    private Vector3 _min = new(float.MaxValue);
    private Vector3 _max = new(float.MinValue);
    private string _ctx = "model";

    private ModelBuilder() { }

    public static BuiltModel Build(JObject spec)
    {
        var builder = new ModelBuilder();
        return builder.Run(spec);
    }

    private BuiltModel Run(JObject spec)
    {
        string name = Str(spec["name"]) is { Length: > 0 } n ? n.Trim() : "AI model";

        if (spec["components"] is JObject components)
        {
            foreach (JProperty p in components.Properties())
                _components[p.Name] = p.Value as JObject ?? throw new ModelSpecException($"Component '{p.Name}' has to be a part object like {{\"type\":\"box\",\"size\":[1,1,1]}}.");
        }
        else if (spec["components"] != null && spec["components"]!.Type != JTokenType.Null)
        {
            throw new ModelSpecException("\"components\" has to be an object: { \"book\": { \"type\": \"box\", ... }, ... }.");
        }

        var start = new Inherit(new Vector4(0.8f, 0.8f, 0.82f, 1f), false, null, false);
        if (spec["parts"] is JArray parts)
        {
            foreach (JToken t in parts)
                Node(AsNode(t, "parts"), Matrix4x4.Identity, start, 0);
        }
        else if (spec["type"] != null || spec["children"] != null || spec["use"] != null)
        {
            Node(spec, Matrix4x4.Identity, start, 0);
        }
        else
        {
            throw new ModelSpecException("The spec needs a \"parts\" array (a list of part objects such as {\"type\":\"box\",\"size\":[1,1,1]}).");
        }

        if (_triangles == 0)
            throw new ModelSpecException("The spec produced no geometry. Every part needs a \"type\" (box, sphere, cylinder, ...) and a size above zero.");

        Dictionary<string, Vector3> anchors = MakeAnchors(spec);
        List<(float Y, float Area)> surfaces = SupportSurfaces();
        byte[] glb = WriteGlb(name);

        return new BuiltModel
        {
            Glb = glb,
            Name = name,
            Min = _min,
            Max = _max,
            Triangles = _triangles,
            Vertices = _batches.Values.Sum(b => b.P.Count),
            Materials = _batches.Count,
            Parts = _parts,
            Textures = _textureImages.Count,
            TextureBytes = _textureBytes,
            Warnings = _warnings,
            Anchors = anchors,
            TopSurfaces = surfaces,
        };
    }

    private Dictionary<string, Vector3> MakeAnchors(JObject spec)
    {
        Vector3 c = (_min + _max) * 0.5f;
        var anchors = new Dictionary<string, Vector3>(StringComparer.OrdinalIgnoreCase)
        {
            ["top"] = new Vector3(c.X, _max.Y, c.Z),
            ["bottom"] = new Vector3(c.X, _min.Y, c.Z),
            ["center"] = c,
            ["front"] = new Vector3(c.X, c.Y, _max.Z),
            ["back"] = new Vector3(c.X, c.Y, _min.Z),
            ["left"] = new Vector3(_min.X, c.Y, c.Z),
            ["right"] = new Vector3(_max.X, c.Y, c.Z),
        };

        if (spec["anchors"] is JObject given)
        {
            foreach (JProperty p in given.Properties())
            {
                if (p.Value is not JArray { Count: 3 } v)
                    throw new ModelSpecException($"Anchor '{p.Name}' has to be [x, y, z] in the model's own coordinates.");
                anchors[p.Name] = new Vector3(Num(v[0], 0f), Num(v[1], 0f), Num(v[2], 0f));
            }
        }
        return anchors;
    }

    /// <summary>The heights where upward facing surface area collects (a table top, a shelf, a seat): the places to put things down.</summary>
    private List<(float Y, float Area)> SupportSurfaces()
    {
        var merged = new List<(float Y, float Area)>();
        float total = _upFacing.Values.Sum();
        if (total <= 0f)
            return merged;

        foreach (KeyValuePair<long, float> entry in _upFacing.OrderBy(e => e.Key))
        {
            float y = entry.Key / 1000f;
            if (merged.Count > 0 && y - merged[^1].Y <= 0.0021f)
            {
                (float oldY, float oldArea) = merged[^1];
                float area = oldArea + entry.Value;
                merged[^1] = ((oldY * oldArea + y * entry.Value) / area, area);
            }
            else
            {
                merged.Add((y, entry.Value));
            }
        }
        return merged.Where(s => s.Area >= total * 0.03f).OrderByDescending(s => s.Area).Take(4).ToList();
    }

    // ------------------------------------------------------------------ nodes

    private static JObject AsNode(JToken t, string where) =>
        t as JObject ?? throw new ModelSpecException($"Every entry of \"{where}\" has to be an object like {{\"type\":\"box\",\"size\":[1,1,1]}}.");

    private void Node(JObject node, Matrix4x4 parent, Inherit inherited, int depth)
    {
        if (depth > MaxDepth)
            throw new ModelSpecException($"Parts are nested more than {MaxDepth} levels deep.");

        node = Resolve(node);
        foreach (JObject variant in Variants(node))
            One(variant, parent, inherited, depth);
    }

    /// <summary>A part with "use": the component of that name, with this part's own fields laid over it.</summary>
    private JObject Resolve(JObject node)
    {
        int guard = 0;
        while (node["use"] is { } useToken)
        {
            string label = Str(node["name"]) ?? "part";
            string? key = Str(useToken);
            if (key == null || !_components.TryGetValue(key, out JObject? component))
                throw new ModelSpecException($"Part '{label}': \"use\": {useToken.ToString(Newtonsoft.Json.Formatting.None)} is not a component. Define it first under the spec's \"components\" ({(_components.Count == 0 ? "there are none" : "known: " + string.Join(", ", _components.Keys))}).");
            if (++guard > 8)
                throw new ModelSpecException($"Part '{label}': components use each other in a loop (\"{key}\").");

            var merged = (JObject)component.DeepClone();
            foreach (JProperty p in node.Properties())
            {
                if (!p.Name.Equals("use", StringComparison.OrdinalIgnoreCase))
                    merged[p.Name] = p.Value.DeepClone();
            }
            node = merged;
        }
        return node;
    }

    /// <summary>The copies one part stands for: its "instances", or its "repeat" grid, or just itself.</summary>
    private IEnumerable<JObject> Variants(JObject node)
    {
        if (node["instances"] is JArray instances && instances.Count > 0)
        {
            foreach (JToken t in instances)
            {
                JObject over = AsNode(t, "instances");
                var copy = (JObject)node.DeepClone();
                copy.Remove("instances");
                copy.Remove("repeat");
                foreach (JProperty p in over.Properties())
                    copy[p.Name] = p.Value.DeepClone();
                yield return copy;
            }
            yield break;
        }

        if (node["repeat"] is JObject repeat)
        {
            _ctx = Str(node["name"]) ?? "part";
            Vector3 count = Vec3(repeat["count"], Vector3.One, "repeat.count");
            int nx = Math.Clamp((int)MathF.Round(count.X), 1, 2000);
            int ny = Math.Clamp((int)MathF.Round(count.Y), 1, 2000);
            int nz = Math.Clamp((int)MathF.Round(count.Z), 1, 2000);
            if ((long)nx * ny * nz > MaxParts)
                throw new ModelSpecException($"\"repeat\" on '{_ctx}' would make {(long)nx * ny * nz} copies (the limit is {MaxParts} parts in total).");

            Vector3 step = Vec3(repeat["spacing"], Vector3.Zero, "repeat.spacing");
            bool center = Bool(repeat["center"], false);
            Vector3 basePos = Vec3(node["position"], Vector3.Zero, "position");
            Vector3 shift = center ? -new Vector3(nx - 1, ny - 1, nz - 1) * step * 0.5f : Vector3.Zero;

            JObject? jitter = repeat["jitter"] as JObject;
            Random? rng = jitter != null ? new Random((int)MathF.Round(Num(jitter["seed"], 1f))) : null;

            for (int ix = 0; ix < nx; ix++)
            {
                for (int iy = 0; iy < ny; iy++)
                {
                    for (int iz = 0; iz < nz; iz++)
                    {
                        var copy = (JObject)node.DeepClone();
                        copy.Remove("repeat");
                        Vector3 at = basePos + shift + new Vector3(ix, iy, iz) * step;
                        copy["position"] = new JArray(at.X, at.Y, at.Z);
                        if (jitter != null && rng != null)
                            ApplyJitter(copy, jitter, rng);
                        yield return copy;
                    }
                }
            }
            yield break;
        }

        yield return node;
    }

    private void One(JObject n, Matrix4x4 parent, Inherit inherited, int depth)
    {
        if (++_parts > MaxParts)
            throw new ModelSpecException($"More than {MaxParts} parts. Use fewer copies or larger parts.");

        n = Resolve(n);
        string name = Str(n["name"]) ?? Str(n["type"]) ?? "part";
        _ctx = name;
        WarnUnknownKeys(n, name);

        Inherit me = inherited;
        JToken? colorToken = n["color"] ?? n["colour"];
        if (colorToken != null)
            me = me with { Color = ParseColor(colorToken, name), ColorSet = true };
        Vector4 color = me.Color;
        if (n["opacity"] != null)
            color.W = Math.Clamp(color.W * Num(n["opacity"], 1f), 0f, 1f);
        if (n["_tint"] != null)
        {
            float k = 1f + Num(n["_tint"], 0f);
            color = new Vector4(Math.Clamp(color.X * k, 0f, 1f), Math.Clamp(color.Y * k, 0f, 1f), Math.Clamp(color.Z * k, 0f, 1f), color.W);
        }
        if (n["texture"] is { } textureToken)
            me = me with { Texture = ParseTexture(textureToken, name) };
        if (n["unlit"] != null)
            me = me with { Unlit = Bool(n["unlit"], false) };
        if (n["smoothNormals"] != null && _warnedKeys.Add("smoothNormals"))
            _warnings.Add($"Part '{name}': \"smoothNormals\" is not supported. For a soft look overlap several spheres / capsules of different sizes, or use \"deform\" on one shape.");

        Matrix4x4 local = LocalMatrix(n);
        Matrix4x4 world = local * parent;

        string? type = Str(n["type"])?.Trim().ToLowerInvariant();
        bool hasChildren = n["children"] is JArray { Count: > 0 };
        if (type == null && !hasChildren)
            throw new ModelSpecException($"Part '{name}' has no \"type\" (box, sphere, cylinder, cone, capsule, torus, plane, extrude, lathe, sweep, mesh or group).");

        // a textured part with no colour of its own shows the picture as it is (the colour multiplies the picture)
        Vector4 drawColor = me.Texture != null && !me.ColorSet ? new Vector4(1f, 1f, 1f, color.W) : color;

        if (type != null && type != "group")
        {
            Geo geo = MakeGeometry(n, type, name);
            if (n["deform"] is JObject deform)
                ApplyDeform(geo, deform, name);
            else if (n["deform"] != null && n["deform"]!.Type != JTokenType.Null)
                throw new ModelSpecException($"Part '{name}': \"deform\" has to be an object like {{\"bend\": 30, \"bendAxis\": \"y\"}}.");
            ApplyPivot(geo, Str(n["pivot"]));
            Emit(geo, world, drawColor, me.Texture, me.Unlit, name);
        }

        if (n["children"] is JArray children)
        {
            var down = new Inherit(color, me.ColorSet, me.Texture, me.Unlit);
            foreach (JToken child in children)
                Node(AsNode(child, "children"), world, down, depth + 1);
        }

        // mirror: the same part again, reflected through the plane(s) x = 0 / y = 0 / z = 0 of its parent
        string? mirror = Str(n["mirror"])?.ToLowerInvariant();
        if (!string.IsNullOrEmpty(mirror))
        {
            float mx = mirror.Contains('x') ? -1f : 1f;
            float my = mirror.Contains('y') ? -1f : 1f;
            float mz = mirror.Contains('z') ? -1f : 1f;
            if (mx < 0 || my < 0 || mz < 0)
            {
                var copy = (JObject)n.DeepClone();
                copy.Remove("mirror");
                copy.Remove("repeat");
                copy.Remove("instances");
                One(copy, Matrix4x4.CreateScale(mx, my, mz) * parent, inherited, depth);
            }
        }
    }

    private void WarnUnknownKeys(JObject n, string name)
    {
        foreach (JProperty p in n.Properties())
        {
            if (!KnownKeys.Contains(p.Name) && _warnedKeys.Add(p.Name))
                _warnings.Add($"Part '{name}': \"{p.Name}\" is not a field this builder knows, so it is ignored (check the spelling; see get_creator_guide).");
        }
    }

    private Matrix4x4 LocalMatrix(JObject n)
    {
        Vector3 scale = Vec3(n["scale"], Vector3.One, "scale");
        Vector3 rot = Vec3(n["rotation"], Vector3.Zero, "rotation");
        Vector3 pos = Vec3(n["position"], Vector3.Zero, "position");
        return Matrix4x4.CreateScale(scale)
            * Matrix4x4.CreateRotationX(rot.X * Rad)
            * Matrix4x4.CreateRotationY(rot.Y * Rad)
            * Matrix4x4.CreateRotationZ(rot.Z * Rad)
            * Matrix4x4.CreateTranslation(pos);
    }

    private static void ApplyPivot(Geo g, string? pivot)
    {
        if (g.P.Count == 0 || string.IsNullOrEmpty(pivot) || pivot.Equals("center", StringComparison.OrdinalIgnoreCase))
            return;

        float min = g.P.Min(p => p.Y);
        float max = g.P.Max(p => p.Y);
        float shift = pivot.ToLowerInvariant() switch
        {
            "bottom" or "base" => -min,
            "top" => -max,
            _ => 0f,
        };
        if (shift == 0f)
            return;
        for (int i = 0; i < g.P.Count; i++)
            g.P[i] += new Vector3(0, shift, 0);
    }

    // ------------------------------------------------------------------ geometry

    private Geo MakeGeometry(JObject n, string type, string name)
    {
        Vector3 size = Vec3(n["size"], Vector3.One, "size");
        if (size.X < 0 || size.Y < 0 || size.Z < 0)
            throw new ModelSpecException($"Part '{name}': size cannot be negative (use \"scale\": [-1,1,1] or \"mirror\" to flip a part).");
        int segments = Math.Clamp((int)MathF.Round(Num(n["segments"], 24)), 3, 128);

        switch (type)
        {
            case "box":
            case "cube":
            {
                float bevel = Num(n["bevel"], 0f);
                Vector2 top = Vec2(n["topScale"], Vector2.One, "topScale");
                Geo g = bevel > 1e-5f ? RoundedBox(size, bevel, Math.Clamp((int)MathF.Round(Num(n["segments"], 4)), 1, 16)) : Box(size);
                if (MathF.Abs(top.X - 1f) > 1e-5f || MathF.Abs(top.Y - 1f) > 1e-5f)
                    Taper(g, size.Y * 0.5f, top);
                return g;
            }
            case "sphere":
            {
                Geo g = UnitSphere(segments);
                ScaleGeo(g, size * 0.5f);
                return g;
            }
            case "cylinder":
            case "cone":
            {
                Vector2 top = Vec2(n["topScale"], type == "cone" ? Vector2.Zero : Vector2.One, "topScale");
                float rt = (top.X + top.Y) * 0.5f;
                bool open = Bool(n["openEnded"], false);
                var lines = new List<List<Vector2>>();
                if (!open)
                    lines.Add([new Vector2(0, -0.5f), new Vector2(1, -0.5f)]);
                lines.Add([new Vector2(1, -0.5f), new Vector2(rt, 0.5f)]);
                if (!open && rt > 1e-4f)
                    lines.Add([new Vector2(rt, 0.5f), new Vector2(0, 0.5f)]);
                Geo g = Lathe(lines, segments, smooth: true);
                ScaleGeo(g, new Vector3(size.X * 0.5f, size.Y, size.Z * 0.5f));
                return g;
            }
            case "capsule":
            {
                float radius = Num(n["radius"], MathF.Min(size.X, size.Z) * 0.5f);
                float length = Num(n["length"], size.Y);
                if (radius <= 0f)
                    throw new ModelSpecException($"Part '{name}': a capsule needs \"radius\" above zero and \"length\" (the whole height).");
                length = MathF.Max(length, radius * 2f);
                float half = length * 0.5f - radius;
                var line = new List<Vector2>();
                const int Arc = 8;
                for (int i = 0; i <= Arc; i++)
                {
                    float a = -MathF.PI * 0.5f + MathF.PI * 0.5f * i / Arc;
                    line.Add(new Vector2(radius * MathF.Cos(a), -half + radius * MathF.Sin(a)));
                }
                for (int i = 0; i <= Arc; i++)
                {
                    float a = MathF.PI * 0.5f * i / Arc;
                    line.Add(new Vector2(radius * MathF.Cos(a), half + radius * MathF.Sin(a)));
                }
                return Lathe([line], segments, smooth: true);
            }
            case "torus":
            {
                float major = Num(n["radius"], MathF.Max(size.X, size.Z) * 0.5f - size.Y * 0.5f);
                float minor = Num(n["tube"], size.Y * 0.5f);
                if (major <= 0f || minor <= 0f)
                    throw new ModelSpecException($"Part '{name}': a torus needs \"radius\" (centre of the ring to centre of the tube) and \"tube\" (tube radius), both above zero. Or give \"size\": [outer width, tube width, outer depth].");
                return Torus(major, minor, Math.Clamp(segments, 8, 128), Math.Clamp(segments / 2, 6, 64));
            }
            case "plane":
                return Plane(size.X, size.Z);
            case "extrude":
                return Extrude(n, name);
            case "lathe":
                return LatheFromSpec(n, name, segments);
            case "sweep":
                return Sweep(n, name, n["segments"] != null ? segments : 12);
            case "mesh":
                return RawMesh(n, name);
            default:
                throw new ModelSpecException($"Part '{name}': unknown type '{type}'. Types: box, sphere, cylinder, cone, capsule, torus, plane, extrude, lathe, sweep, mesh, group.");
        }
    }

    /// <summary>UV of a point on a box face: upright on the sides (seen from outside); on the top it reads from the front edge.</summary>
    private static Vector2 BoxUv(Vector3 p, Vector3 h, int axis, int sign)
    {
        float tx = h.X > 1e-9f ? p.X / (2f * h.X) + 0.5f : 0.5f;
        float ty = h.Y > 1e-9f ? p.Y / (2f * h.Y) + 0.5f : 0.5f;
        float tz = h.Z > 1e-9f ? p.Z / (2f * h.Z) + 0.5f : 0.5f;
        return axis switch
        {
            0 => sign > 0 ? new Vector2(1f - tz, 1f - ty) : new Vector2(tz, 1f - ty),
            1 => sign > 0 ? new Vector2(tx, tz) : new Vector2(tx, 1f - tz),
            _ => sign > 0 ? new Vector2(tx, 1f - ty) : new Vector2(1f - tx, 1f - ty),
        };
    }

    private static Geo Box(Vector3 size)
    {
        var g = new Geo();
        Vector3 h = size * 0.5f;
        for (int a = 0; a < 3; a++)
        {
            for (int sign = -1; sign <= 1; sign += 2)
            {
                int b = (a + 1) % 3, c = (a + 2) % 3;
                Vector3 normal = With(Vector3.Zero, a, sign);
                int baseIndex = g.P.Count;
                float[,] corners = { { -1, -1 }, { 1, -1 }, { 1, 1 }, { -1, 1 } };
                for (int k = 0; k < 4; k++)
                {
                    Vector3 p = With(Vector3.Zero, a, sign * Get(h, a));
                    p = With(p, b, corners[k, 0] * Get(h, b));
                    p = With(p, c, corners[k, 1] * Get(h, c));
                    g.P.Add(p);
                    g.N.Add(normal);
                    g.UV.Add(BoxUv(p, h, a, sign));
                }
                g.I.AddRange([baseIndex, baseIndex + 1, baseIndex + 2, baseIndex, baseIndex + 2, baseIndex + 3]);
            }
        }
        return g;
    }

    /// <summary>A box with rounded edges and corners: each face is a grid projected onto the rounded shape, so the flat parts stay flat and the corners are smooth.</summary>
    private static Geo RoundedBox(Vector3 size, float bevel, int segments)
    {
        var g = new Geo();
        Vector3 h = size * 0.5f;
        float r = MathF.Min(bevel, MathF.Min(h.X, MathF.Min(h.Y, h.Z)) * 0.999f);
        if (r <= 1e-6f)
            return Box(size);

        Vector3 inner = h - new Vector3(r);
        float[][] coords = new float[3][];
        for (int a = 0; a < 3; a++)
        {
            float half = Get(h, a);
            var list = new List<float>();
            for (int k = 0; k <= segments; k++)
                list.Add(-half + r * k / segments);
            for (int k = 0; k <= segments; k++)
                list.Add(half - r + r * k / segments);
            coords[a] = [.. list];
        }

        for (int a = 0; a < 3; a++)
        {
            for (int sign = -1; sign <= 1; sign += 2)
            {
                int b = (a + 1) % 3, c = (a + 2) % 3;
                float[] cb = coords[b], cc = coords[c];
                int baseIndex = g.P.Count;
                for (int i = 0; i < cb.Length; i++)
                {
                    for (int j = 0; j < cc.Length; j++)
                    {
                        Vector3 p = With(Vector3.Zero, a, sign * Get(h, a));
                        p = With(p, b, cb[i]);
                        p = With(p, c, cc[j]);
                        Vector3 core = Vector3.Clamp(p, -inner, inner);
                        Vector3 d = p - core;
                        float len = d.Length();
                        Vector3 normal = len > 1e-6f ? d / len : With(Vector3.Zero, a, sign);
                        g.P.Add(core + normal * r);
                        g.N.Add(normal);
                        g.UV.Add(BoxUv(p, h, a, sign));
                    }
                }
                for (int i = 0; i + 1 < cb.Length; i++)
                {
                    for (int j = 0; j + 1 < cc.Length; j++)
                    {
                        int i00 = baseIndex + i * cc.Length + j;
                        int i01 = i00 + 1;
                        int i10 = i00 + cc.Length;
                        int i11 = i10 + 1;
                        g.I.AddRange([i00, i10, i11, i00, i11, i01]);
                    }
                }
            }
        }
        return g;
    }

    /// <summary>Squeezes the top of a shape in x / z (a key cap, a frustum): points move linearly with height, normals follow the same deformation.</summary>
    private static void Taper(Geo g, float halfHeight, Vector2 topScale)
    {
        if (halfHeight <= 1e-9f)
            return;
        float sx1 = topScale.X - 1f, sz1 = topScale.Y - 1f;
        for (int i = 0; i < g.P.Count; i++)
        {
            Vector3 p = g.P[i];
            Vector3 nrm = g.N[i];
            float t = (p.Y + halfHeight) / (2f * halfHeight);          // 0 at the bottom, 1 at the top
            float sx = 1f + sx1 * t, sz = 1f + sz1 * t;
            float dsx = sx1 / (2f * halfHeight), dsz = sz1 / (2f * halfHeight);
            sx = MathF.Max(sx, 1e-4f);
            sz = MathF.Max(sz, 1e-4f);

            g.P[i] = new Vector3(p.X * sx, p.Y, p.Z * sz);
            var m = new Vector3(nrm.X / sx, nrm.Y - p.X * dsx * nrm.X / sx - p.Z * dsz * nrm.Z / sz, nrm.Z / sz);
            g.N[i] = m.LengthSquared() > 1e-12f ? Vector3.Normalize(m) : nrm;
        }
    }

    private static Geo UnitSphere(int lon)
    {
        var g = new Geo();
        int lat = Math.Max(3, lon / 2);
        for (int i = 0; i <= lat; i++)
        {
            float theta = MathF.PI * i / lat;
            for (int j = 0; j <= lon; j++)
            {
                float phi = 2f * MathF.PI * j / lon;
                var p = new Vector3(MathF.Sin(theta) * MathF.Cos(phi), MathF.Cos(theta), MathF.Sin(theta) * MathF.Sin(phi));
                g.P.Add(p);
                g.N.Add(p);
                g.UV.Add(new Vector2(j / (float)lon, i / (float)lat));
            }
        }
        AddGrid(g, 0, lat + 1, lon + 1, wrap: false);
        return g;
    }

    private static Geo Torus(float major, float minor, int ringSegments, int tubeSegments)
    {
        var g = new Geo();
        for (int i = 0; i <= ringSegments; i++)
        {
            float u = 2f * MathF.PI * i / ringSegments;
            for (int j = 0; j <= tubeSegments; j++)
            {
                float v = 2f * MathF.PI * j / tubeSegments;
                float ring = major + minor * MathF.Cos(v);
                g.P.Add(new Vector3(ring * MathF.Cos(u), minor * MathF.Sin(v), ring * MathF.Sin(u)));
                g.N.Add(new Vector3(MathF.Cos(v) * MathF.Cos(u), MathF.Sin(v), MathF.Cos(v) * MathF.Sin(u)));
                g.UV.Add(new Vector2(i / (float)ringSegments, j / (float)tubeSegments));
            }
        }
        AddGrid(g, 0, ringSegments + 1, tubeSegments + 1, wrap: false);
        return g;
    }

    private static Geo Plane(float x, float z)
    {
        var g = new Geo();
        float hx = x * 0.5f, hz = z * 0.5f;
        g.P.AddRange([new Vector3(-hx, 0, -hz), new Vector3(hx, 0, -hz), new Vector3(hx, 0, hz), new Vector3(-hx, 0, hz)]);
        g.UV.AddRange([new Vector2(0, 0), new Vector2(1, 0), new Vector2(1, 1), new Vector2(0, 1)]);
        for (int i = 0; i < 4; i++)
            g.N.Add(Vector3.UnitY);
        g.I.AddRange([0, 1, 2, 0, 2, 3]);
        return g;
    }

    /// <summary>Quads between the rows of a rows x columns grid of vertices that starts at <paramref name="start"/>.</summary>
    private static void AddGrid(Geo g, int start, int rows, int cols, bool wrap)
    {
        for (int i = 0; i + 1 < rows; i++)
        {
            for (int j = 0; j + 1 < cols; j++)
            {
                int a = start + i * cols + j;
                int b = a + 1;
                int c = a + cols;
                int d = c + 1;
                g.I.AddRange([a, c, d, a, d, b]);
            }
        }
        _ = wrap;
    }

    private static void ScaleGeo(Geo g, Vector3 s)
    {
        for (int i = 0; i < g.P.Count; i++)
        {
            g.P[i] *= s;
            Vector3 nrm = new(
                s.X > 1e-9f ? g.N[i].X / s.X : g.N[i].X,
                s.Y > 1e-9f ? g.N[i].Y / s.Y : g.N[i].Y,
                s.Z > 1e-9f ? g.N[i].Z / s.Z : g.N[i].Z);
            g.N[i] = nrm.LengthSquared() > 1e-12f ? Vector3.Normalize(nrm) : Vector3.UnitY;
        }
    }

    /// <summary>
    /// Revolves profile lines ((radius, height) points) around the Y axis. Smooth: the normals blend at the profile's points (round things); otherwise every segment is flat (sharp edges).
    /// Separate lines give sharp edges between them (the rim of a cylinder: side and cap are separate lines).
    /// </summary>
    private static Geo Lathe(List<List<Vector2>> lines, int segments, bool smooth)
    {
        var g = new Geo();

        float maxRadius = 0f, minY = float.MaxValue, maxY = float.MinValue;
        foreach (List<Vector2> l in lines)
        {
            foreach (Vector2 pt in l)
            {
                maxRadius = MathF.Max(maxRadius, pt.X);
                minY = MathF.Min(minY, pt.Y);
                maxY = MathF.Max(maxY, pt.Y);
            }
        }
        float rangeY = maxY - minY;
        float discRadius = maxRadius > 1e-9f ? maxRadius : 1f;

        foreach (List<Vector2> line in lines)
        {
            int m = line.Count;
            if (m < 2)
                continue;

            var segNormals = new Vector2[m - 1];
            for (int k = 0; k + 1 < m; k++)
            {
                Vector2 d = line[k + 1] - line[k];
                var nrm = new Vector2(d.Y, -d.X);
                segNormals[k] = nrm.LengthSquared() > 1e-12f ? Vector2.Normalize(nrm) : new Vector2(1, 0);
            }

            for (int k = 0; k + 1 < m; k++)
            {
                Vector2 na = segNormals[k], nb = segNormals[k];
                if (smooth && k > 0)
                    na = Blend(segNormals[k - 1], segNormals[k]);
                if (smooth && k + 2 < m)
                    nb = Blend(segNormals[k], segNormals[k + 1]);

                bool disc = MathF.Abs(line[k + 1].Y - line[k].Y) < 1e-5f;

                int baseIndex = g.P.Count;
                for (int ring = 0; ring < 2; ring++)
                {
                    Vector2 pt = ring == 0 ? line[k] : line[k + 1];
                    Vector2 nn = ring == 0 ? na : nb;
                    for (int s = 0; s <= segments; s++)
                    {
                        float ang = 2f * MathF.PI * s / segments;
                        float cs = MathF.Cos(ang), sn = MathF.Sin(ang);
                        g.P.Add(new Vector3(pt.X * cs, pt.Y, pt.X * sn));
                        g.N.Add(new Vector3(nn.X * cs, nn.Y, nn.X * sn));
                        g.UV.Add(disc
                            ? new Vector2(0.5f + 0.5f * pt.X * cs / discRadius, 0.5f + 0.5f * pt.X * sn / discRadius)
                            : new Vector2(s / (float)segments, rangeY > 1e-9f ? 1f - (pt.Y - minY) / rangeY : 0f));
                    }
                }
                AddGrid(g, baseIndex, 2, segments + 1, wrap: false);
            }
        }
        return g;
    }

    private static Vector2 Blend(Vector2 a, Vector2 b)
    {
        Vector2 sum = a + b;
        return sum.LengthSquared() > 1e-12f ? Vector2.Normalize(sum) : b;
    }

    private Geo LatheFromSpec(JObject n, string name, int segments)
    {
        if (n["profile"] is not JArray profile || profile.Count < 2)
            throw new ModelSpecException($"Part '{name}': a lathe needs \"profile\": [[radius, height], [radius, height], ...] (at least 2 points; it is revolved around the Y axis).");
        var line = new List<Vector2>();
        foreach (JToken t in profile)
        {
            if (t is not JArray { Count: >= 2 } pair)
                throw new ModelSpecException($"Part '{name}': every point of the lathe's profile is [radius, height].");
            line.Add(new Vector2(MathF.Max(0f, Num(pair[0], 0f)), Num(pair[1], 0f)));
        }
        return Lathe([line], segments, Bool(n["smooth"], true));
    }

    private Geo Extrude(JObject n, string name)
    {
        if (n["points"] is not JArray pts || pts.Count < 3)
            throw new ModelSpecException($"Part '{name}': an extrude needs \"points\": [[x, z], [x, z], ...] (the outline seen from above, 3 or more) and \"height\".");

        var poly = new List<Vector2>();
        foreach (JToken t in pts)
        {
            if (t is not JArray { Count: >= 2 } pair)
                throw new ModelSpecException($"Part '{name}': every point of an extrude is [x, z].");
            poly.Add(new Vector2(Num(pair[0], 0f), Num(pair[1], 0f)));
        }

        float height = Num(n["height"], Vec3(n["size"], Vector3.One, "size").Y);
        if (height <= 0f)
            throw new ModelSpecException($"Part '{name}': \"height\" has to be above zero.");

        float area = 0f;
        for (int i = 0; i < poly.Count; i++)
        {
            Vector2 a = poly[i], b = poly[(i + 1) % poly.Count];
            area += a.X * b.Y - b.X * a.Y;
        }
        if (MathF.Abs(area) < 1e-9f)
            throw new ModelSpecException($"Part '{name}': the outline of the extrude has no area (are the points in a line?).");
        if (area < 0f)
        {
            poly.Reverse();
            area = -area;
        }

        List<int[]> tris = EarClip(poly) ?? throw new ModelSpecException($"Part '{name}': the outline cannot be filled. It must not cross itself, and it has to be one closed shape without holes.");

        float minX = poly.Min(p => p.X), maxX = poly.Max(p => p.X), minZ = poly.Min(p => p.Y), maxZ = poly.Max(p => p.Y);
        float spanX = MathF.Max(1e-9f, maxX - minX), spanZ = MathF.Max(1e-9f, maxZ - minZ);

        var g = new Geo();
        float top = height * 0.5f, bottom = -height * 0.5f;

        int topBase = g.P.Count;
        foreach (Vector2 p in poly)
        {
            g.P.Add(new Vector3(p.X, top, p.Y));
            g.N.Add(Vector3.UnitY);
            g.UV.Add(new Vector2((p.X - minX) / spanX, (p.Y - minZ) / spanZ));
        }
        foreach (int[] t in tris)
            g.I.AddRange([topBase + t[0], topBase + t[1], topBase + t[2]]);

        int botBase = g.P.Count;
        foreach (Vector2 p in poly)
        {
            g.P.Add(new Vector3(p.X, bottom, p.Y));
            g.N.Add(-Vector3.UnitY);
            g.UV.Add(new Vector2((p.X - minX) / spanX, 1f - (p.Y - minZ) / spanZ));
        }
        foreach (int[] t in tris)
            g.I.AddRange([botBase + t[0], botBase + t[1], botBase + t[2]]);

        float perimeter = 0f;
        for (int i = 0; i < poly.Count; i++)
            perimeter += Vector2.Distance(poly[i], poly[(i + 1) % poly.Count]);
        perimeter = MathF.Max(perimeter, 1e-9f);

        float walked = 0f;
        for (int i = 0; i < poly.Count; i++)
        {
            Vector2 a = poly[i], b = poly[(i + 1) % poly.Count];
            Vector2 d = b - a;
            float ua = walked / perimeter, ub = (walked + d.Length()) / perimeter;
            walked += d.Length();
            if (d.LengthSquared() < 1e-12f)
                continue;
            Vector2 o = Vector2.Normalize(new Vector2(d.Y, -d.X));   // outward for a counter clockwise outline
            var nrm = new Vector3(o.X, 0, o.Y);
            int bi = g.P.Count;
            g.P.AddRange([new Vector3(a.X, bottom, a.Y), new Vector3(b.X, bottom, b.Y), new Vector3(b.X, top, b.Y), new Vector3(a.X, top, a.Y)]);
            g.UV.AddRange([new Vector2(ua, 1f), new Vector2(ub, 1f), new Vector2(ub, 0f), new Vector2(ua, 0f)]);
            for (int k = 0; k < 4; k++)
                g.N.Add(nrm);
            g.I.AddRange([bi, bi + 1, bi + 2, bi, bi + 2, bi + 3]);
        }
        return g;
    }

    /// <summary>Triangulates a counter clockwise polygon (no holes). Null when it cannot (self crossing).</summary>
    private static List<int[]>? EarClip(List<Vector2> poly)
    {
        var index = Enumerable.Range(0, poly.Count).ToList();
        var result = new List<int[]>();
        int guard = poly.Count * poly.Count + 10;
        while (index.Count > 3 && guard-- > 0)
        {
            bool clipped = false;
            for (int i = 0; i < index.Count; i++)
            {
                int ia = index[(i + index.Count - 1) % index.Count], ib = index[i], ic = index[(i + 1) % index.Count];
                Vector2 a = poly[ia], b = poly[ib], c = poly[ic];
                if (Cross(b - a, c - b) <= 1e-9f)
                    continue;       // a reflex (or flat) corner is never an ear

                bool inside = false;
                foreach (int other in index)
                {
                    if (other == ia || other == ib || other == ic)
                        continue;
                    if (InTriangle(poly[other], a, b, c))
                    {
                        inside = true;
                        break;
                    }
                }
                if (inside)
                    continue;

                result.Add([ia, ib, ic]);
                index.RemoveAt(i);
                clipped = true;
                break;
            }
            if (!clipped)
                return null;
        }
        if (index.Count == 3)
            result.Add([index[0], index[1], index[2]]);
        return result;
    }

    private static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;

    private static bool InTriangle(Vector2 p, Vector2 a, Vector2 b, Vector2 c)
    {
        float d1 = Cross(b - a, p - a), d2 = Cross(c - b, p - b), d3 = Cross(a - c, p - c);
        return d1 >= -1e-9f && d2 >= -1e-9f && d3 >= -1e-9f;
    }

    private Geo RawMesh(JObject n, string name)
    {
        float[] pos = Floats(n["positions"], name, "positions");
        if (pos.Length < 9 || pos.Length % 3 != 0)
            throw new ModelSpecException($"Part '{name}': \"positions\" is a list of x, y, z numbers (or [x,y,z] points), at least 3 points.");
        int vertexCount = pos.Length / 3;

        int[] idx = n["indices"] != null ? Floats(n["indices"], name, "indices").Select(f => (int)f).ToArray() : Enumerable.Range(0, vertexCount).ToArray();
        if (idx.Length % 3 != 0 || idx.Length == 0)
            throw new ModelSpecException($"Part '{name}': \"indices\" has to hold three numbers per triangle (it has {idx.Length}).");
        foreach (int i in idx)
        {
            if (i < 0 || i >= vertexCount)
                throw new ModelSpecException($"Part '{name}': \"indices\" refers to point {i} but there are only {vertexCount} points (0 to {vertexCount - 1}).");
        }

        float[]? uvs = n["uvs"] != null ? Floats(n["uvs"], name, "uvs") : null;
        if (uvs != null && uvs.Length != vertexCount * 2)
            throw new ModelSpecException($"Part '{name}': \"uvs\" must have one [u, v] pair per point ({vertexCount} points, so {vertexCount * 2} numbers).");

        var g = new Geo();
        bool flat = Bool(n["flat"], false);
        float[]? given = n["normals"] != null ? Floats(n["normals"], name, "normals") : null;
        if (given != null && given.Length != pos.Length)
            throw new ModelSpecException($"Part '{name}': \"normals\" must have one normal per point.");

        if (flat)
        {
            foreach (int i in idx)
            {
                g.P.Add(new Vector3(pos[i * 3], pos[i * 3 + 1], pos[i * 3 + 2]));
                if (uvs != null)
                    g.UV.Add(new Vector2(uvs[i * 2], uvs[i * 2 + 1]));
                g.I.Add(g.P.Count - 1);
            }
            for (int t = 0; t < g.I.Count; t += 3)
            {
                Vector3 fn = Vector3.Cross(g.P[t + 1] - g.P[t], g.P[t + 2] - g.P[t]);
                Vector3 nn = fn.LengthSquared() > 1e-18f ? Vector3.Normalize(fn) : Vector3.UnitY;
                g.N.AddRange([nn, nn, nn]);
            }
            if (uvs == null)
                PlanarUv(g);
            return g;
        }

        for (int i = 0; i < vertexCount; i++)
        {
            g.P.Add(new Vector3(pos[i * 3], pos[i * 3 + 1], pos[i * 3 + 2]));
            if (uvs != null)
                g.UV.Add(new Vector2(uvs[i * 2], uvs[i * 2 + 1]));
        }
        g.I.AddRange(idx);
        if (uvs == null)
            PlanarUv(g);

        if (given != null)
        {
            for (int i = 0; i < vertexCount; i++)
            {
                var nn = new Vector3(given[i * 3], given[i * 3 + 1], given[i * 3 + 2]);
                g.N.Add(nn.LengthSquared() > 1e-12f ? Vector3.Normalize(nn) : Vector3.UnitY);
            }
            return g;
        }

        var sum = new Vector3[vertexCount];
        for (int t = 0; t < idx.Length; t += 3)
        {
            Vector3 fn = Vector3.Cross(g.P[idx[t + 1]] - g.P[idx[t]], g.P[idx[t + 2]] - g.P[idx[t]]);
            sum[idx[t]] += fn;
            sum[idx[t + 1]] += fn;
            sum[idx[t + 2]] += fn;
        }
        for (int i = 0; i < vertexCount; i++)
            g.N.Add(sum[i].LengthSquared() > 1e-18f ? Vector3.Normalize(sum[i]) : Vector3.UnitY);
        return g;
    }

    /// <summary>A mesh without texture coordinates: the picture is projected straight down onto it (u along X, v along Z) over its bounding box.</summary>
    private static void PlanarUv(Geo g)
    {
        g.UV.Clear();
        if (g.P.Count == 0)
            return;
        Vector3 lo = new(float.MaxValue), hi = new(float.MinValue);
        foreach (Vector3 p in g.P)
        {
            lo = Vector3.Min(lo, p);
            hi = Vector3.Max(hi, p);
        }
        float sx = MathF.Max(1e-9f, hi.X - lo.X), sz = MathF.Max(1e-9f, hi.Z - lo.Z);
        foreach (Vector3 p in g.P)
            g.UV.Add(new Vector2((p.X - lo.X) / sx, (p.Z - lo.Z) / sz));
    }

    private static float[] Floats(JToken? t, string name, string field)
    {
        if (t is not JArray a)
            throw new ModelSpecException($"Part '{name}': \"{field}\" has to be an array of numbers.");
        var list = new List<float>(a.Count * 3);
        foreach (JToken e in a)
        {
            if (e is JArray inner)
            {
                foreach (JToken v in inner)
                    list.Add(Num(v, 0f));
            }
            else
            {
                list.Add(Num(e, 0f));
            }
        }
        return [.. list];
    }

    // ------------------------------------------------------------------ baking

    private static Vector2 TextureUv(Vector2 uv, TextureSpec t)
    {
        Vector2 c = uv - new Vector2(0.5f);
        if (MathF.Abs(t.Rotation) > 1e-4f)
        {
            float a = t.Rotation * Rad, cs = MathF.Cos(a), sn = MathF.Sin(a);
            c = new Vector2(c.X * cs - c.Y * sn, c.X * sn + c.Y * cs);
        }
        return (c + new Vector2(0.5f)) * t.Scale;
    }

    private static Vector2 WorldUv(Vector3 p, Vector3 n, TextureSpec t)
    {
        Vector3 an = Vector3.Abs(n);
        Vector2 uv = an.Y >= an.X && an.Y >= an.Z ? new Vector2(p.X, p.Z) : an.X >= an.Z ? new Vector2(p.Z, -p.Y) : new Vector2(p.X, -p.Y);
        uv /= t.Tile;
        if (MathF.Abs(t.Rotation) > 1e-4f)
        {
            float a = t.Rotation * Rad, cs = MathF.Cos(a), sn = MathF.Sin(a);
            uv = new Vector2(uv.X * cs - uv.Y * sn, uv.X * sn + uv.Y * cs);
        }
        return uv * t.Scale;
    }

    private void Emit(Geo g, Matrix4x4 world, Vector4 color, TextureSpec? tex, bool unlit, string name)
    {
        if (g.P.Count == 0 || g.I.Count == 0)
            return;
        if (!Matrix4x4.Invert(world, out Matrix4x4 inverse))
        {
            _warnings.Add($"Part '{name}' was left out: its scale makes it flat (a scale of 0 on some axis).");
            return;
        }
        Matrix4x4 normalMatrix = Matrix4x4.Transpose(inverse);

        TextureImage? image = tex != null ? ImageFor(tex, name) : null;
        Batch batch = BatchFor(color, image, unlit);
        int baseIndex = batch.P.Count;
        var p = new Vector3[g.P.Count];
        var nrm = new Vector3[g.P.Count];
        var uv = new Vector2[g.P.Count];
        bool haveUv = g.UV.Count == g.P.Count;
        for (int i = 0; i < g.P.Count; i++)
        {
            p[i] = Vector3.Transform(g.P[i], world);
            Vector3 t = Vector3.TransformNormal(g.N[i], normalMatrix);
            nrm[i] = t.LengthSquared() > 1e-18f ? Vector3.Normalize(t) : Vector3.UnitY;
            _min = Vector3.Min(_min, p[i]);
            _max = Vector3.Max(_max, p[i]);
            if (tex != null)
                uv[i] = tex.World ? WorldUv(p[i], nrm[i], tex) : TextureUv(haveUv ? g.UV[i] : Vector2.Zero, tex);
            else
                uv[i] = haveUv ? g.UV[i] : Vector2.Zero;
        }
        batch.P.AddRange(p);
        batch.N.AddRange(nrm);
        batch.UV.AddRange(uv);

        for (int t = 0; t + 2 < g.I.Count; t += 3)
        {
            int i0 = g.I[t], i1 = g.I[t + 1], i2 = g.I[t + 2];
            Vector3 face = Vector3.Cross(p[i1] - p[i0], p[i2] - p[i0]);
            if (face.LengthSquared() < 1e-14f)
                continue;                                    // a sliver with no area
            if (Vector3.Dot(face, nrm[i0] + nrm[i1] + nrm[i2]) < 0f)
                (i1, i2) = (i2, i1);                         // counter clockwise seen from the side the normals point to (glTF's front)
            batch.I.AddRange([baseIndex + i0, baseIndex + i1, baseIndex + i2]);

            // upward facing area by height: where things can be put down
            float len = face.Length();
            if (face.Y / len > 0.97f && color.W > 0.5f)
            {
                float y = (p[i0].Y + p[i1].Y + p[i2].Y) / 3f;
                long key = (long)MathF.Round(y * 1000f);
                _upFacing[key] = _upFacing.GetValueOrDefault(key) + len * 0.5f;
            }

            if (++_triangles > MaxTriangles)
                throw new ModelSpecException($"The model has more than {MaxTriangles:N0} triangles. Use fewer \"segments\", fewer copies or simpler parts.");
        }
    }

    private Batch BatchFor(Vector4 color, TextureImage? image, bool unlit)
    {
        uint r = (uint)Math.Clamp((int)MathF.Round(color.X * 255f), 0, 255);
        uint gr = (uint)Math.Clamp((int)MathF.Round(color.Y * 255f), 0, 255);
        uint b = (uint)Math.Clamp((int)MathF.Round(color.Z * 255f), 0, 255);
        uint a = (uint)Math.Clamp((int)MathF.Round(color.W * 255f), 0, 255);
        string key = ((r << 24) | (gr << 16) | (b << 8) | a).ToString("X8", CultureInfo.InvariantCulture) + "|" + (image?.Key ?? string.Empty) + "|" + (unlit ? "u" : "l");
        if (!_batches.TryGetValue(key, out Batch? batch))
        {
            batch = new Batch { Color = new Vector4(r / 255f, gr / 255f, b / 255f, a / 255f), Image = image, Unlit = unlit };
            _batches[key] = batch;
        }
        return batch;
    }

    private byte[] WriteGlb(string name)
    {
        var bin = new MemoryStream();
        var bufferViews = new JArray();
        var accessors = new JArray();
        var primitives = new JArray();
        var materials = new JArray();
        var images = new JArray();
        var textures = new JArray();
        bool anyUnlit = false;

        int materialIndex = 0;
        foreach (Batch batch in _batches.Values.Where(b => b.I.Count > 0))
        {
            Vector3 min = new(float.MaxValue), max = new(float.MinValue);
            foreach (Vector3 v in batch.P)
            {
                min = Vector3.Min(min, v);
                max = Vector3.Max(max, v);
            }

            int posView = AddView(bin, bufferViews, batch.P.SelectMany(v => new[] { v.X, v.Y, v.Z }).ToArray(), 34962);
            int nrmView = AddView(bin, bufferViews, batch.N.SelectMany(v => new[] { v.X, v.Y, v.Z }).ToArray(), 34962);
            int uvView = AddView(bin, bufferViews, batch.UV.SelectMany(v => new[] { v.X, v.Y }).ToArray(), 34962);
            int idxView = AddIndexView(bin, bufferViews, batch.I);

            int posAcc = accessors.Count;
            accessors.Add(new JObject
            {
                ["bufferView"] = posView, ["componentType"] = 5126, ["count"] = batch.P.Count, ["type"] = "VEC3",
                ["min"] = new JArray(min.X, min.Y, min.Z), ["max"] = new JArray(max.X, max.Y, max.Z),
            });
            accessors.Add(new JObject { ["bufferView"] = nrmView, ["componentType"] = 5126, ["count"] = batch.N.Count, ["type"] = "VEC3" });
            accessors.Add(new JObject { ["bufferView"] = uvView, ["componentType"] = 5126, ["count"] = batch.UV.Count, ["type"] = "VEC2" });
            accessors.Add(new JObject { ["bufferView"] = idxView, ["componentType"] = 5125, ["count"] = batch.I.Count, ["type"] = "SCALAR" });

            string materialName = "mat_" + ((int)MathF.Round(batch.Color.X * 255f)).ToString("X2", CultureInfo.InvariantCulture)
                + ((int)MathF.Round(batch.Color.Y * 255f)).ToString("X2", CultureInfo.InvariantCulture)
                + ((int)MathF.Round(batch.Color.Z * 255f)).ToString("X2", CultureInfo.InvariantCulture)
                + (batch.Image != null ? "_tex" : string.Empty);
            var pbr = new JObject
            {
                ["baseColorFactor"] = new JArray(batch.Color.X, batch.Color.Y, batch.Color.Z, batch.Color.W),
                ["metallicFactor"] = 0.0,
                ["roughnessFactor"] = 0.6,
            };

            if (batch.Image != null)
            {
                TextureImage img = batch.Image;
                if (img.GltfIndex < 0)
                {
                    byte[] png = Png.EncodeRgba(img.Rgba, img.Width, img.Height);
                    int offset = (int)bin.Position;
                    bin.Write(png, 0, png.Length);
                    while (bin.Position % 4 != 0)
                        bin.WriteByte(0);
                    bufferViews.Add(new JObject { ["buffer"] = 0, ["byteOffset"] = offset, ["byteLength"] = png.Length });
                    images.Add(new JObject { ["bufferView"] = bufferViews.Count - 1, ["mimeType"] = "image/png" });
                    textures.Add(new JObject { ["sampler"] = 0, ["source"] = images.Count - 1 });
                    img.GltfIndex = textures.Count - 1;
                }
                pbr["baseColorTexture"] = new JObject { ["index"] = img.GltfIndex, ["texCoord"] = 0 };
            }

            var material = new JObject { ["name"] = materialName, ["pbrMetallicRoughness"] = pbr, ["doubleSided"] = true };
            if (batch.Color.W < 0.999f)
                material["alphaMode"] = "BLEND";
            else if (batch.Image is { HasAlpha: true })
                material["alphaMode"] = "MASK";
            if (batch.Unlit)
            {
                material["extensions"] = new JObject { ["KHR_materials_unlit"] = new JObject() };
                anyUnlit = true;
            }
            materials.Add(material);

            primitives.Add(new JObject
            {
                ["attributes"] = new JObject { ["POSITION"] = posAcc, ["NORMAL"] = posAcc + 1, ["TEXCOORD_0"] = posAcc + 2 },
                ["indices"] = posAcc + 3,
                ["material"] = materialIndex++,
                ["mode"] = 4,
            });
        }

        byte[] binBytes = bin.ToArray();
        var root = new JObject
        {
            ["asset"] = new JObject { ["version"] = "2.0", ["generator"] = "SparkyEdit MCP model builder" },
            ["scene"] = 0,
            ["scenes"] = new JArray(new JObject { ["nodes"] = new JArray(0) }),
            ["nodes"] = new JArray(new JObject { ["mesh"] = 0, ["name"] = name }),
            ["meshes"] = new JArray(new JObject { ["name"] = name, ["primitives"] = primitives }),
            ["materials"] = materials,
            ["accessors"] = accessors,
            ["bufferViews"] = bufferViews,
            ["buffers"] = new JArray(new JObject { ["byteLength"] = binBytes.Length }),
        };
        if (images.Count > 0)
        {
            root["images"] = images;
            root["samplers"] = new JArray(new JObject { ["magFilter"] = 9729, ["minFilter"] = 9987, ["wrapS"] = 10497, ["wrapT"] = 10497 });
            root["textures"] = textures;
        }
        if (anyUnlit)
            root["extensionsUsed"] = new JArray("KHR_materials_unlit");

        byte[] json = Encoding.UTF8.GetBytes(root.ToString(Newtonsoft.Json.Formatting.None));
        int jsonPadded = (json.Length + 3) & ~3;
        int binPadded = (binBytes.Length + 3) & ~3;
        int total = 12 + 8 + jsonPadded + 8 + binPadded;

        using var ms = new MemoryStream(total);
        using var w = new BinaryWriter(ms);
        w.Write(0x46546C67u);   // "glTF"
        w.Write(2u);
        w.Write((uint)total);
        w.Write((uint)jsonPadded);
        w.Write(0x4E4F534Au);   // "JSON"
        w.Write(json);
        for (int i = json.Length; i < jsonPadded; i++)
            w.Write((byte)0x20);
        w.Write((uint)binPadded);
        w.Write(0x004E4942u);   // "BIN"
        w.Write(binBytes);
        for (int i = binBytes.Length; i < binPadded; i++)
            w.Write((byte)0);
        w.Flush();
        return ms.ToArray();
    }

    private static int AddView(MemoryStream bin, JArray views, float[] data, int target)
    {
        int offset = (int)bin.Position;
        var bytes = new byte[data.Length * 4];
        Buffer.BlockCopy(data, 0, bytes, 0, bytes.Length);
        bin.Write(bytes, 0, bytes.Length);
        views.Add(new JObject { ["buffer"] = 0, ["byteOffset"] = offset, ["byteLength"] = bytes.Length, ["target"] = target });
        return views.Count - 1;
    }

    private static int AddIndexView(MemoryStream bin, JArray views, List<int> indices)
    {
        int offset = (int)bin.Position;
        var bytes = new byte[indices.Count * 4];
        Buffer.BlockCopy(indices.ToArray(), 0, bytes, 0, bytes.Length);
        bin.Write(bytes, 0, bytes.Length);
        views.Add(new JObject { ["buffer"] = 0, ["byteOffset"] = offset, ["byteLength"] = bytes.Length, ["target"] = 34963 });
        return views.Count - 1;
    }

    // ------------------------------------------------------------------ reading the spec

    private static float Get(Vector3 v, int i) => i == 0 ? v.X : i == 1 ? v.Y : v.Z;

    private static Vector3 With(Vector3 v, int i, float f) => i == 0 ? new Vector3(f, v.Y, v.Z) : i == 1 ? new Vector3(v.X, f, v.Z) : new Vector3(v.X, v.Y, f);

    private static string? Str(JToken? t) => t?.Type == JTokenType.String ? (string?)t : null;

    private static float Num(JToken? t, float fallback)
    {
        if (t == null)
            return fallback;
        if (t.Type is JTokenType.Integer or JTokenType.Float)
            return (float)t;
        if (t.Type == JTokenType.String && float.TryParse((string?)t, NumberStyles.Float, CultureInfo.InvariantCulture, out float f))
            return f;
        return fallback;
    }

    private static bool Bool(JToken? t, bool fallback)
    {
        if (t == null)
            return fallback;
        if (t.Type == JTokenType.Boolean)
            return (bool)t;
        if (t.Type == JTokenType.String && bool.TryParse((string?)t, out bool b))
            return b;
        return fallback;
    }

    private Vector3 Vec3(JToken? t, Vector3 fallback, string field)
    {
        if (t == null)
            return fallback;
        if (t.Type is JTokenType.Integer or JTokenType.Float)
            return new Vector3((float)t);
        if (t is JArray { Count: 3 } a)
            return new Vector3(Num(a[0], 0f), Num(a[1], 0f), Num(a[2], 0f));
        throw new ModelSpecException($"Part '{_ctx}': \"{field}\" has to be [x, y, z]{(field == "scale" || field == "size" ? " (or one number for all three)" : string.Empty)}.");
    }

    private Vector2 Vec2(JToken? t, Vector2 fallback, string field)
    {
        if (t == null)
            return fallback;
        if (t.Type is JTokenType.Integer or JTokenType.Float)
            return new Vector2((float)t);
        if (t is JArray { Count: 2 } a)
            return new Vector2(Num(a[0], 0f), Num(a[1], 0f));
        throw new ModelSpecException($"Part '{_ctx}': \"{field}\" has to be [x, z] (or one number for both).");
    }

    private static readonly Dictionary<string, string> ColorNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["white"] = "FFFFFF", ["black"] = "000000", ["red"] = "E02020", ["green"] = "30B030", ["blue"] = "2860E0", ["yellow"] = "F0D020", ["orange"] = "F08020",
        ["purple"] = "8040C0", ["pink"] = "F070B0", ["gray"] = "808080", ["grey"] = "808080", ["silver"] = "C0C0C8", ["brown"] = "7A4A28", ["cyan"] = "20C8E0",
        ["magenta"] = "E020C0", ["gold"] = "D4AF37", ["beige"] = "E8DCC0", ["navy"] = "1A2A60", ["teal"] = "208080", ["lime"] = "80E020",
    };

    private static Vector4 ParseColor(JToken t, string name)
    {
        if (t is JArray a && a.Count is 3 or 4)
        {
            float[] v = a.Select(x => Num(x, 0f)).ToArray();
            bool bytes = v.Any(x => x > 1.0001f);
            float k = bytes ? 1f / 255f : 1f;
            return new Vector4(Math.Clamp(v[0] * k, 0f, 1f), Math.Clamp(v[1] * k, 0f, 1f), Math.Clamp(v[2] * k, 0f, 1f), v.Length > 3 ? Math.Clamp(v[3] * k, 0f, 1f) : 1f);
        }

        string? s = Str(t)?.Trim();
        if (s != null)
        {
            if (ColorNames.TryGetValue(s, out string? named))
                s = named;
            s = s.TrimStart('#');
            if (s.Length == 3)
                s = string.Concat(s.Select(ch => new string(ch, 2)));
            if ((s.Length == 6 || s.Length == 8) && uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgba))
            {
                float alpha = 1f;
                if (s.Length == 8)
                {
                    alpha = (rgba & 0xFF) / 255f;
                    rgba >>= 8;
                }
                return new Vector4(((rgba >> 16) & 0xFF) / 255f, ((rgba >> 8) & 0xFF) / 255f, (rgba & 0xFF) / 255f, alpha);
            }
        }

        throw new ModelSpecException($"Part '{name}': the colour {t.ToString(Newtonsoft.Json.Formatting.None)} is not understood. Use \"#RRGGBB\", \"#RRGGBBAA\", [r, g, b] or a name like \"red\".");
    }
}
