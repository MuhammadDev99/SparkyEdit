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
        public int Start, Duration, SourceIn, SourceStart, SourceDuration, Width, Height, TrackId, Smooth, Delay;
        public double Speed;
        public bool IsReversed;
        public TrackAsset? Track;
        public double[]? X, Y; // offset per clip-local frame, null when the track puts nothing on this clip
        public double[]? Rot;  // two point tracks: degrees turned since the first tracked frame (clockwise positive, like Rotation Z), per clip-local frame
        public double[]? Scl;  // two point tracks: distance between the points divided by their distance on the first tracked frame, per clip-local frame
        public double PivotX, PivotY; // two point tracks: where the middle of the points was on the first tracked frame (Position units: percent of the canvas, centre = 0)
        public double[]? SelfU, SelfV; // self-track: tracked subject centre in source UV (0..1), per clip-local frame
        public double[]? SelfZoom;     // self-track (two point): initial distance / distance now (inverse scale so subject stays constant size), per clip-local frame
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

    /// <summary><paramref name="scaleZoom"/> multiplied by the inverse distance change of a two-point self-track so the subject keeps its size. Unchanged without one.</summary>
    public static ParamValue ApplyBoundsZoom(TlClip clip, int localFrame, ParamValue scaleZoom, EffectScrubSession? scrub)
    {
        if (!IsSelfAdditive(clip, out EffectRef link))
            return scaleZoom;

        Entry? entry = Resolve(clip, SmoothOf(clip, link, localFrame, scrub), DelayOf(clip, link, localFrame, scrub));
        if (entry?.SelfZoom == null || entry.SelfZoom.Length == 0)
            return scaleZoom;
        if (!SceneBuilder.ParamCore(clip, link, TrackLinks.ScaleKey, localFrame, scrub).AsBool)
            return scaleZoom;

        int i = Math.Clamp(localFrame, 0, entry.SelfZoom.Length - 1);
        double strength = SceneBuilder.ParamCore(clip, link, "strength", localFrame, scrub).X / 100.0;
        double factor = Math.Pow(entry.SelfZoom[i], strength);
        if (!double.IsFinite(factor) || factor <= 0.0 || factor == 1.0)
            return scaleZoom;

        return new ParamValue(Math.Clamp(scaleZoom.X * factor, 0.0, 10000.0), scaleZoom.Y, scaleZoom.Z, scaleZoom.W);
    }

    /// <summary><paramref name="scaleOffset"/> shifted so the tracked point (or midpoint of a two-point track) of a self-tracked clip stays centered inside its bounds.</summary>
    public static ParamValue ApplyBoundsOffset(TlClip clip, int localFrame, ParamValue scaleOffset, EffectScrubSession? scrub)
    {
        if (!IsSelfAdditive(clip, out EffectRef link))
            return scaleOffset;

        double strength = SceneBuilder.ParamCore(clip, link, "strength", localFrame, scrub).X / 100.0;
        ParamValue nudge = SceneBuilder.ParamCore(clip, link, "offset", localFrame, scrub);
        double dx = nudge.X, dy = nudge.Y;

        Entry? entry = Resolve(clip, SmoothOf(clip, link, localFrame, scrub), DelayOf(clip, link, localFrame, scrub));
        if (entry?.SelfU != null && entry.SelfV != null && entry.SelfU.Length > 0)
        {
            int i = Math.Clamp(localFrame, 0, entry.SelfU.Length - 1);
            double s = SceneBuilder.Param(clip, EffectRegistry.Transform.Ref, "scaleZoom", localFrame, scrub).X / 100.0;
            dx += -s * (entry.SelfU[i] - 0.5) * 100.0 * strength;
            dy += -s * (entry.SelfV[i] - 0.5) * 100.0 * strength;
        }

        return new ParamValue(scaleOffset.X + dx, scaleOffset.Y + dy, scaleOffset.Z, scaleOffset.W);
    }

    /// <summary>True when the clip carries an enabled, additive Tracking effect for another clip (not a self-track).</summary>
    private static bool IsAdditive(TlClip clip, out EffectRef link)
    {
        link = EffectRegistry.TrackLink.Ref;
        if (clip.Effects == null || !ClipEffects.HasEffect(clip.Effects, EffectRegistry.TrackLinkId))
            return false;
        if (TrackLinks.IsSelfTrack(clip))
            return false;
        // A camera track on a 3D object does not slide the object over the picture: the scene is seen through the solved camera instead (see CameraLinks), so the object stays in the video's world.
        // (On a flat clip it follows the spot of the ground the world's origin lands on, like a one point track.)
        if (TrackLinks.AssetOf(clip) is { Camera: not null } && SparkyEdit.PlaybackPipeline.SceneComposition.RenderMode.IsThreeD(clip, 0))
            return false;
        return ClipEffects.IsEnabled(clip.Effects, link) && ClipEffects.Get(clip.Effects, link, TrackLinks.AdditiveKey, 0).AsBool;
    }

    /// <summary>True when the clip carries an enabled, additive Tracking effect pointing to itself.</summary>
    private static bool IsSelfAdditive(TlClip clip, out EffectRef link)
    {
        link = EffectRegistry.TrackLink.Ref;
        if (clip.Effects == null || !ClipEffects.HasEffect(clip.Effects, EffectRegistry.TrackLinkId))
            return false;
        if (!TrackLinks.IsSelfTrack(clip))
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
                && hit.Start == clip.Start && hit.Duration == clip.Duration && hit.SourceIn == clip.SourceIn && hit.Speed == clip.Speed && hit.IsReversed == clip.IsReversed
                && hit.SourceStart == (source?.Start ?? 0) && hit.SourceDuration == (source?.Duration ?? 0)
                && hit.Width == timeline.Width && hit.Height == timeline.Height && hit.Smooth == smooth && hit.Delay == delay)
                return hit;

            var entry = new Entry
            {
                Effects = clip.Effects, SourceEffects = source?.Effects, Track = asset, TrackId = asset.Id,
                Start = clip.Start, Duration = clip.Duration, SourceIn = clip.SourceIn, Speed = clip.Speed, IsReversed = clip.IsReversed,
                SourceStart = source?.Start ?? 0, SourceDuration = source?.Duration ?? 0,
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
        if (TrackLinks.IsSelfTarget(clip, asset))
        {
            BuildSelf(entry, clip, asset, match);
            return;
        }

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

    private static void BuildSelf(Entry entry, TlClip clip, TrackAsset asset, bool match)
    {
        int duration = clip.Duration;
        if (duration < 1)
            return;

        double sw = Math.Max(1, asset.SourceWidth), sh = Math.Max(1, asset.SourceHeight);
        var u = new double[duration];
        var v = new double[duration];
        var has = new bool[duration];

        bool pair = asset.IsPair;
        double[]? length = pair ? new double[duration] : null;
        int n = asset.FrameCount;

        if (asset.Footage is { SecondsPerFrame: not 0.0 } footage && n > 0)
        {
            for (int local = 0; local < duration; local++)
            {
                int srcLocal = Math.Clamp(local - entry.Delay, 0, duration - 1);
                double tSec = TrackSpace.SecondsAt(clip, srcLocal);
                double jFloat = (tSec - footage.StartSeconds) / footage.SecondsPerFrame;
                if (jFloat < -0.5 || jFloat > n - 0.5)
                    continue;

                int j0 = Math.Clamp((int)Math.Floor(jFloat), 0, n - 1);
                int j1 = Math.Clamp(j0 + 1, 0, n - 1);
                bool g0 = asset.State[j0] == SampleState.Good;
                bool g1 = asset.State[j1] == SampleState.Good;
                if (!g0 && !g1)
                    continue;

                double frac = Math.Clamp(jFloat - j0, 0.0, 1.0);
                double px1, py1;
                if (g0 && g1)
                {
                    px1 = asset.X[j0] + (asset.X[j1] - asset.X[j0]) * frac;
                    py1 = asset.Y[j0] + (asset.Y[j1] - asset.Y[j0]) * frac;
                }
                else
                {
                    int j = g0 ? j0 : j1;
                    px1 = asset.X[j];
                    py1 = asset.Y[j];
                }

                if (pair)
                {
                    double px2, py2;
                    if (g0 && g1)
                    {
                        px2 = asset.X2![j0] + (asset.X2[j1] - asset.X2[j0]) * frac;
                        py2 = asset.Y2![j0] + (asset.Y2[j1] - asset.Y2[j0]) * frac;
                    }
                    else
                    {
                        int j = g0 ? j0 : j1;
                        px2 = asset.X2![j];
                        py2 = asset.Y2![j];
                    }

                    double u1 = (px1 + 0.5) / sw, v1 = (py1 + 0.5) / sh;
                    double u2 = (px2 + 0.5) / sw, v2 = (py2 + 0.5) / sh;
                    u[local] = (u1 + u2) * 0.5;
                    v[local] = (v1 + v2) * 0.5;

                    double dx = px2 - px1;
                    double dy = py2 - py1;
                    length![local] = Math.Sqrt(dx * dx + dy * dy);
                }
                else
                {
                    u[local] = (px1 + 0.5) / sw;
                    v[local] = (py1 + 0.5) / sh;
                }
                has[local] = true;
            }
        }
        else
        {
            for (int i = 0; i < n; i++)
            {
                if (asset.State[i] != SampleState.Good)
                    continue;

                int local = (match ? i : i - asset.FirstGood) + entry.Delay;
                if (local < 0 || local >= duration)
                    continue;

                if (pair)
                {
                    double u1 = (asset.X[i] + 0.5) / sw, v1 = (asset.Y[i] + 0.5) / sh;
                    double u2 = (asset.X2![i] + 0.5) / sw, v2 = (asset.Y2![i] + 0.5) / sh;
                    u[local] = (u1 + u2) * 0.5;
                    v[local] = (v1 + v2) * 0.5;

                    double dx = asset.X2[i] - asset.X[i];
                    double dy = asset.Y2[i] - asset.Y[i];
                    length![local] = Math.Sqrt(dx * dx + dy * dy);
                }
                else
                {
                    u[local] = (asset.X[i] + 0.5) / sw;
                    v[local] = (asset.Y[i] + 0.5) / sh;
                }
                has[local] = true;
            }
        }

        int first = Array.IndexOf(has, true);
        if (first < 0)
            return;

        Fill(u, v, has, first);
        if (pair)
            Fill(length!, has, first);
        if (entry.Smooth > 0)
        {
            u = Blur(u, entry.Smooth);
            v = Blur(v, entry.Smooth);
            if (pair)
                length = Blur(length!, entry.Smooth);
        }

        entry.SelfU = u;
        entry.SelfV = v;

        if (pair)
        {
            double length0 = 0.0;
            if (asset.FirstGood >= 0 && asset.FirstGood < n)
            {
                double dx0 = asset.X2![asset.FirstGood] - asset.X[asset.FirstGood];
                double dy0 = asset.Y2![asset.FirstGood] - asset.Y[asset.FirstGood];
                length0 = Math.Sqrt(dx0 * dx0 + dy0 * dy0);
            }
            if (length0 <= 1e-3)
                length0 = length![first];
            if (length0 > 1e-3)
            {
                var zoom = new double[duration];
                for (int i = 0; i < duration; i++)
                    zoom[i] = Math.Clamp(length0 / Math.Max(1e-3, length![i]), 0.05, 20.0);
                entry.SelfZoom = zoom;
            }
        }
    }

    private static void Fill(double[] x, bool[] has, int first)
    {
        int n = x.Length;
        for (int i = 0; i < first; i++)
            x[i] = x[first];

        int prev = first;
        for (int i = first + 1; i < n; i++)
        {
            if (!has[i])
                continue;
            for (int k = prev + 1; k < i; k++)
            {
                double t = (k - prev) / (double)(i - prev);
                x[k] = x[prev] + (x[i] - x[prev]) * t;
            }
            prev = i;
        }
        for (int i = prev + 1; i < n; i++)
            x[i] = x[prev];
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
