namespace SparkyEdit.Features;

using Avalonia;
using Avalonia.Media;
using System;

/// <summary>
/// Stroke icons for the Sketchfab window, drawn on the same 24x24 grid as the asset panel's <c>AssetIcons</c> so they can be shown through
/// <c>IconView</c>. Every member matches <c>IconDrawAction</c>.
/// </summary>
internal static class SketchfabIcons
{
    private static Pen P(IBrush c, double w = 1.9) => new(c, w, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
    private static void L(DrawingContext g, Pen p, double x1, double y1, double x2, double y2) => g.DrawLine(p, new Point(x1, y1), new Point(x2, y2));

    private static readonly Geometry FolderShape = StreamGeometry.Parse("M 3.5 7.5 C 3.5 6.4 4.4 5.5 5.5 5.5 H 9.5 L 11.5 7.5 H 18.5 C 19.6 7.5 20.5 8.4 20.5 9.5 V 17.5 C 20.5 18.6 19.6 19.5 18.5 19.5 H 5.5 C 4.4 19.5 3.5 18.6 3.5 17.5 Z");
    private static readonly Geometry HeartShape = StreamGeometry.Parse("M 12 20 C 5 15 3.5 11.5 3.5 8.8 C 3.5 6.4 5.3 4.8 7.5 4.8 C 9.4 4.8 11 5.8 12 7.6 C 13 5.8 14.6 4.8 16.5 4.8 C 18.7 4.8 20.5 6.4 20.5 8.8 C 20.5 11.5 19 15 12 20 Z");
    private static readonly Geometry EyeShape = StreamGeometry.Parse("M 2.5 12 C 5 7.5 8.5 5.5 12 5.5 C 15.5 5.5 19 7.5 21.5 12 C 19 16.5 15.5 18.5 12 18.5 C 8.5 18.5 5 16.5 2.5 12 Z");
    private static readonly Geometry CubeShape = StreamGeometry.Parse("M 12 2.5 L 20.5 7.5 L 20.5 16.5 L 12 21.5 L 3.5 16.5 L 3.5 7.5 Z");
    private static readonly Geometry RetryArc = StreamGeometry.Parse("M 19 12 A 7 7 0 1 1 15.5 5.9");
    private static readonly Geometry RetryHead = StreamGeometry.Parse("M 15.5 2 L 15.5 6 L 19.5 6");
    private static readonly Geometry TrashHandle = StreamGeometry.Parse("M 9.5 7 V 4.8 H 14.5 V 7");
    private static readonly Geometry TrashBody = StreamGeometry.Parse("M 6.5 7 L 7.5 19.5 H 16.5 L 17.5 7");
    private static readonly Geometry LinkBox = StreamGeometry.Parse("M 10 5.5 H 6.5 C 5.4 5.5 4.5 6.4 4.5 7.5 V 17.5 C 4.5 18.6 5.4 19.5 6.5 19.5 H 16.5 C 17.6 19.5 18.5 18.6 18.5 17.5 V 14");
    private static readonly Geometry LinkHead = StreamGeometry.Parse("M 14 4.5 H 19.5 V 10");

    public static void Search(DrawingContext g, IBrush c)
    {
        Pen p = P(c, 2.1);
        g.DrawEllipse(null, p, new Point(10.5, 10.5), 6, 6);
        L(g, p, 15, 15, 20, 20);
    }

    public static void Download(DrawingContext g, IBrush c)
    {
        Pen p = P(c, 2.1);
        L(g, p, 12, 4, 12, 15);
        L(g, p, 7.5, 10.5, 12, 15);
        L(g, p, 16.5, 10.5, 12, 15);
        g.DrawGeometry(null, p, StreamGeometry.Parse("M 4.5 15.5 V 19.5 H 19.5 V 15.5"));
    }

    public static void Cancel(DrawingContext g, IBrush c)
    {
        Pen p = P(c, 2.2);
        L(g, p, 6, 6, 18, 18);
        L(g, p, 18, 6, 6, 18);
    }

    public static void Plus(DrawingContext g, IBrush c)
    {
        Pen p = P(c, 2.3);
        L(g, p, 12, 5, 12, 19);
        L(g, p, 5, 12, 19, 12);
    }

    public static void Check(DrawingContext g, IBrush c)
    {
        Pen p = P(c, 2.3);
        L(g, p, 5, 12.5, 10, 17.5);
        L(g, p, 10, 17.5, 19, 7);
    }

    public static void Retry(DrawingContext g, IBrush c)
    {
        Pen p = P(c, 2);
        g.DrawGeometry(null, p, RetryArc);
        g.DrawGeometry(null, p, RetryHead);
    }

    public static void Folder(DrawingContext g, IBrush c) => g.DrawGeometry(null, P(c, 1.9), FolderShape);

    public static void Trash(DrawingContext g, IBrush c)
    {
        Pen p = P(c, 1.9);
        L(g, p, 4.5, 7, 19.5, 7);
        g.DrawGeometry(null, p, TrashHandle);
        g.DrawGeometry(null, p, TrashBody);
        L(g, p, 10.5, 11, 10.5, 16);
        L(g, p, 13.5, 11, 13.5, 16);
    }

    public static void Heart(DrawingContext g, IBrush c) => g.DrawGeometry(null, P(c, 2), HeartShape);

    public static void Eye(DrawingContext g, IBrush c)
    {
        Pen p = P(c, 2);
        g.DrawGeometry(null, p, EyeShape);
        g.DrawEllipse(null, p, new Point(12, 12), 3, 3);
    }

    /// <summary>A cube: stands for the face count.</summary>
    public static void Cube(DrawingContext g, IBrush c)
    {
        Pen p = P(c, 1.9);
        g.DrawGeometry(null, p, CubeShape);
        L(g, p, 12, 12, 12, 21.5);
        L(g, p, 12, 12, 3.5, 7.5);
        L(g, p, 12, 12, 20.5, 7.5);
    }

    public static void Gear(DrawingContext g, IBrush c)
    {
        Pen p = P(c, 1.9);
        g.DrawEllipse(null, p, new Point(12, 12), 3, 3);
        g.DrawEllipse(null, p, new Point(12, 12), 6.3, 6.3);
        for (int i = 0; i < 8; i++)
        {
            double a = i * Math.PI / 4;
            L(g, p, 12 + Math.Cos(a) * 7.9, 12 + Math.Sin(a) * 7.9, 12 + Math.Cos(a) * 10, 12 + Math.Sin(a) * 10);
        }
    }

    public static void Key(DrawingContext g, IBrush c)
    {
        Pen p = P(c, 2);
        g.DrawEllipse(null, p, new Point(8, 15.5), 4.2, 4.2);
        L(g, p, 11.2, 12.4, 20, 3.8);
        L(g, p, 16.5, 7.3, 19.2, 10);
    }

    /// <summary>Opens on sketchfab.com.</summary>
    public static void ExternalLink(DrawingContext g, IBrush c)
    {
        Pen p = P(c, 2);
        g.DrawGeometry(null, p, LinkBox);
        g.DrawGeometry(null, p, LinkHead);
        L(g, p, 19.5, 4.5, 11.5, 12.5);
    }

    /// <summary>The "Browse" tab: a globe.</summary>
    public static void Globe(DrawingContext g, IBrush c)
    {
        Pen p = P(c, 1.8);
        g.DrawEllipse(null, p, new Point(12, 12), 8.5, 8.5);
        L(g, p, 3.5, 12, 20.5, 12);
        g.DrawEllipse(null, p, new Point(12, 12), 3.8, 8.5);
    }

    // ---- view styles ----

    /// <summary>Large cards: two big tiles.</summary>
    public static void ViewLarge(DrawingContext g, IBrush c)
    {
        Pen p = P(c, 1.8);
        g.DrawRectangle(null, p, new Rect(3.5, 4, 7.5, 16), 1.8, 1.8);
        g.DrawRectangle(null, p, new Rect(13, 4, 7.5, 16), 1.8, 1.8);
    }

    /// <summary>Compact grid: nine small tiles.</summary>
    public static void ViewCompact(DrawingContext g, IBrush c)
    {
        Pen p = P(c, 1.6);
        foreach (double y in new[] { 3.5, 10, 16.5 })
            foreach (double x in new[] { 3.5, 10, 16.5 })
                g.DrawRectangle(null, p, new Rect(x, y, 4, 4), 1, 1);
    }

    /// <summary>List: a thumbnail and a line of text per row.</summary>
    public static void ViewList(DrawingContext g, IBrush c)
    {
        Pen p = P(c, 1.8);
        foreach (double y in new[] { 5.5, 12, 18.5 })
        {
            g.DrawRectangle(null, p, new Rect(3.5, y - 2, 4.5, 4), 1, 1);
            L(g, p, 11.5, y, 20.5, y);
        }
    }
}
