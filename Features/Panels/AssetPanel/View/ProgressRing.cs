namespace SparkyEdit.AssetPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using System;

/// <summary>
/// Circular progress indicator: a faint full ring with the finished part drawn on top, clockwise from 12 o'clock.
/// Needs an explicit Width / Height (a plain <see cref="Control"/> measures to nothing).
/// </summary>
internal sealed class ProgressRing : Control
{
    private double _value;
    private double _thickness = 3;
    private IBrush _trackBrush = Brushes.Gray;
    private IBrush _fillBrush = Brushes.White;

    public ProgressRing()
    {
        IsHitTestVisible = false;
    }

    /// <summary>0 to 1.</summary>
    public double Value
    {
        get => _value;
        set
        {
            value = Math.Clamp(value, 0.0, 1.0);
            if (Math.Abs(_value - value) < 0.0005)
                return;
            _value = value;
            InvalidateVisual();
        }
    }

    public double Thickness
    {
        get => _thickness;
        set
        {
            if (Math.Abs(_thickness - value) < 0.001)
                return;
            _thickness = value;
            InvalidateVisual();
        }
    }

    public IBrush TrackBrush
    {
        get => _trackBrush;
        set
        {
            _trackBrush = value;
            InvalidateVisual();
        }
    }

    public IBrush FillBrush
    {
        get => _fillBrush;
        set
        {
            _fillBrush = value;
            InvalidateVisual();
        }
    }

    public override void Render(DrawingContext context)
    {
        double size = Math.Min(Bounds.Width, Bounds.Height);
        if (size <= _thickness)
            return;

        double r = (size - _thickness) / 2;
        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);

        context.DrawEllipse(null, new Pen(_trackBrush, _thickness), center, r, r);

        if (_value <= 0.0)
            return;

        if (_value >= 0.999)
        {
            context.DrawEllipse(null, new Pen(_fillBrush, _thickness), center, r, r);
            return;
        }

        double angle = -Math.PI / 2 + _value * 2 * Math.PI;
        var start = new Point(center.X, center.Y - r);
        var end = new Point(center.X + r * Math.Cos(angle), center.Y + r * Math.Sin(angle));

        var arc = new StreamGeometry();
        using (var g = arc.Open())
        {
            g.BeginFigure(start, false);
            g.ArcTo(end, new Size(r, r), 0, _value > 0.5, SweepDirection.Clockwise);
            g.EndFigure(false);
        }

        context.DrawGeometry(null, new Pen(_fillBrush, _thickness, lineCap: PenLineCap.Round), arc);
    }
}
