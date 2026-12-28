using Avalonia;
using Avalonia.Controls;
using SparkyEdit.Features;
using SparkyEdit.Helpers;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace SparkyEdit.TimelinePanel.Features;

public class TimelineInput : IInputListener, ISingleton<TimelineInput>
{
    public static TimelineInput Instance { get; } = new();

    // ---- Marquee tuning (logical px) ----
    private const double MarqueeDragThreshold = 4.0;
    private const float AutoScrollMargin = 24f;
    private const float AutoScrollMaxStep = 40f;

    // ---- Marquee gesture state ----
    private bool _marqueePending; // pressed on empty space, threshold not crossed yet
    private bool _marqueeActive; // rubber band is live
    private Point _pressLocal;
    private Point _lastRaw; // last canvas-local pointer position (unclamped), for wheel-driven refreshes
    private float _anchorFrame; // content space (survives scrolling & zooming)
    private float _anchorContentY; // content space, i.e. localY + ScrollOffsetY
    private Modifiers _marqueeModifiers;
    private Modifiers _pressModifiers; // modifiers held when the drag started (a deliberate Shift / Ctrl stays a selection modifier)
    private Modifiers _wheelModifiers; // Shift / Ctrl pressed mid-drag only to scroll / zoom with the wheel: not a selection modifier
    private Gap? _pressedGap; // the unlocked gap under the press (a click on it selects it; a drag still becomes a marquee)

    /// <summary>Clips -> Edges -> Gaps -> Cuts -> Clips.</summary>
    public void ToggleSelectType() => SetSelectType(NextSelectType(TimelineContext.Instance.SelectType));

    /// <summary>Selection -> Slip -> Slide -> Razor -> ... -> back to Selection (the order of <see cref="TimelineTool"/>).</summary>
    public void CycleTool() => TimelineContext.Instance.SelectedTool = NextTool(TimelineContext.Instance.SelectedTool);

    public static TimelineTool NextTool(TimelineTool tool)
    {
        var all = Enum.GetValues<TimelineTool>();
        return all[(Array.IndexOf(all, tool) + 1) % all.Length];
    }

    public static TimelineSelectType NextSelectType(TimelineSelectType mode) => mode switch
    {
        TimelineSelectType.FullClip => TimelineSelectType.ClipEdges,
        TimelineSelectType.ClipEdges => TimelineSelectType.Gap,
        TimelineSelectType.Gap => TimelineSelectType.Cut,
        _ => TimelineSelectType.FullClip,
    };

    public void SetSelectType(TimelineSelectType mode)
    {
        var context = TimelineContext.Instance;
        if (context.SelectType == mode)
            return;

        // Gaps can only be selected in Gap mode, cuts in Cut mode
        if (mode != TimelineSelectType.Gap)
            TimelineEditor.Gaps.Deselect();
        if (mode != TimelineSelectType.Cut)
            TimelineEditor.Cuts.Deselect();

        // Raises Changed: the select button, the edge glow / cursor and the canvas refresh from there
        context.SelectType = mode;
    }

    private bool _gapMode; // Gap mode captured at press: the band (and a click) selects gaps instead of clips
    private readonly List<Gap> _gapBase = [];
    private readonly List<Gap> _gapHits = [];
    private readonly List<Gap> _gapFinal = [];
    private bool _cutMode; // Cut mode captured at press: the band (and a click) selects cuts instead of clips
    private Cut? _pressedCut; // the deletable cut under the press (a click on it selects it; a drag still becomes a marquee)
    private readonly List<Cut> _cutBase = [];
    private readonly List<Cut> _cutHits = [];
    private readonly List<Cut> _cutFinal = [];
    private bool _edgeMode; // mode captured at press, so switching it mid-drag cannot corrupt a live marquee
    private bool _cutEdgesOnly; // Rolling edit tool: the edge band only picks edges that are a cut (a touching clip on the other side)
    private Timeline? _marqueeTimeline;
    private readonly HashSet<Clip> _baseSelection = [];
    private readonly HashSet<Clip> _finalSelection = [];
    private readonly List<Clip> _hits = [];
    private readonly List<Clip> _expandedHits = []; // _hits plus the clips linked / grouped with them (FullClip mode)

    // Ctrl-marquee (edge selection): which edges of each hit clip lie inside the rubber band
    private readonly Dictionary<Clip, ClipSelectType> _edgeTypes = [];
    private float _marqueeMinFrame;
    private float _marqueeMaxFrame;

    // ---- Playhead scrub gesture state ----
    private bool _scrubActive; // pressed on the ruler; the needle follows the pointer until release
    private Timeline? _scrubTimeline;
    private int _scrubStartFrame;
    private int _scrubFrame;
    private bool _scrubSnapHeld; // Ctrl is down: the needle snaps to clip edges, markers, the work area and frame 0
    private SnapSession? _scrubSnap; // built the first time Ctrl is held during the scrub
    private readonly List<int> _scrubGuide = [];

    public void Wheel(double delta, InputContext ctx)
    {
        // Any captured drag (marquee, scrub, clip drag) may be outside the canvas; keep the wheel working
        bool marqueeLive = _marqueePending || _marqueeActive || _scrubActive || InputDispatcher.Instance.CapturedDragListener != null;

        Point p;
        if (marqueeLive)
        {
            // A marquee drag may be outside the canvas; keep the wheel working
            if (!TryGetCanvasPointUnchecked(ctx, out p))
                return;
        }
        else if (!TryGetCanvasLocalPoint(ctx, out p) && !TryGetSidebarPoint(ctx, out p))
        {
            return;
        }

        var cmd = TimelineCommands.Instance;
        float wheelDelta = (float)delta;

        // During a marquee, Shift (vertical scroll) and Ctrl (zoom) are wheel modifiers here, not "add" / "toggle"
        // selection modifiers: otherwise scrolling with Shift silently switched the band into add mode.
        if (_marqueeActive || _marqueePending)
        {
            Modifiers used = Modifiers.None;
            if (ctx.Modifiers.HasFlag(Modifiers.Ctrl) || ctx.Modifiers.HasFlag(Modifiers.Alt))
                used = ctx.Modifiers & Modifiers.Ctrl;
            else if (ctx.Modifiers.HasFlag(Modifiers.Shift))
                used = Modifiers.Shift;

            _wheelModifiers |= used & ~_pressModifiers;
            _marqueeModifiers = EffectiveMarqueeModifiers(ctx.Modifiers);
        }

        // Zoom (Ctrl/Alt + Wheel), anchored at the cursor inside the canvas
        if (ctx.Modifiers.HasFlag(Modifiers.Ctrl) || ctx.Modifiers.HasFlag(Modifiers.Alt))
        {
            float zoomFactor = wheelDelta > 0 ? 1.15f : 0.85f;
            cmd.ZoomBy(zoomFactor, anchorLocalX: MathF.Max(0f, (float)p.X)); // over the track headers: anchored at the left edge
        }
        // Vertical track scroll (Shift + Wheel)
        else if (ctx.Modifiers.HasFlag(Modifiers.Shift))
        {
            cmd.ScrollVertical(-wheelDelta * (float)Config.TracksVerticalScrollSpeed);
        }
        // Horizontal scroll (default), direction inverted
        else
        {
            cmd.ScrollHorizontal(wheelDelta * (float)Config.TracksHorizontalScrollSpeed);
        }

        // The viewport moved under a stationary pointer: the content-space anchor now maps to a
        // different local position, so the rubber band + live selection must be rebuilt.
        if (_marqueeActive && TimelineContext.Instance.ActiveCanvas is { } canvas)
        {
            _lastRaw = p; // the pointer position of this very event (moves can be coalesced)
            RebuildMarquee(canvas, _lastRaw);
            canvas.Invalidate();
        }

        // Same for the scrub: the frame under a stationary pointer changed.
        if (_scrubActive && TimelineContext.Instance.ActiveCanvas is { } scrubCanvas)
        {
            ApplyScrub(scrubCanvas, _lastRaw);
            scrubCanvas.Invalidate();
        }
    }

    public void Drag(InputPhase phase, InputContext ctx)
    {
        switch (phase)
        {
            case InputPhase.Begin:
                // A press on the ruler scrubs the playhead; anywhere else it may start a marquee
                if (!BeginScrub(ctx))
                    BeginMarquee(ctx);
                break;
            case InputPhase.Update:
                if (_scrubActive) UpdateScrub(ctx);
                else UpdateMarquee(ctx);
                break;
            case InputPhase.End:
                if (_scrubActive) EndScrub(ctx);
                else EndMarquee(ctx);
                break;
            case InputPhase.Cancel:
                if (_scrubActive) CancelScrub();
                else CancelMarquee();
                break;
        }
    }

    public void ContextMenu(InputContext ctx)
    {
        // A right-click on an entry of an open menu belongs to the menu, not to the timeline underneath it
        if (ContextMenuInput.IsOverMenu(ctx))
            return;

        if (TimelineContext.Instance.ActiveCanvas is not { } canvas || !TryGetCanvasLocalPoint(ctx, out Point p))
            return;

        var hit = canvas.HitTest((float)p.X, (float)p.Y);
        if (hit.IsRuler)
            TimelineMenus.ShowRuler(ctx.ScreenPoint);
        else if (TimelineContext.Instance.SelectType == TimelineSelectType.Gap && hit.IsGap && hit.Gap is { } gap && !gap.Track.IsLocked && TimelineContext.Instance.SelectedTool == TimelineTool.Selection)
        {
            // A right-click on a gap that is not part of the selection selects it first (like clips)
            if (!TimelineEditor.Gaps.IsSelected(gap))
            {
                SelectGapOnly(gap);
                canvas.Invalidate();
            }
            TimelineMenus.ShowGap(ctx.ScreenPoint);
        }
        else if (TimelineContext.Instance.SelectType == TimelineSelectType.Cut && TimelineContext.Instance.SelectedTool == TimelineTool.Selection && CutUnder(hit) is { } cut)
        {
            // A right-click on a cut that is not part of the selection selects it first (like clips)
            if (!TimelineEditor.Cuts.IsSelected(cut))
            {
                ClickCut(cut, Modifiers.None);
                canvas.Invalidate();
            }
            TimelineMenus.ShowCut(ctx.ScreenPoint);
        }
        else if (hit.IsTrack || hit.IsGap)
            TimelineMenus.ShowCanvas(ctx.ScreenPoint); // empty lane space; clips, transitions and markers have their own menus
    }

    public bool Shortcut(ShortcutAction action)
    {
        if (action is ShortcutAction.CancelDrag or ShortcutAction.CancelInteraction)
        {
            if (_scrubActive)
            {
                CancelScrub();
                return true;
            }

            if (_marqueePending || _marqueeActive)
            {
                CancelMarquee();
                return true;
            }

            return false;
        }

        // Selected gaps: Delete / Ripple Delete (R, Del, Backspace, Shift+R, Shift+Del) close them, Deselect clears them.
        // Gaps and clips are never selected together, so there is no ambiguity with the clip commands.
        if (_marqueePending || _marqueeActive || _scrubActive)
            return false;

        // Selected cuts: Delete / Ripple Delete join the clips on both sides again (uncut), Deselect clears them.
        if (action is ShortcutAction.Delete or ShortcutAction.RippleDelete or ShortcutAction.DeselectAll
            && TimelineEditor.Cuts.GetSelected().Count > 0)
        {
            if (action == ShortcutAction.DeselectAll)
                TimelineEditor.Cuts.Deselect();
            else
                ((ITimelineCommands)TimelineCommands.Instance).DeleteCuts();

            TimelineContext.Instance.ActiveCanvas?.Invalidate();
            return true;
        }

        if (action is ShortcutAction.Delete or ShortcutAction.RippleDelete or ShortcutAction.DeselectAll
            && TimelineEditor.Gaps.GetSelected().Count > 0)
        {
            if (action == ShortcutAction.DeselectAll)
                TimelineEditor.Gaps.Deselect();
            else
                ((ITimelineCommands)TimelineCommands.Instance).CloseGaps();

            TimelineContext.Instance.ActiveCanvas?.Invalidate();
            return true;
        }

        return false;
    }

    // =====================================================================
    // PLAYHEAD SCRUB
    //
    // Press on the ruler -> the needle jumps to the pointer and follows it. While dragging only the
    // view state (IsScrubbing / PlayheadFramePreview) and a TimelineScrubSession change; the engine is
    // touched exactly once, on release (a ChangeTracker transaction snapshots every clip, far too heavy
    // to run per mouse-move). Escape restores the original position.
    // =====================================================================

    private bool BeginScrub(InputContext ctx)
    {
        ResetScrubState();

        if (ctx.Button != MouseButton.Primary)
            return false;

        if (TimelineContext.Instance.ActiveCanvas is not { } canvas || !TryGetCanvasLocalPoint(ctx, out Point p))
            return false;

        if (!canvas.HitTest((float)p.X, (float)p.Y).IsRuler)
            return false;

        // Scrubbing takes over from playback (otherwise the playback tick would fight the pointer)
        PlaybackManager.Instance.StopPlayback();

        var timeline = TimelineContext.Instance.ActiveTimeline!;
        _scrubTimeline = timeline;
        _scrubStartFrame = timeline.PlayheadPosition;
        _scrubActive = true;
        _scrubSnapHeld = ctx.Modifiers.HasFlag(Modifiers.Ctrl);
        _lastRaw = p;

        // Capture so Escape (CancelDrag) can reach us, and move events keep coming past the canvas edge
        InputDispatcher.Instance.CaptureDrag(this);

        ApplyScrub(canvas, p);
        canvas.Invalidate();
        return true;
    }

    private void UpdateScrub(InputContext ctx)
    {
        if (TimelineContext.Instance.ActiveCanvas is not { } canvas || !TryGetCanvasPointUnchecked(ctx, out Point raw))
            return;

        _lastRaw = raw;
        _scrubSnapHeld = ctx.Modifiers.HasFlag(Modifiers.Ctrl);

        // Pointer at / beyond the left or right edge scrolls the viewport, then the frame is re-derived
        AutoScrollHorizontal((float)raw.X, canvas.State);
        ApplyScrub(canvas, raw);
        canvas.Invalidate();
    }

    private void EndScrub(InputContext ctx)
    {
        var canvas = TimelineContext.Instance.ActiveCanvas;

        // Honour the release position (it may differ from the last move event)
        _scrubSnapHeld = ctx.Modifiers.HasFlag(Modifiers.Ctrl);
        if (canvas != null && TryGetCanvasPointUnchecked(ctx, out Point raw))
            ApplyScrub(canvas, raw);

        int frame = _scrubFrame;

        ClearScrubVisuals();
        SessionManager.Instance.End();
        ResetScrubState();

        // The single engine write of the whole gesture
        PlaybackManager.Instance.SetPlayheadFrame(frame);
        canvas?.Invalidate();
    }

    private void CancelScrub()
    {
        if (!_scrubActive)
            return;

        int startFrame = _scrubStartFrame;

        ClearScrubVisuals();
        SessionManager.Instance.Cancel();
        ResetScrubState();
        if (TimelineContext.Instance.SelectionFollowsPlayhead)
            ApplyFollowPlayheadDuringScrub(startFrame);
        TimelineContext.Instance.ActiveCanvas?.Invalidate();
    }

    /// <summary>
    /// Maps the pointer to a frame (clamped to the viewport, never negative) and publishes it as the preview.
    /// While Ctrl is held the frame is pulled onto the nearest snap target (clip edge, marker, work area, frame 0) within a few pixels.
    /// </summary>
    private void ApplyScrub(ITimelineCanvas canvas, Point raw)
    {
        var state = canvas.State;
        float x = Math.Clamp((float)raw.X, 0f, (float)canvas.ViewportWidth);
        float rawFrame = canvas.LocalXToFrame(x);
        int frame = Math.Max(0, (int)MathF.Round(rawFrame));

        _scrubGuide.Clear();
        if (_scrubSnapHeld && state.Zoom > 0f)
        {
            _scrubSnap ??= SnapSession.CreateForPlayhead(_scrubTimeline ?? state.Timeline);
            if (_scrubSnap.NearestTo(rawFrame, SnapSession.ThresholdPx / state.Zoom) is int target)
            {
                frame = Math.Max(0, target);
                _scrubGuide.Add(frame);
            }
        }
        if (state.IsScrubbing
            && state.PlayheadFramePreview == frame
            && state.SnapGuideFrames.Count == _scrubGuide.Count
            && (_scrubGuide.Count == 0 || state.SnapGuideFrames[0] == _scrubGuide[0]))
        {
            return;
        }

        state.SnapGuideFrames = _scrubGuide; // empty = no guide line

        _scrubFrame = frame;
        state.PlayheadFramePreview = frame;
        state.IsScrubbing = true;

        if (_scrubTimeline != null)
            SessionManager.Instance.Update(new TimelineScrubSession(_scrubTimeline, _scrubStartFrame, frame));

        if (TimelineContext.Instance.SelectionFollowsPlayhead)
            ApplyFollowPlayheadDuringScrub(frame);
    }

    private static void ApplyFollowPlayheadDuringScrub(int frame)
    {
        if (TimelineEditor.Clips.SelectAtPlayhead(frame))
        {
            if (TimelineEditor.Transitions.GetSelected().Count > 0)
                TimelineEditor.Transitions.Deselect();
            if (TimelineEditor.Markers.GetSelected().Count > 0)
                TimelineEditor.Markers.Deselect();
        }
    }

    private static void ClearScrubVisuals()
    {
        if (TimelineContext.Instance.ActiveCanvas is { } canvas)
        {
            canvas.State.IsScrubbing = false;
            canvas.State.SnapGuideFrames = [];
        }
    }

    private void ResetScrubState()
    {
        _scrubActive = false;
        _scrubTimeline = null;
        _scrubStartFrame = 0;
        _scrubFrame = 0;
        _scrubSnapHeld = false;
        _scrubSnap = null;
        _scrubGuide.Clear();
    }

    internal static void AutoScrollHorizontal(float rawX, TimelineViewState state)
    {
        var cmd = TimelineCommands.Instance;

        if (rawX < AutoScrollMargin)
            cmd.ScrollHorizontal(-HorizontalScrollAmount(AutoScrollMargin - rawX));
        else if (rawX > state.ViewportWidth - AutoScrollMargin)
            cmd.ScrollHorizontal(HorizontalScrollAmount(rawX - (state.ViewportWidth - AutoScrollMargin)));
    }

    // Horizontal edge auto-scroll tuning (time-based, like the vertical one)
    private const float HorizontalScrollMinSpeed = 60f; // px / s right at the edge zone
    private const float HorizontalScrollMaxSpeed = 500f; // px / s when the pointer is far past the edge
    private static long _lastHorizontalScrollTicks;

    /// <summary>Pixels to scroll horizontally for this call: speed (by how far the pointer is past the edge zone) x time since the last call.</summary>
    private static float HorizontalScrollAmount(float overshoot)
    {
        long now = Stopwatch.GetTimestamp();
        double dt = (now - _lastHorizontalScrollTicks) / (double)Stopwatch.Frequency;
        _lastHorizontalScrollTicks = now;
        if (dt > VerticalScrollMaxGap)
            dt = VerticalScrollFirstStep; // a new gesture (or the pointer rested): don't jump
        dt = Math.Min(dt, VerticalScrollMaxStepTime);

        float speed = Math.Clamp(overshoot * 8f, HorizontalScrollMinSpeed, HorizontalScrollMaxSpeed);
        return (float)(speed * dt);
    }

    /// <summary>
    /// The modifiers the marquee selection logic sees: whatever is held, minus the Shift / Ctrl that was pressed
    /// mid-drag just to scroll / zoom with the wheel (until it is released again).
    /// </summary>
    private Modifiers EffectiveMarqueeModifiers(Modifiers held)
    {
        _wheelModifiers &= held; // released keys stop being "wheel modifiers"
        return held & ~_wheelModifiers;
    }

    private static float AutoScrollStep(float overshoot) => Math.Clamp(overshoot * 0.5f, 4f, AutoScrollMaxStep);

    // =====================================================================
    // MARQUEE SELECT
    // =====================================================================

    private void BeginMarquee(InputContext ctx)
    {
        ResetMarqueeState();

        if (ctx.Button != MouseButton.Primary) return;

        if (TimelineContext.Instance.ActiveCanvas is not { } canvas || !TryGetCanvasLocalPoint(ctx, out Point p))
            return;

        // What the band selects depends on the tool: the Selection tool follows the select type (clips / edges / gaps),
        // Slip, Slide, Ripple edit and Rate stretch always select whole clips, Rolling edit always selects clip edges.
        // Other tools have no marquee.
        var tool = TimelineContext.Instance.SelectedTool;
        TimelineSelectType? marqueeType = tool switch
        {
            TimelineTool.Selection => TimelineContext.Instance.SelectType,
            TimelineTool.Slip or TimelineTool.Slide or TimelineTool.RippleEdit or TimelineTool.RateStretch => TimelineSelectType.FullClip,
            TimelineTool.RollingEdit => TimelineSelectType.ClipEdges,
            _ => null,
        };
        if (marqueeType is not { } selectType) return;

        var hit = canvas.HitTest((float)p.X, (float)p.Y);
        // Empty lane space (the strip above the top track, the area below the last one) starts a marquee too
        bool emptyLane = hit.TargetType == CanvasHitTargetType.None;

        // Rolling edit: the band may also start over a clip, which is more convenient than hunting for empty space. Only a
        // press on a cut (a clip edge with a touching clip behind it) belongs to the tool, which rolls it instead.
        bool overClip =
            tool == TimelineTool.RollingEdit
            && hit.IsClip
            && hit.ClipHit is { } clipHit
            && (clipHit.Edge is not { } pressedEdge || ClipOperations.GetRollingCuts([clipHit.Clip], pressedEdge).Count == 0);

        // Ripple edit: same, but ANY clip edge belongs to the tool (it trims that edge); only a press on a clip body or on
        // an edge of a locked track (edge zones are never reported there) starts the band
        if (tool == TimelineTool.RippleEdit && hit.IsClip && hit.ClipHit is { Edge: null })
            overClip = true;

        // Rate stretch: same, but only an edge of a clip it can stretch belongs to the tool (an image, text, ... edge has
        // nothing to stretch, so a press there starts the band too)
        if (tool == TimelineTool.RateStretch && hit.IsClip && hit.ClipHit is { } stretchHit
            && (stretchHit.Edge is null || !ClipOperations.CanRateStretch(stretchHit.Clip)))
            overClip = true;

        // Cut mode: cuts sit between touching clips, so the band may start over a clip too (a press ON a cut selects that cut)
        if (tool == TimelineTool.Selection && selectType == TimelineSelectType.Cut && hit.IsClip)
            overClip = true;

        if (!hit.IsTrack && !hit.IsGap && !emptyLane && !overClip) return;

        _gapMode = selectType == TimelineSelectType.Gap;
        _pressedGap = _gapMode && hit.IsGap && hit.Gap is { } pressed && !pressed.Track.IsLocked ? pressed : null;
        _cutMode = selectType == TimelineSelectType.Cut;
        _pressedCut = _cutMode && tool == TimelineTool.Selection ? CutUnder(hit) : null;
        _marqueeModifiers = ctx.Modifiers;
        _pressModifiers = ctx.Modifiers;
        _wheelModifiers = Modifiers.None;
        _edgeMode = selectType == TimelineSelectType.ClipEdges;
        _cutEdgesOnly = tool == TimelineTool.RollingEdit;
        _marqueeTimeline = TimelineContext.Instance.ActiveTimeline!;
        _pressLocal = p;
        _anchorFrame = canvas.LocalXToFrame((float)p.X);
        _anchorContentY = (float)p.Y + canvas.State.ScrollOffsetY;
        _marqueePending = true;
    }

    private void UpdateMarquee(InputContext ctx)
    {
        if (!_marqueePending && !_marqueeActive)
            return;

        using var selectLogUpdate = SelectLog.Begin("Marquee.Update");

        if (TimelineContext.Instance.ActiveCanvas is not { } canvas || !TryGetCanvasPointUnchecked(ctx, out Point raw))
            return;

        _marqueeModifiers = EffectiveMarqueeModifiers(ctx.Modifiers); // modifiers may change mid-drag
        _lastRaw = raw;

        // 1. Promote pending -> active once the cursor has moved far enough
        if (_marqueePending)
        {
            double dx = raw.X - _pressLocal.X;
            double dy = raw.Y - _pressLocal.Y;
            if (dx * dx + dy * dy < MarqueeDragThreshold * MarqueeDragThreshold)
                return;

            _marqueePending = false;
            _marqueeActive = true;
            SelectLog.GestureBegin("Marquee");

            // Selection at the start of the drag; Shift (add) / Ctrl (toggle) can be pressed mid-drag
            var selectedAtStart = TimelineEditor.Clips.GetSelected();
            _baseSelection.Clear();
            _baseSelection.EnsureCapacity(selectedAtStart.Count);
            for (int i = 0; i < selectedAtStart.Count; i++)
                _baseSelection.Add(selectedAtStart[i]);
            _gapBase.Clear();
            if (_gapMode)
                _gapBase.AddRange(TimelineEditor.Gaps.GetSelected());
            _cutBase.Clear();
            if (_cutMode)
                _cutBase.AddRange(TimelineEditor.Cuts.GetSelected());
        }

        // 2. Edge auto-scroll (fires while the pointer moves outside / near the canvas edge)
        using (SelectLog.Begin("Marquee.AutoScroll"))
            AutoScroll(raw, canvas.State);

        // 3. Rebuild the rubber band + live selection preview
        RebuildMarquee(canvas, raw);

        using (SelectLog.Begin("Marquee.Invalidate"))
            canvas.Invalidate();
    }

    /// <summary>
    /// Recomputes the rubber band (canvas-local) from the content-space anchor and the given pointer
    /// position, then refreshes the live selection preview. Must be re-run whenever the pointer moves
    /// OR the viewport scrolls/zooms underneath it.
    /// </summary>
    private void RebuildMarquee(ITimelineCanvas canvas, Point raw)
    {
        using var selectLogRebuild = SelectLog.Begin("Marquee.Rebuild");
        var state = canvas.State;

        float vw = (float)canvas.ViewportWidth;
        float vh = (float)canvas.ViewportHeight;
        float curX = Math.Clamp((float)raw.X, 0f, vw);
        // The pointer end stays inside the lane area (below the ruler). The anchor end is deliberately NOT clamped:
        // it is a fixed content-space point that may be scrolled out of view, and the band still extends to it.
        float curY = Math.Clamp((float)raw.Y, TimelineLayout.RulerHeightLogical, MathF.Max(vh, TimelineLayout.RulerHeightLogical));
        float anchorX = canvas.FrameToLocalX(_anchorFrame);
        float anchorY = _anchorContentY - state.ScrollOffsetY;
        var rect = new CanvasRect(anchorX, anchorY, curX, curY);

        // Frame range under the band (edge selection tests clip.Start / clip.End against it)
        _marqueeMinFrame = canvas.LocalXToFrame(rect.MinX);
        _marqueeMaxFrame = canvas.LocalXToFrame(rect.MaxX);

        // 4. Live preview: resolve the would-be selection and tint the view states only
        if (_gapMode)
        {
            GetGapsInRect(canvas, rect, _gapHits);
            ResolveGapSelection();
            state.GapViewState = [.. _gapFinal.Select(g => new GapViewState { Model = g })];
        }
        else if (_cutMode)
        {
            GetCutsInRect(canvas, rect, _cutHits);
            ResolveCutSelection();
            state.CutViewState = [.. _cutFinal.Select(c => new CutViewState { Model = c })];
        }
        else
        {
            using (SelectLog.Begin("Marquee.GetClipsInRect"))
                canvas.GetClipsInRect(rect, _hits);
            using (SelectLog.Begin("Marquee.ResolveSelection"))
                ResolveSelection(_hits);
            using (SelectLog.Begin("Marquee.ApplyPreview"))
                ApplyPreview(state);
        }

        state.ActiveMarquee = rect;
        if (_marqueeTimeline != null)
        {
            List<Clip>? preview;
            using (SelectLog.Begin("Marquee.PreviewSelectedClips"))
                preview = _gapMode || _cutMode ? null : PreviewSelectedClips(_marqueeTimeline);
            using (SelectLog.Begin("Marquee.SessionManager.Update"))
                SessionManager.Instance.Update(new MarqueeDragSession(_marqueeTimeline, rect, preview));
        }
    }

    /// <summary>The clips the band selects as it is now (what the commit will select), in timeline order. The Effect Controls panel follows this live.</summary>
    private List<Clip> PreviewSelectedClips(Timeline timeline)
    {
        var result = new List<Clip>();
        for (int t = 0; t < timeline.Tracks.Count; t++)
        {
            List<Clip> trackClips = timeline.Tracks[t].Clips;
            for (int i = 0; i < trackClips.Count; i++)
            {
                if (ResolveType(trackClips[i]) != ClipSelectType.None)
                    result.Add(trackClips[i]);
            }
        }
        return result;
    }

    private void EndMarquee(InputContext ctx)
    {
        bool wasMarqueeActive = _marqueeActive;
        if (wasMarqueeActive)
            SelectLog.Touch();
        using (SelectLog.Begin("Marquee.Release"))
            EndMarqueeCore(ctx);
        if (wasMarqueeActive)
            SelectLog.GestureEnd("released");
    }

    private void EndMarqueeCore(InputContext ctx)
    {
        bool wasActive = _marqueeActive;
        bool wasPending = _marqueePending;
        var mods = EffectiveMarqueeModifiers(ctx.Modifiers);

        // Commit exactly what is under the pointer on release (like the scrub does), not the last move event's preview
        if (wasActive && TimelineContext.Instance.ActiveCanvas is { } endCanvas && TryGetCanvasPointUnchecked(ctx, out Point endRaw))
        {
            _marqueeModifiers = mods;
            _lastRaw = endRaw;
            RebuildMarquee(endCanvas, endRaw);
        }

        if (wasActive && _gapMode)
        {
            // Gap marquee: the clips / markers / transitions make way for the gaps (they are never selected together)
            List<Gap> final = [.. _gapFinal];
            ClearMarqueeVisuals();
            if (final.Count > 0)
            {
                if (TimelineEditor.Clips.GetSelected().Count > 0)
                    TimelineEditor.Clips.Deselect();
                MarkerInteractions.ClearSelection();
                DeselectTransitions();
            }
            TimelineEditor.Gaps.Select(final);
            SessionManager.Instance.End();
        }
        else if (wasActive && _cutMode)
        {
            // Cut marquee: the clips / gaps / markers / transitions make way for the cuts (they are never selected together)
            List<Cut> finalCuts = [.. _cutFinal];
            ClearMarqueeVisuals();
            if (finalCuts.Count > 0)
            {
                if (TimelineEditor.Clips.GetSelected().Count > 0)
                    TimelineEditor.Clips.Deselect();
                TimelineEditor.Gaps.Deselect();
                MarkerInteractions.ClearSelection();
                DeselectTransitions();
            }
            TimelineEditor.Cuts.Select(finalCuts);
            SessionManager.Instance.End();
        }
        else if (wasActive)
        {
            // Commit the already-resolved selection in a single engine change
            var changes = new List<SelectClip>();
            // Same clips and order as Clips.GetAll(), without copying all of them into a temporary list first
            if (TimelineContext.Instance.ActiveTimeline is { } active)
            {
                for (int t = 0; t < active.Tracks.Count; t++)
                {
                    List<Clip> trackClips = active.Tracks[t].Clips;
                    for (int i = 0; i < trackClips.Count; i++)
                    {
                        var clip = trackClips[i];
                        var target = ResolveType(clip);
                        if (clip.SelectType != target)
                            changes.Add(new SelectClip(clip, target));
                    }
                }
            }

            SelectLog.Note(() => $"release commits {changes.Count} clip selection changes");
            ClearMarqueeVisuals();

            // The marquee selects clips: a replacing marquee drops the gap selection, an extending one keeps it
            // only when it adds nothing (gaps and clips are never selected together)
            if (!mods.HasFlag(Modifiers.Shift) && !mods.HasFlag(Modifiers.Ctrl) || changes.Count > 0)
            {
                TimelineEditor.Gaps.Deselect();
                TimelineEditor.Cuts.Deselect();
            }

            if (changes.Count > 0)
            {
                using (SelectLog.Begin("Marquee.Release.Clips.Select"))
                    TimelineEditor.Clips.Select(changes);
            }
            if (changes.Count > 0 && !mods.HasFlag(Modifiers.Shift))
            {
                MarkerInteractions.ClearSelection();
                DeselectTransitions();
            }
            SessionManager.Instance.End();
        }
        else if (wasPending)
        {
            if (_pressedGap != null)
            {
                // Click on a gap: plain = only this gap, Shift = add it, Ctrl = toggle it
                ClickGap(_pressedGap, mods);
            }
            else if (_pressedCut != null)
            {
                // Click on a cut: plain = only this cut, Shift = add it, Ctrl = toggle it
                ClickCut(_pressedCut, mods);
            }
            // Plain click on empty space: clear the selection (unless extending it)
            else if (!mods.HasFlag(Modifiers.Shift) && !mods.HasFlag(Modifiers.Ctrl))
            {
                TimelineEditor.Clips.Deselect();
                TimelineEditor.Gaps.Deselect();
                TimelineEditor.Cuts.Deselect();
                MarkerInteractions.ClearSelection();
                DeselectTransitions();
            }
        }

        ResetMarqueeState();
        TimelineContext.Instance.ActiveCanvas?.Invalidate();
    }

    /// <summary>Clicking away from a selected transition (empty lane / gap, or a replacing marquee) deselects it too.</summary>
    private static void DeselectTransitions()
    {
        if (TimelineEditor.Transitions.GetSelected().Count > 0)
            TimelineEditor.Transitions.Deselect();
    }

    // ---- gap selection --------------------------------------------------

    /// <summary>
    /// Gaps are selected like clips: a plain click selects only that gap, Shift adds it, Ctrl toggles it, so any
    /// number of gaps (also on different tracks) can be collected before one Delete / Ripple Delete closes them all.
    /// A gap selection replaces clip / marker / transition selections, since the delete keys act on one kind at a time.
    /// </summary>
    private static void ClickGap(Gap gap, Modifiers mods)
    {
        bool shift = mods.HasFlag(Modifiers.Shift);
        bool ctrl = mods.HasFlag(Modifiers.Ctrl);

        // Whatever else was selected makes way for the gaps
        if (TimelineEditor.Clips.GetSelected().Count > 0)
            TimelineEditor.Clips.Deselect();
        MarkerInteractions.ClearSelection();
        DeselectTransitions();

        if (ctrl)
            TimelineEditor.Gaps.Toggle(gap);
        else if (shift)
            TimelineEditor.Gaps.Add([gap]);
        else
            TimelineEditor.Gaps.Select([gap]);
    }

    private static void SelectGapOnly(Gap gap) => ClickGap(gap, Modifiers.None);

    /// <summary>The gaps of unlocked tracks that the band touches (same content-space maths as the clip marquee).</summary>
    private static void GetGapsInRect(ITimelineCanvas canvas, CanvasRect rect, List<Gap> results)
    {
        results.Clear();

        var state = canvas.State;
        // Not clamped to the lane area: the part of the band scrolled out of view still covers those tracks
        float minY = rect.MinY + state.ScrollOffsetY;
        float maxY = rect.MaxY + state.ScrollOffsetY;
        float minFrame = canvas.LocalXToFrame(rect.MinX);
        float maxFrame = canvas.LocalXToFrame(rect.MaxX);

        var all = TimelineEditor.Gaps.GetAll();
        var tracks = state.Tracks;
        for (int i = 0; i < tracks.Count; i++)
        {
            Track track = tracks[i].Model;
            if (track.IsLocked)
                continue;

            float top = canvas.TrackIndexToLocalY(track.Index);
            float bottom = top + (float)tracks[i].Height;
            if (top >= maxY || bottom <= minY)
                continue;

            for (int g = 0; g < all.Count; g++)
            {
                Gap gap = all[g];
                if (ReferenceEquals(gap.Track, track) && gap.End > minFrame && gap.Start < maxFrame)
                    results.Add(gap);
            }
        }
    }

    /// <summary>Marquee gap selection: none = replace, Shift = add, Ctrl = toggle (relative to the selection at drag start).</summary>
    private void ResolveGapSelection()
    {
        _gapFinal.Clear();

        bool shift = _marqueeModifiers.HasFlag(Modifiers.Shift);
        bool ctrl = _marqueeModifiers.HasFlag(Modifiers.Ctrl);

        if (shift || ctrl)
            _gapFinal.AddRange(_gapBase);

        for (int i = 0; i < _gapHits.Count; i++)
        {
            Gap hit = _gapHits[i];
            int existing = _gapFinal.FindIndex(g => g.Matches(hit));
            if (existing < 0)
                _gapFinal.Add(hit);
            else if (ctrl && !shift)
                _gapFinal.RemoveAt(existing);
        }
    }

    // ---- cut selection --------------------------------------------------

    /// <summary>
    /// The deletable cut a press at this hit would select: the pointer is on a clip edge, a touching clip is behind it and
    /// the two are the halves of one split clip that was never changed since. Null otherwise. A clip too short to have two
    /// separate edge zones gives the edge nearer to the pointer.
    /// </summary>
    internal static Cut? CutUnder(TimelineCanvasHit hit)
    {
        if (!hit.IsClip || hit.ClipHit is not { } clipHit || clipHit.Edge is null)
            return null;

        Clip clip = clipHit.Clip;
        ClipEdge edge = Math.Abs(hit.Frame - clip.Start) <= Math.Abs(hit.Frame - clip.End) ? ClipEdge.Head : ClipEdge.Tail;
        return TimelineEditor.Cuts.GetAt(clip, edge);
    }

    /// <summary>
    /// Cuts are selected like gaps: a plain click selects only that cut, Shift adds it, Ctrl toggles it, so any number of
    /// cuts (also on different tracks) can be collected before one Delete joins them all. A cut selection replaces clip /
    /// gap / marker / transition selections, since the delete keys act on one kind at a time.
    /// </summary>
    private static void ClickCut(Cut cut, Modifiers mods)
    {
        bool shift = mods.HasFlag(Modifiers.Shift);
        bool ctrl = mods.HasFlag(Modifiers.Ctrl);

        // Whatever else was selected makes way for the cuts
        if (TimelineEditor.Clips.GetSelected().Count > 0)
            TimelineEditor.Clips.Deselect();
        TimelineEditor.Gaps.Deselect();
        MarkerInteractions.ClearSelection();
        DeselectTransitions();

        if (ctrl)
            TimelineEditor.Cuts.Toggle(cut);
        else if (shift)
            TimelineEditor.Cuts.Add([cut]);
        else
            TimelineEditor.Cuts.Select([cut]);
    }

    /// <summary>The deletable cuts of unlocked tracks whose edit point lies inside the band (same content-space maths as the gap band).</summary>
    private static void GetCutsInRect(ITimelineCanvas canvas, CanvasRect rect, List<Cut> results)
    {
        results.Clear();

        var state = canvas.State;
        // Not clamped to the lane area: the part of the band scrolled out of view still covers those tracks
        float minY = rect.MinY + state.ScrollOffsetY;
        float maxY = rect.MaxY + state.ScrollOffsetY;
        float minFrame = canvas.LocalXToFrame(rect.MinX);
        float maxFrame = canvas.LocalXToFrame(rect.MaxX);

        var all = TimelineEditor.Cuts.GetAll();
        var tracks = state.Tracks;
        for (int i = 0; i < tracks.Count; i++)
        {
            Track track = tracks[i].Model;
            if (track.IsLocked)
                continue;

            float top = canvas.TrackIndexToLocalY(track.Index);
            float bottom = top + (float)tracks[i].Height;
            if (top >= maxY || bottom <= minY)
                continue;

            for (int k = 0; k < all.Count; k++)
            {
                if (ReferenceEquals(all[k].Track, track) && all[k].Frame >= minFrame && all[k].Frame <= maxFrame)
                    results.Add(all[k]);
            }
        }
    }

    /// <summary>Marquee cut selection: none = replace, Shift = add, Ctrl = toggle (relative to the selection at drag start).</summary>
    private void ResolveCutSelection()
    {
        _cutFinal.Clear();

        bool shift = _marqueeModifiers.HasFlag(Modifiers.Shift);
        bool ctrl = _marqueeModifiers.HasFlag(Modifiers.Ctrl);

        if (shift || ctrl)
            _cutFinal.AddRange(_cutBase);

        for (int i = 0; i < _cutHits.Count; i++)
        {
            Cut hit = _cutHits[i];
            int existing = _cutFinal.FindIndex(c => c.Matches(hit));
            if (existing < 0)
                _cutFinal.Add(hit);
            else if (ctrl && !shift)
                _cutFinal.RemoveAt(existing);
        }
    }

    private void CancelMarquee()
    {
        if (!_marqueePending && !_marqueeActive)
            return;

        bool wasActive = _marqueeActive;
        ClearMarqueeVisuals();
        if (wasActive)
        {
            SessionManager.Instance.Cancel();
            SelectLog.GestureEnd("cancelled");
        }

        ResetMarqueeState();
        TimelineContext.Instance.ActiveCanvas?.Invalidate();
    }

    // ---- selection resolution -------------------------------------------

    /// <summary>
    /// The mode (TimelineSelectType, switched by a command) decides WHAT is selected, the modifiers decide HOW:
    /// none = replace the selection · Shift = add to it · Ctrl = toggle (FullClip mode only).
    /// FullClip: every clip touched by the band.  ClipEdges: a clip's head / tail when its start / end frame is inside the band.
    /// </summary>
    private void ResolveSelection(List<Clip> hits)
    {
        _finalSelection.Clear();
        _edgeTypes.Clear();

        bool shift = _marqueeModifiers.HasFlag(Modifiers.Shift);
        bool ctrl = _marqueeModifiers.HasFlag(Modifiers.Ctrl);

        if (_edgeMode)
        {
            for (int i = 0; i < hits.Count; i++)
            {
                Clip clip = hits[i];
                bool head = clip.Start >= _marqueeMinFrame && clip.Start <= _marqueeMaxFrame;
                bool tail = clip.End >= _marqueeMinFrame && clip.End <= _marqueeMaxFrame;

                // Rolling edit: an edge with a gap (or nothing) behind it, or on a locked track, is not a cut: not selectable
                if (_cutEdgesOnly)
                {
                    head = head && ClipOperations.GetRollingCuts([clip], ClipEdge.Head).Count > 0;
                    tail = tail && ClipOperations.GetRollingCuts([clip], ClipEdge.Tail).Count > 0;
                }

                if (head || tail)
                    _edgeTypes[clip] = head && tail ? ClipSelectType.Edges : head ? ClipSelectType.Head : ClipSelectType.Tail;
            }
            return;
        }

        if (shift || ctrl)
            _finalSelection.UnionWith(_baseSelection);

        // Linked / grouped clips are picked together: resolve the whole link / group here, so the result (and the
        // preview) already contains the partners. Otherwise a replacing marquee over one clip of an already selected
        // link would only report the partner as "deselect" (the clip itself is unchanged and therefore not reported),
        // and the engine's link expansion would turn that into deselecting the whole link.
        hits = ExpandHitsToLinkedAndGrouped(hits);

        for (int i = 0; i < hits.Count; i++)
        {
            Clip clip = hits[i];
            if (ctrl && !shift)
            {
                if (!_finalSelection.Remove(clip))
                    _finalSelection.Add(clip);
            }
            else
                _finalSelection.Add(clip);
        }
    }

    /// <summary>The hits plus every other clip sharing a LinkId / GroupId with one of them (clips of locked tracks cannot be selected, so they are left out).</summary>
    private List<Clip> ExpandHitsToLinkedAndGrouped(List<Clip> hits)
    {
        HashSet<int>? links = null;
        HashSet<int>? groups = null;
        for (int i = 0; i < hits.Count; i++)
        {
            if (hits[i].LinkId is int link)
                (links ??= []).Add(link);
            if (hits[i].GroupId is int group)
                (groups ??= []).Add(group);
        }

        if (links == null && groups == null)
            return hits;

        _expandedHits.Clear();
        _expandedHits.AddRange(hits);
        HashSet<Clip> seen = [.. hits];

        if (TimelineContext.Instance.ActiveTimeline is { } timeline)
        {
            for (int t = 0; t < timeline.Tracks.Count; t++)
            {
                if (timeline.Tracks[t].IsLocked)
                    continue;

                List<Clip> trackClips = timeline.Tracks[t].Clips;
                for (int i = 0; i < trackClips.Count; i++)
                {
                    Clip clip = trackClips[i];
                    bool partner = (clip.LinkId is int l && links != null && links.Contains(l))
                                   || (clip.GroupId is int g && groups != null && groups.Contains(g));
                    if (partner && seen.Add(clip))
                        _expandedHits.Add(clip);
                }
            }
        }

        return _expandedHits;
    }

    /// <summary>The select type a clip gets from the current marquee (the model is untouched until the marquee is committed).</summary>
    private ClipSelectType ResolveType(Clip clip)
    {
        if (!_edgeMode)
            return _finalSelection.Contains(clip) ? ClipSelectType.Full : ClipSelectType.None;

        _edgeTypes.TryGetValue(clip, out ClipSelectType edges);
        ClipSelectType current = clip.SelectType;

        bool shift = _marqueeModifiers.HasFlag(Modifiers.Shift);
        bool ctrl = _marqueeModifiers.HasFlag(Modifiers.Ctrl);

        // none = replace, Shift = add edges, Ctrl = toggle edges. With Shift / Ctrl a clip that has no edge inside
        // the band keeps whatever it had (a Full clip must not turn into Edges, nothing gets deselected).
        if (shift || ctrl)
        {
            if (edges == ClipSelectType.None)
                return current;
            return shift ? MergeSelectTypes(current, edges) : ToggleSelectTypes(current, edges);
        }

        return edges;
    }

    /// <summary>Flips the edges in <paramref name="edges"/> on the current selection (Head / Tail bits).</summary>
    internal static ClipSelectType ToggleSelectTypes(ClipSelectType current, ClipSelectType edges)
    {
        int mask = EdgeMask(current) ^ EdgeMask(edges);
        return mask switch
        {
            1 => ClipSelectType.Head,
            2 => ClipSelectType.Tail,
            3 => ClipSelectType.Edges,
            _ => ClipSelectType.None,
        };
    }

    private static int EdgeMask(ClipSelectType type) => type switch
    {
        ClipSelectType.Head => 1,
        ClipSelectType.Tail => 2,
        ClipSelectType.Full or ClipSelectType.Edges => 3,
        _ => 0,
    };

    internal static ClipSelectType MergeSelectTypes(ClipSelectType a, ClipSelectType b)
    {
        if (a == ClipSelectType.None)
            return b;
        if (b == ClipSelectType.None)
            return a;
        if (a == ClipSelectType.Full || b == ClipSelectType.Full)
            return ClipSelectType.Full;

        bool head = a is ClipSelectType.Head or ClipSelectType.Edges || b is ClipSelectType.Head or ClipSelectType.Edges;
        bool tail = a is ClipSelectType.Tail or ClipSelectType.Edges || b is ClipSelectType.Tail or ClipSelectType.Edges;
        return head && tail ? ClipSelectType.Edges : head ? ClipSelectType.Head : ClipSelectType.Tail;
    }

    private void ApplyPreview(TimelineViewState state)
    {
        var views = state.Clips;
        for (int i = 0; i < views.Count; i++)
        {
            var v = views[i];
            v.ClipHighlightArea = ResolveType(v.Model);
        }
    }

    private void ClearMarqueeVisuals()
    {
        var canvas = TimelineContext.Instance.ActiveCanvas;
        if (canvas == null)
            return;

        canvas.State.ActiveMarquee = null;
        canvas.State.GapViewState = [.. TimelineEditor.Gaps.GetSelected().Select(g => new GapViewState { Model = g })];
        canvas.State.CutViewState = [.. TimelineEditor.Cuts.GetSelected().Select(c => new CutViewState { Model = c })];

        // Drop the preview tint; the engine's Refresh re-syncs anything that really changed
        var views = canvas.State.Clips;
        for (int i = 0; i < views.Count; i++)
            views[i].ClipHighlightArea = views[i].Model.SelectType;
    }

    private void ResetMarqueeState()
    {
        _marqueePending = false;
        _marqueeActive = false;
        _pressModifiers = Modifiers.None;
        _wheelModifiers = Modifiers.None;
        _pressedGap = null;
        _gapMode = false;
        _cutEdgesOnly = false;
        _gapBase.Clear();
        _gapHits.Clear();
        _gapFinal.Clear();
        _pressedCut = null;
        _cutMode = false;
        _cutBase.Clear();
        _cutHits.Clear();
        _cutFinal.Clear();
        _marqueeTimeline = null;
        _baseSelection.Clear();
        _finalSelection.Clear();
        _edgeTypes.Clear();
        _hits.Clear();
        _expandedHits.Clear();
    }

    internal static void AutoScroll(Point raw, TimelineViewState state)
    {
        var cmd = TimelineCommands.Instance;

        if (raw.X < AutoScrollMargin)
            cmd.ScrollHorizontal(-HorizontalScrollAmount(AutoScrollMargin - (float)raw.X));
        else if (raw.X > state.ViewportWidth - AutoScrollMargin)
            cmd.ScrollHorizontal(HorizontalScrollAmount((float)raw.X - (state.ViewportWidth - AutoScrollMargin)));

        // Vertical: time-based (px per second), so it does not depend on how often the pointer / the drag timer calls
        // this (a high-polling mouse used to scroll the tracks by up to 40 px per event).
        long now = Stopwatch.GetTimestamp();
        double dt = (now - _lastVerticalScrollTicks) / (double)Stopwatch.Frequency;
        _lastVerticalScrollTicks = now;
        if (dt > VerticalScrollMaxGap)
            dt = VerticalScrollFirstStep; // a new gesture (or the pointer rested): don't jump
        dt = Math.Min(dt, VerticalScrollMaxStepTime);

        float topEdge = TimelineLayout.RulerHeightLogical + AutoScrollMargin;
        if (raw.Y < topEdge)
            cmd.ScrollVertical(-(float)(VerticalScrollSpeed(topEdge - (float)raw.Y) * dt));
        else if (raw.Y > state.ViewportHeight - AutoScrollMargin)
            cmd.ScrollVertical((float)(VerticalScrollSpeed((float)raw.Y - (state.ViewportHeight - AutoScrollMargin)) * dt));
    }

    // Vertical edge auto-scroll tuning
    private const float VerticalScrollMinSpeed = 30f; // px / s right at the edge zone
    private const float VerticalScrollMaxSpeed = 300f; // px / s when the pointer is far past the edge
    private const double VerticalScrollMaxGap = 0.1; // s without a call = the scroll was idle
    private const double VerticalScrollFirstStep = 0.016; // s of scrolling credited on the first call
    private const double VerticalScrollMaxStepTime = 0.05; // s: cap one step after a hitch
    private static long _lastVerticalScrollTicks;

    private static float VerticalScrollSpeed(float overshoot) =>
        Math.Clamp(overshoot * 6f, VerticalScrollMinSpeed, VerticalScrollMaxSpeed);

    // =====================================================================

    /// <summary>Canvas-local pointer position; false when the pointer is outside the canvas.</summary>
    internal static bool TryGetCanvasLocalPoint(InputContext ctx, out Point local)
    {
        local = default;

        if (!TryGetCanvasPointUnchecked(ctx, out Point p))
            return false;

        var canvas = (Control)TimelineContext.Instance.ActiveCanvas!;
        if (p.X < 0 || p.Y < 0 || p.X > canvas.Bounds.Width || p.Y > canvas.Bounds.Height)
            return false;

        local = p;
        return true;
    }

    /// <summary>
    /// Pointer over the track headers column (left of the canvas, same rows): the wheel still scrolls / zooms the timeline.
    /// Returns the position in canvas-local coordinates (negative X).
    /// </summary>
    private static bool TryGetSidebarPoint(InputContext ctx, out Point local)
    {
        local = default;

        if (!TryGetCanvasPointUnchecked(ctx, out Point p) || TimelineContext.Instance.ActiveCanvas is not Control canvas)
            return false;

        const double MaxSidebarWidth = 600;
        if (p.X >= 0 || p.X < -MaxSidebarWidth || p.Y < 0 || p.Y > canvas.Bounds.Height)
            return false;

        local = p;
        return true;
    }

    /// <summary>Canvas-local pointer position WITHOUT the inside-the-canvas check (lets a drag continue past the edges).</summary>
    internal static bool TryGetCanvasPointUnchecked(InputContext ctx, out Point local)
    {
        local = default;

        if (TimelineContext.Instance.ActiveCanvas is not Control canvas)
            return false;

        var top = TopLevel.GetTopLevel(canvas);
        if (top is null)
            return false;

        // The context's position is relative to the window that raised the event; another window (e.g. the marker
        // options dialog) must never be mistaken for the timeline.
        if (InputDispatcher.Instance.ActiveTopLevel is { } active && !ReferenceEquals(active, top))
            return false;

        var pt = top.TranslatePoint(new Point(ctx.ScreenPoint.X, ctx.ScreenPoint.Y), canvas);
        if (pt is not { } p)
            return false;

        local = p;
        return true;
    }
}