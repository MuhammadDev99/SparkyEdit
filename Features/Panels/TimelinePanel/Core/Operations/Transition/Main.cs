using SparkyEdit.AssetPanel;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.SceneTransitions;
using SparkyEdit.TransitionsPanel;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace SparkyEdit.TimelinePanel.Core;

public partial class TransitionOperations : ITransitionOperations
{
    /// <summary>
    /// Transitions only play on 2D elements: a flat picture in the canvas plane (video, image, text, vector, nested sequence) that is NOT switched to 3D
    /// (the Transform effect's "3D" switch, see <see cref="RenderMode"/>). Audio has nothing to dissolve, a 3D object / light / camera lives in the scene
    /// (it has no flat picture to fade or slide), and an adjustment layer has no picture of its own.
    /// The 3D switch can be flipped after a transition was applied: such a transition stays in the project (flip it back and it plays again) but is not drawn.
    /// </summary>
    public static bool CanTransition(Clip? clip) => CanVideoTransition(clip) || CanAudioTransition(clip);

    /// <summary>Whether <paramref name="clip"/> can take this very transition: a picture transition goes on 2D clips, an audio transition on audio clips.</summary>
    public static bool CanTransition(Clip? clip, TransitionDefinition kind) => kind.IsAudio ? CanAudioTransition(clip) : CanVideoTransition(clip);

    /// <summary>Audio clips take audio transitions (crossfade between two, fade in / out at an edge).</summary>
    public static bool CanAudioTransition(Clip? clip) => clip is { Type: ClipType.Audio };

    /// <summary>The picture transitions (shaders) only play on 2D clips; see the rules above.</summary>
    public static bool CanVideoTransition(Clip? clip)
    {
        if (clip == null)
            return false;

        bool flatType = clip.Type is ClipType.Video or ClipType.Project or ClipType.Image or ClipType.Text or ClipType.Particles or ClipType.Custom or ClipType.Vector or ClipType.Sequence;
        return flatType && !RenderMode.IsThreeD(clip);
    }

    /// <summary>
    /// A text clip can take a text transition on ITS OWN edge (Head / Tail) even when it is switched to 3D: a text transition is not a picture shader, it only drives the clip's own
    /// parameters (opacity, position, scale, letters ...), which a 3D text has as well. What a 3D text cannot take is a transition BETWEEN two clips (see <see cref="CanVideoTransition"/>).
    /// </summary>
    public static bool CanTextTransition(Clip? clip) => clip is { Type: ClipType.Text };

    /// <summary>
    /// Called after an edit that may have switched clips to 3D: every transition BETWEEN two clips that has one of these clips on a side is deleted, because a 3D clip refuses it
    /// (see <see cref="CanVideoTransition"/>). The Head / Tail transitions of the clip stay. Runs inside the caller's undo step, so one undo brings the 3D switch and the transitions back.
    /// </summary>
    internal static void RemoveBetweenOn3D(IReadOnlyList<Clip> clips)
    {
        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            if (clip.Type == ClipType.Audio || clip.Track is not { IsLocked: false } track || track.Transitions.Count == 0 || !RenderMode.IsThreeD(clip))
                continue;

            track.Transitions.RemoveAll(t => t.Type == TransitionType.Between && (ReferenceEquals(t.ClipLeft, clip) || ReferenceEquals(t.ClipRight, clip)));
        }
    }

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
            if ((transition.ClipLeft.Type == ClipType.Audio) != (transition.ClipRight.Type == ClipType.Audio))
            {
                throw new ArgumentException(
                    "Between transitions cannot bridge audio and non-audio clips.",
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

            // A picture transition only exists on 2D clips, an audio transition only on audio clips; anything else is left out like a locked track
            bool audioKind = tr.Asset is TransitionAsset ta && TransitionLibrary.Resolve(ta) is { IsAudio: true };
            // The one exception: a text transition on a single edge (Head / Tail) also fits a text clip that is switched to 3D. Between two clips it never does.
            bool ownEdgeText = tr.Type != TransitionType.Between && TextTransitions.IsText(tr.Asset);
            bool Fits(Clip? c) => c == null || (audioKind ? CanAudioTransition(c) : ownEdgeText ? CanTextTransition(c) : CanVideoTransition(c));
            if (!Fits(tr.ClipLeft) || !Fits(tr.ClipRight))
                continue;

            if (!track.Transitions.Contains(tr))
            {
                track.Transitions.Add(tr);
            }
            BakeSceneIfNeeded(tr, onlyIfMissing: true);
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
    /// drag to it and be sure the committed value matches the preview. <paramref name="bothEnds"/> as in <see cref="Resize(IReadOnlyList{Transition}, TransitionEdge, int, bool)"/>.
    /// </summary>
    public static (int Min, int Max) GetResizeLimits(Transition tr, TransitionEdge edge, bool bothEnds = false)
    {
        ArgumentNullException.ThrowIfNull(tr);
        if (!CanResizeEdge(tr, edge))
            return (0, 0);

        if (bothEnds && IsBothEnds(tr))
        {
            // Both sides move by the same growth g (right edge: +delta, left edge: -delta). The range is every g that still changes at least one side.
            (int minL, int maxL, int minR, int maxR) = BothEndsBounds(tr);
            int gLo = Math.Min(minL - tr.LeftDuration, minR - tr.RightDuration);
            int gHi = Math.Max(maxL - tr.LeftDuration, maxR - tr.RightDuration);
            gLo = Math.Min(0, gLo);
            gHi = Math.Max(0, gHi);
            return edge == TransitionEdge.Right ? (gLo, gHi) : (-gHi, -gLo);
        }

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

    /// <summary>True when a resize of this transition can move both ends together: a Between transition with both of its clips.</summary>
    private static bool IsBothEnds(Transition tr) =>
        tr.Type == TransitionType.Between && tr.ClipLeft != null && tr.ClipRight != null;

    /// <summary>
    /// The bounds of the two durations when a Between transition is resized on both ends. A side that exists never shrinks away (it keeps 1 frame, use the
    /// one-sided resize to remove it); a side that is empty may grow. A side never gets longer than its clip.
    /// </summary>
    private static (int MinL, int MaxL, int MinR, int MaxR) BothEndsBounds(Transition tr)
    {
        int minL = tr.LeftDuration > 0 ? 1 : 0;
        int minR = tr.RightDuration > 0 ? 1 : 0;
        int maxL = Math.Max(tr.ClipLeft!.Duration, tr.LeftDuration);
        int maxR = Math.Max(tr.ClipRight!.Duration, tr.RightDuration);
        return (minL, maxL, minR, maxR);
    }

    /// <summary>
    /// The durations <see cref="Resize(IReadOnlyList{Transition}, TransitionEdge, int, bool)"/> gives a transition for this edge and delta. It is the one place
    /// the maths lives, so a UI that previews a drag with it shows exactly what the engine will write.
    /// </summary>
    public static (int Left, int Right) GetResizeResult(Transition tr, TransitionEdge edge, int delta, bool bothEnds = false)
    {
        ArgumentNullException.ThrowIfNull(tr);
        int left = tr.LeftDuration;
        int right = tr.RightDuration;

        if (bothEnds && IsBothEnds(tr))
        {
            (int minL, int maxL, int minR, int maxR) = BothEndsBounds(tr);
            int growth = edge == TransitionEdge.Right ? delta : -delta;
            return (Math.Clamp(left + growth, minL, maxL), Math.Clamp(right + growth, minR, maxR));
        }

        if (tr.Type == TransitionType.Head)
        {
            if (edge == TransitionEdge.Right && tr.ClipRight != null)
                right = Math.Clamp(right + delta, 1, tr.ClipRight.Duration);
        }
        else if (tr.Type == TransitionType.Tail)
        {
            if (edge == TransitionEdge.Left && tr.ClipLeft != null)
                left = Math.Clamp(left - delta, 1, tr.ClipLeft.Duration);
        }
        else if (tr.Type == TransitionType.Between)
        {
            if (edge == TransitionEdge.Left && tr.ClipLeft != null)
            {
                int minLeft = tr.RightDuration > 0 ? 0 : 1;
                left = Math.Clamp(left - delta, minLeft, tr.ClipLeft.Duration);
            }
            else if (edge == TransitionEdge.Right && tr.ClipRight != null)
            {
                int minRight = tr.LeftDuration > 0 ? 0 : 1;
                right = Math.Clamp(right + delta, minRight, tr.ClipRight.Duration);
            }
        }

        return (left, right);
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

    public void Resize(Transition transition, TransitionEdge edge, int delta, bool bothEnds = false) =>
        Resize([transition], edge, delta, bothEnds);

    public void Resize(IReadOnlyList<Transition> transitions, TransitionEdge edge, int delta, bool bothEnds = false)
    {
        if (transitions == null || transitions.Count == 0 || delta == 0)
            return;
        using var _ = ChangeTracker.Track(label: "Resize Transitions");

        for (int i = 0; i < transitions.Count; i++)
        {
            var tr = transitions[i];
            if (tr.Track != null && tr.Track.IsLocked)
                continue;

            (int left, int right) = GetResizeResult(tr, edge, delta, bothEnds);
            bool changed = left != tr.LeftDuration || right != tr.RightDuration;
            if (left != tr.LeftDuration)
                tr.LeftDuration = left;
            if (right != tr.RightDuration)
                tr.RightDuration = right;
            if (changed)
                BakeSceneIfNeeded(tr, onlyIfMissing: false);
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

    public void SetSettings(IReadOnlyList<Transition> transitions, IReadOnlyList<TransitionSettings?> settings)
    {
        if (transitions == null || transitions.Count == 0)
            return;
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.Count != transitions.Count)
            throw new ArgumentException("There has to be one settings entry per transition.", nameof(settings));
        using var _ = ChangeTracker.Track(label: "Transition Settings");

        for (int i = 0; i < transitions.Count; i++)
        {
            Transition tr = transitions[i];
            if (tr.Track is not { IsLocked: false })
                continue;

            tr.Settings = settings[i];
            BakeSceneIfNeeded(tr, onlyIfMissing: false);
        }
    }

    /// <summary>Stage 11: re-runs a <c>"mode": "scene"</c> transition's template and stores the freshly baked 3D mini-scene in one undo step.</summary>
    public bool RebuildScene(Transition tr)
    {
        if (tr == null || tr.Track is { IsLocked: true })
            return false;
        using var _ = ChangeTracker.Track(label: "Rebuild Scene Transition");
        return BakeSceneIfNeeded(tr, onlyIfMissing: false);
    }

    /// <summary>Bakes a Stage 11 scene transition's 3D mini-scene onto <see cref="Transition.BakedSceneJson"/> inside the active undo scope.</summary>
    public static bool BakeSceneIfNeeded(Transition tr, bool onlyIfMissing)
    {
        if (tr.Asset is not TransitionAsset ta)
            return false;
        TransitionDefinition? def = TransitionLibrary.Resolve(ta);
        if (def == null || !def.IsScene)
            return false;
        if (onlyIfMissing && !string.IsNullOrWhiteSpace(tr.BakedSceneJson))
            return true;

        Timeline? tl = tr.Track?.Timeline;
        double fps = tl != null ? Math.Max(1.0, tl.FrameRate.ToFps()) : 30.0;
        float aspect = tl is { Width: > 0, Height: > 0 } ? (float)tl.Width / tl.Height : 16f / 9f;
        float durationSeconds = (float)(Math.Max(1, tr.TotalDuration) / fps);

        int count = Math.Max(def.Params.Count, def.DefaultParams.Length);
        float[] values = new float[count];
        for (int i = 0; i < count; i++)
            values[i] = tr.Settings is { } s ? s[i] : (i < def.DefaultParams.Length ? def.DefaultParams[i] : 0f);

        SceneBakeResult res = SceneTransitionCompiler.Bake(def.Id, def.Template!, durationSeconds, aspect, Math.Max(1, tr.Id), values);
        if (res.Success && res.Baked != null)
        {
            tr.BakedSceneJson = res.Baked.ToJson();
            return true;
        }
        return false;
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
