namespace SparkyEdit.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using SparkyEdit.Themes;
using System;

/// <summary>
/// The strip between two docked panels (see <see cref="DockHost"/>). It carries a very subtle grip in its middle, drawn along the
/// strip: a short vertical line on the strip between side-by-side panels, a short horizontal line on the strip between stacked
/// ones. The grip is the only visible hint that the strip can be dragged: quiet at rest, a little stronger on hover and while dragging.
/// Dragging itself is wired by <see cref="DockHost"/>, which owns the split ratio.
/// </summary>
internal sealed class DockSplitter : Control
{
    /// <summary>Thickness of the strip (logical px): thin to stay out of the way, thick enough to grab.</summary>
    public const double Thickness = 6;

    private const double GripLength = 32;
    private const double GripWidth = 2;

    private readonly bool _verticalStrip;
    private bool _drag;

    /// <param name="verticalStrip">True for the strip between side-by-side panels (it runs top to bottom and is dragged left / right).</param>
    public DockSplitter(bool verticalStrip)
    {
        _verticalStrip = verticalStrip;
        Cursor = new Cursor(verticalStrip ? StandardCursorType.SizeWestEast : StandardCursorType.SizeNorthSouth);
    }

    /// <summary>Current split ratio (set by <see cref="DockHost"/>). Used by the dev panel's resize test.</summary>
    internal Func<double>? GetRatio { get; set; }

    /// <summary>Applies a split ratio exactly like a mouse drag does, without saving the layout (set by <see cref="DockHost"/>).</summary>
    internal Action<double>? SetRatio { get; set; }

    /// <summary>True for the strip between side-by-side panels.</summary>
    internal bool IsVerticalStrip => _verticalStrip;

    /// <summary>Set by the host while the user drags the strip.</summary>
    public bool IsDragging
    {
        get => _drag;
        set
        {
            if (_drag == value)
                return;
            _drag = value;
            InvalidateVisual();
        }
    }

    public override void Render(DrawingContext context)
    {
        // The strip colour, painted here: it also makes the whole strip hit-testable
        context.DrawRectangle(ThemeColors.Neutral[3], null, new Rect(Bounds.Size));

        double along = _verticalStrip ? Bounds.Height : Bounds.Width;
        double length = Math.Min(GripLength, along * 0.5); // never longer than half of a short strip
        if (length < 8)
            return;

        IBrush brush = _drag ? ThemeColors.Neutral[11] : IsPointerOver ? ThemeColors.Neutral[9] : ThemeColors.Neutral[6];
        Rect grip = _verticalStrip
            ? new Rect((Bounds.Width - GripWidth) / 2, (Bounds.Height - length) / 2, GripWidth, length)
            : new Rect((Bounds.Width - length) / 2, (Bounds.Height - GripWidth) / 2, length, GripWidth);
        context.DrawRectangle(brush, null, new RoundedRect(grip, GripWidth / 2));
    }

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        InvalidateVisual();
    }
}
