using System;
using System.Collections.Generic;

namespace SparkyEdit.TimelinePanel.Core;

/// <summary>
/// The Reverse Playback effect (<c>"kind": "reverse"</c>, <c>Effects/Time/reverseplayback.speffect</c>). It has no shader: every enabled copy with its "Reversed" box ticked flips the direction of the clip,
/// so one copy plays it backwards, two play it forwards again, three backwards ... (the clip is reversed when an ODD number of copies is on).
/// Playback, audio, tracking and export already read <see cref="Clip.IsReversed"/>, so this class only keeps that flag in step with the effect (and with the clip's linked audio/video partners).
/// Must be called inside <see cref="ChangeTracker.Track"/>, so the flag and the effect are one undo step.
/// </summary>
internal static class ReverseEffect
{
    public const string DefId = ClipEffects.ReverseDefId;
    public const string ReversedKey = "reversed";

    /// <summary>True when <paramref name="clip"/> carries an odd number of Reverse Playback copies that are switched on and have "Reversed" ticked (default ticked).</summary>
    public static bool IsOn(Clip clip)
    {
        int flips = 0;
        if (clip.Effects != null)
        {
            foreach (EffectInstance item in clip.Effects.Items)
            {
                if (string.Equals(item.Ref.DefId, DefId, StringComparison.Ordinal) && item.Enabled && ClipEffects.Get(clip.Effects, item.Ref, ReversedKey, 0).X >= 0.5)
                    flips++;
            }
        }
        return (flips & 1) == 1;
    }

    /// <summary>
    /// Sets <see cref="Clip.IsReversed"/> of every clip in <paramref name="clips"/> to match its Reverse Playback copies, and does the same for the linked partners
    /// (their flag follows the clip; with <paramref name="mirror"/> they also get or lose copy <paramref name="fx"/> itself, like Speed Ramp does, so the partner shows it in its Effect Controls).
    /// A clip that cannot carry the effect and has none is left alone.
    /// </summary>
    public static void Sync(IReadOnlyList<Clip> clips, EffectRef fx, bool mirror)
    {
        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            if (clip.Track == null || clip.Track.IsLocked)
                continue;

            bool has = clip.Effects?.Has(fx) == true;
            if (!has && !CanCarry(clip))
                continue; // a clip type that cannot take the effect was never touched (e.g. an image clip in the selection)

            if (mirror)
            {
                foreach (Clip sib in LinkedPartners(clip))
                {
                    bool sibHas = sib.Effects?.Has(fx) == true;
                    if (has && !sibHas)
                        sib.Effects = ClipEffects.WithEffect(sib.Effects, fx);
                    else if (!has && sibHas)
                        sib.Effects = ClipEffects.WithoutEffect(sib.Effects, fx);
                    if (has)
                    {
                        ClipEffects? synced = ClipEffects.WithEnabled(sib.Effects, fx, ClipEffects.IsEnabled(clip.Effects, fx));
                        synced = ClipEffects.WithValue(synced, fx, ReversedKey, ClipEffects.Get(clip.Effects, fx, ReversedKey, 0), Components.X, 0, Interpolation.Linear);
                        if (!Equals(synced, sib.Effects))
                            sib.Effects = synced;
                    }
                }
            }

            bool on = IsOn(clip);
            if (clip.IsReversed != on)
                clip.IsReversed = on;
            foreach (Clip sib in LinkedPartners(clip))
            {
                bool sibOn = mirror ? IsOn(sib) : on;
                if (sib.IsReversed != sibOn)
                    sib.IsReversed = sibOn;
            }
        }
    }

    private static bool CanCarry(Clip clip) => clip.Type is ClipType.Video or ClipType.Audio or ClipType.Sequence or ClipType.Project;

    private static List<Clip> LinkedPartners(Clip clip)
    {
        var result = new List<Clip>();
        if (clip.LinkId is not int linkId || clip.Track?.Timeline is not { } timeline)
            return result;

        foreach (Track track in timeline.Tracks)
        {
            if (track.IsLocked)
                continue;
            for (int i = 0; i < track.Clips.Count; i++)
            {
                Clip other = track.Clips[i];
                if (!ReferenceEquals(other, clip) && other.LinkId == linkId && CanCarry(other))
                    result.Add(other);
            }
        }
        return result;
    }
}
