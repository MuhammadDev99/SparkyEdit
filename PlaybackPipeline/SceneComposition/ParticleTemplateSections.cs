namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// One friendly slider of a template section (Flame Height, Cloud Cover, Drop Size ...). Like every control here it is a multiplier (or a shift) ON TOP of the look the clip has:
/// <see cref="Default"/> (1 for a multiplier, 0 for a shift) means "exactly as the template was made", so Reset on a slider always brings back the template's own look and the detailed
/// settings of the Particles section stay untouched underneath. The sliders are ordinary parameters of an effect (undoable, saved with the project, keyframable where that makes sense).
/// </summary>
/// <param name="Key">The key of the parameter inside its section's effect (part of the file format: never rename, only add).</param>
/// <param name="Label">What the slider is called in the Effect Controls (the same kind of control is named differently for different templates: Flame Height, Plume Height, Hang Time).</param>
/// <param name="Default">The value that changes nothing.</param>
/// <param name="Animatable">False for the controls that change how many particles there are or how long they live (changing them mid clip would make the whole plume jump).</param>
/// <param name="Apply">Puts the slider's value on the settings.</param>
public sealed record TemplateControl(
    string Key,
    string Label,
    double Default,
    double Min,
    double Max,
    double SoftMin,
    double SoftMax,
    double Step,
    int Decimals,
    string Unit,
    bool Animatable,
    Func<ParticleSettings, double, ParticleSettings> Apply);

/// <summary>
/// The section of the Effect Controls that belongs to one FAMILY of templates (Fire, Clouds, Rain ...): a short list of sliders that mean something for exactly those templates
/// and nothing else, kept apart from the long list of detailed settings of the Particles section.
/// </summary>
/// <param name="Id">The name a <c>.spparticle</c> file uses in its <c>"section"</c> (<c>"fire"</c>, <c>"clouds"</c> ...).</param>
/// <param name="Title">The header of the section in the Effect Controls.</param>
public sealed record TemplateSection(string Id, string Title, IReadOnlyList<TemplateControl> Controls)
{
    /// <summary>The id of the effect (see EffectRegistry.TemplateSections) that holds this section's parameters: part of the file format, never rename.</summary>
    public string EffectId => ParticleTemplateSections.EffectIdPrefix + Id;

    /// <summary>
    /// The settings with every slider of the section put on them, in the order of <see cref="Controls"/> (<paramref name="value"/> reads a slider's value by its key).
    /// A slider that is left at its default changes nothing.
    /// </summary>
    public ParticleSettings Apply(ParticleSettings look, Func<string, double> value)
    {
        foreach (TemplateControl control in Controls)
        {
            double v = value(control.Key);
            if (!double.IsFinite(v) || Math.Abs(v - control.Default) < 1e-9)
                continue;
            look = control.Apply(look, v);
        }
        return look;
    }
}

/// <summary>
/// The template sections: what a clip made from a template shows in its own, friendly section next to Transform and Opacity. A template (<c>.spparticle</c>) names its family with
/// <c>"section": "fire"</c> (a preset that <c>extends</c> another one inherits it), and the Effect Controls then show ONLY that family's sliders: a cloud shows Cloud Cover, Fluffiness and Drift,
/// a fire Flame Height, Flicker and Heat, rain Drop Size, Streak Length and Wind. A template that names no family shows the general set (Size, Amount, Speed, Wind ...).
/// To give every template of a family one more slider, add it to that family's list below. To add a whole family, add an entry to <see cref="All"/> and name it in the template files.
/// Slider keys and section ids are part of the project file format: never rename, only add.
/// </summary>
public static class ParticleTemplateSections
{
    /// <summary>Put in front of a section's id to make the id of its effect (so a section never clashes with the built-in effects).</summary>
    public const string EffectIdPrefix = "tpl_";

    /// <summary>The section of a template that names none (a preset saved from a clip, an older project).</summary>
    public const string GeneralId = "general";

    // ------------------------------------------------------------------ the families

    /// <summary>Every section there is. A clip shows just one of them: the one its template names.</summary>
    public static readonly IReadOnlyList<TemplateSection> All =
    [
        new(GeneralId, "Particle Controls",
        [
            WholeSize("Size"), Amount("Amount"), Power("Speed"), Wind("Wind"), Swirl("Swirl"), Brightness("Brightness"), Hue(),
        ]),

        // ---- fire and light
        new("fire", "Fire Controls",
        [
            WholeSize("Flame Size"), Life("Flame Height"), Intensity("Intensity"), Churn("Flicker"), Spread("Flame Spread"), Heat(), Hue(), Wind("Wind"),
        ]),
        new("embers", "Ember Controls",
        [
            Amount("Amount"), ParticleSize("Ember Size"), Motion("rise", "Rise Speed"), Swirl("Flutter"), Wind("Wind"), Heat(), Brightness("Glow"),
        ]),
        new("sparks", "Spark Controls",
        [
            Amount("Amount"), ParticleSize("Spark Size"), Power("Power"), Spread("Spread"), Gravity(), Life("Hang Time"), Streak("Streak Length"), Heat(), Hue(),
        ]),
        new("magic", "Magic Controls",
        [
            Amount("Amount"), ParticleSize("Mote Size"), Swirl("Swirl"), Life("Lingering"), Brightness("Glow"), Hue(), Wind("Wind"),
        ]),

        // ---- smoke and steam
        new("smoke", "Smoke Controls",
        [
            WholeSize("Smoke Size"), Amount("Amount"), Life("Plume Height"), Thickness("Thickness"), Lightness("Lightness"), Swirl("Swirl"), Wind("Wind"),
        ]),
        new("steam", "Steam Controls",
        [
            WholeSize("Steam Size"), Amount("Amount"), Life("Plume Height"), Thickness("Thickness"), Motion("rise", "Rise Speed"), Swirl("Swirl"), Wind("Wind"),
        ]),
        new("gas", "Gas Controls",
        [
            WholeSize("Cloud Size"), Amount("Amount"), Spread("Spread"), Thickness("Thickness"), Swirl("Swirl"), Wind("Wind"), Hue(),
        ]),

        // ---- sky and weather
        new("clouds", "Cloud Controls",
        [
            Amount("Cloud Cover"), ParticleSize("Cloud Size"), Thickness("Thickness"), Fluffiness(), Lightness("Brightness"), Warmth(), Pace("Time-lapse"), Wind("Drift"), Churn("Billowing"),
        ]),
        new("storm", "Storm Cloud Controls",
        [
            Amount("Cloud Cover"), ParticleSize("Cloud Size"), Darkness(), Thickness("Thickness"), Churn("Churn"), Pace("Time-lapse"), Wind("Drift"),
        ]),
        new("fog", "Fog Controls",
        [
            Amount("Fog Density"), Thickness("Thickness"), Lightness("Lightness"), Pace("Drift Speed"), Swirl("Swirl"), Wind("Wind"),
        ]),
        new("rain", "Rain Controls",
        [
            Amount("Rain Amount"), Motion("fall", "Fall Speed"), ParticleSize("Drop Size"), Streak("Streak Length"), Wind("Wind"), Gusts(), Brightness("Brightness"),
        ]),
        new("snow", "Snow Controls",
        [
            Amount("Snowfall"), Motion("fall", "Fall Speed"), ParticleSize("Flake Size"), Swirl("Flurry"), Wind("Wind"), Brightness("Brightness"),
        ]),

        // ---- ambient
        new("dust", "Dust Controls",
        [
            Amount("Amount"), ParticleSize("Mote Size"), Pace("Drift Speed"), Swirl("Swirl"), Wind("Wind"), Brightness("Brightness"), Warmth(),
        ]),
        new("fireflies", "Firefly Controls",
        [
            Amount("Amount"), ParticleSize("Glow Size"), Wander(), Brightness("Glow"), Hue(),
        ]),

        // ---- bursts
        new("explosion", "Explosion Controls",
        [
            WholeSize("Blast Size"), Power("Power"), Debris("Debris Amount"), Life("Fire Lingering"), Heat(), Hue(),
        ]),
        new("fireworks", "Firework Controls",
        [
            Power("Power"), Debris("Sparks per Burst"), Streak("Streak Length"), Life("Hang Time"), Gravity(), Hue(),
        ]),
        new("blast", "Blast Controls",
        [
            WholeSize("Blast Size"), Power("Power"), Debris("Particle Count"), Life("Lingering"), Brightness("Brightness"), Hue(),
        ]),
    ];

    private static readonly Dictionary<string, TemplateSection> ById = All.ToDictionary(static s => s.Id, StringComparer.OrdinalIgnoreCase);

    /// <summary>A section by the name a template file uses; null for a name nobody knows (or none).</summary>
    public static TemplateSection? Find(string? id) => id != null && ById.TryGetValue(id.Trim(), out TemplateSection? section) ? section : null;

    /// <summary>The section a template name maps to: the one it names, else the general one.</summary>
    public static TemplateSection Resolve(string? id) => Find(id) ?? ById[GeneralId];

    /// <summary>The section whose parameters live in the effect with this id (see <see cref="TemplateSection.EffectId"/>); null when the id is not a template section.</summary>
    public static TemplateSection? FindByEffectId(string effectId)
        => effectId.StartsWith(EffectIdPrefix, StringComparison.Ordinal) ? Find(effectId[EffectIdPrefix.Length..]) : null;

    // ------------------------------------------------------------------ the building blocks
    // A block is one KIND of slider. The same block is named differently in different families (Flame Height, Plume Height, Hang Time are all "how long particles live").
    // The key of a block never changes, so a family can rename a slider without touching the projects that use it.

    private static TemplateControl Mult(string key, string label, double min, double max, double softMax, bool animatable, Func<ParticleSettings, double, ParticleSettings> apply)
        => new(key, label, 1.0, min, max, min, softMax, 0.01, 2, "x", animatable, apply);

    private static TemplateControl Shift(string key, string label, double min, double max, double softMin, double softMax, double step, int decimals, string unit, bool animatable, Func<ParticleSettings, double, ParticleSettings> apply)
        => new(key, label, 0.0, min, max, softMin, softMax, step, decimals, unit, animatable, apply);

    // ---- size and amount

    /// <summary>The whole effect bigger or smaller: the particles AND how far they travel (Particle Scale).</summary>
    private static TemplateControl WholeSize(string label)
        => Mult("size", label, 0.1, 8, 3, true, static (s, v) => s with { Scale = Math.Clamp(s.Scale * v, 0.05, 20) });

    /// <summary>The size of the particles only: a speed and a reach that stay as they were.</summary>
    private static TemplateControl ParticleSize(string label)
        => Mult("puffSize", label, 0.2, 5, 3, true, static (s, v) => ParticleQuick.WithParticleSize(s, v));

    /// <summary>How many particles there are (rate, particle limit, density and burst size).</summary>
    private static TemplateControl Amount(string label)
        => Mult("amount", label, 0.02, 8, 3, false, static (s, v) => ParticleQuick.WithAmount(s, v));

    /// <summary>How many particles a burst throws.</summary>
    private static TemplateControl Debris(string label)
        => Mult("debris", label, 0.05, 6, 3, false, static (s, v) => ParticleQuick.WithAmount(s, v));

    /// <summary>More particles and a little brighter: the strength of a light source (a fire).</summary>
    private static TemplateControl Intensity(string label)
        => Mult("intensity", label, 0.05, 6, 2.5, false, static (s, v) => ParticleQuick.WithAmount(s, v) with { Opacity = Math.Clamp(s.Opacity * Math.Sqrt(v), 0, 1) });

    // ---- reach and time

    /// <summary>How long a particle lives, so how far a flame, a plume or a trail reaches.</summary>
    private static TemplateControl Life(string label)
        => Mult("life", label, 0.2, 4, 2.5, false, static (s, v) => s with { Lifetime = Math.Clamp(s.Lifetime * v, 0.1, 30) });

    // ---- motion

    /// <summary>How fast the particles leave.</summary>
    private static TemplateControl Power(string label)
        => Mult("power", label, 0.05, 4, 2.5, true, static (s, v) => s with { Speed = Math.Clamp(s.Speed * v, 0, 3) });

    /// <summary>How fast the particles rise (smoke, embers) or fall (rain, snow): speed and buoyancy together.</summary>
    private static TemplateControl Motion(string key, string label)
        => Mult(key, label, 0.05, 4, 2.5, true, static (s, v) => s with { Speed = Math.Clamp(s.Speed * v, 0, 3), Buoyancy = Math.Clamp(s.Buoyancy * v, -2, 2) });

    /// <summary>Sideways air: negative blows to the left, positive to the right (added to the template's own wind).</summary>
    private static TemplateControl Wind(string label)
        => Shift("wind", label, -2, 2, -0.5, 0.5, 0.005, 3, string.Empty, true, static (s, v) => s with { Wind = Math.Clamp(s.Wind + v, -2, 2) });

    /// <summary>How fast everything moves and changes, the wind, the swirls and the drift together: 0 freezes it, above 1 is a time-lapse.</summary>
    private static TemplateControl Pace(string label)
        => Mult("pace", label, 0, 5, 3, true, static (s, v) => s with
        {
            Speed = Math.Clamp(s.Speed * v, 0, 3),
            Wind = Math.Clamp(s.Wind * v, -2, 2),
            TurbulenceSpeed = Math.Clamp(s.TurbulenceSpeed * v, 0, 5),
        });

    /// <summary>How hard the air swirls the particles about.</summary>
    private static TemplateControl Swirl(string label)
        => Mult("swirl", label, 0, 4, 3, true, static (s, v) => s with { Turbulence = Math.Clamp(s.Turbulence * v, 0, 1) });

    /// <summary>How restless the air is: the swirls are stronger AND change faster (a flickering flame, a boiling cloud).</summary>
    private static TemplateControl Churn(string label)
        => Mult("churn", label, 0, 4, 3, true, static (s, v) => s with { Turbulence = Math.Clamp(s.Turbulence * v, 0, 1), TurbulenceSpeed = Math.Clamp(s.TurbulenceSpeed * v, 0, 5) });

    /// <summary>Gusts of wind in rain: swirling added to a rain that has none.</summary>
    private static TemplateControl Gusts()
        => Shift("gusts", "Gustiness", 0, 0.5, 0, 0.2, 0.005, 3, string.Empty, true, static (s, v) => s with { Turbulence = Math.Clamp(s.Turbulence + v, 0, 1) });

    /// <summary>Fireflies that wander further and faster.</summary>
    private static TemplateControl Wander()
        => Mult("wander", "Wander", 0, 4, 3, true, static (s, v) => s with { Speed = Math.Clamp(s.Speed * v, 0, 3), Turbulence = Math.Clamp(s.Turbulence * v, 0, 1) });

    /// <summary>How widely the particles fan out (the angle they leave in).</summary>
    private static TemplateControl Spread(string label)
        => Mult("spread", label, 0, 4, 3, true, static (s, v) => s with { Spread = Math.Clamp(s.Spread * v, 0, 360) });

    /// <summary>How long a fast particle's streak is (sparks, rain).</summary>
    private static TemplateControl Streak(string label)
        => Mult("streak", label, 0, 4, 3, true, static (s, v) => s with { Stretch = Math.Clamp(s.Stretch * v, 0, 30) });

    /// <summary>How hard gravity pulls: above 0 the particles fall sooner, below 0 they float.</summary>
    private static TemplateControl Gravity()
        => Shift("gravity", "Gravity", -1, 1, -0.5, 0.5, 0.005, 3, string.Empty, true, static (s, v) => s with { Buoyancy = Math.Clamp(s.Buoyancy - v, -2, 2) });

    // ---- look

    /// <summary>How solid the particles are (opacity): smoke, fog and clouds get thicker or thinner.</summary>
    private static TemplateControl Thickness(string label)
        => Mult("thickness", label, 0, 3, 2, true, static (s, v) => s with { Opacity = Math.Clamp(s.Opacity * v, 0, 1) });

    /// <summary>How bright a light shows (the same opacity, named for light).</summary>
    private static TemplateControl Brightness(string label)
        => Mult("brightness", label, 0, 3, 2, true, static (s, v) => s with { Opacity = Math.Clamp(s.Opacity * v, 0, 1) });

    /// <summary>Lighter or darker colours.</summary>
    private static TemplateControl Lightness(string label)
        => Mult("lightness", label, 0, 2.5, 2, true, static (s, v) => ParticleQuick.WithColors(s, c => ParticleQuick.Brighten(c, v)));

    /// <summary>Darker clouds: 0 as the template made them, 1 nearly black, below 0 lighter.</summary>
    private static TemplateControl Darkness()
        => Shift("darkness", "Darkness", -0.5, 1, -0.5, 1, 0.01, 2, string.Empty, true, static (s, v) => ParticleQuick.WithColors(s, c => ParticleQuick.Brighten(c, 1.0 - (0.7 * v))));

    /// <summary>Smooth, soft blobs (below 0) or full of cloudy detail (above 0).</summary>
    private static TemplateControl Fluffiness()
        => Shift("fluff", "Fluffiness", -1, 1, -1, 1, 0.01, 2, string.Empty, true, static (s, v) => s with { Wispiness = Math.Clamp(s.Wispiness + v, 0, 1) });

    /// <summary>Sunset tones (above 0: towards yellow and orange) or a cold blue light (below 0).</summary>
    private static TemplateControl Warmth()
        => Shift("warmth", "Warmth", -1, 1, -1, 1, 0.01, 2, string.Empty, true, static (s, v) => ParticleQuick.WithColors(s, c => Warm(c, v)));

    /// <summary>Towards white-hot (above 0) or a dying dark red (below 0).</summary>
    private static TemplateControl Heat()
        => Shift("heat", "Heat", -1, 1, -1, 1, 0.01, 2, string.Empty, true, static (s, v) => ParticleQuick.WithColors(s, c => ParticleQuick.Heat(c, v)));

    /// <summary>Turns the hue of every colour: blue fire, green magic.</summary>
    private static TemplateControl Hue()
        => Shift("hue", "Colour Shift", -180, 180, -180, 180, 1, 0, "\u00B0", true, static (s, v) => ParticleQuick.WithColors(s, c => ParticleQuick.ShiftHue(c, v)));

    private static int Warm(int rgb, double warmth)
    {
        double r = (rgb >> 16) & 0xFF, g = (rgb >> 8) & 0xFF, b = rgb & 0xFF;
        if (warmth >= 0)
            return ParticleQuick.Pack(r + ((255 - r) * warmth * 0.25), g * (1.0 - (0.12 * warmth)), b * (1.0 - (0.45 * warmth)));

        double cold = -warmth;
        return ParticleQuick.Pack(r * (1.0 - (0.30 * cold)), g * (1.0 - (0.08 * cold)), b + ((255 - b) * cold * 0.20));
    }
}
