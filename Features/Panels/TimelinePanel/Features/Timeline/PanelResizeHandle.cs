namespace SparkyEdit.TimelinePanel.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using SparkyEdit.Themes;
using System;

/// <summary>
/// Top-edge handle of the timeline panel. Drag up to make the panel taller, down to make it shorter.
/// It resizes the panel's row in the parent Grid (that row becomes pixel-sized, the other row keeps the rest),
/// clamped to <see cref="MinPanelHeight"/> .. <see cref="MaxPanelFraction"/> of the window height.
/// </summary>
public sealed class PanelResizeHandle : Control
{
    /// <summary>The panel is never shorter than this (logical px)...</summary>
    public const double MinPanelHeight = 200;

    /// <summary>...nor taller than this share of the window's height.</summary>
    public const double MaxPanelFraction = 0.8;

    // Grip: a short thin line centred in the strip
    private const double GripWidth = 36;
    private const double GripThickness = 2;

    private readonly Control _panel;
    private bool _hover;
    private bool _drag;
    private double _startPointerY;
    private double _startHeight;

    public PanelResizeHandle(Control panel)
    {
        _panel = panel;
        Cursor = new Cursor(StandardCursorType.SizeNorthSouth);
    }

    public override void Render(DrawingContext context)
    {
        // Transparent fill so the whole strip is hit-testable
        context.DrawRectangle(Brushes.Transparent, null, new Rect(Bounds.Size));

        IBrush brush = _drag ? ThemeColors.Cyan[8] : _hover ? ThemeColors.Neutral[10] : ThemeColors.Neutral[5];
        double x = (Bounds.Width - GripWidth) / 2;
        double y = (Bounds.Height - GripThickness) / 2;
        context.DrawRectangle(brush, null, new RoundedRect(new Rect(x, y, GripWidth, GripThickness), GripThickness / 2));
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_panel.Parent is Grid parent)
            parent.PropertyChanged += OnParentPropertyChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_panel.Parent is Grid parent)
            parent.PropertyChanged -= OnParentPropertyChanged;
    }

    /// <summary>The window got smaller: a pixel-sized panel must still respect the 80% cap.</summary>
    private void OnParentPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != BoundsProperty || sender is not Grid parent)
            return;

        int row = Grid.GetRow(_panel);
        if (row < 0 || row >= parent.RowDefinitions.Count)
            return;

        var def = parent.RowDefinitions[row];
        if (def.Height.GridUnitType != GridUnitType.Pixel)
            return;

        double clamped = Clamp(def.Height.Value, parent);
        if (Math.Abs(clamped - def.Height.Value) > 0.5)
            def.Height = new GridLength(clamped, GridUnitType.Pixel);
    }

    private static double Clamp(double height, Grid parent)
    {
        double max = Math.Max(MinPanelHeight, parent.Bounds.Height * MaxPanelFraction);
        return Math.Clamp(height, MinPanelHeight, max);
    }

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        _hover = true;
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hover = false;
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || _panel.Parent is not Grid parent)
            return;

        _drag = true;
        _startPointerY = e.GetPosition(parent).Y;
        _startHeight = _panel.Bounds.Height;
        e.Pointer.Capture(this);
        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_drag || _panel.Parent is not Grid parent)
            return;

        int row = Grid.GetRow(_panel);
        var rows = parent.RowDefinitions;
        if (row < 0 || row >= rows.Count)
            return;

        double delta = _startPointerY - e.GetPosition(parent).Y; // up = taller
        double height = Clamp(_startHeight + delta, parent);

        for (int i = 0; i < rows.Count; i++)
            rows[i].Height = i == row ? new GridLength(height, GridUnitType.Pixel) : new GridLength(1, GridUnitType.Star);

        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_drag)
            return;

        _drag = false;
        e.Pointer.Capture(null);
        InvalidateVisual();
    }
}
