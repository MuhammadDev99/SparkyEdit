namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using System;
using System.Numerics;

/// <summary>How a camera clip looks at the layers (its Projection setting).</summary>
public enum ViewportProjection
{
    /// <summary>Flat: Z only changes draw order, a layer's size never depends on its depth (a camera clip whose Projection is Orthographic; also the plain world of the Scene Viewer).</summary>
    Orthographic,

    /// <summary>A real camera in front of the canvas: a layer with a larger Z (toward the viewer) is bigger, a smaller Z is smaller, and X / Y rotation shows depth.</summary>
    Perspective
}

/// <summary>
/// The perspective maths of a camera clip. The camera sits on +Z looking at the canvas centre, and is placed so that a layer at z = 0 covers exactly the same pixels as under
/// <see cref="ViewportProjection.Orthographic"/>: switching the projection never moves or resizes the flat picture, only layers that have depth change.
/// There is no viewer camera any more: the camera is always a camera clip on the timeline (its own Field of View), see <see cref="SceneBuilder"/>.
/// The camera is folded into each layer's model matrix (the renderer already divides by the clip-space W it produces), so the native renderer is the same
/// for both projections.
/// </summary>
public static class SceneProjection
{
    public const double DefaultFieldOfViewDegrees = 50.0;
    public const double MinFieldOfViewDegrees = 10.0;
    public const double MaxFieldOfViewDegrees = 120.0;

    /// <summary>Vertical field of view of a fresh camera clip (and of the fixed reference the CPU object pictures and the spatial audio's listener use), degrees. Not user-set: a camera clip carries its own.</summary>
    public static double FieldOfViewDegrees => DefaultFieldOfViewDegrees;

    /// <summary>Distance from a default (50 degrees) camera to the z = 0 plane, in world units: the canvas (CanvasWorldHeight tall) exactly fills the field of view there.</summary>
    public static double CameraDistance => DistanceFor(DefaultFieldOfViewDegrees);

    /// <summary>The same distance for a camera with this vertical field of view (degrees, kept inside the allowed range). A camera clip brings its own.</summary>
    public static double DistanceFor(double fovDegrees)
        => ScenePolicy.CanvasWorldHeight / 2.0 / Math.Tan(Math.Clamp(fovDegrees, MinFieldOfViewDegrees, MaxFieldOfViewDegrees) * Math.PI / 360.0);

    /// <summary>
    /// The model matrix as the renderer must receive it for this projection. Orthographic: unchanged. Perspective: after the model, W becomes
    /// 1 - z / distance (row-vector convention), so the renderer's divide by W shrinks what is far and grows what is near.
    /// </summary>
    public static Matrix4x4 Apply(Matrix4x4 model, ViewportProjection projection)
        => Apply(model, projection, CameraDistance);

    /// <summary>Same, for a camera at <paramref name="distance"/> (a camera clip's own field of view, see <see cref="DistanceFor"/>).</summary>
    public static Matrix4x4 Apply(Matrix4x4 model, ViewportProjection projection, double distance)
    {
        if (projection != ViewportProjection.Perspective)
            return model;

        Matrix4x4 perspective = Matrix4x4.Identity;
        perspective.M34 = (float)(-1.0 / distance);
        return model * perspective;
    }
}
