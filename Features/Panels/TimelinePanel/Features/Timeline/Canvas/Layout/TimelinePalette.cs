namespace SparkyEdit.TimelinePanel.Features;

using SparkyEdit.Themes;
using System.Numerics;

/// <summary>
/// The colours of the timeline's own surfaces (lanes, ruler, dividers, work area), as the GPU wants them (plain RGBA 0..1).
/// The timeline is drawn by <c>TrackLane.frag</c> in a native window, so it cannot use Avalonia brushes: this is where it follows
/// <see cref="ThemeColors.IsLight"/>. The dark values are the original, unchanged ones. Clip colours are not here: they come from the
/// clip's label colour and look the same in both themes.
/// </summary>
public static class TimelinePalette
{
    private static bool Light => ThemeColors.IsLight;

    /// <summary>Behind everything (the swap chain clear colour).</summary>
    public static Vector4 Clear => Light ? new(0.900f, 0.900f, 0.910f, 1f) : new(0.070f, 0.070f, 0.090f, 1f);

    /// <summary>Even / odd track number: the zebra stripes of the lanes.</summary>
    public static Vector4 LaneEven => Light ? new(0.945f, 0.945f, 0.953f, 1f) : new(0.082f, 0.082f, 0.098f, 1f);
    public static Vector4 LaneOdd => Light ? new(0.918f, 0.918f, 0.929f, 1f) : new(0.068f, 0.068f, 0.084f, 1f);

    /// <summary>
    /// Lane item's HeaderColor: alpha 0 = dark theme (the shader keeps its original dark look for locked / disabled lanes);
    /// alpha 1 = light theme, rgb = what a locked lane is mixed towards.
    /// </summary>
    public static Vector4 LaneShading => Light ? new(0.800f, 0.800f, 0.820f, 1f) : Vector4.Zero;

    /// <summary>The line under every lane.</summary>
    public static Vector4 LaneDivider => Light ? new(0.780f, 0.780f, 0.800f, 1f) : new(0.180f, 0.180f, 0.220f, 1f);

    public static Vector4 RulerBack => Light ? new(0.965f, 0.965f, 0.972f, 1f) : new(0.102f, 0.102f, 0.125f, 1f);
    public static Vector4 RulerDivider => Light ? new(0.800f, 0.800f, 0.820f, 1f) : new(0.176f, 0.176f, 0.216f, 1f);
    public static Vector4 RulerMajorTick => Light ? new(0.450f, 0.450f, 0.500f, 1f) : new(0.392f, 0.392f, 0.471f, 1f);
    public static Vector4 RulerMinorTick => Light ? new(0.680f, 0.680f, 0.720f, 1f) : new(0.235f, 0.235f, 0.294f, 1f);
    public static Vector4 RulerLabel => Light ? new(0.280f, 0.280f, 0.320f, 1f) : new(0.627f, 0.627f, 0.706f, 1f);

    /// <summary>The white wash over the gap the mouse is on (a black wash on a light lane, where white would not show).</summary>
    public static Vector4 GapHover => Light ? new(0f, 0f, 0f, 0.10f) : new(1f, 1f, 1f, 0.16f);

    /// <summary>The In / Out work area: soft blue-white on the dark ruler, a stronger blue on the light one. Distinct from the cyan playhead and the amber snap guides.</summary>
    public static Vector4 WorkArea => Light ? new(0.25f, 0.42f, 0.80f, 1f) : new(0.78f, 0.84f, 0.98f, 1f);
}
