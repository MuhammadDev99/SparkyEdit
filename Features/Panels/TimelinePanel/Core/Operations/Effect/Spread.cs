using System;
using System.Collections.Generic;

namespace SparkyEdit.TimelinePanel.Core;

/// <summary>
/// Spreading a value over clips by how high they are on the timeline (Ctrl + drag on Position in the Effect Controls).
/// Every clip moves by step x its height rank: the lowest track that holds a clip of the request is 0 (it stays), the next
/// one up is 1, and so on. Empty tracks in between do not count; clips on the same track share a rank. Audio clips are left
/// out when there is anything else in the request, so the sound linked to a video does not take up a height.
/// Ctrl + Shift + drag spreads by the size of the elements instead: every height rank sits one edge-to-edge distance above the
/// one below it: the neighbouring edges are exactly one gap apart (gap 0 = touching), whatever the sizes. The layout starts from the
/// lowest clip's own value, so clips that were at different places before end up evenly spaced.
/// </summary>
public static class ParamSpread
{
    /// <summary>Clip id -> height rank, for the clips the effect can be edited on (unlocked track, right type).</summary>
    public static Dictionary<int, int> TrackRanks(IReadOnlyList<Clip> clips, EffectRef fx)
    {
        EffectDef? def = EffectRegistry.Find(fx.DefId);
        List<Clip> editable = [];
        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            if (def != null && clip.Track != null && !clip.Track.IsLocked && def.AppliesToClip(clip))
                editable.Add(clip);
        }
        if (editable.Exists(static c => c.Type != ClipType.Audio))
            editable.RemoveAll(static c => c.Type == ClipType.Audio);

        SortedSet<int> tracks = [];
        foreach (Clip clip in editable)
            tracks.Add(clip.Track.Index);

        List<int> order = [.. tracks];
        Dictionary<int, int> ranks = new(editable.Count);
        foreach (Clip clip in editable)
            ranks[clip.Id] = order.BinarySearch(clip.Track.Index);
        return ranks;
    }

    /// <summary>True when the clips sit on at least two different heights, so a spread moves them apart.</summary>
    public static bool CanSpread(IReadOnlyList<Clip> clips, EffectRef fx)
    {
        foreach (int rank in TrackRanks(clips, fx).Values)
        {
            if (rank > 0)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Clip id -> how far its centre is from the centre of the lowest rank when every rank touches the one below it (same unit as
    /// <paramref name="extent"/>, which gives a clip's size along the dragged axis). Clips sharing a rank count with the biggest of them.
    /// </summary>
    public static Dictionary<int, double> EdgeDistances(IReadOnlyList<Clip> clips, EffectRef fx, Func<Clip, double> extent)
    {
        Dictionary<int, int> ranks = TrackRanks(clips, fx);
        int top = 0;
        foreach (int rank in ranks.Values)
            top = Math.Max(top, rank);

        double[] size = new double[top + 1];
        for (int i = 0; i < clips.Count; i++)
        {
            if (ranks.TryGetValue(clips[i].Id, out int rank))
                size[rank] = Math.Max(size[rank], Math.Max(0.0, extent(clips[i])));
        }

        double[] distance = new double[top + 1];
        for (int r = 1; r <= top; r++)
            distance[r] = distance[r - 1] + (size[r - 1] + size[r]) / 2.0;

        Dictionary<int, double> result = new(ranks.Count);
        foreach ((int id, int rank) in ranks)
            result[id] = distance[rank];
        return result;
    }

    /// <summary>
    /// The value of every editable clip: its own value now + <paramref name="shared"/> (the same for all) +
    /// <paramref name="step"/> x its rank, on one component. <paramref name="localFrame"/> gives the clip-local time to read at.
    /// With <paramref name="sizeGap"/> and <paramref name="extent"/> the clips are instead laid out edge to edge: every clip = the lowest clip's value +
    /// <paramref name="shared"/> + <see cref="EdgeDistances"/> + sizeGap x rank (so the gap between neighbouring edges is sizeGap).
    /// </summary>
    public static Dictionary<int, ParamValue> Values(
        IReadOnlyList<Clip> clips, EffectRef fx, ParamDef param, int component, double shared, double step, Func<Clip, int> localFrame,
        double? sizeGap = null, Func<Clip, double>? extent = null)
    {
        Dictionary<int, int> ranks = TrackRanks(clips, fx);
        Dictionary<int, double>? edge = extent != null && sizeGap.HasValue ? EdgeDistances(clips, fx, extent) : null;
        double lowest = 0.0; // the value the edge to edge layout grows from: the lowest rank's own value
        if (edge != null)
        {
            for (int i = 0; i < clips.Count; i++)
            {
                if (ranks.TryGetValue(clips[i].Id, out int r) && r == 0)
                {
                    int f = Math.Clamp(localFrame(clips[i]), 0, Math.Max(0, clips[i].Duration - 1));
                    lowest = ClipEffects.Get(clips[i].Effects, fx, param.Key, f, param.Default)[component];
                    break;
                }
            }
        }
        Dictionary<int, ParamValue> values = new(ranks.Count);
        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            if (!ranks.TryGetValue(clip.Id, out int rank))
                continue;
            int frame = Math.Clamp(localFrame(clip), 0, Math.Max(0, clip.Duration - 1));
            ParamValue now = ClipEffects.Get(clip.Effects, fx, param.Key, frame, param.Default);
            double from = now[component], sized = 0.0;
            if (edge != null && edge.TryGetValue(clip.Id, out double distance))
            {
                from = lowest;
                sized = distance + sizeGap!.Value * rank;
            }
            double moved = Math.Clamp(from + shared + step * rank + sized, param.Min, param.Max);
            values[clip.Id] = now.WithComponent(component, moved);
        }
        return values;
    }
}
