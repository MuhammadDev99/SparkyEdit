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
using System.Linq;

/// <summary>The buttons of the viewer's toolbar (top left corner of the picture).</summary>
internal enum ViewerHudButton { Move, Resize, Rotate, CornerPin, Pivot, Text, Path, Particle, Mask, Track, MaskRectangle, MaskEllipse, MaskCustom, ShapePoint, ShapeLine, ShapeDisc, ShapeBox, ShapeSphere, ShapeCone, PivotMode, Group, Space, Snap, SafeGuides, Fit, More, PivotElement, PivotShared }

/// <summary>What the toolbar shows.</summary>
internal readonly record struct ViewerHudState(ScreenElementControlType Controls, bool Median, bool Local, bool Snap, ViewerHudButton? Hover, bool PathMode = false, bool PathRound = true, bool PathEdit = false, bool Zoomed = false, bool ParticleMode = false, int EmitterShape = -1, bool MaskMode = false, int MaskShape = -1, bool TrackMode = false, bool MoreOpen = false, int MaxHeight = 0, int Opacity = 100, int Group = -1, int PivotTarget = -1, bool SafeGuides = false)
{
    public string Key => $"{(int)Controls}|{Median}|{Local}|{Snap}|{Hover}|{PathMode}|{PathRound}|{PathEdit}|{Zoomed}|{ParticleMode}|{EmitterShape}|{MaskMode}|{MaskShape}|{TrackMode}|{MoreOpen}|{MaxHeight / 8}|{Opacity}|{Group}|{PivotTarget}|{SafeGuides}";
}

/// <summary>
/// The viewer's toolbar and tooltip, drawn like the scene viewer's: the Avalonia controls are laid out off screen, rendered into a bitmap and handed to the
/// native renderer, which draws the bitmap over the picture (the viewer is a native window, so real controls could never be shown on top of it).
/// Buttons are hit tested with the rectangles the layout produced.
/// </summary>
internal sealed class ViewerHud
{
    private static readonly FontFamily Font = new("Segoe UI, Inter, Roboto, sans-serif");

    private static IBrush B(string hex) => HudTheme.Solid(hex);

    private readonly List<(HudImage Image, ViewerHudButton Id, float X, float Y, float W, float H)> _buttons = [];

    public readonly HudImage Toolbar = new();
    public readonly HudImage PivotSide = new(); // the two buttons beside the toolbar while the Pivot tool is on a Median Point shared transform: the element's pivot | the shared transform's pivot
    public readonly HudImage More = new(); // the flyout of the buttons that do not fit under the toolbar
    public readonly HudImage Tip = new();
    public readonly HudImage Perf = new(); // the performance read-out in the top right corner (Settings > Viewer)

    private static readonly FontFamily Mono = new("Consolas, Cascadia Mono, monospace");

    /// <summary>True when the pixel is over the toolbar; <paramref name="button"/> is the button under it (null between buttons).</summary>
    public bool HitToolbar(float x, float y, out ViewerHudButton? button)
    {
        button = null;
        return HitImage(Toolbar, x, y, ref button) || HitImage(PivotSide, x, y, ref button) || HitImage(More, x, y, ref button);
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

    private enum Ico { Move, Resize, Rotate, Pin, Pivot, PivotMedian, PivotIndividual, Group, World, Local, Snap, SafeGuides, Text, Path, Particle, ShapePoint, ShapeLine, ShapeDisc, ShapeBox, ShapeSphere, ShapeCone, Mask, MaskEllipse, MaskCustom, Fit, Track, More, PivotElement, PivotShared }

    private static (string Path, (double X, double Y, double R)[] Dots) S(string path, params (double X, double Y, double R)[] dots) => (path, dots);

    private static (string Path, (double X, double Y, double R)[] Dots) Shape(Ico ico) => ico switch
    {
        // The Particle tool: an emitter (the mouth) with a plume of particles rising from it
        Ico.Particle => S("M4.5 14H11.5", (8, 11.2, 1.5), (5.8, 7.6, 1.8), (10.4, 7.2, 1.3), (8.2, 3.6, 1.7), (11.6, 3.2, 0.8)),
        // The Mask tool: a picture square with a round cut-out; its shapes: rectangle (the Box icon), ellipse, a polygon with its points
        Ico.Mask => S("M2 2.5H10V10.5H2Z M6.2 10A3.8 3.8 0 1 1 13.8 10A3.8 3.8 0 1 1 6.2 10Z"),
        // The Track tool: a ring with cross hairs and a dot in the middle (the point to follow)
        // a small target with the trail of dots it leaves behind
        Ico.Track => S("M8.3 5.5A2.2 2.2 0 1 1 12.7 5.5A2.2 2.2 0 1 1 8.3 5.5Z", (10.5, 5.5, 0.8), (6.8, 9.2, 1.2), (4.2, 11.8, 0.9), (2.3, 13.7, 0.6)),
        Ico.MaskEllipse => S("M2 8A6 4.2 0 1 1 14 8A6 4.2 0 1 1 2 8Z"),
        Ico.MaskCustom => S("M3 5L9 2.5L13.5 7L10.5 13.5L4 11Z", (3, 5, 1.5), (9, 2.5, 1.5), (13.5, 7, 1.5), (10.5, 13.5, 1.5), (4, 11, 1.5)),
        Ico.ShapePoint => S("M8 2.5V5.2 M8 10.8V13.5 M2.5 8H5.2 M10.8 8H13.5", (8, 8, 1.8)),
        Ico.ShapeLine => S("M2.5 8H13.5", (2.5, 8, 1.5), (13.5, 8, 1.5)),
        Ico.ShapeDisc => S("M2.5 8A5.5 5.5 0 1 1 13.5 8A5.5 5.5 0 1 1 2.5 8Z"),
        Ico.ShapeBox => S("M2.8 4.5H13.2V11.5H2.8Z"),
        Ico.ShapeSphere => S("M2.5 8A5.5 5.5 0 1 1 13.5 8A5.5 5.5 0 1 1 2.5 8Z M2.5 8A5.5 2 0 0 0 13.5 8"),
        Ico.ShapeCone => S("M6.5 13.5H9.5L13.5 3H2.5Z"),
        Ico.More => S("M8 8", (3.5, 8, 1.3), (8, 8, 1.3), (12.5, 8, 1.3)),
        Ico.SafeGuides => S("M2 3H14V13H2Z M4.5 5.2H11.5V10.8H4.5Z M8 6.8V9.2 M6.8 8H9.2"),
        Ico.Fit => S("M2.5 6V2.5H6 M10 2.5H13.5V6 M13.5 10V13.5H10 M6 13.5H2.5V10 M5.5 5.5H10.5V10.5H5.5Z"),
        Ico.Move => S("M8 2V14 M2 8H14 M6.2 3.8L8 2L9.8 3.8 M6.2 12.2L8 14L9.8 12.2 M3.8 6.2L2 8L3.8 9.8 M12.2 6.2L14 8L12.2 9.8"),
        Ico.Resize => S("M9.5 2.5H13.5V6.5 M13.5 2.5L9 7 M6.5 13.5H2.5V9.5 M2.5 13.5L7 9"),
        Ico.Rotate => S("M13.2 8A5.2 5.2 0 1 1 11.7 4.3 M13.4 2.2V5.4H10.2"),
        Ico.Pin => S("M3 4L12.5 2.8L13.3 12.2L2.8 13Z", (3, 4, 1.7), (12.5, 2.8, 1.7), (13.3, 12.2, 1.7), (2.8, 13, 1.7)),
        Ico.Pivot => S("M3.5 8A4.5 4.5 0 1 1 12.5 8A4.5 4.5 0 1 1 3.5 8Z M8 1.5V3.5 M8 12.5V14.5 M1.5 8H3.5 M12.5 8H14.5", (8, 8, 1.3)),
        Ico.PivotMedian => S("M2.5 5.5V2.5H5.5 M10.5 2.5H13.5V5.5 M13.5 10.5V13.5H10.5 M5.5 13.5H2.5V10.5", (8, 8, 1.9)),
        Ico.Group => S("M2.5 2.5H9V9H2.5Z M7 7H13.5V13.5H7Z", (5.75, 5.75, 1.1), (10.25, 10.25, 1.1)),
        Ico.PivotIndividual => S("M2 2.5H7V7.5H2Z M9 8.5H14V13.5H9Z", (4.5, 5, 1.2), (11.5, 11, 1.2)),
        // The Pivot tool's target: one element's own pivot (a single picture with its dot) / the shared transform's pivot (the group's two pictures with ONE dot between them)
        Ico.PivotElement => S("M3.5 3.5H12.5V12.5H3.5Z", (8, 8, 1.8)),
        Ico.PivotShared => S("M2 2H8.5V8.5H2Z M7.5 7.5H14V14H7.5Z", (8, 8, 1.8)),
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
        bool light = global::SparkyEdit.Themes.ThemeColors.IsLight;
        IBrush bg = Brushes.Transparent;
        string border = "#00000000", fg = light ? "#4b5563" : "#8b93a1";
        if (toggle)
        {
            bg = B(light ? "#e0f2fe" : "#10222c");
            border = light ? "#7dd3fc" : "#164e63";
            fg = light ? "#0284c7" : "#38bdf8";
        }
        if (hover)
        {
            bg = B(light ? "#e5e7eb" : "#2a2a33");
            border = light ? "#cbd5e1" : "#3d3d49";
            fg = light ? "#111827" : "#ffffff";
        }
        if (active) { bg = B(HudTheme.Accent); border = HudTheme.Accent; fg = "#ffffff"; }
        if (pin) { bg = B(HudTheme.Pin); border = HudTheme.Pin; fg = "#ffffff"; }

        return new Border
        {
            Width = HudTheme.ButtonW,
            Height = HudTheme.ButtonH,
            Background = bg,
            BorderBrush = B(border),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(HudTheme.ButtonRadius),
            Child = new Panel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Children = { Icon(ico, B(fg), HudTheme.IconSize) } },
        };
    }

    public void BuildToolbar(ViewerHudState s, float scale)
    {
        bool light = global::SparkyEdit.Themes.ThemeColors.IsLight;
        bool H(ViewerHudButton b) => s.Hover == b;
        bool On(ScreenElementControlType t) => (s.Controls & t) != 0;

        // groups: Move / Resize / Rotate | Corner Pin / Pivot / Text | Motion Path | Particle (+ emitter shapes) | Mask (+ mask shapes) | pivot mode / space | snap | fit (there is no camera button: the camera is the Camera clip on the timeline)
        HashSet<ViewerHudButton> groupStart = [ViewerHudButton.CornerPin, ViewerHudButton.Path, ViewerHudButton.Particle, ViewerHudButton.Mask, ViewerHudButton.Group, ViewerHudButton.PivotMode, ViewerHudButton.Snap, ViewerHudButton.Fit];
        List<(ViewerHudButton Id, Border Control, bool Lit)> list = [];
        void Add(ViewerHudButton id, Ico ico, bool active, bool pin = false, bool toggle = false) =>
            list.Add((id, MakeButton(ico, active, pin, toggle, H(id)), active || pin));

        Add(ViewerHudButton.Move, Ico.Move, On(ScreenElementControlType.Move));
        Add(ViewerHudButton.Resize, Ico.Resize, On(ScreenElementControlType.Resize));
        Add(ViewerHudButton.Rotate, Ico.Rotate, On(ScreenElementControlType.Rotate));
        Add(ViewerHudButton.CornerPin, Ico.Pin, false, pin: On(ScreenElementControlType.CornerPin));
        Add(ViewerHudButton.Pivot, Ico.Pivot, On(ScreenElementControlType.Pivot));
        Add(ViewerHudButton.Text, Ico.Text, On(ScreenElementControlType.Text));
        Add(ViewerHudButton.Path, Ico.Path, s.PathMode);
        Add(ViewerHudButton.Particle, Ico.Particle, s.ParticleMode);
        Add(ViewerHudButton.Mask, Ico.Mask, s.MaskMode);
        Add(ViewerHudButton.Track, Ico.Track, s.TrackMode);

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
                Add(id, icon, s.MaskShape == shape);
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
                Add(id, icon, lit);
            }
        }

        if (s.Group >= 0)
            Add(ViewerHudButton.Group, Ico.Group, s.Group == 1); // only while a selected clip has a shared transform
        Add(ViewerHudButton.PivotMode, s.Median ? Ico.PivotMedian : Ico.PivotIndividual, false, toggle: true);
        Add(ViewerHudButton.Space, s.Local ? Ico.Local : Ico.World, false, toggle: true);
        Add(ViewerHudButton.Snap, Ico.Snap, s.Snap);
        Add(ViewerHudButton.SafeGuides, Ico.SafeGuides, s.SafeGuides);
        Add(ViewerHudButton.Fit, Ico.Fit, false, toggle: s.Zoomed);

        // What does not fit under the toolbar moves into the flyout of the "more" button
        bool[] dividers = [.. list.Select(b => groupStart.Contains(b.Id))];
        int shown = HudTheme.Fit(dividers, s.MaxHeight);
        bool overflow = shown < list.Count;
        List<(ViewerHudButton Id, Border Control)> inBar = [.. list.Take(shown).Select(b => (b.Id, b.Control))];
        if (overflow)
        {
            bool hiddenLit = list.Skip(shown).Any(b => b.Lit);
            inBar.Add((ViewerHudButton.More, MakeButton(Ico.More, s.MoreOpen || hiddenLit, false, false, H(ViewerHudButton.More))));
        }

        bool[] barDividers = [.. dividers.Take(shown), .. (overflow ? new[] { false } : Array.Empty<bool>())];
        Border root = Card(HudTheme.Strip([.. inBar.Select(b => (Control)b.Control)], barDividers, light));
        Rasterize(root, scale, Toolbar, s.Opacity / 100.0);
        RecordButtons(Toolbar, root, [.. inBar], scale);

        // The flyout: only while it is open, and only while something is hidden
        _buttons.RemoveAll(b => ReferenceEquals(b.Image, More));
        if (overflow && s.MoreOpen)
        {
            var hidden = list.Skip(shown).ToArray();
            Border flyout = Card(HudTheme.Strip([.. hidden.Select(h => (Control)h.Control)], [.. dividers.Skip(shown)], light));
            Rasterize(flyout, scale, More);
            RecordButtons(More, flyout, [.. hidden.Select(h => (h.Id, h.Control))], scale);
        }
        else if (More.Present)
        {
            More.Present = false;
            More.Remove = true;
        }
    }

    /// <summary>The side panel next to the toolbar: pick which pivot the Pivot tool edits (the element's own, or the shared transform's). Only while <see cref="ViewerHudState.PivotTarget"/> is 0 or 1.</summary>
    public void BuildPivotSide(ViewerHudState s, float scale)
    {
        _buttons.RemoveAll(b => ReferenceEquals(b.Image, PivotSide));
        if (s.PivotTarget < 0)
        {
            if (PivotSide.Present)
            {
                PivotSide.Present = false;
                PivotSide.Remove = true;
            }
            return;
        }

        bool light = global::SparkyEdit.Themes.ThemeColors.IsLight;
        (ViewerHudButton Id, Border Control)[] buttons =
        [
            (ViewerHudButton.PivotElement, MakeButton(Ico.PivotElement, s.PivotTarget == 0, false, false, s.Hover == ViewerHudButton.PivotElement)),
            (ViewerHudButton.PivotShared, MakeButton(Ico.PivotShared, s.PivotTarget == 1, false, false, s.Hover == ViewerHudButton.PivotShared)),
        ];
        Border root = Card(HudTheme.Strip([.. buttons.Select(b => (Control)b.Control)], [false, false], light));
        Rasterize(root, scale, PivotSide, s.Opacity / 100.0);
        RecordButtons(PivotSide, root, buttons, scale);
    }

    private static Border Card(Control child) => new()
    {
        Background = HudTheme.CardFill(global::SparkyEdit.Themes.ThemeColors.IsLight),
        BorderBrush = HudTheme.CardBorder(global::SparkyEdit.Themes.ThemeColors.IsLight),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(HudTheme.CardRadius),
        Padding = new Thickness(HudTheme.Pad),
        Child = child,
    };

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
        ViewerHudButton.Group => ("Edit group: " + (s.Group == 1 ? "On" : "Off"), null, s.Group == 1 ? "Move, turn and resize act on the whole shared transform of the selected clips, not on one clip. Click to work on a single clip again." : "The selected clips share a transform. Click to move, turn and resize the whole group from the viewer."),
        ViewerHudButton.PivotMode when s.Group == 1 => ("Pivot: " + (s.Median ? "Median Point" : "Group Pivot"), global::SparkyEdit.Features.ShortcutRegistry.Viewer.HintFor(ViewerShortcutAction.TogglePivot), s.Median ? "The group turns and scales about the middle of its box. Click for the group's own pivot." : "The group turns and scales about its own pivot (the dot; drag it to move it). Click for the middle of the box."),
        ViewerHudButton.PivotMode => ("Pivot: " + (s.Median ? "Median Point" : "Individual Origins"), global::SparkyEdit.Features.ShortcutRegistry.Viewer.HintFor(ViewerShortcutAction.TogglePivot), s.Median ? "The selection turns and scales as one element. Click for Individual Origins." : "Every clip turns and scales around its own origin. Click for Median Point."),
        ViewerHudButton.PivotElement => ("Element pivot", null, "The Pivot tool edits the Anchor Point of this one element (select a single clip)."),
        ViewerHudButton.PivotShared => ("Shared Transform pivot", null, "The Pivot tool edits the Anchor Point of the shared transform: the one point its clips turn and scale about."),
        ViewerHudButton.Space => ("Space: " + (s.Local ? "Local" : "Global"), global::SparkyEdit.Features.ShortcutRegistry.Viewer.HintFor(ViewerShortcutAction.ToggleSpace), s.Local ? "Move / rotate along the object's own axes. Click for Global." : "Move / rotate along the canvas axes. Click for Local."),
        ViewerHudButton.Snap => ("Snap: " + (s.Snap ? "On" : "Off"), global::SparkyEdit.Features.ShortcutRegistry.Viewer.HintFor(ViewerShortcutAction.ToggleSnapping), "Snap to the viewport edges and to other elements. Hold Ctrl to ignore it."),
        ViewerHudButton.SafeGuides => ("Safe Guides", null, "Show action safe (90%), title safe (80%) and centre crosshair guides over the viewport."),
        ViewerHudButton.More => ("More", null, "The tools that do not fit in the height of this window."),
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

        bool light = global::SparkyEdit.Themes.ThemeColors.IsLight;
        (string title, string? key, string text) = TipText(hovered, s);
        StackPanel head = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
        head.Children.Add(new TextBlock { Text = title, Foreground = B(light ? "#111827" : "#ffffff"), FontFamily = Font, FontSize = 12.5, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        if (key != null)
        {
            head.Children.Add(new Border
            {
                Background = B(light ? "#eef0f4" : "#26262e"),
                BorderBrush = B(light ? "#cbd5e1" : "#3a3a45"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(2),
                Padding = new Thickness(4, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = key, Foreground = B(light ? "#334155" : "#cbd5e1"), FontFamily = Font, FontSize = 10.5, FontWeight = FontWeight.SemiBold },
            });
        }

        StackPanel col = new() { Spacing = 3 };
        col.Children.Add(head);
        col.Children.Add(new TextBlock { Text = text, Foreground = B(light ? "#4b5563" : "#9ca3af"), FontFamily = Font, FontSize = 11, MaxWidth = 230, TextWrapping = TextWrapping.Wrap });

        Border card = new()
        {
            Background = B(light ? "#f5ffffff" : "#f2101014"),
            BorderBrush = B(light ? "#cbd5e1" : "#3a3a45"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 5),
            Child = col,
        };
        Rasterize(card, scale, Tip);
    }

    /// <summary>The performance read-out: the fps on top, then one line per fact (asset, decode / present time, GPU).</summary>
    public void BuildPerf(string fps, string info, float scale)
    {
        bool light = global::SparkyEdit.Themes.ThemeColors.IsLight;
        StackPanel col = new() { Spacing = 2, MinWidth = 150 };
        col.Children.Add(new TextBlock { Text = fps, Foreground = B(light ? "#111827" : "#ffffff"), FontFamily = Mono, FontSize = 12, FontWeight = FontWeight.SemiBold });
        foreach (string line in info.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            col.Children.Add(new TextBlock { Text = line, Foreground = B(light ? "#4b5563" : "#9ca3af"), FontFamily = Mono, FontSize = 11.5 });

        Border card = new()
        {
            Background = B(light ? "#e6ffffff" : "#cc101014"),
            BorderBrush = B(light ? "#cbd5e1" : "#3a3a45"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 5),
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

    private static unsafe void Rasterize(Control root, float scale, HudImage target, double opacity = 1.0)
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
            if (opacity < 1.0)
                pixels[i + 3] = (byte)(a * opacity); // straight alpha: only the alpha is scaled
        }

        target.Pixels = pixels;
        target.Width = pw;
        target.Height = ph;
        target.Upload = true;
        target.Present = true;
        target.Remove = false;
    }
}
