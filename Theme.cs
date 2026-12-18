using Avalonia.Media;
using SparkyEdit.TimelinePanel.Core;
using System;

namespace SparkyEdit.Themes;

/// <summary>
/// A 16-shade tonal ramp designed for UI depth, borders, and states.
/// Index 0 is the deepest shadow; Index 15 is the brightest highlight.
/// </summary>
public sealed class ColorRamp
{
    public const int Degrees = 16;
    private readonly SolidColorBrush[] _brushes = new SolidColorBrush[Degrees];

    /// <summary>The dark theme's 16 hex values this ramp was created with (null for a ramp generated from one base colour). The light theme is derived from these.</summary>
    public string[]? DarkHexes { get; }

    public ColorRamp(string[] defaultHexes)
    {
        if (defaultHexes.Length != Degrees)
            throw new ArgumentException($"A color ramp requires exactly {Degrees} shades.", nameof(defaultHexes));

        DarkHexes = (string[])defaultHexes.Clone();

        for (int i = 0; i < Degrees; i++)
        {
            _brushes[i] = new SolidColorBrush(Color.Parse(defaultHexes[i]));
        }
    }

    /// <summary>
    /// Generates a 16-shade ramp directly from a single base color.
    /// </summary>
    public ColorRamp(Color baseColor)
    {
        for (int i = 0; i < Degrees; i++)
        {
            _brushes[i] = new SolidColorBrush(baseColor);
        }
        GenerateFromBase(baseColor);
    }

    /// <summary>
    /// Safely gets the brush at the specified degree (clamped from 0 to 15).
    /// </summary>
    public SolidColorBrush this[int degree] =>
        _brushes[Math.Clamp(degree, 0, Degrees - 1)];

    /// <summary>
    /// Updates all 16 shades from an array of hex colors.
    /// </summary>
    public void SetRamp(string[] hexes)
    {
        for (int i = 0; i < Degrees && i < hexes.Length; i++)
        {
            _brushes[i].Color = Color.Parse(hexes[i]);
        }
    }

    /// <summary>
    /// Generates and applies 16 shades dynamically around a base color.
    /// </summary>
    public void GenerateFromBase(Color baseColor)
    {
        RgbToHsl(baseColor, out double h, out double s, out _);

        for (int i = 0; i < Degrees; i++)
        {
            // Non-linear curve matching human eye perception (L: 4% to 96%)
            double l = 0.04 + (0.92 * Math.Pow(i / 15.0, 1.15));
            _brushes[i].Color = HslToRgb(h, Math.Min(s, 0.85), l);
        }
    }

    private static void RgbToHsl(Color color, out double h, out double s, out double l)
    {
        double r = color.R / 255.0, g = color.G / 255.0, b = color.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
        l = (max + min) / 2.0;

        if (Math.Abs(max - min) < 0.0001)
        {
            h = s = 0.0;
            return;
        }

        double d = max - min;
        s = l > 0.5 ? d / (2.0 - max - min) : d / (max + min);

        if (max == r) h = (g - b) / d + (g < b ? 6.0 : 0.0);
        else if (max == g) h = (b - r) / d + 2.0;
        else h = (r - g) / d + 4.0;
        h /= 6.0;
    }

    private static Color HslToRgb(double h, double s, double l)
    {
        double r, g, b;
        if (Math.Abs(s) < 0.0001)
        {
            r = g = b = l;
        }
        else
        {
            double q = l < 0.5 ? l * (1.0 + s) : l + s - (l * s);
            double p = (2.0 * l) - q;
            r = HueToRgb(p, q, h + (1.0 / 3.0));
            g = HueToRgb(p, q, h);
            b = HueToRgb(p, q, h - (1.0 / 3.0));
        }

        return Color.FromRgb((byte)(r * 255), (byte)(g * 255), (byte)(b * 255));
    }

    private static double HueToRgb(double p, double q, double t)
    {
        if (t < 0.0) t += 1.0;
        if (t > 1.0) t -= 1.0;
        if (t < 1.0 / 6.0) return p + ((q - p) * 6.0 * t);
        if (t < 1.0 / 2.0) return q;
        if (t < 2.0 / 3.0) return p + ((q - p) * ((2.0 / 3.0) - t) * 6.0);
        return p;
    }
}

/// <summary>
/// Pre-composed set of brushes for rendering a clip container.
/// </summary>
public readonly record struct ClipBrushSet(
    IBrush Background,
    IBrush Border,
    IBrush HeaderBar,
    IBrush Text);

public static class ThemeColors
{
    // ==========================================
    // 1. BASE STUDIO PALETTES (16 DEGREES)
    // ==========================================

    public static ColorRamp Neutral { get; } = new([
        "#0d0d0d", "#121212", "#181818", "#1e1e1e", "#242424", "#2c2c2c",
        "#353535", "#424242", "#545454", "#6e6e6e", "#8a8a8a", "#a8a8a8",
        "#c4c4c4", "#dedede", "#f0f0f0", "#ffffff"
    ]);

    public static ColorRamp Primary { get; } = new([
        "#081b29", "#0b263b", "#0f3450", "#144569", "#195786", "#1f6ba5",
        "#2681c7", "#3297e5", "#4ca3ff", "#6bb5ff", "#8bc5ff", "#a8d5ff",
        "#c5e4ff", "#dff0ff", "#eff7ff", "#ffffff"
    ]);

    public static ColorRamp Danger { get; } = new([
        "#200505", "#300808", "#450b0b", "#610f0f", "#801414", "#a31a1a",
        "#c92020", "#ef2e2e", "#f85151", "#fa7575", "#fc9797", "#fdbaba",
        "#fedada", "#feeeee", "#fff8f8", "#ffffff"
    ]);

    public static ColorRamp Warning { get; } = new([
        "#241703", "#362205", "#4c3008", "#69430c", "#8a5810", "#b07015",
        "#d68a1a", "#f59e0b", "#f7b23b", "#f9c466", "#fbd591", "#fde5bd",
        "#fef1db", "#fef8ed", "#fffdfa", "#ffffff"
    ]);

    public static ColorRamp Cyan { get; } = new([
        "#031c24", "#052936", "#083b4d", "#0c4f66", "#106685", "#1680a6",
        "#1c9dc9", "#38bdf8", "#5bcbf9", "#7ed7fb", "#a0e3fc", "#c2eefd",
        "#ddf6fe", "#edfaff", "#f7fdff", "#ffffff"
    ]);

    public static ColorRamp Success { get; } = new([
        "#041f0e", "#072e15", "#0b421e", "#0f5a29", "#147535", "#1a9443",
        "#22b352", "#22c55e", "#4ade80", "#6ee79b", "#93ecb5", "#b8f3cf",
        "#d6f8e3", "#eafcf1", "#f5fef8", "#ffffff"
    ]);

    // ==========================================
    // 1b. LIGHT / DARK SWITCH
    // ==========================================
    // Every control holds the brush objects of these ramps, and a brush's Color can be changed in place. So switching the theme
    // just rewrites the colours of the same brushes and everything that uses them repaints by itself. The meaning of an index stays:
    // Neutral[0..3] are surfaces, [4..8] raised surfaces / borders, [9..12] secondary text, [13..15] primary text.

    /// <summary>Light counterpart of <see cref="Neutral"/>: surfaces near white, text near black, same index = same role.</summary>
    private static readonly string[] LightNeutral = [
        "#ffffff", "#f6f6f6", "#efefef", "#e7e7e7", "#dedede", "#d3d3d3",
        "#c6c6c6", "#b4b4b4", "#9c9c9c", "#7e7e7e", "#626262", "#4d4d4d",
        "#3a3a3a", "#2a2a2a", "#1a1a1a", "#0d0d0d"
    ];

    /// <summary>True while the light theme is active.</summary>
    public static bool IsLight { get; private set; }

    /// <summary>Raised (UI thread) after <see cref="Apply"/> changed the colours. GPU canvases and anything that copied a colour listen to it.</summary>
    public static event Action? Changed;

    /// <summary>Text / icons on a bright accent fill (Cyan[8], Primary[8]...). The same dark colour in both themes, because the fills are bright in both.</summary>
    public static SolidColorBrush OnAccent { get; } = new SolidColorBrush(Color.Parse("#0d0d0d"));

    /// <summary>Text / icons on a strong red or blue fill (the record button...). White in both themes.</summary>
    public static SolidColorBrush OnStrong { get; } = new SolidColorBrush(Colors.White);

    /// <summary>
    /// Switches every ramp to the light or the dark colours (UI thread). Does nothing when the theme is already the requested one.
    /// Accent ramps: the middle shades (5..9, the fills with their hover / pressed shades) stay; the dark tints (0..4) and the pale
    /// text shades (10..15) trade places, so a "tinted background + readable text" pair stays readable on a light surface.
    /// </summary>
    public static void Apply(bool light)
    {
        if (light == IsLight)
            return;
        IsLight = light;

        Neutral.SetRamp(light ? LightNeutral : Neutral.DarkHexes!);
        foreach (ColorRamp accent in new[] { Primary, Danger, Warning, Cyan, Success })
        {
            string[] dark = accent.DarkHexes!;
            if (!light)
            {
                accent.SetRamp(dark);
                continue;
            }

            var mirrored = new string[ColorRamp.Degrees];
            for (int i = 0; i < ColorRamp.Degrees; i++)
                mirrored[i] = i is >= 5 and <= 9 ? dark[i] : dark[ColorRamp.Degrees - 1 - i];
            accent.SetRamp(mirrored);
        }

        Changed?.Invoke();
    }

    // ==========================================
    // 2. 16 LABEL COLOR RAMPS (TimelineCore.LabelColor)
    // ==========================================

    private static readonly ColorRamp[] _labels = new ColorRamp[16];

    static ThemeColors()
    {
        // Hex base seeds for each of the 16 LabelColor enum values
        string[] baseHues = [
            "#ef4444", // 0. Red
            "#f97316", // 1. Orange
            "#f59e0b", // 2. Amber
            "#eab308", // 3. Yellow
            "#84cc16", // 4. Lime
            "#22c55e", // 5. Green
            "#10b981", // 6. Emerald
            "#14b8a6", // 7. Teal
            "#06b6d4", // 8. Cyan
            "#0ea5e9", // 9. Sky
            "#3b82f6", // 10. Blue
            "#6366f1", // 11. Indigo
            "#8b5cf6", // 12. Purple
            "#d946ef", // 13. Magenta
            "#ec4899", // 14. Pink
            "#a16207"  // 15. Brown
        ];

        for (int i = 0; i < 16; i++)
        {
            _labels[i] = new ColorRamp(Color.Parse(baseHues[i]));
        }
    }

    /// <summary>
    /// Gets the full 16-shade ramp for any LabelColor.
    /// </summary>
    public static ColorRamp GetLabelRamp(LabelColor label) =>
        _labels[Math.Clamp((int)label, 0, 15)];

    /// <summary>
    /// Returns cohesive background, border, header, and text brushes for a clip.
    /// </summary>
    public static ClipBrushSet GetClipBrushes(LabelColor label, bool isSelected = false)
    {
        var ramp = GetLabelRamp(label);

        return new ClipBrushSet(
            Background: ramp[4],                                      // Muted base fill
            Border: isSelected ? Primary[9] : ramp[7],               // Accent if selected, else tinted edge
            HeaderBar: ramp[8],                                       // Slightly brighter top identity strip
            Text: ClipText                                            // Light text: clip fills stay dark-toned in both themes
        );
    }

    private static readonly IBrush ClipText = new SolidColorBrush(Color.Parse("#f0f0f0"));

    /// <summary>
    /// Returns the primary pin/flag brush for a marker.
    /// </summary>
    public static IBrush GetMarkerBrush(LabelColor label) => GetLabelRamp(label)[8];

    // ==========================================
    // 3. CLIP TYPE DEFAULTS (NLE Standard Colors)
    // ==========================================

    /// <summary>
    /// Maps each ClipType to standard NLE default LabelColors.
    /// </summary>
    public static LabelColor GetDefaultLabelColor(ClipType type) => type switch
    {
        ClipType.Video => LabelColor.Sky,
        ClipType.Audio => LabelColor.Green,
        ClipType.Image => LabelColor.Pink,
        ClipType.Text => LabelColor.Orange,
        ClipType.ThreeD => LabelColor.Purple,
        ClipType.Adjustment => LabelColor.Amber,
        ClipType.Sequence => LabelColor.Teal,
        ClipType.Project => LabelColor.Indigo,
        ClipType.Vector => LabelColor.Lime,
        ClipType.Particles => LabelColor.Emerald,
        _ => LabelColor.Blue
    };

    public static ClipBrushSet GetDefaultClipBrushes(ClipType type, bool isSelected = false) =>
        GetClipBrushes(GetDefaultLabelColor(type), isSelected);

    // ==========================================
    // 4. RUNTIME CHANGE API
    // ==========================================

    public static void SetPrimaryColor(Color newBaseColor) => Primary.GenerateFromBase(newBaseColor);

    public static void SetPrimaryColor(string hexCode) => SetPrimaryColor(Color.Parse(hexCode));
}