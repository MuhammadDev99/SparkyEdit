namespace SparkyEdit.PlaybackPipeline.Physics;

using System;
using System.Collections.Generic;

// Rigid body vs triangle meshes: sub-stepped, speculative contacts (no tunnelling), sequential impulses with Coulomb friction, restitution, sleeping.
// One body with mass 1; the colliders are static or moving meshes.

public sealed class PhysicsSettings
{
    public V3 Gravity = new(0, -9.81 * 0.4, 0); // world units / s^2
    public double Restitution = 0.2;
    public double Friction = 0.5;
    public double Drag = 0.05;                  // 1 / s
    public double Fps = 30;
    public double UnitsPerMetre = 0.4;
    public bool Planar;                         // 2D: moves in X / Y and turns about Z only
}

public sealed class BodyDef
{
    public bool Sphere;
    public V3 Half = new(0.2, 0.2, 0.2);        // box half extents
    public double Radius = 0.2;                 // sphere
    public V3 Pos;
    public Q Rot = new();
    public V3 Vel;
    public V3 Ang;                              // rad / s about the world axes (right handed)
}

public struct Pose
{
    public V3 X;
    public Q Rot;
}

public struct ColliderPose
{
    public M3 A;                                // mesh space -> world, column vector convention
    public V3 T;
    public bool Active;
}

public delegate ColliderPose PoseProvider(int collider, int frame);

public struct Contact
{
    public V3 P, N;                             // point on the collider (world), normal from the collider toward the body
    public double S;                            // separation along N (negative = overlap)
    public V3 Vc;                               // velocity of the collider's surface at P
    public V3 T1, T2;
    public double Kn, K1, K2;
    public double Target;
    public double Jn, J1, J2;
}

public sealed class ContactBuf
{
    public Contact[] A = new Contact[64];
    public int N;

    public void Clear() => N = 0;

    public void Add(V3 p, V3 n, double s)
    {
        if (N == A.Length)
            Array.Resize(ref A, N * 2);
        A[N] = default;
        A[N].P = p; A[N].N = n; A[N].S = s;
        N++;
    }
}

public sealed class Body
{
    public bool Sphere;
    public V3 Half;
    public double Radius;
    public V3 X, V, W;
    public Q Rot = new();
    public M3 R = new(), Iinv = new();          // current rotation and world inverse inertia
    public V3 InvIDiag;                         // local inverse inertia (mass is 1)
    public bool Planar;
    public double MinExtent, MaxExtent;
}

public static class BodyContacts
{
    /// <summary>edge / corner contacts whose normal is nearer to sideways than this to the triangle's own normal are seams of a flat surface, not collisions</summary>
    public const double CosMinFeature = 0.3;

    public static void UpdateBodyMatrices(Body b)
    {
        b.R = Mx.ToMatrix(b.Rot);
        M3 d = M3.Zero;
        d.M0 = b.InvIDiag.X; d.M4 = b.InvIDiag.Y; d.M8 = b.InvIDiag.Z;
        b.Iinv = Mx.Mul(Mx.Mul(b.R, d), Mx.Transpose(b.R));
    }

    /// <summary>Adds the contacts of a box (axis aligned in its own frame) against one world space triangle. Points and normals are in the box's frame; see <see cref="ToWorld"/>.</summary>
    public static void BoxTriangle(Body b, V3 wa, V3 wb, V3 wc, double margin, ContactBuf output)
    {
        M3 rt = Mx.Transpose(b.R);
        V3 la = Mx.Mul(rt, wa - b.X), lb = Mx.Mul(rt, wb - b.X), lc = Mx.Mul(rt, wc - b.X);
        V3 h = b.Half;
        V3 tlo = Mx.Min(la, Mx.Min(lb, lc)), thi = Mx.Max(la, Mx.Max(lb, lc));
        if (thi.X < -h.X - margin || tlo.X > h.X + margin || thi.Y < -h.Y - margin || tlo.Y > h.Y + margin || thi.Z < -h.Z - margin || tlo.Z > h.Z + margin)
            return;
        V3 nt = Mx.Cross(lb - la, lc - la);
        double area2 = Mx.Len(nt);
        if (area2 < 1e-14)
            return;
        nt = nt / area2;

        // (a) the box's corners against the triangle
        for (int i = 0; i < 8; i++)
        {
            var c = new V3((i & 1) != 0 ? h.X : -h.X, (i & 2) != 0 ? h.Y : -h.Y, (i & 4) != 0 ? h.Z : -h.Z);
            V3 q = Closest.OnTriangle(c, la, lb, lc, out int region);
            V3 dv = c - q;
            double d = Mx.Len(dv);
            if (d > margin)
                continue;
            V3 n;
            double s;
            if (region == 0 || d < 1e-9)
            {
                double sg = Mx.Dot(-q, nt) >= 0 ? 1.0 : -1.0; // which side of the triangle the box's centre is on
                n = nt * sg;
                s = Mx.Dot(dv, n);
            }
            else
            {
                n = dv / d;
                s = d;
                if (Math.Abs(Mx.Dot(n, nt)) < CosMinFeature || Mx.Dot(n, -q) <= 0)
                    continue;
            }
            if (s > margin)
                continue;
            output.Add(q, n, s);
        }

        // (b) the triangle's corners against the box
        for (int i = 0; i < 3; i++)
        {
            V3 p = i == 0 ? la : (i == 1 ? lb : lc);
            var cl = new V3(Mx.Clamp(p.X, -h.X, h.X), Mx.Clamp(p.Y, -h.Y, h.Y), Mx.Clamp(p.Z, -h.Z, h.Z));
            V3 dv = cl - p;
            double d = Mx.Len(dv);
            V3 n;
            double s;
            if (d < 1e-12) // inside (or on) the box: leave through the nearest face
            {
                double px = h.X - Math.Abs(p.X), py = h.Y - Math.Abs(p.Y), pz = h.Z - Math.Abs(p.Z);
                if (px <= py && px <= pz) { n = new V3(p.X >= 0 ? -1.0 : 1.0, 0, 0); s = -px; }
                else if (py <= pz) { n = new V3(0, p.Y >= 0 ? -1.0 : 1.0, 0); s = -py; }
                else { n = new V3(0, 0, p.Z >= 0 ? -1.0 : 1.0); s = -pz; }
            }
            else
            {
                if (d > margin)
                    continue;
                n = dv / d;
                s = d;
                if (Math.Abs(Mx.Dot(n, nt)) < CosMinFeature || Mx.Dot(n, -p) <= 0)
                    continue;
            }
            output.Add(p, n, s);
        }

        // (c) the box's edges against the triangle's edges
        for (int axis = 0; axis < 3; axis++)
        {
            for (int k = 0; k < 4; k++)
            {
                double sa = (k & 1) != 0 ? 1.0 : -1.0, sb = (k & 2) != 0 ? 1.0 : -1.0;
                V3 e0, e1;
                if (axis == 0) { e0 = new V3(-h.X, sa * h.Y, sb * h.Z); e1 = new V3(h.X, sa * h.Y, sb * h.Z); }
                else if (axis == 1) { e0 = new V3(sa * h.X, -h.Y, sb * h.Z); e1 = new V3(sa * h.X, h.Y, sb * h.Z); }
                else { e0 = new V3(sa * h.X, sb * h.Y, -h.Z); e1 = new V3(sa * h.X, sb * h.Y, h.Z); }
                for (int j = 0; j < 3; j++)
                {
                    V3 ta = j == 0 ? la : (j == 1 ? lb : lc);
                    V3 tb = j == 0 ? lb : (j == 1 ? lc : la);
                    double d = Closest.SegSeg(e0, e1, ta, tb, out V3 cb, out V3 ct2);
                    if (d > margin || d < 1e-9)
                        continue;
                    V3 n = (cb - ct2) / d;
                    if (Math.Abs(Mx.Dot(n, nt)) < CosMinFeature || Mx.Dot(n, -ct2) <= 0)
                        continue;
                    output.Add(ct2, n, d);
                }
            }
        }
    }

    /// <summary>A contact's point and normal go from the box's frame back to the world.</summary>
    public static void ToWorld(Body b, ContactBuf buf, int from)
    {
        for (int i = from; i < buf.N; i++)
        {
            buf.A[i].P = b.X + Mx.Mul(b.R, buf.A[i].P);
            buf.A[i].N = Mx.Mul(b.R, buf.A[i].N);
        }
    }

    public static void SphereTriangle(Body b, V3 wa, V3 wb, V3 wc, double margin, ContactBuf output)
    {
        V3 q = Closest.OnTriangle(b.X, wa, wb, wc, out _);
        V3 dv = b.X - q;
        double d = Mx.Len(dv);
        double s = d - b.Radius;
        if (s > margin)
            return;
        V3 n;
        if (d > 1e-9)
            n = dv / d;
        else
        {
            n = Mx.Norm(Mx.Cross(wb - wa, wc - wa));
            if (Mx.Len(n) < 0.5)
                return;
        }
        output.Add(q, n, s);
    }
}

public sealed class PhysicsSimulation
{
    public PhysicsSettings St = new();
    public BodyDef Def = new();
    public IReadOnlyList<Mesh> Meshes = [];
    public PoseProvider PoseOf = (_, _) => default;
    public int StartFrame;                      // the body is held until this frame (the effect's start delay)
    public int MaxContacts = 24;
    public int Iterations = 10;

    private readonly List<Pose> _poses = [];    // _poses[f] = pose at the start of frame f (frame 0 = the initial pose)
    private readonly List<V3> _velocities = [];
    private readonly Body _body = new();
    private bool _asleep;
    private int _restFrames;
    private ColliderPose[] _prev = [];
    private bool _hasPrev;
    private readonly ContactBuf _contacts = new();
    private readonly List<int> _tris = [];
    private ColliderPose[] _cur = [], _nxt = [];

    public int FramesDone => _poses.Count - 1;

    public void Init(BodyDef d, PhysicsSettings s, IReadOnlyList<Mesh> meshes, PoseProvider provider)
    {
        Def = d; St = s; Meshes = meshes; PoseOf = provider;
        Body body = _body;
        body.Sphere = d.Sphere;
        body.Half = d.Half;
        body.Radius = d.Radius;
        body.X = d.Pos; body.Rot = Mx.Norm(d.Rot); body.V = d.Vel; body.W = d.Ang;
        body.Planar = s.Planar;
        if (d.Sphere)
        {
            double i = 2.0 / 5.0 * d.Radius * d.Radius;
            body.InvIDiag = new V3(1 / i, 1 / i, 1 / i);
            body.MinExtent = d.Radius; body.MaxExtent = d.Radius;
        }
        else
        {
            V3 e = d.Half * 2.0;
            body.InvIDiag = new V3(12.0 / (e.Y * e.Y + e.Z * e.Z), 12.0 / (e.X * e.X + e.Z * e.Z), 12.0 / (e.X * e.X + e.Y * e.Y));
            body.MinExtent = Math.Min(d.Half.X, Math.Min(d.Half.Y, d.Half.Z));
            body.MaxExtent = Mx.Len(d.Half);
        }
        if (body.Planar)
        {
            body.InvIDiag.X = 0; body.InvIDiag.Y = 0;
            body.V.Z = 0; body.X.Z = d.Pos.Z;
            body.W.X = 0; body.W.Y = 0;
        }
        BodyContacts.UpdateBodyMatrices(body);
        _poses.Clear();
        _poses.Add(new Pose { X = body.X, Rot = body.Rot });
        _velocities.Clear();
        _velocities.Add(body.V);
        _asleep = false;
        _restFrames = 0;
        _hasPrev = false;
        _prev = [];
    }

    /// <summary>Pose at the start of frame f (frames are simulated one after the other and kept).</summary>
    public Pose PoseAt(int f)
    {
        if (f < 0) f = 0;
        while (_poses.Count <= f)
            StepFrame(_poses.Count - 1);
        return _poses[f];
    }

    public V3 VelocityAt(int f)
    {
        PoseAt(f);
        return _velocities[f];
    }

    private void StepFrame(int f)
    {
        if (f < StartFrame)
        {
            _poses.Add(_poses[^1]);
            _velocities.Add(_body.V);
            return;
        }
        double fdt = 1.0 / St.Fps;
        int nc = Meshes.Count;
        if (_cur.Length != nc) { _cur = new ColliderPose[nc]; _nxt = new ColliderPose[nc]; }
        for (int i = 0; i < nc; i++)
        {
            _cur[i] = PoseOf(i, f);
            _nxt[i] = PoseOf(i, f + 1);
            if (_cur[i].Active && !_nxt[i].Active) _nxt[i] = _cur[i];   // gone next frame: held for this one
            if (!_cur[i].Active && _nxt[i].Active) _cur[i] = _nxt[i];
        }

        if (_asleep)
        {
            bool moved = false;
            for (int i = 0; i < nc && !moved; i++)
            {
                bool hadPrev = _hasPrev && _prev.Length > i;
                if (_cur[i].Active != (hadPrev && _prev[i].Active)) moved = true;
                else if (_cur[i].Active && hadPrev)
                {
                    for (int k = 0; k < 9; k++)
                        if (Math.Abs(_nxt[i].A[k] - _prev[i].A[k]) > 1e-9) moved = true;
                    if (Mx.Len(_nxt[i].T - _prev[i].T) > 1e-9) moved = true;
                }
            }
            _prev = (ColliderPose[])_nxt.Clone(); _hasPrev = true;
            if (!moved)
            {
                _poses.Add(_poses[^1]);
                _velocities.Add(new V3());
                return;
            }
            _asleep = false;
            _restFrames = 0;
        }
        _prev = (ColliderPose[])_nxt.Clone(); _hasPrev = true;

        // how many sub steps: no more than half of the smallest size per step, even for the fastest point of the body
        double speed = Mx.Len(_body.V) + Mx.Len(_body.W) * _body.MaxExtent;
        double travel = (speed + Mx.Len(St.Gravity) * fdt) * fdt;
        int n = (int)Math.Ceiling(travel / (0.5 * _body.MinExtent));
        n = Math.Max(8, Math.Min(n, 128));
        double dt = fdt / n;
        bool touched = false;
        for (int k = 0; k < n; k++)
        {
            double tau = (double)k / n;
            if (SubStep(dt, tau))
                touched = true;
        }

        double sp = Mx.Len(_body.V) + Mx.Len(_body.W) * _body.MaxExtent;
        if (touched && sp < 0.02 * St.UnitsPerMetre * 1.0)
            _restFrames++;
        else
            _restFrames = 0;
        if (_restFrames >= 5)
        {
            _asleep = true;
            _body.V = new V3(); _body.W = new V3();
        }
        _poses.Add(new Pose { X = _body.X, Rot = _body.Rot });
        _velocities.Add(_body.V);
    }

    private static ColliderPose Lerp(ColliderPose a, ColliderPose b, double t)
    {
        var r = new ColliderPose { A = M3.Zero };
        for (int i = 0; i < 9; i++) r.A[i] = a.A[i] + (b.A[i] - a.A[i]) * t;
        r.T = a.T + (b.T - a.T) * t;
        r.Active = a.Active;
        return r;
    }

    private bool SubStep(double dt, double tau)
    {
        Body b = _body;
        b.V = b.V + St.Gravity * dt;
        double damp = Math.Exp(-St.Drag * dt);
        b.V = b.V * damp;
        b.W = b.W * Math.Exp(-St.Drag * 2.0 * dt);

        double slop = 0.005 * b.MinExtent;
        double reach = (Mx.Len(b.V) + Mx.Len(b.W) * b.MaxExtent) * dt;
        double margin = 2.0 * slop + reach * 1.25;

        GatherContacts(tau, margin);
        Solve(dt, slop);

        b.X = b.X + b.V * dt;
        Q dq = Mx.Mul(new Q(0, b.W.X * dt * 0.5, b.W.Y * dt * 0.5, b.W.Z * dt * 0.5), b.Rot);
        b.Rot = Mx.Norm(new Q(b.Rot.W + dq.W, b.Rot.X + dq.X, b.Rot.Y + dq.Y, b.Rot.Z + dq.Z));
        if (b.Planar)
        {
            b.X.Z = Def.Pos.Z;
            // keep only the turn about Z
            double ang = 2.0 * Math.Atan2(b.Rot.Z, b.Rot.W);
            b.Rot = new Q(Math.Cos(ang * 0.5), 0, 0, Math.Sin(ang * 0.5));
            b.W.X = 0; b.W.Y = 0; b.V.Z = 0;
        }
        BodyContacts.UpdateBodyMatrices(b);
        for (int i = 0; i < _contacts.N; i++)
            if (_contacts.A[i].S <= slop * 2.0)
                return true;
        return false;
    }

    private void GatherContacts(double tau, double margin)
    {
        Body b = _body;
        _contacts.Clear();
        V3 ext = b.Sphere ? new V3(b.Radius, b.Radius, b.Radius) : new V3(0, 0, 0);
        if (!b.Sphere)
        {
            // box bounds in the world: |R| * half
            double ex = Math.Abs(b.R.M0) * b.Half.X + Math.Abs(b.R.M1) * b.Half.Y + Math.Abs(b.R.M2) * b.Half.Z;
            double ey = Math.Abs(b.R.M3_) * b.Half.X + Math.Abs(b.R.M4) * b.Half.Y + Math.Abs(b.R.M5) * b.Half.Z;
            double ez = Math.Abs(b.R.M6) * b.Half.X + Math.Abs(b.R.M7) * b.Half.Y + Math.Abs(b.R.M8) * b.Half.Z;
            ext = new V3(ex, ey, ez);
        }
        var mg = new V3(margin, margin, margin);
        V3 blo = b.X - ext - mg, bhi = b.X + ext + mg;

        for (int ci = 0; ci < Meshes.Count; ci++)
        {
            Mesh mesh = Meshes[ci];
            if (!_cur[ci].Active || mesh.TriCount == 0)
                continue;
            ColliderPose cp = Lerp(_cur[ci], _nxt[ci], tau);
            if (!Mx.Inverse(cp.A, out M3 ai))
                continue;

            // body bounds -> collider space
            var qlo = new V3(1e300, 1e300, 1e300);
            var qhi = new V3(-1e300, -1e300, -1e300);
            for (int c = 0; c < 8; c++)
            {
                var corner = new V3((c & 1) != 0 ? bhi.X : blo.X, (c & 2) != 0 ? bhi.Y : blo.Y, (c & 4) != 0 ? bhi.Z : blo.Z);
                V3 l = Mx.Mul(ai, corner - cp.T);
                qlo = Mx.Min(qlo, l); qhi = Mx.Max(qhi, l);
            }
            if (qhi.X < mesh.Lo.X || qlo.X > mesh.Hi.X || qhi.Y < mesh.Lo.Y || qlo.Y > mesh.Hi.Y || qhi.Z < mesh.Lo.Z || qlo.Z > mesh.Hi.Z)
                continue;
            _tris.Clear();
            mesh.Query(qlo, qhi, _tris);
            if (_tris.Count == 0)
                continue;

            bool still = true;
            for (int k = 0; k < 9; k++)
                if (_cur[ci].A[k] != _nxt[ci].A[k]) still = false;
            if (_cur[ci].T.X != _nxt[ci].T.X || _cur[ci].T.Y != _nxt[ci].T.Y || _cur[ci].T.Z != _nxt[ci].T.Z) still = false;
            M3 dA = Mx.Sub(_nxt[ci].A, _cur[ci].A);
            V3 dT = _nxt[ci].T - _cur[ci].T;

            int from = _contacts.N;
            for (int ti = 0; ti < _tris.Count; ti++)
            {
                int t = _tris[ti];
                V3 wa = Mx.Mul(cp.A, mesh.V[mesh.Idx[t * 3]]) + cp.T;
                V3 wb = Mx.Mul(cp.A, mesh.V[mesh.Idx[t * 3 + 1]]) + cp.T;
                V3 wc = Mx.Mul(cp.A, mesh.V[mesh.Idx[t * 3 + 2]]) + cp.T;
                if (b.Sphere)
                    BodyContacts.SphereTriangle(b, wa, wb, wc, margin, _contacts);
                else
                {
                    int f0 = _contacts.N;
                    BodyContacts.BoxTriangle(b, wa, wb, wc, margin, _contacts);
                    BodyContacts.ToWorld(b, _contacts, f0);
                }
            }
            if (!still)
            {
                for (int i = from; i < _contacts.N; i++)
                {
                    V3 local = Mx.Mul(ai, _contacts.A[i].P - cp.T);
                    _contacts.A[i].Vc = (Mx.Mul(dA, local) + dT) * St.Fps;
                }
            }
        }

        if (b.Planar)
        {
            // only sideways contacts count, and they act in the plane
            int w = 0;
            for (int i = 0; i < _contacts.N; i++)
            {
                V3 n = _contacts.A[i].N;
                if (n.Z * n.Z > 0.25) continue;
                n.Z = 0;
                double l = Mx.Len(n);
                if (l < 1e-9) continue;
                _contacts.A[i].N = n / l;
                _contacts.A[w++] = _contacts.A[i];
            }
            _contacts.N = w;
        }

        Prune(b.MinExtent * 0.12);
    }

    /// <summary>Keeps the nearest contacts, and only one of those that sit on top of each other.</summary>
    private void Prune(double cell)
    {
        int count = _contacts.N;
        if (count <= 1)
            return;
        Contact[] a = _contacts.A;
        // stable insertion sort by separation (the number of contacts is small)
        for (int i = 1; i < count; i++)
        {
            Contact key = a[i];
            int j = i - 1;
            while (j >= 0 && a[j].S > key.S)
            {
                a[j + 1] = a[j];
                j--;
            }
            a[j + 1] = key;
        }
        int w = 0;
        int cap = _body.Sphere ? 8 : MaxContacts;
        for (int i = 0; i < count && w < cap; i++)
        {
            bool dup = false;
            for (int j = 0; j < w; j++)
            {
                if (Mx.Len(a[i].P - a[j].P) < cell && Mx.Dot(a[i].N, a[j].N) > 0.9) { dup = true; break; }
            }
            if (!dup)
                a[w++] = a[i];
        }
        _contacts.N = w;
    }

    private static void Tangents(V3 n, out V3 t1, out V3 t2)
    {
        V3 a = Math.Abs(n.X) < 0.7 ? new V3(1, 0, 0) : new V3(0, 1, 0);
        t1 = Mx.Norm(Mx.Cross(n, a));
        t2 = Mx.Cross(n, t1);
    }

    private double EffMass(V3 dir, V3 r)
    {
        V3 rn = Mx.Cross(r, dir);
        return 1.0 + Mx.Dot(Mx.Cross(Mx.Mul(_body.Iinv, rn), r), dir);
    }

    private void Solve(double dt, double slop)
    {
        Body b = _body;
        int count = _contacts.N;
        if (count == 0)
            return;
        double thr = 0.5 * St.UnitsPerMetre;      // bounces slower than half a metre per second do not happen
        double maxPush = 1.0 * St.UnitsPerMetre;
        for (int i = 0; i < count; i++)
        {
            ref Contact c = ref _contacts.A[i];
            V3 r = c.P - b.X;
            Tangents(c.N, out c.T1, out c.T2);
            if (b.Planar) { c.T1 = new V3(0, 0, 1); c.T2 = Mx.Cross(c.N, c.T1); }
            c.Kn = EffMass(c.N, r);
            c.K1 = EffMass(c.T1, r);
            c.K2 = EffMass(c.T2, r);
            V3 vrel = b.V + Mx.Cross(b.W, r) - c.Vc;
            double vn0 = Mx.Dot(vrel, c.N);
            double bas;
            if (c.S > 0) bas = -c.S / dt;
            else bas = (-c.S > slop) ? Math.Min(maxPush, 0.2 * (-c.S - slop) / dt) : 0.0;
            double bounce = (vn0 < -thr && c.S + vn0 * dt <= slop) ? -St.Restitution * vn0 : 0.0;
            c.Target = bounce > 0.0 ? Math.Max(bas, bounce) : bas;
            c.Jn = 0; c.J1 = 0; c.J2 = 0;
        }
        for (int it = 0; it < Iterations; it++)
        {
            for (int i = 0; i < count; i++)
            {
                ref Contact c = ref _contacts.A[i];
                V3 r = c.P - b.X;
                V3 vrel = b.V + Mx.Cross(b.W, r) - c.Vc;
                double vn = Mx.Dot(vrel, c.N);
                double dl = (c.Target - vn) / c.Kn;
                double acc = Math.Max(0.0, c.Jn + dl);
                dl = acc - c.Jn;
                c.Jn = acc;
                if (dl != 0.0)
                    Apply(c.N * dl, r);

                if (c.S <= slop * 2.0)
                {
                    double maxF = St.Friction * c.Jn;
                    vrel = b.V + Mx.Cross(b.W, r) - c.Vc;
                    double d1 = -Mx.Dot(vrel, c.T1) / c.K1, d2 = -Mx.Dot(vrel, c.T2) / c.K2;
                    double n1 = c.J1 + d1, n2 = c.J2 + d2;
                    double mag = Math.Sqrt(n1 * n1 + n2 * n2);
                    if (mag > maxF && mag > 0) { n1 *= maxF / mag; n2 *= maxF / mag; }
                    d1 = n1 - c.J1; d2 = n2 - c.J2;
                    c.J1 = n1; c.J2 = n2;
                    if (d1 != 0.0 || d2 != 0.0)
                        Apply(c.T1 * d1 + c.T2 * d2, r);
                }
            }
        }
    }

    private void Apply(V3 p, V3 r)
    {
        _body.V = _body.V + p;
        _body.W = _body.W + Mx.Mul(_body.Iinv, Mx.Cross(r, p));
        if (_body.Planar) { _body.V.Z = 0; _body.W.X = 0; _body.W.Y = 0; }
    }
}
