namespace SparkyEdit.Features;

using Avalonia;
using Avalonia.Controls;
using System;

/// <summary>How the models are shown, in both the Browse and the Downloaded page.</summary>
internal enum SketchfabViewStyle
{
    /// <summary>Big cards with a tall picture.</summary>
    Large,

    /// <summary>Small cards, many per row.</summary>
    Compact,

    /// <summary>One slim row per model.</summary>
    List,
}

/// <summary>
/// A wrapping grid whose items STRETCH to fill the row: it fits as many columns of at least <see cref="MinItemWidth"/> as the width allows and splits the
/// whole width between them, so there is never a leftover strip on the right (a plain WrapPanel keeps fixed widths and leaves it). Items in a row share
/// the height of the tallest one. A huge <see cref="MinItemWidth"/> gives a single column (the list view).
/// </summary>
internal sealed class FillWrapPanel : Panel
{
    private double _minItemWidth = 200;
    private double _spacing = 10;

    public double MinItemWidth
    {
        get => _minItemWidth;
        set
        {
            if (_minItemWidth == value) return;
            _minItemWidth = value;
            InvalidateMeasure();
        }
    }

    public double Spacing
    {
        get => _spacing;
        set
        {
            if (_spacing == value) return;
            _spacing = value;
            InvalidateMeasure();
        }
    }

    private int Columns(double width) => Math.Max(1, (int)Math.Floor((width + _spacing) / (_minItemWidth + _spacing)));

    private double ItemWidth(double width, int columns) => Math.Max(0, (width - _spacing * (columns - 1)) / columns);

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = double.IsInfinity(availableSize.Width) ? Math.Min(_minItemWidth, 4000) : availableSize.Width;
        int columns = Columns(width);
        double itemWidth = ItemWidth(width, columns);

        double height = 0;
        for (int i = 0; i < Children.Count; i += columns)
        {
            double rowHeight = 0;
            for (int j = i; j < Math.Min(i + columns, Children.Count); j++)
            {
                Children[j].Measure(new Size(itemWidth, double.PositiveInfinity));
                rowHeight = Math.Max(rowHeight, Children[j].DesiredSize.Height);
            }

            height += rowHeight + (i + columns < Children.Count ? _spacing : 0);
        }

        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        int columns = Columns(finalSize.Width);
        double itemWidth = ItemWidth(finalSize.Width, columns);

        double y = 0;
        for (int i = 0; i < Children.Count; i += columns)
        {
            double rowHeight = 0;
            for (int j = i; j < Math.Min(i + columns, Children.Count); j++)
                rowHeight = Math.Max(rowHeight, Children[j].DesiredSize.Height);

            for (int j = i; j < Math.Min(i + columns, Children.Count); j++)
                Children[j].Arrange(new Rect((j - i) * (itemWidth + _spacing), y, itemWidth, rowHeight));

            y += rowHeight + _spacing;
        }

        return finalSize;
    }
}
