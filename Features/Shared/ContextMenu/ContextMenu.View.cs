using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SparkyEdit.Themes;
using System;
using System.Collections.Generic;

namespace SparkyEdit.Features;

/// <summary>
/// Host for the open context menu. Add it as the last child of a grid that spans the whole window
/// (like NotificationView).
///
/// The menu itself lives in a <see cref="Popup"/>, i.e. its own top-level window. That matters because the
/// timeline canvas is a NativeControlHost (a Win32 HWND with a Veldrid swapchain), and a native child window
/// always paints above ordinary Avalonia visuals. A menu drawn inside this canvas would be hidden behind the
/// timeline; a popup window is not.
///
/// Input needs no extra wiring: InputDispatcher hooks every TopLevel (a popup root is one), so presses on the
/// items reach ContextMenuInput with the items' Tag-ed option in the hit-test snapshot, exactly as before.
/// </summary>
public class ContextMenuView : Canvas
{
    private const double MenuMinWidth = 210;
    private const double ItemHeight = 24;

    private readonly record struct OpenLevel(Popup Popup, Border Content, Border? OwnerRow);

    private readonly List<OpenLevel> _levels = [];

    // Open menu contents (root at index 0, submenus after it), so ContextMenuInput can tell whether a pointer event came from any menu window
    private static readonly List<Control> s_menuContents = [];

    /// <summary>
    /// Hit-tests a screen-pixel position against the open menus (topmost submenu first). Returns true when the position is anywhere on a menu;
    /// <paramref name="option"/> is the option row under it, if any. Used by the timeline's native window, which receives
    /// raw Win32 mouse messages and must know when they land on the menu.
    /// </summary>
    internal static bool TryHitTestScreen(PixelPoint screen, out ContextMenuOption? option)
    {
        option = null;
        for (int i = s_menuContents.Count - 1; i >= 0; i--)
        {
            if (s_menuContents[i] is not Border menu || !ContainsScreen(menu, screen))
                continue;

            if (menu.Child is Panel rows)
            {
                foreach (Control row in rows.Children)
                {
                    if (row is Border { Tag: ContextMenuOption o } && ContainsScreen(row, screen))
                    {
                        option = o;
                        break;
                    }
                }
            }

            return true;
        }

        return false;
    }

    internal static string DescribeScreenBounds()
    {
        if (s_menuContents.Count == 0 || s_menuContents[0] is not Control menu || TopLevel.GetTopLevel(menu) is not { } top)
            return "<no menu>";

        PixelPoint o = menu.PointToScreen(new Point(0, 0));
        double s = top.RenderScaling;
        return $"x={o.X}..{o.X + (int)(menu.Bounds.Width * s)}, y={o.Y}..{o.Y + (int)(menu.Bounds.Height * s)}";
    }

    private static bool ContainsScreen(Control control, PixelPoint screen)
    {
        if (TopLevel.GetTopLevel(control) is not { } top)
            return false;

        PixelPoint origin = control.PointToScreen(new Point(0, 0));
        double scale = top.RenderScaling;
        return screen.X >= origin.X && screen.X < origin.X + control.Bounds.Width * scale
            && screen.Y >= origin.Y && screen.Y < origin.Y + control.Bounds.Height * scale;
    }

    /// <summary>True when <paramref name="top"/> is one of the popup windows that currently hosts a menu or submenu.</summary>
    internal static bool IsMenuWindow(TopLevel? top)
    {
        if (top == null)
            return false;
        for (int i = 0; i < s_menuContents.Count; i++)
        {
            if (ReferenceEquals(TopLevel.GetTopLevel(s_menuContents[i]), top))
                return true;
        }
        return false;
    }

    public ContextMenuView()
    {
        ContextMenuPortal.Instance.Opened += OnOpened;
        ContextMenuPortal.Instance.Closed += OnClosed;
    }

    private void OnOpened(UIPoint position, IReadOnlyList<ContextMenuOption> options)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnOpened(position, options));
            return;
        }

        RemoveMenu();

        // The portal speaks window coordinates; this overlay does not have to start at the window's origin
        Point at = TopLevel.GetTopLevel(this)?.TranslatePoint(new Point(position.X, position.Y), this)
                   ?? new Point(position.X, position.Y);

        Border content = BuildMenu(options, depth: 0);
        var popup = new Popup
        {
            PlacementTarget = this,
            // Top-left corner of the menu at the pointer; the popup flips/slides itself when it would leave the screen
            Placement = PlacementMode.BottomEdgeAlignedLeft,
            PlacementRect = new Rect(at, new Size(1, 1)),
            IsLightDismissEnabled = false, // ContextMenuInput dismisses on the next press (also presses on the HWND)
            WindowManagerAddShadowHint = false, // the rounded border would sit inside a square OS shadow
            Child = content,
        };

        _levels.Add(new OpenLevel(popup, content, OwnerRow: null));
        s_menuContents.Add(content);
        Children.Add(popup);
        popup.IsOpen = true;
    }

    private void OpenSubmenu(int depth, Border ownerRow, IReadOnlyList<ContextMenuOption> children)
    {
        if (_levels.Count > depth + 1 && ReferenceEquals(_levels[depth + 1].OwnerRow, ownerRow))
            return;

        CloseFromLevel(depth + 1);

        PixelPoint rowTopLeftScreen = ownerRow.PointToScreen(new Point(0, 0));
        PixelPoint rowBottomRightScreen = ownerRow.PointToScreen(new Point(ownerRow.Bounds.Width, ownerRow.Bounds.Height));
        Point topLeft = this.PointToClient(rowTopLeftScreen);
        Point bottomRight = this.PointToClient(rowBottomRightScreen);
        var placementRect = new Rect(topLeft, new Size(Math.Max(1, bottomRight.X - topLeft.X), Math.Max(1, bottomRight.Y - topLeft.Y)));

        Border content = BuildMenu(children, depth + 1);
        var popup = new Popup
        {
            PlacementTarget = this,
            Placement = PlacementMode.RightEdgeAlignedTop,
            PlacementRect = placementRect,
            HorizontalOffset = -2,
            VerticalOffset = -1,
            IsLightDismissEnabled = false,
            WindowManagerAddShadowHint = false,
            Child = content,
        };

        ownerRow.Background = ThemeColors.Neutral[4];
        _levels.Add(new OpenLevel(popup, content, ownerRow));
        s_menuContents.Add(content);
        Children.Add(popup);
        popup.IsOpen = true;
    }

    private void OnClosed()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(OnClosed);
            return;
        }

        RemoveMenu();
    }

    private void RemoveMenu() => CloseFromLevel(0);

    private void CloseFromLevel(int fromDepth)
    {
        for (int i = _levels.Count - 1; i >= fromDepth; i--)
        {
            OpenLevel level = _levels[i];
            _levels.RemoveAt(i);
            level.Popup.IsOpen = false;
            Children.Remove(level.Popup);
            s_menuContents.Remove(level.Content);
            if (level.OwnerRow != null)
                level.OwnerRow.Background = Brushes.Transparent;
        }
    }

    private Border BuildMenu(IReadOnlyList<ContextMenuOption> options, int depth)
    {
        var stack = new StackPanel { MinWidth = MenuMinWidth };
        bool anyIcon = false;
        foreach (ContextMenuOption option in options)
            anyIcon |= option.Icon != MenuIcon.None || option.IconDraw != null;
        foreach (ContextMenuOption option in options)
            stack.Children.Add(BuildItem(option, anyIcon, depth));

        return new Border
        {
            Background = ThemeColors.Neutral[2],
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            ClipToBounds = true, // rows run edge to edge; keep their hover fill inside the rounded corners
            Child = stack,
        };
    }

    private Border BuildItem(ContextMenuOption option, bool anyIcon, int depth)
    {
        if (option.IsSeparator)
        {
            return new Border
            {
                Height = 7,
                Background = Brushes.Transparent,
                Child = new Border
                {
                    Height = 1,
                    Margin = new Thickness(8, 0),
                    Background = ThemeColors.Neutral[4],
                    VerticalAlignment = VerticalAlignment.Center,
                },
            };
        }

        IBrush hover = ThemeColors.Neutral[4];
        bool enabled = option.IsEnabled;

        var label = new TextBlock
        {
            Text = option.Text,
            Foreground = !enabled ? ThemeColors.Neutral[7] : option.IsDestructive ? ThemeColors.Danger[9] : ThemeColors.Neutral[12],
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        if (anyIcon)
        {
            var icon = new MenuIconView(option.Icon, option.IconDraw, !enabled ? ThemeColors.Neutral[7] : option.IsDestructive ? ThemeColors.Danger[9] : ThemeColors.Neutral[11])
            {
                Margin = new Thickness(0, 0, 9, 0),
            };
            row.Children.Add(icon); // column 0
        }
        Grid.SetColumn(label, 1);
        row.Children.Add(label);
        if (option.HasSubmenu)
        {
            var chevron = new TextBlock
            {
                Text = "▸",
                Foreground = !enabled ? ThemeColors.Neutral[7] : ThemeColors.Neutral[9],
                FontSize = 11,
                Margin = new Thickness(18, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(chevron, 2);
            row.Children.Add(chevron);
        }
        else if (!string.IsNullOrEmpty(option.Shortcut))
        {
            var hint = new TextBlock
            {
                Text = option.Shortcut,
                Foreground = ThemeColors.Neutral[7],
                FontSize = 11,
                Margin = new Thickness(24, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(hint, 2);
            row.Children.Add(hint);
        }

        var item = new Border
        {
            Tag = option, // ContextMenuInput finds the option again through the hit test
            Height = ItemHeight,
            Background = Brushes.Transparent, // transparent but not null, so the whole row is hit-testable
            Padding = new Thickness(10, 0),
            Child = row,
        };

        item.PointerEntered += (_, _) =>
        {
            if (enabled)
                item.Background = hover;
            if (enabled && option.HasSubmenu)
                OpenSubmenu(depth, item, option.Children!);
            else
                CloseFromLevel(depth + 1);
        };
        item.PointerExited += (_, _) =>
        {
            if (_levels.Count > depth + 1 && ReferenceEquals(_levels[depth + 1].OwnerRow, item))
                return;
            item.Background = Brushes.Transparent;
        };

        // The option is picked here, on the item's own pointer event, rather than through the dispatcher's hit-test
        // snapshot: the popup is its own window, and this is the one path that cannot miss the item that was released.
        item.PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton != Avalonia.Input.MouseButton.Left)
                return;

            if (!enabled)
            {
                e.Handled = true; // a disabled row swallows the click and the menu stays open
                return;
            }

            Point p = e.GetPosition(item);
            if (p.X < 0 || p.Y < 0 || p.X > item.Bounds.Width || p.Y > item.Bounds.Height)
                return; // released outside the row: not a selection

            e.Handled = true;
            if (option.HasSubmenu)
            {
                OpenSubmenu(depth, item, option.Children!);
                return;
            }

            ContextMenuPortal.Instance.Select(option);
        };
        return item;
    }
}

/// <summary>The icon of a menu row: 14 x 14, drawn with the shared vector helpers.</summary>
internal sealed class MenuIconView : Control
{
    private readonly MenuIcon _icon;
    private readonly global::SparkyEdit.TimelinePanel.Helpers.IconDrawAction? _draw;
    private readonly IBrush _brush;

    public MenuIconView(MenuIcon icon, global::SparkyEdit.TimelinePanel.Helpers.IconDrawAction? draw, IBrush brush)
    {
        _icon = icon;
        _draw = draw;
        _brush = brush;
        Width = draw != null ? 16 : 14;
        Height = draw != null ? 16 : 14;
        VerticalAlignment = VerticalAlignment.Center;
        IsHitTestVisible = false;
    }

    public override void Render(DrawingContext context)
    {
        if (_draw != null)
        {
            using (context.PushTransform(Matrix.CreateScale(Bounds.Width / 24.0, Bounds.Height / 24.0)))
                _draw(context, _brush);
            return;
        }

        var c = new Point(Bounds.Width / 2, Bounds.Height / 2);
        switch (_icon)
        {
            case MenuIcon.Diamond:
                global::SparkyEdit.Helpers.VectorIcons.DrawDiamond(context, c, 5.2, _brush, null);
                break;
            case MenuIcon.Square:
                global::SparkyEdit.Helpers.VectorIcons.DrawSquare(context, c, 5.4, _brush, null);
                break;
            case MenuIcon.Trash:
                global::SparkyEdit.Helpers.VectorIcons.DrawTrash(context, c, _brush);
                break;
            case MenuIcon.Track:
                global::SparkyEdit.Helpers.VectorIcons.DrawTrack(context, c, _brush);
                break;
            case MenuIcon.Lanes:
                global::SparkyEdit.Helpers.VectorIcons.DrawLanes(context, c, _brush);
                break;
            case MenuIcon.Curve:
                global::SparkyEdit.Helpers.VectorIcons.DrawSpeedCurve(context, c, _brush);
                break;
        }
    }
}
