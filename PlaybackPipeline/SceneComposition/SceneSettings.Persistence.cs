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

    // Every field is optional so a file written by an older / newer build still loads (missing = default).
    private sealed class Data
    {
        public float? Ambient, Specular;
        public bool? Shadows, ShadowAutoResolution;
        public float? ShadowSoftness, ShadowSmoothing, ShadowStrength, ShadowBias;
        public float? ShadowMaxDistance, ShadowMinResolution, ShadowMaxResolution;
        public float[]? ShadowGraph; // the shadow resolution graph's handles as pairs: distance, quality, distance, quality ...
        public bool? ShowGrid, ShowCanvasFrame, ShowLightIcons;
        public float? FieldOfView, GizmoSize, CullDistance;
        public float? SnapMove, SnapRotate, SnapScale;
        public ViewDto? View;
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
            if (d.ShadowAutoResolution is { } auto) ShadowAutoResolution = auto;
            if (d.ShadowSoftness is { } softness) ShadowSoftness = softness;
            if (d.ShadowSmoothing is { } smoothing) ShadowSmoothing = smoothing;
            if (d.ShadowStrength is { } strength) ShadowStrength = strength;
            if (d.ShadowBias is { } bias) ShadowBias = bias;
            if (d.ShadowMaxDistance is { } maxDistance) ShadowMaxDistance = maxDistance;
            if (d.ShadowMaxResolution is { } maxRes) ShadowMaxResolution = maxRes;
            if (d.ShadowMinResolution is { } minRes) ShadowMinResolution = minRes;
            if (d.ShadowGraph is { Length: >= 4 } flat)
            {
                ShadowCurveHandle[] handles = new ShadowCurveHandle[flat.Length / 2];
                for (int i = 0; i < handles.Length; i++)
                    handles[i] = new ShadowCurveHandle(flat[2 * i], flat[(2 * i) + 1]);
                SetShadowCurveHandles(handles);
            }
            if (d.ShowGrid is { } grid) ShowGrid = grid;
            if (d.ShowCanvasFrame is { } frame) ShowCanvasFrame = frame;
            if (d.ShowLightIcons is { } icons) ShowLightIcons = icons;
            if (d.FieldOfView is { } fov) FieldOfView = fov;
            if (d.GizmoSize is { } gizmo) GizmoSize = gizmo;
            if (d.CullDistance is { } cull) CullDistance = cull;
            if (d.SnapMove is { } snapMove) SnapMove = snapMove;
            if (d.SnapRotate is { } snapRotate) SnapRotate = snapRotate;
            if (d.SnapScale is { } snapScale) SnapScale = snapScale;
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

    private static float[] FlattenHandles(ShadowCurveHandle[] handles)
    {
        float[] flat = new float[handles.Length * 2];
        for (int i = 0; i < handles.Length; i++)
        {
            flat[2 * i] = handles[i].Distance;
            flat[(2 * i) + 1] = handles[i].Quality;
        }
        return flat;
    }

    private static void WriteFile()
    {
        try
        {
            Data d = new()
            {
                Ambient = Ambient, Specular = Specular,
                Shadows = Shadows, ShadowAutoResolution = ShadowAutoResolution,
                ShadowSoftness = ShadowSoftness, ShadowSmoothing = ShadowSmoothing, ShadowStrength = ShadowStrength, ShadowBias = ShadowBias,
                ShadowMaxDistance = ShadowMaxDistance, ShadowMinResolution = ShadowMinResolution, ShadowMaxResolution = ShadowMaxResolution, ShadowGraph = FlattenHandles(ShadowCurveHandles),
                ShowGrid = ShowGrid, ShowCanvasFrame = ShowCanvasFrame, ShowLightIcons = ShowLightIcons,
                FieldOfView = FieldOfView, GizmoSize = GizmoSize, CullDistance = CullDistance,
                SnapMove = SnapMove, SnapRotate = SnapRotate, SnapScale = SnapScale,
                View = _view is { } v ? new ViewDto
                {
                    TargetX = v.TargetX, TargetY = v.TargetY, TargetZ = v.TargetZ, Yaw = v.Yaw, Pitch = v.Pitch, Distance = v.Distance,
                    Tool = v.Tool, Median = v.Median, Local = v.Local, Snap = v.Snap,
                } : null,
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
