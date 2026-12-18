namespace SparkyEdit.TimelinePanel.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Helpers;
using System;

/// <summary>Fixed-size icon button. Fires <see cref="Click"/> on left-button release.</summary>
public class IconToggleButton : Control
{
    // A white wash on the dark header, a black one on the light header (white would not show there)
    private static readonly IBrush HoverBrushDark = new SolidColorBrush(Color.FromArgb(25, 255, 255, 255));
    private static readonly IBrush PressBrushDark = new SolidColorBrush(Color.FromArgb(50, 255, 255, 255));
    private static readonly IBrush HoverBrushLight = new SolidColorBrush(Color.FromArgb(22, 0, 0, 0));
    private static readonly IBrush PressBrushLight = new SolidColorBrush(Color.FromArgb(44, 0, 0, 0));
    private static IBrush HoverBrush => global::SparkyEdit.Themes.ThemeColors.IsLight ? HoverBrushLight : HoverBrushDark;
    private static IBrush PressBrush => global::SparkyEdit.Themes.ThemeColors.IsLight ? PressBrushLight : PressBrushDark;

    private IconDrawAction? _iconDraw;
    private IBrush _iconColor = global::SparkyEdit.Themes.ThemeColors.Neutral[13];
    private bool _isHovered;
    private bool _isPressed;

    public event Action? Click;

    /// <summary>Modifier keys held when the last click was released (read inside the Click handler).</summary>
    public KeyModifiers ClickModifiers { get; private set; }

    public IconDrawAction? IconDraw
    {
        get => _iconDraw;
        set { _iconDraw = value; InvalidateVisual(); }
    }

    public IBrush IconColor
    {
        get => _iconColor;
        set { _iconColor = value; InvalidateVisual(); }
    }

    public IconToggleButton(double size)
    {
        Width = size;
        Height = size;
        Cursor = new Cursor(StandardCursorType.Hand);
    }

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        _isHovered = true;
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _isHovered = false;
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _isPressed = true;
            e.Handled = true;
            InvalidateVisual();
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (e.InitialPressMouseButton == MouseButton.Left)
        {
            _isPressed = false;
            e.Handled = true;
            InvalidateVisual();
            ClickModifiers = e.KeyModifiers;
            Click?.Invoke();
        }
    }

    public sealed override void Render(DrawingContext context)
    {
        double w = Bounds.Width;
        double h = Bounds.Height;
        if (w <= 0 || h <= 0)
            return;

        // Transparent fill so the whole square is hit-testable, not just the icon strokes.
        context.FillRectangle(Brushes.Transparent, new Rect(0, 0, w, h));

        if (_isPressed)
            context.DrawRectangle(PressBrush, null, new Rect(0, 0, w, h), 3, 3);
        else if (_isHovered)
            context.DrawRectangle(HoverBrush, null, new Rect(0, 0, w, h), 3, 3);

        if (_iconDraw == null)
            return;

        double scale = Math.Min(w * 0.78 / 24.0, h * 0.78 / 24.0);
        double offsetX = (w - 24.0 * scale) / 2.0;
        double offsetY = (h - 24.0 * scale) / 2.0;

        using (context.PushTransform(Matrix.CreateTranslation(offsetX, offsetY)))
        using (context.PushTransform(Matrix.CreateScale(scale, scale)))
        {
            _iconDraw(context, _iconColor);
        }
    }
}

/// <summary>The "T5" label. Bright when the track is targeted, dim when not; click toggles targeting.</summary>
public class TargetButton : Border
{
    private readonly TextBlock _text;
    private bool _isTargeted;
    private bool _isHovered;
    private bool _isPressed;

    public event Action? Click;

    /// <summary>Modifier keys held when the last click was released (read inside the Click handler).</summary>
    public KeyModifiers ClickModifiers { get; private set; }

    public bool IsTargeted
    {
        get => _isTargeted;
        set { _isTargeted = value; Refresh(); }
    }

    public string Label
    {
        get => _text.Text ?? string.Empty;
        set => _text.Text = value;
    }

    public TargetButton(string label, bool isTargeted, double height)
    {
        Cursor = new Cursor(StandardCursorType.Hand);
        CornerRadius = new CornerRadius(3);
        Height = height;
        MinWidth = 28;
        Padding = new Thickness(5, 0);
        VerticalAlignment = VerticalAlignment.Center;

        _text = new TextBlock
        {
            Text = label,
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        Child = _text;
        IsTargeted = isTargeted;
    }

    private void Refresh()
    {
        Background = _isPressed
            ? ThemeColors.Neutral[6]
            : _isHovered
                ? ThemeColors.Neutral[5]
                : Brushes.Transparent;

        _text.Foreground = _isTargeted ? ThemeColors.Neutral[15] : ThemeColors.Neutral[9];
    }

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        _isHovered = true;
        Refresh();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _isHovered = false;
        Refresh();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            e.Handled = true;
            _isPressed = true;
            Refresh();
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (e.InitialPressMouseButton == MouseButton.Left)
        {
            e.Handled = true;
            _isPressed = false;
            Refresh();
            ClickModifiers = e.KeyModifiers;
            Click?.Invoke();
        }
    }
}