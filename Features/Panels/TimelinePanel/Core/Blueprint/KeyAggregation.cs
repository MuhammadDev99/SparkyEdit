using SparkyEdit.EffectsPanel;
using System;
using System.Collections.Generic;

namespace SparkyEdit.TimelinePanel.Core;

// MULTI-CLIP KEYFRAMING: the rules, in ONE place. Everything that shows or navigates keys of several selected clips reads through
// here (the Effect Controls model, the lanes, the diamond, J / L / Up / Down), so what is drawn is what is edited.
//
//   LOCAL TIME    ONLY clip-local time exists. A key "at second 2" sits at second 2 of EVERY selected clip, wherever each clip lies on
//                 the timeline. The lanes are as long as the LONGEST selected clip. The playhead is turned into local time through
//                 one reference clip (the first selected clip the playhead is inside, else the first selected clip).
//   REACH         A clip is only touched at local time t when t < its length. A clip shorter than t gets no key there, is not
//                 shown there and is not in conflict there.
//   VOTERS        The clips that count for one effect: the ones whose type supports it. Locked clips do not count (edits skip them);
//                 when EVERY supporting clip is locked they do count and the panel is read-only.
//   SHOWN KEY     A time is shown when EVERY clip that reaches it has a key there (keyframing on). If one reaching clip lacks it
//                 (no key, keyframing off, empty track, dormant keys) that is a conflict and the key is not shown. Where only some
//                 clips reach it, those decide.
//   VALUES        A shown key takes its value / interpolation / speed curve from the first reaching clip; differing values are
//                 reported as Mixed by the panel, never merged.
public static class KeyAggregation
{
    /// <summary>The clip-local time t lies on one of the clip's own frames (the clip is long enough to reach it).</summary>
    public static bool Covers(Clip clip, int t) => t >= 0 && t < SpeedRamp.KeyDurationOf(clip);

    /// <summary>The clip the playhead is measured against: the first selected clip the playhead is inside, else the first selected clip.</summary>
    public static Clip? Reference(IReadOnlyList<Clip> targets, int playhead)
    {
        foreach (Clip clip in targets)
        {
            if (playhead >= clip.Start && playhead < clip.End)
                return clip;
        }
        return targets.Count > 0 ? targets[0] : null;
    }

    /// <summary>The playhead as local time (may be negative or past the end of some clips).</summary>
    public static int LocalTime(IReadOnlyList<Clip> targets, int playhead) =>
        Reference(targets, playhead) is { } reference ? playhead - reference.Start : playhead;

    /// <summary>Timeline frame of local time t on the reference clip (where the playhead goes to show local time t).</summary>
    public static int TimelineOf(IReadOnlyList<Clip> targets, int playhead, int t) =>
        Reference(targets, playhead) is { } reference ? reference.Start + t : t;

    /// <summary>Length of the longest target: the lanes' time range.</summary>
    public static int LongestDuration(IReadOnlyList<Clip> targets, bool followRampLength = false)
    {
        int longest = 0;
        foreach (Clip clip in targets)
            longest = Math.Max(longest, followRampLength ? clip.Duration : SpeedRamp.BaseDurationOf(clip));
        return longest;
    }

    /// <summary>The clips that count for this effect, and whether any of them can be edited.</summary>
    public static List<Clip> Voters(IReadOnlyList<Clip> targets, EffectRef fx, out bool editable)
    {
        var all = new List<Clip>(targets.Count);
        var unlocked = new List<Clip>(targets.Count);
        EffectDef? def = EffectRegistry.Find(fx.DefId);
        if (def != null && fx.Instance != 0)
            def = def with { Instance = fx.Instance };
        if (def != null)
        {
            foreach (Clip clip in targets)
            {
                if (!def.AppliesToClip(clip))
                    continue;
                all.Add(clip);
                if (clip.Track is { IsLocked: false })
                    unlocked.Add(clip);
            }
        }
        editable = unlocked.Count > 0;
        return editable ? unlocked : all;
    }

    /// <summary>The key a clip has at local time t, only while keyframing is on for the parameter.</summary>
    public static Keyframe? KeyAt(Clip clip, EffectRef fx, string key, int t)
    {
        if (!Covers(clip, t) || !ClipEffects.IsAnimated(clip.Effects, fx, key))
            return null;
        foreach (Keyframe k in ClipEffects.KeysOf(clip.Effects, fx, key))
        {
            if (k.Frame == t)
                return k;
        }
        return null;
    }

    /// <summary>True when every voter has keyframing on for the parameter (false with no voters).</summary>
    public static bool AllAnimated(IReadOnlyList<Clip> targets, EffectRef fx, string key)
    {
        List<Clip> voters = Voters(targets, fx, out _);
        if (voters.Count == 0)
            return false;
        foreach (Clip clip in voters)
        {
            if (!ClipEffects.IsAnimated(clip.Effects, fx, key))
                return false;
        }
        return true;
    }

    /// <summary>The shown keys of a parameter, ascending, at local times.</summary>
    public static List<Keyframe> Aggregate(IReadOnlyList<Clip> voters, EffectRef fx, string key)
    {
        var frames = new SortedSet<int>();
        foreach (Clip clip in voters)
        {
            if (!ClipEffects.IsAnimated(clip.Effects, fx, key))
                continue;
            foreach (Keyframe k in ClipEffects.KeysOf(clip.Effects, fx, key))
            {
                if (Covers(clip, k.Frame))
                    frames.Add(k.Frame);
            }
        }

        var result = new List<Keyframe>(frames.Count);
        foreach (int t in frames)
        {
            Keyframe? first = null;
            bool conflict = false;
            foreach (Clip clip in voters)
            {
                if (!Covers(clip, t))
                    continue;
                Keyframe? k = KeyAt(clip, fx, key, t);
                if (k == null)
                {
                    conflict = true;
                    break;
                }
                first ??= k;
            }
            if (!conflict && first is { } f)
                result.Add(f);
        }
        return result;
    }

    /// <summary>
    /// The keys of a parameter whose keyframing is OFF but that are still stored (shown dimmed, never edited): taken from the first
    /// clip that has any, at local times.
    /// </summary>
    public static List<Keyframe> DormantKeys(IReadOnlyList<Clip> voters, EffectRef fx, string key)
    {
        var result = new List<Keyframe>();
        foreach (Clip clip in voters)
        {
            if (!ClipEffects.HasDormantKeys(clip.Effects, fx, key))
                continue;
            foreach (Keyframe k in ClipEffects.KeysOf(clip.Effects, fx, key))
            {
                if (Covers(clip, k.Frame))
                    result.Add(k);
            }
            break;
        }
        return result;
    }

    /// <summary>At local time t: how many voters reach it, and how many of those have a key there.</summary>
    public static void Count(IReadOnlyList<Clip> voters, EffectRef fx, string key, int t, out int covering, out int keyed)
    {
        covering = 0;
        keyed = 0;
        foreach (Clip clip in voters)
        {
            if (!Covers(clip, t))
                continue;
            covering++;
            if (KeyAt(clip, fx, key, t) != null)
                keyed++;
        }
    }

    /// <summary>The diamond is lit when every clip that reaches local time t has a key there.</summary>
    public static bool KeyHere(IReadOnlyList<Clip> voters, EffectRef fx, string key, int t)
    {
        Count(voters, fx, key, t, out int covering, out int keyed);
        return covering > 0 && keyed == covering;
    }

    /// <summary>Some voter has a key exactly here (what the Delete shortcut removes when no key is selected).</summary>
    public static bool AnyKeyAt(IReadOnlyList<Clip> targets, EffectRef fx, string key, int t)
    {
        foreach (Clip clip in Voters(targets, fx, out _))
        {
            if (KeyAt(clip, fx, key, t) != null)
                return true;
        }
        return false;
    }

    /// <summary>The local time of the nearest shown key before / after local time <paramref name="t"/> (null = none).</summary>
    public static int? NearestKey(IReadOnlyList<Clip> targets, EffectRef fx, string key, int t, bool forward)
    {
        List<Clip> voters = Voters(targets, fx, out _);
        int? best = null;
        foreach (Keyframe k in Aggregate(voters, fx, key))
        {
            if (forward && k.Frame > t && best == null)
                best = k.Frame;
            else if (!forward && k.Frame < t)
                best = k.Frame;
        }
        return best;
    }

    /// <summary>What the keys behind these refs (local times) hold: each copy comes from the first clip that has the key.</summary>
    public static List<KeyCopy> CopyKeys(IReadOnlyList<Clip> targets, IReadOnlyList<KeyRef> keys)
    {
        var list = new List<KeyCopy>(keys.Count);
        foreach (KeyRef r in keys)
        {
            foreach (Clip clip in Voters(targets, r.Fx, out _))
            {
                if (KeyAt(clip, r.Fx, r.Key, r.Frame) is not { } k)
                    continue;
                if (EffectData.FindCurveControlByAnchor(r.Fx.DefId, r.Key) is { } ctrl)
                {
                    foreach (string subKey in EffectData.AllKeys(ctrl))
                    {
                        if (KeyAt(clip, r.Fx, subKey, r.Frame) is { } subK)
                            list.Add(new KeyCopy(r.Fx, subKey, subK));
                    }
                }
                else
                {
                    list.Add(new KeyCopy(r.Fx, r.Key, k));
                }
                break;
            }
        }
        return list;
    }
}
