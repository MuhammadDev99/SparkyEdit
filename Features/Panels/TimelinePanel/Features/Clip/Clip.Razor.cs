namespace SparkyEdit.TimelinePanel.Features;

using Avalonia;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;

/// <summary>
/// Razor tool: a click on a clip cuts it in two at the pointer (the cut happens on press, like Premiere).
///
/// Click       : cuts the clip under the pointer, and the clips linked to it (the audio of a video clip) at the
///               same frame, so a linked pair stays a pair.
/// Shift+click : cuts every unlocked clip under that frame on all tracks. The pointer does not have to be over a
///               clip: anywhere on the canvas (except the ruler) works.
///
/// A click on a locked track, on the very first / last frame of a clip, or outside any clip cuts nothing (the
/// playhead buzzes, see <see cref="CommandFailure"/>). One click = one engine write = one undo step.
/// </summary>
public sealed class RazorInteractions : IInputListener, ISingleton<RazorInteractions>
{
    public static RazorInteractions Instance { get; } = new();

    private readonly List<ClipViewState> _marked = []; // views that currently show the cut line
    private int _markedFrame;

    private RazorInteractions()
    {
        // Raised after every hover evaluation (pointer moves, scroll, zoom, tool change, pointer leaving the window)
        TimelineHoverState.Instance.Updated += UpdatePreview;
    }

    /// <summary>
    /// Cut line preview: while the Razor tool is active and the pointer is over a clip, a white line shows exactly
    /// where a click would cut, on every clip the click would cut (linked partners, or all tracks with Shift).
    /// </summary>
    private void UpdatePreview()
    {
        var hover = TimelineHoverState.Instance;

        List<ClipViewState> next = [];
        int frame = 0;

        if (TimelineContext.Instance.SelectedTool == TimelineTool.Razor
            && !hover.IsSuppressed
            && hover.Pointer != null
            && !hover.Hit.IsRuler)
        {
            var hit = hover.Hit;
            bool allTracks = InputDispatcher.Instance.CurrentModifiers.HasFlag(Modifiers.Shift);

            // Without Shift the pointer must be over a clip; with Shift anywhere on the canvas will do
            if (allTracks || hit.IsClip)
            {
                frame = hit.Frame;
                foreach (var cut in CollectCuts(hit.Clip, frame, allTracks))
                {
                    if (CanCutAt(cut.Clip, frame) && ClipSync.Instance.TryGetView(cut.Clip, out var view))
                        next.Add(view);
                }
            }
        }

        // Nothing changed: no redraw (this runs on every pointer move)
        if (next.Count == _marked.Count && (next.Count == 0 || frame == _markedFrame) && SameViews(next))
            return;

        for (int i = 0; i < _marked.Count; i++)
            _marked[i].RazorCutFrame = null;

        _marked.Clear();
        _markedFrame = frame;

        for (int i = 0; i < next.Count; i++)
        {
            next[i].RazorCutFrame = frame;
            _marked.Add(next[i]);
        }

        TimelineContext.Instance.ActiveCanvas?.Invalidate();
    }

    private bool SameViews(List<ClipViewState> next)
    {
        for (int i = 0; i < next.Count; i++)
        {
            if (!ReferenceEquals(next[i], _marked[i]))
                return false;
        }
        return true;
    }

    public bool Click(InputPhase phase, InputContext ctx)
    {
        // Only the press cuts. Returning true claims the click, so the release comes back to us (and does nothing).
        if (phase != InputPhase.Begin)
            return false;

        if (TimelineContext.Instance.SelectedTool != TimelineTool.Razor || ctx.Button != MouseButton.Primary)
            return false;

        if (TimelineContext.Instance.ActiveCanvas is not { } canvas || !TimelineInput.TryGetCanvasLocalPoint(ctx, out Point p))
            return false;

        var hit = canvas.HitTest((float)p.X, (float)p.Y);
        if (hit.IsRuler)
            return false;

        // Without Shift the pointer must be over a clip; with Shift anywhere on the canvas will do
        bool allTracks = ctx.Modifiers.HasFlag(Modifiers.Shift);
        if (!allTracks && !hit.IsClip)
            return false;

        List<SplitClip> cuts = CollectCuts(hit.Clip, hit.Frame, allTracks);

        if (cuts.Count == 0)
        {
            Playhead.Buzz(); // Shift+click where no clip can be cut
        }
        else
        {
            try
            {
                TimelineEditor.Clips.Split(cuts);
            }
            catch (Exception ex)
            {
                CommandFailure.Report("Could not split clip", ex);
            }
        }

        // The pointer is now over a different clip / edge layout
        canvas.Invalidate();
        TimelineHoverState.Instance.Refresh();
        return true;
    }

    /// <summary>The clips a cut at <paramref name="frame"/> applies to. Split ignores the ones that cannot be cut.</summary>
    private static List<SplitClip> CollectCuts(Clip? pressed, int frame, bool allTracks)
    {
        List<SplitClip> cuts = [];
        IReadOnlyList<Clip> all = TimelineEditor.Clips.GetAll();

        if (allTracks)
        {
            for (int i = 0; i < all.Count; i++)
            {
                if (CanCutAt(all[i], frame))
                    cuts.Add(new SplitClip(all[i], frame));
            }
            return cuts;
        }

        if (pressed == null)
            return cuts;

        // The pressed clip always takes part (so a locked track still reports "nothing to cut"), its linked partners too
        cuts.Add(new SplitClip(pressed, frame));

        if (pressed.LinkId is int linkId)
        {
            for (int i = 0; i < all.Count; i++)
            {
                Clip other = all[i];
                if (other != pressed && other.LinkId == linkId && CanCutAt(other, frame))
                    cuts.Add(new SplitClip(other, frame));
            }
        }

        return cuts;
    }

    private static bool CanCutAt(Clip clip, int frame) =>
        clip.Track is { IsLocked: false } && frame > clip.Start && frame < clip.End;
}
