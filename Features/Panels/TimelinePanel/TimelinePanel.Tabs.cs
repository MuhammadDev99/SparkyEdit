namespace SparkyEdit.TimelinePanel;

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SparkyEdit.Features;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TimelinePanel.Features;
using System;
using System.Collections.Generic;
using System.Linq;
using AssetCore = SparkyEdit.AssetPanel.Core;

/// <summary>
/// The tab strip above the timeline. One tab per open timeline:
///   - the first tab is the project's own sequence (always there, named like the project, cannot be closed),
///   - every other tab is a nested sequence the user opened (double-click a sequence in the asset panel or a sequence clip).
/// Switching a tab makes that timeline the active one (engine, history and view), exactly like a project open does for
/// the first one, and remembers zoom / scroll / track heights of the tab that is left.
/// </summary>
public partial class TimelinePanelControl
{
    private StackPanel _tabsStack = null!;
    private Border _tabsListButton = null!;

    /// <summary>Open tabs, left to right. Index 0 is always the project's own sequence.</summary>
    private readonly List<Timeline> _tabs = [];

    /// <summary>Zoom / scroll / track heights of the tabs that are not on screen right now.</summary>
    private readonly Dictionary<int, TimelineViewDto> _tabViews = [];

    private void InitTabs(Border firstTabSlot, Border listButton, Timeline first)
    {
        _tabsStack = (StackPanel)(firstTabSlot.Parent ?? throw new InvalidOperationException("Tab1Place has no tab strip around it."));
        _tabsStack.Spacing = 2;
        _tabsStack.Children.Clear(); // the blueprint's single mockup tab: tabs are built from _tabs now

        _tabsListButton = listButton;
        _tabsListButton.Background = Brushes.Transparent;
        _tabsListButton.PointerPressed += OnTabsListPressed;
        ToolTip.SetTip(_tabsListButton, "Sequences");

        _tabs.Clear();
        _tabs.Add(first);

        TimelineContext.Instance.OpenTimelineTab = OpenTab;
        TimelineContext.Instance.RefreshTabs = RefreshTabs;

        // A sequence that was deleted from the asset panel loses its tab. Checked after the current change finished, so a
        // project open (which announces every old asset as removed) has already replaced the tabs by then.
        AssetCore.Instance.Removed += _ => Dispatcher.UIThread.Post(CloseTabsOfRemovedSequences, DispatcherPriority.Background);

        RebuildTabs();
    }

    // =========================================================================
    // Open / switch / close
    // =========================================================================

    /// <summary>Shows <paramref name="timeline"/> in its tab (opens one when it has none).</summary>
    private void OpenTab(Timeline timeline)
    {
        // A linked project's timeline is not registered until its tab is opened (it lives in another file, see ProjectAsset.LinkedFile)
        if (!TimelineEditor.Timeline.GetAll().Contains(timeline)
            && !AssetCore.Instance.GetProjectItems().Sequences.Any(s => ReferenceEquals(s.Timeline, timeline)))
            return;

        bool isNew = !_tabs.Contains(timeline);
        if (isNew)
            _tabs.Add(timeline);

        if (ReferenceEquals(_viewState.Timeline, timeline))
        {
            if (isNew)
                RebuildTabs();
            return;
        }

        SwitchToTab(timeline);
    }

    private void SwitchToTab(Timeline target)
    {
        Timeline current = _viewState.Timeline;
        if (ReferenceEquals(current, target))
            return;

        // Whatever is half done on the timeline we leave ends here
        if (SessionManager.Instance.IsActive)
            SessionManager.Instance.Cancel();
        PlaybackManager.Instance.StopPlayback();
        ClearDropGhosts();

        _tabViews[current.Id] = CaptureView();

        TimelineEditor.Timeline.SetActive(target);
        _tabViews.Remove(target.Id, out TimelineViewDto? view);
        Rebind(target, view);
    }

    private void CloseTab(Timeline timeline)
    {
        int index = _tabs.IndexOf(timeline);
        if (index <= 0)
            return; // not open, or the project's own sequence

        _tabs.RemoveAt(index);

        if (ReferenceEquals(_viewState.Timeline, timeline))
            SwitchToTab(_tabs[Math.Min(index - 1, _tabs.Count - 1)]); // the tab on its left
        else
            RebuildTabs();

        _tabViews.Remove(timeline.Id);
    }

    private void CloseTabsOfRemovedSequences()
    {
        HashSet<Timeline> alive = [.. AssetCore.Instance.GetProjectItems().Sequences.Select(s => s.Timeline)];
        foreach (Timeline tab in _tabs.Skip(1).ToList())
        {
            if (!alive.Contains(tab))
                CloseTab(tab);
        }
    }

    /// <summary>Project open / new project: only the project's own sequence (plus the saved active one) is open.</summary>
    private void RebindProject(Timeline active, TimelineViewDto? view)
    {
        IReadOnlyList<Timeline> all = TimelineEditor.Timeline.GetAll();
        Timeline main = all.Count > 0 ? all[0] : active;

        _tabs.Clear();
        _tabViews.Clear();
        _tabs.Add(main);
        if (!ReferenceEquals(active, main))
            _tabs.Add(active);

        Rebind(active, view);
    }

    private TimelineViewDto CaptureView() =>
        new()
        {
            Zoom = _viewState.Zoom,
            ScrollX = _viewState.ScrollOffsetX,
            ScrollY = _viewState.ScrollOffsetY,
            TrackHeights = [.. _viewState.Tracks.Select(t => t.Height)],
        };

    // =========================================================================
    // Tab visuals
    // =========================================================================

    /// <summary>Titles / the set of tabs changed (rename, sequence removed): draw the strip again.</summary>
    private void RefreshTabs()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(RefreshTabs);
            return;
        }

        RebuildTabs();
    }

    private void RebuildTabs()
    {
        if (_tabsStack == null)
            return;

        _tabsStack.Children.Clear();

        Control? activeTab = null;
        for (int i = 0; i < _tabs.Count; i++)
        {
            bool isActive = ReferenceEquals(_tabs[i], _viewState.Timeline);
            Control tab = CreateTab(_tabs[i], isActive, closable: i > 0);
            _tabsStack.Children.Add(tab);
            if (isActive)
                activeTab = tab;
        }

        // Many tabs: keep the one on screen visible
        if (activeTab != null)
            Dispatcher.UIThread.Post(() => activeTab.BringIntoView(), DispatcherPriority.Background);
    }

    private Control CreateTab(Timeline timeline, bool isActive, bool closable)
    {
        IBrush normal = isActive ? ThemeColors.Neutral[3] : ThemeColors.Neutral[1];
        IBrush hover = isActive ? ThemeColors.Neutral[3] : ThemeColors.Neutral[2];

        var title = new TextBlock
        {
            Text = timeline.Name,
            FontSize = 11,
            Foreground = isActive ? ThemeColors.Neutral[13] : ThemeColors.Neutral[9],
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        row.Children.Add(title);

        if (closable)
        {
            var closeText = new TextBlock
            {
                Text = "×",
                FontSize = 13,
                Foreground = ThemeColors.Neutral[9],
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var close = new Border
            {
                Width = 16,
                Height = 16,
                Margin = new Avalonia.Thickness(6, 0, 0, 0),
                CornerRadius = new Avalonia.CornerRadius(3),
                Background = Brushes.Transparent,
                Child = closeText,
            };
            close.PointerEntered += (_, _) => close.Background = ThemeColors.Neutral[5];
            close.PointerExited += (_, _) => close.Background = Brushes.Transparent;
            close.PointerPressed += (_, e) =>
            {
                if (e.GetCurrentPoint(close).Properties.IsLeftButtonPressed)
                {
                    e.Handled = true;
                    CloseTab(timeline);
                }
            };
            ToolTip.SetTip(close, "Close");
            Grid.SetColumn(close, 1);
            row.Children.Add(close);
        }

        var tab = new Border
        {
            MinWidth = 90,
            MaxWidth = 200,
            Height = 30,
            VerticalAlignment = VerticalAlignment.Bottom, // sits on the canvas edge; the row is taller for the timecode card
            Padding = new Avalonia.Thickness(10, 0, 6, 0),
            Background = normal,
            CornerRadius = new Avalonia.CornerRadius(3, 3, 0, 0),
            Child = row,
        };
        tab.PointerEntered += (_, _) => tab.Background = hover;
        tab.PointerExited += (_, _) => tab.Background = normal;
        tab.PointerPressed += (_, e) =>
        {
            PointerPointProperties props = e.GetCurrentPoint(tab).Properties;
            if (props.IsLeftButtonPressed)
            {
                e.Handled = true;
                SwitchToTab(timeline);
            }
            else if (props.IsMiddleButtonPressed && closable)
            {
                e.Handled = true;
                CloseTab(timeline);
            }
        };
        ToolTip.SetTip(tab, timeline.Name);
        return tab;
    }

    /// <summary>The ▾ button: every sequence of the project, the one on screen marked; picking one opens it in a tab.</summary>
    private void OnTabsListPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(_tabsListButton).Properties.IsLeftButtonPressed)
            return;
        e.Handled = true;

        TopLevel? top = TopLevel.GetTopLevel(this);
        if (top == null)
            return;

        Avalonia.Point at = e.GetPosition(top); // same top-level coordinates the other context menus use

        List<ContextMenuOption> options = [];
        foreach (Timeline timeline in TimelineEditor.Timeline.GetAll())
        {
            Timeline target = timeline;
            bool isActive = ReferenceEquals(target, _viewState.Timeline);
            options.Add(new ContextMenuOption
            {
                Text = isActive ? $"✓  {target.Name}" : target.Name,
                OnSelected = () => OpenTab(target),
            });
        }

        ContextMenuPortal.Instance.Show(new UIPoint(at.X, at.Y), options);
    }
}
