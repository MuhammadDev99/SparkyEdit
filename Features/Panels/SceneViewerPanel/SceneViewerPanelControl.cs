namespace SparkyEdit.SceneViewerPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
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
public sealed partial class SceneViewerPanelControl : Border
{
    private static readonly Vector3 ClearColor = new(0x12 / 255f, 0x12 / 255f, 0x14 / 255f); // #121214, like the reference
    private const float GridY = -1f;       // the floor: the bottom edge of the canvas
    private const int HudToolbar = 0, HudSnap = 3, HudTip = 4;

    private readonly VideoSurface _surface;
    private readonly SceneCamera _cam = new();
    private readonly ViewGeometry _geo0 = new(), _geo1 = new();
    private readonly SceneHud _hud = new();

    private TopLevel? _topLevel;
    private bool _running;

    // ---- what the camera viewer showed last (worker thread writes, UI thread reads) ----
    private readonly object _mirrorLock = new();
    private Dictionary<string, (LayerPicture Picture, PrimitiveShape? Mesh, ModelData? Model, ModelTextureFilter ModelFilter)> _mirror = [];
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
    private int _frame;
    private double _canvasWorldW = 2.0 * 16 / 9, _canvasWorldH = ScenePolicy.CanvasWorldHeight;
    private int _canvasPxW = 1920, _canvasPxH = 1080;
    private readonly List<Item> _items = [];
    private readonly List<Item> _sel = [];
    private readonly List<RenderItem> _renderItems = [];

    /// <summary>What a light clip is. A Sun and a Light asset are not layers (see <see cref="ClipResolver"/>), so they have no picture: the viewer gives them an icon and gizmos instead.</summary>
    private enum LightKind { None, Sun, Bulb }

    /// <summary>One clip that can be picked and edited: it sits directly on the active timeline and has a picture, a mesh or is a light.</summary>
    private sealed class Item
    {
        public LightKind Light { get; init; }
        public bool IsLight => Light != LightKind.None;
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
        Background = Avalonia.Media.Brushes.Black;
        _surface = new VideoSurface { PublishesFrames = false };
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
        VideoSurface.FramePresented += OnFramePresented;
        _needFull = true;
        _topLevel = TopLevel.GetTopLevel(this);
        if (_topLevel != null)
        {
            _running = true;
            _topLevel.RequestAnimationFrame(OnAnimationFrame);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _running = false;
        VideoSurface.FramePresented -= OnFramePresented;
        AbortDrag();
        ReleaseKeys();
        _topLevel = null;
        lock (_mirrorLock)
            _mirror = [];
        base.OnDetachedFromVisualTree(e);
    }

    private void OnAnimationFrame(TimeSpan now)
    {
        if (!_running)
            return;
        // The camera flies for the REAL time that passed (our own clock, see AdvanceFly), not for the animation timestamp. While it moves only the camera is
        // redone: rebuilding the whole scene (clips resolved, scene built, hashed) on every display frame is what made the flight stutter. The scene is
        // rebuilt as before whenever the camera is still, and during a flight as soon as the playhead moves (playback keeps running under the viewer).
        if (!_flyLoop)
        {
            bool flying = AdvanceFly();
            Frame(cameraOnly: flying && !PlayheadMoved());
            if (flying)
                StartFlyLoop(); // from here on the flight draws itself, paced by the display (see FlyTick)
        }
        _topLevel?.RequestAnimationFrame(OnAnimationFrame);
    }

    private void OnSurfaceStateChanged()
    {
        // A new renderer holds nothing: draw the whole world and send every HUD picture again
        _needFull = true;
        _geoUploaded = false;
        _hud.Toolbar.Upload = _hud.SnapBar.Upload = _hud.Tip.Upload = true;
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

    /// <summary>The key that says "this is the same layer" in the camera viewer's scene and in this viewer's own scene.</summary>
    private static string KeyOf(RenderLayer layer)
    {
        ResolvedLayer s = layer.Source;
        if (s.Parents is not { Count: > 0 } parents)
            return s.Clip.Id.ToString();
        StringBuilder sb = new();
        sb.Append(s.Clip.Id);
        foreach (ParentClip parent in parents)
            sb.Append('/').Append(parent.Clip.Id).Append(':').Append(parent.Frame);
        return sb.ToString();
    }

    // Worker / presenter thread, inside the render lock: only copy
    private void OnFramePresented(RenderScene? scene, IReadOnlyList<RenderItem> items)
    {
        Dictionary<string, (LayerPicture Picture, PrimitiveShape? Mesh, ModelData? Model, ModelTextureFilter ModelFilter)> map = [];
        if (scene != null)
        {
            for (int i = 0; i < items.Count; i++)
                map[KeyOf(items[i].Layer)] = (items[i].Picture, items[i].Mesh, items[i].Model, items[i].ModelFilter);
        }
        lock (_mirrorLock)
        {
            _mirror = map;
            _mirrorVersion++;
        }
    }

    // ---------------------------------------------------------------- one frame ----------------------------------------------------------------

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
        // Every caller (mouse orbit / pan / zoom / wheel, the display loop, the fly loop, gizmo drags) goes through here, so this is where the stutter log measures
        double frameStart = _clock.Elapsed.TotalSeconds;
        long allocStart = GC.GetAllocatedBytesForCurrentThread();
        NavFrameBegin(frameStart);
        FrameImpl(cameraOnly);
        NavFrameEnd(frameStart, allocStart, cameraOnly);
    }

    private void FrameImpl(bool cameraOnly)
    {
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

        // Remember the camera and the toolbar (saved a moment after the last change, and on exit)
        SceneSettings.RememberView(new SceneViewState(_cam.Target.X, _cam.Target.Y, _cam.Target.Z, _cam.Yaw, _cam.Pitch, _cam.Distance, (int)_tool, _median, _local, _snap));

        // Esc (or anything else that ended the scrub session) cancels a drag in progress
        if (_drag != null && SessionManager.Instance.Current is not EffectScrubSession)
            AbortDrag();

        bool rebuild = !cameraOnly || _world == null || _needFull;
        Dictionary<string, (LayerPicture Picture, PrimitiveShape? Mesh, ModelData? Model, ModelTextureFilter ModelFilter)> mirror = _mirror;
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
            if (timeline != null)
            {
                _frame = ViewFrame(timeline, context);
                ResolveResult resolved = ClipResolver.Resolve(timeline, _frame);
                _world = SceneBuilder.Build(resolved, _frame, timeline.Width, timeline.Height, scrub, ViewportProjection.Orthographic);
                _canvasWorldH = ScenePolicy.CanvasWorldHeight;
                _canvasWorldW = ScenePolicy.CanvasWorldHeight * Math.Max(1, timeline.Width) / Math.Max(1, timeline.Height);
                _canvasPxW = Math.Max(1, timeline.Width);
                _canvasPxH = Math.Max(1, timeline.Height);
                BuildItems(_world, resolved, scrub);
            }
            _sel.Clear();
            foreach (Item item in _items)
            {
                if (item.Clip.SelectType != ClipSelectType.None)
                    _sel.Add(item);
            }

            // "Focus in Scene Viewer" (timeline context menu): frame the clips that are selected NOW, with the scene just rebuilt
            if (_focusPending)
            {
                _focusPending = false;
                if (_sel.Count > 0)
                    FocusSelection();
            }

            // A different selection starts a new group box (axis aligned); rotating the group then turns the box with it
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
            sceneHash.Add(_world?.Layers.Count ?? 0);
            if (_world != null)
            {
                foreach (SceneLight light in _world.Environment.Lights)
                    sceneHash.Add(light); // a light clip moved / appeared
                foreach (RenderLayer l in _world.Layers)
                {
                    sceneHash.Add(l.Model);
                    sceneHash.Add(l.MeshWorld);
                    sceneHash.Add(l.Opacity);
                    if (l.MeshPin != null)
                    {
                        foreach (Vector3 v in l.MeshPin)
                            sceneHash.Add(v);
                    }
                }
            }
            sceneSig = sceneHash.ToHashCode();
            sceneChanged = _needFull || sceneSig != _lastSceneSig;
        }

        // 3. did what is drawn on top (grid, gizmos, outlines, marquee) change?
        HashCode geoHash = new();
        geoHash.Add(_cam.Signature);
        geoHash.Add(SceneSettings.Version);
        geoHash.Add(SceneSettings.GizmoSize);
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
        foreach (Item item in _sel)
            geoHash.Add(item.Clip.Id);
        int geoSig = geoHash.ToHashCode();
        bool geoChanged = !_geoUploaded || geoSig != _lastGeoSig;

        bool hudChanged = UpdateHud(pw, ph, scale);
        _navBuild = _clock.Elapsed.TotalSeconds - _navT0; // resolving the clips, building the scene, hashing everything to see what changed
        if (!sceneChanged && !geoChanged && !hudChanged)
            return;

        double geoT0 = _clock.Elapsed.TotalSeconds;
        if (geoChanged || sceneChanged)
            BuildGeometry(pw, ph);
        _navGeo = _clock.Elapsed.TotalSeconds - geoT0;

        double itemsT0 = _clock.Elapsed.TotalSeconds;
        if (sceneChanged)
            BuildRenderItems(mirror);
        _navItems = _clock.Elapsed.TotalSeconds - itemsT0;

        // 4. draw (everything the renderer does holds the shared render lock: the camera viewer decodes and draws with the same device)
        bool full = sceneChanged;
        bool uploadGeo = geoChanged || sceneChanged;
        double waitFrom = _clock.Elapsed.TotalSeconds;
        bool drawn = _surface.WithRenderer(r =>
        {
            double inside = _clock.Elapsed.TotalSeconds;
            _statLock = inside - waitFrom; // how long the render lock was held by somebody else (the camera viewer's worker / presenter)
            r.SetViewCamera(_cam.ViewProjection, _cam.Eye, ClearColor);
            r.SetCullDistance(SceneSettings.CullDistance);
            if (uploadGeo)
            {
                r.SetViewGeometry(0, _geo0.Data, _geo0.Count);
                r.SetViewGeometry(1, _geo1.Data, _geo1.Count);
            }
            PushHud(r, HudToolbar, _hud.Toolbar);
            PushHud(r, HudSnap, _hud.SnapBar);
            PushHud(r, HudTip, _hud.Tip); // last: the tooltip is drawn over the other pictures

            if (full)
                r.RenderWorld(_renderItems, _world?.Environment);
            else
                r.Redraw(); // same pictures, another camera / other lines: the renderer draws its queue again
            _statRender = _clock.Elapsed.TotalSeconds - inside; // the draw calls and the Present (which waits for the display)
            _navNative = r.TryGetFrameStats(out DiligentRenderer.FrameStats native) ? native : default;
            _navHasNative = _navNative.TotalMs > 0 || _navNative.Draws > 0;
        });

        _navDrew = drawn;
        _navFull = full;
        if (drawn)
        {
            _drawAt = _clock.Elapsed.TotalSeconds; // after the present: a vsync'd present may have waited for the display
            _lastSceneSig = sceneSig;
            _lastGeoSig = geoSig;
            _needFull = false;
            _geoUploaded = true;
        }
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

    /// <summary>The same layers as the camera viewer decoded them, with plain world matrices (no perspective folded in), for the free camera.</summary>
    private void BuildRenderItems(Dictionary<string, (LayerPicture Picture, PrimitiveShape? Mesh, ModelData? Model, ModelTextureFilter ModelFilter)> mirror)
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
                drawn = layer with { Model = layer.Model * Matrix4x4.CreateTranslation(0f, 0f, eps * ++flat) };

            if (mirror.TryGetValue(KeyOf(layer), out var shown))
                _renderItems.Add(new RenderItem(drawn, shown.Picture, shown.Mesh, shown.Model, shown.ModelFilter));
            if (shown.Model is { } model)
            {
                MeshPicker.Prepare(model); // builds the triangle hierarchy the mouse picking uses (in the background, once per model)
                _navParts += model.Parts.Count;
                _navTris += model.TriangleCount;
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

        foreach (RenderLayer layer in world.Layers)
        {
            if (layer.Source.Parents is { Count: > 0 })
                continue; // only what sits directly on the timeline has controls
            if (!layer.InScene3D)
                continue; // 2D elements are edited in the Viewer panel: here they are drawn but cannot be picked, boxed or moved
            Clip clip = layer.Source.Clip;
            if (clip.Type is not (ClipType.Video or ClipType.Image or ClipType.ThreeD))
                continue;

            int local = _frame - clip.Start;
            bool three = layer.InScene3D;
            ParamValue pos = SceneBuilder.Param(clip, transform, "position", local, scrub);
            ParamValue rot = SceneBuilder.Param(clip, transform, "rotation", local, scrub);
            bool mesh = layer.MeshWorld.HasValue;
            (double layerW, double layerH) = SceneBuilder.LayerWorldSize(layer.SourceWidth, layer.SourceHeight, _canvasPxW, _canvasPxH, _canvasWorldW, _canvasWorldH);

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
        => PositionOf(item.Light == LightKind.Bulb ? w - new Vector3(0f, 0f, (float)ScenePolicy.PointLightOffsetZ) : w, start, item.ThreeD);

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

    private bool UpdateHud(int pw, int ph, float scale)
    {
        bool changed = false;
        if (Math.Abs(scale - _hudScale) > 0.001f)
        {
            _hudScale = scale;
            _toolbarKey = string.Empty;
            changed = true;
        }

        HudState state = new((int)_tool, _median, _local, _snap, _snapMove, _snapRotate, _snapScale, _hudHover, _snapPanel);
        string toolbarKey = state.Key + "|" + scale;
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

        if (_hud.Tip.Present && state.Hover is { } hovered && _hud.TryGetRect(hovered, out float bx, out float by, out float bw, out float bh))
        {
            // a toolbar button: right of the toolbar, and of the panel when it is out (so the tooltip never covers it); a panel button: right of the button
            float left = hovered >= HudButton.MoveDown ? bx + bw + gap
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
