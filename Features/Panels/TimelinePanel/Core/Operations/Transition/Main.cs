using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace SparkyEdit.TimelinePanel.Core;

public partial class TransitionOperations : ITransitionOperations
{
    private static void ValidateNew(Transition transition)
    {
        ArgumentNullException.ThrowIfNull(transition);
        ArgumentNullException.ThrowIfNull(transition.Asset);

        if (transition.Type == TransitionType.Between)
        {
            if (transition.ClipLeft == null || transition.ClipRight == null)
            {
                throw new ArgumentException(
                    "Between transitions require both ClipLeft and ClipRight.",
                    nameof(transition)
                );
            }
            if (transition.ClipLeft.Track != transition.ClipRight.Track)
            {
                throw new ArgumentException(
                    "Between transitions must bridge clips on the same track.",
                    nameof(transition)
                );
            }
            if (transition.ClipLeft.Type != transition.ClipRight.Type)
            {
                throw new ArgumentException(
                    "Between transitions cannot bridge clips of different types.",
                    nameof(transition)
                );
            }
        }
        else if (transition.Type == TransitionType.Head)
        {
            if (transition.ClipRight == null)
            {
                throw new ArgumentException("Head transitions require ClipRight.", nameof(transition));
            }
        }
        else if (transition.Type == TransitionType.Tail)
        {
            if (transition.ClipLeft == null)
            {
                throw new ArgumentException("Tail transitions require ClipLeft.", nameof(transition));
            }
        }

        if (transition.LeftDuration < 0 || transition.RightDuration < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(transition),
                "Transition durations cannot be negative."
            );
        }

        if (transition.LeftDuration + transition.RightDuration <= 0)
        {
            throw new ArgumentException(
                "Total transition duration must be greater than zero.",
                nameof(transition)
            );
        }
    }

    public void Add(IReadOnlyList<Transition> transitions)
    {
        if (transitions == null || transitions.Count == 0)
            return;
        using var _ = ChangeTracker.Track(label: "Add Transitions");

        for (int i = 0; i < transitions.Count; i++)
        {
            ValidateNew(transitions[i]);
        }

        for (int i = 0; i < transitions.Count; i++)
        {
            var tr = transitions[i];
            var track = tr.Track;
            if (track == null || track.IsLocked)
                continue;

            if (!track.Transitions.Contains(tr))
            {
                track.Transitions.Add(tr);
            }
        }
    }

    public void Delete(IReadOnlyList<Transition> transitions)
    {
        if (transitions == null || transitions.Count == 0)
            return;
        using var _ = ChangeTracker.Track(label: "Delete Transitions");

        for (int i = 0; i < transitions.Count; i++)
        {
            var tr = transitions[i];
            var track = tr.Track;
            if (track != null && !track.IsLocked)
            {
                track.Transitions.Remove(tr);
            }
        }
    }

    public void Select(IReadOnlyList<Transition> transitions)
    {
        if (transitions == null || transitions.Count == 0)
            return;
        using var _ = ChangeTracker.Track();

        for (int i = 0; i < transitions.Count; i++)
        {
            var tr = transitions[i];
            var track = tr.Track;
            if (track != null && track.IsLocked)
                continue;
            tr.IsSelected = true;
        }
    }

    public void Deselect(IReadOnlyList<Transition> transitions)
    {
        if (transitions == null || transitions.Count == 0)
            return;
        using var _ = ChangeTracker.Track();

        for (int i = 0; i < transitions.Count; i++)
            transitions[i].IsSelected = false;
    }

    public void Deselect()
    {
        using var _ = ChangeTracker.Track();
        var all = GetAll();
        for (int i = 0; i < all.Count; i++)
        {
            all[i].IsSelected = false;
        }
    }

    public IReadOnlyList<Transition> GetSelected()
    {
        var all = GetAll();
        List<Transition> selected = [];
        for (int i = 0; i < all.Count; i++)
        {
            if (all[i].IsSelected)
                selected.Add(all[i]);
        }
        return selected;
    }

    public IReadOnlyList<Transition> GetAll()
    {
        Timeline target = TimelineOperations.ActiveTimeline;
        List<Transition> result = [];
        for (int i = 0; i < target.Tracks.Count; i++)
        {
            var list = target.Tracks[i].Transitions;
            if (list.Count > 0)
            {
                result.AddRange(list);
            }
        }
        return result;
    }

    /// <summary>True when <see cref="Resize"/> has a draggable edge <paramref name="edge"/> on this transition.</summary>
    public static bool CanResizeEdge(Transition tr, TransitionEdge edge) =>
        tr.Type switch
        {
            TransitionType.Head => edge == TransitionEdge.Right && tr.ClipRight != null,
            TransitionType.Tail => edge == TransitionEdge.Left && tr.ClipLeft != null,
            _ => edge == TransitionEdge.Left ? tr.ClipLeft != null : tr.ClipRight != null,
        };

    /// <summary>
    /// The range of deltas <see cref="Resize"/> applies to one transition edge exactly as requested (same sign
    /// convention: the delta is how far the edge moves in frames). Always contains 0, so a UI can clamp a live
    /// drag to it and be sure the committed value matches the preview.
    /// </summary>
    public static (int Min, int Max) GetResizeLimits(Transition tr, TransitionEdge edge)
    {
        ArgumentNullException.ThrowIfNull(tr);
        if (!CanResizeEdge(tr, edge))
            return (0, 0);

        int min,
            max;
        if (edge == TransitionEdge.Right)
        {
            // newRight = clamp(Right + delta, minRight, ClipRight.Duration)
            int minRight = tr.Type == TransitionType.Between && tr.LeftDuration > 0 ? 0 : 1;
            min = minRight - tr.RightDuration;
            max = tr.ClipRight!.Duration - tr.RightDuration;
        }
        else
        {
            // newLeft = clamp(Left - delta, minLeft, ClipLeft.Duration)
            int minLeft = tr.Type == TransitionType.Between && tr.RightDuration > 0 ? 0 : 1;
            min = tr.LeftDuration - tr.ClipLeft!.Duration;
            max = tr.LeftDuration - minLeft;
        }

        return (Math.Min(0, min), Math.Max(0, max));
    }

    /// <summary>The range of deltas <see cref="Slide"/> applies as requested (always contains 0).</summary>
    public static (int Min, int Max) GetSlideLimits(Transition tr)
    {
        ArgumentNullException.ThrowIfNull(tr);
        if (tr.Type != TransitionType.Between || tr.ClipLeft == null || tr.ClipRight == null)
            return (0, 0);

        int min = Math.Max(-tr.RightDuration, tr.LeftDuration - tr.ClipLeft.Duration);
        int max = Math.Min(tr.LeftDuration, tr.ClipRight.Duration - tr.RightDuration);
        if (min > max)
            return (0, 0);

        return (Math.Min(0, min), Math.Max(0, max));
    }

    public void Resize(Transition transition, TransitionEdge edge, int delta) =>
        Resize([transition], edge, delta);

    public void Resize(IReadOnlyList<Transition> transitions, TransitionEdge edge, int delta)
    {
        if (transitions == null || transitions.Count == 0 || delta == 0)
            return;
        using var _ = ChangeTracker.Track(label: "Resize Transitions");

        for (int i = 0; i < transitions.Count; i++)
        {
            var tr = transitions[i];
            if (tr.Track != null && tr.Track.IsLocked)
                continue;

            if (tr.Type == TransitionType.Head)
            {
                if (edge == TransitionEdge.Right && tr.ClipRight != null)
                {
                    int maxRight = tr.ClipRight.Duration;
                    int newRight = Math.Clamp(tr.RightDuration + delta, 1, maxRight);
                    tr.RightDuration = newRight;
                }
            }
            else if (tr.Type == TransitionType.Tail)
            {
                if (edge == TransitionEdge.Left && tr.ClipLeft != null)
                {
                    int maxLeft = tr.ClipLeft.Duration;
                    int newLeft = Math.Clamp(tr.LeftDuration - delta, 1, maxLeft);
                    tr.LeftDuration = newLeft;
                }
            }
            else if (tr.Type == TransitionType.Between)
            {
                if (edge == TransitionEdge.Left && tr.ClipLeft != null)
                {
                    int minLeft = tr.RightDuration > 0 ? 0 : 1;
                    int maxLeft = tr.ClipLeft.Duration;
                    int newLeft = Math.Clamp(tr.LeftDuration - delta, minLeft, maxLeft);
                    tr.LeftDuration = newLeft;
                }
                else if (edge == TransitionEdge.Right && tr.ClipRight != null)
                {
                    int minRight = tr.LeftDuration > 0 ? 0 : 1;
                    int maxRight = tr.ClipRight.Duration;
                    int newRight = Math.Clamp(tr.RightDuration + delta, minRight, maxRight);
                    tr.RightDuration = newRight;
                }
            }
        }

        ResolveOverlaps(transitions);
    }

    public void Slide(Transition transition, int delta) => Slide([transition], delta);

    public void Slide(IReadOnlyList<Transition> transitions, int delta)
    {
        if (transitions == null || transitions.Count == 0 || delta == 0)
            return;
        using var _ = ChangeTracker.Track(label: "Slide Transitions");

        for (int i = 0; i < transitions.Count; i++)
        {
            var tr = transitions[i];
            if (tr.Track != null && tr.Track.IsLocked)
                continue;
            if (tr.Type != TransitionType.Between || tr.ClipLeft == null || tr.ClipRight == null)
                continue;

            int maxLeft = tr.ClipLeft.Duration;
            int maxRight = tr.ClipRight.Duration;

            int minDelta = Math.Max(-tr.RightDuration, tr.LeftDuration - maxLeft);
            int maxDelta = Math.Min(tr.LeftDuration, maxRight - tr.RightDuration);

            if (minDelta > maxDelta)
                continue;

            int clampedDelta = Math.Clamp(delta, minDelta, maxDelta);
            tr.LeftDuration -= clampedDelta;
            tr.RightDuration += clampedDelta;
        }

        ResolveOverlaps(transitions);
    }

    /// <summary>
    /// A clip can carry two transitions at once: one on its head (RightDuration of the transition before it) and
    /// one on its tail (LeftDuration of the transition after it). Together they may never be longer than the clip.
    /// After a transition was edited, the transition it now collides with on a shared clip is the one that gives
    /// way: it is trimmed to what is left of the clip, and removed when nothing is left. When both were edited in
    /// the same call, the clip is shared out proportionally instead.
    /// </summary>
    private static void ResolveOverlaps(IReadOnlyList<Transition> edited)
    {
        HashSet<Transition> editedSet = new(edited);
        HashSet<Clip> clips = [];
        for (int i = 0; i < edited.Count; i++)
        {
            var tr = edited[i];
            if (tr.ClipLeft != null)
                clips.Add(tr.ClipLeft);
            if (tr.ClipRight != null)
                clips.Add(tr.ClipRight);
        }

        foreach (var clip in clips)
        {
            Track? track = clip.Track;
            if (track == null || track.Transitions.Count < 2)
                continue;

            Transition? headTr = null; // transition whose right side sits on this clip's head
            Transition? tailTr = null; // transition whose left side sits on this clip's tail
            for (int i = 0; i < track.Transitions.Count; i++)
            {
                var tr = track.Transitions[i];
                if (ReferenceEquals(tr.ClipRight, clip) && tr.RightDuration > 0)
                    headTr = tr;
                if (ReferenceEquals(tr.ClipLeft, clip) && tr.LeftDuration > 0)
                    tailTr = tr;
            }

            if (headTr == null || tailTr == null || ReferenceEquals(headTr, tailTr))
                continue;

            int head = headTr.RightDuration;
            int tail = tailTr.LeftDuration;
            int avail = Math.Max(0, clip.Duration);
            if (head + tail <= avail)
                continue;

            bool headEdited = editedSet.Contains(headTr);
            bool tailEdited = editedSet.Contains(tailTr);

            if (headEdited && !tailEdited)
            {
                tailTr.LeftDuration = Math.Max(0, avail - head);
            }
            else if (tailEdited && !headEdited)
            {
                headTr.RightDuration = Math.Max(0, avail - tail);
            }
            else
            {
                int sum = head + tail;
                int newHead = (int)Math.Round((double)avail * head / sum);
                headTr.RightDuration = newHead;
                tailTr.LeftDuration = avail - newHead;
            }

            RemoveIfEmpty(headTr);
            RemoveIfEmpty(tailTr);
        }
    }

    private static void RemoveIfEmpty(Transition tr)
    {
        bool valid = tr.Type switch
        {
            TransitionType.Between => tr.LeftDuration + tr.RightDuration > 0,
            TransitionType.Head => tr.RightDuration > 0,
            TransitionType.Tail => tr.LeftDuration > 0,
            _ => false,
        };

        if (!valid)
            tr.Track?.Transitions.Remove(tr);
    }

    private enum NavigationStop
    {
        Next,
        Previous,
        First,
        Last,
    }

    /// <summary>Moves the playhead to the start of the next transition after it; does nothing when there is none.</summary>
    public void GoToNext() => GoTo(NavigationStop.Next);

    /// <summary>Moves the playhead to the start of the closest transition before it; does nothing when there is none.</summary>
    public void GoToPrevious() => GoTo(NavigationStop.Previous);

    /// <summary>Moves the playhead to the start of the earliest transition.</summary>
    public void GoToFirst() => GoTo(NavigationStop.First);

    /// <summary>Moves the playhead to the start of the transition that starts last.</summary>
    public void GoToLast() => GoTo(NavigationStop.Last);

    private static void GoTo(NavigationStop stop)
    {
        if (FindStart(stop) is int frame)
            TimelineEditor.Timeline.SetPlayhead(frame);
    }

    /// <summary>
    /// Start frame of the wanted transition on the targeted tracks (every track when none is targeted), the same
    /// rule clip navigation uses. Locked tracks still count: navigating is not editing.
    /// </summary>
    private static int? FindStart(NavigationStop stop)
    {
        Timeline timeline = TimelineOperations.ActiveTimeline;
        int playhead = timeline.PlayheadPosition;
        ReadOnlySpan<Track> tracks = CollectionsMarshal.AsSpan(timeline.Tracks);

        bool anyTargeted = false;
        for (int t = 0; t < tracks.Length; t++)
        {
            if (tracks[t].IsTargeted)
            {
                anyTargeted = true;
                break;
            }
        }

        bool wantsEarliest = stop is NavigationStop.Next or NavigationStop.First;
        int? best = null;

        for (int t = 0; t < tracks.Length; t++)
        {
            Track track = tracks[t];
            if (anyTargeted && !track.IsTargeted)
                continue;

            List<Transition> transitions = track.Transitions;
            for (int i = 0; i < transitions.Count; i++)
            {
                int start = transitions[i].Start;
                if (stop == NavigationStop.Next && start <= playhead)
                    continue;
                if (stop == NavigationStop.Previous && start >= playhead)
                    continue;

                if (best is null || (wantsEarliest ? start < best.Value : start > best.Value))
                    best = start;
            }
        }

        return best;
    }

    public IReadOnlyList<Transition> GetInInterval(
        IReadOnlyList<Track> tracks,
        int inFrame,
        int outFrame
    )
    {
        if (tracks.Count == 0)
            return [];

        int start = Math.Min(inFrame, outFrame);
        int end = Math.Max(inFrame, outFrame);

        ReadOnlySpan<Track> trackSpan = tracks is List<Track> l
            ? CollectionsMarshal.AsSpan(l)
            : [.. tracks];

        List<Transition> result = [];

        for (int t = 0; t < trackSpan.Length; t++)
        {
            List<Transition> transitions = trackSpan[t].Transitions;
            if (transitions.Count == 0)
                continue;

            ReadOnlySpan<Transition> span = CollectionsMarshal.AsSpan(transitions);
            for (int i = 0; i < span.Length; i++)
            {
                Transition tr = span[i];
                if (tr.Start <= end && tr.End > start)
                {
                    result.Add(tr);
                }
            }
        }

        return result;
    }
}
