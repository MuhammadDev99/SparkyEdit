namespace SparkyEdit.ViewerPanel;

using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Numerics;
using SparkyEdit.PlaybackPipeline.SceneComposition;

/// <summary>
/// How world space (X right, Y up, Z toward the viewer, the canvas centred on the origin) maps onto window pixels for ONE layer.
/// The same chain as the renderer: orthographic (<see cref="CameraDistance"/> = 0), or a perspective camera on +Z (clip W = 1 - z / distance),
/// then the letterboxed canvas inside the window. A flat 2D layer always uses the orthographic map; a 3D layer uses the viewer's camera.
/// </summary>
public sealed class ViewMap
{
    public ViewMap(double left, double top, double width, double height, double halfW, double halfH, double cameraDistance)
    {
        Left = left;
        Top = top;
        Width = width;
        Height = height;
        HalfW = halfW;
        HalfH = halfH;
        CameraDistance = cameraDistance;
    }

    /// <summary>The letterboxed canvas area inside the window, window pixels.</summary>
    public double Left { get; }
    public double Top { get; }
    public double Width { get; }
    public double Height { get; }

    /// <summary>Half the canvas size in world units.</summary>
    public double HalfW { get; }
    public double HalfH { get; }

    /// <summary>0 = orthographic, otherwise the distance of the perspective camera from the z = 0 plane (world units).</summary>
    public double CameraDistance { get; }

    /// <summary>The clip-space W of a world depth: 1 for orthographic, 1 - z / distance for the perspective camera.</summary>
    public float DepthFactor(float z) => CameraDistance > 0.0 ? 1f - z / (float)CameraDistance : 1f;

    /// <summary>A clip-space position (x, y already in world units, w = the depth factor) as a window pixel. Null: behind the camera.</summary>
    public Vector2? ClipToWindow(float x, float y, float w)
    {
        if (w <= 0.0001f)
            return null;
        double u = x / w / HalfW * 0.5 + 0.5;
        double v = 0.5 - y / w / HalfH * 0.5;
        return new Vector2((float)(Left + u * Width), (float)(Top + v * Height));
    }

    /// <summary>A world point as a window pixel. Null: behind the camera.</summary>
    public Vector2? ToWindow(Vector3 world) => ClipToWindow(world.X, world.Y, DepthFactor(world.Z));

    /// <summary>
    /// The world point under a window pixel, on the plane parallel to the screen at world depth <paramref name="planeZ"/> (what a mouse drag moves a point
    /// along when it has no other constraint).
    /// </summary>
    public Vector3 FromWindow(Vector2 pixel, float planeZ)
    {
        float w = DepthFactor(planeZ);
        double u = (pixel.X - Left) / Math.Max(1.0, Width);
        double v = (pixel.Y - Top) / Math.Max(1.0, Height);
        return new Vector3((float)((u - 0.5) * 2.0 * HalfW * w), (float)((0.5 - v) * 2.0 * HalfH * w), planeZ);
    }
}

/// <summary>A place the pivot snaps to (Shift while dragging it): where it is on screen and the Anchor Point value that puts the pivot there.</summary>
public readonly record struct PivotSnap(Vector2 Screen, ParamValue Anchor);

/// <summary>
/// Everything the on-screen controls of ONE layer need besides its flat picture box: the pivot (Anchor Point) on screen, the bounding box with its
/// pivot snap points, and - for a real 3D object (cube / sphere) - the 3D box with its eight corners.
/// Sizes are in world units (the layer's own size, the canvas size).
/// </summary>
public sealed class MemberSpace
{
    public required ViewMap Map { get; init; }

    /// <summary>The layer's size in world units (what Anchor Point's percentages are of).</summary>
    public double LayerW { get; init; }
    public double LayerH { get; init; }

    /// <summary>The canvas size in world units (what Position's percentages are of).</summary>
    public double CanvasW { get; init; }
    public double CanvasH { get; init; }

    /// <summary>True for a 2D layer: every Z value is ignored (same flag as SceneBuilder.ClipTransform).</summary>
    public bool Flat { get; init; }

    /// <summary>Where the pivot (the Anchor Point, which is where Position puts the element) is on screen; null when it is behind the camera or not measured.</summary>
    public Vector2? Pivot { get; init; }

    /// <summary>The pivot in world space (= the element's Position).</summary>
    public Vector3 PivotWorld { get; init; }

    /// <summary>The places the pivot snaps to: the bounding box's corners, edge middles, face centres and centre (9 for a flat element, 27 for a 3D one).</summary>
    public IReadOnlyList<PivotSnap> Snaps { get; init; } = [];

    // ---- real 3D objects only ----

    /// <summary>The eight corners of the 3D bounding box on screen, in the Corner Pin's depth order: front face (toward the viewer) top left, top right, bottom right, bottom left, then the back face the same way. Null for a flat element.</summary>
    public Vector2[]? Box { get; init; }

    /// <summary>Where the corner pin points of the 3D box are on screen (same order as <see cref="Box"/>); equals <see cref="Box"/> while nothing is pinned.</summary>
    public Vector2[]? Pins { get; init; }

    /// <summary>True when at least one pin point is away from its box corner.</summary>
    public bool PinsMoved { get; init; }

    /// <summary>The middle of the 3D box on screen.</summary>
    public Vector2 BoxCenter { get; init; }

    /// <summary>The unit box (edge 1, centred on the origin) -> world matrix of the 3D object: size, anchor, scale, rotation and position, without the camera.</summary>
    public Matrix4x4 BoxToWorld { get; init; } = Matrix4x4.Identity;

    /// <summary>Edge length of the unit box in the layer's own space (world units, before Scale).</summary>
    public double BoxSize { get; init; }

    /// <summary>A point of the unit box (+-0.5 on every axis) as a window pixel.</summary>
    public Vector2? ProjectBox(Vector3 unit) => Map.ToWindow(Vector3.Transform(unit, BoxToWorld));
}
