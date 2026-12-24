namespace SparkyEdit.AssetPanel;

using Avalonia;
using Avalonia.Media;
using SparkyEdit.TimelinePanel.Helpers;

/// <summary>
/// Stroke icons for the asset panel, drawn on the same 24x24 grid as the timeline's <c>ToolIcons</c> so they can be
/// shown through <see cref="IconView"/>. Every member matches <see cref="IconDrawAction"/>.
/// </summary>
internal static class AssetIcons
{
    private static Pen P(IBrush c, double w = 2) => new(c, w, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
    private static void L(DrawingContext g, Pen p, double x1, double y1, double x2, double y2) => g.DrawLine(p, new Point(x1, y1), new Point(x2, y2));

    private static readonly Geometry LayersTop = StreamGeometry.Parse("M 12 3.5 L 21 8.5 L 12 13.5 L 3 8.5 Z");
    private static readonly Geometry LayersMid = StreamGeometry.Parse("M 3 12.5 L 12 17.5 L 21 12.5");
    private static readonly Geometry LayersBottom = StreamGeometry.Parse("M 3 16.5 L 12 21.5 L 21 16.5");
    private static readonly Geometry Play = StreamGeometry.Parse("M 10 9.3 L 15.2 12 L 10 14.7 Z");
    private static readonly Geometry Mountains = StreamGeometry.Parse("M 3.5 17 L 9 12.5 L 13 16 L 15.5 13.5 L 20.5 18");
    private static readonly Geometry CubeOutline = StreamGeometry.Parse("M 12 2.5 L 20.5 7.5 L 20.5 16.5 L 12 21.5 L 3.5 16.5 L 3.5 7.5 Z");
    private static readonly Geometry SphereEquator = StreamGeometry.Parse("M 3.5 12 C 3.5 14.4 7.3 16.2 12 16.2 C 16.7 16.2 20.5 14.4 20.5 12");
    private static readonly Geometry SphereMeridian = StreamGeometry.Parse("M 12 3.5 C 9.4 6.5 9.4 17.5 12 20.5");
    private static readonly Geometry Triangle = StreamGeometry.Parse("M 12 3.8 L 21.5 20 H 2.5 Z");

    // ---- toolbar ----

    public static void Plus(DrawingContext g, IBrush c)
    {
        var p = P(c, 2.4);
        L(g, p, 12, 5, 12, 19);
        L(g, p, 5, 12, 19, 12);
    }

    /// <summary>Books on a shelf: the library (assets shared by every project).</summary>
    public static void Library(DrawingContext g, IBrush c)
    {
        var p = P(c, 1.9);
        g.DrawRectangle(null, p, new Rect(4, 4.5, 4.5, 15), 1, 1);
        g.DrawRectangle(null, p, new Rect(10.5, 4.5, 4.5, 15), 1, 1);
        L(g, p, 17.2, 6, 20.6, 19);
    }

    /// <summary>A box with a lid: the assets of this project only (the way back from the library).</summary>
    public static void ProjectBox(DrawingContext g, IBrush c)
    {
        var p = P(c, 1.9);
        g.DrawRectangle(null, p, new Rect(3.5, 9.5, 17, 10.5), 1.5, 1.5);
        L(g, p, 3.5, 13.5, 20.5, 13.5);
        L(g, p, 7, 5, 17, 5);
    }

    /// <summary>Arrow pointing up out of a tray: Import.</summary>
    public static void Upload(DrawingContext g, IBrush c)
    {
        var p = P(c, 2.2);
        L(g, p, 12, 16, 12, 4.5);
        L(g, p, 7, 9.5, 12, 4.5);
        L(g, p, 17, 9.5, 12, 4.5);
        L(g, p, 4.5, 19.5, 19.5, 19.5);
    }

    public static void Grid(DrawingContext g, IBrush c)
    {
        var p = P(c, 1.8);
        g.DrawRectangle(null, p, new Rect(4, 4, 6.5, 6.5), 1.5, 1.5);
        g.DrawRectangle(null, p, new Rect(13.5, 4, 6.5, 6.5), 1.5, 1.5);
        g.DrawRectangle(null, p, new Rect(4, 13.5, 6.5, 6.5), 1.5, 1.5);
        g.DrawRectangle(null, p, new Rect(13.5, 13.5, 6.5, 6.5), 1.5, 1.5);
    }

    public static void List(DrawingContext g, IBrush c)
    {
        var p = P(c, 2);
        foreach (double y in new[] { 6.0, 12.0, 18.0 })
        {
            g.DrawEllipse(c, null, new Point(4.8, y), 1.5, 1.5);
            L(g, p, 9, y, 20, y);
        }
    }

    /// <summary>Magnifying glass: shows / hides the search bar.</summary>
    public static void Search(DrawingContext g, IBrush c)
    {
        var p = P(c, 2);
        g.DrawEllipse(null, p, new Point(10.5, 10.5), 6, 6);
        L(g, p, 15, 15, 20.5, 20.5);
    }

    /// <summary>Arrow up + lines growing downwards (A to Z / small to large).</summary>
    public static void SortAscending(DrawingContext g, IBrush c)
    {
        var p = P(c, 2);
        L(g, p, 6, 19.5, 6, 5);
        L(g, p, 2.8, 8.2, 6, 5);
        L(g, p, 9.2, 8.2, 6, 5);
        L(g, p, 12, 7, 15, 7);
        L(g, p, 12, 12, 18, 12);
        L(g, p, 12, 17, 21, 17);
    }

    /// <summary>Arrow down + lines shrinking downwards (Z to A / large to small).</summary>
    public static void SortDescending(DrawingContext g, IBrush c)
    {
        var p = P(c, 2);
        L(g, p, 6, 4.5, 6, 19);
        L(g, p, 2.8, 15.8, 6, 19);
        L(g, p, 9.2, 15.8, 6, 19);
        L(g, p, 12, 7, 21, 7);
        L(g, p, 12, 12, 18, 12);
        L(g, p, 12, 17, 15, 17);
    }

    /// <summary>Clip bar inside selection corners: "highlight the clips that use the selected assets".</summary>
    public static void Highlight(DrawingContext g, IBrush c)
    {
        var p = P(c, 1.8);
        g.DrawRectangle(null, p, new Rect(7, 9, 10, 6), 1.5, 1.5);
        // corner brackets
        L(g, p, 3, 8, 3, 4); L(g, p, 3, 4, 7, 4);
        L(g, p, 21, 8, 21, 4); L(g, p, 21, 4, 17, 4);
        L(g, p, 3, 16, 3, 20); L(g, p, 3, 20, 7, 20);
        L(g, p, 21, 16, 21, 20); L(g, p, 21, 20, 17, 20);
    }

    // ---- media types (filter chips, card badge / placeholder, list rows) ----

    /// <summary>Stacked layers: "every type".</summary>
    public static void All(DrawingContext g, IBrush c)
    {
        var p = P(c, 1.8);
        g.DrawGeometry(null, p, LayersTop);
        g.DrawGeometry(null, p, LayersMid);
        g.DrawGeometry(null, p, LayersBottom);
    }

    public static void Video(DrawingContext g, IBrush c)
    {
        var p = P(c, 1.8);
        g.DrawRectangle(null, p, new Rect(3, 5, 18, 14), 2.5, 2.5);
        g.DrawGeometry(c, p, Play);
    }

    public static void Audio(DrawingContext g, IBrush c)
    {
        var p = P(c, 2);
        g.DrawEllipse(c, null, new Point(7.5, 17.5), 2.7, 2.7);
        g.DrawEllipse(c, null, new Point(16.5, 15.5), 2.7, 2.7);
        L(g, p, 10.2, 17.5, 10.2, 5.8);
        L(g, p, 19.2, 15.5, 19.2, 3.8);
        L(g, p, 10.2, 5.8, 19.2, 3.8);
    }

    public static void Image(DrawingContext g, IBrush c)
    {
        var p = P(c, 1.8);
        g.DrawRectangle(null, p, new Rect(3, 4, 18, 16), 2.5, 2.5);
        g.DrawEllipse(null, p, new Point(8.5, 9.5), 1.8, 1.8);
        g.DrawGeometry(null, p, Mountains);
    }

    /// <summary>Three sliders: adjustment layers (the "effects" filter).</summary>
    public static void Adjustment(DrawingContext g, IBrush c)
    {
        var p = P(c, 1.8);
        L(g, p, 4, 7, 20, 7);
        L(g, p, 4, 12, 20, 12);
        L(g, p, 4, 17, 20, 17);
        g.DrawEllipse(c, null, new Point(9, 7), 2.2, 2.2);
        g.DrawEllipse(c, null, new Point(15, 12), 2.2, 2.2);
        g.DrawEllipse(c, null, new Point(8, 17), 2.2, 2.2);
    }

    /// <summary>A frame divided into three panes: a layout template clip.</summary>
    public static void Template(DrawingContext g, IBrush c)
    {
        var p = P(c, 1.8);
        g.DrawRectangle(null, p, new Rect(3, 4, 18, 16), 2.2, 2.2);
        L(g, p, 9.5, 4, 9.5, 20);
        L(g, p, 9.5, 12, 21, 12);
    }

    /// <summary>Two squares joined by a pivot dot: a shared transform (clips that move as one).</summary>
    public static void SharedTransform(DrawingContext g, IBrush c)
    {
        var p = P(c, 1.8);
        g.DrawRectangle(null, p, new Rect(3, 3.5, 8, 8), 1.5, 1.5);
        g.DrawRectangle(null, p, new Rect(13, 12.5, 8, 8), 1.5, 1.5);
        L(g, p, 11, 11.5, 13, 12.5);
        g.DrawEllipse(c, null, new Point(12, 12), 1.8, 1.8);
    }

    /// <summary>Two staggered bars of a timeline: sequences.</summary>
    public static void Sequence(DrawingContext g, IBrush c)
    {
        var p = P(c, 1.8);
        g.DrawRectangle(null, p, new Rect(3, 5.5, 12, 5), 1.5, 1.5);
        g.DrawRectangle(null, p, new Rect(9, 13.5, 12, 5), 1.5, 1.5);
    }

    /// <summary>A clip with its cut marks: an edited clip (a bar with two trim ticks, the middle of a clip that was cut on both ends).</summary>
    public static void EditedClip(DrawingContext g, IBrush c)
    {
        var p = P(c, 1.8);
        g.DrawRectangle(null, p, new Rect(6, 6, 12, 12), 2.5, 2.5);
        g.DrawGeometry(c, p, Play);
        L(g, p, 3, 4.5, 3, 19.5);
        L(g, p, 21, 4.5, 21, 19.5);
    }

    /// <summary>A capital T: the Text asset.</summary>
    public static void Text(DrawingContext g, IBrush c)
    {
        var p = P(c, 2.2);
        L(g, p, 6, 6.5, 18, 6.5);
        L(g, p, 12, 6.5, 12, 18.5);
        L(g, p, 9.5, 18.5, 14.5, 18.5);
    }

    /// <summary>A subtitle box with two lines of text: a saved SRT.</summary>
    public static void Captions(DrawingContext g, IBrush c)
    {
        var p = P(c, 1.8);
        g.DrawRectangle(null, p, new Rect(3, 5, 18, 14), 2.5, 2.5);
        L(g, p, 7, 10.5, 11, 10.5);
        L(g, p, 13, 10.5, 17, 10.5);
        L(g, p, 7, 14.5, 9.5, 14.5);
        L(g, p, 11.5, 14.5, 17, 14.5);
    }

    /// <summary>A picture frame with bars that step up: a depth map.</summary>
    public static void Depth(DrawingContext g, IBrush c)
    {
        var p = P(c, 1.8);
        g.DrawRectangle(null, p, new Rect(3, 4, 18, 16), 2.5, 2.5);
        L(g, p, 7, 16, 7, 14);
        L(g, p, 10.5, 16, 10.5, 11);
        L(g, p, 14, 16, 14, 8.5);
        L(g, p, 17.5, 16, 17.5, 7);
    }

    public static void Cube(DrawingContext g, IBrush c)
    {
        var p = P(c, 1.8);
        g.DrawGeometry(null, p, CubeOutline);
        L(g, p, 3.5, 7.5, 12, 12.5);
        L(g, p, 20.5, 7.5, 12, 12.5);
        L(g, p, 12, 12.5, 12, 21.5);
    }

    public static void Sphere(DrawingContext g, IBrush c)
    {
        var p = P(c, 1.8);
        g.DrawEllipse(null, p, new Point(12, 12), 8.5, 8.5);
        g.DrawGeometry(null, p, SphereEquator);
        g.DrawGeometry(null, p, SphereMeridian);
    }

    /// <summary>A disc with rays: the sun.</summary>
    public static void Sun(DrawingContext g, IBrush c)
    {
        var p = P(c, 1.8);
        g.DrawEllipse(null, p, new Point(12, 12), 4.2, 4.2);
        for (int i = 0; i < 8; i++)
        {
            double a = i * System.Math.PI / 4.0;
            double cos = System.Math.Cos(a), sin = System.Math.Sin(a);
            L(g, p, 12 + cos * 7.4, 12 + sin * 7.4, 12 + cos * 10, 12 + sin * 10);
        }
    }

    /// <summary>A bulb: a point light.</summary>
    public static void Light(DrawingContext g, IBrush c)
    {
        var p = P(c, 1.8);
        g.DrawEllipse(null, p, new Point(12, 9.5), 5.8, 5.8);
        L(g, p, 9.6, 17.6, 14.4, 17.6);
        L(g, p, 10.2, 20.4, 13.8, 20.4);
        L(g, p, 10.4, 15.4, 10.4, 17.6);
        L(g, p, 13.6, 15.4, 13.6, 17.6);
    }

    /// <summary>A movie camera: a body, a lens and the little bump on top. The camera clip.</summary>
    public static void Camera(DrawingContext g, IBrush c)
    {
        var p = P(c, 1.8);
        g.DrawRectangle(null, p, new Rect(3, 8, 13, 10), 2, 2);
        L(g, p, 16, 11.5, 21, 8.5);
        L(g, p, 21, 8.5, 21, 17.5);
        L(g, p, 21, 17.5, 16, 14.5);
        g.DrawEllipse(null, p, new Point(9.5, 13), 2.6, 2.6);
        L(g, p, 6.5, 8, 8, 5.5);
        L(g, p, 8, 5.5, 12, 5.5);
        L(g, p, 12, 5.5, 13.5, 8);
    }

    /// <summary>A sun peeking over a cloud: the Sky clip.</summary>
    public static void Sky(DrawingContext g, IBrush c)
    {
        var p = P(c, 1.8);
        g.DrawEllipse(null, p, new Point(9, 9), 3.2, 3.2);
        L(g, p, 9, 2.5, 9, 3.8);
        L(g, p, 2.5, 9, 3.8, 9);
        L(g, p, 4.4, 4.4, 5.3, 5.3);
        L(g, p, 13.6, 4.4, 12.7, 5.3);
        L(g, p, 9, 14.2, 9, 15);
        L(g, p, 8, 20, 19, 20);
        g.DrawEllipse(null, p, new Point(8, 17.2), 2.8, 2.8);
        g.DrawEllipse(null, p, new Point(13.2, 15.6), 4.2, 4.2);
        g.DrawEllipse(null, p, new Point(18.2, 17.6), 2.4, 2.4);
    }

    /// <summary>The icon of a built-in 3D asset: its own shape, the sun / bulb for a light, or the camera.</summary>
    public static IconDrawAction ForPrimitive(PrimitiveShape shape) => shape switch
    {
        PrimitiveShape.Sphere => Sphere,
        PrimitiveShape.Sun => Sun,
        PrimitiveShape.Light => Light,
        PrimitiveShape.Camera => Camera,
        PrimitiveShape.Sky => Sky,
        _ => Cube,
    };

    /// <summary>Triangle with an exclamation mark: processing failed.</summary>
    public static void Warning(DrawingContext g, IBrush c)
    {
        var p = P(c, 1.8);
        g.DrawGeometry(null, p, Triangle);
        L(g, p, 12, 9.5, 12, 14.5);
        g.DrawEllipse(c, null, new Point(12, 17.4), 1.2, 1.2);
    }

    public static IconDrawAction For(AssetType t) => t switch
    {
        AssetType.Video => Video,
        AssetType.Audio => Audio,
        AssetType.Image => Image,
        AssetType.ThreeD => Cube,
        AssetType.Text => Text,
        AssetType.Track => SparkyEdit.TrackPanel.TrackIcons.Path,
        AssetType.Roto => SparkyEdit.RotoPanel.RotoIcons.Cutout,
        AssetType.Caption => Captions,
        AssetType.Depth => Depth,
        AssetType.Transition => Sequence,
        AssetType.Project => Sequence,
        AssetType.EditedClip => EditedClip,
        AssetType.SharedTransform => SharedTransform,
        AssetType.Template => Template,
        AssetType.Material => Sphere,
        _ => All,
    };
}
