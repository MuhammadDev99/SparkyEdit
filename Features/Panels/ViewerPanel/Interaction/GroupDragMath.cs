namespace SparkyEdit.ViewerPanel;

using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Numerics;

/// <summary>The four values of a shared transform's movement at one frame (see <see cref="SharedTransformMatrix"/>).</summary>
public readonly record struct GroupPose(ParamValue Position, ParamValue Rotation, ParamValue Scale, ParamValue Anchor);

/// <summary>
/// What a drag in the viewer does to the movement of a shared transform. Pure math, no window: every function takes the values at the start of the drag and returns the new ones,
/// so a drag never accumulates error and the results can be checked against <see cref="SharedTransformMatrix.From"/>.
///
/// The group's matrix is M(x) = R S (x - a) + a + p (world space, row vectors written as columns here): a = Anchor (the pivot), p = Position, S = Scale, R = Rotation about Z.
/// A turn or a stretch "about a point c" is applied AFTER M, which keeps the form of M: Rotation / Scale change and Position is solved so that c stays where it is.
/// Everything is 2D (a flat layer): Z of every value and the X / Y rotation are never touched.
/// </summary>
public static class GroupDragMath
{
    private static double Down => ScenePolicy.PositionYPointsDown ? -1.0 : 1.0;
    private static double UnitX(double canvasW) => ScenePolicy.PositionPercentOfCanvas / 100.0 * canvasW;
    private static double UnitY(double canvasH) => ScenePolicy.PositionPercentOfCanvas / 100.0 * canvasH * Down;

    /// <summary>A Position / Anchor value (percent of the canvas) as a world point (X right, Y up, canvas centred on the origin).</summary>
    public static Vector2 ToWorld(ParamValue v, double canvasW, double canvasH) => new((float)(v.X * UnitX(canvasW)), (float)(v.Y * UnitY(canvasH)));

    private static ParamValue WithWorldXY(ParamValue like, double wx, double wy, double canvasW, double canvasH) => new(wx / UnitX(canvasW), wy / UnitY(canvasH), like.Z, like.W);

    private static double RotationRadians(ParamValue rotation) => rotation.Z * Math.PI / 180.0 * (ScenePolicy.RotationZClockwise ? -1.0 : 1.0);

    /// <summary>Move: the group's Position by a mouse movement in window pixels (the canvas fills <paramref name="canvasPixelW"/> x <paramref name="canvasPixelH"/> pixels).</summary>
    public static ParamValue Move(ParamValue start, double dxPixels, double dyPixels, double canvasPixelW, double canvasPixelH)
    {
        double perPercent = 100.0 / ScenePolicy.PositionPercentOfCanvas;
        return new ParamValue(
            start.X + dxPixels * perPercent / Math.Max(1.0, canvasPixelW),
            start.Y + dyPixels * perPercent / Math.Max(1.0, canvasPixelH) * (ScenePolicy.PositionYPointsDown ? 1.0 : -1.0),
            start.Z, start.W);
    }

    /// <summary>Turn the whole group by <paramref name="turn"/> (Rotation units, as the field shows them) about the world point <paramref name="center"/>, which stays where it is.</summary>
    public static GroupPose RotateAbout(GroupPose s, Vector2 center, double turn, double canvasW, double canvasH)
    {
        double delta = turn * Math.PI / 180.0 * (ScenePolicy.RotationZClockwise ? -1.0 : 1.0);
        Vector2 a = ToWorld(s.Anchor, canvasW, canvasH), p = ToWorld(s.Position, canvasW, canvasH);
        double vx = a.X + p.X - center.X, vy = a.Y + p.Y - center.Y;
        double cos = Math.Cos(delta), sin = Math.Sin(delta);
        double nx = vx * cos - vy * sin + center.X - a.X, ny = vx * sin + vy * cos + center.Y - a.Y;
        return s with
        {
            Position = WithWorldXY(s.Position, nx, ny, canvasW, canvasH),
            Rotation = new ParamValue(s.Rotation.X, s.Rotation.Y, s.Rotation.Z + turn, s.Rotation.W),
        };
    }

    /// <summary>
    /// Stretch the whole group by <paramref name="fx"/> / <paramref name="fy"/> (along the canvas axes) about the world point <paramref name="center"/>, which stays where it is.
    /// A group whose Rotation is not a multiple of 90 degrees cannot be stretched along one canvas axis (it would shear), so it scales by the geometric mean of the two factors then.
    /// </summary>
    public static GroupPose ScaleAbout(GroupPose s, Vector2 center, double fx, double fy, double canvasW, double canvasH)
    {
        double turns = s.Rotation.Z / 90.0;
        bool aligned = Math.Abs(turns - Math.Round(turns)) < 1e-6;
        bool swapped = aligned && (Math.Abs(Math.Round(turns)) % 2) == 1;
        double gx = fx, gy = fy;
        if (!aligned)
            gx = gy = Math.Sqrt(Math.Abs(fx * fy));

        Vector2 a = ToWorld(s.Anchor, canvasW, canvasH), p = ToWorld(s.Position, canvasW, canvasH);
        double vx = a.X + p.X - center.X, vy = a.Y + p.Y - center.Y;
        double nx = gx * vx + center.X - a.X, ny = gy * vy + center.Y - a.Y;
        (double sx, double sy) = swapped ? (gy, gx) : (gx, gy); // the factors act on the canvas axes: a quarter turn makes the group's own X the canvas Y
        return s with
        {
            Position = WithWorldXY(s.Position, nx, ny, canvasW, canvasH),
            Scale = new ParamValue(s.Scale.X * sx, s.Scale.Y * sy, s.Scale.Z, s.Scale.W),
        };
    }

    /// <summary>
    /// Move the pivot so that it sits at the world point <paramref name="target"/> (where the pivot dot is dragged to) without moving any member: the Anchor is the point of the
    /// group that is now under the target, and Position is solved so the group's matrix is exactly what it was.
    /// </summary>
    public static GroupPose MovePivot(GroupPose s, Vector2 target, double canvasW, double canvasH)
    {
        Vector2 a = ToWorld(s.Anchor, canvasW, canvasH), p = ToWorld(s.Position, canvasW, canvasH);
        double rz = RotationRadians(s.Rotation);
        double sx = s.Scale.X / 100.0, sy = s.Scale.Y / 100.0;
        if (Math.Abs(sx) < 1e-9 || Math.Abs(sy) < 1e-9)
            return s; // a group scaled to nothing has no way back from the screen to its own space

        // a' = a + (R S)^-1 (target - (a + p)): the point of the group's own space that is under the target now
        double dx = target.X - (a.X + p.X), dy = target.Y - (a.Y + p.Y);
        double cos = Math.Cos(-rz), sin = Math.Sin(-rz);
        double ux = (dx * cos - dy * sin) / sx, uy = (dx * sin + dy * cos) / sy;
        double ax = a.X + ux, ay = a.Y + uy;
        return s with
        {
            Anchor = WithWorldXY(s.Anchor, ax, ay, canvasW, canvasH),
            Position = WithWorldXY(s.Position, target.X - ax, target.Y - ay, canvasW, canvasH), // a' + p' = target
        };
    }
}
