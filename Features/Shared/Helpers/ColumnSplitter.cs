namespace SparkyEdit.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using System;

/// <summary>
/// The draggable bar between the left panel column and the viewer. It sets the width of that column from the pointer's ABSOLUTE place in the grid, not from a
/// delta added to the layout as it is right now (what <see cref="GridSplitter"/> does). The viewer is a native window that follows a resize a moment late: with deltas
/// a late layout made the same movement count twice and then get corrected, so the bar and both sides shook while dragging. Here the width is a pure function of the
/// pointer, so a late layout changes nothing about where the bar ends up.
/// </summary>
public sealed class ColumnSplitter : Border
{
    private readonly Grid _grid;
    private readonly ColumnDefinition _column;   // the column that is sized (the left one)
    private readonly ColumnDefinition _other;    // the column on the other side: it keeps at least its MinWidth
    private bool _dragging;
    private double _grabOffset;                  // where in the left column the pointer took hold (pointer X minus the column's width at the press)

    public ColumnSplitter(Grid grid, int sizedColumn, int otherColumn)
    {
        _grid = grid;
        _column = grid.ColumnDefinitions[sizedColumn];
        _other = grid.ColumnDefinitions[otherColumn];
        Cursor = new Cursor(StandardCursorType.SizeWestEast);
        HorizontalAlignment = HorizontalAlignment.Stretch;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        _dragging = true;
        _grabOffset = e.GetPosition(_grid).X - _column.ActualWidth;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_dragging)
            return;

        double width = e.GetPosition(_grid).X - _grabOffset;
        double max = _grid.Bounds.Width - Bounds.Width - _other.MinWidth;
        double min = _column.MinWidth;
        width = Math.Round(Math.Clamp(width, min, Math.Max(min, max)));

        // Only a real change asks for a new layout pass
        if (Math.Abs(width - _column.Width.Value) >= 1 || _column.Width.GridUnitType != GridUnitType.Pixel)
            _column.Width = new GridLength(width, GridUnitType.Pixel);

        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_dragging)
            return;

        _dragging = false;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _dragging = false;
    }
}
