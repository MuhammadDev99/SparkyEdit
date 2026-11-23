namespace SparkyEdit.Tracking;

using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;

public sealed class BakeOptions
{
    /// <summary>How far (in CANVAS pixels) the baked path may stray from the raw track. Smaller = more keys, truer to the raw samples (and to its noise).</summary>
    public double TolerancePixels { get; init; } = 0.25;

    /// <summary>Follow the tracked clip's own Transform (position, scale, rotation, anchor) so the target sits on the point as it is SEEN on the canvas. Off = only the fit into the canvas.</summary>
    public bool FollowSourceTransform { get; init; } = true;

    /// <summary>Delete the target's existing Position keys before writing (otherwise the new keys are merged into them).</summary>
    public bool ReplaceExisting { get; init; } = true;
}

public sealed class BakeResult
{
    /// <summary>Keys written.</summary>
    public int Keys { get; init; }
    /// <summary>Good samples that fell inside the target clip (the keys are a simplified version of these).</summary>
    public int Samples { get; init; }
    /// <summary>Good samples dropped because the target clip does not cover that moment.</summary>
    public int OutsideTarget { get; init; }
}

/// <summary>The Transform values of the tracked clip at one frame (Position in percent of the canvas, Scale in percent, Rotation Z in degrees clockwise, Anchor in percent of the layer).</summary>
public readonly record struct TransformSample(double PosX, double PosY, double ScaleX, double ScaleY, double RotationZ, double AnchorX, double AnchorY)
{
    public static readonly TransformSample Identity = new(0, 0, 100, 100, 0, 0, 0);
}

/// <summary>Turns a <see cref="PointTrack"/> into Position keyframes of a clip (the "target"), the way a sticker or a title is pinned to the point.</summary>
public static class TrackBaker
{
    /// <summary>
    /// Where a picture pixel lands on the canvas, as Position percent (X of the canvas width, Y of the canvas height, Y down, centre = 0, 0).
    /// The picture is fitted into the canvas (ScenePolicy.ScaleHundredIsFitToCanvas), then scaled / rotated about the anchor and moved by Position.
    /// Pure maths, no editor state. <paramref name="u"/>, <paramref name="v"/>: picture pixels, the middle of the top left pixel is (0, 0).
    /// </summary>
    public static (double X, double Y) PixelToCanvasPercent(double u, double v, int srcW, int srcH, int canvasW, int canvasH, in TransformSample t)
    {
        double fit = Math.Min((double)canvasW / srcW, (double)canvasH / srcH);
        double layerW = srcW * fit;   // canvas pixels
        double layerH = srcH * fit;

        // from the centre of the layer, in canvas pixels (Y down)
        double ox = ((u + 0.5) / srcW - 0.5) * layerW;
        double oy = ((v + 0.5) / srcH - 0.5) * layerH;

        // relative to the anchor (anchor unit = 1 percent of the layer)
        ox -= t.AnchorX / 100.0 * layerW;
        oy -= t.AnchorY / 100.0 * layerH;

        ox *= t.ScaleX / 100.0;
        oy *= t.ScaleY / 100.0;

        // positive Rotation Z turns clockwise on screen; with Y down that is the plain rotation matrix
        double a = t.RotationZ * Math.PI / 180.0;
        double cos = Math.Cos(a), sin = Math.Sin(a);
        double rx = ox * cos - oy * sin;
        double ry = ox * sin + oy * cos;

        double px = t.PosX / 100.0 * canvasW + rx;
        double py = t.PosY / 100.0 * canvasH + ry;
        return (px / canvasW * 100.0, py / canvasH * 100.0);
    }

    /// <summary>
    /// Writes the track into the Position (X and Y; Z stays) of <paramref name="target"/> as keyframes, in ONE undo step. UI thread only.
    /// <paramref name="source"/> is the clip the track was made on (its position on the timeline maps the samples to the target's time).
    /// </summary>
    public static BakeResult BakeToPosition(PointTrack track, TlClip source, TlClip target, BakeOptions? options = null)
    {
        options ??= new BakeOptions();
        if (source.Track?.Timeline is not Timeline timeline)
            throw new InvalidOperationException("The tracked clip is not on a timeline.");
        if (target.Track?.Timeline != timeline)
            throw new InvalidOperationException("The target clip must be on the same timeline as the tracked clip.");

        int cw = Math.Max(1, timeline.Width), ch = Math.Max(1, timeline.Height);
        var fx = new EffectRef(EffectRegistry.Transform.Id);

        var frames = new List<int>();
        var xs = new List<double>();
        var ys = new List<double>();
        int outside = 0;

        int n = Math.Min(track.FrameCount, source.Duration);
        for (int i = 0; i < n; i++)
        {
            if (track.State[i] != SampleState.Good)
                continue;

            int local = source.Start + i - target.Start;   // frame of the target clip
            if (local < 0 || local >= target.Duration)
            {
                outside++;
                continue;
            }

            TransformSample t = options.FollowSourceTransform ? ReadTransform(source, fx, i) : TransformSample.Identity;
            (double x, double y) = PixelToCanvasPercent(track.X[i], track.Y[i], track.SourceWidth, track.SourceHeight, cw, ch, t);
            frames.Add(local);
            xs.Add(x);
            ys.Add(y);
        }

        if (frames.Count == 0)
            return new BakeResult { Keys = 0, Samples = 0, OutsideTarget = outside };

        // error is judged in canvas pixels
        var xPx = new double[xs.Count];
        var yPx = new double[ys.Count];
        for (int i = 0; i < xPx.Length; i++)
        {
            xPx[i] = xs[i] / 100.0 * cw;
            yPx[i] = ys[i] / 100.0 * ch;
        }
        List<int> keep = Simplify(frames, xPx, yPx, Math.Max(0.0, options.TolerancePixels));

        using var scope = ChangeTracker.Track(timeline, "Track point");
        if (options.ReplaceExisting)
            TimelineEditor.Effects.ClearKeyframes([target], fx, "position", 0);
        if (!ClipEffects.IsAnimated(target.Effects, fx, "position"))
            TimelineEditor.Effects.SetAnimated([target], fx, "position", true, frames[keep[0]]);

        foreach (int k in keep)
            TimelineEditor.Effects.SetParam([target], fx, "position", new ParamValue(xs[k], ys[k]), Components.X | Components.Y, frames[k]);

        return new BakeResult { Keys = keep.Count, Samples = frames.Count, OutsideTarget = outside };
    }

    /// <summary>The Position keys a track gives a clip (see <see cref="BuildPositionKeys"/>), not yet written anywhere.</summary>
    public sealed class LinkKeys
    {
        public List<Keyframe> Keys { get; } = [];

        /// <summary>Good samples that fell inside the target clip (the keys are a simplified version of these).</summary>
        public int Samples { get; set; }

        /// <summary>Good samples dropped because the target clip does not cover that moment.</summary>
        public int OutsideTarget { get; set; }
    }

    /// <summary>
    /// The Position keys that put <paramref name="target"/> on the tracked point, as clip-local keyframes (X and Y from the track, Z = <paramref name="keepZ"/>). Pure: nothing is written.
    /// <paramref name="match"/> true: the sample of source frame i lands on the timeline frame of the source's own frame i (<c>source.Start + i</c>), so the keys follow wherever the tracked clip and
    /// the target sit (the target only shows the part it covers). false: the first frame where the point was found lands on the first frame of the target and the rest follow, wherever the source is
    /// (even gone). <paramref name="source"/> is needed for match; without it only the fit into the canvas is used.
    /// </summary>
    public static LinkKeys BuildPositionKeys(TrackAsset asset, TlClip? source, TlClip target, bool match, double keepZ, BakeOptions? options = null)
    {
        options ??= new BakeOptions();
        var result = new LinkKeys();
        if (target.Track?.Timeline is not Timeline timeline)
            return result;
        if (match && source == null)
            return result;

        int cw = Math.Max(1, timeline.Width), ch = Math.Max(1, timeline.Height);
        var fx = new EffectRef(EffectRegistry.Transform.Id);

        var frames = new List<int>();
        var xs = new List<double>();
        var ys = new List<double>();

        int n = asset.FrameCount;
        if (match && source != null)
            n = Math.Min(n, source.Duration);
        for (int i = 0; i < n; i++)
        {
            if (asset.State[i] != SampleState.Good)
                continue;

            int local = match ? source!.Start + i - target.Start : i - asset.FirstGood;
            if (local < 0 || local >= target.Duration)
            {
                result.OutsideTarget++;
                continue;
            }

            TransformSample t = options.FollowSourceTransform && source != null && i < source.Duration ? ReadTransform(source, fx, i) : TransformSample.Identity;
            (double x, double y) = PixelToCanvasPercent(asset.X[i], asset.Y[i], asset.SourceWidth, asset.SourceHeight, cw, ch, t);
            frames.Add(local);
            xs.Add(x);
            ys.Add(y);
        }

        if (frames.Count == 0)
            return result;

        // error is judged in canvas pixels
        var xPx = new double[xs.Count];
        var yPx = new double[ys.Count];
        for (int i = 0; i < xPx.Length; i++)
        {
            xPx[i] = xs[i] / 100.0 * cw;
            yPx[i] = ys[i] / 100.0 * ch;
        }
        List<int> keep = Simplify(frames, xPx, yPx, Math.Max(0.0, options.TolerancePixels));

        foreach (int k in keep)
            result.Keys.Add(new Keyframe(frames[k], new ParamValue(xs[k], ys[k], keepZ), Interpolation.Linear));
        result.Samples = frames.Count;
        return result;
    }

    internal static TransformSample ReadTransform(TlClip clip, EffectRef fx, int localFrame)
    {
        ParamValue pos = ClipEffects.Get(clip.Effects, fx, "position", localFrame);
        ParamValue scale = ClipEffects.Get(clip.Effects, fx, "scale", localFrame);
        ParamValue rot = ClipEffects.Get(clip.Effects, fx, "rotation", localFrame);
        ParamValue anchor = ClipEffects.Get(clip.Effects, fx, "anchor", localFrame);
        return new TransformSample(pos.X, pos.Y, scale.X, scale.Y, rot.Z, anchor.X, anchor.Y);
    }

    /// <summary>
    /// Ramer-Douglas-Peucker for keyframes: keeps the indices whose removal would move the linearly interpolated path (by time) by more than
    /// <paramref name="tolerance"/> in X or in Y. Keys are interpolated by time, so the error is measured at the same frame, not perpendicular to the line.
    /// Returns ascending indices into <paramref name="frames"/>; the first and last are always kept.
    /// </summary>
    internal static List<int> Simplify(IReadOnlyList<int> frames, double[] x, double[] y, double tolerance)
    {
        int n = frames.Count;
        var result = new List<int>();
        if (n <= 2)
        {
            for (int i = 0; i < n; i++)
                result.Add(i);
            return result;
        }

        var keep = new bool[n];
        keep[0] = keep[n - 1] = true;
        var stack = new Stack<(int A, int B)>();
        stack.Push((0, n - 1));

        while (stack.Count > 0)
        {
            (int a, int b) = stack.Pop();
            if (b - a < 2)
                continue;

            double span = frames[b] - frames[a];
            double worst = -1.0;
            int at = -1;
            for (int i = a + 1; i < b; i++)
            {
                double t = span > 0 ? (frames[i] - frames[a]) / span : 0.0;
                double ex = Math.Abs(x[i] - (x[a] + (x[b] - x[a]) * t));
                double ey = Math.Abs(y[i] - (y[a] + (y[b] - y[a]) * t));
                double e = Math.Max(ex, ey);
                if (e > worst)
                {
                    worst = e;
                    at = i;
                }
            }

            if (worst > tolerance && at >= 0)
            {
                keep[at] = true;
                stack.Push((a, at));
                stack.Push((at, b));
            }
        }

        for (int i = 0; i < n; i++)
        {
            if (keep[i])
                result.Add(i);
        }
        return result;
    }
}
