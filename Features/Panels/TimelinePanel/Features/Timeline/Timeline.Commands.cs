namespace SparkyEdit.TimelinePanel.Features;

using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;

public partial class TimelineCommands : ITimelineCommands, ISingleton<TimelineCommands>
{
    public static TimelineCommands Instance { get; } = new();

    public static Action<float>? OnVerticalScrollChanged { get; set; }

    /// <summary>
    /// Raised while a clip drag hovers above the top track: the number of not-yet-existing tracks being previewed
    /// (0 when the preview ends). The track headers column uses it to stay aligned with the lanes.
    /// </summary>
    public static Action<int>? OnPreviewTracksChanged { get; set; }

    // ==========================================
    // DYNAMIC ZOOM LIMITS
    // ==========================================

    public static (float MinZoom, float MaxZoom) GetZoomLimits(TimelineViewState state)
    {
        float viewportW = state.ViewportWidth > 0.0f ? state.ViewportWidth : 1280.0f;

        // 1. Max Zoom-In: Exactly 10 frames fill the entire viewport width
        int minFrames = Math.Max(1, Config.MaxZoomTimelineFrames);
        float maxZoom = viewportW / minFrames;

        // 2. Max Zoom-Out: (Last clip frame + 30% headroom) fills the entire viewport width
        int? lastFrame = TimelineEditor.Timeline.GetLastClipFrame();
        double baseFrames = (lastFrame.HasValue && lastFrame.Value > 0)
            ? lastFrame.Value
            : Config.EmptyTimelineFrames;

        double headroom = Config.MaxZoomTimelineHeadroom > 0 ? Config.MaxZoomTimelineHeadroom : 1.30;
        float totalFramesWithHeadroom = MathF.Max(minFrames, (float)Math.Ceiling(baseFrames * headroom));

        float minZoom = viewportW / totalFramesWithHeadroom;

        if (minZoom > maxZoom)
            minZoom = maxZoom;

        return (minZoom, maxZoom);
    }

    /// <summary>Scrollable timeline length in frames: last clip (or the empty-timeline default) plus headroom, expanded by whole pages when the playhead advances past it.</summary>
    public static float GetTotalFrames(TimelineViewState state)
    {
        int? lastFrame = TimelineEditor.Timeline.GetLastClipFrame();
        double baseFrames = (lastFrame.HasValue && lastFrame.Value > 0)
            ? lastFrame.Value
            : Config.EmptyTimelineFrames;

        double total = baseFrames * Config.MaxZoomTimelineHeadroom;
        int playhead = state.Timeline.PlayheadPosition;
        if (playhead >= total && state.Zoom > 0.0f && state.ViewportWidth > 0.0f)
        {
            double viewportFrames = state.ViewportWidth / state.Zoom;
            if (viewportFrames > 0.0)
            {
                double extraPages = Math.Floor((playhead - total) / viewportFrames) + 1.0;
                total += extraPages * viewportFrames;
            }
        }

        return (float)total;
    }

    public static float GetMaxHorizontalScroll(TimelineViewState state)
    {
        float totalTimelineWidthPx = GetTotalFrames(state) * state.Zoom;

        return MathF.Max(0.0f, totalTimelineWidthPx - state.ViewportWidth);
    }

    // ==========================================
    // VIEWPORT NAVIGATION IMPLEMENTATION
    // ==========================================

    /// <summary>Furthest the track area can scroll: total track height minus the visible lane area (below the ruler).</summary>
    public static float GetMaxVerticalScroll(TimelineViewState state)
    {
        float totalTrackHeight = TimelineLayout.TopPaddingLogical; // the empty strip above the top track scrolls too
        for (int i = 0; i < state.Tracks.Count; i++)
            totalTrackHeight += (float)state.Tracks[i].Height;

        float visibleTrackHeight = MathF.Max(0.0f, state.ViewportHeight - TimelineLayout.RulerHeightLogical);
        return MathF.Max(0.0f, totalTrackHeight - visibleTrackHeight);
    }

    public void ScrollHorizontal(float pixelDelta)
    {
        var state = TimelineContext.Instance.ActiveState;
        if (state == null) return;

        float maxScrollX = GetMaxHorizontalScroll(state);
        state.ScrollOffsetX = Math.Clamp(state.ScrollOffsetX + pixelDelta, 0.0f, maxScrollX);
        TimelineContext.Instance.ActiveCanvas?.Invalidate();
    }

    public void ScrollVertical(float pixelDelta)
    {
        var state = TimelineContext.Instance.ActiveState;
        if (state == null) return;

        float maxScrollY = GetMaxVerticalScroll(state);

        state.ScrollOffsetY = Math.Clamp(state.ScrollOffsetY + pixelDelta, 0.0f, maxScrollY);

        OnVerticalScrollChanged?.Invoke(state.ScrollOffsetY);
        TimelineContext.Instance.ActiveCanvas?.Invalidate();
    }

    public void ZoomBy(float factor, float? anchorLocalX = null)
    {
        var state = TimelineContext.Instance.ActiveState;
        if (state == null) return;

        SetZoom(state.Zoom * factor, anchorLocalX);
    }

    public void SetZoom(float targetZoom, float? anchorLocalX = null)
    {
        var state = TimelineContext.Instance.ActiveState;
        if (state == null) return;

        var (minZoom, maxZoom) = GetZoomLimits(state);
        float oldZoom = state.Zoom;
        float newZoom = Math.Clamp(targetZoom, minZoom, maxZoom);

        if (MathF.Abs(newZoom - oldZoom) < 0.0001f) return;

        float anchorX = anchorLocalX ?? (state.ViewportWidth * 0.5f);
        float anchorFrame = (anchorX + state.ScrollOffsetX) / oldZoom;

        state.Zoom = newZoom;

        // Reposition scroll anchor and clamp within the new bounds
        float maxScrollX = GetMaxHorizontalScroll(state);
        float desiredScrollX = (anchorFrame * newZoom) - anchorX;
        state.ScrollOffsetX = Math.Clamp(desiredScrollX, 0.0f, maxScrollX);

        TimelineContext.Instance.ActiveCanvas?.Invalidate();
    }

    // Keyboard zoom keeps the playhead centred in the viewport (wheel zoom stays anchored at the cursor).
    public void ZoomIn() => ZoomCenteredOnPlayhead(1.25f);
    public void ZoomOut() => ZoomCenteredOnPlayhead(0.80f);

    private void ZoomCenteredOnPlayhead(float factor)
    {
        var state = TimelineContext.Instance.ActiveState;
        if (state == null) return;

        float oldZoom = state.Zoom;
        SetZoom(oldZoom * factor);

        // Already at a zoom limit: nothing changed, so don't shift the view either
        if (MathF.Abs(state.Zoom - oldZoom) < 0.0001f) return;

        CenterOnPlayhead(state);
    }

    private static void CenterOnPlayhead(TimelineViewState state)
    {
        float playheadX = state.Timeline.PlayheadPosition * state.Zoom;
        float desired = playheadX - state.ViewportWidth * 0.5f;

        // Clamped like every other scroll: near the start/end the playhead can't reach the exact centre
        state.ScrollOffsetX = Math.Clamp(desired, 0.0f, GetMaxHorizontalScroll(state));
        TimelineContext.Instance.ActiveCanvas?.Invalidate();
    }

    /// <summary>
    /// Scrolls horizontally, only as far as needed, so the frame range is visible (with a small margin). Does nothing
    /// when the range is already in view. When the range is wider than the viewport it keeps the END of the range
    /// visible (for a paste that is where the playhead lands).
    /// </summary>
    public void RevealFrames(int startFrame, int endFrame)
    {
        var state = TimelineContext.Instance.ActiveState;
        if (state == null || state.ViewportWidth <= 0.0f || state.Zoom <= 0.0f) return;

        float viewportW = state.ViewportWidth;
        float margin = MathF.Min(24.0f, viewportW * 0.1f);
        float left = Math.Min(startFrame, endFrame) * state.Zoom;
        float right = Math.Max(startFrame, endFrame) * state.Zoom;
        float viewLeft = state.ScrollOffsetX;
        float viewRight = viewLeft + viewportW;

        float desired;
        if (right - left + 2.0f * margin > viewportW)
            desired = right + margin - viewportW;   // doesn't fit: show the end
        else if (left - margin < viewLeft)
            desired = left - margin;                // starts off to the left
        else if (right + margin > viewRight)
            desired = right + margin - viewportW;   // ends off to the right
        else
            return;                                 // already visible

        state.ScrollOffsetX = Math.Clamp(desired, 0.0f, GetMaxHorizontalScroll(state));
        TimelineContext.Instance.ActiveCanvas?.Invalidate();
    }

    /// <summary>
    /// Premiere-style page scroll during playback. When <paramref name="onlyOnEdgeCross"/> is true (ongoing playback ticks),
    /// advances the view by a page only when the playhead crosses out of the visible range so manual scrolling is not fought.
    /// When false (playback just started), scrolls immediately if the playhead is outside the viewport.
    /// </summary>
    public void PageScrollPlayhead(int prevFrame, int currFrame, bool onlyOnEdgeCross)
    {
        var state = TimelineContext.Instance.ActiveState;
        if (state == null || state.ViewportWidth <= 0.0f || state.Zoom <= 0.0f || state.IsScrubbing)
            return;

        float viewLeft = state.ScrollOffsetX;
        float viewRight = viewLeft + state.ViewportWidth;
        float prevX = prevFrame * state.Zoom;
        float currX = currFrame * state.Zoom;

        float desired;
        if (onlyOnEdgeCross)
        {
            if (currFrame > prevFrame && prevX <= viewRight && currX >= viewRight)
                desired = currX;
            else if (currFrame < prevFrame && prevX >= viewLeft && currX <= viewLeft)
                desired = currX - state.ViewportWidth;
            else
                return;
        }
        else
        {
            if (currX >= viewLeft && currX < viewRight)
                return;

            desired = PlaybackManager.Instance.PlaybackSpeed < 0.0
                ? currX - state.ViewportWidth
                : currX;
        }

        float clamped = Math.Clamp(desired, 0.0f, GetMaxHorizontalScroll(state));
        if (MathF.Abs(clamped - state.ScrollOffsetX) < 0.01f)
            return;

        state.ScrollOffsetX = clamped;
        TimelineContext.Instance.ActiveCanvas?.Invalidate();
    }

    public void ZoomToFit()
    {
        var state = TimelineContext.Instance.ActiveState;
        if (state == null || state.ViewportWidth <= 0) return;

        var (minZoom, _) = GetZoomLimits(state);

        state.ScrollOffsetX = 0;
        state.Zoom = minZoom;
        TimelineContext.Instance.ActiveCanvas?.Invalidate();
    }

    // ==========================================
    // TIMELINE COMMANDS CONTRACT
    // ==========================================

    // The source is the asset panel's selection. Overwrite puts it at the playhead; Insert (ripple) still needs the engine's Clips.Insert.
    void ITimelineCommands.Insert() => throw new NotImplementedException();
    void ITimelineCommands.Overwrite() => AssetPlacement.PlaceSelectedAtPlayhead();

    /// <summary>Lift / Extract the work area from the targeted tracks: the engine opens the undo step ("Lift" / "Extract").</summary>
    void ITimelineCommands.Lift() => Run("Could not lift", TimelineEditor.Timeline.Lift);
    void ITimelineCommands.Extract() => Run("Could not extract", TimelineEditor.Timeline.Extract);

    /// <summary>Closes every gap on every unlocked track, each track on its own: one engine write, one undo step.</summary>
    void ITimelineCommands.CloseAllGaps()
    {
        Run("Could not close gaps", () =>
        {
            using var _ = ChangeTracker.Track(label: "Close All Gaps");
            TimelineEditor.Gaps.Close(TimelineContext.Instance.ActiveTimeline!.Tracks);
        });
    }

    /// <summary>Ripple deletes the selected gaps (Delete / Shift+Delete / context menu): one engine write, one undo step.</summary>
    void ITimelineCommands.CloseGaps()
    {
        IReadOnlyList<Gap> selected = TimelineEditor.Gaps.GetSelected();
        if (selected.Count == 0)
            return;

        Run("Could not delete gaps", () =>
        {
            // The outermost scope names the undo step
            using var _ = ChangeTracker.Track(label: selected.Count > 1 ? "Ripple Delete Gaps" : "Ripple Delete Gap");
            TimelineEditor.Gaps.Delete(selected);
        });
    }

    /// <summary>Deletes the selected cuts (Delete / context menu): the clips on both sides become the one clip again, one engine write, one undo step.</summary>
    void ITimelineCommands.DeleteCuts()
    {
        IReadOnlyList<Cut> selected = TimelineEditor.Cuts.GetSelected();
        if (selected.Count == 0)
            return;

        Run("Could not delete cuts", () =>
        {
            // The outermost scope names the undo step
            using var _ = ChangeTracker.Track(label: selected.Count > 1 ? "Delete Cuts" : "Delete Cut");
            TimelineEditor.Cuts.Delete(selected);
        });
    }

    // Transport: through PlaybackManager, so a running playback is stopped / re-anchored exactly like the keyboard shortcuts do.
    void ITimelineCommands.TogglePlayPause() => PlaybackManager.Instance.TogglePlayPause();
    void ITimelineCommands.StepForward(int frames) => PlaybackManager.Instance.StepForward(frames);
    void ITimelineCommands.StepBackward(int frames) => PlaybackManager.Instance.StepBackward(frames);
    void ITimelineCommands.GoToStart() => PlaybackManager.Instance.GoToStart();
    void ITimelineCommands.GoToEnd() => PlaybackManager.Instance.GoToEnd();
    void ITimelineCommands.SetPlayhead(int frame) => PlaybackManager.Instance.SetPlayheadFrame(frame);

    // In / Out points (work area)
    void ITimelineCommands.MarkIn() => Run("Could not mark in", () => TimelineEditor.Timeline.SetInAtPlayhead());
    void ITimelineCommands.MarkOut() => Run("Could not mark out", () => TimelineEditor.Timeline.SetOutAtPlayhead());
    void ITimelineCommands.ClearIn() => Run("Could not clear in", () => TimelineEditor.Timeline.ClearIn());
    void ITimelineCommands.ClearOut() => Run("Could not clear out", () => TimelineEditor.Timeline.ClearOut());
    void ITimelineCommands.ClearInOut() => Run("Could not clear in and out", () => TimelineEditor.Timeline.ClearInOut());

    void ITimelineCommands.MarkSelection()
    {
        // Nothing selected: silently nothing to do (same as Delete / Copy with no selection)
        if (TimelineEditor.Clips.GetSelected().Count == 0)
            return;

        Run("Could not mark selection", () => TimelineEditor.Timeline.SetInOutSelectedClips());
    }

    // Tools & snapping
    void ITimelineCommands.SetTool(TimelineTool tool) => TimelineContext.Instance.SelectedTool = tool;
    void ITimelineCommands.ToggleSnapping() => TimelineContext.Instance.IsSnapping = !TimelineContext.Instance.IsSnapping;
    void ITimelineCommands.ToggleSelectionFollowsPlayhead() => TimelineContext.Instance.SelectionFollowsPlayhead = !TimelineContext.Instance.SelectionFollowsPlayhead;
    void ITimelineCommands.ToggleSelectType() => TimelineInput.Instance.ToggleSelectType();

    // History
    void ITimelineCommands.Redo() => RunHistory("Could not redo", TimelineEditor.History.Redo);
    void ITimelineCommands.Undo() => RunHistory("Could not undo", TimelineEditor.History.Undo);

    void ITimelineCommands.SequenceSettings() => _ = SequenceSettingsAsync();

    private static async System.Threading.Tasks.Task SequenceSettingsAsync()
    {
        Timeline? tl = TimelineContext.Instance.ActiveTimeline;
        if (tl == null)
            return;

        SequenceSettingsResult? result;
        try
        {
            result = await SequenceSettingsWindow.Instance.Prompt(1, tl.Name, tl.Width, tl.Height, tl.FrameRate);
        }
        catch (Exception ex)
        {
            CommandFailure.Report("Could not open sequence settings", ex);
            return;
        }

        if (result == null)
            return;

        Run("Could not update sequence settings", () =>
        {
            TimelineEditor.Timeline.SetSettings(result.Width, result.Height, result.FrameRate, tl);
            TimelineContext.Instance.RefreshTabs?.Invoke();
            TimelineContext.Instance.ActiveCanvas?.Invalidate();
        });
    }

    /// <summary>One engine call per command; illegal operations buzz the playhead, unexpected failures surface as a notification.</summary>
    private static void Run(string errorTitle, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            CommandFailure.Report(errorTitle, ex);
        }
    }

    /// <summary>
    /// Undo / redo. Ignored while an interaction session (drag, resize, ...) owns the timeline, because
    /// history must never rewrite state underneath a live preview. Illegal operations buzz the playhead; unexpected failures surface as a notification.
    /// </summary>
    private static void RunHistory(string errorTitle, Func<bool> action)
    {
        if (Session.IsActive)
            return;

        try
        {
            action();
        }
        catch (Exception ex)
        {
            CommandFailure.Report(errorTitle, ex);
        }
    }
}