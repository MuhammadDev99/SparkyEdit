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

/// <summary>The buttons of the scene viewer's toolbar and of its snap unit flyout.</summary>
internal enum HudButton { Move, Rotate, Scale, Pin, Origin, Pivot, Space, Snap, SnapOptions, MoveDown, MoveUp, RotateDown, RotateUp, ScaleDown, ScaleUp }

/// <summary>What the toolbar shows. <paramref name="PanelOpen"/>: the snap steps panel is shown (its own toggle next to the magnet).</summary>
internal readonly record struct HudState(int Tool, bool Median, bool Local, bool Snap, float SnapMove, float SnapRotate, float SnapScale, HudButton? Hover, bool PanelOpen)
{
    public string Key => $"{Tool}|{Median}|{Local}|{Snap}|{SnapMove}|{SnapRotate}|{SnapScale}|{Hover}|{PanelOpen}";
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

    private const double ButtonW = 34, ButtonH = 30;

    private static IBrush B(string hex) => new SolidColorBrush(Color.Parse(hex));

    private static IBrush Grad(string top, string bottom) => new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
        GradientStops = { new GradientStop(Color.Parse(top), 0), new GradientStop(Color.Parse(bottom), 1) },
    };

    private readonly List<(HudImage Image, HudButton Id, float X, float Y, float W, float H)> _buttons = [];

    public readonly HudImage Toolbar = new();
    public readonly HudImage SnapBar = new();
    public readonly HudImage Tip = new();

    /// <summary>True when the pixel is over the toolbar or the snap steps panel; <paramref name="button"/> is the button under it (null between buttons).</summary>
    public bool HitToolbar(float x, float y, out HudButton? button)
    {
        button = null;
        return HitImage(Toolbar, x, y, ref button) || HitImage(SnapBar, x, y, ref button);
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

    private enum Ico { Move, Rotate, Scale, Pin, Origin, PivotMedian, PivotIndividual, World, Local, Snap, Sliders }

    /// <summary>Stroke icons on a 16 x 16 grid (round caps), plus filled dots (x, y, radius).</summary>
    private static (string[] Paths, (double X, double Y, double R)[] Dots) S(string path, params (double X, double Y, double R)[] dots) => ([path], dots);

    private static (string[] Paths, (double X, double Y, double R)[] Dots) Shape(Ico ico) => ico switch
    {
        Ico.Move => S("M8 2V14 M2 8H14 M6.2 3.8L8 2L9.8 3.8 M6.2 12.2L8 14L9.8 12.2 M3.8 6.2L2 8L3.8 9.8 M12.2 6.2L14 8L12.2 9.8"),
        Ico.Rotate => S("M13.2 8A5.2 5.2 0 1 1 11.7 4.3 M13.4 2.2V5.4H10.2"),
        Ico.Scale => S("M9.5 2.5H13.5V6.5 M13.5 2.5L9 7 M6.5 13.5H2.5V9.5 M2.5 13.5L7 9"),
        Ico.Pin => S("M3 4L12.5 2.8L13.3 12.2L2.8 13Z", (3, 4, 1.7), (12.5, 2.8, 1.7), (13.3, 12.2, 1.7), (2.8, 13, 1.7)),
        Ico.Origin => S("M5.2 8A2.8 2.8 0 0 1 10.8 8A2.8 2.8 0 0 1 5.2 8Z M8 1.5V4.5 M8 11.5V14.5 M1.5 8H4.5 M11.5 8H14.5", (8, 8, 1.1)),
        Ico.PivotMedian => S("M2.5 5.5V2.5H5.5 M10.5 2.5H13.5V5.5 M13.5 10.5V13.5H10.5 M5.5 13.5H2.5V10.5", (8, 8, 1.9)),
        Ico.PivotIndividual => S("M2 2.5H7V7.5H2Z M9 8.5H14V13.5H9Z", (4.5, 5, 1.2), (11.5, 11, 1.2)),
        Ico.World => S("M2 8A6 6 0 0 1 14 8A6 6 0 0 1 2 8Z M2 8H14 M8 2C5.6 4.2 5.6 11.8 8 14C10.4 11.8 10.4 4.2 8 2Z"),
        Ico.Local => S("M8 1.8L13.6 4.9V11.1L8 14.2L2.4 11.1V4.9Z M8 8V14.2 M8 8L2.4 4.9 M8 8L13.6 4.9"),
        Ico.Sliders => S("M2.5 4.5H13.5 M2.5 11.5H13.5", (5.5, 4.5, 1.9), (10.5, 11.5, 1.9)),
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

    private static Border Card(Control child, Thickness padding, double radius) => new()
    {
        Background = Grad("#1e1e24", "#16161a"),
        BorderBrush = B("#30303a"),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(radius),
        Padding = padding,
        Child = child,
    };

    public void BuildToolbar(HudState s, float scale)
    {
        bool H(HudButton b) => s.Hover == b;
        (HudButton Id, Border Control)[] buttons =
        [
            (HudButton.Move, MakeButton(Ico.Move, s.Tool == 0, false, false, H(HudButton.Move))),
            (HudButton.Rotate, MakeButton(Ico.Rotate, s.Tool == 1, false, false, H(HudButton.Rotate))),
            (HudButton.Scale, MakeButton(Ico.Scale, s.Tool == 2, false, false, H(HudButton.Scale))),
            (HudButton.Pin, MakeButton(Ico.Pin, false, s.Tool == 3, false, H(HudButton.Pin))),
            (HudButton.Origin, MakeButton(Ico.Origin, s.Tool == 4, false, false, H(HudButton.Origin))),
            (HudButton.Pivot, MakeButton(s.Median ? Ico.PivotMedian : Ico.PivotIndividual, false, false, true, H(HudButton.Pivot))),
            (HudButton.Space, MakeButton(s.Local ? Ico.Local : Ico.World, false, false, true, H(HudButton.Space))),
            (HudButton.Snap, MakeButton(Ico.Snap, s.Snap, false, false, H(HudButton.Snap))),
            (HudButton.SnapOptions, MakeButton(Ico.Sliders, s.PanelOpen, false, false, H(HudButton.SnapOptions))),
        ];

        // groups: transform tools | corner pin + origin | pivot + space | snap on/off + snap steps
        StackPanel bar = new() { Orientation = Orientation.Vertical, Spacing = 2 };
        for (int i = 0; i < buttons.Length; i++)
        {
            if (i is 3 or 5 or 7)
                bar.Children.Add(Divider());
            bar.Children.Add(buttons[i].Control);
        }
        Border root = Card(bar, new Thickness(5), 10);

        Rasterize(root, scale, Toolbar);
        RecordButtons(Toolbar, root, buttons, scale);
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

    private static Border StepButton(string label, bool hover) => new()
    {
        Background = B(hover ? "#2f2f39" : "#202027"),
        BorderBrush = B(hover ? "#4b4b58" : "#2c2c35"),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(5),
        Width = 32,
        Height = 22,
        Child = new TextBlock
        {
            Text = label,
            Foreground = B(hover ? "#ffffff" : "#9ca3af"),
            FontFamily = Font,
            FontSize = 14,
            FontWeight = FontWeight.Medium,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        },
    };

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

        List<(HudButton Id, Border Control)> buttons = [];
        StackPanel col = new() { Spacing = 5, HorizontalAlignment = HorizontalAlignment.Center };
        string valueColor = s.Snap ? "#7dd3fc" : "#64748b";

        col.Children.Add(new TextBlock { Text = "SNAP", Foreground = B(s.Snap ? "#60a5fa" : "#64748b"), FontFamily = Font, FontSize = 9.5, FontWeight = FontWeight.Bold, HorizontalAlignment = HorizontalAlignment.Center });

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
        col.Children.Add(new Border { Height = 1, Background = B("#30303a"), Margin = new Thickness(4, 1) });
        Group(Ico.Rotate, Format(s.SnapRotate) + "\u00b0", HudButton.RotateDown, HudButton.RotateUp);
        col.Children.Add(new Border { Height = 1, Background = B("#30303a"), Margin = new Thickness(4, 1) });
        Group(Ico.Scale, "\u00d7" + Format(s.SnapScale), HudButton.ScaleDown, HudButton.ScaleUp);

        Border root = Card(col, new Thickness(7, 8), 10);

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
        HudButton.Snap => ("Snap: " + (s.Snap ? "On" : "Off"), null, "Click to switch. Hold Ctrl while dragging to invert it."),
        HudButton.SnapOptions => ("Scene settings", null, "Lighting, what the viewport shows, and the snap step sizes."),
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
