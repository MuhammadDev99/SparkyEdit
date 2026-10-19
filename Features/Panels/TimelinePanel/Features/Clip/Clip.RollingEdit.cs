namespace SparkyEdit.TimelinePanel.Features;

using Avalonia;
using SparkyEdit.Features;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;

/// <summary>
/// Rolling edit tool: dragging a cut (the edit point between two touching clips) moves it left or right. The clip on
/// one side is trimmed by exactly as much as the clip on the other side is extended, so nothing else moves and the
/// track keeps its length (see <see cref="ClipOperations.GetRollingLimits"/> for the exact limits).
///
/// Press   : on a clip edge that touches another clip (the edge zone on either side of the cut works). A cut that is not
///           selected yet becomes the selection (its two clips get the cut edges, Shift / Ctrl add to the current
///           selection). A press on a cut that is already selected keeps the selection. A press anywhere else (empty space, a
///           clip body, an edge with a gap behind it) is not ours: it starts the marquee, see TimelineInput.BeginMarquee.
/// Drag    : after a small threshold the pressed cut follows the pointer, and so does EVERY selected cut (a marquee over
///           several edges, a clip between two cuts just shifts) and the cuts of the clips linked to the pressed clip
///           (the audio of a video clip): they all roll by the SAME distance, limited by what every clip involved can
///           give. Only the view state changes while dragging (both clips of each cut are previewed
///           with the values <see cref="ClipOperations.GetRollingResults"/> will commit, plus a ClipRollingEditSession),
///           so the committed RollingEdit can never differ from the preview. The edge glow turns red when the pointer
///           asks for more than a clip can give.
/// Snapping: while dragging, the dragged cut is pulled onto nearby snap targets (frame 0, playhead, work area, markers and the
///           edges of clips that do not touch a rolled cut, see <see cref="SnapSession"/>) and an amber guide shows where it
///           landed. Holding Ctrl while dragging ignores snapping.
/// Release : exactly one engine RollingEdit. Escape cancels and nothing has changed.
///
/// The pointer is tracked in content space (frame), so wheel scrolling and zooming keep the cut under the cursor.
/// </summary>
public sealed class RollingEditInteractions : IInputListener, ISingleton<RollingEditInteractions>
{
    public static RollingEditInteractions Instance { get; } = new();

    private readonly EdgeSnap _snap = new(); // magnetic snapping of the dragged edge (Ctrl ignores it)
    private const double DragThreshold = 2.0; // logical px before a press becomes a drag

    private bool _pending; // pressed on a cut, threshold not crossed yet
    private bool _active; // the cut follows the pointer
    private Point _pressLocal;
    private Point _lastRaw; // last canvas-local pointer position (unclamped)
    private float _anchorFrame; // frame under the pointer at press (float, content space)
    private ClipEdge _edge; // which edge of every clip in _clips is the cut

    private readonly List<Clip> _clips = []; // the clips whose _edge is the cut (the left clips for Tail, the right ones for Head)
    private readonly List<RollingCut> _cuts = [];
    private readonly List<ClipViewState> _previewed = []; // every view currently showing a preview
    private int _minDelta; // the committed delta stays inside [min, max]
    private int _maxDelta;
    private int _frameDelta;

    private RollingEditInteractions() { }

    private static bool IsRollingTool => TimelineContext.Instance.SelectedTool == TimelineTool.RollingEdit;

    // =====================================================================
    // IInputListener
    // =====================================================================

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
        // the frame under the stationary pointer changed.
        if (_active && TimelineContext.Instance.ActiveCanvas is { } canvas)
        {
            ApplyRoll(canvas, _lastRaw, force: true);
            canvas.Invalidate();
        }
    }

    // =====================================================================
    // Press
    // =====================================================================

    private void Begin(InputContext ctx)
    {
        Reset();

        if (ctx.Button != MouseButton.Primary || !IsRollingTool)
            return;

        if (TimelineContext.Instance.ActiveCanvas is not { } canvas || !TimelineInput.TryGetCanvasLocalPoint(ctx, out Point p))
            return;

        // No select type check: this tool decides what its marquee selects itself (see TimelineInput.BeginMarquee)

        var hit = canvas.HitTest((float)p.X, (float)p.Y);

        // Only a clip edge counts (the edge zones are never reported on a locked track)
        if (!hit.IsClip || hit.ClipHit is not { Edge: { } edge } clipHit)
            return;

        Clip pressed = clipHit.Clip;

        // The pressed edge has to be a cut: a touching clip on the other side of it
        if (ClipOperations.GetRollingCuts([pressed], edge).Count == 0)
            return;

        // The cuts under the press: the pressed one, and the cuts of the linked clips (the audio of a video clip)
        HashSet<Clip> set = [pressed];
        if (pressed.LinkId is int linkId)
        {
            var all = TimelineEditor.Clips.GetAll();
            for (int i = 0; i < all.Count; i++)
            {
                if (all[i].LinkId == linkId)
                    set.Add(all[i]);
            }
        }

        List<RollingCut> pressedCuts = ClipOperations.GetRollingCuts([.. set], edge);
        RollingCut pressedCut = ClipOperations.GetRollingCuts([pressed], edge)[0];

        bool shift = ctx.Modifiers.HasFlag(Modifiers.Shift);
        bool ctrl = ctx.Modifiers.HasFlag(Modifiers.Ctrl);

        // Gaps and clips are never selected together
        TimelineEditor.Gaps.Deselect();

        // A press on a cut that is already selected keeps the selection: every selected cut rolls with it
        if (!GetSelectedCuts().Contains(pressedCut))
        {
            // Otherwise the pressed cut (and its linked cuts) become the selection (Tail on the left clip, Head on the right
            // one); a clip that sits in two cuts gets both edges. Shift / Ctrl add to the current selection.
            Dictionary<Clip, ClipSelectType> types = [];
            if (!shift && !ctrl)
            {
                var selected = TimelineEditor.Clips.GetSelected();
                for (int i = 0; i < selected.Count; i++)
                    types[selected[i]] = ClipSelectType.None;
            }

            for (int i = 0; i < pressedCuts.Count; i++)
            {
                AddType(types, pressedCuts[i].Left, ClipSelectType.Tail);
                AddType(types, pressedCuts[i].Right, ClipSelectType.Head);
            }

            List<SelectClip> changes = [];
            foreach (var (clip, type) in types)
                changes.Add(new SelectClip(clip, type));
            TimelineEditor.Clips.Select(changes);

            if (!shift && !ctrl)
            {
                TransitionInteractions.ClearSelection();
                MarkerInteractions.ClearSelection();
            }
        }

        // Every selected cut rolls, plus the pressed cut and its linked cuts (they may not be selected)
        _cuts.AddRange(GetSelectedCuts());
        for (int i = 0; i < pressedCuts.Count; i++)
        {
            if (!_cuts.Contains(pressedCuts[i]))
                _cuts.Add(pressedCuts[i]);
        }

        // The engine call and the session name a cut by its left clip's tail
        _edge = ClipEdge.Tail;
        _clips.Clear();
        for (int i = 0; i < _cuts.Count; i++)
            _clips.Add(_cuts[i].Left);

        (_minDelta, _maxDelta) = ClipOperations.GetRollingLimits(_cuts);

        _pressLocal = p;
        _lastRaw = p;
        _anchorFrame = canvas.LocalXToFrame((float)p.X);
        _pending = true;

        // The press made the hover state go empty (a drag owns the pointer): keep the rolling cursor for the gesture
        TimelineCursorController.Instance.BeginGesture(TimelineCursor.RollingEdit);

        // Capture: Escape (CancelDrag) reaches us and moves / release keep coming past the canvas edge
        InputDispatcher.Instance.CaptureDrag(this);
    }

    /// <summary>A clip that sits in two cuts gets both edges (Head from one, Tail from the other).</summary>
    private static void AddType(Dictionary<Clip, ClipSelectType> types, Clip clip, ClipSelectType type)
    {
        types[clip] = types.TryGetValue(clip, out var current) ? TimelineInput.MergeSelectTypes(current, type) : type;
    }

    /// <summary>
    /// The cuts the selected clip edges stand for: a selected tail is the cut with the clip touching it, a selected head
    /// the cut with the clip touching it from the front. Edges that are not a cut (a gap behind them) are not rolled.
    /// </summary>
    private static List<RollingCut> GetSelectedCuts()
    {
        List<Clip> tails = [];
        List<Clip> heads = [];

        var selected = TimelineEditor.Clips.GetSelected();
        for (int i = 0; i < selected.Count; i++)
        {
            Clip c = selected[i];
            if (c.SelectType is ClipSelectType.Tail or ClipSelectType.Edges)
                tails.Add(c);
            if (c.SelectType is ClipSelectType.Head or ClipSelectType.Edges)
                heads.Add(c);
        }

        List<RollingCut> cuts = ClipOperations.GetRollingCuts(tails, ClipEdge.Tail);
        foreach (var cut in ClipOperations.GetRollingCuts(heads, ClipEdge.Head))
        {
            if (!cuts.Contains(cut))
                cuts.Add(cut);
        }

        return cuts;
    }

    // =====================================================================
    // Drag
    // =====================================================================

    private void Update(InputContext ctx)
    {
        if (!_pending && !_active)
            return;

        if (TimelineContext.Instance.ActiveCanvas is not { } canvas || !TimelineInput.TryGetCanvasPointUnchecked(ctx, out Point raw))
            return;

        _lastRaw = raw;
        _snap.Bypass = ctx.Modifiers.HasFlag(Modifiers.Ctrl);

        if (_pending)
        {
            double dx = raw.X - _pressLocal.X;
            double dy = raw.Y - _pressLocal.Y;
            if (dx * dx + dy * dy < DragThreshold * DragThreshold)
                return;

            _pending = false;
            _active = true;
            _frameDelta = 0;

            canvas.State.IsPreview = true;

            // The rolled cuts are what gets pulled onto a target; the clips on both sides of them are no targets
            HashSet<Clip> cutClips = [];
            List<int> cutFrames = [];
            for (int i = 0; i < _cuts.Count; i++)
            {
                cutClips.Add(_cuts[i].Left);
                cutClips.Add(_cuts[i].Right);
                cutFrames.Add(_cuts[i].Left.End);
            }

            _snap.Begin(canvas, cutClips, cutFrames);
            SessionManager.Instance.Start(new ClipRollingEditSession(_clips, _edge, 0));
        }

        ApplyRoll(canvas, raw, force: false);
        canvas.Invalidate();
    }

    /// <summary>Maps the pointer to a frame delta and publishes it as preview + session.</summary>
    private void ApplyRoll(ITimelineCanvas canvas, Point raw, bool force)
    {
        float curFrame = canvas.LocalXToFrame((float)raw.X);
        int requested = (int)MathF.Round(curFrame - _anchorFrame); // where the pointer wants the cut, before any limit
        int clamped = Math.Clamp(requested, _minDelta, _maxDelta);
        bool atLimit = requested != clamped; // the pointer asks for more than the clips can give: red edge
        int delta = _snap.Apply(canvas, clamped, _minDelta, _maxDelta); // magnetic snapping (Ctrl bypasses it)

        if (!force && delta == _frameDelta && atLimit == _atLimit)
            return;

        _frameDelta = delta;
        _atLimit = atLimit;

        // Start from a clean slate: the previewed views go back to their real values first
        ClearViews();

        // The very values the engine will commit: both clips of every cut
        var results = ClipOperations.GetRollingResults(_cuts, delta);
        if (results.Count == 0 && atLimit)
        {
            // Pinned at a limit with nothing to preview: stay normal clips, just the red cut edges
            for (int i = 0; i < _cuts.Count; i++)
            {
                MarkAtLimit(_cuts[i].Left, ClipEdge.Tail);
                MarkAtLimit(_cuts[i].Right, ClipEdge.Head);
            }
        }

        for (int i = 0; i < results.Count; i++)
        {
            var r = results[i];
            if (!ClipSync.Instance.TryGetView(r.Clip, out var view))
                continue;

            view.IsPreview = true;
            view.IsDragging = false;
            view.IsResizing = true; // drawn as a ghost at the preview position, on its own track
            view.IsDeletePreview = false;
            view.ResizeAtLimit = atLimit;
            view.TrackIndexPreview = r.Clip.Track.Index;
            view.StartFramePreview = r.Start;
            view.EndFramePreview = r.Start + r.Duration;
            view.SourceInPreview = r.SourceIn;
            view.ResizeEdge = ResizeEdgeOf(r.Clip);
            _previewed.Add(view);
        }

        SessionManager.Instance.Update(new ClipRollingEditSession(_clips, _edge, delta));
    }

    private bool _atLimit;

    /// <summary>The edge of a previewed clip that is the cut (a clip in two cuts shows its pressed edge).</summary>
    private ClipEdge? ResizeEdgeOf(Clip clip)
    {
        for (int i = 0; i < _cuts.Count; i++)
        {
            if (_cuts[i].Left == clip)
                return ClipEdge.Tail;
            if (_cuts[i].Right == clip)
                return ClipEdge.Head;
        }

        return null;
    }

    /// <summary>A clip that cannot move at all still shows the red edge (it stays a normal clip, no ghost).</summary>
    private void MarkAtLimit(Clip clip, ClipEdge edge)
    {
        if (!ClipSync.Instance.TryGetView(clip, out var view))
            return;

        view.IsPreview = false;
        view.IsResizing = true;
        view.IsDragging = false;
        view.ResizeAtLimit = true;
        view.ResizeEdge = edge;
        _previewed.Add(view);
    }

    // =====================================================================
    // Release / cancel
    // =====================================================================

    private void End(InputContext ctx)
    {
        var canvas = TimelineContext.Instance.ActiveCanvas;

        if (_active)
        {
            // Honour the release position (it may differ from the last move event)
            _snap.Bypass = ctx.Modifiers.HasFlag(Modifiers.Ctrl);
            if (canvas != null && TimelineInput.TryGetCanvasPointUnchecked(ctx, out Point raw))
                ApplyRoll(canvas, raw, force: false);

            int delta = _frameDelta;
            var clips = new List<Clip>(_clips);
            ClipEdge edge = _edge;

            ClearPreview(canvas);
            SessionManager.Instance.End();
            Reset();

            if (delta != 0)
                CommitRoll(clips, edge, delta);
        }
        else if (_pending)
        {
            // A click without a drag: just the (already applied) selection
            Reset();
        }

        canvas?.Invalidate();
        TimelineHoverState.Instance.Refresh();
        TimelineCursorController.Instance.EndGesture();
    }

    private void Cancel()
    {
        if (!_pending && !_active)
            return;

        bool wasActive = _active;
        ClearPreview(TimelineContext.Instance.ActiveCanvas);
        if (wasActive)
            SessionManager.Instance.Cancel();

        Reset();
        TimelineContext.Instance.ActiveCanvas?.Invalidate();
        TimelineHoverState.Instance.Refresh();
        TimelineCursorController.Instance.EndGesture();
    }

    private static void CommitRoll(List<Clip> clips, ClipEdge edge, int delta)
    {
        try
        {
            // The one engine write of the whole gesture (a single StateChange)
            TimelineEditor.Clips.RollingEdit(clips, edge, delta);
        }
        catch (Exception ex)
        {
            NotificationPortal.Instance.Show(
                new Notification
                {
                    Type = NotificationType.Error,
                    Title = "Could not roll the edit",
                    Content = ex.Message,
                    DurationMs = 6000,
                }
            );
        }
    }

    private void ClearViews()
    {
        for (int i = 0; i < _previewed.Count; i++)
        {
            var view = _previewed[i];
            view.IsPreview = false;
            view.IsDragging = false;
            view.IsResizing = false;
            view.ResizeAtLimit = false;
            view.ResizeEdge = null;
        }

        _previewed.Clear();
    }

    private void ClearPreview(ITimelineCanvas? canvas)
    {
        _snap.Clear(canvas);
        ClearViews();

        if (canvas != null)
            canvas.State.IsPreview = false;
    }

    private void Reset()
    {
        _snap.Reset();
        _pending = false;
        _active = false;
        _atLimit = false;
        _frameDelta = 0;
        _minDelta = 0;
        _maxDelta = 0;
        _edge = ClipEdge.Tail;
        _clips.Clear();
        _cuts.Clear();
        _previewed.Clear();
    }
}
