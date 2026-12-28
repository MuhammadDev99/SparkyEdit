namespace SparkyEdit.TrackPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SparkyEdit.Features;
using SparkyEdit.RecordPanel;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TimelinePanel.Features;
using SparkyEdit.TimelinePanel.Helpers;
using SparkyEdit.TransitionControlsPanel;
using SparkyEdit.Tracking;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;

/// <summary>Icons of the Track panel, drawn on the usual 24 x 24 canvas (see <see cref="IconView"/>).</summary>
internal static class TrackIcons
{
    private static Pen P(IBrush c, double w = 1.8) => new(c, w, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);

    /// <summary>A ring with cross hairs: the point to follow.</summary>
    public static void Target(DrawingContext g, IBrush c)
    {
        Pen p = P(c);
        g.DrawEllipse(null, p, new Point(12, 12), 6.5, 6.5);
        g.DrawEllipse(c, null, new Point(12, 12), 1.8, 1.8);
        g.DrawLine(p, new Point(12, 2.5), new Point(12, 6));
        g.DrawLine(p, new Point(12, 18), new Point(12, 21.5));
        g.DrawLine(p, new Point(2.5, 12), new Point(6, 12));
        g.DrawLine(p, new Point(18, 12), new Point(21.5, 12));
    }

    /// <summary>A dotted path ending in an arrow head: the point moving through the clip.</summary>
    public static void Path(DrawingContext g, IBrush c)
    {
        Pen p = P(c);
        g.DrawLine(p, new Point(4, 17), new Point(9, 12));
        g.DrawLine(p, new Point(9, 12), new Point(13, 14));
        g.DrawLine(p, new Point(13, 14), new Point(19, 7));
        g.DrawEllipse(c, null, new Point(4, 17), 1.8, 1.8);
        g.DrawEllipse(c, null, new Point(19, 7), 2.4, 2.4);
    }

    /// <summary>A vertical bar with a right arrow: track forward from the current frame.</summary>
    public static void Forward(DrawingContext g, IBrush c)
    {
        Pen p = P(c);
        g.DrawLine(p, new Point(5, 6), new Point(5, 18));
        g.DrawLine(p, new Point(9, 12), new Point(19, 12));
        g.DrawLine(p, new Point(14.5, 7.5), new Point(19, 12));
        g.DrawLine(p, new Point(14.5, 16.5), new Point(19, 12));
    }

    /// <summary>A pin.</summary>
    public static void Pin(DrawingContext g, IBrush c)
    {
        Pen p = P(c);
        g.DrawEllipse(null, p, new Point(12, 9), 4.5, 4.5);
        g.DrawLine(p, new Point(12, 13.5), new Point(12, 21));
    }
}

/// <summary>
/// The Track panel (a tab of the top-left cell, see <c>ToolPanels</c>): follow a point of a video clip (a logo, a face, a corner) and keep the result as a track.
/// While the tab is open, a click on the picture in the viewer adds a tracking marker (as many as wanted) and a click on an existing one selects it.
/// The drop down chooses which marker Track follows. The 1-point marker / 2-point marker buttons drop a new one in the middle of the picture (a click on the picture adds the kind that was added last).
/// A 1-point marker is one point and follows position; a 2-point marker is two points that live in the same marker (no pairing of separate points) and also follows rotation and scale.
/// A click on a marker in the viewer selects it (Shift adds it), a box dragged on the picture selects the markers inside it, and Track follows all of the selected ones.
/// Ctrl + A / C / X / V and Delete work on the selected markers; the toggle under the buttons draws all markers or only the selected ones.
/// One button keeps the result as a card (Save) or removes it again (Delete);
/// cards are assets of the project: drag one onto any clip of the timeline and the clip follows the point.
/// All state lives in <see cref="TrackingSession"/> and <see cref="TrackLibrary"/>; this panel only shows them and sends the user's choices.
/// </summary>
public sealed class TrackPanelControl : Grid, IPanelShortcutHandler
{
    private static readonly string[] RangeNames = ["Full clip", "Full video", "In / Out points", "Around the marker"];

    // how far before / after the marker "Around the marker" reaches
    private static readonly double[] SpanSeconds = [0, 1, 2, 5, 10, 30, 60, 120, 300, 600];
    private static readonly string[] SpanNames = ["Nothing", "1 s", "2 s", "5 s", "10 s", "30 s", "1 min", "2 min", "5 min", "10 min"];

    private readonly TrackingSession _session = TrackingSession.Instance;

    private readonly TextBlock _clipName = new() { FontSize = 13, Foreground = ThemeColors.Neutral[14], TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly ComboBox _pointBox = RecordStyle.Combo(new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = "No markers yet" });
    private readonly ActionButton _addOneButton = new(RecordIcons.Plus, "1-point marker", ButtonKind.Normal, "Put a marker with one point in the middle of the picture: follows position (or click the picture in the viewer)");
    private readonly ActionButton _addTwoButton = new(RecordIcons.Plus, "2-point marker", ButtonKind.Normal, "Put a marker with two points in the middle of the picture: follows position, rotation and scale");
    private readonly ActionButton _showAllButton = new(null, "Showing all markers", ButtonKind.Normal, "Draw every marker on the picture, or only the selected ones. With all markers shown, click one to select it (Shift adds), or drag a box around several");
    private readonly ActionButton _removePointButton = new(RecordIcons.Trash, null, ButtonKind.Ghost, "Delete the selected markers (Delete)");
    private readonly ActionButton _anchorOneButton = new(null, "Point 1", ButtonKind.Normal, "Edit the first point (Tab switches)");
    private readonly ActionButton _anchorTwoButton = new(null, "Point 2", ButtonKind.Normal, "Edit the second point (Tab switches)");
    private readonly ActionButton _linkButton = new(null, "Same box size", ButtonKind.Normal, "Keep the boxes of both points the same size");
    private readonly Grid _anchorRow = new() { ColumnDefinitions = new ColumnDefinitions("*,*,Auto"), ColumnSpacing = 6, IsVisible = false };
    private readonly TextBlock _lineInfo = new() { FontSize = 11, Foreground = ThemeColors.Neutral[11], IsVisible = false };


    private readonly ComboBox _rangeBox = RecordStyle.Combo(new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch });
    private readonly ComboBox _beforeBox = RecordStyle.Combo(new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch });
    private readonly ComboBox _afterBox = RecordStyle.Combo(new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch });
    private readonly Grid _aroundRow = new() { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 8, IsVisible = false };
    private readonly ActionButton _tuningButton = new(null, "Show tracking behavior", ButtonKind.Normal, "Fine control of how the tracker matches, follows, searches and gives up. Applies to the next Track.");
    private readonly StackPanel _tuningPanel = new() { Spacing = 12, IsVisible = false, Margin = new Thickness(0, 12, 0, 0) };
    private readonly ActionButton _tuningReset = new(null, "Reset to defaults", ButtonKind.Ghost);
    private readonly List<Action> _tuningSync = [];
    private readonly ActionButton _trackButton = new(TrackIcons.Path, "Track", ButtonKind.Accent);
    private readonly ActionButton _trackForwardButton = new(TrackIcons.Forward, "Retrack forward from here", ButtonKind.Normal, "Track forward from the current frame, keeping earlier tracked frames intact");
    private readonly ActionButton _cancelButton = new(null, "Cancel", ButtonKind.Normal);
    private readonly ProgressBar _progress = new() { Minimum = 0, Maximum = 1, Height = 3, IsVisible = false, Foreground = ThemeColors.Primary[8], Background = ThemeColors.Neutral[4], CornerRadius = new CornerRadius(2) };
    private readonly TextBlock _result = new() { FontSize = 12, Foreground = ThemeColors.Neutral[11], TextWrapping = TextWrapping.Wrap };

    private readonly ActionButton _saveButton = new(TrackIcons.Pin, "Save track", ButtonKind.Accent);
    private readonly TextBlock _error = new() { FontSize = 12, Foreground = ThemeColors.Danger[8], TextWrapping = TextWrapping.Wrap, IsVisible = false };

    private readonly List<TrackPoint> _shownPoints = [];
    private string? _localError;
    private bool _refreshQueued;
    private bool _building;
    private bool _syncing;

    public TrackPanelControl()
    {
        Background = ThemeColors.Neutral[1];
        Focusable = true;

        var content = new StackPanel { Spacing = 0, Margin = new Thickness(18, 16, 18, 20) };

        // ---- clip -----------------------------------------------------------------------------------------------------------------
        content.Children.Add(Label("Clip"));
        _clipName.Margin = new Thickness(0, 6, 0, 0);
        content.Children.Add(_clipName);

        // ---- the point ------------------------------------------------------------------------------------------------------------
        content.Children.Add(Divider());
        content.Children.Add(Label("Marker to track"));
        var pointRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6, Margin = new Thickness(0, 8, 0, 0) };
        Grid.SetColumn(_pointBox, 0);
        Grid.SetColumn(_removePointButton, 1);
        _removePointButton.Height = 32;
        _removePointButton.MinWidth = 32;
        pointRow.Children.Add(_pointBox);
        pointRow.Children.Add(_removePointButton);
        content.Children.Add(pointRow);
        var addRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 6, Margin = new Thickness(0, 8, 0, 0) };
        _addOneButton.Height = 32;
        _addTwoButton.Height = 32;
        _addOneButton.HorizontalAlignment = HorizontalAlignment.Stretch;
        _addTwoButton.HorizontalAlignment = HorizontalAlignment.Stretch;
        Grid.SetColumn(_addOneButton, 0);
        Grid.SetColumn(_addTwoButton, 1);
        addRow.Children.Add(_addOneButton);
        addRow.Children.Add(_addTwoButton);
        content.Children.Add(addRow);
        _showAllButton.Height = 30;
        _showAllButton.HorizontalAlignment = HorizontalAlignment.Stretch;
        _showAllButton.Margin = new Thickness(0, 6, 0, 0);
        content.Children.Add(_showAllButton);

        // ---- the points of a 2-point marker (two points in ONE marker: also rotation and scale) -----------------------------------------

        _anchorOneButton.Height = 30;
        _anchorTwoButton.Height = 30;
        _linkButton.Height = 30;
        Grid.SetColumn(_anchorOneButton, 0);
        Grid.SetColumn(_anchorTwoButton, 1);
        Grid.SetColumn(_linkButton, 2);
        _anchorOneButton.HorizontalAlignment = HorizontalAlignment.Stretch;
        _anchorTwoButton.HorizontalAlignment = HorizontalAlignment.Stretch;
        _anchorRow.Children.Add(_anchorOneButton);
        _anchorRow.Children.Add(_anchorTwoButton);
        _anchorRow.Children.Add(_linkButton);
        _anchorRow.Margin = new Thickness(0, 8, 0, 0);
        content.Children.Add(_anchorRow);

        _lineInfo.Margin = new Thickness(0, 8, 0, 0);
        content.Children.Add(_lineInfo);

        // ---- track ----------------------------------------------------------------------------------------------------------------
        content.Children.Add(Divider());
        content.Children.Add(Label("Range"));
        _rangeBox.Margin = new Thickness(0, 8, 0, 0);
        content.Children.Add(_rangeBox);

        var beforePanel = new StackPanel { Spacing = 4 };
        beforePanel.Children.Add(Label("Before the marker"));
        beforePanel.Children.Add(_beforeBox);
        var afterPanel = new StackPanel { Spacing = 4 };
        afterPanel.Children.Add(Label("After the marker"));
        afterPanel.Children.Add(_afterBox);
        Grid.SetColumn(beforePanel, 0);
        Grid.SetColumn(afterPanel, 1);
        _aroundRow.Children.Add(beforePanel);
        _aroundRow.Children.Add(afterPanel);
        _aroundRow.Margin = new Thickness(0, 8, 0, 0);
        content.Children.Add(_aroundRow);

        // ---- tracking behaviour (sliders; they apply to the next Track) ---------------------------------------------------------------
        _tuningButton.Height = 30;
        _tuningButton.HorizontalAlignment = HorizontalAlignment.Stretch;
        _tuningButton.Margin = new Thickness(0, 12, 0, 0);
        content.Children.Add(_tuningButton);

        static string F2(double v) => v.ToString("0.00", CultureInfo.InvariantCulture);
        AddTuningRow("Match strictness", "How well the patch must match to count as found. Lower follows turning, blur and shadows but may jump to a lookalike; higher is safer but loses the point sooner.",
            0.55, 0.92, 0.01, TrackingSession.DefaultMatch, () => _session.TuneMatch, _session.SetTuneMatch, F2);
        AddTuningRow("Adapt to changes", "How good a match must be for the tracker to relearn how the point looks. Lower follows a slowly turning face or object further; higher stays strict in scenes full of lookalikes.",
            0.80, 0.97, 0.01, TrackingSession.DefaultFollow, () => _session.TuneFollow, _session.SetTuneFollow, F2);
        AddTuningRow("Drift guard", "How well the very first look of the point must match to pull the track back onto it. Lower corrects drift more often; higher trusts the recent look more.",
            0.60, 0.95, 0.01, TrackingSession.DefaultAnchor, () => _session.TuneAnchor, _session.SetTuneAnchor, F2);
        AddTuningRow("Search range", "How far the point may jump between frames, relative to what is worked out from the footage. Raise it for fast motion, lower it to avoid lookalikes.",
            0.5, 3.0, 0.1, TrackingSession.DefaultSearch, () => _session.TuneSearch, _session.SetTuneSearch, v => "x" + v.ToString("0.0", CultureInfo.InvariantCulture));
        AddTuningRow("Give up after", "How many lost frames in a row end the track. Higher lets it find the point again after it turns away or is hidden for a while.",
            8, 200, 1, TrackingSession.DefaultMaxLost, () => _session.TuneMaxLost, _session.SetTuneMaxLost, v => ((int)Math.Round(v)).ToString(CultureInfo.InvariantCulture) + " frames");
        _tuningReset.Height = 28;
        _tuningReset.HorizontalAlignment = HorizontalAlignment.Stretch;
        _tuningPanel.Children.Add(_tuningReset);
        content.Children.Add(_tuningPanel);

        var trackRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 14, 0, 0) };
        _trackButton.Height = 38;
        _trackButton.HorizontalAlignment = HorizontalAlignment.Stretch;
        _cancelButton.Height = 38;
        _cancelButton.Margin = new Thickness(6, 0, 0, 0);
        Grid.SetColumn(_trackButton, 0);
        Grid.SetColumn(_cancelButton, 1);
        trackRow.Children.Add(_trackButton);
        trackRow.Children.Add(_cancelButton);
        content.Children.Add(trackRow);
        _trackForwardButton.Height = 32;
        _trackForwardButton.HorizontalAlignment = HorizontalAlignment.Stretch;
        _trackForwardButton.Margin = new Thickness(0, 6, 0, 0);
        content.Children.Add(_trackForwardButton);
        _progress.Margin = new Thickness(0, 10, 0, 0);
        content.Children.Add(_progress);
        _result.Margin = new Thickness(0, 10, 0, 0);
        content.Children.Add(_result);

        // ---- save / delete --------------------------------------------------------------------------------------------------------
        content.Children.Add(Divider());
        _saveButton.Height = 38;
        _saveButton.HorizontalAlignment = HorizontalAlignment.Stretch;
        content.Children.Add(_saveButton);
        _error.Margin = new Thickness(0, 10, 0, 0);
        content.Children.Add(_error);

        Children.Add(new ScrollViewer { Content = content, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled });

        // ---- wiring ---------------------------------------------------------------------------------------------------------------
        _rangeBox.ItemsSource = RangeNames;
        _rangeBox.SelectedIndex = (int)_session.Range;
        _rangeBox.SelectionChanged += (_, _) =>
        {
            if (_building || _rangeBox.SelectedIndex < 0)
                return;
            _localError = null;
            _session.Range = (TrackRange)_rangeBox.SelectedIndex;
            Refresh();
        };
        _beforeBox.ItemsSource = SpanNames;
        _afterBox.ItemsSource = SpanNames;
        _beforeBox.SelectedIndex = NearestSpan(_session.BeforeSeconds);
        _afterBox.SelectedIndex = NearestSpan(_session.AfterSeconds);
        _beforeBox.SelectionChanged += (_, _) =>
        {
            if (!_building && _beforeBox.SelectedIndex >= 0)
                _session.BeforeSeconds = SpanSeconds[_beforeBox.SelectedIndex];
        };
        _afterBox.SelectionChanged += (_, _) =>
        {
            if (!_building && _afterBox.SelectedIndex >= 0)
                _session.AfterSeconds = SpanSeconds[_afterBox.SelectedIndex];
        };
        _pointBox.SelectionChanged += (_, _) =>
        {
            if (_building || _pointBox.SelectedIndex < 0 || _pointBox.SelectedIndex >= _shownPoints.Count)
                return;
            _localError = null;
            _session.SelectPoint(_shownPoints[_pointBox.SelectedIndex]);
        };
        _anchorOneButton.Click += () => _session.SetAnchor(0);
        _anchorTwoButton.Click += () => _session.SetAnchor(1);
        _linkButton.Click += () => _session.SetLinkPatch(!_session.LinkPatch);
        _showAllButton.Click += () => _session.SetShowAllMarkers(!_session.ShowAllMarkers);
        _addOneButton.Click += () => OnAddMarker(twoPoint: false);
        _addTwoButton.Click += () => OnAddMarker(twoPoint: true);
        _removePointButton.Click += OnRemovePoint;
        _trackButton.Click += () =>
        {
            _localError = null;
            TlClip? primary = _session.Active?.Source ?? SelectedVideo();
            if (primary == null)
                return;
            _session.Start(TrackMarkerCommands.SelectedVideosOfSameSource(primary));
        };
        _trackForwardButton.Click += () =>
        {
            _localError = null;
            TlClip? primary = _session.Active?.Source ?? SelectedVideo();
            if (primary == null)
                return;
            IReadOnlyList<TlClip> spanClips = TrackMarkerCommands.SelectedVideosOfSameSource(primary);
            int playhead = EffectCommands.Instance.PlayheadFrame;
            TlClip? atPlayhead = null;
            foreach (TlClip c in spanClips)
            {
                if (playhead >= c.Start && playhead < c.Start + c.Duration)
                {
                    atPlayhead = c;
                    break;
                }
            }
            if (atPlayhead == null && playhead >= primary.Start && playhead < primary.Start + primary.Duration)
                atPlayhead = primary;
            if (atPlayhead != null)
                _session.RebaseActiveToFrame(atPlayhead, playhead - atPlayhead.Start);
            _session.Start(spanClips, forwardOnly: true);
        };
        _cancelButton.Click += () => _session.Cancel();
        _tuningButton.Click += () =>
        {
            _tuningPanel.IsVisible = !_tuningPanel.IsVisible;
            _tuningButton.IsActive = _tuningPanel.IsVisible;
            _tuningButton.Text = _tuningPanel.IsVisible ? "Hide tracking behavior" : "Show tracking behavior";
        };
        _tuningReset.Click += () =>
        {
            _session.ResetTuning();
            foreach (Action sync in _tuningSync)
                sync();
        };
        _saveButton.Click += OnSaveOrDelete;

        // A press in this panel gives it the keyboard: Delete / Ctrl+A must not reach the timeline's clips while the buttons are used
        // (the panel is registered as the keyboard owner of AppPanel.Track: its own keys are Ctrl + A / C / X / V and Delete on the markers, see TrackMarkerCommands)
        AddHandler(PointerPressedEvent, (_, _) => SparkyContext.FocusedPanel = AppPanel.Track, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);

        _session.Changed += OnSessionChanged;
        Refresh();
    }

    AppPanel IPanelShortcutHandler.Panel => AppPanel.Track;

    bool IPanelShortcutHandler.TryHandle(KeyEventArgs e) => TrackMarkerCommands.TryHandleKey(e);

    private void SyncPanelOpen(bool open)
    {
        _session.PanelOpen = open;
        _session.SetPicking(open);
        _session.RedrawOverlay();
        if (open)
            QueueRefresh();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        PanelShortcuts.Register(this);
        SyncManager.Instance.StateChangeApplied += OnStateChange;
        TrackLibrary.Changed += OnLibraryChanged;
        SyncPanelOpen(IsVisible);
        if (!IsVisible)
            QueueRefresh();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        PanelShortcuts.Unregister(this);
        SyncManager.Instance.StateChangeApplied -= OnStateChange;
        TrackLibrary.Changed -= OnLibraryChanged;
        SyncPanelOpen(false);
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != IsVisibleProperty)
            return;

        // The viewer draws the points and the path only while this tab is on screen, and clicking the picture adds points for as long as it is
        SyncPanelOpen(IsVisible && VisualRoot != null);
    }

    // ---- model -> view --------------------------------------------------------------------------------------------------------------

    private void OnSessionChanged()
    {
        if (!_syncing)
            Refresh();
    }

    private void OnLibraryChanged() => QueueRefresh();

    private void OnStateChange(StateChange change)
    {
        // The selection arrives as updated clips; so do edits, undo / redo and deletes
        if (change.UpdatedClips.Count > 0 || change.AddedClips.Count > 0 || change.DeletedClips.Count > 0 || change.UpdatedTracks.Count > 0
            || change.AddedTimelines.Count > 0 || change.DeletedTimelines.Count > 0 || change.UpdatedTimelines.Count > 0)
            QueueRefresh();
    }

    private void QueueRefresh()
    {
        if (_refreshQueued)
            return;
        _refreshQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _refreshQueued = false;
            using var selectLogRefresh = SelectLog.Begin("TrackPanel.Refresh (posted)");
            Refresh();
        }, DispatcherPriority.Background);
    }

    private static string NameOf(TlClip clip) => string.IsNullOrWhiteSpace(clip.Asset?.Name) ? $"{clip.Type} clip {clip.Id}" : clip.Asset!.Name;

    private static TlClip? SelectedVideo() => TrackMarkerCommands.SelectedVideo();

    private void Refresh()
    {
        _session.DropGoneClips();

        // The points belong to clips: the panel works on the selected video (or, with none selected, the clip of the active point)
        TlClip? selected = SelectedVideo();
        TlClip? shown = selected ?? _session.Source;
        if (!_session.IsRunning)
        {
            _syncing = true; // the change this makes is drawn below, not by a nested Refresh
            try
            {
                // markers belong to the video: the selected clip of the same file gets them (and the part of their result it shows)
                _session.BindToClip(shown);

                TrackPoint? first = null;
                bool activeShown = false;
                foreach (TrackPoint pt in _session.Points)
                {
                    if (pt.IsSecondary || shown == null || pt.Source.Id != shown.Id)
                        continue;
                    first ??= pt;
                    activeShown |= ReferenceEquals(pt, _session.Active);
                }
                if (!activeShown)
                {
                    if (first != null)
                        _session.SelectPoint(first);
                    else
                        _session.Deselect();
                }
            }
            finally
            {
                _syncing = false;
            }
        }

        _building = true;
        try
        {
            bool running = _session.IsRunning;

            int sameSourceCount = shown != null ? TrackMarkerCommands.SelectedVideosOfSameSource(shown).Count : 0;
            _clipName.Text = shown == null ? "Select a video clip"
                : sameSourceCount > 1 ? $"{NameOf(shown)} ({sameSourceCount} clips)"
                : NameOf(shown);

            // ---- the points
            _shownPoints.Clear();
            foreach (TrackPoint pt in _session.Points)
            {
                if (!pt.IsSecondary && shown != null && pt.Source.Id == shown.Id)
                    _shownPoints.Add(pt);
            }
            // every marker is named after its kind and counted within it: "1-point marker 1", "2-point marker 1", "1-point marker 2" ...
            var items = new List<string>(_shownPoints.Count);
            int ones = 0, twos = 0;
            foreach (TrackPoint pt in _shownPoints)
                items.Add(pt.Partner != null ? $"2-point marker {++twos}" : $"1-point marker {++ones}");
            _pointBox.ItemsSource = items;
            _pointBox.SelectedIndex = _session.Active is { } active ? _shownPoints.IndexOf(active) : -1;
            _pointBox.IsEnabled = !running && items.Count > 0;
            _removePointButton.IsEnabled = !running && _session.HasPick;
            _addOneButton.IsEnabled = !running && shown != null;
            _addTwoButton.IsEnabled = !running && shown != null;
            _showAllButton.IsActive = _session.ShowAllMarkers;
            _showAllButton.Text = _session.ShowAllMarkers ? "Showing all markers" : "Showing selected only";

            // ---- the points of a 2-point marker
            bool two = _session.HasSecond;
            _anchorRow.IsVisible = two;
            _anchorOneButton.IsEnabled = !running;
            _anchorTwoButton.IsEnabled = !running;
            _anchorOneButton.IsActive = two && _session.Anchor == 0;
            _anchorTwoButton.IsActive = two && _session.Anchor == 1;
            _linkButton.IsEnabled = !running;
            _linkButton.IsActive = _session.LinkPatch;
            if (two && _session.MarkerLine is { } line)
            {
                _lineInfo.Text = $"Distance {Math.Round(line.Length)} px  ·  Angle {Math.Round(line.Angle, 1)}°";
                _lineInfo.IsVisible = true;
            }
            else
            {
                _lineInfo.IsVisible = false;
            }
            int selectedCount = _session.SelectedCount;

            // ---- track
            _rangeBox.IsEnabled = !running;
            _rangeBox.SelectedIndex = (int)_session.Range;
            _aroundRow.IsVisible = _session.Range == TrackRange.Around;
            _beforeBox.IsEnabled = !running;
            _afterBox.IsEnabled = !running;
            _beforeBox.SelectedIndex = NearestSpan(_session.BeforeSeconds);
            _afterBox.SelectedIndex = NearestSpan(_session.AfterSeconds);
            _trackButton.IsEnabled = _session.HasPick && !running;
            double shownProgress = _session.Progress;
            string clipSuffix = sameSourceCount > 1 ? $" ({sameSourceCount} clips)" : string.Empty;
            _trackButton.Text = running ? $"Tracking {Math.Round(shownProgress * 100)} %"
                : selectedCount > 1 ? $"Track {selectedCount} markers"
                : _session.ActiveNeedsRetrack || _session.Result != null
                    ? (_session.Partner != null ? $"Retrack both points{clipSuffix}" : $"Retrack{clipSuffix}")
                    : (_session.Partner != null ? $"Track both points{clipSuffix}" : $"Track{clipSuffix}");
            _trackForwardButton.IsEnabled = _session.HasPick && !running;
            _trackForwardButton.IsVisible = !running;
            _trackForwardButton.Text = (_session.ActiveNeedsRetrack || _session.Result != null)
                ? $"Retrack forward from here{clipSuffix}"
                : $"Track forward from here{clipSuffix}";
            _cancelButton.IsVisible = running;
            _progress.IsVisible = running;
            _progress.Value = shownProgress;
            string result = ResultText();
            _result.Text = result;
            _result.IsVisible = result.Length > 0;

            // ---- one button: save / update the result as a track, or delete the saved one
            bool many = selectedCount > 1;
            bool saved = !many && _session.IsSaved;
            bool updating = !many && !saved && _session.HasExistingSavedAsset;
            int savable = many ? _session.SelectedSavableCount : 0;
            _saveButton.Text = many ? (savable == 1 ? "Save 1 track" : $"Save {savable} tracks")
                : saved ? "Delete track"
                : updating ? (_session.Partner != null ? "Update 2-point track" : "Update 1-point track")
                : _session.Partner != null ? "Save 2-point track" : "Save 1-point track";
            _saveButton.Icon = saved ? RecordIcons.Trash : TrackIcons.Pin;
            _saveButton.IsEnabled = !running && (many ? savable > 0 : saved || _session.CanSaveTrack);

            string? message = _localError ?? (_session.Message != null && _session.Message.StartsWith("Tracking failed", StringComparison.Ordinal) ? _session.Message : null);
            _error.Text = message ?? string.Empty;
            _error.IsVisible = !string.IsNullOrEmpty(message);
        }
        finally
        {
            _building = false;
        }
    }

    private static int NearestSpan(double seconds)
    {
        int best = 0;
        for (int i = 1; i < SpanSeconds.Length; i++)
        {
            if (Math.Abs(SpanSeconds[i] - seconds) < Math.Abs(SpanSeconds[best] - seconds))
                best = i;
        }
        return best;
    }

    private string ResultText()
    {
        if (_session.IsRunning || _session.Result is not { } track)
            return string.Empty;
        string text = $"{track.GoodFrames} of {track.FrameCount} frames tracked" + (track.LostFrames > 0 ? $", {track.LostFrames} lost" : string.Empty);
        if (_session.Partner == null)
            return text;
        return _session.PartnerResult is { } other
            ? text + $"; second point: {other.GoodFrames} of {other.FrameCount}" + (other.LostFrames > 0 ? $", {other.LostFrames} lost" : string.Empty)
            : text + "; second point not tracked yet";
    }

    // ---- view -> model --------------------------------------------------------------------------------------------------------------

    /// <summary>Adds a marker in the middle of the selected video clip's picture, on the frame under the playhead: one point, or two points side by side.</summary>
    private void OnAddMarker(bool twoPoint)
    {
        _localError = null;
        TlClip? clip = SelectedVideo() ?? _session.Source;
        if (clip == null)
        {
            Refresh();
            return;
        }
        int frame = Math.Clamp(EffectCommands.Instance.PlayheadFrame - clip.Start, 0, Math.Max(0, clip.Duration - 1));
        _session.SetPicking(true);
        _session.AddMarker(clip, frame, twoPoint ? 0.4f : 0.5f, 0.5f, twoPoint); // the second point of a 2-point marker lands at +0.2: the pair is centred
    }

    /// <summary>Asks the question; false when it was declined, closed or could not be shown. One dialog at a time.</summary>
    private static System.Threading.Tasks.Task<bool> AskAsync(string title, string message, string confirmText)
        => TrackMarkerCommands.AskAsync(title, message, confirmText);

    /// <summary>Removes the selected markers (both points of each); markers that were already tracked ask first (their paths are lost).</summary>
    private void OnRemovePoint()
    {
        _localError = null;
        TrackMarkerCommands.DeleteSelected(cut: false);
    }

    private async void OnSaveOrDelete()
    {
        if (TrackMarkerCommands.Confirming)
            return;
        _localError = null;
        try
        {
            if (_session.SelectedCount > 1)
            {
                // several markers: every one that has a new result becomes its own card
                string many = _session.Source is { } clip ? System.IO.Path.GetFileNameWithoutExtension(NameOf(clip)) + " track" : "Track";
                _session.SaveSelectedTracks(many, out string? error);
                if (error != null)
                    _localError = error;
            }
            else if (_session.IsSaved)
            {
                bool confirmed = await AskAsync("Delete track?", "This removes the saved track from the project. Clips that already follow it keep their keyframes.", "Delete");
                // the world may have moved on while the dialog was open
                if (confirmed && _session.IsSaved)
                    _session.DeleteSavedTrack();
            }
            else
            {
                string baseName = _session.Source is { } source ? System.IO.Path.GetFileNameWithoutExtension(NameOf(source)) + " track" : "Track";
                _session.SaveAsTrack(baseName);
            }
        }
        catch (Exception ex)
        {
            _localError = ex.Message;
        }
        Refresh();
    }

    // ---- small ui helpers -----------------------------------------------------------------------------------------------------------

    /// <summary>One slider of the tracking behaviour: name and value on one line, the slider, and a sentence that says what it does. Esc while dragging puts the value back.</summary>
    private void AddTuningRow(string title, string tip, double min, double max, double step, double def, Func<double> get, Action<double> set, Func<double, string> format)
    {
        var slider = new TransitionSliderField(min, max, step, def);
        var value = new TextBlock { FontSize = 12, Foreground = ThemeColors.Neutral[13], HorizontalAlignment = HorizontalAlignment.Right };
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var name = new TextBlock { Text = title, FontSize = 12, Foreground = ThemeColors.Neutral[11] };
        Grid.SetColumn(value, 1);
        head.Children.Add(name);
        head.Children.Add(value);
        var box = new StackPanel { Spacing = 2 };
        box.Children.Add(head);
        box.Children.Add(slider);

        double atPress = get();
        slider.ScrubStarted += () => atPress = get();
        slider.Scrubbed += v =>
        {
            set(v);
            value.Text = format(get());
        };
        slider.ScrubEnded += commit =>
        {
            if (commit)
                return;
            set(atPress);
            slider.SetValue(get(), false);
            value.Text = format(get());
        };
        void Sync()
        {
            slider.SetValue(get(), false);
            value.Text = format(get());
        }
        _tuningSync.Add(Sync);
        Sync();
        _tuningPanel.Children.Add(box);
    }

    private static TextBlock Label(string text) => new() { Text = text, FontSize = 12, FontWeight = FontWeight.Medium, Foreground = ThemeColors.Neutral[10] };

    private static Border Divider() => new() { Height = 1, Background = ThemeColors.Neutral[3], Margin = new Thickness(0, 14, 0, 14) };
}
