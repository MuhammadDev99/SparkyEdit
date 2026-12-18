namespace SparkyEdit.TimelinePanel.Features;

using Avalonia;
using Avalonia.Media;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Helpers;

// 24x24 icon grids drawn through IconDrawAction (see Helpers/Icons.cs).

public static class LockIcon
{
    private static readonly Geometry ShackleLocked = StreamGeometry.Parse("M 8 11 V 7 A 4 4 0 0 1 16 7 V 11");
    private static readonly Geometry ShackleUnlocked = StreamGeometry.Parse("M 8 11 V 4.5 A 4 4 0 0 1 16 4.5 V 5.5");
    private static readonly Geometry Body = StreamGeometry.Parse("F1 M 7 11 H 17 A 2 2 0 0 1 19 13 V 19 A 2 2 0 0 1 17 21 H 7 A 2 2 0 0 1 5 19 V 13 A 2 2 0 0 1 7 11 Z M 12 13.7 A 1.3 1.3 0 0 1 13.0 15.5 L 12.4 18 H 11.6 L 11.0 15.5 A 1.3 1.3 0 0 1 12 13.7 Z");

    public static void Locked(DrawingContext ctx, IBrush c)
    {
        ctx.DrawGeometry(null, new Pen(c, 2.5, lineCap: PenLineCap.Round), ShackleLocked);
        ctx.DrawGeometry(c, null, Body);
    }

    public static void Unlocked(DrawingContext ctx, IBrush c)
    {
        ctx.DrawGeometry(null, new Pen(c, 2.5, lineCap: PenLineCap.Round), ShackleUnlocked);
        ctx.DrawGeometry(c, null, Body);
    }
}

/// <summary>Sync lock: two clips joined by a bar.</summary>
public static class BarsIcon
{
    private static readonly Geometry Path = StreamGeometry.Parse("M 4 4.5 H 10 A 1 1 0 0 1 11 5.5 V 8.5 A 1 1 0 0 1 10 9.5 H 4 A 1 1 0 0 1 3 8.5 V 5.5 A 1 1 0 0 1 4 4.5 Z M 4 14.5 H 10 A 1 1 0 0 1 11 15.5 V 18.5 A 1 1 0 0 1 10 19.5 H 4 A 1 1 0 0 1 3 18.5 V 15.5 A 1 1 0 0 1 4 14.5 Z M 11 7 H 15 V 17 H 11 M 16 9.5 H 20 A 1 1 0 0 1 21 10.5 V 13.5 A 1 1 0 0 1 20 14.5 H 16 A 1 1 0 0 1 15 13.5 V 10.5 A 1 1 0 0 1 16 9.5 Z");

    public static void Enabled(DrawingContext ctx, IBrush c) =>
        ctx.DrawGeometry(null, new Pen(c, 2, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), Path);

    public static void Disabled(DrawingContext ctx, IBrush c)
    {
        Enabled(ctx, c);
        IconUtils.DrawSlash(ctx, c);
    }
}

/// <summary>
/// Track enable switch: a filled dot when the track is on, a hollow ring when it is off ("lit" vs "unlit").
/// Deliberately neither an eye nor a speaker - a unified track holds video and audio.
/// </summary>
public static class EnabledIcon
{
    private static readonly Point Center = new(12, 12);

    public static void On(DrawingContext ctx, IBrush c) =>
        ctx.DrawEllipse(c, null, Center, 8, 8);

    public static void Off(DrawingContext ctx, IBrush c) =>
        ctx.DrawEllipse(null, new Pen(c, 2), Center, 7, 7);
}

/// <summary>Horseshoe magnet (snapping toggle).</summary>
public static class MagnetIcon
{
    private static readonly Geometry U = StreamGeometry.Parse("M 6 3 V 11 A 6 6 0 0 0 18 11 V 3");

    public static void Draw(DrawingContext ctx, IBrush c)
    {
        ctx.DrawGeometry(null, new Pen(c, 4, lineCap: PenLineCap.Flat), U);

        // Pole-tip gaps (same background as the corner they sit on) turn the U into a magnet
        var gap = new Pen(ThemeColors.Neutral[3], 1.5);
        ctx.DrawLine(gap, new Point(3, 7), new Point(9, 7));
        ctx.DrawLine(gap, new Point(15, 7), new Point(21, 7));
    }
}
