namespace SparkyEdit.PlaybackPipeline.Physics;

using System;
using System.Collections.Generic;

// Math for the Physics effect: vectors, 3x3 matrices, quaternions, Euler conversion, triangle meshes with a BVH, closest point helpers.
// World units, right handed, +Y up. Everything is double precision.

public struct V3
{
    public double X, Y, Z;
    public V3(double x, double y, double z) { X = x; Y = y; Z = z; }
    public static V3 operator +(V3 a, V3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static V3 operator -(V3 a, V3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static V3 operator -(V3 a) => new(-a.X, -a.Y, -a.Z);
    public static V3 operator *(V3 a, double s) => new(a.X * s, a.Y * s, a.Z * s);
    public static V3 operator *(double s, V3 a) => new(a.X * s, a.Y * s, a.Z * s);
    public static V3 operator /(V3 a, double s) => new(a.X / s, a.Y / s, a.Z / s);
}

/// <summary>3x3 matrix, rows, column vector convention (v' = M v). new M3() is the IDENTITY (default(M3) is all zeros); use <see cref="Zero"/> for all zeros.</summary>
public struct M3
{
    public double M0, M1, M2, M3_, M4, M5, M6, M7, M8;

    public M3()
    {
        M0 = 1; M1 = 0; M2 = 0; M3_ = 0; M4 = 1; M5 = 0; M6 = 0; M7 = 0; M8 = 1;
    }

    public static M3 Zero
    {
        get { M3 r = new M3(); r.M0 = 0; r.M4 = 0; r.M8 = 0; return r; }
    }

    public double this[int i]
    {
        readonly get
        {
            switch (i)
            {
                case 0: return M0;
                case 1: return M1;
                case 2: return M2;
                case 3: return M3_;
                case 4: return M4;
                case 5: return M5;
                case 6: return M6;
                case 7: return M7;
                default: return M8;
            }
        }
        set
        {
            switch (i)
            {
                case 0: M0 = value; break;
                case 1: M1 = value; break;
                case 2: M2 = value; break;
                case 3: M3_ = value; break;
                case 4: M4 = value; break;
                case 5: M5 = value; break;
                case 6: M6 = value; break;
                case 7: M7 = value; break;
                default: M8 = value; break;
            }
        }
    }
}

public struct Q
{
    public double W, X, Y, Z;
    public Q() { W = 1; X = 0; Y = 0; Z = 0; }
    public Q(double w, double x, double y, double z) { W = w; X = x; Y = y; Z = z; }
}

public static class Mx
{
    public static double Dot(V3 a, V3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
    public static V3 Cross(V3 a, V3 b) => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
    public static double Len(V3 a) => Math.Sqrt(Dot(a, a));
    public static V3 Norm(V3 a) { double l = Len(a); return l > 1e-300 ? a / l : new V3(0, 0, 0); }
    public static V3 Min(V3 a, V3 b) => new(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Min(a.Z, b.Z));
    public static V3 Max(V3 a, V3 b) => new(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y), Math.Max(a.Z, b.Z));
    public static double Clamp(double v, double lo, double hi) => v < lo ? lo : (v > hi ? hi : v);
    public static double Comp(V3 a, int i) => i == 0 ? a.X : (i == 1 ? a.Y : a.Z);

    public static V3 Mul(in M3 a, V3 v) => new(
        a.M0 * v.X + a.M1 * v.Y + a.M2 * v.Z,
        a.M3_ * v.X + a.M4 * v.Y + a.M5 * v.Z,
        a.M6 * v.X + a.M7 * v.Y + a.M8 * v.Z);

    public static M3 Mul(in M3 a, in M3 b)
    {
        M3 r = M3.Zero;
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
                r[i * 3 + j] = a[i * 3] * b[j] + a[i * 3 + 1] * b[3 + j] + a[i * 3 + 2] * b[6 + j];
        return r;
    }

    public static M3 Transpose(in M3 a)
    {
        M3 r = M3.Zero;
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
                r[i * 3 + j] = a[j * 3 + i];
        return r;
    }

    public static M3 Sub(in M3 a, in M3 b) { M3 r = M3.Zero; for (int i = 0; i < 9; i++) r[i] = a[i] - b[i]; return r; }

    public static double Det(in M3 a) =>
        a.M0 * (a.M4 * a.M8 - a.M5 * a.M7) - a.M1 * (a.M3_ * a.M8 - a.M5 * a.M6) + a.M2 * (a.M3_ * a.M7 - a.M4 * a.M6);

    /// <summary>False when the matrix is singular.</summary>
    public static bool Inverse(in M3 a, out M3 result)
    {
        result = M3.Zero;
        double d = Det(a);
        if (!(Math.Abs(d) > 1e-14))
            return false;
        double id = 1.0 / d;
        result.M0 = (a.M4 * a.M8 - a.M5 * a.M7) * id;
        result.M1 = (a.M2 * a.M7 - a.M1 * a.M8) * id;
        result.M2 = (a.M1 * a.M5 - a.M2 * a.M4) * id;
        result.M3_ = (a.M5 * a.M6 - a.M3_ * a.M8) * id;
        result.M4 = (a.M0 * a.M8 - a.M2 * a.M6) * id;
        result.M5 = (a.M2 * a.M3_ - a.M0 * a.M5) * id;
        result.M6 = (a.M3_ * a.M7 - a.M4 * a.M6) * id;
        result.M7 = (a.M1 * a.M6 - a.M0 * a.M7) * id;
        result.M8 = (a.M0 * a.M4 - a.M1 * a.M3_) * id;
        return true;
    }

    public static Q Mul(Q a, Q b) => new(
        a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z,
        a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
        a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
        a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W);

    public static Q Norm(Q a)
    {
        double l = Math.Sqrt(a.W * a.W + a.X * a.X + a.Y * a.Y + a.Z * a.Z);
        return l > 1e-300 ? new Q(a.W / l, a.X / l, a.Y / l, a.Z / l) : new Q();
    }

    public static M3 ToMatrix(Q q)
    {
        double xx = q.X * q.X, yy = q.Y * q.Y, zz = q.Z * q.Z, xy = q.X * q.Y, xz = q.X * q.Z, yz = q.Y * q.Z, wx = q.W * q.X, wy = q.W * q.Y, wz = q.W * q.Z;
        M3 r = M3.Zero;
        r.M0 = 1 - 2 * (yy + zz); r.M1 = 2 * (xy - wz); r.M2 = 2 * (xz + wy);
        r.M3_ = 2 * (xy + wz); r.M4 = 1 - 2 * (xx + zz); r.M5 = 2 * (yz - wx);
        r.M6 = 2 * (xz - wy); r.M7 = 2 * (yz + wx); r.M8 = 1 - 2 * (xx + yy);
        return r;
    }

    /// <summary>Rotation matrix (column vector convention, orthonormal) to quaternion.</summary>
    public static Q FromMatrix(in M3 a)
    {
        double tr = a.M0 + a.M4 + a.M8;
        Q q;
        if (tr > 0)
        {
            double s = Math.Sqrt(tr + 1.0) * 2;
            q = new Q(0.25 * s, (a.M7 - a.M5) / s, (a.M2 - a.M6) / s, (a.M3_ - a.M1) / s);
        }
        else if (a.M0 > a.M4 && a.M0 > a.M8)
        {
            double s = Math.Sqrt(1.0 + a.M0 - a.M4 - a.M8) * 2;
            q = new Q((a.M7 - a.M5) / s, 0.25 * s, (a.M1 + a.M3_) / s, (a.M2 + a.M6) / s);
        }
        else if (a.M4 > a.M8)
        {
            double s = Math.Sqrt(1.0 + a.M4 - a.M0 - a.M8) * 2;
            q = new Q((a.M2 - a.M6) / s, (a.M1 + a.M3_) / s, 0.25 * s, (a.M5 + a.M7) / s);
        }
        else
        {
            double s = Math.Sqrt(1.0 + a.M8 - a.M0 - a.M4) * 2;
            q = new Q((a.M3_ - a.M1) / s, (a.M2 + a.M6) / s, (a.M5 + a.M7) / s, 0.25 * s);
        }
        return Norm(q);
    }

    // ---------------------------------------------------------------------------------------------------------- Euler angles (the clip's Rotation parameter)
    // The clip matrix is S * Rz(-rzParam) * Rx(rx) * Ry(ry) in the row vector convention. This solver's rotations are column vector matrices (the transpose),
    // so R = Ry * Rx * Rz with the usual column matrices. Angles in degrees; z is the Rotation Z PARAMETER (clockwise positive).
    public static M3 ColumnRotX(double a) { M3 r = new M3(); r.M4 = Math.Cos(a); r.M5 = -Math.Sin(a); r.M7 = Math.Sin(a); r.M8 = Math.Cos(a); return r; }
    public static M3 ColumnRotY(double a) { M3 r = new M3(); r.M0 = Math.Cos(a); r.M2 = Math.Sin(a); r.M6 = -Math.Sin(a); r.M8 = Math.Cos(a); return r; }
    public static M3 ColumnRotZ(double a) { M3 r = new M3(); r.M0 = Math.Cos(a); r.M1 = -Math.Sin(a); r.M3_ = Math.Sin(a); r.M4 = Math.Cos(a); return r; }

    public static M3 RotationFromEuler(double xDeg, double yDeg, double zParamDeg)
    {
        const double d2r = Math.PI / 180.0;
        return Mul(ColumnRotY(yDeg * d2r), Mul(ColumnRotX(xDeg * d2r), ColumnRotZ(-zParamDeg * d2r)));
    }

    public static void EulerFromRotation(in M3 r, out double xDeg, out double yDeg, out double zParamDeg)
    {
        const double r2d = 180.0 / Math.PI;
        M3 p = Transpose(r); // the row vector convention matrix: P = Rz * Rx * Ry
        double sb = Clamp(-p.M7, -1.0, 1.0); // P[2][1]
        double b = Math.Asin(sb), a, c;
        if (Math.Abs(sb) < 0.999999)
        {
            c = Math.Atan2(p.M6, p.M8); // P[2][0], P[2][2]
            a = Math.Atan2(p.M1, p.M4); // P[0][1], P[1][1]
        }
        else
        {
            c = 0;
            a = Math.Atan2(-p.M3_, p.M0); // -P[1][0], P[0][0]
        }
        xDeg = b * r2d; yDeg = c * r2d; zParamDeg = -a * r2d;
    }

    /// <summary>Moves an angle (degrees) to the equivalent one nearest to the previous one, so a spin does not jump by 360 between frames.</summary>
    public static double UnwrapDegrees(double previous, double angle) => angle + 360.0 * Math.Floor((previous - angle) / 360.0 + 0.5);
}

// ------------------------------------------------------------------------------------------------------------ triangle mesh + BVH
public sealed class BvhNode
{
    public V3 Lo, Hi;
    public int Left = -1, Right = -1; // children (node indices), -1 for a leaf
    public int Start, Count;          // leaf: range in Mesh.Order
}

public sealed class Mesh
{
    public List<V3> V = [];
    public List<int> Idx = [];        // three per triangle
    public List<BvhNode> Nodes = [];
    public int[] Order = [];          // triangle ids, grouped by leaf
    public V3 Lo, Hi;                 // bounds of the whole mesh

    public int TriCount => Idx.Count / 3;

    public void Build()
    {
        int n = TriCount;
        Order = new int[n];
        for (int i = 0; i < n; i++)
            Order[i] = i;
        Nodes = [];
        if (V.Count == 0 || n == 0)
        {
            Lo = new V3(); Hi = new V3();
            return;
        }
        var cen = new V3[n];
        var tlo = new V3[n];
        var thi = new V3[n];
        for (int t = 0; t < n; t++)
        {
            V3 a = V[Idx[t * 3]], b = V[Idx[t * 3 + 1]], c = V[Idx[t * 3 + 2]];
            tlo[t] = Mx.Min(a, Mx.Min(b, c));
            thi[t] = Mx.Max(a, Mx.Max(b, c));
            cen[t] = (a + b + c) / 3.0;
        }
        BuildNode(0, n, cen, tlo, thi);
        Lo = Nodes[0].Lo; Hi = Nodes[0].Hi;
    }

    private int BuildNode(int start, int end, V3[] cen, V3[] tlo, V3[] thi)
    {
        int self = Nodes.Count;
        var node = new BvhNode();
        Nodes.Add(node);
        V3 blo = tlo[Order[start]], bhi = thi[Order[start]], clo = cen[Order[start]], chi = cen[Order[start]];
        for (int i = start + 1; i < end; i++)
        {
            int t = Order[i];
            blo = Mx.Min(blo, tlo[t]); bhi = Mx.Max(bhi, thi[t]);
            clo = Mx.Min(clo, cen[t]); chi = Mx.Max(chi, cen[t]);
        }
        node.Lo = blo; node.Hi = bhi;
        int count = end - start;
        if (count <= 4)
        {
            node.Start = start; node.Count = count;
            return self;
        }
        V3 ext = chi - clo;
        int axis = (ext.X >= ext.Y && ext.X >= ext.Z) ? 0 : (ext.Y >= ext.Z ? 1 : 2);
        if (Mx.Comp(ext, axis) <= 1e-12) // all centroids coincide: cannot split by position, split in the middle
        {
            node.Start = start; node.Count = count;
            if (count > 64)
            {
                int mid0 = start + count / 2;
                int l0 = BuildNode(start, mid0, cen, tlo, thi);
                int r0 = BuildNode(mid0, end, cen, tlo, thi);
                node.Left = l0; node.Right = r0; node.Count = 0;
            }
            return self;
        }
        int mid = start + count / 2;
        // order the triangles of [start, end) by their centroid along the axis (a full sort: simple, and it only runs once per mesh)
        var keys = new double[count];
        var items = new int[count];
        for (int i = 0; i < count; i++)
        {
            items[i] = Order[start + i];
            keys[i] = Mx.Comp(cen[items[i]], axis);
        }
        Array.Sort(keys, items);
        Array.Copy(items, 0, Order, start, count);
        int l = BuildNode(start, mid, cen, tlo, thi);
        int r = BuildNode(mid, end, cen, tlo, thi);
        node.Left = l; node.Right = r;
        return self;
    }

    /// <summary>Triangle ids whose box overlaps [qlo, qhi].</summary>
    public void Query(V3 qlo, V3 qhi, List<int> output)
    {
        if (Nodes.Count == 0)
            return;
        Span<int> stack = stackalloc int[128];
        int sp = 0;
        stack[sp++] = 0;
        while (sp > 0)
        {
            BvhNode nd = Nodes[stack[--sp]];
            if (nd.Hi.X < qlo.X || nd.Lo.X > qhi.X || nd.Hi.Y < qlo.Y || nd.Lo.Y > qhi.Y || nd.Hi.Z < qlo.Z || nd.Lo.Z > qhi.Z)
                continue;
            if (nd.Left < 0)
            {
                for (int i = 0; i < nd.Count; i++)
                    output.Add(Order[nd.Start + i]);
            }
            else
            {
                stack[sp++] = nd.Left;
                stack[sp++] = nd.Right;
            }
        }
    }

    // ---------------------------------------------------------------------------------------------------------- builders
    public static Mesh MakeBox(V3 half)
    {
        var m = new Mesh();
        for (int i = 0; i < 8; i++)
            m.V.Add(new V3((i & 1) != 0 ? half.X : -half.X, (i & 2) != 0 ? half.Y : -half.Y, (i & 4) != 0 ? half.Z : -half.Z));
        int[] f = [0, 1, 3, 0, 3, 2, 4, 6, 7, 4, 7, 5, 0, 4, 5, 0, 5, 1, 2, 3, 7, 2, 7, 6, 0, 2, 6, 0, 6, 4, 1, 5, 7, 1, 7, 3];
        m.Idx.AddRange(f);
        m.Build();
        return m;
    }

    public static Mesh MakeQuad(double hw, double hh)
    {
        var m = new Mesh();
        m.V.Add(new V3(-hw, -hh, 0)); m.V.Add(new V3(hw, -hh, 0)); m.V.Add(new V3(hw, hh, 0)); m.V.Add(new V3(-hw, hh, 0));
        m.Idx.AddRange([0, 1, 2, 0, 2, 3]);
        m.Build();
        return m;
    }

    public static Mesh MakeSphere(double radius, int seg, int rings)
    {
        var m = new Mesh();
        m.V.Add(new V3(0, radius, 0));
        for (int r = 1; r < rings; r++)
            for (int s = 0; s < seg; s++)
            {
                double th = Math.PI * r / rings, ph = 2 * Math.PI * s / seg;
                m.V.Add(new V3(radius * Math.Sin(th) * Math.Cos(ph), radius * Math.Cos(th), radius * Math.Sin(th) * Math.Sin(ph)));
            }
        m.V.Add(new V3(0, -radius, 0));
        int bottom = m.V.Count - 1;
        for (int s = 0; s < seg; s++) { m.Idx.Add(0); m.Idx.Add(1 + s); m.Idx.Add(1 + (s + 1) % seg); }
        for (int r = 0; r < rings - 2; r++)
            for (int s = 0; s < seg; s++)
            {
                int a = 1 + r * seg + s, b = 1 + r * seg + (s + 1) % seg, c = a + seg, d = b + seg;
                m.Idx.Add(a); m.Idx.Add(c); m.Idx.Add(b);
                m.Idx.Add(b); m.Idx.Add(c); m.Idx.Add(d);
            }
        int last = 1 + (rings - 2) * seg;
        for (int s = 0; s < seg; s++) { m.Idx.Add(bottom); m.Idx.Add(last + (s + 1) % seg); m.Idx.Add(last + s); }
        m.Build();
        return m;
    }
}

// ------------------------------------------------------------------------------------------------------------ closest points
public static class Closest
{
    /// <summary>Closest point of triangle abc to p. region: 0 = inside the face, 1 = on an edge, 2 = on a corner.</summary>
    public static V3 OnTriangle(V3 p, V3 a, V3 b, V3 c, out int region)
    {
        V3 ab = b - a, ac = c - a, ap = p - a;
        double d1 = Mx.Dot(ab, ap), d2 = Mx.Dot(ac, ap);
        if (d1 <= 0 && d2 <= 0) { region = 2; return a; }
        V3 bp = p - b;
        double d3 = Mx.Dot(ab, bp), d4 = Mx.Dot(ac, bp);
        if (d3 >= 0 && d4 <= d3) { region = 2; return b; }
        double vc = d1 * d4 - d3 * d2;
        if (vc <= 0 && d1 >= 0 && d3 <= 0) { region = 1; return a + ab * (d1 / (d1 - d3)); }
        V3 cp = p - c;
        double d5 = Mx.Dot(ab, cp), d6 = Mx.Dot(ac, cp);
        if (d6 >= 0 && d5 <= d6) { region = 2; return c; }
        double vb = d5 * d2 - d1 * d6;
        if (vb <= 0 && d2 >= 0 && d6 <= 0) { region = 1; return a + ac * (d2 / (d2 - d6)); }
        double va = d3 * d6 - d5 * d4;
        if (va <= 0 && (d4 - d3) >= 0 && (d5 - d6) >= 0) { region = 1; return b + (c - b) * ((d4 - d3) / ((d4 - d3) + (d5 - d6))); }
        double denom = 1.0 / (va + vb + vc);
        region = 0;
        return a + ab * (vb * denom) + ac * (vc * denom);
    }

    /// <summary>Closest points of segments p1q1 and p2q2; returns the distance.</summary>
    public static double SegSeg(V3 p1, V3 q1, V3 p2, V3 q2, out V3 c1, out V3 c2)
    {
        V3 d1 = q1 - p1, d2 = q2 - p2, r = p1 - p2;
        double a = Mx.Dot(d1, d1), e = Mx.Dot(d2, d2), f = Mx.Dot(d2, r);
        double s, t;
        const double eps = 1e-14;
        if (a <= eps && e <= eps) { s = 0; t = 0; }
        else if (a <= eps) { s = 0; t = Mx.Clamp(f / e, 0, 1); }
        else
        {
            double c = Mx.Dot(d1, r);
            if (e <= eps) { t = 0; s = Mx.Clamp(-c / a, 0, 1); }
            else
            {
                double b = Mx.Dot(d1, d2), denom = a * e - b * b;
                s = denom > 1e-14 * a * e ? Mx.Clamp((b * f - c * e) / denom, 0, 1) : 0;
                t = (b * s + f) / e;
                if (t < 0) { t = 0; s = Mx.Clamp(-c / a, 0, 1); }
                else if (t > 1) { t = 1; s = Mx.Clamp((b - c) / a, 0, 1); }
            }
        }
        c1 = p1 + d1 * s;
        c2 = p2 + d2 * t;
        return Mx.Len(c1 - c2);
    }
}
