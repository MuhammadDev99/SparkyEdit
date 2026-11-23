namespace SparkyEdit.TimelinePanel.Features;

using Avalonia;
using SparkyEdit.TimelinePanel.Core;
using System.Collections.Generic;

/// <summary>
/// Track Select Forward / Backward tools: a press selects the clips from the pointer to the end (forward) or to the
/// start (backward) of the timeline, and dragging moves what was selected.
///
/// Click       : on EVERY unlocked track. Forward selects every clip that ends after the pointer (the clip under it
///               included), backward every clip that starts before it. Replaces the current selection (clips,
///               transitions, markers, gaps).
/// Shift+click : the same on the clicked track only. The pointer can be over a clip, a gap or empty lane space.
/// Ctrl+click  : adds to the current selection instead of replacing it.
/// Linked / grouped clips (same LinkId / GroupId) are always taken whole: picking one picks all its partners, so a
///               linked block is never selected or highlighted in part.
/// Drag        : after a small threshold the selected clips follow the pointer, exactly like dragging a selection
///               with the Selection tool (snapping, track changes, edge auto-scroll, Escape to cancel, a single
///               engine Move on release). The move itself is <see cref="ClipInteractions"/>; this class only
///               selects and then hands the gesture over.
///
/// Hover       : the clips a click would select are highlighted (Shift switches between all tracks and one track).
///               Selected clips that a click would replace lose their highlight while hovering (Ctrl keeps them).
///               Locked tracks are never selected; a Shift+click on a locked track buzzes the playhead.
/// </summary>
public sealed class TrackSelectInteractions : IInputListener, ISingleton<TrackSelectInteractions>
{
    public static TrackSelectInteractions Instance { get; } = new();

    private readonly List<ClipViewState> _touched = []; // views whose highlight the preview currently overrides

    // Set by the press (Click), consumed by the drag that starts with the same press (Drag Begin)
    private bool _armed;
    private Point _armedPoint;

    private TrackSelectInteractions()
    {
        // Raised after every hover evaluation (pointer moves, scroll, zoom, tool change, pointer leaving the window)
        TimelineHoverState.Instance.Updated += UpdatePreview;

        // Shift switches between "all tracks" and "one track": the preview must follow without a mouse move
        InputDispatcher.Instance.ModifiersChanged += () =>
        {
            if (IsTrackSelectTool(TimelineContext.Instance.SelectedTool))
                TimelineHoverState.Instance.Refresh();
        };
    }

    private static bool IsTrackSelectTool(TimelineTool tool) =>
        tool is TimelineTool.TrackSelectForward or TimelineTool.TrackSelectBackward;

    // =====================================================================
    // Click
    // =====================================================================

    public bool Click(InputPhase phase, InputContext ctx)
    {
        // Only the press selects. Returning true claims the click, so the release comes back to us (and does nothing).
        if (phase != InputPhase.Begin)
            return false;

        _armed = false; // a new press: a leftover flag from an earlier press must never start a move

        var tool = TimelineContext.Instance.SelectedTool;
        if (!IsTrackSelectTool(tool) || ctx.Button != MouseButton.Primary)
            return false;

        if (TimelineContext.Instance.ActiveCanvas is not { } canvas || !TimelineInput.TryGetCanvasLocalPoint(ctx, out Point p))
            return false;

        var hit = canvas.HitTest((float)p.X, (float)p.Y);
        if (hit.IsRuler)
            return false;

        bool singleTrack = ctx.Modifiers.HasFlag(Modifiers.Shift);
        bool additive = ctx.Modifiers.HasFlag(Modifiers.Ctrl);
        bool forward = tool == TimelineTool.TrackSelectForward;

        // With Shift the pointer must be on a track
        Track? track = ResolveTrack(hit);
        if (singleTrack && track == null)
            return false;

        if (singleTrack && track!.IsLocked)
        {
            Playhead.Buzz();
            return true;
        }

        Select(Collect(track, hit.Frame, forward, singleTrack), additive);

        // The press may turn into a drag-move of the selection (see Drag)
        _armed = true;
        _armedPoint = p;

        canvas.Invalidate();
        TimelineHoverState.Instance.Refresh();
        return true;
    }

    // =====================================================================
    // Drag (moves the selection)
    // =====================================================================

    public void Drag(InputPhase phase, InputContext ctx)
    {
        // Only the press that Click just handled can start a move. Click runs before Drag(Begin) for the same press.
        if (phase != InputPhase.Begin)
            return;

        bool armed = _armed;
        _armed = false;

        if (!armed || !IsTrackSelectTool(TimelineContext.Instance.SelectedTool) || ctx.Button != MouseButton.Primary)
            return;

        if (TimelineContext.Instance.ActiveCanvas is not { } canvas)
            return;

        // Nothing selected (e.g. the pointer is past the last clip): nothing to move
        if (TimelineEditor.Clips.GetSelected().Count == 0)
            return;

        // Captures the drag; ClipInteractions then receives Update / End / Cancel and runs the move
        ClipInteractions.Instance.BeginSelectionMove(canvas, _armedPoint);
    }

    /// <summary>The track under the pointer: over a clip, a transition, a gap or empty lane space. Null elsewhere.</summary>
    private static Track? ResolveTrack(TimelineCanvasHit hit) =>
        hit.TrackLaneHit?.Track ?? hit.Clip?.Track ?? hit.Transition?.Track ?? hit.Gap?.Track;

    /// <summary>
    /// The clips a click at <paramref name="frame"/> selects (unlocked tracks only): every track, or only
    /// <paramref name="track"/> when <paramref name="singleTrack"/> is set.
    /// </summary>
    private static List<Clip> Collect(Track? track, int frame, bool forward, bool singleTrack)
    {
        List<Clip> result = [];
        Timeline? timeline = TimelineContext.Instance.ActiveTimeline;
        if (timeline == null)
            return result;

        List<Track> tracks = [];
        if (!singleTrack)
            tracks = timeline.Tracks;
        else if (track != null)
            tracks.Add(track);

        for (int t = 0; t < tracks.Count; t++)
        {
            if (tracks[t].IsLocked)
                continue;

            List<Clip> clips = tracks[t].Clips;
            for (int i = 0; i < clips.Count; i++)
            {
                Clip clip = clips[i];
                if (forward ? clip.End > frame : clip.Start < frame)
                    result.Add(clip);
            }
        }

        return ExpandToLinkedAndGrouped(timeline, result);
    }

    /// <summary>
    /// A linked / grouped clip is selected as ONE block: when any clip of a link (e.g. the audio of a clip and the
    /// captions generated from it) or group is picked, every other clip sharing its LinkId / GroupId is picked too,
    /// even when it lies on the other side of the pointer or (with Shift) on another track. The engine's Select does
    /// the same, so expanding here makes the hover preview show exactly what the click will select, in one piece.
    /// Clips of locked tracks cannot be selected and are left out.
    /// </summary>
    private static List<Clip> ExpandToLinkedAndGrouped(Timeline timeline, List<Clip> picked)
    {
        HashSet<int>? links = null;
        HashSet<int>? groups = null;
        for (int i = 0; i < picked.Count; i++)
        {
            if (picked[i].LinkId is int link)
                (links ??= []).Add(link);
            if (picked[i].GroupId is int group)
                (groups ??= []).Add(group);
        }

        if (links == null && groups == null)
            return picked;

        HashSet<Clip> seen = [.. picked];
        List<Track> tracks = timeline.Tracks;
        for (int t = 0; t < tracks.Count; t++)
        {
            if (tracks[t].IsLocked)
                continue;

            List<Clip> clips = tracks[t].Clips;
            for (int i = 0; i < clips.Count; i++)
            {
                Clip clip = clips[i];
                bool partner = (clip.LinkId is int l && links != null && links.Contains(l))
                               || (clip.GroupId is int g && groups != null && groups.Contains(g));
                if (partner && seen.Add(clip))
                    picked.Add(clip);
            }
        }

        return picked;
    }

    /// <summary>Selects exactly these clips (plus the current selection when additive). One engine call.</summary>
    private static void Select(List<Clip> clips, bool additive)
    {
        HashSet<Clip> keep = [.. clips];
        List<SelectClip> changes = [];

        if (!additive)
        {
            var selected = TimelineEditor.Clips.GetSelected();
            for (int i = 0; i < selected.Count; i++)
            {
                if (!keep.Contains(selected[i]))
                    changes.Add(new SelectClip(selected[i], ClipSelectType.None));
            }
        }

        for (int i = 0; i < clips.Count; i++)
        {
            if (clips[i].SelectType != ClipSelectType.Full)
                changes.Add(new SelectClip(clips[i], ClipSelectType.Full));
        }

        if (changes.Count > 0)
            TimelineEditor.Clips.Select(changes);

        // A clip selection replaces every other kind of selection (same rule as a plain click on a clip)
        if (!additive)
        {
            TransitionInteractions.ClearSelection();
            MarkerInteractions.ClearSelection();
            if (TimelineEditor.Gaps.GetSelected().Count > 0)
                TimelineEditor.Gaps.Deselect();
        }
    }

    // =====================================================================
    // Hover preview
    // =====================================================================

    /// <summary>
    /// Shows what a click would leave selected, the same way the marquee previews its selection: the clips it would
    /// select are highlighted and, unless Ctrl adds to the selection, the clips that are selected now but would be
    /// replaced lose their highlight (otherwise a selection made by an earlier click hides the Shift / single-track
    /// preview). Views that are not touched keep the highlight of their real selection.
    /// </summary>
    private void UpdatePreview()
    {
        var hover = TimelineHoverState.Instance;
        var tool = TimelineContext.Instance.SelectedTool;

        List<(ClipViewState View, ClipSelectType Area)> next = [];

        if (IsTrackSelectTool(tool) && !hover.IsSuppressed && hover.Pointer != null && !hover.Hit.IsRuler)
        {
            var hit = hover.Hit;
            var modifiers = InputDispatcher.Instance.CurrentModifiers;
            bool singleTrack = modifiers.HasFlag(Modifiers.Shift);
            bool additive = modifiers.HasFlag(Modifiers.Ctrl);
            Track? track = ResolveTrack(hit);

            // A click only does something when it is not Shift on empty space / on a locked track
            if (!singleTrack || (track != null && !track.IsLocked))
            {
                List<Clip> preview = Collect(track, hit.Frame, tool == TimelineTool.TrackSelectForward, singleTrack);
                HashSet<Clip> previewSet = [.. preview];

                for (int i = 0; i < preview.Count; i++)
                {
                    if (ClipSync.Instance.TryGetView(preview[i], out var view))
                        next.Add((view, ClipSelectType.Full));
                }

                // The click replaces the selection: what is selected now but not in the preview would be deselected
                if (!additive)
                {
                    var selected = TimelineEditor.Clips.GetSelected();
                    for (int i = 0; i < selected.Count; i++)
                    {
                        if (!previewSet.Contains(selected[i]) && ClipSync.Instance.TryGetView(selected[i], out var view))
                            next.Add((view, ClipSelectType.None));
                    }
                }
            }
        }

        if (next.Count == 0 && _touched.Count == 0)
            return;

        bool dirty = false;

        // Views that were overridden before but are not any more: back to the highlight of their real selection
        HashSet<ClipViewState> nextViews = [];
        for (int i = 0; i < next.Count; i++)
            nextViews.Add(next[i].View);

        for (int i = 0; i < _touched.Count; i++)
        {
            ClipViewState view = _touched[i];
            if (nextViews.Contains(view))
                continue;

            if (view.ClipHighlightArea != view.Model.SelectType)
            {
                view.ClipHighlightArea = view.Model.SelectType;
                dirty = true;
            }
        }

        _touched.Clear();

        // Compared against the view itself, not against what was applied last time: an engine sync resets the
        // highlight to the real selection behind our back
        for (int i = 0; i < next.Count; i++)
        {
            var (view, area) = next[i];
            if (view.ClipHighlightArea != area)
            {
                view.ClipHighlightArea = area;
                dirty = true;
            }
            _touched.Add(view);
        }

        // Nothing changed: no redraw (this runs on every pointer move)
        if (dirty)
            TimelineContext.Instance.ActiveCanvas?.Invalidate();
    }
}
