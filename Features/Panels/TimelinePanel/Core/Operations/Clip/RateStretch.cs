using System;
using System.Collections.Generic;

namespace SparkyEdit.TimelinePanel.Core;

/// <summary>
/// What <see cref="ClipOperations.RateStretch"/> leaves a clip looking like: the values the clip will have after a
/// rate stretch. Shared with the UI so the live preview and the committed result always agree.
/// </summary>
public readonly record struct RateStretchResult(Clip Clip, int Start, int Duration, double Speed);

public partial class ClipOperations : IClipOperations
{
    /// <summary>Slowest speed a rate stretch can give a clip (1 %).</summary>
    public const double MinSpeed = 0.01;

    /// <summary>Fastest speed a rate stretch can give a clip (10 000 %).</summary>
    public const double MaxSpeed = 100.0;

    // Keeps floor / ceiling from losing a frame to floating point noise at the speed bounds
    private const double SpeedBoundEpsilon = 1e-9;

    /// <summary>
    /// True for clips whose speed can be changed by stretching them: clips that play a stretch of a longer source
    /// (video, audio, nested sequence) on an unlocked track. Images, text, adjustment layers, 3D and vector clips have
    /// no source range, so there is nothing to speed up or slow down.
    /// </summary>
    public static bool CanRateStretch(Clip clip)
    {
        ArgumentNullException.ThrowIfNull(clip);
        return CanSlip(clip)
            && clip.Track != null
            && !clip.Track.IsLocked
            && clip.Speed > 0.0
            && clip.SourceDuration > 0;
    }

    /// <summary>
    /// The length of source media a clip plays, in frames (<see cref="Clip.SourceDuration"/>). A rate stretch never changes
    /// it. The new speed is derived from this whole number, not from <c>Duration * Speed</c>: that product can sit exactly
    /// between two frames, where the rounding of <see cref="Clip.SourceDuration"/> could tip over after the stretch and
    /// quietly move the out point by a frame.
    /// </summary>
    private static double GetSourceSpan(Clip clip) => clip.SourceDuration;

    /// <summary>The shortest a clip can get before it would play faster than <see cref="MaxSpeed"/> (and never under 1 frame).</summary>
    private static int GetMinStretchDuration(Clip clip) =>
        Math.Max(1, (int)Math.Ceiling(GetSourceSpan(clip) / MaxSpeed - SpeedBoundEpsilon));

    /// <summary>The longest a clip can get before it would play slower than <see cref="MinSpeed"/>.</summary>
    private static int GetMaxStretchDuration(Clip clip) =>
        (int)Math.Min(int.MaxValue, Math.Floor(GetSourceSpan(clip) / MinSpeed + SpeedBoundEpsilon));

    /// <summary>The speed a clip has once it plays the same source in <paramref name="duration"/> frames.</summary>
    private static double GetStretchedSpeed(Clip clip, int duration) => GetSourceSpan(clip) / duration;

    /// <summary>
    /// The clips of a request a rate stretch really changes: unlocked, with a source range, duplicates ignored, and -
    /// exactly like <see cref="Resize"/> (see <see cref="GetResizableClips"/>) - only the outermost clip for the edge of
    /// each track (first for Head, last for Tail). Stretching several clips of one track at once would let them grow into
    /// each other. Clips that cannot be stretched are dropped BEFORE that pick, so they never shadow a stretchable clip.
    /// Everything else in the request is left alone.
    /// </summary>
    private static List<Clip> CollectStretchable(IReadOnlyList<Clip> clips, ClipEdge edge)
    {
        List<Clip> result = [];
        HashSet<Clip> seen = [];

        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            if (!CanRateStretch(clip) || !seen.Add(clip))
                continue;

            result.Add(clip);
        }

        return result.Count > 1 ? new List<Clip>(PickResizableClips(result, edge)) : result;
    }

    /// <summary>
    /// The range of deltas one clip edge can take without ripple: the speed stays inside
    /// [<see cref="MinSpeed"/>, <see cref="MaxSpeed"/>] and the clip stays between frame 0 and the timeline end. A
    /// neighbour is no obstacle: like <see cref="Resize"/> the stretched clip overwrites whatever it grows over.
    /// Same sign convention as <see cref="Resize"/>.
    /// </summary>
    private static (int Min, int Max) GetStretchLimits(Clip clip, ClipEdge edge)
    {
        // How much shorter / longer the clip can get, from its speed range alone (both magnitudes >= 0)
        int shorter = Math.Max(0, clip.Duration - GetMinStretchDuration(clip));
        int longer = Math.Max(0, GetMaxStretchDuration(clip) - clip.Duration);

        if (edge == ClipEdge.Tail)
        {
            int room = Math.Max(0, Limits.TimelineMaxFrames - clip.End);
            return (-shorter, Math.Min(longer, room));
        }
        else
        {
            int room = Math.Max(0, clip.Start);
            return (-Math.Min(longer, room), shorter);
        }
    }

    /// <summary>
    /// The range of deltas <see cref="RateStretch"/> applies exactly as requested. Same sign convention as
    /// <see cref="Resize"/>: a Head delta &gt; 0 shortens the clip from the start (it plays faster), a Tail delta &gt; 0
    /// lengthens it at the end (it plays slower). The range always contains 0, so a UI can clamp a live drag to it and
    /// be certain the engine honours the committed value.
    ///
    /// Without ripple every clip is limited on its own: it keeps its speed within [<see cref="MinSpeed"/>,
    /// <see cref="MaxSpeed"/>] and cannot grow past frame 0 or the timeline end; a neighbour is no obstacle, it is
    /// overwritten like in <see cref="Resize"/>. With ripple the clips behind the edit point move along instead; the
    /// limits are then the speed range, the gaps that can be closed up and the timeline end (the same ones as
    /// <see cref="GetRippleLimits"/>).
    /// </summary>
    public static (int Min, int Max) GetRateStretchLimits(IReadOnlyList<Clip> clips, ClipEdge edge, bool ripple = false)
    {
        ArgumentNullException.ThrowIfNull(clips);

        List<Clip> edited = CollectStretchable(clips, edge);
        if (edited.Count == 0)
            return (0, 0);

        if (ripple)
        {
            RippleModel? model = BuildRippleModel(edited);
            if (model == null)
                return (0, 0);

            (int shrink, int grow) = GetRippleShiftLimits(model, edge, stretch: true);
            return edge == ClipEdge.Tail ? (-shrink, grow) : (-grow, shrink);
        }

        int min = int.MinValue;
        int max = int.MaxValue;
        for (int i = 0; i < edited.Count; i++)
        {
            (int lo, int hi) = GetStretchLimits(edited[i], edge);
            min = Math.Max(min, lo);
            max = Math.Min(max, hi);
        }

        return (Math.Min(0, min), Math.Max(0, max));
    }

    /// <summary>
    /// Every clip a rate stretch by <paramref name="delta"/> changes, with the values it ends up with (the delta is
    /// clamped to <see cref="GetRateStretchLimits"/>). A stretched clip keeps its source range (its in and out points in
    /// the media) and plays it in its new length, so only its start / length and its speed change: a Tail delta moves
    /// the end, a Head delta moves the start. With ripple the stretched clips keep their start and every clip behind an
    /// edit point just moves by the same amount (same model as <see cref="GetRippleResults"/>). Nothing is written to
    /// the clips.
    /// </summary>
    public static List<RateStretchResult> GetRateStretchResults(
        IReadOnlyList<Clip> clips,
        ClipEdge edge,
        int delta,
        bool ripple = false
    )
    {
        ArgumentNullException.ThrowIfNull(clips);

        List<RateStretchResult> results = [];

        List<Clip> edited = CollectStretchable(clips, edge);
        if (edited.Count == 0)
            return results;

        (int min, int max) = GetRateStretchLimits(edited, edge, ripple);
        int d = Math.Clamp(delta, min, max);
        if (d == 0)
            return results;

        if (!ripple)
        {
            for (int i = 0; i < edited.Count; i++)
            {
                Clip c = edited[i];
                int start = edge == ClipEdge.Tail ? c.Start : c.Start + d;
                int duration = edge == ClipEdge.Tail ? c.Duration + d : c.Duration - d;
                results.Add(new RateStretchResult(c, start, duration, GetStretchedSpeed(c, duration)));
            }

            return results;
        }

        RippleModel? model = BuildRippleModel(edited);
        if (model == null)
            return results;

        int shift = RippleShiftOf(edge, d);

        // Every stretched clip: it moves with the edit points in front of it (on its own track) and changes its length
        for (int i = 0; i < model.Edited.Count; i++)
        {
            Clip c = model.Edited[i];
            int start = c.Start + shift * model.CountBefore(c.Track, c.Start);
            int duration = c.Duration + shift;
            results.Add(new RateStretchResult(c, start, duration, GetStretchedSpeed(c, duration)));
        }

        // Every other clip behind an edit point just moves
        for (int t = 0; t < model.Tracks.Count; t++)
        {
            Track track = model.Tracks[t];
            List<Clip> list = track.Clips;
            for (int k = 0; k < list.Count; k++)
            {
                Clip c = list[k];
                if (model.EditedSet.Contains(c))
                    continue;

                int count = model.CountBefore(track, c.Start);
                if (count > 0)
                    results.Add(new RateStretchResult(c, c.Start + shift * count, c.Duration, c.Speed));
            }
        }

        return results;
    }

    /// <summary>
    /// Rate stretch: moves one edge of each of <paramref name="clips"/> and changes the clip's speed so that it still
    /// plays exactly the same part of its source (the in and out points do not move). Dragging an edge outwards makes the
    /// clip longer and slower, inwards shorter and faster. Same sign convention as <see cref="Resize"/>: a Head delta
    /// &gt; 0 trims the start, a Tail delta &gt; 0 extends the end. The delta is clamped to
    /// <see cref="GetRateStretchLimits"/>.
    ///
    /// Without <paramref name="ripple"/> nothing else moves and a clip that grows over its neighbour overwrites it (the
    /// neighbour is trimmed, split or removed, exactly like in <see cref="Resize"/>). With ripple the clips behind the
    /// edit point move by the length change, so the gaps are kept and nothing is overwritten.
    ///
    /// Clips that cannot be stretched (images, text, ... see <see cref="CanRateStretch"/>) are left as they are, and
    /// like <see cref="Resize"/> only ONE clip per track is stretched (the outermost one for the edge).
    /// </summary>
    public void RateStretch(IReadOnlyList<Clip> clips, ClipEdge edge, int delta, bool ripple = false)
    {
        using var _ = ChangeTracker.Track(label: "Rate Stretch");
        ArgumentNullException.ThrowIfNull(clips);
        if (clips.Count == 0 || delta == 0)
            return;

        // Validate the request as given: a clip without a track or on a locked track is a caller error
        for (int i = 0; i < clips.Count; i++)
        {
            Clip clip = clips[i];
            Track track = clip.Track ?? throw ClipErrors.MissingTrack(clip.Id);
            if (track.IsLocked)
                throw ClipErrors.TrackLocked(track.Label);
        }

        List<RateStretchResult> results = GetRateStretchResults(clips, edge, delta, ripple);
        if (results.Count == 0)
            return;

        CommitStretchResults(results, ripple);
    }

    /// <summary>
    /// Writes rate stretch results into the clips and revalidates the transitions of the touched tracks. Without ripple
    /// the stretched clips are taken out of their track and merged back in, which overwrites (trims, splits or removes)
    /// whatever they grew over, the same way <see cref="Resize"/> does. With ripple nothing overlaps, so the track is
    /// just kept sorted.
    /// </summary>
    private static void CommitStretchResults(List<RateStretchResult> results, bool ripple)
    {
        if (ripple)
        {
            HashSet<Track> touched = [];
            for (int i = 0; i < results.Count; i++)
            {
                RateStretchResult r = results[i];
                r.Clip.Start = r.Start;
                r.Clip.Duration = r.Duration;
                r.Clip.Speed = r.Speed;
                touched.Add(r.Clip.Track);
            }

            // The clips never pass each other, but a track is kept sorted by start (hit tests binary-search it)
            foreach (Track track in touched)
                track.Clips.Sort(static (a, b) => a.Start.CompareTo(b.Start));

            RevalidateTransitions(touched);
            return;
        }

        Dictionary<Track, List<Clip>> byTrack = [];
        for (int i = 0; i < results.Count; i++)
        {
            RateStretchResult r = results[i];
            r.Clip.Start = r.Start;
            r.Clip.Duration = r.Duration;
            r.Clip.Speed = r.Speed;

            if (!byTrack.TryGetValue(r.Clip.Track, out List<Clip>? list))
            {
                list = [];
                byTrack[r.Clip.Track] = list;
            }

            list.Add(r.Clip);
        }

        Timeline timeline = TimelineOperations.ActiveTimeline;
        int[] trackKeys = new int[byTrack.Count];
        Dictionary<Clip, Clip>?[] splitMaps = new Dictionary<Clip, Clip>?[byTrack.Count];

        int k = 0;
        foreach ((Track track, List<Clip> stretched) in byTrack)
        {
            stretched.Sort(static (a, b) => a.Start.CompareTo(b.Start));

            HashSet<Clip> stretchedSet = [.. stretched];
            track.Clips.RemoveAll(stretchedSet.Contains);
            MergeMovedTracks(track.Clips, stretched.ToArray(), ref splitMaps[k]);

            trackKeys[k] = track.Index;
            k++;
        }

        UpdateTransitionsAfterResize(timeline, trackKeys, k, splitMaps);
    }
}
