namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

/// <summary>Where the particles are born.</summary>
public enum ParticleEmitterShape
{
    Point = 0,
    /// <summary>A horizontal line (width = Emitter width).</summary>
    Line = 1,
    /// <summary>A disc (diameter = Emitter width).</summary>
    Disc = 2,
    /// <summary>A box (Emitter width x Emitter height).</summary>
    Box = 3,
    /// <summary>The rim of a circle (diameter = Emitter width): a shockwave, a halo, a magic circle. In 3D it lies flat in the ground plane, like a 3D Disc. Same as a Disc with <see cref="ParticleFill.Surface"/>.</summary>
    Ring = 4,
    /// <summary>A ball (diameter = Emitter width), full or just its skin (see <see cref="ParticleFill"/>). A flat picture sees it from the front.</summary>
    Sphere = 5,
    /// <summary>
    /// A cone (or a cylinder, or a funnel): a circle of Emitter width at the emitter's centre that grows or shrinks to Cone Top Width over a length of Emitter height, along the Direction.
    /// Top Width 0 is a pointed cone, equal to the width a cylinder, bigger a fan that opens up. A flat picture sees it from the side.
    /// </summary>
    Cone = 6,
    /// <summary>
    /// Stage 09: BORN FROM A PICTURE. Particles are born at the pixels of another clip's picture (see <see cref="ParticleSettings.PictureSource"/>) and take its colours: a clip that turns into dust, a logo that assembles from sparks.
    /// Needs the GPU driven emitter and the clip's 3D switch on (a flat particle clip draws a plain point source). Values are saved in project files: only ever add at the end.
    /// </summary>
    Picture = 7,
}

/// <summary>Stage 09, Picture shape: where in the picture a particle is born (the probability of a pixel).</summary>
public enum ParticlePictureWeight
{
    /// <summary>Where the picture is opaque.</summary>
    Alpha = 0,
    /// <summary>Where it is bright.</summary>
    Luma = 1,
    /// <summary>Where the picture's matte is (today the picture's own alpha: no separate matte picture exists yet).</summary>
    Matte = 2,
    /// <summary>On its outlines: where alpha / brightness change quickly.</summary>
    Edge = 3,
}

/// <summary>Stage 09, Picture shape: the moving front the particles are born on (the same front the dissolvefront effect hides the picture with).</summary>
public enum ParticlePictureReveal
{
    /// <summary>No front: particles are born anywhere in the picture, all the time.</summary>
    None = 0,
    /// <summary>A straight line sweeping across the picture in <see cref="ParticleSettings.RevealDirection"/>.</summary>
    Sweep = 1,
    /// <summary>A ragged, organic line (ash, burning paper): the sweep with <see cref="ParticleSettings.RevealRoughness"/> of noise in it.</summary>
    Noise = 2,
    /// <summary>A ring growing from the middle (or shrinking to it when the direction points left).</summary>
    Radial = 3,
}

/// <summary>Which part of a shape the particles are born in (Point, Line and Ring have no choice: a Ring is always its rim).</summary>
public enum ParticleFill
{
    /// <summary>Anywhere inside the shape (the whole disc, the whole box, the whole ball ...), evenly.</summary>
    Inside = 0,
    /// <summary>Only on its outline: the rim of a circle, the skin of a ball or a box, the wall of a cone.</summary>
    Surface = 1,
}

/// <summary>Which way a new particle is sent.</summary>
public enum ParticleLaunch
{
    /// <summary>The Direction, spread over Spread degrees (the same way wherever in the shape the particle is born).</summary>
    Fixed = 0,
    /// <summary>Away from the shape: from the middle of a circle, a ball or a box, out through its skin, along the lines of a cone. Spread is how far a particle may stray from that.</summary>
    Outward = 1,
    /// <summary>Towards the shape: the opposite of Outward (a collapsing ring, a funnel that sucks in).</summary>
    Inward = 2,
}

/// <summary>Which picture of a sprite sheet (a texture cut into columns x rows) a particle shows.</summary>
public enum ParticleSheetMode
{
    /// <summary>Always the first picture.</summary>
    Still = 0,
    /// <summary>The pictures play one after the other over the particle's life (SheetCycles times): a flipbook of smoke, fire, an explosion.</summary>
    OverLifetime = 1,
    /// <summary>The pictures loop at SheetFps pictures per second, every particle at its own phase.</summary>
    Loop = 2,
    /// <summary>Every particle picks one picture at random and keeps it: leaves, confetti, debris.</summary>
    Random = 3,
}

/// <summary>How a particle's size goes from Size at Birth to Size at End.</summary>
public enum ParticleSizeCurve
{
    Linear = 0,
    EaseIn = 1,
    EaseOut = 2,
    /// <summary>Grows to Size at End by the middle of its life, then shrinks back to Size at Birth (sparks, confetti).</summary>
    Pop = 3,
}

/// <summary>
/// Everything a particle emitter (smoke, cloud, gas, steam ...) is. Saved with the project as JSON (see <see cref="SparkyEdit.AssetPanel.ImageAsset.ParticleJson"/>), so every member has a default and an
/// older / newer file with missing or extra members still loads. Positions and sizes are in "frame heights" (1 = the whole height of the picture; the picture is 16 x 9), which keeps the look the same at every
/// quality. Speeds are frame heights per second, forces frame heights per second squared.
/// </summary>
public sealed record ParticleSettings
{
    public const double Aspect = 16.0 / 9.0;

    // ---- emitter
    public ParticleEmitterShape Shape { get; init; } = ParticleEmitterShape.Disc;
    /// <summary>Emitter centre, 0..1 of the picture (Y: 0 = top, 1 = bottom).</summary>
    public double EmitX { get; init; } = 0.5;
    public double EmitY { get; init; } = 0.85;
    /// <summary>Emitter size in frame heights.</summary>
    public double EmitWidth { get; init; } = 0.15;
    public double EmitHeight { get; init; } = 0.05;
    /// <summary>Emitter depth in frame heights: the Z extent of a Box when the clip is 3D (the 2D picture ignores it). A 3D Disc is a flat disc lying in the ground plane (diameter = Emitter width).</summary>
    public double EmitDepth { get; init; } = 0.05;
    /// <summary>Cone emitter only: the width (diameter) of the far end, in frame heights. 0 = a pointed cone, the same as Emitter width = a cylinder, bigger = a fan that opens up. The near end is Emitter width, the length is Emitter height, the axis is the Direction.</summary>
    public double EmitTopWidth { get; init; } = 0.3;
    /// <summary>Which part of the shape the particles are born in (Disc, Box, Sphere, Cone; see <see cref="EffectiveFill"/>).</summary>
    public ParticleFill Fill { get; init; } = ParticleFill.Inside;
    /// <summary>Which way a new particle is sent: the Direction everywhere, or away from / towards the shape (see <see cref="LaunchFromShape"/>).</summary>
    public ParticleLaunch Launch { get; init; } = ParticleLaunch.Fixed;
    /// <summary>
    /// Box emitter only: the particles never leave the box (Emitter Width x Height x Depth). A particle that flies out of one face comes back in through the opposite face (rain falls through the
    /// box forever) and fades out near the faces, so the box is a real bounding volume: the density inside stays even and nothing shows outside it. Off = particles are only BORN in the box and fly where they like.
    /// </summary>
    public bool ConfineToBox { get; init; }
    /// <summary>
    /// Confined Box emitter only: how many particles are alive per cubic frame height of the box (0 = use Rate instead). The number of particles follows the box (Width x Height x Depth), so a bigger or smaller box
    /// keeps the same density and only shows more or less rain. The particle limit (Max Particles) follows the box while Density is on. A box with no depth counts as its area.
    /// </summary>
    public double Density { get; init; }
    /// <summary>
    /// Keeps a resized emitter as thick as it was: the Rate (and the burst) belong to the emitter as the preset made it (<see cref="RateReference"/>), and grow / shrink with the area of the emitter
    /// (the length of a Line, the rim of an outline, the side view of a cone ...), so a fire made twice as wide is not half as dense. Off = Rate is a plain particles-per-second, whatever the size.
    /// </summary>
    public bool RateFollowsEmitter { get; init; } = true;
    /// <summary><see cref="EmitterMeasure"/> of the emitter the Rate was made for (0 = none: the Rate is then taken as it is). Written by the preset library, never needs to be touched by hand.</summary>
    public double RateReference { get; init; }
    /// <summary>The kind of emitter <see cref="RateReference"/> was measured on (<see cref="EmitterKind"/>); a different kind (the shape was changed) cannot be compared, so the Rate is then left alone.</summary>
    public int RateReferenceKind { get; init; }
    /// <summary>
    /// Uniform scale of the particles' look and motion (1 = as set): the size of every particle and its speed, wind, rise and swirl scale with it, so 2 gives rain twice as big that falls twice as fast.
    /// It does NOT change the emitter box (use Emitter Width / Height / Depth for the area).
    /// </summary>
    public double Scale { get; init; } = 1;
    /// <summary>The id of the template (preset) this look was made from. Only used to know which template section of friendly sliders to show (see <see cref="ParticleTemplateSections"/>); the library fills it, it changes nothing about how the particles look.</summary>
    public string? Template { get; init; }
    /// <summary>Particles per second.</summary>
    public double Rate { get; init; } = 28;
    /// <summary>Seconds the emitter has already been running when the clip starts (0 = starts empty).</summary>
    public double Prewarm { get; init; } = 6;
    public int Seed { get; init; } = 1;
    /// <summary>Upper limit of living particles (the newest are kept).</summary>
    public int MaxParticles { get; init; } = 900;

    // ---- life and motion
    public double Lifetime { get; init; } = 5;
    /// <summary>0..1: how much the lifetime varies per particle.</summary>
    public double LifetimeVariation { get; init; } = 0.3;
    /// <summary>Degrees, 0 = up, 90 = right.</summary>
    public double Direction { get; init; } = 0;
    public double Spread { get; init; } = 20;
    public double Speed { get; init; } = 0.12;
    public double SpeedVariation { get; init; } = 0.4;
    /// <summary>Upward acceleration (negative = sinks).</summary>
    public double Buoyancy { get; init; } = 0.22;
    /// <summary>Sideways air speed that carries the particles (negative = left).</summary>
    public double Wind { get; init; } = 0.04;
    /// <summary>1 / second: how quickly a particle gives up its own speed and follows the air.</summary>
    public double Drag { get; init; } = 0.9;
    /// <summary>How far the swirling air moves a particle (frame heights).</summary>
    public double Turbulence { get; init; } = 0.09;
    /// <summary>Size of the swirls: swirls per frame height.</summary>
    public double TurbulenceScale { get; init; } = 2.6;
    /// <summary>How fast the swirls change (swirl cycles per second).</summary>
    public double TurbulenceSpeed { get; init; } = 0.35;

    // ---- look
    public double SizeStart { get; init; } = 0.05;
    public double SizeEnd { get; init; } = 0.3;
    public double SizeVariation { get; init; } = 0.3;
    /// <summary>Opacity of a particle at its most visible, 0..1.</summary>
    public double Opacity { get; init; } = 0.22;
    /// <summary>Fraction of the life spent fading in / out, 0..1.</summary>
    public double FadeIn { get; init; } = 0.1;
    public double FadeOut { get; init; } = 0.7;
    /// <summary>0xRRGGBB at birth and at the end of life.</summary>
    public int ColorStart { get; init; } = 0x3C3C3C;
    public int ColorEnd { get; init; } = 0xB0B0B0;
    /// <summary>Degrees per second (each particle turns at its own pace).</summary>
    public double Spin { get; init; } = 20;
    /// <summary>0 = hard-edged puffs, 1 = very soft.</summary>
    public double Softness { get; init; } = 0.6;
    /// <summary>0 = smooth discs, 1 = full of cloudy detail (bumpy rims, lumpy inside). Puffs that cover what is behind them (not <see cref="Additive"/> ones) are also lit from the upper left, the more so the higher this is: 0.1 and below = flat, 0.45 and up = fully lit.</summary>
    public double Wispiness { get; init; } = 0.8;
    /// <summary>Light adds up where particles overlap (fire glow, magic gas) instead of covering each other.</summary>
    public bool Additive { get; init; }
    /// <summary>0 = 640 x 360, 1 = 960 x 540, 2 = 1280 x 720.</summary>
    public int Quality { get; init; } = 1;

    // ---- sprites: a picture instead of the round puff (drawn by the flat CPU picture, see NeedsFlatPicture; a 3D clip still shows it as a flat layer)
    /// <summary>A picture file (PNG, JPG, BMP, GIF) every particle is drawn with. Its alpha is the particle's shape, its colour is multiplied with the particle's colour (white = the picture's own colours). Null = the puff.</summary>
    public string? Texture { get; init; }
    /// <summary>The picture is a sheet of this many columns x rows of equal pictures.</summary>
    public int SheetColumns { get; init; } = 1;
    public int SheetRows { get; init; } = 1;
    /// <summary>How many of the sheet's pictures are used, row by row from the top left (0 = all).</summary>
    public int SheetFrames { get; init; }
    public ParticleSheetMode SheetMode { get; init; } = ParticleSheetMode.OverLifetime;
    /// <summary>Over Lifetime: how many times the sheet plays during one particle's life.</summary>
    public double SheetCycles { get; init; } = 1;
    /// <summary>Loop: pictures per second.</summary>
    public double SheetFps { get; init; } = 12;

    // ---- more control over how a particle is drawn
    /// <summary>Degrees: the turn a particle is born with.</summary>
    public double StartRotation { get; init; } = 0;
    /// <summary>Degrees 0..360: how much the birth turn varies per particle (360 = every direction, 0 = all alike).</summary>
    public double StartRotationVariation { get; init; } = 360;
    /// <summary>The sprite's right edge points the way the particle moves. Spin is then ignored.</summary>
    public bool AlignToMotion { get; init; }
    /// <summary>Length x (1 + Stretch x speed): fast particles become streaks. Above 0 the sprite also faces its motion.</summary>
    public double Stretch { get; init; }
    /// <summary>A third colour on the way from the colour at birth to the colour at the end (fire: yellow, orange, dark red).</summary>
    public bool UseColorMid { get; init; }
    public int ColorMid { get; init; } = 0xFFFFFF;
    /// <summary>Where in the life (0..1) a particle has the middle colour.</summary>
    public double ColorMidPosition { get; init; } = 0.5;
    public ParticleSizeCurve SizeCurve { get; init; } = ParticleSizeCurve.Linear;

    // ---- Stage 09: born from a picture (shape Picture). Saved with the emitter like everything else; every member has a default, an older file without them loads unchanged.
    /// <summary>The clip whose picture the particles are born from: <c>"clip:&lt;id&gt;"</c> (a clip of the timeline, read at the particle clip's own time). Null = none: a Picture emitter without a source draws nothing.</summary>
    public string? PictureSource { get; init; }
    public ParticlePictureWeight PictureWeight { get; init; } = ParticlePictureWeight.Alpha;
    /// <summary>Each particle takes the colour of the pixel it is born at (Colour at Birth is then only the fallback), fading to Colour at End over its life.</summary>
    public bool PictureColor { get; init; } = true;
    /// <summary>0..1: how much of the source's depth picture (Depth panel) moves the birth point in Z (0 = flat; needs depth generated for the source clip).</summary>
    public double PictureDepth { get; init; }
    public ParticlePictureReveal PictureReveal { get; init; } = ParticlePictureReveal.None;
    /// <summary>Degrees, 0 = the front moves right, 90 = down (the picture counts down). Radial: pointing left (90..270) shrinks the ring to the middle.</summary>
    public double RevealDirection { get; init; }
    /// <summary>0.01..0.5: the width of the front's edge (the dissolvefront effect uses the same number).</summary>
    public double RevealSoftness { get; init; } = 0.08;
    /// <summary>0..0.85: how ragged the front is (Noise and Radial; a Sweep is straight).</summary>
    public double RevealRoughness { get; init; } = 0.35;
    /// <summary>Cells of noise per picture height along the front.</summary>
    public double RevealScale { get; init; } = 5;
    public double RevealSeed { get; init; } = 1;
    /// <summary>Seconds after the clip starts when the front starts moving, and how long it takes to cross the picture.</summary>
    public double RevealStart { get; init; }
    public double RevealSeconds { get; init; } = 2;
    /// <summary>Run it backwards: the particles ARRIVE at their pixels (the picture assembles from them); the front is read at the moment of arrival.</summary>
    public bool PictureAssemble { get; init; }

    // ---- emission
    /// <summary>Particles are born all the time (Rate per second). Off: only the bursts make particles.</summary>
    public bool Continuous { get; init; } = true;
    /// <summary>Particles born at the same instant at every burst (0 = no bursts).</summary>
    public int BurstCount { get; init; }
    /// <summary>Seconds on the emitter's clock (which starts Prewarm seconds before the clip) of the first burst.</summary>
    public double BurstTime { get; init; }
    public double BurstInterval { get; init; } = 1;
    /// <summary>How many bursts there are (1 = a single one).</summary>
    public int BurstRepeats { get; init; } = 1;

    /// <summary>
    /// True when the emitter draws its particles with a picture (a sprite or a sprite sheet). That is the one look the 3D particle pass does not have yet: in a 3D scene such an emitter is placed as the flat CPU picture
    /// (<see cref="ParticleRenderer"/>). Everything else (bursts, streaks, a third colour, size curves, a start turn, a ring) is drawn as real 3D particles.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool NeedsFlatPicture => !string.IsNullOrWhiteSpace(Texture);

    /// <summary>
    /// True when the emitter uses something the GPU driven emitter (the vertex shader that works every particle out from its number, <see cref="ParticleEmitterGpu"/>) does not know: bursts, stretch, a third colour,
    /// a size curve, a start turn, a ring. Such an emitter is simulated by the host instead (<see cref="ParticleSimulation3D"/>) and drawn as the same real 3D particles.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool NeedsHostSimulation =>
        BurstCount > 0 || !Continuous || Stretch > 0 || AlignToMotion || UseColorMid
        || SizeCurve != ParticleSizeCurve.Linear || StartRotation != 0 || StartRotationVariation != 360 || Shape == ParticleEmitterShape.Ring
        || Shape == ParticleEmitterShape.Sphere || Shape == ParticleEmitterShape.Cone || Shape == ParticleEmitterShape.Picture || EffectiveFill == ParticleFill.Surface || LaunchFromShape;

    /// <summary>
    /// What the shape is really filled with: only a Disc, a Box, a Sphere and a Cone have the choice; a Ring is always its rim, a Point and a Line have no inside,
    /// and a box that keeps its particles inside (<see cref="ConfineToBox"/>) is always full, so the rain is even all through it. The ONE place that decides this, the simulations and the GPU emitter ask here.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public ParticleFill EffectiveFill => Shape switch
    {
        ParticleEmitterShape.Ring => ParticleFill.Surface,
        ParticleEmitterShape.Disc or ParticleEmitterShape.Sphere or ParticleEmitterShape.Cone => Fill,
        ParticleEmitterShape.Box => IsConfined ? ParticleFill.Inside : Fill,
        _ => ParticleFill.Inside,
    };

    /// <summary>True when the particles leave along the shape (Outward / Inward). A Point and a Line have no "away from" (use Spread for an all round burst), so they always launch along the Direction.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool LaunchFromShape => Launch != ParticleLaunch.Fixed && Shape != ParticleEmitterShape.Point && Shape != ParticleEmitterShape.Line;

    /// <summary>True when the particles are held inside the emitter box (see <see cref="ConfineToBox"/>; only a Box emitter has one).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsConfined => ConfineToBox && Shape == ParticleEmitterShape.Box;

    /// <summary>Which kind of emitter this is for comparing sizes: the shape and whether it is filled or only its outline (1 and up; <see cref="RateReferenceKind"/> remembers it).</summary>
    public int EmitterKind() => ((int)Shape * 2) + (EffectiveFill == ParticleFill.Surface ? 1 : 0) + 1;

    /// <summary>
    /// How much emitter there is, in the unit that decides how thick the particles stand: nothing for a Point, the length of a Line, the area of a Circle or a Sphere seen from the front (the length of the rim when only the outline
    /// is used), the volume of a Box, the side view of a Cone. Doubling the width of a Circle gives four times as much; the particles' own size does not change, so the Rate has to follow (see <see cref="RateFollowsEmitter"/>).
    /// </summary>
    public double EmitterMeasure()
    {
        double w = Math.Max(EmitWidth, 1e-3);
        double h = Math.Max(EmitHeight, 1e-3);
        bool skin = EffectiveFill == ParticleFill.Surface;
        return Shape switch
        {
            ParticleEmitterShape.Line => w,
            ParticleEmitterShape.Disc => skin ? Math.PI * w : Math.PI * w * w * 0.25,
            ParticleEmitterShape.Ring => Math.PI * w,
            ParticleEmitterShape.Sphere => skin ? Math.PI * w * w : Math.PI * w * w * 0.25,
            ParticleEmitterShape.Box => w * h * (EmitDepth > 1e-5 ? EmitDepth : 1.0),
            ParticleEmitterShape.Cone => Math.Max(h * (w + Math.Max(EmitTopWidth, 0)) * 0.5, 1e-4),
            _ => 1.0,   // a Point has no size
        };
    }

    /// <summary>
    /// How many times the emitter is as thick as the one the Rate was made for: 1 when <see cref="RateFollowsEmitter"/> is off, there is no reference, the kind of emitter changed, or Density (which does the same for a Box) is on.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public double EmitterThickness
    {
        get
        {
            if (!RateFollowsEmitter || RateReference <= 1e-9 || RateReferenceKind != EmitterKind() || Shape == ParticleEmitterShape.Point)
                return 1.0;
            if (Shape == ParticleEmitterShape.Box && Density > 0)
                return 1.0;
            double factor = EmitterMeasure() / RateReference;
            return double.IsFinite(factor) ? Math.Clamp(factor, 0.02, 50.0) : 1.0;
        }
    }

    /// <summary>
    /// The settings with <see cref="Density"/> turned into a Rate and <see cref="Scale"/> applied to the look and the motion (what the simulations and the GPU emitter are built from; never stored). Sizes, speed, rise, wind and swirl strength grow with
    /// the scale; Stretch and the swirl size shrink with it, so a streak is exactly <see cref="Scale"/> times as long and the swirls keep their shape. The emitter box, the counts and the times are untouched.
    /// </summary>
    public ParticleSettings Scaled()
    {
        ParticleSettings s = this;
        double thickness = EmitterThickness;
        if (Math.Abs(thickness - 1.0) > 1e-6)
        {
            // the emitter is bigger / smaller than the one the Rate was made for: the same number of particles on more / less room would be thin / crowded
            s = s with
            {
                Rate = Math.Clamp(Rate * thickness, 0.1, Shape == ParticleEmitterShape.Picture ? 200000 : 20000),
                MaxParticles = (int)Math.Clamp(Math.Ceiling(MaxParticles * thickness), 10, Shape == ParticleEmitterShape.Picture ? 500000 : 100000),
                BurstCount = (int)Math.Clamp(Math.Round(BurstCount * thickness), 0, 3000),
            };
        }
        if (Shape == ParticleEmitterShape.Box && Density > 0)
        {
            // density per unit of volume: particles alive = Density x volume, and alive = Rate x Lifetime. This holds for every box (kept inside or only born in it),
            // and the particle limit follows the box too (it is only a hard ceiling): a limit left at a fixed number would thin the box out again once it grows.
            double volume = Math.Max(EmitWidth, 1e-3) * Math.Max(EmitHeight, 1e-3) * (EmitDepth > 1e-5 ? EmitDepth : 1.0);
            double rate = Math.Max(0.1, Density * volume / Math.Max(Lifetime, 0.1));
            double alive = rate * Math.Max(Lifetime, 0.1) * (1.0 + LifetimeVariation);
            s = s with { Rate = rate, MaxParticles = (int)Math.Clamp(Math.Ceiling(alive) + 16, 10, 100000) };
        }

        double k = Scale;
        if (!double.IsFinite(k) || Math.Abs(k - 1.0) < 1e-9 || k <= 0)
            return s;
        return s with
        {
            SizeStart = SizeStart * k,
            SizeEnd = SizeEnd * k,
            Speed = Speed * k,
            Buoyancy = Buoyancy * k,
            Wind = Wind * k,
            Turbulence = Turbulence * k,
            TurbulenceScale = TurbulenceScale / k,
            Stretch = Stretch / k,
        };
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public int PixelWidth => Quality switch { 0 => 640, 2 => 1280, _ => 960 };
    [System.Text.Json.Serialization.JsonIgnore]
    public int PixelHeight => Quality switch { 0 => 360, 2 => 720, _ => 540 };

    // ------------------------------------------------------------------ persistence

    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true, WriteIndented = false };

    public string ToJson() => JsonSerializer.Serialize(Sanitized(), Options);

    private static readonly object CacheGate = new();
    private static readonly Dictionary<string, ParticleSettings> Parsed = [];

    /// <summary>The settings in <paramref name="json"/> (every value clamped to what the renderer can use). A text that cannot be read gives the defaults.</summary>
    public static ParticleSettings FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new ParticleSettings();

        lock (CacheGate)
        {
            if (Parsed.TryGetValue(json, out ParticleSettings? hit))
                return hit;
        }

        ParticleSettings result;
        try
        {
            result = (JsonSerializer.Deserialize<ParticleSettings>(json, Options) ?? new ParticleSettings()).Sanitized();
        }
        catch (JsonException)
        {
            result = new ParticleSettings();
        }

        lock (CacheGate)
        {
            if (Parsed.Count > 16)
                Parsed.Clear();
            Parsed[json] = result;
        }
        return result;
    }

    private static double C(double v, double min, double max) => double.IsFinite(v) ? Math.Clamp(v, min, max) : Math.Clamp(0, min, max);

    /// <summary>A copy with every value inside the range the renderer works with (a damaged file can never freeze the renderer).</summary>
    public ParticleSettings Sanitized() => this with
    {
        Shape = Enum.IsDefined(Shape) ? Shape : ParticleEmitterShape.Disc,
        EmitX = C(EmitX, -0.5, 1.5),
        EmitY = C(EmitY, -0.5, 1.5),
        EmitWidth = C(EmitWidth, 0, 100),
        EmitHeight = C(EmitHeight, 0, 100),
        EmitDepth = C(EmitDepth, 0, 100),
        EmitTopWidth = C(EmitTopWidth, 0, 100),
        Fill = Enum.IsDefined(Fill) ? Fill : ParticleFill.Inside,
        Launch = Enum.IsDefined(Launch) ? Launch : ParticleLaunch.Fixed,
        Density = C(Density, 0, 5000),
        Template = string.IsNullOrWhiteSpace(Template) ? null : Template.Trim(),
        RateReference = C(RateReference, 0, 1e6),
        RateReferenceKind = Math.Clamp(RateReferenceKind, 0, 40),
        Scale = double.IsFinite(Scale) ? Math.Clamp(Scale, 0.05, 20) : 1,
        Rate = C(Rate, 0.1, Shape == ParticleEmitterShape.Picture ? 200000 : 20000),   // (a Picture emitter may be dense: 200k+ fine particles of dust)
        Prewarm = C(Prewarm, 0, 30),
        MaxParticles = Math.Clamp(MaxParticles, 10, Shape == ParticleEmitterShape.Picture ? 500000 : 100000),
        Lifetime = C(Lifetime, 0.1, 30),
        LifetimeVariation = C(LifetimeVariation, 0, 0.95),
        Direction = C(Direction, -360, 360),
        Spread = C(Spread, 0, 360),
        Speed = C(Speed, 0, 3),
        SpeedVariation = C(SpeedVariation, 0, 1),
        Buoyancy = C(Buoyancy, -2, 2),
        Wind = C(Wind, -2, 2),
        Drag = C(Drag, 0, 10),
        Turbulence = C(Turbulence, 0, 1),
        TurbulenceScale = C(TurbulenceScale, 0.1, 12),
        TurbulenceSpeed = C(TurbulenceSpeed, 0, 5),
        SizeStart = C(SizeStart, 0.005, 2),
        SizeEnd = C(SizeEnd, 0.005, 2),
        SizeVariation = C(SizeVariation, 0, 0.95),
        Opacity = C(Opacity, 0, 1),
        FadeIn = C(FadeIn, 0, 1),
        FadeOut = C(FadeOut, 0, 1),
        ColorStart = ColorStart & 0xFFFFFF,
        ColorEnd = ColorEnd & 0xFFFFFF,
        Spin = C(Spin, -720, 720),
        Softness = C(Softness, 0, 1),
        Wispiness = C(Wispiness, 0, 1),
        Quality = Math.Clamp(Quality, 0, 2),
        Texture = string.IsNullOrWhiteSpace(Texture) ? null : Texture.Trim(),
        SheetColumns = Math.Clamp(SheetColumns, 1, 16),
        SheetRows = Math.Clamp(SheetRows, 1, 16),
        SheetFrames = Math.Clamp(SheetFrames, 0, 256),
        SheetMode = Enum.IsDefined(SheetMode) ? SheetMode : ParticleSheetMode.OverLifetime,
        SheetCycles = C(SheetCycles, 0, 20),
        SheetFps = C(SheetFps, 0, 120),
        StartRotation = C(StartRotation, -360, 360),
        StartRotationVariation = C(StartRotationVariation, 0, 360),
        Stretch = C(Stretch, 0, 30),
        ColorMid = ColorMid & 0xFFFFFF,
        ColorMidPosition = C(ColorMidPosition, 0.02, 0.98),
        SizeCurve = Enum.IsDefined(SizeCurve) ? SizeCurve : ParticleSizeCurve.Linear,
        BurstCount = Math.Clamp(BurstCount, 0, 1000),
        BurstTime = C(BurstTime, 0, 60),
        BurstInterval = C(BurstInterval, 0.05, 60),
        BurstRepeats = Math.Clamp(BurstRepeats, 1, 200),
        PictureSource = string.IsNullOrWhiteSpace(PictureSource) ? null : PictureSource.Trim(),
        PictureWeight = Enum.IsDefined(PictureWeight) ? PictureWeight : ParticlePictureWeight.Alpha,
        PictureDepth = C(PictureDepth, 0, 1),
        PictureReveal = Enum.IsDefined(PictureReveal) ? PictureReveal : ParticlePictureReveal.None,
        RevealDirection = C(RevealDirection, -720, 720),
        RevealSoftness = C(RevealSoftness, 0.01, 0.5),
        RevealRoughness = C(RevealRoughness, 0, 0.85),
        RevealScale = C(RevealScale, 0.5, 40),
        RevealSeed = C(RevealSeed, 0, 1000),
        RevealStart = C(RevealStart, 0, 600),
        RevealSeconds = C(RevealSeconds, 0.05, 600),
    };

    // ------------------------------------------------------------------ presets

    /// <summary>The names of the presets, in the order of <see cref="ParticleLibrary"/> (every preset is a .spparticle file: nothing about them lives in code).</summary>
    public static IReadOnlyList<string> PresetNames => ParticleLibrary.All.Select(static p => p.Name).ToList();

    /// <summary>
    /// A ready-made look by id or name (see <see cref="ParticleLibrary"/>); the emitter position, the seed and the picture quality of <paramref name="keep"/> are kept when given.
    /// A name nobody knows gives the plain defaults.
    /// </summary>
    public static ParticleSettings Preset(string name, ParticleSettings? keep = null)
    {
        ParticleSettings p = ParticleLibrary.Find(name)?.Settings ?? new ParticleSettings();
        return keep == null ? p : p with { EmitX = keep.EmitX, EmitY = keep.EmitY, Seed = keep.Seed, Quality = keep.Quality };
    }
}
