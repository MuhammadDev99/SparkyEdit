namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using System;
using System.Collections.Generic;
using System.Threading;

/// <summary>
/// The options of the scene that the user can change while working (Scene Viewer -> Scene Settings window). Kept between runs.
/// <para>
/// Lighting values change what is RENDERED (both the Scene Viewer and the camera viewer / playback): <see cref="SceneBuilder"/> and <see cref="SceneEnvironment"/> read them,
/// and <see cref="Version"/> is part of the lighting hash, so changing one re-draws the frame.
/// Viewport values only change how the Scene Viewer shows things (grid, icons, gizmo size, field of view, culling distance). Snap steps are the step sizes of the gizmos.
/// Every value (and the Scene Viewer's camera and tool state) is saved to <c>%AppData%/SparkyEdit/scene-settings.json</c> and restored at the next start (see SceneSettings.Persistence.cs).
/// </para>
/// </summary>
public static partial class SceneSettings
{
    private static int _version;

    /// <summary>Goes up whenever a value that changes the picture changes (snap steps do not count).</summary>
    public static int Version => Volatile.Read(ref _version);

    /// <summary>Raised after any value changed (on the thread that changed it: the UI thread).</summary>
    public static event Action? Changed;

    private static void Touch(bool picture = true)
    {
        if (picture)
            Interlocked.Increment(ref _version);
        Changed?.Invoke();
    }

    private static void Set(ref float field, float value, float min, float max, bool picture = true)
    {
        value = float.IsFinite(value) ? Math.Clamp(value, min, max) : field;
        if (Math.Abs(value - field) < 1e-5f)
            return;
        field = value;
        Touch(picture);
    }

    private static void Set(ref bool field, bool value)
    {
        if (field == value)
            return;
        field = value;
        Touch();
    }

    // ---------------------------------------------------------------- lighting ----------------------------------------------------------------
    // General options only: they apply to the whole scene. How strong / how far one Sun or Light shines is a property of that clip, not of this window.

    private static float _ambient = (float)ScenePolicy.AmbientLevel, _specular = 1f;

    /// <summary>How bright the shadow side is (0 = black, 1 = fully lit).</summary>
    public static float Ambient { get => _ambient; set => Set(ref _ambient, value, 0f, 1f); }

    /// <summary>Multiplier of every specular highlight (shininess of the surfaces): 0 = matte, 1 = default.</summary>
    public static float Specular { get => _specular; set => Set(ref _specular, value, 0f, 2f); }

    // ---------------------------------------------------------------- shadows ----------------------------------------------------------------

    public enum ShadowType
    {
        RaytracedShadows = 0,
        NormalShadows = 1,
    }

    public const float DefaultShadowSoftness = 0.35f;
    public const float DefaultShadowStrength = 0.85f;
    public const float DefaultShadowBias = 1f;
    public const int DefaultRtShadowQuality = 1; // Medium
    public static readonly string[] RtShadowQualityNames = ["Low", "Medium", "High", "Ultra"];

    private static bool _shadows = true;
    private static ShadowType _sunShadowType = ShadowType.RaytracedShadows;
    private static ShadowType _lightShadowType = ShadowType.RaytracedShadows;
    private static float _shadowSoftness = DefaultShadowSoftness, _shadowStrength = DefaultShadowStrength, _shadowBias = DefaultShadowBias;

    /// <summary>
    /// Shadows of 3D objects and imported models. Every light (the Sun clip or the default key light, and every Light clip) that has Cast Shadows on in its Light effect casts them.
    /// Uses <see cref="SunShadowType"/> and <see cref="LightShadowType"/>; when RaytracedShadows is unavailable (no DXR 1.1 / D3D11), Sun shadows fall back to NormalShadows (cascaded shadow maps). This is the master switch.
    /// Needs a SceneRenderer.dll that has shadow support (see <c>SR_SetShadows</c>); an older one just draws no shadows.
    /// </summary>
    public static bool Shadows { get => _shadows; set => Set(ref _shadows, value); }

    /// <summary>How the Sun's shadow is rendered: RaytracedShadows (DXR 1.1, auto-falls back to NormalShadows on older GPUs) or NormalShadows (cascaded shadow maps).</summary>
    public static ShadowType SunShadowType
    {
        get => _sunShadowType;
        set
        {
            if (_sunShadowType == value)
                return;
            _sunShadowType = value;
            Touch();
        }
    }

    /// <summary>How point light (bulb) shadows are rendered: RaytracedShadows (DXR 1.1) or NormalShadows.</summary>
    public static ShadowType LightShadowType
    {
        get => _lightShadowType;
        set
        {
            if (_lightShadowType == value)
                return;
            _lightShadowType = value;
            Touch();
        }
    }

    /// <summary>Width of the soft edge of a shadow: 0 = a hard edge (one ray), 1 = very soft (a wide cone of rays).</summary>
    public static float ShadowSoftness { get => _shadowSoftness; set => Set(ref _shadowSoftness, value, 0f, 1f); }

    private static float _rtShadowQuality = DefaultRtShadowQuality;
    private static bool _trueRayTracedShadows;

    /// <summary>
    /// Quality of the ray traced Sun shadow, 0..3 (<see cref="RtShadowQualityNames"/>): Low = 1/4 resolution, one ray (hard edge); Medium = 1/3 resolution, up to 4 rays (default);
    /// High = 1/2 resolution, up to 8 rays; Ultra = full resolution, up to 12 rays. More rays make the penumbra smoother, higher resolution makes the edge sharper; both cost GPU time
    /// (see the shadows counter in the Scene Viewer). The renderer maps the value to one of its shadow mask variants.
    /// </summary>
    public static int RtShadowQuality { get => (int)MathF.Round(_rtShadowQuality); set => Set(ref _rtShadowQuality, value, 0f, 3f); }

    /// <summary>
    /// True raytraced shadows with no real-time shortcuts (full resolution, 16 rays per pixel traced from scratch every frame, full 32-candidate bilinear cutout alpha,
    /// no temporal accumulation, no tile or denoiser group skipping). Intended for the final video render.
    /// </summary>
    public static bool TrueRayTracedShadows { get => _trueRayTracedShadows; set => Set(ref _trueRayTracedShadows, value); }

    private static bool _contactHardening = true;

    /// <summary>
    /// Contact-hardening shadows (PCSS): the Sun's shadow is razor sharp where it touches the object that casts it and softens with the distance from it, as in life
    /// (the penumbra grows with the gap between caster and receiver). Off, every edge gets the same blur. The Softness slider sets the size of the Sun (0 = a point).
    /// Applies to the up pass of the reduced resolution ray traced shadow mask.
    /// </summary>
    public static bool ContactHardeningShadows { get => _contactHardening; set => Set(ref _contactHardening, value); }

    // ---- bulb (Light) shadows: the Lights' shadows are ray traced like the Sun's, in the same shadow mask pass (see SR_SetBulbShadows in SceneRenderer.cpp) ----
    public const int MaxBulbShadows = 7; // the shadow mask holds 7 bulbs (the renderer has 8 lights in all)
    public const int DefaultBulbShadowCount = MaxBulbShadows;
    private static bool _bulbShadows = true;
    private static float _bulbShadowCount = DefaultBulbShadowCount;

    /// <summary>Lights (bulbs) with Cast Shadows ticked cast ray traced shadows. Off: Lights cast no shadows (there is no shadow map to fall back to).</summary>
    public static bool BulbShadows { get => _bulbShadows; set => Set(ref _bulbShadows, value); }

    /// <summary>How many bulbs are ray traced at the same time (1..7). Every traced bulb costs GPU time; the others cast no shadow.</summary>
    public static int BulbShadowCount { get => (int)MathF.Round(_bulbShadowCount); set => Set(ref _bulbShadowCount, value, 1f, MaxBulbShadows); }

    /// <summary>How dark a shadow is (0 = invisible, 1 = the shadowed side gets only the ambient light).</summary>
    public static float ShadowStrength { get => _shadowStrength; set => Set(ref _shadowStrength, value, 0f, 1f); }

    /// <summary>Multiplier of the offset the shadow rays start from (1 = default). Raise it when surfaces show stripes, lower it when shadows detach from their objects.</summary>
    public static float ShadowBias { get => _shadowBias; set => Set(ref _shadowBias, value, 0.25f, 3f); }

    // ---------------------------------------------------------------- viewport (Scene Viewer only) ----------------------------------------------------------------

    private static bool _showPhysicsStart;

    /// <summary>
    /// The "Physics start pose" switch of the Scene Viewer's toolbar. On: every Physics effect is paused, so each physics clip is drawn (in the Scene Viewer, the 2D viewer and the render) where its own Position / Rotation put it, and can be edited there.
    /// Not saved: it is off again at the next start, so a forgotten switch never freezes the next session. Counts as a picture change, so frames are drawn again.
    /// </summary>
    public static bool ShowPhysicsStart { get => _showPhysicsStart; set => Set(ref _showPhysicsStart, value); }

    private static bool _showGrid = true, _showCanvasFrame = true, _showLightIcons = true, _showCameraGizmo = true;
    private static float _fieldOfView = 50f, _gizmoSize = 1f, _cullDistance;

    public static bool ShowGrid { get => _showGrid; set => Set(ref _showGrid, value); }
    public static bool ShowCanvasFrame { get => _showCanvasFrame; set => Set(ref _showCanvasFrame, value); }
    public static bool ShowLightIcons { get => _showLightIcons; set => Set(ref _showLightIcons, value); }

    /// <summary>Scene Viewer only: draws the camera clip as a camera with the frustum it films (what ends up in the final picture).</summary>
    public static bool ShowCameraGizmo { get => _showCameraGizmo; set => Set(ref _showCameraGizmo, value); }

    private static bool _actualSizeIcons = true;

    /// <summary>
    /// Scene Viewer only. On (the default): the speaker, the Light / Sun icon and the camera body are drawn at a real size in the scene (a speaker is 1 metre tall), so they shrink with distance
    /// and show how far away they are. Off: they keep the same size on the screen, whatever the distance.
    /// </summary>
    public static bool ActualSizeIcons { get => _actualSizeIcons; set => Set(ref _actualSizeIcons, value); }

    private static bool _listenerFollowsViewer;

    /// <summary>
    /// Whose ears the 3D speakers are heard through. Off (the default): the timeline's camera (the camera clip, or the default camera), which is what the exported video / audio uses.
    /// On: the Scene Viewer's own navigation camera, so flying through the room lets you hear it from where you stand (it stands still for the whole clip: the viewer camera is not animated).
    /// Only affects what is played in the editor; an export always uses the timeline's camera. Changes no picture.
    /// </summary>
    public static bool ListenerFollowsViewer
    {
        get => _listenerFollowsViewer;
        set
        {
            if (_listenerFollowsViewer == value)
                return;
            _listenerFollowsViewer = value;
            Touch(picture: false);
            SceneListener.OptionChanged(); // the audio plan has to be built again with the other listener
        }
    }

    private static bool _keepRendering, _uncapped;

    /// <summary>Scene Viewer only: no vsync. With <see cref="KeepRendering"/> the viewer then draws as fast as the GPU allows, to see what a setting costs. Changes no picture.</summary>
    public static bool UncappedFrameRate
    {
        get => _uncapped;
        set
        {
            if (_uncapped == value)
                return;
            _uncapped = value;
            Touch(picture: false);
        }
    }

    /// <summary>
    /// Scene Viewer only: never draw more frames per second than the monitor's refresh rate (vsync, plus a pacing guard in the frame loop). On by default; it is the
    /// opposite of <see cref="UncappedFrameRate"/> (which is what is saved), so older settings files keep working.
    /// </summary>
    public static bool CapFrameRate { get => !UncappedFrameRate; set => UncappedFrameRate = !value; }

    /// <summary>
    /// Scene Viewer only: draw the scene again on every display frame even while nothing moves or changes. Off (the default) the viewer only draws when something changed, so an idle viewer costs nothing.
    /// It changes no picture itself, so switching it does not rebuild anything.
    /// </summary>
    public static bool KeepRendering
    {
        get => _keepRendering;
        set
        {
            if (_keepRendering == value)
                return;
            _keepRendering = value;
            Touch(picture: false);
        }
    }

    /// <summary>
    /// Culling distance of the Scene Viewer's camera (world units, 0 = off): the camera's far clip plane, and objects that lie completely
    /// beyond it are not drawn at all, which saves draw calls. Scene Viewer only: the camera viewer / the final render is never culled.
    /// </summary>
    public static float CullDistance { get => _cullDistance; set => Set(ref _cullDistance, MathF.Round(value / 5f) * 5f, 0f, 10000f, picture: false); }

    /// <summary>Vertical field of view of the Scene Viewer's camera, degrees.</summary>
    public static float FieldOfView { get => _fieldOfView; set => Set(ref _fieldOfView, value, 20f, 100f, picture: false); }

    /// <summary>Size of the move / rotate / scale gizmo, 1 = normal.</summary>
    public static float GizmoSize { get => _gizmoSize; set => Set(ref _gizmoSize, value, 0.4f, 2.5f, picture: false); }

    // ---------------------------------------------------------------- snap steps ----------------------------------------------------------------

    private static float _snapMove = 0.25f, _snapRotate = 15f, _snapScale = 0.1f;

    public static float SnapMove { get => _snapMove; set => Set(ref _snapMove, value, 0.001f, 10f, picture: false); }
    public static float SnapRotate { get => _snapRotate; set => Set(ref _snapRotate, value, 0.1f, 180f, picture: false); }
    public static float SnapScale { get => _snapScale; set => Set(ref _snapScale, value, 0.001f, 2f, picture: false); }

    /// <summary>Puts every option back to its default.</summary>
    public static void Reset()
    {
        _ambient = (float)ScenePolicy.AmbientLevel;
        _specular = 1f;
        _shadows = true;
        _sunShadowType = ShadowType.RaytracedShadows;
        _lightShadowType = ShadowType.RaytracedShadows;
        _shadowSoftness = DefaultShadowSoftness;
        _shadowStrength = DefaultShadowStrength;
        _shadowBias = DefaultShadowBias;
        _rtShadowQuality = DefaultRtShadowQuality;
        _trueRayTracedShadows = false;
        _bulbShadows = true;
        _bulbShadowCount = DefaultBulbShadowCount;
        _contactHardening = true;
        _showGrid = _showCanvasFrame = _showLightIcons = true;
        _actualSizeIcons = true;
        ListenerFollowsViewer = false;
        _fieldOfView = 50f;
        _gizmoSize = 1f;
        _cullDistance = 0f;
        _snapMove = 0.25f;
        _snapRotate = 15f;
        _snapScale = 0.1f;
        Touch();
    }
}
