namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using System.Numerics;

/// <summary>
/// The camera clip that frames the scene at one frame (see <see cref="SceneBuilder.CameraOf"/>). The renderer only knows ONE camera: a pinhole on +Z at
/// <see cref="Distance"/> looking at the canvas centre. A moving camera is therefore expressed the other way round: <see cref="View"/> carries every point of the
/// world (and the lights) into what that fixed camera sees, so the renderer, the shadows and the native code stay exactly as they are.
/// Identity View = the camera clip sits at its default place and aims straight ahead.
/// </summary>
/// <param name="View">World -> the renderer's camera frame (row-vector convention, rigid: a turn and a move, no scale). Applied to every 3D layer and to the lights that are clips.</param>
/// <param name="Distance">Distance of the pinhole from the z = 0 plane (world units), from the camera's field of view. Goes into the perspective fold of every 3D layer.</param>
/// <param name="FovDegrees">Vertical field of view of the camera clip.</param>
/// <param name="Perspective">true = perspective (the default); false = the camera clip's Perspective switch is off: the picture is orthographic (flat, size never depends on depth) but still seen from where the camera is and aimed.</param>
/// <param name="Dof">The camera's depth of field (off by default). Only a perspective camera uses it.</param>
public readonly record struct SceneCamera(Matrix4x4 View, double Distance, double FovDegrees, bool Perspective = true, SceneDepthOfField Dof = default)
{
    /// <summary>A world POSITION as the renderer's camera sees it.</summary>
    public Vector3 ToView(Vector3 world) => Vector3.Transform(world, View);

    /// <summary>A world DIRECTION (the way a Sun shines) as the renderer's camera sees it. Not moved, only turned.</summary>
    public Vector3 DirectionToView(Vector3 direction) => Vector3.TransformNormal(direction, View);
}

/// <summary>
/// The depth of field of a camera clip (the Camera effect's Depth of Field / Focus Distance / Blur Amount). <see cref="FocusDistance"/> is how far from the camera the plane that is in focus is,
/// in WORLD units (the effect says metres, see <see cref="ScenePolicy.ModelUnitWorld"/>); <see cref="Amount"/> is 0..100, how blurred what is out of focus gets (100 = the farthest background is
/// blurred with a radius of 3 % of the frame height). The default value is "off".
/// </summary>
public readonly record struct SceneDepthOfField(bool Enabled, double FocusDistance, double Amount)
{
    /// <summary>True when the renderer has something to do: switched on, a focus plane in front of the camera and some blur.</summary>
    public bool IsActive => Enabled && FocusDistance > 0.0 && Amount > 0.0 && double.IsFinite(FocusDistance) && double.IsFinite(Amount);
}
