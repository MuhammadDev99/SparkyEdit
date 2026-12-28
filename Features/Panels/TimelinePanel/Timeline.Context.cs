namespace SparkyEdit.TimelinePanel;

using SparkyEdit.Features;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TimelinePanel.Features;
using System;

/// <summary>
/// The one place every script in the timeline asks "what context am I working in?": the active tool, what a
/// selection picks, whether snapping is on, and which timeline / view state / canvas everything acts on. It only
/// HOLDS the values (global, one for the whole panel), it contains no behaviour: whoever changes a value does the
/// work that belongs to the change, everyone else just reads it.
/// <see cref="Changed"/> fires after a mode value (tool, select type, snapping) changed, so views can refresh themselves.
/// Not for content: clips, selections, playhead, scroll and zoom live in the engine / the view state.
/// </summary>
public sealed class TimelineContext : ISingleton<TimelineContext>
{
    public static TimelineContext Instance { get; } = new();

    private TimelineContext() { }

    /// <summary>Raised after SelectedTool, SelectType, IsSnapping or SelectionFollowsPlayhead changed.</summary>
    public event Action? Changed;

    // ---- what everything acts on (set once by whoever creates / opens it; no event) ----

    /// <summary>The timeline the engine operations act on by default. Null until one is opened.</summary>
    public Timeline? ActiveTimeline
    {
        get => _activeTimeline;
        set
        {
            if (ReferenceEquals(_activeTimeline, value))
                return;
            _activeTimeline = value;
            ActiveTimelineChanged?.Invoke();
        }
    }

    private Timeline? _activeTimeline;

    /// <summary>Raised after another timeline became the active one (tab switch, project open).</summary>
    public event Action? ActiveTimelineChanged;

    /// <summary>The view state (zoom, scroll, track heights ...) of the timeline on screen.</summary>
    public TimelineViewState? ActiveState { get; set; }

    /// <summary>The canvas the timeline is drawn on (hit testing, coordinate conversion, invalidation).</summary>
    public ITimelineCanvas? ActiveCanvas { get; set; }

    /// <summary>
    /// Set by the timeline panel: puts another timeline on screen (project open / new project). Everything the panel
    /// shows (clip / marker / track views, headers, tab title, scroll, zoom) is rebuilt from the timeline.
    /// The engine side (<c>TimelineOperations.ReplaceAll</c>) must already have been called. View may be null (defaults).
    /// </summary>
    public Action<Timeline, TimelineViewDto?>? RebindTimeline { get; set; }

    /// <summary>
    /// Set by the timeline panel: opens a timeline in a tab (a new tab, or the tab it already has) and shows it.
    /// Used by the asset panel and by sequence clips (double-click). Does nothing for a timeline that is not part of the project.
    /// </summary>
    public Action<Timeline>? OpenTimelineTab { get; set; }

    /// <summary>Set by the timeline panel: redraws the tab strip (a timeline / sequence was renamed, a sequence was removed).</summary>
    public Action? RefreshTabs { get; set; }

    /// <summary>
    /// Set by the timeline panel: the media cache was rebuilt, so clips re-read the cache paths of their asset and the renderer
    /// forgets which thumbnails / waveforms it found missing. Call on the UI thread.
    /// </summary>
    public Action? RefreshCachedMedia { get; set; }

    // ---- modes (change notification) ----

    private TimelineTool _selectedTool = TimelineTool.Selection;
    private TimelineSelectType _selectType = TimelineSelectType.FullClip;
    private bool _isSnapping = true;
    private bool _selectionFollowsPlayhead;

    /// <summary>The active tool (selection, razor, slip ...).</summary>
    public TimelineTool SelectedTool
    {
        get => _selectedTool;
        set
        {
            if (_selectedTool == value)
                return;
            _selectedTool = value;
            Changed?.Invoke();
        }
    }

    /// <summary>What clicks, the marquee and Select All pick: whole clips, clip edges or gaps.</summary>
    public TimelineSelectType SelectType
    {
        get => _selectType;
        set
        {
            if (_selectType == value)
                return;
            _selectType = value;
            Changed?.Invoke();
        }
    }

    /// <summary>Whether moves, trims and marker drags snap to the snap targets.</summary>
    public bool IsSnapping
    {
        get => _isSnapping;
        set
        {
            if (_isSnapping == value)
                return;
            _isSnapping = value;
            Changed?.Invoke();
        }
    }

    /// <summary>Whether moving the playhead (when not playing) automatically selects the clip underneath it.</summary>
    public bool SelectionFollowsPlayhead
    {
        get => _selectionFollowsPlayhead;
        set
        {
            if (_selectionFollowsPlayhead == value)
                return;
            _selectionFollowsPlayhead = value;
            Changed?.Invoke();
        }
    }
}
