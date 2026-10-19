namespace SparkyEdit.TimelinePanel.Features;

using Avalonia;
using SparkyEdit.Features;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;

/// <summary>
/// Slide tool: dragging a clip moves it along its track while its content and length stay the same. The clips next
/// to it give way: the neighbour in front of it is trimmed, the one behind it is extended, so the total length of the
/// track does not change and no gap is opened (see <see cref="ClipOperations.GetSlideLimits"/> for the exact rules).
///
/// Press   : on a clip. An unselected clip becomes the selection (plain = only this clip, Shift / Ctrl = add); a
///           clip that is already selected keeps the whole selection, so a multi-selection slides together.
/// Drag    : after a small threshold the clip follows the pointer. Every selected clip, and the clips linked to
///           them (the audio of a video clip), slides by the SAME distance, which is limited by what every one of
///           their neighbours can give. Only the view state changes while dragging (the clips and their neighbours are
///           previewed with the values <see cref="ClipOperations.GetSlideResults"/> will commit, plus a
///           ClipSlideSession), so the committed Slide can never differ from the preview.
/// Release : exactly one engine Slide. Escape cancels and nothing has changed.
///
/// Clips on locked tracks are left alone. The pointer is tracked in content space (frame), so wheel scrolling and
/// zooming keep the clip under the cursor.
/// </summary>
public sealed class SlideInteractions : IInputListener, ISingleton<SlideInteractions>
{
    public static SlideInteractions Instance { get; } = new();

    private const double DragThreshold = 4.0; // logical px before a press becomes a drag

    private bool _pending; // pressed on a clip, threshold not crossed yet
    private bool _active; // the clips follow the pointer
    private Point _pressLocal;
    private Point _lastRaw; // last canvas-local pointer position (unclamped)
    private float _anchorFrame; // frame under the pointer at press (float, content space)
    private Clip? _pressedClip;

    private readonly List<Clip> _clips = [];
    private readonly List<ClipViewState> _previewed = []; // every view currently showing a preview (sliders + neighbours)
    private int _minDelta; // the committed delta stays inside [min, max]
    private int _maxDelta;
    private int _frameDelta;

    private SlideInteractions() { }

    private static bool IsSlideTool => TimelineContext.Instance.SelectedTool == TimelineTool.Slide;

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
            ApplySlide(canvas, _lastRaw, force: true);
            canvas.Invalidate();
        }
    }

    // =====================================================================
    // Press
    // =====================================================================

    private void Begin(InputContext ctx)
    {
        Reset();

        if (ctx.Button != MouseButton.Primary || !IsSlideTool)
            return;

        if (TimelineContext.Instance.ActiveCanvas is not { } canvas || !TimelineInput.TryGetCanvasLocalPoint(ctx, out Point p))
            return;

        // No select type check: this tool decides what its marquee selects itself (see TimelineInput.BeginMarquee)

        var hit = canvas.HitTest((float)p.X, (float)p.Y);

        // The whole clip counts, its edges included (no trimming with this tool)
        if (!hit.IsClip || hit.Clip is not { } clip)
            return;

        if (!ClipOperations.CanSlide(clip))
            return;

        bool shift = ctx.Modifiers.HasFlag(Modifiers.Shift);
        bool ctrl = ctx.Modifiers.HasFlag(Modifiers.Ctrl);

        // Gaps and clips are never selected together
        TimelineEditor.Gaps.Deselect();

        // An unselected clip becomes the selection; an already selected one keeps the current (multi-)selection
        if (clip.SelectType == ClipSelectType.None)
        {
            List<SelectClip> changes = [];
            if (!shift && !ctrl)
            {
                var selected = TimelineEditor.Clips.GetSelected();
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

        _pressedClip = clip;
        _pressLocal = p;
        _lastRaw = p;
        _anchorFrame = canvas.LocalXToFrame((float)p.X);
        _pending = true;

        // The press made the hover state go empty (a drag owns the pointer): keep the slide cursor for the gesture
        TimelineCursorController.Instance.BeginGesture(TimelineCursor.Slide);

        // Capture: Escape (CancelDrag) reaches us and moves / release keep coming past the canvas edge
        InputDispatcher.Instance.CaptureDrag(this);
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

        if (_pending)
        {
            double dx = raw.X - _pressLocal.X;
            double dy = raw.Y - _pressLocal.Y;
            if (dx * dx + dy * dy < DragThreshold * DragThreshold)
                return;

            if (!StartSlide(canvas))
            {
                // Nothing can slide: behave like a plain click that never turns into a drag
                _pending = false;
                return;
            }
        }

        ApplySlide(canvas, raw, force: false);
        canvas.Invalidate();
    }

    /// <summary>Builds the sliding set (selection + linked partners) and enters the active state.</summary>
    private bool StartSlide(ITimelineCanvas canvas)
    {
        var set = new HashSet<Clip>(TimelineEditor.Clips.GetSelected());

        if (_pressedClip != null)
            set.Add(_pressedClip);

        // Linked clips (e.g. the audio of a video clip) slide with their partners to stay in sync
        HashSet<int> linkIds = [];
        foreach (var c in set)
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
                    set.Add(all[i]);
            }
        }

        set.RemoveWhere(c => !ClipOperations.CanSlide(c));

        _clips.Clear();
        _clips.AddRange(set);
        _previewed.Clear();

        // One shared range: the whole set moves together, so the tightest neighbour decides
        (_minDelta, _maxDelta) = ClipOperations.GetSlideLimits(_clips);

        // Nothing can move (no room on either side)
        if (_clips.Count == 0 || (_minDelta == 0 && _maxDelta == 0))
            return false;

        _frameDelta = 0;
        _pending = false;
        _active = true;

        canvas.State.IsPreview = true;
        SessionManager.Instance.Start(new ClipSlideSession(_clips, 0));
        return true;
    }

    /// <summary>Maps the pointer to a frame delta and publishes it as preview + session.</summary>
    private void ApplySlide(ITimelineCanvas canvas, Point raw, bool force)
    {
        float curFrame = canvas.LocalXToFrame((float)raw.X);
        int requested = (int)MathF.Round(curFrame - _anchorFrame);
        int delta = Math.Clamp(requested, _minDelta, _maxDelta);

        if (!force && delta == _frameDelta)
            return;

        _frameDelta = delta;

        // Start from a clean slate: a neighbour that is no longer affected goes back to its real values
        ClearViews();

        if (delta != 0)
        {
            // The very values the engine will commit: the sliding clips and the neighbours trimmed / extended
            var results = ClipOperations.GetSlideResults(_clips, delta);
            for (int i = 0; i < results.Count; i++)
            {
                var r = results[i];
                if (!ClipSync.Instance.TryGetView(r.Clip, out var view))
                    continue;

                view.IsPreview = true;
                view.IsDragging = false;
                view.IsResizing = true; // drawn as a ghost at the preview position, on its own track
                view.ResizeEdge = null;
                view.ResizeAtLimit = false;
                view.IsDeletePreview = false;
                view.TrackIndexPreview = r.Clip.Track.Index;
                view.StartFramePreview = r.Start;
                view.EndFramePreview = r.Start + r.Duration;
                view.SourceInPreview = r.SourceIn;
                _previewed.Add(view);
            }
        }

        SessionManager.Instance.Update(new ClipSlideSession(_clips, delta));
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
            if (canvas != null && TimelineInput.TryGetCanvasPointUnchecked(ctx, out Point raw))
                ApplySlide(canvas, raw, force: false);

            int delta = _frameDelta;
            var clips = new List<Clip>(_clips);

            ClearPreview(canvas);
            SessionManager.Instance.End();
            Reset();

            if (delta != 0)
                CommitSlide(clips, delta);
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

    private static void CommitSlide(List<Clip> clips, int delta)
    {
        try
        {
            // The one engine write of the whole gesture (a single StateChange)
            TimelineEditor.Clips.Slide(clips, delta);
        }
        catch (Exception ex)
        {
            NotificationPortal.Instance.Show(
                new Notification
                {
                    Type = NotificationType.Error,
                    Title = "Could not slide clips",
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
        }

        _previewed.Clear();
    }

    private void ClearPreview(ITimelineCanvas? canvas)
    {
        ClearViews();

        if (canvas != null)
            canvas.State.IsPreview = false;
    }

    private void Reset()
    {
        _pending = false;
        _active = false;
        _pressedClip = null;
        _frameDelta = 0;
        _minDelta = 0;
        _maxDelta = 0;
        _clips.Clear();
        _previewed.Clear();
    }
}
