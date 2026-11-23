namespace SparkyEdit.RecordPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Helpers;
using System;

/// <summary>Icons of the Record panel, drawn on the usual 24 x 24 canvas (see <see cref="IconView"/>).</summary>
internal static class RecordIcons
{
    private static Pen P(IBrush c, double w = 1.8) => new(c, w, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);

    private static readonly Geometry MicBody = StreamGeometry.Parse("M 12 3 Q 8.5 3 8.5 6.5 L 8.5 12 Q 8.5 15.5 12 15.5 Q 15.5 15.5 15.5 12 L 15.5 6.5 Q 15.5 3 12 3 Z");
    private static readonly Geometry MicStand = StreamGeometry.Parse("M 5.5 11.5 Q 5.5 18 12 18 Q 18.5 18 18.5 11.5");
    private static readonly Geometry RefreshArc = StreamGeometry.Parse("M 19 12 A 7 7 0 1 1 16.4 6.5");
    private static readonly Geometry RefreshHead = StreamGeometry.Parse("M 17.5 3.5 L 17.5 7.5 L 13.5 7.5");
    private static readonly Geometry PlayShape = StreamGeometry.Parse("M 8 5.5 L 18.5 12 L 8 18.5 Z");
    private static readonly Geometry FitLeft = StreamGeometry.Parse("M 8 8 L 4 12 L 8 16");
    private static readonly Geometry FitRight = StreamGeometry.Parse("M 16 8 L 20 12 L 16 16");
    private static readonly Geometry EjectTriangle = StreamGeometry.Parse("M 12 5 L 19 14 L 5 14 Z");
    private static readonly Geometry LoadHead = StreamGeometry.Parse("M 7.5 10.5 L 12 15 L 16.5 10.5");

    public static void Mic(DrawingContext g, IBrush c)
    {
        Pen p = P(c);
        g.DrawGeometry(null, p, MicBody);
        g.DrawGeometry(null, p, MicStand);
        g.DrawLine(p, new Point(12, 18), new Point(12, 21));
        g.DrawLine(p, new Point(9, 21), new Point(15, 21));
    }

    public static void Record(DrawingContext g, IBrush c) => g.DrawEllipse(c, null, new Point(12, 12), 6.5, 6.5);

    public static void Stop(DrawingContext g, IBrush c) => g.DrawRectangle(c, null, new Rect(6.5, 6.5, 11, 11), 2, 2);

    public static void Play(DrawingContext g, IBrush c) => g.DrawGeometry(c, P(c, 1.2), PlayShape);

    public static void Pause(DrawingContext g, IBrush c)
    {
        g.DrawRectangle(c, null, new Rect(7, 5.5, 3.4, 13), 1, 1);
        g.DrawRectangle(c, null, new Rect(13.6, 5.5, 3.4, 13), 1, 1);
    }

    public static void Refresh(DrawingContext g, IBrush c)
    {
        Pen p = P(c);
        g.DrawGeometry(null, p, RefreshArc);
        g.DrawGeometry(null, p, RefreshHead);
    }

    /// <summary>An arrow going down into a tray (load a model onto the GPU).</summary>
    public static void Load(DrawingContext g, IBrush c)
    {
        Pen p = P(c);
        g.DrawLine(p, new Point(12, 4), new Point(12, 15));
        g.DrawGeometry(null, p, LoadHead);
        g.DrawLine(p, new Point(5, 19.5), new Point(19, 19.5));
    }

    /// <summary>The classic eject symbol: a triangle over a bar (unload a model from the GPU).</summary>
    public static void Eject(DrawingContext g, IBrush c)
    {
        g.DrawGeometry(c, P(c, 1.4), EjectTriangle);
        g.DrawRectangle(c, null, new Rect(5, 17, 14, 2.6), 1, 1);
    }

    /// <summary>Level bars (the level test).</summary>
    public static void Levels(DrawingContext g, IBrush c)
    {
        Pen p = P(c, 2.2);
        g.DrawLine(p, new Point(4, 10), new Point(4, 14));
        g.DrawLine(p, new Point(8, 6), new Point(8, 18));
        g.DrawLine(p, new Point(12, 3), new Point(12, 21));
        g.DrawLine(p, new Point(16, 7), new Point(16, 17));
        g.DrawLine(p, new Point(20, 10), new Point(20, 14));
    }

    public static void Fit(DrawingContext g, IBrush c)
    {
        Pen p = P(c);
        g.DrawLine(p, new Point(4, 12), new Point(20, 12));
        g.DrawGeometry(null, p, FitLeft);
        g.DrawGeometry(null, p, FitRight);
    }

    /// <summary>A magnifier with a plus (zoom the waveform in).</summary>
    public static void ZoomIn(DrawingContext g, IBrush c)
    {
        Pen p = P(c);
        g.DrawEllipse(null, p, new Point(10.5, 10.5), 6.5, 6.5);
        g.DrawLine(p, new Point(15.5, 15.5), new Point(20.5, 20.5));
        g.DrawLine(p, new Point(7.8, 10.5), new Point(13.2, 10.5));
        g.DrawLine(p, new Point(10.5, 7.8), new Point(10.5, 13.2));
    }

    public static void Plus(DrawingContext g, IBrush c)
    {
        Pen p = P(c, 2.0);
        g.DrawLine(p, new Point(12, 5), new Point(12, 19));
        g.DrawLine(p, new Point(5, 12), new Point(19, 12));
    }

    public static void Trash(DrawingContext g, IBrush c)
    {
        Pen p = P(c);
        g.DrawLine(p, new Point(4, 7), new Point(20, 7));
        g.DrawLine(p, new Point(9, 7), new Point(9, 4.5));
        g.DrawLine(p, new Point(9, 4.5), new Point(15, 4.5));
        g.DrawLine(p, new Point(15, 4.5), new Point(15, 7));
        g.DrawLine(p, new Point(6, 7), new Point(7, 20));
        g.DrawLine(p, new Point(7, 20), new Point(17, 20));
        g.DrawLine(p, new Point(17, 20), new Point(18, 7));
        g.DrawLine(p, new Point(10, 11), new Point(10, 16));
        g.DrawLine(p, new Point(14, 11), new Point(14, 16));
    }
}

public enum ButtonKind
{
    Normal,
    Accent,
    Record,
    Ghost,
}

/// <summary>A flat button with an optional icon in front of an optional label (the shared <c>PanelButton</c> shows only one of the two).</summary>
internal sealed class ActionButton : Border
{
    private readonly IconView _icon;
    private readonly TextBlock _label;
    private readonly ButtonKind _kind;
    private bool _hovered;
    private bool _pressed;
    private bool _active;

    public event Action? Click;

    public ActionButton(IconDrawAction? icon, string? text, ButtonKind kind = ButtonKind.Normal, string? tooltip = null)
    {
        _kind = kind;
        Height = 30;
        MinWidth = 30;
        CornerRadius = new CornerRadius(6);
        BorderThickness = new Thickness(1);
        Cursor = new Cursor(StandardCursorType.Hand);
        VerticalAlignment = VerticalAlignment.Center;
        Padding = new Thickness(text == null ? 0 : 11, 0);

        _icon = new IconView(icon, 16) { VerticalAlignment = VerticalAlignment.Center, IsVisible = icon != null };
        _label = new TextBlock
        {
            Text = text ?? string.Empty,
            FontSize = 12,
            FontWeight = kind == ButtonKind.Normal || kind == ButtonKind.Ghost ? FontWeight.Medium : FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = !string.IsNullOrEmpty(text),
        };
        Child = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 7,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Children = { _icon, _label },
        };
        if (tooltip != null)
            ToolTip.SetTip(this, tooltip);
        Restyle();
    }

    public string Text
    {
        get => _label.Text ?? string.Empty;
        set
        {
            _label.Text = value;
            _label.IsVisible = !string.IsNullOrEmpty(value);
        }
    }

    /// <summary>Lit up (a toggle that is on).</summary>
    public bool IsActive
    {
        get => _active;
        set
        {
            if (_active == value)
                return;
            _active = value;
            Restyle();
        }
    }

    public IconDrawAction? Icon
    {
        get => _icon.IconDraw;
        set
        {
            _icon.IconDraw = value;
            _icon.IsVisible = value != null;
        }
    }

    private void Restyle()
    {
        IBrush fg;
        switch (_kind)
        {
            case ButtonKind.Record:
                Background = _pressed ? ThemeColors.Danger[6] : _hovered ? ThemeColors.Danger[8] : ThemeColors.Danger[7];
                BorderBrush = ThemeColors.Danger[8];
                fg = ThemeColors.OnStrong;
                break;
            case ButtonKind.Accent:
                Background = _pressed ? ThemeColors.Primary[7] : _hovered ? ThemeColors.Primary[9] : ThemeColors.Primary[8];
                BorderBrush = ThemeColors.Primary[9];
                fg = ThemeColors.OnAccent;
                break;
            case ButtonKind.Ghost:
                Background = _hovered ? ThemeColors.Neutral[4] : Brushes.Transparent;
                BorderBrush = Brushes.Transparent;
                fg = _hovered ? ThemeColors.Neutral[15] : ThemeColors.Neutral[11];
                break;
            default:
                if (_active)
                {
                    Background = _pressed ? ThemeColors.Primary[1] : _hovered ? ThemeColors.Primary[3] : ThemeColors.Primary[2];
                    BorderBrush = ThemeColors.Primary[6];
                    fg = ThemeColors.Primary[11];
                    break;
                }
                Background = _pressed ? ThemeColors.Neutral[3] : _hovered ? ThemeColors.Neutral[5] : ThemeColors.Neutral[4];
                BorderBrush = _hovered ? ThemeColors.Neutral[8] : ThemeColors.Neutral[6];
                fg = ThemeColors.Neutral[14];
                break;
        }
        _label.Foreground = fg;
        _icon.IconColor = fg;
        Opacity = IsEnabled ? 1.0 : 0.4;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsEnabledProperty)
            Restyle();
    }

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        _hovered = true;
        Restyle();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hovered = false;
        Restyle(); // a press in progress is NOT cancelled here: the pointer is captured, the release decides
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        _pressed = true;
        Restyle();
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_pressed)
            return;
        _pressed = false;
        if (ReferenceEquals(e.Pointer.Captured, this))
            e.Pointer.Capture(null);
        e.Handled = true;
        Restyle();

        // a few pixels of slack: the label may have changed width while the button was down
        Rect hit = new Rect(Bounds.Size).Inflate(6);
        if (hit.Contains(e.GetPosition(this)))
            Click?.Invoke();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_pressed)
        {
            _pressed = false;
            Restyle();
        }
    }
}

/// <summary>Dark, soft-bordered versions of the Fluent combo box and text box (the default ones are light grey with a hard outline).</summary>
internal static class RecordStyle
{
    public static ComboBox Combo(ComboBox box)
    {
        box.Background = ThemeColors.Neutral[3];
        box.Foreground = ThemeColors.Neutral[14];
        box.BorderBrush = ThemeColors.Neutral[5];
        box.BorderThickness = new Thickness(1);
        box.CornerRadius = new CornerRadius(6);
        box.MinHeight = 32;
        box.FontSize = 12;
        box.Padding = new Thickness(10, 0, 8, 0);
        box.VerticalContentAlignment = VerticalAlignment.Center;

        foreach (string key in new[] { "ComboBoxBackground", "ComboBoxBackgroundPointerOver", "ComboBoxBackgroundPressed", "ComboBoxBackgroundFocused", "ComboBoxBackgroundUnfocused" })
            box.Resources[key] = ThemeColors.Neutral[3];
        box.Resources["ComboBoxBorderBrush"] = ThemeColors.Neutral[5];
        box.Resources["ComboBoxBorderBrushPointerOver"] = ThemeColors.Neutral[7];
        box.Resources["ComboBoxBorderBrushPressed"] = ThemeColors.Neutral[7];
        box.Resources["ComboBoxBorderBrushFocused"] = ThemeColors.Primary[8];
        box.Resources["ComboBoxDropDownBackground"] = ThemeColors.Neutral[2];
        box.Resources["ComboBoxDropDownBorderBrush"] = ThemeColors.Neutral[5];
        box.Resources["ComboBoxItemBackgroundPointerOver"] = ThemeColors.Neutral[5];
        box.Resources["ComboBoxItemBackgroundPressed"] = ThemeColors.Neutral[5];
        box.Resources["ComboBoxItemBackgroundSelected"] = ThemeColors.Neutral[4];
        box.Resources["ComboBoxItemBackgroundSelectedPointerOver"] = ThemeColors.Neutral[5];
        box.Resources["ComboBoxItemBackgroundSelectedPressed"] = ThemeColors.Neutral[5];
        return box;
    }

    public static TextBox Text(TextBox box)
    {
        box.Background = ThemeColors.Neutral[3];
        box.Foreground = ThemeColors.Neutral[14];
        box.BorderBrush = ThemeColors.Neutral[5];
        box.BorderThickness = new Thickness(1);
        box.CornerRadius = new CornerRadius(6);
        box.MinHeight = 32;
        box.FontSize = 12;
        box.Padding = new Thickness(10, 6);
        box.VerticalContentAlignment = VerticalAlignment.Center;

        foreach (string key in new[] { "TextControlBackground", "TextControlBackgroundPointerOver", "TextControlBackgroundFocused" })
            box.Resources[key] = ThemeColors.Neutral[3];
        box.Resources["TextControlBorderBrush"] = ThemeColors.Neutral[5];
        box.Resources["TextControlBorderBrushPointerOver"] = ThemeColors.Neutral[7];
        box.Resources["TextControlBorderBrushFocused"] = ThemeColors.Primary[8];
        return box;
    }
}
