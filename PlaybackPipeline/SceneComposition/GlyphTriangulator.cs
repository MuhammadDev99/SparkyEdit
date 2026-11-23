namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using System;
using System.Collections.Generic;

/// <summary>
/// Fills the outline of a glyph with triangles (the back face of 3D text). The outlines come from the font as closed rings; rings inside rings are holes (the counter of an "O"),
/// found by nesting depth (even = solid, odd = hole), so it does not matter which way the font winds its contours. Each hole is joined to its outline by a bridge to the nearest vertex
/// that can see it, and the one ring that results is cut into triangles by ear clipping. Glyphs have a few hundred points, so the simple O(n^2) version is far fast enough, and the
/// result is cached per glyph (see <c>TextRasterizer.GlyphShapeOf</c>). Coordinates are Y UP. Checked against 298 glyphs of three fonts (area of the triangles = area of the shape).
/// </summary>
internal static class GlyphTriangulator
{
    internal readonly record struct P(double X, double Y);

    /// <summary>The result: <see cref="Vertices"/> / <see cref="Triangles"/> (counter clockwise, three indices each) for the face, and <see cref="Rings"/> for the side walls: solid rings counter clockwise, holes clockwise.</summary>
    internal sealed class Result
    {
        public readonly List<P> Vertices = [];
        public readonly List<int> Triangles = [];
        public readonly List<P[]> Rings = [];
    }

    public static Result Triangulate(IReadOnlyList<P[]> contours)
    {
        var result = new Result();
        var rings = new List<P[]>();
        foreach (P[] c in contours)
        {
            if (c.Length >= 3 && Math.Abs(Area2(c)) > 1e-9)
                rings.Add(c);
        }

        int[] depth = new int[rings.Count];
        for (int i = 0; i < rings.Count; i++)
        {
            for (int j = 0; j < rings.Count; j++)
            {
                if (j != i && Inside(rings[i][0], rings[j]))
                    depth[i]++;
            }
        }

        for (int i = 0; i < rings.Count; i++)
        {
            bool hole = depth[i] % 2 == 1;
            P[] oriented = (Area2(rings[i]) > 0) != hole ? rings[i] : Reversed(rings[i]); // solid: counter clockwise, hole: clockwise
            result.Rings.Add(oriented);
            if (hole)
                continue;

            var holes = new List<P[]>();
            for (int j = 0; j < rings.Count; j++)
            {
                if (depth[j] == depth[i] + 1 && Inside(rings[j][0], rings[i]))
                    holes.Add(Area2(rings[j]) < 0 ? rings[j] : Reversed(rings[j]));
            }
            holes.Sort((a, b) => MaxX(b).CompareTo(MaxX(a))); // the rightmost hole first, so a bridge never crosses one still to come

            var ring = new List<P>(oriented);
            var used = new HashSet<P>();
            foreach (P[] h in holes)
                ring = Bridge(ring, h, used);

            int baseIndex = result.Vertices.Count;
            result.Vertices.AddRange(ring);
            EarClip(ring, baseIndex, result.Triangles);
        }
        return result;
    }

    private static double MaxX(P[] ring)
    {
        double m = double.NegativeInfinity;
        foreach (P p in ring)
            m = Math.Max(m, p.X);
        return m;
    }

    private static P[] Reversed(P[] ring)
    {
        P[] r = new P[ring.Length];
        for (int i = 0; i < ring.Length; i++)
            r[i] = ring[ring.Length - 1 - i];
        return r;
    }

    /// <summary>Twice the signed area (Y up): positive = counter clockwise.</summary>
    private static double Area2(IReadOnlyList<P> p)
    {
        double s = 0;
        for (int i = 0; i < p.Count; i++)
        {
            P a = p[i], b = p[(i + 1) % p.Count];
            s += (a.X * b.Y) - (b.X * a.Y);
        }
        return s;
    }

    private static double Cross(P o, P a, P b) => ((a.X - o.X) * (b.Y - o.Y)) - ((a.Y - o.Y) * (b.X - o.X));

    /// <summary>Even odd point in ring test.</summary>
    private static bool Inside(P pt, IReadOnlyList<P> poly)
    {
        bool inside = false;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
        {
            P a = poly[i], b = poly[j];
            if ((a.Y > pt.Y) != (b.Y > pt.Y) && pt.X < ((b.X - a.X) * (pt.Y - a.Y) / (b.Y - a.Y)) + a.X)
                inside = !inside;
        }
        return inside;
    }

    private static int Orient(P p, P q, P r)
    {
        double v = Cross(p, q, r);
        return Math.Abs(v) < 1e-9 ? 0 : (v > 0 ? 1 : -1);
    }

    private static bool SegmentsCross(P a, P b, P c, P d) => Orient(a, b, c) != Orient(a, b, d) && Orient(c, d, a) != Orient(c, d, b);

    /// <summary>Joins <paramref name="hole"/> (clockwise) into <paramref name="outer"/> (counter clockwise) by a zero width bridge from the hole's rightmost vertex to the nearest vertex of the ring it can see.</summary>
    private static List<P> Bridge(List<P> outer, P[] hole, HashSet<P> used)
    {
        int hi = 0;
        for (int i = 1; i < hole.Length; i++)
        {
            if (hole[i].X > hole[hi].X || (hole[i].X == hole[hi].X && hole[i].Y < hole[hi].Y))
                hi = i;
        }
        P h = hole[hi];

        var order = new List<int>(outer.Count);
        for (int i = 0; i < outer.Count; i++)
            order.Add(i);
        order.Sort((a, b) =>
        {
            double da = ((outer[a].X - h.X) * (outer[a].X - h.X)) + ((outer[a].Y - h.Y) * (outer[a].Y - h.Y));
            double db = ((outer[b].X - h.X) * (outer[b].X - h.X)) + ((outer[b].Y - h.Y) * (outer[b].Y - h.Y));
            int c = da.CompareTo(db);
            return c != 0 ? c : a.CompareTo(b);
        });

        bool Blocked(P v)
        {
            for (int pass = 0; pass < 2; pass++)
            {
                IReadOnlyList<P> ring = pass == 0 ? outer : hole;
                for (int i = 0; i < ring.Count; i++)
                {
                    P p = ring[i], q = ring[(i + 1) % ring.Count];
                    if (p == v || q == v || p == h || q == h)
                        continue;
                    if (SegmentsCross(h, v, p, q))
                        return true;
                }
            }
            return !Inside(new P((h.X + v.X) / 2, (h.Y + v.Y) / 2), outer); // the bridge has to run inside the solid
        }

        int vi = -1;
        foreach (int i in order) // a vertex that already carries a bridge is the last resort: three bridges meeting in one point cannot be clipped
        {
            if (!used.Contains(outer[i]) && !Blocked(outer[i]))
            {
                vi = i;
                break;
            }
        }
        if (vi < 0)
        {
            foreach (int i in order)
            {
                if (!Blocked(outer[i]))
                {
                    vi = i;
                    break;
                }
            }
        }
        if (vi < 0)
            vi = order[0];
        used.Add(outer[vi]);

        var merged = new List<P>(outer.Count + hole.Length + 2);
        for (int i = 0; i <= vi; i++)
            merged.Add(outer[i]);
        for (int k = 0; k < hole.Length; k++)
            merged.Add(hole[(hi + k) % hole.Length]);
        merged.Add(h);
        merged.Add(outer[vi]);
        for (int i = vi + 1; i < outer.Count; i++)
            merged.Add(outer[i]);
        return merged;
    }

    /// <summary>Cuts one counter clockwise ring (it may touch itself along bridges) into triangles; the indices are offset by <paramref name="baseIndex"/>.</summary>
    private static void EarClip(List<P> ring, int baseIndex, List<int> triangles)
    {
        int n = ring.Count;
        var idx = new List<int>(n);
        for (int i = 0; i < n; i++)
            idx.Add(i);

        bool strict = false; // second chance: points that lie exactly ON the edge of a candidate ear do not block it
        long guard = 0, limit = 4L * n * n;
        while (idx.Count > 3 && guard++ < limit)
        {
            bool clipped = false;
            int m = idx.Count;
            double eps = strict ? 1e-9 : -1e-12;
            for (int k = 0; k < m && !clipped; k++)
            {
                int ia = idx[(k + m - 1) % m], ib = idx[k], ic = idx[(k + 1) % m];
                P a = ring[ia], b = ring[ib], c = ring[ic];
                if (Cross(a, b, c) <= 1e-12)
                    continue;

                bool ok = true;
                for (int q = 0; q < m; q++)
                {
                    int j = idx[q];
                    if (j == ia || j == ib || j == ic)
                        continue;
                    P p = ring[j];
                    if (p == a || p == b || p == c)
                        continue;
                    if (Cross(a, b, p) >= eps && Cross(b, c, p) >= eps && Cross(c, a, p) >= eps)
                    {
                        ok = false;
                        break;
                    }
                }
                if (!ok)
                    continue;

                triangles.Add(baseIndex + ia);
                triangles.Add(baseIndex + ib);
                triangles.Add(baseIndex + ic);
                idx.RemoveAt(k);
                clipped = true;
                strict = false;
            }

            if (clipped)
                continue;
            if (!strict)
            {
                strict = true;
                continue;
            }

            // Nothing can be clipped (a sliver): drop the flattest vertex so the loop always ends
            int best = 0;
            double bestArea = double.MaxValue;
            for (int k = 0; k < idx.Count; k++)
            {
                double area = Math.Abs(Cross(ring[idx[(k + idx.Count - 1) % idx.Count]], ring[idx[k]], ring[idx[(k + 1) % idx.Count]]));
                if (area < bestArea)
                {
                    bestArea = area;
                    best = k;
                }
            }
            idx.RemoveAt(best);
            strict = false;
        }

        if (idx.Count == 3 && Cross(ring[idx[0]], ring[idx[1]], ring[idx[2]]) > 1e-12)
        {
            triangles.Add(baseIndex + idx[0]);
            triangles.Add(baseIndex + idx[1]);
            triangles.Add(baseIndex + idx[2]);
        }
    }
}
