using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using SparkyEdit.Themes;
using System;

namespace SparkyEdit.TimelinePanel.Helpers;

/// <summary>
/// A lightweight delegate representing a direct GPU drawing command.
/// Passing static methods matching this signature costs 0 allocations at runtime.
/// </summary>
public delegate void IconDrawAction(DrawingContext context, IBrush color);

public static class IconUtils
{
    public static void DrawSlash(DrawingContext context, IBrush color)
    {
        context.DrawLine(new Pen(ThemeColors.Neutral[3], 4, lineCap: PenLineCap.Round), new Point(3, 3), new Point(21, 21));
        context.DrawLine(new Pen(color, 2, lineCap: PenLineCap.Round), new Point(3, 3), new Point(21, 21));
    }
}

public class IconView : Control
{
    private IconDrawAction? _iconDraw;
    private IBrush _iconColor = Brushes.White;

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

    public IconView(IconDrawAction? iconDraw = null, double size = 12)
    {
        _iconDraw = iconDraw;
        Width = size;
        Height = size;
        IsHitTestVisible = false;
    }

    public sealed override void Render(DrawingContext context)
    {
        if (_iconDraw == null || Bounds.Width <= 0 || Bounds.Height <= 0) return;

        double scale = Math.Min(Bounds.Width / 24.0, Bounds.Height / 24.0);
        double offsetX = (Bounds.Width - (24.0 * scale)) / 2.0;
        double offsetY = (Bounds.Height - (24.0 * scale)) / 2.0;

        using (context.PushTransform(Matrix.CreateTranslation(offsetX, offsetY)))
        using (context.PushTransform(Matrix.CreateScale(scale, scale)))
        {
            _iconDraw(context, _iconColor);
        }
    }
}