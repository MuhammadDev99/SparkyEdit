namespace SparkyEdit.TimelinePanel.Features;

using Avalonia;
using Avalonia.Threading;
using SparkyEdit.Features;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;

/// <summary>
/// Click-select and drag-move of clips (Selection tool, press on a clip body).
///
/// Press   : selects (plain = only this clip, Shift = add, Ctrl = toggle). Pressing an already selected clip
///           keeps the whole selection so it can be dragged as a group.
/// Drag    : after a small threshold the selection (plus clips linked to it) follows the pointer. Only the
///           view state changes while dragging (ghost preview + a ClipDragSession); deltas are clamped so the
///           engine can never reject the move (no negative frames, no locked / missing tracks).
/// Snapping: when enabled (magnet toggle / Shift+S) every edge of every moving clip is pulled onto nearby snap
///           targets (see <see cref="SnapSession"/>); holding Ctrl while dragging ignores snapping.
/// Release : exactly one engine Move. Escape cancels and nothing has changed.
///           Holding Alt at release duplicates instead: the originals stay and the copies (selected afterwards)
///           are placed where the ghost is.
/// The pointer is tracked in content space (frame, track index), so wheel scrolling, zooming and edge
/// auto-scroll keep the clips under the cursor.
///
/// Dragging above the top track (no scrolling needed, the pointer may even leave the canvas) targets tracks
/// that do not exist yet, each assumed to be Config.DefaultTrackHeight tall. They are only previewed while
/// dragging; the single engine Move on release creates them, and the engine prunes them again (trailing empty
/// tracks) as soon as the clips are moved back off them.
/// </summary>
public class ClipInteractions : IInputListener, ISingleton<ClipInteractions>
{
    public static ClipInteractions Instance { get; } = new();

    private const double DragThreshold = 4.0; // logical px before a press becomes a drag
    private static readonly TimeSpan AutoScrollInterval = TimeSpan.FromMilliseconds(16);

    private bool _pending; // pressed on a clip, threshold not crossed yet
    private bool _active; // clips are following the pointer
    private Point _pressLocal;
    private Point _lastRaw; // last canvas-local pointer position (unclamped)
    private float _anchorFrame; // frame under the pointer at press (float, content space)
    private int _pressTrackIndex;
    private Clip? _pressedClip;
    private bool _collapseOnClick; // pressed an already-selected clip of a multi-selection: a plain click narrows to it

    private readonly List<Clip> _moving = [];
    private readonly List<ClipViewState> _views = [];
    private readonly List<int> _sourceTrackIndices = [];
    private int _maxSourceTrack;
    private int _minStart;
    private HashSet<Clip>? _movingSet; // the moving clips, excluded from the snap targets
    private SnapSession? _snap; // built lazily on the first snapped move of a drag
    private readonly List<int> _snapGuides = [];
    private bool _snapBypass; // Ctrl held: snapping is ignored
    private bool _duplicate; // Alt held: the clips stay, a ghost copy follows the pointer
    private bool _duplicateApplied; // the _duplicate value the views currently show
    private int _frameDelta;
    private int _trackDelta;
    private float? _newTrackOriginY; // pointer Y from which tracks above the top one are counted (null = not above the top)
    private Timeline? _timeline;
    private DispatcherTimer? _autoScrollTimer;

    // ---- Volume rubberband line hover & drag state ----
    private ClipViewState? _hoveredVolView;
    private bool _volDragActive;
    private Clip? _volClip;
    private ClipViewState? _volView;
    private float _volBodyTopY;
    private float _volBodyHeight;
    private double _volCurrentDb;
    private double _volStartDb;

    // =====================================================================
    // IInputListener
    // =====================================================================

    public void Hover(InputPhase phase, InputContext ctx)
    {
        if (phase != InputPhase.Update || _volDragActive || _active || _pending)
            return;

        ClipViewState? nextHot = null;
        if (TimelineContext.Instance.SelectedTool == TimelineTool.Selection
            && TimelineContext.Instance.SelectType == TimelineSelectType.FullClip
            && TimelineContext.Instance.ActiveCanvas is { } canvas
            && TimelineInput.TryGetCanvasLocalPoint(ctx, out Point p))
        {
            var hit = canvas.HitTest((float)p.X, (float)p.Y);
            if (hit.TargetType == CanvasHitTargetType.ClipBody && hit.Clip is { } clip
                && TryHitVolumeLine(canvas, clip, p, out _, out _, out _)
                && ClipSync.Instance.TryGetView(clip, out var v))
            {
                nextHot = v;
            }
        }

        if (!ReferenceEquals(nextHot, _hoveredVolView))
        {
            if (_hoveredVolView != null)
                _hoveredVolView.IsVolumeLineHot = false;
            _hoveredVolView = nextHot;
            if (_hoveredVolView != null)
                _hoveredVolView.IsVolumeLineHot = true;
            TimelineContext.Instance.ActiveCanvas?.Invalidate();
        }
    }

    private static bool TryHitVolumeLine(ITimelineCanvas canvas, Clip clip, Point localPt, out float bodyTopY, out float bodyHeight, out double currentDb)
    {
        bodyTopY = 0f;
        bodyHeight = 0f;
        currentDb = 0.0;
        if (!canvas.State.ShowAudioLoudness)
            return false;
        if (clip.Type != ClipType.Audio || clip.Track == null || clip.Track.IsLocked)
            return false;
        if (ClipEffects.IsAnimated(clip.Effects, EffectRegistry.Volume.Ref, "level"))
            return false;

        float trackH = (float)Config.DefaultTrackHeight;
        var tracks = canvas.State.Tracks;
        for (int i = 0; i < tracks.Count; i++)
        {
            if (ReferenceEquals(tracks[i].Model, clip.Track))
            {
                trackH = (float)tracks[i].Height;
                break;
            }
        }
        if (trackH <= 0f)
            return false;

        float trackTopY = canvas.TrackIndexToLocalY(clip.Track.Index);
        float clipH = Math.Clamp(trackH * 0.88f, AudioClipVolumeLine.HeaderHeightLogical, trackH);
        float clipTopY = trackTopY + (trackH - clipH) * 0.5f;
        bodyTopY = clipTopY + AudioClipVolumeLine.HeaderHeightLogical;
        bodyHeight = clipH - AudioClipVolumeLine.HeaderHeightLogical;
        if (bodyHeight < AudioClipVolumeLine.MinBodyHeightLogical)
            return false;

        currentDb = ClipEffects.Get(clip.Effects, EffectRegistry.Volume.Ref, "level", 0).X;
        float totalDb = Math.Clamp((float)currentDb + clip.Track.AudioGainDb, -96f, 24f);
        float lineY = bodyTopY + AudioClipVolumeLine.BodyPadLogical
            + AudioClipVolumeLine.NormFromDb(totalDb) * (bodyHeight - 2f * AudioClipVolumeLine.BodyPadLogical);
        return Math.Abs(localPt.Y - lineY) <= 5.0;
    }

    public void Drag(InputPhase phase, InputContext ctx)
    {
        switch (phase)
        {
            case InputPhase.Begin:
                Begin(ctx);
                break;
            case InputPhase.Update:
                Update(ctx);
                break;
            case InputPhase.End:
                End(ctx);
                break;
            case InputPhase.Cancel:
                Cancel();
                break;
        }
    }

    // =====================================================================
    // Context menu (anywhere on the clip, trim zones included)
    // =====================================================================

    /// <summary>
    /// The unlocked clip under the pointer, with the Selection tool active. Edge zones count too: trimming is a
    /// primary-button gesture, so a right-click there is still a right-click on the clip. This matters for tiny clips,
    /// where the fixed-pixel edge zones leave no body to hit at all.
    /// </summary>
    private static bool TryGetClipUnder(InputContext ctx, out Clip clip)
    {
        clip = null!;

        if (TimelineContext.Instance.ActiveCanvas is not { } canvas || !TimelineInput.TryGetCanvasLocalPoint(ctx, out Point p))
            return false;

        if (TimelineContext.Instance.SelectedTool != TimelineTool.Selection)
            return false;

        var hit = canvas.HitTest((float)p.X, (float)p.Y);
        if (!hit.IsClip || hit.Clip is not { } found || found.Track.IsLocked)
            return false;

        clip = found;
        return true;
    }

    /// <summary>Makes sure the clip is part of the selection (a plain select when it is not); markers / transitions are deselected.</summary>
    private static void EnsureSelected(Clip clip)
    {
        if (clip.SelectType != ClipSelectType.None)
            return;

        SelectOnly(clip);
        TransitionInteractions.ClearSelection();
        MarkerInteractions.ClearSelection();
    }

    public void ContextMenu(InputContext ctx)
    {
        // A right-click on an entry of an open menu belongs to the menu, not to the timeline underneath it
        if (ContextMenuInput.IsOverMenu(ctx))
            return;

        // Gap and Cut mode select gaps / cuts only: clip bodies are inert (a right-click on a cut is the timeline's)
        if (TimelineContext.Instance.SelectType is TimelineSelectType.Gap or TimelineSelectType.Cut)
            return;

        if (!TryGetClipUnder(ctx, out Clip clip))
            return;

        EnsureSelected(clip);

        TimelineMenus.ShowClip(ctx.ScreenPoint);
    }

    // =====================================================================
    // Double-click: open a sequence clip in its own timeline tab
    // =====================================================================

    public void DoubleClick(InputContext ctx)
    {
        if (ContextMenuInput.IsOverMenu(ctx))
            return;

        // Same rules as selecting: Selection tool, and not in Gap / Cut mode (clip bodies are inert there)
        if (TimelineContext.Instance.SelectedTool != TimelineTool.Selection
            || TimelineContext.Instance.SelectType is TimelineSelectType.Gap or TimelineSelectType.Cut)
            return;

        if (TimelineContext.Instance.ActiveCanvas is not { } canvas || !TimelineInput.TryGetCanvasLocalPoint(ctx, out Point p))
            return;

        var hit = canvas.HitTest((float)p.X, (float)p.Y);

        if (!hit.IsClip || hit.Clip is not { Type: ClipType.Sequence or ClipType.Project, Asset: SparkyEdit.AssetPanel.SequenceAsset sequence })
            return;

        // The press that started this double-click began a pending drag: drop it so the clip does not move under the new tab
        Cancel();
        InputDispatcher.Instance.ReleaseDrag(this);

        Timeline target = sequence.Timeline;
        // Let the button release be processed before the timeline is switched
        Dispatcher.UIThread.Post(() => TimelineContext.Instance.OpenTimelineTab?.Invoke(target), DispatcherPriority.Background);
    }

    public bool Shortcut(ShortcutAction action)
    {
        if ((_pending || _active) && action is ShortcutAction.CancelDrag or ShortcutAction.CancelInteraction)
        {
            Cancel();
            return true;
        }
        return false;
    }

    public void Wheel(double delta, InputContext ctx)
    {
        // Registered after TimelineInput, so the viewport has already scrolled / zoomed by now:
        // the frame and track under the stationary pointer changed.
        if (_active && TimelineContext.Instance.ActiveCanvas is { } canvas)
        {
            ApplyDrag(canvas, _lastRaw, force: true);
            canvas.Invalidate();
        }
    }

    // =====================================================================
    // Press
    // =====================================================================

    private void Begin(InputContext ctx)
    {
        Reset();

        if (ctx.Button != MouseButton.Primary)
            return;

        if (TimelineContext.Instance.ActiveCanvas is not { } canvas || !TimelineInput.TryGetCanvasLocalPoint(ctx, out Point p))
            return;

        var timeline = TimelineContext.Instance.ActiveTimeline!;
        if (TimelineContext.Instance.SelectedTool != TimelineTool.Selection)
            return;

        var hit = canvas.HitTest((float)p.X, (float)p.Y);

        // Clip edges are reserved for trimming
        if (hit.TargetType != CanvasHitTargetType.ClipBody || hit.Clip is not { } clip)
            return;

        if (clip.Track.IsLocked)
            return;

        if (canvas.State.CanEditClips && TryHitVolumeLine(canvas, clip, p, out float bodyTopY, out float bodyHeight, out double curDb))
        {
            if (clip.SelectType == ClipSelectType.None)
                SelectOnly(clip);

            _volDragActive = true;
            _volClip = clip;
            _volBodyTopY = bodyTopY;
            _volBodyHeight = bodyHeight;
            _volCurrentDb = curDb;
            _volStartDb = curDb;
            if (ClipSync.Instance.TryGetView(clip, out var vv))
            {
                _volView = vv;
                vv.VolumeDbPreview = (float)curDb;
                vv.IsVolumeLineHot = true;
            }
            if (_hoveredVolView != null && !ReferenceEquals(_hoveredVolView, _volView))
            {
                _hoveredVolView.IsVolumeLineHot = false;
                _hoveredVolView = null;
            }
            InputDispatcher.Instance.CaptureDrag(this);
            canvas.Invalidate();
            return;
        }

        bool shift = ctx.Modifiers.HasFlag(Modifiers.Shift);
        bool ctrl = ctx.Modifiers.HasFlag(Modifiers.Ctrl);

        // Select types other than Clips are for selecting only: no dragging. Gap mode ignores clip bodies,
        // Edges mode picks the edge nearest to the pointer.
        if (!canvas.State.CanEditClips)
        {
            if (TimelineContext.Instance.SelectType == TimelineSelectType.ClipEdges)
                SelectEdge(clip, hit.Frame, shift, ctrl);
            return;
        }

        bool wasSelected = clip.SelectType != ClipSelectType.None;

        if (ctrl && wasSelected)
        {
            // Ctrl+click on a selected clip toggles it off. Nothing to drag.
            TimelineEditor.Clips.Select([new SelectClip(clip, ClipSelectType.None)]);
            return;
        }

        // Gaps and clips are never selected together
        TimelineEditor.Gaps.Deselect();

        var selected = TimelineEditor.Clips.GetSelected();
        // Only a selection that reaches beyond this clip's own link / group can be narrowed by a plain click. A linked or
        // grouped clip always counts as several selected clips, but clicking it must leave that set exactly as it is.
        _collapseOnClick = wasSelected && !shift && HasSelectionOutside(clip, selected);

        if (!wasSelected)
        {
            List<SelectClip> changes = [];
            if (!shift && !ctrl)
            {
                for (int i = 0; i < selected.Count; i++)
                    changes.Add(new SelectClip(selected[i], ClipSelectType.None));
            }
            changes.Add(new SelectClip(clip, ClipSelectType.Full));
            TimelineEditor.Clips.Select(changes);
            if (!shift && !ctrl)
            {
                TransitionInteractions.ClearSelection();
                MarkerInteractions.ClearSelection();
            }
        }

        _timeline = timeline;
        _pressedClip = clip;
        _pressTrackIndex = clip.Track.Index;
        _pressLocal = p;
        _lastRaw = p;
        _anchorFrame = canvas.LocalXToFrame((float)p.X);
        _pending = true;

        // Capture: Escape (CancelDrag) reaches us and moves/release keep coming past the canvas edge
        InputDispatcher.Instance.CaptureDrag(this);
    }

    /// <summary>
    /// Arms a drag-move of the CURRENT selection for another tool (Track Select Forward / Backward): the press has
    /// already selected the clips, the gesture that follows is the same as dragging a selection with the Selection
    /// tool. Below the drag threshold nothing happens (it stays a plain click). Captures the drag, so Update / End /
    /// Cancel and Escape come back to this class.
    /// </summary>
    /// <param name="canvas">The canvas the press happened on.</param>
    /// <param name="pressLocal">The press position, canvas-local.</param>
    public void BeginSelectionMove(ITimelineCanvas canvas, Point pressLocal)
    {
        Reset();

        if (TimelineContext.Instance.ActiveTimeline is not { } timeline)
            return;

        _timeline = timeline;
        _pressedClip = null; // the moving set is the selection (plus linked partners)
        _pressLocal = pressLocal;
        _lastRaw = pressLocal;
        _anchorFrame = canvas.LocalXToFrame((float)pressLocal.X);

        // Track deltas are relative to the track under the pointer. Using the same mapping as the drag itself keeps
        // the delta at 0 until the pointer actually changes track, also when the press was past the last track.
        _pressTrackIndex = HoverTrackIndex(canvas, canvas.State, pressLocal);
        _pending = true;

        InputDispatcher.Instance.CaptureDrag(this);
    }

    /// <summary>
    /// Edges mode click: the head (left half of the clip) or the tail (right half) under the pointer.
    /// Plain = only that edge, Shift = add it, Ctrl = toggle it.
    /// </summary>
    private static void SelectEdge(Clip clip, int frame, bool shift, bool ctrl)
    {
        ClipSelectType edge = frame * 2 < clip.Start + clip.End ? ClipSelectType.Head : ClipSelectType.Tail;
        TimelineEditor.Gaps.Deselect();

        List<SelectClip> changes = [];
        if (!shift && !ctrl)
        {
            var selected = TimelineEditor.Clips.GetSelected();
            for (int i = 0; i < selected.Count; i++)
            {
                if (selected[i] != clip)
                    changes.Add(new SelectClip(selected[i], ClipSelectType.None));
            }
            changes.Add(new SelectClip(clip, edge));
            TransitionInteractions.ClearSelection();
            MarkerInteractions.ClearSelection();
        }
        else
        {
            ClipSelectType result = ctrl && !shift
                ? TimelineInput.ToggleSelectTypes(clip.SelectType, edge)
                : TimelineInput.MergeSelectTypes(clip.SelectType, edge);
            changes.Add(new SelectClip(clip, result));
        }

        TimelineEditor.Clips.Select(changes);
    }

    // =====================================================================
    // Drag
    // =====================================================================

    private void Update(InputContext ctx)
    {
        if (_volDragActive)
        {
            if (TimelineContext.Instance.ActiveCanvas is not { } vCanvas || !TimelineInput.TryGetCanvasPointUnchecked(ctx, out Point vRaw))
                return;
            if (_volClip == null)
                return;

            float areaH = Math.Max(1f, _volBodyHeight - 2f * AudioClipVolumeLine.BodyPadLogical);
            float norm = (float)((vRaw.Y - (_volBodyTopY + AudioClipVolumeLine.BodyPadLogical)) / areaH);
            double totalDb = AudioClipVolumeLine.DbFromNorm(norm);
            double clipDb = totalDb <= -95.5 ? -96.0 : totalDb - (_volClip.Track?.AudioGainDb ?? 0f);
            if (!ctx.Modifiers.HasFlag(Modifiers.Shift) && Math.Abs(clipDb) <= 0.6)
                clipDb = 0.0;
            clipDb = Math.Clamp(Math.Round(clipDb, 1), -96.0, 15.0);
            _volCurrentDb = clipDb;
            if (_volView != null)
            {
                _volView.VolumeDbPreview = (float)clipDb;
                _volView.IsVolumeLineHot = true;
            }
            vCanvas.Invalidate();
            return;
        }

        if (!_pending && !_active)
            return;

        if (TimelineContext.Instance.ActiveCanvas is not { } canvas || !TimelineInput.TryGetCanvasPointUnchecked(ctx, out Point raw))
            return;

        _lastRaw = raw;
        _snapBypass = ctx.Modifiers.HasFlag(Modifiers.Ctrl);
        _duplicate = ctx.Modifiers.HasFlag(Modifiers.Alt);

        if (_pending)
        {
            double dx = raw.X - _pressLocal.X;
            double dy = raw.Y - _pressLocal.Y;
            if (dx * dx + dy * dy < DragThreshold * DragThreshold)
                return;

            if (!StartDrag(canvas))
            {
                // Nothing movable: behave like a plain click that never turns into a drag
                _pending = false;
                return;
            }
        }

        TimelineInput.AutoScroll(raw, canvas.State);
        ApplyDrag(canvas, raw, force: false);
        canvas.Invalidate();
    }

    /// <summary>Builds the moving set (selection + linked partners) and enters the active state.</summary>
    private bool StartDrag(ITimelineCanvas canvas)
    {
        var moving = new HashSet<Clip>(TimelineEditor.Clips.GetSelected());

        if (_pressedClip != null)
            moving.Add(_pressedClip);

        // Linked clips (e.g. the audio of a video clip) travel with their partners to stay in sync
        HashSet<int> linkIds = [];
        foreach (var c in moving)
        {
            if (c.LinkId is int id)
                linkIds.Add(id);
        }

        if (linkIds.Count > 0)
        {
            var all = TimelineEditor.Clips.GetAll();
            for (int i = 0; i < all.Count; i++)
            {
                if (all[i].LinkId is int id && linkIds.Contains(id))
                    moving.Add(all[i]);
            }
        }

        moving.RemoveWhere(c => c.Track == null || c.Track.IsLocked);
        if (moving.Count == 0)
            return false;

        _moving.Clear();
        _views.Clear();
        _sourceTrackIndices.Clear();
        _minStart = int.MaxValue;
        _movingSet = moving;
        _snap = null;

        HashSet<int> trackSet = [];
        foreach (var c in moving)
        {
            _moving.Add(c);
            if (ClipSync.Instance.TryGetView(c, out var view))
                _views.Add(view);
            else
                _views.Add(null!); // keeps indices aligned; skipped when applying

            trackSet.Add(c.Track.Index);
            if (c.Start < _minStart)
                _minStart = c.Start;
        }
        _sourceTrackIndices.AddRange(trackSet);
        _maxSourceTrack = 0;
        for (int i = 0; i < _sourceTrackIndices.Count; i++)
            _maxSourceTrack = Math.Max(_maxSourceTrack, _sourceTrackIndices[i]);

        _frameDelta = 0;
        _trackDelta = 0;
        _pending = false;
        _active = true;

        canvas.State.IsPreview = true;
        SessionManager.Instance.Start(new ClipDragSession(_moving, 0, 0));
        StartAutoScroll();
        return true;
    }

    /// <summary>Maps the pointer to clamped (frame, track) deltas and publishes them as preview + session.</summary>
    private void ApplyDrag(ITimelineCanvas canvas, Point raw, bool force)
    {
        var state = canvas.State;

        // Frames: pointer movement in content space, never moving the earliest clip before frame 0
        float curFrame = canvas.LocalXToFrame((float)raw.X);
        int frameDelta = Math.Max(-_minStart, (int)MathF.Round(curFrame - _anchorFrame));

        // Snapping: every edge of every moving clip can be pulled onto a nearby target. Ctrl bypasses it.
        bool snapping = TimelineContext.Instance.IsSnapping && !_snapBypass && _movingSet != null;
        if (snapping)
        {
            _snap ??= SnapSession.Create(state.Timeline, _movingSet!);
            int snapped = _snap.Snap(frameDelta, SnapSession.ThresholdFrames(state.Zoom), _snapGuides);

            frameDelta = Math.Max(-_minStart, snapped);
            if (frameDelta != snapped)
                _snapGuides.Clear(); // clamped at frame 0: the guides would not match where the clips end up
        }
        else
        {
            _snapGuides.Clear();
        }

        state.SnapGuideFrames = _snapGuides; // empty = no guide

        // Tracks: the track under the pointer (scroll-aware) relative to the pressed clip's track.
        // Invalid targets (locked, out of range) are skipped - the clips stay on the last valid track.
        int hoverTrack = HoverTrackIndex(canvas, state, raw);

        int trackDelta = _trackDelta;
        if (hoverTrack >= 0)
        {
            int candidate = hoverTrack - _pressTrackIndex;
            if (IsValidTrackDelta(state.Timeline, candidate))
                trackDelta = candidate;
        }

        // Tracks the drag needs above the current top track (they get created by the Move on release)
        int extraTracks = Math.Max(0, _maxSourceTrack + trackDelta - (state.Timeline.Tracks.Count - 1));
        bool extraChanged = state.PreviewExtraTracks != extraTracks;

        bool duplicateChanged = _duplicate != _duplicateApplied;
        if (!force && !extraChanged && !duplicateChanged && frameDelta == _frameDelta && trackDelta == _trackDelta)
            return;

        _duplicateApplied = _duplicate;

        _frameDelta = frameDelta;
        _trackDelta = trackDelta;

        if (extraChanged)
        {
            state.PreviewExtraTracks = extraTracks;
            // The headers column has to shift down together with the lanes
            TimelineCommands.OnPreviewTracksChanged?.Invoke(extraTracks);
        }

        for (int i = 0; i < _moving.Count; i++)
        {
            var view = _views[i];
            if (view == null)
                continue;

            var clip = _moving[i];
            view.IsPreview = true;
            view.IsDragging = true;
            view.IsDuplicatePreview = _duplicate;
            view.StartFramePreview = clip.Start + frameDelta;
            view.EndFramePreview = clip.End + frameDelta;
            view.SourceInPreview = clip.SourceIn;
            view.TrackIndexPreview = clip.Track.Index + trackDelta;
        }

        if (_timeline != null)
            SessionManager.Instance.Update(new ClipDragSession(_moving, frameDelta, trackDelta));
    }

    /// <summary>
    /// Track index under the pointer. Above the top track (while not scrolled down) the pointer addresses tracks
    /// that do not exist yet, each Config.DefaultTrackHeight tall, so the clips can be dragged off the top of the
    /// screen without scrolling. Everywhere else the pointer is clamped into the visible track area (edge
    /// auto-scroll takes care of the rest).
    /// </summary>
    private int HoverTrackIndex(ITimelineCanvas canvas, TimelineViewState state, Point raw)
    {
        const float RulerBottom = TimelineLayout.RulerHeightLogical;
        int trackCount = state.Timeline.Tracks.Count;

        bool atTop = state.ScrollOffsetY <= 0.5f;
        if (atTop && raw.Y < RulerBottom)
        {
            // New tracks are counted from where the pointer was when the view reached the top. Crossing the ruler normally
            // starts at the ruler's bottom edge; but if the pointer was already far above the panel while the tracks were
            // still scrolling, the distance it already covered must not turn into a pile of new tracks the moment the
            // top is reached: counting starts from where it is at that moment.
            if (_newTrackOriginY is not { } origin)
            {
                origin = RulerBottom - raw.Y <= Config.DefaultTrackHeight ? RulerBottom : (float)raw.Y;
                _newTrackOriginY = origin;
            }

            int above = Math.Max(0, (int)Math.Ceiling((origin - raw.Y) / Config.DefaultTrackHeight));
            return Math.Min(trackCount - 1 + above, Core.Limits.TrackCount - 1);
        }

        _newTrackOriginY = null; // back in the lanes (or scrolled off the top): the next arrival counts afresh

        float minY = RulerBottom + 0.5f;
        float maxY = Math.Max(minY, canvas.ViewportHeight - 0.5f);
        float contentY = Math.Clamp((float)raw.Y, minY, maxY) + state.ScrollOffsetY;
        return canvas.LocalYToTrackIndex(contentY);
    }

    private bool IsValidTrackDelta(Timeline timeline, int delta)
    {
        var tracks = timeline.Tracks;
        for (int i = 0; i < _sourceTrackIndices.Count; i++)
        {
            int target = _sourceTrackIndices[i] + delta;

            // Past the last track is fine (the Move creates it, unlocked); only the hard limit applies
            if (target < 0 || target >= Core.Limits.TrackCount)
                return false;

            if (target < tracks.Count && tracks[target].IsLocked)
                return false;
        }
        return true;
    }

    // =====================================================================
    // Release / cancel
    // =====================================================================

    private void End(InputContext ctx)
    {
        var canvas = TimelineContext.Instance.ActiveCanvas;

        if (_volDragActive)
        {
            Clip? vClip = _volClip;
            double finalDb = _volCurrentDb;
            double startDb = _volStartDb;
            if (_volView != null)
            {
                _volView.VolumeDbPreview = null;
                _volView.IsVolumeLineHot = false;
            }
            _volDragActive = false;
            _volClip = null;
            _volView = null;
            _hoveredVolView = null;

            if (vClip != null && Math.Abs(finalDb - startDb) >= 0.05)
                TimelineEditor.Effects.SetParam([vClip], EffectRegistry.Volume.Ref, "level", new ParamValue(finalDb), Components.X, 0);

            canvas?.Invalidate();
            return;
        }

        if (_active)
        {
            // Honour the release position (it may differ from the last move event)
            _snapBypass = ctx.Modifiers.HasFlag(Modifiers.Ctrl);
            _duplicate = ctx.Modifiers.HasFlag(Modifiers.Alt);
            if (canvas != null && TimelineInput.TryGetCanvasPointUnchecked(ctx, out Point raw))
                ApplyDrag(canvas, raw, force: false);

            int frameDelta = _frameDelta;
            int trackDelta = _trackDelta;
            var moving = new List<Clip>(_moving);
            bool duplicate = _duplicate;

            ClearPreview(canvas);
            SessionManager.Instance.End();
            Reset();

            if (frameDelta != 0 || trackDelta != 0)
                CommitMove(moving, trackDelta, frameDelta, duplicate);
        }
        else if (_pending)
        {
            // Plain click on one clip of a multi-selection: narrow the selection to that clip
            if (_collapseOnClick && _pressedClip != null)
                SelectOnly(_pressedClip);

            Reset();
        }

        canvas?.Invalidate();
    }

    private void Cancel()
    {
        if (_volDragActive)
        {
            if (_volView != null)
            {
                _volView.VolumeDbPreview = null;
                _volView.IsVolumeLineHot = false;
            }
            _volDragActive = false;
            _volClip = null;
            _volView = null;
            _hoveredVolView = null;
            TimelineContext.Instance.ActiveCanvas?.Invalidate();
            return;
        }

        if (!_pending && !_active)
            return;

        bool wasActive = _active;
        ClearPreview(TimelineContext.Instance.ActiveCanvas);
        if (wasActive)
            SessionManager.Instance.Cancel();

        Reset();
        TimelineContext.Instance.ActiveCanvas?.Invalidate();
    }

    private static void CommitMove(List<Clip> clips, int trackDelta, int frameDelta, bool duplicate)
    {
        try
        {
            // The one engine write of the whole gesture (a single StateChange)
            if (duplicate)
                TimelineEditor.Timeline.DuplicateClips(clips, trackDelta, frameDelta); // Alt: the originals stay, the copies land here
            else
                TimelineEditor.Clips.Move(clips, trackDelta, frameDelta);
        }
        catch (Exception ex)
        {
            NotificationPortal.Instance.Show(
                new Notification
                {
                    Type = NotificationType.Error,
                    Title = duplicate ? "Could not duplicate clips" : "Could not move clips",
                    Content = ex.Message,
                    DurationMs = 6000,
                }
            );
        }
    }

    /// <summary>True when the clip belongs to the clicked clip itself or to its LinkId / GroupId set (what a select of it expands to).</summary>
    private static bool InSameSet(Clip keep, Clip other) =>
        ReferenceEquals(other, keep)
        || (keep.LinkId is int link && other.LinkId == link)
        || (keep.GroupId is int group && other.GroupId == group);

    private static bool HasSelectionOutside(Clip keep, IReadOnlyList<Clip> selected)
    {
        for (int i = 0; i < selected.Count; i++)
        {
            if (!InSameSet(keep, selected[i]))
                return true;
        }
        return false;
    }

    private static void SelectOnly(Clip keep)
    {
        List<SelectClip> changes = [];
        var selected = TimelineEditor.Clips.GetSelected();
        for (int i = 0; i < selected.Count; i++)
        {
            // Clips of the kept clip's own link / group are never deselected here: selecting / deselecting a clip expands
            // to every clip sharing its LinkId / GroupId, so such an entry would be undone by (or fight with) the select below.
            if (!InSameSet(keep, selected[i]))
                changes.Add(new SelectClip(selected[i], ClipSelectType.None));
        }

        // Always request Full for the kept clip, even when it is already selected, so its whole link / group stays selected.
        changes.Add(new SelectClip(keep, ClipSelectType.Full));

        TimelineEditor.Clips.Select(changes);
    }

    private void ClearPreview(ITimelineCanvas? canvas)
    {
        for (int i = 0; i < _views.Count; i++)
        {
            var view = _views[i];
            if (view == null)
                continue;

            view.IsPreview = false;
            view.IsDragging = false;
            view.IsDuplicatePreview = false;
        }

        if (canvas != null)
        {
            canvas.State.IsPreview = false;
            canvas.State.SnapGuideFrames = [];

            if (canvas.State.PreviewExtraTracks != 0)
            {
                canvas.State.PreviewExtraTracks = 0;
                TimelineCommands.OnPreviewTracksChanged?.Invoke(0);
            }
        }
    }

    private void Reset()
    {
        StopAutoScroll();

        _pending = false;
        _active = false;
        _pressedClip = null;
        _collapseOnClick = false;
        _timeline = null;
        _movingSet = null;
        _snap = null;
        _snapGuides.Clear();
        _snapBypass = false;
        _duplicate = false;
        _duplicateApplied = false;
        _frameDelta = 0;
        _trackDelta = 0;
        _newTrackOriginY = null;
        _moving.Clear();
        _views.Clear();
        _sourceTrackIndices.Clear();
        _maxSourceTrack = 0;
    }

    // =====================================================================
    // Edge auto-scroll that keeps going while the pointer rests at the edge
    // =====================================================================

    private void StartAutoScroll()
    {
        _autoScrollTimer ??= new DispatcherTimer(AutoScrollInterval, DispatcherPriority.Input, OnAutoScrollTick);
        _autoScrollTimer.Start();
    }

    private void StopAutoScroll() => _autoScrollTimer?.Stop();

    private void OnAutoScrollTick(object? sender, EventArgs e)
    {
        if (!_active || TimelineContext.Instance.ActiveCanvas is not { } canvas)
        {
            StopAutoScroll();
            return;
        }

        var state = canvas.State;
        float beforeX = state.ScrollOffsetX;
        float beforeY = state.ScrollOffsetY;

        TimelineInput.AutoScroll(_lastRaw, state);

        if (state.ScrollOffsetX != beforeX || state.ScrollOffsetY != beforeY)
        {
            ApplyDrag(canvas, _lastRaw, force: true);
            canvas.Invalidate();
        }
    }
}