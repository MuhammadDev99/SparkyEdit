namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using Newtonsoft.Json;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// What the Scene Viewer remembers besides the options: where its camera is and the state of its toolbar (tool, pivot, space, snapping). Stored together with the options.
/// <see cref="Tool"/> is the index of the viewer's tool (Move, Rotate, Scale, Pin, Origin).
/// </summary>
public readonly record struct SceneViewState(float TargetX, float TargetY, float TargetZ, float Yaw, float Pitch, float Distance, int Tool, bool Median, bool Local, bool Snap);

/// <summary>The camera pose the user stored with L in the Scene Viewer (K goes back to it). Kept in the settings file, so it survives a restart.</summary>
public readonly record struct ScenePose(float TargetX, float TargetY, float TargetZ, float Yaw, float Pitch, float Distance);

/// <summary>
/// Saving of <see cref="SceneSettings"/>: every option, the Scene Viewer's camera and its toolbar state go to <c>%AppData%/SparkyEdit/scene-settings.json</c>.
/// Loaded once, the first time anything touches <see cref="SceneSettings"/> (before the first window reads a value); saved a moment after the last change
/// (debounced, written to a temp file first) and once more on exit (<see cref="Flush"/>). A missing, unreadable or hand-edited-wrong file just means defaults.
/// </summary>
public static partial class SceneSettings
{
    private const int SaveDelayMs = 400;

    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SparkyEdit", "scene-settings.json");

    private static readonly object SaveLock = new();
    private static CancellationTokenSource? _pendingSave;
    private static SceneViewState? _view;
    private static ScenePose? _pose;

    // Every field is optional so a file written by an older / newer build still loads (missing = default).
    private sealed class Data
    {
        public float? Ambient, Specular;
        public bool? Shadows;
        public ShadowType? SunShadowType, LightShadowType;
        public float? ShadowSoftness, ShadowStrength, ShadowBias;
        public int? RtShadowQuality;
        public bool? TrueRayTracedShadows;
        public bool? BulbShadows, ContactHardeningShadows;
        public int? BulbShadowCount;
        public bool? ShowGrid, ShowCanvasFrame, ShowLightIcons, ShowCameraGizmo, ActualSizeIcons, KeepRendering, UncappedFrameRate, ListenerFollowsViewer;
        public float? FieldOfView, GizmoSize, CullDistance;
        public float? SnapMove, SnapRotate, SnapScale;
        public ViewDto? View;
        public PoseDto? Pose;
    }

    private sealed class PoseDto
    {
        public float TargetX, TargetY, TargetZ, Yaw, Pitch, Distance;
    }

    private sealed class ViewDto
    {
        public float TargetX, TargetY, TargetZ, Yaw, Pitch, Distance;
        public int Tool;
        public bool Median, Local, Snap;
    }

    static SceneSettings()
    {
        Load(); // before anybody subscribes to Changed: loading does not trigger a save
        Changed += () => ScheduleSave();
    }

    /// <summary>The Scene Viewer's camera and toolbar state as it was last remembered (null until it was ever moved / loaded).</summary>
    public static SceneViewState? View => _view;

    /// <summary>The camera pose stored with L (null = none stored yet).</summary>
    public static ScenePose? SavedPose => _pose;

    /// <summary>Stores the pose and writes the file right away (a few hundred bytes), so it is there after a restart even if the app is closed hard.</summary>
    public static void SavePose(ScenePose pose)
    {
        _pose = pose;
        Flush();
    }

    /// <summary>The Scene Viewer reports its camera and toolbar state every frame; only a real change is remembered and saved. Does not count as a settings change (nothing redraws).</summary>
    public static void RememberView(SceneViewState state)
    {
        if (_view is { } old && old == state)
            return;
        _view = state;
        ScheduleSave();
    }

    /// <summary>Writes right now, blocking. Used when the app closes so a change made a split second ago is not lost.</summary>
    public static void Flush()
    {
        lock (SaveLock)
        {
            _pendingSave?.Cancel();
            _pendingSave = null;
        }
        WriteFile();
    }

    private static void Load()
    {
        try
        {
            if (!File.Exists(FilePath))
                return;
            Data? d = JsonConvert.DeserializeObject<Data>(File.ReadAllText(FilePath));
            if (d == null)
                return;

            // Through the setters: they clamp every value, so a wrong number in the file cannot do harm
            if (d.Ambient is { } ambient) Ambient = ambient;
            if (d.Specular is { } specular) Specular = specular;
            if (d.Shadows is { } shadows) Shadows = shadows;
            if (d.SunShadowType is { } sunType && Enum.IsDefined(sunType)) SunShadowType = sunType;
            if (d.LightShadowType is { } lightType && Enum.IsDefined(lightType)) LightShadowType = lightType;
            if (d.ShadowSoftness is { } softness) ShadowSoftness = softness;
            if (d.RtShadowQuality is { } rtQuality) RtShadowQuality = rtQuality;
            if (d.TrueRayTracedShadows is { } trueRt) TrueRayTracedShadows = trueRt;
            if (d.BulbShadows is { } bulbShadows) BulbShadows = bulbShadows;
            if (d.ContactHardeningShadows is { } contactHardening) ContactHardeningShadows = contactHardening;
            if (d.BulbShadowCount is { } bulbCount) BulbShadowCount = bulbCount;
            if (d.ShadowStrength is { } strength) ShadowStrength = strength;
            if (d.ShadowBias is { } bias) ShadowBias = bias;
            if (d.ShowGrid is { } grid) ShowGrid = grid;
            if (d.ShowCanvasFrame is { } frame) ShowCanvasFrame = frame;
            if (d.ShowLightIcons is { } icons) ShowLightIcons = icons;
            if (d.ShowCameraGizmo is { } camGizmo) ShowCameraGizmo = camGizmo;
            if (d.ActualSizeIcons is { } actualIcons) ActualSizeIcons = actualIcons;
            if (d.ListenerFollowsViewer is { } listener) ListenerFollowsViewer = listener;
            if (d.KeepRendering is { } keep) KeepRendering = keep;
            if (d.UncappedFrameRate is { } uncapped) UncappedFrameRate = uncapped;
            if (d.FieldOfView is { } fov) FieldOfView = fov;
            if (d.GizmoSize is { } gizmo) GizmoSize = gizmo;
            if (d.CullDistance is { } cull) CullDistance = cull;
            if (d.SnapMove is { } snapMove) SnapMove = snapMove;
            if (d.SnapRotate is { } snapRotate) SnapRotate = snapRotate;
            if (d.SnapScale is { } snapScale) SnapScale = snapScale;
            if (d.Pose is { } pd)
            {
                ScenePose p = new(pd.TargetX, pd.TargetY, pd.TargetZ, pd.Yaw, pd.Pitch, pd.Distance);
                if (float.IsFinite(p.TargetX) && float.IsFinite(p.TargetY) && float.IsFinite(p.TargetZ) && float.IsFinite(p.Yaw) && float.IsFinite(p.Pitch) && float.IsFinite(p.Distance) && p.Distance > 0f)
                    _pose = p;
            }
            if (d.View is { } vd)
            {
                SceneViewState v = new(vd.TargetX, vd.TargetY, vd.TargetZ, vd.Yaw, vd.Pitch, vd.Distance, vd.Tool, vd.Median, vd.Local, vd.Snap);
                if (IsSane(v))
                    _view = v;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[SceneSettings] Could not load '{FilePath}': {ex.Message}");
        }
    }

    private static bool IsSane(SceneViewState v) =>
        float.IsFinite(v.TargetX) && float.IsFinite(v.TargetY) && float.IsFinite(v.TargetZ)
        && float.IsFinite(v.Yaw) && float.IsFinite(v.Pitch) && float.IsFinite(v.Distance) && v.Distance > 0f;

    private static void ScheduleSave()
    {
        CancellationTokenSource cts = new();
        lock (SaveLock)
        {
            _pendingSave?.Cancel();
            _pendingSave = cts;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(SaveDelayMs, cts.Token).ConfigureAwait(false);
                WriteFile();
            }
            catch (OperationCanceledException) { }
        });
    }

    private static void WriteFile()
    {
        try
        {
            Data d = new()
            {
                Ambient = Ambient, Specular = Specular,
                Shadows = Shadows,
                SunShadowType = SunShadowType, LightShadowType = LightShadowType,
                RtShadowQuality = RtShadowQuality,
                TrueRayTracedShadows = TrueRayTracedShadows,
                BulbShadows = BulbShadows, BulbShadowCount = BulbShadowCount, ContactHardeningShadows = ContactHardeningShadows,
                ShadowSoftness = ShadowSoftness, ShadowStrength = ShadowStrength, ShadowBias = ShadowBias,
                ShowGrid = ShowGrid, ShowCanvasFrame = ShowCanvasFrame, ShowLightIcons = ShowLightIcons, ShowCameraGizmo = ShowCameraGizmo, ActualSizeIcons = ActualSizeIcons, KeepRendering = KeepRendering, UncappedFrameRate = UncappedFrameRate, ListenerFollowsViewer = ListenerFollowsViewer,
                FieldOfView = FieldOfView, GizmoSize = GizmoSize, CullDistance = CullDistance,
                SnapMove = SnapMove, SnapRotate = SnapRotate, SnapScale = SnapScale,
                View = _view is { } v ? new ViewDto
                {
                    TargetX = v.TargetX, TargetY = v.TargetY, TargetZ = v.TargetZ, Yaw = v.Yaw, Pitch = v.Pitch, Distance = v.Distance,
                    Tool = v.Tool, Median = v.Median, Local = v.Local, Snap = v.Snap,
                } : null,
                Pose = _pose is { } sp ? new PoseDto { TargetX = sp.TargetX, TargetY = sp.TargetY, TargetZ = sp.TargetZ, Yaw = sp.Yaw, Pitch = sp.Pitch, Distance = sp.Distance } : null,
            };
            string json = JsonConvert.SerializeObject(d, Formatting.Indented);
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);

            // Write to a temp file first so a crash mid-write never leaves a half-written file.
            string temp = FilePath + ".tmp";
            lock (SaveLock)
            {
                File.WriteAllText(temp, json);
                File.Move(temp, FilePath, overwrite: true);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[SceneSettings] Could not save '{FilePath}': {ex.Message}");
        }
    }
}
