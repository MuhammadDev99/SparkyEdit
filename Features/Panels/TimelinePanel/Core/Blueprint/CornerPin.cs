using System;
using System.Collections.Generic;

namespace SparkyEdit.TimelinePanel.Core;

// CORNER PIN: the pin parameters of the Transform effect.
//   - The points are RELATIVE to the element's own bounding box: 0.0 .. 1.0 across (X, left to right) and down (Y, top to bottom), so the
//     default points ARE the corners of the box and a pin value only differs from the default when somebody moved that corner.
//     Values outside 0..1 are allowed (a corner can be pulled out of the box).
//   - Elements WITHOUT depth (image, video, text, vector, sequence: a flat picture) have 4 points (Vector2): top left, top right, bottom right, bottom left.
//   - Elements WITH depth (3D models, i.e. ClipType.ThreeD) have 8 points (Vector3): the 4 corners of the FRONT face (Z = 1, toward the viewer)
//     then the 4 corners of the BACK face (Z = 0), in the same order. Z is relative to the box depth too.
//   - Keys are part of the file format: never rename, only add.

public static class CornerPin
{
    /// <summary>Clip types that are a flat picture: 4 pin points.</summary>
    public static readonly ClipType[] FlatTypes = [ClipType.Video, ClipType.Project, ClipType.Image, ClipType.Sequence, ClipType.Text, ClipType.Vector, ClipType.Particles, ClipType.Custom];

    /// <summary>Clip types with depth: 8 pin points.</summary>
    public static readonly ClipType[] DepthTypes = [ClipType.ThreeD];

    public static readonly IReadOnlyList<string> FlatKeys = ["pinTL", "pinTR", "pinBR", "pinBL"];

    public static readonly IReadOnlyList<string> DepthKeys =
    [
        "pinFTL", "pinFTR", "pinFBR", "pinFBL", // front face
        "pinBTL", "pinBTR", "pinBBR", "pinBBL", // back face
    ];

    private static readonly string[] CornerNames = ["Top Left", "Top Right", "Bottom Right", "Bottom Left"];

    // Corner order is shared by both faces: top left, top right, bottom right, bottom left (u, v)
    private static readonly (double U, double V)[] CornerUv = [(0, 0), (1, 0), (1, 1), (0, 1)];

    /// <summary>True for an element with depth (8 points); false for a flat one (4 points).</summary>
    public static bool HasDepth(ClipType type) => Array.IndexOf(DepthTypes, type) >= 0;

    public static int PointCount(ClipType type) => HasDepth(type) ? 8 : 4;

    /// <summary>The parameter keys of this clip type's pin points, in corner order.</summary>
    public static IReadOnlyList<string> KeysFor(ClipType type) => HasDepth(type) ? DepthKeys : FlatKeys;

    /// <summary>The key of a corner of the picture's FRONT face (0 = top left, 1 = top right, 2 = bottom right, 3 = bottom left): what the viewer's handles edit.</summary>
    public static string KeyFor(ClipType type, int corner) => KeysFor(type)[Math.Clamp(corner, 0, 3)];

    /// <summary>The unmoved value of point <paramref name="index"/>: the box corner itself.</summary>
    public static ParamValue DefaultOf(bool depth, int index)
    {
        (double u, double v) = CornerUv[index & 3];
        return depth ? new ParamValue(u, v, index < 4 ? 1.0 : 0.0) : new ParamValue(u, v);
    }

    /// <summary>The Transform parameters of the pin: 4 Vector2 rows for flat elements, 8 Vector3 rows for elements with depth.</summary>
    public static IEnumerable<ParamDef> BuildParams()
    {
        for (int i = 0; i < 4; i++)
        {
            yield return new ParamDef(
                FlatKeys[i], "Pin " + CornerNames[i], ParamKind.Vector2, DefaultOf(false, i),
                -10, 10, 0, 1, Step: 0.01, Decimals: 3, AppliesTo: FlatTypes);
        }
        for (int i = 0; i < 8; i++)
        {
            yield return new ParamDef(
                DepthKeys[i], (i < 4 ? "Pin Front " : "Pin Back ") + CornerNames[i & 3], ParamKind.Vector3, DefaultOf(true, i),
                -10, 10, 0, 1, Step: 0.01, Decimals: 3, AppliesTo: DepthTypes);
        }
    }

    /// <summary>True when every point is (nearly) where its default is: nothing to pin.</summary>
    public static bool IsDefault(bool depth, IReadOnlyList<ParamValue> points)
    {
        for (int i = 0; i < points.Count; i++)
        {
            ParamValue d = DefaultOf(depth, i), p = points[i];
            if (Math.Abs(p.X - d.X) > 1e-6 || Math.Abs(p.Y - d.Y) > 1e-6 || (depth && Math.Abs(p.Z - d.Z) > 1e-6))
                return false;
        }
        return true;
    }
}
