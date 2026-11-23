namespace SparkyEdit.Paths;

using SparkyEdit.TimelinePanel.Core;
using System.Collections.Generic;

/// <summary>
/// A PAUSE in a motion path: consecutive Position keys that hold the same position (a clip that waits there). The path has ONE point there, not several on top of each other,
/// so the overlays (<see cref="PathOverlay"/>, <see cref="PathOverlay3D"/>) show one point, and every edit of that point (move, handles, sharp / round, delete, see <see cref="PathPose"/>)
/// applies to all of its keys, so a pause never falls apart. The leg between two keys of a pause is not drawn: it has no length, and the evaluation holds still there
/// (see <see cref="KeyframeTrack.SameValue"/>). Pure maths on a key list (sorted by frame): nothing is stored, nothing is changed.
/// </summary>
public static class PathRuns
{
    /// <summary>The keys <c>First</c> .. <c>Last</c> (indices into the key list) are one point. A normal point is a run of one key (First == Last).</summary>
    public readonly record struct Run(int First, int Last);

    /// <summary>Splits the keys into points: every run of consecutive keys with the same value is one. An empty key list has none.</summary>
    public static List<Run> Of(IReadOnlyList<Keyframe> keys)
    {
        var runs = new List<Run>();
        int start = 0;
        for (int i = 1; i <= keys.Count; i++)
        {
            if (i < keys.Count && KeyframeTrack.SameValue(keys[i - 1].Value, keys[i].Value))
                continue;
            runs.Add(new Run(start, i - 1));
            start = i;
        }
        return runs;
    }

    /// <summary>The point the key at <paramref name="index"/> belongs to (the same split as <see cref="Of"/>).</summary>
    public static Run Around(IReadOnlyList<Keyframe> keys, int index)
    {
        int first = index;
        int last = index;
        while (first > 0 && KeyframeTrack.SameValue(keys[first - 1].Value, keys[first].Value))
            first--;
        while (last + 1 < keys.Count && KeyframeTrack.SameValue(keys[last].Value, keys[last + 1].Value))
            last++;
        return new Run(first, last);
    }

    /// <summary>The frames of all keys of the point that the key at <paramref name="frame"/> belongs to (just that frame when there is no such key or the point is a single key).</summary>
    public static List<int> FramesAt(IReadOnlyList<Keyframe> keys, int frame)
    {
        for (int i = 0; i < keys.Count; i++)
        {
            if (keys[i].Frame != frame)
                continue;
            Run run = Around(keys, i);
            var frames = new List<int>(run.Last - run.First + 1);
            for (int k = run.First; k <= run.Last; k++)
                frames.Add(keys[k].Frame);
            return frames;
        }
        return [frame];
    }

    /// <summary>True when the path bends at this point: the leg that arrives at it, or a leg that leaves it, is Smooth (a pause has several keys, any of them counts).</summary>
    public static bool Bends(IReadOnlyList<Keyframe> keys, Run run)
    {
        for (int i = run.First; i <= run.Last; i++)
        {
            if (keys[i].Out == Interpolation.Smooth)
                return true;
        }
        return run.First > 0 && keys[run.First - 1].Out == Interpolation.Smooth;
    }

    /// <summary>True for a sharp point (W): handles of length 0 on both sides, no curve. The edits give every key of a pause the same handles, so the first key speaks for the point.</summary>
    public static bool IsSharp(IReadOnlyList<Keyframe> keys, Run run)
    {
        Keyframe key = keys[run.First];
        return key.Handle is { } handle && KeyframeTrack.IsZeroHandle(handle) && (key.HandleIn is not { } handleIn || KeyframeTrack.IsZeroHandle(handleIn));
    }
}
