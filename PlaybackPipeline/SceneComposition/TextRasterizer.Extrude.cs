namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using SkiaSharp;
using SparkyEdit.AssetPanel;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;
using P = GlyphTriangulator.P;

/// <summary>
/// 3D text: the letters as a real solid. <see cref="GetSolid"/> turns the outlines of the glyphs (the very ones the layout places, so the solid sits exactly behind the flat letters) into a
/// triangle mesh: side walls with smooth normals along curves and hard edges at corners, and a back face. The front face is the text layer itself (it keeps its outline, spans and colours),
/// so the mesh stays 0 .. -depth behind it and never fights it for the same pixels. The renderer draws the mesh like an imported model (lit, depth tested, casting shadows) with the layer's own
/// world matrix, so the text can be turned, moved, lit and seen through the camera like any 3D object. Vertices are in logical canvas pixels, centred on the layer, Y up, Z toward the viewer
/// (depth goes to negative Z); <c>RenderLayer.TextWorld</c> moves them into the world.
/// </summary>
public static partial class TextRasterizer
{
    private const int CurveSteps = 8;
    private const float SmoothAngleDot = 0.8f; // walls whose normals differ by less than about 37 degrees are shaded as one curved surface

    private readonly record struct ShapeKey(int TypefaceId, int PxTenths, int OutlineTenths, ushort GlyphId);

    /// <summary>A glyph outline, triangulated once (per font, size and glyph) and then only moved around.</summary>
    private sealed class GlyphShape
    {
        public required GlyphTriangulator.Result Tri { get; init; }
        public float CenterX, CenterY;
    }

    private static readonly ConcurrentDictionary<ShapeKey, GlyphShape?> s_shapes = new();
    private static readonly ConcurrentDictionary<string, TextSolid?> s_solids = new(StringComparer.Ordinal);

    /// <summary>
    /// The solid of a text (null while it has no depth, or nothing to extrude). It does NOT depend on the letter animation: the same object comes back for every frame of it, so the
    /// renderer uploads it ONCE and a letter animation only moves / fades the parts (see <see cref="TextSolid"/>). Cached by what changes the geometry (text, font, size, outline, depth).
    /// </summary>
    public static TextSolid? GetSolid(TextAsset asset)
    {
        if (asset == null || !(asset.ExtrudeDepth > 0.0))
            return null;

        var inv = System.Globalization.CultureInfo.InvariantCulture;
        string key = asset.MaskKey + "|X" + asset.ExtrudeDepth.ToString("R", inv) + ":" + asset.ExtrudeColor.ToString("X8");
        if (s_solids.TryGetValue(key, out TextSolid? known))
            return known;

        TextSolid? built = BuildSolid(asset);
        if (s_solids.Count > 512) // a cleared cache makes new TextSolid objects, and every one of them is uploaded to the GPU again
            s_solids.Clear();
        s_solids[key] = built;
        return built;
    }

    private static GlyphShape? GlyphShapeOf(ShapedGlyph glyph, float px, float outline)
    {
        var key = new ShapeKey(glyph.TypefaceId, (int)Math.Round(px * 10f), (int)Math.Round(outline * 10f), glyph.GlyphId);
        if (s_shapes.TryGetValue(key, out GlyphShape? known))
            return known;

        GlyphShape? shape = null;
        try
        {
            using var font = new SKFont(TextShaping.TypefaceOf(glyph.TypefaceId), px) { Edging = SKFontEdging.Antialias, Subpixel = true };
            using SKPath? path = font.GetGlyphPath(glyph.GlyphId);
            if (path != null && !path.IsEmpty)
            {
                // With an outline the solid is the glyph grown by the outline width (the stroke is centred on the glyph path, so it reaches `outline` pixels past it).
                // The walls then start at the outer edge of the outline instead of hiding behind it.
                SKPath silhouette = path;
                SKPath? grown = null;
                if (outline > 0f)
                {
                    using var stroker = new SKPaint { Style = SKPaintStyle.Stroke, StrokeWidth = outline * 2f, StrokeJoin = SKStrokeJoin.Round, StrokeCap = SKStrokeCap.Round };
                    using SKPath ring = new();
                    stroker.GetFillPath(path, ring);
                    grown = ring.Op(path, SKPathOp.Union); // null when the boolean op fails: the plain glyph is used then
                    if (grown != null)
                        silhouette = grown;
                }
                GlyphTriangulator.Result tri = GlyphTriangulator.Triangulate(Flatten(silhouette));
                grown?.Dispose();
                if (tri.Triangles.Count > 0)
                {
                    double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
                    foreach (P p in tri.Vertices)
                    {
                        minX = Math.Min(minX, p.X);
                        maxX = Math.Max(maxX, p.X);
                        minY = Math.Min(minY, p.Y);
                        maxY = Math.Max(maxY, p.Y);
                    }
                    shape = new GlyphShape { Tri = tri, CenterX = (float)((minX + maxX) / 2), CenterY = (float)((minY + maxY) / 2) };
                }
            }
        }
        catch (Exception)
        {
            shape = null; // a glyph that cannot be outlined simply has no solid
        }

        if (s_shapes.Count > 4096)
            s_shapes.Clear();
        s_shapes[key] = shape;
        return shape;
    }

    /// <summary>The outline of a glyph as closed polygons (curves cut into short lines), Y up.</summary>
    private static List<P[]> Flatten(SKPath path)
    {
        var contours = new List<P[]>();
        var cur = new List<P>();

        void Finish()
        {
            var clean = new List<P>(cur.Count);
            foreach (P p in cur)
            {
                if (clean.Count == 0 || clean[^1] != p)
                    clean.Add(p);
            }
            if (clean.Count > 1 && clean[0] == clean[^1])
                clean.RemoveAt(clean.Count - 1);
            if (clean.Count >= 3)
                contours.Add(clean.ToArray());
            cur.Clear();
        }

        static P Up(SKPoint p) => new(p.X, -p.Y);

        using SKPath.RawIterator it = path.CreateRawIterator();
        var pts = new SKPoint[4];
        SKPathVerb verb;
        while ((verb = it.Next(pts)) != SKPathVerb.Done)
        {
            switch (verb)
            {
                case SKPathVerb.Move:
                    Finish();
                    cur.Add(Up(pts[0]));
                    break;
                case SKPathVerb.Line:
                    cur.Add(Up(pts[1]));
                    break;
                case SKPathVerb.Quad:
                    for (int s = 1; s <= CurveSteps; s++)
                    {
                        float t = s / (float)CurveSteps, u = 1f - t;
                        cur.Add(Up(new SKPoint((u * u * pts[0].X) + (2 * u * t * pts[1].X) + (t * t * pts[2].X), (u * u * pts[0].Y) + (2 * u * t * pts[1].Y) + (t * t * pts[2].Y))));
                    }
                    break;
                case SKPathVerb.Conic:
                {
                    float w = it.ConicWeight();
                    for (int s = 1; s <= CurveSteps; s++)
                    {
                        float t = s / (float)CurveSteps, u = 1f - t;
                        float b0 = u * u, b1 = 2 * u * t * w, b2 = t * t, d = b0 + b1 + b2;
                        cur.Add(Up(new SKPoint(((b0 * pts[0].X) + (b1 * pts[1].X) + (b2 * pts[2].X)) / d, ((b0 * pts[0].Y) + (b1 * pts[1].Y) + (b2 * pts[2].Y)) / d)));
                    }
                    break;
                }
                case SKPathVerb.Cubic:
                    for (int s = 1; s <= CurveSteps; s++)
                    {
                        float t = s / (float)CurveSteps, u = 1f - t;
                        float b0 = u * u * u, b1 = 3 * u * u * t, b2 = 3 * u * t * t, b3 = t * t * t;
                        cur.Add(Up(new SKPoint((b0 * pts[0].X) + (b1 * pts[1].X) + (b2 * pts[2].X) + (b3 * pts[3].X), (b0 * pts[0].Y) + (b1 * pts[1].Y) + (b2 * pts[2].Y) + (b3 * pts[3].Y))));
                    }
                    break;
                case SKPathVerb.Close:
                    Finish();
                    break;
            }
        }
        Finish();
        return contours;
    }

    private static TextSolid? BuildSolid(TextAsset asset)
    {
        LayoutMetrics m = MeasureText(asset);
        int logicalW = Math.Max(1, m.W / Supersample), logicalH = Math.Max(1, m.H / Supersample);
        float kx = logicalW / (float)m.W, ky = logicalH / (float)m.H; // supersampled layout pixels -> the layer's logical pixels (exactly what its quad spans)
        float depth = (float)Math.Clamp(asset.ExtrudeDepth, 0.0, 500.0);
        Look baseLook = BaseLook(asset);

        // The glyphs exactly as BuildLayoutCore places them (same origin, same reading order for the letter animation)
        var glyphs = new List<(ShapedGlyph Glyph, float Ox, float Oy, float Px, float Outline, int Place)>();
        int placeBase = 0;
        for (int i = 0; i < m.Lines.Length; i++)
        {
            if (m.Lines[i].Length == 0)
                continue;

            float startX = LineStartX(asset, m.RefX, m.Width[i]);
            float baseline = m.Pad + m.Top[i] + m.Ascent[i];
            ShapedLine shaped = m.Shaped[i];
            int count = shaped.Glyphs.Length;
            for (int gi = 0; gi < count; gi++)
            {
                ShapedGlyph sg = shaped.Glyphs[gi];
                Look look = m.Looks.Length == 0 ? baseLook : m.Looks[Math.Clamp(m.LineStart[i] + sg.Source, 0, m.Looks.Length - 1)];
                glyphs.Add((sg, startX + sg.X, baseline + sg.Y, look.Px, look.Outline, placeBase + (shaped.Rtl ? count - 1 - gi : gi)));
            }
            placeBase += count;
        }

        uint c = asset.ExtrudeColor;
        Vector4 color = new(((c >> 16) & 0xFF) / 255f, ((c >> 8) & 0xFF) / 255f, (c & 0xFF) / 255f, ((c >> 24) & 0xFF) / 255f);

        // ONE part per letter, in the letter's own place (no animation applied): the letter animation moves / fades the parts with a matrix and an opacity at draw time.
        var parts = new List<ModelPart>();
        var capParts = new List<ModelPart>(); // the front cap of every letter (same order as parts), see TextSolid.Caps
        float capZ = Math.Min(0.25f, depth * 0.5f);
        var places = new List<int>();
        var centers = new List<Vector2>();
        var fuse = new List<(GlyphShape Shape, Func<P, Vector2> Map)>();
        foreach ((ShapedGlyph glyph, float ox, float oy, float px, float outline, int place) in glyphs)
        {
            GlyphShape? shape = GlyphShapeOf(glyph, px, outline);
            if (shape == null)
                continue;

            float oxl = ox, oyl = oy;
            Vector2 Map(P q) => new((oxl + (float)q.X - (m.W / 2f)) * kx, ((m.H / 2f) - oyl + (float)q.Y) * ky);
            Func<P, Vector2> mapper = Map;

            var acc = new MeshAcc();
            Emit(acc, shape.Tri, mapper, depth);
            if (!AddPart(parts, acc, color, 1f))
                continue;
            var cap = new MeshAcc();
            EmitCap(cap, shape.Tri, mapper, capZ);
            if (!AddPart(capParts, cap, color, 1f))
            {
                parts.RemoveAt(parts.Count - 1); // keep the two lists in step
                continue;
            }
            places.Add(place);
            centers.Add(Map(new P(shape.CenterX, shape.CenterY)));
            fuse.Add((shape, mapper));
        }
        if (parts.Count == 0)
            return null;

        var solid = new TextSolid
        {
            Glyphs = MakeModel(parts),
            Caps = MakeModel(capParts),
            Places = places.ToArray(),
            Centers = centers.ToArray(),
            Kx = kx,
            Ky = ky,
            PlaceCount = Math.Max(1, placeBase),
            MaxPx = m.MaxPx,
            MaxAscent = m.MaxAscent,
            Words = LetterMotion.WordsOf(asset),
        };

        // Letters overlap (and so do their outlines): one by one, a wall of a letter runs INSIDE the body of the next, its top edge in exactly the plane of that letter's front face, and the two
        // fight where the letters meet (worst up close). Fused into one outline there are no interior walls. The fuse is slow, so it is made in the BACKGROUND; the renderer draws it instead of the
        // letter parts as soon as it is there and the letters stand still.
        if (fuse.Count > 1)
        {
            Task.Run(() =>
            {
                try
                {
                    GlyphTriangulator.Result? merged = MergeShapes(fuse);
                    if (merged == null)
                        return;
                    var acc = new MeshAcc();
                    Emit(acc, merged, static q => new Vector2((float)q.X, (float)q.Y), depth);
                    var fparts = new List<ModelPart>();
                    if (AddPart(fparts, acc, color, 1f))
                        solid.Fused = MakeModel(fparts);
                }
                catch (Exception)
                {
                    // no fused solid: the letters are drawn one by one
                }
            });
        }
        return solid;
    }

    private static ModelData MakeModel(List<ModelPart> parts)
    {
        Vector3 min = new(float.MaxValue), max = new(float.MinValue);
        int vertexTotal = 0, indexTotal = 0;
        foreach (ModelPart part in parts)
        {
            vertexTotal += part.Positions.Length;
            indexTotal += part.Indices.Length;
            foreach (Vector3 q in part.Positions)
            {
                min = Vector3.Min(min, q);
                max = Vector3.Max(max, q);
            }
        }
        Vector3 center = (min + max) * 0.5f;
        float radius = 0f;
        foreach (ModelPart part in parts)
            foreach (Vector3 q in part.Positions)
                radius = Math.Max(radius, Vector3.Distance(q, center));
        return new ModelData { Parts = parts.ToArray(), Min = min, Max = max, Radius = radius, TriangleCount = indexTotal / 3, VertexCount = vertexTotal, Raw = true };
    }

    private sealed class MeshAcc
    {
        public readonly List<Vector3> Positions = [];
        public readonly List<Vector3> Normals = [];
        public readonly List<int> Indices = [];
    }

    private static bool AddPart(List<ModelPart> parts, MeshAcc acc, Vector4 color, float opacity)
    {
        if (acc.Indices.Count < 3)
            return false;
        parts.Add(new ModelPart
        {
            Positions = acc.Positions.ToArray(),
            Normals = acc.Normals.ToArray(),
            Indices = acc.Indices.ToArray(),
            Material = opacity >= 0.999f ? new ModelMaterial { BaseColor = color } : new ModelMaterial { BaseColor = color, SeeThrough = true, Opacity = opacity },
        });
        return true;
    }

    /// <summary>
    /// The front cap of a letter, a hair BEHIND its front face (the text layer): the letter is a closed solid then. Only drawn while a letter fades (see TextSolid.Caps): without it a see-through
    /// letter shows the hollow inside of its walls and its back face.
    /// </summary>
    private static void EmitCap(MeshAcc acc, GlyphTriangulator.Result shapeTri, Func<P, Vector2> map, float z)
    {
        int baseIndex = acc.Positions.Count;
        foreach (P q in shapeTri.Vertices)
        {
            Vector2 v = map(q);
            acc.Positions.Add(new Vector3(v.X, v.Y, -z));
            acc.Normals.Add(Vector3.UnitZ);
        }
        foreach (int index in shapeTri.Triangles)
            acc.Indices.Add(baseIndex + index);
    }

    /// <summary>Back face (at -depth, looking toward -Z) and side walls (0 .. -depth) of one outline set. <paramref name="map"/> takes a point of the shape into the layer's centred logical pixels.</summary>
    private static void Emit(MeshAcc acc, GlyphTriangulator.Result shapeTri, Func<P, Vector2> map, float depth)
    {
        List<Vector3> positions = acc.Positions, normals = acc.Normals;
        List<int> indices = acc.Indices;

        // Back face (looks toward -Z, so the winding is reversed)
        int capBase = positions.Count;
        foreach (P p in shapeTri.Vertices)
        {
            Vector2 v = map(p);
            positions.Add(new Vector3(v.X, v.Y, -depth));
            normals.Add(-Vector3.UnitZ);
        }
        List<int> tri = shapeTri.Triangles;
        for (int t = 0; t + 2 < tri.Count; t += 3)
        {
            indices.Add(capBase + tri[t]);
            indices.Add(capBase + tri[t + 2]);
            indices.Add(capBase + tri[t + 1]);
        }

        // Side walls
        foreach (P[] ring in shapeTri.Rings)
        {
            int n = ring.Length;
            var pts = new Vector2[n];
            for (int k = 0; k < n; k++)
                pts[k] = map(ring[k]);

            var edge = new Vector2[n]; // outward normal of each edge (solid rings run counter clockwise, holes clockwise: it points away from the material either way)
            for (int k = 0; k < n; k++)
            {
                Vector2 d = pts[(k + 1) % n] - pts[k];
                float len = d.Length();
                edge[k] = len > 1e-6f ? new Vector2(d.Y, -d.X) / len : Vector2.Zero;
            }

            for (int k = 0; k < n; k++)
            {
                Vector2 en = edge[k];
                if (en == Vector2.Zero)
                    continue;
                Vector2 prev = edge[(k + n - 1) % n], next = edge[(k + 1) % n];
                Vector2 na = prev != Vector2.Zero && Vector2.Dot(prev, en) > SmoothAngleDot ? Vector2.Normalize(prev + en) : en;
                Vector2 nb = next != Vector2.Zero && Vector2.Dot(next, en) > SmoothAngleDot ? Vector2.Normalize(next + en) : en;

                Vector2 a = pts[k], b = pts[(k + 1) % n];
                int o = positions.Count;
                positions.Add(new Vector3(a, 0f));
                positions.Add(new Vector3(a, -depth));
                positions.Add(new Vector3(b, -depth));
                positions.Add(new Vector3(b, 0f));
                normals.Add(new Vector3(na, 0f));
                normals.Add(new Vector3(na, 0f));
                normals.Add(new Vector3(nb, 0f));
                normals.Add(new Vector3(nb, 0f));
                indices.Add(o);     // a0, a1, b1
                indices.Add(o + 1);
                indices.Add(o + 2);
                indices.Add(o);     // a0, b1, b0
                indices.Add(o + 2);
                indices.Add(o + 3);
            }
        }
    }

    /// <summary>
    /// The outlines of several letters fused into one set of rings (layer pixels, Y up) and triangulated. Null when the boolean operation fails: the caller then builds them one by one.
    /// Fused pairwise in a balanced tree (cheap enough to run for every frame of a letter animation).
    /// </summary>
    private static GlyphTriangulator.Result? MergeShapes(List<(GlyphShape Shape, Func<P, Vector2> Map)> shapes)
    {
        var all = new List<SKPath>();
        try
        {
            var level = new List<SKPath>();
            foreach ((GlyphShape shape, Func<P, Vector2> map) in shapes)
            {
                // Skia's Y runs down, the rings' Y up: the point goes in negated, Flatten() turns it back. Solid rings counter clockwise, holes clockwise: winding fill keeps the holes.
                var one = new SKPath { FillType = SKPathFillType.Winding };
                all.Add(one);
                foreach (P[] ring in shape.Tri.Rings)
                {
                    for (int k = 0; k < ring.Length; k++)
                    {
                        Vector2 v = map(ring[k]);
                        if (k == 0)
                            one.MoveTo(v.X, -v.Y);
                        else
                            one.LineTo(v.X, -v.Y);
                    }
                    one.Close();
                }
                level.Add(one);
            }
            if (level.Count == 0)
                return null;

            while (level.Count > 1)
            {
                var next = new List<SKPath>((level.Count + 1) / 2);
                for (int i = 0; i < level.Count; i += 2)
                {
                    if (i + 1 >= level.Count)
                    {
                        next.Add(level[i]);
                        continue;
                    }
                    SKPath? u = level[i].Op(level[i + 1], SKPathOp.Union);
                    if (u == null)
                        return null;
                    all.Add(u);
                    next.Add(u);
                }
                level = next;
            }

            GlyphTriangulator.Result result = GlyphTriangulator.Triangulate(Flatten(level[0]));
            return result.Triangles.Count > 0 ? result : null;
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            foreach (SKPath p in all)
                p.Dispose();
        }
    }
}

/// <summary>
/// The solid of a 3D text, built ONCE (see <c>TextRasterizer.GetSolid</c>) and uploaded once. <see cref="Glyphs"/> has one part per letter in the letter's own place; a letter animation is applied
/// by the renderer for every frame as a matrix (<see cref="Centers"/> is the point a letter scales around) and an opacity, so no geometry is built or uploaded while it runs.
/// <see cref="Fused"/> is the same solid with the letters' outlines fused (no walls inside neighbouring letters): made in the background, null until it is ready; the renderer uses it while the letters stand still.
/// </summary>
public sealed class TextSolid
{
    public required ModelData Glyphs { get; init; }

    /// <summary>The front cap of every letter (one part per part of <see cref="Glyphs"/>, same order), a hair behind the text layer. Drawn (depth only) only while the text or a letter fades: it closes the solid, so the see-through letter does not show its hollow inside.</summary>
    public required ModelData Caps { get; init; }

    /// <summary>The reading order place of the letter of each part of <see cref="Glyphs"/> (the index into <c>LetterMotion.Compute</c>).</summary>
    public required int[] Places { get; init; }

    /// <summary>Centre of the letter of each part, in the layer's centred logical pixels (Y up).</summary>
    public required Vector2[] Centers { get; init; }

    /// <summary>Layout pixels -> logical pixels, what a letter's own motion (given in layout pixels) is multiplied with.</summary>
    public required float Kx { get; init; }
    public required float Ky { get; init; }

    // What LetterMotion.Compute needs to give the state of every letter at a given progress
    public required int PlaceCount { get; init; }
    public required float MaxPx { get; init; }
    public required float MaxAscent { get; init; }
    public int[]? Words { get; init; }

    public volatile ModelData? Fused;
}
