namespace SparkyEdit.EffectControlsPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SparkyEdit.Features;
using SparkyEdit.Helpers;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

/// <summary>
/// Shows and edits the effect parameters of the selected timeline clips.
/// The panel never changes the model: every edit goes through <see cref="IEffectCommands"/> (one undo step each) and the panel
/// re-reads the clips when the change comes back through SyncManager. It keeps no clip state of its own. A field drag is a session
/// (nothing written until release, Esc reverts); the dragged value is read back from that session, so numbers move live.
/// UI state (collapsed sections, a field being typed in) is not edit state: never recorded, never saved.
/// </summary>
public sealed class EffectControlsPanelControl : Border, IParamEditor, IEffectLaneActions
{
    private readonly IEffectCommands _commands;

    private readonly TextBlock _title;
    private readonly TextBlock _subtitle;
    private readonly FxStateButton _fxToggle;
    private readonly TextBlock _message;
    private readonly TextBlock _emptyTitle;
    private readonly Control _emptyState;
    private readonly Grid _laneHost;
    private readonly ScrollViewer _scroll;
    private readonly StackPanel _sectionHost;
    private readonly KeyframeLaneCanvas _lanes = new();
    private readonly SpeedCurveEditor _curveEditor = new();
    private readonly Border _rampLengthToggle;
    private TextBlock _rampLengthText = null!;
    private readonly Border _templateButton;
    private TextBlock _templateText = null!;
    private bool _followRampLength; // UI state only: false = keep base clip length, true = follow Speed Ramp timeline length
    private readonly Border _curveToggle;
    private readonly CurveToggleIcon _curveToggleIcon = new() { IsHitTestVisible = false };
    private bool _curveOpen; // UI state only: the speed curve panel is shown
    private readonly Grid _body = new();
    private readonly Border _corner;
    private readonly Border _rulerSpacer = new(); // empty room in the scrolling rows where the ruler strip used to be: its scrolled position is where the lane content starts
    private IReadOnlyList<KeyRef> _curveKeys = []; // the segments (named by their first key) the open speed curve editor works on
    private Clip? _curveClip;
    private PanelModel? _model;
    private readonly EffectShortcutManager _shortcuts;
    private (EffectRef Fx, string Key)? _activeParam;
    private string _laneGeometry = string.Empty;

    private readonly List<EffectSectionView> _sections = [];
    private readonly HashSet<EffectRef> _selectedEffects = [];
    private EffectRef? _selectionAnchor;
    private int[] _lastTargetIds = [];
    private SharedTransformSection? _group; // the Shared transform section (the movement of the group a selected clip belongs to): built from the same section and row views as an effect, but not in _sections (its values live in the group, its keys in timeline frames); put back on top like the Text card
    private Border? _textCard; // the Text card (the text, font, size, colours ... of a selected text clip): not an effect, so not in _sections; the lanes find the rows by position
    private SparkyEdit.AssetPanel.TextAsset? _textCardAsset;
    private Clip? _textCardClip; // the clip the card's form edits first: another first clip means another form
    private SparkyEdit.AssetPanel.TextPropertiesPanel? _textCardForm;
    private readonly List<ScrubNumberField> _fieldOrder = [];
    private string _structureKey = string.Empty;

    // Row hover: worked out from the pointer position over the parameter column (see OnHostPointerMoved)
    private ParamRowView? _hoverRow;
    private IKeyframableControlRow? _hoverControlRow;
    private bool _pointerInHost;
    private Point _lastViewportPointer;

    private bool _refreshQueued;
    private bool _dirtyWhileHidden;
    private bool _updatingHeader;
    private bool _hasEffects;

    /// <summary>The selection has effects that differ from the defaults (the host puts a dot on the tab).</summary>
    public event Action<bool>? HasEffectsChanged;

    public EffectControlsPanelControl(IEffectCommands commands)
    {
        _commands = commands;
        _shortcuts = new EffectShortcutManager(commands, () => _activeParam, this);

        Background = ThemeColors.Neutral[1];
        Focusable = true;
        ClipToBounds = true;

        // A press anywhere in the panel gives it the keyboard: Delete / Ctrl+A / clipboard must not reach the timeline's clips
        AddHandler(PointerPressedEvent, (_, _) => SparkyContext.FocusedPanel = AppPanel.Effects, RoutingStrategies.Tunnel, handledEventsToo: true);

        _title = new TextBlock
        {
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeColors.Neutral[14],
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        _subtitle = new TextBlock { FontSize = 11, Foreground = ThemeColors.Neutral[10], TextTrimming = TextTrimming.CharacterEllipsis };
        _fxToggle = new FxStateButton(ToggleState.On);
        _fxToggle.StateChanged += state =>
        {
            if (!_updatingHeader)
                _commands.SetFxEnabled(_commands.GetTargets(), state == ToggleState.On);
        };
        ToolTip.SetTip(_fxToggle, "Turn all effects of the selected clips on or off");

        var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(_title);
        titles.Children.Add(_subtitle);

        var fxBox = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _templateButton = BuildTemplateButton();
        fxBox.Children.Add(_templateButton);
        fxBox.Children.Add(BuildSavePresetButton());
        _rampLengthToggle = BuildRampLengthToggle();
        _curveToggle = BuildCurveToggle();
        fxBox.Children.Add(_rampLengthToggle);
        fxBox.Children.Add(_curveToggle);
        fxBox.Children.Add(_fxToggle);

        var headerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(10, 6) };
        Grid.SetColumn(titles, 0);
        Grid.SetColumn(fxBox, 1);
        headerGrid.Children.Add(titles);
        headerGrid.Children.Add(fxBox);

        var header = new Border
        {
            Background = ThemeColors.Neutral[2],
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(0, 0, 0, 1),
            MinHeight = 44,
            Child = headerGrid,
        };

        _emptyTitle = new TextBlock
        {
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeColors.Neutral[12],
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _message = new TextBlock
        {
            FontSize = 12,
            Foreground = ThemeColors.Neutral[9],
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center,
            MaxWidth = 260,
        };
        _emptyState = new StackPanel
        {
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(24),
            IsHitTestVisible = false,
            Children = { BuildEmptyIcon(), _emptyTitle, _message },
        };

        // Transparent (not null) background: the whole column, gaps between cards and rows included, receives pointer events
        _sectionHost = new StackPanel { Margin = new Thickness(0, 0, 0, 10), Background = Brushes.Transparent };
        _sectionHost.AddHandler(PointerMovedEvent, OnHostPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        _sectionHost.PointerPressed += OnHostPointerPressed;
        _sectionHost.PointerExited += (_, _) =>
        {
            _pointerInHost = false;
            SetHoverRow(null, activate: false); // the active row stays: only the hover highlight goes
        };

        // Parameter rows on the left, keyframe lanes on the right, level with their rows. The lanes are a native (Veldrid) window, which cannot
        // scroll inside the ScrollViewer: it sits over the viewport (see laneHost below) and is handed where the rows are NOW (PushLanes), so
        // the ruler strip (row 0, drawn by the lane canvas) and the cards go up with the rows.
        _corner = new Border
        {
            Background = ThemeColors.Neutral[2],
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(0, 0, 1, 1),
            Child = BuildCorner(),
        };
        // The ruler strip and its corner are PINNED: they stay at the top of the panel while the rows scroll under them. The scrolling content only keeps an
        // empty spacer of the same height, so the first card starts below the ruler.
        _corner.Width = 300;
        _corner.Height = KeyframeLaneCanvas.RulerHeight;
        _corner.HorizontalAlignment = HorizontalAlignment.Left;
        _corner.VerticalAlignment = VerticalAlignment.Top;
        var content = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("300,*"),
            RowDefinitions = new RowDefinitions($"{KeyframeLaneCanvas.RulerHeight},Auto"),
        };
        Grid.SetRow(_rulerSpacer, 0);
        Grid.SetColumn(_rulerSpacer, 0);
        Grid.SetRow(_sectionHost, 1);
        Grid.SetColumn(_sectionHost, 0);
        content.Children.Add(_rulerSpacer);
        content.Children.Add(_sectionHost);

        _scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            Content = content,
        };
        _sectionHost.LayoutUpdated += (_, _) =>
        {
            PushLanes(geometryChangeOnly: true);
            RefreshHover(); // a collapse / rebuild can move another row under a resting pointer
        };
        _scroll.ScrollChanged += (_, _) => RefreshHover(); // so can the wheel

        _lanes.RowPressed += (fx, key) => ((IParamEditor)this).SetActive(fx, key);
        // The lanes have their OWN zoom (A / D, Ctrl+wheel, \): it is independent of the clips timeline's zoom, so zooming here never zooms the timeline and vice versa
        // Everything the lanes report is CLIP-LOCAL time, shared by all selected clips (second 2 = second 2 of every clip)
        _lanes.PlayheadRequested += local =>
        {
            if (WithTargets() is { } targets)
                _commands.SetLocalPlayhead(targets, local);
        };
        _lanes.MoveRequested += (keys, delta) =>
        {
            keys = SplitGroupKeys(keys, out IReadOnlyList<KeyRef> groupKeys);
            _group?.MoveKeys(groupKeys, delta, LaneStart);
            if (keys.Count > 0 && WithTargets() is { } targets)
            {
                if (_followRampLength && SplitRampKeys(keys, out var rampKeys, out var otherKeys))
                {
                    if (otherKeys.Count > 0)
                        _commands.MoveKeys(targets, otherKeys, delta);
                    foreach (KeyRef rk in rampKeys)
                    {
                        KeyRef baseKey = UnprojectRampKey(targets, rk);
                        int baseDelta = UnprojectRampDelta(targets, rk, delta);
                        if (baseDelta != 0)
                            _commands.MoveKeys(targets, [baseKey], baseDelta);
                    }
                }
                else
                {
                    _commands.MoveKeys(targets, keys, delta);
                }
            }
        };
        _lanes.DuplicateRequested += (keys, delta) =>
        {
            // (a group's keys are not duplicated by dragging yet: only the clips' own)
            keys = SplitGroupKeys(keys, out _);
            if (keys.Count > 0 && WithTargets() is { } targets)
            {
                if (_followRampLength && SplitRampKeys(keys, out var rampKeys, out var otherKeys))
                {
                    if (otherKeys.Count > 0)
                        _commands.DuplicateKeys(targets, otherKeys, delta);
                    foreach (KeyRef rk in rampKeys)
                    {
                        KeyRef baseKey = UnprojectRampKey(targets, rk);
                        int baseDelta = UnprojectRampDelta(targets, rk, delta);
                        if (baseDelta != 0)
                            _commands.DuplicateKeys(targets, [baseKey], baseDelta);
                    }
                }
                else
                {
                    _commands.DuplicateKeys(targets, keys, delta);
                }
            }
        };
        _lanes.VerticalScrollRequested += notches =>
        {
            // Wheel over the lanes: the rows scroll (Shift+wheel pans the lanes sideways instead)
            double max = Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height);
            _scroll.Offset = new Vector(_scroll.Offset.X, Math.Clamp(_scroll.Offset.Y - (notches * 48), 0, max));
        };
        _lanes.EditKeyRequested += (key, value, mask, delta) =>
        {
            // A key marker dragged in a speed graph: it moves in time (mask None = value untouched), one undo step
            if (key.Fx == SharedTransformSection.GroupRef)
                _group?.EditKey(key, value, mask, delta, LaneStart);
            else if (WithTargets() is { } targets)
            {
                if (_followRampLength && string.Equals(key.Fx.DefId, SpeedRamp.DefId, StringComparison.Ordinal))
                    _commands.EditKey(targets, UnprojectRampKey(targets, key), value, mask, UnprojectRampDelta(targets, key, delta));
                else
                    _commands.EditKey(targets, key, value, mask, delta);
            }
        };
        _lanes.DeleteRequested += keys =>
        {
            keys = SplitGroupKeys(keys, out IReadOnlyList<KeyRef> groupKeys);
            _group?.DeleteKeys(groupKeys, LaneStart);
            if (keys.Count > 0 && WithTargets() is { } targets)
                _commands.DeleteKeys(targets, UnprojectRampKeys(targets, keys));
        };
        _lanes.InterpolationRequested += (keys, interp) =>
        {
            keys = SplitGroupKeys(keys, out IReadOnlyList<KeyRef> groupKeys);
            _group?.SetInterpolation(groupKeys, interp, LaneStart);
            if (keys.Count > 0 && WithTargets() is { } targets)
                _commands.SetKeyInterpolation(targets, UnprojectRampKeys(targets, keys), interp);
        };
        _lanes.ClearKeysRequested += (fx, key) =>
        {
            // The group's own row: its keys, not the clips'
            if (fx == SharedTransformSection.GroupRef)
            {
                ((IParamEditor)_group!).ClearKeyframes(fx.Value, key);
                return;
            }
            // fx == null: every effect of the clip
            _commands.ClearKeyframes(_commands.GetTargets(), fx, key);
        };
        _lanes.SpeedCurveEditorRequested += OpenCurveEditor;
        _lanes.SpeedCurveRequested += (keys, curve) =>
        {
            keys = SplitGroupKeys(keys, out IReadOnlyList<KeyRef> groupKeys);
            _group?.SetSpeedCurve(groupKeys, curve, LaneStart);
            if (keys.Count > 0 && WithTargets() is { } targets)
                _commands.SetKeySpeedCurve(targets, UnprojectRampKeys(targets, keys), curve);
        };

        // The speed curve panel is docked right of the lanes (its own column: the lane canvas is a native window that paints over anything it overlaps)
        _lanes.SelectionChanged += () =>
        {
            if (_lanes.GetSelectedKeys().Count > 0)
                ClearEffectSelection();
            RetargetCurveEditor();
        };
        _curveEditor.Committed += curve =>
        {
            if (_curveKeys.Count > 0 && FirstTarget() is { } clip && ReferenceEquals(clip, _curveClip) && WithTargets() is { } targets)
                _commands.SetKeySpeedCurve(targets, UnprojectRampKeys(targets, _curveKeys), curve);
        };
        _curveEditor.Previewing += curve => _lanes.SetCurvePreview(true, curve); // the lanes follow the handle while it is dragged
        _curveEditor.PreviewEnded += () => _lanes.SetCurvePreview(false, null);
        _curveEditor.CloseRequested += () => _lanes.Focus();

        // The lane canvas floats over the right column of the viewport. Column 0 has no child, so the rows underneath still get the mouse.
        // The right margin leaves the scroll bar uncovered (a native window is always drawn on top of Avalonia content).
        var laneHost = _laneHost = new Grid { ColumnDefinitions = new ColumnDefinitions("300,*,Auto") };
        Grid.SetColumn(_lanes, 1);
        _lanes.Margin = new Thickness(0);
        laneHost.Children.Add(_lanes);

        var dock = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto"), Margin = new Thickness(0, 0, 12, 0) };
        Grid.SetColumn(_curveEditor, 0);
        dock.Children.Add(_curveEditor);
        Grid.SetColumn(dock, 2);
        laneHost.Children.Add(dock);

        var body = _body;
        body.ClipToBounds = true;
        body.Children.Add(_scroll);
        body.Children.Add(_corner); // over the rows, level with the pinned ruler
        body.Children.Add(laneHost);
        body.Children.Add(_emptyState);

        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        Grid.SetRow(header, 0);
        Grid.SetRow(body, 1);
        layout.Children.Add(header);
        layout.Children.Add(body);
        Child = layout;

        ApplyModel(ModelBuilder.Build([], 0, null, hasProject: false));
    }

    // ---- what makes the panel re-read ----

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        PanelShortcuts.Register(_shortcuts);
        SyncManager.Instance.StateChangeApplied += OnStateChange;
        SessionManager.Instance.Updated += OnSessionUpdated;
        SessionManager.Instance.Ended += OnSessionChanged;
        SessionManager.Instance.Cancelled += OnSessionCancelled;
        TimelineContext.Instance.ActiveTimelineChanged += QueueRefresh;
        SparkyContext.ActiveProjectChanged += QueueRefresh;
        EffectControlsContext.Instance.Changed += OnCollapsedChanged;
        QueueRefresh();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        PanelShortcuts.Unregister(_shortcuts);
        ClearCurveTargets();
        SyncManager.Instance.StateChangeApplied -= OnStateChange;
        SessionManager.Instance.Updated -= OnSessionUpdated;
        SessionManager.Instance.Ended -= OnSessionChanged;
        SessionManager.Instance.Cancelled -= OnSessionCancelled;
        TimelineContext.Instance.ActiveTimelineChanged -= QueueRefresh;
        SparkyContext.ActiveProjectChanged -= QueueRefresh;
        EffectControlsContext.Instance.Changed -= OnCollapsedChanged;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        // Shown again (the tab was switched back): catch up with whatever changed meanwhile
        if (change.Property == IsVisibleProperty && !IsVisible)
            ClearCurveTargets(); // the tab was switched away

        if (change.Property == IsVisibleProperty && IsVisible && _dirtyWhileHidden)
            QueueRefresh();
    }

    private void OnStateChange(StateChange change)
    {
        // Selection changes arrive as updated clips (SelectType is part of a clip's fingerprint); so do effect edits, undo / redo,
        // paste and delete. A lock change arrives as an updated track.
        if (change.UpdatedClips.Count > 0 || change.AddedClips.Count > 0 || change.DeletedClips.Count > 0
            || change.UpdatedTracks.Count > 0 || change.AddedTimelines.Count > 0 || change.DeletedTimelines.Count > 0
            || change.UpdatedTimelines.Count > 0) // playhead moves: animated values and key markers follow it
            QueueRefresh();
    }

    /// <summary>
    /// A session was UPDATED (the mouse moved during a drag). This fires for every mouse event, up to ~1000 times a second, and every refresh rebuilds the whole panel model, re-reads every row and
    /// redraws the lane canvas: that was hundreds of MB of garbage per second while a clip was dragged in the viewer (the viewer drag is an EffectScrubSession too), i.e. the GC storm.
    /// The readout only needs to look live, so it is refreshed at most <see cref="ScrubRefreshMs"/> ms apart, and not at all while the panel is hidden. The Ended / Cancelled paths
    /// are NOT throttled: the final values always arrive at once.
    /// </summary>
    private void OnSessionUpdated(ISession session)
    {
        if (session is not (EffectScrubSession or MarqueeDragSession or TimelineScrubSession))
            return;
        if (!IsVisible || VisualRoot == null)
        {
            _dirtyWhileHidden = true; // nothing to show, nothing to allocate: it catches up when the tab is shown again
            return;
        }

        if (session is TimelineScrubSession scrubSession
            && _model is { Mode: PanelMode.Ready }
            && WithTargets() is { } targets
            && KeyAggregation.Reference(targets, scrubSession.NewFrame) is { } reference)
        {
            int t = scrubSession.NewFrame - reference.Start;
            int laneT = _followRampLength ? t : SpeedRamp.ResolvedBaseFrameAt(reference, t);
            _lanes.SetPlayhead(laneT);
        }

        double sinceMs = System.Diagnostics.Stopwatch.GetElapsedTime(_lastRefreshAt).TotalMilliseconds;
        if (sinceMs >= ScrubRefreshMs)
        {
            QueueRefresh();
            return;
        }
        if (_trailingRefreshQueued)
            return;
        _trailingRefreshQueued = true; // one refresh after the pause, so the last position of a fast move is shown too
        DispatcherTimer.RunOnce(_trailingRefresh ??= () =>
        {
            _trailingRefreshQueued = false;
            QueueRefresh();
        }, TimeSpan.FromMilliseconds(Math.Max(1.0, ScrubRefreshMs - sinceMs)));
    }

    private const double ScrubRefreshMs = 50.0; // 20 refreshes a second at most while a drag runs
    private long _lastRefreshAt;
    private bool _trailingRefreshQueued;
    private Action? _trailingRefresh;

    private void OnSessionChanged(ISession session)
    {
        // A marquee drag on the timeline: the panel follows the clips under the band live (see EffectCommands.GetTargets)
        if (session is EffectScrubSession or MarqueeDragSession or TimelineScrubSession)
            QueueRefresh();
    }

    private void OnSessionCancelled(ISession session)
    {
        if (session is MarqueeDragSession or TimelineScrubSession)
        {
            QueueRefresh(); // Esc: back to the committed selection / playhead
            return;
        }
        if (session is not EffectScrubSession)
            return;

        // Esc: the fields forget their drag and the numbers snap back to the model
        foreach (EffectSectionView section in _sections)
            section.AbortScrub();
        _group?.View.AbortScrub();
        QueueRefresh();
    }

    private void OnCollapsedChanged()
    {
        foreach (EffectSectionView section in _sections)
            section.ApplyCollapsed();
        _group?.View.ApplyCollapsed();
    }

    /// <summary>Coalesced: at most one rebuild per UI tick, however many changes arrive.</summary>
    private void QueueRefresh()
    {
        if (_refreshQueued)
            return;
        _refreshQueued = true;
        _queuedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        Dispatcher.UIThread.Post(_postedRefresh ??= RunPostedRefresh, DispatcherPriority.Render);
    }

    private Action? _postedRefresh;

    private void RunPostedRefresh()
    {
        _refreshQueued = false;
        using var selectLogRefresh = SelectLog.Begin("EffectControls.Refresh (posted)");
        Refresh();
    }

    // Timing probe (Effect Controls latency): how long the refresh waited in the UI queue, and where the time of the refresh itself went. Logged to the Sparky logger only when slow.
    private long _queuedAt;
    private long _phaseAt;
    private readonly StringBuilder _phases = new();

    private void Phase(string name)
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        _phases.Append(name).Append('=').Append(System.Diagnostics.Stopwatch.GetElapsedTime(_phaseAt, now).TotalMilliseconds.ToString("F0")).Append("ms ");
        _phaseAt = now;
    }

    private void Refresh()
    {
        if (!IsVisible || VisualRoot == null)
        {
            _dirtyWhileHidden = true;
            return;
        }
        _dirtyWhileHidden = false;

        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        _lastRefreshAt = start;
        double waited = _queuedAt == 0 ? 0 : System.Diagnostics.Stopwatch.GetElapsedTime(_queuedAt, start).TotalMilliseconds;
        _phases.Clear();
        _phaseAt = start;

        var scrub = SessionManager.Instance.Current as EffectScrubSession;
        bool hasProject = TimelineContext.Instance.ActiveTimeline != null;
        IReadOnlyList<Clip> targets = hasProject ? _commands.GetTargets() : [];
        PanelModel built = ModelBuilder.Build(targets, _commands.PlayheadFrame, scrub, hasProject, _followRampLength);
        Phase("model");
        ApplyModel(built);
        Phase("apply(total)");

        double total = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (total + waited > 40)
            SparkyLogger.Log($"queue wait {waited:F0}ms, refresh {total:F0}ms: {_phases}", "EffectControls timing", "Perf");
    }

    // ---- showing a model ----

    private Clip? FirstTarget()
    {
        IReadOnlyList<Clip> targets = _commands.GetTargets();
        return targets.Count > 0 ? targets[0] : null;
    }

    /// <summary>The selected clips, or null when there are none.</summary>
    /// <summary>Takes the group's keys out of what a lane reported: they are edited on the group, the rest on the clips.</summary>
    private static IReadOnlyList<KeyRef> SplitGroupKeys(IReadOnlyList<KeyRef> keys, out IReadOnlyList<KeyRef> groupKeys)
    {
        groupKeys = [.. keys.Where(k => k.Fx == SharedTransformSection.GroupRef)];
        return groupKeys.Count == 0 ? keys : [.. keys.Where(k => k.Fx != SharedTransformSection.GroupRef)];
    }

    private IReadOnlyList<Clip>? WithTargets()
    {
        IReadOnlyList<Clip> targets = _commands.GetTargets();
        return targets.Count > 0 ? targets : null;
    }

    /// <summary>Timeline frame of local time 0 on the reference clip (only the ruler's global-time display needs it).</summary>
    private int LaneStart => _model?.LaneStart ?? 0;

    /// <summary>
    /// Hands the lane canvas where each card and parameter row sits (measured from the real rows, so the lanes follow wrapping,
    /// collapsing and scrolling) and what keys the first target has. <paramref name="geometryChangeOnly"/>: called after layout
    /// passes, which are frequent, so it does nothing unless something moved.
    /// </summary>
    private void PushLanes(bool geometryChangeOnly)
    {
        _lanes.SetTime(
            TimelineContext.Instance.ActiveTimeline is { } tl ? (int)Math.Round(tl.FrameRate.ToFps()) : 30,
            LaneStart,
            _globalTime
        );
        if (_model is not { Mode: PanelMode.Ready } model || _sections.Count != model.Sections.Count)
        {
            _laneGeometry = string.Empty;
            _lanes.SetLayout([], [], 1, -1, true);
            return;
        }

        var cards = new List<LaneSection>(_sections.Count);
        var rows = new List<LaneRow>();
        var sig = new StringBuilder();

        // Where the lane content starts (the rows scroll, the ruler does not): the spacer's top in the canvas' coordinates is 0 or negative
        double rulerTop = _rulerSpacer.TranslatePoint(default, _lanes) is { } corner ? Math.Min(0, corner.Y) : 0;
        sig.Append(rulerTop.ToString("F1")).Append('#');

        // The group's section sits above the effects: its keys are already shifted to local time (see SharedTransformSection.BuildModel)
        if (_group is { } group && group.View.TranslatePoint(default, _lanes) is { } groupTop)
        {
            SectionModel gm = group.BuildModel(LaneStart);
            cards.Add(new LaneSection(groupTop.Y, group.View.Bounds.Height, EffectSectionView.HeaderHeight + 1, gm.Ref, gm.Def.Name));
            sig.Append(groupTop.Y.ToString("F1")).Append(',').Append(group.View.Bounds.Height.ToString("F1")).Append(';');
            AddLaneRows(group.View, gm, model.IsReadOnly, rows, sig);
        }

        for (int i = 0; i < _sections.Count; i++)
        {
            EffectSectionView view = _sections[i];
            SectionModel section = model.Sections[i];
            if (view.TranslatePoint(default, _lanes) is not { } top)
                continue;

            cards.Add(new LaneSection(top.Y, view.Bounds.Height, EffectSectionView.HeaderHeight + 1, section.Ref, section.Def.Name));
            sig.Append(top.Y.ToString("F1")).Append(',').Append(view.Bounds.Height.ToString("F1")).Append(';');

            AddLaneRows(view, section, model.IsReadOnly, rows, sig);
        }

        string geometry = sig.ToString();
        if (geometryChangeOnly && geometry == _laneGeometry)
            return;
        _laneGeometry = geometry;
        _lanes.SetLayout(cards, rows, model.LaneDuration, model.LanePlayhead, model.IsReadOnly, rulerTop);
    }

    /// <summary>The lane rows of one section: where each animatable parameter row sits (measured from the real row) and the keys it shows.</summary>
    private void AddLaneRows(EffectSectionView view, SectionModel section, bool readOnly, List<LaneRow> rows, StringBuilder sig)
    {
        foreach (IControlRow controlRow in view.ControlRows)
        {
            if (controlRow is not IKeyframableControlRow keyRow || controlRow is not Control ctrl || keyRow.RowModel is not { } rm)
                continue;
            if (!ctrl.IsEffectivelyVisible || !rm.Def.Animatable)
                continue;
            if (ctrl.TranslatePoint(default, _lanes) is not { } at)
                continue;

            bool dormant = rm.HasDormantKeys && !rm.Animated;
            bool editable = !readOnly && rm.IsEnabled && !dormant;
            ParamDef d = rm.Def;
            rows.Add(new LaneRow(
                section.Ref, d.Key, at.Y, ParamRowView.LineHeight, rm.Keys ?? [], rm.Animated, keyRow.IsInterpolable && d.IsInterpolable, editable, dormant, d.Label, section.Def.Name,
                0, 0, d.Kind, rm.Value, 0, 1, d.Min, d.Max, d.Decimals, d.Unit));
            sig.Append(at.Y.ToString("F1")).Append('|');
        }

        for (int j = 0; j < view.Rows.Count && j < section.Rows.Count; j++)
        {
            ParamRowView rowView = view.Rows[j];
            RowModel rm = section.Rows[j];
            if (!rowView.IsEffectivelyVisible || !rm.Def.Animatable)
                continue;
            if (rowView.TranslatePoint(default, _lanes) is not { } at)
                continue;

            bool dormant = rm.HasDormantKeys && !rm.Animated; // keyframing is off: the keys are shown dimmed and cannot be edited
            bool editable = !readOnly && rm.IsEnabled && !dormant;

            // An open value-graph track: where it sits (the strip under the row) and what the graph needs to scale itself
            double graphY = 0;
            double graphH = 0;
            if (rowView.IsGraphExpanded && rowView.GraphTrack.IsEffectivelyVisible && rowView.GraphTrack.TranslatePoint(default, _lanes) is { } gp)
            {
                graphY = gp.Y;
                graphH = rowView.GraphTrack.Bounds.Height;
            }

            ParamDef d = rm.Def;
            double softLow = d.SoftMax > d.SoftMin ? d.SoftMin : 0;
            double softHigh = d.SoftMax > d.SoftMin ? d.SoftMax : 1;
            rows.Add(new LaneRow(
                section.Ref, d.Key, at.Y, ParamRowView.LineHeight, rm.Keys ?? [], rm.Animated, d.IsInterpolable, editable, dormant, d.Label, section.Def.Name,
                graphY, graphH, d.Kind, rm.Value, softLow, softHigh, d.Min, d.Max, d.Decimals, d.Unit));
            sig.Append(at.Y.ToString("F1")).Append('|').Append(graphY.ToString("F1")).Append('/').Append(graphH.ToString("F1")).Append('|');
        }
    }

    private void ApplyModel(PanelModel model)
    {
        _model = model;
        bool noClips = model.Mode is PanelMode.NoProject or PanelMode.NothingSelected;
        IReadOnlyList<Clip> currentTargets = noClips ? [] : _commands.GetTargets();
        if (!SameTargetIds(_lastTargetIds, currentTargets))
        {
            _lastTargetIds = new int[currentTargets.Count];
            for (int i = 0; i < currentTargets.Count; i++)
                _lastTargetIds[i] = currentTargets[i].Id;
            ClearEffectSelection();
        }
        _title.Text = noClips ? "Effect Controls" : model.Title;
        _subtitle.Text = model.Mode == PanelMode.Ready ? model.Subtitle : null;
        _subtitle.IsVisible = !string.IsNullOrEmpty(_subtitle.Text);

        bool ready = model.Mode == PanelMode.Ready;
        _templateButton.IsVisible = ready && currentTargets.Any(ClipTemplates.CanUseTemplate);
        if (_templateButton.IsVisible)
            UpdateTemplateButton(currentTargets);
        _fxToggle.IsVisible = ready || model.Mode == PanelMode.Unsupported;
        _rampLengthToggle.IsVisible = ready;
        _curveToggle.IsVisible = ready;
        // The lane canvas is a native window: it paints over the empty state, so it must go. It is collapsed to zero width, NOT hidden:
        // hiding destroys the window, and the new one stayed blank until the panel was resized. Zero width keeps the window alive, and the
        // width coming back is the same path as a resize (the canvas renders itself on the size change).
        bool wasShown = !_laneHost.Width.Equals(0.0);
        _laneHost.Width = ready ? double.NaN : 0;
        _laneHost.IsHitTestVisible = ready;
        if (ready && !wasShown)
        {
            Dispatcher.UIThread.Post(
                () =>
                {
                    PushLanes(geometryChangeOnly: false);
                    _lanes.Invalidate();
                },
                DispatcherPriority.Loaded
            );
        }

        _updatingHeader = true;
        try
        {
            _fxToggle.IsEnabled = !model.IsReadOnly;
            _fxToggle.State = model.FxMaster;
        }
        finally
        {
            _updatingHeader = false;
        }

        if (!ready)
        {
            _scroll.IsVisible = false;
            _emptyState.IsVisible = true;
            (_emptyTitle.Text, _message.Text) = model.Mode switch
            {
                PanelMode.NoProject => ("No project open", "Open or create a project to edit effects."),
                PanelMode.NothingSelected => ("No clip selected", "Select a clip on the timeline to see and edit its effects."),
                _ => ("No effects", model.Subtitle ?? string.Empty),
            };
            SetHasEffects(false);
            UpdateTextCard();
            UpdateSharedTransformSection();
            PushLanes(geometryChangeOnly: false);
            ClearCurveTargets();
            return;
        }

        _emptyState.IsVisible = false;
        _scroll.IsVisible = true;

        Phase("header");
        string key = StructureKeyOf(model);
        if (key != _structureKey)
            Rebuild(model, key);
        SyncEffectSelectionVisuals();
        Phase("rebuild");

        bool anyModified = false;
        for (int i = 0; i < _sections.Count && i < model.Sections.Count; i++)
        {
            _sections[i].Update(model.Sections[i], model.IsReadOnly, model.LanePlayhead);
            anyModified |= model.Sections[i].IsModified;
        }
        Phase("update-rows");
        SetHasEffects(anyModified);
        UpdateTextCard();
        UpdateSharedTransformSection();
        Phase("text-card");
        PushLanes(geometryChangeOnly: false);
        Phase("push-lanes");
        RefreshCurveEditor();
        Phase("curve-editor");
    }

    private static string StructureKeyOf(PanelModel model)
    {
        var sb = new StringBuilder();
        foreach (SectionModel section in model.Sections)
            sb.Append(section.Def.Id).Append(';');
        return sb.ToString();
    }

    /// <summary>Only when the SET of sections changes (a different kind of clip): a value change just updates the fields, so scroll position and a field being typed in survive.</summary>
    private void Rebuild(PanelModel model, string key)
    {
        _structureKey = key;
        _activeParam = null; // the rows are new
        _hoverRow = null;
        _hoverControlRow = null;
        _sectionHost.Children.Clear();
        _group = null; // cleared with the rest: UpdateSharedTransformSection puts it back on top
        _textCard = null; // cleared with the rest: UpdateTextCard puts it back on top
        _textCardAsset = null;
        _textCardClip = null;
        _sections.Clear();
        _fieldOrder.Clear();

        foreach (SectionModel section in model.Sections)
        {
            var view = new EffectSectionView(section.Def, this, onHeaderSelect: OnSectionHeaderSelect, onHeaderContextMenu: OnSectionHeaderContextMenu);
            _sections.Add(view);
            _sectionHost.Children.Add(view);

            foreach (ParamRowView row in view.Rows)
            {
                foreach (ScrubNumberField field in row.Fields)
                {
                    ScrubNumberField captured = field;
                    field.TabRequested += backwards => MoveFocus(captured, backwards);
                    _fieldOrder.Add(field);
                }
            }
        }
    }

    /// <summary>
    /// Shows the Text card on top of the sections while a text clip is selected (the controls of its <see cref="SparkyEdit.AssetPanel.TextAsset"/>: text, font, size,
    /// colours ...). The text belongs to the asset, so every clip that plays the asset changes with it. The box shows the first text of the selection, and what is typed goes into every selected Text clip.
    /// </summary>
    private void UpdateTextCard()
    {
        SparkyEdit.AssetPanel.TextAsset? asset = null;
        Clip? textClip = null;
        if (_model is { Mode: PanelMode.Ready } && !_model.IsReadOnly)
        {
            foreach (Clip clip in _commands.GetTargets())
            {
                if (clip.Asset is SparkyEdit.AssetPanel.TextAsset text)
                {
                    asset = text;
                    textClip = clip;
                    break;
                }
            }
        }

        // The card is giving its clip its own copy of a shared text while the user types: it is the same card, keep it (rebuilding it would take the focus out of the box)
        if (asset != null && _textCard != null && _textCardForm != null
            && (_textCardForm.IsReplacingAsset || (ReferenceEquals(asset, _textCardForm.Asset) && ReferenceEquals(textClip, _textCardClip))))
        {
            _textCardAsset = asset;
            _textCardForm.Sync(); // the selection around the first text may have changed: the box shows "Mixed" or the one text they all say
            return;
        }

        if (ReferenceEquals(asset, _textCardAsset) && ReferenceEquals(textClip, _textCardClip) && (asset == null) == (_textCard == null))
        {
            _textCardForm?.Sync();
            return;
        }

        if (_textCard != null)
            _sectionHost.Children.Remove(_textCard);
        _textCard = null;
        _textCardForm = null;
        _textCardAsset = asset;
        _textCardClip = textClip;
        if (asset == null)
            return;

        var form = new SparkyEdit.AssetPanel.TextPropertiesPanel(asset, null, null, textClip, copy => _textCardAsset = copy, () => _commands.GetTargets()) { Margin = new Thickness(8, 8, 8, 8) };
        _textCardForm = form;
        var hint = new TextBlock
        {
            Text = "Double-click the text on the picture to type on it.",
            FontSize = 10,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeColors.Neutral[9],
            Margin = new Thickness(8, 8, 8, 0),
        };
        var header = new Border
        {
            Background = ThemeColors.Neutral[3],
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(0, 0, 0, 1),
            Height = EffectSectionView.HeaderHeight,
            Child = new TextBlock
            {
                Text = "Text",
                FontSize = 12,
                FontWeight = FontWeight.SemiBold,
                Foreground = ThemeColors.Neutral[14],
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 0, 0),
            },
        };
        var stack = new StackPanel();
        stack.Children.Add(header);
        stack.Children.Add(hint);
        stack.Children.Add(form);

        _textCard = new Border
        {
            Background = ThemeColors.Neutral[2],
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(8, 8, 8, 0),
            ClipToBounds = true,
            Child = stack,
        };
        _sectionHost.Children.Insert(0, _textCard);
    }

    /// <summary>The playhead as a frame of the timeline (a group's keys are measured in them).</summary>
    private int PlayheadFrame => (_model?.LaneStart ?? 0) + (_model?.LanePlayhead ?? 0);

    /// <summary>
    /// Shows the Shared transform section (the same rows as an effect) on top of the other sections while a selected clip has a <see cref="SparkyEdit.AssetPanel.SharedTransformAsset"/>: the group's position, rotation, scale and pivot, the same for every clip
    /// that has it. With several selected clips in different groups the card shows the first one's.
    /// </summary>
    private void UpdateSharedTransformSection()
    {
        SparkyEdit.AssetPanel.SharedTransformAsset? asset = null;
        if (_model is { Mode: PanelMode.Ready })
        {
            foreach (Clip clip in _commands.GetTargets())
            {
                if (clip.SharedTransform != null)
                {
                    asset = clip.SharedTransform;
                    break;
                }
            }
        }

        if (ReferenceEquals(asset, _group?.Asset))
        {
            _group?.View.Update(_group.BuildModel(LaneStart), readOnly: false);
            return;
        }

        if (_group != null)
            _sectionHost.Children.Remove(_group.View);
        _group = null;
        if (asset == null)
            return;

        _group = new SharedTransformSection(asset, () => PlayheadFrame, () => _commands.GetTargets(), (fx, key) => ((IParamEditor)this).SetActive(fx, key));
        _sectionHost.Children.Insert(0, _group.View);
        _group.View.Update(_group.BuildModel(LaneStart), readOnly: false);
    }

    private void SetHasEffects(bool value)
    {
        if (_hasEffects == value)
            return;
        _hasEffects = value;
        HasEffectsChanged?.Invoke(value);
    }

    /// <summary>Tab / Shift+Tab while typing: on to the next editable field (X -> Y -> Z -> next row).</summary>
    private void MoveFocus(ScrubNumberField from, bool backwards)
    {
        int index = _fieldOrder.IndexOf(from);
        if (index < 0)
            return;

        int step = backwards ? -1 : 1;
        for (int i = index + step; i >= 0 && i < _fieldOrder.Count; i += step)
        {
            if (_fieldOrder[i].IsReadOnly || !_fieldOrder[i].IsEffectivelyVisible)
                continue; // (a hidden row: the corner pin points the selected clips do not have)
            _fieldOrder[i].BeginEdit();
            return;
        }
    }

    // ---- edits: everything becomes a command ----

    void IParamEditor.Commit(EffectRef fx, string key, ParamValue value, Components mask) =>
        _commands.SetParam(_commands.GetTargets(), fx, key, value, mask);

    void IParamEditor.CommitMany(EffectRef fx, IReadOnlyList<(string Key, ParamValue Value, Components Mask)> values, string label) =>
        _commands.SetParams(_commands.GetTargets(), fx, values, label);

    void IParamEditor.BeginScrub(EffectRef fx, string key) => _commands.BeginScrub(_commands.GetTargets(), fx, key);

    void IParamEditor.Scrub(ParamValue value, Components mask) => _commands.UpdateScrub(value, mask);

    void IParamEditor.EndScrub(bool commit) => _commands.EndScrub(commit);

    bool IParamEditor.CanSpread(EffectRef fx) => ParamSpread.CanSpread(_commands.GetTargets(), fx);

    void IParamEditor.ScrubSpread(int component, double shared, double step, double? sizeGap) => _commands.UpdateScrubSpread(component, shared, step, sizeGap);

    void IParamEditor.ResetParam(EffectRef fx, string key) => _commands.ResetParam(_commands.GetTargets(), fx, key);

    void IParamEditor.ResetEffect(EffectRef fx) => _commands.ResetEffect(_commands.GetTargets(), fx);

    void IParamEditor.ClearKeyframes(EffectRef fx, string? key) => _commands.ClearKeyframes(_commands.GetTargets(), fx, key);

    void IParamEditor.SetAnimated(EffectRef fx, string key, bool animated) => _commands.SetAnimated(_commands.GetTargets(), fx, key, animated);

    void IParamEditor.ToggleKeyframe(EffectRef fx, string key) => _commands.ToggleKeyframe(_commands.GetTargets(), fx, key);

    void IParamEditor.GoToKeyframe(EffectRef fx, string key, bool forward) => _commands.GoToKeyframe(_commands.GetTargets(), fx, key, forward);

    void IEffectLaneActions.ZoomBy(double factor) => _lanes.ZoomBy(factor);

    void IEffectLaneActions.ZoomToFit() => _lanes.ZoomToFit();

    bool IEffectLaneActions.DeleteSelectedKeys() => _lanes.DeleteSelected();

    IReadOnlyList<KeyRef> IEffectLaneActions.GetSelectedKeys()
    {
        IReadOnlyList<KeyRef> selected = _lanes.GetSelectedKeys();
        if (!_followRampLength || selected.Count == 0 || WithTargets() is not { } targets)
            return selected;
        return UnprojectRampKeys(targets, selected);
    }

    void IEffectLaneActions.SelectKeys(IEnumerable<KeyRef> keys)
    {
        if (!_followRampLength || WithTargets() is not { } targets)
        {
            _lanes.SelectKeys(keys);
            return;
        }
        _lanes.SelectKeys(ProjectRampKeys(targets, keys));
    }

    IReadOnlyList<EffectRef> IEffectLaneActions.GetSelectedEffects() => GetOrderedSelectedEffects();

    void IEffectLaneActions.ClearSelectedEffects() => ClearEffectSelection();

    private static bool SameTargetIds(int[] previous, IReadOnlyList<Clip> current)
    {
        if (previous.Length != current.Count)
            return false;
        for (int i = 0; i < current.Count; i++)
        {
            if (previous[i] != current[i].Id)
                return false;
        }
        return true;
    }

    private IReadOnlyList<EffectRef> GetOrderedSelectedEffects()
    {
        if (_selectedEffects.Count == 0)
            return [];
        var ordered = new List<EffectRef>(_selectedEffects.Count);
        for (int i = 0; i < _sections.Count; i++)
        {
            EffectRef fx = _sections[i].EffectRef;
            if (_selectedEffects.Contains(fx))
                ordered.Add(fx);
        }
        return ordered;
    }

    private void ClearEffectSelection()
    {
        if (_selectedEffects.Count == 0 && _selectionAnchor == null)
            return;
        _selectedEffects.Clear();
        _selectionAnchor = null;
        for (int i = 0; i < _sections.Count; i++)
            _sections[i].IsSelected = false;
    }

    private void SyncEffectSelectionVisuals()
    {
        if (_selectedEffects.Count > 0)
        {
            var present = new HashSet<EffectRef>(_sections.Count);
            for (int i = 0; i < _sections.Count; i++)
                present.Add(_sections[i].EffectRef);
            _selectedEffects.RemoveWhere(fx => !present.Contains(fx));
            if (_selectionAnchor is { } anchor && !present.Contains(anchor))
                _selectionAnchor = null;
        }
        for (int i = 0; i < _sections.Count; i++)
            _sections[i].IsSelected = _selectedEffects.Contains(_sections[i].EffectRef);
    }

    private void OnSectionHeaderSelect(EffectRef fx, KeyModifiers mods)
    {
        _lanes.SelectKeys([]);

        if (mods.HasFlag(KeyModifiers.Shift) && _selectionAnchor is { } anchor)
        {
            int a = _sections.FindIndex(s => s.EffectRef == anchor);
            int b = _sections.FindIndex(s => s.EffectRef == fx);
            if (a >= 0 && b >= 0)
            {
                if (!mods.HasFlag(KeyModifiers.Control))
                    _selectedEffects.Clear();
                int start = Math.Min(a, b);
                int end = Math.Max(a, b);
                for (int i = start; i <= end; i++)
                    _selectedEffects.Add(_sections[i].EffectRef);
                SyncEffectSelectionVisuals();
                return;
            }
        }

        if (!_selectedEffects.Add(fx))
            _selectedEffects.Remove(fx);
        _selectionAnchor = fx;
        SyncEffectSelectionVisuals();
    }

    private void OnHostPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var props = e.GetCurrentPoint(_sectionHost).Properties;
        if (props.IsRightButtonPressed && EffectShortcutManager.HasCopiedEffects)
        {
            bool readOnly = _model?.IsReadOnly ?? true;
            int copiedCount = EffectShortcutManager.CopiedEffectCount;
            TopLevel? top = TopLevel.GetTopLevel(this);
            Point windowPos = top != null ? e.GetPosition(top) : e.GetPosition(_sectionHost);
            var items = new List<ContextMenuOption>
            {
                new()
                {
                    Text = copiedCount > 1 ? $"Paste effects ({copiedCount})" : "Paste effect",
                    IsEnabled = !readOnly && WithTargets() != null,
                    Shortcut = global::SparkyEdit.Features.ShortcutRegistry.Effects.HintFor(EffectShortcutAction.PasteKeyframes),
                    OnSelected = () =>
                    {
                        if (WithTargets() is { } targets)
                            _shortcuts.PasteEffects(targets);
                    },
                },
            };
            ContextMenuPortal.Instance.Show(new UIPoint(windowPos.X, windowPos.Y), items);
            e.Handled = true;
            return;
        }

        if (props.IsLeftButtonPressed && !e.KeyModifiers.HasFlag(KeyModifiers.Control) && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            ClearEffectSelection();
    }

    private void OnSectionHeaderContextMenu(EffectRef fx, Point windowPos)
    {
        IReadOnlyList<Clip>? targets = WithTargets();
        if (targets == null)
            return;

        bool readOnly = _model?.IsReadOnly ?? true;
        IReadOnlyList<EffectRef> targetsFx = _selectedEffects.Contains(fx) ? GetOrderedSelectedEffects() : [fx];
        int count = targetsFx.Count;
        int copiedCount = EffectShortcutManager.CopiedEffectCount;
        bool allApplied = targetsFx.All(r => EffectRegistry.Find(r.DefId)?.IsApplied == true);

        var items = new List<ContextMenuOption>
        {
            new()
            {
                Text = count > 1 ? $"Copy effects ({count})" : "Copy effect",
                IsEnabled = true,
                Shortcut = global::SparkyEdit.Features.ShortcutRegistry.Effects.HintFor(EffectShortcutAction.CopyKeyframes),
                OnSelected = () => _shortcuts.CopyEffects(targets, targetsFx, cut: false),
            },
            new()
            {
                Text = count > 1 ? $"Cut effects ({count})" : "Cut effect",
                IsEnabled = !readOnly,
                Shortcut = global::SparkyEdit.Features.ShortcutRegistry.Effects.HintFor(EffectShortcutAction.CutKeyframes),
                OnSelected = () => _shortcuts.CopyEffects(targets, targetsFx, cut: true),
            },
            new()
            {
                Text = copiedCount > 1 ? $"Paste effects ({copiedCount})" : "Paste effect",
                IsEnabled = !readOnly && EffectShortcutManager.HasCopiedEffects,
                Shortcut = global::SparkyEdit.Features.ShortcutRegistry.Effects.HintFor(EffectShortcutAction.PasteKeyframes),
                OnSelected = () => _shortcuts.PasteEffects(targets),
            },
        };

        if (count == 1 || allApplied)
            items.Add(ContextMenuOption.Separator);

        if (count == 1)
        {
            string name = EffectRegistry.Find(targetsFx[0].DefId)?.Name ?? targetsFx[0].DefId;
            items.Add(new ContextMenuOption
            {
                Text = "Reset " + name,
                IsEnabled = !readOnly,
                Shortcut = global::SparkyEdit.Features.ShortcutRegistry.Effects.HintFor(EffectShortcutAction.ResetEffect),
                OnSelected = () => _commands.ResetEffect(targets, targetsFx[0]),
            });
        }

        if (allApplied)
        {
            items.Add(new ContextMenuOption
            {
                Text = count > 1 ? $"Remove effects ({count})" : "Remove effect",
                Icon = MenuIcon.Trash,
                IsDestructive = true,
                IsEnabled = !readOnly,
                Shortcut = global::SparkyEdit.Features.ShortcutRegistry.Effects.HintFor(EffectShortcutAction.DeleteKeyframes),
                OnSelected = () =>
                {
                    _commands.DeleteEffects(targets, targetsFx);
                    ClearEffectSelection();
                },
            });
        }

        ContextMenuPortal.Instance.Show(new UIPoint(windowPos.X, windowPos.Y), items);
    }

    private static bool SplitRampKeys(IReadOnlyList<KeyRef> keys, out List<KeyRef> rampKeys, out List<KeyRef> otherKeys)
    {
        rampKeys = [];
        otherKeys = [];
        for (int i = 0; i < keys.Count; i++)
        {
            if (string.Equals(keys[i].Fx.DefId, SpeedRamp.DefId, StringComparison.Ordinal))
                rampKeys.Add(keys[i]);
            else
                otherKeys.Add(keys[i]);
        }
        return rampKeys.Count > 0;
    }

    private KeyRef UnprojectRampKey(IReadOnlyList<Clip> targets, KeyRef k)
    {
        if (!_followRampLength || !string.Equals(k.Fx.DefId, SpeedRamp.DefId, StringComparison.Ordinal))
            return k;
        Clip? r = KeyAggregation.Reference(targets, _commands.PlayheadFrame);
        if (r == null || !SpeedRamp.TryGetActive(r, out _))
            return k;

        int bestFrame = (int)Math.Round(SpeedRamp.TimelineToBaseFrame(r, k.Frame));
        int bestDist = int.MaxValue;
        foreach (Keyframe stored in ClipEffects.KeysOf(r.Effects, k.Fx, k.Key))
        {
            int projected = (int)Math.Round(SpeedRamp.BaseToTimelineFrame(r, stored.Frame));
            int dist = Math.Abs(projected - k.Frame);
            if (dist < bestDist)
            {
                bestDist = dist;
                bestFrame = stored.Frame;
                if (dist == 0)
                    break;
            }
        }
        return k with { Frame = bestFrame };
    }

    private IReadOnlyList<KeyRef> UnprojectRampKeys(IReadOnlyList<Clip> targets, IReadOnlyList<KeyRef> keys)
    {
        if (!_followRampLength || keys.Count == 0)
            return keys;
        var mapped = new KeyRef[keys.Count];
        for (int i = 0; i < keys.Count; i++)
            mapped[i] = UnprojectRampKey(targets, keys[i]);
        return mapped;
    }

    private IEnumerable<KeyRef> ProjectRampKeys(IReadOnlyList<Clip> targets, IEnumerable<KeyRef> keys)
    {
        Clip? r = KeyAggregation.Reference(targets, _commands.PlayheadFrame);
        if (r == null || !SpeedRamp.TryGetActive(r, out _))
            return keys;
        var list = new List<KeyRef>();
        foreach (KeyRef k in keys)
        {
            if (string.Equals(k.Fx.DefId, SpeedRamp.DefId, StringComparison.Ordinal))
                list.Add(k with { Frame = (int)Math.Round(SpeedRamp.BaseToTimelineFrame(r, k.Frame)) });
            else
                list.Add(k);
        }
        return list;
    }

    private int UnprojectRampDelta(IReadOnlyList<Clip> targets, KeyRef displayedKey, int displayedDelta)
    {
        if (displayedDelta == 0)
            return 0;
        Clip? r = KeyAggregation.Reference(targets, _commands.PlayheadFrame);
        if (r == null || !SpeedRamp.TryGetActive(r, out _))
            return displayedDelta;
        int baseStart = UnprojectRampKey(targets, displayedKey).Frame;
        int baseEnd = (int)Math.Round(SpeedRamp.TimelineToBaseFrame(r, displayedKey.Frame + displayedDelta));
        return baseEnd - baseStart;
    }

    // The card owns the keyboard only while it has focus; a click on the lanes hands it back (the card stays open, the panel's keys work again)
    bool IEffectLaneActions.IsCurveEditorOpen => _curveOpen && _curveEditor.IsKeyboardFocusWithin;

    // ---- speed curve editor ----

    /// <summary>The segment that starts at <paramref name="key"/> in the model: its two keys and what to call it. false = it is gone (moved, deleted, undone) or cannot be shaped.</summary>
    private bool TryFindSegment(KeyRef key, out Keyframe first, out Keyframe next, out string effectName, out string label)
    {
        first = default;
        next = default;
        effectName = string.Empty;
        label = string.Empty;
        if (_model is not { Mode: PanelMode.Ready, IsReadOnly: false } model)
            return false;

        foreach (SectionModel section in model.Sections)
        {
            if (section.Ref != key.Fx)
                continue;
            IEnumerable<RowModel> allRows = section.ControlRows != null ? section.ControlRows.Concat(section.Rows) : section.Rows;
            foreach (RowModel row in allRows)
            {
                if (row.Def.Key != key.Key)
                    continue;
                if (!row.Animated || !row.Def.IsInterpolable || !row.IsEnabled || row.Keys is not { } keys)
                    return false;
                for (int i = 0; i + 1 < keys.Count; i++)
                {
                    if (keys[i].Frame != key.Frame)
                        continue;
                    first = keys[i];
                    next = keys[i + 1];
                    effectName = section.Def.Name;
                    label = row.Def.Label;
                    return true;
                }
                return false;
            }
        }
        return false;
    }

    private Border BuildTemplateButton()
    {
        _templateText = new TextBlock
        {
            Text = "Template: None",
            FontSize = 10,
            Foreground = ThemeColors.Neutral[11],
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 150,
        };
        var btn = new Border
        {
            Height = 22,
            Background = ThemeColors.Neutral[3],
            BorderBrush = ThemeColors.Neutral[5],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 0),
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = _templateText,
        };
        ToolTip.SetTip(btn, "Inherit effects live from a Template clip on this timeline");

        btn.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(btn).Properties.IsLeftButtonPressed)
                ShowTemplateMenu(btn);
            e.Handled = true;
        };
        return btn;
    }

    private void UpdateTemplateButton(IReadOnlyList<Clip> targets)
    {
        bool anyCanUse = false;
        bool hasNull = false;
        int? singleId = null;
        bool mixed = false;
        for (int i = 0; i < targets.Count; i++)
        {
            Clip c = targets[i];
            if (!ClipTemplates.CanUseTemplate(c))
                continue;
            anyCanUse = true;
            if (c.TemplateClipId is int tid)
            {
                if (singleId == null)
                    singleId = tid;
                else if (singleId != tid)
                    mixed = true;
            }
            else
            {
                hasNull = true;
            }
        }
        if (!anyCanUse)
        {
            _templateText.Text = "Template: None";
            _templateButton.Background = ThemeColors.Neutral[3];
            _templateButton.BorderBrush = ThemeColors.Neutral[5];
            _templateText.Foreground = ThemeColors.Neutral[10];
            return;
        }
        if (singleId != null && hasNull)
            mixed = true;

        bool active = mixed || singleId != null;
        if (mixed)
        {
            _templateText.Text = "Template: Mixed \u25BE";
        }
        else if (singleId is int id)
        {
            Clip? tpl = ClipTemplates.ResolveById(TimelineContext.Instance.ActiveTimeline, id);
            string name = tpl?.Asset?.Name ?? $"#{id} (missing)";
            _templateText.Text = $"Template: {name} \u25BE";
        }
        else
        {
            _templateText.Text = "Template: None \u25BE";
        }

        _templateButton.Background = active ? new SolidColorBrush(ThemeColors.Primary[8].Color, 0.2) : ThemeColors.Neutral[3];
        _templateButton.BorderBrush = active ? ThemeColors.Primary[8] : ThemeColors.Neutral[5];
        _templateText.Foreground = active ? ThemeColors.Primary[8] : ThemeColors.Neutral[10];
    }

    private void ShowTemplateMenu(Control anchor)
    {
        IReadOnlyList<Clip>? targets = WithTargets();
        if (targets == null)
            return;
        bool readOnly = _model?.IsReadOnly ?? true;
        Timeline? tl = TimelineContext.Instance.ActiveTimeline;
        IReadOnlyList<Clip> templates = ClipTemplates.DistinctIn(tl);

        int? commonId = null;
        bool hasAny = false;
        bool mixed = false;
        foreach (Clip c in targets)
        {
            if (!ClipTemplates.CanUseTemplate(c))
                continue;
            if (!hasAny)
            {
                commonId = c.TemplateClipId;
                hasAny = true;
            }
            else if (commonId != c.TemplateClipId)
            {
                mixed = true;
                break;
            }
        }

        var items = new List<ContextMenuOption>
        {
            new()
            {
                Text = "None",
                IsEnabled = !readOnly,
                OnSelected = () => _commands.SetTemplate(targets, null),
            },
            ContextMenuOption.Separator,
        };

        if (templates.Count == 0)
        {
            items.Add(new ContextMenuOption
            {
                Text = "No template clips on timeline (add in Assets)",
                IsEnabled = false,
                OnSelected = static () => { },
            });
        }
        else
        {
            for (int i = 0; i < templates.Count; i++)
            {
                Clip tpl = templates[i];
                int capturedId = tpl.Id;
                string label = tpl.Asset?.Name ?? $"Template #{capturedId}";
                bool isCurrent = !mixed && (commonId == capturedId
                    || (commonId is int cid && tpl.Asset != null && ReferenceEquals(ClipTemplates.ResolveById(tl, cid)?.Asset, tpl.Asset)));
                items.Add(new ContextMenuOption
                {
                    Text = isCurrent ? $"\u2713 {label}" : label,
                    IsEnabled = !readOnly,
                    OnSelected = () => _commands.SetTemplate(targets, capturedId),
                });
            }
        }

        if (!mixed && commonId is int jumpId && templates.Any(t => t.Id == jumpId))
        {
            items.Add(ContextMenuOption.Separator);
            items.Add(new ContextMenuOption
            {
                Text = "Select Template Clip",
                OnSelected = () => _commands.SelectTemplateClip(jumpId),
            });
        }

        TopLevel? top = TopLevel.GetTopLevel(anchor);
        Point pos = anchor.TranslatePoint(new Point(0, anchor.Bounds.Height + 2), top ?? anchor) ?? new Point(0, 0);
        ContextMenuPortal.Instance.Show(new UIPoint(pos.X, pos.Y), items);
    }

    private Border BuildSavePresetButton()
    {
        var label = new TextBlock
        {
            Text = "Save Preset",
            FontSize = 10,
            Foreground = ThemeColors.Neutral[11],
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        var btn = new Border
        {
            Height = 22,
            Background = ThemeColors.Neutral[3],
            BorderBrush = ThemeColors.Neutral[5],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 0),
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = label,
        };
        ToolTip.SetTip(btn, "Save this clip's applied effects and keyframes as a reusable preset in Effects > Presets");

        var flyoutBox = new TextBox { Width = 190, Watermark = "Preset name…", FontSize = 11 };
        var okBtn = new Button { Content = "Save", FontSize = 11, Padding = new Thickness(10, 3) };
        var flyout = new Flyout
        {
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children = { flyoutBox, okBtn },
            },
        };

        void DoSave()
        {
            var targets = _commands.GetTargets();
            if (targets.Count == 0)
            {
                flyout.Hide();
                return;
            }
            string name = string.IsNullOrWhiteSpace(flyoutBox.Text) ? "Custom Preset" : flyoutBox.Text.Trim();
            string? saved = SparkyEdit.EffectsPanel.EffectPresetLibrary.SaveFromClip(targets[0], name);
            flyout.Hide();
            if (saved != null)
            {
                label.Text = "Saved!";
                var timer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
                timer.Tick += (_, _) => { label.Text = "Save Preset"; timer.Stop(); };
                timer.Start();
            }
        }

        okBtn.Click += (_, _) => DoSave();
        flyoutBox.KeyDown += (_, ke) =>
        {
            if (ke.Key == Key.Enter)
            {
                DoSave();
                ke.Handled = true;
            }
        };

        btn.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(btn).Properties.IsLeftButtonPressed)
            {
                var targets = _commands.GetTargets();
                if (targets.Count > 0)
                {
                    flyoutBox.Text = (targets[0].Asset?.Name ?? "Clip") + " Preset";
                    flyout.ShowAt(btn);
                    flyoutBox.Focus();
                    flyoutBox.SelectAll();
                }
            }
            e.Handled = true;
        };
        return btn;
    }

    private Border BuildRampLengthToggle()
    {
        _rampLengthText = new TextBlock
        {
            Text = "Sync",
            FontSize = 10,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        var toggle = new Border
        {
            Height = 22,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 0),
            Margin = new Thickness(0, 0, 6, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = _rampLengthText,
        };
        ToolTip.SetTip(toggle, "Effect Controls timeline length: Off = keep original clip length during Speed Ramp, On = match speed-ramped timeline length");
        toggle.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(toggle).Properties.IsLeftButtonPressed)
            {
                _followRampLength = !_followRampLength;
                EffectControlsContext.Instance.FollowRampLength = _followRampLength;
                UpdateRampLengthToggle(toggle);
                Refresh();
            }
            e.Handled = true;
        };
        UpdateRampLengthToggle(toggle);
        return toggle;
    }

    private void UpdateRampLengthToggle(Border box)
    {
        bool on = _followRampLength;
        box.Background = on ? new SolidColorBrush(ThemeColors.Primary[8].Color, 0.2) : ThemeColors.Neutral[3];
        box.BorderBrush = on ? ThemeColors.Primary[8] : ThemeColors.Neutral[5];
        _rampLengthText.Foreground = on ? ThemeColors.Primary[8] : ThemeColors.Neutral[10];
    }

    private Border BuildCurveToggle()
    {
        var toggle = new Border
        {
            Width = 24,
            Height = 24,
            CornerRadius = new CornerRadius(4),
            Margin = new Thickness(0, 0, 8, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = _curveToggleIcon,
        };
        ToolTip.SetTip(toggle, "Speed curve");
        toggle.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(toggle).Properties.IsLeftButtonPressed)
                ToggleCurvePanel();
            e.Handled = true;
        };
        ApplyCurveOpenState(toggle);
        return toggle;
    }

    private void ApplyCurveOpenState(Border? toggle = null)
    {
        toggle ??= _curveToggle;
        _curveEditor.IsVisible = _curveOpen;
        toggle.Background = _curveOpen ? new SolidColorBrush(ThemeColors.Primary[8].Color, 0.2) : Brushes.Transparent;
        _curveToggleIcon.Brush = _curveOpen ? ThemeColors.Primary[8] : ThemeColors.Neutral[11];
        _curveToggleIcon.InvalidateVisual();
    }

    private void ToggleCurvePanel()
    {
        _curveOpen = !_curveOpen;
        ApplyCurveOpenState();
        if (_curveOpen)
            RetargetCurveEditor();
        else
            ClearCurveTargets();
    }

    /// <summary>Double-click on a key / the context menu: shows the panel on these segments.</summary>
    private void OpenCurveEditor(IReadOnlyList<KeyRef> keys, Point laneAt)
    {
        if (FirstTarget() == null)
            return;

        var valid = new List<KeyRef>(keys.Count);
        foreach (KeyRef k in keys)
        {
            if (TryFindSegment(k, out _, out _, out _, out _))
                valid.Add(k);
        }
        if (valid.Count == 0)
            return;

        _curveOpen = true;
        ApplyCurveOpenState();
        SetCurveTargets(valid);
        SparkyContext.FocusedPanel = AppPanel.Effects;
    }

    /// <summary>The panel follows the selection: the segments that start at the selected keys.</summary>
    private void RetargetCurveEditor()
    {
        if (!_curveOpen)
            return;

        var valid = new List<KeyRef>();
        if (FirstTarget() != null)
        {
            foreach (KeyRef k in _lanes.GetSelectedKeys())
            {
                if (TryFindSegment(k, out _, out _, out _, out _))
                    valid.Add(k);
            }
        }
        SetCurveTargets(valid);
    }

    private void SetCurveTargets(List<KeyRef> valid)
    {
        _curveKeys = valid;
        _curveClip = valid.Count > 0 ? FirstTarget() : null;
        _lanes.SetEditedSegments(valid.Count > 0 ? valid : null);
        if (valid.Count == 0)
        {
            _curveEditor.ShowEmpty();
            return;
        }

        TryFindSegment(valid[0], out Keyframe a, out Keyframe b, out _, out _);
        _curveEditor.Present(a.Curve, PlayheadU(a, b), CurvesDiffer(valid));
    }

    /// <summary>True when the segments do not all have the same speed curve (the card then says "Mixed").</summary>
    private bool CurvesDiffer(IReadOnlyList<KeyRef> keys)
    {
        if (keys.Count < 2)
            return false;
        if (!TryFindSegment(keys[0], out Keyframe first, out _, out _, out _))
            return false;
        for (int i = 1; i < keys.Count; i++)
        {
            if (TryFindSegment(keys[i], out Keyframe other, out _, out _, out _) && !Equals(other.Curve, first.Curve))
                return true;
        }
        return false;
    }

    private double? PlayheadU(Keyframe a, Keyframe b)
    {
        if (_model == null || b.Frame <= a.Frame)
            return null;
        double u = (_model.LanePlayhead - a.Frame) / (double)(b.Frame - a.Frame);
        return u is >= 0 and <= 1 ? u : null;
    }

    /// <summary>Nothing is edited any more (the panel stays toggled on, dimmed).</summary>
    private void ClearCurveTargets()
    {
        if (_curveKeys.Count == 0 && _curveClip == null)
            return;

        bool hadFocus = _curveEditor.IsKeyboardFocusWithin;
        _curveKeys = [];
        _curveClip = null;
        _lanes.SetEditedSegments(null);
        _curveEditor.ShowEmpty();
        if (hadFocus)
            _lanes.Focus(); // the keyboard goes back to the lanes (the panel's shortcuts work again)
    }

    /// <summary>The model changed (an edit came back, undo / redo, the playhead moved): the panel follows it, or falls back to the selection when its segment is gone.</summary>
    private void RefreshCurveEditor()
    {
        if (!_curveOpen)
            return;
        if (!ReferenceEquals(FirstTarget(), _curveClip))
        {
            RetargetCurveEditor(); // another clip is selected
            return;
        }

        var still = new List<KeyRef>(_curveKeys.Count);
        foreach (KeyRef k in _curveKeys)
        {
            if (TryFindSegment(k, out _, out _, out _, out _))
                still.Add(k);
        }
        if (still.Count == 0)
        {
            RetargetCurveEditor();
            return;
        }

        _curveKeys = still;
        _lanes.SetEditedSegments(still);
        TryFindSegment(still[0], out Keyframe a, out Keyframe b, out _, out _);
        _curveEditor.Update(a.Curve, PlayheadU(a, b), CurvesDiffer(still));
    }

    void IParamEditor.SetActive(EffectRef fx, string key)
    {
        // The keyboard shortcuts (K, J / L ...) act on the clips' effects, which a group's rows are not: a group row is only highlighted
        _activeParam = fx == SharedTransformSection.GroupRef ? null : (fx, key);
        foreach (EffectSectionView section in _sections)
            section.SetActiveParam(fx, key);
        _group?.View.SetActiveParam(fx, key);
        _lanes.SetActiveRow(fx, key);
    }

    /// <summary>Faint "sliders" glyph for the empty state.</summary>
    private static Control BuildEmptyIcon()
    {
        IBrush line = ThemeColors.Neutral[6];
        IBrush knob = ThemeColors.Neutral[8];
        var canvas = new Canvas { Width = 40, Height = 40, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 6) };
        double[] ys = [10, 20, 30];
        double[] xs = [26, 13, 22];
        for (int i = 0; i < ys.Length; i++)
        {
            canvas.Children.Add(new Avalonia.Controls.Shapes.Line { StartPoint = new Point(5, ys[i]), EndPoint = new Point(35, ys[i]), Stroke = line, StrokeThickness = 2, StrokeLineCap = PenLineCap.Round });
            var dot = new Avalonia.Controls.Shapes.Ellipse { Width = 8, Height = 8, Fill = knob };
            Canvas.SetLeft(dot, xs[i] - 4);
            Canvas.SetTop(dot, ys[i] - 4);
            canvas.Children.Add(dot);
        }
        return canvas;
    }

    // ---- ruler time toggle ----

    private bool _globalTime; // UI state only: the ruler shows timeline time (true) or time inside the clip (false)
    private TextBlock _timeModeText = null!;

    /// <summary>Top-left cell, level with the ruler: the "Parameters" caption and the Local / Global switch for the ruler's time.</summary>
    private Control BuildCorner()
    {
        _timeModeText = new TextBlock { FontSize = 10, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        var toggle = new Border
        {
            Background = ThemeColors.Neutral[3],
            BorderBrush = ThemeColors.Neutral[5],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(8, 1),
            Margin = new Thickness(0, 2, 8, 2),
            Cursor = new Cursor(StandardCursorType.Hand),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _timeModeText,
        };
        toggle.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(toggle).Properties.IsLeftButtonPressed)
                return;
            _globalTime = !_globalTime;
            UpdateTimeToggle();
            PushLanes(geometryChangeOnly: false);
            e.Handled = true;
        };
        ToolTip.SetTip(toggle, "Ruler time: Local = time inside the clip (0 at its first frame), Global = time on the timeline");
        UpdateTimeToggle();

        _magnetText = new TextBlock { Text = "Magnet", FontSize = 10, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        var magnet = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(8, 1),
            Margin = new Thickness(0, 2, 6, 2),
            Cursor = new Cursor(StandardCursorType.Hand),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _magnetText,
        };
        magnet.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(magnet).Properties.IsLeftButtonPressed)
                return;
            _lanes.MagnetEnabled = !_lanes.MagnetEnabled;
            UpdateMagnetToggle(magnet);
            e.Handled = true;
        };
        ToolTip.SetTip(magnet, "Magnet: dragged keyframes and the playhead snap to the playhead, other keyframes and the clip's ends. Hold Ctrl to ignore it.");
        UpdateMagnetToggle(magnet);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        buttons.Children.Add(magnet);
        buttons.Children.Add(toggle);

        var grid = new Grid();
        grid.Children.Add(new TextBlock
        {
            Text = "Parameters",
            FontSize = 10,
            Foreground = ThemeColors.Neutral[9],
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0),
        });
        grid.Children.Add(buttons);
        return grid;
    }

    private TextBlock _magnetText = null!;

    private void UpdateMagnetToggle(Border box)
    {
        bool on = _lanes.MagnetEnabled;
        box.Background = on ? new SolidColorBrush(ThemeColors.Primary[8].Color, 0.2) : ThemeColors.Neutral[3];
        box.BorderBrush = on ? ThemeColors.Primary[8] : ThemeColors.Neutral[5];
        _magnetText.Foreground = on ? ThemeColors.Primary[8] : ThemeColors.Neutral[10];
    }

    private void UpdateTimeToggle()
    {
        _timeModeText.Text = _globalTime ? "Global" : "Local";
        _timeModeText.Foreground = _globalTime ? ThemeColors.Primary[8] : ThemeColors.Neutral[10];
    }

    // ---- row hover ----

    /// <summary>
    /// The hovered row is the one whose band (its own height plus its 1 px margin, so there is no dead gap between two rows) holds the
    /// pointer's Y. Done here, from the position, instead of from each row's PointerEntered / Exited: a Grid only receives those over
    /// its children, so the empty parts of a row and the gaps between rows used to keep the highlight on the previous row.
    /// </summary>
    private void OnHostPointerMoved(object? sender, PointerEventArgs e)
    {
        // A drag (a field being scrubbed, a button held) keeps the pointer captured: the row it started on stays the active one
        if (e.Pointer.Captured != null)
            return;

        _pointerInHost = true;
        _lastViewportPointer = e.GetPosition(_scroll);
        (ParamRowView? row, IKeyframableControlRow? controlRow) = RowAtHostY(e.GetPosition(_sectionHost).Y);
        SetHoverRow(row, controlRow, activate: true);
    }

    private void RefreshHover()
    {
        if (!_pointerInHost || SessionManager.Instance.Current is EffectScrubSession)
            return;
        if (_scroll.TranslatePoint(_lastViewportPointer, _sectionHost) is not { } inHost)
            return;
        (ParamRowView? row, IKeyframableControlRow? controlRow) = RowAtHostY(inHost.Y);
        SetHoverRow(row, controlRow, activate: true);
    }

    private (ParamRowView? Row, IKeyframableControlRow? ControlRow) RowAtHostY(double y)
    {
        foreach (EffectSectionView section in _group == null ? _sections : new List<EffectSectionView>(_sections.Count + 1) { _group.View }.Concat(_sections))
        {
            if (!section.IsEffectivelyVisible)
                continue;
            foreach (IControlRow control in section.ControlRows)
            {
                if (control is IKeyframableControlRow keyRow && control is Control ctrl && ctrl.IsEffectivelyVisible && ctrl.TranslatePoint(default, _sectionHost) is { } ctop
                    && y >= ctop.Y - 1 && y <= ctop.Y + ctrl.Bounds.Height + 1)
                    return (null, keyRow);
            }
            foreach (ParamRowView row in section.Rows)
            {
                if (!row.IsEffectivelyVisible || row.TranslatePoint(default, _sectionHost) is not { } top)
                    continue;
                if (y >= top.Y - 1 && y <= top.Y + row.Bounds.Height + 1)
                    return (row, null);
            }
        }
        return (null, null);
    }

    private void SetHoverRow(ParamRowView? row, bool activate) => SetHoverRow(row, null, activate);

    private void SetHoverRow(ParamRowView? row, IKeyframableControlRow? controlRow, bool activate)
    {
        if (!ReferenceEquals(row, _hoverRow))
        {
            if (_hoverRow != null)
                _hoverRow.IsHovered = false;
            _hoverRow = row;
            if (row != null)
                row.IsHovered = true;
        }
        if (!ReferenceEquals(controlRow, _hoverControlRow))
        {
            if (_hoverControlRow != null)
                _hoverControlRow.IsHovered = false;
            _hoverControlRow = controlRow;
            if (controlRow != null)
                controlRow.IsHovered = true;
        }

        if (row != null && activate && (_activeParam is not { } a || a.Fx != row.Fx || a.Key != row.Def.Key))
            ((IParamEditor)this).SetActive(row.Fx, row.Def.Key);
        else if (controlRow != null && activate && (_activeParam is not { } b || b.Fx != controlRow.Fx || b.Key != controlRow.AnchorKey))
            ((IParamEditor)this).SetActive(controlRow.Fx, controlRow.AnchorKey);
    }

    void IParamEditor.SetSectionEnabled(EffectRef fx, bool enabled) => _commands.SetEnabled(_commands.GetTargets(), fx, enabled);

    void IParamEditor.RemoveEffect(EffectRef fx) => _commands.RemoveEffect(_commands.GetTargets(), fx);

    void IParamEditor.MoveEffect(EffectRef fx, int delta) => _commands.MoveEffect(_commands.GetTargets(), fx, delta);
}
