namespace SparkyEdit.TimelinePanel.Features;

using Avalonia;
using SparkyEdit.Features;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;

/// <summary>
/// Slip tool: dragging a clip moves the content inside it (its source in / out points) while the clip keeps its
/// position and length on the timeline.
///
/// Press   : on a clip. An unselected clip becomes the selection (plain = only this clip, Shift / Ctrl = add); a
///           clip that is already selected keeps the whole selection, so a multi-selection slips together.
/// Drag    : after a small threshold the content follows the pointer. Every selected clip, and the clips linked to
///           them (the audio of a video clip), slips by the SAME pointer distance. Each clip is limited by its own
///           source (never before the start / past the end of the media, see <see cref="ClipOperations.GetSlipLimits"/>):
///           a clip with no room left stays put while the others keep slipping. Only the view state changes while
///           dragging (the clip is previewed with its new in-point + a ClipSlipSession), so the committed Slip can
///           never differ from the preview.
/// Release : exactly one engine Slip. Escape cancels and nothing has changed.
///
/// Clips that have no source range to slip (images, text, adjustment layers ...) and clips on locked tracks are
/// left alone. Dragging right shows earlier material, dragging left later material (the content follows the
/// pointer). The pointer is tracked in content space (frame), so wheel scrolling and zooming keep the content
/// under the cursor.
/// </summary>
public sealed class SlipInteractions : IInputListener, ISingleton<SlipInteractions>
{
    public static SlipInteractions Instance { get; } = new();

    private const double DragThreshold = 4.0; // logical px before a press becomes a drag

    private bool _pending; // pressed on a clip, threshold not crossed yet
    private bool _active; // the content is following the pointer
    private Point _pressLocal;
    private Point _lastRaw; // last canvas-local pointer position (unclamped)
    private float _anchorFrame; // frame under the pointer at press (float, content space)
    private Clip? _pressedClip;

    private readonly List<Clip> _clips = [];
    private readonly List<ClipViewState?> _views = [];
    private int _minDelta; // widest range any clip can slip (the committed delta stays inside it)
    private int _maxDelta;
    private int _frameDelta;

    private SlipInteractions() { }

    private static bool IsSlipTool => TimelineContext.Instance.SelectedTool == TimelineTool.Slip;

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
            ApplySlip(canvas, _lastRaw, force: true);
            canvas.Invalidate();
        }
    }

    // =====================================================================
    // Press
    // =====================================================================

    private void Begin(InputContext ctx)
    {
        Reset();

        if (ctx.Button != MouseButton.Primary || !IsSlipTool)
            return;

        if (TimelineContext.Instance.ActiveCanvas is not { } canvas || !TimelineInput.TryGetCanvasLocalPoint(ctx, out Point p))
            return;

        // Gap / Edges select types are for selecting only: no editing
        if (!canvas.State.CanEditClips)
            return;

        var hit = canvas.HitTest((float)p.X, (float)p.Y);

        // The whole clip counts, its edges included (no trimming with this tool)
        if (!hit.IsClip || hit.Clip is not { } clip)
            return;

        if (clip.Track.IsLocked || !ClipOperations.CanSlip(clip))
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

        // The press made the hover state go empty (a drag owns the pointer): keep the slip cursor for the gesture
        TimelineCursorController.Instance.BeginGesture(TimelineCursor.Slip);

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

            if (!StartSlip(canvas))
            {
                // Nothing can slip: behave like a plain click that never turns into a drag
                _pending = false;
                return;
            }
        }

        ApplySlip(canvas, raw, force: false);
        canvas.Invalidate();
    }

    /// <summary>Builds the slipping set (selection + linked partners) and enters the active state.</summary>
    private bool StartSlip(ITimelineCanvas canvas)
    {
        var set = new HashSet<Clip>(TimelineEditor.Clips.GetSelected());

        if (_pressedClip != null)
            set.Add(_pressedClip);

        // Linked clips (e.g. the audio of a video clip) slip with their partners to stay in sync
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

        set.RemoveWhere(c => c.Track == null || c.Track.IsLocked || !ClipOperations.CanSlip(c));

        // Skip clips that cannot slip at all (no room on either side)
        _clips.Clear();
        _views.Clear();
        _minDelta = 0;
        _maxDelta = 0;

        foreach (var c in set)
        {
            var (min, max) = ClipOperations.GetSlipLimits(c);
            if (min == 0 && max == 0)
                continue;

            _clips.Add(c);
            _views.Add(ClipSync.Instance.TryGetView(c, out var view) ? view : null);
            _minDelta = Math.Min(_minDelta, min);
            _maxDelta = Math.Max(_maxDelta, max);
        }

        if (_clips.Count == 0)
            return false;

        _frameDelta = 0;
        _pending = false;
        _active = true;

        canvas.State.IsPreview = true;
        SessionManager.Instance.Start(new ClipSlipSession(_clips, 0));
        return true;
    }

    /// <summary>Maps the pointer to a frame delta and publishes it as preview + session.</summary>
    private void ApplySlip(ITimelineCanvas canvas, Point raw, bool force)
    {
        float curFrame = canvas.LocalXToFrame((float)raw.X);
        int requested = (int)MathF.Round(curFrame - _anchorFrame);
        int delta = Math.Clamp(requested, _minDelta, _maxDelta);

        if (!force && delta == _frameDelta)
            return;

        _frameDelta = delta;

        for (int i = 0; i < _clips.Count; i++)
        {
            var view = _views[i];
            if (view == null)
                continue;

            var clip = _clips[i];

            // The clip itself does not move: only its in-point does (each clip limited by its own source)
            view.IsPreview = true;
            view.IsDragging = false;
            view.IsResizing = false;
            view.StartFramePreview = clip.Start;
            view.EndFramePreview = clip.End;
            view.TrackIndexPreview = clip.Track.Index;
            view.SourceInPreview = ClipOperations.GetSlippedSourceIn(clip, delta);
        }

        SessionManager.Instance.Update(new ClipSlipSession(_clips, delta));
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
                ApplySlip(canvas, raw, force: false);

            int delta = _frameDelta;
            var clips = new List<Clip>(_clips);

            ClearPreview(canvas);
            SessionManager.Instance.End();
            Reset();

            if (delta != 0)
                CommitSlip(clips, delta);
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

    private static void CommitSlip(List<Clip> clips, int delta)
    {
        try
        {
            // The one engine write of the whole gesture (a single StateChange)
            TimelineEditor.Clips.Slip(clips, delta);
        }
        catch (Exception ex)
        {
            NotificationPortal.Instance.Show(
                new Notification
                {
                    Type = NotificationType.Error,
                    Title = "Could not slip clips",
                    Content = ex.Message,
                    DurationMs = 6000,
                }
            );
        }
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
            view.IsResizing = false;
        }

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
        _views.Clear();
    }
}
