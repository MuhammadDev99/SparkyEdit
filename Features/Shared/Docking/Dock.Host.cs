namespace SparkyEdit.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using SparkyEdit.Themes;
using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// Shows a <see cref="DockNode"/> split / tab-group tree. It lays out its own children: every panel sits in a slot that is a direct child and stays attached while the
/// layout changes around it (open, close, tab switch, move inside the window), so panels keep their state and native GPU surfaces are not re-created.
/// A panel leaves its slot only when it closes or moves to another window.
/// </summary>
internal sealed class DockHost : Panel
{
    internal const double HeaderHeight = 26;
    internal const double MinPaneWidth = 220;
    internal const double MinPaneHeight = 140;

    /// <summary>True when a tab group of this size can be split in two without either half going under the minimum pane size.</summary>
    internal static bool CanSplit(Size groupSize, bool sideBySide) => sideBySide
        ? groupSize.Width >= 2 * MinPaneWidth + DockSplitter.Thickness
        : groupSize.Height >= 2 * MinPaneHeight + DockSplitter.Thickness;

    private readonly DockWorkspaceManager _manager;
    private readonly bool _isFloating;
    private readonly Dictionary<string, Border> _slots = new(StringComparer.Ordinal);
    private readonly Dictionary<DockNode, (Border Outline, Control Header)> _chrome = new();
    private readonly Dictionary<DockNode, DockSplitter> _splitters = new();
    private readonly Dictionary<DockNode, Rect> _rects = new();
    private readonly Dictionary<DockNode, double> _tabScrollOffsets = new();
    private readonly Dictionary<DockNode, string?> _lastActiveTabs = new();
    private readonly Border _hint;
    private readonly TextBlock _hintLabel;
    private Rect _hintRect;

    internal sealed record TabGroupSlot(DockNode Node, Rect Bounds);

    public DockNode RootNode { get; private set; }

    public DockHost(DockWorkspaceManager manager, DockNode root, bool isFloating = false)
    {
        _manager = manager;
        _isFloating = isFloating;
        RootNode = root;
        ClipToBounds = true;

        // Drop-zone highlight drawn inside the host (always works, no extra OS window). Native GPU surfaces draw over it, so the manager
        // uses the click-through overlay window for those instead.
        Color accent = ThemeColors.Primary[9].Color;
        _hintLabel = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _hint = new Border
        {
            IsVisible = false,
            IsHitTestVisible = false,
            ZIndex = 1000,
            Background = new SolidColorBrush(Color.FromArgb(90, accent.R, accent.G, accent.B)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(230, accent.R, accent.G, accent.B)),
            BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(4),
            Child = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(200, 20, 20, 24)),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(10, 4),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Child = _hintLabel,
            },
        };
        Children.Add(_hint);
        Rebuild();
    }

    /// <summary>Shows the drop highlight over <paramref name="rect"/> (host coordinates) while a panel is dragged.</summary>
    internal void ShowDropHint(Rect rect, string label)
    {
        if (_hint.IsVisible && _hintRect == rect && _hintLabel.Text == label)
            return;
        _hintRect = rect;
        _hintLabel.Text = label;
        _hint.IsVisible = true;
        InvalidateArrange();
    }

    internal void HideDropHint()
    {
        if (!_hint.IsVisible)
            return;
        _hint.IsVisible = false;
        _hintRect = default;
        InvalidateArrange();
    }

    public void SetRoot(DockNode root)
    {
        RootNode = root;
        Rebuild();
    }

    /// <summary>The tab groups on screen, in host coordinates (valid after a layout pass).</summary>
    internal IEnumerable<TabGroupSlot> TabGroups =>
        _chrome.Keys.Where(_rects.ContainsKey).Select(n => new TabGroupSlot(n, _rects[n]));

    /// <summary>Brings the children in line with the tree. Panel slots that are still wanted are left exactly where they are.</summary>
    public void Rebuild()
    {
        foreach ((Border outline, Control header) in _chrome.Values)
        {
            Children.Remove(outline);
            Children.Remove(header);
        }
        _chrome.Clear();
        foreach (DockSplitter splitter in _splitters.Values)
            Children.Remove(splitter);
        _splitters.Clear();
        _rects.Clear();

        var wanted = new HashSet<string>(StringComparer.Ordinal);
        var shown = new List<string>();
        Build(RootNode, wanted, shown);

        foreach (DockNode stale in _tabScrollOffsets.Keys.Where(k => !_chrome.ContainsKey(k)).ToList())
            _tabScrollOffsets.Remove(stale);
        foreach (DockNode stale in _lastActiveTabs.Keys.Where(k => !_chrome.ContainsKey(k)).ToList())
            _lastActiveTabs.Remove(stale);

        foreach (string id in _slots.Keys.Where(id => !wanted.Contains(id)).ToList())
            DropSlot(id);

        foreach ((string id, Border slot) in _slots.ToList())
        {
            bool active = shown.Contains(id);
            // A hidden tab stays attached when its control lives on anyway; others are let go, so whatever they render stops
            if (!active && !_manager.StaysAttached(id))
            {
                DropSlot(id);
                continue;
            }
            slot.IsVisible = active;
            if (slot.Child is { } control)
                control.IsVisible = active; // panels re-read their data when their own IsVisible turns on
        }

        foreach (string id in shown)
        {
            if (!_slots.TryGetValue(id, out Border? slot))
            {
                slot = new Border { Background = ThemeColors.Neutral[0], ClipToBounds = true };
                _slots[id] = slot;
                Children.Add(slot);
            }
            if (slot.Child == null)
                Attach(id, slot);
        }

        InvalidateMeasure();
    }

    private void DropSlot(string id)
    {
        Border slot = _slots[id];
        if (slot.Child is { } control)
        {
            control.IsVisible = true;
            _manager.Release(control);
        }
        _slots.Remove(id);
        Children.Remove(slot);
    }

    private void Attach(string id, Border slot)
    {
        Control? control = _manager.AcquireControl(id);
        if (control == null)
            return;
        if (control.Parent != null)
            _manager.Release(control);

        void Put()
        {
            if (!_slots.TryGetValue(id, out Border? current) || !ReferenceEquals(current, slot) || control.Parent != null)
                return;
            control.IsVisible = slot.IsVisible;
            slot.Child = control;
        }

        // Coming from another window: wait until that window's layout queue has run, or Avalonia throws "wrong LayoutManager"
        if (_manager.CameFromAnotherWindow(control, TopLevel.GetTopLevel(this)))
            Avalonia.Threading.Dispatcher.UIThread.Post(Put, Avalonia.Threading.DispatcherPriority.Background);
        else
            Put();
    }

    private void Build(DockNode node, HashSet<string> wanted, List<string> shown)
    {
        if (node.IsSplit && node.First != null && node.Second != null)
        {
            DockSplitter splitter = BuildSplitter(node, node.Orientation == DockSplitOrientation.Horizontal);
            _splitters[node] = splitter;
            Children.Add(splitter);
            Build(node.First, wanted, shown);
            Build(node.Second, wanted, shown);
            return;
        }

        if (node.Panels.Count == 0)
            return;
        if (string.IsNullOrEmpty(node.ActivePanel) || !node.Panels.Contains(node.ActivePanel, StringComparer.Ordinal))
            node.ActivePanel = node.Panels[0];

        wanted.UnionWith(node.Panels);
        shown.Add(node.ActivePanel);

        var outline = new Border { BorderBrush = ThemeColors.Neutral[3], BorderThickness = new Thickness(1), IsHitTestVisible = false };
        Control header = BuildHeader(node);
        _chrome[node] = (outline, header);
        Children.Add(outline);
        Children.Add(header);
    }

    // ---- layout ----

    private static double MinExtent(DockNode node, bool width)
    {
        if (!node.IsSplit || node.First == null || node.Second == null)
            return width ? MinPaneWidth : MinPaneHeight;
        double a = MinExtent(node.First, width), b = MinExtent(node.Second, width);
        return (node.Orientation == DockSplitOrientation.Horizontal) == width ? a + b + DockSplitter.Thickness : Math.Max(a, b);
    }

    /// <summary>The size of the first side of a split: its ratio, held within both sides' minimum sizes.</summary>
    private static double FirstExtent(DockNode node, double available, double ratio)
    {
        bool horiz = node.Orientation == DockSplitOrientation.Horizontal;
        double min1 = MinExtent(node.First!, horiz), min2 = MinExtent(node.Second!, horiz);
        if (min1 + min2 >= available)
            return available * min1 / (min1 + min2);
        return Math.Clamp(available * ratio, min1, available - min2);
    }

    private void Compute(DockNode node, Rect rect)
    {
        _rects[node] = rect;
        if (!node.IsSplit || node.First == null || node.Second == null)
            return;

        double t = DockSplitter.Thickness;
        if (node.Orientation == DockSplitOrientation.Horizontal)
        {
            double available = Math.Max(0, rect.Width - t);
            double first = Math.Round(FirstExtent(node, available, node.Ratio));
            Compute(node.First, new Rect(rect.X, rect.Y, first, rect.Height));
            Compute(node.Second, new Rect(rect.X + first + t, rect.Y, Math.Max(0, available - first), rect.Height));
        }
        else
        {
            double available = Math.Max(0, rect.Height - t);
            double first = Math.Round(FirstExtent(node, available, node.Ratio));
            Compute(node.First, new Rect(rect.X, rect.Y, rect.Width, first));
            Compute(node.Second, new Rect(rect.X, rect.Y + first + t, rect.Width, Math.Max(0, available - first)));
        }
    }

    private IEnumerable<(Control Child, Rect Rect)> Placements(Size size)
    {
        _rects.Clear();
        Compute(RootNode, new Rect(size));

        foreach ((DockNode node, DockSplitter splitter) in _splitters)
        {
            Rect r = _rects[node], first = _rects[node.First!];
            yield return (splitter, node.Orientation == DockSplitOrientation.Horizontal
                ? new Rect(first.Right, r.Y, DockSplitter.Thickness, r.Height)
                : new Rect(r.X, first.Bottom, r.Width, DockSplitter.Thickness));
        }

        foreach ((DockNode node, (Border outline, Control header)) in _chrome)
        {
            Rect r = _rects[node];
            var inner = new Rect(r.X + 1, r.Y + 1, Math.Max(0, r.Width - 2), Math.Max(0, r.Height - 2));
            yield return (outline, r);
            yield return (header, new Rect(inner.X, inner.Y, inner.Width, Math.Min(HeaderHeight, inner.Height)));
            var content = new Rect(inner.X, inner.Y + HeaderHeight, inner.Width, Math.Max(0, inner.Height - HeaderHeight));
            foreach (string id in node.Panels)
            {
                if (_slots.TryGetValue(id, out Border? slot))
                    yield return (slot, content);
            }
        }

        yield return (_hint, _hint.IsVisible ? _hintRect : default);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var size = new Size(
            double.IsFinite(availableSize.Width) ? availableSize.Width : MinExtent(RootNode, true),
            double.IsFinite(availableSize.Height) ? availableSize.Height : MinExtent(RootNode, false));
        foreach ((Control child, Rect rect) in Placements(size).ToList())
            child.Measure(rect.Size);
        return size;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach ((Control child, Rect rect) in Placements(finalSize).ToList())
            child.Arrange(rect);
        return finalSize;
    }

    /// <summary>The size a tab group has on screen now (empty before the first layout pass).</summary>
    internal Size SizeOf(DockNode node) => _rects.TryGetValue(node, out Rect r) ? r.Size : default;

    // ---- splitters ----

    private DockSplitter BuildSplitter(DockNode node, bool horiz)
    {
        var bar = new DockSplitter(verticalStrip: horiz); // side-by-side panels (a horizontal split) are parted by a vertical strip

        // The one place the ratio is applied: the mouse drag below and the dev panel's resize test (DockSplitter.SetRatio) both go through it
        bar.GetRatio = () => node.Ratio;
        bar.SetRatio = r =>
        {
            node.Ratio = Math.Clamp(r, DockTreeOps.MinRatio, DockTreeOps.MaxRatio);
            InvalidateMeasure();
        };

        bool dragging = false;
        double grab = 0; // where inside the strip it was grabbed, so it does not jump on the first move
        void End()
        {
            if (!dragging)
                return;
            dragging = false;
            bar.IsDragging = false;
            _manager.NotifyLayoutChanged();
        }
        bar.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(bar).Properties.IsLeftButtonPressed)
                return;
            dragging = true;
            Point p = e.GetPosition(bar);
            grab = horiz ? p.X : p.Y;
            bar.IsDragging = true;
            e.Pointer.Capture(bar);
            e.Handled = true;
        };
        bar.PointerMoved += (_, e) =>
        {
            if (!dragging || !_rects.TryGetValue(node, out Rect r))
                return;
            double available = (horiz ? r.Width : r.Height) - DockSplitter.Thickness;
            if (available <= 16)
                return;
            Point pos = e.GetPosition(this);
            double first = (horiz ? pos.X - r.X : pos.Y - r.Y) - grab;
            bar.SetRatio(FirstExtent(node, available, first / available) / available);
            e.Handled = true;
        };
        bar.PointerReleased += (_, e) =>
        {
            End();
            e.Pointer.Capture(null);
        };
        bar.PointerCaptureLost += (_, _) => End();
        return bar;
    }

    // ---- tab header ----

    private Control BuildHeader(DockNode node)
    {
        string activeId = node.ActivePanel!;
        var tabsRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 4, 0),
        };
        var dropIndicator = new Border
        {
            Width = 2,
            Height = HeaderHeight - 4,
            CornerRadius = new CornerRadius(1),
            Background = ThemeColors.Primary[9],
            IsVisible = false,
            IsHitTestVisible = false,
        };
        var dropIndicatorCanvas = new Canvas { IsHitTestVisible = false, ZIndex = 10 };
        dropIndicatorCanvas.Children.Add(dropIndicator);
        var tabsContainer = new Grid();
        tabsContainer.Children.Add(tabsRow);
        tabsContainer.Children.Add(dropIndicatorCanvas);

        var scroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Background = Brushes.Transparent,
            VerticalAlignment = VerticalAlignment.Stretch,
            Content = tabsContainer,
        };

        var header = new DockPanel { Background = ThemeColors.Neutral[2], LastChildFill = true, ClipToBounds = true };

        Button HeaderButton(string glyph, string tip, Action onClick, Thickness? padding = null)
        {
            var button = new Button
            {
                Content = glyph,
                FontSize = 11,
                Padding = padding ?? new Thickness(6, 1),
                Margin = new Thickness(0, 2, 2, 2),
                Background = Brushes.Transparent,
                Foreground = ThemeColors.Neutral[11],
                BorderThickness = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = new Cursor(StandardCursorType.Hand),
                Focusable = false,
            };
            ToolTip.SetTip(button, tip);
            button.Click += (_, _) => onClick();
            return button;
        }

        Button leftBtn = HeaderButton("‹", "Scroll tabs left", () =>
        {
            double step = Math.Max(120, scroller.Viewport.Width * 0.65);
            double maxOffset = Math.Max(0, scroller.Extent.Width - scroller.Viewport.Width);
            scroller.Offset = new Vector(Math.Clamp(scroller.Offset.X - step, 0, maxOffset), 0);
        }, new Thickness(5, 1));
        leftBtn.IsVisible = false;

        Button rightBtn = HeaderButton("›", "Scroll tabs right", () =>
        {
            double step = Math.Max(120, scroller.Viewport.Width * 0.65);
            double maxOffset = Math.Max(0, scroller.Extent.Width - scroller.Viewport.Width);
            scroller.Offset = new Vector(Math.Clamp(scroller.Offset.X + step, 0, maxOffset), 0);
        }, new Thickness(5, 1));
        rightBtn.IsVisible = false;

        void UpdateScrollButtons()
        {
            double maxOffset = Math.Max(0, scroller.Extent.Width - scroller.Viewport.Width);
            bool overflow = maxOffset > 1.0;
            leftBtn.IsVisible = overflow;
            rightBtn.IsVisible = overflow;
            leftBtn.IsEnabled = scroller.Offset.X > 0.5;
            leftBtn.Opacity = leftBtn.IsEnabled ? 1.0 : 0.35;
            rightBtn.IsEnabled = scroller.Offset.X < maxOffset - 0.5;
            rightBtn.Opacity = rightBtn.IsEnabled ? 1.0 : 0.35;
        }

        scroller.AddHandler(InputElement.PointerWheelChangedEvent, (_, e) =>
        {
            double delta = Math.Abs(e.Delta.X) > Math.Abs(e.Delta.Y) ? -e.Delta.X : e.Delta.Y;
            double maxOffset = Math.Max(0, scroller.Extent.Width - scroller.Viewport.Width);
            if (maxOffset > 0.5)
            {
                double next = Math.Clamp(scroller.Offset.X + delta * 48, 0, maxOffset);
                scroller.Offset = new Vector(next, 0);
            }
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        bool activeChanged = !_lastActiveTabs.TryGetValue(node, out string? prevActive) || !string.Equals(prevActive, activeId, StringComparison.Ordinal);
        _lastActiveTabs[node] = activeId;
        double savedOffset = _tabScrollOffsets.TryGetValue(node, out double off) ? off : 0;
        Border? activePill = null;
        bool initialized = false;

        foreach (string panelId in node.Panels)
        {
            Border tab = BuildTab(node, panelId, header, scroller, tabsRow, dropIndicator);
            if (string.Equals(panelId, activeId, StringComparison.Ordinal))
                activePill = tab;
            tabsRow.Children.Add(tab);
        }

        scroller.ScrollChanged += (_, _) =>
        {
            if (initialized)
                _tabScrollOffsets[node] = scroller.Offset.X;
            UpdateScrollButtons();
        };

        void OnInitialLayout(object? sender, EventArgs e)
        {
            if (scroller.Viewport.Width <= 0 || scroller.Extent.Width <= 0)
                return;
            initialized = true;
            scroller.LayoutUpdated -= OnInitialLayout;
            double maxOffset = Math.Max(0, scroller.Extent.Width - scroller.Viewport.Width);
            double targetOffset = Math.Clamp(savedOffset, 0, maxOffset);
            if (activeChanged && activePill != null)
            {
                double pillLeft = activePill.Bounds.X + tabsRow.Margin.Left;
                double pillRight = activePill.Bounds.Right + tabsRow.Margin.Left;
                if (pillLeft < targetOffset)
                    targetOffset = Math.Max(0, pillLeft - 4);
                else if (pillRight > targetOffset + scroller.Viewport.Width)
                    targetOffset = Math.Min(maxOffset, pillRight - scroller.Viewport.Width + 4);
            }
            scroller.Offset = new Vector(targetOffset, 0);
            _tabScrollOffsets[node] = targetOffset;
            UpdateScrollButtons();
        }
        scroller.LayoutUpdated += OnInitialLayout;

        if (_manager.CanClosePanel(activeId))
        {
            Button close = HeaderButton("✕", "Close this panel (reopen it from the top bar)", () => _manager.ClosePanel(activeId));
            DockPanel.SetDock(close, Dock.Right);
            header.Children.Add(close);
        }
        Button pop = HeaderButton(
            _isFloating ? "↙" : "↗",
            _isFloating ? "Dock panel back into main window" : "Pop panel out to floating window",
            () =>
            {
                if (_isFloating)
                    _manager.DockBackToMain(this, activeId);
                else
                    _manager.PopOutPanel(this, activeId);
            });
        DockPanel.SetDock(pop, Dock.Right);
        header.Children.Add(pop);
        DockPanel.SetDock(rightBtn, Dock.Right);
        header.Children.Add(rightBtn);
        DockPanel.SetDock(leftBtn, Dock.Left);
        header.Children.Add(leftBtn);
        header.Children.Add(scroller);
        return header;
    }

    /// <summary>One tab: a click brings it to the front, a drag reorders within the strip or moves the panel, middle-click or inline ✕ closes it, Esc cancels the drag.</summary>
    private Border BuildTab(DockNode node, string panelId, DockPanel header, ScrollViewer scroller, StackPanel tabsRow, Border dropIndicator)
    {
        bool isActive = string.Equals(panelId, node.ActivePanel, StringComparison.Ordinal);
        bool hovered = false;
        bool closeHovered = false;
        bool closePressed = false;
        var pill = new Border
        {
            Padding = new Thickness(9, 3),
            CornerRadius = new CornerRadius(4, 4, 0, 0),
            BorderBrush = isActive ? ThemeColors.Primary[8] : Brushes.Transparent,
            BorderThickness = new Thickness(0, 0, 0, isActive ? 2 : 0),
            Cursor = new Cursor(StandardCursorType.Hand),
        };

        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        Avalonia.Controls.Shapes.Path? iconPathShape = null;
        if (TopBar.Icons.For(panelId) is { } iconPath)
        {
            var canvas = new Canvas { Width = 24, Height = 24 };
            iconPathShape = new Avalonia.Controls.Shapes.Path
            {
                Data = Geometry.Parse(iconPath),
                StrokeThickness = 2,
                StrokeLineCap = PenLineCap.Round,
                StrokeJoin = PenLineJoin.Round,
            };
            canvas.Children.Add(iconPathShape);
            content.Children.Add(new Viewbox { Width = 14, Height = 14, Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center, Child = canvas });
        }
        var titleBlock = new TextBlock
        {
            Text = _manager.GetTitle(panelId),
            FontSize = 11.5,
            FontWeight = isActive ? FontWeight.SemiBold : FontWeight.Normal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        content.Children.Add(titleBlock);

        Border? closeBox = null;
        TextBlock? closeGlyph = null;
        if (_manager.CanClosePanel(panelId))
        {
            closeGlyph = new TextBlock
            {
                Text = "✕",
                FontSize = 9.5,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            closeBox = new Border
            {
                Width = 16,
                Height = 16,
                CornerRadius = new CornerRadius(3),
                Margin = new Thickness(2, 0, -4, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = closeGlyph,
            };
            ToolTip.SetTip(closeBox, $"Close {_manager.GetTitle(panelId)}");
            content.Children.Add(closeBox);
        }

        void ApplyVisualState()
        {
            pill.Background = isActive ? ThemeColors.Neutral[4] : hovered ? ThemeColors.Neutral[3] : Brushes.Transparent;
            IBrush tint = isActive ? ThemeColors.Neutral[15] : hovered ? ThemeColors.Neutral[14] : ThemeColors.Neutral[11];
            titleBlock.Foreground = tint;
            if (iconPathShape != null)
                iconPathShape.Stroke = tint;
            if (closeGlyph != null)
                closeGlyph.Foreground = tint;
            if (closeBox != null)
            {
                bool showClose = isActive || hovered;
                closeBox.Opacity = showClose ? (closeHovered ? 1.0 : 0.7) : 0.0;
                closeBox.IsHitTestVisible = showClose;
                closeBox.Background = closeHovered ? ThemeColors.Neutral[6] : Brushes.Transparent;
            }
        }

        pill.PointerEntered += (_, _) =>
        {
            hovered = true;
            ApplyVisualState();
        };
        pill.PointerExited += (_, _) =>
        {
            hovered = false;
            ApplyVisualState();
        };

        if (closeBox != null)
        {
            closeBox.PointerEntered += (_, _) =>
            {
                closeHovered = true;
                ApplyVisualState();
            };
            closeBox.PointerExited += (_, _) =>
            {
                closeHovered = false;
                ApplyVisualState();
            };
            closeBox.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(closeBox).Properties.IsLeftButtonPressed)
                    return;
                closePressed = true;
                e.Pointer.Capture(closeBox);
                e.Handled = true;
            };
            closeBox.PointerReleased += (_, e) =>
            {
                if (!closePressed)
                    return;
                closePressed = false;
                e.Pointer.Capture(null);
                e.Handled = true;
                if (new Rect(closeBox.Bounds.Size).Contains(e.GetPosition(closeBox)))
                    _manager.ClosePanel(panelId);
            };
            closeBox.PointerCaptureLost += (_, _) => closePressed = false;
        }

        ApplyVisualState();
        pill.Child = content;

        Point start = default;
        bool pressed = false;
        bool dragging = false;
        bool reordering = false;
        int insertSlot = -1;
        TopLevel? keys = null;

        void OnKey(object? sender, KeyEventArgs e)
        {
            if (e.Key != Key.Escape)
                return;
            e.Handled = true;
            Stop();
        }
        void Stop()
        {
            pressed = false;
            dragging = false;
            reordering = false;
            insertSlot = -1;
            dropIndicator.IsVisible = false;
            pill.Opacity = 1;
            pill.Cursor = new Cursor(StandardCursorType.Hand);
            keys?.RemoveHandler(InputElement.KeyDownEvent, OnKey);
            keys = null;
            _manager.CancelDrag();
        }

        pill.PointerPressed += (_, e) =>
        {
            var props = e.GetCurrentPoint(pill).Properties;
            if (props.IsMiddleButtonPressed && _manager.CanClosePanel(panelId))
            {
                e.Handled = true;
                _manager.ClosePanel(panelId);
                return;
            }
            if (!props.IsLeftButtonPressed)
                return;
            pressed = true;
            start = e.GetPosition(pill);
            e.Pointer.Capture(pill);
            e.Handled = true;
        };
        pill.PointerMoved += (_, e) =>
        {
            if (!pressed)
                return;
            Point cur = e.GetPosition(pill);
            if (!dragging)
            {
                if (Math.Abs(cur.X - start.X) + Math.Abs(cur.Y - start.Y) < 6)
                    return;
                dragging = true;
                pill.Opacity = 0.45; // the grabbed tab stays visible but dimmed
                pill.Cursor = new Cursor(StandardCursorType.DragMove);
                keys = TopLevel.GetTopLevel(pill);
                keys?.AddHandler(InputElement.KeyDownEvent, OnKey, Avalonia.Interactivity.RoutingStrategies.Tunnel);
            }

            Point posInHeader = e.GetPosition(header);
            bool inStripBand = node.Panels.Count > 1
                && posInHeader.Y >= -18 && posInHeader.Y <= header.Bounds.Height + 18
                && posInHeader.X >= -16 && posInHeader.X <= header.Bounds.Width + 16;

            if (inStripBand)
            {
                if (!reordering)
                {
                    reordering = true;
                    _manager.CancelDrag();
                }

                double maxOffset = Math.Max(0, scroller.Extent.Width - scroller.Viewport.Width);
                if (maxOffset > 0.5)
                {
                    double sx = e.GetPosition(scroller).X;
                    if (sx < 24)
                        scroller.Offset = new Vector(Math.Clamp(scroller.Offset.X - 12, 0, maxOffset), 0);
                    else if (sx > scroller.Viewport.Width - 24)
                        scroller.Offset = new Vector(Math.Clamp(scroller.Offset.X + 12, 0, maxOffset), 0);
                }

                Point posInRow = e.GetPosition(tabsRow);
                insertSlot = tabsRow.Children.Count;
                for (int i = 0; i < tabsRow.Children.Count; i++)
                {
                    Rect b = tabsRow.Children[i].Bounds;
                    if (b.X + b.Width * 0.5 > posInRow.X)
                    {
                        insertSlot = i;
                        break;
                    }
                }

                double x = insertSlot == 0
                    ? tabsRow.Margin.Left
                    : insertSlot >= tabsRow.Children.Count
                        ? tabsRow.Margin.Left + tabsRow.Children[^1].Bounds.Right + 1
                        : tabsRow.Margin.Left + (tabsRow.Children[insertSlot - 1].Bounds.Right + tabsRow.Children[insertSlot].Bounds.X) * 0.5;
                Canvas.SetLeft(dropIndicator, Math.Max(0, x - 1));
                Canvas.SetTop(dropIndicator, 2);
                dropIndicator.IsVisible = true;
            }
            else
            {
                if (reordering)
                {
                    reordering = false;
                    insertSlot = -1;
                    dropIndicator.IsVisible = false;
                }
                _manager.UpdateDrag(this, panelId, pill.PointToScreen(cur));
            }
            e.Handled = true;
        };
        pill.PointerReleased += (_, e) =>
        {
            if (!pressed)
                return;
            bool wasDragging = dragging;
            bool wasReordering = reordering;
            int finalSlot = insertSlot;
            PixelPoint screen = pill.PointToScreen(e.GetPosition(pill));
            Stop();
            e.Pointer.Capture(null);
            e.Handled = true;

            if (wasDragging && wasReordering)
            {
                int oldIndex = node.Panels.FindIndex(p => string.Equals(p, panelId, StringComparison.Ordinal));
                int targetIndex = finalSlot > oldIndex ? finalSlot - 1 : finalSlot;
                bool moved = DockTreeOps.ReorderTab(node, panelId, targetIndex);
                bool activated = !string.Equals(node.ActivePanel, panelId, StringComparison.Ordinal);
                node.ActivePanel = panelId;
                if (moved || activated)
                {
                    Rebuild();
                    _manager.NotifyLayoutChanged();
                }
            }
            else if (wasDragging)
            {
                _manager.CompleteDrag(this, panelId, screen);
            }
            else if (!string.Equals(node.ActivePanel, panelId, StringComparison.Ordinal))
            {
                node.ActivePanel = panelId;
                Rebuild();
                _manager.NotifyLayoutChanged();
            }
        };
        pill.PointerCaptureLost += (_, _) =>
        {
            if (pressed)
                Stop();
        };
        return pill;
    }
}

/// <summary>
/// Floating window hosting a <see cref="DockHost"/> for multi-monitor layouts.
/// Closing it closes its panels (they reopen there from the top bar); required panels go back to the main window.
/// </summary>
internal sealed class DockWindow : Window
{
    public DockHost Host { get; }
    internal bool ClosingFromManager { get; set; }

    public DockWindow(DockWorkspaceManager manager, FloatingDockDto dto)
    {
        Title = "SparkyEdit - Workspace Panel";
        Width = Math.Max(420, dto.Width);
        Height = Math.Max(300, dto.Height);
        MinWidth = 360;
        MinHeight = 240;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Position = new PixelPoint((int)dto.X, (int)dto.Y);
        Background = ThemeColors.Neutral[0];
        RequestedThemeVariant = ThemeService.CurrentVariant;

        Host = new DockHost(manager, dto.Root, isFloating: true);
        Content = UiScale.Wrap(this, Host); // same interface scale as the main window

        Closing += (_, e) =>
        {
            // The editor closing takes its owned windows with it: that must not close the panels in the saved layout
            if (!ClosingFromManager && e.CloseReason is WindowCloseReason.WindowClosing or WindowCloseReason.Undefined)
            {
                // The manager moves the panels out and then closes the window itself, outside this close
                e.Cancel = true;
                Avalonia.Threading.Dispatcher.UIThread.Post(() => manager.OnFloatingWindowClosed(this));
            }
        };
    }

    public FloatingDockDto ToDto() => new()
    {
        X = Position.X,
        Y = Position.Y,
        Width = ClientSize.Width > 0 ? ClientSize.Width : Width, // the size now: Width is only what the window was opened with
        Height = ClientSize.Height > 0 ? ClientSize.Height : Height,
        Root = Host.RootNode,
    };

    private bool _tracking;
    private Avalonia.Threading.DispatcherTimer? _saveTimer;

    /// <summary>
    /// From now on, moving or resizing this window saves the layout (a moment after the last change), so the next start, or loading
    /// a layout, puts it back where the user left it. Called once the window is up: opening it moves and sizes it too.
    /// </summary>
    internal void StartRememberingPlace(DockWorkspaceManager manager)
    {
        if (_tracking)
            return;
        _tracking = true;

        void Changed()
        {
            if (ClosingFromManager || !IsVisible)
                return;
            _saveTimer ??= new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
            _saveTimer.Stop();
            _saveTimer.Tick -= OnSaveTick;
            _saveTimer.Tick += OnSaveTick;
            _saveTimer.Start();
        }

        void OnSaveTick(object? sender, EventArgs e)
        {
            _saveTimer?.Stop();
            if (!ClosingFromManager && IsVisible)
                manager.NotifyLayoutChanged();
        }

        PositionChanged += (_, _) => Changed();
        Resized += (_, _) => Changed();
    }
}

/// <summary>
/// Coordinates the main window <see cref="DockHost"/>, floating <see cref="DockWindow"/>s,
/// live panel <see cref="Control"/> reuse, drag-drop overlay, and workspace persistence.
/// </summary>
internal sealed class DockWorkspaceManager
{
    public static DockWorkspaceManager? Current { get; private set; }

    private readonly Window _owner;
    private readonly Dictionary<string, DockPanelDescriptor> _descriptors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Control> _liveControls = new(StringComparer.Ordinal);
    private readonly List<DockWindow> _floating = [];
    private readonly DockDropOverlay _overlay = new();
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Control, TopLevel> _leftFrom = new();
    private bool _shuttingDown;

    public WorkspaceLayout Layout { get; private set; } = DockPresets.Create("Editing");
    public DockHost MainHost { get; }

    public DockWorkspaceManager(Window owner)
    {
        _owner = owner;
        MainHost = new DockHost(this, new DockNode(), isFloating: false); // empty until a layout is applied
        Current = this;
    }

    public void Register(DockPanelDescriptor descriptor)
    {
        _descriptors[descriptor.Id] = descriptor;
    }

    public string GetTitle(string panelId) =>
        _descriptors.TryGetValue(panelId, out DockPanelDescriptor? d) ? d.Title : panelId;

    public Control? AcquireControl(string panelId)
    {
        if (!_descriptors.TryGetValue(panelId, out DockPanelDescriptor? desc))
            return null;

        if (!_liveControls.TryGetValue(panelId, out Control? ctrl))
        {
            ctrl = desc.CreateControl();
            _liveControls[panelId] = ctrl;
        }
        return ctrl;
    }

    internal bool StaysAttached(string panelId) => _descriptors.TryGetValue(panelId, out DockPanelDescriptor? d) && (d.Required || d.KeepAlive);

    /// <summary>Takes a panel control off the screen, with its window's pending layout work done first.</summary>
    internal void Release(Control control)
    {
        if (TopLevel.GetTopLevel(control) is { } top)
        {
            top.UpdateLayout();
            _leftFrom.AddOrUpdate(control, top);
        }
        DetachFromParent(control);
    }

    internal bool CameFromAnotherWindow(Control control, TopLevel? destination)
    {
        if (!_leftFrom.TryGetValue(control, out TopLevel? source))
            return false;
        _leftFrom.Remove(control);
        return !ReferenceEquals(source, destination);
    }

    public void LoadFromSettings()
    {
        AppSettings settings = SettingsStore.Instance.Current;
        WorkspaceLayout? loaded = DockTreeOps.Deserialize(settings.WorkspaceLayoutJson);
        if (loaded == null)
            loaded = DockPresets.Create(settings.ActiveWorkspace);

        // Layouts saved before every tool became a panel of its own hold one "tools" panel: it becomes the Assets panel (the tab it showed by default)
        DockTreeOps.RenamePanel(loaded, DockPresets.LegacyToolsId, DockPresets.AssetsId);
        DockTreeOps.Normalize(loaded, []); // Viewer and Timeline are panels like any other now: one the user closed stays closed
        StripRetiredPanels(loaded);
        StripDisabledPanels(loaded);
        ApplyLayout(loaded, save: false);
    }

    /// <summary>The layout on screen now (main window and floating windows) as JSON, for a saved layout. Reads the live windows; touches no setting.</summary>
    public string CaptureLayoutJson()
    {
        Layout.Root = MainHost.RootNode;
        Layout.Floating = _floating.Select(w => w.ToDto()).ToList();
        return DockTreeOps.Serialize(Layout);
    }

    /// <summary>Puts a layout saved with <see cref="CaptureLayoutJson"/> on screen and makes it the current one. False when the JSON cannot be read (nothing changes).</summary>
    public bool ApplySavedLayout(string json)
    {
        WorkspaceLayout? loaded = DockTreeOps.Deserialize(json);
        if (loaded == null)
            return false;

        // The same clean-up as at startup: a panel that was retired since is mapped or dropped, and a panel the user had closed stays closed
        DockTreeOps.RenamePanel(loaded, DockPresets.LegacyToolsId, DockPresets.AssetsId);
        DockTreeOps.Normalize(loaded, []);
        StripRetiredPanels(loaded);
        StripDisabledPanels(loaded);
        ApplyLayout(loaded, save: true);
        return true;
    }

    public void ApplyPreset(string presetName)
    {
        WorkspaceLayout layout = DockPresets.Create(presetName);
        DockTreeOps.Normalize(layout, DockPresets.RequiredPanels);
        StripDisabledPanels(layout);
        ApplyLayout(layout, save: true);
    }

    /// <summary>SPARKYEDIT_NO_SCENE_VIEWER=1: the Scene Viewer is never opened (it renders on its own, uncapped, so it can hide what the Viewer really costs).</summary>
    private static readonly bool s_noSceneViewer = Environment.GetEnvironmentVariable("SPARKYEDIT_NO_SCENE_VIEWER") == "1";

    private static bool IsDisabled(string panelId) => s_noSceneViewer && panelId == DockPresets.SceneViewerId;

    /// <summary>Drops every panel that no longer exists (<see cref="DockPresets.RetiredPanelIds"/>) from a saved layout, so it does not come back as an empty tab.</summary>
    private static void StripRetiredPanels(WorkspaceLayout layout)
    {
        foreach (string retired in DockPresets.RetiredPanelIds)
        {
            if (layout.Root != null)
            {
                DockNode? rest = DockTreeOps.RemovePanel(layout.Root, retired);
                if (rest != null)
                    layout.Root = rest;
            }
            foreach (FloatingDockDto fw in layout.Floating.ToList())
            {
                DockNode? r = fw.Root == null ? null : DockTreeOps.RemovePanel(fw.Root, retired);
                if (r == null)
                    layout.Floating.Remove(fw);
                else
                    fw.Root = r;
            }
        }
    }

    private static void StripDisabledPanels(WorkspaceLayout layout)
    {
        if (!s_noSceneViewer || layout.Root == null)
            return;
        DockNode? rest = DockTreeOps.RemovePanel(layout.Root, DockPresets.SceneViewerId);
        if (rest != null)
            layout.Root = rest;
        foreach (FloatingDockDto fw in layout.Floating.ToList())
        {
            DockNode? r = fw.Root == null ? null : DockTreeOps.RemovePanel(fw.Root, DockPresets.SceneViewerId);
            if (r == null)
                layout.Floating.Remove(fw);
            else
                fw.Root = r;
        }
    }

    public bool CanClosePanel(string panelId) => _descriptors.TryGetValue(panelId, out DockPanelDescriptor? d) && !d.Required;

    /// <summary>True when the panel is in the main window or a floating window (it may still sit behind another tab of its group).</summary>
    public bool IsPanelOpen(string panelId) =>
        DockTreeOps.FindTabsForPanel(MainHost.RootNode, panelId) != null
        || _floating.Any(fw => DockTreeOps.FindTabsForPanel(fw.Host.RootNode, panelId) != null);

    /// <summary>True when the panel is on screen: open AND the front tab of its group. This is what a top bar button shows as "on".</summary>
    public bool IsPanelVisible(string panelId)
    {
        if (DockTreeOps.FindTabsForPanel(MainHost.RootNode, panelId) is { } mainTabs)
            return string.Equals(mainTabs.ActivePanel, panelId, StringComparison.Ordinal);
        foreach (DockWindow fw in _floating)
        {
            if (DockTreeOps.FindTabsForPanel(fw.Host.RootNode, panelId) is { } floatTabs)
                return string.Equals(floatTabs.ActivePanel, panelId, StringComparison.Ordinal);
        }
        return false;
    }

    /// <summary>
    /// What a top bar button does: on screen -> close it; open but hidden behind another tab -> bring it to the front (closing something that cannot be seen would be a surprise);
    /// not open -> open it. Panels can be open at the same time: toggling one never touches another.
    /// </summary>
    public void TogglePanel(string panelId)
    {
        if (IsPanelVisible(panelId) && CanClosePanel(panelId))
            ClosePanel(panelId);
        else
            FocusOrOpenPanel(panelId);
    }

    /// <summary>Raised after the layout changed (a panel opened, closed, moved or brought to the front): the top bar follows it to show which panels are on.</summary>
    public event Action? LayoutChanged;

    internal IEnumerable<DockHost> AllHosts() => _floating.Select(w => w.Host).Prepend(MainHost);

    private DockHost? HostOf(string panelId) => AllHosts().FirstOrDefault(h => DockTreeOps.FindTabsForPanel(h.RootNode, panelId) != null);

    private DockWindow? WindowOf(DockHost host) => _floating.FirstOrDefault(w => ReferenceEquals(w.Host, host));

    private void SetTree(DockHost host, DockNode root)
    {
        if (ReferenceEquals(host, MainHost))
            Layout.Root = root;
        host.SetRoot(root);
    }

    /// <summary>Takes a panel out of a host. False when it is the last panel of the main window, which is never left empty.</summary>
    private bool Detach(DockHost host, string panelId)
    {
        if (ReferenceEquals(host, MainHost) && DockTreeOps.PanelsInOrder(host.RootNode).Count <= 1)
            return false;

        DockNode? remaining = DockTreeOps.RemovePanel(host.RootNode, panelId);
        if (remaining != null)
            SetTree(host, remaining);
        else if (WindowOf(host) is { } window)
            CloseFloatingWindow(window);
        return true;
    }

    private void Remember(DockHost host, string panelId)
    {
        DockPlacement? place = DockTreeOps.Capture(host.RootNode, panelId);
        if (place == null && WindowOf(host) is { } window)
        {
            FloatingDockDto bounds = window.ToDto();
            bounds.Root = new DockNode();
            place = new DockPlacement { Window = bounds };
        }
        if (place != null)
            Layout.Closed[panelId] = place;
    }

    /// <summary>Takes an optional panel out of the layout and remembers where it was. A keep-alive panel's control is reused when it opens again; others are disposed.</summary>
    public bool ClosePanel(string panelId)
    {
        if (!_descriptors.TryGetValue(panelId, out DockPanelDescriptor? desc) || desc.Required || HostOf(panelId) is not { } host)
            return false;

        Remember(host, panelId);
        if (!Detach(host, panelId))
            return false;

        if (!desc.KeepAlive && _liveControls.Remove(panelId, out Control? ctrl))
        {
            Release(ctrl);
            (ctrl as IDisposable)?.Dispose();
        }
        SaveLayout();
        return true;
    }

    public void FocusOrOpenPanel(string panelId)
    {
        if (IsDisabled(panelId))
        {
            Console.Error.WriteLine($"[dock] {panelId} is disabled (SPARKYEDIT_NO_SCENE_VIEWER=1)");
            return;
        }

        if (HostOf(panelId) is { } host)
        {
            DockNode tabs = DockTreeOps.FindTabsForPanel(host.RootNode, panelId)!;
            if (!string.Equals(tabs.ActivePanel, panelId, StringComparison.Ordinal))
            {
                tabs.ActivePanel = panelId;
                host.Rebuild();
            }
            (WindowOf(host) ?? _owner).Activate();
        }
        else
        {
            Place(panelId);
        }
        SaveLayout();
    }

    /// <summary>Opens a closed panel where it was last, or in a sensible default spot.</summary>
    private void Place(string panelId)
    {
        if (Layout.Closed.Remove(panelId, out DockPlacement? last))
        {
            if (last.Window is { } bounds)
            {
                bounds.Root = DockNode.MakeTabs(panelId, panelId);
                OpenFloatingWindow(bounds);
                return;
            }
            foreach (DockHost host in AllHosts().ToList())
            {
                if (DockTreeOps.Restore(host.RootNode, panelId, last) is { } restored)
                {
                    SetTree(host, restored);
                    return;
                }
            }
        }

        // A tool panel goes beside the roomiest open tool panel; the first one goes left of the viewer
        List<string> open = DockTreeOps.PanelsInOrder(MainHost.RootNode);
        string? sibling = IsGrouped(panelId, DockPresets.ToolsGroup)
            ? open.Where(id => IsGrouped(id, DockPresets.ToolsGroup))
                .OrderByDescending(id => Area(MainHost.SizeOf(DockTreeOps.FindTabsForPanel(MainHost.RootNode, id)!)))
                .FirstOrDefault()
            : null;

        string target = sibling ?? (open.Contains(DockPresets.ViewerId) ? DockPresets.ViewerId : open.FirstOrDefault() ?? DockPresets.ViewerId);
        DockDropZone zone = DockDropZone.Right;
        double share = 0.5;
        if (panelId == DockPresets.TimelineId)
        {
            // Never placed before: the timeline goes under the viewer
            zone = DockDropZone.Bottom;
            share = 0.4;
        }
        else if (panelId == DockPresets.ViewerId && open.Contains(DockPresets.TimelineId))
        {
            target = DockPresets.TimelineId;
            zone = DockDropZone.Top;
            share = 0.6;
        }
        else if (sibling == null && IsGrouped(panelId, DockPresets.ToolsGroup))
        {
            zone = DockDropZone.Left;
            share = 0.34;
        }
        else if (DockTreeOps.FindTabsForPanel(MainHost.RootNode, target) is { } node && MainHost.SizeOf(node) is { Width: > 0 } size && size.Width < 450)
        {
            // No room to sit side by side: stack, and with no room for that either, become a tab
            zone = size.Height >= 360 ? DockDropZone.Bottom : DockDropZone.Center;
        }
        SetTree(MainHost, DockTreeOps.DockPanel(MainHost.RootNode, target, panelId, zone, share));

        static double Area(Size s) => s.Width * s.Height;
    }

    private bool IsGrouped(string panelId, string group) =>
        _descriptors.TryGetValue(panelId, out DockPanelDescriptor? d) && string.Equals(d.Group, group, StringComparison.Ordinal);

    public void PopOutPanel(DockHost sourceHost, string panelId) =>
        Float(sourceHost, panelId, new PixelPoint(_owner.Position.X + 80, _owner.Position.Y + 60));

    private void Float(DockHost source, string panelId, PixelPoint position)
    {
        // Already alone in a floating window: just move the window
        if (WindowOf(source) is { } existing && DockTreeOps.PanelsInOrder(source.RootNode).Count == 1)
        {
            existing.Position = position;
            SaveLayout();
            return;
        }
        if (!Detach(source, panelId))
            return;
        OpenFloatingWindow(new FloatingDockDto
        {
            X = position.X,
            Y = position.Y,
            Width = 720,
            Height = 520,
            Root = DockNode.MakeTabs(panelId, panelId),
        });
        SaveLayout();
    }

    public void DockBackToMain(DockHost floatingHost, string panelId)
    {
        if (!Detach(floatingHost, panelId))
            return;
        Layout.Closed.Remove(panelId);
        DockPlace(panelId);
        SaveLayout();
    }

    /// <summary>Docks a panel that is in no host into the main window.</summary>
    private void DockPlace(string panelId)
    {
        if (panelId == DockPresets.TimelineId)
        {
            SetTree(MainHost, DockNode.MakeSplit(DockSplitOrientation.Vertical, 0.6, MainHost.RootNode, DockNode.MakeTabs(panelId, panelId)));
            return;
        }
        if (panelId == DockPresets.ViewerId && DockTreeOps.FindTabsForPanel(MainHost.RootNode, DockPresets.TimelineId) != null)
        {
            SetTree(MainHost, DockTreeOps.DockPanel(MainHost.RootNode, DockPresets.TimelineId, panelId, DockDropZone.Top, 0.6));
            return;
        }
        Place(panelId);
    }

    // ---- drag and drop ----

    private const double WindowEdgeBand = 24; // DIPs: dropping this close to the outer edge of a dock window docks against the whole window

    private sealed record WindowEdgeTarget(DockHost Host, DockDropZone Zone, Rect Local, PixelRect Screen);

    private static bool IsOuterNoOp(DockHost source, string panelId, DockHost target) =>
        ReferenceEquals(source, target) && !target.RootNode.IsSplit && target.RootNode.Panels.Count == 1;

    private static bool OverNativeSurface(DockHost host, Rect area) =>
        host.TabGroups.Any(g => g.Node.ActivePanel is DockPresets.ViewerId or DockPresets.SceneViewerId && g.Bounds.Intersects(area));

    /// <summary>The window edge the pointer is on, or null when it is not within <see cref="WindowEdgeBand"/> of a dock window's outer edge.</summary>
    private WindowEdgeTarget? HitTestWindowEdge(PixelPoint screenPos)
    {
        foreach (DockHost host in EnumerateHostsFrontToBack())
        {
            if (TopLevel.GetTopLevel(host) == null || !ScreenRect(host, new Rect(host.Bounds.Size)).Contains(screenPos))
                continue;

            Size size = host.Bounds.Size;
            Point p = host.PointToClient(screenPos);
            double dl = p.X, dr = size.Width - p.X, dt = p.Y, db = size.Height - p.Y;
            double nearest = Math.Min(Math.Min(dl, dr), Math.Min(dt, db));
            if (nearest > WindowEdgeBand)
                return null;

            DockDropZone zone = nearest == dl ? DockDropZone.Left : nearest == dr ? DockDropZone.Right : nearest == dt ? DockDropZone.Top : DockDropZone.Bottom;
            bool side = zone is DockDropZone.Left or DockDropZone.Right;
            if (!DockHost.CanSplit(size, side))
                return null;

            double w = size.Width, h = size.Height;
            double bandW = Math.Min(Math.Max(DockHost.MinPaneWidth, w * 0.25), w / 2);
            double bandH = Math.Min(Math.Max(DockHost.MinPaneHeight, h * 0.25), h / 2);
            Rect local = zone switch
            {
                DockDropZone.Left => new Rect(0, 0, bandW, h),
                DockDropZone.Right => new Rect(w - bandW, 0, bandW, h),
                DockDropZone.Top => new Rect(0, 0, w, bandH),
                _ => new Rect(0, h - bandH, w, bandH),
            };
            return new WindowEdgeTarget(host, zone, local, ScreenRect(host, local));
        }
        return null;
    }

    public void UpdateDrag(DockHost source, string panelId, PixelPoint screenPos)
    {
        if (HitTestWindowEdge(screenPos) is { } edge && !IsOuterNoOp(source, panelId, edge.Host))
        {
            foreach (DockHost h in AllHosts())
            {
                if (!ReferenceEquals(h, edge.Host))
                    h.HideDropHint();
            }
            if (OverNativeSurface(edge.Host, edge.Local))
            {
                edge.Host.HideDropHint();
                _overlay.ShowZone(edge.Screen, _owner);
            }
            else
            {
                _overlay.Hide();
                edge.Host.ShowDropHint(edge.Local, "Dock to window " + edge.Zone.ToString().ToLowerInvariant());
            }
            return;
        }

        (DockHost? host, DockHost.TabGroupSlot? slot, DockDropZone zone, PixelRect rect) = HitTestDropTarget(screenPos);
        foreach (DockHost h in AllHosts())
        {
            if (!ReferenceEquals(h, host))
                h.HideDropHint();
        }

        if (host == null || slot == null || IsNoOp(source, panelId, slot.Node))
        {
            _overlay.Hide();
            // Outside every dock window the panel would float where it is let go
            return;
        }

        bool native = slot.Node.ActivePanel is DockPresets.ViewerId or DockPresets.SceneViewerId;
        if (native)
        {
            host.HideDropHint();
            _overlay.ShowZone(rect, _owner);
        }
        else
        {
            _overlay.Hide();
            host.ShowDropHint(LocalPreview(slot.Bounds, zone), ZoneLabel(zone));
        }
    }

    public void CancelDrag()
    {
        _overlay.HideNow(); // the drag is over (dropped or cancelled): no wait
        foreach (DockHost h in AllHosts())
            h.HideDropHint();
    }

    private static Rect LocalPreview(Rect b, DockDropZone zone) => zone switch
    {
        DockDropZone.Left => new Rect(b.X, b.Y, b.Width / 2, b.Height),
        DockDropZone.Right => new Rect(b.X + b.Width / 2, b.Y, b.Width / 2, b.Height),
        DockDropZone.Top => new Rect(b.X, b.Y, b.Width, b.Height / 2),
        DockDropZone.Bottom => new Rect(b.X, b.Y + b.Height / 2, b.Width, b.Height / 2),
        _ => b,
    };

    private static string ZoneLabel(DockDropZone zone) => zone switch
    {
        DockDropZone.Left => "Split left",
        DockDropZone.Right => "Split right",
        DockDropZone.Top => "Split above",
        DockDropZone.Bottom => "Split below",
        _ => "Add as tab",
    };

    private static bool IsNoOp(DockHost source, string panelId, DockNode target) =>
        ReferenceEquals(DockTreeOps.FindTabsForPanel(source.RootNode, panelId), target) && target.Panels.Count == 1;

    public void CompleteDrag(DockHost sourceHost, string panelId, PixelPoint screenPos)
    {
        CancelDrag();

        if (HitTestWindowEdge(screenPos) is { } edge && !IsOuterNoOp(sourceHost, panelId, edge.Host))
        {
            if (!ReferenceEquals(sourceHost, edge.Host) && !Detach(sourceHost, panelId))
                return;
            SetTree(edge.Host, DockTreeOps.DockAtRoot(edge.Host.RootNode, panelId, edge.Zone));
            SaveLayout();
            return;
        }

        (DockHost? targetHost, DockHost.TabGroupSlot? slot, DockDropZone zone, _) = HitTestDropTarget(screenPos);

        if (targetHost == null || slot == null)
        {
            // Only a drop outside every dock window floats the panel; a drop on a splitter or a window edge does nothing
            if (!AllHosts().Any(h => ScreenRect(h, new Rect(h.Bounds.Size)).Contains(screenPos)))
                Float(sourceHost, panelId, new PixelPoint(screenPos.X - 60, screenPos.Y - 20));
            return;
        }

        if (IsNoOp(sourceHost, panelId, slot.Node))
            return;
        bool sameGroup = ReferenceEquals(DockTreeOps.FindTabsForPanel(sourceHost.RootNode, panelId), slot.Node);
        if (sameGroup && zone == DockDropZone.Center)
            return;
        // Splitting a tab off its own group has to be relative to one of the tabs that stay
        string? target = slot.Node.Panels.FirstOrDefault(p => p != panelId);
        if (target == null)
            return;

        if (ReferenceEquals(sourceHost, targetHost))
        {
            SetTree(targetHost, DockTreeOps.DockPanel(targetHost.RootNode, target, panelId, zone));
        }
        else
        {
            if (!Detach(sourceHost, panelId))
                return;
            SetTree(targetHost, DockTreeOps.DockPanel(targetHost.RootNode, target, panelId, zone));
        }
        SaveLayout();
    }

    internal void OnFloatingWindowClosed(DockWindow win)
    {
        if (_shuttingDown || !_floating.Contains(win))
            return;

        List<string> panels = DockTreeOps.PanelsInOrder(win.Host.RootNode);
        foreach (string id in panels.Where(CanClosePanel).ToList())
            ClosePanel(id);

        // Required panels (viewer, timeline) cannot be closed: they go back to the main window
        List<string> required = DockTreeOps.PanelsInOrder(win.Host.RootNode).Where(id => !CanClosePanel(id)).ToList();
        if (_floating.Contains(win))
            CloseFloatingWindow(win);
        foreach (string id in required)
            DockPlace(id);
        SaveLayout();
    }

    public void NotifyLayoutChanged() => SaveLayout();

    public void SaveLayout()
    {
        if (_shuttingDown)
            return;

        Layout.Root = MainHost.RootNode;
        Layout.Floating = _floating.Select(w => w.ToDto()).ToList();
        string json = DockTreeOps.Serialize(Layout);
        SettingsStore.Instance.Update(s => s with
        {
            ActiveWorkspace = Layout.Name,
            WorkspaceLayoutJson = json,
        });
        LayoutChanged?.Invoke();
    }

    public void Shutdown()
    {
        _shuttingDown = true;
        if (ReferenceEquals(Current, this))
            Current = null;
        _overlay.Dispose();
        foreach (DockWindow win in _floating.ToList())
        {
            win.ClosingFromManager = true;
            try { win.Close(); } catch { }
        }
        _floating.Clear();
    }

    private void ApplyLayout(WorkspaceLayout layout, bool save)
    {
        foreach (DockWindow win in _floating.ToList())
            CloseFloatingWindow(win);

        MainHost.SetRoot(new DockNode()); // let go of every panel before any of them moves to another window

        // Panels the new layout does not show stop here
        HashSet<string> kept = DockTreeOps.CollectPanelIds(layout);
        foreach ((string id, Control ctrl) in _liveControls.ToList())
        {
            if (kept.Contains(id) || StaysAttached(id))
                continue;
            _liveControls.Remove(id);
            (ctrl as IDisposable)?.Dispose();
        }

        Layout = layout;
        MainHost.SetRoot(layout.Root);

        foreach (FloatingDockDto dto in layout.Floating)
            OpenFloatingWindow(dto);

        if (save)
            SaveLayout(); // raises LayoutChanged
        else
            LayoutChanged?.Invoke();
    }

    private void OpenFloatingWindow(FloatingDockDto dto)
    {
        FitOnScreen(dto);
        var win = new DockWindow(this, dto);
        _floating.Add(win);
        if (_owner.IsVisible)
            win.Show(_owner);
        else
            win.Show();

        // The window manager (GNOME on Wayland) is free to place a new window where it likes, mostly on the screen of its owner, and to ignore the saved
        // position. So the saved place is asked for again once the window is up, and the answer is logged.
        var target = new PixelPoint((int)dto.X, (int)dto.Y);
        void Reassert(string when)
        {
            if (!_floating.Contains(win) || !win.IsVisible)
                return;
            if (win.Position != target)
            {
                SparkyLogger.Log($"floating window opened at {win.Position.X},{win.Position.Y} instead of the saved {target.X},{target.Y} ({when}): moving it", "Window place");
                win.Position = target;
            }
        }

        var first = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        first.Tick += (_, _) => { first.Stop(); Reassert("150 ms"); };
        first.Start();

        // Remember where the user puts it from here on (opening it moves and sizes it too, so not before it has settled)
        var settle = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
        settle.Tick += (_, _) =>
        {
            settle.Stop();
            Reassert("800 ms");
            if (_floating.Contains(win))
                win.StartRememberingPlace(this);
        };
        settle.Start();
    }

    /// <summary>
    /// A saved window can belong to a screen that is gone now (a second monitor that is unplugged, another resolution). Opened as saved it would sit
    /// where nobody can reach it, with its panels inside. When its title bar is not on any screen, it moves onto the screen the editor is on, and
    /// when it is bigger than that screen it shrinks to fit. A window that is on a screen stays exactly where it was.
    /// </summary>
    private void FitOnScreen(FloatingDockDto dto)
    {
        Avalonia.Platform.Screen[]? screens = _owner.Screens?.All?.ToArray();
        if (screens == null || screens.Length == 0)
            return;

        double scale = _owner.Screens?.ScreenFromWindow(_owner)?.Scaling ?? 1.0;
        int x = (int)dto.X, y = (int)dto.Y;
        int w = (int)(Math.Max(420, dto.Width) * scale);

        // The title bar strip: the part a user grabs to move the window
        var strip = new PixelRect(x, y, Math.Max(1, w), 40);
        bool reachable = screens.Any(sc =>
        {
            PixelRect hit = sc.WorkingArea.Intersect(strip);
            return hit.Width >= 100 && hit.Height >= 20;
        });
        if (reachable)
            return;

        Avalonia.Platform.Screen target = _owner.Screens?.ScreenFromWindow(_owner) ?? screens[0];
        PixelRect area = target.WorkingArea;
        double maxW = Math.Max(420, area.Width / target.Scaling - 120);
        double maxH = Math.Max(300, area.Height / target.Scaling - 120);
        dto.Width = Math.Min(Math.Max(420, dto.Width), maxW);
        dto.Height = Math.Min(Math.Max(300, dto.Height), maxH);
        dto.X = area.X + 60;
        dto.Y = area.Y + 60;
    }

    private void CloseFloatingWindow(DockWindow win)
    {
        _floating.Remove(win);
        win.Host.SetRoot(new DockNode());
        win.ClosingFromManager = true;
        try { win.Close(); } catch { }
    }

    private (DockHost? Host, DockHost.TabGroupSlot? Slot, DockDropZone Zone, PixelRect Rect) HitTestDropTarget(PixelPoint screenPos)
    {
        foreach (DockHost host in EnumerateHostsFrontToBack())
        {
            foreach (DockHost.TabGroupSlot slot in host.TabGroups)
            {
                PixelRect bounds = ScreenRect(host, slot.Bounds);
                int w = bounds.Width;
                int h = bounds.Height;
                if (w <= 4 || h <= 4)
                    continue;
                if (!bounds.Contains(screenPos))
                    continue;

                double nx = (screenPos.X - bounds.X) / (double)w;
                double ny = (screenPos.Y - bounds.Y) / (double)h;
                double localY = ny * slot.Bounds.Height;
                if (localY <= DockHost.HeaderHeight)
                    return (host, slot, DockDropZone.Center, bounds);

                DockDropZone zone;
                PixelRect preview;
                double edge = Math.Min(Math.Min(nx, 1 - nx), Math.Min(ny, 1 - ny)); // the nearest edge wins, so corners behave
                // A group too small to hold two panels at their minimum size can only take a tab, never a split
                bool nearSide = edge == nx || edge == 1 - nx;
                if (edge < 0.25 && !DockHost.CanSplit(slot.Bounds.Size, sideBySide: nearSide))
                    edge = 1;
                if (edge < 0.25 && edge == nx)
                {
                    zone = DockDropZone.Left;
                    preview = new PixelRect(bounds.X, bounds.Y, w / 2, h);
                }
                else if (edge < 0.25 && edge == 1 - nx)
                {
                    zone = DockDropZone.Right;
                    preview = new PixelRect(bounds.X + w / 2, bounds.Y, w - w / 2, h);
                }
                else if (edge < 0.25 && edge == ny)
                {
                    zone = DockDropZone.Top;
                    preview = new PixelRect(bounds.X, bounds.Y, w, h / 2);
                }
                else if (edge < 0.25)
                {
                    zone = DockDropZone.Bottom;
                    preview = new PixelRect(bounds.X, bounds.Y + h / 2, w, h - h / 2);
                }
                else
                {
                    zone = DockDropZone.Center;
                    preview = bounds;
                }
                return (host, slot, zone, preview);
            }
        }
        return (null, null, DockDropZone.Center, default);
    }

    private static PixelRect ScreenRect(DockHost host, Rect local)
    {
        if (TopLevel.GetTopLevel(host) == null)
            return default;
        PixelPoint a = host.PointToScreen(local.TopLeft), b = host.PointToScreen(local.BottomRight);
        return new PixelRect(a.X, a.Y, b.X - a.X, b.Y - a.Y);
    }

    private IEnumerable<DockHost> EnumerateHostsFrontToBack()
    {
        foreach (DockWindow win in _floating.Where(w => w.IsActive))
            yield return win.Host;
        foreach (DockWindow win in _floating.Where(w => !w.IsActive))
            yield return win.Host;
        yield return MainHost;
    }

    private static void DetachFromParent(Control ctrl)
    {
        switch (ctrl.Parent)
        {
            case Decorator dec:
                dec.Child = null;
                break;
            case Panel panel:
                panel.Children.Remove(ctrl);
                break;
            case ContentControl cc:
                cc.Content = null;
                break;
        }
    }
}
