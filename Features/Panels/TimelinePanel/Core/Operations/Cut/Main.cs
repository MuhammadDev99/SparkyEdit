namespace SparkyEdit.TimelinePanel.Core;

using System;
using System.Collections.Generic;

public class CutOperations : ICutOperations
{
    private readonly List<Cut> _selectedCuts = [];

    public event Action? SelectionChanged;

    // =====================================================================
    // Which cuts exist
    // =====================================================================

    /// <summary>Scans the clips of every unlocked track for deletable cuts. track.Clips is sorted, so this is O(N).</summary>
    public IReadOnlyList<Cut> GetAll(Timeline? timeline = null)
    {
        Timeline target = timeline ?? TimelineOperations.ActiveTimeline;
        List<Cut> cuts = [];

        for (int t = 0; t < target.Tracks.Count; t++)
        {
            Track track = target.Tracks[t];
            if (track.IsLocked)
                continue;

            List<Clip> clips = track.Clips;
            for (int i = 0; i < clips.Count - 1; i++)
            {
                if (CanDelete(clips[i], clips[i + 1]))
                    cuts.Add(new Cut { Left = clips[i], Right = clips[i + 1] });
            }
        }

        return cuts;
    }

    public Cut? GetAt(Clip clip, ClipEdge edge)
    {
        if (clip?.Track == null)
            return null;

        List<Clip> list = clip.Track.Clips;
        int idx = IndexOf(list, clip);
        if (idx < 0)
            return null;

        int leftIdx = edge == ClipEdge.Tail ? idx : idx - 1;
        if (leftIdx < 0 || leftIdx >= list.Count - 1)
            return null;

        Clip left = list[leftIdx];
        Clip right = list[leftIdx + 1];
        return CanDelete(left, right) ? new Cut { Left = left, Right = right } : null;
    }

    /// <summary>
    /// A cut is deletable when the clip before and the clip after it are the same clip that was split and has not been
    /// touched since: they touch, sit on the same unlocked track, show the same media with the same speed, direction,
    /// colour and switches, the right one continues exactly where the left one's source ends (so neither was moved,
    /// slipped, stretched nor trimmed apart), and no transition hangs on the cut.
    /// Rolling the cut keeps it deletable (the media is still continuous); anything else that touches one half does not.
    /// </summary>
    public bool CanDelete(Clip left, Clip right)
    {
        if (left == null || right == null || ReferenceEquals(left, right))
            return false;

        Track? track = left.Track;
        if (track == null || !ReferenceEquals(track, right.Track) || track.IsLocked)
            return false;

        if (left.End != right.Start || left.Duration <= 0 || right.Duration <= 0)
            return false;

        if (left.Type != right.Type || !ReferenceEquals(left.Asset, right.Asset))
            return false;

        if (left.Speed != right.Speed || left.IsReversed != right.IsReversed)
            return false;

        if (left.IsEnabled != right.IsEnabled || left.FxEnabled != right.FxEnabled || !Equals(left.Color, right.Color))
            return false;

        // Effects must match too (a split inside an animation is only a through-edit if the values line up)
        if (!Equals(left.Effects, right.Effects))
            return false;

        // The source of the right half starts where the left half's ends: the very same rule Split uses to advance the
        // source-in. At a speed other than 1 the rounding of earlier edits can be one frame off, so that much is allowed.
        int expectedSourceIn = ClipOperations.SourceInAfter(left, left.Duration);
        int tolerance = left.Speed == 1.0 ? 0 : 1;
        if (Math.Abs(right.SourceIn - expectedSourceIn) > tolerance)
            return false;

        return !HasTransitionOnCut(track, left, right);
    }

    /// <summary>A transition that is anchored to the cut (a tail of the left clip, a head of the right clip, or one between them).</summary>
    private static bool HasTransitionOnCut(Track track, Clip left, Clip right)
    {
        List<Transition> transitions = track.Transitions;
        for (int i = 0; i < transitions.Count; i++)
        {
            Transition tr = transitions[i];
            if (ReferenceEquals(tr.ClipLeft, left) || ReferenceEquals(tr.ClipRight, right))
                return true;
        }

        return false;
    }

    private static int IndexOf(List<Clip> list, Clip clip)
    {
        int low = 0;
        int high = list.Count - 1;
        while (low <= high)
        {
            int mid = (low + high) >> 1;
            Clip m = list[mid];
            if (ReferenceEquals(m, clip))
                return mid;

            if (m.Start < clip.Start)
                low = mid + 1;
            else if (m.Start > clip.Start)
                high = mid - 1;
            else
                return list.IndexOf(clip);
        }

        return list.IndexOf(clip);
    }

    // =====================================================================
    // Delete
    // =====================================================================

    /// <summary>
    /// Joins the clips on both sides of each cut: the left clip (its id, head, head transition, links and groups) grows
    /// to cover the right clip, which is removed. A transition that hung off the right clip's tail now hangs off the
    /// joined clip. A chain A|B|C with both cuts selected becomes one clip. Nothing moves and no track ripples.
    /// Cuts that no longer exist, cannot be deleted any more, or sit on locked tracks are ignored.
    /// </summary>
    public void Delete(IReadOnlyList<Cut> cuts)
    {
        if (cuts == null || cuts.Count == 0)
            return;

        Timeline timeline = TimelineOperations.ActiveTimeline;

        // 1. Keep the cuts that are legal right now, per track
        Dictionary<Track, List<Cut>> byTrack = [];
        int validCount = 0;
        for (int i = 0; i < cuts.Count; i++)
        {
            Cut? cut = cuts[i];
            if (cut?.Left?.Track == null || !timeline.Tracks.Contains(cut.Left.Track))
                continue;

            if (!ClipOperations.IsClipAlive(cut.Left) || !ClipOperations.IsClipAlive(cut.Right) || !CanDelete(cut.Left, cut.Right))
                continue;

            if (!byTrack.TryGetValue(cut.Left.Track, out List<Cut>? list))
            {
                list = [];
                byTrack[cut.Left.Track] = list;
            }

            if (list.Exists(c => c.Matches(cut)))
                continue;

            list.Add(cut);
            validCount++;
        }

        if (validCount == 0)
            throw CutErrors.NothingToDelete();

        // 2. Apply
        using var _ = ChangeTracker.Track(label: validCount > 1 ? "Delete Cuts" : "Delete Cut");

        foreach ((Track track, List<Cut> list) in byTrack)
        {
            list.Sort(static (a, b) => a.Left.Start.CompareTo(b.Left.Start));

            // right clip -> the clip that now covers it (a chain A|B|C: B -> A, C -> A)
            Dictionary<Clip, Clip> joinedInto = [];
            HashSet<Clip> removed = [];

            for (int i = 0; i < list.Count; i++)
            {
                Clip left = list[i].Left;
                Clip right = list[i].Right;

                Clip survivor = left;
                while (joinedInto.TryGetValue(survivor, out Clip? next))
                    survivor = next;

                survivor.Duration = right.End - survivor.Start;
                joinedInto[right] = survivor;
                removed.Add(right);
            }

            track.Clips.RemoveAll(removed.Contains);

            // Transitions that hung off a removed clip's tail follow the clip that covers it now
            for (int j = 0; j < track.Transitions.Count; j++)
            {
                Transition tr = track.Transitions[j];
                if (tr.ClipLeft != null && joinedInto.TryGetValue(tr.ClipLeft, out Clip? covering))
                    tr.ClipLeft = covering;
            }

            ClipOperations.UpdateTransitionsForTrack(track);
        }

        // The cuts are gone
        Deselect();
    }

    // =====================================================================
    // Selection
    // =====================================================================

    public IReadOnlyList<Cut> GetSelected()
    {
        Prune();
        return [.. _selectedCuts];
    }

    public bool IsSelected(Cut cut)
    {
        for (int i = 0; i < _selectedCuts.Count; i++)
        {
            if (_selectedCuts[i].Matches(cut))
                return true;
        }
        return false;
    }

    public void Select(IReadOnlyList<Cut> cuts)
    {
        bool changed = ClearInternal();
        changed |= AddInternal(cuts);
        if (changed)
            SelectionChanged?.Invoke();
    }

    public void Add(IReadOnlyList<Cut> cuts)
    {
        if (AddInternal(cuts))
            SelectionChanged?.Invoke();
    }

    public void Toggle(Cut cut)
    {
        if (cut == null)
            return;

        for (int i = 0; i < _selectedCuts.Count; i++)
        {
            if (_selectedCuts[i].Matches(cut))
            {
                _selectedCuts[i].IsSelected = false;
                _selectedCuts.RemoveAt(i);
                SelectionChanged?.Invoke();
                return;
            }
        }

        AddInternal([cut]);
        SelectionChanged?.Invoke();
    }

    public void Deselect()
    {
        if (ClearInternal())
            SelectionChanged?.Invoke();
    }

    private bool ClearInternal()
    {
        if (_selectedCuts.Count == 0)
            return false;

        for (int i = 0; i < _selectedCuts.Count; i++)
            _selectedCuts[i].IsSelected = false;
        _selectedCuts.Clear();
        return true;
    }

    private bool AddInternal(IReadOnlyList<Cut> cuts)
    {
        bool added = false;
        for (int i = 0; i < cuts.Count; i++)
        {
            Cut cut = cuts[i];
            if (cut?.Left?.Track == null || IsSelected(cut))
                continue;

            cut.IsSelected = true;
            _selectedCuts.Add(cut);
            added = true;
        }
        return added;
    }

    /// <summary>Drops selected cuts that an edit has since changed, joined or removed.</summary>
    private void Prune()
    {
        if (_selectedCuts.Count == 0)
            return;

        Timeline timeline = TimelineOperations.ActiveTimeline;
        bool removed = false;
        for (int i = _selectedCuts.Count - 1; i >= 0; i--)
        {
            Cut cut = _selectedCuts[i];
            if (cut.Left.Track != null
                && timeline.Tracks.Contains(cut.Left.Track)
                && ClipOperations.IsClipAlive(cut.Left)
                && ClipOperations.IsClipAlive(cut.Right)
                && CanDelete(cut.Left, cut.Right))
                continue;

            cut.IsSelected = false;
            _selectedCuts.RemoveAt(i);
            removed = true;
        }

        if (removed)
            SelectionChanged?.Invoke();
    }
}

public static class CutErrors
{
    // Illegal operation: the cuts are gone, were changed, or sit on locked tracks
    public static InvalidOperationException NothingToDelete() =>
        new("Nothing to do: the cuts no longer exist, cannot be joined any more, or are on locked tracks.");
}
