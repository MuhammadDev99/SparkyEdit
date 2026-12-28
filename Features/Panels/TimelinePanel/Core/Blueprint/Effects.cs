using SparkyEdit.AssetPanel;
using ParticleShape = SparkyEdit.PlaybackPipeline.SceneComposition.ParticleEmitterShape;
using System;
using System.Collections.Generic;
using System.Linq;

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
    Func<Clip, bool>? ClipFilter = null, // null = every clip of those types; otherwise only the clips that pass (the Light's Range: a Light, not a Sun)
    bool PanelHidden = false, // true = the Effect Controls never list the row at all (no row view, no lane, no model row): for parameters that are data, not controls (the 128 points of a roto outline). Scripts, presets and the renderer still use it
    Func<Clip, bool>? ShownWhen = null, // null = always shown; otherwise the Effect Controls only SHOW the row for the clips that pass (the cone's top width: a Cone emitter). Display only: the parameter still exists, scripts and presets can set it, its values are kept
    Func<Clip, int, bool>? ShownWhenAt = null // frame-aware version of ShownWhen (e.g. mask rows that depend on an animated mask.mode or mask.count)
)
{
    /// <summary>True when this very clip has the parameter: its type (see <see cref="AppliesToType"/>) and the optional clip filter.</summary>
    public bool AppliesToClip(Clip clip) => AppliesToType(clip.Type) && (ClipFilter == null || ClipFilter(clip));

    /// <summary>True when the Effect Controls show this row for this clip (see <see cref="ShownWhen"/>). Unlike <see cref="AppliesToClip"/> this never decides whether the clip HAS the parameter.</summary>
    public bool IsShownFor(Clip clip) => ShownWhen == null || ShownWhen(clip);

    /// <summary>Frame-aware version of <see cref="IsShownFor(Clip)"/>.</summary>
    public bool IsShownFor(Clip clip, int localFrame) => ShownWhenAt != null ? ShownWhenAt(clip, localFrame) : IsShownFor(clip);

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
    /// <summary>
    /// What the effect does and when to use it, in plain words: which clips it is for, what its parameters do, and anything that must be on for it to show (the 3D Text depth needs the clip in 3D).
    /// REQUIRED (the compiler refuses an effect without one): the AI connected through MCP reads it in get_catalog, so an effect without it is an effect the AI does not know how to use.
    /// Effects of the Effects panel take it from their .speffect file ("description").
    /// </summary>
    public required string Description { get; init; }

    /// <summary>
    /// Set for an effect of the Effects panel (a shader, see <see cref="SparkyEdit.EffectsPanel.EffectLibrary"/>): unlike the built-in effects it is NOT on every clip of its types, only on the clips it was applied to
    /// (the <see cref="ClipFilter"/> checks that), it can be removed again and it draws as a pixel shader. Null for the built-in effects.
    /// </summary>
    public SparkyEdit.EffectsPanel.ShaderEffectDefinition? Library { get; init; }

    /// <summary>
    /// Set for the Tracking effect (see <see cref="EffectRegistry.TrackLink"/>): a built-in effect that is NOT on every clip but only on the clips a track was dropped on, so it behaves like an applied effect
    /// (it stays on the clip while it holds default values, it can be removed) without being a shader.
    /// </summary>
    public bool IsTrackLink { get; init; }

    public bool IsApplied => Library != null || IsTrackLink;

    /// <summary>True when this very clip has the effect: its type is one of <see cref="AppliesTo"/> and it passes the optional <see cref="ClipFilter"/> (the Light effect: only Sun / Light clips, not every 3D clip).</summary>
    public bool AppliesToClip(Clip clip) => AppliesToType(clip.Type) && (ClipFilter == null || ClipFilter(clip)) && (Instance == 0 || Library == null || clip.Effects?.Has(Ref) == true);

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

    /// <summary>
    /// Which copy of the effect this definition stands for. 0 for the registry's own definition; an effect of the Effects panel can sit on a clip several times (instances 0, 1, 2 ...,
    /// unless its file says <c>"singleInstance": true</c>), and the panel / operations work on a copy made with <c>def with { Instance = n }</c>. For instance > 0 a clip only counts when it carries that very instance.
    /// </summary>
    public int Instance { get; init; }

    public EffectRef Ref => new(Id, Instance);

    /// <summary>The key a collapsed section is remembered by: the id, plus the instance for the second copy and later.</summary>
    public string SectionKey => Instance == 0 ? Id : Id + "#" + Instance;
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
        ClipType.Video, ClipType.Image, ClipType.Sequence, ClipType.Project, ClipType.Text, ClipType.ThreeD, ClipType.Vector, ClipType.Particles, ClipType.Custom,
    ];

    /// <summary>
    /// Clip types that have the Transform "3D" switch (2D layer over the scene, or part of the 3D scene). Must stay above <see cref="Transform"/> (static init order).
    /// An AUDIO clip has it too: off = plain 2D sound, on = the clip is a speaker standing in the 3D room (see <c>RenderMode.IsThreeDSound</c>).
    /// </summary>
    public static readonly ClipType[] SwitchableTo3D = [ClipType.Video, ClipType.Project, ClipType.Image, ClipType.Sequence, ClipType.Text, ClipType.Particles, ClipType.Custom, ClipType.Audio];

    /// <summary>Clip types that have the Transform "Track Order" switch (see <c>RenderMode.IsTrackOrdered</c>). Must stay above <see cref="Transform"/> (static init order).</summary>
    public static readonly ClipType[] TrackOrderable = [ClipType.Video, ClipType.Project, ClipType.Image, ClipType.Text, ClipType.Particles, ClipType.Custom, ClipType.ThreeD];

    /// <summary>Clip types that have the Transform "Depth Mesh" group (Stage 10): footage whose depth can be generated in the Depth panel. Must stay above <see cref="Transform"/> (static init order).</summary>
    public static readonly ClipType[] DepthMeshable = [ClipType.Video, ClipType.Image];

    /// <summary>Clip types that support Transform "Scale Within Bounds" (UV-space zoom inside unscaled bounds). Must stay above <see cref="Transform"/> (static init order).</summary>
    private static readonly ClipType[] BoundsScalable = [ClipType.Video, ClipType.Image, ClipType.Sequence, ClipType.Project, ClipType.Text, ClipType.Vector, ClipType.Particles, ClipType.Custom];

    private static bool IsScaleWithinBounds(Clip clip, int localFrame) => ClipEffects.Get(clip.Effects, Transform.Ref, "scaleWithinBounds", localFrame).AsBool;

    private static readonly ParamDependency DepthMeshOn = new("depthMesh", true);

    /// <summary>The clip types with a Transform: the visual ones, sound (only its 3D switch, Position and Rotation: where the speaker stands and which way it faces), and templates.</summary>
    private static readonly ClipType[] WithTransform = [.. Visual, ClipType.Audio, ClipType.Template];

    public static readonly EffectDef Transform = new(
        "transform",
        "Transform",
        WithTransform,
        [
            // Video / image / text: false = 2D (drawn flat over the 3D scene, track order decides who is on top, every Z value is ignored),
            // true = 3D (part of the 3D scene, ordered by distance from the camera, the track is ignored). Built-in 3D objects are always 3D. See RenderMode.
            // Audio: false = plain 2D sound, true = a speaker in the 3D room, ray traced (Position = where it stands, Rotation X / Y / Z = how it is turned: X tips it, Y turns it, Z rolls it).
            new ParamDef("mode3d", "3D", ParamKind.Bool, ParamValue.Of(false), AppliesTo: SwitchableTo3D),
            new ParamDef("position", "Position", ParamKind.Vector3, new ParamValue(0, 0, 0), -1e6, 1e6, -100, 100, Step: 0.1, Decimals: 2),
            new ParamDef("rotation", "Rotation", ParamKind.Vector3, new ParamValue(0, 0, 0), -36000, 36000, -360, 360, Step: 0.5, Unit: "°", Decimals: 1),
            // The camera (a camera clip) only has a Position and a Rotation: scale, anchor and corner pin mean nothing to it
            // A speaker (audio clip) has no size and no anchor either
            new ParamDef("scale", "Scale", ParamKind.Vector3, new ParamValue(100, 100, 100), 0, 10000, 0, 400, Step: 0.5, Unit: "%", Decimals: 1, ClipFilter: IsNotCameraOrSound),
            new ParamDef("uniformScale", "Uniform Scale", ParamKind.Bool, ParamValue.Of(true), ClipFilter: IsNotCameraOrSound),
            new ParamDef("scaleWithinBounds", "Scale Within Bounds", ParamKind.Bool, ParamValue.Of(false), AppliesTo: BoundsScalable),
            new ParamDef("scaleZoom", "Zoom", ParamKind.Number, new ParamValue(100), 0, 10000, 0, 400, Step: 0.5, Unit: "%", Decimals: 1, AppliesTo: BoundsScalable, ShownWhenAt: IsScaleWithinBounds),
            new ParamDef("scaleOffset", "Zoom Offset", ParamKind.Vector2, new ParamValue(0, 0), -1e6, 1e6, -100, 100, Step: 0.5, Unit: "%", Decimals: 1, AppliesTo: BoundsScalable, ShownWhenAt: IsScaleWithinBounds),
            new ParamDef("scaleEdgeFill", "Blank Fill", ParamKind.Choice, new ParamValue(0), 0, 3, Choices: ["Transparent", "Repeat Edges", "Mirror", "Tile"], AppliesTo: BoundsScalable, ShownWhenAt: IsScaleWithinBounds),
            new ParamDef("anchor", "Anchor Point", ParamKind.Vector3, new ParamValue(0, 0, 0), -1e6, 1e6, -100, 100, Step: 0.1, Decimals: 2, ClipFilter: IsNotCameraOrSound),
            // Corner pin: points relative to the element's bounding box (0..1). 4 for flat elements, 8 for elements with depth (see CornerPin)
            .. CornerPin.BuildParams().Select(static pin => pin with { ClipFilter = IsNotCamera }),
            // Track Order: on = the clip is drawn by its TRACK (a higher track is on top) even when it is 3D, in a group that is drawn first, under the 3D clips that do not have it.
            // This is how a video sits behind the 3D objects of a solved scene: video on a low track with Track Order on, 3D objects above it. Off (default) = the rules of the 3D switch.
            new ParamDef("trackOrder", "Track Order", ParamKind.Bool, ParamValue.Of(false), AppliesTo: TrackOrderable, ClipFilter: IsNotCamera),
            // Depth Mesh (Stage 10, video / image only, needs "3D" on and depth generated in the Depth panel): the picture is drawn on a grid pushed out by its depth, so a camera move shows real parallax.
            // Strength = how far the nearest point stands in front of the farthest, in % of the picture's height. Focus = the depth (0 far .. 100 near) that stays on the clip's own plane.
            // Edge Fill: Cut drops the stretched triangles over a depth jump (clean silhouettes), Stretch keeps them (a rubber sheet). Edge Cut = the jump (% of the depth range) from which Cut drops a triangle.
            new ParamDef("depthMesh", "Depth Mesh", ParamKind.Bool, ParamValue.Of(false), AppliesTo: DepthMeshable),
            new ParamDef("depthStrength", "Depth Strength", ParamKind.Number, new ParamValue(30), 0, 200, 0, 100, Step: 1, Unit: "%", Decimals: 0, EnabledWhen: DepthMeshOn, AppliesTo: DepthMeshable),
            new ParamDef("depthFocus", "Depth Focus", ParamKind.Number, new ParamValue(50), 0, 100, 0, 100, Step: 1, Unit: "%", Decimals: 0, EnabledWhen: DepthMeshOn, AppliesTo: DepthMeshable),
            new ParamDef("meshResolution", "Mesh Resolution", ParamKind.Number, new ParamValue(256), 64, 512, 64, 512, Step: 16, Decimals: 0, EnabledWhen: DepthMeshOn, AppliesTo: DepthMeshable),
            new ParamDef("edgeFill", "Edge Fill", ParamKind.Choice, new ParamValue(0), 0, 1, Choices: ["Cut", "Stretch"], EnabledWhen: DepthMeshOn, AppliesTo: DepthMeshable),
            new ParamDef("edgeCut", "Edge Cut", ParamKind.Number, new ParamValue(8), 0.5, 100, 0.5, 30, Step: 0.5, Unit: "%", Decimals: 1, EnabledWhen: DepthMeshOn, AppliesTo: DepthMeshable),
            new ParamDef("depthSmoothing", "Depth Smoothing", ParamKind.Number, new ParamValue(0), 0, 5, 0, 5, Step: 1, Unit: " fr", Decimals: 0, EnabledWhen: DepthMeshOn, AppliesTo: DepthMeshable),
        ]
    )
    {
        Description = "Place, size and turn a visual clip (and aim a sound): Position, Rotation, Scale (uniform or per axis), Anchor and Corner Pin. Mode 3D puts a text, video, image or particles clip into the 3D scene, where it can be turned, moved in Z and lit; Track Order is a switch for clips that should be drawn in track order.",
    };

    /// <summary>False for a camera clip (the Camera asset) and for a Sky clip: they have no size, no opacity and no material (a camera: a place, an aim and a lens; a sky: only its Rotation, which turns the compass).</summary>
    private static bool IsNotCamera(Clip clip) => clip.Asset is not PrimitiveAsset { Shape: PrimitiveShape.Camera or PrimitiveShape.Sky };

    /// <summary>False for a camera clip and for an audio clip (a speaker): the Transform parameters about size and anchor mean nothing to them.</summary>
    private static bool IsNotCameraOrSound(Clip clip) => clip.Type != ClipType.Audio && IsNotCamera(clip);

    /// <summary>The clip types that have an Opacity: the visual ones, adjustment layers, and templates.</summary>
    private static readonly ClipType[] WithOpacity = [.. Visual, ClipType.Adjustment, ClipType.Template];

    public static readonly EffectDef Opacity = new(
        "opacity",
        "Opacity",
        WithOpacity,
        [
            new ParamDef("opacity", "Opacity", ParamKind.Number, new ParamValue(100), 0, 100, 0, 100, Step: 0.5, Unit: "%", Decimals: 1),
            // How the clip's picture is mixed with what is under it (2D layers, and 3D objects / models / pictures / particles). Index = BlendModes.Names order; saved in project files: only ever add at the END.
            // An adjustment layer has none (it mixes its effects in by opacity). Not animatable as a curve: a mode jumps (a Hold key switches it mid clip).
            new ParamDef("blendMode", "Blend Mode", ParamKind.Choice, new ParamValue(0), 0, SparkyEdit.PlaybackPipeline.SceneComposition.BlendModes.Names.Count - 1, Choices: SparkyEdit.PlaybackPipeline.SceneComposition.BlendModes.Names, ClipFilter: static clip => clip.Type != ClipType.Adjustment),
            new ParamDef("trackMatte", "Track Matte", ParamKind.Choice, new ParamValue(0), 0, 4, Choices: ["None", "Alpha Matte", "Alpha Inverted", "Luma Matte", "Luma Inverted"], ClipFilter: static clip => clip.Type != ClipType.Adjustment),
            new ParamDef("matteClip", "Matte Source", ParamKind.Number, new ParamValue(0), 0, int.MaxValue, Step: 1, Decimals: 0, PanelHidden: true, ClipFilter: static clip => clip.Type != ClipType.Adjustment),
        ],
        IsNotCamera
    )
    {
        Description = "How see-through a visual clip is (on an adjustment layer: how much of what its effects do is mixed in), plus its Blend Mode (Screen, Multiply, Overlay ...), which mixes the clip with everything below it.",
    };

    public static readonly EffectDef Volume = new(
        "volume",
        "Volume",
        [ClipType.Audio, ClipType.Sequence, ClipType.Template],
        [new ParamDef("level", "Level", ParamKind.Number, new ParamValue(0), -96, 15, -60, 15, Step: 0.1, Unit: "dB", Decimals: 1)]
    )
    {
        Description = "Loudness of an audio clip or sequence in dB (-96 is silent, up to +15). Keyframe it for fades and ducking.",
    };

    /// <summary>
    /// The light of a Sun or Light clip (and only those). Colour and Intensity are keyframable like everything else; Cast shadows is a plain switch: shadows are ray traced only (no shadow map),
    /// so the first Sun that has it on casts the sun's shadow and every Light that has it on casts a bulb shadow. Intensity multiplies the clip's Opacity (which stays capped at 100%), so a light can also be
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
            new ParamDef("castShadows", "Cast Shadows", ParamKind.Bool, ParamValue.Of(true)),
        ],
        static clip => clip.Asset is PrimitiveAsset { Shape: PrimitiveShape.Sun or PrimitiveShape.Light }
    )
    {
        Description = "The light of a Sun or Light clip (and only those): Color, Hue, Intensity, Range and Cast Shadows (ray traced). Intensity multiplies the clip's Opacity, so a light can be driven above its default strength.",
    };

    /// <summary>
    /// Material of a built-in 3D object or an imported model (not a Sun / Light). "Unlit" = no light interaction: the colour / texture is drawn as it is (ambient, lights
    /// and specular are ignored) and the object casts no shadow. For a skybox (a big sphere or model around the scene) and any backdrop that must not be shaded.
    /// </summary>
    public static readonly EffectDef Material = new(
        "material",
        "Material",
        [ClipType.ThreeD, ClipType.Text],
        [
            new ParamDef("materialAsset", "PBR Material", ParamKind.Number, new ParamValue(0), 0, int.MaxValue, Step: 1, Decimals: 0, Animatable: false, PanelHidden: true),
            new ParamDef("unlit", "Unlit (No Light Interaction)", ParamKind.Bool, ParamValue.Of(false)),
        ],
        static clip => clip.Type == ClipType.Text || clip.Asset is not PrimitiveAsset { Shape: PrimitiveShape.Sun or PrimitiveShape.Light or PrimitiveShape.Camera or PrimitiveShape.Sky }
    )
    {
        Description = "Material of a built-in 3D object, imported model, or 3D text: assign a PBR Material from Assets (metallic, roughness, normal/AO/emissive maps) or toggle Unlit so the colour/texture is drawn without lighting or shadows.",
    };

    /// <summary>The skeleton of an imported rigged model clip (null for every other clip, or while the model is not parsed yet: it is parsed when it is imported and on its first draw).</summary>
    public static SparkyEdit.PlaybackPipeline.SceneComposition.ModelSkeleton? SkeletonOf(Clip clip)
        => clip.Asset is ModelAsset model && clip.Type == ClipType.ThreeD ? ModelImporter.TrySkeletonOf(model) : null;

    private static bool IsRiggedModel(Clip clip) => SkeletonOf(clip) is { Count: > 0 };

    /// <summary>Parameter key of bone <paramref name="bone"/> of the Pose effect (part of the file format: never change it).</summary>
    public static string PoseKey(int bone) => "b" + bone.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static ParamDef[] BuildPoseParams()
    {
        var list = new ParamDef[SparkyEdit.PlaybackPipeline.SceneComposition.ModelSkeleton.MaxPosable];
        for (int i = 0; i < list.Length; i++)
        {
            int bone = i;
            // The label is replaced by the bone's real name in the Effect Controls (EffectControlsContext); the row only exists for the bones the clip's model has
            list[i] = new ParamDef(PoseKey(bone), "Bone " + (bone + 1), ParamKind.Vector3, new ParamValue(0, 0, 0), -36000, 36000, -180, 180, Step: 0.5, Unit: "°", Decimals: 1,
                ClipFilter: clip => (SkeletonOf(clip)?.PosableCount ?? 0) > bone);
        }
        return list;
    }

    /// <summary>
    /// Pose of an imported rigged model (a glTF with a skeleton), one Rotation row per bone (X / Y / Z in degrees, applied in the bone's own rest axes, the same convention as the clip's Rotation).
    /// Keyframe a row to animate that bone. Only on a clip whose model has bones; at most the first 128 bones can be posed. Poses are rotations only: the clip's Transform still moves the whole model.
    /// The Scene Viewer's Pose mode edits these rows by dragging bones.
    /// </summary>
    public static readonly EffectDef Pose = new(
        "pose",
        "Pose",
        [ClipType.ThreeD],
        BuildPoseParams(),
        IsRiggedModel
    )
    {
        Description = "Pose of an imported rigged 3D model: one Rotation row per bone (X / Y / Z in degrees, turned in the bone's own rest axes like the clip's Rotation). Keyframe a bone to animate it. Only on a model that has a skeleton; rotation only (the clip's Transform moves the whole model). The Scene Viewer's Pose mode edits these rows by dragging bones.",
    };

    /// <summary>
    /// The lens of a camera clip (and only those). The camera's place and aim are the clip's Transform (Position is an offset from the default camera, Rotation turns it:
    /// +Y pans right, +X tilts down, +Z rolls clockwise). Field of View is the vertical angle: with the default Position the canvas always exactly fills the picture, a wider
    /// lens only adds more perspective (keyframe it together with Position Z for a dolly zoom). Keep these numbers in step with SceneProjection (default 50, 10..120).
    /// </summary>
    public static readonly EffectDef Camera = new(
        "camera",
        "Camera",
        [ClipType.ThreeD],
        [
            new ParamDef("fov", "Field of View", ParamKind.Number, new ParamValue(50), 10, 120, 10, 120, Step: 1, Unit: "°", Decimals: 0),
            // Perspective (the default): a real camera, depth makes things smaller the farther they are. Orthographic: the camera still moves and turns but size never depends on depth (Field of View is then unused).
            // Keyframeable like the Text dropdowns: it only has hold keys, the picture switches at the key.
            new ParamDef("projection", "Projection", ParamKind.Choice, new ParamValue(0), 0, 1, Choices: ["Perspective", "Orthographic"]),
            // Depth of Field (perspective only): what is nearer or farther than the focus distance is blurred, like a real lens. Something that comes close to the camera blurs and spreads over
            // the picture behind it. Focus Distance is in metres from the camera (the default is where the canvas sits at the default Field of View, so a layer at Z 0 is sharp: keyframe it
            // for a rack focus). Blur Amount is the size of the out of focus blur (the aperture): 100 = the farthest background is blurred with a radius of 3% of the frame height.
            new ParamDef("dof", "Depth of Field", ParamKind.Bool, ParamValue.Of(false)),
            new ParamDef("focusDistance", "Focus Distance", ParamKind.Number, new ParamValue(Math.Round(SparkyEdit.PlaybackPipeline.SceneComposition.SceneProjection.DistanceFor(SparkyEdit.PlaybackPipeline.SceneComposition.SceneProjection.DefaultFieldOfViewDegrees) / SparkyEdit.PlaybackPipeline.SceneComposition.ScenePolicy.ModelUnitWorld, 1)), 0.1, 1000, 0.5, 30, Step: 0.1, Unit: "m", Decimals: 1, EnabledWhen: new ParamDependency("dof", true)),
            new ParamDef("blurAmount", "Blur Amount", ParamKind.Number, new ParamValue(40), 0, 100, 0, 100, Step: 1, Unit: "%", Decimals: 0, EnabledWhen: new ParamDependency("dof", true)),
        ],
        static clip => clip.Asset is PrimitiveAsset { Shape: PrimitiveShape.Camera }
    )
    {
        Description = "The lens of a camera clip (and only those): Field of View, Projection, depth of field (Focus Distance, Blur Amount). Where the camera stands and where it looks is the clip's Transform (Position offsets the default camera, Rotation turns it). Keyframe Field of View together with Position Z for a dolly zoom.",
    };

    private static bool IsSky(Clip clip) => clip.Asset is PrimitiveAsset { Shape: PrimitiveShape.Sky };

    /// <summary>
    /// The sky and weather of a Sky clip (and only those). Time of Day moves the sun and moon across the sky and decides the colours and the light on the scene; keyframe it (e.g. 6 -> 20) for a day that passes.
    /// Clouds, fog, rain and snow are keyframable too, so a storm can roll in. Fog / rain / snow are drawn over the 3D scene only (2D layers stay clean). Light Scene lets the sky light the scene; a Sun clip on the
    /// timeline always wins over it. The sky clip's Rotation Y turns the compass (north is straight ahead, into the screen). Colours are in linear light like every colour parameter.
    /// </summary>
    public static readonly EffectDef Sky = new(
        "sky",
        "Sky",
        [ClipType.ThreeD],
        [
            new ParamDef("timeOfDay", "Time of Day", ParamKind.Number, new ParamValue(12), -48, 72, 0, 24, Step: 0.05, Unit: "h", Decimals: 2),
            new ParamDef("latitude", "Latitude", ParamKind.Number, new ParamValue(40), -90, 90, -90, 90, Step: 1, Unit: "°", Decimals: 0),
            new ParamDef("sunTilt", "Season (Sun Tilt)", ParamKind.Number, new ParamValue(0), -23.4, 23.4, -23.4, 23.4, Step: 0.1, Unit: "°", Decimals: 1),
            new ParamDef("haze", "Haze", ParamKind.Number, new ParamValue(15), 0, 100, 0, 100, Step: 1, Unit: "%", Decimals: 0),
            new ParamDef("stars", "Stars", ParamKind.Number, new ParamValue(100), 0, 100, 0, 100, Step: 1, Unit: "%", Decimals: 0),
            new ParamDef("moon", "Moon", ParamKind.Bool, ParamValue.Of(true)),
            // 0 = new moon, 50 = full moon, 100 = new again
            new ParamDef("moonPhase", "Moon Phase", ParamKind.Number, new ParamValue(50), 0, 100, 0, 100, Step: 1, Unit: "%", Decimals: 0, EnabledWhen: new ParamDependency("moon", true)),
            new ParamDef("cloudCoverage", "Cloud Coverage", ParamKind.Number, new ParamValue(30), 0, 100, 0, 100, Step: 1, Unit: "%", Decimals: 0),
            new ParamDef("cloudDensity", "Cloud Density", ParamKind.Number, new ParamValue(55), 0, 100, 0, 100, Step: 1, Unit: "%", Decimals: 0),
            new ParamDef("cloudSpeed", "Cloud Speed", ParamKind.Number, new ParamValue(100), -1000, 1000, 0, 400, Step: 1, Unit: "%", Decimals: 0),
            new ParamDef("fogDensity", "Fog Density", ParamKind.Number, new ParamValue(0), 0, 100, 0, 100, Step: 1, Unit: "%", Decimals: 0),
            new ParamDef("fogAuto", "Fog Takes Sky Colour", ParamKind.Bool, ParamValue.Of(true)),
            new ParamDef("fogColor", "Fog Color", ParamKind.Color, new ParamValue(0.55, 0.60, 0.68, 1.0), 0, 1, 0, 1, Step: 0.01, Decimals: 3, EnabledWhen: new ParamDependency("fogAuto", false)),
            new ParamDef("rain", "Rain", ParamKind.Number, new ParamValue(0), 0, 100, 0, 100, Step: 1, Unit: "%", Decimals: 0),
            new ParamDef("snow", "Snow", ParamKind.Number, new ParamValue(0), 0, 100, 0, 100, Step: 1, Unit: "%", Decimals: 0),
            new ParamDef("wind", "Wind", ParamKind.Number, new ParamValue(0), -100, 100, -100, 100, Step: 1, Unit: "%", Decimals: 0),
            new ParamDef("lightning", "Lightning", ParamKind.Number, new ParamValue(0), 0, 100, 0, 100, Step: 1, Unit: "%", Decimals: 0),
            new ParamDef("lightScene", "Light the Scene", ParamKind.Bool, ParamValue.Of(true)),
            new ParamDef("lightIntensity", "Light Intensity", ParamKind.Number, new ParamValue(100), 0, 1000, 0, 300, Step: 1, Unit: "%", Decimals: 0, EnabledWhen: new ParamDependency("lightScene", true)),
            new ParamDef("exposure", "Sky Exposure", ParamKind.Number, new ParamValue(100), 0, 1000, 0, 300, Step: 1, Unit: "%", Decimals: 0),
        ],
        IsSky
    )
    {
        Description = "The sky and weather of a Sky clip (and only those): Time of Day (keyframe it for a day that passes), Latitude and Season, Haze, Stars, Moon and Moon Phase, Cloud Coverage / Density / Speed, Fog (Density, colour), Rain, Snow, Wind, Lightning, and whether the sky Lights the Scene. Draws a procedural sky behind everything; fog, rain and snow are drawn over the 3D scene only. A Sun clip on the timeline overrides the sky's own sun light. Rotation Y of the clip turns the compass.",
    };

    /// <summary>
    /// The look of a text clip: every part of it can be keyframed. The dropdowns (Font, Align) and the switches (Bold, Italic, All Caps, Shadow) only have hold keys: the value jumps at the key.
    /// The Font key holds the index in <see cref="SparkyEdit.AssetPanel.TextFonts"/>. A text clip is seeded with its asset's look (see <see cref="SparkyEdit.AssetPanel.TextStyling"/>).
    /// </summary>
    public static readonly EffectDef Text = new(
        "text",
        "Text",
        [ClipType.Text],
        [
            new ParamDef("font", "Font", ParamKind.Choice, new ParamValue(SparkyEdit.AssetPanel.TextFonts.DefaultIndex), 0, Math.Max(0, SparkyEdit.AssetPanel.TextFonts.Names.Count - 1), Choices: SparkyEdit.AssetPanel.TextFonts.Names),
            new ParamDef("size", "Size", ParamKind.Number, new ParamValue(96), 4, 1000, 8, 300, Step: 1, Unit: "px", Decimals: 0),
            new ParamDef("lineSpacing", "Line Spacing", ParamKind.Number, new ParamValue(1.1), 0.5, 4, 0.5, 2, Step: 0.05, Decimals: 2),
            new ParamDef("bold", "Bold", ParamKind.Bool, ParamValue.Of(true)),
            new ParamDef("italic", "Italic", ParamKind.Bool, ParamValue.Of(false)),
            // Shows every letter as a capital (the words in the box stay as they were typed, so switching it off brings them back). Only how the text is drawn: nothing in it moves or shifts.
            new ParamDef("allCaps", "All Caps", ParamKind.Bool, ParamValue.Of(false)),
            new ParamDef("shadow", "Shadow", ParamKind.Bool, ParamValue.Of(false)),
            // The drop shadow in full: colour, opacity, where it falls (X / Y), how soft it is (Blur) and how much bigger than the letters (Spread). All keyframable; only used while Shadow is on.
            new ParamDef("shadowColor", "Shadow Color", ParamKind.Color, new ParamValue(0.0, 0.0, 0.0, 1.0), 0, 1, 0, 1, Step: 0.01, Decimals: 3, EnabledWhen: new ParamDependency("shadow", true)),
            new ParamDef("shadowOpacity", "Shadow Opacity", ParamKind.Number, new ParamValue(100.0 * 170.0 / 255.0), 0, 100, 0, 100, Step: 1, Unit: "%", Decimals: 0, EnabledWhen: new ParamDependency("shadow", true)),
            new ParamDef("shadowX", "Shadow X", ParamKind.Number, new ParamValue(6), -500, 500, -100, 100, Step: 0.5, Unit: "px", Decimals: 1, EnabledWhen: new ParamDependency("shadow", true)),
            new ParamDef("shadowY", "Shadow Y", ParamKind.Number, new ParamValue(6), -500, 500, -100, 100, Step: 0.5, Unit: "px", Decimals: 1, EnabledWhen: new ParamDependency("shadow", true)),
            new ParamDef("shadowBlur", "Shadow Blur", ParamKind.Number, new ParamValue(4), 0, 40, 0, 40, Step: 0.5, Unit: "px", Decimals: 1, EnabledWhen: new ParamDependency("shadow", true)),
            new ParamDef("shadowSpread", "Shadow Spread", ParamKind.Number, new ParamValue(0), 0, 100, 0, 40, Step: 0.5, Unit: "px", Decimals: 1, EnabledWhen: new ParamDependency("shadow", true)),
            new ParamDef("align", "Align", ParamKind.Choice, new ParamValue(1), 0, 2, Choices: ["Left", "Center", "Right"]),
            new ParamDef("color", "Color", ParamKind.Color, new ParamValue(1.0, 1.0, 1.0, 1.0), 0, 1, 0, 1, Step: 0.01, Decimals: 3),
            new ParamDef("outlineWidth", "Outline Width", ParamKind.Number, new ParamValue(0), 0, 100, 0, 20, Step: 0.5, Unit: "px", Decimals: 1),
            new ParamDef("outlineColor", "Outline Color", ParamKind.Color, new ParamValue(0.0, 0.0, 0.0, 1.0), 0, 1, 0, 1, Step: 0.01, Decimals: 3),
            // A box behind the whole text: colour, opacity, how far it reaches beyond the letters (Expansion), how round its corners are (Roundness) and how soft its edge is (Smoothness). All keyframable; only used while Background is on.
            new ParamDef("background", "Background", ParamKind.Bool, ParamValue.Of(false)),
            new ParamDef("bgColor", "Background Color", ParamKind.Color, new ParamValue(0.0, 0.0, 0.0, 1.0), 0, 1, 0, 1, Step: 0.01, Decimals: 3, EnabledWhen: new ParamDependency("background", true)),
            new ParamDef("bgOpacity", "Background Opacity", ParamKind.Number, new ParamValue(80), 0, 100, 0, 100, Step: 1, Unit: "%", Decimals: 0, EnabledWhen: new ParamDependency("background", true)),
            new ParamDef("bgExpand", "Background Expansion", ParamKind.Number, new ParamValue(16), 0, 300, 0, 100, Step: 0.5, Unit: "px", Decimals: 1, EnabledWhen: new ParamDependency("background", true)),
            new ParamDef("bgRadius", "Background Roundness", ParamKind.Number, new ParamValue(12), 0, 300, 0, 100, Step: 0.5, Unit: "px", Decimals: 1, EnabledWhen: new ParamDependency("background", true)),
            new ParamDef("bgSmooth", "Background Smoothness", ParamKind.Number, new ParamValue(0), 0, 50, 0, 50, Step: 0.5, Unit: "px", Decimals: 1, EnabledWhen: new ParamDependency("background", true)),
            // Letter by letter: Letter Animation says HOW the letters arrive / leave, Letter Reveal is how far they have got (keyframe 0 -> 100% for an arrival, 100 -> 0% for a departure).
            // At 100% (the default) every letter is in place, so with no keys the text looks as it always did. Overlap: 0 = one letter after the other, 100 = all together (not used by Typewriter).
            new ParamDef("letterMode", "Letter Animation", ParamKind.Choice, new ParamValue(0), 0, 17, Choices: ["Off", "Typewriter", "Fade", "Rise", "Drop", "Pop", "Zoom", "Flip", "Slide", "Bounce", "Elastic", "Wave", "Grow", "Stretch", "Scatter", "Spiral", "Glitch", "Flap"], PanelHidden: true),
            new ParamDef("letterProgress", "Letter Reveal", ParamKind.Number, new ParamValue(100), 0, 100, 0, 100, Step: 1, Unit: "%", Decimals: 0, PanelHidden: true),
            new ParamDef("letterOrder", "Letter Order", ParamKind.Choice, new ParamValue(0), 0, 8, Choices: ["Forward", "Backward", "Center Out", "Edges In", "Random", "Words Forward", "Words Backward", "Words Center Out", "Words Random"], PanelHidden: true),
            new ParamDef("letterOverlap", "Letter Overlap", ParamKind.Number, new ParamValue(50), 0, 100, 0, 100, Step: 1, Unit: "%", Decimals: 0, PanelHidden: true),
            // Word Sync: the text reacts to the moment each word is SPOKEN (the times come from the transcript the caption clips were made from; a text without them spreads its words over the clip).
            // Word Sync is HOW (Off keeps the text as it is), Word Color the highlight colour (fully transparent = none), Word Strength how strong the motion is (100% = the preset's own).
            new ParamDef("wordMode", "Word Sync", ParamKind.Choice, new ParamValue(0), 0, 6, Choices: ["Off", "Highlight", "Karaoke", "Pop", "Bounce", "Focus", "Reveal"]),
            new ParamDef("wordColor", "Word Color", ParamKind.Color, SparkyEdit.AssetPanel.TextStyling.FromSrgb(0xFFFFE23D), 0, 1, 0, 1, Step: 0.01, Decimals: 3),
            new ParamDef("wordStrength", "Word Strength", ParamKind.Number, new ParamValue(100), 0, 200, 0, 200, Step: 1, Unit: "%", Decimals: 0),
        ]
    )
    {
        Description = "The look of a text clip: Font, Size, Line Spacing, Bold, Italic, All Caps, Align, Color, Outline, Shadow, a Background box, the Letter animation (mode, progress, order, overlap) and Word Sync (highlights, pops or bounces each word at the moment it is spoken). Most values can be keyframed; Font, Align and the switches only jump at a key.",
    };

    /// <summary>
    /// 3D Text (and only text clips): a real solid behind the letters (side walls and a back face, lit and shadow casting like any 3D object). A separate effect, so the Text effect stays what it was.
    /// It shows on a text clip that is switched to 3D (Transform > 3D): turn it, move it in Z, put lights and a camera around it. Depth is how far it reaches back, in pixels of the canvas
    /// (0 = flat text); Side Color is the colour of the walls and the back (the front keeps the letters' own colour). Both can be keyframed.
    /// </summary>
    public static readonly EffectDef Text3D = new(
        "text3d",
        "3D Text",
        [ClipType.Text],
        [
            new ParamDef("depth", "3D Depth", ParamKind.Number, new ParamValue(0), 0, 500, 0, 150, Step: 1, Unit: "px", Decimals: 0),
            new ParamDef("color", "3D Side Color", ParamKind.Color, SparkyEdit.AssetPanel.TextStyling.FromSrgb(0xFF3C4468), 0, 1, 0, 1, Step: 0.01, Decimals: 3),
        ]
    )
    {
        Description = "Gives a text clip real depth: a solid with side walls and a back face behind the letters, lit and shadow casting like any 3D object. 3D Depth is how far it reaches back in canvas pixels (0 = flat text); 3D Side Color is the colour of the walls and the back (the front keeps the letters' own colour). Both can be keyframed. It only shows once the clip is switched to 3D: turn Transform > Mode 3D on, then turn the text (Rotation), move it in Z and put lights and a camera around it. The text presets \"3D Extrude\" and the other 3D looks set all of this in one go.",
    };

    // What an emitter is when nothing is set: the defaults of the parameters below are read from here, so the effect and ParticleSettings can never disagree about what "not stored" means.
    // Must stay above Particles (static init order).
    private static readonly SparkyEdit.PlaybackPipeline.SceneComposition.ParticleSettings ParticleDefaults = new();

    // Which Particles rows the Effect Controls show for which emitter shape (ParamDef.ShownWhen: display only, nothing is removed). The shape is a plain value, so the first frame says it all.
    private static ParticleShape EmitterShapeOf(Clip clip)
        => (ParticleShape)Math.Clamp((int)Math.Round(ClipEffects.Get(clip.Effects, Particles.Ref, "shape", 0).X), 0, 6);

    private static bool EmitterIs(Clip clip, params ParticleShape[] shapes) => Array.IndexOf(shapes, EmitterShapeOf(clip)) >= 0;

    private static bool EmitterHasSize(Clip clip) => EmitterShapeOf(clip) != ParticleShape.Point;

    // A Point and a Line have no "away from the shape", so they always launch along the Direction
    private static bool EmitterCanLaunchFromShape(Clip clip) => EmitterShapeOf(clip) is not (ParticleShape.Point or ParticleShape.Line);

    // The Direction is the arrow of the emitter: it matters unless the particles leave along the shape, and a Cone's axis is always the Direction
    private static bool EmitterUsesDirection(Clip clip)
        => EmitterShapeOf(clip) == ParticleShape.Cone
        || !EmitterCanLaunchFromShape(clip)
        || (int)Math.Round(ClipEffects.Get(clip.Effects, Particles.Ref, "launch", 0).X) == 0;

    // Fill has a meaning for a Circle, a Box (unless it keeps the particles inside: then the box is always full), a Sphere and a Cone
    private static bool EmitterHasFill(Clip clip)
        => EmitterIs(clip, ParticleShape.Disc, ParticleShape.Sphere, ParticleShape.Cone)
        || (EmitterShapeOf(clip) == ParticleShape.Box && !ClipEffects.Get(clip.Effects, Particles.Ref, "confineToBox", 0).AsBool);

    // The old quick sliders (Size, Flame Height, Flicker ...) used to be rows of the Particles section. The template sections (TemplateSections below) replace them: the parameters stay in the file format,
    // hidden, so a project that used one still looks the same.
    private static ParamDef[] QuickParams()
        => [.. SparkyEdit.PlaybackPipeline.SceneComposition.ParticleQuick.All.Select(static q => new ParamDef(
            q.ParamKey, q.Label, ParamKind.Number, new ParamValue(q.Default), q.Min, q.Max, q.SoftMin, q.SoftMax,
            Step: q.Step, Unit: q.Unit, Decimals: q.Decimals, Animatable: q.Animatable,
            ShownWhen: static _ => false))];

    /// <summary>
    /// The look of a particle emitter clip (smoke, clouds, gas, steam, fog; a Particles clip, whose asset is an emitter): every setting of <c>ParticleSettings</c> lives here, per clip, so two clips of the same
    /// emitter asset can differ, and everything else a clip has (Transform, Opacity, 2D / 3D, effects, transitions) works on it as on any picture. The look is drawn per frame from these values
    /// (see <see cref="SparkyEdit.AssetPanel.ParticleStyling"/>). The motion and appearance parameters are keyframable; the structural ones (emitter, rate, lifetime, seed, quality) are plain values,
    /// because changing them mid-clip would make the whole plume jump. Units: positions and sizes in frame heights (1 = the whole height of the picture), speeds in frame heights per second.
    /// Parameter keys are part of the file format: never rename, only add.
    /// </summary>
    public static readonly EffectDef Particles = new(
        "particles",
        "Particles",
        [ClipType.Particles],
        [
            // ---- the old quick sliders: hidden (the template sections replace them), kept so projects that used them look the same
            ..QuickParams(),
            // which template the clip is (a number, see ParticleLibrary.FindByTemplate): only decides which template section is shown, never drawn
            new ParamDef(SparkyEdit.PlaybackPipeline.SceneComposition.ParticleQuick.TemplateParamKey, "Template", ParamKind.Number, new ParamValue(0), 0, 16777215, 0, 16777215, Step: 1, Decimals: 0, Animatable: false, ShownWhen: static _ => false),

            // ---- the emitter: where and how many particles are born
            new ParamDef("shape", "Emitter Shape", ParamKind.Choice, new ParamValue((int)ParticleDefaults.Shape), 0, 7, Choices: ["Point", "Line", "Circle", "Box", "Ring (Circle Outline)", "Sphere", "Cone", "Picture (born from a clip: set up with Sparky.Recipes)"], Animatable: false),
            new ParamDef("emitX", "Emitter X", ParamKind.Number, new ParamValue(ParticleDefaults.EmitX), -0.5, 1.5, 0, 1, Step: 0.01, Decimals: 2, Animatable: false),
            new ParamDef("emitY", "Emitter Y", ParamKind.Number, new ParamValue(ParticleDefaults.EmitY), -0.5, 1.5, 0, 1, Step: 0.01, Decimals: 2, Animatable: false),
            // The size of the shape: the width of a Box, the diameter of a Circle, a Ring, a Sphere and the near end of a Cone, the length of a Line
            new ParamDef("emitWidth", "Emitter Width (Diameter)", ParamKind.Number, new ParamValue(ParticleDefaults.EmitWidth), 0, 100, 0, 40, Step: 0.01, Decimals: 2, Animatable: false, ShownWhen: EmitterHasSize),
            new ParamDef("emitHeight", "Emitter Height (Box, Cone Length)", ParamKind.Number, new ParamValue(ParticleDefaults.EmitHeight), 0, 100, 0, 20, Step: 0.01, Decimals: 2, Animatable: false, ShownWhen: static clip => EmitterIs(clip, ParticleShape.Box, ParticleShape.Cone)),
            // Cone: the width of the far end. 0 = a pointed cone, the same as the width above = a cylinder, bigger = a fan that opens up
            new ParamDef("emitTopWidth", "Cone Far Width (0 = Pointed)", ParamKind.Number, new ParamValue(ParticleDefaults.EmitTopWidth), 0, 100, 0, 40, Step: 0.01, Decimals: 2, Animatable: false, ShownWhen: static clip => EmitterIs(clip, ParticleShape.Cone)),
            // 3D only (the Transform's 3D switch): how deep a Box emitter is. The flat picture has no depth and ignores it.
            new ParamDef("emitDepth", "Emitter Depth (Box, 3D)", ParamKind.Number, new ParamValue(ParticleDefaults.EmitDepth), 0, 100, 0, 40, Step: 0.01, Decimals: 2, Animatable: false, ShownWhen: static clip => EmitterIs(clip, ParticleShape.Box)),
            // Which part of the shape the particles are born in (a Ring is always its outline, a Point and a Line have no inside)
            new ParamDef("fill", "Born In", ParamKind.Choice, new ParamValue((int)ParticleDefaults.Fill), 0, 1, Choices: ["Inside (Whole Shape)", "On the Outline (Skin)"], Animatable: false, ShownWhen: EmitterHasFill),
            // Box emitter: the particles stay inside the box (what leaves one face comes back through the opposite one, fading near the faces), so the box is the area the effect shows in (rain, snow, dust).
            new ParamDef("confineToBox", "Keep Inside Box (Rain)", ParamKind.Bool, ParamValue.Of(ParticleDefaults.ConfineToBox), Animatable: false, ShownWhen: static clip => EmitterIs(clip, ParticleShape.Box)),
            // Particles alive per cubic frame height of the box, so the density stays the same whatever the size of the box (0 = use Rate); Max Particles then follows the box
            new ParamDef("density", "Density (0 = use Rate)", ParamKind.Number, new ParamValue(ParticleDefaults.Density), 0, 5000, 0, 1500, Step: 1, Decimals: 0, Animatable: false, ShownWhen: static clip => EmitterIs(clip, ParticleShape.Box)),
            // Uniform scale of the particles' size and motion (1 = as set). The box above is NOT scaled: use Emitter Width / Height / Depth for the area.
            new ParamDef("scale", "Particle Scale", ParamKind.Number, new ParamValue(ParticleDefaults.Scale), 0.05, 20, 0.1, 5, Step: 0.01, Decimals: 2, Animatable: false),
            new ParamDef("rate", "Rate", ParamKind.Number, new ParamValue(ParticleDefaults.Rate), 0.1, 20000, 0.1, 2000, Step: 0.5, Unit: "/s", Decimals: 1, Animatable: false),
            // The Rate is the Rate of the emitter as the template made it: a bigger emitter gets more particles, a smaller one fewer, so it stays as thick (a fire made wider is not thinner). Off = Rate is a plain number per second.
            new ParamDef("rateFollows", "Keep Thickness When Resized", ParamKind.Bool, ParamValue.Of(ParticleDefaults.RateFollowsEmitter), Animatable: false, ShownWhen: EmitterHasSize),
            // what the Rate was made for (written by the template, never shown)
            new ParamDef("rateRef", "Rate Reference Size", ParamKind.Number, new ParamValue(ParticleDefaults.RateReference), 0, 1000000, 0, 1000000, Step: 0.0001, Decimals: 5, Animatable: false, ShownWhen: static _ => false),
            new ParamDef("rateRefKind", "Rate Reference Kind", ParamKind.Number, new ParamValue(ParticleDefaults.RateReferenceKind), 0, 40, 0, 40, Step: 1, Decimals: 0, Animatable: false, ShownWhen: static _ => false),
            // Seconds the emitter has already been running when the clip starts (0 = it starts empty)
            new ParamDef("prewarm", "Already Running", ParamKind.Number, new ParamValue(ParticleDefaults.Prewarm), 0, 30, 0, 15, Step: 0.1, Unit: "s", Decimals: 1, Animatable: false),
            new ParamDef("seed", "Seed", ParamKind.Number, new ParamValue(ParticleDefaults.Seed), 0, 99999, 0, 999, Step: 1, Decimals: 0, Animatable: false),
            new ParamDef("maxParticles", "Max Particles", ParamKind.Number, new ParamValue(ParticleDefaults.MaxParticles), 10, 100000, 50, 5000, Step: 10, Decimals: 0, Animatable: false),

            // ---- life and motion
            new ParamDef("lifetime", "Lifetime", ParamKind.Number, new ParamValue(ParticleDefaults.Lifetime), 0.1, 30, 0.2, 15, Step: 0.1, Unit: "s", Decimals: 1, Animatable: false),
            new ParamDef("lifetimeVariation", "Lifetime +/-", ParamKind.Number, new ParamValue(ParticleDefaults.LifetimeVariation), 0, 0.95, 0, 0.9, Step: 0.01, Decimals: 2, Animatable: false),
            // Which way a new particle is sent: along the Direction wherever it is born, or away from / towards the shape (a Point and a Line always use the Direction)
            new ParamDef("launch", "Particles Leave", ParamKind.Choice, new ParamValue((int)ParticleDefaults.Launch), 0, 2, Choices: ["Along Direction", "Away from Shape", "Towards Shape"], Animatable: false, ShownWhen: EmitterCanLaunchFromShape),
            // 0 = up, 90 = right (a Cone points this way too)
            new ParamDef("direction", "Direction", ParamKind.Number, new ParamValue(ParticleDefaults.Direction), -360, 360, -180, 180, Step: 1, Unit: "°", Decimals: 0, ShownWhen: EmitterUsesDirection),
            new ParamDef("spread", "Spread", ParamKind.Number, new ParamValue(ParticleDefaults.Spread), 0, 360, 0, 360, Step: 1, Unit: "°", Decimals: 0),
            new ParamDef("speed", "Speed", ParamKind.Number, new ParamValue(ParticleDefaults.Speed), 0, 3, 0, 1, Step: 0.005, Decimals: 3),
            new ParamDef("speedVariation", "Speed +/-", ParamKind.Number, new ParamValue(ParticleDefaults.SpeedVariation), 0, 1, 0, 1, Step: 0.01, Decimals: 2),
            new ParamDef("buoyancy", "Rise (Buoyancy)", ParamKind.Number, new ParamValue(ParticleDefaults.Buoyancy), -2, 2, -0.5, 0.5, Step: 0.005, Decimals: 3),
            new ParamDef("wind", "Wind", ParamKind.Number, new ParamValue(ParticleDefaults.Wind), -2, 2, -0.5, 0.5, Step: 0.005, Decimals: 3),
            new ParamDef("drag", "Air Drag", ParamKind.Number, new ParamValue(ParticleDefaults.Drag), 0, 10, 0, 4, Step: 0.05, Decimals: 2),
            new ParamDef("turbulence", "Turbulence", ParamKind.Number, new ParamValue(ParticleDefaults.Turbulence), 0, 1, 0, 0.4, Step: 0.005, Decimals: 3),
            new ParamDef("turbulenceScale", "Swirl Size", ParamKind.Number, new ParamValue(ParticleDefaults.TurbulenceScale), 0.1, 12, 0.3, 8, Step: 0.05, Decimals: 2),
            new ParamDef("turbulenceSpeed", "Swirl Speed", ParamKind.Number, new ParamValue(ParticleDefaults.TurbulenceSpeed), 0, 5, 0, 2, Step: 0.01, Decimals: 2),

            // ---- appearance
            new ParamDef("sizeStart", "Size at Birth", ParamKind.Number, new ParamValue(ParticleDefaults.SizeStart), 0.005, 2, 0.01, 0.8, Step: 0.005, Decimals: 3),
            new ParamDef("sizeEnd", "Size at End", ParamKind.Number, new ParamValue(ParticleDefaults.SizeEnd), 0.005, 2, 0.01, 0.8, Step: 0.005, Decimals: 3),
            new ParamDef("sizeVariation", "Size +/-", ParamKind.Number, new ParamValue(ParticleDefaults.SizeVariation), 0, 0.95, 0, 0.9, Step: 0.01, Decimals: 2),
            // How visible a particle is at its most visible (the clip's own Opacity then fades the whole picture on top of this)
            new ParamDef("alpha", "Particle Opacity", ParamKind.Number, new ParamValue(ParticleDefaults.Opacity), 0, 1, 0, 1, Step: 0.01, Decimals: 2),
            new ParamDef("fadeIn", "Fade In", ParamKind.Number, new ParamValue(ParticleDefaults.FadeIn), 0, 1, 0, 1, Step: 0.01, Decimals: 2),
            new ParamDef("fadeOut", "Fade Out", ParamKind.Number, new ParamValue(ParticleDefaults.FadeOut), 0, 1, 0, 1, Step: 0.01, Decimals: 2),
            new ParamDef("colorStart", "Color at Birth", ParamKind.Color, SparkyEdit.AssetPanel.ParticleStyling.ColorParam(ParticleDefaults.ColorStart), 0, 1, 0, 1, Step: 0.01, Decimals: 3),
            new ParamDef("colorEnd", "Color at End", ParamKind.Color, SparkyEdit.AssetPanel.ParticleStyling.ColorParam(ParticleDefaults.ColorEnd), 0, 1, 0, 1, Step: 0.01, Decimals: 3),
            new ParamDef("spin", "Spin", ParamKind.Number, new ParamValue(ParticleDefaults.Spin), -720, 720, -180, 180, Step: 1, Unit: "°/s", Decimals: 0),
            new ParamDef("softness", "Softness", ParamKind.Number, new ParamValue(ParticleDefaults.Softness), 0, 1, 0, 1, Step: 0.01, Decimals: 2),
            new ParamDef("wispiness", "Wispiness", ParamKind.Number, new ParamValue(ParticleDefaults.Wispiness), 0, 1, 0, 1, Step: 0.01, Decimals: 2),
            // Light adds up where particles overlap (fire glow, magic gas) instead of covering each other
            new ParamDef("additive", "Glow (Light Adds Up)", ParamKind.Bool, ParamValue.Of(ParticleDefaults.Additive)),

            // ---- sprites: a picture (set with "Set texture..." in the Particles panel) instead of the round puff. A sheet is a picture cut into columns x rows equal pictures.
            new ParamDef("sheetColumns", "Sheet Columns", ParamKind.Number, new ParamValue(ParticleDefaults.SheetColumns), 1, 16, 1, 8, Step: 1, Decimals: 0, Animatable: false),
            new ParamDef("sheetRows", "Sheet Rows", ParamKind.Number, new ParamValue(ParticleDefaults.SheetRows), 1, 16, 1, 8, Step: 1, Decimals: 0, Animatable: false),
            // 0 = every picture of the sheet, otherwise the first N (row by row from the top left)
            new ParamDef("sheetFrames", "Sheet Pictures Used (0 = all)", ParamKind.Number, new ParamValue(ParticleDefaults.SheetFrames), 0, 256, 0, 64, Step: 1, Decimals: 0, Animatable: false),
            new ParamDef("sheetMode", "Sheet Playback", ParamKind.Choice, new ParamValue((int)ParticleDefaults.SheetMode), 0, 3, Choices: ["First Picture Only", "Over Lifetime", "Loop", "Random Picture"], Animatable: false),
            new ParamDef("sheetCycles", "Sheet Plays per Life", ParamKind.Number, new ParamValue(ParticleDefaults.SheetCycles), 0, 20, 0, 5, Step: 0.1, Decimals: 1, Animatable: false),
            new ParamDef("sheetFps", "Sheet Loop Speed", ParamKind.Number, new ParamValue(ParticleDefaults.SheetFps), 0, 120, 0, 60, Step: 1, Unit: "/s", Decimals: 0, Animatable: false),

            // ---- more control over how a particle is drawn
            new ParamDef("startRotation", "Start Rotation", ParamKind.Number, new ParamValue(ParticleDefaults.StartRotation), -360, 360, -180, 180, Step: 1, Unit: "°", Decimals: 0, Animatable: false),
            // 360 = every direction (the default), 0 = all particles are born turned the same way
            new ParamDef("startRotationVariation", "Start Rotation +/-", ParamKind.Number, new ParamValue(ParticleDefaults.StartRotationVariation), 0, 360, 0, 360, Step: 1, Unit: "°", Decimals: 0, Animatable: false),
            new ParamDef("alignToMotion", "Face Motion", ParamKind.Bool, ParamValue.Of(ParticleDefaults.AlignToMotion), Animatable: false),
            // Length x (1 + Stretch x speed): fast particles become streaks (sparks, rain). Above 0 the sprite also faces its motion; draw a streak texture horizontally, head on the right.
            new ParamDef("stretch", "Stretch (Streaks)", ParamKind.Number, new ParamValue(ParticleDefaults.Stretch), 0, 30, 0, 10, Step: 0.1, Decimals: 1),
            new ParamDef("sizeCurve", "Size Curve", ParamKind.Choice, new ParamValue((int)ParticleDefaults.SizeCurve), 0, 3, Choices: ["Linear", "Ease In", "Ease Out", "Pop (Grow then Shrink)"], Animatable: false),
            new ParamDef("useColorMid", "Middle Color", ParamKind.Bool, ParamValue.Of(ParticleDefaults.UseColorMid), Animatable: false),
            new ParamDef("colorMid", "Color in the Middle", ParamKind.Color, SparkyEdit.AssetPanel.ParticleStyling.ColorParam(ParticleDefaults.ColorMid), 0, 1, 0, 1, Step: 0.01, Decimals: 3, EnabledWhen: new ParamDependency("useColorMid", true)),
            new ParamDef("colorMidPosition", "Middle Color at", ParamKind.Number, new ParamValue(ParticleDefaults.ColorMidPosition * 100.0), 2, 98, 2, 98, Step: 1, Unit: "%", Decimals: 0, EnabledWhen: new ParamDependency("useColorMid", true)),

            // ---- bursts: particles born together at fixed times (times are on the emitter's clock, which started "Already Running" seconds before the clip: set that to 0 for a burst at the clip's start)
            new ParamDef("continuous", "Emit Continuously", ParamKind.Bool, ParamValue.Of(ParticleDefaults.Continuous), Animatable: false),
            new ParamDef("burstCount", "Burst Particles (0 = none)", ParamKind.Number, new ParamValue(ParticleDefaults.BurstCount), 0, 1000, 0, 400, Step: 5, Decimals: 0, Animatable: false),
            new ParamDef("burstTime", "Burst Time", ParamKind.Number, new ParamValue(ParticleDefaults.BurstTime), 0, 60, 0, 10, Step: 0.05, Unit: "s", Decimals: 2, Animatable: false),
            new ParamDef("burstInterval", "Burst Every", ParamKind.Number, new ParamValue(ParticleDefaults.BurstInterval), 0.05, 60, 0.1, 10, Step: 0.05, Unit: "s", Decimals: 2, Animatable: false),
            new ParamDef("burstRepeats", "Number of Bursts", ParamKind.Number, new ParamValue(ParticleDefaults.BurstRepeats), 1, 200, 1, 20, Step: 1, Decimals: 0, Animatable: false),

            // ---- picture
            new ParamDef("quality", "Picture Quality", ParamKind.Choice, new ParamValue(ParticleDefaults.Quality), 0, 2, Choices: ["Draft (640 x 360)", "Normal (960 x 540)", "High (1280 x 720)"], Animatable: false),
        ],
        static clip => clip.Asset is ImageAsset { ParticleJson: not null }
    )
    {
        Description = "The look of a particle emitter clip (smoke, fire, clouds, steam, fog ...): emitter shape and size, rate, lifetime, launch direction and speed, buoyancy, wind, drag, turbulence, and size, colour and fade over a particle's life. Units are frame heights (1 = the whole picture height). Structural settings (emitter, rate, lifetime, seed, quality) are plain values; motion and appearance can be keyframed.",
    };

    /// <summary>The id of the <see cref="TrackLink"/> effect (part of the file format: never rename).</summary>
    public const string TrackLinkId = "tracklink";

    private static bool IsAdditiveTrack(Clip clip) => ClipEffects.Get(clip.Effects, new EffectRef(TrackLinkId), "additive", 0).AsBool;

    /// <summary>True when the clip carries its own non-camera track (centers the subject inside the clip's bounds via Scale Within Bounds).</summary>
    private static bool IsSelfTrack(Clip clip) => SparkyEdit.Tracking.TrackLinks.IsSelfTrack(clip);

    /// <summary>True when the clip's track is a two point track (it can then follow rotation and scale as well).</summary>
    private static bool IsPairTrack(Clip clip) => IsAdditiveTrack(clip) && SparkyEdit.Tracking.TrackLinks.AssetOf(clip) is { IsPair: true };

    private static bool IsPairRotateTrack(Clip clip) => IsPairTrack(clip) && !IsSelfTrack(clip);

    private static readonly ClipType[] Trackable = [ClipType.Video, ClipType.Project, ClipType.Image, ClipType.Sequence, ClipType.Text, ClipType.Vector, ClipType.Particles, ClipType.ThreeD];   // ThreeD: a camera track (the solved camera of a video) sticks a cube / model to the video's world

    /// <summary>
    /// A track from the Track panel that was dropped on this clip (see <c>SparkyEdit.Tracking.TrackLinks</c>). The clip's Position keyframes are written from the track, so everything that reads a Position
    /// (viewer, export, scripts) sees them like keys made by hand. The effect only says which track it came from and whether the keys must follow the tracked video:
    /// Match Source Video on = move the tracked clip or this one and the keys are written again so the clip stays on the point; off = plain keyframes that belong to this clip alone.
    /// Parameter keys are part of the file format: never rename, only add.
    /// </summary>
    public static readonly EffectDef TrackLink = new(
        TrackLinkId,
        "Tracking",
        Trackable,
        [
            new ParamDef("match", "Match Source Video", ParamKind.Bool, ParamValue.Of(false), Animatable: false, ShownWhen: static clip => !IsSelfTrack(clip)),
            // Additive tracking: the motion of the point is ADDED to the clip's own Position when it is drawn (nothing is written into the Position keys, so they stay free to animate).
            // Never shown. Missing / off = a clip tracked before this existed: its Position keys were written from the track and stay as they are.
            new ParamDef("additive", "Additive", ParamKind.Bool, ParamValue.Of(false), Animatable: false, ShownWhen: static _ => false),
            new ParamDef("strength", "Strength", ParamKind.Number, new ParamValue(100), 0, 1000, 0, 200, Step: 1, Unit: "%", Decimals: 0, ShownWhen: IsAdditiveTrack),
            new ParamDef("smooth", "Smoothing", ParamKind.Number, new ParamValue(0), 0, 120, 0, 30, Step: 1, Unit: " frames", Decimals: 0, ShownWhen: IsAdditiveTrack),
            new ParamDef("offset", "Offset", ParamKind.Vector2, new ParamValue(0, 0), -1e6, 1e6, -50, 50, Step: 0.1, Decimals: 2, ShownWhen: IsAdditiveTrack),
            new ParamDef("delay", "Time Offset", ParamKind.Number, new ParamValue(0), -3000, 3000, -30, 30, Step: 1, Unit: " frames", Decimals: 0, ShownWhen: IsAdditiveTrack),
            // Two point tracks only (shown only for them): also turn / scale the clip with the line between the two points. Part of the file format: never rename, only add.
            new ParamDef(SparkyEdit.Tracking.TrackLinks.RotateKey, "Follow Rotation", ParamKind.Bool, ParamValue.Of(true), ShownWhen: IsPairRotateTrack),
            new ParamDef(SparkyEdit.Tracking.TrackLinks.ScaleKey, "Follow Scale", ParamKind.Bool, ParamValue.Of(true), ShownWhen: IsPairTrack),
            // which track (TrackAsset.Id); never shown
            new ParamDef("track", "Track", ParamKind.Number, new ParamValue(0), 0, int.MaxValue, 0, 0, Step: 1, Decimals: 0, Animatable: false, ShownWhen: static _ => false),
        ],
        static clip => ClipEffects.HasEffect(clip.Effects, TrackLinkId)
    )
    {
        Description = "Makes a clip follow a track from the Track panel (a point tracked in a video); it is on a clip only after a track was dropped on it. Match Source Video keeps the clip on the point when the video or clip moves; Additive tracking adds the motion to the clip's own Position (Strength, Smoothing, Offset, Time Offset); two point tracks can also follow rotation and scale.",
        IsTrackLink = true,
    };

    // The section of friendly sliders a particle clip gets for its template (Fire Controls, Cloud Controls, Rain Controls ...): a short list that means something for exactly that family, apart from the long list
    // of the Particles section. The template names its family (ParticleLibrary.SectionOfTemplate); every other family's section stays hidden for the clip. Must stay above All (static init order).
    private static bool IsTemplateSectionOf(Clip clip, string sectionId)
    {
        if (clip.Asset is not ImageAsset { ParticleJson: not null })
            return false;
        int template = (int)Math.Round(ClipEffects.Get(clip.Effects, Particles.Ref, SparkyEdit.PlaybackPipeline.SceneComposition.ParticleQuick.TemplateParamKey, 0).X);
        return string.Equals(SparkyEdit.PlaybackPipeline.SceneComposition.ParticleLibrary.SectionOfTemplate(template), sectionId, StringComparison.Ordinal);
    }

    private static EffectDef[] BuildTemplateSections()
        => [.. SparkyEdit.PlaybackPipeline.SceneComposition.ParticleTemplateSections.All.Select(section => new EffectDef(
            section.EffectId,
            section.Title,
            [ClipType.Particles],
            [.. section.Controls.Select(c => new ParamDef(
                c.Key, c.Label, ParamKind.Number, new ParamValue(c.Default), c.Min, c.Max, c.SoftMin, c.SoftMax,
                Step: c.Step, Unit: c.Unit, Decimals: c.Decimals, Animatable: c.Animatable))],
            clip => IsTemplateSectionOf(clip, section.Id))
        {
            Description = $"A short list of friendly sliders for the {section.Title} family of particle templates. Only present on a Particles clip made from a matching template; the full list is in the Particles effect.",
        })];

    public static readonly IReadOnlyList<EffectDef> TemplateSections = BuildTemplateSections();

    public static readonly EffectDef Custom = new(
        "custom",
        "Custom",
        [ClipType.Custom],
        [])
    {
        Description = "Custom parameters declared by a .spcustom clip manifest (sliders, colors, checkboxes, dropdowns).",
    };

    // The template sections come right after Opacity, in the order of ParticleTemplateSections.All
    public static readonly IReadOnlyList<EffectDef> All = [Text, Text3D, Particles, Custom, Transform, Opacity, .. TemplateSections, Volume, Light, Material, Pose, Camera, Sky, TrackLink];

    private static readonly Dictionary<string, EffectDef> ById = BuildIndex();

    private static Dictionary<string, EffectDef> BuildIndex()
    {
        var map = new Dictionary<string, EffectDef>(StringComparer.Ordinal);
        foreach (EffectDef def in All)
        {
            System.Diagnostics.Debug.Assert(def.Description.Trim().Length >= 20, $"Effect '{def.Id}' needs a real Description: the AI reads it in get_catalog.");
            map[def.Id] = def;
        }
        return map;
    }

    public static EffectDef? Find(string id)
    {
        if (id == null)
            return null;
        if (string.Equals(id, "custom", StringComparison.Ordinal))
            return MergedCustom();
        return ById.TryGetValue(id, out EffectDef? def) ? def : SparkyEdit.EffectsPanel.EffectLibrary.DefOf(id); // the effects of the Effects panel are not in All: they are applied to clips one by one
    }

    // All .spcustom clips share the effect id "custom"; the parameters of each loaded manifest are registered here so that
    // editing a value (WithValue) and reading its default (Get) can find the ParamDef. Without this every edit was dropped.
    private static readonly Dictionary<string, ParamDef> CustomParams = new(StringComparer.Ordinal);
    private static readonly object CustomParamsGate = new();

    public static void RegisterCustomParams(IEnumerable<ParamDef> defs)
    {
        lock (CustomParamsGate)
        {
            foreach (ParamDef d in defs)
                CustomParams[d.Key] = d;
            _mergedCustom = null;
        }
    }

    private static EffectDef? _mergedCustom;

    /// <summary>The shared "custom" effect with the parameters of every loaded .spcustom manifest, so edit operations (SetValue, keyframes, reset) can find them.</summary>
    private static EffectDef MergedCustom()
    {
        lock (CustomParamsGate)
        {
            return _mergedCustom ??= new EffectDef("custom", Custom.Name, [ClipType.Custom], new List<ParamDef>(CustomParams.Values))
            {
                Description = Custom.Description,
            };
        }
    }

    public static ParamDef? FindParam(string effectId, string key)
    {
        if (string.Equals(effectId, "custom", StringComparison.Ordinal))
        {
            lock (CustomParamsGate)
            {
                if (CustomParams.TryGetValue(key, out ParamDef? custom))
                    return custom;
            }
        }
        return Find(effectId)?.FindParam(key);
    }

    public static int OrderOf(string id)
    {
        for (int i = 0; i < All.Count; i++)
        {
            if (string.Equals(All[i].Id, id, StringComparison.Ordinal))
                return i;
        }
        return SparkyEdit.EffectsPanel.EffectLibrary.OrderOf(id); // the effects of the Effects panel come after the built-in ones, in the library's order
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

/// <summary>Values are saved in project files: never renumber, only add at the end.</summary>
public enum Interpolation : byte
{
    Hold,
    Linear,

    /// <summary>
    /// Linear's pace, but the way through the values is a smooth curve instead of straight lines: a cubic through the keys (Catmull-Rom tangents,
    /// see <see cref="KeyframeTrack.Evaluate(double)"/>). Made for Position (the Motion Path tool rounds a path with it); a neighbour that is
    /// not Smooth makes that key a corner.
    /// </summary>
    Smooth,
}

/// <summary>
/// Frame is CLIP-LOCAL. Out is how the value travels from THIS key to the next. Curve is HOW FAST it travels (the speed curve of that
/// segment): null = constant speed. It only changes the PACE (time), never the route: it means something while Out is Linear or Smooth and a next key exists; Hold keys never carry one.
/// </summary>
/// <summary>
/// <paramref name="Handle"/>: only for a <see cref="Interpolation.Smooth"/> key. How the curve leaves this key and arrives at it, as a displacement from the key's
/// value (the Bezier handle: outgoing control point = value + Handle, incoming = value - Handle); null = automatic. Nothing else reads it.
/// <paramref name="HandleIn"/>: only with a Handle-style edit done with Shift held: the incoming side on its own (incoming control point = value - HandleIn),
/// so the two sides of the point are no longer mirrors of each other; null = the incoming side mirrors <paramref name="Handle"/> (or is automatic).
/// </summary>
public readonly record struct Keyframe(int Frame, ParamValue Value, Interpolation Out, SpeedCurve? Curve = null, ParamValue? Handle = null, ParamValue? HandleIn = null);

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

        if (n == 2)
        {
            _m[0] = d[0];
            _m[1] = d[0];
        }
        else
        {
            _m[0] = EndSlope(_t[1] - _t[0], _t[2] - _t[1], d[0], d[1]);
            _m[n - 1] = EndSlope(_t[n - 1] - _t[n - 2], _t[n - 2] - _t[n - 3], d[n - 2], d[n - 3]);
        }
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

    /// <summary>
    /// Three-point end slope (as in PCHIP): extrapolates the trend instead of copying the neighbouring secant. Copying it made the
    /// speed dip and then rise again near the ends of the curve (e.g. one handle raised: slowest at ~90%, faster again at 100%).
    /// </summary>
    private static double EndSlope(double h0, double h1, double d0, double d1)
    {
        double m = ((((2 * h0) + h1) * d0) - (h0 * d1)) / (h0 + h1);
        if (Math.Sign(m) != Math.Sign(d0))
            return 0.0;
        if (Math.Sign(d0) != Math.Sign(d1) && Math.Abs(m) > 3 * Math.Abs(d0))
            return 3 * d0;
        return m;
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

    /// <summary>The value BETWEEN frames: the same as <see cref="Evaluate(int)"/> but for a position that is not a whole frame (a text transition whose speed curve maps a frame to a fraction of a frame).</summary>
    public ParamValue Evaluate(double localFrame)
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

        double t = (localFrame - a.Frame) / (b.Frame - a.Frame);
        if (a.Curve != null)
            t = a.Curve.Ease(t);
        return a.Out == Interpolation.Smooth ? Hermite(keys, lo, t) : ParamValue.Lerp(a.Value, b.Value, t);
    }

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
        return a.Out == Interpolation.Smooth ? Hermite(keys, lo, t) : ParamValue.Lerp(a.Value, b.Value, t);
    }

    /// <summary>
    /// A cubic Hermite curve from key <paramref name="lo"/> to the next one at <paramref name="t"/> (0..1 of the segment). The tangent at a key comes from
    /// <see cref="Tangent"/> and depends only on the key and its two neighbours, so the two segments that meet at a key agree on it: no kink. At the ends of the
    /// track, and next to a key that is not Smooth, the tangent is the straight chord: that end of the segment is a corner.
    /// </summary>
    private static ParamValue Hermite(IReadOnlyList<Keyframe> keys, int lo, double t)
    {
        Keyframe a = keys[lo];
        Keyframe b = keys[lo + 1];
        // Two keys that hold the SAME value are a pause: the value stays where it is for the whole leg. Without this a handle set by hand on either key (a bezier control point
        // sitting on a zero-length leg) swung the value out and back, so a "pause" drew a loop in the path and the object really circled while it was meant to wait.
        if (SameValue(a.Value, b.Value))
            return a.Value;
        double dt = b.Frame - a.Frame;
        ParamValue chord = Slope(a.Value, b.Value, dt);
        ParamValue ma = chord;
        ParamValue mb = chord;
        if (lo > 0 && keys[lo - 1].Out == Interpolation.Smooth && keys[lo - 1].Frame < a.Frame)
            ma = Tangent(keys[lo - 1], a, b);
        if (lo + 2 < keys.Count && b.Out == Interpolation.Smooth && keys[lo + 2].Frame > b.Frame)
            mb = Tangent(a, b, keys[lo + 2]);
        // A handle of length 0 is a CORNER on that side: the curve meets the key along the straight chord (two corners = a straight leg at constant speed),
        // not a stop (a speed of 0), which is what a bezier control point sitting on its key would mean
        ParamValue? handleA = a.Handle;
        ParamValue? handleB = b.Out == Interpolation.Smooth ? (b.HandleIn ?? b.Handle) : null;
        bool cornerA = handleA is { } za && IsZeroHandle(za);
        bool cornerB = handleB is { } zb && IsZeroHandle(zb);
        bool manualA = handleA != null && !cornerA;
        bool manualB = handleB != null && !cornerB;
        if ((cornerA || cornerB) && !manualA && !manualB)
        {
            // A sharp point (W) has no curve at all: the legs on both sides of it are straight lines at constant speed. (Next to a bent handle set by hand the curve
            // still follows that handle.) A smooth point NEXT to the sharp one leaves / arrives along that straight leg (below), so it does not kink.
            ma = chord;
            mb = chord;
        }
        else
        {
            if (handleA is { } ha)
                ma = IsZeroHandle(ha) ? chord : OverFrames(ha, dt); // a handle set by hand: the bezier control point a + Handle
            else if (lo > 0 && a.HandleIn == null && keys[lo - 1].Out == Interpolation.Smooth && keys[lo - 1].Frame < a.Frame && keys[lo - 1].Handle is { } pc && IsZeroHandle(pc))
                ma = Slope(keys[lo - 1].Value, a.Value, a.Frame - keys[lo - 1].Frame); // the leg that arrives at a is a straight leg from a sharp point: go on in its direction
            if (handleB is { } hb)
                mb = IsZeroHandle(hb) ? chord : OverFrames(hb, dt); // ... and b - Handle (b - HandleIn when the incoming side was bent on its own)
            else if (b.Out == Interpolation.Smooth && lo + 2 < keys.Count && keys[lo + 2].Frame > b.Frame && (keys[lo + 2].HandleIn ?? keys[lo + 2].Handle) is { } nc && IsZeroHandle(nc))
                mb = Slope(b.Value, keys[lo + 2].Value, keys[lo + 2].Frame - b.Frame); // the leg that leaves b is a straight leg to a sharp point: arrive along it
        }

        double t2 = t * t;
        double t3 = t2 * t;
        double h00 = (2.0 * t3) - (3.0 * t2) + 1.0;
        double h10 = t3 - (2.0 * t2) + t;
        double h01 = (-2.0 * t3) + (3.0 * t2);
        double h11 = t3 - t2;
        return new ParamValue(
            (h00 * a.Value.X) + (h10 * dt * ma.X) + (h01 * b.Value.X) + (h11 * dt * mb.X),
            (h00 * a.Value.Y) + (h10 * dt * ma.Y) + (h01 * b.Value.Y) + (h11 * dt * mb.Y),
            (h00 * a.Value.Z) + (h10 * dt * ma.Z) + (h01 * b.Value.Z) + (h11 * dt * mb.Z),
            (h00 * a.Value.W) + (h10 * dt * ma.W) + (h01 * b.Value.W) + (h11 * dt * mb.W));
    }

    /// <summary>The smallest difference between two values that counts as a different value. Far below anything a screen can show (Position is a percent of the canvas).</summary>
    public const double SameValueTolerance = 1e-4;

    /// <summary>True when two keys hold the same value (on every component, within <see cref="SameValueTolerance"/>): the leg between them is a pause, and a path shows the keys as ONE point (see PathRuns).</summary>
    public static bool SameValue(ParamValue a, ParamValue b) =>
        Math.Abs(a.X - b.X) < SameValueTolerance && Math.Abs(a.Y - b.Y) < SameValueTolerance && Math.Abs(a.Z - b.Z) < SameValueTolerance && Math.Abs(a.W - b.W) < SameValueTolerance;

    /// <summary>True for a handle with no length at all (a corner on that side).</summary>
    public static bool IsZeroHandle(ParamValue h) => Math.Abs(h.X) < 1e-9 && Math.Abs(h.Y) < 1e-9 && Math.Abs(h.Z) < 1e-9 && Math.Abs(h.W) < 1e-9;

    /// <summary>The speed (per frame) of a bezier handle of this length over a segment of <paramref name="frames"/>: the control point is a third of the way in.</summary>
    private static ParamValue OverFrames(ParamValue handle, double frames) =>
        new(handle.X * 3.0 / frames, handle.Y * 3.0 / frames, handle.Z * 3.0 / frames, handle.W * 3.0 / frames);

    /// <summary>
    /// The handle of key <paramref name="index"/> as a displacement from the key: the one set on it, else the one its automatic tangent makes (what a
    /// viewer shows to be dragged). The last key shows the way the curve arrives; the others the way it leaves.
    /// </summary>
    public ParamValue HandleAt(int index)
    {
        Keyframe k = Keys[index];
        if (k.Handle is { } own)
            return own;

        double dt;
        ParamValue m;
        if (index + 1 < Keys.Count)
        {
            Keyframe next = Keys[index + 1];
            dt = next.Frame - k.Frame;
            bool nextSharp = k.Out == Interpolation.Smooth && (next.HandleIn ?? next.Handle) is { } nh && IsZeroHandle(nh); // the leg to a sharp point is straight
            bool prevSharp = index > 0 && k.HandleIn == null && Keys[index - 1].Out == Interpolation.Smooth && Keys[index - 1].Frame < k.Frame && Keys[index - 1].Handle is { } ph && IsZeroHandle(ph);
            bool smoothThrough = index > 0 && !nextSharp && k.Out == Interpolation.Smooth && Keys[index - 1].Out == Interpolation.Smooth && Keys[index - 1].Frame < k.Frame;
            if (prevSharp && !nextSharp)
                m = Slope(Keys[index - 1].Value, k.Value, k.Frame - Keys[index - 1].Frame);
            else
                m = smoothThrough ? Tangent(Keys[index - 1], k, next) : Slope(k.Value, next.Value, dt);
        }
        else if (index > 0)
        {
            dt = k.Frame - Keys[index - 1].Frame;
            m = Slope(Keys[index - 1].Value, k.Value, dt);
        }
        else
        {
            return default;
        }
        return new ParamValue(m.X * dt / 3.0, m.Y * dt / 3.0, m.Z * dt / 3.0, m.W * dt / 3.0);
    }

    /// <summary>The incoming handle of key <paramref name="index"/> as a displacement from the key (the control point is value - this): the one bent on its own, else the mirror of <see cref="HandleAt"/>.</summary>
    public ParamValue HandleInAt(int index) => Keys[index].HandleIn ?? HandleAt(index);

    /// <summary>The change from <paramref name="from"/> to <paramref name="to"/> per frame.</summary>
    private static ParamValue Slope(ParamValue from, ParamValue to, double frames) =>
        new((to.X - from.X) / frames, (to.Y - from.Y) / frames, (to.Z - from.Z) / frames, (to.W - from.W) / frames);

    /// <summary>
    /// The speed (per frame) at <paramref name="at"/> on a smooth path through <paramref name="before"/>, <paramref name="at"/> and <paramref name="after"/>, one
    /// axis at a time. The Catmull-Rom speed (the change from the previous to the next key, over the time between them), but where an axis stops or turns
    /// round at this key (it stays the same, or the change before and after has opposite directions) its speed is 0 and elsewhere it is kept to three times the
    /// smaller of the two straight speeds: that is what keeps a clip that is held between two keys still, and the curve inside the keys' own range, instead of
    /// swinging past them.
    /// </summary>
    private static ParamValue Tangent(Keyframe before, Keyframe at, Keyframe after)
    {
        double dtIn = at.Frame - before.Frame;
        double dtOut = after.Frame - at.Frame;
        double dtAll = after.Frame - before.Frame;
        return new ParamValue(
            Axis(before.Value.X, at.Value.X, after.Value.X),
            Axis(before.Value.Y, at.Value.Y, after.Value.Y),
            Axis(before.Value.Z, at.Value.Z, after.Value.Z),
            Axis(before.Value.W, at.Value.W, after.Value.W));

        double Axis(double v0, double v1, double v2)
        {
            double cIn = (v1 - v0) / dtIn;
            double cOut = (v2 - v1) / dtOut;
            if (cIn * cOut <= 0.0)
                return 0.0;
            double m = (v2 - v0) / dtAll;
            double limit = 3.0 * Math.Min(Math.Abs(cIn), Math.Abs(cOut));
            return Math.Abs(m) > limit ? Math.Sign(m) * limit : m;
        }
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
                    if (a.Out != Interpolation.Hold && a.Curve != null)
                    {
                        splitAt = i;
                        a.Curve.Split((key.Frame - a.Frame) / (double)(b.Frame - a.Frame), out leftPart, out rightPart);
                    }
                    break;
                }
            }
        }
        if (splitAt >= 0)
            key = key with { Curve = key.Out != Interpolation.Hold ? rightPart : null };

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

    /// <summary>The id of the Link effect inside a clip's effects (the .speffect "link" of the Utility folder). Part of the file format: never rename.</summary>
    public const string LinkDefId = SparkyEdit.EffectsPanel.ShaderEffectDefinition.IdPrefix + "link";

    /// <summary>The id of the Speed Ramp effect inside a clip's effects (the .speffect "speedramp" of the Utility folder). Part of the file format: never rename.</summary>
    public const string SpeedRampDefId = SparkyEdit.EffectsPanel.ShaderEffectDefinition.IdPrefix + "speedramp";

    /// <summary>The id of the Smooth Frames effect inside a clip's effects (the .speffect "smoothframes" of the Utility folder). Part of the file format: never rename.</summary>
    public const string SmoothFramesDefId = SparkyEdit.EffectsPanel.ShaderEffectDefinition.IdPrefix + "smoothframes";
    public const string SmoothFramesUseInterpKey = "useinterp";

    /// <summary>The id of the Reverse Playback effect inside a clip's effects (the .speffect "reverseplayback" of the Time folder). Part of the file format: never rename.</summary>
    public const string ReverseDefId = SparkyEdit.EffectsPanel.ShaderEffectDefinition.IdPrefix + "reverseplayback";

    /// <summary>The id of the Posterize Time effect inside a clip's effects (the .speffect "posterizetime" of the Time folder). Part of the file format: never rename.</summary>
    public const string PosterizeTimeDefId = SparkyEdit.EffectsPanel.ShaderEffectDefinition.IdPrefix + "posterizetime";

    /// <summary>Reads an active Posterize Time effect's target frame rate and hold offset at <paramref name="localFrame"/>.</summary>
    public static bool TryGetPosterizeTime(Clip clip, int localFrame, out double fps, out int phase)
    {
        fps = 0.0;
        phase = 0;
        if (!clip.FxEnabled || clip.Effects == null)
            return false;
        foreach (EffectInstance item in clip.Effects.Items)
        {
            if (!item.Enabled || !string.Equals(item.Ref.DefId, PosterizeTimeDefId, StringComparison.Ordinal))
                continue;
            fps = Get(clip.Effects, item.Ref, "fps", localFrame).X;
            phase = (int)Math.Round(Get(clip.Effects, item.Ref, "phase", localFrame).X);
            return fps > 0.0;
        }
        return false;
    }

    /// <summary>True when <paramref name="clip"/> has an enabled Smooth Frames effect with <see cref="SmoothFramesUseInterpKey"/> on (default true).</summary>
    public static bool HasActiveSmoothFrames(Clip clip)
    {
        if (!clip.FxEnabled || clip.Effects == null)
            return false;
        foreach (EffectInstance item in clip.Effects.Items)
        {
            if (!item.Enabled || !string.Equals(item.Ref.DefId, SmoothFramesDefId, StringComparison.Ordinal))
                continue;
            foreach (ParamEntry entry in item.Entries)
            {
                if (string.Equals(entry.Key, SmoothFramesUseInterpKey, StringComparison.Ordinal))
                    return entry.Static.X >= 0.5;
            }
            return true;
        }
        return false;
    }

    /// <summary>True when the clip carries a Link effect that is switched on: <c>SceneBuilder.Param</c> only asks the link resolver then, so every other clip pays one boolean test.</summary>
    public bool HasLinks { get; }

    public ClipEffects(IReadOnlyList<EffectInstance> items)
    {
        Items = Normalize(items);
        var hash = new HashCode();
        bool anyKeys = false;
        bool anyLink = false;
        foreach (EffectInstance inst in Items)
        {
            anyLink |= inst.Enabled && string.Equals(inst.Ref.DefId, LinkDefId, StringComparison.Ordinal);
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
                        hash.Add(k.Handle);
                        hash.Add(k.HandleIn);
                    }
                }
            }
        }
        ContentHash = hash.ToHashCode();
        HasKeyframes = anyKeys;
        HasLinks = anyLink;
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

            // An effect of the Effects panel stays even with nothing stored: its being there IS the information (it was applied to the clip)
            if (entries.Count == 0 && inst.Enabled && EffectRegistry.Find(inst.Ref.DefId)?.IsApplied != true)
                continue;
            result.Add(new EffectInstance(inst.Ref, inst.Enabled, entries));
        }
        // The built-in effects (Transform, Opacity ...) keep their fixed order and come first. The effects of the Effects panel keep the order the list has: it is the order
        // they are drawn in (the user moves them with the arrows of their section), so it must survive saving, undo and every other rewrite of the list.
        var builtIn = new List<EffectInstance>(result.Count);
        var applied = new List<EffectInstance>(result.Count);
        foreach (EffectInstance inst in result)
        {
            if (EffectRegistry.Find(inst.Ref.DefId)?.IsApplied == true)
                applied.Add(inst);
            else
                builtIn.Add(inst);
        }
        builtIn.Sort(static (a, b) =>
        {
            int c = EffectRegistry.OrderOf(a.Ref.DefId).CompareTo(EffectRegistry.OrderOf(b.Ref.DefId));
            return c != 0 ? c : a.Ref.Instance.CompareTo(b.Ref.Instance);
        });
        builtIn.AddRange(applied);
        return builtIn;
    }

    /// <summary>True when this very copy (id AND instance number) of an effect is on the clip's list.</summary>
    public bool Has(EffectRef fx) => Find(fx) != null;

    /// <summary>The stored instance for this effect ref, or null if not present.</summary>
    public static EffectInstance? FindInstance(ClipEffects? effects, EffectRef fx) => effects?.Find(fx);

    /// <summary>The clip with this effect instance stored (replacing an existing copy with the same ref, or appending it).</summary>
    public static ClipEffects? WithInstance(ClipEffects? effects, EffectInstance inst) =>
        EffectRegistry.Find(inst.Ref.DefId) == null ? effects : Replace(effects, inst.Ref, inst);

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

    public static ParamValue Get(ClipEffects? effects, EffectRef fx, string key, int localFrame) =>
        Get(effects, fx, key, localFrame, EffectRegistry.FindParam(fx.DefId, key)?.Default ?? default);

    public static ParamValue Get(ClipEffects? effects, EffectRef fx, string key, int localFrame, ParamValue fallback)
    {
        EffectInstance? inst = effects?.Find(fx);
        if (inst == null)
            return fallback;

        ParamEntry? entry = FindEntry(inst, key);
        if (entry == null)
            return fallback;

        return entry.Track != null && entry.KeysOn ? entry.Track.EvaluateOr(localFrame, entry.Static) : entry.Static;
    }

    public static bool IsEnabled(ClipEffects? effects, EffectRef fx) => effects?.Find(fx)?.Enabled ?? true;

    /// <summary>True when the clip carries an effect with this id (any instance). For the effects of the Effects panel this is what "applied" means.</summary>
    public static bool HasEffect(ClipEffects? effects, string defId)
    {
        if (effects == null)
            return false;
        for (int i = 0; i < effects.Items.Count; i++)
        {
            if (string.Equals(effects.Items[i].Ref.DefId, defId, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>The clip with this effect put on it (an effect of the Effects panel, all parameters at their defaults). Unchanged when it is already there or unknown.</summary>
    public static ClipEffects? WithEffect(ClipEffects? effects, EffectRef fx)
    {
        if (EffectRegistry.Find(fx.DefId) == null || effects?.Find(fx) != null)
            return effects;
        return Replace(effects, fx, new EffectInstance(fx, true, []));
    }

    /// <summary>
    /// The effect moved one place earlier (<paramref name="delta"/> &lt; 0: drawn sooner) or later (&gt; 0) among the effects of the same kind (picture effects with picture effects, audio with audio).
    /// Unchanged when it is not on the clip or already at that end.
    /// </summary>
    public static ClipEffects? WithEffectMoved(ClipEffects? effects, EffectRef fx, int delta)
    {
        if (effects == null || delta == 0 || effects.Find(fx) == null)
            return effects;
        var items = new List<EffectInstance>(effects.Items);
        int from = items.FindIndex(i => i.Ref.Instance == fx.Instance && string.Equals(i.Ref.DefId, fx.DefId, StringComparison.Ordinal));
        if (from < 0)
            return effects;

        bool audio = SparkyEdit.EffectsPanel.EffectLibrary.Find(fx.DefId)?.IsAudio == true;
        bool SameKind(EffectInstance i) => EffectRegistry.Find(i.Ref.DefId)?.IsApplied == true && (SparkyEdit.EffectsPanel.EffectLibrary.Find(i.Ref.DefId)?.IsAudio == true) == audio;

        int step = delta < 0 ? -1 : 1;
        int at = from;
        for (int moves = Math.Abs(delta); moves > 0; moves--)
        {
            int next = at + step;
            while (next >= 0 && next < items.Count && !SameKind(items[next]))
                next += step;
            if (next < 0 || next >= items.Count)
                break;
            (items[at], items[next]) = (items[next], items[at]);
            at = next;
        }
        return at == from ? effects : Create(items);
    }

    /// <summary>The clip with this effect taken off again: its parameters and keys go with it.</summary>
    public static ClipEffects? WithoutEffect(ClipEffects? effects, EffectRef fx)
    {
        if (effects?.Find(fx) == null)
            return effects;
        var items = new List<EffectInstance>(effects.Items.Count);
        foreach (EffectInstance i in effects.Items)
        {
            if (!(i.Ref.Instance == fx.Instance && string.Equals(i.Ref.DefId, fx.DefId, StringComparison.Ordinal)))
                items.Add(i);
        }
        return Create(items);
    }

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
    public static bool IsEffectModified(ClipEffects? effects, EffectRef fx)
    {
        EffectInstance? inst = effects?.Find(fx);
        if (inst == null)
            return false;
        // An applied effect of the Effects panel is always stored: it only counts as modified once it holds a value or is switched off
        return EffectRegistry.Find(fx.DefId)?.IsApplied != true || !inst.Enabled || inst.Entries.Count > 0;
    }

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
            SpeedCurve? keep = i != Interpolation.Hold ? CurveAt(old.Track, localFrame) : null; // editing a value must not flatten the pace of its segment (Linear or Smooth)
            ParamValue? keepHandle = null;
            ParamValue? keepHandleIn = null;
            foreach (Keyframe existing in old.Track.Keys)
            {
                if (existing.Frame != localFrame || existing.Out != Interpolation.Smooth)
                    continue;
                i = Interpolation.Smooth; // a rounded key stays rounded when its value is edited, with the handle somebody bent
                keepHandle = existing.Handle;
                keepHandleIn = existing.HandleIn;
                break;
            }
            entry = old with { Track = old.Track.WithKey(new Keyframe(localFrame, next, i, keep, keepHandle, keepHandleIn)) };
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
        // An effect that is on the clip already keeps its place in the list (its place is the order it is drawn in); a new one goes last
        var items = new List<EffectInstance>((effects?.Items.Count ?? 0) + 1);
        bool replaced = false;
        if (effects != null)
        {
            foreach (EffectInstance i in effects.Items)
            {
                if (i.Ref.Instance == fx.Instance && string.Equals(i.Ref.DefId, fx.DefId, StringComparison.Ordinal))
                {
                    items.Add(next);
                    replaced = true;
                }
                else
                {
                    items.Add(i);
                }
            }
        }
        if (!replaced)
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

    /// <summary>Sets (or, with null, clears: automatic again) the <see cref="Keyframe.Handle"/> of the key at <paramref name="frame"/>, and its <see cref="Keyframe.HandleIn"/> (null = mirrors the handle). The key keeps everything else.</summary>
    public static ClipEffects? WithKeyHandle(ClipEffects? effects, EffectRef fx, string key, int frame, ParamValue? handle, ParamValue? handleIn = null)
    {
        KeyframeTrack? track = TrackOf(effects, fx, key);
        if (track == null)
            return effects;

        var list = new List<Keyframe>(track.Keys.Count);
        bool changed = false;
        foreach (Keyframe k in track.Keys)
        {
            if (k.Frame == frame && (k.Handle != handle || k.HandleIn != handleIn))
            {
                changed = true;
                list.Add(k with { Handle = handle, HandleIn = handleIn });
                continue;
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
    /// <param name="keepSpeedCurve">True: the keys keep their speed curve (the pace) when they are not made Hold. The path tools pass true: rounding or straightening a ROUTE must never change the PACE.</param>
    public static ClipEffects? WithKeyInterpolation(ClipEffects? effects, EffectRef fx, string key, HashSet<int> frames, Interpolation interp, bool keepSpeedCurve = false)
    {
        KeyframeTrack? track = TrackOf(effects, fx, key);
        ParamDef? def = EffectRegistry.FindParam(fx.DefId, key);
        if (track == null || def == null || (interp != Interpolation.Hold && !def.IsInterpolable))
            return effects;

        var list = new List<Keyframe>(track.Keys.Count);
        foreach (Keyframe k in track.Keys)
            list.Add(frames.Contains(k.Frame) ? k with { Out = interp, Curve = keepSpeedCurve && interp != Interpolation.Hold ? k.Curve : null } : k); // by default Linear = constant speed again; Hold has no pace
        return WithEntry(effects, fx, key, FindEntry(effects!.Find(fx)!, key)! with { Track = new KeyframeTrack(list) });
    }

    /// <summary>
    /// Sets (or, with null, clears) the speed curve of the segment that starts at each of these keys. A Hold key becomes Linear: asking
    /// for a pace means the value moves. A Smooth key STAYS Smooth: the speed curve is only the pace, the route (a straight or a rounded path) is not its business. The last key has no segment and is left alone. Parameters that cannot be interpolated are unchanged.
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
            list.Add(hasSegment && frames.Contains(k.Frame) ? k with { Out = k.Out == Interpolation.Smooth ? Interpolation.Smooth : Interpolation.Linear, Curve = curve } : k);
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
            byFrame[k.Frame] = k with { Value = def.Clamp(k.Value), Out = o, Curve = o != Interpolation.Hold ? k.Curve : null };
        }

        EffectInstance? inst = effects?.Find(fx);
        ParamEntry? old = inst != null ? FindEntry(inst, key) : null;
        ParamEntry entry = (old ?? new ParamEntry(key, def.Default, null)) with { Track = new KeyframeTrack([.. byFrame.Values]) };
        return WithEntry(effects, fx, key, entry);
    }

    /// <summary>
    /// Writes one or more rotoscope mask contours (mode, point count, optional smooth toggle, and every contour vertex)
    /// into <paramref name="effects"/> in a single immutable copy-on-write rebuild instead of one rebuild per parameter per frame.
    /// </summary>
    public static ClipEffects? WithRotoContours(
        ClipEffects? effects,
        EffectRef fx,
        IReadOnlyList<(int LocalFrame, System.Numerics.Vector2[] Contour)> frames,
        int pointCount,
        bool ensureAnimated,
        bool? smoothCurve = null)
    {
        if (frames.Count == 0 || pointCount < 3 || EffectRegistry.Find(fx.DefId) == null)
            return effects;

        EffectInstance? inst = effects?.Find(fx);
        var entryMap = new Dictionary<string, ParamEntry>((inst?.Entries.Count ?? 0) + pointCount + 4, StringComparer.Ordinal);
        if (inst != null)
        {
            foreach (ParamEntry e in inst.Entries)
                entryMap[e.Key] = e;
        }

        static void SetStatic(Dictionary<string, ParamEntry> map, string defId, string key, ParamValue val)
        {
            ParamDef? paramDef = EffectRegistry.FindParam(defId, key);
            if (paramDef == null)
                return;
            ParamValue clamped = paramDef.Clamp(val);
            if (map.TryGetValue(key, out ParamEntry? prev))
                map[key] = prev with { Static = clamped };
            else
                map[key] = new ParamEntry(key, clamped, null);
        }

        SetStatic(entryMap, fx.DefId, SparkyEdit.EffectsPanel.EffectMask.ModeKey, new ParamValue(SparkyEdit.EffectsPanel.EffectMask.ModeCustom));
        SetStatic(entryMap, fx.DefId, SparkyEdit.EffectsPanel.EffectMask.CountKey, new ParamValue(pointCount));
        if (smoothCurve.HasValue)
            SetStatic(entryMap, fx.DefId, SparkyEdit.EffectsPanel.EffectMask.SmoothKey, ParamValue.Of(smoothCurve.Value));

        // Sort & deduplicate batch frames once (keeping the latest entry per LocalFrame) so each vertex track merges in O(N + M).
        var ordered = new List<(int Frame, System.Numerics.Vector2[] Contour)>(frames.Count);
        for (int i = 0; i < frames.Count; i++)
            ordered.Add((frames[i].LocalFrame, frames[i].Contour));
        if (ordered.Count > 1)
        {
            ordered.Sort(static (a, b) => a.Frame.CompareTo(b.Frame));
            int write = 0;
            for (int read = 0; read < ordered.Count; read++)
            {
                if (write > 0 && ordered[write - 1].Frame == ordered[read].Frame)
                    ordered[write - 1] = ordered[read];
                else
                    ordered[write++] = ordered[read];
            }
            if (write < ordered.Count)
                ordered.RemoveRange(write, ordered.Count - write);
        }

        for (int i = 0; i < pointCount; i++)
        {
            string key = SparkyEdit.EffectsPanel.EffectMask.PointKey(i);
            ParamDef? def = EffectRegistry.FindParam(fx.DefId, key);
            if (def == null)
                continue;

            entryMap.TryGetValue(key, out ParamEntry? old);
            bool trackActive = old?.Track != null && old.KeysOn;
            if (!ensureAnimated && !trackActive && ordered.Count == 1)
            {
                System.Numerics.Vector2[] c0 = ordered[0].Contour;
                if (i >= c0.Length)
                    continue;
                ParamValue val = def.Clamp(new ParamValue(c0[i].X, c0[i].Y));
                entryMap[key] = old != null ? old with { Static = val } : new ParamEntry(key, val, null);
                continue;
            }

            IReadOnlyList<Keyframe>? oldKeys = old?.Track?.Keys;
            int oldCount = oldKeys?.Count ?? 0;
            var merged = new List<Keyframe>(oldCount + ordered.Count);
            int oi = 0;
            int bi = 0;

            while (oi < oldCount && bi < ordered.Count)
            {
                Keyframe ok = oldKeys![oi];
                (int bf, System.Numerics.Vector2[] bc) = ordered[bi];
                if (ok.Frame < bf)
                {
                    merged.Add(ok);
                    oi++;
                }
                else if (bf < ok.Frame)
                {
                    if (i < bc.Length)
                    {
                        ParamValue val = def.Clamp(new ParamValue(bc[i].X, bc[i].Y));
                        merged.Add(new Keyframe(bf, val, Interpolation.Linear));
                    }
                    bi++;
                }
                else
                {
                    if (i < bc.Length)
                    {
                        ParamValue val = def.Clamp(new ParamValue(bc[i].X, bc[i].Y));
                        Interpolation interp = ok.Out == Interpolation.Smooth ? Interpolation.Smooth : Interpolation.Linear;
                        merged.Add(new Keyframe(bf, val, interp, ok.Curve, ok.Handle, ok.HandleIn));
                    }
                    else
                    {
                        merged.Add(ok);
                    }
                    oi++;
                    bi++;
                }
            }

            while (oi < oldCount)
                merged.Add(oldKeys![oi++]);

            while (bi < ordered.Count)
            {
                (int bf, System.Numerics.Vector2[] bc) = ordered[bi++];
                if (i < bc.Length)
                {
                    ParamValue val = def.Clamp(new ParamValue(bc[i].X, bc[i].Y));
                    merged.Add(new Keyframe(bf, val, Interpolation.Linear));
                }
            }

            ParamValue staticVal = old?.Static ?? def.Default;
            entryMap[key] = new ParamEntry(key, staticVal, new KeyframeTrack(merged), KeysOn: true);
        }

        return Replace(effects, fx, new EffectInstance(fx, inst?.Enabled ?? true, [.. entryMap.Values]));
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

    /// <summary>Puts an effect of the Effects panel on the clips that can take it (see EffectOperations.CanApply; at most 4 per clip). Returns how many clips got it. One undo step.</summary>
    int AddEffect(IReadOnlyList<Clip> clips, EffectRef fx);

    /// <summary>Takes an effect of the Effects panel off the clips again (its values and keys go with it). One undo step.</summary>
    void RemoveEffect(IReadOnlyList<Clip> clips, EffectRef fx);

    /// <summary>Moves an effect of the Effects panel earlier (delta &lt; 0) or later (delta &gt; 0) in the clips' running order: the order the effects are drawn in. One undo step.</summary>
    void MoveEffect(IReadOnlyList<Clip> clips, EffectRef fx, int delta);

    /// <summary>Pastes copied effect instances (values, enabled state and keyframes) onto the clips. One undo step.</summary>
    void PasteEffects(IReadOnlyList<Clip> clips, IReadOnlyList<EffectInstance> effects);

    /// <summary>Removes applied effects or resets built-in effects to defaults on the clips. One undo step.</summary>
    void RemoveOrResetEffects(IReadOnlyList<Clip> clips, IReadOnlyList<EffectRef> effects, string label);

    /// <summary>Assigns (or clears when null) the <see cref="ClipType.Template"/> clip that these clips inherit effects from live. One undo step.</summary>
    void SetTemplate(IReadOnlyList<Clip> clips, int? templateClipId);

    /// <summary>
    /// Puts a preset of the Text Effects panel on the text clips among <paramref name="clips"/> (others and locked tracks are skipped): its look is written into the clip's Text effect and its motion
    /// is keyed over the clip (see TextEffectPreset). Returns how many clips got it. One undo step.
    /// </summary>
    int ApplyTextPreset(IReadOnlyList<Clip> clips, SparkyEdit.TextEffectsPanel.TextEffectPreset preset);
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
