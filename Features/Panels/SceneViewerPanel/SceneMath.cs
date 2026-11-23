namespace SparkyEdit.SceneViewerPanel;

using System;
using System.Collections.Generic;
using System.Numerics;

/// <summary>Small maths helpers of the scene viewer. World space: X right, Y up, Z toward the viewer; matrices are System.Numerics (row vectors).</summary>
internal static class SceneMath
{
    public const float Deg2Rad = MathF.PI / 180f;
    public const float Rad2Deg = 180f / MathF.PI;

    /// <summary>
    /// The smallest volume oriented box around a point cloud: three orthonormal axes and the extents (lo / hi) of the points along them.
    /// Search: for a candidate normal, the best box with one face perpendicular to it is exact (rotating calipers over the convex hull of the flattened points);
    /// the normal itself is found by sampling a hemisphere, then a shrinking local search. The three start axes win ties, so an already axis aligned
    /// cloud keeps its axes. Flat clouds (all clips in one plane) get a thin box with the smallest area. Depends only on the points, so rotating the
    /// points together with the frame they are given in never changes the box.
    /// </summary>
    public static (Vector3[] Axes, Vector3 Lo, Vector3 Hi) MinVolumeBox(IReadOnlyList<Vector3> points)
    {
        Vector3 lo0 = new(float.MaxValue), hi0 = new(float.MinValue);
        foreach (Vector3 p in points)
        {
            lo0 = Vector3.Min(lo0, p);
            hi0 = Vector3.Max(hi0, p);
        }
        Vector3[] identity = [Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ];
        if (points.Count < 2)
            return (identity, lo0, hi0);
        float minThick = MathF.Max((hi0 - lo0).Length() * 1e-3f, 1e-6f); // a flat cloud must not score zero for every orientation

        float bestCost = float.MaxValue;
        Vector3 bestN = Vector3.UnitZ;
        float bestAngle = 0f;

        void Try(Vector3 n, bool preferred)
        {
            (float cost, float angle) = BoxForNormal(points, n, minThick);
            if (cost < bestCost * (preferred ? 1f : 0.9999f))
            {
                bestCost = cost;
                bestN = n;
                bestAngle = angle;
            }
        }

        Try(Vector3.UnitZ, true);
        Try(Vector3.UnitX, false);
        Try(Vector3.UnitY, false);
        const int samples = 240;
        for (int i = 0; i < samples; i++) // Fibonacci hemisphere (a normal and its opposite give the same box)
        {
            float z = (i + 0.5f) / samples, r = MathF.Sqrt(MathF.Max(0f, 1f - z * z)), a = i * 2.3999632f;
            Try(new Vector3(r * MathF.Cos(a), r * MathF.Sin(a), z), false);
        }
        // The best box has a face flush with a face of the convex hull, so the planes through every three points are the exact candidates (few points: all of them)
        if (points.Count <= 24)
        {
            for (int i = 0; i < points.Count; i++)
            for (int j = i + 1; j < points.Count; j++)
            for (int k = j + 1; k < points.Count; k++)
            {
                Vector3 c = Vector3.Cross(points[j] - points[i], points[k] - points[i]);
                if (c.LengthSquared() > 1e-12f)
                    Try(Vector3.Normalize(c), false);
            }
        }
        float step = 0.12f;
        for (int iter = 0; iter < 80 && step > 1e-5f; iter++)
        {
            NormalBasis(bestN, out Vector3 t1, out Vector3 t2);
            float before = bestCost;
            foreach (Vector3 d in new[] { t1, -t1, t2, -t2, t1 + t2, t1 - t2, -t1 + t2, -t1 - t2 })
                Try(Vector3.Normalize(bestN + d * step), false);
            if (bestCost >= before)
                step *= 0.5f;
        }

        NormalBasis(bestN, out Vector3 u0, out Vector3 v0);
        Vector3 u = u0 * MathF.Cos(bestAngle) + v0 * MathF.Sin(bestAngle);
        Vector3 v = Vector3.Cross(bestN, u);
        Vector3[] axes = [u, v, bestN];
        Vector3 lo = new(float.MaxValue), hi = new(float.MinValue);
        foreach (Vector3 p in points)
        {
            Vector3 q = new(Vector3.Dot(p, u), Vector3.Dot(p, v), Vector3.Dot(p, bestN));
            lo = Vector3.Min(lo, q);
            hi = Vector3.Max(hi, q);
        }
        return (axes, lo, hi);
    }

    private static void NormalBasis(Vector3 n, out Vector3 t1, out Vector3 t2)
    {
        Vector3 helper = MathF.Abs(n.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY;
        t1 = Vector3.Normalize(Vector3.Cross(n, helper));
        t2 = Vector3.Cross(n, t1);
    }

    /// <summary>The best box with one face perpendicular to <paramref name="n"/>: its cost (volume, thickness floored) and the turn (radians, from the basis of <see cref="NormalBasis"/>) of its first axis.</summary>
    private static (float Cost, float Angle) BoxForNormal(IReadOnlyList<Vector3> points, Vector3 n, float minThick)
    {
        NormalBasis(n, out Vector3 t1, out Vector3 t2);
        Vector2[] flat = new Vector2[points.Count];
        float hMin = float.MaxValue, hMax = float.MinValue;
        for (int i = 0; i < flat.Length; i++)
        {
            flat[i] = new Vector2(Vector3.Dot(points[i], t1), Vector3.Dot(points[i], t2));
            float h = Vector3.Dot(points[i], n);
            hMin = MathF.Min(hMin, h);
            hMax = MathF.Max(hMax, h);
        }
        float thick = MathF.Max(hMax - hMin, minThick);
        Vector2[] hull = ConvexHull(flat);
        float bestArea = float.MaxValue, bestAngle = 0f;
        if (hull.Length < 3)
        {
            // a point or a line: the box is a segment, aligned with it
            Vector2 d = hull.Length == 2 ? hull[1] - hull[0] : Vector2.UnitX;
            bestAngle = d.LengthSquared() > 1e-12f ? MathF.Atan2(d.Y, d.X) : 0f;
            (float w, float hh) = Extent(hull.Length == 0 ? flat : hull, bestAngle);
            return (MathF.Max(w, minThick) * MathF.Max(hh, minThick) * thick, bestAngle);
        }
        for (int i = 0; i < hull.Length; i++) // the best rectangle has a side on a hull edge
        {
            Vector2 e = hull[(i + 1) % hull.Length] - hull[i];
            if (e.LengthSquared() < 1e-14f)
                continue;
            float angle = MathF.Atan2(e.Y, e.X);
            (float w, float hh) = Extent(hull, angle);
            float area = w * hh;
            if (area < bestArea * 0.9999f || bestArea == float.MaxValue)
            {
                bestArea = area;
                bestAngle = angle;
            }
        }
        return (bestArea * thick, bestAngle);
    }

    private static (float W, float H) Extent(Vector2[] pts, float angle)
    {
        float c = MathF.Cos(angle), s = MathF.Sin(angle);
        float x0 = float.MaxValue, x1 = float.MinValue, y0 = float.MaxValue, y1 = float.MinValue;
        foreach (Vector2 p in pts)
        {
            float x = p.X * c + p.Y * s, y = -p.X * s + p.Y * c;
            x0 = MathF.Min(x0, x);
            x1 = MathF.Max(x1, x);
            y0 = MathF.Min(y0, y);
            y1 = MathF.Max(y1, y);
        }
        return (x1 - x0, y1 - y0);
    }

    /// <summary>Andrew's monotone chain, counter clockwise, without repeated points.</summary>
    private static Vector2[] ConvexHull(Vector2[] pts)
    {
        Vector2[] p = [.. pts];
        Array.Sort(p, (a, b) => a.X != b.X ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y));
        if (p.Length < 3)
            return p;
        static float Cross(Vector2 o, Vector2 a, Vector2 b) => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);
        List<Vector2> h = new(p.Length * 2);
        foreach (Vector2 q in p)
        {
            while (h.Count >= 2 && Cross(h[^2], h[^1], q) <= 0f)
                h.RemoveAt(h.Count - 1);
            h.Add(q);
        }
        int lower = h.Count + 1;
        for (int i = p.Length - 2; i >= 0; i--)
        {
            while (h.Count >= lower && Cross(h[^2], h[^1], p[i]) <= 0f)
                h.RemoveAt(h.Count - 1);
            h.Add(p[i]);
        }
        h.RemoveAt(h.Count - 1);
        return [.. h];
    }

    /// <summary>The rotation of a clip as a matrix, exactly the one SceneBuilder.ClipTransform builds: Z (clockwise parameter = negative angle) first, then X, then Y. <paramref name="threeD"/> false: only the Z turn counts.</summary>
    public static Matrix4x4 RotationOf(double rx, double ry, double rzParam, bool threeD)
    {
        float rz = (float)(-rzParam * Deg2Rad);
        if (!threeD)
            return Matrix4x4.CreateRotationZ(rz);
        return Matrix4x4.CreateRotationZ(rz) * Matrix4x4.CreateRotationX((float)(rx * Deg2Rad)) * Matrix4x4.CreateRotationY((float)(ry * Deg2Rad));
    }

    /// <summary>The inverse of <see cref="RotationOf"/>: the Rotation parameter (X, Y, Z degrees) that makes this matrix (round trip checked numerically, gimbal lock included).</summary>
    public static (double X, double Y, double Z) EulerOf(Matrix4x4 m)
    {
        double sb = Math.Clamp(-(double)m.M32, -1.0, 1.0);
        double b = Math.Asin(sb), c, a;
        if (Math.Abs(sb) < 0.99999)
        {
            c = Math.Atan2(m.M31, m.M33);
            a = Math.Atan2(m.M12, m.M22);
        }
        else
        {
            c = 0.0;
            a = Math.Atan2(-m.M21, m.M11);
        }
        return (b * Rad2Deg, c * Rad2Deg, -a * Rad2Deg);
    }

    /// <summary>The three local axes (rows of the rotation) as unit vectors.</summary>
    public static Vector3[] AxesOf(Matrix4x4 rot) =>
    [
        Vector3.Normalize(new Vector3(rot.M11, rot.M12, rot.M13)),
        Vector3.Normalize(new Vector3(rot.M21, rot.M22, rot.M23)),
        Vector3.Normalize(new Vector3(rot.M31, rot.M32, rot.M33)),
    ];

    public static bool RayPlane(Vector3 origin, Vector3 dir, Vector3 point, Vector3 normal, out Vector3 hit)
    {
        hit = default;
        float denom = Vector3.Dot(normal, dir);
        if (MathF.Abs(denom) < 1e-6f)
            return false;
        float t = Vector3.Dot(point - origin, normal) / denom;
        if (t < 0f)
            return false;
        hit = origin + dir * t;
        return true;
    }

    /// <summary>The parameter t of the point on the line (o + t * u, u unit) that is closest to the ray (p + s * d). False when they are parallel.</summary>
    public static bool LineParam(Vector3 o, Vector3 u, Vector3 p, Vector3 d, out float t)
    {
        t = 0f;
        Vector3 w0 = o - p;
        float b = Vector3.Dot(u, d), c = Vector3.Dot(d, d), dd = Vector3.Dot(u, w0), e = Vector3.Dot(d, w0);
        float denom = c - b * b;
        if (MathF.Abs(denom) < 1e-5f)
            return false;
        t = (b * e - c * dd) / denom;
        return true;
    }

    /// <summary>Ray against a unit box (-0.5..0.5 on every axis) moved by <paramref name="world"/>. Returns the distance along the ray.</summary>
    public static bool RayBox(Vector3 origin, Vector3 dir, Matrix4x4 world, out float distance)
    {
        distance = 0f;
        if (!Matrix4x4.Invert(world, out Matrix4x4 inv))
            return false;
        Vector3 o = Vector3.Transform(origin, inv);
        Vector3 d = Vector3.TransformNormal(dir, inv);
        float tmin = 0f, tmax = float.MaxValue;
        for (int i = 0; i < 3; i++)
        {
            float oi = i == 0 ? o.X : i == 1 ? o.Y : o.Z;
            float di = i == 0 ? d.X : i == 1 ? d.Y : d.Z;
            if (MathF.Abs(di) < 1e-9f)
            {
                if (oi < -0.5f || oi > 0.5f)
                    return false;
                continue;
            }
            float t1 = (-0.5f - oi) / di, t2 = (0.5f - oi) / di;
            if (t1 > t2)
                (t1, t2) = (t2, t1);
            tmin = MathF.Max(tmin, t1);
            tmax = MathF.Min(tmax, t2);
            if (tmin > tmax)
                return false;
        }
        distance = Vector3.Distance(origin, Vector3.Transform(o + d * tmin, world));
        return true;
    }

    /// <summary>Ray against a sphere of diameter 1 (radius 0.5, centred at the origin) moved by <paramref name="world"/>. Returns the distance along the ray.</summary>
    public static bool RaySphere(Vector3 origin, Vector3 dir, Matrix4x4 world, out float distance)
    {
        distance = 0f;
        if (!Matrix4x4.Invert(world, out Matrix4x4 inv))
            return false;
        Vector3 o = Vector3.Transform(origin, inv);
        Vector3 d = Vector3.TransformNormal(dir, inv);
        float a = Vector3.Dot(d, d), b = 2f * Vector3.Dot(o, d), c = Vector3.Dot(o, o) - 0.25f;
        float disc = b * b - 4f * a * c;
        if (a < 1e-12f || disc < 0f)
            return false;
        float sq = MathF.Sqrt(disc);
        float t = (-b - sq) / (2f * a);
        if (t < 0f)
            t = (-b + sq) / (2f * a);
        if (t < 0f)
            return false;
        distance = Vector3.Distance(origin, Vector3.Transform(o + d * t, world));
        return true;
    }

    /// <summary>Ray against a unit quad (-0.5..0.5 in X and Y, z = 0) moved by <paramref name="world"/>. Returns the distance along the ray.</summary>
    public static bool RayQuad(Vector3 origin, Vector3 dir, Matrix4x4 world, out float distance)
    {
        distance = 0f;
        if (!Matrix4x4.Invert(world, out Matrix4x4 inv))
            return false;
        Vector3 o = Vector3.Transform(origin, inv);
        Vector3 d = Vector3.TransformNormal(dir, inv);
        if (MathF.Abs(d.Z) < 1e-9f)
            return false;
        float t = -o.Z / d.Z;
        if (t < 0f)
            return false;
        Vector3 local = o + d * t;
        if (MathF.Abs(local.X) > 0.5f || MathF.Abs(local.Y) > 0.5f)
            return false;
        distance = Vector3.Distance(origin, Vector3.Transform(local, world));
        return true;
    }

    /// <summary>
    /// Where a ray meets the PLANE of a unit quad (the box matrix maps the quad -0.5..0.5 to the world), as <paramref name="u"/> along the top edge and <paramref name="v"/> down the
    /// left edge (0..1 over the quad; outside that range when the ray passes beside it). False when the ray runs parallel to the plane or the plane is behind it.
    /// </summary>
    public static bool RayQuadUv(Vector3 origin, Vector3 dir, Matrix4x4 world, out float u, out float v)
    {
        u = v = 0f;
        if (!Matrix4x4.Invert(world, out Matrix4x4 inv))
            return false;
        Vector3 o = Vector3.Transform(origin, inv);
        Vector3 d = Vector3.TransformNormal(dir, inv);
        if (MathF.Abs(d.Z) < 1e-9f)
            return false;
        float t = -o.Z / d.Z;
        if (t < 0f)
            return false;
        Vector3 local = o + d * t;
        u = local.X + 0.5f;
        v = 0.5f - local.Y; // the quad's top edge is at +Y
        return true;
    }

    /// <summary>Ray against one triangle, both sides (Moller - Trumore). <paramref name="distance"/> is along the ray (the direction is a unit vector).</summary>
    public static bool RayTriangle(Vector3 origin, Vector3 dir, Vector3 a, Vector3 b, Vector3 c, out float distance)
    {
        distance = 0f;
        Vector3 e1 = b - a, e2 = c - a;
        Vector3 p = Vector3.Cross(dir, e2);
        float det = Vector3.Dot(e1, p);
        if (MathF.Abs(det) < 1e-12f)
            return false;
        float inv = 1f / det;
        Vector3 t = origin - a;
        float u = Vector3.Dot(t, p) * inv;
        if (u < 0f || u > 1f)
            return false;
        Vector3 q = Vector3.Cross(t, e1);
        float v = Vector3.Dot(dir, q) * inv;
        if (v < 0f || u + v > 1f)
            return false;
        float d = Vector3.Dot(e2, q) * inv;
        if (d < 0f)
            return false;
        distance = d;
        return true;
    }

    /// <summary>Ray against a quad given by its 4 corners in perimeter order (a corner pinned picture: the shape it is DRAWN in, not its undeformed rectangle).</summary>
    public static bool RayQuadPoints(Vector3 origin, Vector3 dir, Vector3[] c, out float distance)
    {
        distance = float.MaxValue;
        bool hit = false;
        if (RayTriangle(origin, dir, c[0], c[1], c[2], out float d1))
        {
            distance = d1;
            hit = true;
        }
        if (RayTriangle(origin, dir, c[0], c[2], c[3], out float d2) && d2 < distance)
        {
            distance = d2;
            hit = true;
        }
        return hit;
    }

    /// <summary>The 6 faces of a box given by 8 corners in corner pin order: front top left, top right, bottom right, bottom left, then the back face the same way.</summary>
    public static readonly int[][] HexFaces = [[0, 1, 2, 3], [4, 5, 6, 7], [0, 1, 5, 4], [3, 2, 6, 7], [0, 3, 7, 4], [1, 2, 6, 5]];

    /// <summary>Ray against a box that was bent by its 8 corner pins (corners in corner pin order): the nearest face hit.</summary>
    public static bool RayHexahedron(Vector3 origin, Vector3 dir, Vector3[] c, out float distance)
    {
        distance = float.MaxValue;
        bool hit = false;
        foreach (int[] f in HexFaces)
        {
            if (RayQuadPoints(origin, dir, [c[f[0]], c[f[1]], c[f[2]], c[f[3]]], out float d) && d < distance)
            {
                distance = d;
                hit = true;
            }
        }
        return hit;
    }

    /// <summary>Rounds to a multiple of <paramref name="unit"/> (a unit of zero or less leaves the value alone).</summary>
    public static float SnapTo(float value, float unit) => unit > 1e-6f ? MathF.Round(value / unit) * unit : value;

    public static float DistToSegment(Vector2 p, Vector2 a, Vector2 b)
    {
        Vector2 ab = b - a;
        float len2 = ab.LengthSquared();
        if (len2 < 1e-6f)
            return Vector2.Distance(p, a);
        float t = Math.Clamp(Vector2.Dot(p - a, ab) / len2, 0f, 1f);
        return Vector2.Distance(p, a + ab * t);
    }

    public static Vector3 Median(IReadOnlyList<Vector3> points)
    {
        Vector3 sum = Vector3.Zero;
        foreach (Vector3 p in points)
            sum += p;
        return points.Count > 0 ? sum / points.Count : Vector3.Zero;
    }
}

/// <summary>The free orbit camera of the scene viewer.</summary>
internal sealed class SceneCamera
{
    public const float MinNear = 0.05f;
    public const float MinFar = 200f;

    /// <summary>The farthest the camera can be from its orbit point (zoom, dolly and focus all stop here).</summary>
    public const float MaxDistance = 2000f;

    /// <summary>
    /// Near and far clip planes follow the orbit distance. A fixed far plane of 200 cut off everything beyond it, so a big map vanished as soon as the camera
    /// moved away. The near plane grows with the distance too (the farther out, the less it matters) so the depth buffer keeps its precision over the longer range.
    /// At the default distances they are the same as before (0.05 / 200).
    /// </summary>
    public float Near => MathF.Max(MinNear, Distance * 0.004f);
    public float Far => CullDistance > 0f ? MathF.Max(CullDistance, Near * 4f) : MathF.Max(MinFar, Distance * 8f);

    /// <summary>Culling distance (SceneSettings.CullDistance, 0 = off): when set it IS the far clip plane, instead of the automatic one above.</summary>
    public float CullDistance;

    public Vector3 Target = new(0f, 0f, 0f);
    public float Yaw = 0.55f;
    public float Pitch = 0.32f;
    public float Distance = 4.6f;
    public float FovDegrees = 50f;

    public int Width = 1, Height = 1;

    public Vector3 Eye => Target + Distance * new Vector3(MathF.Cos(Pitch) * MathF.Sin(Yaw), MathF.Sin(Pitch), MathF.Cos(Pitch) * MathF.Cos(Yaw));
    public Matrix4x4 View => Matrix4x4.CreateLookAt(Eye, Target, Vector3.UnitY);
    public Matrix4x4 Projection => Matrix4x4.CreatePerspectiveFieldOfView(FovDegrees * SceneMath.Deg2Rad, Width / (float)Math.Max(1, Height), Near, Far);
    public Matrix4x4 ViewProjection => View * Projection;
    public Vector3 Forward => Vector3.Normalize(Target - Eye);

    /// <summary>A state fingerprint: changes whenever the picture would.</summary>
    public int Signature => HashCode.Combine(Target, Yaw, Pitch, Distance, FovDegrees, Width, Height, CullDistance);

    /// <summary>World units one window pixel is worth at <paramref name="point"/> (perpendicular to the view direction).</summary>
    public float WorldPerPixel(Vector3 point)
    {
        float depth = MathF.Max(0.01f, Vector3.Dot(point - Eye, Forward));
        return 2f * MathF.Tan(FovDegrees * SceneMath.Deg2Rad * 0.5f) * depth / Math.Max(1, Height);
    }

    /// <summary>
    /// The rotation of three.js OrbitControls (rotateSpeed 1, no damping), step for step: a drag of the window height turns the camera a full circle
    /// (2 pi * pixels / height, the same factor for both directions), the azimuth is free and the polar angle (measured from straight up) is held
    /// between EPS and pi - EPS, so the camera stops just short of the poles.
    /// </summary>
    public void Orbit(float dx, float dy)
    {
        float k = 2f * MathF.PI / Math.Max(1, Height);
        Yaw -= dx * k;                              // rotateLeft: theta -= angle
        float phi = MathF.PI / 2f - Pitch;          // spherical.phi: from +Y down to the camera
        phi -= dy * k;                              // rotateUp: phi -= angle
        const float eps = 1e-6f;                    // Spherical.makeSafe
        phi = Math.Clamp(phi, eps, MathF.PI - eps);
        Pitch = MathF.PI / 2f - phi;
    }

    /// <summary>Unity's fly-through look (right mouse button): the camera turns on the spot, the eye stays where it is and the orbit point swings with the view.</summary>
    public void Look(float dx, float dy)
    {
        Vector3 eye = Eye;
        const float k = 0.0035f; // radians per pixel
        Yaw -= dx * k;
        Pitch = Math.Clamp(Pitch + dy * k, -1.55f, 1.55f);
        Target = eye - Distance * new Vector3(MathF.Cos(Pitch) * MathF.Sin(Yaw), MathF.Sin(Pitch), MathF.Cos(Pitch) * MathF.Cos(Yaw));
    }

    /// <summary>Unity's Alt + right drag: dolly towards / away from the orbit point (pixels > 0 = closer).</summary>
    public void Dolly(float pixels) => Distance = Math.Clamp(Distance * MathF.Exp(-pixels * 0.008f), 0.15f, MaxDistance);

    public void Pan(float dx, float dy)
    {
        Matrix4x4 v = View;
        Vector3 right = new(v.M11, v.M21, v.M31), up = new(v.M12, v.M22, v.M32);
        Target += (-right * dx + up * dy) * WorldPerPixel(Target);
    }

    public void Zoom(float notches) => Distance = Math.Clamp(Distance * MathF.Pow(0.88f, notches), 0.15f, MaxDistance);

    public void Focus(Vector3 centre, float radius, float margin = 1.6f)
    {
        Target = centre;
        float fit = MathF.Max(0.2f, radius) / MathF.Tan(FovDegrees * SceneMath.Deg2Rad * 0.5f);
        Distance = Math.Clamp(fit * margin, 0.4f, MaxDistance);
    }

    /// <summary>The world ray under a window pixel.</summary>
    public (Vector3 Origin, Vector3 Dir) Ray(float x, float y)
    {
        if (!Matrix4x4.Invert(ViewProjection, out Matrix4x4 inv))
            return (Eye, Forward);
        float nx = x / Math.Max(1, Width) * 2f - 1f, ny = 1f - y / Math.Max(1, Height) * 2f;
        Vector4 a = Vector4.Transform(new Vector4(nx, ny, 0f, 1f), inv);
        Vector4 b = Vector4.Transform(new Vector4(nx, ny, 1f, 1f), inv);
        Vector3 pa = new Vector3(a.X, a.Y, a.Z) / a.W, pb = new Vector3(b.X, b.Y, b.Z) / b.W;
        return (pa, Vector3.Normalize(pb - pa));
    }

    /// <summary>Window pixel of a world point; null when it is behind the camera.</summary>
    public Vector2? Project(Vector3 world)
    {
        Vector4 c = Vector4.Transform(new Vector4(world, 1f), ViewProjection);
        if (c.W <= 1e-5f || c.Z < 0f)
            return null;
        return new Vector2((c.X / c.W * 0.5f + 0.5f) * Width, (0.5f - c.Y / c.W * 0.5f) * Height);
    }
}

/// <summary>
/// Collects the scene view's own triangles (grid, outlines, gizmos, pins, marquee) already projected into clip space, in the layout SR_SetViewGeometry reads:
/// x y z w r g b a per vertex. Lines are screen-space quads of a given pixel width; everything is clipped against the near plane first.
/// </summary>
internal sealed class ViewGeometry
{
    private float[] _v = new float[8 * 4096];
    private int _n;
    private Matrix4x4 _vp;
    private float _w = 1f, _h = 1f;

    public float[] Data => _v;
    public int Count => _n;

    /// <summary>The projection and window size this geometry is being built for (a cached piece is only valid for the same ones).</summary>
    public Matrix4x4 ViewProj => _vp;
    public (float W, float H) Size => (_w, _h);

    /// <summary>Copies the vertices from <paramref name="fromVertex"/> to the end (for caching a piece that does not change from frame to frame).</summary>
    public float[] Snapshot(int fromVertex)
    {
        var copy = new float[Math.Max(0, _n - fromVertex) * 8];
        Array.Copy(_v, fromVertex * 8, copy, 0, copy.Length);
        return copy;
    }

    /// <summary>Appends vertices made by <see cref="Snapshot"/>.</summary>
    public void Append(float[] vertices)
    {
        int add = vertices.Length / 8;
        while ((_n + add) * 8 > _v.Length)
        {
            if (_v.Length >= 8 * (1 << 18))
                return;
            Array.Resize(ref _v, _v.Length * 2);
        }
        Array.Copy(vertices, 0, _v, _n * 8, vertices.Length);
        _n += add;
    }

    /// <summary>Multiplies the alpha of everything pushed from now on (1 = as given). Reset by <see cref="Begin"/>. Used to draw the faint "behind other objects" copy of a physical icon.</summary>
    public float AlphaScale { get; set; } = 1f;

    public void Begin(Matrix4x4 viewProj, int width, int height)
    {
        _vp = viewProj;
        _w = Math.Max(1, width);
        _h = Math.Max(1, height);
        _n = 0;
        AlphaScale = 1f;
    }

    private void Push(Vector4 clip, Vector4 col)
    {
        int need = (_n + 1) * 8;
        if (need > _v.Length)
        {
            if (_v.Length >= 8 * (1 << 18))
                return;
            Array.Resize(ref _v, _v.Length * 2);
        }
        int i = _n * 8;
        col.W *= AlphaScale;
        _v[i] = clip.X; _v[i + 1] = clip.Y; _v[i + 2] = clip.Z; _v[i + 3] = clip.W;
        _v[i + 4] = col.X; _v[i + 5] = col.Y; _v[i + 6] = col.Z; _v[i + 7] = col.W;
        _n++;
    }

    private Vector4 Clip(Vector3 p) => Vector4.Transform(new Vector4(p, 1f), _vp);

    /// <summary>A world triangle (clipped against the near plane).</summary>
    public void Triangle(Vector3 a, Vector3 b, Vector3 c, Vector4 col)
    {
        Span<Vector4> poly = stackalloc Vector4[4];
        Span<Vector4> input = stackalloc Vector4[3];
        input[0] = Clip(a);
        input[1] = Clip(b);
        input[2] = Clip(c);
        int count = ClipNear(input, 3, poly);
        for (int i = 1; i + 1 < count; i++)
        {
            Push(poly[0], col);
            Push(poly[i], col);
            Push(poly[i + 1], col);
        }
    }

    // Sutherland-Hodgman against clip.z >= 0 (the near plane); a triangle gives at most 4 vertices
    private static int ClipNear(ReadOnlySpan<Vector4> input, int n, Span<Vector4> output)
    {
        int count = 0;
        for (int i = 0; i < n; i++)
        {
            Vector4 cur = input[i], nxt = input[(i + 1) % n];
            bool curIn = cur.Z >= 0f && cur.W > 0f, nxtIn = nxt.Z >= 0f && nxt.W > 0f;
            if (curIn && count < output.Length)
                output[count++] = cur;
            if (curIn != nxtIn && count < output.Length)
            {
                float t = cur.Z / (cur.Z - nxt.Z);
                output[count++] = Vector4.Lerp(cur, nxt, t);
            }
        }
        return count;
    }

    /// <summary>A line of constant pixel width between two world points.</summary>
    public void Line(Vector3 a, Vector3 b, Vector4 col, float widthPx)
    {
        Vector4 ca = Clip(a), cb = Clip(b);
        bool ina = ca.Z >= 0f && ca.W > 0f, inb = cb.Z >= 0f && cb.W > 0f;
        if (!ina && !inb)
            return;
        if (!ina)
            ca = Vector4.Lerp(ca, cb, ca.Z / (ca.Z - cb.Z));
        else if (!inb)
            cb = Vector4.Lerp(ca, cb, ca.Z / (ca.Z - cb.Z));

        Vector2 na = new(ca.X / ca.W, ca.Y / ca.W), nb = new(cb.X / cb.W, cb.Y / cb.W);
        Vector2 dir = new((nb.X - na.X) * _w * 0.5f, (nb.Y - na.Y) * _h * 0.5f);
        float len = dir.Length();
        if (len < 1e-3f)
            return;
        dir /= len;
        Vector2 perp = new Vector2(-dir.Y, dir.X) * (widthPx * 0.5f);
        Vector2 off = new(perp.X * 2f / _w, perp.Y * 2f / _h);

        Vector4 a0 = Offset(ca, na, off), a1 = Offset(ca, na, -off), b0 = Offset(cb, nb, off), b1 = Offset(cb, nb, -off);
        Push(a0, col); Push(a1, col); Push(b0, col);
        Push(b0, col); Push(a1, col); Push(b1, col);
    }

    private static Vector4 Offset(Vector4 clip, Vector2 ndc, Vector2 off) => new((ndc.X + off.X) * clip.W, (ndc.Y + off.Y) * clip.W, clip.Z, clip.W);

    public void Loop(IReadOnlyList<Vector3> points, Vector4 col, float widthPx)
    {
        for (int i = 0; i < points.Count; i++)
            Line(points[i], points[(i + 1) % points.Count], col, widthPx);
    }

    /// <summary>A cube centred at <paramref name="c"/>, aligned to the three unit vectors, half edge <paramref name="h"/> (world units).</summary>
    public void Cube(Vector3 c, Vector3 ax, Vector3 ay, Vector3 az, float h, Vector4 col)
    {
        Vector3 x = ax * h, y = ay * h, z = az * h;
        Vector3[] p =
        [
            c - x - y - z, c + x - y - z, c + x + y - z, c - x + y - z,
            c - x - y + z, c + x - y + z, c + x + y + z, c - x + y + z,
        ];
        int[][] faces = [[0, 1, 2, 3], [4, 5, 6, 7], [0, 1, 5, 4], [3, 2, 6, 7], [0, 3, 7, 4], [1, 2, 6, 5]];
        foreach (int[] f in faces)
        {
            Triangle(p[f[0]], p[f[1]], p[f[2]], col);
            Triangle(p[f[0]], p[f[2]], p[f[3]], col);
        }
    }

    /// <summary>A cone from a round base to an apex.</summary>
    public void Cone(Vector3 baseCentre, Vector3 apex, float radius, Vector4 col)
    {
        Vector3 axis = Vector3.Normalize(apex - baseCentre);
        Vector3 u = Vector3.Normalize(Vector3.Cross(axis, MathF.Abs(axis.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX));
        Vector3 v = Vector3.Cross(axis, u);
        const int sides = 10;
        for (int i = 0; i < sides; i++)
        {
            float a0 = i * MathF.PI * 2f / sides, a1 = (i + 1) * MathF.PI * 2f / sides;
            Vector3 p0 = baseCentre + (u * MathF.Cos(a0) + v * MathF.Sin(a0)) * radius;
            Vector3 p1 = baseCentre + (u * MathF.Cos(a1) + v * MathF.Sin(a1)) * radius;
            Triangle(p0, p1, apex, col);
            Triangle(p1, p0, baseCentre, col);
        }
    }

    private Vector4 Px(float x, float y) => new(x / _w * 2f - 1f, 1f - y / _h * 2f, 0f, 1f);

    /// <summary>A filled rectangle in WINDOW pixels (handles, the marquee).</summary>
    public void ScreenRect(float x0, float y0, float x1, float y1, Vector4 col)
    {
        Vector4 a = Px(x0, y0), b = Px(x1, y0), c = Px(x1, y1), d = Px(x0, y1);
        Push(a, col); Push(b, col); Push(c, col);
        Push(a, col); Push(c, col); Push(d, col);
    }

    /// <summary>A filled quad in WINDOW pixels, corners in order (the motion path's ribbons, darts and knots: the same shapes the flat viewer draws).</summary>
    public void ScreenQuad(Vector2 a, Vector2 b, Vector2 c, Vector2 d, Vector4 col)
    {
        Vector4 pa = Px(a.X, a.Y), pb = Px(b.X, b.Y), pc = Px(c.X, c.Y), pd = Px(d.X, d.Y);
        Push(pa, col); Push(pb, col); Push(pc, col);
        Push(pa, col); Push(pc, col); Push(pd, col);
    }

    public void ScreenRectOutline(float x0, float y0, float x1, float y1, Vector4 col, float widthPx)
    {
        ScreenRect(x0, y0, x1, y0 + widthPx, col);
        ScreenRect(x0, y1 - widthPx, x1, y1, col);
        ScreenRect(x0, y0, x0 + widthPx, y1, col);
        ScreenRect(x1 - widthPx, y0, x1, y1, col);
    }

    /// <summary>A small filled square of <paramref name="sizePx"/> pixels centred at a world point, depth tested like the rest of the geometry (a point of a point cloud). Off screen points cost nothing.</summary>
    public void Dot(Vector3 world, float sizePx, Vector4 col)
    {
        Vector4 c = Clip(world);
        if (c.W <= 1e-5f || c.Z < 0f)
            return;
        Vector2 ndc = new(c.X / c.W, c.Y / c.W);
        if (ndc.X < -1.05f || ndc.X > 1.05f || ndc.Y < -1.05f || ndc.Y > 1.05f)
            return;
        float hx = sizePx / _w, hy = sizePx / _h;   // half the size in clip units (the window is 2 units wide)
        Vector4 a = Offset(c, ndc, new Vector2(-hx, hy)), b = Offset(c, ndc, new Vector2(hx, hy));
        Vector4 d = Offset(c, ndc, new Vector2(hx, -hy)), e = Offset(c, ndc, new Vector2(-hx, -hy));
        Push(a, col); Push(b, col); Push(d, col);
        Push(a, col); Push(d, col); Push(e, col);
    }

    /// <summary>A filled square handle of <paramref name="size"/> pixels centred at a world point (always the same size on screen).</summary>
    public void Handle(Vector3 world, float size, Vector4 col, float outlineAlpha = 0.85f)
    {
        Vector4 c = Clip(world);
        if (c.W <= 1e-5f || c.Z < 0f)
            return;
        float sx = (c.X / c.W * 0.5f + 0.5f) * _w, sy = (0.5f - c.Y / c.W * 0.5f) * _h;
        float h = size * 0.5f;
        ScreenRect(sx - h - 1.5f, sy - h - 1.5f, sx + h + 1.5f, sy + h + 1.5f, new Vector4(0f, 0f, 0f, outlineAlpha));
        ScreenRect(sx - h, sy - h, sx + h, sy + h, col);
    }
}
