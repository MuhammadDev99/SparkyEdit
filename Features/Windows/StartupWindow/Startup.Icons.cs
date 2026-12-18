namespace SparkyEdit.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Helpers;
using System;

/// <summary>
/// Stroke icons for the startup and settings windows, on the same 24x24 grid as the timeline's and the asset panel's icons so they
/// are shown through <see cref="IconView"/>. Every drawing member matches <see cref="IconDrawAction"/>. A few shapes (plus, sort arrows,
/// warning) are reused from <see cref="SparkyEdit.AssetPanel.AssetIcons"/> instead of being drawn twice.
/// </summary>
internal static class StartupIcons
{
    private static Pen P(IBrush c, double w = 1.8) => new(c, w, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
    private static void L(DrawingContext g, Pen p, double x1, double y1, double x2, double y2) => g.DrawLine(p, new Point(x1, y1), new Point(x2, y2));

    private static readonly Geometry FolderShape = StreamGeometry.Parse(
        "M 3 7 L 3 18 Q 3 19.5 4.5 19.5 L 19.5 19.5 Q 21 19.5 21 18 L 21 9.5 Q 21 8 19.5 8 L 11 8 L 9 5.5 L 4.5 5.5 Q 3 5.5 3 7 Z");
    private static readonly Geometry FolderOpenShape = StreamGeometry.Parse(
        "M 3 18 L 3 6.5 Q 3 5.5 4.2 5.5 L 8.8 5.5 L 10.8 8 L 18 8 Q 19 8 19 9 L 19 11");
    private static readonly Geometry FolderOpenFront = StreamGeometry.Parse(
        "M 3 18 L 5.6 11.5 Q 5.9 11 6.5 11 L 21 11 Q 22 11 21.7 12 L 19.4 18 Q 19.1 19 18.2 19 L 4 19 Q 3 19 3 18 Z");
    private static readonly Geometry PinShape = StreamGeometry.Parse("M 8.5 3.5 H 15.5 L 14.8 9 L 18 13 H 6 L 9.2 9 Z");
    private static readonly Geometry PencilShape = StreamGeometry.Parse("M 4 20 L 5 15.5 L 16 4.5 L 19.5 8 L 8.5 19 Z");
    private static readonly Geometry SaveShape = StreamGeometry.Parse(
        "M 5 3.5 H 16.5 L 20.5 7.5 V 19 Q 20.5 20.5 19 20.5 H 5 Q 3.5 20.5 3.5 19 V 5 Q 3.5 3.5 5 3.5 Z");
    private static readonly Geometry PlayShape = StreamGeometry.Parse("M 10 9.3 L 15.2 12 L 10 14.7 Z");
    private static readonly Geometry ResumePlayShape = StreamGeometry.Parse("M 7.5 5.5 L 18.5 12 L 7.5 18.5 Z");
    private static readonly Geometry SparkleMainShape = StreamGeometry.Parse(
        "M 10 3 Q 10.8 10.2 18 11 Q 10.8 11.8 10 19 Q 9.2 11.8 2 11 Q 9.2 10.2 10 3 Z");
    private static readonly Geometry SparkleSmallShape = StreamGeometry.Parse(
        "M 19 14.5 Q 19.3 17.2 22 17.5 Q 19.3 17.8 19 20.5 Q 18.7 17.8 16 17.5 Q 18.7 17.2 19 14.5 Z");
    private static readonly Geometry DownloadTrayShape = StreamGeometry.Parse(
        "M 4 16 V 18.5 Q 4 20 5.5 20 H 18.5 Q 20 20 20 18.5 V 16");
    private static readonly Geometry RefreshTopShape = StreamGeometry.Parse("M 5 10 Q 7 4.5 13 4.5 Q 17 4.5 19 8");
    private static readonly Geometry RefreshBottomShape = StreamGeometry.Parse("M 19 14 Q 17 19.5 11 19.5 Q 7 19.5 5 16");
    private static readonly Geometry MicCradleShape = StreamGeometry.Parse("M 6.5 11.5 V 13 Q 6.5 17.5 12 17.5 Q 17.5 17.5 17.5 13 V 11.5");
    private static readonly Geometry LayersTopShape = StreamGeometry.Parse("M 12 3.5 L 20.5 8 L 12 12.5 L 3.5 8 Z");
    private static readonly Geometry LayersMidShape = StreamGeometry.Parse("M 3.5 12 L 12 16.5 L 20.5 12");
    private static readonly Geometry LayersBotShape = StreamGeometry.Parse("M 3.5 16 L 12 20.5 L 20.5 16");
    private static readonly Geometry MaskBodyShape = StreamGeometry.Parse("M 7.5 17.5 Q 8 14.2 12 14.2 Q 16 14.2 16.5 17.5");

    // ---- shapes ----

    public static void Folder(DrawingContext g, IBrush c) => g.DrawGeometry(null, P(c), FolderShape);

    public static void FolderOpen(DrawingContext g, IBrush c)
    {
        var p = P(c);
        g.DrawGeometry(null, p, FolderOpenShape);
        g.DrawGeometry(null, p, FolderOpenFront);
    }

    /// <summary>A film frame with a play triangle: "a project".</summary>
    public static void Project(DrawingContext g, IBrush c)
    {
        var p = P(c);
        g.DrawRectangle(null, p, new Rect(3, 5, 18, 14), 2.5, 2.5);
        g.DrawGeometry(c, p, PlayShape);
    }

    public static void Gear(DrawingContext g, IBrush c)
    {
        var p = P(c);
        g.DrawEllipse(null, p, new Point(12, 12), 3, 3);
        g.DrawEllipse(null, p, new Point(12, 12), 7, 7);
        for (int i = 0; i < 8; i++)
        {
            double a = i * Math.PI / 4;
            double cos = Math.Cos(a), sin = Math.Sin(a);
            L(g, P(c, 2.6), 12 + cos * 7.6, 12 + sin * 7.6, 12 + cos * 9.6, 12 + sin * 9.6);
        }
    }

    public static void Search(DrawingContext g, IBrush c)
    {
        var p = P(c, 2);
        g.DrawEllipse(null, p, new Point(10.5, 10.5), 6.5, 6.5);
        L(g, p, 15.5, 15.5, 20.5, 20.5);
    }

    public static void Pin(DrawingContext g, IBrush c)
    {
        var p = P(c);
        g.DrawGeometry(null, p, PinShape);
        L(g, p, 12, 13, 12, 20.5);
    }

    public static void PinFilled(DrawingContext g, IBrush c)
    {
        var p = P(c);
        g.DrawGeometry(c, p, PinShape);
        L(g, p, 12, 13, 12, 20.5);
    }

    public static void Trash(DrawingContext g, IBrush c)
    {
        var p = P(c);
        L(g, p, 4, 7, 20, 7);
        L(g, p, 9, 7, 9, 4.5);
        L(g, p, 9, 4.5, 15, 4.5);
        L(g, p, 15, 4.5, 15, 7);
        L(g, p, 6, 7, 7, 20);
        L(g, p, 7, 20, 17, 20);
        L(g, p, 17, 20, 18, 7);
        L(g, p, 10, 11, 10, 16);
        L(g, p, 14, 11, 14, 16);
    }

    public static void Clock(DrawingContext g, IBrush c)
    {
        var p = P(c);
        g.DrawEllipse(null, p, new Point(12, 12), 9, 9);
        L(g, p, 12, 7, 12, 12);
        L(g, p, 12, 12, 15.5, 14);
    }

    public static void Calendar(DrawingContext g, IBrush c)
    {
        var p = P(c);
        g.DrawRectangle(null, p, new Rect(4, 5, 16, 15), 2.5, 2.5);
        L(g, p, 4, 10, 20, 10);
        L(g, p, 8.5, 3, 8.5, 7);
        L(g, p, 15.5, 3, 15.5, 7);
    }

    public static void Pencil(DrawingContext g, IBrush c)
    {
        var p = P(c);
        g.DrawGeometry(null, p, PencilShape);
        L(g, p, 13.5, 7, 17, 10.5);
    }

    /// <summary>A drive: the size of the file.</summary>
    public static void Disk(DrawingContext g, IBrush c)
    {
        var p = P(c);
        g.DrawRectangle(null, p, new Rect(3, 13, 18, 7), 2.5, 2.5);
        g.DrawEllipse(c, null, new Point(7.5, 16.5), 1.1, 1.1);
        L(g, p, 6, 13, 8.5, 5);
        L(g, p, 18, 13, 15.5, 5);
        L(g, p, 8.5, 5, 15.5, 5);
    }

    public static void Floppy(DrawingContext g, IBrush c)
    {
        var p = P(c);
        g.DrawGeometry(null, p, SaveShape);
        g.DrawRectangle(null, p, new Rect(8, 3.5, 7, 5), 0.5, 0.5);
        g.DrawRectangle(null, p, new Rect(7, 13, 10, 7.5), 0.5, 0.5);
    }

    public static void Back(DrawingContext g, IBrush c)
    {
        var p = P(c, 2);
        L(g, p, 20, 12, 5, 12);
        L(g, p, 11, 6, 5, 12);
        L(g, p, 11, 18, 5, 12);
    }

    public static void Check(DrawingContext g, IBrush c)
    {
        var p = P(c, 2.2);
        L(g, p, 5, 12.5, 10, 17.5);
        L(g, p, 10, 17.5, 19, 7);
    }

    public static void Close(DrawingContext g, IBrush c)
    {
        var p = P(c, 2.2);
        L(g, p, 6, 6, 18, 18);
        L(g, p, 18, 6, 6, 18);
    }

    public static void ChevronUp(DrawingContext g, IBrush c)
    {
        var p = P(c, 2.2);
        L(g, p, 6, 15, 12, 9);
        L(g, p, 12, 9, 18, 15);
    }

    public static void ChevronDown(DrawingContext g, IBrush c)
    {
        var p = P(c, 2.2);
        L(g, p, 6, 9, 12, 15);
        L(g, p, 12, 15, 18, 9);
    }

    public static void Sparkles(DrawingContext g, IBrush c)
    {
        var p = P(c, 1.7);
        g.DrawGeometry(null, p, SparkleMainShape);
        g.DrawGeometry(null, p, SparkleSmallShape);
    }

    public static void Download(DrawingContext g, IBrush c)
    {
        var p = P(c);
        L(g, p, 12, 4, 12, 15);
        L(g, p, 7.5, 11, 12, 15.5);
        L(g, p, 16.5, 11, 12, 15.5);
        g.DrawGeometry(null, p, DownloadTrayShape);
    }

    public static void Pause(DrawingContext g, IBrush c)
    {
        g.DrawRectangle(c, null, new Rect(6.5, 5.5, 3.6, 13), 1.2, 1.2);
        g.DrawRectangle(c, null, new Rect(13.9, 5.5, 3.6, 13), 1.2, 1.2);
    }

    public static void Play(DrawingContext g, IBrush c) => g.DrawGeometry(c, P(c, 1.4), ResumePlayShape);

    public static void Refresh(DrawingContext g, IBrush c)
    {
        var p = P(c);
        g.DrawGeometry(null, p, RefreshTopShape);
        L(g, p, 19, 4.5, 19, 8);
        L(g, p, 15.5, 8, 19, 8);
        g.DrawGeometry(null, p, RefreshBottomShape);
        L(g, p, 5, 19.5, 5, 16);
        L(g, p, 8.5, 16, 5, 16);
    }

    public static void Chip(DrawingContext g, IBrush c)
    {
        var p = P(c);
        g.DrawRectangle(null, p, new Rect(6.5, 6.5, 11, 11), 2, 2);
        g.DrawRectangle(null, p, new Rect(9.8, 9.8, 4.4, 4.4), 0.8, 0.8);
        L(g, p, 9.5, 4, 9.5, 6.5);
        L(g, p, 14.5, 4, 14.5, 6.5);
        L(g, p, 9.5, 17.5, 9.5, 20);
        L(g, p, 14.5, 17.5, 14.5, 20);
        L(g, p, 4, 9.5, 6.5, 9.5);
        L(g, p, 4, 14.5, 6.5, 14.5);
        L(g, p, 17.5, 9.5, 20, 9.5);
        L(g, p, 17.5, 14.5, 20, 14.5);
    }

    public static void Mic(DrawingContext g, IBrush c)
    {
        var p = P(c);
        g.DrawRectangle(null, p, new Rect(9, 3.5, 6, 10.5), 3, 3);
        g.DrawGeometry(null, p, MicCradleShape);
        L(g, p, 12, 17.5, 12, 20.5);
        L(g, p, 8.5, 20.5, 15.5, 20.5);
    }

    public static void Layers(DrawingContext g, IBrush c)
    {
        var p = P(c);
        g.DrawGeometry(null, p, LayersTopShape);
        g.DrawGeometry(null, p, LayersMidShape);
        g.DrawGeometry(null, p, LayersBotShape);
    }

    public static void Mask(DrawingContext g, IBrush c)
    {
        var p = P(c);
        g.DrawRectangle(null, p, new Rect(3.5, 4.5, 17, 15), 2.5, 2.5);
        g.DrawEllipse(null, p, new Point(12, 10), 2.5, 2.5);
        g.DrawGeometry(null, p, MaskBodyShape);
    }

    public static void Captions(DrawingContext g, IBrush c)
    {
        var p = P(c);
        g.DrawRectangle(null, p, new Rect(3, 5, 18, 14), 2.5, 2.5);
        L(g, p, 6.5, 11, 10.5, 11);
        L(g, p, 13, 11, 17.5, 11);
        L(g, p, 6.5, 14.8, 13, 14.8);
        L(g, p, 15.5, 14.8, 17.5, 14.8);
    }

    public static void Waveform(DrawingContext g, IBrush c)
    {
        var p = P(c, 2);
        L(g, p, 4.5, 10, 4.5, 14);
        L(g, p, 8.25, 6.5, 8.25, 17.5);
        L(g, p, 12, 4, 12, 20);
        L(g, p, 15.75, 7.5, 15.75, 16.5);
        L(g, p, 19.5, 9.5, 19.5, 14.5);
    }

    public static void Plus(DrawingContext g, IBrush c) => SparkyEdit.AssetPanel.AssetIcons.Plus(g, c);

    public static void Warning(DrawingContext g, IBrush c) => SparkyEdit.AssetPanel.AssetIcons.Warning(g, c);

    public static void SortAscending(DrawingContext g, IBrush c) => SparkyEdit.AssetPanel.AssetIcons.SortAscending(g, c);

    public static void SortDescending(DrawingContext g, IBrush c) => SparkyEdit.AssetPanel.AssetIcons.SortDescending(g, c);

    // ---- helpers ----

    /// <summary>Picks one of two icons. A plain <c>cond ? A : B</c> on two method groups does not convert to the delegate type.</summary>
    public static IconDrawAction Choose(bool first, IconDrawAction a, IconDrawAction b) => first ? a : b;

    public static IconView Make(IconDrawAction draw, IBrush? color = null, double size = 14) =>
        new(draw, size) { IconColor = color ?? ThemeColors.Neutral[13], VerticalAlignment = VerticalAlignment.Center };

    /// <summary>Icon followed by text, for a button's content.</summary>
    public static Control Labeled(IconDrawAction draw, string text, IBrush? color = null, double size = 14, double spacing = 8, double fontSize = 12)
    {
        IBrush brush = color ?? ThemeColors.Neutral[13];
        return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = spacing,
            Children =
            {
                Make(draw, brush, size),
                new TextBlock { Text = text, FontSize = fontSize, Foreground = brush, VerticalAlignment = VerticalAlignment.Center },
            },
        };
    }
}

/// <summary>
/// A small "busy" spinner: eight spokes, the bright one steps around. Runs its timer only while it is on screen.
/// Needs a Width / Height (a plain <see cref="Control"/> measures to nothing).
/// </summary>
internal sealed class Spinner : Control
{
    private const int Spokes = 8;

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(90) };
    private IBrush _brush = Brushes.White;
    private int _step;

    public Spinner(double size = 16, IBrush? brush = null)
    {
        Width = size;
        Height = size;
        IsHitTestVisible = false;
        if (brush != null)
            _brush = brush;

        _timer.Tick += (_, _) =>
        {
            _step = (_step + 1) % Spokes;
            InvalidateVisual();
        };
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _timer.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _timer.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    public override void Render(DrawingContext context)
    {
        double size = Math.Min(Bounds.Width, Bounds.Height);
        if (size <= 0)
            return;

        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        double outer = size / 2;
        double inner = outer * 0.5;
        double thickness = Math.Max(1.2, size / 8);

        Color color = (_brush as ISolidColorBrush)?.Color ?? Colors.White;
        for (int i = 0; i < Spokes; i++)
        {
            int age = (_step - i + Spokes) % Spokes; // 0 = the bright spoke, the others fade behind it
            double alpha = 1.0 - age * (0.85 / Spokes);
            double angle = i * 2 * Math.PI / Spokes - Math.PI / 2;
            double cos = Math.Cos(angle), sin = Math.Sin(angle);
            var pen = new Pen(new SolidColorBrush(color, alpha), thickness, lineCap: PenLineCap.Round);
            context.DrawLine(
                pen,
                new Point(center.X + cos * inner, center.Y + sin * inner),
                new Point(center.X + cos * (outer - thickness / 2), center.Y + sin * (outer - thickness / 2)));
        }
    }
}
