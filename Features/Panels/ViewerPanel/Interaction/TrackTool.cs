namespace SparkyEdit.ViewerPanel;

using SparkyEdit.PlaybackPipeline.GpuRendering;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.Tracking;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Numerics;

/// <summary>
/// One picture the Track tool can work on: a video clip that is selected and shown in the viewer, and the mapping between its picture (u, v in 0..1, from the top left, y down)
/// and the window. Rebuilt every tick (the clip may move, scale or turn while it plays).
/// </summary>
internal sealed class TrackTarget
{
    public Clip Clip { get; }
    public int LocalFrame { get; }
    public Vector2[] Corners { get; }
    /// <summary>Size of the picture the renderer shows for this clip in pixels (a proxy's size when one is used: only the SHAPE and a rough patch size are taken from it).</summary>
    public int SourceWidth { get; }
    public int SourceHeight { get; }
    private readonly Homography _toWindow;
    private readonly Homography _toUv;

    private TrackTarget(Clip clip, int localFrame, Vector2[] corners, int sourceWidth, int sourceHeight, Homography toWindow, Homography toUv)
    {
        SourceWidth = sourceWidth;
        SourceHeight = sourceHeight;
        Clip = clip;
        LocalFrame = localFrame;
        Corners = corners;
        _toWindow = toWindow;
        _toUv = toUv;
    }

    /// <summary>The target of a picture whose four corners (top left, top right, bottom right, bottom left, window pixels) are given. Null when the picture is edge-on.</summary>
    public static TrackTarget? Make(Clip clip, int localFrame, Vector2[] corners, int sourceWidth, int sourceHeight)
    {
        if (corners.Length < 4)
            return null;
        Homography? toWindow = Homography.SquareToQuad(corners[0], corners[1], corners[2], corners[3]);
        if (toWindow is not { } forward || forward.Inverse() is not { } backward)
            return null;
        return new TrackTarget(clip, localFrame, corners, Math.Max(1, sourceWidth), Math.Max(1, sourceHeight), forward, backward);
    }

    public Vector2? Window(float u, float v) => _toWindow.Apply(u, v);

    public Vector2? Uv(float x, float y) => _toUv.Apply(x, y);
}

/// <summary>
/// The Track tool of the 2D viewer: click the thing to follow (a logo, an eye, a corner) and a MARKER is put there. A marker is ONE thing on the picture: one point, or, with
/// "Two points" on, two points that are tracked together (so the track also follows rotation and scale). The tool draws the markers, their patch boxes and (once tracked) the
/// paths of their points, and finds what is under the mouse. The tool keeps no state of its own: the <see cref="TrackingSession"/> holds the markers and the track, the viewer holds the targets.
/// </summary>
/// <remarks>
/// A 2-point marker: both points look the same (orange, a box with grips each); the line between them has a diamond in the middle.
/// Drag a point to move it, drag the diamond or the line to move both, Alt + drag a point to swing both about the middle (rotate and scale), Alt + Shift + drag to only rotate.
/// </remarks>
internal static class TrackTool
{
    private static readonly Vector4 Shadow = new(0f, 0f, 0f, 0.65f);
    private static readonly Vector4 Orange = new(1.0f, 0.62f, 0.08f, 0.98f);
    private static readonly Vector4 White = new(1f, 1f, 1f, 1f);
    private static readonly Vector4 LinkColor = new(1f, 1f, 1f, 0.78f);
    private static readonly Vector4 LostColor = new(1.0f, 0.25f, 0.25f, 0.95f);

    /// <summary>The colours of the path of one point.</summary>
    private readonly record struct TrailColors(Vector4 NearPast, Vector4 NearFuture, Vector4 FarPast, Vector4 FarFuture, Vector4 DotPast, Vector4 DotFuture);

    private static readonly TrailColors Trail = new(
        new Vector4(1.0f, 0.62f, 0.08f, 0.70f), new Vector4(1.0f, 0.88f, 0.35f, 0.45f),
        new Vector4(1.0f, 0.62f, 0.08f, 0.60f), new Vector4(1.0f, 0.90f, 0.40f, 0.55f),
        Orange, new Vector4(1.0f, 0.90f, 0.40f, 0.95f));

    /// <summary>The picture under a window pixel (the last, i.e. the top most, wins) and the spot of it as fractions 0..1; null when the pixel is on none.</summary>
    public static (TrackTarget Target, float U, float V)? HitPicture(IReadOnlyList<TrackTarget> targets, float x, float y)
    {
        for (int i = targets.Count - 1; i >= 0; i--)
        {
            if (targets[i].Uv(x, y) is { } uv && uv.X >= 0f && uv.X <= 1f && uv.Y >= 0f && uv.Y <= 1f)
                return (targets[i], uv.X, uv.Y);
        }
        return null;
    }

    private static bool MatchesTarget(TrackTarget t, TrackPoint pt)
    {
        if (t.Clip.Id == pt.Source.Id)
            return true;
        if (pt.Raw is not { ClipLocal: false } || t.Clip.Asset == null || pt.Source.Asset == null)
            return false;
        return ReferenceEquals(t.Clip.Asset, pt.Source.Asset) || (pt.Source.Asset.Id > 0 && t.Clip.Asset.Id == pt.Source.Asset.Id);
    }

    private static PointTrack? TrackFor(TrackPoint pt, TrackTarget t)
        => t.Clip.Id == pt.Source.Id ? pt.Result : pt.ViewFor(t.Clip);

    /// <summary>
    /// Where the marker's point is on this picture NOW, as fractions of the picture. A marker never disappears when the playhead moves:
    /// a tracked one is where the track puts it (outside the tracked frames: where the track starts or ends), one that was not tracked stays where it was put.
    /// Null only for a marker that is on a moment this clip does not show and has no track.
    /// </summary>
    private static (float U, float V, bool Lost)? PointNow(TrackPoint pt, TrackTarget t)
    {
        // a point of the ground marker sticks to the world: on every frame but the one it was put on it is seen through the solved camera
        if (TryGroundNow(pt, t, out var grounded))
            return grounded;
        if (pt.Source.Id == t.Clip.Id && pt.Frame == t.LocalFrame && ((pt.Owner ?? pt).NeedsRetrack || pt.Raw == null))
            return (pt.U, pt.V, false);
        if (TrackFor(pt, t) is { FrameCount: > 0 } track)
        {
            int f = Math.Clamp(t.LocalFrame, 0, track.FrameCount - 1);
            if (track.State[f] == SampleState.None)
            {
                // outside the tracked part: the nearest frame that has a sample
                int best = -1;
                for (int d = 1; d < track.FrameCount && best < 0; d++)
                {
                    if (f - d >= 0 && track.State[f - d] != SampleState.None)
                        best = f - d;
                    else if (f + d < track.FrameCount && track.State[f + d] != SampleState.None)
                        best = f + d;
                }
                if (best >= 0)
                    f = best;
            }
            if (track.State[f] != SampleState.None)
                return ((track.X[f] + 0.5f) / track.SourceWidth, (track.Y[f] + 0.5f) / track.SourceHeight, track.State[f] == SampleState.Lost);
        }
        return (pt.U, pt.V, false);
    }

    public static int Fingerprint(IReadOnlyList<TrackTarget> targets, TrackingSession s, float scale, int hotHandle = HandleNone, Vector4? marquee = null)
    {
        HashCode h = new();
        h.Add(hotHandle);
        h.Add(s.ShowAllMarkers);
        h.Add(s.SelectedCount);
        foreach (TrackPoint p in s.Points)
        {
            if (p.Owner == null && s.IsSelected(p))
                h.Add(p.Id);
        }
        if (marquee is { } m)
        {
            h.Add((int)MathF.Round(m.X));
            h.Add((int)MathF.Round(m.Y));
            h.Add((int)MathF.Round(m.Z));
            h.Add((int)MathF.Round(m.W));
        }
        h.Add(s.Version);
        h.Add(s.PreviewTracking);
        h.Add(TrackLibrary.Count);
        h.Add(s.Picking);
        h.Add(s.PatchSize);
        h.Add(s.Points.Count);
        h.Add(s.Active?.Id ?? 0);
        h.Add(s.Anchor);
        h.Add(s.HasSecond);
        h.Add(s.LinkPatch);
        h.Add((int)MathF.Round(scale * 10f));
        foreach (TrackTarget t in targets)
        {
            h.Add(t.Clip.Id);
            h.Add(t.LocalFrame);
            foreach (Vector2 c in t.Corners)
            {
                h.Add((int)MathF.Round(c.X));
                h.Add((int)MathF.Round(c.Y));
            }
        }
        return h.ToHashCode();
    }

    /// <summary>The renderer keeps only the first 256 quads: the markers that are not active stop here, so the active one (drawn last) always fits.</summary>
    private const int IdleQuadBudget = 130;

    /// <param name="marquee">The rubber band being dragged on the picture (x0, y0, x1, y1 in window pixels), or null.</param>
    public static void AppendQuads(List<OverlayQuad> into, IReadOnlyList<TrackTarget> targets, TrackingSession s, float scale, int hotHandle = HandleNone, Vector4? marquee = null)
    {
        if (scale <= 0f)
            scale = 1f;
        AppendGroundLines(into, targets, s, scale);
        int firstQuad = into.Count;
        // the other markers first, so the active one (with its paths and grips) is drawn on top. Selected ones are orange, the rest white; with "show all" off only the selected ones are drawn.
        foreach (TrackPoint pt in s.Points)
        {
            if (pt.Owner != null || ReferenceEquals(pt, s.Active))
                continue;
            bool selected = s.IsSelected(pt);
            if (!selected && !s.ShowAllMarkers)
                continue;
            if (into.Count - firstQuad >= IdleQuadBudget)
                break;
            foreach (TrackTarget t in targets)
            {
                if (MatchesTarget(t, pt))
                    AppendIdleMarker(into, t, pt, scale, GroundTint(pt) ?? (selected ? SelectedColor : IdleColor));
            }
        }

        foreach (TrackTarget t in targets)
        {
            if (s.Active is not { } first || !MatchesTarget(t, first))
                continue;

            // the renderer keeps only the first 256 quads: two paths get a smaller share each
            TrackPoint? second = first.Partner;
            bool pair = second != null;
            AppendTrail(into, t, TrackFor(first, t), scale, Trail, pair ? PairFarSegments : FarSegments, pair ? PairNearFrames : NearFrames, pair ? PairMaxLostDots : MaxLostDots);
            if (second != null)
                AppendTrail(into, t, TrackFor(second, t), scale, Trail, PairFarSegments, PairNearFrames, PairMaxLostDots);

            var nowFirst = PointNow(first, t);
            var nowSecond = second != null ? PointNow(second, t) : null;
            if (nowFirst is { } a && nowSecond is { } b)
                AppendLink(into, t, a, b, scale, hotHandle);
            if (nowFirst is { } a1)
                AppendMarker(into, t, s, first, 0, a1.U, a1.V, a1.Lost, scale, hotHandle, s.Anchor == 0 || !pair);
            if (second != null && nowSecond is { } b1)
                AppendMarker(into, t, s, second, 1, b1.U, b1.V, b1.Lost, scale, hotHandle, s.Anchor == 1);
            break; // draw the active marker once even when overlapping clips share the same video asset
        }

        if (marquee is { } band)
            AppendMarquee(into, band, scale);
    }

    /// <summary>The tint of a point of the ground marker, by its number: 1 white (the corner), 2 green (the wall's other bottom corner), 3 yellow (its top), 4 red (the top above the corner), 5 blue (the floor point); null for an ordinary marker.</summary>
    private static Vector4? GroundTint(TrackPoint p)
    {
        if (p.Owner != null)
            return null;
        switch (p.GroundRole)
        {
            case TrackingSession.GroundCentre: return new Vector4(1.0f, 1.0f, 1.0f, 1f);
            case TrackingSession.GroundX: return new Vector4(0.25f, 0.90f, 0.35f, 1f);
            case TrackingSession.GroundTop: return new Vector4(1.0f, 0.88f, 0.20f, 1f);
            case TrackingSession.GroundUp: return new Vector4(1.0f, 0.32f, 0.30f, 1f);
            case TrackingSession.GroundZ: return new Vector4(0.35f, 0.55f, 1.0f, 1f);
            default: return null;
        }
    }

    /// <summary>The thin lines of the marker.</summary>
    private static readonly Vector4 GroundLine = new(1f, 1f, 1f, 0.8f);

    /// <summary>
    /// The lines of the ground marker (thin, under the markers): the wall (1 - 2 - 3 - 4 - 1: its bottom edge, the vertical edge above point 2, its top edge and the vertical edge above the corner)
    /// and the floor line from the corner to point 5. With the preview on, also the box that was found.
    /// </summary>
    private static void AppendGroundLines(List<OverlayQuad> into, IReadOnlyList<TrackTarget> targets, TrackingSession s, float scale)
    {
        if (!s.HasGroundMarker)
            return;
        TrackPoint p1 = s.GroundPoint(TrackingSession.GroundCentre)!, p2 = s.GroundPoint(TrackingSession.GroundX)!, p3 = s.GroundPoint(TrackingSession.GroundTop)!;
        TrackPoint p4 = s.GroundPoint(TrackingSession.GroundUp)!, p5 = s.GroundPoint(TrackingSession.GroundZ)!;
        (TrackPoint From, TrackPoint To)[] edges = [(p1, p2), (p2, p3), (p3, p4), (p4, p1), (p1, p5)];
        foreach (TrackTarget t in targets)
        {
            if (t.Clip.Id != p1.Source.Id)
                continue;
            foreach (var (a, b) in edges)
            {
                if (PointNow(a, t) is not { } pa || PointNow(b, t) is not { } pb || t.Window(pa.U, pa.V) is not { } from || t.Window(pb.U, pb.V) is not { } to)
                    continue;
                Line(into, from, to, 3f * scale, Shadow);
                Line(into, from, to, 1.4f * scale, GroundLine);
            }
            if (s.PreviewTracking)
                AppendBoxPreview(into, t, s, scale);
        }
    }

    // ---- the 4-point marker in 3D ------------------------------------------------------------------------------------------------------------------
    // The marker is placed on ONE frame. Each of its points is turned into a point of the solved world there (the white one on the ground, the others on the ground or on the vertical line
    // above the white one), and on every other frame that world point is simply seen through that frame's camera: the markers, their lines and the box stay on the corner.

    private readonly record struct V3d(double X, double Y, double Z)
    {
        public static V3d operator +(V3d a, V3d b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static V3d operator -(V3d a, V3d b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static V3d operator *(V3d a, double k) => new(a.X * k, a.Y * k, a.Z * k);
        public double Dot(V3d b) => X * b.X + Y * b.Y + Z * b.Z;
        public double Length => Math.Sqrt(Dot(this));
    }

    /// <summary>The solved camera of one frame (copied out of the camera path).</summary>
    private sealed class SolvedCam
    {
        private const double Near = 0.1;
        private readonly double[] _r = new double[9];
        private readonly double[] _t = new double[3];
        public V3d Centre { get; }
        public double Focal { get; }
        public double Cx { get; }
        public double Cy { get; }
        public double Width { get; }
        public double Height { get; }

        private SolvedCam(CameraPath path, int frame)
        {
            Array.Copy(path.R, frame * 9, _r, 0, 9);
            Array.Copy(path.T, frame * 3, _t, 0, 3);
            Width = path.PictureWidth;
            Height = path.PictureHeight;
            Focal = Height / 2.0 / Math.Tan(Math.Clamp(path.VerticalFovDegrees, 1.0, 170.0) * Math.PI / 360.0);
            Cx = (Width - 1.0) / 2.0;
            Cy = (Height - 1.0) / 2.0;
            Centre = new V3d(-(_r[0] * _t[0] + _r[3] * _t[1] + _r[6] * _t[2]), -(_r[1] * _t[0] + _r[4] * _t[1] + _r[7] * _t[2]), -(_r[2] * _t[0] + _r[5] * _t[1] + _r[8] * _t[2]));
        }

        private SolvedCam(SolvedCam src, double[] r, double[] t)
        {
            Array.Copy(r, _r, 9);
            Array.Copy(t, _t, 3);
            Width = src.Width;
            Height = src.Height;
            Focal = src.Focal;
            Cx = src.Cx;
            Cy = src.Cy;
            Centre = new V3d(-(_r[0] * _t[0] + _r[3] * _t[1] + _r[6] * _t[2]), -(_r[1] * _t[0] + _r[4] * _t[1] + _r[7] * _t[2]), -(_r[2] * _t[0] + _r[5] * _t[1] + _r[8] * _t[2]));
        }

        /// <summary>The same lens and picture size, seen from another pose (world -> camera: R row major, t).</summary>
        public SolvedCam WithPose(double[] r, double[] t) => new(this, r, t);

        public double[] RotationCopy() => (double[])_r.Clone();

        public double[] TranslationCopy() => (double[])_t.Clone();

        /// <summary>The camera of <paramref name="frame"/> (the nearest solved one when that frame has none); null when nothing is solved.</summary>
        public static SolvedCam? Of(CameraPath path, int frame)
        {
            int f = path.NearestSolved(frame);
            return f < 0 ? null : new SolvedCam(path, f);
        }

        /// <summary>The viewing ray (unit, in the WORLD) of a point of the picture given as fractions.</summary>
        public V3d Ray(double u, double v)
        {
            double rx = (u * Width - 0.5 - Cx) / Focal, ry = (v * Height - 0.5 - Cy) / Focal, rz = 1.0;
            double len = Math.Sqrt(rx * rx + ry * ry + rz * rz);
            rx /= len; ry /= len; rz /= len;
            return new V3d(_r[0] * rx + _r[3] * ry + _r[6] * rz, _r[1] * rx + _r[4] * ry + _r[7] * rz, _r[2] * rx + _r[5] * ry + _r[8] * rz);
        }

        public (double X, double Y, double Z) ToCamera(V3d p)
            => (_r[0] * p.X + _r[1] * p.Y + _r[2] * p.Z + _t[0], _r[3] * p.X + _r[4] * p.Y + _r[5] * p.Z + _t[1], _r[6] * p.X + _r[7] * p.Y + _r[8] * p.Z + _t[2]);

        /// <summary>Where a world point is on the picture (fractions); false when it is behind the camera.</summary>
        public bool Uv(V3d p, out double u, out double v)
        {
            var c = ToCamera(p);
            u = v = 0;
            if (c.Z < Near)
                return false;
            u = (Focal * c.X / c.Z + Cx + 0.5) / Width;
            v = (Focal * c.Y / c.Z + Cy + 0.5) / Height;
            return double.IsFinite(u) && double.IsFinite(v);
        }
    }

    /// <summary>The marker in the solved world: the white corner on the ground, and for green, blue and red the point they were put on (on the ground, or on the vertical line above the corner).</summary>
    private sealed class MarkerWorld
    {
        public V3d Corner;
        public readonly V3d[] End = new V3d[3];          // green, blue, red
        public readonly bool[] Vertical = new bool[3];   // on the vertical line above the corner, not on the ground
        public SolvedCam MarkerCam = null!;              // the camera of the white point's frame
        public V3d Top;                                  // point 3: the top of the wall above point 2 (End[0])
        public bool HasTop;                              // false when point 3 is missing
    }

    private static MarkerWorld? WorldOfMarker(CameraPath path, TrackingSession s)
    {
        if (s.GroundArms() is not { } arms)
            return null;
        TrackPoint?[] p = [s.GroundPoint(TrackingSession.GroundCentre), arms.FloorA, arms.FloorB, arms.Up];
        foreach (TrackPoint? q in p)
        {
            if (q == null || q.Frame < 0)
                return null;
        }

        // every point is read on ITS OWN frame (the marker is put on one frame, but a point that was moved later sits on the frame it was moved on)
        SolvedCam? cw = SolvedCam.Of(path, p[0]!.Frame);
        if (cw == null)
            return null;
        V3d d = cw.Ray(p[0]!.U, p[0]!.V);
        if (cw.Centre.Y <= 1e-6 || d.Y >= -1e-6)
            return null;   // the white point is at or above the horizon: it is not on the ground
        var world = new MarkerWorld { Corner = cw.Centre + d * (-cw.Centre.Y / d.Y), MarkerCam = cw };

        double limit = Math.Max(10.0, 20.0 * Math.Max(path.CameraHeight, 0.5));
        for (int i = 0; i < 3; i++)
        {
            TrackPoint q = p[i + 1]!;
            SolvedCam? c = SolvedCam.Of(path, q.Frame);
            if (c == null)
                return null;
            V3d e = c.Ray(q.U, q.V);
            if (i < 2 && c.Centre.Y > 1e-6 && e.Y < -1e-6)   // red (i = 2) is always the height: it is never put on the ground
            {
                V3d hit = c.Centre + e * (-c.Centre.Y / e.Y);
                V3d off = hit - world.Corner;
                if (Math.Sqrt(off.X * off.X + off.Z * off.Z) <= limit)
                {
                    world.End[i] = new V3d(hit.X, 0, hit.Z);
                    continue;
                }
            }

            if (i < 2)
            {
                // a floor edge whose point is at or above the horizon: it runs the way the ray points, along the floor
                double hl = Math.Sqrt(e.X * e.X + e.Z * e.Z);
                double reach = Math.Min(limit, 10.0);
                world.End[i] = hl > 1e-6
                    ? new V3d(world.Corner.X + e.X / hl * reach, 0, world.Corner.Z + e.Z / hl * reach)
                    : new V3d(world.Corner.X + reach, 0, world.Corner.Z);
                continue;
            }

            // the vertical edge: the point of the vertical line through the corner that is nearest to its ray
            V3d w = c.Centre - world.Corner;
            double den = 1.0 - e.Y * e.Y;
            double y = den > 1e-6 ? (w.Y - e.Y * e.Dot(w)) / den : 2.0;
            world.End[i] = new V3d(world.Corner.X, Math.Max(y, 0.3), world.Corner.Z);
            world.Vertical[i] = true;
        }

        // point 3: the top of the wall, on the vertical line through point 2 (the other end of the wall's bottom edge); read on ITS OWN frame like the others
        if (s.GroundPoint(TrackingSession.GroundTop) is { Frame: >= 0 } top && SolvedCam.Of(path, top.Frame) is { } topCam)
        {
            V3d e = topCam.Ray(top.U, top.V);
            V3d w = topCam.Centre - world.End[0];
            double den = 1.0 - e.Y * e.Y;
            double y = den > 1e-6 ? (w.Y - e.Y * e.Dot(w)) / den : 2.0;
            world.Top = new V3d(world.End[0].X, Math.Max(y, 0.3), world.End[0].Z);
            world.HasTop = true;
        }
        return world;
    }

    /// <summary>
    /// Where a point of the 4-point marker is on the picture of <paramref name="t"/>, seen through the solved camera of that frame; false when there is nothing to go by (no camera track yet, or this
    /// is the frame the marker was put on: then the point is where it was put). <paramref name="now"/> is null when the point is behind the camera.
    /// </summary>
    private static bool TryGroundNow(TrackPoint pt, TrackTarget t, out (float U, float V, bool Lost)? now)
    {
        now = null;
        TrackingSession s = TrackingSession.Instance;
        if (pt.GroundRole <= 0 || pt.Owner != null || pt.Frame < 0 || pt.Frame == t.LocalFrame || !s.HasGroundMarker)
            return false;
        CameraPath? path = TrackLibrary.FindCamera(t.Clip.Id)?.Camera;
        if (path == null || SolvedCam.Of(path, t.LocalFrame) is not { } cam || WorldOfMarker(path, s) is not { } world)
            return false;

        V3d at;
        if (pt.GroundRole == TrackingSession.GroundCentre)
        {
            at = world.Corner;
        }
        else if (pt.GroundRole == TrackingSession.GroundTop)
        {
            if (!world.HasTop)
                return false;
            at = world.Top;
        }
        else
        {
            if (s.GroundArms() is not { } arms)
                return false;
            at = ReferenceEquals(pt, arms.FloorA) ? world.End[0] : ReferenceEquals(pt, arms.FloorB) ? world.End[1] : world.End[2];
        }
        if (cam.Uv(at, out double u, out double v))
            now = ((float)u, (float)v, false);
        return true;
    }

    /// <summary>
    /// The BOX of the ground marker, seen through the camera of this frame. Its corner is the white point, ON THE GROUND; its edges run to the other markers (the two ground edges to the ground ones,
    /// the height to the one on the vertical line), so the markers are corners of the box. It is fixed in the world, so it stays on the corner while the camera moves, and when the camera turns
    /// away its edges are cut at the camera instead of dropped. Nothing when there is no camera track yet.
    /// </summary>
    private static void AppendBoxPreview(List<OverlayQuad> into, TrackTarget t, TrackingSession s, float scale)
    {
        // The camera track of the clip shows the box through every frame. It is only used while its lens is the one that is asked for now (typed, or found by Find lens):
        // otherwise (no track yet, or the lens was changed after the solve) the box is made from the five points and that lens alone, without any solve.
        CameraPath? path = TrackLibrary.FindCamera(t.Clip.Id)?.Camera;
        if (path == null || SolvedCam.Of(path, t.LocalFrame) is not { } cam || !LensIsTheAskedOne(path, t.Clip))
        {
            AppendPreTrackBox(into, t, s, scale);
            return;
        }

        V3d o, e1, e2, h, h1;   // h and h1: the height of the wall (the same for every upright edge)
        if (WorldOfMarker(path, s) is { } world)
        {
            // The box is made of the points as the user put them: the wall is the face 1 - 2 - 3 - 4 (the corner, the other end of its bottom edge, the top above that end, the top above the corner)
            // and the box goes from the wall towards point 5 on the floor. Nothing is guessed: move a point and the box changes.
            o = world.Corner;
            e1 = world.End[0] - world.Corner;
            e2 = world.End[1] - world.Corner;
            // A wall is a rectangle: all its upright edges are equally high. Points 4 and 3 each give a height (above the corner, above point 2); they differ a little because every point is
            // a few pixels off, so ONE height is worked out from both (their mean) and used for every upright edge of the box, including the one above point 5, which has no point of its own.
            double height = world.End[2].Y - world.Corner.Y;
            if (world.HasTop)
            {
                double other = world.Top.Y - world.End[0].Y;
                if (other > 0.05 && height > 0.05)
                    height = 0.5 * (height + other);
                else
                    height = Math.Max(height, other);
            }
            h = new V3d(0, height, 0);
            h1 = h;

            // The box must be ONE rigid cuboid (the wall a rectangle, the floor edge at a right angle to it), and it must go through the five points as they are on THIS frame.
            // The solved camera alone cannot do that (it never saw the five points), so the camera pose of this frame is fitted to the box and the points together: the pose and the
            // box depth and height are found so that all five points land on the box corners. Nothing is averaged away: no point is left out.
            double wLen = e1.Length;
            V3d xHat = e1 * (1.0 / Math.Max(wLen, 1e-9));
            V3d zHat = new V3d(-xHat.Z, 0, xHat.X);
            if (zHat.Dot(e2) < 0)
                zHat = zHat * -1.0;
            if (world.HasTop && wLen > 1e-3 && FivePointsNow(s, t) is { } seen
                && FitBox(cam, o, xHat, zHat, wLen, Math.Max(0.05, zHat.Dot(e2)), height, seen, out SolvedCam fitted, out double depthFit, out double heightFit))
            {
                cam = fitted;
                e1 = xHat * wLen;
                e2 = zHat * depthFit;
                h = new V3d(0, heightFit, 0);
                h1 = h;
            }
        }
        else
        {
            // no usable marker: a box on the ground around every camera of the shot
            if (!EnclosingBox(path, out V3d lo, out V3d hi))
                return;
            o = new V3d(lo.X, 0, lo.Z);
            e1 = new V3d(hi.X - lo.X, 0, 0);
            e2 = new V3d(0, 0, hi.Z - lo.Z);
            h = new V3d(0, hi.Y, 0);
            h1 = h;
        }

        var cornerCam = new (double X, double Y, double Z)[8];
        for (int i = 0; i < 8; i++)
        {
            V3d p = o;
            if ((i & 1) != 0) p += e1;
            if ((i & 2) != 0) p += (i & 1) != 0 ? h1 : h;   // every upright edge has the same height
            if ((i & 4) != 0) p += e2;
            cornerCam[i] = cam.ToCamera(p);
        }

        const double Near = 0.1;
        Vector4 cyan = new(0.25f, 0.95f, 1.0f, 0.95f);
        int[] bitOfAxis = [1, 2, 4];       // e1, h, e2
        for (int i = 0; i < 8; i++)
        {
            for (int axis = 0; axis < 3; axis++)
            {
                int j = i | bitOfAxis[axis];
                if (j == i)
                    continue;

                Vector4? tint = null;   // every edge looks the same: the markers have no colours
                var a = cornerCam[i];
                var b = cornerCam[j];
                if (a.Z < Near && b.Z < Near)
                    continue;
                if (a.Z < Near)
                    a = Lerp(a, b, (Near - a.Z) / (b.Z - a.Z));
                else if (b.Z < Near)
                    b = Lerp(b, a, (Near - b.Z) / (a.Z - b.Z));

                if (Project(t, a, cam.Focal, cam.Cx, cam.Cy, cam.Width, cam.Height) is not { } from || Project(t, b, cam.Focal, cam.Cx, cam.Cy, cam.Width, cam.Height) is not { } to)
                    continue;
                Line(into, from, to, 4f * scale, Shadow);
                Line(into, from, to, (tint != null ? 2.4f : 1.6f) * scale, tint ?? cyan);
            }
        }
    }

    /// <summary>The lens asked for: none any more (0), so every camera track passes the lens check.</summary>
    private static double AskedLens(Clip clip) => 0.0;

    /// <summary>True when the lens of the camera track is the one asked for (or none is asked for).</summary>
    private static bool LensIsTheAskedOne(CameraPath path, Clip clip)
    {
        double asked = AskedLens(clip);
        if (asked <= 0.0)
            return true;
        double hfov = 2.0 * Math.Atan(Math.Tan(Math.Clamp(path.VerticalFovDegrees, 1.0, 170.0) * Math.PI / 360.0) * path.PictureWidth / path.PictureHeight) * 180.0 / Math.PI;
        return Math.Abs(hfov - asked) < 0.5;
    }

    /// <summary>
    /// The box BEFORE any tracking: made from the five points as they are on this frame and the lens (typed, found earlier, or, with neither, the one the wall itself shows). The wall is
    /// a rectangle, so with the lens its pose is fixed: the homography of the unit square onto the four wall points is K [r1 r2 t] (up to scale), and r1, r2 must be at right angles. Point 5
    /// is on the ground, so its viewing ray meets the ground plane of the wall at the depth of the box. Nothing is tracked and nothing is solved; move a point or the lens and the box follows.
    /// </summary>
    private static void AppendPreTrackBox(List<OverlayQuad> into, TrackTarget t, TrackingSession s, float scale)
    {
        if (FivePointsNow(s, t) is not { } seen)
            return;
        double w = t.SourceWidth, h = t.SourceHeight, cx = (w - 1.0) / 2.0, cy = (h - 1.0) / 2.0;
        var px = new (double X, double Y)[5];
        for (int i = 0; i < 5; i++)
            px[i] = (seen[i].U * w - 0.5 - cx, seen[i].V * h - 0.5 - cy);

        // the unit square (corner, bottom end, top above the end, top above the corner) onto the wall points
        double dx1 = px[1].X - px[2].X, dx2 = px[3].X - px[2].X, dx3 = px[0].X - px[1].X + px[2].X - px[3].X;
        double dy1 = px[1].Y - px[2].Y, dy2 = px[3].Y - px[2].Y, dy3 = px[0].Y - px[1].Y + px[2].Y - px[3].Y;
        double den = dx1 * dy2 - dx2 * dy1;
        if (Math.Abs(den) < 1e-9)
            return;
        double g = (dx3 * dy2 - dx2 * dy3) / den, hh = (dx1 * dy3 - dx3 * dy1) / den;
        double[] h1 = [px[1].X - px[0].X + g * px[1].X, px[1].Y - px[0].Y + g * px[1].Y, g];
        double[] h2 = [px[3].X - px[0].X + hh * px[3].X, px[3].Y - px[0].Y + hh * px[3].Y, hh];
        double[] h3 = [px[0].X, px[0].Y, 1.0];

        // the lens in pixels: asked for, or from the wall (two parallel pairs of edges at a right angle: f^2 = -(v1 . v2) with v1, v2 their vanishing points)
        double focal;
        double asked = AskedLens(t.Clip);
        if (asked > 0.0)
            focal = w / 2.0 / Math.Tan(Math.Clamp(asked, 5.0, 170.0) * Math.PI / 360.0);
        else
        {
            double d = h1[2] * h2[2];
            if (Math.Abs(d) < 1e-12)
                return;
            double f2 = -(h1[0] * h2[0] + h1[1] * h2[1]) / d;
            if (!(f2 > 0.0))
                return;
            focal = Math.Sqrt(f2);
            double hfov = 2.0 * Math.Atan(w / 2.0 / focal) * 180.0 / Math.PI;
            if (hfov < 10.0 || hfov > 160.0)
                return;
        }

        double[] a1 = [h1[0] / focal, h1[1] / focal, h1[2]], a2 = [h2[0] / focal, h2[1] / focal, h2[2]], a3 = [h3[0] / focal, h3[1] / focal, h3[2]];
        double lam = 1.0 / Math.Sqrt(a1[0] * a1[0] + a1[1] * a1[1] + a1[2] * a1[2]);
        for (int k = 0; k < 3; k++) { a1[k] *= lam; a2[k] *= lam; a3[k] *= lam; }
        if (a3[2] < 0.0)
            for (int k = 0; k < 3; k++) { a1[k] = -a1[k]; a2[k] = -a2[k]; a3[k] = -a3[k]; }

        double[] r1 = Unit(a1);
        double along = a2[0] * r1[0] + a2[1] * r1[1] + a2[2] * r1[2];
        double[] r2 = Unit([a2[0] - along * r1[0], a2[1] - along * r1[1], a2[2] - along * r1[2]]);
        double[] r3 = [r1[1] * r2[2] - r1[2] * r2[1], r1[2] * r2[0] - r1[0] * r2[2], r1[0] * r2[1] - r1[1] * r2[0]];
        double ratio = Math.Sqrt(a2[0] * a2[0] + a2[1] * a2[1] + a2[2] * a2[2]) / Math.Sqrt(a1[0] * a1[0] + a1[1] * a1[1] + a1[2] * a1[2]);   // height / width of the wall
        if (!double.IsFinite(ratio) || ratio < 0.02 || ratio > 50.0)
            return;

        // point 5 is on the ground: its viewing ray meets the ground plane (through the wall's bottom edge, at a right angle to the wall)
        double[] ray = [px[4].X / focal, px[4].Y / focal, 1.0];
        double den5 = r2[0] * ray[0] + r2[1] * ray[1] + r2[2] * ray[2];
        if (Math.Abs(den5) < 1e-9)
            return;
        double sc = (r2[0] * a3[0] + r2[1] * a3[1] + r2[2] * a3[2]) / den5;
        if (!(sc > 0.0))
            return;
        double[] gp = [sc * ray[0] - a3[0], sc * ray[1] - a3[1], sc * ray[2] - a3[2]];
        double z = r3[0] * gp[0] + r3[1] * gp[1] + r3[2] * gp[2];   // metres of the wall's width units: how far point 5 is from the wall
        double depth = Math.Abs(z);
        if (!double.IsFinite(depth) || depth < 0.02 || depth > 200.0 || !double.IsFinite(gp[0] + gp[1] + gp[2]))
            return;

        var corners = new (double X, double Y, double Z)[8];
        for (int i = 0; i < 8; i++)
        {
            // the floor edge goes from the corner to point 5 EXACTLY (gp is the vector from the corner to the floor point point 5 sees), so the box is pinned to all five points;
            // when that is not at a right angle to the wall under this lens, the box is slanted, which says the lens or a point is a little off
            double ex = (i & 1) != 0 ? 1.0 : 0.0, ey = (i & 2) != 0 ? ratio : 0.0, ez = (i & 4) != 0 ? 1.0 : 0.0;
            corners[i] = (a3[0] + ex * r1[0] + ey * r2[0] + ez * gp[0], a3[1] + ex * r1[1] + ey * r2[1] + ez * gp[1], a3[2] + ex * r1[2] + ey * r2[2] + ez * gp[2]);
        }

        const double Near = 0.05;
        var magenta = new Vector4(1.0f, 0.35f, 0.9f, 0.95f);   // another colour than the box of a solved camera: this one is made from the points and the lens alone
        int[] bitOfAxis = [1, 2, 4];
        for (int i = 0; i < 8; i++)
        {
            for (int axis = 0; axis < 3; axis++)
            {
                int j = i | bitOfAxis[axis];
                if (j == i)
                    continue;
                var a = corners[i];
                var b = corners[j];
                if (a.Z < Near && b.Z < Near)
                    continue;
                if (a.Z < Near)
                    a = Lerp(a, b, (Near - a.Z) / (b.Z - a.Z));
                else if (b.Z < Near)
                    b = Lerp(b, a, (Near - b.Z) / (a.Z - b.Z));
                if (Project(t, a, focal, cx, cy, w, h) is not { } from || Project(t, b, focal, cx, cy, w, h) is not { } to)
                    continue;
                Line(into, from, to, 4f * scale, Shadow);
                Line(into, from, to, 1.6f * scale, magenta);
            }
        }
    }

    private static double[] Unit(double[] v)
    {
        double n = Math.Sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]);
        return n < 1e-300 ? [0, 0, 0] : [v[0] / n, v[1] / n, v[2] / n];
    }

    /// <summary>The five points of the ground marker on this frame (corner, wall bottom end, wall top end, top above the corner, floor point), as fractions of the picture; null when one is missing.</summary>
    private static (double U, double V)[]? FivePointsNow(TrackingSession s, TrackTarget t)
    {
        int[] roles = [TrackingSession.GroundCentre, TrackingSession.GroundX, TrackingSession.GroundTop, TrackingSession.GroundUp, TrackingSession.GroundZ];
        var seen = new (double U, double V)[5];
        for (int i = 0; i < 5; i++)
        {
            if (s.GroundPoint(roles[i]) is not { } p || PointNow(p, t) is not { } now)
                return null;
            seen[i] = (now.U, now.V);
        }
        return seen;
    }

    private static double[] ComposeRotation(double[] r0, double wx, double wy, double wz)
    {
        double th = Math.Sqrt(wx * wx + wy * wy + wz * wz);
        double[] e = [1, 0, 0, 0, 1, 0, 0, 0, 1];
        if (th > 1e-12)
        {
            double kx = wx / th, ky = wy / th, kz = wz / th, c = Math.Cos(th), sn = Math.Sin(th), k = 1 - c;
            e = [c + kx * kx * k, kx * ky * k - kz * sn, kx * kz * k + ky * sn,
                 ky * kx * k + kz * sn, c + ky * ky * k, ky * kz * k - kx * sn,
                 kz * kx * k - ky * sn, kz * ky * k + kx * sn, c + kz * kz * k];
        }
        var r = new double[9];
        for (int i = 0; i < 3; i++)
        {
            for (int j = 0; j < 3; j++)
                r[i * 3 + j] = e[i * 3] * r0[j] + e[i * 3 + 1] * r0[3 + j] + e[i * 3 + 2] * r0[6 + j];
        }
        return r;
    }

    /// <summary>Where the five corners of the box land (in pixels, minus where the points are) for the parameters p = (rotation x3, translation x3, depth, height). False when a corner is behind the camera.</summary>
    private static bool BoxResiduals(SolvedCam cam, double[] r0, double[] t0, V3d o, V3d xHat, V3d zHat, double w, (double U, double V)[] seen, double depth0, double[] p, double[] res)
    {
        double[] r = ComposeRotation(r0, p[0], p[1], p[2]);
        double tx = t0[0] + p[3], ty = t0[1] + p[4], tz = t0[2] + p[5];
        double depth = p[6], height = p[7];
        V3d up = new(0, height, 0);
        V3d p2 = o + xHat * w;
        V3d[] x = [o, p2, p2 + up, o + up, o + zHat * depth];
        for (int k = 0; k < 5; k++)
        {
            double cx = r[0] * x[k].X + r[1] * x[k].Y + r[2] * x[k].Z + tx;
            double cy = r[3] * x[k].X + r[4] * x[k].Y + r[5] * x[k].Z + ty;
            double cz = r[6] * x[k].X + r[7] * x[k].Y + r[8] * x[k].Z + tz;
            if (cz < 0.05)
                return false;
            res[2 * k] = cam.Focal * cx / cz + cam.Cx - (seen[k].U * cam.Width - 0.5);
            res[2 * k + 1] = cam.Focal * cy / cz + cam.Cy - (seen[k].V * cam.Height - 0.5);
        }
        // a mild pull of the floor depth towards where the ground says point 5 is (it cannot be told from the picture alone when the camera looks along that edge): 20 pixels per metre
        res[10] = (depth - depth0) * 20.0;
        return true;
    }

    /// <summary>Solves A x = b (n x n, Gaussian elimination with pivoting). False when singular.</summary>
    private static bool SolveLinear(double[,] a, double[] b, int n, double[] x)
    {
        for (int c = 0; c < n; c++)
        {
            int piv = c;
            for (int r = c + 1; r < n; r++)
            {
                if (Math.Abs(a[r, c]) > Math.Abs(a[piv, c]))
                    piv = r;
            }
            if (Math.Abs(a[piv, c]) < 1e-18)
                return false;
            if (piv != c)
            {
                for (int k = 0; k < n; k++)
                    (a[c, k], a[piv, k]) = (a[piv, k], a[c, k]);
                (b[c], b[piv]) = (b[piv], b[c]);
            }
            for (int r = c + 1; r < n; r++)
            {
                double f = a[r, c] / a[c, c];
                for (int k = c; k < n; k++)
                    a[r, k] -= f * a[c, k];
                b[r] -= f * b[c];
            }
        }
        for (int r = n - 1; r >= 0; r--)
        {
            double sum = b[r];
            for (int k = r + 1; k < n; k++)
                sum -= a[r, k] * x[k];
            x[r] = sum / a[r, r];
        }
        return true;
    }

    /// <summary>
    /// Fits one rigid box to the five points: corner o on the ground, wall bottom edge along xHat with length w (kept), floor edge along zHat (at a right angle) with a depth that is found, and
    /// ONE height for both upright edges of the wall that is found. The camera of this frame (the solved one is the start) is moved (rotated and shifted, same lens) until the five corners
    /// of the box land as near as possible on the five points (Levenberg-Marquardt on the pixel error). False (the solved camera and box stay) when there is no good fit.
    /// </summary>
    private static bool FitBox(SolvedCam cam, V3d o, V3d xHat, V3d zHat, double w, double depth0, double height0, (double U, double V)[] seen, out SolvedCam fitted, out double depth, out double height)
    {
        fitted = cam;
        depth = depth0;
        height = height0;
        double[] r0 = cam.RotationCopy(), t0 = cam.TranslationCopy();
        var p = new double[8];
        p[6] = depth0;
        p[7] = height0;
        var res = new double[11];
        var res2 = new double[11];
        if (!BoxResiduals(cam, r0, t0, o, xHat, zHat, w, seen, depth0, p, res))
            return false;
        double cost0 = 0;
        foreach (double v in res)
            cost0 += v * v;
        double cost = cost0, lambda = 1e-2;

        for (int it = 0; it < 80; it++)
        {
            var jac = new double[11, 8];
            for (int c = 0; c < 8; c++)
            {
                double eps = c < 3 ? 1e-6 : 1e-5;
                double[] q = (double[])p.Clone();
                q[c] += eps;
                if (!BoxResiduals(cam, r0, t0, o, xHat, zHat, w, seen, depth0, q, res2))
                    return false;
                for (int i = 0; i < 11; i++)
                    jac[i, c] = (res2[i] - res[i]) / eps;
            }
            var jtj = new double[8, 8];
            var g = new double[8];
            for (int a = 0; a < 8; a++)
            {
                for (int b = 0; b < 8; b++)
                {
                    double sum = 0;
                    for (int i = 0; i < 11; i++)
                        sum += jac[i, a] * jac[i, b];
                    jtj[a, b] = sum;
                }
                double gs = 0;
                for (int i = 0; i < 11; i++)
                    gs += jac[i, a] * res[i];
                g[a] = gs;
            }

            bool accepted = false;
            for (int attempt = 0; attempt < 10 && !accepted; attempt++)
            {
                var m = new double[8, 8];
                var rhs = new double[8];
                var delta = new double[8];
                for (int a = 0; a < 8; a++)
                {
                    for (int b = 0; b < 8; b++)
                        m[a, b] = jtj[a, b];
                    m[a, a] += lambda * (jtj[a, a] + 1e-9);
                    rhs[a] = -g[a];
                }
                if (SolveLinear(m, rhs, 8, delta))
                {
                    double[] q = new double[8];
                    for (int a = 0; a < 8; a++)
                        q[a] = p[a] + delta[a];
                    if (BoxResiduals(cam, r0, t0, o, xHat, zHat, w, seen, depth0, q, res2))
                    {
                        double c2 = 0;
                        foreach (double v in res2)
                            c2 += v * v;
                        if (c2 < cost)
                        {
                            double step = 0;
                            for (int a = 0; a < 8; a++)
                                step += delta[a] * delta[a];
                            p = q;
                            Array.Copy(res2, res, 11);
                            bool tiny = cost - c2 < 1e-9 * (1 + cost) || step < 1e-18;
                            cost = c2;
                            lambda = Math.Max(lambda * 0.3, 1e-9);
                            accepted = true;
                            if (tiny)
                                it = 1000;
                            continue;
                        }
                    }
                }
                lambda = Math.Min(lambda * 10, 1e9);
            }
            if (!accepted)
                break;
        }

        double turn = Math.Sqrt(p[0] * p[0] + p[1] * p[1] + p[2] * p[2]);
        if (!double.IsFinite(cost) || cost > cost0 || turn > 0.6 || p[6] < 0.05 || p[7] < 0.05 || p[6] > 4 * depth0 + 1 || p[7] > 4 * height0 + 1)
            return false;
        double[] rNew = ComposeRotation(r0, p[0], p[1], p[2]);
        double[] tNew = [t0[0] + p[3], t0[1] + p[4], t0[2] + p[5]];
        fitted = cam.WithPose(rNew, tNew);
        depth = p[6];
        height = p[7];
        return true;
    }

    private static (double X, double Y, double Z) Lerp((double X, double Y, double Z) a, (double X, double Y, double Z) b, double k)
        => (a.X + (b.X - a.X) * k, a.Y + (b.Y - a.Y) * k, a.Z + (b.Z - a.Z) * k);

    private static Vector2? Project(TrackTarget t, (double X, double Y, double Z) p, double focal, double cx, double cy, double w, double h)
    {
        double u = (focal * p.X / p.Z + cx + 0.5) / w;
        double v = (focal * p.Y / p.Z + cy + 0.5) / h;
        if (!double.IsFinite(u) || !double.IsFinite(v) || Math.Abs(u) > 1e4 || Math.Abs(v) > 1e4)
            return null;
        return t.Window((float)u, (float)v);
    }

    /// <summary>A box on the ground, big enough to hold every solved camera of the shot (used when the marker cannot be read).</summary>
    private static bool EnclosingBox(CameraPath path, out V3d lo, out V3d hi)
    {
        lo = hi = default;
        double minX = double.MaxValue, maxX = double.MinValue, minZ = double.MaxValue, maxZ = double.MinValue, maxY = 0;
        int solved = 0;
        for (int f = 0; f < path.FrameCount; f++)
        {
            if (!path.IsSolved(f) || SolvedCam.Of(path, f) is not { } c)
                continue;
            V3d p = c.Centre;
            if (!double.IsFinite(p.X) || !double.IsFinite(p.Y) || !double.IsFinite(p.Z))
                continue;
            minX = Math.Min(minX, p.X); maxX = Math.Max(maxX, p.X);
            minZ = Math.Min(minZ, p.Z); maxZ = Math.Max(maxZ, p.Z);
            maxY = Math.Max(maxY, p.Y);
            solved++;
        }
        if (solved == 0)
            return false;
        double margin = Math.Max(3.0, 0.5 * Math.Max(maxX - minX, maxZ - minZ));
        lo = new V3d(minX - margin, 0, minZ - margin);
        hi = new V3d(maxX + margin, Math.Max(3.0, 2.0 * maxY), maxZ + margin);
        return true;
    }

    private static readonly Vector4 IdleColor = new(0.92f, 0.94f, 1.0f, 0.85f);

    /// <summary>A marker that is selected but is not the active one.</summary>
    private static readonly Vector4 SelectedColor = new(1.0f, 0.62f, 0.08f, 0.95f);

    /// <summary>The rubber band: a pale fill and a thin outline.</summary>
    private static void AppendMarquee(List<OverlayQuad> into, Vector4 band, float scale)
    {
        float x0 = Math.Min(band.X, band.Z), x1 = Math.Max(band.X, band.Z);
        float y0 = Math.Min(band.Y, band.W), y1 = Math.Max(band.Y, band.W);
        into.Add(new OverlayQuad(new Vector2(x0, y0), new Vector2(x1, y0), new Vector2(x1, y1), new Vector2(x0, y1), Orange.X, Orange.Y, Orange.Z, 0.14f));
        Vector2[] corners = [new(x0, y0), new(x1, y0), new(x1, y1), new(x0, y1)];
        for (int i = 0; i < 4; i++)
        {
            Line(into, corners[i], corners[(i + 1) % 4], 3.2f * scale, Shadow);
            Line(into, corners[i], corners[(i + 1) % 4], 1.4f * scale, Orange);
        }
    }

    /// <summary>
    /// The markers of the picture <paramref name="target"/> that have a point inside the rubber band (x0, y0, x1, y1 in window pixels) at this frame.
    /// Only the markers that are drawn count: with "show all" off, only the selected ones.
    /// </summary>
    public static List<TrackPoint> MarkersInBand(TrackTarget target, TrackingSession s, Vector4 band)
    {
        float x0 = Math.Min(band.X, band.Z), x1 = Math.Max(band.X, band.Z);
        float y0 = Math.Min(band.Y, band.W), y1 = Math.Max(band.Y, band.W);
        var inside = new List<TrackPoint>();
        foreach (TrackPoint marker in s.Points)
        {
            if (marker.Owner != null || marker.Source.Id != target.Clip.Id)
                continue;
            if (!s.ShowAllMarkers && !s.IsSelected(marker))
                continue;
            foreach (TrackPoint pt in marker.Partner != null ? new[] { marker, marker.Partner } : new[] { marker })
            {
                if (PointNow(pt, target) is { } now && target.Window(now.U, now.V) is { } c && c.X >= x0 && c.X <= x1 && c.Y >= y0 && c.Y <= y1)
                {
                    inside.Add(marker);
                    break;
                }
            }
        }
        return inside;
    }

    /// <summary>A marker that is not the active one: small crosses and their boxes, white (or orange when it is selected), joined by a thin line for two points.</summary>
    private static void AppendIdleMarker(List<OverlayQuad> into, TrackTarget t, TrackPoint pt, float scale, Vector4 color)
    {
        Vector2? firstCentre = null, secondCentre = null;
        if (PointNow(pt, t) is { } a)
            firstCentre = AppendIdleCross(into, t, pt, a.U, a.V, scale, color);
        if (pt.Partner is { } other && PointNow(other, t) is { } b)
            secondCentre = AppendIdleCross(into, t, other, b.U, b.V, scale, color);

        if (firstCentre is { } c1 && secondCentre is { } c2)
        {
            Vector4 faint = new(color.X, color.Y, color.Z, 0.55f);
            Vector2 d = c2 - c1;
            float len = d.Length();
            float trim = 10.5f * scale;
            if (len > trim * 2f + 2f * scale)
            {
                Vector2 dir = d / len;
                Line(into, c1 + dir * trim, c2 - dir * trim, 3f * scale, Shadow);
                Line(into, c1 + dir * trim, c2 - dir * trim, 1.2f * scale, faint);
            }
            Diamond(into, (c1 + c2) * 0.5f, 3.5f * scale, color);
        }
    }

    /// <summary>The cross and the box of a point of an idle marker. Returns its centre in the window, or null when it cannot be drawn.</summary>
    private static Vector2? AppendIdleCross(List<OverlayQuad> into, TrackTarget t, TrackPoint pt, float u, float v, float scale, Vector4 color)
    {
        if (t.Window(u, v) is not { } c)
            return null;
        float arm = 8f * scale, gap = 2.5f * scale;
        foreach (Vector2 dir in new[] { new Vector2(1, 0), new Vector2(-1, 0), new Vector2(0, 1), new Vector2(0, -1) })
        {
            Line(into, c + dir * gap, c + dir * arm, 3.5f * scale, Shadow);
            Line(into, c + dir * gap, c + dir * arm, 1.6f * scale, color);
        }
        (float srcW, float srcH) = (t.SourceWidth, t.SourceHeight);
        float du = pt.Patch / 2f / srcW, dv = pt.Patch / 2f / srcH;
        if (t.Window(u - du, v - dv) is not { } a || t.Window(u + du, v - dv) is not { } b || t.Window(u + du, v + dv) is not { } d || t.Window(u - du, v + dv) is not { } e)
            return c;
        Vector2[] ring = [a, b, d, e];
        Vector4 faint = new(color.X, color.Y, color.Z, 0.45f);
        for (int i = 0; i < 4; i++)
            Line(into, ring[i], ring[(i + 1) % 4], 1.2f * scale, faint);
        return c;
    }

    /// <summary>
    /// The marker (other than the active one) whose cross is under the mouse on this frame, or null. <c>Anchor</c> says which of its points (0 or 1); <c>Center</c> is true when it is the
    /// diamond between two points (the whole marker is meant).
    /// </summary>
    public static (TrackPoint Marker, int Anchor, bool Center, TrackTarget Target)? HitPoint(IReadOnlyList<TrackTarget> targets, TrackingSession s, float x, float y, float scale)
    {
        if (scale <= 0f)
            scale = 1f;
        Vector2 mouse = new(x, y);
        TrackPoint? best = null;
        TrackTarget? bestTarget = null;
        int bestAnchor = 0;
        bool bestCenter = false;
        float bestDistance = 14f * scale;
        foreach (TrackPoint pt in s.Points)
        {
            TrackPoint owner = pt.Owner ?? pt;
            if (ReferenceEquals(owner, s.Active))
                continue;
            if (!s.ShowAllMarkers && !s.IsSelected(owner))
                continue; // not drawn, so not clickable
            foreach (TrackTarget t in targets)
            {
                if (t.Clip.Id != pt.Source.Id || PointNow(pt, t) is not { } now || t.Window(now.U, now.V) is not { } c)
                    continue;
                float d = Vector2.Distance(c, mouse);
                if (d <= bestDistance)
                {
                    best = owner;
                    bestTarget = t;
                    bestAnchor = pt.Owner != null ? 1 : 0;
                    bestCenter = false;
                    bestDistance = d;
                }

                // the diamond between the two points of an idle marker (checked from the first point only)
                if (pt.Owner == null && pt.Partner is { } other && PointNow(other, t) is { } otherNow && t.Window(otherNow.U, otherNow.V) is { } c2)
                {
                    float dm = Vector2.Distance((c + c2) * 0.5f, mouse);
                    if (dm <= Math.Min(bestDistance, 10f * scale))
                    {
                        best = owner;
                        bestTarget = t;
                        bestAnchor = 0;
                        bestCenter = true;
                        bestDistance = dm;
                    }
                }
            }
        }
        return best != null && bestTarget != null ? (best, bestAnchor, bestCenter, bestTarget) : null;
    }

    /// <summary>Frames of the bright part of the path on each side of the playhead.</summary>
    private const int NearFrames = 30;

    /// <summary>
    /// The renderer keeps only the first 256 quads of the overlay, so the whole path (hundreds of frames) is thinned out to about this many segments.
    /// </summary>
    private const int FarSegments = 70;

    private const int MaxLostDots = 12;

    // a two point marker draws two paths: each gets less, so both fit in the quads the renderer keeps
    private const int PairNearFrames = 12;
    private const int PairFarSegments = 24;
    private const int PairMaxLostDots = 4;

    /// <summary>
    /// The whole path of a tracked point, from its first to its last frame: a thin line the whole way (behind the playhead, and ahead of it in a paler colour),
    /// a bold line with a dot every few frames close to the playhead, and a red dot where the tracker lost the point. A lost stretch is left out of the line.
    /// </summary>
    private static void AppendTrail(List<OverlayQuad> into, TrackTarget t, PointTrack? track, float scale, TrailColors colors, int farSegments, int nearFrames, int maxLostDots)
    {
        if (track is null)
            return;

        int count = track.FrameCount;
        var points = new Vector2?[count];
        int good = 0;
        for (int f = 0; f < count; f++)
        {
            if (track.State[f] == SampleState.None)
                continue;
            points[f] = t.Window((track.X[f] + 0.5f) / track.SourceWidth, (track.Y[f] + 0.5f) / track.SourceHeight);
            if (track.State[f] == SampleState.Good && points[f] != null)
                good++;
        }
        if (good == 0)
            return;

        // ---- the whole path, thinned out
        int step = Math.Max(1, (int)Math.Ceiling(good / (double)farSegments));
        Vector2? previous = null;
        int sinceDraw = 0;
        for (int f = 0; f < count; f++)
        {
            if (track.State[f] != SampleState.Good || points[f] is not { } p)
            {
                // a stretch that was lost: the line is cut here
                previous = null;
                sinceDraw = 0;
                continue;
            }

            if (previous == null)
            {
                previous = p;
                sinceDraw = 0;
                continue;
            }

            sinceDraw++;
            bool lastOfRun = f + 1 >= count || track.State[f + 1] != SampleState.Good;
            if (sinceDraw >= step || lastOfRun)
            {
                Vector4 color = f <= t.LocalFrame ? colors.FarPast : colors.FarFuture;
                Line(into, previous.Value, p, 2.2f * scale, color);
                previous = p;
                sinceDraw = 0;
            }
        }

        // ---- the part around the playhead: bold, with a dot every few frames
        int first = Math.Max(0, t.LocalFrame - nearFrames);
        int last = Math.Min(count - 1, t.LocalFrame + nearFrames);
        Vector2? near = null;
        for (int f = first; f <= last; f++)
        {
            if (track.State[f] != SampleState.Good || points[f] is not { } p)
            {
                near = null;
                continue;
            }

            if (near is { } q && (f - first) % 2 == 0)
            {
                Vector4 color = f <= t.LocalFrame ? colors.NearPast : colors.NearFuture;
                Line(into, q, p, 3.5f * scale, Shadow);
                Line(into, q, p, 1.8f * scale, color);
                near = p;
            }
            else if (near == null)
            {
                near = p;
            }

            if (f % 5 == 0)
            {
                Vector4 color = f <= t.LocalFrame ? colors.DotPast : colors.DotFuture;
                Square(into, p, 2.8f * scale, Shadow);
                Square(into, p, 1.8f * scale, color);
            }
        }

        // ---- where the point was lost
        int lostShown = 0;
        int lostTotal = 0;
        for (int f = 0; f < count; f++)
        {
            if (track.State[f] == SampleState.Lost)
                lostTotal++;
        }
        int lostStep = Math.Max(1, lostTotal / maxLostDots);
        int lostIndex = 0;
        for (int f = 0; f < count && lostShown < maxLostDots; f++)
        {
            if (track.State[f] != SampleState.Lost || points[f] is not { } p)
                continue;
            if (lostIndex++ % lostStep != 0)
                continue;
            Square(into, p, 3.2f * scale, Shadow);
            Square(into, p, 2.2f * scale, LostColor);
            lostShown++;
        }
    }

    /// <summary>The line between the two points of the active marker, with the diamond in its middle (the handle that moves both).</summary>
    private static void AppendLink(List<OverlayQuad> into, TrackTarget t, (float U, float V, bool Lost) a, (float U, float V, bool Lost) b, float scale, int hotHandle)
    {
        if (t.Window(a.U, a.V) is not { } c1 || t.Window(b.U, b.V) is not { } c2)
            return;
        bool hot = hotHandle is HandleCenter or HandleLine;
        Vector4 color = hot ? White : LinkColor;

        Vector2 d = c2 - c1;
        float len = d.Length();
        float trim = 11f * scale + 5f * scale; // the crosses stay clear of the line
        if (len > trim * 2f + 4f * scale)
        {
            Vector2 dir = d / len;
            Line(into, c1 + dir * trim, c2 - dir * trim, 4f * scale, Shadow);
            Line(into, c1 + dir * trim, c2 - dir * trim, hot ? 2.4f * scale : 1.8f * scale, color);
        }

        Vector2 mid = (c1 + c2) * 0.5f;
        float r = (hotHandle == HandleCenter ? 6.5f : 5f) * scale;
        Diamond(into, mid, r + 1.5f * scale, Shadow);
        Diamond(into, mid, r, color);
    }

    /// <summary>
    /// A crosshair on one point and the box of the patch the tracker holds on to (it is warped with the picture, so it stays on what it learned). On the picked frame the box also gets its grips.
    /// In a 2-point marker both points look the same; only the one that is being edited is drawn full strength, the other a little paler.
    /// </summary>
    private static void AppendMarker(List<OverlayQuad> into, TrackTarget t, TrackingSession s, TrackPoint point, int anchor, float u, float v, bool lost, float scale, int hotHandle, bool current)
    {
        if (t.Window(u, v) is not { } c)
            return;

        bool editable = IsEditable(t, s);
        Vector4 color = lost ? LostColor : (GroundTint(point) ?? Orange);
        if (!current)
            color = new Vector4(color.X, color.Y, color.Z, color.W * 0.8f);
        float arm = 11f * scale, gap = 3.5f * scale;
        foreach (Vector2 dir in new[] { new Vector2(1, 0), new Vector2(-1, 0), new Vector2(0, 1), new Vector2(0, -1) })
        {
            Line(into, c + dir * gap, c + dir * arm, 4f * scale, Shadow);
            Line(into, c + dir * gap, c + dir * arm, 2f * scale, color);
        }

        if (!PatchPoints(t, s, u, v, point.Patch, out Vector2[] pts))
            return;

        // which grip of THIS point is hot (the composite handle carries the point it belongs to)
        int hotHere = !IsMarkerHandle(hotHandle) && AnchorOf(hotHandle) == anchor ? PartOf(hotHandle) : HandleNone;

        // the soft fill while the mouse is over the box: a hint that it can be dragged
        if (editable && hotHere == HandleBody)
            into.Add(new OverlayQuad(pts[HandleTopLeft], pts[HandleTopRight], pts[HandleBottomRight], pts[HandleBottomLeft], color.X, color.Y, color.Z, 0.16f));

        Vector4 faint = new(color.X, color.Y, color.Z, current ? 0.8f : 0.55f);
        Vector2[] ring = [pts[HandleTopLeft], pts[HandleTopRight], pts[HandleBottomRight], pts[HandleBottomLeft]];
        for (int i = 0; i < 4; i++)
        {
            Line(into, ring[i], ring[(i + 1) % 4], 3.5f * scale, Shadow);
            Line(into, ring[i], ring[(i + 1) % 4], 1.6f * scale, faint);
        }

        if (!editable)
            return;

        // the grips: the four corners, and the middle of each side when the box is big enough on screen
        float boxSide = Vector2.Distance(ring[0], ring[1]);
        bool sides = boxSide >= SideGripMinSize * scale;
        float gripSize = Math.Clamp(boxSide * 0.12f, 2f * scale, 4f * scale); // small boxes get small grips: they would pile up otherwise
        for (int h = HandleTopLeft; h <= HandleLeft; h++)
        {
            bool corner = h is HandleTopLeft or HandleTopRight or HandleBottomRight or HandleBottomLeft;
            if (!corner && !sides)
                continue;
            bool hot = h == hotHere;
            float half = hot ? gripSize * 1.4f : gripSize;
            Square(into, pts[h], half + 1.2f * scale, Shadow);
            Square(into, pts[h], half, hot ? White : color);
        }
    }

    private static void Square(List<OverlayQuad> into, Vector2 c, float half, Vector4 color)
        => into.Add(new OverlayQuad(c + new Vector2(-half, -half), c + new Vector2(half, -half), c + new Vector2(half, half), c + new Vector2(-half, half), color.X, color.Y, color.Z, color.W));

    private static void Diamond(List<OverlayQuad> into, Vector2 c, float r, Vector4 color)
        => into.Add(new OverlayQuad(c + new Vector2(0f, -r), c + new Vector2(r, 0f), c + new Vector2(0f, r), c + new Vector2(-r, 0f), color.X, color.Y, color.Z, color.W));

    // ---- grips: finding and dragging ------------------------------------------------------------------------------------------------

    public const int HandleNone = -1;
    public const int HandleBody = 0;
    public const int HandleTopLeft = 1;
    public const int HandleTop = 2;
    public const int HandleTopRight = 3;
    public const int HandleRight = 4;
    public const int HandleBottomRight = 5;
    public const int HandleBottom = 6;
    public const int HandleBottomLeft = 7;
    public const int HandleLeft = 8;

    /// <summary>Added to a box handle (0..8) that belongs to the SECOND point of a marker.</summary>
    public const int SecondOffset = 16;

    /// <summary>The diamond between the two points: moves both.</summary>
    public const int HandleCenter = 32;

    /// <summary>The line between the two points: moves both.</summary>
    public const int HandleLine = 33;

    /// <summary>The handle of a part of the box (0..8) of a point of the marker (0 = first, 1 = second).</summary>
    public static int Handle(int part, int anchor) => anchor == 1 ? part + SecondOffset : part;

    /// <summary>The part of the box (0..8) a handle stands for.</summary>
    public static int PartOf(int handle) => handle is >= SecondOffset and < HandleCenter ? handle - SecondOffset : handle;

    /// <summary>Which point of the marker a box handle belongs to (0 = first, 1 = second). 0 for the handles of the whole marker.</summary>
    public static int AnchorOf(int handle) => handle is >= SecondOffset and < HandleCenter ? 1 : 0;

    /// <summary>The handle is the diamond or the line: it belongs to the whole marker, not to one point.</summary>
    public static bool IsMarkerHandle(int handle) => handle is HandleCenter or HandleLine;

    /// <summary>The box is smaller than this on screen (pixels at scale 1): only the corners get a grip, so they do not pile up.</summary>
    private const float SideGripMinSize = 34f;

    /// <summary>
    /// The point and its box can be edited on any frame of the active marker's clip (or matching same-video clip). Moving a tracked marker rebases it to the current frame so it can be re-tracked.
    /// </summary>
    public static bool IsEditable(TrackTarget t, TrackingSession s)
        => s.HasPick && !s.IsRunning && s.Active is { } active && MatchesTarget(t, active);

    /// <summary>Size of the picture the point is measured on (the real picture; a proxy's size when that is not known).</summary>
    private static (float W, float H) PictureSize(TrackTarget t, TrackingSession s)
    {
        (int w, int h) = s.SourceSize;
        return w > 0 && h > 0 ? (w, h) : (t.SourceWidth, t.SourceHeight);
    }

    /// <summary>The nine window points of the box (side <paramref name="patch"/> pixels) around (u, v): [0] the centre, [1..8] the corners and sides in the order of the Handle constants.</summary>
    private static bool PatchPoints(TrackTarget t, TrackingSession s, float u, float v, int patch, out Vector2[] pts)
    {
        pts = new Vector2[9];
        (float srcW, float srcH) = PictureSize(t, s);
        float half = patch / 2f;
        float du = half / srcW, dv = half / srcH;
        (float DU, float DV)[] at =
        [
            (0, 0), (-du, -dv), (0, -dv), (du, -dv), (du, 0), (du, dv), (0, dv), (-du, dv), (-du, 0),
        ];
        for (int i = 0; i < at.Length; i++)
        {
            if (t.Window(u + at[i].DU, v + at[i].DV) is not { } p)
                return false;
            pts[i] = p;
        }
        return true;
    }

    /// <summary>The corner / side grip of a box under the mouse (one of the Handle constants), or HandleNone.</summary>
    private static int GripAt(Vector2[] pts, Vector2 mouse, float scale)
    {
        float side = Vector2.Distance(pts[HandleTopLeft], pts[HandleTopRight]);
        float reach = Math.Clamp(side * 0.28f, 4f * scale, 9f * scale);
        bool sides = side >= SideGripMinSize * scale;

        int best = HandleNone;
        float bestDistance = reach;
        for (int h = HandleTopLeft; h <= HandleLeft; h++)
        {
            bool corner = h is HandleTopLeft or HandleTopRight or HandleBottomRight or HandleBottomLeft;
            if (!corner && !sides)
                continue;
            float d = Vector2.Distance(pts[h], mouse);
            if (d <= bestDistance)
            {
                best = h;
                bestDistance = d;
            }
        }
        return best;
    }

    /// <summary>The mouse is inside the box of the point (or on a small disc around the point, so even a tiny box can be grabbed).</summary>
    private static bool BodyAt(TrackTarget t, TrackingSession s, TrackPoint p, float u, float v, Vector2[] pts, float x, float y, float scale)
    {
        (float w, float h) = PictureSize(t, s);
        bool inside = t.Uv(x, y) is { } uv && MathF.Abs(uv.X - u) <= (p.Patch / 2f) / w && MathF.Abs(uv.Y - v) <= (p.Patch / 2f) / h;
        return inside || Vector2.Distance(pts[0], new Vector2(x, y)) <= 12f * scale;
    }

    private static float DistanceToSegment(Vector2 p, Vector2 a, Vector2 b)
    {
        Vector2 ab = b - a;
        float lenSq = ab.LengthSquared();
        if (lenSq < 0.0001f)
            return Vector2.Distance(p, a);
        float k = Math.Clamp(Vector2.Dot(p - a, ab) / lenSq, 0f, 1f);
        return Vector2.Distance(p, a + ab * k);
    }

    /// <summary>
    /// The grip under a window pixel, or null: a corner / side grip first (the point that is being edited on top), then a box itself (and a small disc around the point), then the diamond
    /// and the line between two points. The handle says which point it belongs to (see <see cref="AnchorOf"/>).
    /// </summary>
    public static (TrackTarget Target, int Handle)? HitTest(IReadOnlyList<TrackTarget> targets, TrackingSession s, float x, float y, float scale)
    {
        if (scale <= 0f)
            scale = 1f;
        Vector2 mouse = new(x, y);
        for (int i = targets.Count - 1; i >= 0; i--)
        {
            TrackTarget t = targets[i];
            if (!IsEditable(t, s))
                continue;

            TrackPoint? first = s.Active, second = s.Partner;
            var nowFirst = first != null ? PointNow(first, t) : null;
            var nowSecond = second != null ? PointNow(second, t) : null;
            Vector2[]? boxFirst = null, boxSecond = null;
            if (first != null && nowFirst is { } f1 && PatchPoints(t, s, f1.U, f1.V, first.Patch, out Vector2[] a))
                boxFirst = a;
            if (second != null && nowSecond is { } f2 && PatchPoints(t, s, f2.U, f2.V, second.Patch, out Vector2[] b))
                boxSecond = b;
            if (boxFirst == null && boxSecond == null)
                continue;

            bool secondOnTop = s.Anchor == 1;

            for (int k = 0; k < 2; k++)
            {
                int anchor = secondOnTop ? 1 - k : k;
                if ((anchor == 0 ? boxFirst : boxSecond) is not { } box)
                    continue;
                int grip = GripAt(box, mouse, scale);
                if (grip != HandleNone)
                    return (t, Handle(grip, anchor));
            }

            // Crosshair centers take priority over overlapping patch box bodies so grabbing a point always hits the closer crosshair
            float bestCrossDist = 14f * scale;
            int bestCrossAnchor = -1;
            for (int anchor = 0; anchor < 2; anchor++)
            {
                if ((anchor == 0 ? boxFirst : boxSecond) is not { } box)
                    continue;
                float d = Vector2.Distance(box[0], mouse);
                if (d < bestCrossDist || (d == bestCrossDist && anchor == (secondOnTop ? 1 : 0)))
                {
                    bestCrossDist = d;
                    bestCrossAnchor = anchor;
                }
            }
            if (bestCrossAnchor >= 0)
                return (t, Handle(HandleBody, bestCrossAnchor));

            for (int k = 0; k < 2; k++)
            {
                int anchor = secondOnTop ? 1 - k : k;
                TrackPoint? point = anchor == 0 ? first : second;
                var now = anchor == 0 ? nowFirst : nowSecond;
                if (point == null || now is not { } n || (anchor == 0 ? boxFirst : boxSecond) is not { } box)
                    continue;
                if (BodyAt(t, s, point, n.U, n.V, box, x, y, scale))
                    return (t, Handle(HandleBody, anchor));
            }

            if (boxFirst != null && boxSecond != null)
            {
                Vector2 c1 = boxFirst[0], c2 = boxSecond[0];
                if (Vector2.Distance((c1 + c2) * 0.5f, mouse) <= 9f * scale)
                    return (t, HandleCenter);
                if (DistanceToSegment(mouse, c1, c2) <= 6f * scale)
                    return (t, HandleLine);
            }
        }
        return null;
    }

    public static ViewerCursor CursorFor(int handle) => PartOf(handle) switch
    {
        HandleBody or HandleCenter or HandleLine => ViewerCursor.Move,
        HandleTopLeft or HandleBottomRight => ViewerCursor.SizeNwSe,
        HandleTopRight or HandleBottomLeft => ViewerCursor.SizeNeSw,
        HandleTop or HandleBottom => ViewerCursor.SizeNs,
        HandleLeft or HandleRight => ViewerCursor.SizeWe,
        _ => ViewerCursor.Arrow,
    };

    /// <summary>A grip that is held: where the points and the boxes were (Esc puts them back) and where on the handle the mouse took hold (nothing jumps).</summary>
    internal sealed class Drag
    {
        public Drag(TrackTarget target, int handle, float startX, float startY, TrackingSession s)
        {
            Target = target;
            Handle = handle;
            StartX = startX;
            StartY = startY;
            Anchor = AnchorOf(handle);

            TrackPoint? first = s.Active, second = s.Partner;
            float u1 = 0f, v1 = 0f, u2 = 0f, v2 = 0f;
            if (first != null)
            {
                var n1 = PointNow(first, target);
                Orig1U = u1 = n1?.U ?? first.U;
                Orig1V = v1 = n1?.V ?? first.V;
                Orig1Patch = first.Patch;
            }
            if (second != null)
            {
                var n2 = PointNow(second, target);
                HasSecond = true;
                Orig2U = u2 = n2?.U ?? second.U;
                Orig2V = v2 = n2?.V ?? second.V;
                Orig2Patch = second.Patch;
            }

            if (target.Uv(startX, startY) is { } uv)
            {
                if ((handle == HandleCenter || handle == HandleLine) && first != null && second != null)
                {
                    // the whole marker: the middle of the points follows the mouse
                    OffsetU = uv.X - (u1 + u2) / 2f;
                    OffsetV = uv.Y - (v1 + v2) / 2f;
                }
                else if (PartOf(handle) == HandleBody && (Anchor == 1 ? second : first) != null)
                {
                    OffsetU = uv.X - (Anchor == 1 ? u2 : u1);
                    OffsetV = uv.Y - (Anchor == 1 ? v2 : v1);
                }
            }
        }

        public TrackTarget Target { get; private set; }

        /// <summary>The handle that is held (see <see cref="TrackTool.Handle"/>).</summary>
        public int Handle { get; }

        /// <summary>The point of the marker the handle belongs to (0 = first, 1 = second).</summary>
        public int Anchor { get; }

        public float StartX { get; }
        public float StartY { get; }
        public bool HasSecond { get; }
        public float Orig1U { get; }
        public float Orig1V { get; }
        public int Orig1Patch { get; }
        public float Orig2U { get; }
        public float Orig2V { get; }
        public int Orig2Patch { get; }
        public float OffsetU { get; }
        public float OffsetV { get; }
        public bool Moved { get; set; }

        /// <summary>The same grip on a freshly built mapping of the picture.</summary>
        public Drag WithTarget(TrackTarget target)
        {
            Target = target;
            return this;
        }
    }

    /// <summary>
    /// The mouse is at (x, y): a point follows it, a corner / side grip sets the size of the box (always a size the tracker accepts: a multiple of 4, 16..64), the diamond or the line moves
    /// both points. <paramref name="alt"/> on a point of a two point marker swings both points about their middle (rotation and scale); with <paramref name="shift"/> as well, the distance
    /// stays the same (rotation only).
    /// </summary>
    public static void ApplyDrag(Drag drag, TrackingSession s, float x, float y, bool alt = false, bool shift = false)
    {
        if (drag.Target.Uv(x, y) is not { } uv)
            return;

        if (IsMarkerHandle(drag.Handle))
        {
            s.MoveMarker(uv.X - drag.OffsetU, uv.Y - drag.OffsetV, commit: false);
            return;
        }

        s.SetAnchor(drag.Anchor);
        int part = PartOf(drag.Handle);
        if (part == HandleBody)
        {
            float u = uv.X - drag.OffsetU, v = uv.Y - drag.OffsetV;
            if (alt && drag.HasSecond)
                Swing(drag, s, u, v, shift);
            else
                s.MovePick(u, v, commit: false);
            return;
        }

        (float srcW, float srcH) = PictureSize(drag.Target, s);
        float baseU = drag.Anchor == 1 ? drag.Orig2U : drag.Orig1U;
        float baseV = drag.Anchor == 1 ? drag.Orig2V : drag.Orig1V;
        float dx = MathF.Abs(uv.X - baseU) * srcW;
        float dy = MathF.Abs(uv.Y - baseV) * srcH;
        float reach = part switch
        {
            HandleLeft or HandleRight => dx,
            HandleTop or HandleBottom => dy,
            _ => MathF.Max(dx, dy),
        };
        s.SetPatchSize(reach * 2f, commit: false);
    }

    /// <summary>The dragged point goes to (u, v); the other one goes to the opposite side of the middle the marker had when the drag began. All in picture pixels, so the angle is the real one.</summary>
    private static void Swing(Drag drag, TrackingSession s, float u, float v, bool keepLength)
    {
        (float w, float h) = PictureSize(drag.Target, s);
        float cx = (drag.Orig1U + drag.Orig2U) / 2f * w, cy = (drag.Orig1V + drag.Orig2V) / 2f * h;
        float px = Math.Clamp(u, 0f, 1f) * w - cx, py = Math.Clamp(v, 0f, 1f) * h - cy;
        if (keepLength)
        {
            float ox = (drag.Anchor == 0 ? drag.Orig1U : drag.Orig2U) * w - cx;
            float oy = (drag.Anchor == 0 ? drag.Orig1V : drag.Orig2V) * h - cy;
            float half = MathF.Sqrt(ox * ox + oy * oy);
            float len = MathF.Sqrt(px * px + py * py);
            if (len < 0.001f)
                return;
            px *= half / len;
            py *= half / len;
        }

        float du = (cx + px) / w, dv = (cy + py) / h; // the dragged point
        float ou = (cx - px) / w, ov = (cy - py) / h; // the other one
        if (du < 0f || du > 1f || dv < 0f || dv > 1f || ou < 0f || ou > 1f || ov < 0f || ov > 1f)
            return; // one of them would leave the picture
        if (drag.Anchor == 0)
            s.MoveAnchors(du, dv, ou, ov, commit: false);
        else
            s.MoveAnchors(ou, ov, du, dv, commit: false);
    }

    /// <summary>Esc: the points and the boxes go back to what they were when the grip was taken.</summary>
    public static void RestoreDrag(Drag drag, TrackingSession s)
    {
        if (drag.HasSecond)
        {
            s.MoveAnchors(drag.Orig1U, drag.Orig1V, drag.Orig2U, drag.Orig2V, commit: false);
        }
        else
        {
            s.SetAnchor(0);
            s.MovePick(drag.Orig1U, drag.Orig1V, commit: false);
        }
        s.SetPatchSizes(drag.Orig1Patch, drag.Orig2Patch, commit: false);
    }

    private static void Line(List<OverlayQuad> into, Vector2 a, Vector2 b, float thickness, Vector4 color)
    {
        Vector2 d = b - a;
        float len = d.Length();
        if (len < 0.01f)
            return;
        Vector2 ext = d / len * (thickness * 0.5f);
        Vector2 n = new Vector2(-d.Y, d.X) / len * (thickness * 0.5f);
        Vector2 a2 = a - ext, b2 = b + ext;
        into.Add(new OverlayQuad(a2 + n, b2 + n, b2 - n, a2 - n, color.X, color.Y, color.Z, color.W));
    }
}
