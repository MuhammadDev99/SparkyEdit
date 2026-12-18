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
    bool InScene3D = false,
    bool Unlit = false,
    double PerspectiveDistance = 0.0,
    IReadOnlyList<LayerEffect>? ShaderEffects = null,
    double ShaderSeconds = 0.0,
    Matrix4x4? ParticleWorld = null,
    Matrix4x4? PadModel = null,
    int BlendMode = 0,
    int MatteRole = -1,
    int MatteMode = 0,
    Matrix4x4? TextWorld = null,
    ModelPose? Pose = null,
    float ObjectAspect = 0f,
    float[]? ObjectCrop = null,
    DepthMeshSettings? DepthMesh = null,
    Matrix4x4? CustomWorld = null,
    RenderPbrMaterial? PbrMaterial = null)
{
    // CustomWorld: only for a custom world clip (contract output "geometry") that is a 3D layer. Moves the world's space (1 unit = one canvas height, origin at the centre of its picture, +Y up, +Z toward the viewer) into the scene:
    // unit scale = the layer's height, then the clip's whole Transform, any sequences it sits in and the camera clip's view, exactly like ParticleWorld (the camera itself is the renderer's).
    // DepthMesh (Stage 10): only for a video / image clip of the 3D scene whose Transform has Depth Mesh on: the renderer draws its picture on a grid pushed out by the footage's depth (DepthMeshSource, SR_SetLastDrawDepthGrid). Null = the flat quad.
    // ObjectCrop: only for a built-in 3D object / imported model whose Crop effect is cut in 3D: left, top, right, bottom as fractions 0..1 of the object's box (its own width / height, +Y up). The renderer clips
    // the geometry at those planes (SR_SetLastDrawCrop), so the cut-away part has no pixels and no depth. The Crop effect is taken out of ShaderEffects then. Null = no 3D crop.
    // ObjectAspect: a 3D object / particle layer whose whole effect chain works in its bounding rectangle (see ShaderEffectDefinition.FrameMarker): that rectangle's width / height in canvas pixels. 0 = the canvas' own aspect.
    // Pose: only for an imported rigged model that is turned out of its rest pose (the Pose effect's Rotation rows at this frame, live drags included). The renderer skins the model with it on the CPU. Null = the rest pose.
    // TextWorld: only for a text clip switched to 3D. Moves the text's solid (3D Depth, see TextRasterizer.GetExtrusion: logical canvas pixels centred on the layer, Y up, Z toward the viewer) into the world: the layer's own Model
    // (size, the clip's whole Transform, the camera clip's view) WITHOUT the perspective fold, since the renderer's camera does that for real geometry. Null for everything else.
    // BlendMode: index into BlendModes.Names (0 = Normal). The renderer draws the layer alone and mixes it with what is under it by that mode (SR_SetLastDrawBlend). Only the layer's own mode: the modes of
    // the sequence clips it sits in are not combined (the layer takes its own).
    // ParticleWorld: only for a particle clip switched to 3D. The matrix that moves the emitter's local space (1 unit = one frame height, origin at the centre of its picture, +Y up) into the world: unit scale
    // = the layer's height, then the clip's whole Transform (anchor, scale incl. Z, rotation X / Y / Z, position incl. Z), then the camera clip's view, like MeshWorld (the camera itself is the renderer's).
    // The GPU draws the particles as a real 3D cloud with it (see ParticleSimulation3D); the layer's flat Model stays filled for the viewers' boxes and for a renderer without GPU particles (the flat CPU picture).

    // ShaderEffects: the effects of the Effects panel the clip carries (switched on, in running order, at most 4) with their values at this frame; the renderer
    // draws the layer with the pixel shader of the chain. Null = none. ShaderSeconds is what the effects see as e.time: seconds since the clip's first frame, at the clip's own speed.

    // PerspectiveDistance: the distance of the perspective camera this layer was folded with (a camera clip has its own field of view). 0 = the viewer's (SceneProjection.CameraDistance).
    // The viewer's controls need it to measure the mouse against the picture exactly like the renderer drew it.

    // Unlit: the Material effect's "Unlit" switch of a built-in 3D object / imported model. The renderer draws it without any light interaction (colour / texture as is,
    // no shading, no ambient, no specular) and it casts no shadow: for skyboxes and backdrops.

    // MeshWorld: only for a built-in 3D object. Its real world matrix (size, anchor, scale, the clip's FULL rotation and position), WITHOUT the perspective:
    // the renderer applies the camera itself (SceneEnvironment). Unit mesh (cube edge 1, sphere diameter 1) -> world. When the renderer cannot draw meshes the
    // layer is drawn as a flat picture with Model / BakedRotation instead (the CPU fallback), so both are always filled.

    // PadModel: only for a picture whose effect smears OUTSIDE the picture (Motion Blur, see MotionBlurMotion.PadOf): Model with the quad made larger about its centre, so the blur has room.
    // Only the renderer draws with it (DrawModel); everything that measures the picture (the viewer's box and handles, hit tests) keeps using Model. The effect's wrapper maps the bigger quad's uv back
    // onto the picture's uv (EffectLibrary.WithStrength, marker sparky:pad).

    /// <summary>The matrix the renderer draws the picture's quad with: <see cref="PadModel"/> when an effect needs room around the picture, else <see cref="Model"/>.</summary>
    public Matrix4x4 DrawModel => PadModel ?? Model;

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

public sealed record RenderPbrMaterial(
    float BaseR,
    float BaseG,
    float BaseB,
    float Metallic,
    float Roughness,
    float Opacity,
    float NormalStrength,
    float AoStrength,
    float EmissiveR,
    float EmissiveG,
    float EmissiveB,
    float UvTiling,
    string? AlbedoMapPath,
    string? MetallicMapPath,
    string? RoughnessMapPath,
    string? OpacityMapPath,
    string? NormalMapPath,
    string? AoMapPath,
    string? EmissiveMapPath,
    int Version);

/// <summary>One effect of the Effects panel on a layer: its definition and its four parameter floats (what the shader sees as <c>e.values</c>) at this frame.</summary>
public readonly record struct LayerEffect(SparkyEdit.EffectsPanel.ShaderEffectDefinition Def, float[] Values, float[]? Mask = null, float[]? MaskPoints = null, float[]? Data = null);
// LayerEffect.Data: the effect's custom control data as EffectData.Pack made it (x, y pairs: block table, then the points), null when the effect has no controls. It goes into the same pool as MaskPoints.
// LayerEffect.Mask: the effect's mask as EffectMask.Pack made it (16 floats), null when it has none (the effect shows over the whole picture). MaskPoints: the vertices of a Custom mask (x, y pairs, picture units), null for the other shapes.
