namespace SparkyEdit;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using SparkyEdit.Themes;
using System;

/// <summary>
/// A very subtle sign of which panel owns the keyboard (<see cref="SparkyContext.FocusedPanel"/>): a thin line in the theme's primary colour along the top edge of that panel.
/// It sits on the panels' own strips (the tab bar of the left cell, the strip above the viewer, the timeline's tab bar), never over a native window, which would cover it.
/// Pure overlay: it takes no input and draws nothing while no panel is focused.
/// </summary>
public sealed class FocusIndicator : Control
{
    private const double Thickness = 2;
    private const double LineOpacity = 0.6;
    private const int RampStep = 5; // a mid-dark step of the primary ramp: reads as "focused" without glowing like the accent colour (8)

    private readonly Func<AppPanel, Control?> _targetOf;
    private Rect _lastDrawn;

    /// <param name="targetOf">The control whose top edge shows the focus of a panel (null: that panel shows nothing).</param>
    public FocusIndicator(Func<AppPanel, Control?> targetOf)
    {
        _targetOf = targetOf;
        IsHitTestVisible = false;
        Focusable = false;
        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch;
        SparkyContext.FocusedPanelChanged += _ => Dispatcher.UIThread.Post(InvalidateVisual);
        LayoutUpdated += (_, _) =>
        {
            // the panels move when the window or a splitter is resized: draw the line again only when its place changed
            if (CurrentRect() != _lastDrawn)
                InvalidateVisual();
        };
    }

    private Rect CurrentRect()
    {
        if (_targetOf(SparkyContext.FocusedPanel) is not { IsVisible: true } target || target.Bounds.Width <= 0)
            return default;
        Point? origin = target.TranslatePoint(new Point(0, 0), this);
        return origin is { } p ? new Rect(p.X, p.Y, target.Bounds.Width, Thickness) : default;
    }

    public override void Render(DrawingContext context)
    {
        Rect line = CurrentRect();
        _lastDrawn = line;
        if (line == default)
            return;
        using (context.PushOpacity(LineOpacity))
            context.FillRectangle(ThemeColors.Primary[RampStep], line);
    }
}
