namespace SparkyEdit.Mcp.Creator;

using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

/// <summary>Soft shapes and variation: <c>sweep</c> (a tube along a path), the <c>deform</c> field (bend, twist, taper, noise) and <c>jitter</c> for repeats.</summary>
internal sealed partial class ModelBuilder
{
    /// <summary>System.Numerics has no Vector3.CatmullRom (only Vector2 / Vector4 do): the same uniform Catmull-Rom spline per component.</summary>
    private static Vector3 CatmullRom3(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, float t)
    {
        float t2 = t * t, t3 = t2 * t;
        return 0.5f * ((2f * p1) + ((p2 - p0) * t) + ((2f * p0 - 5f * p1 + 4f * p2 - p3) * t2) + ((3f * p1 - p0 - 3f * p2 + p3) * t3));
    }

    private const float Rad = MathF.PI / 180f;

    // ------------------------------------------------------------------ sweep

    /// <summary>
    /// A tube along a 3D path. The path is smoothed (Catmull-Rom), the tube's cross section is carried along without twisting.
    /// "radius" is one number, "radii" one per path point. UVs: U around the tube, V along it.
    /// </summary>
    private Geo Sweep(JObject n, string name, int segments)
    {
        if (n["path"] is not JArray pts || pts.Count < 2)
            throw new ModelSpecException($"Part '{name}': a sweep needs \"path\": [[x,y,z], [x,y,z], ...] (at least 2 points) and \"radius\" (or \"radii\", one per point).");
        if (pts.Count > 2000)
            throw new ModelSpecException($"Part '{name}': a sweep path can have at most 2000 points.");

        var path = new List<Vector3>(pts.Count);
        foreach (JToken t in pts)
        {
            if (t is not JArray { Count: >= 3 } a)
                throw new ModelSpecException($"Part '{name}': every point of a sweep's path is [x, y, z].");
            path.Add(new Vector3(Num(a[0], 0f), Num(a[1], 0f), Num(a[2], 0f)));
        }

        float baseRadius = MathF.Max(1e-5f, Num(n["radius"], 0.05f));
        float[]? radii = null;
        if (n["radii"] is JArray ra)
        {
            if (ra.Count != path.Count)
                throw new ModelSpecException($"Part '{name}': \"radii\" needs one number per path point ({path.Count}), it has {ra.Count}.");
            radii = ra.Select(x => MathF.Max(0f, Num(x, baseRadius))).ToArray();
        }

        bool caps = Bool(n["caps"], true);
        int steps = Math.Clamp((int)MathF.Round(Num(n["steps"], 8f)), 1, 64);
        int around = Math.Clamp(segments, 3, 128);

        // smooth the path
        var pos = new List<Vector3>();
        var rad = new List<float>();
        for (int i = 0; i < path.Count - 1; i++)
        {
            Vector3 p0 = path[Math.Max(i - 1, 0)], p1 = path[i], p2 = path[i + 1], p3 = path[Math.Min(i + 2, path.Count - 1)];
            for (int s = 0; s < steps; s++)
            {
                float t = s / (float)steps;
                pos.Add(CatmullRom3(p0, p1, p2, p3, t));
                rad.Add(radii == null ? baseRadius : radii[i] + (radii[i + 1] - radii[i]) * t);
            }
        }
        pos.Add(path[^1]);
        rad.Add(radii == null ? baseRadius : radii[^1]);

        // drop points that sit on top of each other (they have no direction)
        for (int i = pos.Count - 1; i > 0; i--)
        {
            if (Vector3.DistanceSquared(pos[i], pos[i - 1]) < 1e-10f)
            {
                pos.RemoveAt(i);
                rad.RemoveAt(i);
            }
        }
        if (pos.Count < 2)
            throw new ModelSpecException($"Part '{name}': the sweep's path has no length (all points are in the same place).");

        int m = pos.Count;
        var tangent = new Vector3[m];
        for (int i = 0; i < m; i++)
        {
            Vector3 d = pos[Math.Min(i + 1, m - 1)] - pos[Math.Max(i - 1, 0)];
            tangent[i] = d.LengthSquared() > 1e-14f ? Vector3.Normalize(d) : Vector3.UnitY;
        }

        // carry a normal along the path (parallel transport)
        var normal = new Vector3[m];
        Vector3 helper = MathF.Abs(tangent[0].X) < 0.9f ? Vector3.UnitX : Vector3.UnitY;
        Vector3 first = helper - tangent[0] * Vector3.Dot(helper, tangent[0]);
        normal[0] = Vector3.Normalize(first);
        for (int i = 1; i < m; i++)
        {
            Vector3 prev = normal[i - 1];
            Vector3 projected = prev - tangent[i] * Vector3.Dot(prev, tangent[i]);
            normal[i] = projected.LengthSquared() > 1e-12f ? Vector3.Normalize(projected) : prev;
        }

        float length = 0f;
        var along = new float[m];
        for (int i = 1; i < m; i++)
        {
            length += Vector3.Distance(pos[i], pos[i - 1]);
            along[i] = length;
        }
        float meanRadius = MathF.Max(1e-5f, rad.Average());
        float vScale = Math.Clamp(length / (2f * MathF.PI * meanRadius), 0.05f, 200f);

        var g = new Geo();
        for (int i = 0; i < m; i++)
        {
            Vector3 b = Vector3.Cross(tangent[i], normal[i]);
            for (int k = 0; k <= around; k++)
            {
                float a = 2f * MathF.PI * k / around;
                Vector3 dir = normal[i] * MathF.Cos(a) + b * MathF.Sin(a);
                g.P.Add(pos[i] + dir * rad[i]);
                g.N.Add(dir);
                g.UV.Add(new Vector2(k / (float)around, length > 1e-9f ? along[i] / length * vScale : 0f));
            }
        }
        AddGrid(g, 0, m, around + 1, wrap: false);

        if (caps)
        {
            AddCap(g, pos[0], normal[0], Vector3.Cross(tangent[0], normal[0]), rad[0], -tangent[0], around);
            AddCap(g, pos[m - 1], normal[m - 1], Vector3.Cross(tangent[m - 1], normal[m - 1]), rad[m - 1], tangent[m - 1], around);
        }
        return g;
    }

    private static void AddCap(Geo g, Vector3 center, Vector3 u, Vector3 v, float radius, Vector3 facing, int around)
    {
        if (radius <= 1e-6f)
            return;
        int centerIndex = g.P.Count;
        g.P.Add(center);
        g.N.Add(facing);
        g.UV.Add(new Vector2(0.5f, 0.5f));
        for (int k = 0; k <= around; k++)
        {
            float a = 2f * MathF.PI * k / around;
            float c = MathF.Cos(a), s = MathF.Sin(a);
            g.P.Add(center + (u * c + v * s) * radius);
            g.N.Add(facing);
            g.UV.Add(new Vector2(0.5f + 0.5f * c, 0.5f + 0.5f * s));
        }
        for (int k = 0; k < around; k++)
            g.I.AddRange([centerIndex, centerIndex + 1 + k, centerIndex + 2 + k]);
    }

    // ------------------------------------------------------------------ deform

    /// <summary>
    /// "deform": { "bend": degrees, "bendAxis": "x|y|z", "bendDir": "x|y|z" (optionally "-x"), "twist": degrees, "taper": [a, b], "noise": amount, "noiseScale": s, "seed": n }.
    /// Applied in this order: taper, twist, bend, noise. Bend / twist / taper work along "bendAxis" (default y); taper scales the other two axes (in x, y, z order) from 1 at the
    /// bottom to a / b at the top. Noise pushes every point in a random direction by up to "noise" units (the same for points that share a place, so nothing tears).
    /// New normals come from the shape of the deformation itself, so hard edges stay hard and smooth surfaces stay smooth.
    /// </summary>
    private void ApplyDeform(Geo g, JObject d, string name)
    {
        _ctx = name;
        float bend = Num(d["bend"], 0f);
        float twist = Num(d["twist"], 0f);
        float noiseAmount = Num(d["noise"], 0f);
        float noiseScale = MathF.Max(1e-4f, Num(d["noiseScale"], 3f));
        int seed = (int)MathF.Round(Num(d["seed"], 1f));
        Vector2 taper = Vec2(d["taper"], Vector2.One, "deform.taper");

        string axisText = (Str(d["bendAxis"]) ?? "y").Trim().ToLowerInvariant();
        int axis = axisText == "x" ? 0 : axisText == "z" ? 2 : 1;
        int o1 = axis == 0 ? 1 : 0;
        int o2 = axis == 2 ? 1 : 2;
        if (axis == 1)
        {
            o1 = 0;
            o2 = 2;
        }

        int dirAxis = o1;
        float dirSign = 1f;
        if (Str(d["bendDir"]) is { } dirText && dirText.Trim().Length > 0)
        {
            string dt = dirText.Trim().ToLowerInvariant();
            if (dt.StartsWith('-'))
            {
                dirSign = -1f;
                dt = dt[1..];
            }
            dirAxis = dt == "x" ? 0 : dt == "y" ? 1 : dt == "z" ? 2 : o1;
            if (dirAxis == axis)
                throw new ModelSpecException($"Part '{name}': deform \"bendDir\" cannot be the same axis as \"bendAxis\".");
        }

        bool anything = MathF.Abs(bend) > 1e-4f || MathF.Abs(twist) > 1e-4f || noiseAmount > 1e-9f || MathF.Abs(taper.X - 1f) > 1e-5f || MathF.Abs(taper.Y - 1f) > 1e-5f;
        if (!anything || g.P.Count == 0)
            return;

        Vector3 lo = new(float.MaxValue), hi = new(float.MinValue);
        foreach (Vector3 p in g.P)
        {
            lo = Vector3.Min(lo, p);
            hi = Vector3.Max(hi, p);
        }
        float minA = Get(lo, axis), length = Get(hi, axis) - minA;
        float extent = MathF.Max(1e-6f, MathF.Max(hi.X - lo.X, MathF.Max(hi.Y - lo.Y, hi.Z - lo.Z)));
        if (length < 1e-6f)
            length = extent;                       // a flat sheet in the bend plane: use its biggest extent
        float theta = bend * Rad;
        float radiusOfBend = MathF.Abs(theta) > 1e-5f ? length / theta : 0f;
        float mid = minA + length * 0.5f;

        Vector3 F(Vector3 p)
        {
            float a = Get(p, axis);
            float t = (a - minA) / length;
            Vector3 q = p;

            if (MathF.Abs(taper.X - 1f) > 1e-5f || MathF.Abs(taper.Y - 1f) > 1e-5f)
            {
                q = With(q, o1, Get(q, o1) * (1f + (taper.X - 1f) * t));
                q = With(q, o2, Get(q, o2) * (1f + (taper.Y - 1f) * t));
            }

            if (MathF.Abs(twist) > 1e-4f)
            {
                float ang = twist * Rad * (t - 0.5f);
                float c = MathF.Cos(ang), s = MathF.Sin(ang);
                float a1 = Get(q, o1), a2 = Get(q, o2);
                q = With(q, o1, a1 * c - a2 * s);
                q = With(q, o2, a1 * s + a2 * c);
            }

            if (radiusOfBend != 0f)
            {
                float phi = (a - mid) / radiusOfBend;
                float off = Get(q, dirAxis) * dirSign;
                float alongNew = (radiusOfBend - off) * MathF.Sin(phi);
                float perpNew = radiusOfBend - (radiusOfBend - off) * MathF.Cos(phi);
                q = With(q, axis, mid + alongNew);
                q = With(q, dirAxis, dirSign * perpNew);
            }

            if (noiseAmount > 1e-9f)
            {
                Vector3 s = q * noiseScale;
                q += noiseAmount * new Vector3(Noise3(s.X, s.Y, s.Z, seed), Noise3(s.X + 31.7f, s.Y - 17.3f, s.Z + 5.1f, seed + 101), Noise3(s.X - 9.9f, s.Y + 23.1f, s.Z - 41.7f, seed + 202));
            }
            return q;
        }

        float h = 1e-3f * extent;
        var newPositions = new Vector3[g.P.Count];
        var newNormals = new Vector3[g.P.Count];
        for (int i = 0; i < g.P.Count; i++)
        {
            Vector3 p = g.P[i];
            Vector3 f0 = F(p);
            newPositions[i] = f0;

            // the surface normal follows the inverse transpose of the deformation's Jacobian (measured by finite differences)
            Vector3 jx = (F(p + new Vector3(h, 0, 0)) - f0) / h;
            Vector3 jy = (F(p + new Vector3(0, h, 0)) - f0) / h;
            Vector3 jz = (F(p + new Vector3(0, 0, h)) - f0) / h;
            Vector3 n0 = g.N[i];
            Vector3 yz = Vector3.Cross(jy, jz);
            float det = Vector3.Dot(jx, yz);
            Vector3 nn = n0;
            if (MathF.Abs(det) > 1e-12f)
            {
                Vector3 m = n0.X * yz + n0.Y * Vector3.Cross(jz, jx) + n0.Z * Vector3.Cross(jx, jy);
                if (det < 0f)
                    m = -m;
                if (m.LengthSquared() > 1e-18f)
                    nn = Vector3.Normalize(m);
            }
            newNormals[i] = nn;
        }

        for (int i = 0; i < g.P.Count; i++)
        {
            g.P[i] = newPositions[i];
            g.N[i] = newNormals[i];
        }
    }

    // ------------------------------------------------------------------ jitter

    private static Vector3 JitterVector(JToken? t)
    {
        if (t == null)
            return Vector3.Zero;
        if (t.Type is JTokenType.Integer or JTokenType.Float)
            return new Vector3((float)t);
        if (t is JArray { Count: 3 } a)
            return new Vector3(Num(a[0], 0f), Num(a[1], 0f), Num(a[2], 0f));
        return Vector3.Zero;
    }

    /// <summary>
    /// Random variation of one copy of a repeat: "jitter": { "position": [..] or n, "rotation": [..] or n (degrees), "scale": 0.1 (or [..]), "colorVariation": 0.08, "seed": 7 }.
    /// Every number is the largest amount in either direction. The random numbers are drawn in a fixed order, so the same spec always gives the same result.
    /// </summary>
    private void ApplyJitter(JObject copy, JObject jitter, Random rng)
    {
        float R() => (float)(rng.NextDouble() * 2.0 - 1.0);
        Vector3 rp = new(R(), R(), R());
        Vector3 rr = new(R(), R(), R());
        Vector3 rs = new(R(), R(), R());
        float rc = R();

        Vector3 jp = JitterVector(jitter["position"]);
        Vector3 jr = JitterVector(jitter["rotation"]);
        if (jp != Vector3.Zero)
        {
            Vector3 at = Vec3(copy["position"], Vector3.Zero, "position") + rp * jp;
            copy["position"] = new JArray(at.X, at.Y, at.Z);
        }
        if (jr != Vector3.Zero)
        {
            Vector3 rot = Vec3(copy["rotation"], Vector3.Zero, "rotation") + rr * jr;
            copy["rotation"] = new JArray(rot.X, rot.Y, rot.Z);
        }

        JToken? js = jitter["scale"];
        if (js != null)
        {
            Vector3 factor;
            if (js.Type is JTokenType.Integer or JTokenType.Float)
                factor = new Vector3(1f + rs.X * (float)js);                      // one number: the same factor on every axis
            else
                factor = Vector3.One + rs * JitterVector(js);
            if (factor != Vector3.One)
            {
                Vector3 scale = Vec3(copy["scale"], Vector3.One, "scale") * factor;
                copy["scale"] = new JArray(scale.X, scale.Y, scale.Z);
            }
        }

        float cv = Num(jitter["colorVariation"], 0f);
        if (cv > 0f)
            copy["_tint"] = rc * cv;
    }
}
