using SparkyEdit.AssetPanel;
using System;
using System.Collections.Generic;

namespace SparkyEdit.TimelinePanel.Core;

// EFFECTS: MODEL (EffectControls blueprint, section 2)
//   - A parameter is ONE unit: one keyframe track, a key holds the whole value.
//   - Clip.Effects is IMMUTABLE; null = everything at its default. An edit builds a new ClipEffects.
//   - Only parameters that differ from their default (or are animated) are stored.
//   - Effect ids and parameter keys are part of the file format: never rename, only add.

public enum ParamKind : byte
{
    Number,
    Vector2,
    Vector3,
    Color, // X, Y, Z, W = R, G, B, A (linear light)
    Bool,
    Choice,
}

[Flags]
public enum Components : byte
{
    None = 0,
    X = 1,
    Y = 2,
    Z = 4,
    W = 8,
    All = 15,
}

public static class ComponentsInfo
{
    public static Components MaskOf(ParamKind kind) =>
        kind switch
        {
            ParamKind.Vector2 => Components.X | Components.Y,
            ParamKind.Vector3 => Components.X | Components.Y | Components.Z,
            ParamKind.Color => Components.All,
            _ => Components.X,
        };

    public static int CountOf(ParamKind kind) =>
        kind switch
        {
            ParamKind.Vector2 => 2,
            ParamKind.Vector3 => 3,
            ParamKind.Color => 4,
            _ => 1,
        };

    public static Components FromIndex(int index) => (Components)(1 << index);
}

/// <summary>One parameter value of any kind. Unused components are 0.</summary>
public readonly record struct ParamValue(double X, double Y = 0.0, double Z = 0.0, double W = 0.0)
{
    public static ParamValue Of(bool v) => new(v ? 1.0 : 0.0);

    public bool AsBool => X != 0.0;

    public double this[int index] =>
        index switch
        {
            0 => X,
            1 => Y,
            2 => Z,
            _ => W,
        };

    public ParamValue WithComponent(int index, double value) =>
        index switch
        {
            0 => this with { X = value },
            1 => this with { Y = value },
            2 => this with { Z = value },
            _ => this with { W = value },
        };

    /// <summary>This value with only the masked components taken from <paramref name="other"/>.</summary>
    public ParamValue With(ParamValue other, Components mask) =>
        new(
            (mask & Components.X) != 0 ? other.X : X,
            (mask & Components.Y) != 0 ? other.Y : Y,
            (mask & Components.Z) != 0 ? other.Z : Z,
            (mask & Components.W) != 0 ? other.W : W
        );

    public static ParamValue Lerp(ParamValue a, ParamValue b, double t) =>
        new(a.X + ((b.X - a.X) * t), a.Y + ((b.Y - a.Y) * t), a.Z + ((b.Z - a.Z) * t), a.W + ((b.W - a.W) * t));
}

public sealed record ParamDependency(string Key, bool Value);

public sealed record ParamDef(
    string Key,
    string Label,
    ParamKind Kind,
    ParamValue Default,
    double Min = double.NegativeInfinity,
    double Max = double.PositiveInfinity,
    double SoftMin = 0,
    double SoftMax = 0,
    double Step = 1,
    string Unit = "",
    int Decimals = 1,
    IReadOnlyList<string>? Choices = null,
    bool Animatable = true,
    ParamDependency? EnabledWhen = null,
    IReadOnlyList<ClipType>? AppliesTo = null, // null = every clip type the effect applies to; otherwise only these (the corner pin: 4 points flat, 8 with depth)
    Func<Clip, bool>? ClipFilter = null // null = every clip of those types; otherwise only the clips that pass (the Light's Range: a Light, not a Sun)
)
{
    /// <summary>True when this very clip has the parameter: its type (see <see cref="AppliesToType"/>) and the optional clip filter.</summary>
    public bool AppliesToClip(Clip clip) => AppliesToType(clip.Type) && (ClipFilter == null || ClipFilter(clip));

    /// <summary>True when a clip of this type has this parameter (the effect itself must apply to the type as well).</summary>
    public bool AppliesToType(ClipType type)
    {
        if (AppliesTo == null)
            return true;
        for (int i = 0; i < AppliesTo.Count; i++)
        {
            if (AppliesTo[i] == type)
                return true;
        }
        return false;
    }

    public bool IsInterpolable => Kind is ParamKind.Number or ParamKind.Vector2 or ParamKind.Vector3 or ParamKind.Color;

    /// <summary>Clamps every used component to the hard limits (Bool: 0 / 1, Choice: a valid index). Unused components become 0.</summary>
    public ParamValue Clamp(ParamValue value)
    {
        switch (Kind)
        {
            case ParamKind.Bool:
                return ParamValue.Of(value.X != 0.0);
            case ParamKind.Choice:
            {
                int max = Math.Max(0, (Choices?.Count ?? 1) - 1);
                return new ParamValue(Math.Clamp(Math.Round(value.X), 0, max));
            }
        }

        Components used = ComponentsInfo.MaskOf(Kind);
        return new ParamValue(Fix(value.X, 0), Fix(value.Y, 1), Fix(value.Z, 2), Fix(value.W, 3));

        double Fix(double v, int index)
        {
            if ((used & ComponentsInfo.FromIndex(index)) == 0)
                return 0.0;
            if (double.IsNaN(v))
                return Default[index];
            return Math.Clamp(v, Min, Max);
        }
    }
}

public sealed record EffectDef(string Id, string Name, IReadOnlyList<ClipType> AppliesTo, IReadOnlyList<ParamDef> Params, Func<Clip, bool>? ClipFilter = null)
{
    /// <summary>True when this very clip has the effect: its type is one of <see cref="AppliesTo"/> and it passes the optional <see cref="ClipFilter"/> (the Light effect: only Sun / Light clips, not every 3D clip).</summary>
    public bool AppliesToClip(Clip clip) => AppliesToType(clip.Type) && (ClipFilter == null || ClipFilter(clip));

    public bool AppliesToType(ClipType type)
    {
        for (int i = 0; i < AppliesTo.Count; i++)
        {
            if (AppliesTo[i] == type)
                return true;
        }
        return false;
    }

    public ParamDef? FindParam(string key)
    {
        for (int i = 0; i < Params.Count; i++)
        {
            if (string.Equals(Params[i].Key, key, StringComparison.Ordinal))
                return Params[i];
        }
        return null;
    }

    public EffectRef Ref => new(Id);
}

/// <summary>
/// The built-in effects: the ONLY place that knows what exists, which clip types get it and what the parameters are.
/// Units: position / anchor in scene units, rotation in degrees (Euler), scale in percent. Scale is always a full Vector3;
/// "Uniform Scale" is only a UI lock.
/// </summary>
public static class EffectRegistry
{
    private static readonly ClipType[] Visual =
    [
        ClipType.Video, ClipType.Image, ClipType.Sequence, ClipType.Text, ClipType.ThreeD, ClipType.Vector,
    ];

    /// <summary>Clip types that have the Transform "3D" switch (2D layer over the scene, or part of the 3D scene). Must stay above <see cref="Transform"/> (static init order).</summary>
    public static readonly ClipType[] SwitchableTo3D = [ClipType.Video, ClipType.Image];

    public static readonly EffectDef Transform = new(
        "transform",
        "Transform",
        Visual,
        [
            // Video / image only: false = 2D (drawn flat over the 3D scene, track order decides who is on top, every Z value is ignored),
            // true = 3D (part of the 3D scene, ordered by distance from the camera, the track is ignored). Built-in 3D objects are always 3D. See RenderMode.
            new ParamDef("mode3d", "3D", ParamKind.Bool, ParamValue.Of(false), Animatable: false, AppliesTo: SwitchableTo3D),
            new ParamDef("position", "Position", ParamKind.Vector3, new ParamValue(0, 0, 0), -1e6, 1e6, -100, 100, Step: 0.1, Decimals: 2),
            new ParamDef("rotation", "Rotation", ParamKind.Vector3, new ParamValue(0, 0, 0), -36000, 36000, -360, 360, Step: 0.5, Unit: "°", Decimals: 1),
            new ParamDef("scale", "Scale", ParamKind.Vector3, new ParamValue(100, 100, 100), 0, 10000, 0, 400, Step: 0.5, Unit: "%", Decimals: 1),
            new ParamDef("uniformScale", "Uniform Scale", ParamKind.Bool, ParamValue.Of(true), Animatable: false),
            new ParamDef("anchor", "Anchor Point", ParamKind.Vector3, new ParamValue(0, 0, 0), -1e6, 1e6, -100, 100, Step: 0.1, Decimals: 2),
            // Corner pin: points relative to the element's bounding box (0..1). 4 for flat elements, 8 for elements with depth (see CornerPin)
            .. CornerPin.BuildParams(),
        ]
    );

    public static readonly EffectDef Opacity = new(
        "opacity",
        "Opacity",
        Visual,
        [new ParamDef("opacity", "Opacity", ParamKind.Number, new ParamValue(100), 0, 100, 0, 100, Step: 0.5, Unit: "%", Decimals: 1)]
    );

    public static readonly EffectDef Volume = new(
        "volume",
        "Volume",
        [ClipType.Audio, ClipType.Sequence],
        [new ParamDef("level", "Level", ParamKind.Number, new ParamValue(0), -96, 15, -60, 15, Step: 0.1, Unit: "dB", Decimals: 1)]
    );

    /// <summary>
    /// The light of a Sun or Light clip (and only those). Colour and Intensity are keyframable like everything else; Cast shadows is a plain switch: the renderer has ONE shadow map,
    /// so the first Sun (else the first Light) that has it on is the light that casts. Intensity multiplies the clip's Opacity (which stays capped at 100%), so a light can also be
    /// driven above the default strength. The colour is stored in linear light like every colour parameter; the default is the warm white a Sun always had.
    /// </summary>
    public static readonly EffectDef Light = new(
        "light",
        "Light",
        [ClipType.ThreeD],
        [
            new ParamDef("color", "Color", ParamKind.Color, new ParamValue(1.0, 0.9131, 0.7157, 1.0), 0, 1, 0, 1, Step: 0.01, Decimals: 3),
            // Turns the hue of the colour round the colour wheel (keyframe 0 -> 360 for one full rainbow). A grey / white colour has no hue: pick a vivid colour first.
            new ParamDef("hue", "Hue Shift", ParamKind.Number, new ParamValue(0), -36000, 36000, 0, 360, Step: 1, Unit: "°", Decimals: 0),
            new ParamDef("intensity", "Intensity", ParamKind.Number, new ParamValue(100), 0, 1000, 0, 300, Step: 1, Unit: "%", Decimals: 0),
            // How far a Light (bulb) reaches, in scene units; the clip's Scale X (percent) still multiplies it. A Sun has no range.
            new ParamDef("range", "Range", ParamKind.Number, new ParamValue(6), 0.05, 1000, 0, 30, Step: 0.1, Decimals: 2, ClipFilter: static clip => clip.Asset is PrimitiveAsset { Shape: PrimitiveShape.Light }),
            new ParamDef("castShadows", "Cast Shadows", ParamKind.Bool, ParamValue.Of(true), Animatable: false),
        ],
        static clip => clip.Asset is PrimitiveAsset { Shape: PrimitiveShape.Sun or PrimitiveShape.Light }
    );

    public static readonly IReadOnlyList<EffectDef> All = [Transform, Opacity, Volume, Light];

    private static readonly Dictionary<string, EffectDef> ById = BuildIndex();

    private static Dictionary<string, EffectDef> BuildIndex()
    {
        var map = new Dictionary<string, EffectDef>(StringComparer.Ordinal);
        foreach (EffectDef def in All)
            map[def.Id] = def;
        return map;
    }

    public static EffectDef? Find(string id) => id != null && ById.TryGetValue(id, out EffectDef? def) ? def : null;

    public static ParamDef? FindParam(string effectId, string key) => Find(effectId)?.FindParam(key);

    public static int OrderOf(string id)
    {
        for (int i = 0; i < All.Count; i++)
        {
            if (string.Equals(All[i].Id, id, StringComparison.Ordinal))
                return i;
        }
        return int.MaxValue;
    }

    public static IEnumerable<EffectDef> For(ClipType type)
    {
        for (int i = 0; i < All.Count; i++)
        {
            if (All[i].AppliesToType(type))
                yield return All[i];
        }
    }
}

public readonly record struct EffectRef(string DefId, int Instance = 0);

/// <summary>One key of one parameter of one clip. Frame is CLIP-LOCAL.</summary>
public readonly record struct KeyRef(EffectRef Fx, string Key, int Frame);

/// <summary>A key together with what it holds (value, interpolation): what copy / paste and alt-drag duplicate carry. Key.Frame is CLIP-LOCAL.</summary>
public readonly record struct KeyCopy(EffectRef Fx, string Param, Keyframe Key);

public enum Interpolation : byte
{
    Hold,
    Linear,
}

/// <summary>
/// Frame is CLIP-LOCAL. Out is how the value travels from THIS key to the next. Curve is HOW FAST it travels (the speed curve of that
/// segment): null = constant speed (a straight line). It only means something while Out is Linear and a next key exists; Hold keys never carry one.
/// </summary>
public readonly record struct Keyframe(int Frame, ParamValue Value, Interpolation Out, SpeedCurve? Curve = null);

/// <summary>One interior handle of a <see cref="SpeedCurve"/>: T = how far through the segment in TIME (0..1), P = how far through the CHANGE (0..1).</summary>
public readonly record struct CurveHandle(double T, double P);

/// <summary>
/// The speed curve of ONE keyframe segment: progress over time, from (0, 0) to (1, 1), shaped by interior handles. Steep = the value
/// changes fast, flat = it barely moves. IMMUTABLE, equality by value.
///   - The curve is a monotone cubic through the handles (Fritsch-Carlson), so it can never run backwards or overshoot the two key
///     values: speed changes, direction does not. A flat stretch really stands still.
///   - Handles are normalised on creation (clamped, sorted, at least <see cref="MinGap"/> apart, progress never decreasing, at most
///     <see cref="MaxHandles"/>). A curve with no handles, or whose handles all lie on the diagonal, IS the straight line: <see cref="Create"/>
///     returns null for it, and null is how a key says "constant speed".
///   - The curve depends only on T and P of the handles, never on the segment's length or values, so it survives moving keys, and works for
///     every interpolable kind (numbers, vectors, colours: every component uses the same progress).
/// File format: handles are written as [t, p, t, p ...] (see Save.Mapper).
/// </summary>
public sealed class SpeedCurve : IEquatable<SpeedCurve>
{
    public const double MinGap = 0.02;
    public const int MaxHandles = 32;

    private const double FitTolerance = 0.008; // Split: largest allowed deviation, as a fraction of the segment's whole change
    private const int FitSamples = 24;

    /// <summary>The straight line (no handles). Not stored on keys (a key without a curve is linear); the curve editor starts from it.</summary>
    public static SpeedCurve Linear { get; } = new([]);

    public IReadOnlyList<CurveHandle> Handles { get; }
    public bool IsLinear => Handles.Count == 0;
    public int ContentHash { get; }

    private readonly double[] _t; // including the two ends
    private readonly double[] _p;
    private readonly double[] _m; // slope at every point

    private SpeedCurve(List<CurveHandle> handles)
    {
        Handles = handles;
        int n = handles.Count + 2;
        _t = new double[n];
        _p = new double[n];
        _m = new double[n];
        _t[n - 1] = 1.0;
        _p[n - 1] = 1.0;

        var hash = new HashCode();
        for (int i = 0; i < handles.Count; i++)
        {
            _t[i + 1] = handles[i].T;
            _p[i + 1] = handles[i].P;
            hash.Add(handles[i]);
        }
        ContentHash = hash.ToHashCode();
        ComputeSlopes();
    }

    /// <summary>The normalised curve for these handles, or null when it is the straight line. This is what keys store.</summary>
    public static SpeedCurve? Create(IEnumerable<CurveHandle> handles)
    {
        SpeedCurve curve = Build(handles);
        return curve.IsLinear ? null : curve;
    }

    /// <summary>Like <see cref="Create"/>, but the straight line comes back as <see cref="Linear"/> instead of null (what the editor shows while handles are dragged).</summary>
    public static SpeedCurve Build(IEnumerable<CurveHandle> handles)
    {
        var list = new List<CurveHandle>();
        foreach (CurveHandle h in handles)
        {
            if (double.IsFinite(h.T) && double.IsFinite(h.P))
                list.Add(new CurveHandle(Math.Clamp(h.T, MinGap, 1.0 - MinGap), Math.Clamp(h.P, 0.0, 1.0)));
        }
        list.Sort(static (a, b) => a.T.CompareTo(b.T));

        var result = new List<CurveHandle>(list.Count);
        bool onDiagonal = true;
        foreach (CurveHandle h in list)
        {
            if (result.Count > 0 && h.T - result[^1].T < MinGap)
                continue;
            double p = result.Count > 0 ? Math.Max(h.P, result[^1].P) : h.P;
            result.Add(new CurveHandle(h.T, p));
            onDiagonal &= Math.Abs(p - h.T) <= 1e-9;
            if (result.Count >= MaxHandles)
                break;
        }
        return onDiagonal ? Linear : new SpeedCurve(result);
    }

    private void ComputeSlopes()
    {
        int n = _t.Length;
        var d = new double[n - 1];
        for (int i = 0; i < n - 1; i++)
            d[i] = (_p[i + 1] - _p[i]) / (_t[i + 1] - _t[i]);

        _m[0] = d[0];
        _m[n - 1] = d[n - 2];
        for (int i = 1; i < n - 1; i++)
            _m[i] = d[i - 1] * d[i] <= 0 ? 0.0 : (d[i - 1] + d[i]) / 2.0;

        // Fritsch-Carlson: keeps every piece monotone
        for (int i = 0; i < n - 1; i++)
        {
            if (d[i] == 0.0)
            {
                _m[i] = 0.0;
                _m[i + 1] = 0.0;
                continue;
            }
            double a = _m[i] / d[i];
            double b = _m[i + 1] / d[i];
            double s = (a * a) + (b * b);
            if (s > 9.0)
            {
                double k = 3.0 / Math.Sqrt(s);
                _m[i] = k * a * d[i];
                _m[i + 1] = k * b * d[i];
            }
        }
    }

    private int PieceOf(double u)
    {
        int i = 0;
        while (i < _t.Length - 2 && u > _t[i + 1])
            i++;
        return i;
    }

    /// <summary>Progress (0..1) after <paramref name="u"/> (0..1) of the segment's time.</summary>
    public double Ease(double u)
    {
        if (!(u > 0.0))
            return 0.0;
        if (u >= 1.0)
            return 1.0;

        int i = PieceOf(u);
        double h = _t[i + 1] - _t[i];
        double s = (u - _t[i]) / h;
        double s2 = s * s;
        double s3 = s2 * s;
        double value = (((2 * s3) - (3 * s2) + 1) * _p[i]) + ((s3 - (2 * s2) + s) * h * _m[i])
            + (((-2 * s3) + (3 * s2)) * _p[i + 1]) + ((s3 - s2) * h * _m[i + 1]);
        return Math.Clamp(value, 0.0, 1.0);
    }

    /// <summary>How fast the value moves at <paramref name="u"/>, as a multiple of the segment's average speed (1 = the straight line's speed, 0 = standing still).</summary>
    public double Speed(double u)
    {
        u = Math.Clamp(u, 0.0, 1.0);
        int i = PieceOf(u);
        double h = _t[i + 1] - _t[i];
        double s = (u - _t[i]) / h;
        double s2 = s * s;
        return ((((6 * s2) - (6 * s)) * _p[i]) + (((-6 * s2) + (6 * s)) * _p[i + 1])) / h
            + (((3 * s2) - (4 * s) + 1) * _m[i]) + (((3 * s2) - (2 * s)) * _m[i + 1]);
    }

    /// <summary>
    /// Cuts the segment at <paramref name="u"/> (0..1 of its time) into two segments that move exactly as the original did (a key was
    /// inserted there). Each half is refitted with as few handles as keep it within <see cref="FitTolerance"/> of the original;
    /// null = a straight line (or no movement at all on that side).
    /// </summary>
    public void Split(double u, out SpeedCurve? left, out SpeedCurve? right)
    {
        u = Math.Clamp(u, 0.0, 1.0);
        if (u <= 1e-6 || u >= 1.0 - 1e-6)
        {
            left = this;
            right = this;
            return;
        }

        double at = Ease(u);
        left = at <= 1e-9 ? null : Fit(v => Ease(u * v) / at);
        right = at >= 1.0 - 1e-9 ? null : Fit(v => (Ease(u + (v * (1.0 - u))) - at) / (1.0 - at));
    }

    /// <summary>The curve with the fewest handles that follows <paramref name="f"/> (a monotone 0..1 function on 0..1) within tolerance; greedy: adds the worst-fitting sample until it fits.</summary>
    private static SpeedCurve? Fit(Func<double, double> f)
    {
        var ts = new double[FitSamples + 1];
        var ps = new double[FitSamples + 1];
        for (int i = 0; i <= FitSamples; i++)
        {
            ts[i] = i / (double)FitSamples;
            ps[i] = Math.Clamp(f(ts[i]), 0.0, 1.0);
            if (i > 0)
                ps[i] = Math.Max(ps[i], ps[i - 1]);
        }
        ps[0] = 0.0;
        ps[FitSamples] = 1.0;

        var chosen = new List<CurveHandle>();
        for (int round = 0; round < 12; round++)
        {
            SpeedCurve current = Build(chosen);
            double worst = 0.0;
            int worstAt = -1;
            for (int i = 1; i < FitSamples; i++)
            {
                double err = Math.Abs(current.Ease(ts[i]) - ps[i]);
                if (err > worst)
                {
                    worst = err;
                    worstAt = i;
                }
            }
            if (worst <= FitTolerance || worstAt < 0)
                break;
            chosen.Add(new CurveHandle(ts[worstAt], ps[worstAt]));
        }
        return Create(chosen);
    }

    public bool Equals(SpeedCurve? other)
    {
        if (ReferenceEquals(this, other))
            return true;
        if (other is null || ContentHash != other.ContentHash || Handles.Count != other.Handles.Count)
            return false;
        for (int i = 0; i < Handles.Count; i++)
        {
            if (Handles[i] != other.Handles[i])
                return false;
        }
        return true;
    }

    public override bool Equals(object? obj) => Equals(obj as SpeedCurve);

    public override int GetHashCode() => ContentHash;
}

public sealed record SpeedCurvePreset(string Name, SpeedCurve? Curve);

/// <summary>The curves the editor and the lane menu offer. Null curve = linear.</summary>
public static class SpeedCurvePresets
{
    public static readonly IReadOnlyList<SpeedCurvePreset> All =
    [
        new("Linear", null),
        new("Ease in", SpeedCurve.Create([new CurveHandle(0.5, 0.2)])), // slow start
        new("Ease out", SpeedCurve.Create([new CurveHandle(0.5, 0.8)])), // fast start, slow end
        new("Ease in-out", SpeedCurve.Create([new CurveHandle(0.25, 0.1), new CurveHandle(0.75, 0.9)])),
        new("Fast-slow-fast", SpeedCurve.Create([new CurveHandle(0.25, 0.4), new CurveHandle(0.5, 0.5), new CurveHandle(0.75, 0.6)])),
        new("Pause in middle", SpeedCurve.Create([new CurveHandle(0.3, 0.5), new CurveHandle(0.7, 0.5)])),
    ];

    public static SpeedCurve? Find(string name)
    {
        foreach (SpeedCurvePreset p in All)
        {
            if (string.Equals(p.Name, name, StringComparison.Ordinal))
                return p.Curve;
        }
        return null;
    }
}

public sealed record KeyframeTrack(IReadOnlyList<Keyframe> Keys)
{
    /// <summary>An empty track is legal: keyframing is switched on but no key has been set yet. Then the plain value (<paramref name="fallback"/>) applies.</summary>
    public ParamValue EvaluateOr(int localFrame, ParamValue fallback) => Keys.Count == 0 ? fallback : Evaluate(localFrame);

    public ParamValue Evaluate(int localFrame)
    {
        IReadOnlyList<Keyframe> keys = Keys;
        int count = keys.Count;
        if (count == 0)
            return default;
        if (localFrame <= keys[0].Frame)
            return keys[0].Value;
        if (localFrame >= keys[count - 1].Frame)
            return keys[count - 1].Value;

        int lo = 0;
        int hi = count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >> 1;
            if (keys[mid].Frame <= localFrame)
                lo = mid;
            else
                hi = mid - 1;
        }

        Keyframe a = keys[lo];
        Keyframe b = keys[lo + 1];
        if (a.Out == Interpolation.Hold || b.Frame <= a.Frame)
            return a.Value;

        double t = (localFrame - a.Frame) / (double)(b.Frame - a.Frame);
        if (a.Curve != null)
            t = a.Curve.Ease(t); // the segment's speed curve: same endpoints, different pace
        return ParamValue.Lerp(a.Value, b.Value, t);
    }

    public KeyframeTrack WithKey(Keyframe key)
    {
        // A NEW key (no key at its frame yet) inside a Linear segment that has a speed curve cuts the curve in two, so the motion
        // stays what it was. A key that carries its own curve (paste, replace) is taken as it is.
        int splitAt = -1;
        SpeedCurve? rightPart = null;
        SpeedCurve? leftPart = null;
        if (key.Curve == null)
        {
            for (int i = 0; i + 1 < Keys.Count; i++)
            {
                Keyframe a = Keys[i];
                Keyframe b = Keys[i + 1];
                if (a.Frame < key.Frame && key.Frame < b.Frame)
                {
                    if (a.Out == Interpolation.Linear && a.Curve != null)
                    {
                        splitAt = i;
                        a.Curve.Split((key.Frame - a.Frame) / (double)(b.Frame - a.Frame), out leftPart, out rightPart);
                    }
                    break;
                }
            }
        }
        if (splitAt >= 0)
            key = key with { Curve = key.Out == Interpolation.Linear ? rightPart : null };

        var list = new List<Keyframe>(Keys.Count + 1);
        bool placed = false;
        for (int i = 0; i < Keys.Count; i++)
        {
            Keyframe k = i == splitAt ? Keys[i] with { Curve = leftPart } : Keys[i];
            if (!placed && key.Frame <= k.Frame)
            {
                list.Add(key);
                placed = true;
                if (k.Frame == key.Frame)
                    continue;
            }
            list.Add(k);
        }
        if (!placed)
            list.Add(key);
        return new KeyframeTrack(list);
    }
}

/// <summary>
/// One stored parameter. Track != null AND KeysOn: keyframing is ON (the keys decide the value; a track with NO keys yet is legal:
/// the stopwatch is on, Static is the value until the first key is set). Track != null AND !KeysOn: the keys are DORMANT (kept,
/// ignored, shown dimmed) and Static is the value. Track == null: a plain value. A dormant track always has at least one key.
/// </summary>
public sealed record ParamEntry(string Key, ParamValue Static, KeyframeTrack? Track, bool KeysOn = true);

public sealed record EffectInstance(EffectRef Ref, bool Enabled, IReadOnlyList<ParamEntry> Entries);

/// <summary>
/// All effect state of one clip. IMMUTABLE. Clip.Effects == null means "all defaults". The content hash feeds ChangeTracker's
/// fingerprint. Equality is structural.
/// </summary>
public sealed class ClipEffects : IEquatable<ClipEffects>
{
    public IReadOnlyList<EffectInstance> Items { get; }
    public int ContentHash { get; }
    public bool IsDefault => Items.Count == 0;
    public bool HasKeyframes { get; }

    public ClipEffects(IReadOnlyList<EffectInstance> items)
    {
        Items = Normalize(items);
        var hash = new HashCode();
        bool anyKeys = false;
        foreach (EffectInstance inst in Items)
        {
            hash.Add(inst.Ref.DefId, StringComparer.Ordinal);
            hash.Add(inst.Ref.Instance);
            hash.Add(inst.Enabled);
            foreach (ParamEntry e in inst.Entries)
            {
                hash.Add(e.Key, StringComparer.Ordinal);
                hash.Add(e.Static);
                hash.Add(e.KeysOn);
                hash.Add(e.Track != null); // keyframing switched on with no key yet must differ from a plain value (undo / preview see the edit)
                if (e.Track != null)
                {
                    anyKeys |= e.Track.Keys.Count > 0;
                    foreach (Keyframe k in e.Track.Keys)
                    {
                        hash.Add(k.Frame);
                        hash.Add(k.Value);
                        hash.Add(k.Out);
                        hash.Add(k.Curve?.ContentHash ?? 0);
                    }
                }
            }
        }
        ContentHash = hash.ToHashCode();
        HasKeyframes = anyKeys;
    }

    /// <summary>The ClipEffects for these instances, or null when everything is default.</summary>
    public static ClipEffects? Create(IReadOnlyList<EffectInstance> items)
    {
        var effects = new ClipEffects(items);
        return effects.IsDefault ? null : effects;
    }

    private static IReadOnlyList<EffectInstance> Normalize(IReadOnlyList<EffectInstance> items)
    {
        var result = new List<EffectInstance>(items.Count);
        foreach (EffectInstance inst in items)
        {
            var entries = new List<ParamEntry>(inst.Entries.Count);
            foreach (ParamEntry e in inst.Entries)
            {
                ParamDef? def = EffectRegistry.FindParam(inst.Ref.DefId, e.Key);
                if (def == null)
                    continue;
                if (e.Track == null && e.Static.Equals(def.Default))
                    continue;
                entries.Add(e);
            }
            entries.Sort(static (a, b) => string.CompareOrdinal(a.Key, b.Key));

            if (entries.Count == 0 && inst.Enabled)
                continue;
            result.Add(new EffectInstance(inst.Ref, inst.Enabled, entries));
        }
        result.Sort(static (a, b) =>
        {
            int c = EffectRegistry.OrderOf(a.Ref.DefId).CompareTo(EffectRegistry.OrderOf(b.Ref.DefId));
            return c != 0 ? c : a.Ref.Instance.CompareTo(b.Ref.Instance);
        });
        return result;
    }

    private EffectInstance? Find(EffectRef fx)
    {
        for (int i = 0; i < Items.Count; i++)
        {
            EffectInstance inst = Items[i];
            if (inst.Ref.Instance == fx.Instance && string.Equals(inst.Ref.DefId, fx.DefId, StringComparison.Ordinal))
                return inst;
        }
        return null;
    }

    private static ParamEntry? FindEntry(EffectInstance inst, string key)
    {
        for (int i = 0; i < inst.Entries.Count; i++)
        {
            if (string.Equals(inst.Entries[i].Key, key, StringComparison.Ordinal))
                return inst.Entries[i];
        }
        return null;
    }

    // ---- reads: the ONE read path ----

    public static ParamValue Get(ClipEffects? effects, EffectRef fx, string key, int localFrame)
    {
        ParamValue fallback = EffectRegistry.FindParam(fx.DefId, key)?.Default ?? default;
        EffectInstance? inst = effects?.Find(fx);
        if (inst == null)
            return fallback;

        ParamEntry? entry = FindEntry(inst, key);
        if (entry == null)
            return fallback;

        return entry.Track != null && entry.KeysOn ? entry.Track.EvaluateOr(localFrame, entry.Static) : entry.Static;
    }

    public static bool IsEnabled(ClipEffects? effects, EffectRef fx) => effects?.Find(fx)?.Enabled ?? true;

    /// <summary>Keyframing is switched on for the parameter (the stopwatch is lit). It may have no key yet; once it has, the keys decide its value.</summary>
    public static bool IsAnimated(ClipEffects? effects, EffectRef fx, string key)
    {
        EffectInstance? inst = effects?.Find(fx);
        return inst != null && FindEntry(inst, key) is { Track: not null, KeysOn: true };
    }

    /// <summary>Keyframing is off but the keys are still stored (ignored until it is switched back on).</summary>
    public static bool HasDormantKeys(ClipEffects? effects, EffectRef fx, string key)
    {
        EffectInstance? inst = effects?.Find(fx);
        return inst != null && FindEntry(inst, key) is { Track: not null, KeysOn: false };
    }

    /// <summary>True when the effect has any stored keys (active or dormant).</summary>
    public static bool HasAnyKeys(ClipEffects? effects, EffectRef fx)
    {
        EffectInstance? inst = effects?.Find(fx);
        if (inst == null)
            return false;
        foreach (ParamEntry e in inst.Entries)
        {
            if (e.Track != null)
                return true;
        }
        return false;
    }

    public static bool IsOverridden(ClipEffects? effects, EffectRef fx, string key)
    {
        EffectInstance? inst = effects?.Find(fx);
        return inst != null && FindEntry(inst, key) != null;
    }

    /// <summary>True when the effect holds anything: a stored parameter, or the section switch is off.</summary>
    public static bool IsEffectModified(ClipEffects? effects, EffectRef fx) => effects?.Find(fx) != null;

    // ---- copy-on-write: return the NEXT object, or null when the result is all-default ----

    public static ClipEffects? WithValue(
        ClipEffects? effects, EffectRef fx, string key, ParamValue value, Components mask, int localFrame, Interpolation interp)
    {
        ParamDef? def = EffectRegistry.FindParam(fx.DefId, key);
        if (def == null)
            return effects;

        ParamValue current = Get(effects, fx, key, localFrame);
        ParamValue next = def.Clamp(current.With(value, mask));

        EffectInstance? inst = effects?.Find(fx);
        ParamEntry? old = inst != null ? FindEntry(inst, key) : null;

        ParamEntry entry;
        if (old?.Track != null && old.KeysOn)
        {
            Interpolation i = def.IsInterpolable ? interp : Interpolation.Hold;
            SpeedCurve? keep = i == Interpolation.Linear ? CurveAt(old.Track, localFrame) : null; // editing a value must not flatten the pace of its segment
            entry = old with { Track = old.Track.WithKey(new Keyframe(localFrame, next, i, keep)) };
        }
        else if (old != null)
        {
            entry = old with { Static = next }; // static, or keys dormant: the value changes, the dormant keys stay untouched
        }
        else
        {
            entry = new ParamEntry(key, next, null);
        }

        var entries = new List<ParamEntry>((inst?.Entries.Count ?? 0) + 1);
        if (inst != null)
        {
            foreach (ParamEntry e in inst.Entries)
            {
                if (!string.Equals(e.Key, key, StringComparison.Ordinal))
                    entries.Add(e);
            }
        }
        entries.Add(entry);
        return Replace(effects, fx, new EffectInstance(fx, inst?.Enabled ?? true, entries));
    }

    private static ClipEffects? Replace(ClipEffects? effects, EffectRef fx, EffectInstance next)
    {
        var items = new List<EffectInstance>((effects?.Items.Count ?? 0) + 1);
        if (effects != null)
        {
            foreach (EffectInstance i in effects.Items)
            {
                if (!(i.Ref.Instance == fx.Instance && string.Equals(i.Ref.DefId, fx.DefId, StringComparison.Ordinal)))
                    items.Add(i);
            }
        }
        items.Add(next);
        return Create(items);
    }

    public static ClipEffects? WithEnabled(ClipEffects? effects, EffectRef fx, bool enabled)
    {
        if (EffectRegistry.Find(fx.DefId) == null)
            return effects;
        EffectInstance? inst = effects?.Find(fx);
        return Replace(effects, fx, new EffectInstance(fx, enabled, inst?.Entries ?? []));
    }

    // ---- keyframes ----

    /// <summary>True when the parameter has a key exactly at this clip-local frame.</summary>
    public static bool HasKeyAt(ClipEffects? effects, EffectRef fx, string key, int localFrame)
    {
        KeyframeTrack? track = TrackOf(effects, fx, key);
        if (track == null)
            return false;
        for (int i = 0; i < track.Keys.Count; i++)
        {
            if (track.Keys[i].Frame == localFrame)
                return true;
        }
        return false;
    }

    /// <summary>Clip-local frames of the nearest keys before / after <paramref name="localFrame"/> (null = none).</summary>
    public static void NeighbourKeys(ClipEffects? effects, EffectRef fx, string key, int localFrame, out int? previous, out int? next)
    {
        previous = null;
        next = null;
        KeyframeTrack? track = TrackOf(effects, fx, key);
        if (track == null)
            return;
        for (int i = 0; i < track.Keys.Count; i++)
        {
            int f = track.Keys[i].Frame;
            if (f < localFrame)
                previous = f;
            else if (f > localFrame && next == null)
                next = f;
        }
    }

    /// <summary>The stored keys of a parameter, active or dormant (empty when it has none). Check <see cref="IsAnimated"/> to know whether they count.</summary>
    public static IReadOnlyList<Keyframe> KeysOf(ClipEffects? effects, EffectRef fx, string key)
    {
        EffectInstance? inst = effects?.Find(fx);
        return (inst == null ? null : FindEntry(inst, key)?.Track)?.Keys ?? [];
    }

    /// <summary>The ACTIVE track: null when the parameter has no keys or its keys are dormant. Every key edit goes through this, so dormant keys are never touched.</summary>
    private static KeyframeTrack? TrackOf(ClipEffects? effects, EffectRef fx, string key)
    {
        EffectInstance? inst = effects?.Find(fx);
        return inst != null && FindEntry(inst, key) is { KeysOn: true } e ? e.Track : null;
    }

    /// <summary>
    /// The stopwatch. On: dormant keys wake up again; a parameter without keys just switches keyframing on (NO key is inserted: the
    /// first key comes from the diamond, S / W, or the next edit of the value). Off: the keys are kept but ignored, and the parameter
    /// keeps the value it has at this frame; with no keys there is nothing to keep, so it simply becomes a plain value again.
    /// </summary>
    public static ClipEffects? WithAnimated(ClipEffects? effects, EffectRef fx, string key, bool animated, int localFrame)
    {
        ParamDef? def = EffectRegistry.FindParam(fx.DefId, key);
        if (def == null || !def.Animatable)
            return effects;
        if (IsAnimated(effects, fx, key) == animated)
            return effects;

        EffectInstance? inst = effects?.Find(fx);
        ParamEntry? old = inst != null ? FindEntry(inst, key) : null;
        ParamValue current = Get(effects, fx, key, localFrame);

        if (!animated)
        {
            if (old == null)
                return effects;
            if (old.Track is { Keys.Count: 0 })
                return current.Equals(def.Default) ? WithoutEntry(effects, fx, key) : WithEntry(effects, fx, key, new ParamEntry(key, current, null));
            return WithEntry(effects, fx, key, old with { Static = current, KeysOn = false });
        }

        if (old?.Track != null)
            return WithEntry(effects, fx, key, old with { KeysOn = true });

        return WithEntry(effects, fx, key, new ParamEntry(key, current, new KeyframeTrack([])));
    }

    /// <summary>The diamond: a key exists at this frame -> remove it (the last one ends the animation, the value stays); otherwise add one holding the current value (and switch keyframing on if needed).</summary>
    public static ClipEffects? WithKeyToggled(ClipEffects? effects, EffectRef fx, string key, int localFrame)
    {
        ParamDef? def = EffectRegistry.FindParam(fx.DefId, key);
        if (def == null || !def.Animatable)
            return effects;

        if (IsAnimated(effects, fx, key) && HasKeyAt(effects, fx, key, localFrame))
        {
            EffectInstance inst = effects!.Find(fx)!;
            ParamEntry old = FindEntry(inst, key)!;
            KeyframeTrack track = old.Track!;

            var rest = new List<Keyframe>(track.Keys.Count);
            foreach (Keyframe k in track.Keys)
            {
                if (k.Frame != localFrame)
                    rest.Add(k);
            }
            if (rest.Count == 0)
                return WithEntry(effects, fx, key, new ParamEntry(key, track.Evaluate(localFrame), null));
            return WithEntry(effects, fx, key, old with { Track = new KeyframeTrack(rest) });
        }

        return WithKeyAdded(effects, fx, key, localFrame);
    }

    /// <summary>
    /// Inserts a key at this frame holding the value the parameter has there; never removes one (a key already there stays untouched).
    /// Switches keyframing on first when it is off (dormant keys wake up). The S shortcut and the diamond's "add" half.
    /// </summary>
    public static ClipEffects? WithKeyAdded(ClipEffects? effects, EffectRef fx, string key, int localFrame)
    {
        ParamDef? def = EffectRegistry.FindParam(fx.DefId, key);
        if (def == null || !def.Animatable)
            return effects;

        ClipEffects? on = WithAnimated(effects, fx, key, true, localFrame);
        if (HasKeyAt(on, fx, key, localFrame))
            return on;

        EffectInstance? inst = on?.Find(fx);
        ParamEntry? entry = inst != null ? FindEntry(inst, key) : null;
        if (entry?.Track == null)
            return on;

        Interpolation interp = def.IsInterpolable ? Interpolation.Linear : Interpolation.Hold;
        ParamValue value = entry.Track.EvaluateOr(localFrame, entry.Static);
        return WithEntry(on, fx, key, entry with { Track = entry.Track.WithKey(new Keyframe(localFrame, value, interp)) });
    }

    /// <summary>
    /// A key at this frame for EVERY parameter that has keyframing switched on (the W shortcut). Parameters whose keyframing is off,
    /// or that already have a key here, are left alone. <paramref name="type"/> filters out effects the clip does not support.
    /// </summary>
    public static ClipEffects? WithKeysAddedToAnimated(ClipEffects? effects, ClipType type, int localFrame)
    {
        if (effects == null)
            return null;

        var targets = new List<(EffectRef Fx, string Key)>();
        foreach (EffectInstance inst in effects.Items)
        {
            EffectDef? def = EffectRegistry.Find(inst.Ref.DefId);
            if (def == null || !def.AppliesToType(type))
                continue;
            foreach (ParamEntry e in inst.Entries)
            {
                if (e.Track != null && e.KeysOn)
                    targets.Add((inst.Ref, e.Key));
            }
        }

        ClipEffects? next = effects;
        foreach ((EffectRef fx, string key) in targets)
            next = WithKeyAdded(next, fx, key, localFrame);
        return next;
    }

    /// <summary>
    /// Removes every key at this frame, on every parameter that has keyframing on (the Shift+R shortcut). Same ending as the diamond:
    /// a parameter whose last key goes becomes a plain value (the value it had here). Dormant keys (keyframing off) are left alone.
    /// </summary>
    public static ClipEffects? WithKeysRemovedAt(ClipEffects? effects, ClipType type, int localFrame)
    {
        if (effects == null)
            return null;

        var targets = new List<(EffectRef Fx, string Key)>();
        foreach (EffectInstance inst in effects.Items)
        {
            EffectDef? def = EffectRegistry.Find(inst.Ref.DefId);
            if (def == null || !def.AppliesToType(type))
                continue;
            foreach (ParamEntry e in inst.Entries)
            {
                if (e.Track != null && e.KeysOn && HasKeyAt(effects, inst.Ref, e.Key, localFrame))
                    targets.Add((inst.Ref, e.Key));
            }
        }

        ClipEffects? next = effects;
        foreach ((EffectRef fx, string key) in targets)
            next = WithKeyToggled(next, fx, key, localFrame); // a key is there and keyframing is on: the toggle removes it
        return next;
    }

    /// <summary>Shifts the keys at <paramref name="frames"/> by <paramref name="delta"/> frames (clamped to 0..maxFrame). A moved key replaces a key it lands on.</summary>
    public static ClipEffects? WithKeysMoved(ClipEffects? effects, EffectRef fx, string key, HashSet<int> frames, int delta, int maxFrame)
    {
        KeyframeTrack? track = TrackOf(effects, fx, key);
        if (track == null || delta == 0 || frames.Count == 0)
            return effects;

        var byFrame = new SortedDictionary<int, Keyframe>();
        foreach (Keyframe k in track.Keys)
        {
            if (!frames.Contains(k.Frame))
                byFrame[k.Frame] = k;
        }
        foreach (Keyframe k in track.Keys)
        {
            if (!frames.Contains(k.Frame))
                continue;
            int moved = Math.Clamp(k.Frame + delta, 0, Math.Max(0, maxFrame));
            byFrame[moved] = k with { Frame = moved };
        }
        return WithEntry(effects, fx, key, FindEntry(effects!.Find(fx)!, key)! with { Track = new KeyframeTrack([.. byFrame.Values]) });
    }

    /// <summary>Sets the masked components of the key at <paramref name="frame"/> (clamped to the parameter's limits). The key keeps its frame, interpolation and speed curve.</summary>
    public static ClipEffects? WithKeyValue(ClipEffects? effects, EffectRef fx, string key, int frame, ParamValue value, Components mask)
    {
        ParamDef? def = EffectRegistry.FindParam(fx.DefId, key);
        KeyframeTrack? track = TrackOf(effects, fx, key);
        if (def == null || track == null || mask == Components.None)
            return effects;

        var list = new List<Keyframe>(track.Keys.Count);
        bool changed = false;
        foreach (Keyframe k in track.Keys)
        {
            if (k.Frame == frame)
            {
                ParamValue next = def.Clamp(k.Value.With(value, mask));
                if (next != k.Value)
                {
                    changed = true;
                    list.Add(k with { Value = next });
                    continue;
                }
            }
            list.Add(k);
        }
        if (!changed)
            return effects;
        return WithEntry(effects, fx, key, FindEntry(effects!.Find(fx)!, key)! with { Track = new KeyframeTrack(list) });
    }

    /// <summary>Removes the keys at <paramref name="frames"/>. Removing every key ends the animation; the value of the first removed key stays.</summary>
    public static ClipEffects? WithKeysDeleted(ClipEffects? effects, EffectRef fx, string key, HashSet<int> frames)
    {
        KeyframeTrack? track = TrackOf(effects, fx, key);
        if (track == null || frames.Count == 0)
            return effects;

        var rest = new List<Keyframe>(track.Keys.Count);
        ParamValue? firstRemoved = null;
        foreach (Keyframe k in track.Keys)
        {
            if (frames.Contains(k.Frame))
                firstRemoved ??= k.Value;
            else
                rest.Add(k);
        }
        if (firstRemoved == null)
            return effects;
        if (rest.Count == 0)
            return WithEntry(effects, fx, key, new ParamEntry(key, firstRemoved.Value, null));
        return WithEntry(effects, fx, key, FindEntry(effects!.Find(fx)!, key)! with { Track = new KeyframeTrack(rest) });
    }

    /// <summary>How the value travels from each of these keys to the next one. Parameters that cannot be interpolated stay Hold.</summary>
    public static ClipEffects? WithKeyInterpolation(ClipEffects? effects, EffectRef fx, string key, HashSet<int> frames, Interpolation interp)
    {
        KeyframeTrack? track = TrackOf(effects, fx, key);
        ParamDef? def = EffectRegistry.FindParam(fx.DefId, key);
        if (track == null || def == null || (interp != Interpolation.Hold && !def.IsInterpolable))
            return effects;

        var list = new List<Keyframe>(track.Keys.Count);
        foreach (Keyframe k in track.Keys)
            list.Add(frames.Contains(k.Frame) ? k with { Out = interp, Curve = null } : k); // Linear = constant speed again; Hold has no pace
        return WithEntry(effects, fx, key, FindEntry(effects!.Find(fx)!, key)! with { Track = new KeyframeTrack(list) });
    }

    /// <summary>
    /// Sets (or, with null, clears) the speed curve of the segment that starts at each of these keys. A Hold key becomes Linear: asking
    /// for a pace means the value moves. The last key has no segment and is left alone. Parameters that cannot be interpolated are unchanged.
    /// </summary>
    public static ClipEffects? WithKeySpeedCurve(ClipEffects? effects, EffectRef fx, string key, HashSet<int> frames, SpeedCurve? curve)
    {
        KeyframeTrack? track = TrackOf(effects, fx, key);
        ParamDef? def = EffectRegistry.FindParam(fx.DefId, key);
        if (track == null || def == null || !def.IsInterpolable)
            return effects;

        var list = new List<Keyframe>(track.Keys.Count);
        for (int i = 0; i < track.Keys.Count; i++)
        {
            Keyframe k = track.Keys[i];
            bool hasSegment = i + 1 < track.Keys.Count;
            list.Add(hasSegment && frames.Contains(k.Frame) ? k with { Out = Interpolation.Linear, Curve = curve } : k);
        }
        return WithEntry(effects, fx, key, FindEntry(effects!.Find(fx)!, key)! with { Track = new KeyframeTrack(list) });
    }

    private static SpeedCurve? CurveAt(KeyframeTrack track, int frame)
    {
        foreach (Keyframe k in track.Keys)
        {
            if (k.Frame == frame)
                return k.Curve;
        }
        return null;
    }

    /// <summary>What the keys behind these refs hold right now (refs that point at no key are skipped).</summary>
    public static List<KeyCopy> CopyKeys(ClipEffects? effects, IReadOnlyList<KeyRef> keys)
    {
        var list = new List<KeyCopy>(keys.Count);
        foreach (KeyRef r in keys)
        {
            foreach (Keyframe k in KeysOf(effects, r.Fx, r.Key))
            {
                if (k.Frame == r.Frame)
                {
                    list.Add(new KeyCopy(r.Fx, r.Key, k));
                    break;
                }
            }
        }
        return list;
    }

    /// <summary>
    /// Adds keys (frames are final and clip-local). A key landing on an existing key replaces it; a parameter that is not animated
    /// starts animating with these keys. Values are clamped, and a parameter that cannot be interpolated gets Hold keys.
    /// </summary>
    public static ClipEffects? WithKeysInserted(ClipEffects? effects, EffectRef fx, string key, IReadOnlyList<Keyframe> add)
    {
        ParamDef? def = EffectRegistry.FindParam(fx.DefId, key);
        if (def == null || !def.Animatable || add.Count == 0)
            return effects;
        if (HasDormantKeys(effects, fx, key))
            return effects; // switch keyframing back on first

        var byFrame = new SortedDictionary<int, Keyframe>();
        KeyframeTrack? track = TrackOf(effects, fx, key);
        if (track != null)
        {
            foreach (Keyframe k in track.Keys)
                byFrame[k.Frame] = k;
        }
        foreach (Keyframe k in add)
        {
            Interpolation o = def.IsInterpolable ? k.Out : Interpolation.Hold;
            byFrame[k.Frame] = k with { Value = def.Clamp(k.Value), Out = o, Curve = o == Interpolation.Linear ? k.Curve : null };
        }

        EffectInstance? inst = effects?.Find(fx);
        ParamEntry? old = inst != null ? FindEntry(inst, key) : null;
        ParamEntry entry = (old ?? new ParamEntry(key, def.Default, null)) with { Track = new KeyframeTrack([.. byFrame.Values]) };
        return WithEntry(effects, fx, key, entry);
    }

    private static ClipEffects? WithEntry(ClipEffects? effects, EffectRef fx, string key, ParamEntry entry)
    {
        EffectInstance? inst = effects?.Find(fx);
        var entries = new List<ParamEntry>((inst?.Entries.Count ?? 0) + 1);
        if (inst != null)
        {
            foreach (ParamEntry e in inst.Entries)
            {
                if (!string.Equals(e.Key, key, StringComparison.Ordinal))
                    entries.Add(e);
            }
        }
        entries.Add(entry);
        return Replace(effects, fx, new EffectInstance(fx, inst?.Enabled ?? true, entries));
    }

    /// <summary>
    /// The reset button. Animated: a key holding the default value is set at this frame (the other keys stay). Static: the value goes
    /// back to the default, no key is added. Dormant keys are left alone (only the static value is reset). The section switch is left alone.
    /// </summary>
    public static ClipEffects? ResetParam(ClipEffects? effects, EffectRef fx, string key, int localFrame)
    {
        ParamDef? def = EffectRegistry.FindParam(fx.DefId, key);
        EffectInstance? inst = effects?.Find(fx);
        ParamEntry? old = inst != null ? FindEntry(inst, key) : null;
        if (def == null || old == null)
            return effects;

        if (old.Track != null && old.KeysOn)
        {
            Interpolation interp = def.IsInterpolable ? Interpolation.Linear : Interpolation.Hold;
            SpeedCurve? curve = null;
            foreach (Keyframe k in old.Track.Keys)
            {
                if (k.Frame == localFrame)
                {
                    interp = k.Out; // an existing key keeps how it travels to the next one, and how fast
                    curve = k.Curve;
                }
            }
            return WithEntry(effects, fx, key, old with { Track = old.Track.WithKey(new Keyframe(localFrame, def.Default, interp, curve)) });
        }

        if (old.Track != null)
            return WithEntry(effects, fx, key, old with { Static = def.Default });

        return WithoutEntry(effects, fx, key);
    }

    /// <summary>Every parameter of the effect, reset as <see cref="ResetParam"/> does.</summary>
    public static ClipEffects? ResetEffect(ClipEffects? effects, EffectRef fx, int localFrame)
    {
        EffectDef? def = EffectRegistry.Find(fx.DefId);
        if (def == null || effects?.Find(fx) == null)
            return effects;

        ClipEffects? next = effects;
        foreach (ParamDef p in def.Params)
            next = ResetParam(next, fx, p.Key, localFrame);
        return next;
    }

    /// <summary>
    /// Deletes the keys (active AND dormant) of one parameter, or of every parameter of the effect when <paramref name="key"/> is null.
    /// What an animated parameter shows at this frame stays as its plain value; a dormant one keeps its plain value.
    /// </summary>
    public static ClipEffects? ClearKeys(ClipEffects? effects, EffectRef fx, string? key, int localFrame)
    {
        EffectInstance? inst = effects?.Find(fx);
        if (inst == null)
            return effects;

        bool changed = false;
        var entries = new List<ParamEntry>(inst.Entries.Count);
        foreach (ParamEntry e in inst.Entries)
        {
            if (e.Track != null && (key == null || string.Equals(e.Key, key, StringComparison.Ordinal)))
            {
                changed = true;
                entries.Add(new ParamEntry(e.Key, e.KeysOn ? e.Track.EvaluateOr(localFrame, e.Static) : e.Static, null));
            }
            else
            {
                entries.Add(e);
            }
        }
        return changed ? Replace(effects, fx, new EffectInstance(fx, inst.Enabled, entries)) : effects;
    }

    private static ClipEffects? WithoutEntry(ClipEffects? effects, EffectRef fx, string key)
    {
        EffectInstance? inst = effects?.Find(fx);
        if (inst == null)
            return effects;
        var entries = new List<ParamEntry>(inst.Entries.Count);
        foreach (ParamEntry e in inst.Entries)
        {
            if (!string.Equals(e.Key, key, StringComparison.Ordinal))
                entries.Add(e);
        }
        return Replace(effects, fx, new EffectInstance(fx, inst.Enabled, entries));
    }

    // ---- equality ----

    public bool Equals(ClipEffects? other)
    {
        if (ReferenceEquals(this, other))
            return true;
        if (other is null || ContentHash != other.ContentHash || Items.Count != other.Items.Count)
            return false;

        for (int i = 0; i < Items.Count; i++)
        {
            EffectInstance a = Items[i];
            EffectInstance b = other.Items[i];
            if (a.Ref != b.Ref || a.Enabled != b.Enabled || a.Entries.Count != b.Entries.Count)
                return false;

            for (int j = 0; j < a.Entries.Count; j++)
            {
                ParamEntry x = a.Entries[j];
                ParamEntry y = b.Entries[j];
                if (!string.Equals(x.Key, y.Key, StringComparison.Ordinal) || x.Static != y.Static || x.KeysOn != y.KeysOn)
                    return false;
                if ((x.Track == null) != (y.Track == null))
                    return false;
                if (x.Track != null && !SameKeys(x.Track.Keys, y.Track!.Keys))
                    return false;
            }
        }
        return true;
    }

    private static bool SameKeys(IReadOnlyList<Keyframe> a, IReadOnlyList<Keyframe> b)
    {
        if (a.Count != b.Count)
            return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i] != b[i])
                return false;
        }
        return true;
    }

    public override bool Equals(object? obj) => Equals(obj as ClipEffects);

    public override int GetHashCode() => ContentHash;
}

/// <summary>
/// Engine side. Lists of clips (the selection); locked tracks and clips whose type lacks the effect are skipped; components
/// are clamped to the hard limits; NaN / Infinity throw; one call = one undo step. `frame` is a CLIP-LOCAL time shared by all clips (see KeyAggregation).
/// </summary>
public interface IEffectOperations
{
    void SetParam(IReadOnlyList<Clip> clips, EffectRef fx, string key, ParamValue value, Components mask, int frame);
    void SetEnabled(IReadOnlyList<Clip> clips, EffectRef fx, bool enabled);
    /// <summary>Animated: sets a key with the default value at `frame`. Static: back to the default, no key. `frame` is a clip-local time.</summary>
    void ResetParam(IReadOnlyList<Clip> clips, EffectRef fx, string key, int frame);
    void ResetEffect(IReadOnlyList<Clip> clips, EffectRef fx, int frame);

    /// <summary>
    /// Deletes keys (active and dormant): one parameter (fx + key), a whole effect (fx only) or everything on the clips (neither).
    /// The value shown at `frame` stays as the plain value. `frame` is a clip-local time.
    /// </summary>
    void ClearKeyframes(IReadOnlyList<Clip> clips, EffectRef? fx, string? key, int frame);

    /// <summary>The stopwatch: keyframing on / off (off keeps the keys, dormant). `frame` is a clip-local time.</summary>
    void SetAnimated(IReadOnlyList<Clip> clips, EffectRef fx, string key, bool animated, int frame);

    /// <summary>
    /// The diamond. Looks only at the clips long enough to reach the time: when ALL of them have a key there it is removed from all of them,
    /// otherwise every one of them that lacks a key gets one (the others keep theirs untouched). `frame` is a clip-local time.
    /// </summary>
    void ToggleKeyframe(IReadOnlyList<Clip> clips, EffectRef fx, string key, int frame);

    /// <summary>
    /// Add a key at `frame` (a clip-local time) holding the current value; never removes one. Switches keyframing on if it is off.
    /// Clips too short to reach it are skipped.
    /// </summary>
    void AddKeyframe(IReadOnlyList<Clip> clips, EffectRef fx, string key, int frame);

    /// <summary>Add a key at `frame` (a clip-local time) for every parameter of the clips that has keyframing switched on. Clips too short to reach it are skipped.</summary>
    void AddKeyframesToAnimated(IReadOnlyList<Clip> clips, int frame);

    /// <summary>Remove every key at `frame` (a clip-local time) on every parameter of the clips that has keyframing on. Clips too short to reach it are skipped.</summary>
    void DeleteKeyframesAt(IReadOnlyList<Clip> clips, int frame);

    // Direct key editing (the keyframe lanes) on the selected clips. Frames of KeyRef / KeyCopy are CLIP-LOCAL times: a key is edited on every
    // clip that has it at that time (locked clips and clips without it are skipped). One call = one undo step. See KeyAggregation for the rules.

    /// <summary>Moves the keys by `delta` frames. The delta is limited so that no clip has to clamp a key (a short clip never squeezes a key together with its neighbours).</summary>
    void MoveKeys(IReadOnlyList<Clip> clips, IReadOnlyList<KeyRef> keys, int delta);
    void DeleteKeys(IReadOnlyList<Clip> clips, IReadOnlyList<KeyRef> keys);
    void SetKeyInterpolation(IReadOnlyList<Clip> clips, IReadOnlyList<KeyRef> keys, Interpolation interpolation);

    /// <summary>The value graph: sets the masked components of ONE key on every clip that has it (each keeps its interpolation and speed curve). One undo step.</summary>
    void SetKeyValue(IReadOnlyList<Clip> clips, KeyRef key, ParamValue value, Components mask);

    /// <summary>The speed curve of the segment after each of these keys (null = constant speed). One undo step.</summary>
    void SetKeySpeedCurve(IReadOnlyList<Clip> clips, IReadOnlyList<KeyRef> keys, SpeedCurve? curve);

    /// <summary>Adds copies of keys (paste) to every clip that supports the effect, each moved by `shift` frames. Keys that would land outside a clip are dropped for that clip. One undo step.</summary>
    void InsertKeys(IReadOnlyList<Clip> clips, IReadOnlyList<KeyCopy> keys, int shift);

    /// <summary>Alt-drag: every clip gets copies of ITS OWN keys behind these refs, `delta` frames later; the originals stay. Copies outside a clip are dropped for that clip. One undo step.</summary>
    void DuplicateKeys(IReadOnlyList<Clip> clips, IReadOnlyList<KeyRef> keys, int delta);
}
