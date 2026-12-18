namespace SparkyEdit.Paths;

using System;
using System.Collections.Generic;
using System.Numerics;

/// <summary>
/// Measures and walks a <see cref="MotionPath"/> by DISTANCE. A path is stored in Position units (percent of the canvas), which are not the same size on X and Y
/// and not the same as Z, so lengths are measured in WORLD units (the <c>world*</c> arguments): then "half way along" is half way as the eye sees it, and constant
/// speed is constant on screen. Pure maths: no clips, no UI, no GPU.
/// </summary>
public sealed class PathSampler
{
    private const int StepsPerSegment = 48;

    private readonly MotionPath _path;
    private readonly float _kx, _ky, _kz;   // Position units -> world units per axis
    private readonly Vector3[] _points;      // flattened curve, in Position units
    private readonly double[] _distance;     // cumulative world length at each point

    /// <summary>The whole path's length in world units.</summary>
    public double Length { get; }

    public MotionPath Path => _path;

    /// <param name="path">The path (needs at least two knots).</param>
    /// <param name="canvasWorldW">Canvas width in world units (ScenePolicy.CanvasWorldHeight * aspect).</param>
    /// <param name="canvasWorldH">Canvas height in world units (ScenePolicy.CanvasWorldHeight).</param>
    public PathSampler(MotionPath path, double canvasWorldW, double canvasWorldH)
    {
        _path = path;
        _kx = (float)(canvasWorldW / 100.0);
        _ky = (float)(canvasWorldH / 100.0);
        _kz = (float)SparkyEdit.PlaybackPipeline.SceneComposition.ScenePolicy.PositionZWorldPerUnit;

        int segments = path.SegmentCount;
        if (segments == 0)
        {
            _points = path.Knots.Count == 1 ? [path.Knots[0].Position] : [];
            _distance = _points.Length == 1 ? [0.0] : [];
            Length = 0.0;
            return;
        }

        var points = new List<Vector3>(segments * StepsPerSegment + 1);
        var dist = new List<double>(points.Capacity);
        Vector3 last = path.Knots[0].Position;
        points.Add(last);
        dist.Add(0.0);
        double total = 0.0;
        for (int s = 0; s < segments; s++)
        {
            (Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3) = path.Segment(s);
            for (int i = 1; i <= StepsPerSegment; i++)
            {
                Vector3 p = Bezier(p0, p1, p2, p3, i / (float)StepsPerSegment);
                total += WorldDistance(last, p);
                points.Add(p);
                dist.Add(total);
                last = p;
            }
        }
        _points = [.. points];
        _distance = [.. dist];
        Length = total;
    }

    public static Vector3 Bezier(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, float t)
    {
        float u = 1f - t;
        return (u * u * u * p0) + (3f * u * u * t * p1) + (3f * u * t * t * p2) + (t * t * t * p3);
    }

    private double WorldDistance(Vector3 a, Vector3 b)
    {
        double dx = (b.X - a.X) * _kx, dy = (b.Y - a.Y) * _ky, dz = (b.Z - a.Z) * _kz;
        return Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
    }

    /// <summary>The point <paramref name="distance"/> world units along the path (clamped to the ends), in Position units.</summary>
    public Vector3 PositionAt(double distance)
    {
        if (_points.Length == 0)
            return Vector3.Zero;
        if (_points.Length == 1 || Length <= 0.0)
            return _points[0];

        distance = Math.Clamp(distance, 0.0, Length);
        int hi = Locate(distance);
        int lo = hi - 1;
        double span = _distance[hi] - _distance[lo];
        float t = span <= 1e-12 ? 0f : (float)((distance - _distance[lo]) / span);
        return Vector3.Lerp(_points[lo], _points[hi], t);
    }

    /// <summary>The point at <paramref name="fraction"/> (0..1) of the whole length.</summary>
    public Vector3 PositionAtFraction(double fraction) => PositionAt(fraction * Length);

    /// <summary>
    /// The direction of travel at a distance, as a unit vector in WORLD space (X right, Y up, Z toward the viewer): what an object that follows the path faces.
    /// Looks a little ahead and behind so a sharp corner gets the average direction; null when the path has no length.
    /// </summary>
    public Vector3? WorldDirectionAt(double distance)
    {
        if (Length <= 1e-9)
            return null;

        double eps = Math.Max(Length * 1e-3, 1e-6);
        Vector3 a = PositionAt(Math.Max(0.0, distance - eps));
        Vector3 b = PositionAt(Math.Min(Length, distance + eps));
        Vector3 d = ToWorldDelta(b - a);
        float len = d.Length();
        if (len <= 1e-9f)
        {
            // Standing exactly on a cusp: look further along
            b = PositionAt(Math.Min(Length, distance + (eps * 20.0)));
            a = PositionAt(Math.Max(0.0, distance - (eps * 20.0)));
            d = ToWorldDelta(b - a);
            len = d.Length();
            if (len <= 1e-9f)
                return null;
        }
        return d / len;
    }

    /// <summary>A Position-unit difference as a world-space vector: Y flips because Position Y points down and the world's Y points up.</summary>
    public Vector3 ToWorldDelta(Vector3 d) =>
        new(d.X * _kx, d.Y * _ky * (SparkyEdit.PlaybackPipeline.SceneComposition.ScenePolicy.PositionYPointsDown ? -1f : 1f), d.Z * _kz);

    /// <summary>The flattened curve (Position units), for drawing the path in a viewer: <paramref name="steps"/> points per segment, ends included.</summary>
    public IReadOnlyList<Vector3> Polyline(int steps = 16)
    {
        var result = new List<Vector3>();
        int segments = _path.SegmentCount;
        if (segments == 0)
        {
            foreach (PathKnot k in _path.Knots)
                result.Add(k.Position);
            return result;
        }

        steps = Math.Max(1, steps);
        for (int s = 0; s < segments; s++)
        {
            (Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3) = _path.Segment(s);
            for (int i = s == 0 ? 0 : 1; i <= steps; i++)
                result.Add(Bezier(p0, p1, p2, p3, i / (float)steps));
        }
        return result;
    }

    /// <summary>Index of the first flattened point at or beyond the distance (1 .. count - 1).</summary>
    private int Locate(double distance)
    {
        int lo = 1, hi = _distance.Length - 1;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (_distance[mid] < distance)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }
}
