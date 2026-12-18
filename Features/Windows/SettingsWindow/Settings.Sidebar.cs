namespace SparkyEdit.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Helpers;
using System;

/// <summary>
/// One entry of the settings sidebar: an icon, the page name, a small accent bar on the left while selected, and a soft hover fill.
/// All colours are <see cref="ThemeColors"/> brushes, so light / dark follows by itself.
/// </summary>
internal sealed class SettingsSidebarItem
{
    private readonly Border _root;
    private readonly Border _indicator;
    private readonly IconView _icon;
    private readonly TextBlock _label;
    private bool _selected;
    private bool _hovered;

    public Control Root => _root;

    public SettingsSidebarItem(string title, IconDrawAction icon)
    {
        _indicator = new Border
        {
            Width = 3,
            Height = 18,
            CornerRadius = new CornerRadius(2),
            Background = ThemeColors.Primary[8],
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0),
            IsVisible = false,
        };

        _icon = new IconView(icon, 18) { IconColor = ThemeColors.Neutral[10], VerticalAlignment = VerticalAlignment.Center };
        _label = new TextBlock
        {
            Text = title,
            FontSize = 15,
            Foreground = ThemeColors.Neutral[12],
            VerticalAlignment = VerticalAlignment.Center,
        };

        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            Margin = new Thickness(16, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _icon, _label },
        };

        var grid = new Grid { Height = 40 };
        grid.Children.Add(content);
        grid.Children.Add(_indicator);

        _root = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = Brushes.Transparent,
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = grid,
        };

        _root.PointerEntered += (_, _) => { _hovered = true; Apply(); };
        _root.PointerExited += (_, _) => { _hovered = false; Apply(); };
    }

    public void SetSelected(bool selected)
    {
        _selected = selected;
        Apply();
    }

    private void Apply()
    {
        _indicator.IsVisible = _selected;
        _root.Background = _selected ? ThemeColors.Neutral[4] : _hovered ? ThemeColors.Neutral[3] : Brushes.Transparent;
        _label.Foreground = _selected ? ThemeColors.Neutral[15] : _hovered ? ThemeColors.Neutral[14] : ThemeColors.Neutral[12];
        _label.FontWeight = _selected ? FontWeight.SemiBold : FontWeight.Normal;
        _icon.IconColor = _selected ? ThemeColors.Primary[8] : _hovered ? ThemeColors.Neutral[13] : ThemeColors.Neutral[10];
    }
}

/// <summary>Stroke icons for the settings sidebar, on the same 24x24 grid as the other icon sets so they can be shown through <see cref="IconView"/>.</summary>
internal static class SettingsIcons
{
    private static Pen P(IBrush c, double w = 1.9) => new(c, w, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
    private static void L(DrawingContext g, Pen p, double x1, double y1, double x2, double y2) => g.DrawLine(p, new Point(x1, y1), new Point(x2, y2));

    private static readonly Geometry PlayShape = StreamGeometry.Parse("M 10.5 8 L 10.5 13.5 L 15 10.75 Z");
    private static readonly Geometry Speaker = StreamGeometry.Parse("M 4 9.5 H 8 L 13 5.5 V 18.5 L 8 14.5 H 4 Z");
    private static readonly Geometry WaveSmall = StreamGeometry.Parse("M 16 9 A 4.5 4.5 0 0 1 16 15");
    private static readonly Geometry WaveBig = StreamGeometry.Parse("M 18.5 6.5 A 8 8 0 0 1 18.5 17.5");
    private static readonly Geometry CylinderSides = StreamGeometry.Parse("M 4.5 6 V 18 C 4.5 19.5 7.9 20.7 12 20.7 C 16.1 20.7 19.5 19.5 19.5 18 V 6");
    private static readonly Geometry CylinderMiddle = StreamGeometry.Parse("M 4.5 12 C 4.5 13.5 7.9 14.7 12 14.7 C 16.1 14.7 19.5 13.5 19.5 12");
    private static readonly Geometry CubeOutline = StreamGeometry.Parse("M 12 2.5 L 20.5 7.5 L 20.5 16.5 L 12 21.5 L 3.5 16.5 L 3.5 7.5 Z");
    private static readonly Geometry CubeEdges = StreamGeometry.Parse("M 3.5 7.5 L 12 12.5 L 20.5 7.5 M 12 12.5 V 21.5");

    /// <summary>Three sliders.</summary>
    public static void General(DrawingContext g, IBrush c)
    {
        Pen p = P(c);
        L(g, p, 4, 6, 6.8, 6);    L(g, p, 11.2, 6, 20, 6);    g.DrawEllipse(null, p, new Point(9, 6), 2.2, 2.2);
        L(g, p, 4, 12, 13.8, 12); L(g, p, 18.2, 12, 20, 12);  g.DrawEllipse(null, p, new Point(16, 12), 2.2, 2.2);
        L(g, p, 4, 18, 5.8, 18);  L(g, p, 10.2, 18, 20, 18);  g.DrawEllipse(null, p, new Point(8, 18), 2.2, 2.2);
    }

    /// <summary>A grid of panels (a wide pane on top, two below).</summary>
    public static void Layout(DrawingContext g, IBrush c)
    {
        Pen p = P(c);
        g.DrawRectangle(null, p, new Rect(3.5, 4, 17, 16), 2.5, 2.5);
        L(g, p, 3.5, 10, 20.5, 10);
        L(g, p, 10, 10, 10, 20);
    }

    /// <summary>Staggered clips on tracks.</summary>
    public static void Timeline(DrawingContext g, IBrush c)
    {
        Pen p = P(c);
        g.DrawRectangle(null, p, new Rect(4, 5, 10, 3.5), 1.5, 1.5);
        g.DrawRectangle(null, p, new Rect(9, 10.5, 11, 3.5), 1.5, 1.5);
        g.DrawRectangle(null, p, new Rect(6, 16, 9, 3.5), 1.5, 1.5);
    }

    /// <summary>A monitor with a play triangle.</summary>
    public static void Viewer(DrawingContext g, IBrush c)
    {
        Pen p = P(c);
        g.DrawRectangle(null, p, new Rect(3, 4.5, 18, 12.5), 2.5, 2.5);
        L(g, p, 12, 17, 12, 20.5);
        L(g, p, 8, 20.5, 16, 20.5);
        g.DrawGeometry(null, p, PlayShape);
    }

    /// <summary>A speaker with sound waves.</summary>
    public static void Audio(DrawingContext g, IBrush c)
    {
        Pen p = P(c);
        g.DrawGeometry(null, p, Speaker);
        g.DrawGeometry(null, p, WaveSmall);
        g.DrawGeometry(null, p, WaveBig);
    }

    /// <summary>A chip with pins.</summary>
    public static void Graphics(DrawingContext g, IBrush c)
    {
        Pen p = P(c);
        g.DrawRectangle(null, p, new Rect(6, 6, 12, 12), 2.5, 2.5);
        g.DrawRectangle(null, p, new Rect(9.5, 9.5, 5, 5), 1, 1);
        foreach (double v in new[] { 9.5, 14.5 })
        {
            L(g, p, v, 3, v, 6);
            L(g, p, v, 18, v, 21);
            L(g, p, 3, v, 6, v);
            L(g, p, 18, v, 21, v);
        }
    }

    /// <summary>A database cylinder.</summary>
    public static void Storage(DrawingContext g, IBrush c)
    {
        Pen p = P(c);
        g.DrawEllipse(null, p, new Point(12, 6), 7.5, 2.7);
        g.DrawGeometry(null, p, CylinderSides);
        g.DrawGeometry(null, p, CylinderMiddle);
    }

    /// <summary>A 3D cube.</summary>
    public static void Sketchfab(DrawingContext g, IBrush c)
    {
        Pen p = P(c);
        g.DrawGeometry(null, p, CubeOutline);
        g.DrawGeometry(null, p, CubeEdges);
    }

    public static IconDrawAction For(SettingsPage page) => page switch
    {
        SettingsPage.General => General,
        SettingsPage.Layout => Layout,
        SettingsPage.Timeline => Timeline,
        SettingsPage.Viewer => Viewer,
        SettingsPage.Audio => Audio,
        SettingsPage.Graphics => Graphics,
        SettingsPage.Storage => Storage,
        SettingsPage.Sketchfab => Sketchfab,
        _ => General,
    };
}
