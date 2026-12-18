namespace SparkyEdit.Tracking;

using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;

/// <summary>
/// Additive tracking: how far the tracked point has moved since the clip's first tracked frame, in Position units (percent of the canvas), ADDED to the clip's own Position whenever the clip is drawn
/// (<see cref="SceneBuilder.Param"/>). The Position keyframes stay the user's: place the clip where it belongs on the first frame, animate it any way you like, and the track rides on top.
/// The Tracking effect's own parameters shape it: Strength (0 = nothing, 100 = the point's full motion, more = exaggerated), Smoothing (frames of averaging that calms a jittery track),
/// Offset (a constant or keyframed nudge) and Time Offset (lag the clip behind the point, or lead it).
/// The per-frame offsets of a clip are worked out once and kept until something they depend on changes (the effects are immutable objects, swapped on every edit, so a reference check is enough).
/// A two point track (<see cref="TrackAsset.IsPair"/>) adds more than position: the middle of the two points moves the clip like a one point track, the turn of the line between them is ADDED to the
/// clip's Rotation and the change of their distance multiplies its Scale. The clip then turns and grows about the middle of the points (as it was on the first tracked frame), so a title sitting
/// beside the points swings and shrinks with the picture instead of only sliding along.
/// </summary>
public static class TrackOffset
{
    private sealed class Entry
    {
        public ClipEffects? Effects;
        public ClipEffects? SourceEffects;
        public int Start, Duration, SourceStart, SourceDuration, Width, Height, TrackId, Smooth, Delay;
        public TrackAsset? Track;
        public double[]? X, Y; // offset per clip-local frame, null when the track puts nothing on this clip
        public double[]? Rot;  // two point tracks: degrees turned since the first tracked frame (clockwise positive, like Rotation Z), per clip-local frame
        public double[]? Scl;  // two point tracks: distance between the points divided by their distance on the first tracked frame, per clip-local frame
        public double PivotX, PivotY; // two point tracks: where the middle of the points was on the first tracked frame (Position units: percent of the canvas, centre = 0)
    }

    private static readonly Dictionary<int, Entry> Cache = [];
    private static readonly object Gate = new();

    /// <summary><paramref name="position"/> with the track's motion (and the Tracking effect's offset) added. Unchanged for a clip without an additive track.</summary>
    public static ParamValue Apply(TlClip clip, int localFrame, ParamValue position, EffectScrubSession? scrub)
    {
        if (!IsAdditive(clip, out EffectRef link))
            return position;

        double strength = SceneBuilder.ParamCore(clip, link, "strength", localFrame, scrub).X / 100.0;
        ParamValue nudge = SceneBuilder.ParamCore(clip, link, "offset", localFrame, scrub);
        double dx = nudge.X, dy = nudge.Y;

        Entry? entry = Resolve(clip, SmoothOf(clip, link, localFrame, scrub), DelayOf(clip, link, localFrame, scrub));
        if (entry?.X != null && entry.Y != null && entry.X.Length > 0)
        {
            int i = Math.Clamp(localFrame, 0, entry.X.Length - 1);
            dx += entry.X[i] * strength;
            dy += entry.Y[i] * strength;

            // Two point track: the clip also turns and grows about the middle of the points, so where it sits relative to them changes too.
            // New position = middle now + (turn and scale) applied to (own position - middle at the first tracked frame); the part that is only the middle's own move was added above.
            (double degrees, double ratio) = PairMotion(clip, link, localFrame, entry, i, strength);
            if (degrees != 0.0 || ratio != 1.0)
            {
                double cw = Math.Max(1, entry.Width), ch = Math.Max(1, entry.Height);
                double ox = (position.X - entry.PivotX) / 100.0 * cw;   // own position relative to the pivot, in canvas pixels (so a turn keeps its shape)
                double oy = (position.Y - entry.PivotY) / 100.0 * ch;
                double a = degrees * Math.PI / 180.0;
                double cos = Math.Cos(a), sin = Math.Sin(a);
                double rx = (ox * cos - oy * sin) * ratio;
                double ry = (ox * sin + oy * cos) * ratio;
                dx += (rx - ox) / cw * 100.0;
                dy += (ry - oy) / ch * 100.0;
            }
        }

        return new ParamValue(position.X + dx, position.Y + dy, position.Z, position.W);
    }

    /// <summary><paramref name="rotation"/> with the turn of a two point track added to Z (degrees, clockwise positive). Unchanged without one.</summary>
    public static ParamValue ApplyRotation(TlClip clip, int localFrame, ParamValue rotation, EffectScrubSession? scrub)
    {
        if (!TryPair(clip, localFrame, scrub, out EffectRef link, out Entry? entry, out int i, out double strength))
            return rotation;

        (double degrees, _) = PairMotion(clip, link, localFrame, entry!, i, strength);
        return degrees == 0.0 ? rotation : new ParamValue(rotation.X, rotation.Y, rotation.Z + degrees, rotation.W);
    }

    /// <summary><paramref name="scale"/> multiplied by the change of distance of a two point track (X and Y, percent). Unchanged without one.</summary>
    public static ParamValue ApplyScale(TlClip clip, int localFrame, ParamValue scale, EffectScrubSession? scrub)
    {
        if (!TryPair(clip, localFrame, scrub, out EffectRef link, out Entry? entry, out int i, out double strength))
            return scale;

        (_, double ratio) = PairMotion(clip, link, localFrame, entry!, i, strength);
        return ratio == 1.0 ? scale : new ParamValue(scale.X * ratio, scale.Y * ratio, scale.Z, scale.W);
    }

    /// <summary>True when the clip carries an enabled, additive Tracking effect.</summary>
    private static bool IsAdditive(TlClip clip, out EffectRef link)
    {
        link = EffectRegistry.TrackLink.Ref;
        if (clip.Effects == null || !ClipEffects.HasEffect(clip.Effects, EffectRegistry.TrackLinkId))
            return false;
        // A camera track on a 3D object does not slide the object over the picture: the scene is seen through the solved camera instead (see CameraLinks), so the object stays in the video's world.
        // (On a flat clip it follows the spot of the ground the world's origin lands on, like a one point track.)
        if (TrackLinks.AssetOf(clip) is { Camera: not null } && SparkyEdit.PlaybackPipeline.SceneComposition.RenderMode.IsThreeD(clip, 0))
            return false;
        return ClipEffects.IsEnabled(clip.Effects, link) && ClipEffects.Get(clip.Effects, link, TrackLinks.AdditiveKey, 0).AsBool;
    }

    private static int SmoothOf(TlClip clip, EffectRef link, int localFrame, EffectScrubSession? scrub)
        => (int)Math.Round(Math.Max(0.0, SceneBuilder.ParamCore(clip, link, "smooth", localFrame, scrub).X));

    private static int DelayOf(TlClip clip, EffectRef link, int localFrame, EffectScrubSession? scrub)
        => (int)Math.Round(SceneBuilder.ParamCore(clip, link, "delay", localFrame, scrub).X);

    /// <summary>The clip's entry when its track is a two point track that reaches the clip; <paramref name="index"/> is the clip-local frame, kept inside the arrays.</summary>
    private static bool TryPair(TlClip clip, int localFrame, EffectScrubSession? scrub, out EffectRef link, out Entry? entry, out int index, out double strength)
    {
        entry = null;
        index = 0;
        strength = 0.0;
        if (!IsAdditive(clip, out link))
            return false;

        entry = Resolve(clip, SmoothOf(clip, link, localFrame, scrub), DelayOf(clip, link, localFrame, scrub));
        if (entry?.Rot == null || entry.Scl == null || entry.Rot.Length == 0)
            return false;

        index = Math.Clamp(localFrame, 0, entry.Rot.Length - 1);
        strength = SceneBuilder.ParamCore(clip, link, "strength", localFrame, scrub).X / 100.0;
        return true;
    }

    /// <summary>How far the clip turns (degrees) and by what factor it grows at sample <paramref name="i"/>, with Strength and the two switches of the Tracking effect applied. (0, 1) = nothing.</summary>
    private static (double Degrees, double Ratio) PairMotion(TlClip clip, EffectRef link, int localFrame, Entry entry, int i, double strength)
    {
        if (entry.Rot == null || entry.Scl == null)
            return (0.0, 1.0);

        double degrees = ClipEffects.Get(clip.Effects, link, TrackLinks.RotateKey, localFrame).AsBool ? entry.Rot[i] * strength : 0.0;
        double ratio = ClipEffects.Get(clip.Effects, link, TrackLinks.ScaleKey, localFrame).AsBool ? Math.Pow(entry.Scl[i], strength) : 1.0;
        return (degrees, double.IsFinite(ratio) && ratio > 0.0 ? ratio : 1.0);
    }

    private static Entry? Resolve(TlClip clip, int smooth, int delay)
    {
        if (clip.Track?.Timeline is not Timeline timeline)
            return null;
        TrackAsset? asset = TrackLinks.AssetOf(clip);
        if (asset == null)
            return null;

        TlClip? source = TrackLinks.FindSource(timeline, asset.SourceClipId);
        bool match = TrackLinks.MatchesSource(clip);

        lock (Gate)
        {
            if (Cache.TryGetValue(clip.Id, out Entry? hit)
                && ReferenceEquals(hit.Effects, clip.Effects) && ReferenceEquals(hit.SourceEffects, source?.Effects) && ReferenceEquals(hit.Track, asset)
                && hit.Start == clip.Start && hit.Duration == clip.Duration && hit.SourceStart == (source?.Start ?? 0) && hit.SourceDuration == (source?.Duration ?? 0)
                && hit.Width == timeline.Width && hit.Height == timeline.Height && hit.Smooth == smooth && hit.Delay == delay)
                return hit;

            var entry = new Entry
            {
                Effects = clip.Effects, SourceEffects = source?.Effects, Track = asset, TrackId = asset.Id,
                Start = clip.Start, Duration = clip.Duration, SourceStart = source?.Start ?? 0, SourceDuration = source?.Duration ?? 0,
                Width = timeline.Width, Height = timeline.Height, Smooth = smooth, Delay = delay,
            };
            if (!(match && source == null))
                Build(entry, clip, asset, source, match, timeline);

            if (Cache.Count > 256)
                Cache.Clear();
            Cache[clip.Id] = entry;
            return entry;
        }
    }

    private static void Build(Entry entry, TlClip clip, TrackAsset asset, TlClip? source, bool match, Timeline timeline)
    {
        int duration = clip.Duration;
        if (duration < 1)
            return;

        int cw = Math.Max(1, timeline.Width), ch = Math.Max(1, timeline.Height);
        var transformRef = new EffectRef(EffectRegistry.Transform.Id);
        var x = new double[duration];
        var y = new double[duration];
        var has = new bool[duration];

        // two point track: the angle (degrees, unwrapped so a turn through 180 does not jump) and the length of the line from point 1 to point 2, in canvas pixels
        bool pair = asset.IsPair;
        double[]? angle = pair ? new double[duration] : null;
        double[]? length = pair ? new double[duration] : null;
        double previousAngle = 0.0;
        bool haveAngle = false;

        int n = asset.FrameCount;
        if (match && source != null)
            n = Math.Min(n, source.Duration);
        for (int i = 0; i < n; i++)
        {
            if (asset.State[i] != SampleState.Good)
                continue;

            int local = (match ? source!.Start + i - clip.Start : i - asset.FirstGood) + entry.Delay;
            if (local < 0 || local >= duration)
                continue;

            TransformSample t = source != null && i < source.Duration ? TrackBaker.ReadTransform(source, transformRef, i) : TransformSample.Identity;
            (double aX, double aY) = TrackBaker.PixelToCanvasPercent(asset.X[i], asset.Y[i], asset.SourceWidth, asset.SourceHeight, cw, ch, t);
            if (pair)
            {
                (double bX, double bY) = TrackBaker.PixelToCanvasPercent(asset.X2![i], asset.Y2![i], asset.SourceWidth, asset.SourceHeight, cw, ch, t);
                x[local] = (aX + bX) * 0.5;
                y[local] = (aY + bY) * 0.5;

                double vx = (bX - aX) / 100.0 * cw, vy = (bY - aY) / 100.0 * ch; // Y down: atan2 grows clockwise, like Rotation Z
                double degrees = Math.Atan2(vy, vx) * 180.0 / Math.PI;
                if (haveAngle)
                {
                    while (degrees - previousAngle > 180.0)
                        degrees -= 360.0;
                    while (degrees - previousAngle < -180.0)
                        degrees += 360.0;
                }
                previousAngle = degrees;
                haveAngle = true;
                angle![local] = degrees;
                length![local] = Math.Sqrt(vx * vx + vy * vy);
            }
            else
            {
                x[local] = aX;
                y[local] = aY;
            }
            has[local] = true;
        }

        int first = Array.IndexOf(has, true);
        if (first < 0)
            return; // the track does not reach this clip

        Fill(x, y, has, first);
        if (pair)
            Fill(angle!, length!, has, first);
        if (entry.Smooth > 0)
        {
            x = Blur(x, entry.Smooth);
            y = Blur(y, entry.Smooth);
            if (pair)
            {
                angle = Blur(angle!, entry.Smooth);
                length = Blur(length!, entry.Smooth);
            }
        }

        // motion since the first tracked frame: before it the clip stays where it is, after the last one it stays where the point left it
        double x0 = x[first], y0 = y[first];
        for (int i = 0; i < duration; i++)
        {
            x[i] -= x0;
            y[i] -= y0;
        }
        entry.X = x;
        entry.Y = y;

        // turn and scale since the first tracked frame; two points on top of each other (distance 0) have no direction, so then only the move is used
        if (pair && length![first] > 1e-3)
        {
            double angle0 = angle![first], length0 = length[first];
            var rot = new double[duration];
            var scl = new double[duration];
            for (int i = 0; i < duration; i++)
            {
                rot[i] = angle[i] - angle0;
                scl[i] = Math.Clamp(length[i] / length0, 0.05, 20.0); // a glitching frame must not blow the clip up or make it vanish
            }
            entry.Rot = rot;
            entry.Scl = scl;
            entry.PivotX = x0;
            entry.PivotY = y0;
        }
    }

    /// <summary>Frames the point was not found on (and the ends) take the line between the nearest found ones, or the nearest found one.</summary>
    private static void Fill(double[] x, double[] y, bool[] has, int first)
    {
        int n = x.Length;
        for (int i = 0; i < first; i++)
        {
            x[i] = x[first];
            y[i] = y[first];
        }

        int prev = first;
        for (int i = first + 1; i < n; i++)
        {
            if (!has[i])
                continue;
            for (int k = prev + 1; k < i; k++)
            {
                double t = (k - prev) / (double)(i - prev);
                x[k] = x[prev] + (x[i] - x[prev]) * t;
                y[k] = y[prev] + (y[i] - y[prev]) * t;
            }
            prev = i;
        }
        for (int i = prev + 1; i < n; i++)
        {
            x[i] = x[prev];
            y[i] = y[prev];
        }
    }

    /// <summary>Average over +-<paramref name="radius"/> frames (a window that shrinks at the ends so the first and last frames do not drift).</summary>
    private static double[] Blur(double[] v, int radius)
    {
        int n = v.Length;
        var sum = new double[n + 1];
        for (int i = 0; i < n; i++)
            sum[i + 1] = sum[i] + v[i];

        var result = new double[n];
        for (int i = 0; i < n; i++)
        {
            int r = Math.Min(radius, Math.Min(i, n - 1 - i));
            result[i] = (sum[i + r + 1] - sum[i - r]) / (2 * r + 1);
        }
        return result;
    }
}
