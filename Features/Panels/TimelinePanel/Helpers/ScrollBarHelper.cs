namespace SparkyEdit.TimelinePanel.Helpers;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using SparkyEdit.Themes;
using System;

public class ScrollBarStyle
{
    // --- Sizing & Positioning ---
    public double BarWidth { get; set; } = 8.0;
    public double ThumbWidth { get; set; } = 4.0;
    public double CornerRadius { get; set; } = 2.0;
    public Thickness Margin { get; set; } = new(0); // ⚡ 0 margin removes the gap on the right edge
    public HorizontalAlignment ThumbAlignment { get; set; } = HorizontalAlignment.Right;

    // --- Colors & Alpha ---
    public IBrush TrackColor { get; set; } = Brushes.Transparent;
    public IBrush ThumbColor { get; set; } = ThemeColors.Neutral[6];
    public IBrush ThumbHoverColor { get; set; } = ThemeColors.Neutral[10];
    public IBrush ThumbPressedColor { get; set; } = ThemeColors.Primary[8];
    public double Opacity { get; set; } = 0.7;

    // --- Behavior ---
    public bool AutoHide { get; set; } = false;
    public bool ShowArrows { get; set; } = false;
    public bool Overlay { get; set; } = true; // ⚡ true = float over content; false = push content

    // --- Quick Presets ---
    public static ScrollBarStyle Minimal => new()
    {
        BarWidth = 6,
        ThumbWidth = 3,
        CornerRadius = 2,
        Opacity = 0.6,
        TrackColor = Brushes.Transparent,
        ThumbColor = ThemeColors.Neutral[7],
        ThumbHoverColor = ThemeColors.Neutral[11],
        ThumbPressedColor = ThemeColors.Primary[8],
        Margin = new(0),
        Overlay = true,
    };

    public static ScrollBarStyle Studio => new()
    {
        BarWidth = 10,
        ThumbWidth = 6,
        CornerRadius = 3,
        Opacity = 0.9,
        TrackColor = ThemeColors.Neutral[2],
        ThumbColor = ThemeColors.Neutral[6],
        ThumbHoverColor = ThemeColors.Neutral[9],
        ThumbPressedColor = ThemeColors.Primary[8],
        Margin = new(0),
        Overlay = true,
    };
}

public static class ScrollBarExtensions
{
    public static void ConfigureScrollBar(this ScrollViewer viewer, Action<ScrollBarStyle> configure)
    {
        var style = new ScrollBarStyle();
        configure(style);
        viewer.ConfigureScrollBar(style);
    }

    public static void ConfigureScrollBar(this ScrollViewer viewer, ScrollBarStyle? style = null)
    {
        style ??= new ScrollBarStyle();

        viewer.AllowAutoHide = style.AutoHide;

        // 1. Override Fluent Theme resource tokens (idle + expanded states)
        viewer.Resources["ScrollBarSize"] = style.BarWidth;
        viewer.Resources["ScrollBarTrackFill"] = style.TrackColor;
        viewer.Resources["ScrollBarTrackFillPointerOver"] = style.TrackColor;
        viewer.Resources["ScrollBarTrackStroke"] = Brushes.Transparent;
        viewer.Resources["ScrollBarTrackStrokePointerOver"] = Brushes.Transparent;
        viewer.Resources["ScrollBarBackground"] = style.TrackColor;
        viewer.Resources["ScrollBarBackgroundPointerOver"] = style.TrackColor;
        viewer.Resources["ScrollBarPanningThumbBackground"] = style.ThumbColor;
        viewer.Resources["ScrollBarThumbBackgroundColor"] = style.ThumbColor;
        viewer.Resources["ScrollBarThumbFillPointerOver"] = style.ThumbHoverColor;
        viewer.Resources["ScrollBarThumbFillPressed"] = style.ThumbPressedColor;

        // 2. Kill the solid grey TrackRect template rectangle
        var trackRectStyle = new Style(s => s.OfType<ScrollBar>().Template().OfType<Rectangle>())
        {
            Setters =
            {
                new Setter(Shape.FillProperty, style.TrackColor),
                new Setter(Shape.StrokeThicknessProperty, 0.0),
                new Setter(Visual.OpacityProperty, style.TrackColor == Brushes.Transparent ? 0.0 : 1.0),
                new Setter(Visual.IsVisibleProperty, style.TrackColor != Brushes.Transparent),
            }
        };

        // 3. ContentPresenter styling: Spans columns in Overlay mode, stays in Column 0 in Push mode
        var contentPresenterStyle = new Style(s => s.OfType<ScrollViewer>().Template().OfType<ScrollContentPresenter>())
        {
            Setters =
            {
                new Setter(Grid.ColumnSpanProperty, style.Overlay ? 2 : 1),
                new Setter(Grid.RowSpanProperty, style.Overlay ? 2 : 1),
            }
        };

        // 4. ScrollBar container styling: Floating overlay in col 0/span 2 vs Dedicated column 1 in push mode
        var scrollBarStyle = new Style(s => s.OfType<ScrollBar>())
        {
            Setters =
            {
                new Setter(Visual.OpacityProperty, style.Opacity),
                new Setter(Layoutable.WidthProperty, style.BarWidth),
                new Setter(Layoutable.MarginProperty, style.Margin),
                new Setter(TemplatedControl.BackgroundProperty, style.TrackColor),
                new Setter(Grid.ColumnProperty, style.Overlay ? 0 : 1),
                new Setter(Grid.ColumnSpanProperty, style.Overlay ? 2 : 1),
                new Setter(Layoutable.HorizontalAlignmentProperty, HorizontalAlignment.Right),
                new Setter(Visual.ZIndexProperty, style.Overlay ? 100 : 0),
            }
        };

        // 5. Hide / Show top & bottom arrow buttons
        var arrowsStyle = new Style(s => s.OfType<ScrollBar>().Template().OfType<RepeatButton>())
        {
            Setters =
            {
                new Setter(Visual.IsVisibleProperty, style.ShowArrows),
            }
        };

        // 6. Thumb pill styling
        var thumbStyle = new Style(s => s.OfType<ScrollBar>().Template().OfType<Thumb>())
        {
            Setters =
            {
                new Setter(Layoutable.WidthProperty, style.ThumbWidth),
                new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(style.CornerRadius)),
                new Setter(Layoutable.HorizontalAlignmentProperty, style.ThumbAlignment),
                new Setter(TemplatedControl.BackgroundProperty, style.ThumbColor),
            }
        };

        viewer.Styles.Clear();
        viewer.Styles.Add(contentPresenterStyle);
        viewer.Styles.Add(scrollBarStyle);
        viewer.Styles.Add(trackRectStyle);
        viewer.Styles.Add(arrowsStyle);
        viewer.Styles.Add(thumbStyle);
    }
}