namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// LEGACY. One "quick control": the friendly sliders that used to sit at the top of the Particles effect (Size, Flame Height, Flicker, Fall Speed ...). They are replaced by the template sections of the Effect Controls
/// (see <see cref="ParticleTemplateSections"/>: Fire Controls, Cloud Controls, Rain Controls ...). The parameters stay in the project file format (hidden), so a project that used one still looks the same;
/// the helpers below are also what the template sections borrow their colour and amount maths from.
/// </summary>
/// <param name="Key">The name a <c>.spparticle</c> file uses in its <c>"controls"</c> list.</param>
/// <param name="Label">What the slider is called.</param>
/// <param name="Default">The value that changes nothing (1 for a multiplier, 0 for a shift).</param>
/// <param name="Animatable">False for the controls that change how many particles there are or how long they live (changing them mid clip would make the whole plume jump).</param>
/// <param name="Apply">Puts the slider's value on the settings.</param>
public sealed record ParticleQuickControl(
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
    Func<ParticleSettings, double, ParticleSettings> Apply)
{
    /// <summary>The key of the parameter in the Particles effect (part of the file format: never rename).</summary>
    public string ParamKey => "q_" + Key;
}

/// <summary>
/// The old quick controls and what each one does to the particles (legacy). New sliders belong in <see cref="ParticleTemplateSections"/>, one list per family of templates.
/// </summary>
public static class ParticleQuick
{
    /// <summary>The key of the (hidden) parameter that remembers which template a clip was made from; it decides which template section (Fire Controls, Cloud Controls ...) the clip shows.</summary>
    public const string TemplateParamKey = "template";

    private const string Times = "x";

    private static ParticleQuickControl Mult(string key, string label, double min, double max, double softMax, bool animatable, Func<ParticleSettings, double, ParticleSettings> apply)
        => new(key, label, 1.0, min, max, min, softMax, 0.01, 2, Times, animatable, apply);

    /// <summary>Every quick control there is, in the order of this list (a template's own order decides how they are shown).</summary>
    public static readonly IReadOnlyList<ParticleQuickControl> All =
    [
        // ---- size and amount
        Mult("size", "Size", 0.1, 8, 3, true, static (s, v) => s with { Scale = Math.Clamp(s.Scale * v, 0.05, 20) }),
        Mult("flake", "Flake Size", 0.2, 5, 3, true, static (s, v) => WithParticleSize(s, v)),
        Mult("drop", "Drop Size", 0.2, 5, 3, true, static (s, v) => WithParticleSize(s, v)),
        Mult("amount", "Amount", 0.02, 8, 3, false, static (s, v) => WithAmount(s, v)),
        Mult("intensity", "Intensity", 0.05, 6, 2.5, false, static (s, v) => WithAmount(s, v) with { Opacity = Math.Clamp(s.Opacity * Math.Sqrt(v), 0, 1) }),
        Mult("debris", "Debris Amount", 0.05, 6, 3, false, static (s, v) => WithAmount(s, v)),

        // ---- reach and time
        Mult("height", "Flame Height", 0.2, 4, 2.5, false, static (s, v) => s with { Lifetime = Math.Clamp(s.Lifetime * v, 0.1, 30) }),
        Mult("plume", "Plume Height", 0.2, 4, 2.5, false, static (s, v) => s with { Lifetime = Math.Clamp(s.Lifetime * v, 0.1, 30) }),
        Mult("linger", "Lingering", 0.2, 4, 2.5, false, static (s, v) => s with { Lifetime = Math.Clamp(s.Lifetime * v, 0.1, 30) }),

        // ---- motion
        Mult("speed", "Speed", 0, 4, 3, true, static (s, v) => s with { Speed = Math.Clamp(s.Speed * v, 0, 3) }),
        Mult("power", "Power", 0.05, 4, 2.5, true, static (s, v) => s with { Speed = Math.Clamp(s.Speed * v, 0, 3) }),
        Mult("fall", "Fall Speed", 0.05, 4, 2.5, true, static (s, v) => s with { Speed = Math.Clamp(s.Speed * v, 0, 3), Buoyancy = Math.Clamp(s.Buoyancy * v, -2, 2) }),
        new("wind", "Wind", 0.0, -2, 2, -0.5, 0.5, 0.005, 3, string.Empty, true, static (s, v) => s with { Wind = Math.Clamp(s.Wind + v, -2, 2) }),
        Mult("flicker", "Flicker", 0, 4, 3, true, static (s, v) => s with { Turbulence = Math.Clamp(s.Turbulence * v, 0, 1), TurbulenceSpeed = Math.Clamp(s.TurbulenceSpeed * v, 0, 5) }),
        Mult("swirl", "Swirl", 0, 4, 3, true, static (s, v) => s with { Turbulence = Math.Clamp(s.Turbulence * v, 0, 1) }),
        Mult("spread", "Spread", 0, 4, 3, true, static (s, v) => s with { Spread = Math.Clamp(s.Spread * v, 0, 360) }),
        Mult("streak", "Streak Length", 0, 4, 3, true, static (s, v) => s with { Stretch = Math.Clamp(s.Stretch * v, 0, 30) }),

        // ---- look
        Mult("brightness", "Brightness", 0, 3, 2, true, static (s, v) => s with { Opacity = Math.Clamp(s.Opacity * v, 0, 1) }),
        Mult("thickness", "Thickness", 0, 3, 2, true, static (s, v) => s with { Opacity = Math.Clamp(s.Opacity * v, 0, 1) }),
        Mult("lightness", "Lightness", 0, 2.5, 2, true, static (s, v) => WithColors(s, c => Brighten(c, v))),
        new("hue", "Colour Shift", 0.0, -180, 180, -180, 180, 1, 0, "\u00B0", true, static (s, v) => WithColors(s, c => ShiftHue(c, v))),
        new("heat", "Heat", 0.0, -1, 1, -1, 1, 0.01, 2, string.Empty, true, static (s, v) => WithColors(s, c => Heat(c, v))),
    ];

    private static readonly Dictionary<string, ParticleQuickControl> ByKey = All.ToDictionary(static c => c.Key, StringComparer.OrdinalIgnoreCase);

    /// <summary>A control by the name a template file uses; null for a name nobody knows.</summary>
    public static ParticleQuickControl? Find(string? key) => key != null && ByKey.TryGetValue(key, out ParticleQuickControl? c) ? c : null;

    /// <summary>
    /// Which template a preset is, as the number stored in a clip (a stable hash of its id: 1 .. 16777215, 0 = none). A number, because the Particles effect only holds numbers; stable, so a clip finds its template again
    /// after the library was reloaded or a file was added.
    /// </summary>
    public static int TemplateId(string? presetId)
    {
        if (string.IsNullOrWhiteSpace(presetId))
            return 0;
        uint hash = 2166136261;
        foreach (char ch in presetId.Trim().ToLowerInvariant())
            hash = unchecked((hash ^ (uint)ch) * 16777619);
        int id = (int)(hash & 0xFFFFFF);
        return id == 0 ? 1 : id;
    }

    /// <summary>The settings with every one of <paramref name="controls"/> applied (<paramref name="value"/> reads a control's value). A control left at its default changes nothing.</summary>
    public static ParticleSettings Apply(ParticleSettings s, Func<ParticleQuickControl, double> value, IEnumerable<ParticleQuickControl> controls)
    {
        foreach (ParticleQuickControl c in controls)
        {
            double v = value(c);
            if (!double.IsFinite(v) || Math.Abs(v - c.Default) < 1e-9)
                continue;
            s = c.Apply(s, v);
        }
        return s;
    }

    // ------------------------------------------------------------------ what the controls do

    internal static ParticleSettings WithAmount(ParticleSettings s, double v) => s with
    {
        Rate = Math.Clamp(s.Rate * v, 0.1, 20000),
        MaxParticles = (int)Math.Clamp(Math.Ceiling(s.MaxParticles * Math.Max(v, 1.0)), 10, 100000),
        BurstCount = (int)Math.Clamp(Math.Round(s.BurstCount * v), 0, 3000),
        Density = Math.Clamp(s.Density * v, 0, 5000),
    };

    /// <summary>The size of the particles only (Size also makes them move faster, like a bigger version of the whole effect).</summary>
    internal static ParticleSettings WithParticleSize(ParticleSettings s, double v) => s with
    {
        SizeStart = Math.Clamp(s.SizeStart * v, 0.005, 2),
        SizeEnd = Math.Clamp(s.SizeEnd * v, 0.005, 2),
    };

    internal static ParticleSettings WithColors(ParticleSettings s, Func<int, int> map) => s with
    {
        ColorStart = map(s.ColorStart),
        ColorMid = map(s.ColorMid),
        ColorEnd = map(s.ColorEnd),
    };

    internal static int Pack(double r, double g, double b)
        => (Channel(r) << 16) | (Channel(g) << 8) | Channel(b);

    internal static int Channel(double v) => (int)Math.Clamp(Math.Round(v), 0, 255);

    internal static int Brighten(int rgb, double k)
        => Pack(((rgb >> 16) & 0xFF) * k, ((rgb >> 8) & 0xFF) * k, (rgb & 0xFF) * k);

    /// <summary>Hotter (above 0) pulls the colours towards white, cooler (below 0) towards a deep dark red: fire at its hottest and fire dying down.</summary>
    internal static int Heat(int rgb, double heat)
    {
        double r = (rgb >> 16) & 0xFF, g = (rgb >> 8) & 0xFF, b = rgb & 0xFF;
        if (heat >= 0)
        {
            double t = heat * 0.6;
            return Pack(r + ((255 - r) * t), g + ((255 - g) * t), b + ((255 - b) * t));
        }

        double k = 1.0 + (heat * 0.55);
        double red = 1.0 + (-heat * 0.15);
        return Pack(r * k * red, g * k * (1.0 + (heat * 0.35)), b * k * (1.0 + (heat * 0.5)));
    }

    /// <summary>Turns the hue of a colour by <paramref name="degrees"/> (its brightness and saturation stay).</summary>
    internal static int ShiftHue(int rgb, double degrees)
    {
        double r = ((rgb >> 16) & 0xFF) / 255.0, g = ((rgb >> 8) & 0xFF) / 255.0, b = (rgb & 0xFF) / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min;
        if (d < 1e-9)
            return rgb;   // a grey has no hue

        double h = max == r ? ((g - b) / d) % 6.0 : max == g ? ((b - r) / d) + 2.0 : ((r - g) / d) + 4.0;
        h = (((h * 60.0) + degrees) % 360.0 + 360.0) % 360.0;
        double s = d / max, v = max;

        double c = v * s, x = c * (1.0 - Math.Abs(((h / 60.0) % 2.0) - 1.0)), m = v - c;
        (double rr, double gg, double bb) = (int)(h / 60.0) switch
        {
            0 => (c, x, 0.0),
            1 => (x, c, 0.0),
            2 => (0.0, c, x),
            3 => (0.0, x, c),
            4 => (x, 0.0, c),
            _ => (c, 0.0, x),
        };
        return Pack((rr + m) * 255.0, (gg + m) * 255.0, (bb + m) * 255.0);
    }
}
