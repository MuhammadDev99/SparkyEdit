namespace SparkyEdit.TimelinePanel.Features;

using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

/// <summary>
/// Magnetic snapping for one clip drag. Built once when the drag starts (the timeline does not change while
/// dragging), then queried on every pointer move.
///
/// Snap targets : frame 0, playhead, work-area in/out, markers and every edge of every clip that is NOT moving.
/// Moving edges : the start AND end of EVERY moving clip, so any clip of a multi-selection can catch a target,
///                not just the outer edges of the group.
/// Both sets are stored as sorted, de-duplicated arrays, so a query is one binary search per moving edge
/// (independent of how many clips / tracks the timeline has).
/// </summary>
public sealed class SnapSession
{
    /// <summary>How close (logical px) an edge has to get before it is pulled onto a target.</summary>
    public const float ThresholdPx = 8.0f;

    /// <summary>Upper bound for simultaneous guide lines (a big selection can align in many places at once).</summary>
    public const int MaxGuides = 8;

    private readonly int[] _targets;
    private readonly int[] _edges;

    private SnapSession(int[] targets, int[] edges)
    {
        _targets = targets;
        _edges = edges;
    }

    /// <summary>The pixel threshold in frames at the current zoom (px per frame). 0 = only exact alignment.</summary>
    public static int ThresholdFrames(float zoom) => zoom > 0f ? (int)MathF.Floor(ThresholdPx / zoom) : 0;

    public static SnapSession Create(Timeline timeline, HashSet<Clip> moving)
    {
        var targets = new List<int>(1024) { 0, timeline.PlayheadPosition };
        if (timeline.WorkAreaIn is int wIn)
            targets.Add(wIn);
        if (timeline.WorkAreaOut is int wOut)
            targets.Add(wOut);

        var markers = timeline.Markers;
        for (int i = 0; i < markers.Count; i++)
            targets.Add(markers[i].Start);

        var tracks = CollectionsMarshal.AsSpan(timeline.Tracks);
        for (int t = 0; t < tracks.Length; t++)
        {
            ReadOnlySpan<Clip> clips = CollectionsMarshal.AsSpan(tracks[t].Clips);
            for (int i = 0; i < clips.Length; i++)
            {
                Clip c = clips[i];
                if (moving.Contains(c))
                    continue;
                targets.Add(c.Start);
                targets.Add(c.End);
            }
        }

        var edges = new List<int>(moving.Count * 2);
        foreach (Clip c in moving)
        {
            edges.Add(c.Start);
            edges.Add(c.End);
        }

        return new SnapSession(SortedUnique(targets), SortedUnique(edges));
    }

    /// <summary>
    /// Snap session for edge edits (resize, ripple edit, rolling edit, rate stretch). Targets: frame 0, playhead, work-area
    /// in/out, markers and every edge of every clip that is NOT in <paramref name="excluded"/> (the clips being edited, and
    /// the clips that move along with them). The dragged edge positions (<paramref name="edgeFrames"/>) are the "edges"
    /// that get pulled onto a target.
    /// </summary>
    public static SnapSession CreateForEdges(Timeline timeline, HashSet<Clip> excluded, IEnumerable<int> edgeFrames)
    {
        var targets = new List<int>(1024) { 0, timeline.PlayheadPosition };
        if (timeline.WorkAreaIn is int wIn)
            targets.Add(wIn);
        if (timeline.WorkAreaOut is int wOut)
            targets.Add(wOut);

        var markers = timeline.Markers;
        for (int i = 0; i < markers.Count; i++)
            targets.Add(markers[i].Start);

        var tracks = CollectionsMarshal.AsSpan(timeline.Tracks);
        for (int t = 0; t < tracks.Length; t++)
        {
            ReadOnlySpan<Clip> clips = CollectionsMarshal.AsSpan(tracks[t].Clips);
            for (int i = 0; i < clips.Length; i++)
            {
                Clip c = clips[i];
                if (excluded.Contains(c))
                    continue;
                targets.Add(c.Start);
                targets.Add(c.End);
            }
        }

        return new SnapSession(SortedUnique(targets), SortedUnique([.. edgeFrames]));
    }

    /// <summary>
    /// Snap session for scrubbing the playhead (hold Ctrl). Targets: frame 0, work-area in/out, markers and every clip edge
    /// of every track. There are no "moving edges": the pointer's frame is looked up with <see cref="NearestTo"/>.
    /// </summary>
    public static SnapSession CreateForPlayhead(Timeline timeline)
    {
        var targets = new List<int>(1024) { 0 };
        if (timeline.WorkAreaIn is int wIn)
            targets.Add(wIn);
        if (timeline.WorkAreaOut is int wOut)
            targets.Add(wOut);

        var markers = timeline.Markers;
        for (int i = 0; i < markers.Count; i++)
            targets.Add(markers[i].Start);

        var tracks = CollectionsMarshal.AsSpan(timeline.Tracks);
        for (int t = 0; t < tracks.Length; t++)
        {
            ReadOnlySpan<Clip> clips = CollectionsMarshal.AsSpan(tracks[t].Clips);
            for (int i = 0; i < clips.Length; i++)
            {
                targets.Add(clips[i].Start);
                targets.Add(clips[i].End);
            }
        }

        return new SnapSession(SortedUnique(targets), []);
    }

    /// <summary>The target closest to the (fractional) frame, if it lies within <paramref name="thresholdFrames"/>; null otherwise.</summary>
    public int? NearestTo(float frame, float thresholdFrames)
    {
        if (_targets.Length == 0)
            return null;

        int idx = Array.BinarySearch(_targets, (int)MathF.Floor(frame));
        if (idx < 0)
            idx = ~idx; // first target above the frame

        int? best = null;
        float bestDist = thresholdFrames;
        int from = Math.Max(0, idx - 1);
        int to = Math.Min(_targets.Length - 1, idx + 1);
        for (int i = from; i <= to; i++)
        {
            float d = MathF.Abs(_targets[i] - frame);
            if (d <= bestDist)
            {
                bestDist = d;
                best = _targets[i];
            }
        }
        return best;
    }

    /// <summary>
    /// Snap session for dragging markers. Targets: playhead, work-area points, every clip edge and every marker
    /// that is NOT moving. The moving markers' own positions are the "edges" that get pulled onto a target.
    /// </summary>
    public static SnapSession CreateForMarkers(Timeline timeline, HashSet<Marker> moving)
    {
        var targets = new List<int>(1024) { 0, timeline.PlayheadPosition };
        if (timeline.WorkAreaIn is int wIn)
            targets.Add(wIn);
        if (timeline.WorkAreaOut is int wOut)
            targets.Add(wOut);

        var markers = timeline.Markers;
        for (int i = 0; i < markers.Count; i++)
        {
            if (!moving.Contains(markers[i]))
                targets.Add(markers[i].Start);
        }

        var tracks = CollectionsMarshal.AsSpan(timeline.Tracks);
        for (int t = 0; t < tracks.Length; t++)
        {
            ReadOnlySpan<Clip> clips = CollectionsMarshal.AsSpan(tracks[t].Clips);
            for (int i = 0; i < clips.Length; i++)
            {
                targets.Add(clips[i].Start);
                targets.Add(clips[i].End);
            }
        }

        var edges = new List<int>(moving.Count);
        foreach (Marker m in moving)
            edges.Add(m.Start);

        return new SnapSession(SortedUnique(targets), SortedUnique(edges));
    }

    /// <summary>
    /// Returns the delta adjusted so the best-matching moving edge lands exactly on its target (smallest pull
    /// wins), and fills <paramref name="guides"/> with every distinct frame that a moving edge sits exactly on
    /// afterwards. The delta is returned unchanged (and no guides are produced) when nothing is in range.
    /// </summary>
    public int Snap(int delta, int thresholdFrames, List<int> guides)
    {
        guides.Clear();
        if (_targets.Length == 0 || _edges.Length == 0)
            return delta;

        int bestDist = int.MaxValue;
        int bestAdjust = 0;

        for (int i = 0; i < _edges.Length; i++)
        {
            int moved = _edges[i] + delta;
            int diff = NearestDiff(moved, thresholdFrames);
            if (diff == int.MinValue)
                continue;

            int dist = Math.Abs(diff);
            if (dist < bestDist)
            {
                bestDist = dist;
                bestAdjust = diff;
                if (dist == 0)
                    break; // can't get better than exact
            }
        }

        if (bestDist == int.MaxValue)
            return delta;

        int snapped = delta + bestAdjust;

        // Every moving edge that now sits exactly on a target gets a guide (edges are sorted => guides are too)
        int last = int.MinValue;
        for (int i = 0; i < _edges.Length && guides.Count < MaxGuides; i++)
        {
            int landed = _edges[i] + snapped;
            if (landed != last && Array.BinarySearch(_targets, landed) >= 0)
            {
                guides.Add(landed);
                last = landed;
            }
        }

        return snapped;
    }

    /// <summary>Signed distance (target - frame) to the nearest target within the threshold, or int.MinValue.</summary>
    private int NearestDiff(int frame, int threshold)
    {
        int idx = Array.BinarySearch(_targets, frame);
        if (idx >= 0)
            return 0;

        idx = ~idx; // first target greater than frame
        int best = int.MinValue;
        int bestDist = int.MaxValue;

        if (idx < _targets.Length)
        {
            int d = _targets[idx] - frame;
            if (d <= threshold)
            {
                best = d;
                bestDist = d;
            }
        }

        if (idx > 0)
        {
            int d = frame - _targets[idx - 1];
            if (d <= threshold && d < bestDist)
                best = -d;
        }

        return best;
    }

    private static int[] SortedUnique(List<int> values)
    {
        int[] arr = [.. values];
        Array.Sort(arr);

        int w = 0;
        for (int r = 0; r < arr.Length; r++)
        {
            if (r == 0 || arr[r] != arr[w - 1])
                arr[w++] = arr[r];
        }

        if (w != arr.Length)
            Array.Resize(ref arr, w);
        return arr;
    }
}

/// <summary>
/// Magnetic snapping for the edge edits (resize, ripple edit, rolling edit, rate stretch). One instance per tool.
/// The tool calls <see cref="Begin"/> when the drag becomes active, <see cref="Apply"/> on every pointer move with the
/// frame delta it wants (already clamped to the limits) and gets back the delta to use, and <see cref="Clear"/> /
/// <see cref="Reset"/> when the gesture ends. The dragged edge of every edited clip can be pulled onto a target, the
/// amber guide line shows where it landed. Holding Ctrl (<see cref="Bypass"/>) or turning snapping off ignores it all.
/// A snap that would leave the limits the engine honours is dropped, so the committed edit never differs from the preview.
/// </summary>
public sealed class EdgeSnap
{
    private SnapSession? _session;
    private readonly List<int> _guides = [];

    /// <summary>Ctrl held: snapping is ignored for as long as it is set.</summary>
    public bool Bypass { get; set; }

    /// <summary>Builds the snap targets once for the whole drag (the timeline does not change while dragging).</summary>
    public void Begin(ITimelineCanvas canvas, HashSet<Clip> excluded, IEnumerable<int> edgeFrames)
    {
        _guides.Clear();
        _session = SnapSession.CreateForEdges(canvas.State.Timeline, excluded, edgeFrames);
    }

    /// <summary>Returns <paramref name="delta"/> pulled onto a nearby target, staying inside [min, max].</summary>
    public int Apply(ITimelineCanvas canvas, int delta, int min, int max)
    {
        var state = canvas.State;
        if (_session == null || Bypass || !TimelineContext.Instance.IsSnapping)
        {
            _guides.Clear();
            state.SnapGuideFrames = _guides;
            return delta;
        }

        int snapped = _session.Snap(delta, SnapSession.ThresholdFrames(state.Zoom), _guides);
        if (snapped < min || snapped > max)
        {
            // The target lies outside what the engine honours: the guide would not match where the edge ends up
            _guides.Clear();
            snapped = delta;
        }

        state.SnapGuideFrames = _guides; // empty = no guide
        return snapped;
    }

    /// <summary>Removes the guide line (the gesture ended or was cancelled).</summary>
    public void Clear(ITimelineCanvas? canvas)
    {
        _guides.Clear();
        if (canvas != null)
            canvas.State.SnapGuideFrames = [];
    }

    /// <summary>Forgets everything of the finished gesture.</summary>
    public void Reset()
    {
        _session = null;
        _guides.Clear();
        Bypass = false;
    }

    /// <summary>The position of the given edge (start for Head, end for Tail) of every clip.</summary>
    public static List<int> EdgeFrames(IEnumerable<Clip> clips, ClipEdge edge)
    {
        List<int> frames = [];
        foreach (Clip c in clips)
            frames.Add(edge == ClipEdge.Head ? c.Start : c.End);
        return frames;
    }

    /// <summary>
    /// The clips of a ripple edit that are no snap targets: the edited clips and, on every track that has an edited clip,
    /// the clips behind the first edit point (they move along with the edit, so their edges are not stable).
    /// </summary>
    public static HashSet<Clip> WithRippleFollowers(IEnumerable<Clip> edited)
    {
        HashSet<Clip> result = [.. edited];

        Dictionary<Track, int> firstEditEnd = [];
        foreach (Clip c in result)
        {
            if (c.Track == null)
                continue;
            firstEditEnd[c.Track] = firstEditEnd.TryGetValue(c.Track, out int end) ? Math.Min(end, c.End) : c.End;
        }

        foreach (var (track, end) in firstEditEnd)
        {
            List<Clip> list = track.Clips;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Start >= end)
                    result.Add(list[i]);
            }
        }

        // When an edited track is sync-locked, the other sync-locked tracks ripple along too (see ClipOperations.GetRippleResults),
        // so their clips behind the first edit point are no stable snap targets either
        bool anySyncLocked = false;
        int firstEnd = int.MaxValue;
        Track? anyTrack = null;
        foreach (var (track, end) in firstEditEnd)
        {
            anySyncLocked |= track.IsSyncLocked;
            firstEnd = Math.Min(firstEnd, end);
            anyTrack ??= track;
        }

        if (anySyncLocked && anyTrack != null)
        {
            foreach (Track other in anyTrack.Timeline.Tracks)
            {
                if (other.IsLocked || !other.IsSyncLocked || firstEditEnd.ContainsKey(other))
                    continue;

                List<Clip> list = other.Clips;
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i].Start >= firstEnd)
                        result.Add(list[i]);
                }
            }
        }

        return result;
    }
}
