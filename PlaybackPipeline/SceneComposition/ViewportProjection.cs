namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using System;
using System.Numerics;

/// <summary>How the viewer's camera looks at the layers.</summary>
public enum ViewportProjection
{
    /// <summary>Flat: Z only changes draw order, a layer's size never depends on its depth (the default, and what the old 2D letterbox was).</summary>
    Orthographic,

    /// <summary>A real camera in front of the canvas: a layer with a larger Z (toward the viewer) is bigger, a smaller Z is smaller, and X / Y rotation shows depth.</summary>
    Perspective
}

/// <summary>
/// The perspective camera. It sits on +Z looking at the canvas centre, and is placed so that a layer at z = 0 covers exactly the same pixels as under
/// <see cref="ViewportProjection.Orthographic"/>: switching the projection never moves or resizes the flat picture, only layers that have depth change.
/// The camera is folded into each layer's model matrix (the renderer already divides by the clip-space W it produces), so the native renderer is the same
/// for both projections.
/// </summary>
public static class SceneProjection
{
    public const double DefaultFieldOfViewDegrees = 50.0;
    public const double MinFieldOfViewDegrees = 10.0;
    public const double MaxFieldOfViewDegrees = 120.0;

    private static double s_fov = DefaultFieldOfViewDegrees;

    /// <summary>Vertical field of view of the perspective camera, degrees (the viewer's FOV slider sets it). A smaller value puts the camera farther away: less perspective, less size change between the two projections.</summary>
    public static double FieldOfViewDegrees
    {
        get => s_fov;
        set => s_fov = Math.Clamp(value, MinFieldOfViewDegrees, MaxFieldOfViewDegrees);
    }

    /// <summary>Distance from the camera to the z = 0 plane, in world units: the canvas (CanvasWorldHeight tall) exactly fills the field of view there.</summary>
    public static double CameraDistance => ScenePolicy.CanvasWorldHeight / 2.0 / Math.Tan(s_fov * Math.PI / 360.0);

    /// <summary>
    /// The model matrix as the renderer must receive it for this projection. Orthographic: unchanged. Perspective: after the model, W becomes
    /// 1 - z / distance (row-vector convention), so the renderer's divide by W shrinks what is far and grows what is near.
    /// </summary>
    public static Matrix4x4 Apply(Matrix4x4 model, ViewportProjection projection)
    {
        if (projection != ViewportProjection.Perspective)
            return model;

        Matrix4x4 perspective = Matrix4x4.Identity;
        perspective.M34 = (float)(-1.0 / CameraDistance);
        return model * perspective;
    }
}
