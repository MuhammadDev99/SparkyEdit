using SparkyEdit.PlaybackPipeline.SceneComposition;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace SparkyEdit.TimelinePanel.Core;

/// <summary>
/// Pure speed-ramp time integration and duration math for the <c>fx.speedramp</c> effect.
/// Speed is keyframed in un-ramped base clip frames (<c>s in [0, BaseDuration)</c>) as a percentage (1%..10000%, default 100%),
/// so a keyframe placed on a moment of the source media stays locked to that exact moment regardless of speed changes elsewhere.
/// <para>
/// Forward map (base frame -&gt; timeline frame): <c>T(s) = integral_0^s (1 / m(u)) du</c>.<br/>
/// Inverse map (timeline frame -&gt; base frame): <c>s = T^-1(t)</c>.
/// </para>
/// </summary>
public static class SpeedRamp
{
    public const string DefId = ClipEffects.SpeedRampDefId;
    public const string SpeedKey = "speed";
    public const string SourceSpanKey = "sourcespan";
    public const double MinPercent = 1.0;
    public const double MaxPercent = 10000.0;
    public const double DefaultPercent = 100.0;

    /// <summary>Finds the <c>fx.speedramp</c> instance on <paramref name="effects"/>, even if disabled.</summary>
    public static bool TryGetInstance(ClipEffects? effects, out EffectInstance instance)
    {
        if (effects != null)
        {
            foreach (EffectInstance item in effects.Items)
            {
                if (string.Equals(item.Ref.DefId, DefId, StringComparison.Ordinal))
                {
                    instance = item;
                    return true;
                }
            }
        }
        instance = default!;
        return false;
    }

    /// <summary>
    /// True when <paramref name="clip"/> has an enabled <c>fx.speedramp</c> effect (and clip FxEnabled is on) that STRETCHES THE CLIP ITSELF.
    /// An adjustment layer never does: its Speed Ramp is a time warp of the layers below it (see <see cref="TryGetWarp"/>), so every duration / source-range rule that asks this stays out of its way.
    /// </summary>
    public static bool TryGetActive(Clip clip, out EffectInstance instance)
    {
        if (!IsWarpHost(clip) && clip.FxEnabled && TryGetInstance(clip.Effects, out instance) && instance.Enabled)
            return true;
        instance = default!;
        return false;
    }

    /// <summary>True when <paramref name="clip"/> has an active Speed Ramp with a valid stored source span (&gt;= 1).</summary>
    public static bool TryGetSourceSpan(Clip clip, out int span)
    {
        if (TryGetActive(clip, out EffectInstance inst))
        {
            span = GetStoredSourceSpan(inst);
            if (span >= 1)
                return true;
        }
        span = 0;
        return false;
    }

    /// <summary>The clip's base timeline duration (at 100% speed) before Speed Ramp stretching/shrinking, for Effect Controls lanes.</summary>
    public static int BaseDurationOf(Clip clip)
    {
        if (TryGetSourceSpan(clip, out int span))
        {
            double baseSpeed = clip.Speed > 0.0 ? clip.Speed : 1.0;
            return Math.Max(1, (int)Math.Round(span / baseSpeed));
        }
        return clip.Duration;
    }

    /// <summary>The frame range over which keyframes are reachable/editable on <paramref name="clip"/>.</summary>
    public static int KeyDurationOf(Clip clip) => Math.Max(clip.Duration, BaseDurationOf(clip));

    /// <summary>Reads the hidden <c>sourcespan</c> parameter from <paramref name="instance"/> (0 if unset).</summary>
    public static int GetStoredSourceSpan(EffectInstance instance)
    {
        ParamEntry? entry = FindEntry(instance, SourceSpanKey);
        if (entry == null)
            return 0;
        return Math.Max(0, (int)Math.Round(entry.Static.X));
    }

    /// <summary>Finds a parameter entry by key inside <paramref name="instance"/>.</summary>
    public static ParamEntry? FindEntry(EffectInstance instance, string key)
    {
        foreach (ParamEntry entry in instance.Entries)
        {
            if (string.Equals(entry.Key, key, StringComparison.Ordinal))
                return entry;
        }
        return null;
    }

    private static bool IsAnimated(EffectInstance inst, out ParamEntry? entry)
    {
        entry = FindEntry(inst, SpeedKey);
        return entry != null && entry.KeysOn && entry.Track is { Keys.Count: > 0 };
    }

    /// <summary>Speed multiplier <c>m(s)</c> (e.g. 0.25 for 25%, 2.0 for 200%) at base frame <paramref name="baseFrame"/>.</summary>
    public static double MultiplierAtBase(EffectInstance inst, double baseFrame)
    {
        ParamEntry? entry = FindEntry(inst, SpeedKey);
        double pct = entry == null
            ? DefaultPercent
            : (entry.KeysOn && entry.Track is { Keys.Count: > 0 }
                ? entry.Track.Evaluate(baseFrame).X
                : entry.Static.X);
        return Math.Clamp(pct, MinPercent, MaxPercent) / 100.0;
    }

    private static bool IsHoldSegment(ParamEntry entry, int k, out double holdMultiplier)
    {
        IReadOnlyList<Keyframe> keys = entry.Track!.Keys;
        int lo = 0;
        int hi = keys.Count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >> 1;
            if (keys[mid].Frame <= k)
                lo = mid;
            else
                hi = mid - 1;
        }
        if (keys[lo].Out == Interpolation.Hold && lo + 1 < keys.Count)
        {
            holdMultiplier = Math.Clamp(keys[lo].Value.X, MinPercent, MaxPercent) / 100.0;
            return true;
        }
        holdMultiplier = 1.0;
        return false;
    }

    /// <summary>Integrates <c>1 / m(s)</c> over base frames <c>[a, b]</c> using Simpson's 1/3 rule per frame to get elapsed timeline frames.</summary>
    public static double IntegrateTimelineInterval(EffectInstance inst, double a, double b)
    {
        if (b <= a)
            return 0.0;

        if (!IsAnimated(inst, out ParamEntry? entry))
            return (b - a) / MultiplierAtBase(inst, a);

        var keys = entry!.Track!.Keys;
        int firstKey = keys[0].Frame;
        int lastKey = keys[^1].Frame;

        double sum = 0.0;
        double pos = a;

        if (pos < firstKey)
        {
            double end = Math.Min(b, firstKey);
            sum += (end - pos) / MultiplierAtBase(inst, firstKey);
            pos = end;
        }

        if (pos < b && pos < lastKey)
        {
            double limit = Math.Min(b, lastKey);
            while (pos < limit)
            {
                double next = Math.Min(limit, Math.Floor(pos) + 1.0);
                if (next <= pos)
                    next = Math.Min(limit, pos + 1.0);
                if (IsHoldSegment(entry, (int)Math.Floor(pos), out double holdM))
                {
                    sum += (next - pos) / holdM;
                }
                else
                {
                    double mid = 0.5 * (pos + next);
                    sum += ((next - pos) / 6.0) * (
                        (1.0 / MultiplierAtBase(inst, pos))
                        + (4.0 / MultiplierAtBase(inst, mid))
                        + (1.0 / MultiplierAtBase(inst, next)));
                }
                pos = next;
            }
        }

        if (pos < b)
            sum += (b - pos) / MultiplierAtBase(inst, lastKey);

        return sum;
    }

    /// <summary>Maps an un-ramped base frame <paramref name="baseFrame"/> to its timeline frame offset <c>T(s)</c>.</summary>
    public static double BaseToTimelineFrame(EffectInstance inst, double baseFrame)
    {
        if (baseFrame >= 0.0)
            return IntegrateTimelineInterval(inst, 0.0, baseFrame);
        return baseFrame / MultiplierAtBase(inst, 0.0);
    }

    /// <summary>Maps an un-ramped base frame <paramref name="baseFrame"/> on <paramref name="clip"/> to its timeline frame offset.</summary>
    public static double BaseToTimelineFrame(Clip clip, double baseFrame) =>
        SpeedLink.TryTimelineFrame(clip, baseFrame, out double linked) ? linked
        : TryGetActive(clip, out EffectInstance inst) ? BaseToTimelineFrame(inst, baseFrame) : baseFrame;

    /// <summary>Maps a timeline frame offset <paramref name="timelineFrame"/> to the corresponding base frame <c>s = T^-1(t)</c>.</summary>
    public static double TimelineToBaseFrame(EffectInstance inst, double timelineFrame)
    {
        if (timelineFrame < 0.0)
            return timelineFrame * MultiplierAtBase(inst, 0.0);

        if (!IsAnimated(inst, out ParamEntry? entry))
            return timelineFrame * MultiplierAtBase(inst, 0.0);

        var keys = entry!.Track!.Keys;
        int firstKey = Math.Max(0, keys[0].Frame);
        int lastKey = Math.Max(firstKey, keys[^1].Frame);

        double accumT = 0.0;
        if (firstKey > 0)
        {
            double m0 = MultiplierAtBase(inst, 0.0);
            double segT = firstKey / m0;
            if (timelineFrame <= segT)
                return timelineFrame * m0;
            accumT = segT;
        }

        for (int k = firstKey; k < lastKey; k++)
        {
            if (IsHoldSegment(entry, k, out double holdM))
            {
                double segT = 1.0 / holdM;
                if (accumT + segT >= timelineFrame)
                    return k + ((timelineFrame - accumT) * holdM);
                accumT += segT;
                continue;
            }

            double invA = 1.0 / MultiplierAtBase(inst, k);
            double invM = 1.0 / MultiplierAtBase(inst, k + 0.5);
            double invB = 1.0 / MultiplierAtBase(inst, k + 1.0);
            double simpsonT = (1.0 / 6.0) * (invA + (4.0 * invM) + invB);

            if (accumT + simpsonT >= timelineFrame)
            {
                double lo = k;
                double hi = k + 1.0;
                for (int iter = 0; iter < 16; iter++)
                {
                    double mid = 0.5 * (lo + hi);
                    double partT = ((mid - k) / 6.0) * (
                        invA
                        + (4.0 / MultiplierAtBase(inst, 0.5 * (k + mid)))
                        + (1.0 / MultiplierAtBase(inst, mid)));
                    if (accumT + partT < timelineFrame)
                        lo = mid;
                    else
                        hi = mid;
                }
                return 0.5 * (lo + hi);
            }

            accumT += simpsonT;
        }

        return lastKey + ((timelineFrame - accumT) * MultiplierAtBase(inst, lastKey));
    }

    /// <summary>Maps a timeline frame offset <paramref name="timelineFrame"/> on <paramref name="clip"/> to its base frame.</summary>
    public static double TimelineToBaseFrame(Clip clip, double timelineFrame) =>
        SpeedLink.TryBaseFrame(clip, timelineFrame, out double linked) ? linked
        : TryGetActive(clip, out EffectInstance inst) ? TimelineToBaseFrame(inst, timelineFrame) : timelineFrame;

    /// <summary>
    /// Resolves an integer timeline frame offset <paramref name="timelineLocal"/> to the base frame at the playhead,
    /// snapping to any Speed Ramp keyframe whose projected timeline frame equals <paramref name="timelineLocal"/>
    /// (so high speeds where two base frames share one timeline frame still recognize the keyframe as "here").
    /// </summary>
    public static int ResolvedBaseFrameAt(Clip clip, int timelineLocal)
    {
        if (!TryGetActive(clip, out EffectInstance inst))
            return timelineLocal;

        if (SpeedLink.TryBaseFrame(clip, timelineLocal, out double linked))
            return (int)Math.Round(linked);

        double exactBase = TimelineToBaseFrame(inst, timelineLocal);
        if (IsAnimated(inst, out ParamEntry? entry))
        {
            int? bestKey = null;
            double bestDist = double.MaxValue;
            IReadOnlyList<Keyframe> keys = entry!.Track!.Keys;
            for (int i = 0; i < keys.Count; i++)
            {
                int kf = keys[i].Frame;
                if ((int)Math.Round(BaseToTimelineFrame(inst, kf)) != timelineLocal)
                    continue;
                double dist = Math.Abs(kf - exactBase);
                if (dist < bestDist)
                {
                    bestDist = dist;
                    bestKey = kf;
                }
            }
            if (bestKey is { } found)
                return found;
        }
        return (int)Math.Round(exactBase);
    }

    /// <summary>Instantaneous playback rate (source frames per timeline frame) at timeline frame offset <paramref name="localFrame"/>.</summary>
    public static double RateAt(Clip clip, EffectInstance inst, double localFrame)
    {
        double baseSpeed = clip.Speed > 0.0 ? clip.Speed : 1.0;
        double at = Math.Max(0.0, localFrame);
        if (SpeedLink.TryBaseFrame(clip, at, out double here) && SpeedLink.TryBaseFrame(clip, at + 1.0, out double next))
            return baseSpeed * (next - here);
        double baseFrame = TimelineToBaseFrame(inst, localFrame);
        return baseSpeed * MultiplierAtBase(inst, baseFrame);
    }

    /// <summary>Total source frames consumed from clip start (0) to timeline frame offset <paramref name="localFrame"/>.</summary>
    public static double SourceOffsetAt(Clip clip, EffectInstance inst, double localFrame)
    {
        double baseSpeed = clip.Speed > 0.0 ? clip.Speed : 1.0;
        if (SpeedLink.TryBaseFrame(clip, localFrame, out double linked))
            return linked * baseSpeed;
        return TimelineToBaseFrame(inst, localFrame) * baseSpeed;
    }

    /// <summary>Computes the clip's timeline duration (in frames) required to play <paramref name="sourceSpan"/> source frames.</summary>
    public static int ComputeDuration(Clip clip, EffectInstance inst, int sourceSpan)
    {
        if (sourceSpan <= 0)
            return Math.Max(1, clip.Duration);

        double baseSpeed = clip.Speed > 0.0 ? clip.Speed : 1.0;
        double baseSpan = sourceSpan / baseSpeed;
        double tEnd = SpeedLink.TryTimelineFrame(clip, baseSpan, out double linked) ? linked : BaseToTimelineFrame(inst, baseSpan);
        return Math.Clamp((int)Math.Round(tEnd), 1, Limits.TimelineMaxFrames);
    }

    /// <summary>Builds a lookup table of <c>SourceOffsetAt(clip, inst, t)</c> for <c>t = 0..frameCount</c> in a single monotonic pass.</summary>
    public static double[] BuildFrameTable(Clip clip, EffectInstance inst, int frameCount)
    {
        int n = Math.Max(0, frameCount);
        double[] table = new double[n + 1];
        if (n == 0)
            return table;

        double baseSpeed = clip.Speed > 0.0 ? clip.Speed : 1.0;
        if (SpeedLink.DriverOf(clip) != null)
        {
            SpeedLink.TryBaseFrame(clip, n, out _); // integrate once up to the end
            for (int t = 1; t <= n; t++)
            {
                SpeedLink.TryBaseFrame(clip, t, out double linked);
                table[t] = linked * baseSpeed;
            }
            return table;
        }
        if (!IsAnimated(inst, out ParamEntry? entry))
        {
            double r = baseSpeed * MultiplierAtBase(inst, 0.0);
            for (int t = 1; t <= n; t++)
                table[t] = t * r;
            return table;
        }

        var keys = entry!.Track!.Keys;
        int firstKey = Math.Max(0, keys[0].Frame);
        int lastKey = Math.Max(firstKey, keys[^1].Frame);

        double m0 = MultiplierAtBase(inst, 0.0);
        double tFirst = firstKey > 0 ? firstKey / m0 : 0.0;
        double mLast = MultiplierAtBase(inst, lastKey);

        int k = firstKey;
        double accumT = tFirst;
        bool curHold = false;
        double curHoldM = 1.0;
        double curInvA = 0.0, curInvM = 0.0, curInvB = 0.0, curSegT = 0.0;
        void LoadSeg(int segK)
        {
            if (segK >= lastKey)
                return;
            if (IsHoldSegment(entry, segK, out curHoldM))
            {
                curHold = true;
                curSegT = 1.0 / curHoldM;
            }
            else
            {
                curHold = false;
                curInvA = 1.0 / MultiplierAtBase(inst, segK);
                curInvM = 1.0 / MultiplierAtBase(inst, segK + 0.5);
                curInvB = 1.0 / MultiplierAtBase(inst, segK + 1.0);
                curSegT = (1.0 / 6.0) * (curInvA + (4.0 * curInvM) + curInvB);
            }
        }
        LoadSeg(k);

        for (int t = 1; t <= n; t++)
        {
            double s;
            if (t <= tFirst)
            {
                s = t * m0;
            }
            else
            {
                while (k < lastKey && accumT + curSegT < t)
                {
                    accumT += curSegT;
                    k++;
                    LoadSeg(k);
                }

                if (k >= lastKey)
                {
                    s = lastKey + ((t - accumT) * mLast);
                }
                else if (curHold)
                {
                    s = k + ((t - accumT) * curHoldM);
                }
                else
                {
                    double lo = k;
                    double hi = k + 1.0;
                    for (int iter = 0; iter < 16; iter++)
                    {
                        double mid = 0.5 * (lo + hi);
                        double partT = ((mid - k) / 6.0) * (
                            curInvA
                            + (4.0 / MultiplierAtBase(inst, 0.5 * (k + mid)))
                            + (1.0 / MultiplierAtBase(inst, mid)));
                        if (accumT + partT < t)
                            lo = mid;
                        else
                            hi = mid;
                    }
                    s = 0.5 * (lo + hi);
                }
            }

            table[t] = s * baseSpeed;
        }

        return table;
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Adjustment layer mode: a Speed Ramp on an adjustment layer is a NON-DESTRUCTIVE time warp of everything below it.
    // Nothing is stored on, or changed in, the clips underneath: the layer only changes WHICH moment of its media a layer
    // below reads (see ClipResolver.MediaTime). Clip start / length / source range stay exactly as they were, so removing,
    // disabling or moving the adjustment layer puts everything back.
    //
    // Here the speed keyframes are in the layer's own (output) time: "at frame 30 of this layer the media plays at 300%".
    // warp(u) = integral_0^u m(x) dx maps a frame of the adjustment layer to how far the media has advanced.
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>Optional checkbox key: when on, the speeds are scaled so the layer's last frame lands exactly where real time is (the ramp rejoins the timeline, no jump at the end).</summary>
    public const string RejoinKey = "rejoin";

    /// <summary>Optional checkbox key: when on, the warp also re-times the SOUND of the clips below the layer (off by default: music under a ramp stays in sync with the edit).</summary>
    public const string AffectAudioKey = "affectaudio";

    /// <summary>True when the Speed Ramp <paramref name="inst"/> of an adjustment layer is set to re-time audio too.</summary>
    public static bool AffectsAudio(EffectInstance inst)
    {
        ParamEntry? entry = FindEntry(inst, AffectAudioKey);
        return entry != null && entry.Static.X >= 0.5;
    }

    /// <summary>
    /// The enabled adjustment layers with an audio-affecting Speed Ramp that sit ABOVE track <paramref name="trackIndex"/> and overlap the frames [<paramref name="fromFrame"/>, <paramref name="toFrame"/>),
    /// topmost track first (the order <see cref="WarpAudioFrame"/> applies them, like the picture). Null when there is none.
    /// </summary>
    public static List<Clip>? AudioWarpsAbove(Timeline tl, int trackIndex, int fromFrame, int toFrame)
    {
        List<Clip>? result = null;
        for (int t = tl.Tracks.Count - 1; t > trackIndex; t--)
        {
            Track track = tl.Tracks[t];
            if (!track.IsEnabled)
                continue;
            foreach (Clip adj in track.Clips)
            {
                if (!adj.IsEnabled || adj.Duration <= 0 || adj.End <= fromFrame || adj.Start >= toFrame)
                    continue;
                if (TryGetWarp(adj, out EffectInstance inst) && AffectsAudio(inst))
                    (result ??= []).Add(adj);
            }
        }
        return result;
    }

    /// <summary>The timeline frame the sound of a clip reads at, once the audio-affecting layers <paramref name="layers"/> (topmost first) are applied to <paramref name="frame"/>.</summary>
    public static double WarpAudioFrame(List<Clip> layers, double frame)
    {
        double time = frame;
        foreach (Clip adj in layers)
        {
            if (TryGetWarp(adj, out EffectInstance inst))
                time = adj.Start + WarpLocalFrame(adj, inst, time - adj.Start);
        }
        return time;
    }

    /// <summary>True for a clip that hosts a Speed Ramp as a time warp of the layers below it (an adjustment layer) instead of stretching itself.</summary>
    public static bool IsWarpHost(Clip clip) => clip.Type == ClipType.Adjustment;

    /// <summary>
    /// Effect Controls: false when the Speed Ramp parameter <paramref name="key"/> means nothing on <paramref name="clip"/> (the row is hidden, not removed, so the rows keep their places):
    /// "Rejoin real time" / "Affect audio" need an adjustment layer (a time warp), "Linked: fit length" needs a clip that stretches itself. Any other effect or parameter: true.
    /// </summary>
    public static bool ParamAppliesTo(EffectRef fx, string key, Clip clip)
    {
        if (!string.Equals(fx.DefId, DefId, StringComparison.Ordinal))
            return true;
        if (string.Equals(key, RejoinKey, StringComparison.Ordinal) || string.Equals(key, AffectAudioKey, StringComparison.Ordinal))
            return IsWarpHost(clip);
        if (string.Equals(key, SpeedLink.FitKey, StringComparison.Ordinal))
            return !IsWarpHost(clip);
        return true;
    }

    /// <summary>True when <paramref name="clip"/> is an adjustment layer with an enabled Speed Ramp (and clip FxEnabled is on).</summary>
    public static bool TryGetWarp(Clip clip, out EffectInstance instance)
    {
        if (IsWarpHost(clip) && clip.FxEnabled && TryGetInstance(clip.Effects, out instance) && instance.Enabled)
            return true;
        instance = default!;
        return false;
    }

    private sealed class WarpTable
    {
        public int Hash;
        public int Duration;
        public double[] Cum = [];
        public double Scale = 1.0;
    }

    private static readonly ConditionalWeakTable<Clip, WarpTable> WarpTables = new();
    private static readonly object WarpLock = new();

    /// <summary>
    /// Maps a frame of the adjustment layer (<paramref name="localFrame"/>, 0 = the layer's first frame) to how many frames the media below has advanced,
    /// <c>warp(u)</c>. Before the layer it is the identity, after it real time carries on from where the warp ended (no extra jump). Linear between frames.
    /// </summary>
    public static double WarpLocalFrame(Clip adj, EffectInstance inst, double localFrame)
    {
        int d = Math.Max(1, adj.Duration);
        WarpTable table = GetWarpTable(adj, inst, d);
        if (localFrame <= 0.0)
            return localFrame;
        if (localFrame >= d)
            return (table.Scale * table.Cum[d]) + (localFrame - d);

        int k = (int)Math.Floor(localFrame);
        double frac = localFrame - k;
        return table.Scale * (table.Cum[k] + (frac * (table.Cum[k + 1] - table.Cum[k])));
    }

    private static WarpTable GetWarpTable(Clip adj, EffectInstance inst, int duration)
    {
        // A Link that drives the Speed reads other clips / the sound: its signature joins the key so the table is built again when what it reads changes
        int hash = HashCode.Combine(adj.Effects?.ContentHash ?? 0, adj.Effects is { HasLinks: true } ? LinkResolver.SignatureOf(adj) : 0);
        lock (WarpLock)
        {
            if (WarpTables.TryGetValue(adj, out WarpTable? cached) && cached.Hash == hash && cached.Duration == duration)
                return cached;

            WarpTable built = BuildWarpTable(adj, inst, duration, hash);
            WarpTables.AddOrUpdate(adj, built);
            return built;
        }
    }

    /// <summary>Running integral of the speed multiplier over the layer's frames (Simpson per frame, exact on a Hold segment): <c>Cum[k]</c> = media frames advanced after k layer frames.</summary>
    private static WarpTable BuildWarpTable(Clip adj, EffectInstance inst, int duration, int hash)
    {
        double[] cum = new double[duration + 1];
        bool animated = IsAnimated(inst, out ParamEntry? entry);
        double constant = MultiplierAtBase(inst, 0.0);
        // A Link on the layer drives the Speed (e.g. from the beat of the music): the speed of every layer frame is what the link gives (SceneBuilder.Param applies it), summed frame by frame
        bool linked = adj.Effects is { HasLinks: true } && LinkResolver.LinkedComponents(adj, inst.Ref, SpeedKey, 0, null) != Components.None;
        double LinkedMultiplier(int frame) => Math.Clamp(SceneBuilder.Param(adj, inst.Ref, SpeedKey, frame, null).X, MinPercent, MaxPercent) / 100.0;
        double linkedNext = linked ? LinkedMultiplier(0) : 0.0;
        for (int k = 0; k < duration; k++)
        {
            double step;
            if (linked)
            {
                double here = linkedNext;
                linkedNext = LinkedMultiplier(k + 1);
                step = 0.5 * (here + linkedNext);
            }
            else if (!animated)
                step = constant;
            else if (IsHoldSegment(entry!, k, out double holdM))
                step = holdM;
            else
                step = (MultiplierAtBase(inst, k) + (4.0 * MultiplierAtBase(inst, k + 0.5)) + MultiplierAtBase(inst, k + 1.0)) / 6.0;
            cum[k + 1] = cum[k] + step;
        }

        ParamEntry? rejoin = FindEntry(inst, RejoinKey);
        bool rejoinOn = rejoin != null && rejoin.Static.X >= 0.5;
        double scale = rejoinOn && cum[duration] > 1e-9 ? duration / cum[duration] : 1.0;
        return new WarpTable { Hash = hash, Duration = duration, Cum = cum, Scale = scale };
    }
}
