namespace SparkyEdit.TimelinePanel;

using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using SparkyEdit.AssetPanel;
using SparkyEdit.EffectsPanel;
using SparkyEdit.ParticlePanel;
using SparkyEdit.Features;
using SparkyEdit.TextEffectsPanel;
using SparkyEdit.Themes;
using SparkyEdit.TransitionsPanel;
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
    private (float ScrollX, float Zoom, float ViewportW, double TotalFrames) _lastHNavKey;
    private (float ScrollY, float ViewportH, int TrackCount) _lastVNavKey;
    private long _lastTimecodeUpdateTicks;
    private TimelineChip? _snapBtn;
    private TimelineChip? _followPlayheadBtn;
    private TimelineChip? _selectTypeBtn;
    private TimelineChip? _toolBtn;
    private bool _lastFollowPlayheadEnabled;
    private Timeline? _lastFollowTimeline;
    private int _lastFollowPlayheadPos;
    private bool _applyingFollowPlayhead;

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
            PlaybackManager.Instance.NotifyMediaChanged(); // proxy / conformed audio may exist now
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
        PlaybackManager.Instance.PlaybackStateChanged += OnPlaybackStateChanged;
        TimelineContext.Instance.ActiveTimelineChanged += OnActiveTimelineChangedForFollow;
        _lastFollowTimeline = timeline;
        _lastFollowPlayheadPos = timeline.PlayheadPosition;
        TimelineEditor.Gaps.SelectionChanged += OnGapSelectionChanged;
        TimelineEditor.Cuts.SelectionChanged += OnCutSelectionChanged;
        // Assets selected in the asset panel: the clips that use them get a yellow outline, so redraw when the selection changes
        AssetPanelContext.Instance.SelectionChanged += () => _canvas.Invalidate();

        // 5. Layout comes from TimelinePanelBlueprint (Timeline.Panel.Blueprint.axaml). We instantiate it,
        //    strip the mockup colours and mount the real controls into its named slots.
        _blueprint = new TimelinePanelBlueprint { Background = ThemeColors.Neutral[0] };

        foreach (string name in new[]
        {
            "RootPlace", "TabsPlace", "TabsScrollPlace", "Tab1Place", "TabsListButtonPlace",
            "BodyPlace", "BodyGridPlace", "SidebarPlace", "PlayheadTimePlace", "RulerPlace", "TracksPlace", "CanvasPlace",
            "VerticalScrollBarPlace", "HorizontalScrollBar",
        })
            ClearMockup(Slot<Control>(name));

        Slot<Border>("BodyPlace").Background = ThemeColors.Neutral[1];
        Slot<Grid>("SidebarPlace").Background = ThemeColors.Neutral[2];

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

        // --- Playhead-time slot: current playhead timecode. It sits in the tab row, above the track headers (the tabs start
        //     at the canvas), so it gets the whole 160px column and a larger font. ---
        _playheadTime = new TextBlock
        {
            FontSize = 17,
            FontWeight = FontWeight.Bold,
            FontFeatures = FontFeatureCollection.Parse("+tnum"), // equal-width digits: the text does not wobble while the playhead runs
            Foreground = ThemeColors.Cyan[10],
            TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        // A tinted card filling the column (same side margins as the buttons below); Cyan[3] + Cyan[10] is the theme's "tint + readable text" pair
        var playheadSlot = Slot<Border>("PlayheadTimePlace");
        playheadSlot.Margin = new Avalonia.Thickness(6, 4, 6, 4);
        playheadSlot.CornerRadius = new Avalonia.CornerRadius(3);
        playheadSlot.Background = ThemeColors.Cyan[3];
        playheadSlot.BorderBrush = ThemeColors.Cyan[4];
        playheadSlot.BorderThickness = new Avalonia.Thickness(1);
        playheadSlot.Child = _playheadTime;
        UpdatePlayheadTime();

        // --- Sidebar ruler slot (the 50px block under the timecode): snapping + follow playhead + tool + select type in one roomy row ---
        // Snapping toggle: the same chip as the two dropdowns below, without the caret. Lit (accent) = snapping on.
        _snapBtn = new TimelineChip
        {
            ShowCaret = false,
            Width = 30,
            Padding = new Avalonia.Thickness(2, 0, 2, 0),
            Clicked = () => TimelineContext.Instance.IsSnapping = !TimelineContext.Instance.IsSnapping,
        };
        RefreshSnapButton();

        // Selection follows playhead toggle: compact chip without the caret. Lit (accent) = enabled.
        _followPlayheadBtn = new TimelineChip
        {
            ShowCaret = false,
            Width = 30,
            Padding = new Avalonia.Thickness(2, 0, 2, 0),
            Clicked = () => TimelineContext.Instance.SelectionFollowsPlayhead = !TimelineContext.Instance.SelectionFollowsPlayhead,
        };
        _lastFollowPlayheadEnabled = TimelineContext.Instance.SelectionFollowsPlayhead;
        RefreshFollowPlayheadButton();

        // Tool + select type: flat dropdown chips (menu lists every option with its shortcut)
        _toolBtn = new TimelineChip { MenuFactory = TimelineToolbarItems.BuildToolMenu };
        _selectTypeBtn = new TimelineChip { MenuFactory = TimelineToolbarItems.BuildSelectTypeMenu };
        TimelineContext.Instance.Changed += OnContextChanged;
        global::SparkyEdit.Features.ShortcutRegistry.Timeline.Changed += RefreshSelectTypeButton; // the tooltip shows the key as it is bound now
        global::SparkyEdit.Features.ShortcutRegistry.Timeline.Changed += RefreshFollowPlayheadButton;
        RefreshToolButton();
        RefreshSelectTypeButton();

        // One row, vertically centred in the 50px block: snap | follow playhead | tool | select type.
        var cornerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,*"),
            ColumnSpacing = 3,
            Margin = new Avalonia.Thickness(6, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(_snapBtn, 0);
        Grid.SetColumn(_followPlayheadBtn, 1);
        Grid.SetColumn(_toolBtn, 2);
        Grid.SetColumn(_selectTypeBtn, 3);
        cornerGrid.Children.Add(_snapBtn);
        cornerGrid.Children.Add(_followPlayheadBtn);
        cornerGrid.Children.Add(_toolBtn);
        cornerGrid.Children.Add(_selectTypeBtn);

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
            _previewHeadersStack.RenderTransform = new TranslateTransform(0, -offsetY);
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
        ApplyViewLimits();
        // The viewport of the canvas may not be measured yet (a tab opened right after a double click): once it is, limits and headers are applied again
        Dispatcher.UIThread.Post(ApplyViewLimits, DispatcherPriority.Background);
    }

    /// <summary>
    /// What a scroll or a zoom does first: keeps zoom and both scroll offsets inside what the shown timeline allows, tells the track headers where the lanes are, and redraws.
    /// A timeline that has just been shown (another tab) otherwise keeps the offsets of the previous one and draws nothing until the first scroll.
    /// </summary>
    private void ApplyViewLimits()
    {
        if (!ReferenceEquals(TimelineContext.Instance.ActiveState, _viewState))
            return;

        (float minZoom, float maxZoom) = TimelineCommands.GetZoomLimits(_viewState);
        _viewState.Zoom = Math.Clamp(_viewState.Zoom, minZoom, maxZoom);
        _viewState.ScrollOffsetX = Math.Clamp(_viewState.ScrollOffsetX, 0f, TimelineCommands.GetMaxHorizontalScroll(_viewState));
        _viewState.ScrollOffsetY = Math.Clamp(_viewState.ScrollOffsetY, 0f, TimelineCommands.GetMaxVerticalScroll(_viewState));
        TimelineCommands.OnVerticalScrollChanged?.Invoke(_viewState.ScrollOffsetY);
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
        AssetDrag.Ended += ClearEffectDropFeedback;
        ParticleDrag.Ended += ClearDropGhosts;
        SparkyEdit.CustomElementsPanel.CustomElementDrag.Ended += ClearDropGhosts;
        SparkyEdit.WebImagesPanel.WebImageDrag.Ended += ClearDropGhosts;
        SparkyEdit.AssetPanel.LinkedFileDrag.Ended += ClearDropGhosts;

        // An asset placed before its cache was made plays its original; when the cache is complete the clips pick up proxy, thumbnails and waveform
        SparkyEdit.AssetPanel.Core.Instance.CacheFinishedAfterUse += _ =>
            Avalonia.Threading.Dispatcher.UIThread.Post(() => TimelineContext.Instance.RefreshCachedMedia?.Invoke());
        SparkyEdit.AssetPanel.Core.Instance.Removed += _ =>
            Avalonia.Threading.Dispatcher.UIThread.Post(() => TimelineContext.Instance.RefreshCachedMedia?.Invoke());
        TransitionDrag.Ended += ClearTransitionGhosts;
        EffectDrag.Ended += ClearEffectDropFeedback;
        SparkyEdit.EffectControlsPanel.LinkSourceDrag.Ended += ClearEffectDropFeedback;
        TextEffectDrag.Ended += ClearTransitionGhosts;
        SparkyEdit.TrackPanel.TrackDrag.Ended += ClearTransitionGhosts;
        SparkyEdit.TrackPanel.TrackDrag.Ended += ClearEffectDropFeedback;
        SparkyEdit.RotoPanel.RotoDrag.Ended += ClearTransitionGhosts;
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

        // Same pointer-to-track mapping the clip drag uses (scroll-aware). Hovering in the empty strip above the
        // top track (or on the ruler while at the top) targets a new track above the current top track; below
        // trackAreaTop, LocalYToTrackIndex compensates for PreviewHeight so there is no layout feedback loop.
        float minY = TimelineLayout.RulerHeightLogical + 0.5f;
        float maxY = Math.Max(minY, _canvas.ViewportHeight - 0.5f);
        float contentY = Math.Clamp((float)p.Y, minY, maxY) + _viewState.ScrollOffsetY;
        if (contentY < TimelineLayout.RulerHeightLogical + TimelineLayout.TopPaddingLogical)
        {
            track = Math.Min(_viewState.Timeline.Tracks.Count, Core.Limits.TrackCount - 1);
            return true;
        }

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
        if (EffectDrag.Current != null)
        {
            OnEffectDragOver(e);
            return;
        }

        if (SparkyEdit.EffectControlsPanel.LinkSourceDrag.Current is { } linkSourceOver)
        {
            OnLinkSourceDragOver(e, linkSourceOver);
            return;
        }

        if (SparkyEdit.TrackPanel.TrackDrag.Current != null)
        {
            OnTrackDragOver(e);
            return;
        }

        if (SparkyEdit.RotoPanel.RotoDrag.Current != null)
        {
            OnRotoDragOver(e);
            return;
        }

        if (TextEffectDrag.Current != null)
        {
            OnTextEffectDragOver(e);
            return;
        }

        if (TransitionDrag.Current != null)
        {
            OnTransitionDragOver(e);
            return;
        }

        // A shared transform is not a clip: it is dropped ONTO clips (like an effect), so it gets no ghost and no track
        if (AssetDrag.Current is [SparkyEdit.AssetPanel.SharedTransformAsset sharedOver])
        {
            OnSharedTransformDragOver(e, sharedOver);
            return;
        }

        if (AssetDrag.Current is [SparkyEdit.AssetPanel.MaterialAsset matOver])
        {
            OnMaterialDragOver(e, matOver);
            return;
        }

        // A particle card has no asset until it is dropped: its stand-in previews exactly like an asset drag does
        var assets = AssetDrag.Current ?? ParticleDrag.Ghost ?? SparkyEdit.CustomElementsPanel.CustomElementDrag.Ghost ?? SparkyEdit.WebImagesPanel.WebImageDrag.Ghost ?? SparkyEdit.AssetPanel.LinkedFileDrag.Ghost;
        if (assets == null)
        {
            if (HasExternalFiles(e))
                OnExternalFilesDragOver(e);
            return;
        }

        bool over = TryGetDropTarget(e, out int frame, out int track);
        e.DragEffects = over ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;

        if (over)
        {
            frame = SnapDropFrame(assets, frame, e.KeyModifiers);
            UpdateDropGhosts(assets, frame, track);
        }
        else
        {
            ClearDropGhosts();
        }
    }

    // Snapping for an asset drop: same targets and threshold as a clip drag (SnapSession), with the edges of the clips the
    // drop would create as the moving edges. Built once per drag, Ctrl bypasses it, the magnet toggle turns it off.
    private SnapSession? _dropSnap;
    private object? _dropSnapKey; // what the session was built for: the dragged assets, or ExternalDropKey for files from Explorer
    private static readonly object ExternalDropKey = new();
    private readonly List<int> _dropSnapGuides = [];

    /// <summary>The drop frame pulled onto a nearby snap target (the pointer frame when snapping is off / bypassed / nothing is in range). Also publishes the guide lines.</summary>
    private int SnapDropFrame(IReadOnlyList<Asset>? assets, int frame, KeyModifiers modifiers)
    {
        _dropSnapGuides.Clear();
        _viewState.SnapGuideFrames = _dropSnapGuides; // empty = no guide

        if (!TimelineContext.Instance.IsSnapping || modifiers.HasFlag(KeyModifiers.Control))
            return frame;

        object key = (object?)assets ?? ExternalDropKey;
        if (_dropSnap == null || !ReferenceEquals(_dropSnapKey, key))
        {
            // The plan at frame 0 gives every edge of the drop relative to its start frame. Files from Explorer are not read yet
            // while they are dragged (their length is unknown): only the start of the first clip can snap.
            var edges = new List<int>();
            if (assets != null)
            {
                foreach (var p in AssetPlacement.Plan(assets, 0, null, out _))
                {
                    edges.Add(p.Start);
                    edges.Add(p.Start + p.Frames);
                }
            }
            else
            {
                edges.Add(0);
            }

            _dropSnap = SnapSession.CreateForEdges(_viewState.Timeline, new HashSet<TlClip>(), edges);
            _dropSnapKey = key;
        }

        int snapped = _dropSnap.Snap(frame, SnapSession.ThresholdFrames(_viewState.Zoom), _dropSnapGuides);
        if (snapped < 0)
        {
            snapped = 0;
            _dropSnapGuides.Clear(); // clamped at frame 0: the guides would not match where the clips land
        }

        return snapped;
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

                // A video that is not read yet by the cache has a poster frame but no filmstrip (a dropped file's stand-in): show that frame, whatever the filmstrip look is
                if (p.Type == ClipType.Video && view.Filmstrip == null && !string.IsNullOrEmpty(view.PosterPath))
                    view.FilmstripMode = FilmstripDisplayMode.HeadFrameOnly;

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

    private void OnAssetDragLeave(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        ScheduleExternalEnd();
        ClearDropGhosts();
        ClearTransitionGhosts();
        ClearEffectDropFeedback();
    }

    private void ClearDropGhosts()
    {
        _dropSnap = null;
        _dropSnapKey = null;
        if (_dropSnapGuides.Count > 0)
        {
            _dropSnapGuides.Clear();
            _viewState.SnapGuideFrames = [];
            _canvas.Invalidate();
        }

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
        if (EffectDrag.Current is { } effect)
        {
            OnEffectDrop(e, effect);
            return;
        }

        if (SparkyEdit.EffectControlsPanel.LinkSourceDrag.Current is { } linkSource)
        {
            OnLinkSourceDrop(e, linkSource);
            return;
        }

        if (SparkyEdit.TrackPanel.TrackDrag.Current is { } droppedTrack)
        {
            OnTrackDrop(e, droppedTrack);
            return;
        }

        if (SparkyEdit.RotoPanel.RotoDrag.Current is { } droppedRoto)
        {
            OnRotoDrop(e, droppedRoto);
            return;
        }

        if (TextEffectDrag.Current is { } textEffect)
        {
            OnTextEffectDrop(e, textEffect);
            return;
        }

        if (TransitionDrag.Current is { } dropped)
        {
            ClearTransitionGhosts();
            OnTransitionDrop(e, dropped);
            return;
        }

        if (ParticleDrag.Current != null)
        {
            // The emitter is made now (an import, so it finishes a moment after the drop) and its clip lands where the ghost was
            e.Handled = true;
            bool particleOver = TryGetDropTarget(e, out int particleFrame, out int particleTrack);
            if (particleOver && ParticleDrag.Ghost is { } particleAssets)
                particleFrame = SnapDropFrame(particleAssets, particleFrame, e.KeyModifiers);
            ClearDropGhosts();
            if (particleOver)
                _ = ParticleDrag.DropAsync(particleFrame, particleTrack);
            return;
        }

        if (SparkyEdit.CustomElementsPanel.CustomElementDrag.Current != null)
        {
            // Same as a particle card: the element is imported now and its clip lands where the ghost was
            e.Handled = true;
            bool elementOver = TryGetDropTarget(e, out int elementFrame, out int elementTrack);
            if (elementOver && SparkyEdit.CustomElementsPanel.CustomElementDrag.Ghost is { } elementAssets)
                elementFrame = SnapDropFrame(elementAssets, elementFrame, e.KeyModifiers);
            ClearDropGhosts();
            if (elementOver)
                _ = SparkyEdit.CustomElementsPanel.CustomElementDrag.DropAsync(elementFrame, elementTrack);
            return;
        }

        if (SparkyEdit.WebImagesPanel.WebImageDrag.Current != null)
        {
            // The web image is downloaded and imported on drop so cancelled drags leave nothing in the project
            e.Handled = true;
            bool webOver = TryGetDropTarget(e, out int webFrame, out int webTrack);
            if (webOver && SparkyEdit.WebImagesPanel.WebImageDrag.Ghost is { } webAssets)
                webFrame = SnapDropFrame(webAssets, webFrame, e.KeyModifiers);
            ClearDropGhosts();
            if (webOver)
                _ = SparkyEdit.WebImagesPanel.WebImageDrag.DropAsync(webFrame, webTrack);
            return;
        }

        if (SparkyEdit.AssetPanel.LinkedFileDrag.CurrentPath != null)
        {
            // Linked disk folder file is imported only on drop so cancelled drags leave nothing in the project
            e.Handled = true;
            bool linkedOver = TryGetDropTarget(e, out int linkedFrame, out int linkedTrack);
            if (linkedOver && SparkyEdit.AssetPanel.LinkedFileDrag.Ghost is { } linkedAssets)
                linkedFrame = SnapDropFrame(linkedAssets, linkedFrame, e.KeyModifiers);
            ClearDropGhosts();
            if (linkedOver)
                _ = SparkyEdit.AssetPanel.LinkedFileDrag.DropAsync(linkedFrame, linkedTrack);
            return;
        }

        var assets = AssetDrag.Current;
        if (assets is [SparkyEdit.AssetPanel.SharedTransformAsset sharedDropped])
        {
            OnSharedTransformDrop(e, sharedDropped);
            return;
        }

        if (assets is [SparkyEdit.AssetPanel.MaterialAsset matDropped])
        {
            OnMaterialDrop(e, matDropped);
            return;
        }

        if (assets == null)
        {
            OnExternalFilesDrop(e);
            return;
        }

        e.Handled = true;
        bool onTimeline = TryGetDropTarget(e, out int frame, out int track);
        if (onTimeline)
            frame = SnapDropFrame(assets, frame, e.KeyModifiers); // the same frame the ghost showed
        ClearDropGhosts();
        if (onTimeline)
            AssetPlacement.PlaceAt(assets, frame, track);
    }


    // =========================================================================
    // FILES FROM EXPLORER (dropped straight onto the timeline)
    // =========================================================================
    // Nothing is imported while the files are dragged, so their lengths are unknown. ExternalDropPreview reads them in the background (a quick
    // ffprobe each) and the timeline then draws the same ghost clips as for an asset drag, from throw-away stand-in assets. Until they are read
    // (a fraction of a second) only the snap guide of the first clip's start is shown.

    private int _externalFiles = -1; // -1 = not looked at yet in this drag, 0 = no files, 1 = files
    private ExternalDropPreview? _externalPreview;
    private Avalonia.Threading.DispatcherTimer? _externalEndTimer;
    private bool _externalOver;
    private int _externalFrame;
    private int _externalTrack;
    private KeyModifiers _externalModifiers;

    /// <summary>The drag carries files (or folders) from outside the app. Looked at once per drag, not on every pointer move; the first look also starts reading them.</summary>
    private bool HasExternalFiles(DragEventArgs e)
    {
        _externalEndTimer?.Stop(); // the pointer is back (a leave only means it crossed into another control)

        if (_externalFiles < 0)
        {
            _externalFiles = 0;
            var paths = new List<string>();
            var items = e.DataTransfer.TryGetFiles();
            if (items != null)
            {
                foreach (var item in items)
                {
                    string? local = item.TryGetLocalPath();
                    if (!string.IsNullOrEmpty(local))
                        paths.Add(local);
                }
            }

            if (paths.Count > 0)
            {
                _externalFiles = 1;
                var preview = ExternalDropPreview.Start(paths);
                preview.Ready += () => OnExternalPreviewReady(preview);
                _externalPreview = preview;
            }
        }

        return _externalFiles == 1;
    }

    private void OnExternalFilesDragOver(DragEventArgs e)
    {
        _externalOver = TryGetDropTarget(e, out _externalFrame, out _externalTrack);
        _externalModifiers = e.KeyModifiers;
        e.DragEffects = _externalOver ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;

        if (_externalOver)
            ShowExternalGhost();
        else
            ClearDropGhosts();
    }

    /// <summary>The preview's assets, or null while they are still being read (or when none of the files can be previewed).</summary>
    private IReadOnlyList<Asset>? ExternalPreviewAssets() =>
        _externalPreview?.Assets is { Count: > 0 } assets ? assets : null;

    private void ShowExternalGhost()
    {
        var assets = ExternalPreviewAssets();
        int frame = SnapDropFrame(assets, _externalFrame, _externalModifiers);
        if (assets != null)
            UpdateDropGhosts(assets, frame, _externalTrack);
        else
            _canvas.Invalidate(); // only the snap guide
    }

    /// <summary>The files were read while the pointer is (still) over the timeline: the ghost clips appear without the pointer having to move.</summary>
    private void OnExternalPreviewReady(ExternalDropPreview preview)
    {
        if (ReferenceEquals(_externalPreview, preview) && _externalOver)
            ShowExternalGhost();
    }

    /// <summary>The pointer left. It may only have crossed into another control of the panel, so the preview lives on a moment before it is thrown away.</summary>
    private void ScheduleExternalEnd()
    {
        if (_externalFiles < 0)
            return;

        _externalOver = false;
        _externalEndTimer?.Stop();
        _externalEndTimer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _externalEndTimer.Tick += (_, _) =>
        {
            _externalEndTimer?.Stop();
            EndExternalDrag();
        };
        _externalEndTimer.Start();
    }

    private void EndExternalDrag()
    {
        _externalEndTimer?.Stop();
        _externalFiles = -1;
        _externalOver = false;

        var preview = _externalPreview;
        _externalPreview = null;
        if (preview == null)
            return;

        ClearDropGhosts(); // the ghost clips use the preview's poster frames: they go first
        _canvas.ReleaseMedia(preview.PosterPaths); // the renderer has few thumbnail layers and never frees one by itself
        preview.Dispose();
    }

    private void OnExternalFilesDrop(DragEventArgs e)
    {
        var paths = new List<string>();
        var items = e.DataTransfer.TryGetFiles();
        if (items != null)
        {
            foreach (var item in items)
            {
                string? local = item.TryGetLocalPath();
                if (!string.IsNullOrEmpty(local))
                    paths.Add(local);
            }
        }

        if (paths.Count == 0)
        {
            EndExternalDrag();
            return; // not files (some other drag): nothing of ours
        }

        e.Handled = true;
        var assets = ExternalPreviewAssets(); // the frame is the one the ghost showed
        bool onTimeline = TryGetDropTarget(e, out int frame, out int track);
        if (onTimeline)
            frame = SnapDropFrame(assets, frame, e.KeyModifiers);
        ClearDropGhosts();
        EndExternalDrag();

        // Imports the files and puts them on the timeline as soon as they are read (not when their proxies are made)
        if (onTimeline)
            _ = AssetPlacement.ImportAndPlaceAsync(paths, frame, track);
    }

    // =========================================================================
    // TRANSITION DROP (drag a card of the transitions panel onto a clip)
    // =========================================================================

    /// <summary>The clip under the pointer (null outside every clip) and whether the pointer is on its first half (the transition then goes on the clip's start).</summary>
    private bool TryGetClipUnderPointer(DragEventArgs e, out TlClip clip, out bool atHead)
    {
        clip = null!;
        atHead = false;

        var p = e.GetPosition(_canvas);
        if (!new Avalonia.Rect(_canvas.Bounds.Size).Contains(p) || p.Y < TimelineLayout.RulerHeightLogical + 0.5f)
            return false;

        double frame = _canvas.LocalXToFrame((float)p.X);
        int track = _canvas.LocalYToTrackIndex((float)p.Y + _viewState.ScrollOffsetY);
        var tracks = _viewState.Timeline.Tracks;
        if (track < 0 || track >= tracks.Count)
            return false;

        foreach (TlClip candidate in tracks[track].Clips)
        {
            if (frame >= candidate.Start && frame < candidate.End)
            {
                clip = candidate;
                atHead = frame < candidate.Start + candidate.Duration / 2.0;
                return true;
            }
        }
        return false;
    }

    // Ghost transitions: what a drop would create, drawn translucent on the clips (not engine-owned, never saved)
    private readonly List<TransitionViewState> _ghostTransitionViews = [];
    private IReadOnlyList<TransitionViewState>? _realTransitions;
    private TlClip? _ghostTransitionClip;
    private bool _ghostTransitionHead;
    private TransitionDefinition? _ghostTransitionKind;
    private TextEffectPreset? _ghostTextPreset;

    private void UpdateTransitionGhosts(TransitionDefinition kind, TlClip clip, bool atHead) =>
        ShowTransitionGhosts(kind, null, clip, atHead, () => TransitionCommands.Instance.PreviewForClip(kind, clip, atHead));

    /// <summary>A text transition card over a text clip: the same ghost a picture transition gets, because a text transition is the same kind of timeline object.</summary>
    private void UpdateTextTransitionGhosts(TextEffectPreset preset, TlClip clip, bool atHead) =>
        ShowTransitionGhosts(null, preset, clip, atHead, () => TransitionCommands.Instance.PreviewTextForClip(preset, clip, atHead));

    private void ShowTransitionGhosts(TransitionDefinition? kind, TextEffectPreset? textPreset, TlClip clip, bool atHead, Func<IReadOnlyList<SparkyEdit.TimelinePanel.Core.Transition>> preview)
    {
        if (ReferenceEquals(_ghostTransitionClip, clip) && _ghostTransitionHead == atHead && _ghostTransitionKind == kind && _ghostTextPreset == textPreset)
            return; // same spot as the last update

        _ghostTransitionClip = clip;
        _ghostTransitionHead = atHead;
        _ghostTransitionKind = kind;
        _ghostTextPreset = textPreset;

        _ghostTransitionViews.Clear();
        foreach (var model in preview())
        {
            _ghostTransitionViews.Add(
                new TransitionViewState
                {
                    Model = model,
                    Title = model.Asset?.Name ?? string.Empty,
                    IsGhost = true,
                }
            );
        }

        ApplyTransitionGhosts();
    }

    private void ApplyTransitionGhosts()
    {
        if (_ghostTransitionViews.Count == 0)
        {
            RestoreRealTransitions();
            return;
        }

        _realTransitions ??= _viewState.Transitions;
        _viewState.Transitions = [.. _realTransitions, .. _ghostTransitionViews];
        _canvas.Invalidate();
    }

    private void RestoreRealTransitions()
    {
        if (_realTransitions == null)
            return;

        _viewState.Transitions = _realTransitions;
        _realTransitions = null;
        _canvas.Invalidate();
    }

    private void ClearTransitionGhosts()
    {
        _ghostTransitionClip = null;
        _ghostTransitionKind = null;
        _ghostTextPreset = null;
        _ghostTransitionViews.Clear();
        RestoreRealTransitions();
    }

    /// <summary>The ghost shows where the transition will land; the "not allowed" cursor is the feedback for clips that cannot take one (only 2D clips, see <see cref="TransitionOperations.CanTransition"/>).</summary>
    private void OnTransitionDragOver(DragEventArgs e)
    {
        bool ok = TryGetClipUnderPointer(e, out TlClip clip, out bool atHead)
            && (TransitionDrag.Current is { } dragged ? TransitionOperations.CanTransition(clip, dragged) : TransitionOperations.CanTransition(clip));
        e.DragEffects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;

        if (ok && TransitionDrag.Current is { } kind)
            UpdateTransitionGhosts(kind, clip, atHead);
        else
            ClearTransitionGhosts();
    }

    private void OnTransitionDrop(DragEventArgs e, TransitionDefinition kind)
    {
        e.Handled = true;
        if (TryGetClipUnderPointer(e, out TlClip clip, out bool atHead))
            TransitionCommands.Instance.ApplyToClip(kind, clip, atHead);
    }

    /// <summary>An effect card over the timeline: the "not allowed" cursor is the feedback for anything that cannot take an effect (a picture effect: video, image and text clips; an audio effect: audio clips, see <see cref="EffectOperations.CanApply(Clip, ShaderEffectDefinition?)"/>).</summary>
    private void OnEffectDragOver(DragEventArgs e)
    {
        ShaderEffectDefinition? effect = EffectDrag.Current;
        bool over = TryGetClipUnderPointer(e, out TlClip clip, out _);
        e.Handled = true;
        if (!over || effect == null)
        {
            e.DragEffects = DragDropEffects.None;
            ClearEffectDropFeedback();
            return;
        }

        // The same clips a drop would give the effect to (see EffectCommands.ApplyToClip): the whole selection when the clip is part of a multiple selection, else the clip
        if (ReferenceEquals(_effectDropClip, clip) && ReferenceEquals(_effectDropEffect, effect))
        {
            e.DragEffects = _effectDropOk ? DragDropEffects.Copy : DragDropEffects.None;
            return; // same clip as the last update
        }

        IReadOnlyList<TlClip> selected = TimelineEditor.Clips.GetSelected();
        IReadOnlyList<TlClip> targets = clip.SelectType != ClipSelectType.None && selected.Count > 1 ? selected : new List<TlClip> { clip };
        bool ok = EffectCommands.WhyNotApplicable(targets, effect).Length == 0;

        _effectDropClip = clip;
        _effectDropEffect = effect;
        _effectDropOk = ok;
        e.DragEffects = ok ? DragDropEffects.Copy : DragDropEffects.None;

        if (ok)
        {
            var will = new HashSet<TlClip>();
            foreach (TlClip target in targets)
            {
                if (EffectOperations.CanApply(target, effect) && (!effect.SingleInstance || !ClipEffects.HasEffect(target.Effects, effect.DefId)))
                    will.Add(target);
            }
            _viewState.EffectDropTargets = will;
            _viewState.EffectDropBlocked = null;
        }
        else
        {
            _viewState.EffectDropTargets = null;
            _viewState.EffectDropBlocked = clip;
        }
        _canvas.Invalidate();
    }

    // The clips under an effect drag are tinted (green = will get it, red = cannot take it): remembered so the canvas is only redrawn when the pointer moves to another clip
    private TlClip? _effectDropClip;
    private ShaderEffectDefinition? _effectDropEffect;
    private bool _effectDropOk;

    private void ClearEffectDropFeedback()
    {
        _effectDropClip = null;
        _effectDropEffect = null;
        if (_viewState.EffectDropTargets == null && _viewState.EffectDropBlocked == null)
            return;

        _viewState.EffectDropTargets = null;
        _viewState.EffectDropBlocked = null;
        _canvas.Invalidate();
    }

    private void OnEffectDrop(DragEventArgs e, ShaderEffectDefinition effect)
    {
        e.Handled = true;
        ClearEffectDropFeedback();
        if (TryGetClipUnderPointer(e, out TlClip clip, out _))
            EffectCommands.Instance.ApplyToClip(effect, clip);
    }

    /// <summary>
    /// The "Clip Source" handle of a Link over the timeline: the clip under the pointer is tinted green when it can be the Link's source and red (with the "not allowed" cursor) when it cannot
    /// (nothing to follow on it, or it would make a loop): the same feedback an effect card gives.
    /// </summary>
    private void OnLinkSourceDragOver(DragEventArgs e, SparkyEdit.EffectControlsPanel.LinkSourceRequest request)
    {
        e.Handled = true;
        if (!TryGetClipUnderPointer(e, out TlClip clip, out _))
        {
            e.DragEffects = DragDropEffects.None;
            ClearEffectDropFeedback();
            return;
        }

        if (ReferenceEquals(_effectDropClip, clip) && _effectDropEffect == null)
        {
            e.DragEffects = _effectDropOk ? DragDropEffects.Copy : DragDropEffects.None;
            return; // same clip as the last update
        }

        bool ok = request.Check(clip) == null;
        _effectDropClip = clip;
        _effectDropEffect = null;
        _effectDropOk = ok;
        e.DragEffects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        _viewState.EffectDropTargets = ok ? new HashSet<TlClip> { clip } : null;
        _viewState.EffectDropBlocked = ok ? null : clip;
        _canvas.Invalidate();
    }

    private void OnLinkSourceDrop(DragEventArgs e, SparkyEdit.EffectControlsPanel.LinkSourceRequest request)
    {
        e.Handled = true;
        ClearEffectDropFeedback();
        if (TryGetClipUnderPointer(e, out TlClip clip, out _) && request.Check(clip) == null)
            request.Drop(clip);
    }

    /// <summary>The clips a shared transform dropped on <paramref name="clip"/> goes to: the whole selection when the clip is part of a multiple selection (like an effect), else the clip.</summary>
    private static List<TlClip> SharedTransformTargets(TlClip clip)
    {
        IReadOnlyList<TlClip> selected = TimelineEditor.Clips.GetSelected();
        IEnumerable<TlClip> targets = clip.SelectType != ClipSelectType.None && selected.Count > 1 ? selected : [clip];
        return [.. targets.Where(SharedTransforms.CanJoin)];
    }

    /// <summary>
    /// A shared transform card over the timeline: it joins the clip under the pointer (or the whole selection). The clips that will join are tinted green, a clip that cannot (a locked track, audio ...)
    /// is tinted red with the "not allowed" cursor: the same feedback an effect drag gives.
    /// </summary>
    private void OnSharedTransformDragOver(DragEventArgs e, SparkyEdit.AssetPanel.SharedTransformAsset shared)
    {
        e.Handled = true;
        if (!TryGetClipUnderPointer(e, out TlClip clip, out _))
        {
            e.DragEffects = DragDropEffects.None;
            ClearEffectDropFeedback();
            return;
        }

        List<TlClip> targets = SharedTransformTargets(clip);
        bool ok = targets.Count > 0;
        e.DragEffects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        if (ok)
        {
            _viewState.EffectDropTargets = new HashSet<TlClip>(targets.Where(t => !ReferenceEquals(t.SharedTransform, shared)));
            _viewState.EffectDropBlocked = null;
        }
        else
        {
            _viewState.EffectDropTargets = null;
            _viewState.EffectDropBlocked = clip;
        }
        _effectDropClip = null; // the next effect drag must recompute its own feedback
        _canvas.Invalidate();
    }

    private void OnSharedTransformDrop(DragEventArgs e, SparkyEdit.AssetPanel.SharedTransformAsset shared)
    {
        e.Handled = true;
        ClearEffectDropFeedback();
        if (TryGetClipUnderPointer(e, out TlClip clip, out _))
            SharedTransforms.Apply(SharedTransformTargets(clip), shared);
    }

    private void OnMaterialDragOver(DragEventArgs e, SparkyEdit.AssetPanel.MaterialAsset material)
    {
        e.Handled = true;
        if (!TryGetClipUnderPointer(e, out TlClip clip, out _))
        {
            e.DragEffects = DragDropEffects.None;
            ClearEffectDropFeedback();
            return;
        }

        bool ok = !clip.Track.IsLocked && EffectRegistry.Material.AppliesToClip(clip);
        e.DragEffects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        if (ok)
        {
            _viewState.EffectDropTargets = new HashSet<TlClip> { clip };
            _viewState.EffectDropBlocked = null;
        }
        else
        {
            _viewState.EffectDropTargets = null;
            _viewState.EffectDropBlocked = clip;
        }
        _effectDropClip = null;
        _canvas.Invalidate();
    }

    private void OnMaterialDrop(DragEventArgs e, SparkyEdit.AssetPanel.MaterialAsset material)
    {
        e.Handled = true;
        ClearEffectDropFeedback();
        if (!TryGetClipUnderPointer(e, out TlClip clip, out _))
            return;
        if (clip.Track.IsLocked || !EffectRegistry.Material.AppliesToClip(clip))
            return;

        using var scope = ChangeTracker.Track(label: "Assign PBR Material");
        TlClip[] targets = [clip];
        TimelineEditor.Effects.SetEnabled(targets, EffectRegistry.Material.Ref, true);
        TimelineEditor.Effects.SetParam(targets, EffectRegistry.Material.Ref, "materialAsset", new ParamValue(material.Id), Components.X, 0);
        TimelineEditor.Effects.SetParam(targets, EffectRegistry.Material.Ref, "unlit", ParamValue.Of(false), Components.X, 0);
    }

    /// <summary>A track card over the timeline: only a picture clip (video, image, text, particles ...) can follow it, anything else gets the "not allowed" cursor.</summary>
    private void OnTrackDragOver(DragEventArgs e)
    {
        e.Handled = true;
        if (SparkyEdit.TrackPanel.TrackDrag.Current is not { } track || !TryGetClipUnderPointer(e, out TlClip clip, out _))
        {
            e.DragEffects = DragDropEffects.None;
            ClearEffectDropFeedback();
            return;
        }

        IReadOnlyList<TlClip> selected = TimelineEditor.Clips.GetSelected();
        IEnumerable<TlClip> targets = clip.SelectType != ClipSelectType.None && selected.Count > 1 ? selected : [clip];
        var will = new HashSet<TlClip>();
        foreach (TlClip target in targets)
        {
            if (target.Track is { IsLocked: false } && SparkyEdit.Tracking.TrackLinks.CanApply(target) && target.Duration >= 1 && !(target.Id == track.SourceClipId && track.IsCamera))
                will.Add(target);
        }

        bool ok = will.Count > 0;
        e.DragEffects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        _viewState.EffectDropTargets = ok ? will : null;
        _viewState.EffectDropBlocked = ok ? null : clip;
        _effectDropClip = null;
        _canvas.Invalidate();
    }

    private void OnTrackDrop(DragEventArgs e, SparkyEdit.Tracking.TrackAsset track)
    {
        e.Handled = true;
        ClearEffectDropFeedback();
        if (TryGetClipUnderPointer(e, out TlClip clip, out _))
            SparkyEdit.Tracking.TrackLinkCommands.ApplyToClip(track, clip);
    }

    /// <summary>A roto effect over the timeline: only a clip of the SAME video it was made on can take it, anything else gets the "not allowed" cursor.</summary>
    private void OnRotoDragOver(DragEventArgs e)
    {
        bool ok = SparkyEdit.RotoPanel.RotoDrag.Current is { } roto
            && TryGetClipUnderPointer(e, out TlClip clip, out _)
            && SparkyEdit.RotoPanel.RotoLinks.CanApply(clip, roto);
        e.DragEffects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnRotoDrop(DragEventArgs e, SparkyEdit.RotoPanel.RotoAsset roto)
    {
        e.Handled = true;
        if (TryGetClipUnderPointer(e, out TlClip clip, out _))
            SparkyEdit.RotoPanel.RotoLinkCommands.ApplyToClip(roto, clip);
    }

    /// <summary>
    /// A text effect card over the timeline: only text clips can take one, anything else gets the "not allowed" cursor. A text TRANSITION (an arrival preset) works like a picture transition,
    /// because it IS one (a Head / Tail transition of the clip): the ghost shows the edge it would land on (the first half of the clip is its start, the second half its end), and a clip that is
    /// switched to 3D still takes a Head / Tail one (it only drives the clip's own parameters); only a transition BETWEEN two texts needs both flat 2D.
    /// </summary>
    private void OnTextEffectDragOver(DragEventArgs e)
    {
        bool ok = TryGetClipUnderPointer(e, out TlClip clip, out bool atHead) && EffectOperations.CanApplyTextPreset(clip);
        TextEffectPreset? dragged = TextEffectDrag.Current;
        bool transition = dragged is { IsTransition: true };
        if (ok && transition)
            ok = TransitionOperations.CanTextTransition(clip); // a 3D text takes one on its own edge too, only a transition between two texts needs them 2D

        e.DragEffects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;

        if (ok && transition && dragged != null)
            UpdateTextTransitionGhosts(dragged, clip, atHead);
        else
            ClearTransitionGhosts();
    }

    private void OnTextEffectDrop(DragEventArgs e, TextEffectPreset preset)
    {
        e.Handled = true;
        ClearTransitionGhosts();
        if (!TryGetClipUnderPointer(e, out TlClip clip, out bool atHead))
            return;

        if (preset.IsTransition)
            TransitionCommands.Instance.ApplyTextToClip(preset, clip, atHead);
        else
            EffectCommands.Instance.ApplyTextPresetToClip(preset, clip);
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

        // The header column must always have one header per track, whatever the change says (a track can appear without being reported)
        bool headersOutOfStep = _headersStack.Children.Count != _viewState.Tracks.Count;

        if (change.AddedTracks.Count > 0 || change.DeletedTracks.Count > 0 || headersOutOfStep)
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

        if (TimelineContext.Instance.ActiveTimeline is { } active)
        {
            if (_lastFollowTimeline != active)
            {
                _lastFollowTimeline = active;
                _lastFollowPlayheadPos = active.PlayheadPosition;
            }
            else if (active.PlayheadPosition != _lastFollowPlayheadPos)
            {
                bool noClipEdits = change.AddedClips.Count == 0 && change.DeletedClips.Count == 0 && change.UpdatedClips.Count == 0;
                int prevPos = _lastFollowPlayheadPos;
                int currPos = active.PlayheadPosition;
                _lastFollowPlayheadPos = currPos;
                if (PlaybackManager.Instance.IsPlaying && !Session.IsActive && !_viewState.IsScrubbing)
                    TimelineCommands.Instance.PageScrollPlayhead(prevPos, currPos, onlyOnEdgeCross: true);
                else if (noClipEdits && TimelineContext.Instance.SelectionFollowsPlayhead && !PlaybackManager.Instance.IsPlaying && !Session.IsActive)
                    ApplySelectionFollowsPlayhead();
            }
        }

        _canvas.Invalidate();
    }

    private void OnPlaybackStateChanged(bool isPlaying)
    {
        if (isPlaying)
        {
            if (!_viewState.IsScrubbing && !Session.IsActive && TimelineContext.Instance.ActiveTimeline is { } active)
                TimelineCommands.Instance.PageScrollPlayhead(active.PlayheadPosition, active.PlayheadPosition, onlyOnEdgeCross: false);
            return;
        }

        if (TimelineContext.Instance.SelectionFollowsPlayhead && !Session.IsActive)
            ApplySelectionFollowsPlayhead();
    }

    private void OnActiveTimelineChangedForFollow()
    {
        _lastFollowTimeline = TimelineContext.Instance.ActiveTimeline;
        _lastFollowPlayheadPos = _lastFollowTimeline?.PlayheadPosition ?? 0;
    }

    private void ApplySelectionFollowsPlayhead()
    {
        if (_applyingFollowPlayhead || TimelineContext.Instance.ActiveTimeline is not { } active)
            return;

        _applyingFollowPlayhead = true;
        try
        {
            _lastFollowTimeline = active;
            _lastFollowPlayheadPos = active.PlayheadPosition;
            bool changed = TimelineEditor.Clips.SelectAtPlayhead();
            if (changed)
            {
                if (TimelineEditor.Transitions.GetSelected().Count > 0)
                    TimelineEditor.Transitions.Deselect();
                if (TimelineEditor.Markers.GetSelected().Count > 0)
                    TimelineEditor.Markers.Deselect();
            }
        }
        finally
        {
            _applyingFollowPlayhead = false;
        }
    }

    // =========================================================================
    // SCROLLBARS
    // =========================================================================

    /// <summary>Redraws both navigator bars from the view state (called after every rendered frame).</summary>
    private void SyncScrollBars()
    {
        SparkyEdit.Dev.Perf.PerfRecorder.Frame("Timeline.SyncScrollBars", 0);
        using var _ = SparkyEdit.Dev.Perf.PerfRecorder.Span("Timeline.SyncScrollBars");

        UpdatePlayheadTime();

        var hKey = (_viewState.ScrollOffsetX, _viewState.Zoom, _viewState.ViewportWidth, TimelineCommands.GetTotalFrames(_viewState));
        if (hKey != _lastHNavKey)
        {
            _lastHNavKey = hKey;
            _navBar?.InvalidateVisual();
        }

        var vKey = (_viewState.ScrollOffsetY, _viewState.ViewportHeight, _viewState.Tracks.Count);
        if (vKey != _lastVNavKey)
        {
            _lastVNavKey = vKey;
            _vNavBar?.InvalidateVisual();
        }
    }

    private void UpdatePlayheadTime()
    {
        if (_playheadTime == null)
            return;

        if (_viewState.IsScrubbing && !string.IsNullOrEmpty(_playheadTime.Text))
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (now - _lastTimecodeUpdateTicks < System.Diagnostics.Stopwatch.Frequency / 20)
                return;
        }

        // While scrubbing the needle follows the pointer (a preview), the engine's playhead only moves on release
        int frame = _viewState.IsScrubbing ? _viewState.PlayheadFramePreview : _viewState.Timeline.PlayheadPosition;
        string text = Timecode.Format(frame, _viewState.Timeline.FrameRate);
        if (_playheadTime.Text != text)
        {
            _playheadTime.Text = text;
            _lastTimecodeUpdateTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        }
    }

    /// <summary>The tool, the select type, snapping or selection-follows-playhead changed: buttons, hover glow / cursor and canvas follow.</summary>
    private void OnContextChanged()
    {
        RefreshToolButton();
        RefreshSelectTypeButton();
        RefreshSnapButton();
        RefreshFollowPlayheadButton();
        bool follow = TimelineContext.Instance.SelectionFollowsPlayhead;
        bool turnedOn = follow && !_lastFollowPlayheadEnabled;
        _lastFollowPlayheadEnabled = follow;
        if (SettingsStore.Instance.Current.SelectionFollowsPlayhead != follow)
            SettingsStore.Instance.Update(s => s with { SelectionFollowsPlayhead = follow });
        if (turnedOn && !PlaybackManager.Instance.IsPlaying && !Session.IsActive)
            ApplySelectionFollowsPlayhead();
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

    private static string SelectTypeTip(TimelineSelectType type)
    {
        string? hint = global::SparkyEdit.Features.ShortcutRegistry.Timeline.HintFor(ShortcutAction.ToggleSelectType);
        return $"Select: {TimelineToolbarItems.SelectTypeName(type)}" + (hint != null ? $" ({hint})" : "");
    }

    private void RefreshSelectTypeButton()
    {
        if (_selectTypeBtn == null)
            return;

        var type = TimelineContext.Instance.SelectType;
        _selectTypeBtn.Set(TimelineToolbarItems.SelectTypeIcon(type), SelectTypeTip(type), accent: type != TimelineSelectType.FullClip);
    }

    private void RefreshSnapButton()
    {
        if (_snapBtn == null)
            return;

        bool on = TimelineContext.Instance.IsSnapping;
        _snapBtn.Set(ToolIcons.Magnet, on ? "Snapping: on" : "Snapping: off", accent: on);
    }

    private void RefreshFollowPlayheadButton()
    {
        if (_followPlayheadBtn == null)
            return;

        bool on = TimelineContext.Instance.SelectionFollowsPlayhead;
        string? hint = global::SparkyEdit.Features.ShortcutRegistry.Timeline.HintFor(ShortcutAction.ToggleSelectionFollowsPlayhead);
        string tip = (on ? "Selection follows playhead: on" : "Selection follows playhead: off") + (hint != null ? $" ({hint})" : "");
        _followPlayheadBtn.Set(ToolIcons.FollowPlayhead, tip, accent: on);
    }

    private void RebuildHeaderVisuals()
    {
        _headersStack.Children.Clear();

        // Same empty strip above the top track as the canvas (plus any preview lanes of a running clip drag)
        _headersStack.Margin = new Avalonia.Thickness(0, TimelineLayout.TopPaddingLogical + _viewState.PreviewExtraTracks * Config.DefaultTrackHeight, 0, 0);
        _previewHeadersStack.Margin = new Avalonia.Thickness(0, TimelineLayout.TopPaddingLogical, 0, 0);

        // The canvas reads ScrollOffsetY straight from the view state, but the headers only move through OnVerticalScrollChanged.
        // A restored / initial scroll never fires that callback, so apply it here or headers and lanes start out of step.
        _headersStack.RenderTransform = new TranslateTransform(0, -_viewState.ScrollOffsetY);
        _previewHeadersStack.RenderTransform = new TranslateTransform(0, -_viewState.ScrollOffsetY);

        // Highest index (top) down to T1
        for (int i = _viewState.Tracks.Count - 1; i >= 0; i--)
        {
            var tv = _viewState.Tracks[i];
            _headersStack.Children.Add(new TrackViewHeader(tv, _viewState, OnTrackHeightsChanged));
        }

        // The placeholder lanes of a running clip drag must match the track count we just rebuilt for (their "T<n>" labels and the
        // shift of the real headers both depend on it); otherwise a stale placeholder lane stays on top after tracks were created.
        ShowPreviewHeaders(_viewState.PreviewExtraTracks);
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
        _previewHeadersStack.RenderTransform = new TranslateTransform(0, -_viewState.ScrollOffsetY);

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
    public TimelineVerticalNavigatorBar VerticalScrollbar => _vNavBar;
    public TimelineNavigatorBar HorizontalScrollbar => _navBar;

    private void OnTrackHeightsChanged()
    {
        foreach (var header in _headersStack.Children.OfType<TrackViewHeader>())
            header.SyncHeight();

        _canvas.Invalidate();
    }

    private void OnPanelKeyDown(object? sender, KeyEventArgs e)
    {
        // P: quick flip of the video clip look (same setting as in the settings window). Only while the timeline is the focused panel: the keyboard focus of the
        // control itself can lag behind a click on another panel, and a panel's keys must never fire from somewhere else.
        if (e.Key == Key.P && SparkyContext.FocusedPanel == AppPanel.Timeline)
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
        _viewState.ShowAudioLoudness = settings.AudioLoudnessLook == AudioLoudnessLookPreference.Loudness;
        TimelineContext.Instance.SelectionFollowsPlayhead = settings.SelectionFollowsPlayhead;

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