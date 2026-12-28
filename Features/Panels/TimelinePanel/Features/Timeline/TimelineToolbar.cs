namespace SparkyEdit.TimelinePanel.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Helpers;
using System;

/// <summary>
/// Compact toolbar for the timeline sidebar corner: a flat dropdown chip for the active tool and one for the
/// select type. Clicking a chip opens a menu with every option (and its shortcut); the current one is checked.
/// The chip is tinted with the accent colour while a non-default tool is active.
/// </summary>
public sealed class TimelineChip : Border
{
    private readonly IconView _icon;
    private readonly IconView _caret;
    private bool _hovered;
    private bool _accent;
    private long _closedAt = -1000;
    private ContextMenu? _openMenu;

    public Func<ContextMenu>? MenuFactory { get; set; }

    /// <summary>Plain toggle button instead of a dropdown (no <see cref="MenuFactory"/>): a click only raises this. Use with <see cref="ShowCaret"/> = false.</summary>
    public Action? Clicked { get; set; }

    /// <summary>The little ▾ after the icon. Off for a toggle chip.</summary>
    public bool ShowCaret
    {
        get => _caret.IsVisible;
        set => _caret.IsVisible = value;
    }

    public TimelineChip()
    {
        Height = 28;
        MinWidth = 28;
        CornerRadius = new CornerRadius(3);
        BorderThickness = new Thickness(1);
        Padding = new Thickness(3, 0, 2, 0);
        Cursor = new Cursor(StandardCursorType.Hand);
        VerticalAlignment = VerticalAlignment.Center;

        _icon = new IconView(null, 18) { VerticalAlignment = VerticalAlignment.Center };
        _caret = new IconView(ToolIcons.Caret, 10) { Margin = new Thickness(0, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };

        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        panel.Children.Add(_icon);
        panel.Children.Add(_caret);
        Child = panel;

        Restyle();
    }

    public void Set(IconDrawAction icon, string tooltip, bool accent)
    {
        _icon.IconDraw = icon;
        ToolTip.SetTip(this, tooltip);
        _accent = accent;
        Restyle();
    }

    private void Restyle()
    {
        // Same surface as the track headers below (Neutral[2]); hover lifts it one step
        Background = _hovered || _openMenu != null ? ThemeColors.Neutral[1] : ThemeColors.Neutral[2];
        // Active = only the icon changes colour (Cyan[10] is the readable accent shade in both themes: deep blue on light, pale on dark).
        // No coloured outline: with snapping, tool and select type lit at once it was loud and hard to read.
        BorderBrush = ThemeColors.Neutral[4];
        _icon.IconColor = _accent ? ThemeColors.Cyan[10] : ThemeColors.Neutral[11];
        _caret.IconColor = _accent ? ThemeColors.Cyan[10] : ThemeColors.Neutral[11];
    }

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        _hovered = true;
        Restyle();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hovered = false;
        Restyle();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        e.Handled = true;

        if (MenuFactory == null)
        {
            Clicked?.Invoke();
            return;
        }

        // Light-dismiss already closed the menu on this very press: that makes the click a "close", not a re-open.
        if (_openMenu != null)
        {
            _openMenu.Close();
            return;
        }
        if (Environment.TickCount64 - _closedAt < 250)
            return;

        var menu = MenuFactory?.Invoke();
        if (menu == null)
            return;

        _openMenu = menu;
        menu.Closed += (_, _) =>
        {
            _closedAt = Environment.TickCount64;
            _openMenu = null;
            Restyle();
        };
        menu.PlacementTarget = this;
        menu.Placement = PlacementMode.BottomEdgeAlignedLeft;
        menu.Open(this);
        Restyle();
    }
}

/// <summary>Builds the labels and menus used by the sidebar toolbar.</summary>
public static class TimelineToolbarItems
{
    public static string ToolName(TimelineTool tool) => ToolMenuName(tool);

    public static IconDrawAction ToolIcon(TimelineTool tool) => tool switch
    {
        TimelineTool.Selection => ToolIcons.Selection,
        TimelineTool.Slip => ToolIcons.Slip,
        TimelineTool.Slide => ToolIcons.Slide,
        TimelineTool.Razor => ToolIcons.Razor,
        TimelineTool.RippleEdit => ToolIcons.Ripple,
        TimelineTool.RollingEdit => ToolIcons.Rolling,
        TimelineTool.RateStretch => ToolIcons.Rate,
        TimelineTool.TrackSelectForward => ToolIcons.TrackForward,
        _ => ToolIcons.TrackBackward,
    };

    public static IconDrawAction SelectTypeIcon(TimelineSelectType type) => type switch
    {
        TimelineSelectType.FullClip => ToolIcons.Clips,
        TimelineSelectType.ClipEdges => ToolIcons.Edges,
        TimelineSelectType.Gap => ToolIcons.Gaps,
        _ => ToolIcons.Cuts,
    };

    private static string ToolMenuName(TimelineTool tool) => tool switch
    {
        TimelineTool.Selection => "Selection",
        TimelineTool.Slip => "Slip",
        TimelineTool.Slide => "Slide",
        TimelineTool.Razor => "Razor",
        TimelineTool.RippleEdit => "Ripple Edit",
        TimelineTool.RollingEdit => "Rolling Edit",
        TimelineTool.RateStretch => "Rate Stretch",
        TimelineTool.TrackSelectForward => "Track Select Forward",
        TimelineTool.TrackSelectBackward => "Track Select Backward",
        _ => tool.ToString(),
    };

    /// <summary>The key the tool is bound to right now (the user may have changed it in the Keyboard Shortcuts window).</summary>
    private static KeyGesture? ToolShortcut(TimelineTool tool)
    {
        ShortcutAction? action = tool switch
        {
            TimelineTool.Selection => ShortcutAction.ToolSelection,
            TimelineTool.Slide => ShortcutAction.ToolSlide,
            TimelineTool.RippleEdit => ShortcutAction.ToolRippleEdit,
            TimelineTool.RollingEdit => ShortcutAction.ToolRollingEdit,
            TimelineTool.RateStretch => ShortcutAction.ToolRateStretch,
            TimelineTool.TrackSelectForward => ShortcutAction.ToolTrackSelectForward,
            TimelineTool.TrackSelectBackward => ShortcutAction.ToolTrackSelectBackward,
            _ => null,
        };
        return action is { } a ? global::SparkyEdit.Features.ShortcutRegistry.Timeline.PrimaryOf(a) : null;
    }

    public static string SelectTypeName(TimelineSelectType type) => type switch
    {
        TimelineSelectType.FullClip => "Clips",
        TimelineSelectType.ClipEdges => "Edges",
        TimelineSelectType.Gap => "Gaps",
        _ => "Cuts",
    };

    private static MenuItem Item(string header, KeyGesture? hint, bool current, IconDrawAction icon, Action onClick)
    {
        var item = new MenuItem
        {
            Header = header,
            InputGesture = hint,
            Icon = new IconView(icon, 16) { IconColor = current ? ThemeColors.Cyan[8] : ThemeColors.Neutral[10] },
            FontSize = 11,
            FontWeight = current ? FontWeight.SemiBold : FontWeight.Normal,
        };
        item.Click += (_, _) => onClick();
        return item;
    }

    public static ContextMenu BuildToolMenu()
    {
        var menu = new ContextMenu();
        var current = TimelineContext.Instance.SelectedTool;
        foreach (var tool in Enum.GetValues<TimelineTool>())
        {
            var t = tool;
            var hint = ToolShortcut(t);
            menu.Items.Add(Item(ToolMenuName(t), hint, t == current, ToolIcon(t), () => TimelineContext.Instance.SelectedTool = t));
        }
        return menu;
    }

    public static ContextMenu BuildSelectTypeMenu()
    {
        var menu = new ContextMenu();
        var current = TimelineContext.Instance.SelectType;
        foreach (var type in Enum.GetValues<TimelineSelectType>())
        {
            var ty = type;
            menu.Items.Add(Item(SelectTypeName(ty), null, ty == current, SelectTypeIcon(ty), () => TimelineInput.Instance.SetSelectType(ty)));
        }
        return menu;
    }
}


/// <summary>Stroke icons for the toolbar, drawn on the 24x24 grid used by <see cref="IconView"/>.</summary>
public static class ToolIcons
{
    private static Pen P(IBrush c, double w = 1.8) => new(c, w, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
    private static void L(DrawingContext g, Pen p, double x1, double y1, double x2, double y2) => g.DrawLine(p, new Point(x1, y1), new Point(x2, y2));

    private static void Head(DrawingContext g, Pen p, double x, double y, double dir)
    {
        L(g, p, x, y, x - 3.5 * dir, y - 3.5);
        L(g, p, x, y, x - 3.5 * dir, y + 3.5);
    }

    private static void Box(DrawingContext g, Pen p, double x, double y, double w, double h) =>
        g.DrawRectangle(null, p, new Rect(x, y, w, h), 2, 2);

    private static readonly Geometry MagnetBody = StreamGeometry.Parse("M 4 3 H 9 V 12 A 3 3 0 0 0 15 12 V 3 H 20 V 12 A 8 8 0 0 1 4 12 Z");

    /// <summary>Snapping: an upright horseshoe magnet (outline body, two pole stripes), same stroke style as the other toolbar icons.</summary>
    public static void Magnet(DrawingContext g, IBrush c)
    {
        var p = P(c);
        g.DrawGeometry(null, p, MagnetBody);
        L(g, p, 4, 7.5, 9, 7.5);
        L(g, p, 15, 7.5, 20, 7.5);
    }

    private static readonly Geometry PlayheadHead = StreamGeometry.Parse("M 9 2.5 H 15 V 5.5 L 12 8.5 L 9 5.5 Z");

    /// <summary>Selection follows playhead: a playhead marker with its vertical line cutting through a clip box.</summary>
    public static void FollowPlayhead(DrawingContext g, IBrush c)
    {
        var p = P(c);
        Box(g, p, 3, 10, 18, 8.5);
        g.DrawGeometry(c, P(c, 1.2), PlayheadHead);
        L(g, p, 12, 8.5, 12, 21.5);
    }

    public static void Caret(DrawingContext g, IBrush c)
    {
        var p = P(c, 2.6);
        L(g, p, 5.5, 8.5, 12, 15.5);
        L(g, p, 12, 15.5, 18.5, 8.5);
    }

    public static void Selection(DrawingContext g, IBrush c)
    {
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(new Point(6, 3), true);
            ctx.LineTo(new Point(6, 19));
            ctx.LineTo(new Point(10.3, 15));
            ctx.LineTo(new Point(13.5, 21));
            ctx.LineTo(new Point(16.3, 19.7));
            ctx.LineTo(new Point(13.2, 13.8));
            ctx.LineTo(new Point(19, 13.5));
            ctx.EndFigure(true);
        }
        g.DrawGeometry(c, P(c, 1.2), geo);
    }

    public static void Slip(DrawingContext g, IBrush c)
    {
        var p = P(c);
        Box(g, p, 3, 6, 18, 12);
        L(g, p, 8, 12, 16, 12);
        Head(g, p, 8, 12, -1);
        Head(g, p, 16, 12, 1);
    }

    public static void Slide(DrawingContext g, IBrush c)
    {
        var p = P(c);
        g.DrawRectangle(c, null, new Rect(8, 6, 8, 12), 2, 2);
        L(g, p, 2.5, 12, 6, 12);
        Head(g, p, 2.5, 12, -1);
        L(g, p, 18, 12, 21.5, 12);
        Head(g, p, 21.5, 12, 1);
    }

    public static void Razor(DrawingContext g, IBrush c)
    {
        var p = P(c);
        g.DrawEllipse(null, p, new Point(6.5, 18), 2.8, 2.8);
        g.DrawEllipse(null, p, new Point(17.5, 18), 2.8, 2.8);
        L(g, p, 8.2, 15.8, 18, 3.5);
        L(g, p, 15.8, 15.8, 6, 3.5);
    }

    public static void Ripple(DrawingContext g, IBrush c)
    {
        var p = P(c);
        L(g, p, 17, 4, 17, 20);
        L(g, p, 3, 12, 13, 12);
        Head(g, p, 13, 12, 1);
        L(g, p, 20.5, 6, 20.5, 18);
    }

    public static void Rolling(DrawingContext g, IBrush c)
    {
        var p = P(c);
        L(g, p, 10, 5, 10, 19);
        L(g, p, 14, 5, 14, 19);
        L(g, p, 2.5, 12, 7, 12);
        Head(g, p, 2.5, 12, -1);
        L(g, p, 17, 12, 21.5, 12);
        Head(g, p, 21.5, 12, 1);
    }

    public static void Rate(DrawingContext g, IBrush c)
    {
        var p = P(c);
        g.DrawEllipse(null, p, new Point(12, 13.5), 7.5, 7.5);
        L(g, p, 12, 13.5, 12, 9);
        L(g, p, 12, 13.5, 15, 15);
        L(g, p, 9.5, 3, 14.5, 3);
    }

    public static void TrackForward(DrawingContext g, IBrush c)
    {
        var p = P(c, 2);
        L(g, p, 5, 6, 11, 12); L(g, p, 11, 12, 5, 18);
        L(g, p, 13, 6, 19, 12); L(g, p, 19, 12, 13, 18);
    }

    public static void TrackBackward(DrawingContext g, IBrush c)
    {
        var p = P(c, 2);
        L(g, p, 11, 6, 5, 12); L(g, p, 5, 12, 11, 18);
        L(g, p, 19, 6, 13, 12); L(g, p, 13, 12, 19, 18);
    }

    public static void Clips(DrawingContext g, IBrush c)
    {
        g.DrawRectangle(c, null, new Rect(3, 7, 18, 10), 2, 2);
    }

    public static void Edges(DrawingContext g, IBrush c)
    {
        var p = P(c, 2.4);
        L(g, p, 4.5, 5, 4.5, 19);
        L(g, p, 19.5, 5, 19.5, 19);
        var thin = new Pen(c, 1.4, new DashStyle(new double[] { 2, 2 }, 0), PenLineCap.Flat);
        L(g, thin, 8, 12, 16, 12);
    }

    public static void Gaps(DrawingContext g, IBrush c)
    {
        var p = P(c);
        g.DrawRectangle(c, null, new Rect(2, 7, 5, 10), 1.5, 1.5);
        g.DrawRectangle(c, null, new Rect(17, 7, 5, 10), 1.5, 1.5);
        L(g, p, 9.5, 12, 14.5, 12);
        Head(g, p, 9.5, 12, -1);
        Head(g, p, 14.5, 12, 1);
    }

    public static void Cuts(DrawingContext g, IBrush c)
    {
        g.DrawRectangle(c, null, new Rect(3, 8, 8.5, 8), 1.5, 1.5);
        g.DrawRectangle(c, null, new Rect(12.5, 8, 8.5, 8), 1.5, 1.5);
        L(g, P(c, 1.6), 12, 3.5, 12, 20.5);
    }
}
