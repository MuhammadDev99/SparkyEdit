namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using System.Collections.Generic;
using System.Numerics;

/// <summary>The kinds of light the renderer understands.</summary>
public enum SceneLightType
{
    /// <summary>Parallel rays (the sun). <see cref="SceneLight.Vector"/> is the direction TOWARD the light.</summary>
    Directional = 0,

    /// <summary>A bulb. <see cref="SceneLight.Vector"/> is its world position; the light fades to nothing at <see cref="SceneLight.Range"/>.</summary>
    Point = 1,
}

/// <summary>One light of the scene, in WORLD space (X right, Y up, Z toward the viewer). <see cref="Color"/> is multiplied by <see cref="Intensity"/>.</summary>
/// <param name="CastShadow">This light may be the one that casts shadows (the Light effect's "Cast Shadows" switch). The renderer has one shadow map: the first Sun with it on, else the first Light.</param>
public readonly record struct SceneLight(SceneLightType Type, Vector3 Vector, Vector3 Color, float Intensity, float Range = 0f, bool CastShadow = true);

/// <summary>
/// Everything about the scene that is not a layer: the camera and the lights. Renderer-agnostic like <see cref="RenderScene"/>. Today it is the default
/// environment (one key light + ambient); when lights become clips on the timeline, <see cref="SceneBuilder"/> fills <see cref="Lights"/> from them and nothing
/// below it changes.
/// </summary>
public sealed record SceneEnvironment(ViewportProjection Projection, Vector3 Ambient, IReadOnlyList<SceneLight> Lights)
{
    /// <summary>The renderer's camera: 0 = orthographic, otherwise the distance of the perspective camera from the z = 0 plane (world units).</summary>
    public float CameraDistance => Projection == ViewportProjection.Perspective ? (float)SceneProjection.CameraDistance : 0f;

    /// <summary>The key light: up and to the left of the viewer, a little toward them.</summary>
    public static readonly SceneLight DefaultKeyLight = new(
        SceneLightType.Directional,
        Vector3.Normalize(new Vector3(-0.45f, 0.65f, 0.62f)),
        Vector3.One,
        (float)ScenePolicy.KeyLightIntensity);

    /// <summary>Colour of a Sun clip's light: a little warm.</summary>
    public static readonly Vector3 SunColor = new(1.00f, 0.96f, 0.86f);

    /// <summary>Colour of a Light clip's light.</summary>
    public static readonly Vector3 BulbColor = new(1.00f, 0.98f, 0.94f);

    public static SceneEnvironment Default(ViewportProjection projection)
        => new(projection, new Vector3(SceneSettings.Ambient), [DefaultKeyLight]);
}
