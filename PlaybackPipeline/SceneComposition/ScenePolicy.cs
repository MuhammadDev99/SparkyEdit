namespace SparkyEdit.PlaybackPipeline.SceneComposition;

/// <summary>
/// THE place that decides what the Transform / Opacity numbers MEAN. Every open question lives here as one named constant, so changing a
/// decision is a one-line edit and SceneBuilder / the renderer never guess.
///
/// World space (what the renderer receives): X right, Y UP, Z toward the viewer. The canvas is centred on the origin and is
/// CanvasWorldHeight tall, so its width is CanvasWorldHeight * aspect. At the defaults a layer at z = 0 under the default orthographic
/// camera covers exactly the pixels the old 2D letterbox did.
/// </summary>
public static class ScenePolicy
{
    /// <summary>Height of the canvas in world units. 2 gives the canvas the range -1..+1 on Y (and -aspect..+aspect on X).</summary>
    public const double CanvasWorldHeight = 2.0;

    /// <summary>Position X / Y: how many percent of the CANVAS width / height one position unit is. 1.0 = "position 100 moves the layer one full canvas".</summary>
    public const double PositionPercentOfCanvas = 1.0;

    /// <summary>Position Z: world units per position unit. For 3D clips only (a 2D video / image ignores Z, see RenderMode). The preview uses an orthographic camera by default, so Z then only changes the draw order (distance from the camera); with the perspective camera it also scales the layer.</summary>
    public const double PositionZWorldPerUnit = CanvasWorldHeight / 100.0;

    /// <summary>true: a positive Position Y moves the layer DOWN on screen (After Effects / Premiere convention).</summary>
    public const bool PositionYPointsDown = true;

    /// <summary>true: scale 100% = the layer fitted inside the canvas (the old letterbox). false: scale 100% = native pixel size on a canvas of that many pixels.</summary>
    public const bool ScaleHundredIsFitToCanvas = true;

    /// <summary>Anchor point: percent of the LAYER's own width / height per anchor unit (0 = centre, 50 = edge). Anchor is the point rotation and scale pivot around, and the point Position places.</summary>
    public const double AnchorPercentOfLayer = 1.0;

    /// <summary>true: a positive Rotation Z turns the layer clockwise on screen (After Effects convention).</summary>
    public const bool RotationZClockwise = true;

    /// <summary>Euler order, applied to the layer in this sequence: Z (roll) first, then X (pitch), then Y (yaw).</summary>
    public const string RotationOrder = "ZXY";

    /// <summary>true: the pixel size of a rotated phone video is the size AFTER rotation (width / height swapped for 90 / 270).</summary>
    public const bool SourceSizeIsAfterRotation = true;

    /// <summary>
    /// Built-in 3D objects: how much of their (square) layer they fill. A layer at Scale 100% is a square as tall as the canvas; a cube fills this fraction of its
    /// width with its edge, a sphere with its diameter. Same look as the old flat picture, now real geometry.
    /// </summary>
    public const double PrimitiveCubeFill = 0.55;
    public const double PrimitiveSphereFill = 0.72;

    /// <summary>
    /// Imported glTF models keep their ORIGINAL size: one unit of the file is this many world units, and it is the edge of the built-in cube at Scale 100%
    /// (a model made of 1 x 1 x 1 blocks, such as a Minecraft world, shows each block as big as the cube; a 100 block wide world is 100 cubes wide, scale it down).
    /// </summary>
    public const double ModelUnitWorld = CanvasWorldHeight * PrimitiveCubeFill;

    /// <summary>The default lighting of the scene (see <see cref="SceneEnvironment"/>): how bright the shadow side is, and how strong the one key light is. 1 = full white.</summary>
    public const double AmbientLevel = 0.30;
    public const double KeyLightIntensity = 0.85;

    /// <summary>
    /// Light clips (the Sun and Light assets). As soon as one is visible it REPLACES the default key light (the ambient level stays), so the scene is lit by what the
    /// user placed. The clip's Opacity is the strength (100% = the numbers below), a Sun is aimed with its Rotation (0 = the direction of the default key light),
    /// a Light sits at its Position (shifted <see cref="PointLightOffsetZ"/> toward the viewer; Anchor and Rotation do not move it) and its Scale X (percent) multiplies <see cref="PointLightRange"/>.
    /// </summary>
    public const double SunIntensity = 1.0;
    public const double PointLightIntensity = 1.6;
    public const double PointLightRange = 6.0;
    public const double PointLightOffsetZ = 1.0;
    public const int MaxLights = 8;

    /// <summary>Fallback canvas size, used only when a caller passes no valid size. The preview passes the project's own resolution (Timeline.Width / Height).</summary>
    public const int DefaultCanvasWidth = 1920;
    public const int DefaultCanvasHeight = 1080;
}
