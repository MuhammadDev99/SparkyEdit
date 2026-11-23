namespace SparkyEdit.PlaybackPipeline.Physics;

using SparkyEdit.AssetPanel;
using SparkyEdit.EffectsPanel;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;

/// <summary>
/// The Physics effect. The clip falls under gravity and is stopped by the other clips of the same timeline (3D objects, models, and video / image / text layers; flat 2D clips collide with flat 2D clips only).
/// Like tracking (<see cref="SparkyEdit.Tracking.TrackOffset"/>) the result is ADDED on top of the clip's own Position and Rotation whenever the clip is drawn (<see cref="SceneBuilder.Param"/>):
/// final = keyed(f) + (simulated(f) - simulated(0)). The keys the user made stay theirs: place the clip where it starts and the physics takes it from there.
/// The simulation runs from the clip's first frame to the asked frame (frames are simulated one after the other and kept), once per "situation": it is worked out again when the effect, the clip's starting pose
/// or any other clip of the timeline changes (effects are immutable objects swapped on every edit, so a reference check is enough).
/// World units: 1 metre = <see cref="ScenePolicy.ModelUnitWorld"/> world units, +Y up. The Position Y parameter points down (<see cref="ScenePolicy.PositionYPointsDown"/>).
/// v1 limits: two physics clips collide one way only (the one that starts lower is not pushed by the higher one, see ComesBefore), the body's scale and anchor are read at the first frame, a model is a box for the body (its real triangles for the things it hits), a 2D layer is its rectangle (alpha is ignored).
/// </summary>
public static class PhysicsOffset
{
    private sealed class Collider
    {
        public required TlClip Clip;
        public required Mesh Mesh;
        public bool FlatBox;   // a flat layer seen by a flat body: a box in the canvas plane
        public bool IsGround;  // the ground plane of the effect (not a clip)
        public double GroundY;
    }

    private sealed class Entry
    {
        public long Signature;
        public PhysicsSimulation Sim = new();
        public double CanvasWorldW, CanvasWorldH;
        public bool Flat;
        public V3 Start;
        public readonly List<double> Ex = [], Ey = [], Ez = [];
    }

    private static readonly Dictionary<int, Entry> Cache = [];
    private static readonly object Gate = new();

    /// <summary>While set, <see cref="SceneBuilder.Param"/> adds nothing for this clip: the clip's own pose (what the physics starts from) is being read.</summary>
    [ThreadStatic]
    private static TlClip? _suppressed;

    // ------------------------------------------------------------------------------------------------------ what the scene builder calls

    /// <summary><paramref name="position"/> with the physics displacement added (Position units: percent of the canvas X / Y, Z in units). Unchanged for a clip without a Physics effect.</summary>
    public static ParamValue ApplyPosition(TlClip clip, int localFrame, ParamValue position, EffectScrubSession? scrub)
    {
        if (ReferenceEquals(_suppressed, clip) || !FindEffect(clip, out EffectRef fx))
            return position;

        lock (Gate)
        {
            Entry? entry = Resolve(clip, fx, scrub);
            if (entry == null)
                return position;

            Pose p = entry.Sim.PoseAt(FrameOf(clip, localFrame));
            V3 d = p.X - entry.Start;
            double dx = d.X / entry.CanvasWorldW * 100.0 / ScenePolicy.PositionPercentOfCanvas;
            double dy = d.Y / entry.CanvasWorldH * 100.0 / ScenePolicy.PositionPercentOfCanvas * (ScenePolicy.PositionYPointsDown ? -1.0 : 1.0);
            double dz = entry.Flat ? 0.0 : d.Z / ScenePolicy.PositionZWorldPerUnit;
            return new ParamValue(position.X + dx, position.Y + dy, position.Z + dz, position.W);
        }
    }

    /// <summary><paramref name="rotation"/> with the turn of the body added (degrees). Unchanged for a clip without a Physics effect.</summary>
    public static ParamValue ApplyRotation(TlClip clip, int localFrame, ParamValue rotation, EffectScrubSession? scrub)
    {
        if (ReferenceEquals(_suppressed, clip) || !FindEffect(clip, out EffectRef fx))
            return rotation;

        lock (Gate)
        {
            Entry? entry = Resolve(clip, fx, scrub);
            if (entry == null)
                return rotation;

            int f = FrameOf(clip, localFrame);
            EnsureEuler(entry, f);
            double rx = entry.Flat ? 0.0 : entry.Ex[f] - entry.Ex[0];
            double ry = entry.Flat ? 0.0 : entry.Ey[f] - entry.Ey[0];
            double rz = entry.Ez[f] - entry.Ez[0];
            return new ParamValue(rotation.X + rx, rotation.Y + ry, rotation.Z + rz, rotation.W);
        }
    }

    private static int FrameOf(TlClip clip, int localFrame) => Math.Clamp(localFrame, 0, Math.Max(0, clip.Duration));

    /// <summary>True when the clip can carry the effect: a video, image or text clip, a built-in cube / sphere, or an imported model.</summary>
    public static bool CanCarry(TlClip clip)
    {
        switch (clip.Type)
        {
            case ClipType.Video:
            case ClipType.Project:
            case ClipType.Image:
            case ClipType.Text:
            case ClipType.Sequence:   // the whole sequence falls as one slab (its canvas rectangle); everything inside moves with it
                return true;
            case ClipType.ThreeD:
                return clip.Asset is ModelAsset || clip.Asset is PrimitiveAsset { Shape: PrimitiveShape.Cube or PrimitiveShape.Sphere };
            default:
                return false;
        }
    }

    // ------------------------------------------------------------------------------------------------------ resolving

    private static bool FindEffect(TlClip clip, out EffectRef fx)
    {
        fx = default;
        if (!clip.FxEnabled || clip.Effects == null)
            return false;
        for (int i = 0; i < clip.Effects.Items.Count; i++)
        {
            EffectInstance inst = clip.Effects.Items[i];
            if (inst.Enabled && EffectLibrary.Find(inst.Ref.DefId) is { IsPhysics: true })
            {
                fx = inst.Ref;
                // the Scene Viewer's "Physics start pose" switch: every physics clip is paused, so the viewers draw it (and their handles sit) where its own Position / Rotation put it, and those can be edited
                if (SceneSettings.ShowPhysicsStart)
                    return false;
                return CanCarry(clip) && clip.Asset != null && clip.Track?.Timeline != null;
            }
        }
        return false;
    }

    private static double Number(TlClip clip, EffectRef fx, string key, EffectScrubSession? scrub)
        => SceneBuilder.ParamCore(clip, fx, key, 0, scrub).X;

    private static Entry? Resolve(TlClip clip, EffectRef fx, EffectScrubSession? scrub)
    {
        Timeline timeline = clip.Track.Timeline;
        EffectRef transform = EffectRegistry.Transform.Ref;
        if (!ClipEffects.IsEnabled(clip.Effects, transform))
            return null;

        int cw = Math.Max(1, timeline.Width), ch = Math.Max(1, timeline.Height);
        double cWorldH = ScenePolicy.CanvasWorldHeight;
        double cWorldW = cWorldH * cw / ch;
        double fps = Math.Max(1.0, timeline.FrameRate.ToFps());
        double upm = ScenePolicy.ModelUnitWorld;

        // the effect's parameters (read at the clip's first frame: they are not animated)
        double gravity = Number(clip, fx, "gravity", scrub);
        double bounce = Math.Clamp(Number(clip, fx, "bounce", scrub), 0.0, 1.0);
        double friction = Math.Max(0.0, Number(clip, fx, "friction", scrub));
        double drag = Math.Max(0.0, Number(clip, fx, "drag", scrub));
        double groundLevel = Number(clip, fx, "groundlevel", scrub);
        double vx = Number(clip, fx, "vx", scrub), vy = Number(clip, fx, "vy", scrub), vz = Number(clip, fx, "vz", scrub);
        double sx = Number(clip, fx, "spinx", scrub), sy = Number(clip, fx, "spiny", scrub), sz = Number(clip, fx, "spinz", scrub);
        double delay = Math.Max(0.0, Number(clip, fx, "delay", scrub));

        // the body, from the clip's own pose at its first frame (without what the physics adds)
        bool threeD = RenderMode.IsThreeD(clip, 0);
        bool flat = !threeD;
        (int sw, int sh) = SceneBuilder.SourceSize(clip.Asset!);
        if (sw <= 0 || sh <= 0) { sw = cw; sh = ch; }
        (double lw, double lh) = SceneBuilder.LayerWorldSizeOf(clip.Asset!, sw, sh, cw, ch, cWorldW, cWorldH);

        BodyDef body;
        Matrix4x4 m;
        ParamValue rotation;
        TlClip? before = _suppressed;
        _suppressed = clip;
        try
        {
            body = BuildBody(clip, lw, lh, cWorldW, cWorldH, scrub, flat, out m);
            rotation = SceneBuilder.Param(clip, transform, "rotation", 0, scrub);
        }
        finally
        {
            _suppressed = before;
        }

        M3 r0 = flat ? Mx.RotationFromEuler(0, 0, rotation.Z) : Mx.RotationFromEuler(rotation.X, rotation.Y, rotation.Z);
        body.Rot = Mx.FromMatrix(r0);
        body.Pos = new V3(m.M41, m.M42, m.M43);
        body.Vel = new V3(vx, vy, vz) * upm;
        const double d2r = Math.PI / 180.0;
        body.Ang = new V3(sx, sy, sz) * d2r;
        if (flat)
        {
            body.Vel.Z = 0.0;
            body.Ang.X = 0.0; body.Ang.Y = 0.0;
        }

        var settings = new PhysicsSettings
        {
            Gravity = new V3(0, -gravity * upm, 0),
            Restitution = bounce,
            Friction = friction,
            Drag = drag,
            Fps = fps,
            UnitsPerMetre = upm,
            Planar = flat,
        };

        double groundY = Number(clip, fx, "ground", scrub) != 0.0 ? -groundLevel / 100.0 * cWorldH : double.NaN;
        long signature = Signature(clip, timeline, body, settings, delay, groundY, scrub, cWorldW, cWorldH);
        if (Cache.TryGetValue(clip.Id, out Entry? known) && known.Signature == signature)
            return known;

        // something changed: the colliders are found again and the simulation starts over
        List<Collider> colliders = FindColliders(clip, threeD);
        if (!double.IsNaN(groundY))
            colliders.Add(new Collider { Clip = clip, Mesh = GroundMesh, IsGround = true, GroundY = groundY });

        if (Cache.Count > 64)
            Cache.Clear();

        var entry = new Entry { Signature = signature, CanvasWorldW = cWorldW, CanvasWorldH = cWorldH, Flat = flat, Start = body.Pos };
        TlClip owner = clip;
        EffectScrubSession? scrubCopy = scrub;
        entry.Sim.StartFrame = (int)Math.Round(delay * fps);
        entry.Sim.Init(body, settings, colliders.ConvertAll(c => c.Mesh), (index, f) => ColliderPoseAt(owner, colliders[index], f, scrubCopy, cWorldW, cWorldH, cw, ch));
        Cache[clip.Id] = entry;
        return entry;
    }

    private static void EnsureEuler(Entry entry, int f)
    {
        while (entry.Ex.Count <= f)
        {
            int k = entry.Ex.Count;
            M3 r = Mx.ToMatrix(entry.Sim.PoseAt(k).Rot);
            Mx.EulerFromRotation(r, out double x, out double y, out double z);
            if (k > 0)
            {
                x = Mx.UnwrapDegrees(entry.Ex[k - 1], x);
                y = Mx.UnwrapDegrees(entry.Ey[k - 1], y);
                z = Mx.UnwrapDegrees(entry.Ez[k - 1], z);
            }
            entry.Ex.Add(x); entry.Ey.Add(y); entry.Ez.Add(z);
        }
    }

    // ------------------------------------------------------------------------------------------------------ the body

    private sealed class Boxed(Vector3 value)
    {
        public readonly Vector3 Value = value;
    }

    private static readonly ConditionalWeakTable<ModelAsset, Boxed> ModelBoxes = new();

    /// <summary>The body's size from its clip matrix at the first frame: a box (or a sphere for a built-in sphere), plus the matrix (its translation is where the body's middle is).</summary>
    private static BodyDef BuildBody(TlClip clip, double lw, double lh, double cWorldW, double cWorldH, EffectScrubSession? scrub, bool flat, out Matrix4x4 m)
    {
        var def = new BodyDef();
        if (clip.Asset is PrimitiveAsset primitive)
        {
            m = SceneBuilder.MeshMatrix(primitive.Shape, clip, 0, lw, lh, cWorldW, cWorldH, scrub);
            double ax = RowLength(m, 0), ay = RowLength(m, 1), az = RowLength(m, 2);
            if (primitive.Shape == PrimitiveShape.Sphere)
            {
                def.Sphere = true;
                def.Radius = 0.5 * (ax + ay + az) / 3.0;
            }
            else
            {
                def.Half = new V3(0.5 * ax, 0.5 * ay, 0.5 * az);
            }
            return def;
        }

        if (clip.Asset is ModelAsset model)
        {
            m = SceneBuilder.MeshMatrix(PrimitiveShape.Cube, clip, 0, lw, lh, cWorldW, cWorldH, scrub, extraScale: ModelImporter.DiameterOf(model) * Math.Max(1e-6, model.SizeMultiplier));
            double ax = RowLength(m, 0), ay = RowLength(m, 1), az = RowLength(m, 2);
            // the model is stored centred and fitted to a sphere of diameter 1: its bounding box in that space is size * 0.5 / radius
            Vector3 h = ModelBoxes.GetValue(model, mdl =>
            {
                Vector3 box = new(0.35f, 0.35f, 0.35f);
                if (ModelImporter.TryLoad(mdl, out _) is { } data && data.Radius > 1e-9f)
                    box = data.Size * 0.5f * (0.5f / data.Radius);
                return new Boxed(box);
            }).Value;
            def.Half = new V3(h.X * ax, h.Y * ay, h.Z * az);
            return def;
        }

        // a video / image / text layer: its rectangle as a thin slab
        m = SceneBuilder.ClipMatrix(clip, 0, lw, lh, cWorldW, cWorldH, scrub, applyPin: false, bakeRotation: false, flat: flat);
        double hx = 0.5 * RowLength(m, 0), hy = 0.5 * RowLength(m, 1);
        def.Half = new V3(hx, hy, Math.Max(1e-3, 0.02 * Math.Min(hx, hy)));
        return def;
    }

    private static double RowLength(Matrix4x4 m, int row) => row switch
    {
        0 => Math.Sqrt((double)m.M11 * m.M11 + (double)m.M12 * m.M12 + (double)m.M13 * m.M13),
        1 => Math.Sqrt((double)m.M21 * m.M21 + (double)m.M22 * m.M22 + (double)m.M23 * m.M23),
        _ => Math.Sqrt((double)m.M31 * m.M31 + (double)m.M32 * m.M32 + (double)m.M33 * m.M33),
    };

    // ------------------------------------------------------------------------------------------------------ the colliders

    private static Mesh? _cube, _sphere, _quad, _flatBox, _ground;
    private static readonly ConditionalWeakTable<ModelData, Mesh> ModelMeshes = new();

    private static Mesh UnitCube => _cube ??= Mesh.MakeBox(new V3(0.5, 0.5, 0.5));
    private static Mesh UnitSphere => _sphere ??= Mesh.MakeSphere(0.5, 24, 12);
    private static Mesh UnitQuad => _quad ??= Mesh.MakeQuad(0.5, 0.5);
    private static Mesh UnitFlatBox => _flatBox ??= Mesh.MakeBox(new V3(0.5, 0.5, 0.5)); // a flat layer is a slab through the canvas plane: its z is 1 world unit thick
    private static Mesh GroundMesh => _ground ??= Mesh.MakeBox(new V3(100, 0.5, 100));

    private static Mesh MeshOfModel(ModelData data)
    {
        return ModelMeshes.GetValue(data, d =>
        {
            var mesh = new Mesh();
            Vector3 centre = d.Center;
            float k = d.Radius > 1e-9f ? 0.5f / d.Radius : 1f;
            foreach (ModelPart part in d.Parts)
            {
                int offset = mesh.V.Count;
                foreach (Vector3 p in part.Positions)
                {
                    Vector3 u = (p - centre) * k;
                    mesh.V.Add(new V3(u.X, u.Y, u.Z));
                }
                foreach (int i in part.Indices)
                    mesh.Idx.Add(offset + i);
            }
            mesh.Build();
            return mesh;
        });
    }

    /// <summary>The other clips of the timeline the body can hit: in the 3D scene for a 3D body, flat layers for a flat one. Another Physics clip counts only when it comes first in the fixed order (see ComesBefore).</summary>
    private static List<Collider> FindColliders(TlClip body, bool bodyThreeD)
    {
        var list = new List<Collider>();
        foreach (TlClip c in body.Track.Timeline.Clips)
        {
            if (ReferenceEquals(c, body) || !c.IsEnabled || c.Track is { IsEnabled: false } || c.Asset == null)
                continue;
            // another Physics clip is a moving collider (it is drawn where ITS simulation puts it) only when it comes first in a fixed order, so two clips never wait for each other:
            // the one that starts lower on the canvas is simulated without the other (it is the floor of the pair), the higher one lands on it. The lower one is not pushed by the higher one.
            if (FindEffect(c, out _) && !ComesBefore(c, body))
                continue;

            switch (c.Type)
            {
                case ClipType.ThreeD when bodyThreeD:
                    if (c.Asset is PrimitiveAsset { Shape: PrimitiveShape.Cube })
                        list.Add(new Collider { Clip = c, Mesh = UnitCube });
                    else if (c.Asset is PrimitiveAsset { Shape: PrimitiveShape.Sphere })
                        list.Add(new Collider { Clip = c, Mesh = UnitSphere });
                    else if (c.Asset is ModelAsset model && ModelImporter.TryLoad(model, out _) is { } data && data.TriangleCount > 0)
                        list.Add(new Collider { Clip = c, Mesh = MeshOfModel(data) });
                    break;
                case ClipType.Video or ClipType.Project or ClipType.Image or ClipType.Text:
                    bool three = RenderMode.IsThreeD(c, 0);
                    if (three && bodyThreeD)
                        list.Add(new Collider { Clip = c, Mesh = UnitQuad });
                    else if (!three && !bodyThreeD)
                        list.Add(new Collider { Clip = c, Mesh = UnitFlatBox, FlatBox = true });
                    break;
            }
        }
        return list;
    }

    /// <summary>True when <paramref name="other"/> (a Physics clip) is simulated before <paramref name="body"/>: it starts lower on the canvas (bigger Position Y), ties by clip id.</summary>
    private static bool ComesBefore(TlClip other, TlClip body)
    {
        EffectRef transform = EffectRegistry.Transform.Ref;
        double oy = SceneBuilder.ParamCore(other, transform, "position", 0, null).Y;
        double by = SceneBuilder.ParamCore(body, transform, "position", 0, null).Y;
        if (oy != by)
            return oy > by;
        return other.Id < body.Id;
    }

    private static ColliderPose ColliderPoseAt(TlClip owner, Collider collider, int f, EffectScrubSession? scrub, double cWorldW, double cWorldH, int cw, int ch)
    {
        if (collider.IsGround)
            return new ColliderPose { A = new M3(), T = new V3(0, collider.GroundY - 0.5, 0), Active = true }; // the top face of the slab is at GroundY

        TlClip c = collider.Clip;
        int local = owner.Start + f - c.Start;
        if (local < 0 || local >= c.Duration || !c.IsEnabled || c.Track is { IsEnabled: false })
            return default;

        (int sw, int sh) = SceneBuilder.SourceSize(c.Asset!);
        if (sw <= 0 || sh <= 0) { sw = cw; sh = ch; }
        (double w, double h) = SceneBuilder.LayerWorldSizeOf(c.Asset!, sw, sh, cw, ch, cWorldW, cWorldH);

        Matrix4x4 m;
        if (c.Asset is PrimitiveAsset primitive)
            m = SceneBuilder.MeshMatrix(primitive.Shape, c, local, w, h, cWorldW, cWorldH, scrub);
        else if (c.Asset is ModelAsset model)
            m = SceneBuilder.MeshMatrix(PrimitiveShape.Cube, c, local, w, h, cWorldW, cWorldH, scrub, extraScale: ModelImporter.DiameterOf(model) * Math.Max(1e-6, model.SizeMultiplier));
        else
            m = SceneBuilder.ClipMatrix(c, local, w, h, cWorldW, cWorldH, scrub, applyPin: false, bakeRotation: false, flat: collider.FlatBox);

        // System.Numerics is row vector (v * M); the solver is column vector: the 3x3 is transposed
        var a = new M3
        {
            M0 = m.M11, M1 = m.M21, M2 = m.M31,
            M3_ = m.M12, M4 = m.M22, M5 = m.M32,
            M6 = m.M13, M7 = m.M23, M8 = m.M33,
        };
        return new ColliderPose { A = a, T = new V3(m.M41, m.M42, m.M43), Active = true };
    }

    // ------------------------------------------------------------------------------------------------------ cache key

    private static long Signature(TlClip body, Timeline timeline, BodyDef def, PhysicsSettings st, double delay, double ground, EffectScrubSession? scrub, double cWorldW, double cWorldH)
    {
        var a = new HashCode();
        var b = new HashCode();
        void Add(double v) { a.Add(v); b.Add(v * 31.0 + 7.0); }

        Add(def.Pos.X); Add(def.Pos.Y); Add(def.Pos.Z);
        Add(def.Half.X); Add(def.Half.Y); Add(def.Half.Z); Add(def.Radius); Add(def.Sphere ? 1 : 0);
        Add(def.Rot.W); Add(def.Rot.X); Add(def.Rot.Y); Add(def.Rot.Z);
        Add(def.Vel.X); Add(def.Vel.Y); Add(def.Vel.Z); Add(def.Ang.X); Add(def.Ang.Y); Add(def.Ang.Z);
        Add(st.Gravity.Y); Add(st.Restitution); Add(st.Friction); Add(st.Drag); Add(st.Fps); Add(st.Planar ? 1 : 0);
        Add(delay); Add(ground); Add(cWorldW); Add(cWorldH); Add(body.Start); Add(body.Duration);

        // everything on the timeline the body could touch (an edit swaps the clip's immutable effects, so a reference check sees it)
        foreach (TlClip c in timeline.Clips)
        {
            if (ReferenceEquals(c, body))
                continue;
            int id = c.Id, start = c.Start, dur = c.Duration, fx = RuntimeHelpers.GetHashCode(c.Effects), asset = RuntimeHelpers.GetHashCode(c.Asset);
            int on = (c.IsEnabled ? 1 : 0) | ((c.Track?.IsEnabled ?? true) ? 2 : 0) | (c.FxEnabled ? 4 : 0);
            a.Add(id); a.Add(start); a.Add(dur); a.Add(fx); a.Add(asset); a.Add(on); a.Add((int)c.Type);
            b.Add(id * 17 + start); b.Add(dur ^ fx); b.Add(asset + on);
        }

        // a value being dragged in the Effect Controls panel: the simulation follows it live
        if (scrub != null)
        {
            a.Add(scrub.ParamKey); a.Add(scrub.Effect.DefId);
            Add(scrub.Preview.X); Add(scrub.Preview.Y); Add(scrub.Preview.Z); Add(scrub.Preview.W);
            foreach (TlClip c in scrub.Clips)
                a.Add(c.Id);
            if (scrub.PerClip != null)
                foreach (KeyValuePair<int, ParamValue> kv in scrub.PerClip) { a.Add(kv.Key); Add(kv.Value.X); Add(kv.Value.Y); Add(kv.Value.Z); }
        }
        return ((long)a.ToHashCode() << 32) ^ (uint)b.ToHashCode();
    }
}
