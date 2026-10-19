namespace SparkyEdit.TimelinePanel;

using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using SparkyEdit.AssetPanel;
using SparkyEdit.Features;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TimelinePanel.Features;
using SparkyEdit.TimelinePanel.Helpers;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using TlClip = SparkyEdit.TimelinePanel.Core.Clip;

public partial class TimelinePanelControl : UserControl
{
    private readonly StackPanel _headersStack;
    private readonly StackPanel _previewHeadersStack;
    private readonly VeldridTimelineCanvas _canvas;
    private readonly TimelineViewState _viewState;
    private readonly TimelinePanelBlueprint _blueprint;
    private TimelineNavigatorBar? _navBar;
    private TimelineVerticalNavigatorBar? _vNavBar;
    private TextBlock? _playheadTime;
    private IconToggleButton? _snapBtn;
    private TimelineChip? _selectTypeBtn;
    private TimelineChip? _toolBtn;

    public TimelinePanelControl()
    {
        // 1. Active timeline (starts with Timeline.MinTrackCount tracks; the engine grows/prunes them)
        var timeline = new Timeline { Id = 1, Name = "Untitled" }; // the project's own sequence: named like the project once one is open
        TimelineEditor.Timeline.SetActive(timeline);

        // 2. View state
        _viewState = new TimelineViewState { Timeline = timeline, Zoom = 0.35f };
        TrackSync.Rebuild(_viewState);

        // 3. Canvas + command/dispatcher wiring
        _canvas = new VeldridTimelineCanvas(_viewState);
        TimelineContext.Instance.ActiveState = _viewState;
        TimelineContext.Instance.ActiveCanvas = _canvas;
        TimelineContext.Instance.RebindTimeline = RebindProject;
        TimelineContext.Instance.RefreshCachedMedia = () =>
        {
            ClipSync.Instance.RefreshMedia();
            _canvas.RefreshCachedMedia();
        };
        InputDispatcher.Instance.Initialize();
        ShortcutManager.Instance.Initialize();
        // Global hover first (priority 100): everything below reads its result
        TimelineHoverState.Instance.Initialize();
        // Cursor follows the hover state + tool; initialised right after it
        TimelineCursorController.Instance.Initialize();
        InputDispatcher.Instance.Register(TimelineInput.Instance);
        // Lower priority: on wheel events it must run after TimelineInput has scrolled/zoomed the viewport
        InputDispatcher.Instance.Register(MarkerInteractions.Instance, priority: -5);
        InputDispatcher.Instance.Register(ClipInteractions.Instance, priority: -10);
        InputDispatcher.Instance.Register(ClipResizeInteractions.Instance, priority: -10);
        InputDispatcher.Instance.Register(TransitionInteractions.Instance, priority: -10);
        InputDispatcher.Instance.Register(RazorInteractions.Instance, priority: -10);
        InputDispatcher.Instance.Register(SlipInteractions.Instance, priority: -10);
        InputDispatcher.Instance.Register(SlideInteractions.Instance, priority: -10);
        InputDispatcher.Instance.Register(RollingEditInteractions.Instance, priority: -10);
        InputDispatcher.Instance.Register(RippleEditInteractions.Instance, priority: -10);
        InputDispatcher.Instance.Register(RateStretchInteractions.Instance, priority: -10);
        InputDispatcher.Instance.Register(TrackSelectInteractions.Instance, priority: -10);
        InputDispatcher.Instance.Register(NotificationInput.Instance);

        // 4. Engine -> UI sync. Must be initialised BEFORE the first engine change.
        SyncManager.Instance.Initialize();
        SyncManager.Instance.StateChangeApplied += OnStateChangeApplied;
        TimelineEditor.Gaps.SelectionChanged += OnGapSelectionChanged;
        TimelineEditor.Cuts.SelectionChanged += OnCutSelectionChanged;
        // Assets selected in the asset panel: the clips that use them get a yellow outline, so redraw when the selection changes
        AssetPanelContext.Instance.SelectionChanged += () => _canvas.Invalidate();

        // 5. Layout comes from TimelinePanelBlueprint (Timeline.Panel.Blueprint.axaml). We instantiate it,
        //    strip the mockup colours and mount the real controls into its named slots.
        _blueprint = new TimelinePanelBlueprint { Background = ThemeColors.Neutral[0] };

        foreach (string name in new[]
        {
            "RootPlace", "TimelineResizeHandlePlace", "TabsPlace", "TabsScrollPlace", "Tab1Place", "TabsListButtonPlace",
            "BodyPlace", "BodyGridPlace", "SidebarPlace", "PlayheadTimePlace", "RulerPlace", "TracksPlace", "CanvasPlace",
            "VerticalScrollBarPlace", "HorizontalScrollBar",
        })
            ClearMockup(Slot<Control>(name));

        Slot<Border>("BodyPlace").Background = ThemeColors.Neutral[1];
        Slot<Grid>("SidebarPlace").Background = ThemeColors.Neutral[2];

        // --- Top edge: drag to resize the whole panel ---
        Slot<Border>("TimelineResizeHandlePlace").Child = new PanelResizeHandle(this);

        // --- Tabs ---
        var tabsListButton = Slot<Border>("TabsListButtonPlace");
        tabsListButton.Child = new TextBlock
        {
            Text = "▾",
            FontSize = 12,
            Foreground = ThemeColors.Neutral[8],
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        InitTabs(Slot<Border>("Tab1Place"), tabsListButton, timeline);

        // --- Sidebar playhead-time slot: current playhead timecode ---
        _playheadTime = new TextBlock
        {
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeColors.Cyan[8],
            Margin = new Avalonia.Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        var playheadSlot = Slot<Border>("PlayheadTimePlace");
        playheadSlot.Background = ThemeColors.Neutral[2];
        playheadSlot.Child = _playheadTime;
        UpdatePlayheadTime();

        // --- Sidebar ruler slot: snapping + view buttons ---
        // Snapping toggle. Lit magnet = snapping on.
        _snapBtn = new IconToggleButton(22) { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
        _snapBtn.Click += () => TimelineContext.Instance.IsSnapping = !TimelineContext.Instance.IsSnapping;
        ToolTip.SetTip(_snapBtn, "Snapping");
        RefreshSnapButton();
        Grid.SetColumn(_snapBtn, 0);

        // Tool + select type: flat dropdown chips (menu lists every option with its shortcut)
        _toolBtn = new TimelineChip { MenuFactory = TimelineToolbarItems.BuildToolMenu };
        _selectTypeBtn = new TimelineChip { MenuFactory = TimelineToolbarItems.BuildSelectTypeMenu };
        TimelineContext.Instance.Changed += OnContextChanged;
        RefreshToolButton();
        RefreshSelectTypeButton();

        var divider = new Border
        {
            Width = 1,
            Height = 14,
            Margin = new Avalonia.Thickness(6, 0),
            Background = ThemeColors.Neutral[5],
            VerticalAlignment = VerticalAlignment.Center,
        };

        var cornerButtons = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,4,Auto"), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
        cornerButtons.Children.Add(_toolBtn);
        Grid.SetColumn(_selectTypeBtn, 2);
        cornerButtons.Children.Add(_selectTypeBtn);

        var cornerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*"),
            Margin = new Avalonia.Thickness(6, 0, 6, 0),
        };
        Grid.SetColumn(divider, 1);
        Grid.SetColumn(cornerButtons, 2);
        cornerGrid.Children.Add(_snapBtn);
        cornerGrid.Children.Add(divider);
        cornerGrid.Children.Add(cornerButtons);

        var rulerSlot = Slot<Border>("RulerPlace");
        rulerSlot.Background = ThemeColors.Neutral[3];
        rulerSlot.BorderBrush = ThemeColors.Neutral[4];
        rulerSlot.BorderThickness = new Avalonia.Thickness(0, 0, 1, 1);
        rulerSlot.Child = cornerGrid;

        // --- Sidebar tracks slot: track headers (scrolled vertically with the canvas) ---
        _headersStack = new StackPanel { Orientation = Orientation.Vertical };
        _previewHeadersStack = new StackPanel
        {
            Orientation = Orientation.Vertical,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
        };

        var headersGrid = new Grid();
        headersGrid.Children.Add(_headersStack);
        headersGrid.Children.Add(_previewHeadersStack);

        var headersContainer = Slot<Border>("TracksPlace");
        headersContainer.ClipToBounds = true;
        headersContainer.Child = headersGrid;

        TimelineCommands.OnVerticalScrollChanged = offsetY =>
        {
            _headersStack.RenderTransform = new TranslateTransform(0, -offsetY);
        };

        TimelineCommands.OnPreviewTracksChanged = ShowPreviewHeaders;

        RebuildHeaderVisuals();

        // --- Canvas slot ---
        Slot<Border>("CanvasPlace").Child = _canvas;

        // --- Scrollbars: they drive the same commands as the wheel and follow the canvas after every frame ---
        _navBar = new TimelineNavigatorBar(_viewState);
        _vNavBar = new TimelineVerticalNavigatorBar(_viewState, OnTrackHeightsChanged);
        Slot<Border>("HorizontalScrollBar").Child = _navBar;
        Slot<Border>("VerticalScrollBarPlace").Child = _vNavBar;
        _canvas.Rendered += SyncScrollBars;

        // Clip look (waveform lanes, video poster / filmstrip) comes from the settings window: apply now, follow every change
        ApplySettings(SettingsStore.Instance.Current);
        SettingsStore.Instance.Changed += ApplySettings;

        Content = _blueprint;
        Focusable = true;
        KeyDown += OnPanelKeyDown;
        SparkyContext.FocusedPanel = AppPanel.Timeline; // the timeline owns the keyboard until another area is clicked

        // 6. Accept asset cards dragged from the asset panel
        SetupAssetDrop();
    }

    // ---- project open ----

    /// <summary>
    /// Puts another timeline on screen after the engine was switched (<c>TimelineOperations.ReplaceAll</c>): throws away
    /// every view built for the old one and builds them again from the new timeline, without going through the
    /// engine's change events (a project open is not an edit). Runs on the UI thread.
    /// </summary>
    private void Rebind(Timeline timeline, TimelineViewDto? view)
    {
        _viewState.Timeline = timeline;

        // Views of the old timeline
        ClipSync.Instance.Reset();
        TransitionSync.Instance.Reset();
        MarkerSync.Instance.Reset();
        _viewState.Tracks = [];
        _viewState.GapViewState = [];
        _viewState.CutViewState = [];
        _viewState.HoveredGap = null;
        _viewState.HoveredCut = null;
        _viewState.HoveredMarker = null;
        _viewState.MarkerDragSet = null;
        _viewState.ActiveMarquee = null;
        _viewState.SnapGuideFrames = [];
        _viewState.PreviewExtraTracks = 0;
        _viewState.IsScrubbing = false;
        TimelineEditor.Gaps.Deselect();
        TimelineEditor.Cuts.Deselect();

        // Views of the new one
        TrackSync.Rebuild(_viewState);
        ClipSync.Instance.Add([.. timeline.Clips]);
        TransitionSync.Instance.Add([.. timeline.Transitions]);
        MarkerSync.Instance.Add([.. timeline.Markers]);

        // Saved look (best effort: anything missing or out of range falls back to the defaults)
        _viewState.Zoom = view is { Zoom: > 0f } ? view.Zoom : 0.35f;
        _viewState.ScrollOffsetX = view is { ScrollX: >= 0f } ? view.ScrollX : 0f;
        _viewState.ScrollOffsetY = view is { ScrollY: >= 0f } ? view.ScrollY : 0f;
        if (view != null)
        {
            for (int i = 0; i < _viewState.Tracks.Count && i < view.TrackHeights.Count; i++)
            {
                double h = view.TrackHeights[i];
                if (!double.IsNaN(h))
                    _viewState.Tracks[i].Height = Math.Clamp(h, Config.MinTrackHeight, Config.MaxTrackHeight);
            }
        }

        RebuildTabs();
        RebuildHeaderVisuals();
        UpdatePlayheadTime();
        TimelineHoverState.Instance.Refresh();
        _canvas.Invalidate();
    }

    // ---- blueprint helpers ----

    /// <summary>Finds a named blueprint element. Throws if missing so a rename in the AXAML fails loudly.</summary>
    private T Slot<T>(string name) where T : Control =>
        _blueprint.FindControl<T>(name)
        ?? throw new InvalidOperationException($"TimelinePanelBlueprint has no {typeof(T).Name} named '{name}'.");

    /// <summary>The blueprint's colours are a design-time mockup; none of them may show at runtime.</summary>
    private static void ClearMockup(Control c)
    {
        switch (c)
        {
            case Border b: b.Background = null; break;
            case Panel p: p.Background = null; break;
            case TemplatedControl t: t.Background = null; break;
        }
    }

    // =========================================================================
    // ASSET DROP (drag an asset card from the asset panel onto the timeline)
    // =========================================================================

    private void SetupAssetDrop()
    {
        // The canvas is a native child window: the OS hands the drag to the top-level window, which routes it to the
        // Avalonia element under the pointer. Listening on the whole panel (the drag events bubble) and the canvas covers both.
        DragDrop.SetAllowDrop(this, true);
        DragDrop.SetAllowDrop(_canvas, true);
        AddHandler(DragDrop.DragOverEvent, OnAssetDragOver);
        AddHandler(DragDrop.DropEvent, OnAssetDrop);
        AddHandler(DragDrop.DragLeaveEvent, OnAssetDragLeave);
        AssetDrag.Ended += ClearDropGhosts;
    }

    /// <summary>The frame and track under the pointer, if the pointer is over the canvas.</summary>
    private bool TryGetDropTarget(DragEventArgs e, out int frame, out int track)
    {
        var p = e.GetPosition(_canvas);
        frame = 0;
        track = 0;
        if (!new Avalonia.Rect(_canvas.Bounds.Size).Contains(p))
            return false;

        frame = Math.Max(0, (int)Math.Round(_canvas.LocalXToFrame((float)p.X)));

        // Same pointer-to-track mapping the clip drag uses (scroll-aware, the ruler counts as the top track)
        float minY = TimelineLayout.RulerHeightLogical + 0.5f;
        float maxY = Math.Max(minY, _canvas.ViewportHeight - 0.5f);
        float contentY = Math.Clamp((float)p.Y, minY, maxY) + _viewState.ScrollOffsetY;
        track = Math.Max(0, _canvas.LocalYToTrackIndex(contentY));
        return true;
    }

    // Ghost clips: real (but not engine-owned) clips of the dragged assets, so they get the same poster / filmstrip /
    // waveform / title as the clips the drop will create. They ride along in the view state's clip list during the drag.
    private const int GhostLinkBase = 1_000_000_000;
    private readonly List<ClipViewState> _ghostViews = [];
    private IReadOnlyList<ClipViewState>? _realClips;
    private IReadOnlyList<Asset>? _ghostAssets;
    private int _ghostFrame = -1;
    private int _ghostTrack = -1;

    private void OnAssetDragOver(object? sender, DragEventArgs e)
    {
        var assets = AssetDrag.Current;
        if (assets == null)
            return;

        bool over = TryGetDropTarget(e, out int frame, out int track);
        e.DragEffects = over ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;

        if (over)
            UpdateDropGhosts(assets, frame, track);
        else
            ClearDropGhosts();
    }

    private void UpdateDropGhosts(IReadOnlyList<Asset> assets, int frame, int track)
    {
        bool sameAssets = ReferenceEquals(_ghostAssets, assets);
        if (sameAssets && _ghostFrame == frame && _ghostTrack == track)
            return; // same spot as the last update

        var plan = AssetPlacement.Plan(assets, frame, track, out _);
        var tracks = _viewState.Timeline.Tracks;

        if (!sameAssets || _ghostViews.Count != plan.Count)
        {
            _ghostViews.Clear();
            foreach (var p in plan)
            {
                var clip = new TlClip
                {
                    Type = p.Type,
                    Start = p.Start,
                    Duration = p.Frames,
                    Asset = p.Asset,
                    LinkId = p.Group >= 0 ? GhostLinkBase + p.Group : null, // only so the link marker is drawn
                };
                var view = ClipViewFactory.Create(clip);
                view.IsPreview = true;
                view.IsDragging = true; // drawn as the translucent drag ghost on TrackIndexPreview
                _ghostViews.Add(view);
            }
            _ghostAssets = assets;
        }

        for (int i = 0; i < _ghostViews.Count; i++)
        {
            var view = _ghostViews[i];
            var p = plan[i];
            view.Model.Start = p.Start;
            view.Model.Duration = p.Frames;
            view.Model.Track = p.Track < tracks.Count ? tracks[p.Track] : null!;
            view.StartFramePreview = p.Start;
            view.EndFramePreview = p.Start + p.Frames;
            view.SourceInPreview = 0;
            view.TrackIndexPreview = p.Track;
        }

        // Tracks the drop needs above the current top track (Clips.Add creates them on release): reserve preview
        // lanes for them, the same way a clip drag does, so every clip of the drop is visible and not only the ones
        // that land on existing tracks.
        int maxPlanTrack = 0;
        foreach (var p in plan)
            maxPlanTrack = Math.Max(maxPlanTrack, p.Track);
        SetDropPreviewTracks(Math.Max(0, maxPlanTrack - (tracks.Count - 1)));

        _ghostFrame = frame;
        _ghostTrack = track;
        _realClips ??= _viewState.Clips;
        _viewState.Clips = [.. _realClips, .. _ghostViews];
        _canvas.Invalidate();
    }

    /// <summary>Reserves (or releases) the preview-only lanes above the top track and shifts the headers along.</summary>
    private void SetDropPreviewTracks(int extraTracks)
    {
        if (_viewState.PreviewExtraTracks == extraTracks)
            return;

        _viewState.PreviewExtraTracks = extraTracks;
        ShowPreviewHeaders(extraTracks);
    }

    private void OnAssetDragLeave(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => ClearDropGhosts();

    private void ClearDropGhosts()
    {
        _ghostFrame = -1;
        _ghostTrack = -1;
        _ghostAssets = null;
        SetDropPreviewTracks(0);
        if (_realClips == null)
            return;

        _viewState.Clips = _realClips;
        _realClips = null;
        _ghostViews.Clear();
        _canvas.Invalidate();
    }

    private void OnAssetDrop(object? sender, DragEventArgs e)
    {
        var assets = AssetDrag.Current;
        if (assets == null)
            return;

        e.Handled = true;
        ClearDropGhosts();
        if (TryGetDropTarget(e, out int frame, out int track))
            AssetPlacement.PlaceAt(assets, frame, track);
    }


    // =========================================================================
    // UI SYNC
    // =========================================================================

    /// <summary>Mirrors the selected gaps into the view state the canvas draws from.</summary>
    private void OnGapSelectionChanged()
    {
        _viewState.GapViewState = [.. TimelineEditor.Gaps.GetSelected().Select(g => new GapViewState { Model = g })];
        _canvas.Invalidate();
    }

    /// <summary>Mirrors the selected cuts into the view state the canvas draws from.</summary>
    private void OnCutSelectionChanged()
    {
        _viewState.CutViewState = [.. TimelineEditor.Cuts.GetSelected().Select(c => new CutViewState { Model = c })];
        _canvas.Invalidate();
    }

    private void OnStateChangeApplied(StateChange change)
    {
        // Gaps and cuts are derived from the clips: any edit (or a clip selection) can move, fill, change or remove them,
        // so the selection does not survive it. Playhead / tool changes do not touch it.
        if (change.AddedClips.Count > 0 || change.DeletedClips.Count > 0 || change.UpdatedClips.Count > 0
            || change.AddedTracks.Count > 0 || change.DeletedTracks.Count > 0 || change.UpdatedTracks.Count > 0)
        {
            TimelineEditor.Gaps.Deselect();
            TimelineEditor.Cuts.Deselect();
        }

        if (change.AddedTracks.Count > 0 || change.DeletedTracks.Count > 0)
        {
            RebuildHeaderVisuals();

            // Pruned (empty) tracks shrink the content: pull the vertical scroll back into the new range
            if (change.DeletedTracks.Count > 0)
                TimelineCommands.Instance.ScrollVertical(0f);
        }
        else if (change.UpdatedTracks.Count > 0)
            RefreshHeaders();

        // Clips may have moved / been trimmed / deleted under a stationary pointer
        TimelineHoverState.Instance.Refresh();

        _canvas.Invalidate();
    }

    // =========================================================================
    // SCROLLBARS
    // =========================================================================

    /// <summary>Redraws both navigator bars from the view state (called after every rendered frame).</summary>
    private void SyncScrollBars()
    {
        UpdatePlayheadTime();

        _navBar?.InvalidateVisual();
        _vNavBar?.InvalidateVisual();
    }

    private void UpdatePlayheadTime()
    {
        if (_playheadTime == null)
            return;

        // While scrubbing the needle follows the pointer (a preview), the engine's playhead only moves on release
        int frame = _viewState.IsScrubbing ? _viewState.PlayheadFramePreview : _viewState.Timeline.PlayheadPosition;
        string text = Timecode.Format(frame, _viewState.Timeline.FrameRate);
        if (_playheadTime.Text != text)
            _playheadTime.Text = text;
    }

    /// <summary>The tool, the select type or snapping changed: buttons, hover glow / cursor and canvas follow.</summary>
    private void OnContextChanged()
    {
        RefreshToolButton();
        RefreshSelectTypeButton();
        RefreshSnapButton();
        TimelineHoverState.Instance.Refresh();
        _canvas.Invalidate();
    }

    private void RefreshToolButton()
    {
        if (_toolBtn == null)
            return;

        var tool = TimelineContext.Instance.SelectedTool;
        _toolBtn.Set(TimelineToolbarItems.ToolIcon(tool), $"Tool: {TimelineToolbarItems.ToolName(tool)}", accent: tool != TimelineTool.Selection);
    }

    private void RefreshSelectTypeButton()
    {
        if (_selectTypeBtn == null)
            return;

        var type = TimelineContext.Instance.SelectType;
        _selectTypeBtn.Set(TimelineToolbarItems.SelectTypeIcon(type), $"Select: {TimelineToolbarItems.SelectTypeName(type)} (T)", accent: type != TimelineSelectType.FullClip);
    }

    private void RefreshSnapButton()
    {
        if (_snapBtn == null)
            return;

        bool on = TimelineContext.Instance.IsSnapping;
        _snapBtn.IconDraw = MagnetIcon.Draw;
        _snapBtn.IconColor = on ? ThemeColors.Cyan[8] : ThemeColors.Neutral[8];
    }

    private void RebuildHeaderVisuals()
    {
        _headersStack.Children.Clear();

        // Same empty strip above the top track as the canvas (plus any preview lanes of a running clip drag)
        _headersStack.Margin = new Avalonia.Thickness(0, TimelineLayout.TopPaddingLogical + _viewState.PreviewExtraTracks * Config.DefaultTrackHeight, 0, 0);
        _previewHeadersStack.Margin = new Avalonia.Thickness(0, TimelineLayout.TopPaddingLogical, 0, 0);

        // Highest index (top) down to T1
        for (int i = _viewState.Tracks.Count - 1; i >= 0; i--)
        {
            var tv = _viewState.Tracks[i];
            _headersStack.Children.Add(new TrackViewHeader(tv, _viewState, OnTrackHeightsChanged));
        }
    }

    /// <summary>
    /// While a clip drag hovers above the top track the canvas draws extra (not yet existing) lanes on top and
    /// shifts the real ones down. Mirror that here: placeholder headers on top, real headers pushed down.
    /// </summary>
    private void ShowPreviewHeaders(int extraTracks)
    {
        _previewHeadersStack.Children.Clear();

        double trackHeight = Config.DefaultTrackHeight;
        _headersStack.Margin = new Avalonia.Thickness(0, TimelineLayout.TopPaddingLogical + extraTracks * trackHeight, 0, 0);
        _previewHeadersStack.Margin = new Avalonia.Thickness(0, TimelineLayout.TopPaddingLogical, 0, 0);

        int firstNew = _viewState.Tracks.Count;
        for (int i = extraTracks - 1; i >= 0; i--)
        {
            _previewHeadersStack.Children.Add(
                new Border
                {
                    Height = trackHeight,
                    Background = ThemeColors.Neutral[2],
                    BorderBrush = ThemeColors.Neutral[4],
                    BorderThickness = new Avalonia.Thickness(0, 0, 1, 1),
                    Opacity = 0.6,
                    Child = new TextBlock
                    {
                        Text = $"T{firstNew + i + 1}",
                        FontSize = 10,
                        FontWeight = FontWeight.Bold,
                        Foreground = ThemeColors.Neutral[9],
                        Margin = new Avalonia.Thickness(8, 0, 0, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                }
            );
        }
    }

    private void RefreshHeaders()
    {
        foreach (var header in _headersStack.Children.OfType<TrackViewHeader>())
            header.Refresh();
    }

    /// <summary>Called while a header resize handle is dragged: headers follow the view-state heights, canvas redraws.</summary>
    private void OnTrackHeightsChanged()
    {
        foreach (var header in _headersStack.Children.OfType<TrackViewHeader>())
            header.SyncHeight();

        _canvas.Invalidate();
    }

    private void OnPanelKeyDown(object? sender, KeyEventArgs e)
    {
        // P: quick flip of the video clip look (same setting as in the settings window)
        if (e.Key == Key.P)
        {
            e.Handled = true;
            SettingsStore.Instance.Update(s => s with
            {
                ClipVideoFilmstripLook = s.ClipVideoFilmstripLook == ClipVideoFilmstripLookPrefrence.Poster
                    ? ClipVideoFilmstripLookPrefrence.Filmstrip
                    : ClipVideoFilmstripLookPrefrence.Poster,
            });
        }
    }

    /// <summary>Pushes the settings that change how clips look onto the view state and the video clips, then redraws.</summary>
    private void ApplySettings(AppSettings settings)
    {
        if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() => ApplySettings(settings));
            return;
        }

        _viewState.CombineWaveformChannels = settings.ClipAudioWaveformLook.ToCombineChannels();

        FilmstripDisplayMode mode = settings.ClipVideoFilmstripLook.ToDisplayMode();
        for (int i = 0; i < _viewState.Clips.Count; i++)
        {
            var cv = _viewState.Clips[i];
            if (cv.Model.Type == ClipType.Video)
                cv.FilmstripMode = mode;
        }

        _canvas.Invalidate();
    }
}