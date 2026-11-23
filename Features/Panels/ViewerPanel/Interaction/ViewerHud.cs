namespace SparkyEdit.ViewerPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using SparkyEdit.SceneViewerPanel;
using System;
using System.Collections.Generic;

/// <summary>The buttons of the viewer's toolbar (top left corner of the picture).</summary>
internal enum ViewerHudButton { Move, Resize, Rotate, CornerPin, Pivot, Text, Path, Particle, Mask, Track, MaskRectangle, MaskEllipse, MaskCustom, ShapePoint, ShapeLine, ShapeDisc, ShapeBox, ShapeSphere, ShapeCone, PivotMode, Space, Snap, Fit }

/// <summary>What the toolbar shows.</summary>
internal readonly record struct ViewerHudState(ScreenElementControlType Controls, bool Median, bool Local, bool Snap, ViewerHudButton? Hover, bool PathMode = false, bool PathRound = true, bool PathEdit = false, bool Zoomed = false, bool ParticleMode = false, int EmitterShape = -1, bool MaskMode = false, int MaskShape = -1, bool TrackMode = false)
{
    public string Key => $"{(int)Controls}|{Median}|{Local}|{Snap}|{Hover}|{PathMode}|{PathRound}|{PathEdit}|{Zoomed}|{ParticleMode}|{EmitterShape}|{MaskMode}|{MaskShape}|{TrackMode}";
}

/// <summary>
/// The viewer's toolbar and tooltip, drawn like the scene viewer's: the Avalonia controls are laid out off screen, rendered into a bitmap and handed to the
/// native renderer, which draws the bitmap over the picture (the viewer is a native window, so real controls could never be shown on top of it).
/// Buttons are hit tested with the rectangles the layout produced.
/// </summary>
internal sealed class ViewerHud
{
    private static readonly FontFamily Font = new("Segoe UI, Inter, Roboto, sans-serif");

    private const double ButtonW = 34, ButtonH = 30;

    private static IBrush B(string hex) => new SolidColorBrush(Color.Parse(hex));

    private static IBrush Grad(string top, string bottom) => new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
        GradientStops = { new GradientStop(Color.Parse(top), 0), new GradientStop(Color.Parse(bottom), 1) },
    };

    private readonly List<(HudImage Image, ViewerHudButton Id, float X, float Y, float W, float H)> _buttons = [];

    public readonly HudImage Toolbar = new();
    public readonly HudImage Tip = new();
    public readonly HudImage Perf = new(); // the performance read-out in the top right corner (Settings > Viewer)

    private static readonly FontFamily Mono = new("Consolas, Cascadia Mono, monospace");

    /// <summary>True when the pixel is over the toolbar; <paramref name="button"/> is the button under it (null between buttons).</summary>
    public bool HitToolbar(float x, float y, out ViewerHudButton? button)
    {
        button = null;
        return HitImage(Toolbar, x, y, ref button);
    }

    private bool HitImage(HudImage t, float x, float y, ref ViewerHudButton? button)
    {
        if (!t.Present || x < t.X || y < t.Y || x >= t.X + t.Width || y >= t.Y + t.Height)
            return false;
        foreach ((HudImage image, ViewerHudButton id, float bx, float by, float bw, float bh) in _buttons)
        {
            if (ReferenceEquals(image, t) && x >= t.X + bx && x < t.X + bx + bw && y >= t.Y + by && y < t.Y + by + bh)
            {
                button = id;
                break;
            }
        }
        return true;
    }

    /// <summary>The window pixel rectangle of a button (for placing the tooltip).</summary>
    public bool TryGetRect(ViewerHudButton id, out float x, out float y, out float w, out float h)
    {
        foreach ((HudImage image, ViewerHudButton bid, float bx, float by, float bw, float bh) in _buttons)
        {
            if (bid != id || !image.Present)
                continue;
            x = image.X + bx; y = image.Y + by; w = bw; h = bh;
            return true;
        }
        x = y = w = h = 0;
        return false;
    }

    // ---------------------------------------------------------------- icons ----------------------------------------------------------------

    private enum Ico { Move, Resize, Rotate, Pin, Pivot, PivotMedian, PivotIndividual, World, Local, Snap, Text, Path, Particle, ShapePoint, ShapeLine, ShapeDisc, ShapeBox, ShapeSphere, ShapeCone, Mask, MaskEllipse, MaskCustom, Fit, Track }

    private static (string Path, (double X, double Y, double R)[] Dots) S(string path, params (double X, double Y, double R)[] dots) => (path, dots);

    private static (string Path, (double X, double Y, double R)[] Dots) Shape(Ico ico) => ico switch
    {
        // The Particle tool: an emitter (the mouth) with a plume of particles rising from it
        Ico.Particle => S("M4.5 14H11.5", (8, 11.2, 1.5), (5.8, 7.6, 1.8), (10.4, 7.2, 1.3), (8.2, 3.6, 1.7), (11.6, 3.2, 0.8)),
        // The Mask tool: a picture square with a round cut-out; its shapes: rectangle (the Box icon), ellipse, a polygon with its points
        Ico.Mask => S("M2 2.5H10V10.5H2Z M6.2 10A3.8 3.8 0 1 1 13.8 10A3.8 3.8 0 1 1 6.2 10Z"),
        // The Track tool: a ring with cross hairs and a dot in the middle (the point to follow)
        Ico.Track => S("M3 8A5 5 0 1 1 13 8A5 5 0 1 1 3 8Z M8 1V4 M8 12V15 M1 8H4 M12 8H15", (8, 8, 1.4)),
        Ico.MaskEllipse => S("M2 8A6 4.2 0 1 1 14 8A6 4.2 0 1 1 2 8Z"),
        Ico.MaskCustom => S("M3 5L9 2.5L13.5 7L10.5 13.5L4 11Z", (3, 5, 1.5), (9, 2.5, 1.5), (13.5, 7, 1.5), (10.5, 13.5, 1.5), (4, 11, 1.5)),
        Ico.ShapePoint => S("M8 2.5V5.2 M8 10.8V13.5 M2.5 8H5.2 M10.8 8H13.5", (8, 8, 1.8)),
        Ico.ShapeLine => S("M2.5 8H13.5", (2.5, 8, 1.5), (13.5, 8, 1.5)),
        Ico.ShapeDisc => S("M2.5 8A5.5 5.5 0 1 1 13.5 8A5.5 5.5 0 1 1 2.5 8Z"),
        Ico.ShapeBox => S("M2.8 4.5H13.2V11.5H2.8Z"),
        Ico.ShapeSphere => S("M2.5 8A5.5 5.5 0 1 1 13.5 8A5.5 5.5 0 1 1 2.5 8Z M2.5 8A5.5 2 0 0 0 13.5 8"),
        Ico.ShapeCone => S("M6.5 13.5H9.5L13.5 3H2.5Z"),
        Ico.Fit => S("M2.5 6V2.5H6 M10 2.5H13.5V6 M13.5 10V13.5H10 M6 13.5H2.5V10 M5.5 5.5H10.5V10.5H5.5Z"),
        Ico.Move => S("M8 2V14 M2 8H14 M6.2 3.8L8 2L9.8 3.8 M6.2 12.2L8 14L9.8 12.2 M3.8 6.2L2 8L3.8 9.8 M12.2 6.2L14 8L12.2 9.8"),
        Ico.Resize => S("M9.5 2.5H13.5V6.5 M13.5 2.5L9 7 M6.5 13.5H2.5V9.5 M2.5 13.5L7 9"),
        Ico.Rotate => S("M13.2 8A5.2 5.2 0 1 1 11.7 4.3 M13.4 2.2V5.4H10.2"),
        Ico.Pin => S("M3 4L12.5 2.8L13.3 12.2L2.8 13Z", (3, 4, 1.7), (12.5, 2.8, 1.7), (13.3, 12.2, 1.7), (2.8, 13, 1.7)),
        Ico.Pivot => S("M5.2 8A2.8 2.8 0 0 1 10.8 8A2.8 2.8 0 0 1 5.2 8Z M8 1.5V4.5 M8 11.5V14.5 M1.5 8H4.5 M11.5 8H14.5", (8, 8, 1.1)),
        Ico.PivotMedian => S("M2.5 5.5V2.5H5.5 M10.5 2.5H13.5V5.5 M13.5 10.5V13.5H10.5 M5.5 13.5H2.5V10.5", (8, 8, 1.9)),
        Ico.PivotIndividual => S("M2 2.5H7V7.5H2Z M9 8.5H14V13.5H9Z", (4.5, 5, 1.2), (11.5, 11, 1.2)),
        Ico.World => S("M2 8A6 6 0 0 1 14 8A6 6 0 0 1 2 8Z M2 8H14 M8 2C5.6 4.2 5.6 11.8 8 14C10.4 11.8 10.4 4.2 8 2Z"),
        Ico.Local => S("M8 1.8L13.6 4.9V11.1L8 14.2L2.4 11.1V4.9Z M8 8V14.2 M8 8L2.4 4.9 M8 8L13.6 4.9"),
        Ico.Text => S("M3 3.5V2.5H13V3.5 M8 2.5V13.5 M6 13.5H10"),
        Ico.Path => S("M2.5 12.5C5 12.5 4.5 3.5 8 3.5C11.5 3.5 11 12.5 13.5 12.5", (2.5, 12.5, 1.6), (8, 3.5, 1.6), (13.5, 12.5, 1.6)),
        _ => S("M3.5 2.5V7.5A4.5 4.5 0 0 0 12.5 7.5V2.5H9.7V7.5A1.7 1.7 0 0 1 6.3 7.5V2.5Z M3.5 5H6.3 M9.7 5H12.5"),
    };

    private static Control Icon(Ico ico, IBrush brush, double size)
    {
        (string path, (double X, double Y, double R)[] dots) = Shape(ico);
        Canvas canvas = new() { Width = 16, Height = 16 };
        canvas.Children.Add(new Path
        {
            Data = StreamGeometry.Parse(path),
            Stroke = brush,
            StrokeThickness = 1.5,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
        });
        foreach ((double x, double y, double r) in dots)
        {
            Ellipse dot = new() { Width = r * 2, Height = r * 2, Fill = brush };
            Canvas.SetLeft(dot, x - r);
            Canvas.SetTop(dot, y - r);
            canvas.Children.Add(dot);
        }
        return new Viewbox { Width = size, Height = size, Child = canvas };
    }

    // ---------------------------------------------------------------- toolbar ----------------------------------------------------------------

    private static Border MakeButton(Ico ico, bool active, bool pin, bool toggle, bool hover)
    {
        IBrush bg = Brushes.Transparent;
        string border = "#00000000", fg = "#8b93a1";
        if (toggle) { bg = B("#10222c"); border = "#164e63"; fg = "#38bdf8"; }
        if (hover) { bg = B("#2a2a33"); border = "#3d3d49"; fg = "#ffffff"; }
        if (active) { bg = Grad("#4a8cf7", "#2563eb"); border = "#60a5fa"; fg = "#ffffff"; }
        if (pin) { bg = Grad("#fb923c", "#ea580c"); border = "#fdba74"; fg = "#ffffff"; }

        return new Border
        {
            Width = ButtonW,
            Height = ButtonH,
            Background = bg,
            BorderBrush = B(border),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Child = new Panel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Children = { Icon(ico, B(fg), 17) } },
        };
    }

    private static Border Divider() => new() { Width = 16, Height = 1, Background = B("#30303a"), Margin = new Thickness(0, 5), HorizontalAlignment = HorizontalAlignment.Center };

    public void BuildToolbar(ViewerHudState s, float scale)
    {
        bool H(ViewerHudButton b) => s.Hover == b;
        bool On(ScreenElementControlType t) => (s.Controls & t) != 0;
        List<(ViewerHudButton Id, Border Control)> list =
        [
            (ViewerHudButton.Move, MakeButton(Ico.Move, On(ScreenElementControlType.Move), false, false, H(ViewerHudButton.Move))),
            (ViewerHudButton.Resize, MakeButton(Ico.Resize, On(ScreenElementControlType.Resize), false, false, H(ViewerHudButton.Resize))),
            (ViewerHudButton.Rotate, MakeButton(Ico.Rotate, On(ScreenElementControlType.Rotate), false, false, H(ViewerHudButton.Rotate))),
            (ViewerHudButton.CornerPin, MakeButton(Ico.Pin, false, On(ScreenElementControlType.CornerPin), false, H(ViewerHudButton.CornerPin))),
            (ViewerHudButton.Pivot, MakeButton(Ico.Pivot, On(ScreenElementControlType.Pivot), false, false, H(ViewerHudButton.Pivot))),
            (ViewerHudButton.Text, MakeButton(Ico.Text, On(ScreenElementControlType.Text), false, false, H(ViewerHudButton.Text))),
            (ViewerHudButton.Path, MakeButton(Ico.Path, s.PathMode, false, false, H(ViewerHudButton.Path))),
            (ViewerHudButton.Particle, MakeButton(Ico.Particle, s.ParticleMode, false, false, H(ViewerHudButton.Particle))),
            (ViewerHudButton.Mask, MakeButton(Ico.Mask, s.MaskMode, false, false, H(ViewerHudButton.Mask))),
            (ViewerHudButton.Track, MakeButton(Ico.Track, s.TrackMode, false, false, H(ViewerHudButton.Track))),
        ];

        // The Mask tool's own buttons: the shape of the mask of the selected clip's effect (Rectangle / Ellipse / Custom; clicking the lit one switches the mask off), only while the tool is on.
        if (s.MaskMode)
        {
            (ViewerHudButton Id, Ico Icon, int Shape)[] maskShapes =
            [
                (ViewerHudButton.MaskRectangle, Ico.ShapeBox, 1),
                (ViewerHudButton.MaskEllipse, Ico.MaskEllipse, 2),
                (ViewerHudButton.MaskCustom, Ico.MaskCustom, 3),
            ];
            foreach ((ViewerHudButton id, Ico icon, int shape) in maskShapes)
                list.Add((id, MakeButton(icon, s.MaskShape == shape, false, false, H(id))));
        }

        // The Particle tool's own buttons: the emitter shape (Point / Line / Circle / Box / Sphere / Cone), only while the tool is on. The shape of the selected particle clip is lit.
        if (s.ParticleMode)
        {
            (ViewerHudButton Id, Ico Icon, int Shape)[] shapes =
            [
                (ViewerHudButton.ShapePoint, Ico.ShapePoint, 0),
                (ViewerHudButton.ShapeLine, Ico.ShapeLine, 1),
                (ViewerHudButton.ShapeDisc, Ico.ShapeDisc, 2),
                (ViewerHudButton.ShapeBox, Ico.ShapeBox, 3),
                (ViewerHudButton.ShapeSphere, Ico.ShapeSphere, 5),
                (ViewerHudButton.ShapeCone, Ico.ShapeCone, 6),
            ];
            foreach ((ViewerHudButton id, Ico icon, int shape) in shapes)
            {
                // (a Ring is a Circle that is born on its rim only: the Circle button stays lit for it)
                bool lit = s.EmitterShape == shape || (shape == 2 && s.EmitterShape == 4);
                list.Add((id, MakeButton(icon, lit, false, false, H(id))));
            }
        }

        list.Add((ViewerHudButton.PivotMode, MakeButton(s.Median ? Ico.PivotMedian : Ico.PivotIndividual, false, false, true, H(ViewerHudButton.PivotMode))));
        list.Add((ViewerHudButton.Space, MakeButton(s.Local ? Ico.Local : Ico.World, false, false, true, H(ViewerHudButton.Space))));
        list.Add((ViewerHudButton.Snap, MakeButton(Ico.Snap, s.Snap, false, false, H(ViewerHudButton.Snap))));
        list.Add((ViewerHudButton.Fit, MakeButton(Ico.Fit, false, false, s.Zoomed, H(ViewerHudButton.Fit))));
        (ViewerHudButton Id, Border Control)[] buttons = [.. list];

        // groups: Move / Resize / Rotate | Corner Pin / Pivot / Text | Motion Path | Particle (+ emitter shapes) | pivot mode / space | snap | fit (there is no camera button: the camera is the Camera clip on the timeline)
        HashSet<ViewerHudButton> groupStart = [ViewerHudButton.CornerPin, ViewerHudButton.Path, ViewerHudButton.Particle, ViewerHudButton.Mask, ViewerHudButton.PivotMode, ViewerHudButton.Snap, ViewerHudButton.Fit];
        StackPanel bar = new() { Orientation = Orientation.Vertical, Spacing = 2 };
        for (int i = 0; i < buttons.Length; i++)
        {
            if (groupStart.Contains(buttons[i].Id))
                bar.Children.Add(Divider());
            bar.Children.Add(buttons[i].Control);
        }
        Border root = new()
        {
            Background = Grad("#1e1e24", "#16161a"),
            BorderBrush = B("#30303a"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(5),
            Child = bar,
        };

        Rasterize(root, scale, Toolbar);

        RecordButtons(Toolbar, root, buttons, scale);
    }

    private void RecordButtons(HudImage image, Control root, (ViewerHudButton Id, Border Control)[] buttons, float scale)
    {
        _buttons.RemoveAll(b => ReferenceEquals(b.Image, image));
        foreach ((ViewerHudButton id, Border control) in buttons)
        {
            Point p = control.TranslatePoint(new Point(0, 0), root) ?? default;
            _buttons.Add((image, id, (float)(p.X * scale), (float)(p.Y * scale), (float)(control.Bounds.Width * scale), (float)(control.Bounds.Height * scale)));
        }
    }

    // ---------------------------------------------------------------- tooltip ----------------------------------------------------------------

    private static (string Title, string? Key, string Text) TipText(ViewerHudButton b, ViewerHudState s) => b switch
    {
        ViewerHudButton.Move => ("Move", global::SparkyEdit.Features.ShortcutRegistry.Viewer.HintFor(ViewerShortcutAction.ToggleMove), "Drag the picture to change its Position. Or press G over the picture and move the mouse (no button): click or Enter confirms, Esc or right click cancels, X / Y keep to one direction."),
        ViewerHudButton.Resize => ("Resize", global::SparkyEdit.Features.ShortcutRegistry.Viewer.HintFor(ViewerShortcutAction.ToggleResize), "Drag a handle to change its Scale. Cannot be on together with Corner Pin. Or press S over the picture and move the mouse: it scales around its pivot (click or Enter confirms, Esc cancels, X / Y stretch one direction)."),
        ViewerHudButton.Rotate => ("Rotate", global::SparkyEdit.Features.ShortcutRegistry.Viewer.HintFor(ViewerShortcutAction.ToggleRotate), "Drag the round handle above the box to change its Rotation. Or press R over the picture and move the mouse around the pivot (click or Enter confirms, Esc cancels, Shift = steps)."),
        ViewerHudButton.CornerPin => ("Corner Pin", global::SparkyEdit.Features.ShortcutRegistry.Viewer.HintFor(ViewerShortcutAction.ToggleCornerPin), "Drag a corner to move just that corner. Hold Alt for fine, slow movement; hold Ctrl to snap the corner to the height (or column) of another corner, e.g. to make a rectangle. Cannot be on together with Resize."),
        ViewerHudButton.Pivot => ("Pivot (Anchor Point)", global::SparkyEdit.Features.ShortcutRegistry.Viewer.HintFor(ViewerShortcutAction.ToggleEditPivot), "Drag the pivot of one element. Hold Shift to snap to the corners and the centre."),
        ViewerHudButton.Text => ("Text", global::SparkyEdit.Features.ShortcutRegistry.Viewer.HintFor(ViewerShortcutAction.ToggleText), "Click a text to type on the picture. While Text is off, texts cannot be edited here."),
        ViewerHudButton.Path => ("Motion Path", global::SparkyEdit.Features.ShortcutRegistry.Viewer.HintFor(ViewerShortcutAction.TogglePath), s.PathMode
            ? (s.PathEdit
                ? "Editing the path: drag a point to move it. Click a point to show its handles, then drag a handle to bend the curve next to it (Alt+click a handle: automatic again). While dragging a point: Shift = keep to a straight line, Ctrl = no snapping, Alt = fine control. A handle: Shift = 45° steps, Ctrl = keep its length, Alt = fine control. W makes the selected points sharp, V rounds their corners (move the mouse for how much). No point is added here: place the picture at another time for that. E: back to placing. Esc: back to placing."
                : "Place the picture: every move, turn or resize keys its pose (Position, Rotation, Scale) at the playhead. Play, then click the picture to stop on a frame and place it again. Click a path point to move it or to bend the curve with its handles (Shift: straight line / 45° steps, Ctrl: no snap / keep handle length, Alt: fine control). B: the path is " + (s.PathRound ? "rounded, click B for straight" : "straight, click B for rounded") + ". E: edit the path. Esc: leave.")
            : "Place a picture, play, place it again: each placement is a keyframe and the path between them is drawn on the picture (round or straight)."),
        ViewerHudButton.Particle => ("Particle", global::SparkyEdit.Features.ShortcutRegistry.Viewer.HintFor(ViewerShortcutAction.ToggleParticle), s.ParticleMode
            ? "Shape the emitter of the selected particle clip on the picture. Drag inside the shape to move it, a square to resize it (Alt: around the middle), the knob at the end of the arrow to turn the direction (Shift: 15° steps), the small diamonds on the cone to open or close the spread (Shift: 5° steps). Pick the shape with the buttons below. Esc: leave."
            : "Shape where the particles are born: the emitter, its direction and its spread are drawn on the picture and can be dragged."),
        ViewerHudButton.Mask => ("Mask", global::SparkyEdit.Features.ShortcutRegistry.Viewer.HintFor(ViewerShortcutAction.ToggleMask), s.MaskMode
            ? "Shape the mask of the selected clip's effect on the picture. Drag inside to move it, a square to resize it (Alt: around the middle), the knob above to rotate it (Shift: 15\u00B0 steps), the diamond on the bottom edge to round a rectangle's corners. Changes are keyframed like the Effect Controls fields."
            : "Choose where an effect shows: a rectangle, an ellipse or a freehand shape, drawn on the picture and dragged into place. Every effect has a mask."),
        ViewerHudButton.Track => ("Track", global::SparkyEdit.Features.ShortcutRegistry.Viewer.HintFor(ViewerShortcutAction.ToggleTrack), s.TrackMode
            ? "Click the thing to follow on the picture (a logo, a face, a corner). Pause on a frame where it is clearly visible. Esc: leave. Then press Track in the Track tab."
            : "Pick a point on the picture of the selected video clip and follow it through the clip. The Track tab tracks it and pins another clip to it."),
        ViewerHudButton.MaskRectangle => ("Mask: Rectangle", null, "The effect shows inside a rectangle. Click again to switch the mask off."),
        ViewerHudButton.MaskEllipse => ("Mask: Ellipse", null, "The effect shows inside an ellipse. Click again to switch the mask off."),
        ViewerHudButton.MaskCustom => ("Mask: Custom", null, "The effect shows inside a shape of your own. Drag its points; Alt+click on the picture adds a point (up to 32). Click again to switch the mask off."),
        ViewerHudButton.ShapePoint => ("Emitter: Point", null, "Every particle is born in one point."),
        ViewerHudButton.ShapeLine => ("Emitter: Line", null, "Particles are born along a horizontal line. Drag its end squares to set the length."),
        ViewerHudButton.ShapeDisc => ("Emitter: Circle", null, "Particles are born inside a circle (or on its rim: see Fill). Drag a square to set its radius."),
        ViewerHudButton.ShapeBox => ("Emitter: Box", null, "Particles are born inside a box. Drag a side or a corner to resize it (Alt: around the middle)."),
        ViewerHudButton.ShapeSphere => ("Emitter: Sphere", null, "Particles are born inside a ball (or on its skin: see Fill). Drag a square to set its radius."),
        ViewerHudButton.ShapeCone => ("Emitter: Cone", null, "Particles are born inside a cone along the arrow. Drag the squares to set the width of its near and far end and its length (Shift on the far end: a point)."),
        ViewerHudButton.PivotMode => ("Pivot: " + (s.Median ? "Median Point" : "Individual Origins"), global::SparkyEdit.Features.ShortcutRegistry.Viewer.HintFor(ViewerShortcutAction.TogglePivot), s.Median ? "The selection turns and scales as one element. Click for Individual Origins." : "Every clip turns and scales around its own origin. Click for Median Point."),
        ViewerHudButton.Space => ("Space: " + (s.Local ? "Local" : "Global"), global::SparkyEdit.Features.ShortcutRegistry.Viewer.HintFor(ViewerShortcutAction.ToggleSpace), s.Local ? "Move / rotate along the object's own axes. Click for Global." : "Move / rotate along the canvas axes. Click for Local."),
        ViewerHudButton.Snap => ("Snap: " + (s.Snap ? "On" : "Off"), global::SparkyEdit.Features.ShortcutRegistry.Viewer.HintFor(ViewerShortcutAction.ToggleSnapping), "Snap to the viewport edges and to other elements. Hold Ctrl to ignore it."),
        ViewerHudButton.Fit => ("Fit", global::SparkyEdit.Features.ShortcutRegistry.Viewer.HintFor(ViewerShortcutAction.ResetView), "Show the whole picture in the window (zoom 100%, no pan). Mouse wheel: zoom, middle button: pan."),
        _ => (string.Empty, null, string.Empty),
    };

    /// <summary>The tooltip of the hovered button.</summary>
    public void BuildTip(ViewerHudState s, float scale)
    {
        if (s.Hover is not { } hovered)
        {
            if (Tip.Present)
            {
                Tip.Present = false;
                Tip.Remove = true;
            }
            return;
        }

        (string title, string? key, string text) = TipText(hovered, s);
        StackPanel head = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
        head.Children.Add(new TextBlock { Text = title, Foreground = B("#ffffff"), FontFamily = Font, FontSize = 12.5, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        if (key != null)
        {
            head.Children.Add(new Border
            {
                Background = B("#26262e"),
                BorderBrush = B("#3a3a45"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = key, Foreground = B("#cbd5e1"), FontFamily = Font, FontSize = 10.5, FontWeight = FontWeight.SemiBold },
            });
        }

        StackPanel col = new() { Spacing = 3 };
        col.Children.Add(head);
        col.Children.Add(new TextBlock { Text = text, Foreground = B("#9ca3af"), FontFamily = Font, FontSize = 11, MaxWidth = 230, TextWrapping = TextWrapping.Wrap });

        Border card = new()
        {
            Background = B("#f2101014"),
            BorderBrush = B("#3a3a45"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 7),
            Child = col,
        };
        Rasterize(card, scale, Tip);
    }

    /// <summary>The performance read-out: the fps on top, then one line per fact (asset, decode / present time, GPU).</summary>
    public void BuildPerf(string fps, string info, float scale)
    {
        StackPanel col = new() { Spacing = 2, MinWidth = 150 };
        col.Children.Add(new TextBlock { Text = fps, Foreground = B("#ffffff"), FontFamily = Mono, FontSize = 12, FontWeight = FontWeight.SemiBold });
        foreach (string line in info.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            col.Children.Add(new TextBlock { Text = line, Foreground = B("#9ca3af"), FontFamily = Mono, FontSize = 11.5 });

        Border card = new()
        {
            Background = B("#cc101014"),
            BorderBrush = B("#3a3a45"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(9, 6),
            Child = col,
        };
        Rasterize(card, scale, Perf);
    }

    public void HidePerf()
    {
        if (Perf.Present)
        {
            Perf.Present = false;
            Perf.Remove = true;
        }
    }

    // ---------------------------------------------------------------- raster ----------------------------------------------------------------

    private static unsafe void Rasterize(Control root, float scale, HudImage target)
    {
        root.Measure(Size.Infinity);
        Size size = root.DesiredSize;
        root.Arrange(new Rect(size));

        int pw = Math.Max(1, (int)Math.Ceiling(size.Width * scale));
        int ph = Math.Max(1, (int)Math.Ceiling(size.Height * scale));
        using RenderTargetBitmap bitmap = new(new PixelSize(pw, ph), new Vector(96.0 * scale, 96.0 * scale));
        bitmap.Render(root);

        byte[] pixels = new byte[pw * ph * 4];
        fixed (byte* p = pixels)
            bitmap.CopyPixels(new PixelRect(0, 0, pw, ph), (IntPtr)p, pixels.Length, pw * 4);

        // Avalonia renders premultiplied alpha, the renderer blends straight alpha
        for (int i = 0; i < pixels.Length; i += 4)
        {
            int a = pixels[i + 3];
            if (a is > 0 and < 255)
            {
                pixels[i] = (byte)Math.Min(255, pixels[i] * 255 / a);
                pixels[i + 1] = (byte)Math.Min(255, pixels[i + 1] * 255 / a);
                pixels[i + 2] = (byte)Math.Min(255, pixels[i + 2] * 255 / a);
            }
        }

        target.Pixels = pixels;
        target.Width = pw;
        target.Height = ph;
        target.Upload = true;
        target.Present = true;
        target.Remove = false;
    }
}
