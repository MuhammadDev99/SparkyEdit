namespace SparkyEdit.Tracking;

using System;
using System.Collections.Generic;
using System.Numerics;

/// <summary>
/// What the GROUND of a solved video looks like, seen from above: a grid of cells on the plane Y = 0 of the solved world (metres), each holding the brightness of the real ground there.
/// It is made at the solve from several pictures of the video: every cell is projected into each of them and the MEDIAN of what the pictures saw is kept, so things that move across the
/// ground (a person walking) are gone and only the pavement stays. Cell (x, z) covers X from <see cref="MinX"/> + x * <see cref="Cell"/> and Z from <see cref="MinZ"/> + z * <see cref="Cell"/>.
/// A cell no picture saw is 0 (<see cref="Luma"/> is 1..255 for a cell that was seen). The Scene Viewer paints the floor with it, so the real ground can be seen in 3D.
/// </summary>
public sealed class GroundTexture
{
    /// <summary>Most cells along the longer side of the patch.</summary>
    public const int MaxSide = 96;

    public GroundTexture(float minX, float minZ, float cell, int width, int height, byte[] luma)
    {
        if (width < 1 || height < 1 || cell <= 0f || luma.Length != width * height)
            throw new ArgumentException("A ground texture needs width x height cells.");
        MinX = minX;
        MinZ = minZ;
        Cell = cell;
        Width = width;
        Height = height;
        Luma = luma;
    }

    public float MinX { get; }
    public float MinZ { get; }
    public float Cell { get; }
    public int Width { get; }
    public int Height { get; }
    public byte[] Luma { get; }

    /// <summary>
    /// The patch of ground worth showing: the box (X / Z, metres) around the points that lie ON the ground (|Y| under 15 cm) and around the camera's path, plus a metre of margin,
    /// whole metres, between 6 and 60 m across. False when there is nothing to base it on.
    /// </summary>
    public static bool FitPatch(float[] points, IReadOnlyList<Vector3> cameraCentres, out float minX, out float minZ, out float maxX, out float maxZ)
    {
        float x0 = float.MaxValue, x1 = float.MinValue, z0 = float.MaxValue, z1 = float.MinValue;
        for (int i = 0; i + 2 < points.Length; i += 3)
        {
            if (MathF.Abs(points[i + 1]) > 0.15f)
                continue;
            x0 = MathF.Min(x0, points[i]); x1 = MathF.Max(x1, points[i]);
            z0 = MathF.Min(z0, points[i + 2]); z1 = MathF.Max(z1, points[i + 2]);
        }
        foreach (Vector3 c in cameraCentres)
        {
            x0 = MathF.Min(x0, c.X); x1 = MathF.Max(x1, c.X);
            z0 = MathF.Min(z0, c.Z); z1 = MathF.Max(z1, c.Z);
        }

        minX = minZ = maxX = maxZ = 0f;
        if (x0 > x1 || z0 > z1)
            return false;

        float cx = 0.5f * (x0 + x1), cz = 0.5f * (z0 + z1);
        float hx = Math.Clamp(0.5f * (x1 - x0) + 1f, 3f, 30f), hz = Math.Clamp(0.5f * (z1 - z0) + 1f, 3f, 30f);
        minX = MathF.Floor(cx - hx);
        maxX = MathF.Ceiling(cx + hx);
        minZ = MathF.Floor(cz - hz);
        maxZ = MathF.Ceiling(cz + hz);
        return true;
    }
}
