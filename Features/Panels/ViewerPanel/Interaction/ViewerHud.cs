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
internal enum ViewerHudButton { Move, Resize, Rotate, CornerPin, Pivot, PivotMode, Space, Snap, Projection, Settings, FovDown, FovUp, FovValue }

/// <summary>What the toolbar shows.</summary>
internal readonly record struct ViewerHudState(ScreenElementControlType Controls, bool Median, bool Local, bool Snap, bool Perspective, ViewerHudButton? Hover, bool PanelOpen, float Fov, string? FovEdit)
{
    public string Key => $"{(int)Controls}|{Median}|{Local}|{Snap}|{Perspective}|{Hover}|{PanelOpen}|{Fov}|{FovEdit}";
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
    public readonly HudImage Panel = new(); // the camera settings flyout (FOV)
    public readonly HudImage Tip = new();

    /// <summary>True when the pixel is over the toolbar or the settings panel; <paramref name="button"/> is the button under it (null between buttons).</summary>
    public bool HitToolbar(float x, float y, out ViewerHudButton? button)
    {
        button = null;
        return HitImage(Toolbar, x, y, ref button) || HitImage(Panel, x, y, ref button);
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

    private enum Ico { Sliders, Move, Resize, Rotate, Pin, Pivot, PivotMedian, PivotIndividual, World, Local, Snap, Perspective, Orthographic }

    private static (string Path, (double X, double Y, double R)[] Dots) S(string path, params (double X, double Y, double R)[] dots) => (path, dots);

    private static (string Path, (double X, double Y, double R)[] Dots) Shape(Ico ico) => ico switch
    {
        Ico.Sliders => S("M2.5 4.5H13.5 M2.5 11.5H13.5", (5.5, 4.5, 1.9), (10.5, 11.5, 1.9)),
        Ico.Move => S("M8 2V14 M2 8H14 M6.2 3.8L8 2L9.8 3.8 M6.2 12.2L8 14L9.8 12.2 M3.8 6.2L2 8L3.8 9.8 M12.2 6.2L14 8L12.2 9.8"),
        Ico.Resize => S("M9.5 2.5H13.5V6.5 M13.5 2.5L9 7 M6.5 13.5H2.5V9.5 M2.5 13.5L7 9"),
        Ico.Rotate => S("M13.2 8A5.2 5.2 0 1 1 11.7 4.3 M13.4 2.2V5.4H10.2"),
        Ico.Pin => S("M3 4L12.5 2.8L13.3 12.2L2.8 13Z", (3, 4, 1.7), (12.5, 2.8, 1.7), (13.3, 12.2, 1.7), (2.8, 13, 1.7)),
        Ico.Pivot => S("M5.2 8A2.8 2.8 0 0 1 10.8 8A2.8 2.8 0 0 1 5.2 8Z M8 1.5V4.5 M8 11.5V14.5 M1.5 8H4.5 M11.5 8H14.5", (8, 8, 1.1)),
        Ico.PivotMedian => S("M2.5 5.5V2.5H5.5 M10.5 2.5H13.5V5.5 M13.5 10.5V13.5H10.5 M5.5 13.5H2.5V10.5", (8, 8, 1.9)),
        Ico.PivotIndividual => S("M2 2.5H7V7.5H2Z M9 8.5H14V13.5H9Z", (4.5, 5, 1.2), (11.5, 11, 1.2)),
        Ico.World => S("M2 8A6 6 0 0 1 14 8A6 6 0 0 1 2 8Z M2 8H14 M8 2C5.6 4.2 5.6 11.8 8 14C10.4 11.8 10.4 4.2 8 2Z"),
        Ico.Local => S("M8 1.8L13.6 4.9V11.1L8 14.2L2.4 11.1V4.9Z M8 8V14.2 M8 8L2.4 4.9 M8 8L13.6 4.9"),
        Ico.Perspective => S("M1.8 13.5L5.6 3H10.4L14.2 13.5Z M8 3V13.5"),
        Ico.Orthographic => S("M3 3H13V13H3Z M3 8H13 M8 3V13"),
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
        (ViewerHudButton Id, Border Control)[] buttons =
        [
            (ViewerHudButton.Move, MakeButton(Ico.Move, On(ScreenElementControlType.Move), false, false, H(ViewerHudButton.Move))),
            (ViewerHudButton.Resize, MakeButton(Ico.Resize, On(ScreenElementControlType.Resize), false, false, H(ViewerHudButton.Resize))),
            (ViewerHudButton.Rotate, MakeButton(Ico.Rotate, On(ScreenElementControlType.Rotate), false, false, H(ViewerHudButton.Rotate))),
            (ViewerHudButton.CornerPin, MakeButton(Ico.Pin, false, On(ScreenElementControlType.CornerPin), false, H(ViewerHudButton.CornerPin))),
            (ViewerHudButton.Pivot, MakeButton(Ico.Pivot, On(ScreenElementControlType.Pivot), false, false, H(ViewerHudButton.Pivot))),
            (ViewerHudButton.PivotMode, MakeButton(s.Median ? Ico.PivotMedian : Ico.PivotIndividual, false, false, true, H(ViewerHudButton.PivotMode))),
            (ViewerHudButton.Space, MakeButton(s.Local ? Ico.Local : Ico.World, false, false, true, H(ViewerHudButton.Space))),
            (ViewerHudButton.Snap, MakeButton(Ico.Snap, s.Snap, false, false, H(ViewerHudButton.Snap))),
            (ViewerHudButton.Projection, MakeButton(s.Perspective ? Ico.Perspective : Ico.Orthographic, false, false, true, H(ViewerHudButton.Projection))),
            (ViewerHudButton.Settings, MakeButton(Ico.Sliders, s.PanelOpen, false, false, H(ViewerHudButton.Settings))),
        ];

        // groups: Move / Resize / Rotate | Corner Pin / Pivot | pivot mode / space | snap | camera + its settings
        StackPanel bar = new() { Orientation = Orientation.Vertical, Spacing = 2 };
        for (int i = 0; i < buttons.Length; i++)
        {
            if (i is 3 or 5 or 7 or 8)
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

    // ---------------------------------------------------------------- settings panel ----------------------------------------------------------------

    private static Border StepButton(string label, bool hover, bool enabled) => new()
    {
        Background = B(hover && enabled ? "#2f2f39" : "#202027"),
        BorderBrush = B(hover && enabled ? "#4b4b58" : "#2c2c35"),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(5),
        Width = 32,
        Height = 22,
        Child = new TextBlock
        {
            Text = label,
            Foreground = B(!enabled ? "#4b5563" : hover ? "#ffffff" : "#9ca3af"),
            FontFamily = Font,
            FontSize = 14,
            FontWeight = FontWeight.Medium,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        },
    };

    /// <summary>The camera settings next to the toolbar (shown with the sliders button): the field of view of the perspective camera, with a plus above and a minus under its value.</summary>
    public void BuildPanel(ViewerHudState s, float scale)
    {
        if (!s.PanelOpen)
        {
            _buttons.RemoveAll(b => ReferenceEquals(b.Image, Panel));
            if (Panel.Present)
            {
                Panel.Present = false;
                Panel.Remove = true;
            }
            return;
        }

        Border minus = StepButton("\u2212", s.Hover == ViewerHudButton.FovDown, s.Perspective);
        Border plus = StepButton("+", s.Hover == ViewerHudButton.FovUp, s.Perspective);
        string valueColor = s.Perspective ? "#7dd3fc" : "#64748b";

        StackPanel col = new() { Spacing = 5, HorizontalAlignment = HorizontalAlignment.Center };
        col.Children.Add(new TextBlock { Text = "CAMERA", Foreground = B(s.Perspective ? "#60a5fa" : "#64748b"), FontFamily = Font, FontSize = 9.5, FontWeight = FontWeight.Bold, HorizontalAlignment = HorizontalAlignment.Center });
        col.Children.Add(new Panel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 1), Children = { Icon(Ico.Perspective, B("#6b7280"), 14) } });
        col.Children.Add(new TextBlock { Text = "FOV", Foreground = B("#6b7280"), FontFamily = Font, FontSize = 9.5, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center });
        col.Children.Add(plus);
        bool editing = s.FovEdit != null;
        bool valueHover = s.Hover == ViewerHudButton.FovValue;
        string valueText = editing ? s.FovEdit + "|" : s.Fov.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + "\u00b0";
        Border value = new()
        {
            Width = 46,
            Height = 22,
            CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(1),
            Background = B(editing ? "#0b1a24" : valueHover ? "#2f2f39" : "#202027"),
            BorderBrush = B(editing ? "#38bdf8" : valueHover ? "#4b4b58" : "#2c2c35"),
            Child = new TextBlock
            {
                Text = valueText,
                Foreground = B(editing ? "#ffffff" : valueColor),
                FontFamily = new FontFamily("Consolas, Cascadia Mono, monospace"),
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        col.Children.Add(value);
        col.Children.Add(minus);

        Border root = new()
        {
            Background = Grad("#1e1e24", "#16161a"),
            BorderBrush = B("#30303a"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(7, 8),
            Child = col,
        };
        Rasterize(root, scale, Panel);
        RecordButtons(Panel, root, [(ViewerHudButton.FovDown, minus), (ViewerHudButton.FovUp, plus), (ViewerHudButton.FovValue, value)], scale);
    }

    // ---------------------------------------------------------------- tooltip ----------------------------------------------------------------

    private static (string Title, string? Key, string Text) TipText(ViewerHudButton b, ViewerHudState s) => b switch
    {
        ViewerHudButton.Move => ("Move", "M", "Drag the picture to change its Position."),
        ViewerHudButton.Resize => ("Resize", "S", "Drag a handle to change its Scale. Cannot be on together with Corner Pin."),
        ViewerHudButton.Rotate => ("Rotate", "R", "Drag the round handle above the box to change its Rotation."),
        ViewerHudButton.CornerPin => ("Corner Pin", "F", "Drag a corner to move just that corner. Cannot be on together with Resize."),
        ViewerHudButton.Pivot => ("Pivot (Anchor Point)", "P", "Drag the pivot of one element. Hold Shift to snap to the corners and the centre."),
        ViewerHudButton.PivotMode => ("Pivot: " + (s.Median ? "Median Point" : "Individual Origins"), "O", s.Median ? "The selection turns and scales as one element. Click for Individual Origins." : "Every clip turns and scales around its own origin. Click for Median Point."),
        ViewerHudButton.Space => ("Space: " + (s.Local ? "Local" : "Global"), "T", s.Local ? "Move / rotate along the object's own axes. Click for Global." : "Move / rotate along the canvas axes. Click for Local."),
        ViewerHudButton.Snap => ("Snap: " + (s.Snap ? "On" : "Off"), "N", "Snap to the viewport edges and to other elements. Hold Ctrl to ignore it."),
        ViewerHudButton.Settings => ("Camera settings", null, s.PanelOpen ? "Hide the field of view." : "Show the field of view of the perspective camera."),
        ViewerHudButton.FovDown => ("Field of view", null, "Smaller: less perspective (the perspective camera uses it)."),
        ViewerHudButton.FovUp => ("Field of view", null, "Larger: stronger perspective (the perspective camera uses it)."),
        ViewerHudButton.FovValue => ("Field of view", null, "Press and drag left / right to change it, or click and type a number (Enter confirms, Esc cancels)."),
        _ => ("Camera: " + (s.Perspective ? "Perspective" : "Orthographic"), "C", s.Perspective ? "Depth makes layers bigger / smaller. Click for Orthographic." : "Flat: depth never changes a layer's size. Click for Perspective."),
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
