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

    /// <summary>
    /// The shadow map size handed to the renderer (no longer a Scene Settings option). The Sun's shadow map is exactly this many texels across (2048 = 16 MB of video memory);
    /// a Light's cube map is sized so one texel has the Sun's world size at the middle of the scene, which takes a few times more memory.
    /// </summary>
    public const int ShadowMapResolution = 2048;
    public const float DefaultShadowSoftness = 0.35f;
    public const float DefaultShadowStrength = 0.85f;
    public const float DefaultShadowBias = 1f;
    public const float DefaultShadowSmoothing = 0.5f;

    public const float DefaultShadowMaxDistance = 100f;
    public const float MinShadowMaxDistance = 5f;
    public const float MaxShadowMaxDistance = 1000f;

    /// <summary>Number of samples of the distance -> quality graph that are handed to the renderer (the graph itself has a few handles, see <see cref="ShadowCurve"/>).</summary>
    public const int ShadowCurvePoints = 33;

    /// <summary>Limits of the sun's shadow detail, in shadow texels per world unit (the graph's top = max, its bottom = min).</summary>
    public const float DefaultShadowMinResolution = 2f, DefaultShadowMaxResolution = 40f;
    public const float ShadowResolutionFloor = 0.25f, ShadowResolutionCeiling = 1000f;

    /// <summary>Lowest quality the renderer is given for a shadow (texels up to 20 times bigger than at the sharpest).</summary>
    public const float MinShadowCurveQuality = ShadowCurve.MinQuality;

    private static bool _shadows = true;
    private static bool _shadowAuto = true;
    private static float _shadowMaxDistance = DefaultShadowMaxDistance;
    private static float _shadowMinRes = DefaultShadowMinResolution, _shadowMaxRes = DefaultShadowMaxResolution;
    private static ShadowCurveHandle[] _shadowHandles = ShadowCurve.Default(); // the graph's handles, replaced as a whole on every change
    private static float[] _shadowCurve = ShadowCurve.Create(null).Sample(ShadowCurvePoints); // the same curve as samples for the renderer, replaced as a whole (the render thread reads it without a lock)
        private static float _shadowSoftness = DefaultShadowSoftness, _shadowStrength = DefaultShadowStrength, _shadowBias = DefaultShadowBias, _shadowSmoothing = DefaultShadowSmoothing;

    /// <summary>
    /// Shadows of 3D objects and imported models. One light casts them: the first Sun clip (or the default key light), otherwise the first Light clip, that has Cast Shadows on in its Light effect (this is the master switch).
    /// Needs a SceneRenderer.dll that has shadow support (see <c>SR_SetShadows</c>); an older one just draws no shadows.
    /// </summary>
    public static bool Shadows { get => _shadows; set => Set(ref _shadows, value); }

    /// <summary>
    /// Legacy: the shadow map used to follow the screen. The renderer ignores it now (the map size is fixed, so it never changes while navigating).
    /// Kept so old settings files and older callers still work; the Scene Settings window no longer shows it.
    /// </summary>
    public static bool ShadowAutoResolution { get => _shadowAuto; set => Set(ref _shadowAuto, value); }

    /// <summary>Width of the soft edge of a shadow: 0 = as sharp as the shadow map allows, 1 = very soft.</summary>
    public static float ShadowSoftness { get => _shadowSoftness; set => Set(ref _shadowSoftness, value, 0f, 1f); }

    /// <summary>Removes the pixelated staircase from shadow edges: the shadow filter is widened and the edge tightened back. 0 = off, 1 = strongest. Costs a few extra shadow lookups per pixel.</summary>
    public static float ShadowSmoothing { get => _shadowSmoothing; set => Set(ref _shadowSmoothing, value, 0f, 1f); }

    /// <summary>
    /// How far from the camera the Sun casts shadows, in world units. Farther receivers are lit and farther objects are not drawn into the shadow map; the shadow fades out over the last 15%.
    /// The sharpness of the shadows depends only on this, the shadow map size and <see cref="ShadowDistanceCurve"/>: never on how many objects the scene has.
    /// </summary>
    public static float ShadowMaxDistance { get => _shadowMaxDistance; set => Set(ref _shadowMaxDistance, value, MinShadowMaxDistance, MaxShadowMaxDistance); }

    /// <summary>
    /// The sharpest the Sun's shadow may be (the top of the graph), in shadow texels per world unit. A cap: a bigger shadow map does not make it sharper, it makes it reach farther.
    /// Always at least <see cref="ShadowMinResolution"/>.
    /// </summary>
    public static float ShadowMaxResolution
    {
        get => _shadowMaxRes;
        set
        {
            Set(ref _shadowMaxRes, value, ShadowResolutionFloor, ShadowResolutionCeiling);
            if (_shadowMinRes > _shadowMaxRes)
                Set(ref _shadowMinRes, _shadowMaxRes, ShadowResolutionFloor, ShadowResolutionCeiling);
        }
    }

    /// <summary>The coarsest shadow detail wanted (the bottom of the graph), in shadow texels per world unit. Never above <see cref="ShadowMaxResolution"/>.</summary>
    public static float ShadowMinResolution
    {
        get => _shadowMinRes;
        set
        {
            Set(ref _shadowMinRes, value, ShadowResolutionFloor, ShadowResolutionCeiling);
            if (_shadowMaxRes < _shadowMinRes)
                Set(ref _shadowMaxRes, _shadowMinRes, ShadowResolutionFloor, ShadowResolutionCeiling);
        }
    }

    /// <summary>
    /// The distance -> quality graph of the Sun's shadow as <see cref="ShadowCurvePoints"/> values 0.05..1 (1 = the sharpest), spaced evenly on the square root of the distance
    /// (0 = at the camera .. 1 = <see cref="ShadowMaxDistance"/>). This is what the renderer reads; the graph in the Scene Settings window edits <see cref="ShadowCurveHandles"/>.
    /// Only the SHAPE counts: the shadow map is always fully used, spread as the graph asks (near sharp, far coarse). A copy.
    /// </summary>
    public static float[] ShadowDistanceCurve => (float[])Volatile.Read(ref _shadowCurve).Clone();

    /// <summary>The handles of the distance -> quality graph (the first at the top left and the last at the bottom right, a few between). A copy.</summary>
    public static ShadowCurveHandle[] ShadowCurveHandles => (ShadowCurveHandle[])Volatile.Read(ref _shadowHandles).Clone();

    /// <summary>Replaces the handles of the graph. A list that is not valid is repaired (see <see cref="ShadowCurve.Sanitize"/>).</summary>
    public static void SetShadowCurveHandles(IReadOnlyList<ShadowCurveHandle> handles)
    {
        ShadowCurveHandle[] next = ShadowCurve.Sanitize(handles);
        if (MemoryExtensions.SequenceEqual<ShadowCurveHandle>(next.AsSpan(), Volatile.Read(ref _shadowHandles)))
            return;
        ApplyShadowHandles(next);
        Touch();
    }

    /// <summary>
    /// The sharpest shadow (texels per world unit) the fixed shadow map can give when ONE cascade covers the whole max distance. Anything asked above it cannot be delivered,
    /// and the renderer then coarsens it to this same value, so every request above it looks identical.
    /// </summary>
    public static float ReachableShadowResolution => MathF.Max(ShadowResolutionFloor, ((ShadowMapResolution / 2f) - 64f) / _shadowMaxDistance);

    /// <summary>
    /// The max resolution the renderer is given. Normally the setting itself. While the debug force is on, the whole range is scaled down to what the map can deliver
    /// (see <see cref="ReachableShadowResolution"/>), keeping the ratio between max and min: a flat graph at any height then renders at a visibly different resolution
    /// instead of every height above the reachable limit looking the same.
    /// </summary>
    public static float RendererShadowMaxResolution => _debugForceOn ? MathF.Min(_shadowMaxRes, ReachableShadowResolution) : _shadowMaxRes;

    /// <summary>The min resolution the renderer is given (scaled together with <see cref="RendererShadowMaxResolution"/> while the debug force is on).</summary>
    public static float RendererShadowMinResolution
    {
        get
        {
            if (!_debugForceOn || _shadowMaxRes <= 0f)
                return _shadowMinRes;
            float scale = MathF.Min(1f, ReachableShadowResolution / _shadowMaxRes);
            return Math.Max(1e-3f, _shadowMinRes * scale);
        }
    }

    /// <summary>Back to the default graph.</summary>
    public static void ResetShadowCurve()
    {
        ApplyShadowHandles(ShadowCurve.Default());
        Touch();
    }

    private static void ApplyShadowHandles(ShadowCurveHandle[] sanitized)
    {
        Volatile.Write(ref _shadowHandles, sanitized);
        RebuildShadowSamples();
    }

    /// <summary>Rebuilds the samples the renderer reads: the graph itself, or - while the debug force is on - one flat value (the graph's height at the forced distance) everywhere.</summary>
    private static void RebuildShadowSamples()
    {
        ShadowCurve curve = ShadowCurve.Create(Volatile.Read(ref _shadowHandles));
        float[] samples;
        if (_debugForceOn)
        {
            samples = new float[ShadowCurvePoints];
            Array.Fill(samples, Math.Max(ShadowCurve.MinQuality, curve.Eval(_debugForceDistance)));
        }
        else
        {
            samples = curve.Sample(ShadowCurvePoints);
        }
        Volatile.Write(ref _shadowCurve, samples);
    }

    // ---- debug: force the graph ----
    // Not saved and not part of Reset's defaults on purpose beyond switching it off: it is a tool to look at the resolution of one distance without walking there.

    private static bool _debugForceOn;
    private static float _debugForceDistance;

    /// <summary>Debug: when on, the whole shadow is rendered with the resolution the graph has at <see cref="DebugForceDistance"/>, whatever the real distance from the camera. Not saved.</summary>
    public static bool DebugForceOn
    {
        get => _debugForceOn;
        set
        {
            if (_debugForceOn == value)
                return;
            _debugForceOn = value;
            RebuildShadowSamples();
            Touch();
        }
    }

    /// <summary>Debug: the position on the graph, 0.0 (at the camera) .. 1.0 (at the max distance), that is forced while <see cref="DebugForceOn"/> is on. Not saved.</summary>
    public static float DebugForceDistance
    {
        get => _debugForceDistance;
        set
        {
            value = float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : _debugForceDistance;
            if (Math.Abs(value - _debugForceDistance) < 1e-5f)
                return;
            _debugForceDistance = value;
            if (!_debugForceOn)
                return;
            RebuildShadowSamples();
            Touch();
        }
    }

    /// <summary>How dark a shadow is (0 = invisible, 1 = the shadowed side gets only the ambient light).</summary>
    public static float ShadowStrength { get => _shadowStrength; set => Set(ref _shadowStrength, value, 0f, 1f); }

    /// <summary>Multiplier of the shadow bias (1 = default). Raise it when surfaces show stripes, lower it when shadows detach from their objects.</summary>
    public static float ShadowBias { get => _shadowBias; set => Set(ref _shadowBias, value, 0.25f, 3f); }

    // ---------------------------------------------------------------- viewport (Scene Viewer only) ----------------------------------------------------------------

    private static bool _showGrid = true, _showCanvasFrame = true, _showLightIcons = true;
    private static float _fieldOfView = 50f, _gizmoSize = 1f, _cullDistance;

    public static bool ShowGrid { get => _showGrid; set => Set(ref _showGrid, value); }
    public static bool ShowCanvasFrame { get => _showCanvasFrame; set => Set(ref _showCanvasFrame, value); }
    public static bool ShowLightIcons { get => _showLightIcons; set => Set(ref _showLightIcons, value); }

    /// <summary>
    /// Culling distance of the Scene Viewer's camera (world units, 0 = off): the camera's far clip plane, and objects (and shadow casters) that lie completely
    /// beyond it are not drawn at all, which saves draw calls and lets the shadow map cover less ground. Scene Viewer only: the camera viewer / the final render is never culled.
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
        _shadowAuto = true;
        _shadowSoftness = DefaultShadowSoftness;
        _shadowStrength = DefaultShadowStrength;
        _shadowBias = DefaultShadowBias;
        _shadowSmoothing = DefaultShadowSmoothing;
        _shadowMaxDistance = DefaultShadowMaxDistance;
        _shadowMinRes = DefaultShadowMinResolution;
        _shadowMaxRes = DefaultShadowMaxResolution;
        _debugForceOn = false;
        _debugForceDistance = 0f;
        ApplyShadowHandles(ShadowCurve.Default());
        _showGrid = _showCanvasFrame = _showLightIcons = true;
        _fieldOfView = 50f;
        _gizmoSize = 1f;
        _cullDistance = 0f;
        _snapMove = 0.25f;
        _snapRotate = 15f;
        _snapScale = 0.1f;
        Touch();
    }
}
