namespace SparkyEdit.ViewerPanel;

using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Numerics;
using SparkyEdit.PlaybackPipeline.SceneComposition;

/// <summary>One thin guide line the snapping draws (window pixels): a vertical line at X = <see cref="Position"/> or a horizontal one at Y = <see cref="Position"/>, between <see cref="From"/> and <see cref="To"/>.</summary>
public readonly record struct SnapGuide(bool Vertical, float Position, float From, float To);

/// <summary>The lines a dragged 2D element snaps to, in window pixels: the viewport (canvas) edges and centre, and the edges and centre of every other 2D element.</summary>
public sealed class SnapTargets
{
    public List<float> X { get; } = [];
    public List<float> Y { get; } = [];
    public float Top { get; set; }
    public float Bottom { get; set; }
    public float Left { get; set; }
    public float Right { get; set; }
}

/// <summary>Remembers the orientation of the minimum box around a group, so it does not flip by 90 degrees between two frames (see <see cref="ViewerMath.MinAreaBox"/>).</summary>
public sealed class GroupBoxMemory
{
    private readonly int[] _signature = new int[2];
    private readonly double[] _angle = new double[2];

    /// <summary>The previous angle (radians) of slot 0 (2D clips) / 1 (3D clips); forgotten when the set of clips in the group changed.</summary>
    public double Get(int slot, int signature)
    {
        if (_signature[slot] != signature)
        {
            _signature[slot] = signature;
            _angle[slot] = 0.0;
        }
        return _angle[slot];
    }

    public void Set(int slot, double angle) => _angle[slot] = angle;
}

/// <summary>Pure maths of the viewer's on-screen controls: minimum-area box, snapping and the Euler rotation of a clip. No UI, no GPU.</summary>
public static class ViewerMath
{
    private const double Quarter = Math.PI / 2.0;
    private const double ToRad = Math.PI / 180.0;

    // ---------------------------------------------------------------- minimum-area box

    /// <summary>Convex hull (counter-clockwise on a Y-up plane, i.e. monotone chain), without the duplicate end point. Fewer than 3 distinct points: those points.</summary>
    public static Vector2[] ConvexHull(IReadOnlyList<Vector2> points)
    {
        List<Vector2> sorted = new(points);
        sorted.Sort((a, b) => a.X != b.X ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y));

        List<Vector2> unique = new(sorted.Count);
        foreach (Vector2 p in sorted)
        {
            if (unique.Count == 0 || unique[unique.Count - 1] != p)
                unique.Add(p);
        }
        if (unique.Count < 3)
            return unique.ToArray();

        List<Vector2> hull = new(unique.Count * 2);
        foreach (Vector2 p in unique)
        {
            while (hull.Count >= 2 && Cross(hull[hull.Count - 2], hull[hull.Count - 1], p) <= 0f)
                hull.RemoveAt(hull.Count - 1);
            hull.Add(p);
        }
        int lower = hull.Count + 1;
        for (int i = unique.Count - 2; i >= 0; i--)
        {
            Vector2 p = unique[i];
            while (hull.Count >= lower && Cross(hull[hull.Count - 2], hull[hull.Count - 1], p) <= 0f)
                hull.RemoveAt(hull.Count - 1);
            hull.Add(p);
        }
        hull.RemoveAt(hull.Count - 1);
        return hull.ToArray();
    }

    private static float Cross(Vector2 o, Vector2 a, Vector2 b) => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);

    /// <summary>Turns an angle difference into -45..+45 degrees (a box looks the same after a quarter turn).</summary>
    private static double WrapQuarter(double x) => x - Quarter * Math.Round(x / Quarter);

    /// <summary>
    /// The smallest possible rectangle around the points (rotating calipers: an optimal box always has a side on a hull edge). Returns its corners in
    /// window pixels as top left, top right, bottom right, bottom left of the BOX (its "top" is the side that faces up the most), and its angle in radians
    /// (direction of the top edge, clockwise on screen). Among boxes of (nearly) the same area the one closest to <paramref name="previousAngle"/> (modulo a quarter turn) wins, and the angle is
    /// reported within 45 degrees of it, so the box turns smoothly with a rotating group instead of jumping to another corner.
    /// </summary>
    public static (Vector2 TopLeft, Vector2 TopRight, Vector2 BottomRight, Vector2 BottomLeft, double Angle) MinAreaBox(IReadOnlyList<Vector2> points, double previousAngle)
    {
        Vector2[] hull = ConvexHull(points);
        if (hull.Length == 0)
            return (default, default, default, default, previousAngle);

        List<double> candidates = [];
        if (hull.Length >= 2)
        {
            for (int i = 0; i < hull.Length; i++)
            {
                Vector2 edge = hull[(i + 1) % hull.Length] - hull[i];
                if (edge.LengthSquared() > 1e-9f)
                    candidates.Add(Math.Atan2(edge.Y, edge.X));
            }
        }
        if (candidates.Count == 0)
            candidates.Add(previousAngle);

        double minArea = double.MaxValue;
        foreach (double a in candidates)
            minArea = Math.Min(minArea, Extents(hull, a, out _, out _, out _, out _));

        double tolerance = minArea * 1e-4 + 1e-3;
        double bestAngle = candidates[0];
        double bestDistance = double.MaxValue;
        foreach (double a in candidates)
        {
            double area = Extents(hull, a, out _, out _, out _, out _);
            double distance = Math.Abs(WrapQuarter(a - previousAngle));
            if (area <= minArea + tolerance && distance < bestDistance)
            {
                bestDistance = distance;
                bestAngle = a;
            }
        }

        double angle = previousAngle + WrapQuarter(bestAngle - previousAngle);
        Extents(hull, angle, out double minU, out double maxU, out double minV, out double maxV);
        Vector2 u = new((float)Math.Cos(angle), (float)Math.Sin(angle));
        Vector2 v = new(-u.Y, u.X);
        return (u * (float)minU + v * (float)minV, u * (float)maxU + v * (float)minV, u * (float)maxU + v * (float)maxV, u * (float)minU + v * (float)maxV, angle);
    }

    /// <summary>Area of the box around the hull whose top edge points at <paramref name="angle"/>, and its extents along that direction (u) and the one clockwise of it (v).</summary>
    private static double Extents(Vector2[] hull, double angle, out double minU, out double maxU, out double minV, out double maxV)
    {
        double cos = Math.Cos(angle), sin = Math.Sin(angle);
        minU = minV = double.MaxValue;
        maxU = maxV = double.MinValue;
        foreach (Vector2 p in hull)
        {
            double pu = p.X * cos + p.Y * sin;
            double pv = -p.X * sin + p.Y * cos;
            minU = Math.Min(minU, pu);
            maxU = Math.Max(maxU, pu);
            minV = Math.Min(minV, pv);
            maxV = Math.Max(maxV, pv);
        }
        return (maxU - minU) * (maxV - minV);
    }

    // ---------------------------------------------------------------- snapping

    /// <summary>
    /// The smallest move that brings one of <paramref name="candidates"/> onto one of <paramref name="lines"/>, when that move is at most <paramref name="threshold"/>.
    /// <paramref name="delta"/> = how far to move, <paramref name="line"/> = the line it lands on.
    /// </summary>
    public static bool Snap(IReadOnlyList<float> candidates, IReadOnlyList<float> lines, float threshold, out float delta, out float line)
    {
        delta = 0f;
        line = 0f;
        float best = threshold + 1e-3f;
        bool found = false;
        foreach (float c in candidates)
        {
            foreach (float l in lines)
            {
                float d = l - c;
                if (Math.Abs(d) < best)
                {
                    best = Math.Abs(d);
                    delta = d;
                    line = l;
                    found = true;
                }
            }
        }
        return found;
    }

    // ---------------------------------------------------------------- pivot / anchor / position (the Transform effect, same conventions as SceneBuilder.ClipTransform)

    // An element's world matrix is: point q of its own layer space -> (q - anchor) * scale * rotation + position (row vectors).
    // So the anchor is the point that lands on the position: moving the pivot means changing Anchor AND Position together, or the picture would jump.

    /// <summary>The Anchor Point parameter (percent of the layer) as a point of the layer's own space, world units (Y up).</summary>
    public static Vector3 AnchorToLayer(ParamValue anchor, double layerW, double layerH, bool flat)
        => new(
            (float)(anchor.X * ScenePolicy.AnchorPercentOfLayer / 100.0 * layerW),
            (float)(anchor.Y * ScenePolicy.AnchorPercentOfLayer / 100.0 * layerH * (ScenePolicy.PositionYPointsDown ? -1.0 : 1.0)),
            flat ? 0f : (float)(anchor.Z * ScenePolicy.PositionZWorldPerUnit));

    /// <summary>The Anchor Point parameter of a point of the layer's own space. A flat element keeps the Z of <paramref name="like"/> (its Z is ignored anyway).</summary>
    public static ParamValue LayerToAnchor(Vector3 q, ParamValue like, double layerW, double layerH, bool flat)
        => new(
            q.X * 100.0 / (ScenePolicy.AnchorPercentOfLayer * Math.Max(1e-9, layerW)),
            q.Y * 100.0 / (ScenePolicy.AnchorPercentOfLayer * Math.Max(1e-9, layerH)) * (ScenePolicy.PositionYPointsDown ? -1.0 : 1.0),
            flat ? like.Z : q.Z / ScenePolicy.PositionZWorldPerUnit,
            like.W);

    /// <summary>The Position parameter as a world point.</summary>
    public static Vector3 PositionToWorld(ParamValue position, double canvasW, double canvasH, bool flat)
        => new(
            (float)(position.X * ScenePolicy.PositionPercentOfCanvas / 100.0 * canvasW),
            (float)(position.Y * ScenePolicy.PositionPercentOfCanvas / 100.0 * canvasH * (ScenePolicy.PositionYPointsDown ? -1.0 : 1.0)),
            flat ? 0f : (float)(position.Z * ScenePolicy.PositionZWorldPerUnit));

    /// <summary>The Position parameter of a world point. A flat element keeps the Z of <paramref name="like"/>.</summary>
    public static ParamValue WorldToPosition(Vector3 world, ParamValue like, double canvasW, double canvasH, bool flat)
        => new(
            world.X * 100.0 / (ScenePolicy.PositionPercentOfCanvas * Math.Max(1e-9, canvasW)),
            world.Y * 100.0 / (ScenePolicy.PositionPercentOfCanvas * Math.Max(1e-9, canvasH)) * (ScenePolicy.PositionYPointsDown ? -1.0 : 1.0),
            flat ? like.Z : world.Z / ScenePolicy.PositionZWorldPerUnit,
            like.W);

    /// <summary>The rotation of a Rotation parameter as a matrix (row vectors), composed exactly like SceneBuilder.ClipTransform. A flat element only turns about Z.</summary>
    public static Matrix4x4 RotationMatrix(ParamValue rotation, bool flat)
    {
        double rz = rotation.Z * ToRad * (ScenePolicy.RotationZClockwise ? -1.0 : 1.0);
        double rx = flat ? 0.0 : rotation.X * ToRad;
        double ry = flat ? 0.0 : rotation.Y * ToRad;
        return Matrix4x4.CreateRotationZ((float)rz) * Matrix4x4.CreateRotationX((float)rx) * Matrix4x4.CreateRotationY((float)ry);
    }

    /// <summary>Scale (percent) then rotation as one matrix: a point of the layer's space relative to the anchor -> its offset from the position in the world.</summary>
    public static Matrix4x4 ScaleRotationMatrix(ParamValue scale, ParamValue rotation, bool flat)
        => Matrix4x4.CreateScale((float)(scale.X / 100.0), (float)(scale.Y / 100.0), flat ? 1f : (float)(scale.Z / 100.0)) * RotationMatrix(rotation, flat);

    // ---------------------------------------------------------------- convex shapes (the silhouette of a 3D box)

    /// <summary>True when the point is inside the convex polygon (either winding; the border counts).</summary>
    public static bool PointInConvex(IReadOnlyList<Vector2> polygon, Vector2 p)
    {
        if (polygon.Count < 3)
            return false;
        bool anyNegative = false, anyPositive = false;
        for (int i = 0; i < polygon.Count; i++)
        {
            Vector2 a = polygon[i], b = polygon[(i + 1) % polygon.Count];
            float side = (b.X - a.X) * (p.Y - a.Y) - (b.Y - a.Y) * (p.X - a.X);
            if (side < 0f)
                anyNegative = true;
            else if (side > 0f)
                anyPositive = true;
        }
        return !(anyNegative && anyPositive);
    }

    /// <summary>True when the convex polygon and the axis-aligned rectangle overlap at all (separating axis test).</summary>
    public static bool ConvexOverlapsRect(IReadOnlyList<Vector2> polygon, float minX, float minY, float maxX, float maxY)
    {
        if (polygon.Count < 3)
            return false;
        Vector2[] rect = [new(minX, minY), new(maxX, minY), new(maxX, maxY), new(minX, maxY)];
        List<Vector2> axes = [new(1f, 0f), new(0f, 1f)];
        for (int i = 0; i < polygon.Count; i++)
        {
            Vector2 e = polygon[(i + 1) % polygon.Count] - polygon[i];
            if (e.LengthSquared() > 1e-9f)
                axes.Add(new Vector2(-e.Y, e.X));
        }

        foreach (Vector2 axis in axes)
        {
            Range(polygon, axis, out float p0, out float p1);
            Range(rect, axis, out float r0, out float r1);
            if (p1 < r0 || r1 < p0)
                return false;
        }
        return true;
    }

    private static void Range(IReadOnlyList<Vector2> points, Vector2 axis, out float min, out float max)
    {
        min = float.MaxValue;
        max = float.MinValue;
        foreach (Vector2 p in points)
        {
            float d = Vector2.Dot(p, axis);
            if (d < min) min = d;
            if (d > max) max = d;
        }
    }

    // ---------------------------------------------------------------- Euler rotation (the Transform effect's Rotation X / Y / Z)

    // Row-vector convention like System.Numerics, same composition as SceneBuilder.ClipTransform: M = Rz * Rx * Ry (Z first, then X, then Y).
    // A point of the object ends up at p * M, so the ROWS of M are the object's own X / Y / Z axes in world space.

    private static double[] RotX(double a) { double c = Math.Cos(a), s = Math.Sin(a); return [1, 0, 0, 0, c, s, 0, -s, c]; }
    private static double[] RotY(double a) { double c = Math.Cos(a), s = Math.Sin(a); return [c, 0, -s, 0, 1, 0, s, 0, c]; }
    private static double[] RotZ(double a) { double c = Math.Cos(a), s = Math.Sin(a); return [c, s, 0, -s, c, 0, 0, 0, 1]; }

    private static double[] Mul(double[] a, double[] b)
    {
        double[] r = new double[9];
        for (int i = 0; i < 3; i++)
        {
            for (int j = 0; j < 3; j++)
                r[i * 3 + j] = a[i * 3] * b[j] + a[i * 3 + 1] * b[3 + j] + a[i * 3 + 2] * b[6 + j];
        }
        return r;
    }

    private static double ZSign => ScenePolicy.RotationZClockwise ? -1.0 : 1.0;

    /// <summary>The 3x3 rotation of a Rotation parameter (degrees X / Y / Z), exactly as the scene builder composes it.</summary>
    public static double[] FromEuler(ParamValue rotation)
        => Mul(Mul(RotZ(rotation.Z * ToRad * ZSign), RotX(rotation.X * ToRad)), RotY(rotation.Y * ToRad));

    /// <summary>The Rotation parameter (degrees) of a rotation matrix. Every angle is returned within 180 degrees of <paramref name="near"/> (so a value that was past a full turn stays continuous).</summary>
    public static ParamValue ToEuler(double[] m, ParamValue near)
    {
        double sinX = Math.Clamp(-m[7], -1.0, 1.0);
        double rx = Math.Asin(sinX);
        double ry, rz;
        if (Math.Abs(sinX) < 0.999999)
        {
            ry = Math.Atan2(m[6], m[8]);
            rz = Math.Atan2(m[1], m[4]);
        }
        else
        {
            ry = 0.0; // gimbal lock: Y and Z turn the same axis, put it all into Z
            rz = Math.Atan2(-m[3], m[0]);
        }
        double x = rx / ToRad, y = ry / ToRad, z = rz / ToRad * ZSign;
        return new ParamValue(Nearest(x, near.X), Nearest(y, near.Y), Nearest(z, near.Z), near.W);
    }

    private static double Nearest(double value, double reference) => reference + (value - reference - 360.0 * Math.Round((value - reference) / 360.0));

    /// <summary>
    /// Turns the rotation by <paramref name="degrees"/> about the world's (<paramref name="local"/> false) or the object's own (true) axis 0 = X (pitch), 1 = Y (yaw), 2 = Z (roll).
    /// The degrees are in the units of the parameter: +X tilts like Rotation X +, +Y like Rotation Y +, +Z like Rotation Z + (clockwise on screen).
    /// </summary>
    public static ParamValue RotateEuler(ParamValue start, int axis, double degrees, bool local)
    {
        double[] m = FromEuler(start);
        double[] d = axis switch
        {
            0 => RotX(degrees * ToRad),
            1 => RotY(degrees * ToRad),
            _ => RotZ(degrees * ToRad * ZSign),
        };
        // The new turn is applied BEFORE the object's own rotation (its own axes) or AFTER it (the world's axes)
        double[] result = local ? Mul(d, m) : Mul(m, d);
        return ToEuler(result, start);
    }

    /// <summary>The object's own X / Y / Z axes in world space (unit vectors, Y up) for a Rotation parameter.</summary>
    public static Vector3[] LocalAxes(ParamValue rotation)
    {
        double[] m = FromEuler(rotation);
        return
        [
            Vector3.Normalize(new Vector3((float)m[0], (float)m[1], (float)m[2])),
            Vector3.Normalize(new Vector3((float)m[3], (float)m[4], (float)m[5])),
            Vector3.Normalize(new Vector3((float)m[6], (float)m[7], (float)m[8])),
        ];
    }
}
