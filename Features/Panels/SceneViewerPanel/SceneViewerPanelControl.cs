namespace SparkyEdit.SceneViewerPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using SparkyEdit.AssetPanel;
using SparkyEdit.PlaybackPipeline.FrameScheduling;
using SparkyEdit.PlaybackPipeline.GpuRendering;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.ViewerPanel;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.Versioning;
using System.Text;
using System.Threading.Tasks;

/// <summary>
/// The Scene Viewer: a free camera (orbit / pan / zoom) inside the 3D world of the active timeline, like the Scene window of Unity. It fills its own window
/// completely and is ONE native surface: the pictures and meshes, the grid, the selection outlines, the transform gizmos, the corner pin cage, the marquee,
/// the toolbar and the info cards are all drawn by SceneRenderer.dll inside that surface (no Avalonia control sits on top of it).
///
/// It shows what the camera viewer (<see cref="CameraViewerWindow"/>, the final output) just decoded: the camera viewer publishes its pictures
/// (<see cref="VideoSurface.FramePresented"/>), this viewer draws the same textures again through its own camera, so nothing is decoded twice.
/// Edits go through the same scrub session the Effect Controls panel uses, so the timeline, the panel and undo all stay in sync.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class SceneViewerPanelControl : Border, IPanelShortcutHandler
{
    AppPanel IPanelShortcutHandler.Panel => AppPanel.SceneViewer;

    bool IPanelShortcutHandler.TryHandle(KeyEventArgs e) => HandleTextKey(e) || HandleKey(e.Key, e.KeyModifiers);
    private static readonly Vector3 ClearColorDark = new(0x12 / 255f, 0x12 / 255f, 0x14 / 255f); // #121214, like the reference
    private static readonly Vector3 ClearColorLight = new(0xf4 / 255f, 0xf4 / 255f, 0xf6 / 255f); // #f4f4f6, light mode viewport
    private static Vector3 ClearColor => global::SparkyEdit.Themes.ThemeColors.IsLight ? ClearColorLight : ClearColorDark;
    private const float GridY = -1f;       // the floor: the bottom edge of the canvas
    private const int HudToolbar = 0, HudMore = 1, HudSnap = 3, HudTip = 4, HudStats = 5;

    private readonly VideoSurface _surface;
    private readonly SceneCamera _cam = new();
    private readonly ViewGeometry _geo0 = new(), _geo1 = new();
    private readonly SceneHud _hud = new();

    private TopLevel? _topLevel;
    private bool _running;

    // ---- what the camera viewer showed last (worker thread writes, UI thread reads) ----
    private readonly object _mirrorLock = new();
    private Dictionary<string, (LayerPicture Picture, PrimitiveShape? Mesh, ModelData? Model, ModelTextureFilter ModelFilter, ParticleCloud? Cloud, ParticleEmitter? Emitter)> _mirror = [];
    private int _mirrorVersion;

    // ---- change detection ----
    private int _lastSceneSig;
    private int _lastGeoSig;
    private bool _focusPending;           // frame the selected clips on the next frame (set by RequestFocusOnSelection)
    private bool _needFull = true;        // the renderer has not drawn the world yet (new renderer / new window)
    private bool _geoUploaded;
    private string _toolbarKey = string.Empty;
    private float _hudScale;

    // ---- the scene ----
    private RenderScene? _world;
    private PlaybackPipeline.SceneComposition.SceneCamera? _cameraClip; // the camera clip at the playhead (null = none), drawn as the camera gizmo (this file's SceneCamera is the free camera)
    private bool _cameraClipSelected;
    private int _frame;
    private double _canvasWorldW = 2.0 * 16 / 9, _canvasWorldH = ScenePolicy.CanvasWorldHeight;
    private int _canvasPxW = 1920, _canvasPxH = 1080;
    private readonly List<Item> _items = [];
    private readonly List<Item> _sel = [];
    private readonly List<RenderItem> _renderItems = [];
    private readonly HashSet<string> _modelLoads = new(StringComparer.OrdinalIgnoreCase);

    // Custom worlds with real 3D content (contract output "geometry"): frames still being asked of the worker, the last world shown per clip (kept on screen while the next frame loads), and a counter the scene hash watches so a finished frame redraws.
    private readonly HashSet<string> _worldLoads = new(StringComparer.Ordinal);
    private readonly Dictionary<int, SparkyEdit.PlaybackPipeline.VideoAndImageDecoding.CustomWorldFrame> _lastWorlds = [];
    private int _customWorldVersion;

    /// <summary>What a light clip is. A Sun and a Light asset are not layers (see <see cref="ClipResolver"/>), so they have no picture: the viewer gives them an icon and gizmos instead.</summary>
    private enum LightKind { None, Sun, Bulb }

    /// <summary>One clip that can be picked and edited: it sits directly on the active timeline and has a picture, a mesh or is a light.</summary>
    private sealed class Item
    {
        public LightKind Light { get; init; }
        public bool IsLight => Light != LightKind.None;
        public bool IsCamera { get; init; }             // the camera clip: no picture, a gizmo (see BuildCameraGizmo); it moves and turns, it has no scale
        public bool IsSpeaker { get; init; }            // an audio clip whose Transform "3D" switch is on: a speaker in the room (see BuildSpeakerIcons); it moves and turns, it has no scale
        public Vector3 PosOffset { get; init; }         // where Pos is from the Position parameter (a camera stands its distance in front of the canvas)
        public required Clip Clip { get; init; }
        public required RenderLayer Layer { get; init; }
        public required bool ThreeD { get; init; }
        public required bool IsMesh { get; init; }
        public bool Sphere { get; init; }               // a built-in sphere (its outline is a circle, not a box)
        public required int Local { get; init; }
        public required Vector3 Pos { get; init; }      // where the pivot (the anchor) is in the world
        public required Matrix4x4 Rot { get; init; }    // its turn, as the clip's Transform builds it
        public required Matrix4x4 Box { get; init; }    // unit box (mesh) / unit quad (picture) -> world
        public required double LayerW { get; init; }    // the clip's own size in world units (what the Anchor percentages are of)
        public required double LayerH { get; init; }
    }

    private static IEffectCommands Commands => global::SparkyEdit.TimelinePanel.Features.EffectCommands.Instance;

    public SceneViewerPanelControl()
    {
        Background = global::SparkyEdit.Themes.ThemeColors.Neutral[0];
        _surface = new VideoSurface { PublishesFrames = false, FocusPanel = AppPanel.SceneViewer };
        _surface.StateChanged += OnSurfaceStateChanged;
        // (every handler is timed for the stutter log: a handler that takes more than 5 ms is logged, see NavSlow)
        _surface.OnPress = p => { double t = NavHandlerBegin(); bool r = OnPress(p); NavSlow("mouse press", t); return r; };
        _surface.OnMove = p => { double t = NavHandlerBegin(); OnMove(p); NavSlow("mouse move", t); };
        _surface.OnRelease = p => { double t = NavHandlerBegin(); OnRelease(p); NavSlow("mouse release", t); };
        _surface.OnCaptureLost = OnCaptureLost;
        _surface.OnLeave = OnLeave;
        _surface.OnButton = (b, down, p) => { double t = NavHandlerBegin(); OnButton(b, down, p); NavSlow($"mouse button {b} {(down ? "down" : "up")}", t); };
        _surface.OnWheel = (notches, _) => { double t = NavHandlerBegin(); OnWheel(notches); NavSlow("wheel", t); };
        Child = _surface;

        // Where the camera was and how the toolbar was set when the viewer was last used (this run or the last one)
        if (SceneSettings.View is { } v)
        {
            Vector3 savedTarget = new(v.TargetX, v.TargetY, v.TargetZ); // no distance limit from the origin, only a guard against a corrupt value
            if (float.IsFinite(savedTarget.X) && float.IsFinite(savedTarget.Y) && float.IsFinite(savedTarget.Z))
                _cam.Target = savedTarget;
            _cam.Yaw = v.Yaw;
            _cam.Pitch = Math.Clamp(v.Pitch, -1.55f, 1.55f);
            _cam.Distance = Math.Clamp(v.Distance, 0.15f, SceneCamera.MaxDistance);
            _tool = Enum.IsDefined(typeof(Tool), v.Tool) ? (Tool)v.Tool : Tool.Move;
            _median = v.Median;
            _local = v.Local;
            _snap = v.Snap;
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        PanelShortcuts.Register(this);
        VideoSurface.FramePresented += OnFramePresented;
        TimelineEditor.OnChange += OnTimelineChanged;
        global::SparkyEdit.Themes.ThemeColors.Changed += OnThemeChanged;
        _needFull = true;
        _topLevel = TopLevel.GetTopLevel(this);
        if (_topLevel != null)
        {
            _topLevel.AddHandler(InputElement.KeyDownEvent, OnTopLevelKeyDown, RoutingStrategies.Tunnel);
            _topLevel.AddHandler(InputElement.KeyUpEvent, OnTopLevelKeyUp, RoutingStrategies.Tunnel, handledEventsToo: true);
            if (_topLevel is Window window)
                window.Deactivated += OnTopLevelDeactivated;
            _running = true;
            _topLevel.RequestAnimationFrame(OnAnimationFrame);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _running = false;
        PanelShortcuts.Unregister(this);
        BenchCancel("the Scene Viewer was closed");
        VideoSurface.FramePresented -= OnFramePresented;
        TimelineEditor.OnChange -= OnTimelineChanged;
        global::SparkyEdit.Themes.ThemeColors.Changed -= OnThemeChanged;
        AbortDrag();
        ReleaseKeys();
        SetTextMode(false); // the typing on the picture is over with the window
        SceneListener.Clear(); // no navigation camera any more: the 3D speakers go back to the timeline's camera
        if (_topLevel != null)
        {
            _topLevel.RemoveHandler(InputElement.KeyDownEvent, OnTopLevelKeyDown);
            _topLevel.RemoveHandler(InputElement.KeyUpEvent, OnTopLevelKeyUp);
            if (_topLevel is Window window)
                window.Deactivated -= OnTopLevelDeactivated;
            _topLevel = null;
        }
        lock (_mirrorLock)
            _mirror = [];
        base.OnDetachedFromVisualTree(e);
    }

    private void OnTopLevelKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || !IsEffectivelyVisible || _topLevel == null)
            return;
        if (_topLevel.FocusManager?.GetFocusedElement() is TextBox)
            return;

        bool activeInteraction = _mode != Mode.None || _modal != ModalKind.None || _drag != null;
        bool ownsWindow = _topLevel is not MainWindow
            && _topLevel.FocusManager?.GetFocusedElement() is null or Window or SceneViewerPanelControl or VideoSurface;
        if (!activeInteraction && SparkyContext.FocusedPanel != AppPanel.SceneViewer && !ownsWindow)
            return;

        if (HandleTextKey(e) || HandleKey(e.Key, e.KeyModifiers))
            e.Handled = true;
    }

    private void OnTopLevelKeyUp(object? sender, KeyEventArgs e) => HandleKeyUp(e.Key, e.KeyModifiers);

    private void OnTopLevelDeactivated(object? sender, EventArgs e) => ReleaseKeys();

    private void OnAnimationFrame(TimeSpan now)
    {
        if (!_running)
            return;
        if (_benchOn)
            BenchTick(); // the benchmark (F8) decides what is drawn this frame; it never touches the camera
        // The camera flies for the REAL time that passed (our own clock, see AdvanceFly), not for the animation timestamp. While it moves only the camera is
        // redone: rebuilding the whole scene (clips resolved, scene built, hashed) on every display frame is what made the flight stutter. The scene is
        // rebuilt as before whenever the camera is still, and during a flight as soon as the playhead moves (playback keeps running under the viewer).
        if (!_flyLoop)
        {
            bool flying = AdvanceFly();
            if (SparkyEdit.ViewerPanel.LockProbe.On)
                SparkyEdit.ViewerPanel.LockProbe.SceneSkip(-1);

            if (!ScrubThrottled(flying))
                Frame(cameraOnly: CameraOnlyFrame(flying));
            else
            {
                if (SparkyEdit.ViewerPanel.LockProbe.On)
                    SparkyEdit.ViewerPanel.LockProbe.SceneSkip(2);
            }

            if (flying || SceneSettings.KeepRendering)
                StartFlyLoop(); // from here on the flight draws itself, paced by the display (see FlyTick)
        }
        _topLevel?.RequestAnimationFrame(OnAnimationFrame);
    }

    // The render lock is ONE lock for the camera viewer's worker and this viewer. While the playhead is scrubbed the worker publishes a new picture up to ~150 times a
    // second and every one of them changes what this viewer shows. A draw of this viewer holds that lock for its whole length (the draw calls AND the Present), and while
    // it does, the worker cannot show the next scrubbed picture: every draw here costs the camera viewer that many milliseconds of its frame rate, and it also runs on the UI
    // thread inside the display callback that paces the camera viewer's own ticks. So while scrubbing this viewer is on a BUDGET, not on a fixed rate:
    //   - it never waits for the lock (a busy lock = this frame is skipped, nothing was built yet, see ScrubThrottled)
    //   - it holds the lock for at most ScrubMaxLockShare of the time: the gap between two draws is at least (how long the last draw held the lock) / ScrubMaxLockShare,
    //     so a cheap draw follows the playhead at the display rate and an expensive one (a Present that waits for the display, a heavy scene) backs off instead of halving the camera viewer.
    private const double ScrubMinFrame = 1.0 / 240.0;    // while scrubbing, this viewer follows the playhead as fast as the display allows (the budget below lowers it when a draw is slow)
    private const double ScrubMaxFrame = 0.25;           // ... and at least 4 Hz, however expensive its draws are
    private const double ScrubMaxLockShare = 0.40;       // the share of the shared render lock this viewer may take while the playhead is scrubbed
    private const int LockWaitMs = 4;                    // how long a draw of this viewer waits for the shared render lock on the UI thread
    private double _holdEma;                             // smoothed seconds the last draws held the render lock (the draw calls and the Present)
    private double _retryAt;                             // clock time before which a scrub frame is not tried again after the lock was busy

    /// <summary>
    /// True when this display frame should be skipped because the playhead is being scrubbed and this viewer has used its share of the shared render lock, or the lock
    /// was busy a moment ago. Checked BEFORE the scene is resolved and built, so a skipped frame costs the UI thread nothing. Never while flying or dragging.
    /// </summary>
    private bool ScrubThrottled(bool flying)
    {
        // There is no shared render lock to protect any more: this viewer posts its frame to the render thread and goes on, a newer frame replaces one that has not been
        // drawn yet, and the render thread alternates between this viewer's frames and the camera viewer's, so neither can starve the other.
        return false;
    }

    private void OnSurfaceStateChanged()
    {
        // A new renderer holds nothing: draw the whole world and send every HUD picture again
        _needFull = true;
        _geoUploaded = false;
        _hud.Toolbar.Upload = _hud.More.Upload = _hud.SnapBar.Upload = _hud.Tip.Upload = _hud.Stats.Upload = true;
    }

    private void OnThemeChanged()
    {
        _needFull = true;
        _geoUploaded = false;
        _toolbarKey = string.Empty;
        _statsBuiltOnce = false;
    }

    /// <summary>The scene viewer owns the keyboard once it was clicked: the native window took the Win32 focus, so give it back to Avalonia (the window's key handler).</summary>
    private void TakeKeyboard() => Avalonia.Threading.Dispatcher.UIThread.Post(() => TopLevel.GetTopLevel(this)?.Focus());

    /// <summary>
    /// Frames the selected clips (what F does), on the next frame. Used by the timeline's "Focus in Scene Viewer": the selection and the scene are read
    /// when the frame runs, so it also works right after the window was opened. Does nothing when no selected clip is in the scene at the playhead.
    /// </summary>
    public void RequestFocusOnSelection()
    {
        _focusPending = true;
        _needFull = true; // the clips are resolved again, so the selection the frame reads is the current one
    }

    // ---------------------------------------------------------------- mirror of the camera viewer ----------------------------------------------------------------

    /// <summary>The key that says "this is the same layer" in the camera viewer's scene and in this viewer's own scene: the clip and the chain of sequence clips it sits in (each clip id is unique, so the frame is not needed).</summary>
    private static string KeyOf(RenderLayer layer)
    {
        ResolvedLayer s = layer.Source;
        if (s.Parents is not { Count: > 0 } parents)
            return s.Clip.Id.ToString();
        StringBuilder sb = new();
        sb.Append(s.Clip.Id);
        foreach (ParentClip parent in parents)
            sb.Append('/').Append(parent.Clip.Id);   // NOT the parent's frame: the two viewers rarely show the same frame while scrubbing, a key with it never matched and the nested layer was skipped (flicker)
        return sb.ToString();
    }

    // Worker / presenter thread, inside the render lock: only copy
    private void OnFramePresented(RenderScene? scene, IReadOnlyList<RenderItem> items)
    {
        Dictionary<string, (LayerPicture Picture, PrimitiveShape? Mesh, ModelData? Model, ModelTextureFilter ModelFilter, ParticleCloud? Cloud, ParticleEmitter? Emitter)> map = [];
        if (scene != null)
        {
            for (int i = 0; i < items.Count; i++)
                map[KeyOf(items[i].Layer)] = (items[i].Picture, items[i].Mesh, items[i].Model, items[i].ModelFilter, items[i].Cloud, items[i].Emitter);
        }
        lock (_mirrorLock)
        {
            _mirror = map;
            _mirrorVersion++;
        }
    }

    // ---------------------------------------------------------------- one frame ----------------------------------------------------------------

    private static readonly bool s_diagNoScrub = Environment.GetEnvironmentVariable("SPARKYEDIT_DIAG_SCENEVIEW_SKIP_SCRUB") == "1";

    private static int ViewFrame(Timeline timeline, TimelineContext context)
        => context.ActiveState is { IsScrubbing: true } state ? state.PlayheadFramePreview : timeline.PlayheadPosition;

    /// <summary>True when the playhead is not on the frame the scene was built for (playback or a scrub): the clips have to be resolved again.</summary>
    private bool PlayheadMoved()
    {
        TimelineContext context = TimelineContext.Instance;
        Timeline? timeline = context.ActiveTimeline;
        return timeline != null && ViewFrame(timeline, context) != _frame;
    }

    /// <summary>
    /// Works out the scene, and draws it when anything changed. UI thread. Called every display frame and while the mouse works.
    /// <paramref name="cameraOnly"/>: only the camera moved (orbit, pan, zoom), so the clips, the world and the pictures are taken as they were drawn last
    /// time and only the camera, the lines drawn over the scene and the HUD are redone. This is what keeps a fast drag at full frame rate.
    /// </summary>
    private void Frame(bool cameraOnly = false)
    {
        if (s_diagNoScrub && TimelineContext.Instance.ActiveState is { IsScrubbing: true })
            return; // EXPERIMENT (GPU 3D while scrubbing): SPARKYEDIT_DIAG_SCENEVIEW_SKIP_SCRUB=1
        // An export is rendering through the shared device: this viewer draws nothing until it is done (it would take the render lock and the GPU
        // from the export on every display frame). The world is drawn in full again afterwards.
        if (SparkyEdit.Features.ExportJob.IsRunning)
        {
            _needFull = true;
            return;
        }
        // Every caller (mouse orbit / pan / zoom / wheel, the display loop, the fly loop, gizmo drags) goes through here, so this is where the stutter log measures
        double frameStart = _clock.Elapsed.TotalSeconds;
        long allocStart = GC.GetAllocatedBytesForCurrentThread();
        NavFrameBegin(frameStart);
        FrameImpl(cameraOnly);
        if (_benchOn)
            BenchRecord(frameStart, allocStart);
        NavFrameEnd(frameStart, allocStart, cameraOnly);
        SparkyEdit.Dev.Perf.PerfRecorder.Frame("SceneViewer", (_clock.Elapsed.TotalSeconds - frameStart) * 1000.0);
    }

    private void FrameImpl(bool cameraOnly)
    {
        ConsumeFrameResult();
        if (_surface.State != SurfaceState.Ready)
            return;
        (int pw, int ph) = _surface.PixelSize;
        if (pw <= 0 || ph <= 0)
            return;
        float scale = _surface.PixelScale;
        _cam.Width = pw;
        _cam.FovDegrees = SceneSettings.FieldOfView;
        _cam.CullDistance = SceneSettings.CullDistance;
        _cam.Height = ph;

        {
            // the 3D audio listener, when Settings > "Listener follows the Scene Viewer camera" is on: the navigation camera's eye and its right vector
            Matrix4x4 view = _cam.View;
            SceneListener.Publish(_cam.Eye, new Vector3(view.M11, view.M21, view.M31));
        }

        // Remember the camera and the toolbar (saved a moment after the last change, and on exit)
        SceneSettings.RememberView(new SceneViewState(_cam.Target.X, _cam.Target.Y, _cam.Target.Z, _cam.Yaw, _cam.Pitch, _cam.Distance, (int)_tool, _median, _local, _snap));

        // Esc (or anything else that ended the scrub session) cancels a drag in progress
        if ((_drag != null || _poseDrag != null) && SessionManager.Instance.Current is not EffectScrubSession)
            AbortDrag();

        bool rebuild = !cameraOnly || _world == null || _needFull;
        Dictionary<string, (LayerPicture Picture, PrimitiveShape? Mesh, ModelData? Model, ModelTextureFilter ModelFilter, ParticleCloud? Cloud, ParticleEmitter? Emitter)> mirror = _mirror;
        int sceneSig = _lastSceneSig;
        bool sceneChanged = false;
        if (rebuild)
        {
            // 1. the world at the playhead, with the value being dragged substituted (nothing is written to the clips until release)
            TimelineContext context = TimelineContext.Instance;
            Timeline? timeline = context.ActiveTimeline;
            EffectScrubSession? scrub = SessionManager.Instance.Current as EffectScrubSession;
            _items.Clear();
            _world = null;
            _cameraClip = null;
            _cameraClipSelected = false;
            if (timeline != null)
            {
                _frame = ViewFrame(timeline, context);
                ResolveResult resolved = ClipResolver.Resolve(timeline, _frame);
                // The camera clip is ignored here: this view has its own free camera and shows (and edits) the world itself
                _world = SceneBuilder.Build(resolved, _frame, timeline.Width, timeline.Height, scrub, useCameraClip: false);
                _canvasWorldH = ScenePolicy.CanvasWorldHeight;
                _canvasWorldW = ScenePolicy.CanvasWorldHeight * Math.Max(1, timeline.Width) / Math.Max(1, timeline.Height);
                _canvasPxW = Math.Max(1, timeline.Width);
                _canvasPxH = Math.Max(1, timeline.Height);
                // The camera clip is not in the world (see above), but where it stands and what it films is drawn as a gizmo, and the gizmo can be moved and turned
                _cameraClip = SceneBuilder.CameraOf(resolved, _frame, timeline.Width, timeline.Height, scrub);
                _cameraClipSelected = resolved.ActiveCamera is { } activeCamera && activeCamera.Clip.SelectType != ClipSelectType.None;
                BuildItems(_world, resolved, scrub);
            }
            _sel.Clear();
            foreach (Item item in _items)
            {
                if (item.Clip.SelectType != ClipSelectType.None && !item.Clip.IsViewLocked)
                    _sel.Add(item); // (a clip locked in the viewers has no gizmo, even when it is selected in the timeline)
            }

            // "Focus in Scene Viewer" (timeline context menu): frame the clips that are selected NOW, with the scene just rebuilt
            if (_focusPending)
            {
                _focusPending = false;
                if (_sel.Count > 0 || _cloudPath != null)
                    FocusSelection();
            }

            // A different selection starts a new group box (axis aligned); rotating the group then turns the box with it
            UpdateCloud(); // a selected video clip with a solved camera: its point cloud and camera are drawn, and the view flies into the camera
            string selKey = string.Join(',', _sel.Select(i => i.Clip.Id).OrderBy(id => id)); // the SET of clips: their order in the scene may change when they move
            if (selKey != _selKey)
            {
                _selKey = selKey;
                _pinSet.Clear();
                ResetGroupBox();
            }

            int mirrorVersion;
            lock (_mirrorLock)
            {
                mirror = _mirror;
                mirrorVersion = _mirrorVersion;
            }

            // 2. did the pictures / matrices change?
            HashCode sceneHash = new();
            sceneHash.Add(mirrorVersion);
            sceneHash.Add(SceneSettings.Version);
            sceneHash.Add(global::SparkyEdit.Themes.ThemeColors.IsLight);
            sceneHash.Add(_world?.Layers.Count ?? 0);
            sceneHash.Add(_cameraClip);
            sceneHash.Add(_cameraClipSelected);
            sceneHash.Add(_canvasPxW);
            sceneHash.Add(_canvasPxH);
            sceneHash.Add(_emitDrag?.Current); // an emitter being shaped: the plume is built again for every mouse move
            if (_world != null)
            {
                foreach (SceneLight light in _world.Environment.Lights)
                    sceneHash.Add(light); // a light clip moved / appeared
                foreach (RenderLayer l in _world.Layers)
                {
                    sceneHash.Add(l.Model);
                    sceneHash.Add(l.MeshWorld);
                    sceneHash.Add(l.ParticleWorld);
                    sceneHash.Add(l.CustomWorld);                // a world with real 3D content: it moved, or it is another frame of it
                    sceneHash.Add(l.Source.Custom?.Frame);
                    sceneHash.Add(_customWorldVersion);          // a frame finished loading in the background
                    sceneHash.Add(l.Opacity);
                    sceneHash.Add(l.Unlit);
                    sceneHash.Add(l.PbrMaterial?.Version ?? 0);
                    sceneHash.Add(l.Pose); // a bone turned (a drag, or a keyframed pose at another frame)
                    if (l.MeshPin != null)
                    {
                        foreach (Vector3 v in l.MeshPin)
                            sceneHash.Add(v);
                    }
                }
            }
            foreach (Item item in _items)
            {
                if (item.IsSpeaker)
                {
                    sceneHash.Add(item.Clip.Id); // a speaker moved / turned / appeared (it is not a layer, so the layers above do not see it)
                    sceneHash.Add(item.Pos);
                    sceneHash.Add(item.Rot);
                }
            }
            sceneSig = sceneHash.ToHashCode();
            sceneChanged = _needFull || sceneSig != _lastSceneSig;
        }

        // 3. did what is drawn on top (grid, gizmos, outlines, marquee, the Motion Path tool's paths) change?
        UpdatePathTrails();
        HashCode geoHash = new();
        geoHash.Add(PathGeoSignature());
        geoHash.Add(ParticleGeoSignature());
        geoHash.Add(PoseGeoSignature());
        geoHash.Add(_cam.Signature);
        geoHash.Add(SceneSettings.Version);
        geoHash.Add(SceneSettings.GizmoSize);
        geoHash.Add(global::SparkyEdit.Themes.ThemeColors.IsLight);
        geoHash.Add(sceneSig);
        geoHash.Add(_tool);
        geoHash.Add(_median);
        geoHash.Add(_local);
        geoHash.Add(_snap);
        geoHash.Add(_hoverHandle);
        geoHash.Add(_drag != null);
        geoHash.Add(_drag?.Handle ?? -2);
        geoHash.Add(_mode);
        geoHash.Add(_pinSel);
        geoHash.Add(_pinSet.Count == 0 ? string.Empty : string.Join(',', _pinSet.OrderBy(i => i))); // (no garbage every frame while there is no pin set)
        geoHash.Add(_groupRot);
        geoHash.Add(_dragRot);
        geoHash.Add(_marqueeEnd);
        geoHash.Add(_shiftHeld);
        geoHash.Add(_originSnap);
        geoHash.Add(CloudSignature());
        foreach (Item item in _sel)
            geoHash.Add(item.Clip.Id);
        int geoSig = geoHash.ToHashCode();
        bool geoChanged = !_geoUploaded || geoSig != _lastGeoSig;

        bool hudChanged = UpdateHud(pw, ph, scale);
        hudChanged |= UpdateStats(pw, scale);
        _navBuild = _clock.Elapsed.TotalSeconds - _navT0; // resolving the clips, building the scene, hashing everything to see what changed
        bool keepRendering = SceneSettings.KeepRendering; // Settings > Viewport > Keep rendering when idle: draw every display frame even when nothing changed
        if (!sceneChanged && !geoChanged && !hudChanged && !_benchForceDraw && !keepRendering)
        {
            if (SparkyEdit.ViewerPanel.LockProbe.On)
                SparkyEdit.ViewerPanel.LockProbe.SceneSkip(0);
            return;
        }

        double geoT0 = _clock.Elapsed.TotalSeconds;
        if (geoChanged || sceneChanged)
            BuildGeometry(pw, ph);
        _navGeo = _clock.Elapsed.TotalSeconds - geoT0;

        double itemsT0 = _clock.Elapsed.TotalSeconds;
        if (sceneChanged)
            BuildRenderItems(mirror);
        _navItems = _clock.Elapsed.TotalSeconds - itemsT0;

        // 4. hand the frame to the render thread. Everything it needs is COPIED into the packet (the lines, the list of pictures, the HUD changes), so this thread goes on
        // at once and never waits for the GPU. A packet that the render thread has not taken yet is merged into this one (see SceneFramePacket.MergeFrom).
        bool full = sceneChanged;
        bool uploadGeo = geoChanged || sceneChanged;
        SceneFramePacket packet = new()
        {
            ViewProj = _cam.ViewProjection,
            Eye = _cam.Eye,
            ClearColor = ClearColor,
            CullDistance = SceneSettings.CullDistance,
            Uncapped = SceneSettings.UncappedFrameRate,
            Full = full,
            Items = full ? _renderItems.ToArray() : null,
            Environment = full ? _world?.Environment : null,
            UploadGeo = uploadGeo,
            Toolbar = HudOp.Take(_hud.Toolbar),
            More = HudOp.Take(_hud.More),
            Snap = HudOp.Take(_hud.SnapBar),
            Stats = HudOp.Take(_hud.Stats),
            Tip = HudOp.Take(_hud.Tip),
            CountForStats = sceneChanged || geoChanged || _benchForceDraw || keepRendering,
        };
        if (uploadGeo)
        {
            packet.Geo0 = SceneFramePacket.CopyGeometry(_geo0);
            packet.Geo0Count = _geo0.Count;
            packet.Geo1 = SceneFramePacket.CopyGeometry(_geo1);
            packet.Geo1Count = _geo1.Count;
        }
        PostFrame(packet);

        _navDrew = true;
        _navFull = full;
        _drawAt = _clock.Elapsed.TotalSeconds;
        _lastSceneSig = sceneSig;
        _lastGeoSig = geoSig;
        _needFull = false;
        _geoUploaded = true;
    }

    private static void PushHud(DiligentRenderer r, int id, HudImage image)
    {
        if (!image.Present)
        {
            if (image.Remove)
            {
                r.SetHud(id, null, 0, 0, 0, 0); // width 0: the renderer drops the picture
                image.Remove = false;
            }
            return;
        }
        if (image.Upload)
            r.SetHud(id, image.Pixels, image.Width, image.Height, image.X, image.Y);
        else if (image.Moved)
            r.SetHud(id, null, image.Width, image.Height, image.X, image.Y);
        image.Upload = false;
        image.Moved = false;
    }

    /// <summary>
    /// The render item of a custom world clip with real 3D content. Taken from the host's frame cache when the frame was already rendered; otherwise the worker is asked on a background task (never on this thread)
    /// and the frame is drawn as soon as it arrives. Until then the last frame of this clip stays on screen. Null when the renderer cannot draw meshes (the flat picture path then applies).
    /// </summary>
    private RenderItem? TryCustomWorldItem(RenderLayer drawn)
    {
        if (drawn.Source.Custom is not { } req || !DiligentRenderer.MeshSupported || !DiligentRenderer.ModelSupported)
            return null;
        var host = SparkyEdit.PlaybackPipeline.VideoAndImageDecoding.CustomClipHost.Instance;
        int owner = drawn.Source.Clip.Id;
        if (host.TryGetWorld(req.Manifest, req.Frame, req.Width, req.Height, req.Params, out var world, geometryOnly: true))
        {
            _lastWorlds[owner] = world;
            return world.IsEmpty ? new RenderItem(drawn, default) : new RenderItem(drawn, default, World: world);
        }

        string key = $"{req.Manifest.ManifestPath}|{req.Frame}|{req.Width}x{req.Height}|{req.Params.ToString(Newtonsoft.Json.Formatting.None)}";
        if (_worldLoads.Count < 2 && _worldLoads.Add(key))
        {
            _ = Task.Run(() =>
            {
                try { host.RenderFrame(owner, req.Manifest, req.Frame, req.Time, req.Fps, req.Width, req.Height, req.Params, geometryOnly: true); }
                catch { /* the host reports worker errors itself; a failed frame just stays as it was */ }
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    _worldLoads.Remove(key);
                    _customWorldVersion++;
                    _needFull = true;
                });
            });
        }
        return _lastWorlds.TryGetValue(owner, out var previous) && !previous.IsEmpty ? new RenderItem(drawn, default, World: previous) : null;
    }

    /// <summary>The same layers as the camera viewer decoded them, with plain world matrices (no perspective folded in), for the free camera.</summary>
    private void BuildRenderItems(Dictionary<string, (LayerPicture Picture, PrimitiveShape? Mesh, ModelData? Model, ModelTextureFilter ModelFilter, ParticleCloud? Cloud, ParticleEmitter? Emitter)> mirror)
    {
        _renderItems.Clear();
        if (_world == null)
            return;
        // (for the stutter log: how heavy the scene is)
        _navParts = 0; _navTris = 0;

        // Flat 2D layers all sit at z = 0 and are painted in track order; the renderer depth tests everything, so each gets a hair more depth than the one below
        float eps = 0.0004f * MathF.Max(1f, _cam.Distance / 2f);
        int flat = 0;
        foreach (RenderLayer layer in _world.Layers)
        {
            RenderLayer drawn = layer;
            if (!layer.InScene3D)
                {
                    Matrix4x4 nudge = Matrix4x4.CreateTranslation(0f, 0f, eps * ++flat);
                    drawn = layer with { Model = layer.Model * nudge, PadModel = layer.PadModel is { } padded ? padded * nudge : null };
                }

            if (drawn.Source.Asset is TextAsset)
                _renderItems.Add(new RenderItem(drawn, default));
            else if (TryLiveEmitterItem(drawn) is { } live)
                _renderItems.Add(live); // the emitter being shaped (Particle mode): built here from the live look, not taken from the camera viewer's last decode
            else if (drawn.CustomWorld.HasValue && TryCustomWorldItem(drawn) is { } customItem)
                _renderItems.Add(customItem); // a custom world's real 3D content: asked of its worker here, because the camera viewer does not decode 3D layers when the timeline has no Camera clip
            else if (mirror.TryGetValue(KeyOf(layer), out var shown))
            {
                _renderItems.Add(new RenderItem(drawn, shown.Picture, shown.Mesh, shown.Model, shown.ModelFilter, shown.Cloud, shown.Emitter));
                if (shown.Model is { } model)
                {
                    MeshPicker.Prepare(model); // builds the triangle hierarchy the mouse picking uses (in the background, once per model)
                    _navParts += model.Parts.Count;
                    _navTris += model.TriangleCount;
                }
            }
            else if (drawn.Source.Asset is PrimitiveAsset prim)
            {
                _renderItems.Add(new RenderItem(drawn, default, Mesh: prim.Shape));
            }
            else if (drawn.Source.Asset is ModelAsset modelAsset)
            {
                string modelPath = !string.IsNullOrEmpty(modelAsset.ModelPath) && System.IO.File.Exists(modelAsset.ModelPath) ? modelAsset.ModelPath : string.Empty;
                if (modelPath.Length > 0 && ModelImporter.TryGetParsed(modelPath) is { } parsed)
                {
                    _renderItems.Add(new RenderItem(drawn, default, null, parsed, modelAsset.TextureFilter));
                    MeshPicker.Prepare(parsed);
                    _navParts += parsed.Parts.Count;
                    _navTris += parsed.TriangleCount;
                }
                else
                {
                    string loadKey = !string.IsNullOrEmpty(modelPath) ? modelPath : modelAsset.SourcePath;
                    if (!string.IsNullOrEmpty(loadKey) && _modelLoads.Add(loadKey))
                    {
                        _ = Task.Run(() =>
                        {
                            ModelImporter.TryLoad(modelAsset, out _);
                            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                            {
                                _modelLoads.Remove(loadKey);
                                _needFull = true;
                            });
                        });
                    }
                }
            }
        }
    }

    // ---------------------------------------------------------------- items ----------------------------------------------------------------

    private void BuildItems(RenderScene world, ResolveResult resolved, EffectScrubSession? scrub)
    {
        EffectRef transform = EffectRegistry.Transform.Ref;

        // Sun / Light clips: no layer, no picture. A small box stands in for them (what is picked and outlined); the icon itself is drawn in BuildLightIcons.
        foreach (ResolvedLayer light in resolved.Lights)
        {
            if (light.Parents is { Count: > 0 })
                continue;
            Clip lightClip = light.Clip;
            bool sun = lightClip.Asset is PrimitiveAsset { Shape: PrimitiveShape.Sun };
            int lightLocal = _frame - lightClip.Start;
            ParamValue lightPos = SceneBuilder.Param(lightClip, transform, "position", lightLocal, scrub);
            ParamValue lightRot = SceneBuilder.Param(lightClip, transform, "rotation", lightLocal, scrub);

            Vector3 at = WorldOf(lightPos, true);
            if (!sun)
                at += new Vector3(0f, 0f, (float)ScenePolicy.PointLightOffsetZ); // where the bulb really is (see SceneBuilder.BulbPosition)

            Matrix4x4 box = Matrix4x4.CreateScale(0.3f) * Matrix4x4.CreateTranslation(at);
            RenderLayer stand = new(new ResolvedLayer(lightClip, lightClip.Asset, 0.0, null), box, 1f, 0, 1, 1, MeshWorld: box, InScene3D: true);
            _items.Add(new Item
            {
                Clip = lightClip,
                Layer = stand,
                Light = sun ? LightKind.Sun : LightKind.Bulb,
                ThreeD = true,
                IsMesh = true,
                Local = lightLocal,
                Pos = at,
                Rot = SceneMath.RotationOf(lightRot.X, lightRot.Y, lightRot.Z, true),
                Box = box,
                LayerW = 1.0,
                LayerH = 1.0,
            });
        }

        // The camera clip (the one that frames the scene): no layer, no picture. Like a light it has a small stand-in box for picking and the gizmo; its Position is an offset
        // from the default camera (on +Z at the distance of its field of view), its Rotation turns it the camera's way (see CameraRotationOf).
        if (SceneSettings.ShowCameraGizmo && _cameraClip is { } camPose && resolved.ActiveCamera is { Parents: null or { Count: 0 } } activeCam)
        {
            Clip camClip = activeCam.Clip;
            int camLocal = _frame - camClip.Start;
            ParamValue camPos = SceneBuilder.Param(camClip, transform, "position", camLocal, scrub);
            ParamValue camRot = SceneBuilder.Param(camClip, transform, "rotation", camLocal, scrub);
            Vector3 offset = new(0f, 0f, (float)camPose.Distance);
            Vector3 at = WorldOf(camPos, true) + offset;
            Matrix4x4 camBox = Matrix4x4.CreateScale(0.3f) * Matrix4x4.CreateTranslation(at);
            RenderLayer camStand = new(new ResolvedLayer(camClip, camClip.Asset, 0.0, null), camBox, 1f, 0, 1, 1, MeshWorld: camBox, InScene3D: true);
            _items.Add(new Item
            {
                Clip = camClip,
                Layer = camStand,
                IsCamera = true,
                ThreeD = true,
                IsMesh = true,
                Local = camLocal,
                Pos = at,
                PosOffset = offset,
                Rot = CameraRotationOf(camRot),
                Box = camBox,
                LayerW = 1.0,
                LayerH = 1.0,
            });
        }

        // 3D speakers: the audio clips whose "3D" switch is on at the playhead. No layer, no picture: like a light, a small stand-in box for picking, and an icon that faces the way the sound does.
        // The speaker stands exactly at the clip's Position (what the ray tracer uses, see AudioFxChain.SpeakerStageOf) and its +Z is the way it faces.
        if (TimelineContext.Instance.ActiveTimeline is { } activeTimeline)
        {
            foreach (Track soundTrack in activeTimeline.Tracks)
            {
                foreach (Clip sound in soundTrack.Clips)
                {
                    int soundLocal = _frame - sound.Start;
                    if (sound.Type != ClipType.Audio || soundLocal < 0 || _frame >= sound.End || !RenderMode.IsThreeDSound(sound, soundLocal))
                        continue;

                    ParamValue soundPos = SceneBuilder.Param(sound, transform, "position", soundLocal, scrub);
                    ParamValue soundRot = SceneBuilder.Param(sound, transform, "rotation", soundLocal, scrub);
                    Vector3 at = WorldOf(soundPos, true);
                    Matrix4x4 box = Matrix4x4.CreateScale(0.3f) * Matrix4x4.CreateTranslation(at);
                    RenderLayer stand = new(new ResolvedLayer(sound, sound.Asset, 0.0, null), box, 1f, 0, 1, 1, MeshWorld: box, InScene3D: true);
                    _items.Add(new Item
                    {
                        Clip = sound,
                        Layer = stand,
                        IsSpeaker = true,
                        ThreeD = true,
                        IsMesh = true,
                        Local = soundLocal,
                        Pos = at,
                        Rot = SceneMath.RotationOf(soundRot.X, soundRot.Y, soundRot.Z, true),
                        Box = box,
                        LayerW = 1.0,
                        LayerH = 1.0,
                    });
                }
            }
        }

        foreach (RenderLayer layer in world.Layers)
        {
            if (layer.Source.Parents is { Count: > 0 })
                continue; // only what sits directly on the timeline has controls
            if (!layer.InScene3D)
                continue; // 2D elements are edited in the Viewer panel: here they are drawn but cannot be picked, boxed or moved
            Clip clip = layer.Source.Clip;
            if (clip.Type is not (ClipType.Video or ClipType.Project or ClipType.Image or ClipType.Text or ClipType.Particles or ClipType.ThreeD))
                continue;

            int local = _frame - clip.Start;
            bool three = layer.InScene3D;
            ParamValue pos = SceneBuilder.Param(clip, transform, "position", local, scrub);
            ParamValue rot = SceneBuilder.Param(clip, transform, "rotation", local, scrub);
            bool mesh = layer.MeshWorld.HasValue;
            (double layerW, double layerH) = SceneBuilder.LayerWorldSizeOf(layer.Source.Asset, layer.SourceWidth, layer.SourceHeight, _canvasPxW, _canvasPxH, _canvasWorldW, _canvasWorldH);

            _items.Add(new Item
            {
                Clip = clip,
                Layer = layer,
                ThreeD = three,
                IsMesh = mesh,
                Sphere = mesh && clip.Asset is PrimitiveAsset { Shape: PrimitiveShape.Sphere },
                Local = local,
                Pos = WorldOf(pos, three),
                Rot = SceneMath.RotationOf(rot.X, rot.Y, rot.Z, three),
                Box = mesh ? layer.MeshWorld!.Value : layer.FrameOrModel,
                LayerW = layerW,
                LayerH = layerH,
            });
        }
    }

    /// <summary>Position parameter (percent of the canvas, Z in units) -> world.</summary>
    private Vector3 WorldOf(ParamValue p, bool three) => new(
        (float)(p.X * ScenePolicy.PositionPercentOfCanvas / 100.0 * _canvasWorldW),
        (float)(p.Y * ScenePolicy.PositionPercentOfCanvas / 100.0 * _canvasWorldH * (ScenePolicy.PositionYPointsDown ? -1.0 : 1.0)),
        three ? (float)(p.Z * ScenePolicy.PositionZWorldPerUnit) : 0f);

    /// <summary>World -> position parameter of an item (a Light's bulb is <see cref="ScenePolicy.PointLightOffsetZ"/> in front of its Position).</summary>
    private ParamValue PositionOf(Item item, Vector3 w, ParamValue start)
        => PositionOf(item.Light == LightKind.Bulb ? w - new Vector3(0f, 0f, (float)ScenePolicy.PointLightOffsetZ) : item.IsCamera ? w - item.PosOffset : w, start, item.ThreeD);

    /// <summary>The turn of a camera clip (camera -> world) as SceneBuilder.CameraPose builds it: Z, then X, then Y, each angle with the sign the camera policy gives it. In the shape of <see cref="SceneMath.RotationOf"/>.</summary>
    private static Matrix4x4 CameraRotationOf(ParamValue r)
        => SceneMath.RotationOf(r.X * (ScenePolicy.CameraPitchTiltsDown ? -1.0 : 1.0), r.Y * (ScenePolicy.CameraYawPansRight ? -1.0 : 1.0), r.Z * (ScenePolicy.RotationZClockwise ? 1.0 : -1.0), true);

    /// <summary>The Rotation parameter (X, Y, Z degrees) that gives an item this turn: the inverse of <see cref="SceneMath.RotationOf"/>, or of <see cref="CameraRotationOf"/> for the camera clip.</summary>
    private static (double X, double Y, double Z) RotationParamsOf(Item item, Matrix4x4 turn)
    {
        (double x, double y, double z) = SceneMath.EulerOf(turn);
        if (!item.IsCamera)
            return (x, y, z);
        return (x * (ScenePolicy.CameraPitchTiltsDown ? -1.0 : 1.0), y * (ScenePolicy.CameraYawPansRight ? -1.0 : 1.0), z * (ScenePolicy.RotationZClockwise ? 1.0 : -1.0));
    }

    /// <summary>World -> position parameter. A flat clip keeps its stored Z.</summary>
    private ParamValue PositionOf(Vector3 w, ParamValue start, bool three) => start with
    {
        X = w.X / _canvasWorldW * 100.0 / ScenePolicy.PositionPercentOfCanvas,
        Y = w.Y / _canvasWorldH * 100.0 / ScenePolicy.PositionPercentOfCanvas * (ScenePolicy.PositionYPointsDown ? -1.0 : 1.0),
        Z = three ? w.Z / ScenePolicy.PositionZWorldPerUnit : start.Z,
    };

    // ---------------------------------------------------------------- the HUD ----------------------------------------------------------------

    private HudButton? _hudHover;
    private bool _snapPanel;      // the snap steps panel (left side) is shown
    private bool _hudOver;        // the mouse is over the toolbar (or its flyout)
    private bool _hudMore;        // the flyout of the toolbar buttons that do not fit is open

    private bool UpdateHud(int pw, int ph, float scale)
    {
        bool changed = false;
        if (Math.Abs(scale - _hudScale) > 0.001f)
        {
            _hudScale = scale;
            _toolbarKey = string.Empty;
            changed = true;
        }

        HudState state = new((int)_tool, _median, _local, _snap, _snapMove, _snapRotate, _snapScale, _hudHover, _snapPanel, _textMode, _pathMode, _pathRound, _pathEdit, _particleMode, SceneSettings.ShowPhysicsStart, _poseMode, _hudMore, (int)(ph / scale), HudTheme.Opacity(_hudOver || _hudMore));
        string toolbarKey = state.Key + "|" + scale + "|" + global::SparkyEdit.Themes.ThemeColors.IsLight;
        if (toolbarKey != _toolbarKey)
        {
            _toolbarKey = toolbarKey;
            _hud.BuildToolbar(state, scale);
            _hud.BuildSnapBar(state, scale);
            _hud.BuildTip(state, scale);
            changed = true;
        }

        // positions: the toolbar is a vertical strip in the top left corner, the snap steps panel sits to its right, the tooltip to the right of the hovered button
        int gap = (int)(8 * scale);
        int originX = (int)(12 * scale), originY = (int)(12 * scale);
        changed |= Place(_hud.Toolbar, originX, originY);
        int panelX = originX + _hud.Toolbar.Width + gap;
        changed |= Place(_hud.SnapBar, panelX, originY);

        // the flyout of the buttons that do not fit: right of the toolbar (and of the snap panel), level with the "more" button
        int moreRight = panelX;
        if (_hud.More.Present && _hud.TryGetRect(HudButton.More, out _, out float moreY, out _, out _))
        {
            int moreX = _hud.SnapBar.Present ? panelX + _hud.SnapBar.Width + gap : panelX;
            int moreTop = Math.Clamp((int)moreY, gap, Math.Max(gap, ph - _hud.More.Height - gap));
            changed |= Place(_hud.More, moreX, moreTop);
            moreRight = moreX + _hud.More.Width + gap;
        }

        if (_hud.Tip.Present && state.Hover is { } hovered && _hud.TryGetRect(hovered, out float bx, out float by, out float bw, out float bh))
        {
            // a toolbar button: right of the toolbar, and of the flyout / panel when it is out (so the tooltip never covers it); a panel button: right of the button
            float left = hovered >= HudButton.MoveDown ? bx + bw + gap
                : _hud.More.Present ? moreRight
                : _hud.SnapBar.Present ? panelX + _hud.SnapBar.Width + gap
                : originX + _hud.Toolbar.Width + gap;
            int ty = Math.Clamp((int)(by + bh / 2f - _hud.Tip.Height / 2f), gap, Math.Max(gap, ph - _hud.Tip.Height - gap));
            changed |= Place(_hud.Tip, (int)left, ty);
        }
        return changed;
    }

    private static bool Place(HudImage image, int x, int y)
    {
        if (!image.Present || (image.X == x && image.Y == y))
            return false;
        image.X = x;
        image.Y = y;
        image.Moved = true;
        return true;
    }
}
