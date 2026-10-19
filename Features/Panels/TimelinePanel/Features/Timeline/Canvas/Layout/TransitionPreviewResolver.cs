namespace SparkyEdit.TimelinePanel.Features;

using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;

/// <summary>
/// Predicts, while a clip drag / resize is running, what every transition will look like after the engine commits
/// the gesture, so the preview never shows a transition sticking out of its clip or hanging in empty space.
///
/// It mirrors what the engine does on release (Move / Resize -> ValidateAndUpdateTransition,
/// ResolveDualTransitionOverlaps, IsTransitionStillValid), but on view-state frames only. The engine is not touched.
///   - the attached clip is shrunk       -> the transition durations are clamped to the clip's new length
///   - a clip left the cut of a "Between" -> the clips are no longer adjacent on one track: transition is hidden
///   - a clip is shrunk away (delete)     -> the transition is hidden
///   - a clip lands on another clip       -> the clip underneath is overwritten (trimmed / split) like the engine's
///                                           merge does, and the transitions on it follow the surviving piece
///   - a clip carries a transition on both ends and gets too short -> both are scaled down proportionally
/// </summary>
internal static class TransitionPreviewResolver
{
    internal struct Result
    {
        public bool Visible;
        public int LeftDuration;
        public int RightDuration;

        /// <summary>The cut the transition is built around: the right clip's start for a Head, the left clip's end otherwise.</summary>
        public int Anchor;

        public readonly int Start => Anchor - LeftDuration;
        public readonly int End => Anchor + RightDuration;
    }

    private readonly struct Ghost
    {
        public readonly int Start;
        public readonly int End;
        public readonly int Track;
        public readonly bool Dead;

        public Ghost(int start, int end, int track, bool dead)
        {
            Start = start;
            End = end > start ? end : start + 1;
            Track = track;
            Dead = dead;
        }
    }

    private readonly struct Eff
    {
        public readonly bool Alive;
        public readonly int Start;
        public readonly int End;
        public readonly int Track;

        public Eff(bool alive, int start, int end, int track)
        {
            Alive = alive;
            Start = start;
            End = end;
            Track = track;
        }

        public int Duration => End - Start;
    }

    /// <summary>
    /// The predicted transitions for the running clip gesture, or null when no clip is being dragged / resized
    /// (the caller then draws the transitions straight from the model). Transitions that are themselves being
    /// resized / slid are not listed: they keep their own preview.
    /// </summary>
    public static Dictionary<Transition, Result>? Resolve(TimelineViewState state)
    {
        // 1. The clips that are currently ghosts (dragged / resized), by model and as an overwrite list
        Dictionary<Clip, Ghost>? ghosts = null;
        List<Ghost>? overwrites = null;

        for (int i = 0; i < state.Clips.Count; i++)
        {
            var cv = state.Clips[i];
            if (!cv.IsPreview || !(cv.IsDragging || cv.IsResizing))
                continue;

            var clip = cv.Model;

            // Alt-drag: the clip itself stays (its transitions are untouched), only the copy's footprint overwrites
            if (cv.IsDuplicatePreview)
            {
                ghosts ??= [];
                overwrites ??= [];
                overwrites.Add(new Ghost(cv.StartFramePreview, cv.EndFramePreview, cv.TrackIndexPreview, false));
                continue;
            }

            int track = cv.IsDragging ? cv.TrackIndexPreview : (clip.Track?.Index ?? -1);

            // A clip the running resize shrinks away is deleted on release: it neither exists nor overwrites anything
            var ghost = new Ghost(cv.StartFramePreview, cv.EndFramePreview, track, cv.IsDeletePreview);

            ghosts ??= [];
            ghosts[clip] = ghost;

            if (!ghost.Dead)
            {
                overwrites ??= [];
                overwrites.Add(ghost);
            }
        }

        if (ghosts == null)
            return null;

        overwrites?.Sort(static (a, b) => a.Start.CompareTo(b.Start));

        // 2. Validate every transition the way the engine will
        var results = new Dictionary<Transition, Result>(state.Transitions.Count);
        List<Transition> valid = [];

        for (int i = 0; i < state.Transitions.Count; i++)
        {
            var tv = state.Transitions[i];
            if (tv.IsPreview)
                continue; // being resized / slid itself

            var tr = tv.Model;
            var res = Validate(tr, ghosts, overwrites);
            results[tr] = res;
            if (res.Visible)
                valid.Add(tr);
        }

        // 3. A clip with a transition on both ends that became too short: scale both down (engine: ResolveDualTransitionOverlaps)
        if (valid.Count >= 2)
        {
            var headMap = new Dictionary<Clip, Transition>(valid.Count);
            var tailMap = new Dictionary<Clip, Transition>(valid.Count);

            for (int i = 0; i < valid.Count; i++)
            {
                var tr = valid[i];
                if (tr.ClipRight != null)
                    headMap[tr.ClipRight] = tr;
                if (tr.ClipLeft != null)
                    tailMap[tr.ClipLeft] = tr;
            }

            foreach (var (clip, headTr) in headMap)
            {
                if (!tailMap.TryGetValue(clip, out var tailTr) || ReferenceEquals(headTr, tailTr))
                    continue;

                var hr = results[headTr];
                var tl = results[tailTr];

                int avail = Math.Max(0, Effective(clip, false, ghosts, overwrites).Duration);
                int h = hr.RightDuration;
                int t = tl.LeftDuration;
                int sum = h + t;
                if (sum <= avail)
                    continue;

                int newH = sum > 0 ? (int)Math.Round((double)avail * h / sum) : 0;
                hr.RightDuration = newH;
                tl.LeftDuration = avail - newH;
                results[headTr] = hr;
                results[tailTr] = tl;
            }

            // The scaling can leave a transition with nothing in it
            for (int i = 0; i < valid.Count; i++)
            {
                var tr = valid[i];
                var r = results[tr];
                r.Visible = IsStillValid(tr.Type, r.LeftDuration, r.RightDuration);
                results[tr] = r;
            }
        }

        return results;
    }

    private static Result Validate(Transition tr, Dictionary<Clip, Ghost> ghosts, List<Ghost>? overwrites)
    {
        var hidden = new Result { Visible = false };

        switch (tr.Type)
        {
            case TransitionType.Between:
            {
                if (tr.ClipLeft == null || tr.ClipRight == null)
                    return hidden;

                // The left clip is followed to its right-most surviving piece, the right clip stays the left-most
                Eff l = Effective(tr.ClipLeft, true, ghosts, overwrites);
                Eff r = Effective(tr.ClipRight, false, ghosts, overwrites);
                if (!l.Alive || !r.Alive || l.Track != r.Track || l.End != r.Start)
                    return hidden;

                int left = Math.Clamp(tr.LeftDuration, 0, l.Duration);
                int right = Math.Clamp(tr.RightDuration, 0, r.Duration);
                if (left + right <= 0)
                    return hidden;

                return new Result { Visible = true, LeftDuration = left, RightDuration = right, Anchor = l.End };
            }

            case TransitionType.Head:
            {
                if (tr.ClipRight == null)
                    return hidden;

                Eff r = Effective(tr.ClipRight, false, ghosts, overwrites);
                if (!r.Alive)
                    return hidden;

                int right = Math.Clamp(tr.RightDuration, 0, r.Duration);
                int left = Math.Max(0, tr.LeftDuration);
                if (!IsStillValid(tr.Type, left, right))
                    return hidden;

                return new Result { Visible = true, LeftDuration = left, RightDuration = right, Anchor = r.Start };
            }

            case TransitionType.Tail:
            {
                if (tr.ClipLeft == null)
                    return hidden;

                Eff l = Effective(tr.ClipLeft, true, ghosts, overwrites);
                if (!l.Alive)
                    return hidden;

                int left = Math.Clamp(tr.LeftDuration, 0, l.Duration);
                int right = Math.Max(0, tr.RightDuration);
                if (!IsStillValid(tr.Type, left, right))
                    return hidden;

                return new Result { Visible = true, LeftDuration = left, RightDuration = right, Anchor = l.End };
            }

            default:
                return hidden;
        }
    }

    private static bool IsStillValid(TransitionType type, int left, int right) =>
        type switch
        {
            TransitionType.Between => left + right > 0,
            TransitionType.Head => right > 0 && left + right > 0,
            TransitionType.Tail => left > 0 && left + right > 0,
            _ => false,
        };

    /// <summary>
    /// Where a clip will be once the gesture is committed. A ghost is where its preview says. Any other clip is
    /// overwritten by the ghosts that land on its track: the covered frames are cut out of it, and when that splits
    /// it in two the engine keeps the clip object as the LEFT piece while a transition's left clip is followed to
    /// the RIGHT piece (see the split map in UpdateTransitionsAfter*). <paramref name="rightmostPiece"/> picks which.
    /// </summary>
    private static Eff Effective(Clip clip, bool rightmostPiece, Dictionary<Clip, Ghost> ghosts, List<Ghost>? overwrites)
    {
        if (ghosts.TryGetValue(clip, out var g))
            return g.Dead ? default : new Eff(true, g.Start, g.End, g.Track);

        int track = clip.Track?.Index ?? -1;
        int start = clip.Start;
        int end = clip.End;

        if (overwrites == null || track < 0 || end <= start)
            return new Eff(end > start, start, end, track);

        // Walk the covering ghosts (sorted by start) and keep the first and last surviving piece
        bool any = false;
        int firstStart = 0,
            firstEnd = 0,
            lastStart = 0,
            lastEnd = 0;
        int cursor = start;

        for (int i = 0; i < overwrites.Count; i++)
        {
            Ghost o = overwrites[i];
            if (o.Track != track || o.End <= start || o.Start >= end)
                continue;

            if (o.Start > cursor)
            {
                int pieceEnd = Math.Min(o.Start, end);
                if (!any)
                {
                    firstStart = cursor;
                    firstEnd = pieceEnd;
                    any = true;
                }
                lastStart = cursor;
                lastEnd = pieceEnd;
            }

            cursor = Math.Max(cursor, o.End);
            if (cursor >= end)
                break;
        }

        if (cursor < end)
        {
            if (!any)
            {
                firstStart = cursor;
                firstEnd = end;
                any = true;
            }
            lastStart = cursor;
            lastEnd = end;
        }

        if (!any)
            return default; // fully covered: the clip is gone

        return rightmostPiece
            ? new Eff(true, lastStart, lastEnd, track)
            : new Eff(true, firstStart, firstEnd, track);
    }
}
