namespace SparkyEdit.SceneViewerPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

/// <summary>The buttons of the scene viewer's toolbar and of its snap unit flyout.</summary>
internal enum HudButton { Move, Rotate, Scale, Pin, Origin, Pivot, Space, Snap, SnapOptions, Text, Path, Particle, Pose, More, MoveDown, MoveUp, RotateDown, RotateUp, ScaleDown, ScaleUp, PhysicsStart }

/// <summary>What the toolbar shows. <paramref name="PanelOpen"/>: the snap steps panel is shown (its own toggle next to the magnet).</summary>
internal readonly record struct HudState(int Tool, bool Median, bool Local, bool Snap, float SnapMove, float SnapRotate, float SnapScale, HudButton? Hover, bool PanelOpen, bool Text = false, bool PathMode = false, bool PathRound = true, bool PathEdit = false, bool Particle = false, bool PhysicsStart = false, bool Pose = false, bool MoreOpen = false, int MaxHeight = 0, int Opacity = 100)
{
    public string Key => $"{Tool}|{Median}|{Local}|{Snap}|{SnapMove}|{SnapRotate}|{SnapScale}|{Hover}|{PanelOpen}|{Text}|{PathMode}|{PathRound}|{PathEdit}|{Particle}|{PhysicsStart}|{Pose}|{MoreOpen}|{MaxHeight / 8}|{Opacity}";
}

/// <summary>
/// The look shared by the viewer toolbars (flat solid fills, small corner radius, compact buttons) and the arithmetic of their overflow: when the buttons do not fit
/// in the height of the window, the last ones move into a flyout that the "more" button opens.
/// </summary>
internal static class HudTheme
{
    public const double ButtonW = 28, ButtonH = 26, IconSize = 15, ButtonRadius = 3, CardRadius = 4, Pad = 3, Spacing = 1, DividerMargin = 3, EdgeMargin = 12;
    public const string Accent = "#2563eb", Pin = "#ea580c";

    private static double DividerH => 1 + 2 * DividerMargin;

    /// <summary>The opacity (percent) of the toolbar: full while the mouse is over it (or its flyout is open), otherwise what Settings > Viewer asks for.</summary>
    public static int Opacity(bool over)
    {
        if (over)
            return 100;
        return global::SparkyEdit.Features.SettingsStore.Instance.Current.ViewerToolbar switch
        {
            global::SparkyEdit.Features.ViewerToolbarVisibility.Faded => 35,
            global::SparkyEdit.Features.ViewerToolbarVisibility.Hidden => 0,
            _ => 100,
        };
    }

    public static IBrush Solid(string hex) => new SolidColorBrush(Color.Parse(hex));

    public static IBrush CardFill(bool light) => Solid(light ? "#ffffff" : "#18181d");

    public static IBrush CardBorder(bool light) => Solid(light ? "#d0d3dc" : "#30303a");

    public static Border Divider(bool light) => new()
    {
        Width = 14,
        Height = 1,
        Background = Solid(light ? "#d8dbe3" : "#30303a"),
        Margin = new Thickness(0, DividerMargin),
        HorizontalAlignment = HorizontalAlignment.Center,
    };

    /// <summary>A vertical strip of buttons; <paramref name="dividerBefore"/> starts a new group (never drawn above the first button).</summary>
    public static StackPanel Strip(IReadOnlyList<Control> controls, IReadOnlyList<bool> dividerBefore, bool light)
    {
        StackPanel bar = new() { Orientation = Orientation.Vertical, Spacing = Spacing };
        for (int i = 0; i < controls.Count; i++)
        {
            bar.Children.Add(controls[i]); // no divider lines between the groups: flat and compact
        }
        return bar;
    }

    private static double Height(IReadOnlyList<bool> dividerBefore, int count, bool more)
    {
        int children = 0;
        double h = 0;
        for (int i = 0; i < count; i++)
        {
            h += ButtonH;
            children++;
        }
        if (more)
        {
            h += ButtonH;
            children++;
        }
        return h + Spacing * Math.Max(0, children - 1);
    }

    /// <summary>How many buttons the toolbar shows: all of them when they fit in <paramref name="maxHeight"/> (device independent pixels of the window), otherwise as many as fit next to the "more" button.</summary>
    public static int Fit(IReadOnlyList<bool> dividerBefore, double maxHeight)
    {
        double budget = maxHeight - 2 * EdgeMargin - 2 * Pad - 2; // the gap above and below, the padding and the border of the card
        if (maxHeight <= 0 || Height(dividerBefore, dividerBefore.Count, false) <= budget)
            return dividerBefore.Count;
        int n = dividerBefore.Count - 1;
        while (n > 1 && Height(dividerBefore, n, true) > budget)
            n--;
        return Math.Max(1, n);
    }
}

/// <summary>One HUD picture: BGRA pixels (straight alpha) the native renderer draws 1:1 over the 3D world, plus where it sits in the window.</summary>
internal sealed class HudImage
{
    public byte[]? Pixels;
    public int Width, Height, X, Y;
    public bool Upload; // pixels changed: send them
    public bool Moved;  // only the position changed
    public bool Remove; // was shown, is hidden now: tell the renderer once
    public bool Present;
}

/// <summary>
/// Rasterizes the toolbar, its snap unit flyout and the tooltip into bitmaps. The Avalonia controls are never put on screen: they are laid out off screen,
/// rendered into a bitmap and handed to SceneRenderer.dll, which draws the bitmap inside the 3D window. Buttons are hit tested with the rectangles the layout produced.
/// </summary>
internal sealed class SceneHud
{
    private static readonly FontFamily Font = new("Segoe UI, Inter, Roboto, sans-serif");
    private static readonly FontFamily Mono = new("Consolas, Cascadia Mono, monospace");

    private static IBrush B(string hex) => HudTheme.Solid(hex);

    private readonly List<(HudImage Image, HudButton Id, float X, float Y, float W, float H)> _buttons = [];

    public readonly HudImage Toolbar = new();
    public readonly HudImage SnapBar = new();
    public readonly HudImage More = new(); // the flyout of the buttons that do not fit under the toolbar
    public readonly HudImage Tip = new();
    public readonly HudImage Stats = new();

    /// <summary>True when the pixel is over the toolbar or the snap steps panel; <paramref name="button"/> is the button under it (null between buttons).</summary>
    public bool HitToolbar(float x, float y, out HudButton? button)
    {
        button = null;
        return HitImage(Toolbar, x, y, ref button) || HitImage(More, x, y, ref button) || HitImage(SnapBar, x, y, ref button);
    }

    private static bool Inside(HudImage t, float x, float y) =>
        t.Present && x >= t.X && y >= t.Y && x < t.X + t.Width && y < t.Y + t.Height;

    private bool HitImage(HudImage t, float x, float y, ref HudButton? button)
    {
        if (!Inside(t, x, y))
            return false;
        foreach ((HudImage image, HudButton id, float bx, float by, float bw, float bh) in _buttons)
        {
            if (!ReferenceEquals(image, t))
                continue;
            if (x >= t.X + bx && x < t.X + bx + bw && y >= t.Y + by && y < t.Y + by + bh)
            {
                button = id;
                break;
            }
        }
        return true;
    }

    /// <summary>The window pixel rectangle of a button (for placing the tooltip).</summary>
    public bool TryGetRect(HudButton id, out float x, out float y, out float w, out float h)
    {
        foreach ((HudImage image, HudButton bid, float bx, float by, float bw, float bh) in _buttons)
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

    private enum Ico { Move, Rotate, Scale, Pin, Origin, PivotMedian, PivotIndividual, World, Local, Snap, Sliders, Text, Path, Particle, PhysicsStart, Pose, More }

    /// <summary>Stroke icons on a 16 x 16 grid (round caps), plus filled dots (x, y, radius).</summary>
    private static (string[] Paths, (double X, double Y, double R)[] Dots) S(string path, params (double X, double Y, double R)[] dots) => ([path], dots);

    private static (string[] Paths, (double X, double Y, double R)[] Dots) Shape(Ico ico) => ico switch
    {
        Ico.Move => S("M8 2V14 M2 8H14 M6.2 3.8L8 2L9.8 3.8 M6.2 12.2L8 14L9.8 12.2 M3.8 6.2L2 8L3.8 9.8 M12.2 6.2L14 8L12.2 9.8"),
        Ico.Rotate => S("M13.2 8A5.2 5.2 0 1 1 11.7 4.3 M13.4 2.2V5.4H10.2"),
        Ico.Scale => S("M9.5 2.5H13.5V6.5 M13.5 2.5L9 7 M6.5 13.5H2.5V9.5 M2.5 13.5L7 9"),
        Ico.Pin => S("M3 4L12.5 2.8L13.3 12.2L2.8 13Z", (3, 4, 1.7), (12.5, 2.8, 1.7), (13.3, 12.2, 1.7), (2.8, 13, 1.7)),
        Ico.Origin => S("M3.5 8A4.5 4.5 0 1 1 12.5 8A4.5 4.5 0 1 1 3.5 8Z M8 1.5V3.5 M8 12.5V14.5 M1.5 8H3.5 M12.5 8H14.5", (8, 8, 1.3)),
        Ico.PivotMedian => S("M2.5 5.5V2.5H5.5 M10.5 2.5H13.5V5.5 M13.5 10.5V13.5H10.5 M5.5 13.5H2.5V10.5", (8, 8, 1.9)),
        Ico.PivotIndividual => S("M2 2.5H7V7.5H2Z M9 8.5H14V13.5H9Z", (4.5, 5, 1.2), (11.5, 11, 1.2)),
        Ico.World => S("M2 8A6 6 0 0 1 14 8A6 6 0 0 1 2 8Z M2 8H14 M8 2C5.6 4.2 5.6 11.8 8 14C10.4 11.8 10.4 4.2 8 2Z"),
        Ico.Local => S("M8 1.8L13.6 4.9V11.1L8 14.2L2.4 11.1V4.9Z M8 8V14.2 M8 8L2.4 4.9 M8 8L13.6 4.9"),
        Ico.Sliders => S("M2.5 4.5H13.5 M2.5 11.5H13.5", (5.5, 4.5, 1.9), (10.5, 11.5, 1.9)),
        Ico.More => S("M8 8", (3.5, 8, 1.3), (8, 8, 1.3), (12.5, 8, 1.3)),
        Ico.Text => S("M3 4.5V2.8H13V4.5 M8 2.8V13.2 M5.8 13.2H10.2"),
        Ico.Path => S("M2.5 12.5C5 12.5 4.5 3.5 8 3.5C11.5 3.5 11 12.5 13.5 12.5", (2.5, 12.5, 1.6), (8, 3.5, 1.6), (13.5, 12.5, 1.6)),
        // an emitter: its mouth at the bottom, the cone of the particles opening upwards, three particles in it
        Ico.Particle => S("M4.5 14H11.5", (8, 11.2, 1.5), (5.8, 7.6, 1.8), (10.4, 7.2, 1.3), (8.2, 3.6, 1.7), (11.6, 3.2, 0.8)),
        // a posed figure: head, spine, both arms and both legs
        Ico.Pose => S("M5.6 3.2A1.6 1.6 0 1 1 8.8 3.2A1.6 1.6 0 1 1 5.6 3.2Z M7.2 4.9V9 M7.2 6.2L3.8 8 M7.2 6.2L10.6 4.8 M7.2 9L5 13.6 M7.2 9L9.9 12.8", (3.8, 8, 0.9), (10.6, 4.8, 0.9), (5, 13.6, 0.9), (9.9, 12.8, 0.9)),
        // the start pose of a falling body: the ghost circle where it starts, the arrow of its fall under it
        Ico.PhysicsStart => S("M5.5 4A2.5 2.5 0 1 1 10.5 4A2.5 2.5 0 1 1 5.5 4Z M8 8.5V13.5 M5.8 11.3L8 13.5L10.2 11.3"),
        _ => S("M3.5 2.5V7.5A4.5 4.5 0 0 0 12.5 7.5V2.5H9.7V7.5A1.7 1.7 0 0 1 6.3 7.5V2.5Z M3.5 5H6.3 M9.7 5H12.5"),
    };

    private static Control Icon(Ico ico, IBrush brush, double size)
    {
        (string[] paths, (double X, double Y, double R)[] dots) = Shape(ico);
        Canvas canvas = new() { Width = 16, Height = 16 };
        foreach (string d in paths)
        {
            canvas.Children.Add(new Path
            {
                Data = StreamGeometry.Parse(d),
                Stroke = brush,
                StrokeThickness = 1.5,
                StrokeLineCap = PenLineCap.Round,
                StrokeJoin = PenLineJoin.Round,
            });
        }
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

    private static Border Card(Control child, Thickness padding, double radius)
    {
        bool light = global::SparkyEdit.Themes.ThemeColors.IsLight;
        return new Border
        {
            Background = HudTheme.CardFill(light),
            BorderBrush = HudTheme.CardBorder(light),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(radius),
            Padding = padding,
            Child = child,
        };
    }

    public void BuildToolbar(HudState s, float scale)
    {
        bool light = global::SparkyEdit.Themes.ThemeColors.IsLight;
        bool H(HudButton b) => s.Hover == b;
        // groups: transform tools | corner pin + origin | pivot + space | text editing + motion path + particle emitter + physics start pose | snap on/off + snap steps
        (HudButton Id, Border Control, bool Lit, bool Divider)[] all =
        [
            (HudButton.Move, MakeButton(Ico.Move, s.Tool == 0, false, false, H(HudButton.Move)), s.Tool == 0, false),
            (HudButton.Rotate, MakeButton(Ico.Rotate, s.Tool == 1, false, false, H(HudButton.Rotate)), s.Tool == 1, false),
            (HudButton.Scale, MakeButton(Ico.Scale, s.Tool == 2, false, false, H(HudButton.Scale)), s.Tool == 2, false),
            (HudButton.Pin, MakeButton(Ico.Pin, false, s.Tool == 3, false, H(HudButton.Pin)), s.Tool == 3, true),
            (HudButton.Origin, MakeButton(Ico.Origin, s.Tool == 4, false, false, H(HudButton.Origin)), s.Tool == 4, false),
            (HudButton.Pivot, MakeButton(s.Median ? Ico.PivotMedian : Ico.PivotIndividual, false, false, true, H(HudButton.Pivot)), false, true),
            (HudButton.Space, MakeButton(s.Local ? Ico.Local : Ico.World, false, false, true, H(HudButton.Space)), false, false),
            (HudButton.Text, MakeButton(Ico.Text, s.Text, false, false, H(HudButton.Text)), s.Text, true),
            (HudButton.Path, MakeButton(Ico.Path, s.PathMode, false, false, H(HudButton.Path)), s.PathMode, false),
            (HudButton.Particle, MakeButton(Ico.Particle, s.Particle, false, false, H(HudButton.Particle)), s.Particle, false),
            (HudButton.Pose, MakeButton(Ico.Pose, s.Pose, false, false, H(HudButton.Pose)), s.Pose, false),
            (HudButton.PhysicsStart, MakeButton(Ico.PhysicsStart, s.PhysicsStart, false, false, H(HudButton.PhysicsStart)), s.PhysicsStart, false),
            (HudButton.Snap, MakeButton(Ico.Snap, s.Snap, false, false, H(HudButton.Snap)), s.Snap, true),
            (HudButton.SnapOptions, MakeButton(Ico.Sliders, s.PanelOpen, false, false, H(HudButton.SnapOptions)), s.PanelOpen, false),
        ];

        // What does not fit under the toolbar moves into the flyout of the "more" button
        int shown = HudTheme.Fit([.. all.Select(a => a.Divider)], s.MaxHeight);
        bool overflow = shown < all.Length;
        List<(HudButton Id, Border Control)> inBar = [.. all.Take(shown).Select(a => (a.Id, a.Control))];
        if (overflow)
        {
            bool hiddenLit = all.Skip(shown).Any(a => a.Lit);
            inBar.Add((HudButton.More, MakeButton(Ico.More, s.MoreOpen || hiddenLit, false, false, H(HudButton.More))));
        }

        Border root = Card(HudTheme.Strip([.. inBar.Select(b => (Control)b.Control)], [.. all.Take(shown).Select(a => a.Divider), .. (overflow ? new[] { false } : Array.Empty<bool>())], light), new Thickness(HudTheme.Pad), HudTheme.CardRadius);
        Rasterize(root, scale, Toolbar, s.Opacity / 100.0);
        RecordButtons(Toolbar, root, [.. inBar], scale);

        // The flyout: only while it is open, and only while something is hidden
        _buttons.RemoveAll(b => ReferenceEquals(b.Image, More));
        if (overflow && s.MoreOpen)
        {
            (HudButton Id, Border Control, bool Lit, bool Divider)[] hidden = [.. all.Skip(shown)];
            Border flyout = Card(HudTheme.Strip([.. hidden.Select(h => (Control)h.Control)], [.. hidden.Select(h => h.Divider)], light), new Thickness(HudTheme.Pad), HudTheme.CardRadius);
            Rasterize(flyout, scale, More);
            RecordButtons(More, flyout, [.. hidden.Select(h => (h.Id, h.Control))], scale);
        }
        else if (More.Present)
        {
            More.Present = false;
            More.Remove = true;
        }
    }

    private void RecordButtons(HudImage image, Control root, (HudButton Id, Border Control)[] buttons, float scale)
    {
        _buttons.RemoveAll(b => ReferenceEquals(b.Image, image));
        foreach ((HudButton id, Border control) in buttons)
        {
            Point p = control.TranslatePoint(new Point(0, 0), root) ?? default;
            _buttons.Add((image, id, (float)(p.X * scale), (float)(p.Y * scale), (float)(control.Bounds.Width * scale), (float)(control.Bounds.Height * scale)));
        }
    }

    // ---------------------------------------------------------------- snap flyout ----------------------------------------------------------------

    private static Border StepButton(string label, bool hover)
    {
        bool light = global::SparkyEdit.Themes.ThemeColors.IsLight;
        return new Border
        {
            Background = B(light ? (hover ? "#e2e5ec" : "#eef0f4") : (hover ? "#2f2f39" : "#202027")),
            BorderBrush = B(light ? (hover ? "#b8becb" : "#d4d8e1") : (hover ? "#4b4b58" : "#2c2c35")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Width = 28,
            Height = 20,
            Child = new TextBlock
            {
                Text = label,
                Foreground = B(light ? (hover ? "#111827" : "#4b5563") : (hover ? "#ffffff" : "#9ca3af")),
                FontFamily = Font,
                FontSize = 14,
                FontWeight = FontWeight.Medium,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
    }

    /// <summary>
    /// The snap steps as a slim vertical panel next to the toolbar (top left) (shown with the toggle next to the magnet, independent of the snap switch):
    /// Move (world units), Rotate (degrees) and Scale (a step of the scale factor), each with a plus above and a minus under its value.
    /// The values turn grey while snap is off.
    /// </summary>
    public void BuildSnapBar(HudState s, float scale)
    {
        if (!s.PanelOpen)
        {
            _buttons.RemoveAll(b => ReferenceEquals(b.Image, SnapBar));
            if (SnapBar.Present)
            {
                SnapBar.Present = false;
                SnapBar.Remove = true;
            }
            return;
        }

        bool light = global::SparkyEdit.Themes.ThemeColors.IsLight;
        List<(HudButton Id, Border Control)> buttons = [];
        StackPanel col = new() { Spacing = 5, HorizontalAlignment = HorizontalAlignment.Center };
        string valueColor = s.Snap ? (light ? "#0284c7" : "#7dd3fc") : "#64748b";
        string sepColor = light ? "#d8dbe3" : "#30303a";

        col.Children.Add(new TextBlock { Text = "SNAP", Foreground = B(s.Snap ? (light ? "#2563eb" : "#60a5fa") : "#64748b"), FontFamily = Font, FontSize = 9.5, FontWeight = FontWeight.Bold, HorizontalAlignment = HorizontalAlignment.Center });

        void Group(Ico ico, string value, HudButton down, HudButton up)
        {
            Border minus = StepButton("\u2212", s.Hover == down), plus = StepButton("+", s.Hover == up);
            buttons.Add((down, minus));
            buttons.Add((up, plus));
            StackPanel group = new() { Spacing = 3, HorizontalAlignment = HorizontalAlignment.Center };
            group.Children.Add(new Panel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 1), Children = { Icon(ico, B("#6b7280"), 14) } });
            group.Children.Add(plus);
            group.Children.Add(new TextBlock { Text = value, Foreground = B(valueColor), FontFamily = Mono, FontSize = 12, MinWidth = 40, TextAlignment = TextAlignment.Center });
            group.Children.Add(minus);
            col.Children.Add(group);
        }

        Group(Ico.Move, Format(s.SnapMove), HudButton.MoveDown, HudButton.MoveUp);
        col.Children.Add(new Border { Height = 1, Background = B(sepColor), Margin = new Thickness(4, 1) });
        Group(Ico.Rotate, Format(s.SnapRotate) + "\u00b0", HudButton.RotateDown, HudButton.RotateUp);
        col.Children.Add(new Border { Height = 1, Background = B(sepColor), Margin = new Thickness(4, 1) });
        Group(Ico.Scale, "\u00d7" + Format(s.SnapScale), HudButton.ScaleDown, HudButton.ScaleUp);

        Border root = Card(col, new Thickness(5, 6), HudTheme.CardRadius);

        Rasterize(root, scale, SnapBar);
        RecordButtons(SnapBar, root, [.. buttons], scale);
    }

    private static string Format(float v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    // ---------------------------------------------------------------- tooltip ----------------------------------------------------------------

    private static (string Title, string? Key, string Text) TipText(HudButton b, HudState s) => b switch
    {
        HudButton.Move => ("Move", "1", "Drag the arrows or planes to translate."),
        HudButton.Rotate => ("Rotate", "2", "Drag the rings to rotate around the pivot."),
        HudButton.Scale => ("Scale", "3", "Drag a handle to scale along an axis or uniformly."),
        HudButton.Pin => ("Corner Pin Deform", "C", "Click a pin, then drag its arrows to warp the clip."),
        HudButton.Origin => ("Origin (Anchor Point)", "O", "Hold Shift to snap to the corners and the centre."),
        HudButton.Pivot => ("Pivot: " + (s.Median ? "Median" : "Individual"), "P", s.Median ? "The selection turns and scales around its shared centre. Click for Individual." : "Every clip turns and scales around its own pivot. Click for Median."),
        HudButton.Space => ("Space: " + (s.Local ? "Local" : "World"), "X", s.Local ? "Handles follow each clip's own axes. Click for World." : "Handles follow the world axes. Click for Local."),
        HudButton.Text => ("Edit Text: " + (s.Text ? "On" : "Off"), "T", "Click a text to type on it. Drag or double click to select letters, triple click for the line. Esc finishes."),
        HudButton.Path => ("Motion Path: " + (s.PathMode ? (s.PathEdit ? "Editing" : "On") : "Off"), "M", s.PathMode
            ? (s.PathEdit
                ? "Editing the path: drag a point to move it. Click a point to show its handles, then drag a handle to bend the curve next to it (Alt+click a handle: automatic again). Drag on empty space to select several points. While dragging a point: Shift = keep to one axis, Ctrl = invert the snap, Alt = fine control. A handle: Shift = move only this side, Ctrl = keep its length, Alt = fine control. G / S / R move, scale or turn the selected points, W makes them sharp, V rounds their corners (move the mouse for how much), Delete removes them. No point is added here: place the object at another time for that. E: back to placing. Esc: back to placing."
                : "Place the object: every move, turn or scale keys its pose at the playhead. Play, then click the scene to stop on a frame and place it again. Click a path point to move it or to bend the curve with its handles (Shift: one axis / only one side, Ctrl: invert snap / keep handle length, Alt: fine control). B: the path is " + (s.PathRound ? "rounded, B for straight" : "straight, B for rounded") + ". E: edit the path points. Esc: leave.")
            : "Draw the way the selected clips travel in the scene, and key their pose as you place them. Click to switch on."),
        HudButton.Particle => ("Particle Emitter: " + (s.Particle ? "On" : "Off"), "J", s.Particle
            ? "Shape the selected particle clip: drag the centre to move the emitter, the squares on its axes to size it, the square at the end of the arrow to turn the direction, the two small squares on the cone to open or close the spread. Shift snaps or keeps to one axis, Alt sizes a box around its middle. Esc leaves."
            : "A particle clip is an emitter, not a rectangle. Click to shape its emitter (point, line, disc or box), direction and spread in the scene."),
        HudButton.Pose => ("Pose: " + (s.Pose ? "On" : "Off"), "H", s.Pose
            ? "Pose the selected rigged model: click a joint to select a bone. With the Move tool, drag the joint: its parent bone swings to follow. With the Rotate tool, drag a ring (red X, green Y, blue Z, white = round the view) to turn the bone; Shift snaps to 15 degrees. With no bone selected the tools move / rotate the whole model. The turn is written to that bone's Rotation row of the Pose effect in the Effect Controls: switch its stopwatch on first to keyframe it. Esc leaves."
            : "A model with a skeleton can be posed. Click to show its bones and turn them in the scene; every bone has a Rotation row in the Pose effect that you can keyframe."),
        HudButton.PhysicsStart => ("Physics start pose: " + (s.PhysicsStart ? "On" : "Off"), null, s.PhysicsStart
            ? "Every Physics clip is paused at its own Position / Rotation, so you can move, turn or scale it there. Click again to run the physics. Switch it off before you export (not saved: it is off again at the next start)."
            : "Show every Physics clip where it starts (its own Position / Rotation) so you can edit it. While on, the physics does not run."),
        HudButton.Snap => ("Snap: " + (s.Snap ? "On" : "Off"), null, "Click to switch. Hold Ctrl while dragging to invert it."),
        HudButton.SnapOptions => ("Scene settings", null, "Lighting, what the viewport shows, and the snap step sizes."),
        HudButton.More => ("More", null, "The tools that do not fit in the height of this window."),
        HudButton.MoveDown => ("Move step", null, "Smaller grid step."),
        HudButton.MoveUp => ("Move step", null, "Larger grid step."),
        HudButton.RotateDown => ("Rotate step", null, "Smaller angle step."),
        HudButton.RotateUp => ("Rotate step", null, "Larger angle step."),
        HudButton.ScaleDown => ("Scale step", null, "Smaller scale step."),
        _ => ("Scale step", null, "Larger scale step."),
    };

    /// <summary>The tooltip of the hovered button (the shortcut keys that used to sit in a card live here now).</summary>
    public void BuildTip(HudState s, float scale)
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

    /// <summary>The performance counters in the top right corner: frames per second and the GPU time of the ray tracing setup alone.</summary>
    public void BuildStats(string fps, string shadow, float scale)
    {
        bool light = global::SparkyEdit.Themes.ThemeColors.IsLight;
        TextBlock Line(string label, string value, string color) => new()
        {
            Inlines =
            {
                new Avalonia.Controls.Documents.Run(label) { Foreground = B(light ? "#4b5563" : "#9ca3af") },
                new Avalonia.Controls.Documents.Run(value) { Foreground = B(color), FontWeight = FontWeight.SemiBold },
            },
            FontFamily = Mono,
            FontSize = 11.5,
        };

        StackPanel col = new() { Spacing = 2, MinWidth = 150 };
        col.Children.Add(Line("fps     ", fps, light ? "#111827" : "#ffffff"));
        col.Children.Add(Line("shadows ", shadow, light ? "#b45309" : "#fbbf24"));

        Border card = new()
        {
            Background = B(light ? "#e6ffffff" : "#cc101014"),
            BorderBrush = B(light ? "#cbd5e1" : "#3a3a45"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 5),
            Child = col,
        };
        Rasterize(card, scale, Stats);
    }

    public void HideStats()
    {
        if (Stats.Present)
        {
            Stats.Present = false;
            Stats.Remove = true;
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
