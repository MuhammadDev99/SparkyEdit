using SparkyEdit.PlaybackPipeline.SceneComposition;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace SparkyEdit.TimelinePanel.Core;

/// <summary>
/// A Speed Ramp whose Speed is driven by a Link effect. A Link reads its source in TIMELINE time, so the map here is integrated forward in timeline frames:
/// <c>s(t + 1) = s(t) + m(t)</c> (s = un-ramped base frame, m = linked speed multiplier at timeline offset t).
/// <para>
/// A source may be the sound of the ramped clip itself (or of its linked audio). That is not a loop: while frame t is worked out, a request for the same map is answered
/// from the frames already integrated, extrapolated with the last speed.
/// </para>
/// <para>Linked audio / video partners that carry the ramp but no Link of their own use the map of the partner that has it, so sound and picture stay together.</para>
/// </summary>
public static class SpeedLink
{
    /// <summary>The Speed Ramp checkbox: true = the clip's length follows the linked speed so that its source range is played exactly; false = the length stays.</summary>
    public const string FitKey = "linkfit";

    private sealed class Map
    {
        public int Key;
        public readonly List<double> Base = [0.0]; // Base[t] = base frame at timeline offset t
        public double LastRate = 1.0;
    }

    private static readonly ConditionalWeakTable<Clip, Map> s_maps = new();

    [ThreadStatic]
    private static Dictionary<Clip, Map>? t_building;

    /// <summary>True when an enabled Link on this clip targets the Speed of its active Speed Ramp.</summary>
    public static bool HasOwnLink(Clip clip)
    {
        if (clip.Effects is not { HasLinks: true } effects || !SpeedRamp.TryGetActive(clip, out EffectInstance ramp))
            return false;
        int code = LinkResolver.CodeOf(ramp.Ref, SpeedRamp.SpeedKey, 0);
        for (int i = 0; i < effects.Items.Count; i++)
        {
            EffectInstance item = effects.Items[i];
            if (item.Enabled
                && string.Equals(item.Ref.DefId, ClipEffects.LinkDefId, StringComparison.Ordinal)
                && (int)Math.Round(ClipEffects.Get(effects, item.Ref, LinkResolver.TargetKey, 0).X) == code)
                return true;
        }
        return false;
    }

    /// <summary>The clip whose Link decides the speed of <paramref name="clip"/>: itself, or a linked partner starting on the same frame; null when the speed is not linked.</summary>
    public static Clip? DriverOf(Clip clip)
    {
        if (!SpeedRamp.TryGetActive(clip, out _))
            return null;
        if (HasOwnLink(clip))
            return clip;
        if (clip.LinkId is not int linkId || clip.Track?.Timeline is not { } timeline)
            return null;
        foreach (Track track in timeline.Tracks)
        {
            for (int i = 0; i < track.Clips.Count; i++)
            {
                Clip other = track.Clips[i];
                if (!ReferenceEquals(other, clip) && other.LinkId == linkId && other.Start == clip.Start && HasOwnLink(other))
                    return other;
            }
        }
        return null;
    }

    /// <summary>The base frame at timeline offset <paramref name="offset"/> when the speed of the clip is linked.</summary>
    public static bool TryBaseFrame(Clip clip, double offset, out double baseFrame)
    {
        baseFrame = 0.0;
        if (DriverOf(clip) is not { } driver)
            return false;

        if (t_building != null && t_building.TryGetValue(driver, out Map? partial))
        {
            baseFrame = Read(partial, offset);
            return true;
        }

        Map map = MapOf(driver);
        if (offset > 0.0)
            Extend(driver, map, (int)Math.Min(Math.Ceiling(offset), Limits.TimelineMaxFrames));
        else if (map.Base.Count == 1)
            Extend(driver, map, 1);
        baseFrame = Read(map, offset);
        return true;
    }

    /// <summary>The timeline offset at which the linked map reaches <paramref name="baseFrame"/>.</summary>
    public static bool TryTimelineFrame(Clip clip, double baseFrame, out double offset)
    {
        offset = 0.0;
        if (!TryBaseFrame(clip, 0.0, out _) || DriverOf(clip) is not { } driver)
            return false;
        Map map = t_building != null && t_building.TryGetValue(driver, out Map? partial) ? partial : MapOf(driver);
        if (baseFrame <= 0.0)
        {
            double first = map.Base.Count > 1 ? map.Base[1] : map.LastRate;
            offset = baseFrame / Math.Max(1e-6, first);
            return true;
        }
        bool canGrow = t_building == null || !t_building.ContainsKey(driver);
        while (canGrow && map.Base[^1] < baseFrame && map.Base.Count <= Limits.TimelineMaxFrames)
            Extend(driver, map, Math.Min(Limits.TimelineMaxFrames, map.Base.Count + 255));

        int found = map.Base.BinarySearch(baseFrame);
        if (found >= 0)
        {
            offset = found;
            return true;
        }
        int upper = ~found;
        if (upper >= map.Base.Count)
        {
            offset = map.Base.Count - 1 + ((baseFrame - map.Base[^1]) / Math.Max(1e-6, map.LastRate));
            return true;
        }
        double lo = map.Base[upper - 1];
        offset = upper - 1 + ((baseFrame - lo) / Math.Max(1e-9, map.Base[upper] - lo));
        return true;
    }

    /// <summary>True when the driver of <paramref name="clip"/> asks for the length to follow the speed.</summary>
    public static bool FitsLength(Clip driver) =>
        SpeedRamp.TryGetActive(driver, out EffectInstance ramp) && SpeedRamp.FindEntry(ramp, FitKey) is { } entry && entry.Static.X != 0.0;

    private static double Read(Map map, double offset)
    {
        List<double> b = map.Base;
        if (offset <= 0.0)
            return offset * (b.Count > 1 ? b[1] : map.LastRate);
        int last = b.Count - 1;
        if (offset >= last)
            return b[last] + ((offset - last) * map.LastRate);
        int k = (int)offset;
        return b[k] + ((b[k + 1] - b[k]) * (offset - k));
    }

    private static Map MapOf(Clip driver)
    {
        var hash = new HashCode();
        hash.Add(driver.Effects?.ContentHash ?? 0);
        hash.Add(LinkResolver.SignatureOf(driver));
        hash.Add(driver.Start);
        hash.Add(driver.Duration);
        hash.Add(driver.SourceIn);
        hash.Add(driver.Speed);
        hash.Add(driver.IsReversed);
        hash.Add(driver.Track?.Timeline?.FrameRate.ToFps() ?? 30.0);
        int key = hash.ToHashCode();

        lock (s_maps)
        {
            if (s_maps.TryGetValue(driver, out Map? known) && known.Key == key)
                return known;
            var map = new Map { Key = key };
            s_maps.AddOrUpdate(driver, map);
            return map;
        }
    }

    private static void Extend(Clip driver, Map map, int upTo)
    {
        lock (map)
        {
            if (map.Base.Count > upTo || !SpeedRamp.TryGetActive(driver, out EffectInstance ramp))
                return;
            t_building ??= [];
            t_building[driver] = map;
            int missingBefore = LinkResolver.MissingPeaks;
            try
            {
                while (map.Base.Count <= upTo)
                {
                    int t = map.Base.Count - 1;
                    double s = map.Base[t];
                    // the ramp's own value (keys included) is what stays when the Link has nothing to follow
                    var own = new ParamValue(SpeedRamp.MultiplierAtBase(ramp, s) * 100.0);
                    double percent = LinkResolver.Apply(driver, ramp.Ref, SpeedRamp.SpeedKey, t, own, null).X;
                    map.LastRate = Math.Clamp(percent, SpeedRamp.MinPercent, SpeedRamp.MaxPercent) / 100.0;
                    map.Base.Add(s + map.LastRate);
                }
            }
            finally
            {
                t_building.Remove(driver);
                if (LinkResolver.MissingPeaks != missingBefore)
                    map.Key = ~map.Key; // audio peaks were not there yet: work the map out again next time
            }
        }
    }
}
