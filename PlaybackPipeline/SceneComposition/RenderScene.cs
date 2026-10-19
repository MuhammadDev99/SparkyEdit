namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using System.Collections.Generic;
using System.Numerics;
using SparkyEdit.PlaybackPipeline.FrameScheduling;

/// <summary>
/// One thing to draw: a clip's picture, where it goes and how opaque it is. Renderer-agnostic: the Diligent shim, a future export path and
/// tests all consume exactly this and nothing else.
/// </summary>
public sealed record RenderLayer(
    ResolvedLayer Source,
    Matrix4x4 Model,
    float Opacity,
    int Order,
    int SourceWidth,
    int SourceHeight,
    Matrix4x4? FrameModel = null,
    Vector3 BakedRotation = default,
    bool PerspectiveCamera = false,
    Matrix4x4? MeshWorld = null,
    Vector3[]? MeshPin = null,
    bool InScene3D = false)
{
    // MeshWorld: only for a built-in 3D object. Its real world matrix (size, anchor, scale, the clip's FULL rotation and position), WITHOUT the perspective:
    // the renderer applies the camera itself (SceneEnvironment). Unit mesh (cube edge 1, sphere diameter 1) -> world. When the renderer cannot draw meshes the
    // layer is drawn as a flat picture with Model / BakedRotation instead (the CPU fallback), so both are always filled.

    /// <summary>
    /// The model matrix WITHOUT the corner pin (the layer's own rectangle, still moved / scaled / rotated and seen by the camera). The viewer's pin handles
    /// measure the mouse against it: a point of this rectangle (0..1 across and down) is exactly a pin value. Null when the layer has no pin (it is <see cref="Model"/>).
    /// </summary>
    public Matrix4x4 FrameOrModel => FrameModel ?? Model;

    // InScene3D: the layer is part of the 3D scene (a built-in 3D object, or a video / image clip switched to 3D). Its picture is then depth tested against the
    // meshes by the renderer, so it cuts into them like real geometry; 2D layers are painted flat over everything instead.

    // MeshPin: only for a built-in 3D object with a corner pin that is not at its defaults. The 8 corners of the object's box (front face top left, top right,
    // bottom right, bottom left, then the back face the same way) where they end up, in the mesh's own space (the box is -0.5..0.5 on every axis). The renderer
    // bends the mesh with them. Null = nothing pinned.

    // BakedRotation: the clip's Rotation (degrees) for a built-in 3D object. The model matrix leaves it out, because the picture itself is drawn already turned.
}

/// <summary>
/// Everything needed to draw one frame. Layers are in DRAW order: first = bottom, last = top. The 3D scene comes first, farthest from the camera to
/// nearest (the track is ignored); the 2D layers come after it, in track order (see <see cref="RenderMode"/>).
/// </summary>
public sealed class RenderScene
{
    public int Frame { get; init; }
    public int CanvasWidth { get; init; }
    public int CanvasHeight { get; init; }

    public double CanvasAspect => CanvasHeight > 0 ? (double)CanvasWidth / CanvasHeight : 16.0 / 9.0;

    public List<RenderLayer> Layers { get; } = [];

    /// <summary>The camera and the lights.</summary>
    public SceneEnvironment Environment { get; init; } = SceneEnvironment.Default(ViewportProjection.Orthographic);
}
