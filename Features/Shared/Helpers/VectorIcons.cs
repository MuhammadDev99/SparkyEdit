namespace SparkyEdit.Helpers;

using Avalonia;
using Avalonia.Media;

/// <summary>
/// Small icons drawn with strokes (no font glyphs), shared by the icon buttons and the context menu. Every method draws around the
/// centre point <c>c</c> inside roughly a 12 x 12 box.
/// </summary>
public static class VectorIcons
{
    /// <summary>A trash bin: handle, lid, tapered body and two ribs.</summary>
    public static void DrawTrash(DrawingContext context, Point c, IBrush brush, double thickness = 1.3)
    {
        var pen = new Pen(brush, thickness, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);

        context.DrawLine(pen, new Point(c.X - 5, c.Y - 3.4), new Point(c.X + 5, c.Y - 3.4)); // lid
        context.DrawGeometry(null, pen, Lines(false, new Point(c.X - 1.8, c.Y - 3.4), new Point(c.X - 1.8, c.Y - 5.3), new Point(c.X + 1.8, c.Y - 5.3), new Point(c.X + 1.8, c.Y - 3.4))); // handle
        context.DrawGeometry(null, pen, Lines(false, new Point(c.X - 3.6, c.Y - 1.9), new Point(c.X - 3.1, c.Y + 5), new Point(c.X + 3.1, c.Y + 5), new Point(c.X + 3.6, c.Y - 1.9))); // body

        var rib = new Pen(brush, thickness * 0.85, lineCap: PenLineCap.Round);
        context.DrawLine(rib, new Point(c.X - 1.3, c.Y - 0.3), new Point(c.X - 1.3, c.Y + 3.3));
        context.DrawLine(rib, new Point(c.X + 1.3, c.Y - 0.3), new Point(c.X + 1.3, c.Y + 3.3));
    }

    /// <summary>A keyframe diamond (Linear).</summary>
    public static void DrawDiamond(DrawingContext context, Point c, double r, IBrush? fill, IBrush? stroke, double thickness = 1.2) =>
        context.DrawGeometry(fill, stroke == null ? null : new Pen(stroke, thickness, lineJoin: PenLineJoin.Round), Lines(true, new Point(c.X, c.Y - r), new Point(c.X + r, c.Y), new Point(c.X, c.Y + r), new Point(c.X - r, c.Y)));

    /// <summary>A keyframe square (Hold).</summary>
    public static void DrawSquare(DrawingContext context, Point c, double r, IBrush? fill, IBrush? stroke, double thickness = 1.2)
    {
        double s = r * 0.82;
        context.DrawRectangle(fill, stroke == null ? null : new Pen(stroke, thickness), new Rect(c.X - s, c.Y - s, s * 2, s * 2), 1.5, 1.5);
    }

    /// <summary>One keyframe lane: a line with a key at each end (the keys of one parameter).</summary>
    public static void DrawTrack(DrawingContext context, Point c, IBrush brush, double thickness = 1.2)
    {
        var pen = new Pen(brush, thickness, lineCap: PenLineCap.Round);
        context.DrawLine(pen, new Point(c.X - 4, c.Y), new Point(c.X + 4, c.Y));
        DrawDiamond(context, new Point(c.X - 4, c.Y), 2.3, brush, null);
        DrawDiamond(context, new Point(c.X + 4, c.Y), 2.3, brush, null);
    }

    /// <summary>A speed curve: an S-shaped progress line from a key at the bottom left to a key at the top right.</summary>
    public static void DrawSpeedCurve(DrawingContext context, Point c, IBrush brush, double thickness = 1.3)
    {
        var pen = new Pen(brush, thickness, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        var curve = new StreamGeometry();
        using (StreamGeometryContext g = curve.Open())
        {
            g.BeginFigure(new Point(c.X - 4.5, c.Y + 4.5), false);
            g.CubicBezierTo(new Point(c.X + 0.5, c.Y + 4.5), new Point(c.X - 0.5, c.Y - 4.5), new Point(c.X + 4.5, c.Y - 4.5));
            g.EndFigure(false);
        }
        context.DrawGeometry(null, pen, curve);
        DrawDiamond(context, new Point(c.X - 4.5, c.Y + 4.5), 2.1, brush, null);
        DrawDiamond(context, new Point(c.X + 4.5, c.Y - 4.5), 2.1, brush, null);
    }

    /// <summary>Several lanes stacked (everything of one effect).</summary>
    public static void DrawLanes(DrawingContext context, Point c, IBrush brush, double thickness = 1.2)
    {
        var pen = new Pen(brush, thickness, lineCap: PenLineCap.Round);
        context.DrawLine(pen, new Point(c.X - 5, c.Y - 4), new Point(c.X + 2, c.Y - 4));
        context.DrawLine(pen, new Point(c.X - 2, c.Y), new Point(c.X + 5, c.Y));
        context.DrawLine(pen, new Point(c.X - 5, c.Y + 4), new Point(c.X + 3, c.Y + 4));
        DrawDiamond(context, new Point(c.X + 4, c.Y - 4), 1.7, brush, null);
        DrawDiamond(context, new Point(c.X - 4, c.Y), 1.7, brush, null);
        DrawDiamond(context, new Point(c.X + 4.8, c.Y + 4), 1.7, brush, null);
    }

    public static StreamGeometry Lines(bool closed, params Point[] points)
    {
        var geometry = new StreamGeometry();
        using (StreamGeometryContext g = geometry.Open())
        {
            g.BeginFigure(points[0], closed);
            for (int i = 1; i < points.Length; i++)
                g.LineTo(points[i]);
            g.EndFigure(closed);
        }
        return geometry;
    }
}
