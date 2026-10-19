namespace SparkyEdit.ViewerPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Threading;
using SparkyEdit.PlaybackPipeline.AudioOutput;
using SparkyEdit.PlaybackPipeline.GpuRendering;
using SparkyEdit.PlaybackPipeline.FrameScheduling;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.PlaybackPipeline.VideoAndImageDecoding;

/// <summary>
/// The camera viewer: renders the final video output (what the project's camera sees, letterboxed in the project's resolution) and carries the on-screen
/// controls for the 2D elements (Move / Resize / Rotate / Corner Pin / Pivot, Global / Local, snapping). 3D objects are edited in the Scene Viewer window
/// (<c>SceneViewerPanelControl</c>); this window leaves them alone.
/// Shows the picture of the active timeline at the playhead (video and nested sequence clips).
/// Decoding is done by VideoDecoder.dll on the GPU (<see cref="VideoDecoderService"/>) and the decoded textures are drawn without a copy.
/// The UI thread only works out WHAT to show (cheap). While scrubbing, the <see cref="PreviewWorker"/> thread decodes and draws, so the editor never
/// freezes on a slow seek; if decoding cannot keep up, frames are skipped. While playing, the <see cref="PlaybackEngine"/> owns the picture.
/// On-screen controls: while a clip is selected the viewer draws a box around its picture and lets the mouse change it, see <see cref="ViewerGizmo"/>.
/// Independent toggles in the toolbar in the top left corner of the picture (see <see cref="ViewerHud"/>) choose what a drag does (<see cref="ScreenElementControlType"/>): Move drags the inside of the box
/// (Position of the Transform effect), Resize drags a corner handle (Scale), Free (corner pin) drags a corner on its own (Pin points); any combination. The box is drawn by the renderer (the viewer is a native window); the mouse comes from the window itself.
/// </summary>
public sealed class CameraViewerWindow : Border
{
    private readonly Grid _stage;                // row 0: the picture (the GPU surface)
    private readonly VideoSurface? _surface;     // GPU viewer; null where there is no Direct3D 11 (not Windows)
    private readonly TextBlock _message;
    private readonly TextBlock _info;
    private readonly TextBlock _fpsText;       // viewport fps counter (pictures actually shown per second), right side of the info strip
    private readonly Stopwatch _fpsClock = Stopwatch.StartNew();
    private double _fpsWindowStart;            // ms on _fpsClock when the current 1 s window began
    private int _fpsShown;                     // pictures shown in the current window
    private readonly DispatcherTimer _timer;   // fallback only, used when the control has no TopLevel to take frame callbacks from
    private TopLevel? _topLevel;
    private bool _frameLoop;                   // true while the display-synced frame callback loop runs

    private PreviewWorker? _worker;
    private PlaybackEngine? _engine;      // plays the timeline on its own presenter thread while playing
    private long _engineShownSeen;       // PlaybackEngine.PresentedCount already counted into the fps readout
    private double _engineInfoMs;        // when the info strip was last refreshed from the engine
    private int _lastSignature;    // hash of everything that decides the picture: frame, every layer (clip, source time, effects), proxies
    private bool _hasSignature;
    private string? _lastProxies;
    private bool _retryFailed;
    private int _serial;          // number of the newest request
    private int _shownSerial;     // answers with a lower number than this are older than what is on screen
    private PreviewOutcome? _outcome;    // newest answer from the worker, waiting for the UI thread
    private int _outcomePosted;          // 1 while an "answer ready" message is on its way to the UI thread

    // ---- on-screen controls (move the selected clip with the mouse) ----
    private ViewerGizmo? _gizmo;                       // the gizmo the mouse is over / is being dragged (else the first one); null: nothing selected / visible / playing
    private List<ViewerGizmo> _gizmos = [];            // every box on screen: one for the selected 2D clips, one for the selected 3D clips (never mixed)
    private readonly GroupBoxMemory _boxMemory = new();
    private readonly List<SnapGuide> _guides = [];     // the snap lines drawn while a 2D element is snapped
    private readonly ViewerShortcutManager _shortcuts;
    private (float X, float Y)? _pointer;              // last mouse position over the viewer, window pixels; null when the mouse is outside
    private GizmoDrag? _drag;                          // a move / resize / rotate is in progress
    private (ScreenElementControlType Hit, int Handle) _hoverHit = (ScreenElementControlType.None, -1); // what the mouse was over at the last hover move
    private PickState? _pick;                          // a press that did not land on a control: a click selects, a drag draws a marquee
    private RenderScene? _scene;                       // the scene of the last tick (what a click or a marquee can pick)
    private ScreenElementControlType _controls = ScreenElementControlType.Move; // which on-screen controls are switched on (toggles in the info strip); any combination
    private readonly ViewerHud _hud = new();            // the toolbar in the top left corner of the picture (drawn by the renderer, like the scene viewer's)
    private ViewerHudButton? _hudHover;
    private string _hudKey = string.Empty;
    private float _hudScale;
    private (float StartX, double StartFov, bool Moved)? _fovScrub; // a press on the FOV value: dragging changes it, a click starts typing
    private string? _fovEdit;                                      // the digits typed so far while the FOV value is being typed (null: not typing)
    private bool _hudPanel;                             // the camera settings (FOV) panel is shown
    private const int HudToolbarId = 0, HudPanelId = 3, HudTipId = 4;
    private readonly ViewerToggle _moveToggle;
    private readonly ViewerToggle _resizeToggle;
    private readonly ViewerToggle _rotateToggle;
    private readonly Slider _fovSlider;
    private readonly TextBlock _fovText;
    private readonly ViewerToggle _projectionToggle;       // off = orthographic, on = perspective
    private ViewportProjection _projection = ViewportProjection.Orthographic;
    private readonly ViewerToggle _cornerPinToggle;        // Corner Pin: every corner handle moves just that corner (the Pin points of the Transform effect); 4 on a flat element, 8 on a 3D one
    private readonly ViewerToggle _pivotEditToggle;        // Pivot: drag the element's pivot (Anchor Point); Shift snaps it to its bounding box
    private readonly ViewerToggle _pivotIndividual;        // "Individual Origins | Median Point": a pair that works like radio buttons
    private readonly ViewerToggle _pivotMedian;
    private TransformPivotPoint _pivot = TransformPivotPoint.IndividualOrigins;
    private readonly ViewerToggle _globalToggle;           // "Global | Local"
    private readonly ViewerToggle _localToggle;
    private TransformSpace _transformSpace = TransformSpace.Global;
    private readonly ViewerToggle _snapToggle;             // the magnet
    private bool _snapping = true;
    private bool _overlayShown;                        // the renderer holds an overlay
    private int _overlayFingerprint;                   // what that overlay shows (skip uploading the same thing again)
    private readonly List<OverlayQuad> _overlayQuads = new();
    private OverlayQuad[] _overlayCurrent = [];        // the controls that should be on screen now; a NEW array whenever they change (the renderer compares by reference)
    private double _lastPumpMs;                        // when a mouse move last drove a frame while dragging
    private long _workerShown;                         // pictures the worker really drew (counted on the worker thread)
    private long _workerShownSeen;                     // ... of which the fps readout has counted so far
    private double _outcomeInfoMs;                     // when the info strip was last rewritten from a worker answer

    /// <summary>
    /// A mouse drag on the picture. Move: where it started and what one window pixel is worth in Position units.
    /// Resize: the picture's centre and the mouse's distance from it at the start (the Scale follows the ratio of the distances).
    /// </summary>
    /// <summary>
    /// A clip's picture at the start of a Median Point resize: its UNPINNED rectangle in window pixels (screen = TopLeft + AcrossSide * u + DownSide * v for a point
    /// (u, v) of the 0..1 box the Corner Pin points are relative to) and its Corner Pin points as they were.
    /// </summary>
    private sealed record PinStart(Vector2 TopLeft, Vector2 AcrossSide, Vector2 DownSide, ParamValue[] Points);

    private sealed class GizmoDrag
    {
        public required int PrimaryId { get; init; }                          // the clip the box was measured on (topmost of the group)
        public required IReadOnlySet<int> ClipIds { get; init; }              // every clip the drag edits (one, or the whole selected group)
        public required IReadOnlyDictionary<int, ParamValue> Starts { get; init; } // clip id -> its own Position / Scale / Rotation when the drag began
        public required ScreenElementControlType ControlType { get; init; }   // Move, Resize, Rotate or CornerPin (never several: one drag edits one parameter)
        public required SurfacePointer Start { get; init; }
        public required ParamValue StartValue { get; init; }                  // the primary clip's start value
        public bool IsGroup => ClipIds.Count > 1;
        public double UnitsPerPixelX { get; init; }
        public double UnitsPerPixelY { get; init; }
        public double UnitsPerPixelZ { get; init; }   // Move, Z axis arrow: Position Z units per window pixel
        public Vector2 Center { get; init; }
        public double StartDistance { get; init; } = 1.0;
        public double LastAngle { get; set; }          // Rotate: mouse angle (degrees, clockwise on screen) at the previous move
        public double TurnedDegrees { get; set; }      // Rotate: total turn so far, unwrapped (several full turns are fine)
        public int Handle { get; init; } = -1;
        public bool Moved { get; set; }

        // Median Point (Rotate on several clips): the clips turn around ONE pivot, so their Position changes too
        public bool Together { get; init; }

        public ViewerGizmo Gizmo { get; init; } = null!;                               // the box the drag started on (corners as they were then)

        // Resize: the opposite handle stays where it is (Anchor); the box's own axes (AxisU / AxisV) are what the factors are measured along
        public bool Anchored { get; init; }                                            // the clips scale around the Anchor (their Position changes) instead of around their own origins
        public Vector2 Anchor { get; init; }
        public Vector2 HandleStart { get; init; }
        public Vector2 AxisU { get; init; } = new(1f, 0f);
        public Vector2 AxisV { get; init; } = new(0f, 1f);
        public double StartW { get; init; }                                            // where the dragged handle was, measured from the Anchor along AxisU / AxisV
        public double StartH { get; init; }
        public IReadOnlyDictionary<int, PinStart>? PinStarts { get; init; }            // Median Point resize: clip id -> its rectangle and pin (flat clips only)
        public Vector2 CanvasCenter { get; init; }                                     // window pixels
        public IReadOnlyDictionary<int, double>? ClipAngles { get; init; }             // clip id -> angle (radians) between the clip's own X axis and the box's
        public SnapTargets? Snap { get; init; }                                        // 2D elements only
        public (Vector2 Min, Vector2 Max) StartBounds { get; init; }
        public IReadOnlyDictionary<int, ParamValue>? PositionStarts { get; init; }   // clip id -> its own Position when the drag began
        public Vector2 PivotOffset { get; init; }                                    // the pivot (centre of the group's box) relative to the canvas centre, window pixels
        public Vector3? PivotWorld { get; init; }                                   // Median Point rotate of 3D clips: the centre of the group's box in world space (the orbit axis is the world Z through it)
        public double CanvasPixelWidth { get; init; } = 1.0;
        public double CanvasPixelHeight { get; init; } = 1.0;

        // Corner pin: the layer's own (unpinned) rectangle on screen, and where the mouse was in that rectangle's 0..1 units when the drag began
        public GizmoMember? PinMember { get; init; }
        public Vector2 PinStartUnits { get; init; }

        // Pivot and the 3D box (resize / corner pin of a real 3D object): the element as it was when the drag began
        public GizmoMember? Member { get; init; }
        public ParamValue PositionStart { get; init; }
        public ParamValue AnchorStart { get; init; }
        public ParamValue ScaleStart { get; init; }
        public ParamValue RotationStart { get; init; }
        public bool ShiftHeld { get; set; }                  // Pivot: Shift is down (the snap points show)
        public int SnapIndex { get; set; } = -1;             // Pivot: the snap point the pivot is on, -1 = free
        public Vector2 PivotScreenStart { get; init; }       // Pivot: where the pivot was on screen
        public Vector3 BoxOpposite { get; init; }            // 3D resize: the fixed point (unit box coordinates) the object scales around
        public Homography? PlaneFromScreen { get; init; }     // 3D resize of a flat picture (3D image / video): window pixel -> the layer's 0..1 square (null: not that kind of drag)
        public Vector3? FixedLayer { get; init; }             // the same: the fixed (opposite) handle in the layer's own space (after its corner pin)
        public Vector3 PlaneHandle { get; init; }             // the same: the dragged handle in the layer's own space
        public bool BoxUniformLock { get; init; }            // 3D resize: the clip's "Uniform Scale" switch was on when the drag began (Shift ignores it)
        public int BoxAxes { get; init; }                    // 3D resize: bit 0 = X, 1 = Y, 2 = Z: the axes the handle scales (a face handle: its own, a corner: all three)
        public Vector3 PinWorldStart { get; init; }          // 3D corner pin: where the dragged corner was in the world
    }

    /// <summary>
    /// A press on the viewer that did not grab a control. Released without moving it is a click (select the picture under the mouse, or nothing);
    /// moved it is a marquee: every picture the rubber band touches. Shift adds to the selection, Ctrl toggles, like in the timeline.
    /// </summary>
    private sealed class PickState
    {
        public required SurfacePointer Start { get; init; }
        public required List<GizmoMember> Boxes { get; init; }     // every pickable picture, topmost first
        public required HashSet<int> Initial { get; init; }        // the selection when the press happened
        public Clip? HitClip { get; init; }                        // the topmost picture under the press
        public Vector2 Current { get; set; }
        public bool Active { get; set; }                           // moved far enough to be a marquee
        public List<GizmoMember> Hits { get; } = new();
    }

    /// <summary>The on-screen controls that are switched on (the Move / Resize toggles). Any combination; <see cref="ScreenElementControlType.None"/> hides the controls.</summary>
    public ScreenElementControlType ScreenControls
    {
        get => _controls;
        set
        {
            // Resize and Corner Pin both own the corner handles: only one can be on, the one switched on last wins
            ScreenElementControlType added = value & ~_controls;
            const ScreenElementControlType exclusive = ScreenElementControlType.Resize | ScreenElementControlType.CornerPin;
            if ((value & exclusive) == exclusive)
                value &= (added & ScreenElementControlType.CornerPin) != 0 ? ~ScreenElementControlType.Resize : ~ScreenElementControlType.CornerPin;
            if (_controls == value)
                return;
            _controls = value;
            _moveToggle.IsChecked = (value & ScreenElementControlType.Move) != 0;
            _resizeToggle.IsChecked = (value & ScreenElementControlType.Resize) != 0;
            _rotateToggle.IsChecked = (value & ScreenElementControlType.Rotate) != 0;
            _cornerPinToggle.IsChecked = (value & ScreenElementControlType.CornerPin) != 0;
            _pivotEditToggle.IsChecked = (value & ScreenElementControlType.Pivot) != 0;
            AbortDrag(); // a drag in progress was started with the old set
            if (_surface != null)
                _surface.CursorShape = ViewerCursor.Arrow;
        }
    }

    /// <summary>
    /// What Rotate / Resize do to SEVERAL selected clips: <see cref="TransformPivotPoint.IndividualOrigins"/> (each around its own origin, default) or
    /// <see cref="TransformPivotPoint.BoundingBoxCenter"/> ("Median Point": one element, wrapped by the smallest rotated box, they turn / scale around it).
    /// </summary>
    public TransformPivotPoint PivotPoint
    {
        get => _pivot;
        set
        {
            if (_pivot == value)
                return;
            _pivot = value;
            SyncSwitches();
            AbortDrag(); // a drag in progress was started with the old mode
            if (_surface != null)
                _surface.CursorShape = ViewerCursor.Arrow;
        }
    }

    /// <summary>Global (canvas / world axes) or Local (the object's own turned axes) for Move and Rotate.</summary>
    public TransformSpace TransformSpace
    {
        get => _transformSpace;
        set
        {
            if (_transformSpace == value)
                return;
            _transformSpace = value;
            SyncSwitches();
            AbortDrag();
            _overlayFingerprint = 0; // the axis arrows point another way
            if (_surface != null)
                _surface.CursorShape = ViewerCursor.Arrow;
        }
    }

    /// <summary>Snapping (the magnet): 2D elements snap to the viewport edges / centre and to each other while moved or resized. Holding Ctrl ignores it.</summary>
    public bool Snapping
    {
        get => _snapping;
        set
        {
            if (_snapping == value)
                return;
            _snapping = value;
            SyncSwitches();
            _guides.Clear();
        }
    }

    private void SyncSwitches()
    {
        _pivotIndividual.IsChecked = _pivot == TransformPivotPoint.IndividualOrigins;
        _pivotMedian.IsChecked = _pivot == TransformPivotPoint.BoundingBoxCenter;
        _globalToggle.IsChecked = _transformSpace == TransformSpace.Global;
        _localToggle.IsChecked = _transformSpace == TransformSpace.Local;
        _snapToggle.IsChecked = _snapping;
    }

    /// <summary>
    /// The viewer's camera: <see cref="ViewportProjection.Orthographic"/> (flat, default) or <see cref="ViewportProjection.Perspective"/>.
    /// Only the viewer changes: nothing is written to the project. A layer at Z = 0 looks the same in both.
    /// </summary>
    public ViewportProjection Projection
    {
        get => _projection;
        set
        {
            if (_projection == value)
                return;
            _projection = value;
            _projectionToggle.IsChecked = value == ViewportProjection.Perspective;
            _fovSlider.IsEnabled = value == ViewportProjection.Perspective;
            _fovText.Opacity = _fovSlider.IsEnabled ? 1.0 : 0.45;
            AbortDrag();      // the screen positions the drag was measured in are gone
            _hasSignature = false; // draw the picture again with the new camera
        }
    }

    private void SetControl(ScreenElementControlType type, bool on) => ScreenControls = on ? _controls | type : _controls & ~type;

    /// <summary>Use the proxy file of an asset when it has one. Turn off to look at the original files.</summary>
    public bool PreferProxy { get; set; } = true;

    public CameraViewerWindow()
    {
        Background = Brushes.Black;
        ClipToBounds = true;

        _message = new TextBlock
        {
            Foreground = ThemeColors.Neutral[8],
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(24),
            IsHitTestVisible = false,
        };
        _info = new TextBlock
        {
            Foreground = ThemeColors.Neutral[8],
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(8, 0, 0, 6),
            IsHitTestVisible = false,
        };

        // A native window (the GPU surface) always covers Avalonia controls drawn over it, so the text lives in its own strip below
        _stage = new Grid();
        if (OperatingSystem.IsWindows())
        {
            _surface = new VideoSurface();
            _surface.StateChanged += OnSurfaceStateChanged;
            // the mouse on the picture drives the on-screen controls (the surface is a native window: it reports the mouse itself)
            _surface.OnPress = OnGizmoPress;
            _surface.OnMove = OnGizmoMove;
            _surface.OnRelease = OnGizmoRelease;
            _surface.OnCaptureLost = OnGizmoCaptureLost;
            _surface.OnLeave = OnGizmoLeave;
            _stage.Children.Add(_surface);
        }

        _fpsText = new TextBlock
        {
            Foreground = ThemeColors.Neutral[8],
            FontSize = 11,
            FontFamily = new FontFamily("Consolas, Menlo, monospace"),
            Text = "0.0 fps",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 10, 0),
            IsHitTestVisible = false,
        };

        _message.Margin = new Thickness(12, 0, 8, 0);
        _message.VerticalAlignment = VerticalAlignment.Center;
        _message.HorizontalAlignment = HorizontalAlignment.Left;
        _message.TextAlignment = TextAlignment.Left;
        _info.Margin = new Thickness(8, 0, 0, 0);
        _info.VerticalAlignment = VerticalAlignment.Center;

        if (_surface == null)
            _message.Text = "The viewer needs Windows (GPU video decoding on Direct3D 11).";

        // One independent toggle per control type: Move and Resize can be on alone or together
        _moveToggle = new ViewerToggle("Move", "On-screen control: drag the picture to change its Position") { IsChecked = (_controls & ScreenElementControlType.Move) != 0 };
        _resizeToggle = new ViewerToggle("Resize", "On-screen control: drag a handle to change its Scale (a 3D object gets a 3D box: corners scale all three axes, face centres one axis, or all three while Uniform Scale is on; Shift ignores Uniform Scale). Cannot be on together with Corner Pin") { IsChecked = (_controls & ScreenElementControlType.Resize) != 0 };
        _rotateToggle = new ViewerToggle("Rotate", "On-screen control: drag the round handle above the box to change its Rotation") { IsChecked = (_controls & ScreenElementControlType.Rotate) != 0 };
        _projectionToggle = new ViewerToggle("Perspective", "Camera: off = orthographic (flat), on = perspective (depth makes layers bigger / smaller)") { IsChecked = _projection == ViewportProjection.Perspective };
        _cornerPinToggle = new ViewerToggle("Corner Pin", "Corner pin: drag any corner handle to move just that corner (changes the Pin points of the Transform effect, relative to the element's box; a 3D object has 8 corners). Works on one element at a time. Cannot be on together with Resize") { IsChecked = (_controls & ScreenElementControlType.CornerPin) != 0 };
        _cornerPinToggle.Toggled += on => SetControl(ScreenElementControlType.CornerPin, on);
        _pivotEditToggle = new ViewerToggle("Pivot", "Drag the pivot point (the Anchor Point) of one element: the picture stays where it is, Rotate / Resize now work around the new pivot. Hold Shift to snap to the bounding box's corners, edge middles, face centres and centre") { IsChecked = (_controls & ScreenElementControlType.Pivot) != 0 };
        _pivotEditToggle.Toggled += on => SetControl(ScreenElementControlType.Pivot, on);
        _pivotIndividual = new ViewerToggle("Individual Origins", "Several clips selected: Rotate / Resize act on each clip around its own origin (Move always moves them together)");
        _pivotMedian = new ViewerToggle("Median Point", "Several clips selected: the clips turn / scale together as one element, wrapped by the smallest possible box that turns with them");
        _globalToggle = new ViewerToggle("Global", "Move / rotate relative to the canvas axes (X = always right, Y = always up)");
        _localToggle = new ViewerToggle("Local", "Move / rotate relative to the object's own turned axes");
        _snapToggle = new ViewerToggle(ViewerToggle.MagnetPath, "Snapping: 2D elements snap to the viewport edges and to each other (hold Ctrl to ignore)", true);
        _pivotIndividual.Toggled += _ => { PivotPoint = TransformPivotPoint.IndividualOrigins; SyncSwitches(); };
        _pivotMedian.Toggled += _ => { PivotPoint = TransformPivotPoint.BoundingBoxCenter; SyncSwitches(); };
        _globalToggle.Toggled += _ => { TransformSpace = TransformSpace.Global; SyncSwitches(); };
        _localToggle.Toggled += _ => { TransformSpace = TransformSpace.Local; SyncSwitches(); };
        _snapToggle.Toggled += on => Snapping = on;
        SyncSwitches();
        _shortcuts = new ViewerShortcutManager(this);
        _moveToggle.Toggled += on => SetControl(ScreenElementControlType.Move, on);
        _resizeToggle.Toggled += on => SetControl(ScreenElementControlType.Resize, on);
        _rotateToggle.Toggled += on => SetControl(ScreenElementControlType.Rotate, on);
        _projectionToggle.Toggled += on => Projection = on ? ViewportProjection.Perspective : ViewportProjection.Orthographic;
        var toggles = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        // (the Move / Resize / ... toggles and the camera switch are the toolbar in the top left corner of the picture, see ViewerHud)

        // Field of view of the perspective camera: smaller = flatter, less size change when switching from orthographic
        _fovText = new TextBlock { FontSize = 11, Foreground = ThemeColors.Neutral[8], VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0), MinWidth = 52 };
        _fovSlider = new Slider
        {
            Minimum = SceneProjection.MinFieldOfViewDegrees,
            Maximum = SceneProjection.MaxFieldOfViewDegrees,
            Value = SceneProjection.FieldOfViewDegrees,
            Width = 90,
            Height = 20,
            VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = _projection == ViewportProjection.Perspective,
        };
        _fovText.Opacity = _fovSlider.IsEnabled ? 1.0 : 0.45;
        ToolTip.SetTip(_fovSlider, "Perspective field of view (degrees). Lower = less perspective and less zoom when switching from orthographic");
        void ShowFov() => _fovText.Text = $"FOV {SceneProjection.FieldOfViewDegrees:0}\u00B0";
        ShowFov();
        _fovSlider.ValueChanged += (_, e) =>
        {
            SceneProjection.FieldOfViewDegrees = e.NewValue;
            ShowFov();
            AbortDrag();
            _hasSignature = false;   // draw the picture again with the new camera
        };
        // (the field of view lives in the camera settings panel of the toolbar; the slider stays only as the holder of the value)

        var strip = new DockPanel { Margin = new Thickness(0, 4, 0, 4), LastChildFill = true };
        DockPanel.SetDock(toggles, Dock.Left);
        strip.Children.Add(toggles);
        DockPanel.SetDock(_info, Dock.Left);
        DockPanel.SetDock(_fpsText, Dock.Right);
        strip.Children.Add(_fpsText);
        strip.Children.Add(_info);
        strip.Children.Add(_message);

        var layout = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        Grid.SetRow(_stage, 0);
        Grid.SetRow(strip, 1);
        layout.Children.Add(_stage);
        layout.Children.Add(strip);
        Child = layout;

        _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(5) };
        _timer.Tick += (_, _) => Tick();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        SparkyContext.FocusedPanelChanged += OnFocusedPanelChanged;
        PanelShortcuts.Register(_shortcuts);
        if (OperatingSystem.IsWindows() && _surface != null)
        {
            _worker = new PreviewWorker(_surface, OnPictureShown);
            ImageTextureService.Instance.ImageReady += OnImageReady;   // a still image finished loading in the background: draw again
        }
        _hasSignature = false;
        _gizmo = null;
        _gizmos = [];
        _overlayShown = false; // a new window has a new renderer: it holds no overlay yet
        _overlayFingerprint = 0;

        // Driven by the display's frame callback (one Tick per refresh) instead of a 15 ms timer, which capped the viewer at ~55 fps
        _topLevel = TopLevel.GetTopLevel(this);
        if (_topLevel != null)
        {
            _frameLoop = true;
            _topLevel.RequestAnimationFrame(OnAnimationFrame);
        }
        else
        {
            _timer.Start();
        }
    }

    private void OnAnimationFrame(TimeSpan frameClock)
    {
        if (!_frameLoop)
            return;
        Tick();
        _topLevel?.RequestAnimationFrame(OnAnimationFrame);
    }

    /// <summary>The viewport took the keyboard: a text box that still had the keyboard in Avalonia must let go, or the keys would never reach the shortcuts.</summary>
    private void OnFocusedPanelChanged(AppPanel panel)
    {
        if (panel == AppPanel.Viewport)
            TopLevel.GetTopLevel(this)?.Focus(); // same as AssetPanelControl: takes the keyboard from a text box
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        PanelShortcuts.Unregister(_shortcuts);
        SparkyContext.FocusedPanelChanged -= OnFocusedPanelChanged;
        _frameLoop = false;
        StopViewerPump();
        _topLevel = null;
        _timer.Stop();
        AbortDrag();
        _gizmo = null;
        _gizmos = [];
        _scene = null;
        _pointer = null;
        _engine?.Dispose();
        _engine = null;
        if (OperatingSystem.IsWindows())
            ImageTextureService.Instance.ImageReady -= OnImageReady;
        _worker?.Dispose();
        _worker = null;
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>
    /// A still image finished loading (worker thread). The picture signature has not changed, so the next tick would skip the request: forget it
    /// so the picture is asked for again. Unlike <see cref="Refresh"/> this does not retry failed VIDEO files.
    /// </summary>
    private void OnImageReady(string path) => _hasSignature = false;

    /// <summary>Forces a new decode on the next tick, retrying files that failed before (e.g. after the proxy files were rebuilt).</summary>
    public void Refresh()
    {
        _retryFailed = true;
        _hasSignature = false;
    }

    private void Tick()
    {
        UpdateFps(false);
        PlaybackManager.Instance.PumpFrame(); // advance the playhead in step with the display, not with the uneven playback timer
        PreviewWorker? worker = _worker;
        if (worker == null)
            return;

        // Wait until Direct3D is up (or has failed: the message strip says why and nothing can be drawn)
        if (_surface?.State != SurfaceState.Ready)
            return;

        UpdateHud(_surface!);

        TimelineContext context = TimelineContext.Instance;
        Timeline? timeline = context.ActiveTimeline;
        if (timeline == null)
        {
            ClearGizmo();
            ShowNothing(worker, null, null);
            return;
        }

        // While the needle is being dragged the engine playhead only moves on release, so follow the preview frame
        int frame = context.ActiveState is { IsScrubbing: true } state ? state.PlayheadFramePreview : timeline.PlayheadPosition;

        // Hear the audio at the playhead while scrubbing / stepping (a short burst per move; playback has its own clock)
        ScrubAudio.Instance.Update(timeline, frame);

        // Playing: the playback engine owns the picture (its own presenter thread, paced by the master clock).
        // This tick only looks ahead and plans; nothing here waits for a picture. Scrubbing the needle or an effect value falls back to the
        // request / answer path below.
        if (TryRunEngine(worker, timeline, context))
        {
            ClearGizmo(); // no controls while playing
            return;
        }

        // What would be shown? Cheap (no decoding), and it also notices edits to clips while the playhead stands still.
        // The scene holds EVERY visible layer with its keyframes already evaluated at this frame.
        ResolveResult resolved = ClipResolver.Resolve(timeline, frame);
        int canvasWidth = timeline.Width, canvasHeight = timeline.Height; // the project's resolution
        // A field of the Effect Controls panel is being dragged: show its value live (nothing is written to the clips until release)
        EffectScrubSession? scrub = SessionManager.Instance.Current as EffectScrubSession;
        RenderScene scene = SceneBuilder.Build(resolved, frame, canvasWidth, canvasHeight, scrub, _projection);

        // On-screen controls follow the scene (so they also follow a move that is being dragged and has not been written to the clip yet)
        bool gizmoChanged = UpdateGizmo(scene, scrub);

        HashCode hash = new();
        hash.Add(timeline);
        hash.Add(canvasWidth); // a new resolution redraws the picture even while paused
        hash.Add(canvasHeight);
        hash.Add(frame);
        hash.Add(resolved.Unsupported.Count);
        hash.Add(PreferProxy);
        hash.Add(_projection);
        resolved.HashLightsInto(ref hash); // a light clip appearing / moving changes the lighting
        foreach (SceneLight light in scene.Environment.Lights)
            hash.Add(light); // ... and so does one that is being dragged in the Effect Controls (the scrubbed value is already in the scene)
        if (scrub != null && scrub.Mask != Components.None)
        {
            hash.Add(scrub.Preview);
            if (scrub.PerClip != null)
            {
                foreach (KeyValuePair<int, ParamValue> value in scrub.PerClip)
                {
                    hash.Add(value.Key);
                    hash.Add(value.Value);
                }
            }
            if (scrub.Companion is { } companion)
            {
                hash.Add(companion.Key);
                hash.Add(companion.Mask);
                foreach (KeyValuePair<int, ParamValue> value in companion.Values)
                {
                    hash.Add(value.Key);
                    hash.Add(value.Value);
                }
            }
            hash.Add(scrub.Mask);
            hash.Add(scrub.ParamKey);
            hash.Add(scrub.Effect);
        }
        System.Text.StringBuilder proxies = new();
        foreach (ResolvedLayer rl in resolved.Layers)
        {
            hash.Add(rl.Clip);
            hash.Add(rl.SourceSeconds);
            hash.Add(rl.Clip.Effects?.ContentHash ?? 0);
            if (rl.Parents != null)
            {
                foreach (ParentClip parent in rl.Parents)
                {
                    hash.Add(parent.Clip);
                    hash.Add(parent.Clip.Effects?.ContentHash ?? 0);
                }
            }
            proxies.Append(LayerSource.ProxyPathOf(rl.Asset)).Append('|');
            if (rl.Asset is SparkyEdit.AssetPanel.ModelAsset filtered)
                hash.Add(filtered.TextureFilter); // a model's texture filtering changed: the picture has to be drawn again
            if (rl.Asset is SparkyEdit.AssetPanel.ModelAsset sized)
                hash.Add(sized.SizeMultiplier);   // so did its size
        }
        string proxyKey = proxies.ToString();
        int signature = hash.ToHashCode();

        if (_hasSignature && signature == _lastSignature && proxyKey == _lastProxies)
        {
            if (FlushOverlay() || gizmoChanged)
                _surface?.RedrawOverlay(); // the picture is the same, only the controls changed (hover, a different selection)
            return;
        }

        if (_hasSignature && !string.Equals(_lastProxies, proxyKey, StringComparison.OrdinalIgnoreCase))
            _retryFailed = true; // a proxy was built since the last try

        _lastSignature = signature;
        _lastProxies = proxyKey;
        _hasSignature = true;
        string time = Timecode.Format(frame, timeline.FrameRate);

        if (scene.Layers.Count == 0)
        {
            FlushOverlay();
            string? message = resolved.Unsupported.Count > 0
                ? $"{resolved.Unsupported[0].Type} clips cannot be previewed yet."
                : null;
            ShowNothing(worker, message, time);
            return;
        }

        List<LayerSource> sources = new(scene.Layers.Count);
        foreach (RenderLayer rl in scene.Layers)
            sources.Add(LayerSource.From(rl.Source, PreferProxy));

        _serial++;
        worker.Request(new PreviewRequest(_serial, frame, scene, sources, _retryFailed, _overlayCurrent));
        _retryFailed = false;
    }

    /// <summary>
    /// True when the playback engine handled this tick (it is, or just became, the owner of the picture). False: the normal path runs; an engine
    /// that was running is stopped first, so the two never draw at the same time.
    /// </summary>
    private bool TryRunEngine(PreviewWorker worker, Timeline timeline, TimelineContext context)
    {
        VideoSurface? surface = _surface;
        bool wanted = surface != null
            && surface.State == SurfaceState.Ready
            && PlaybackManager.Instance.IsPlaying
            && context.ActiveState is not { IsScrubbing: true }
            && SessionManager.Instance.Current is not EffectScrubSession;

        if (!wanted || surface == null)
        {
            if (_engine is { Running: true })
            {
                _engine.Stop();
                _hasSignature = false; // the normal path draws the picture at the playhead again
                _serial++;
            }
            return false;
        }

        _engine ??= new PlaybackEngine(surface);
        if (!_engine.Running)
        {
            // Hand the screen over: forget whatever the request path still has in flight (Cancel also waits for a frame being drawn right now)
            _serial++;
            _shownSerial = _serial;
            worker.Cancel();
            _message.Text = string.Empty;
            _engine.Start();
            _engineShownSeen = _engine.PresentedCount;
        }

        _engine.Projection = _projection;
        _engine.Update(timeline, PreferProxy);
        _hasSignature = false;

        // The readout counts what the presenter really put on screen
        long presented = _engine.PresentedCount;
        int delta = (int)(presented - _engineShownSeen);
        _engineShownSeen = presented;
        UpdateFps(delta > 0, delta);

        double now = _fpsClock.Elapsed.TotalMilliseconds;
        PresentInfo? info = _engine.Info;
        if (info != null && now - _engineInfoMs > 100.0)
        {
            _engineInfoMs = now;
            string time = Timecode.Format(info.Frame, timeline.FrameRate);
            string layers = info.Layers > 1 ? $"{info.Layers} layers   " : string.Empty;
            string backend = surface.BackendName.Length > 0 ? $" [{surface.BackendName}]" : string.Empty;
            _info.Text = $"{time}   {layers}{info.AssetName}   {(info.UsedProxy ? "proxy" : "original")}   decode {info.DecodeMs} ms   present {info.RenderMs:0.0} ms   GPU {info.Decoder}   zero copy{backend}   [playback engine]";
        }
        return true;
    }

    #region Toolbar (HUD)

    private void ClickHud(ViewerHudButton button)
    {
        switch (button)
        {
            case ViewerHudButton.Move: ScreenControls ^= ScreenElementControlType.Move; break;
            case ViewerHudButton.Resize: ScreenControls ^= ScreenElementControlType.Resize; break;
            case ViewerHudButton.Rotate: ScreenControls ^= ScreenElementControlType.Rotate; break;
            case ViewerHudButton.CornerPin: ScreenControls ^= ScreenElementControlType.CornerPin; break;
            case ViewerHudButton.Pivot: ScreenControls ^= ScreenElementControlType.Pivot; break;
            case ViewerHudButton.PivotMode:
                PivotPoint = PivotPoint == TransformPivotPoint.IndividualOrigins ? TransformPivotPoint.BoundingBoxCenter : TransformPivotPoint.IndividualOrigins;
                break;
            case ViewerHudButton.Space:
                TransformSpace = TransformSpace == TransformSpace.Global ? TransformSpace.Local : TransformSpace.Global;
                break;
            case ViewerHudButton.Snap: Snapping = !Snapping; break;
            case ViewerHudButton.Settings: _hudPanel = !_hudPanel; break;
            case ViewerHudButton.FovDown: StepFov(-5f); break;
            case ViewerHudButton.FovUp: StepFov(5f); break;
            case ViewerHudButton.Projection:
                Projection = Projection == ViewportProjection.Orthographic ? ViewportProjection.Perspective : ViewportProjection.Orthographic;
                break;
        }
        _hudKey = string.Empty; // draw the buttons again right away
    }

    private void StepFov(float delta) => SetFov(SceneProjection.FieldOfViewDegrees + delta);

    /// <summary>Sets the field of view of the perspective camera (degrees, whole numbers, kept inside the allowed range) and draws the picture again.</summary>
    private void SetFov(double degrees)
    {
        SceneProjection.FieldOfViewDegrees = Math.Round(degrees);
        _fovSlider.Value = SceneProjection.FieldOfViewDegrees;
        _hasSignature = false; // draw the picture again with the new camera
    }

    /// <summary>
    /// Keys while a number is being typed into the FOV value: digits, Backspace, Enter (apply) and Esc (cancel). Every other key is swallowed so the
    /// letters do not toggle the controls meanwhile. False when nothing is being typed. Called by the viewport's shortcuts.
    /// </summary>
    public bool HandleFovKey(Avalonia.Input.KeyEventArgs e)
    {
        if (_fovEdit == null)
            return false;
        Avalonia.Input.Key k = e.Key;
        if (k is >= Avalonia.Input.Key.D0 and <= Avalonia.Input.Key.D9 && e.KeyModifiers == Avalonia.Input.KeyModifiers.None)
        {
            if (_fovEdit.Length < 3)
                _fovEdit += (char)('0' + (k - Avalonia.Input.Key.D0));
        }
        else if (k is >= Avalonia.Input.Key.NumPad0 and <= Avalonia.Input.Key.NumPad9)
        {
            if (_fovEdit.Length < 3)
                _fovEdit += (char)('0' + (k - Avalonia.Input.Key.NumPad0));
        }
        else if (k == Avalonia.Input.Key.Back)
        {
            if (_fovEdit.Length > 0)
                _fovEdit = _fovEdit[..^1];
        }
        else if (k is Avalonia.Input.Key.Enter or Avalonia.Input.Key.Return)
        {
            if (double.TryParse(_fovEdit, out double typed))
                SetFov(typed);
            _fovEdit = null;
        }
        else if (k == Avalonia.Input.Key.Escape)
        {
            _fovEdit = null;
        }
        return true;
    }

    /// <summary>Redraws the toolbar when what it shows changed and hands the pictures to the renderer. UI thread, every tick (a string compare when nothing changed).</summary>
    private void UpdateHud(VideoSurface surface)
    {
        float scale = surface.PixelScale > 0f ? surface.PixelScale : 1f;
        ViewerHudState state = new(_controls, _pivot == TransformPivotPoint.BoundingBoxCenter, _transformSpace == TransformSpace.Local, _snapping, _projection == ViewportProjection.Perspective, _hudHover, _hudPanel, (float)SceneProjection.FieldOfViewDegrees, _fovEdit);
        string key = state.Key + "|" + scale;
        bool changed = false;
        if (key != _hudKey)
        {
            _hudKey = key;
            _hud.BuildToolbar(state, scale);
            _hud.BuildPanel(state, scale);
            _hud.BuildTip(state, scale);
            changed = true;
        }

        // top left corner, the tooltip to the right of the hovered button
        int gap = (int)(8 * scale);
        int origin = (int)(12 * scale);
        changed |= PlaceHud(_hud.Toolbar, origin, origin);
        int panelX = origin + _hud.Toolbar.Width + gap;
        changed |= PlaceHud(_hud.Panel, panelX, origin);
        if (_hud.Tip.Present && state.Hover is { } hovered && _hud.TryGetRect(hovered, out float bx, out float by, out float bw, out float bh))
        {
            // a toolbar button: right of the toolbar, and of the panel when it is out (so the tooltip never covers it); a panel button: right of the button
            float left = hovered >= ViewerHudButton.FovDown ? bx + bw + gap
                : _hud.Panel.Present ? panelX + _hud.Panel.Width + gap
                : origin + _hud.Toolbar.Width + gap;
            int ph = surface.PixelSize.Height;
            int ty = Math.Clamp((int)(by + bh / 2f - _hud.Tip.Height / 2f), gap, Math.Max(gap, ph - _hud.Tip.Height - gap));
            changed |= PlaceHud(_hud.Tip, (int)left, ty);
        }

        if (!changed && !_hud.Toolbar.Upload && !_hud.Panel.Upload && !_hud.Tip.Upload && !_hud.Toolbar.Remove && !_hud.Panel.Remove && !_hud.Tip.Remove)
            return;

        surface.WithRenderer(r =>
        {
            PushHud(r, HudToolbarId, _hud.Toolbar);
            PushHud(r, HudPanelId, _hud.Panel);
            PushHud(r, HudTipId, _hud.Tip);
        });
        surface.RedrawOverlay(); // the picture on screen is the same: draw it again so the toolbar shows
    }

    private static bool PlaceHud(SparkyEdit.SceneViewerPanel.HudImage image, int x, int y)
    {
        if (!image.Present || (image.X == x && image.Y == y))
            return false;
        image.X = x;
        image.Y = y;
        image.Moved = true;
        return true;
    }

    private static void PushHud(DiligentRenderer r, int id, SparkyEdit.SceneViewerPanel.HudImage image)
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

    #endregion

    #region On-screen controls

    private static IEffectCommands Commands => global::SparkyEdit.TimelinePanel.Features.EffectCommands.Instance;

    /// <summary>
    /// Works out which controls to show for this scene and hands them to the renderer when they changed. UI thread, every tick.
    /// Returns true when the overlay that the renderer holds is now different (the caller redraws the picture if it does not draw one anyway).
    /// </summary>
    private bool UpdateGizmo(RenderScene scene, EffectScrubSession? scrub)
    {
        VideoSurface? surface = _surface;
        _scene = scene;
        if (surface == null)
            return false;

        List<ViewerGizmo> next = [];
        if (surface.State == SurfaceState.Ready)
        {
            // Esc (or anything else that ended the scrub session) cancels a drag in progress
            if (_drag != null && SessionManager.Instance.Current is not EffectScrubSession)
                AbortDrag();

            (int width, int height) = surface.PixelSize;
            if (_controls != ScreenElementControlType.None)
                next = ViewerGizmo.FindAll(scene, width, height, _drag?.ClipIds, _pivot, _transformSpace, _boxMemory, scrub);
        }

        // Not handed to the renderer here: that would make the UI thread wait for the frame the worker is drawing right now (one lock), and the
        // UI work and the drawing would run one after the other instead of side by side. The next request carries the controls instead.
        return ApplyGizmo(surface, next, direct: false);
    }

    /// <summary>Makes sure the renderer holds the current controls (used where no new picture is requested). True when it had to change them.</summary>
    private bool FlushOverlay()
    {
        VideoSurface? surface = _surface;
        if (surface == null || surface.State != SurfaceState.Ready || surface.HoldsOverlay(_overlayCurrent))
            return false;
        surface.SetOverlay(_overlayCurrent);
        return true;
    }

    /// <summary>No controls (playing, no project, ...).</summary>
    private void ClearGizmo()
    {
        AbortDrag();
        if (_surface != null)
            ApplyGizmo(_surface, []);
    }

    private bool ApplyGizmo(VideoSurface surface, List<ViewerGizmo> next, bool direct = true)
    {
        _gizmos = next;

        // Highlighted while the mouse is over the picture / a handle, and all the time during a drag
        ScreenElementControlType hit = ScreenElementControlType.None;
        int handle = -1;
        ViewerGizmo? active = null;
        if (_drag is { } drag)
        {
            foreach (ViewerGizmo g in next)
            {
                if (g.Clip.Id == drag.PrimaryId)
                    active = g;
            }
            if (active != null)
            {
                hit = drag.ControlType;
                handle = drag.Handle;
            }
        }
        else if (_pointer is { } p)
        {
            foreach (ViewerGizmo g in next)
            {
                ScreenElementControlType t = HitTest(g, p.X, p.Y, surface.PixelScale, out int h);
                if (t != ScreenElementControlType.None)
                {
                    active = g;
                    hit = t;
                    handle = h;
                    break;
                }
            }
        }
        _gizmo = active ?? (next.Count > 0 ? next[0] : null);
        if (hit == ScreenElementControlType.Rotate && handle == -1)
            handle = ViewerGizmo.RotateHandle;
        surface.CursorShape = CursorFor(active, hit, handle);

        bool marquee = _pick is { Active: true };
        bool has = next.Count > 0 || marquee || _guides.Count > 0;
        HashCode fp = new();
        foreach (ViewerGizmo g in next)
        {
            bool isActive = ReferenceEquals(g, active);
            bool hot = isActive && hit == ScreenElementControlType.Move && handle == -1; // only the picture itself gets the soft fill, not an axis arrow
            fp.Add(g.Fingerprint(hot, _controls, isActive ? (hit == ScreenElementControlType.CornerPin ? handle + 1000 : handle) : -1, isActive ? PivotSnapDots() : ViewerGizmo.NoSnapDots));
        }
        foreach (SnapGuide guide in _guides)
        {
            fp.Add(guide.Vertical);
            fp.Add((int)MathF.Round(guide.Position * 4f));
        }
        int fingerprint = HashCode.Combine(fp.ToHashCode(), marquee ? PickFingerprint(_pick!) : 0);
        if (has == _overlayShown && fingerprint == _overlayFingerprint)
        {
            if (direct && !surface.HoldsOverlay(_overlayCurrent))
            {
                surface.SetOverlay(_overlayCurrent); // a request that carried it never got drawn
                return true;
            }
            return false;
        }

        _overlayShown = has;
        _overlayFingerprint = fingerprint;

        _overlayQuads.Clear();
        foreach (ViewerGizmo g in next)
        {
            bool isActive = ReferenceEquals(g, active);
            bool hot = isActive && hit == ScreenElementControlType.Move && handle == -1;
            g.AppendQuads(_overlayQuads, hot, surface.PixelScale, _controls, isActive ? handle : -1, isActive ? hit : ScreenElementControlType.None, isActive ? PivotSnapDots() : ViewerGizmo.NoSnapDots);
        }
        ViewerGizmo.AppendGuides(_overlayQuads, _guides, surface.PixelScale);
        if (_pick is { Active: true } band)
        {
            foreach (GizmoMember inBand in band.Hits)
                ViewerGizmo.AppendBoxOutline(_overlayQuads, inBand, surface.PixelScale, true); // what the band would select
            ViewerGizmo.AppendMarquee(_overlayQuads, new Vector2(band.Start.X, band.Start.Y), band.Current, surface.PixelScale);
        }
        _overlayCurrent = _overlayQuads.ToArray();
        if (direct)
            surface.SetOverlay(_overlayCurrent);
        return true;
    }

    /// <summary>While a pivot drag runs with Shift held: which snap point the pivot is on (-1: none), so the overlay shows the snap points. Otherwise <see cref="ViewerGizmo.NoSnapDots"/>.</summary>
    private int PivotSnapDots() => _drag is { ControlType: ScreenElementControlType.Pivot, ShiftHeld: true } d ? d.SnapIndex : ViewerGizmo.NoSnapDots;

    /// <summary>What a mouse press at this window pixel would grab, given the toggles: the pivot, a 3D handle, a corner pin handle (Corner Pin), a resize handle (Resize), the picture (Move) or nothing.</summary>
    private ScreenElementControlType HitTest(ViewerGizmo gizmo, float x, float y, float pixelScale, out int handle)
    {
        handle = -1;
        if ((_controls & ScreenElementControlType.Pivot) != 0 && gizmo.CanPivot && gizmo.HitPivot(x, y, pixelScale))
        {
            handle = ViewerGizmo.PivotHandle;
            return ScreenElementControlType.Pivot;
        }
        if (gizmo.HasDepthControls) // a 2D element only has the 2D controls; a 3D element always gets the 3D ones
        {
            int extra = gizmo.HitExtra(x, y, pixelScale, _controls);
            if (extra != -1)
            {
                handle = extra;
                return extra is ViewerGizmo.YawHandle or ViewerGizmo.PitchHandle ? ScreenElementControlType.Rotate : ScreenElementControlType.Move;
            }
        }
        if ((_controls & ScreenElementControlType.Rotate) != 0 && gizmo.HitRotate(x, y, pixelScale))
        {
            handle = ViewerGizmo.RotateHandle;
            return ScreenElementControlType.Rotate;
        }
        if ((_controls & ScreenElementControlType.CornerPin) != 0 && gizmo.CanPin)
        {
            handle = gizmo.HitPin(x, y, pixelScale); // 4 corners on a flat element, the 8 corners of the box on a 3D one
            if (handle >= 0)
                return ScreenElementControlType.CornerPin;
        }
        if ((_controls & ScreenElementControlType.Resize) != 0)
        {
            handle = gizmo.IsVolume ? gizmo.HitBoxHandle(x, y, pixelScale) : gizmo.HitHandle(x, y, pixelScale);
            if (handle >= 0)
                return ScreenElementControlType.Resize;
        }
        if ((_controls & ScreenElementControlType.Move) != 0 && gizmo.ContainsBody(x, y))
            return ScreenElementControlType.Move;
        return ScreenElementControlType.None;
    }

    /// <summary>Angle of a window pixel around <paramref name="center"/> in degrees: 0 = right, increasing CLOCKWISE on screen (window Y points down).</summary>
    private static double AngleDegrees(Vector2 center, float x, float y) => Math.Atan2(y - center.Y, x - center.X) * 180.0 / Math.PI;

    private static ViewerCursor CursorFor(ViewerGizmo? gizmo, ScreenElementControlType hit, int handle)
    {
        if (hit == ScreenElementControlType.Move || hit == ScreenElementControlType.CornerPin || hit == ScreenElementControlType.Pivot)
            return ViewerCursor.Move; // a pin corner goes any way: four arrows
        if (hit == ScreenElementControlType.Rotate)
            return ViewerCursor.Rotate;
        if (hit == ScreenElementControlType.Resize && gizmo != null && handle >= 0)
            return gizmo.CursorForHandle(handle);
        return ViewerCursor.Arrow;
    }

    private static int PickFingerprint(PickState pick)
    {
        HashCode h = new();
        h.Add((int)MathF.Round(pick.Start.X));
        h.Add((int)MathF.Round(pick.Start.Y));
        h.Add((int)MathF.Round(pick.Current.X));
        h.Add((int)MathF.Round(pick.Current.Y));
        foreach (GizmoMember hit in pick.Hits)
            h.Add(hit.Clip.Id);
        return h.ToHashCode();
    }

    private bool OnGizmoPress(SurfacePointer pointer)
    {
        _pointer = (pointer.X, pointer.Y);

        if (_surface is not { State: SurfaceState.Ready } surface)
            return false; // (with every control switched off a click still selects: there are just no handles to hit)

        // The toolbar swallows the click
        if (_hud.HitToolbar(pointer.X, pointer.Y, out ViewerHudButton? clicked))
        {
            if (clicked == ViewerHudButton.FovValue)
            {
                _fovScrub = (pointer.X, SceneProjection.FieldOfViewDegrees, false);
                return true; // keep the mouse: moving it changes the value
            }
            _fovEdit = null;
            if (clicked is { } button)
                ClickHud(button);
            return false;
        }
        _fovEdit = null; // a click anywhere else ends typing
        if (_drag != null || _pick != null || PlaybackManager.Instance.IsPlaying || SessionManager.Instance.IsActive)
            return false; // never cancel somebody else's drag by starting ours

        (int width, int height) = surface.PixelSize;
        List<GizmoMember> boxes = _scene is { } scene ? ViewerGizmo.FindBoxes(scene, width, height) : [];
        GizmoMember? top = null; // the topmost picture under the mouse
        foreach (GizmoMember box in boxes)
        {
            if (box.Contains(pointer.X, pointer.Y))
            {
                top = box;
                break;
            }
        }

        // 1. A control of the selection (Ctrl always means "change the selection" instead). Handles of any box win over the body of another.
        if (!pointer.Ctrl)
        {
            ViewerGizmo? bodyGizmo = null;
            int bodyHandle = -1;
            foreach (ViewerGizmo gizmo in _gizmos)
            {
                ScreenElementControlType type = HitTest(gizmo, pointer.X, pointer.Y, surface.PixelScale, out int handle);
                if (type == ScreenElementControlType.None)
                    continue;

                if (type == ScreenElementControlType.Move && handle == -1)
                {
                    // A picture on top of the selection is clicked, not dragged through
                    if (top != null)
                    {
                        bool inSelection = false;
                        foreach (GizmoMember m in gizmo.Members)
                            inSelection |= m.Clip.Id == top.Clip.Id;
                        if (!inSelection)
                            continue;
                    }
                    if (bodyGizmo == null)
                    {
                        bodyGizmo = gizmo;
                        bodyHandle = handle;
                    }
                    continue;
                }
                return BeginDrag(gizmo, type, handle, pointer);
            }
            if (bodyGizmo != null)
                return BeginDrag(bodyGizmo, ScreenElementControlType.Move, bodyHandle, pointer);
        }

        // 2. Otherwise a click picks the picture under the mouse and a drag draws a marquee
        HashSet<int> initial = [];
        foreach (Clip selected in TimelineEditor.Clips.GetSelected())
            initial.Add(selected.Id);
        _pick = new PickState
        {
            Start = pointer,
            Boxes = boxes,
            Initial = initial,
            HitClip = top?.Clip,
            Current = new Vector2(pointer.X, pointer.Y),
        };
        return true; // take the mouse until the button is released
    }

    private bool BeginDrag(ViewerGizmo gizmo, ScreenElementControlType type, int handle, SurfacePointer pointer)
    {
        EffectRef transform = EffectRegistry.Transform.Ref;
        string key = type switch
        {
            ScreenElementControlType.Resize => "scale",
            ScreenElementControlType.Rotate => "rotation",
            ScreenElementControlType.CornerPin => CornerPin.KeysFor(gizmo.Clip.Type)[Math.Clamp(handle, 0, gizmo.PinCount - 1)], // one Pin point per corner handle
            ScreenElementControlType.Pivot => "anchor",
            _ => "position",
        };

        // Every selected clip is edited together, each from its OWN start value (so a group moves / scales / turns relative to where each clip is)
        List<Clip> clips = [];
        Dictionary<int, ParamValue> starts = [];
        foreach (GizmoMember m in gizmo.Members)
        {
            clips.Add(m.Clip);
            starts[m.Clip.Id] = ClipEffects.Get(m.Clip.Effects, transform, key, m.LocalFrame);
        }
        ParamValue start = starts[gizmo.Clip.Id];
        HashSet<int> ids = [.. starts.Keys];

        // The same session the Position / Scale / Rotation field of the Effect Controls panel uses while it is dragged: the viewer and the panel show the
        // value live, nothing is written to the clips until the mouse is released (one undo step), and Esc puts everything back.
        // One session edits one parameter, so with several toggles on the press decides: a handle scales / turns, the inside of the box moves.
        Commands.BeginScrub(clips, transform, key);
        if (SessionManager.Instance.Current is not EffectScrubSession)
            return false;

        // Median Point: the clips turn as ONE element around the centre of the group's box, so each clip's Position changes along with its Rotation.
        // (The 3D yaw / pitch handles always act on each clip on its own.)
        bool together = _pivot == TransformPivotPoint.BoundingBoxCenter && gizmo.IsGroup
            && type == ScreenElementControlType.Rotate && handle is not (ViewerGizmo.YawHandle or ViewerGizmo.PitchHandle);

        // Resize is anchored to the OPPOSITE handle: one clip always scales around it (its Position changes to keep that handle still), several clips only
        // with Median Point (with Individual Origins each clip scales around its own origin)
        // A SIDE handle on several clips always stretches the selection as one piece (the box stays as it is and grows one way from the opposite side, the clips deform
        // inside it), whatever the pivot switch says: each clip scaling around its own origin would spread the clips out in every direction instead.
        bool groupSideStretch = type == ScreenElementControlType.Resize && gizmo.IsGroup && handle >= 4 && !gizmo.IsVolume;
        bool anchored = type == ScreenElementControlType.Resize && (!gizmo.IsGroup || _pivot == TransformPivotPoint.BoundingBoxCenter || groupSideStretch);
        Dictionary<int, ParamValue>? positionStarts = null;
        if (together || anchored)
        {
            positionStarts = new Dictionary<int, ParamValue>();
            foreach (GizmoMember m in gizmo.Members)
                positionStarts[m.Clip.Id] = ClipEffects.Get(m.Clip.Effects, transform, "position", m.LocalFrame);
        }
        Vector2 pivotOffset = gizmo.Center - gizmo.CanvasCenter;
        // 3D clips orbit in WORLD space (Position Z and perspective matter), so the pivot is the box centre put back into the world at the group's mean depth
        Vector3? pivotWorld = null;
        if (together && gizmo.HasDepthControls && gizmo.Members[0].Info is { } mapInfo)
        {
            float depth = 0f, count = 0f;
            foreach (GizmoMember m in gizmo.Members)
            {
                if (m.Info is { } mi) { depth += mi.PivotWorld.Z; count++; }
            }
            pivotWorld = mapInfo.Map.FromWindow(gizmo.Center, count > 0f ? depth / count : 0f);
        }
        SnapTargets? snap = BuildSnapTargets(gizmo, ids);

        if (type == ScreenElementControlType.Pivot)
        {
            GizmoMember member = gizmo.Members[0];
            if (member.Info is not { Pivot: { } pivotScreen })
            {
                Commands.EndScrub(false);
                return false;
            }
            _drag = new GizmoDrag
            {
                PrimaryId = gizmo.Clip.Id,
                ClipIds = ids,
                Starts = starts,
                ControlType = ScreenElementControlType.Pivot,
                Start = pointer,
                StartValue = start,
                Handle = handle,
                Gizmo = gizmo,
                Member = member,
                AnchorStart = start,
                PositionStart = ClipEffects.Get(member.Clip.Effects, transform, "position", member.LocalFrame),
                ScaleStart = ClipEffects.Get(member.Clip.Effects, transform, "scale", member.LocalFrame),
                RotationStart = ClipEffects.Get(member.Clip.Effects, transform, "rotation", member.LocalFrame),
                PivotScreenStart = pivotScreen,
            };
            return true;
        }

        if (type == ScreenElementControlType.CornerPin && gizmo.IsVolume)
        {
            // A real 3D object: the corner moves in the plane parallel to the screen through where it is now, expressed in the box's own units
            GizmoMember member = gizmo.Members[0];
            MemberSpace info = member.Info!;
            Vector3 corner = Vector3.Transform(new Vector3((float)(start.X - 0.5), (float)(0.5 - start.Y), (float)(start.Z - 0.5)), info.BoxToWorld);
            _drag = new GizmoDrag
            {
                PrimaryId = gizmo.Clip.Id,
                ClipIds = ids,
                Starts = starts,
                ControlType = ScreenElementControlType.CornerPin,
                Start = pointer,
                StartValue = start,
                Handle = handle,
                Gizmo = gizmo,
                Member = member,
                HandleStart = gizmo.PinPoint(handle),
                PinWorldStart = corner,
            };
            return true;
        }

        if (type == ScreenElementControlType.CornerPin)
        {
            // The pin point is a position in the picture's own 0..1 box. The mouse is measured against the picture's UNPINNED rectangle on screen
            // (so the maths does not change while the corner is being dragged); the corner then moves by how far the mouse moved in those units.
            GizmoMember member = gizmo.Members[0];
            if (member.ToBoxUnits(pointer.X, pointer.Y) is not { } startUnits)
            {
                Commands.EndScrub(false); // the rectangle is edge-on: no way to tell where a pixel is in it
                return false;
            }
            _drag = new GizmoDrag
            {
                PrimaryId = gizmo.Clip.Id,
                ClipIds = ids,
                Starts = starts,
                ControlType = ScreenElementControlType.CornerPin,
                Start = pointer,
                StartValue = start,
                Handle = handle,
                PinMember = member,
                PinStartUnits = startUnits,
            };
            return true;
        }

        if (type == ScreenElementControlType.Rotate)
        {
            Vector2 pivot = gizmo.RotationCenter; // Rotation turns around the pivot (the Anchor Point)
            _drag = new GizmoDrag
            {
                PrimaryId = gizmo.Clip.Id,
                ClipIds = ids,
                Starts = starts,
                ControlType = ScreenElementControlType.Rotate,
                Gizmo = gizmo,
                Start = pointer,
                StartValue = start,
                Center = pivot,
                LastAngle = AngleDegrees(pivot, pointer.X, pointer.Y), // (unused by yaw / pitch)
                Handle = handle,
                Together = together,
                PositionStarts = positionStarts,
                PivotOffset = pivotOffset,
                PivotWorld = pivotWorld,
                CanvasPixelWidth = Math.Max(1.0, gizmo.CanvasPixelWidth),
                CanvasPixelHeight = Math.Max(1.0, gizmo.CanvasPixelHeight),
            };
            return true;
        }

        if (type == ScreenElementControlType.Resize && gizmo.IsVolume)
        {
            // A real 3D object: scale along the box's own axes around the opposite corner / face (it stays where it is). Corners scale all three axes,
            // a face centre only its own axis. The factor is how far the mouse got along the line from the fixed point to the handle on screen.
            GizmoMember member = gizmo.Members[0];
            Vector3 local = ViewerGizmo.BoxHandleLocal(handle);
            Vector3 opposite = -local;
            Vector2? fixedScreen = member.Info!.ProjectBox(opposite);
            if (fixedScreen == null)
            {
                Commands.EndScrub(false);
                return false;
            }
            _drag = new GizmoDrag
            {
                PrimaryId = gizmo.Clip.Id,
                ClipIds = ids,
                Starts = starts,
                ControlType = ScreenElementControlType.Resize,
                Start = pointer,
                StartValue = start,
                Gizmo = gizmo,
                Handle = handle,
                Member = member,
                Anchor = fixedScreen.Value,
                HandleStart = gizmo.BoxHandlePoint(handle),
                BoxOpposite = opposite,
                BoxAxes = handle < 8 ? 7 : 1 << ViewerGizmo.BoxHandleAxis(handle),
                BoxUniformLock = ClipEffects.Get(member.Clip.Effects, transform, "uniformScale", member.LocalFrame).AsBool,
                ScaleStart = start,
                AnchorStart = ClipEffects.Get(member.Clip.Effects, transform, "anchor", member.LocalFrame),
                PositionStart = ClipEffects.Get(member.Clip.Effects, transform, "position", member.LocalFrame),
                RotationStart = ClipEffects.Get(member.Clip.Effects, transform, "rotation", member.LocalFrame),
            };
            return true;
        }

        if (type == ScreenElementControlType.Resize && !gizmo.IsVolume && !gizmo.IsGroup && gizmo.Members.Count == 1 && RenderMode.IsThreeD(gizmo.Clip)
            && gizmo.Members[0].Info != null && BeginPlaneResize(gizmo, gizmo.Members[0], handle, pointer, ids, starts, start, transform) is { } planeDrag)
        {
            // A flat picture in the 3D scene (3D image / video): it has 4 corners but lives in 3D (rotation X / Y, Z, perspective), so the resize is worked out ON ITS PLANE
            _drag = planeDrag;
            return true;
        }

        if (type == ScreenElementControlType.Resize)
        {
            // The handle opposite to the dragged one stays put. Sizes are measured along the box's own sides (they turn with a rotated clip / box).
            Vector2 anchor = gizmo.HandlePoint(ViewerGizmo.OppositeHandle(handle));
            Vector2 handleStart = gizmo.HandlePoint(handle);
            Vector2 axisU = gizmo.AxisU, axisV = gizmo.AxisV;
            Vector2 fromAnchor = handleStart - anchor;
            double boxAngle = Math.Atan2(axisU.Y, axisU.X);
            Dictionary<int, double> angles = [];
            Dictionary<int, PinStart>? pinStarts = anchored && gizmo.IsGroup ? [] : null;
            foreach (GizmoMember m in gizmo.Members)
            {
                Vector2 side = m.TopRight - m.TopLeft;
                double a = Math.Atan2(side.Y, side.X) - boxAngle;
                angles[m.Clip.Id] = gizmo.IsGroup ? a : 0.0;

                // A clip turned against the box cannot follow a NON-uniform resize with Scale + Rotation alone (the picture would have to shear):
                // its Corner Pin points take the stretch instead, so remember where its rectangle and its pin points are now
                if (pinStarts != null && CornerPin.KeysFor(m.Clip.Type).Count == 4 && !CornerPin.HasDepth(m.Clip.Type))
                {
                    Vector2[] f = m.FrameCorners;
                    ParamValue[] points = new ParamValue[4];
                    for (int i = 0; i < 4; i++)
                        points[i] = ClipEffects.Get(m.Clip.Effects, transform, CornerPin.FlatKeys[i], m.LocalFrame);
                    pinStarts[m.Clip.Id] = new PinStart(f[0], f[1] - f[0], f[3] - f[0], points);
                }
            }

            _drag = new GizmoDrag
            {
                PrimaryId = gizmo.Clip.Id,
                ClipIds = ids,
                Starts = starts,
                ControlType = ScreenElementControlType.Resize,
                Start = pointer,
                StartValue = start,
                Gizmo = gizmo,
                Center = gizmo.Center,
                Handle = handle,
                Anchored = anchored,
                Anchor = anchor,
                HandleStart = handleStart,
                AxisU = axisU,
                AxisV = axisV,
                StartW = Vector2.Dot(fromAnchor, axisU),
                StartH = Vector2.Dot(fromAnchor, axisV),
                ClipAngles = angles,
                PinStarts = pinStarts,
                CanvasCenter = gizmo.CanvasCenter,
                Snap = snap,
                PositionStarts = positionStarts,
                PivotOffset = anchor - gizmo.CanvasCenter,
                CanvasPixelWidth = Math.Max(1.0, gizmo.CanvasPixelWidth),
                CanvasPixelHeight = Math.Max(1.0, gizmo.CanvasPixelHeight),
            };
            return true;
        }

        // One window pixel in Position units: Position 100 = one canvas (width for X, height for Y), see ScenePolicy.PositionPercentOfCanvas
        double perPercent = 100.0 / ScenePolicy.PositionPercentOfCanvas;
        _drag = new GizmoDrag
        {
            PrimaryId = gizmo.Clip.Id,
            ClipIds = ids,
            Starts = starts,
            ControlType = ScreenElementControlType.Move,
            Gizmo = gizmo,
            Snap = snap,
            StartBounds = gizmo.Bounds,
            CanvasPixelWidth = Math.Max(1.0, gizmo.CanvasPixelWidth),
            CanvasPixelHeight = Math.Max(1.0, gizmo.CanvasPixelHeight),
            Start = pointer,
            StartValue = start,
            UnitsPerPixelX = perPercent / Math.Max(1.0, gizmo.CanvasPixelWidth),
            UnitsPerPixelY = perPercent / Math.Max(1.0, gizmo.CanvasPixelHeight) * (ScenePolicy.PositionYPointsDown ? 1.0 : -1.0),
            // One window pixel in world units is CanvasWorldHeight / canvas pixel height; Position Z is PositionZWorldPerUnit world units per unit
            UnitsPerPixelZ = ScenePolicy.CanvasWorldHeight / Math.Max(1.0, gizmo.CanvasPixelHeight) / ScenePolicy.PositionZWorldPerUnit,
            Handle = handle,
        };
        return true;
    }

    /// <summary>
    /// The lines a dragged 2D element snaps to: the viewport (canvas) edges and centre, and the edges and centre of every other 2D element on screen.
    /// Null for 3D elements (they are never snapped).
    /// </summary>
    private SnapTargets? BuildSnapTargets(ViewerGizmo gizmo, IReadOnlySet<int> ids)
    {
        if (!gizmo.IsFlat || _surface == null)
            return null;

        float left = (float)gizmo.CanvasPixelLeft, top = (float)gizmo.CanvasPixelTop;
        float right = left + (float)gizmo.CanvasPixelWidth, bottom = top + (float)gizmo.CanvasPixelHeight;
        SnapTargets targets = new() { Left = left, Right = right, Top = top, Bottom = bottom };
        targets.X.AddRange([left, (left + right) * 0.5f, right]);
        targets.Y.AddRange([top, (top + bottom) * 0.5f, bottom]);

        if (_scene is { } scene)
        {
            (int width, int height) = _surface.PixelSize;
            foreach (GizmoMember box in ViewerGizmo.FindBoxes(scene, width, height))
            {
                if (ids.Contains(box.Clip.Id) || RenderMode.IsThreeD(box.Clip))
                    continue;
                Vector2 min = Vector2.Min(Vector2.Min(box.TopLeft, box.TopRight), Vector2.Min(box.BottomRight, box.BottomLeft));
                Vector2 max = Vector2.Max(Vector2.Max(box.TopLeft, box.TopRight), Vector2.Max(box.BottomRight, box.BottomLeft));
                targets.X.AddRange([min.X, (min.X + max.X) * 0.5f, max.X]);
                targets.Y.AddRange([min.Y, (min.Y + max.Y) * 0.5f, max.Y]);
            }
        }
        return targets;
    }

    /// <summary>Snaps a move (dx, dy in window pixels): the left / centre / right and top / centre / bottom of the box land on a snap line when within reach. A locked axis is left alone.</summary>
    private void SnapMove(GizmoDrag drag, ref double dx, ref double dy, bool lockX, bool lockY, float threshold)
    {
        if (drag.Snap is not { } t)
            return;
        (Vector2 min, Vector2 max) = drag.StartBounds;
        if (!lockX && ViewerMath.Snap([(float)(min.X + dx), (float)((min.X + max.X) * 0.5 + dx), (float)(max.X + dx)], t.X, threshold, out float moveX, out float lineX))
        {
            dx += moveX;
            _guides.Add(new SnapGuide(true, lineX, t.Top, t.Bottom));
        }
        if (!lockY && ViewerMath.Snap([(float)(min.Y + dy), (float)((min.Y + max.Y) * 0.5 + dy), (float)(max.Y + dy)], t.Y, threshold, out float moveY, out float lineY))
        {
            dy += moveY;
            _guides.Add(new SnapGuide(false, lineY, t.Left, t.Right));
        }
    }

    /// <summary>The size factors along the box's own sides for the mouse position (the Anchor stays put). <paramref name="uniform"/> keeps the shape (Shift turns it off).</summary>
    private static (double Fx, double Fy) ResizeFactors(GizmoDrag drag, Vector2 pointer, bool uniform)
    {
        Vector2 d = pointer - drag.Anchor;
        double w = Vector2.Dot(d, drag.AxisU), h = Vector2.Dot(d, drag.AxisV);
        bool hasW = Math.Abs(drag.StartW) > 1e-3, hasH = Math.Abs(drag.StartH) > 1e-3;
        double fx = hasW ? w / drag.StartW : 1.0, fy = hasH ? h / drag.StartH : 1.0;
        if (uniform)
        {
            if (hasW && hasH)
            {
                Vector2 d0 = drag.HandleStart - drag.Anchor;
                fx = fy = Vector2.Dot(d, d0) / Math.Max(1e-6, d0.LengthSquared()); // the corner follows the mouse along the diagonal
            }
            else if (hasW)
            {
                fy = fx;
            }
            else
            {
                fx = fy;
            }
        }
        return (Math.Max(0.0, fx), Math.Max(0.0, fy));
    }

    /// <summary>Snaps the dragged handle to the snap lines (only while the box's sides run along the screen's axes). Adjusts the factors and adds the guides.</summary>
    private void SnapResize(GizmoDrag drag, ref double fx, ref double fy, bool uniform, float threshold)
    {
        if (drag.Snap is not { } t || !drag.Gizmo.IsAxisAligned)
            return;

        Vector2 u = drag.AxisU, v = drag.AxisV, a = drag.Anchor;
        Vector2 handle = a + u * (float)(fx * drag.StartW) + v * (float)(fy * drag.StartH);
        double bestDistance = double.MaxValue;
        double nfx = fx, nfy = fy;
        SnapGuide? uniformGuide = null;

        for (int axis = 0; axis < 2; axis++) // 0 = the screen's X, 1 = its Y
        {
            float position = axis == 0 ? handle.X : handle.Y;
            if (!ViewerMath.Snap([position], axis == 0 ? t.X : t.Y, threshold, out float delta, out float line))
                continue;

            float uc = axis == 0 ? u.X : u.Y, vc = axis == 0 ? v.X : v.Y;
            bool viaU = Math.Abs(uc) > Math.Abs(vc); // which side of the box runs along this screen axis
            double size0 = viaU ? drag.StartW : drag.StartH;
            float component = viaU ? uc : vc;
            if (Math.Abs(size0) < 1e-3 || Math.Abs(component) < 0.5f)
                continue;

            double f = Math.Max(0.0, (line - (axis == 0 ? a.X : a.Y)) / (component * size0));
            SnapGuide guide = axis == 0 ? new SnapGuide(true, line, t.Top, t.Bottom) : new SnapGuide(false, line, t.Left, t.Right);
            if (!uniform)
            {
                if (viaU)
                    nfx = f;
                else
                    nfy = f;
                _guides.Add(guide);
            }
            else if (Math.Abs(delta) < bestDistance)
            {
                bestDistance = Math.Abs(delta);
                nfx = nfy = f;
                uniformGuide = guide;
            }
        }
        if (uniformGuide is { } g)
            _guides.Add(g);
        fx = nfx;
        fy = nfy;
    }

    /// <summary>
    /// Writes a resize: every clip's Scale (stretched along the box's sides; a clip turned against the box gets the matching mix of both factors),
    /// and - when <see cref="GizmoDrag.Anchored"/> - every clip's Position so the whole thing scales around the anchored handle.
    /// </summary>
    private static void PushResize(GizmoDrag drag, double fx, double fy)
    {
        bool stretched = Math.Abs(fx - fy) > 1e-4; // a uniform resize is a plain scale for every clip, whatever its angle
        double perX = PixelsPerPositionX(drag), perY = PixelsPerPositionY(drag);

        Dictionary<int, ParamValue> scales = new(drag.Starts.Count);
        Dictionary<int, ParamValue>[]? pins = null; // one value per clip for each of the four Corner Pin points
        foreach (KeyValuePair<int, ParamValue> start in drag.Starts)
        {
            double angle = drag.ClipAngles != null && drag.ClipAngles.TryGetValue(start.Key, out double a) ? a : 0.0;
            ParamValue v = start.Value;

            // Turned by something other than a quarter turn against the box + stretched: Scale / Rotation cannot show it (it needs a shear), so the clip keeps its own
            // Scale and the whole stretch goes into its Corner Pin points. A quarter turn is exact with Scale alone (the two factors just swap).
            bool needsPin = stretched && drag.Anchored && drag.PositionStarts != null && Math.Abs(Math.Sin(2.0 * angle)) > 1e-3
                && drag.PinStarts != null && drag.PinStarts.TryGetValue(start.Key, out _);
            if (needsPin)
            {
                PinStart pin = drag.PinStarts![start.Key];
                ParamValue p = drag.PositionStarts![start.Key];
                if (StretchPin(drag, pin, p, perX, perY, fx, fy) is { } points)
                {
                    pins ??= [new(), new(), new(), new()];
                    for (int i = 0; i < 4; i++)
                        pins[i][start.Key] = points[i];
                    scales[start.Key] = v; // unchanged: the pin carries the resize
                    continue;
                }
            }

            double c = Math.Cos(angle), s = Math.Sin(angle);
            double cx = Math.Sqrt(fx * fx * c * c + fy * fy * s * s), cy = Math.Sqrt(fx * fx * s * s + fy * fy * c * c);
            scales[start.Key] = new ParamValue(v.X * cx, v.Y * cy, v.Z, v.W); // Z (depth) is not touched
        }
        ParamValue primary = scales[drag.PrimaryId];

        if (!drag.Anchored || drag.PositionStarts == null)
        {
            Commands.UpdateScrubPerClip(scales, primary, Components.X | Components.Y);
            return;
        }

        Dictionary<int, ParamValue> positions = new(drag.PositionStarts.Count);
        foreach (KeyValuePair<int, ParamValue> start in drag.PositionStarts)
        {
            ParamValue p = start.Value;
            Vector2 offset = new Vector2((float)(p.X * perX), (float)(p.Y * perY)) - drag.PivotOffset; // from the anchored handle
            Vector2 now = drag.PivotOffset + drag.AxisU * (Vector2.Dot(offset, drag.AxisU) * (float)fx) + drag.AxisV * (Vector2.Dot(offset, drag.AxisV) * (float)fy);
            positions[start.Key] = new ParamValue(now.X / perX, now.Y / perY, p.Z, p.W);
        }

        List<ScrubCompanion>? extras = null;
        if (pins != null)
        {
            extras = new List<ScrubCompanion>(4);
            for (int i = 0; i < 4; i++)
                extras.Add(new ScrubCompanion(CornerPin.FlatKeys[i], Components.X | Components.Y, pins[i]));
        }
        Commands.UpdateScrubPerClip(scales, primary, Components.X | Components.Y, new ScrubCompanion("position", Components.X | Components.Y, positions), extras);
    }

    /// <summary>
    /// The four Corner Pin points that make one clip follow a resize that stretches the window by <paramref name="fx"/> along the box's AxisU and <paramref name="fy"/>
    /// along its AxisV, around the clip's origin (its Position is moved separately, around the anchored handle). The stretch is the linear map G = fx*U*U' + fy*V*V' on
    /// screen; in the clip's own 0..1 box that is A = L^-1 * G * L (L = the box's two sides), applied around the origin's place in the box, on top of the pin the clip already has.
    /// Null when the clip's rectangle is degenerate.
    /// </summary>
    private static ParamValue[]? StretchPin(GizmoDrag drag, PinStart pin, ParamValue position, double perX, double perY, double fx, double fy)
    {
        // L: box units -> window pixels (columns = the box's sides)
        double l00 = pin.AcrossSide.X, l10 = pin.AcrossSide.Y, l01 = pin.DownSide.X, l11 = pin.DownSide.Y;
        double det = l00 * l11 - l01 * l10;
        if (Math.Abs(det) < 1e-6)
            return null;

        // G on screen, from the box's own axes
        double ux = drag.AxisU.X, uy = drag.AxisU.Y, vx = drag.AxisV.X, vy = drag.AxisV.Y;
        double g00 = fx * ux * ux + fy * vx * vx, g01 = fx * ux * uy + fy * vx * vy;
        double g10 = g01, g11 = fx * uy * uy + fy * vy * vy;

        // M = G * L
        double m00 = g00 * l00 + g01 * l10, m01 = g00 * l01 + g01 * l11;
        double m10 = g10 * l00 + g11 * l10, m11 = g10 * l01 + g11 * l11;

        // A = L^-1 * M
        double i00 = l11 / det, i01 = -l01 / det, i10 = -l10 / det, i11 = l00 / det;
        double a00 = i00 * m00 + i01 * m10, a01 = i00 * m01 + i01 * m11;
        double a10 = i10 * m00 + i11 * m10, a11 = i10 * m01 + i11 * m11;

        // The clip's origin (where its Position is) in its own 0..1 box: the point the stretch leaves in place
        Vector2 origin = drag.CanvasCenter + new Vector2((float)(position.X * perX), (float)(position.Y * perY));
        double ox = origin.X - pin.TopLeft.X, oy = origin.Y - pin.TopLeft.Y;
        double au = i00 * ox + i01 * oy, av = i10 * ox + i11 * oy;

        ParamValue[] result = new ParamValue[4];
        for (int i = 0; i < 4; i++)
        {
            ParamValue q = pin.Points[i];
            double du = q.X - au, dv = q.Y - av;
            result[i] = new ParamValue(au + a00 * du + a01 * dv, av + a10 * du + a11 * dv, q.Z, q.W);
        }
        return result;
    }

    /// <summary>
    /// Starts the resize of a flat picture that sits in the 3D scene. The mouse is turned into a point of the picture's own plane (the screen -> plane map is
    /// exact, perspective included), so the dragged handle follows the mouse and the opposite handle stays where it is, whatever the picture's rotation / depth.
    /// Null when the picture cannot be mapped (edge on, behind the camera): the plain resize is used then.
    /// </summary>
    private static GizmoDrag? BeginPlaneResize(ViewerGizmo gizmo, GizmoMember member, int handle, SurfacePointer pointer, IReadOnlySet<int> ids,
        IReadOnlyDictionary<int, ParamValue> starts, ParamValue start, EffectRef transform)
    {
        MemberSpace info = member.Info!;
        Clip clip = member.Clip;
        double lw = info.LayerW, lh = info.LayerH;
        if (lw <= 0.0 || lh <= 0.0)
            return null;

        // The layer's own space (centred, Y up) -> world, WITHOUT the pin (the pin is applied to the points below)
        Matrix4x4 toWorld = SceneBuilder.ClipTransform(clip, member.LocalFrame, lw, lh, info.CanvasW, info.CanvasH, null, applyPin: false, bakeRotation: false, flat: false);
        Vector2? Screen(double x, double y) => info.Map.ToWindow(Vector3.Transform(new Vector3((float)x, (float)y, 0f), toWorld));

        Vector2? tl = Screen(-0.5 * lw, 0.5 * lh), tr = Screen(0.5 * lw, 0.5 * lh), br = Screen(0.5 * lw, -0.5 * lh), bl = Screen(-0.5 * lw, -0.5 * lh);
        if (tl == null || tr == null || br == null || bl == null)
            return null;
        Homography? squareToScreen = Homography.SquareToQuad(tl.Value, tr.Value, br.Value, bl.Value);
        Homography? screenToSquare = squareToScreen?.Inverse();
        if (screenToSquare == null)
            return null;

        // A handle in the layer's own space: the corner / side middle of the rectangle, moved by the corner pin when there is one
        Homography? pin = SceneBuilder.PinHomography(clip, member.LocalFrame, lw, lh, null);
        Vector3 HandleLayerPoint(int index)
        {
            (double ux, double uy) = index switch
            {
                0 => (-0.5, 0.5), 1 => (0.5, 0.5), 2 => (0.5, -0.5), 3 => (-0.5, -0.5),
                4 => (0.0, 0.5), 5 => (0.5, 0.0), 6 => (0.0, -0.5), _ => (-0.5, 0.0),
            };
            double x = ux * lw, y = uy * lh;
            if (pin?.Apply(x, y) is { } pinned)
                return new Vector3(pinned.X, pinned.Y, 0f);
            return new Vector3((float)x, (float)y, 0f);
        }

        Vector3 handlePoint = HandleLayerPoint(handle);
        Vector3 fixedPoint = HandleLayerPoint(ViewerGizmo.OppositeHandle(handle));

        return new GizmoDrag
        {
            PrimaryId = gizmo.Clip.Id,
            ClipIds = ids,
            Starts = starts,
            ControlType = ScreenElementControlType.Resize,
            Start = pointer,
            StartValue = start,
            Gizmo = gizmo,
            Handle = handle,
            Member = member,
            HandleStart = gizmo.HandlePoint(handle),
            Anchor = gizmo.HandlePoint(ViewerGizmo.OppositeHandle(handle)),
            PlaneFromScreen = screenToSquare,
            FixedLayer = fixedPoint,
            PlaneHandle = handlePoint,
            ScaleStart = start,
            AnchorStart = ClipEffects.Get(clip.Effects, transform, "anchor", member.LocalFrame),
            PositionStart = ClipEffects.Get(clip.Effects, transform, "position", member.LocalFrame),
            RotationStart = ClipEffects.Get(clip.Effects, transform, "rotation", member.LocalFrame),
        };
    }

    /// <summary>
    /// The size factors (along the picture's own X / Y) of a plane resize for the mouse position: the dragged handle ends up under the mouse (where it was grabbed)
    /// and the opposite handle stays. <paramref name="uniform"/> keeps the shape (Shift turns it off).
    /// </summary>
    private static (double Fx, double Fy)? PlaneFactors(GizmoDrag drag, Vector2 mouse, bool uniform)
    {
        // Shift on a side middle: stretch ONLY that direction (the other axis is never touched). The factor is how far the mouse got along the line on screen
        // from the fixed (opposite) side to the handle. Without Shift the normal (uniform) resize below is used, as before.
        if (!uniform && !ViewerGizmo.IsCornerHandle(drag.Handle))
        {
            Vector2 line = drag.HandleStart - drag.Anchor;
            float lengthSquared = line.LengthSquared();
            if (lengthSquared < 4f)
                return null; // seen edge on: no direction to follow
            Vector2 aim = mouse - (new Vector2(drag.Start.X, drag.Start.Y) - drag.HandleStart);
            double factor = Math.Max(0.01, Vector2.Dot(aim - drag.Anchor, line) / lengthSquared);
            if (!double.IsFinite(factor))
                return null;
            Vector3 toSide = drag.PlaneHandle - drag.FixedLayer!.Value;
            return Math.Abs(toSide.X) > Math.Abs(toSide.Y) ? (factor, 1.0) : (1.0, factor);
        }

        MemberSpace info = drag.Member!.Info!;
        Vector2 target = mouse - (new Vector2(drag.Start.X, drag.Start.Y) - drag.HandleStart);
        Vector2? square = drag.PlaneFromScreen!.Value.Apply(target.X, target.Y);
        if (square == null)
            return null;

        Vector3 fixedPoint = drag.FixedLayer!.Value;
        Vector3 toHandle = drag.PlaneHandle - fixedPoint;
        Vector3 toMouse = new Vector3((float)((square.Value.X - 0.5) * info.LayerW), (float)((0.5 - square.Value.Y) * info.LayerH), 0f) - fixedPoint;

        bool hasX = Math.Abs(toHandle.X) > 1e-6, hasY = Math.Abs(toHandle.Y) > 1e-6;
        double fx = 1.0, fy = 1.0;
        if (hasX && hasY)
        {
            if (uniform)
            {
                fx = fy = (toMouse.X * toHandle.X + toMouse.Y * toHandle.Y) / (toHandle.X * toHandle.X + toHandle.Y * toHandle.Y); // along the diagonal
            }
            else
            {
                fx = toMouse.X / toHandle.X;
                fy = toMouse.Y / toHandle.Y;
            }
        }
        else if (hasX)
        {
            fx = toMouse.X / toHandle.X;
            fy = uniform ? fx : 1.0;
        }
        else if (hasY)
        {
            fy = toMouse.Y / toHandle.Y;
            fx = uniform ? fy : 1.0;
        }
        return (Math.Max(0.0, fx), Math.Max(0.0, fy));
    }

    /// <summary>
    /// The size factor of a 3D resize for the mouse position. The fixed opposite corner / face stays put, so the dragged handle sits at
    /// opposite + factor * (handle - opposite) of the ORIGINAL box, whatever axes are scaled. The factor is the one that puts that point (on screen) closest
    /// to the mouse, found by a search along the line, so a perspective camera does not skew it. The place where the handle was grabbed is kept
    /// (the factor is 1 on the first move).
    /// </summary>
    private static double BoxFactor(GizmoDrag drag, Vector2 mouse)
    {
        Vector2 line = drag.HandleStart - drag.Anchor;
        if (line.LengthSquared() < 4f)
            return 1.0; // the box is seen edge on: there is no direction to follow

        MemberSpace info = drag.Member!.Info!;
        Vector3 opposite = drag.BoxOpposite;
        Vector3 span = ViewerGizmo.BoxHandleLocal(drag.Handle) - opposite;
        Vector2 target = mouse - (new Vector2(drag.Start.X, drag.Start.Y) - drag.HandleStart);

        double Distance(double f)
        {
            Vector2? p = info.ProjectBox(opposite + span * (float)f);
            return p == null ? 1e9 + f : Vector2.Distance(p.Value, target); // behind the camera: far, and farther the bigger f is
        }

        double lo = 0.0, hi = 64.0;
        for (int i = 0; i < 48; i++)
        {
            double a = lo + (hi - lo) / 3.0, b = hi - (hi - lo) / 3.0;
            if (Distance(a) < Distance(b))
                hi = b;
            else
                lo = a;
        }
        return (lo + hi) * 0.5;
    }

    /// <summary>
    /// Writes a 3D resize: Scale along the box's own axes, and Position so the fixed opposite corner / face stays where it is on screen and in space
    /// (a point q of the layer ends up at (q - anchor) * scale * rotation + position, so keeping q still means moving the position by (q - anchor) * (oldScale - newScale) * rotation).
    /// </summary>
    private static void PushResizeBox(GizmoDrag drag, double fx, double fy, double fz)
    {
        MemberSpace info = drag.Member!.Info!;
        ParamValue s0 = drag.ScaleStart;
        ParamValue scale = new(s0.X * fx, s0.Y * fy, s0.Z * fz, s0.W);

        Vector3 fixedPoint = drag.FixedLayer ?? drag.BoxOpposite * (float)info.BoxSize;                // in the layer's own space
        Vector3 anchor = ViewerMath.AnchorToLayer(drag.AnchorStart, info.LayerW, info.LayerH, false);
        Vector3 relative = fixedPoint - anchor;
        Vector3 shrink = new(
            (float)((s0.X - scale.X) / 100.0),
            (float)((s0.Y - scale.Y) / 100.0),
            (float)((s0.Z - scale.Z) / 100.0));
        Vector3 moved = Vector3.TransformNormal(relative * shrink, ViewerMath.RotationMatrix(drag.RotationStart, false));
        Vector3 positionWorld = ViewerMath.PositionToWorld(drag.PositionStart, info.CanvasW, info.CanvasH, false) + moved;
        ParamValue position = ViewerMath.WorldToPosition(positionWorld, drag.PositionStart, info.CanvasW, info.CanvasH, false);

        const Components all = Components.X | Components.Y | Components.Z;
        int id = drag.PrimaryId;
        Commands.UpdateScrubPerClip(
            new Dictionary<int, ParamValue> { [id] = scale }, scale, all,
            new ScrubCompanion("position", all, new Dictionary<int, ParamValue> { [id] = position }));
    }

    /// <summary>
    /// Moves the pivot (Anchor Point) of one element, and its Position by the same amount on screen, so the picture does not move. Shift snaps the pivot to the
    /// nearest of the bounding box's corners, edge middles, face centres and centre (relies on the box, so a sphere snaps to its box too). Free: the pivot follows
    /// the mouse in the plane parallel to the screen through the pivot.
    /// </summary>
    private static void MovePivot(GizmoDrag drag, SurfacePointer pointer)
    {
        MemberSpace info = drag.Member!.Info!;
        bool flat = info.Flat;
        Vector2 mouse = new(pointer.X, pointer.Y);
        drag.ShiftHeld = pointer.Shift;
        drag.SnapIndex = -1;

        Matrix4x4 scaleRotation = ViewerMath.ScaleRotationMatrix(drag.ScaleStart, drag.RotationStart, flat);
        Vector3 startAnchor = ViewerMath.AnchorToLayer(drag.AnchorStart, info.LayerW, info.LayerH, flat);
        Vector3 newAnchor;
        int snap = pointer.Shift ? drag.Gizmo.NearestSnap(mouse) : -1;
        if (snap >= 0)
        {
            drag.SnapIndex = snap;
            newAnchor = ViewerMath.AnchorToLayer(info.Snaps[snap].Anchor, info.LayerW, info.LayerH, flat);
        }
        else
        {
            Vector3 from = info.PivotWorld;
            Vector3 target = info.Map.FromWindow(drag.PivotScreenStart + (mouse - new Vector2(drag.Start.X, drag.Start.Y)), from.Z);
            if (!Matrix4x4.Invert(scaleRotation, out Matrix4x4 inverse))
                return; // scaled to nothing: no way to tell where a pixel is in the layer
            newAnchor = startAnchor + Vector3.TransformNormal(target - from, inverse);
        }

        Vector3 movedInWorld = Vector3.TransformNormal(newAnchor - startAnchor, scaleRotation);
        ParamValue anchor = ViewerMath.LayerToAnchor(newAnchor, drag.AnchorStart, info.LayerW, info.LayerH, flat);
        Vector3 positionWorld = ViewerMath.PositionToWorld(drag.PositionStart, info.CanvasW, info.CanvasH, flat) + movedInWorld;
        ParamValue position = ViewerMath.WorldToPosition(positionWorld, drag.PositionStart, info.CanvasW, info.CanvasH, flat);

        Components mask = flat ? Components.X | Components.Y : Components.X | Components.Y | Components.Z;
        int id = drag.PrimaryId;
        Commands.UpdateScrubPerClip(
            new Dictionary<int, ParamValue> { [id] = anchor }, anchor, mask,
            new ScrubCompanion("position", mask, new Dictionary<int, ParamValue> { [id] = position }));
    }

    /// <summary>Sends the drag's new value to the scrub session: one value for a single clip, one value per clip (each from its own start) for a group.</summary>
    private static void PushDrag(GizmoDrag drag, Components mask, Func<ParamValue, ParamValue> change)
    {
        ParamValue primary = change(drag.StartValue);
        if (!drag.IsGroup)
        {
            Commands.UpdateScrub(primary, mask);
            return;
        }

        Dictionary<int, ParamValue> values = new(drag.Starts.Count);
        foreach (KeyValuePair<int, ParamValue> start in drag.Starts)
            values[start.Key] = change(start.Value);
        Commands.UpdateScrubPerClip(values, primary, mask);
    }

    /// <summary>Shift while turning: 15 degree steps. One clip snaps its absolute angle; a group snaps the turn (each clip keeps its own offset).</summary>
    private static double SnapTurn(GizmoDrag drag, double startAngle, double turn)
        => drag.IsGroup ? Math.Round(turn / 15.0) * 15.0 : Math.Round((startAngle + turn) / 15.0) * 15.0 - startAngle;

    /// <summary>Position units are a percentage of the canvas (X of its width, Y of its height): this is how many window pixels one unit is.</summary>
    private static double PixelsPerPositionX(GizmoDrag drag) => drag.CanvasPixelWidth * ScenePolicy.PositionPercentOfCanvas / 100.0;
    private static double PixelsPerPositionY(GizmoDrag drag) => drag.CanvasPixelHeight * ScenePolicy.PositionPercentOfCanvas / 100.0 * (ScenePolicy.PositionYPointsDown ? 1.0 : -1.0);

    /// <summary>
    /// Group mode "Together": like <see cref="PushDrag"/> (each clip's Rotation / Scale from its own start value), and ALSO moves each clip's Position
    /// so the whole selection turns / scales as one element. <paramref name="moveOffset"/> maps a clip's offset from the pivot (window pixels, Y down) to its new offset.
    /// </summary>
    private static void PushDragTogether(GizmoDrag drag, Components mask, Func<ParamValue, ParamValue> change, Func<Vector2, Vector2> moveOffset)
    {
        ParamValue primary = change(drag.StartValue);
        Dictionary<int, ParamValue> values = new(drag.Starts.Count);
        foreach (KeyValuePair<int, ParamValue> start in drag.Starts)
            values[start.Key] = change(start.Value);

        double perX = PixelsPerPositionX(drag), perY = PixelsPerPositionY(drag);
        Dictionary<int, ParamValue> positions = new(drag.PositionStarts!.Count);
        foreach (KeyValuePair<int, ParamValue> start in drag.PositionStarts!)
        {
            ParamValue p = start.Value;
            // Where this clip's anchor is relative to the canvas centre, in pixels, then relative to the pivot
            Vector2 fromPivot = new Vector2((float)(p.X * perX), (float)(p.Y * perY)) - drag.PivotOffset;
            Vector2 now = drag.PivotOffset + moveOffset(fromPivot);
            positions[start.Key] = new ParamValue(now.X / perX, now.Y / perY, p.Z, p.W); // Z (depth) is not touched
        }

        Commands.UpdateScrubPerClip(values, primary, mask, new ScrubCompanion("position", Components.X | Components.Y, positions));
    }

    /// <summary>
    /// Median Point Rotate on 3D clips: the whole selection turns about the world's Z axis (the view axis) through <paramref name="pivot"/>, like one rigid object.
    /// Each clip's orientation is turned about the WORLD Z (so a tilted clip stays tilted the same way instead of just getting Rotation Z added), and its
    /// Position orbits the pivot in world space (Position Z and perspective are respected; the depth does not change).
    /// </summary>
    private static void PushDragTogether3D(GizmoDrag drag, Vector3 pivot, double turn, double screenDegrees)
    {
        ParamValue primary = ViewerMath.RotateEuler(drag.StartValue, 2, turn, false);
        Dictionary<int, ParamValue> values = new(drag.Starts.Count);
        foreach (KeyValuePair<int, ParamValue> start in drag.Starts)
            values[start.Key] = ViewerMath.RotateEuler(start.Value, 2, turn, false);

        // Clockwise on screen is counter-clockwise by a negative angle in the world (Y up)
        double radians = -screenDegrees * Math.PI / 180.0;
        float cos = (float)Math.Cos(radians), sin = (float)Math.Sin(radians);

        Dictionary<int, ParamValue> positions = new(drag.PositionStarts!.Count);
        foreach (GizmoMember m in drag.Gizmo.Members)
        {
            if (!drag.PositionStarts!.TryGetValue(m.Clip.Id, out ParamValue p))
                continue;
            if (m.Info is not { } info)
            {
                positions[m.Clip.Id] = p;
                continue;
            }
            Vector3 world = ViewerMath.PositionToWorld(p, info.CanvasW, info.CanvasH, false);
            float dx = world.X - pivot.X, dy = world.Y - pivot.Y;
            Vector3 turned = new(pivot.X + dx * cos - dy * sin, pivot.Y + dx * sin + dy * cos, world.Z);
            positions[m.Clip.Id] = ViewerMath.WorldToPosition(turned, p, info.CanvasW, info.CanvasH, false);
        }

        Commands.UpdateScrubPerClip(values, primary, Components.X | Components.Y | Components.Z, new ScrubCompanion("position", Components.X | Components.Y | Components.Z, positions));
    }

    /// <summary>Turns an offset by <paramref name="degrees"/> clockwise on screen (window Y points down, so a plain rotation matrix turns clockwise).</summary>
    private static Vector2 TurnOffset(Vector2 offset, double degrees)
    {
        double radians = degrees * Math.PI / 180.0;
        float cos = (float)Math.Cos(radians), sin = (float)Math.Sin(radians);
        return new Vector2(offset.X * cos - offset.Y * sin, offset.X * sin + offset.Y * cos);
    }

    private void OnGizmoMove(SurfacePointer pointer)
    {
        _pointer = (pointer.X, pointer.Y);

        if (_fovScrub is { } scrub)
        {
            float pxScale = _surface?.PixelScale ?? 1f;
            float step = 3f * (pxScale > 0f ? pxScale : 1f); // one degree per 3 pixels
            float scrubDx = pointer.X - scrub.StartX;
            bool moved = scrub.Moved || MathF.Abs(scrubDx) > step;
            _fovScrub = (scrub.StartX, scrub.StartFov, moved);
            if (moved)
                SetFov(scrub.StartFov + scrubDx / step);
            return;
        }
        TouchViewerPump();

        VideoSurface? surface = _surface;
        if (_pick is { } pick)
        {
            float pixelScale = surface?.PixelScale ?? 1f;
            float threshold = 4f * (pixelScale > 0f ? pixelScale : 1f);
            if (!pick.Active && (Math.Abs(pointer.X - pick.Start.X) >= threshold || Math.Abs(pointer.Y - pick.Start.Y) >= threshold))
                pick.Active = true;
            if (pick.Active)
            {
                UpdatePickBand(pick, pointer);
                PumpDrag(); // redraw the band at the display's rate (like the other drags), not at Avalonia's frame callback's
            }
            return;
        }

        if (_drag is not { } drag)
        {
            // over the toolbar: its button lights up and the picture's controls stay out of it
            _hud.HitToolbar(pointer.X, pointer.Y, out ViewerHudButton? overButton);
            _hudHover = overButton;
            if (surface != null && _hud.HitToolbar(pointer.X, pointer.Y, out _))
            {
                surface.CursorShape = ViewerCursor.Arrow;
                return;
            }
            if (surface != null)
            {
                // the cursor shows at once; the highlight follows on the next tick
                int handle = -1;
                ScreenElementControlType hit = ScreenElementControlType.None;
                ViewerGizmo? hover = null;
                foreach (ViewerGizmo g in _gizmos)
                {
                    hit = HitTest(g, pointer.X, pointer.Y, surface.PixelScale, out handle);
                    if (hit != ScreenElementControlType.None)
                    {
                        hover = g;
                        break;
                    }
                }
                surface.CursorShape = CursorFor(hover, hit, handle);

                // The highlight (which handle / the picture is hot) is drawn from the tick, and the display's frame callback only ticks ~40 times a
                // second when idle: redraw at once when what is under the mouse changed, like the drags do
                if ((hit, handle) != _hoverHit)
                {
                    _hoverHit = (hit, handle);
                    PumpDrag();
                }
            }
            return;
        }

        if (SessionManager.Instance.Current is not EffectScrubSession)
        {
            AbortDrag(); // Esc
            return;
        }

        double dx = pointer.X - drag.Start.X;
        double dy = pointer.Y - drag.Start.Y;

        // A click without a drag changes nothing (and does not leave a keyframe behind)
        if (!drag.Moved && Math.Abs(dx) < 2.0 && Math.Abs(dy) < 2.0)
            return;
        drag.Moved = true;
        _guides.Clear();
        bool local = _transformSpace == TransformSpace.Local;

        if (drag.ControlType == ScreenElementControlType.Rotate && drag.Handle is ViewerGizmo.YawHandle or ViewerGizmo.PitchHandle)
        {
            // 3D tilt: 0.5 degrees per window pixel. Dragging right turns the face to the right (Rotation Y +), dragging down tilts it down (Rotation X +).
            const double degreesPerPixel = 0.5;
            bool yaw = drag.Handle == ViewerGizmo.YawHandle;
            double delta = (yaw ? dx : dy) * degreesPerPixel;
            if (pointer.Shift)
                delta = SnapTurn(drag, yaw ? drag.StartValue.Y : drag.StartValue.X, delta);
            // Global: about the world's Y / X axis. Local: about the object's own (already turned) Y / X axis. Turning about an axis can change all three angles.
            PushDrag(drag, Components.X | Components.Y | Components.Z, s => ViewerMath.RotateEuler(s, yaw ? 1 : 0, delta, local));
            PumpDrag();
            return;
        }

        if (drag.ControlType == ScreenElementControlType.Rotate)
        {
            // The picture turns by the angle the mouse went around the box's centre (clockwise on screen = positive when ScenePolicy.RotationZClockwise).
            // The turn is added up move by move, so it keeps counting past 180 degrees and full turns instead of jumping.
            double angle = AngleDegrees(drag.Center, pointer.X, pointer.Y);
            double step = angle - drag.LastAngle;
            step -= 360.0 * Math.Round(step / 360.0);
            drag.TurnedDegrees += step;
            drag.LastAngle = angle;

            double turn = drag.TurnedDegrees * (ScenePolicy.RotationZClockwise ? 1.0 : -1.0);
            if (pointer.Shift)
                turn = SnapTurn(drag, drag.StartValue.Z, turn);
            if (drag.Together)
            {
                // One element: every clip also orbits the middle of the group's box by the same turn (turn is in Rotation units, back to clockwise degrees on screen)
                double screenDegrees = turn * (ScenePolicy.RotationZClockwise ? 1.0 : -1.0);
                if (drag.PivotWorld is { } worldPivot)
                    PushDragTogether3D(drag, worldPivot, turn, screenDegrees);
                else
                    PushDragTogether(drag, Components.Z, s => new ParamValue(s.X, s.Y, s.Z + turn, s.W), offset => TurnOffset(offset, screenDegrees));
            }
            else if (drag.Gizmo.HasDepthControls && !local)
            {
                // A 3D element in Global space turns about the world's Z axis (the view axis), which also changes its tilt angles when it is tilted
                PushDrag(drag, Components.X | Components.Y | Components.Z, s => ViewerMath.RotateEuler(s, 2, turn, false));
            }
            else
            {
                PushDrag(drag, Components.Z, s => new ParamValue(s.X, s.Y, s.Z + turn, s.W)); // Local / flat: about the element's own Z; X / Y (the 3D tilt) are not touched
            }
            PumpDrag();
            return;
        }

        if (drag.ControlType == ScreenElementControlType.Pivot)
        {
            MovePivot(drag, pointer);
            PumpDrag();
            return;
        }

        if (drag.ControlType == ScreenElementControlType.CornerPin && drag.Member != null)
        {
            // A real 3D object: the corner follows the mouse in the plane parallel to the screen through where it was; that move, in the box's own
            // units (the box turned / scaled / sized back to the unit box), is how far its three pin values move. Shift keeps to one box axis.
            MemberSpace info = drag.Member.Info!;
            Vector2 mouseNow = new(pointer.X, pointer.Y);
            Vector3 target = info.Map.FromWindow(drag.HandleStart + (mouseNow - new Vector2(drag.Start.X, drag.Start.Y)), drag.PinWorldStart.Z);
            if (Matrix4x4.Invert(info.BoxToWorld, out Matrix4x4 inverse))
            {
                Vector3 moved = Vector3.TransformNormal(target - drag.PinWorldStart, inverse);
                double du = moved.X, dv = -moved.Y, dw = moved.Z; // pin units: U right, V DOWN, W toward the viewer
                if (pointer.Shift)
                {
                    double au = Math.Abs(du), av = Math.Abs(dv), aw = Math.Abs(dw);
                    if (au >= av && au >= aw) { dv = 0; dw = 0; }
                    else if (av >= aw) { du = 0; dw = 0; }
                    else { du = 0; dv = 0; }
                }
                PushDrag(drag, Components.X | Components.Y | Components.Z, s => new ParamValue(s.X + du, s.Y + dv, s.Z + dw, s.W));
                PumpDrag();
            }
            return;
        }

        if (drag.ControlType == ScreenElementControlType.CornerPin)
        {
            // The corner follows the mouse: its pin point moves by the distance the mouse went in the picture's own 0..1 box units (works at any
            // rotation, scale and camera, because the units come from the unpinned rectangle on screen). Shift keeps the corner on its row or column.
            if (drag.PinMember?.ToBoxUnits(pointer.X, pointer.Y) is { } nowUnits)
            {
                double du = nowUnits.X - drag.PinStartUnits.X, dv = nowUnits.Y - drag.PinStartUnits.Y;
                if (pointer.Shift)
                {
                    if (Math.Abs(du) >= Math.Abs(dv))
                        dv = 0;
                    else
                        du = 0;
                }
                PushDrag(drag, Components.X | Components.Y, s => new ParamValue(s.X + du, s.Y + dv, s.Z, s.W)); // Z (the depth of a 3D element's front face) is not touched
                PumpDrag();
            }
            return;
        }

        float pixelScaleNow = surface?.PixelScale ?? 1f;
        float snapReach = 8f * (pixelScaleNow > 0f ? pixelScaleNow : 1f);
        bool snapOn = _snapping && !pointer.Ctrl; // holding Ctrl ignores snapping

        if (drag.ControlType == ScreenElementControlType.Resize && drag.PlaneFromScreen != null)
        {
            // A flat picture in the 3D scene: the factors come from where the mouse is ON the picture's plane. Corners keep the shape unless Shift is held.
            if (PlaneFactors(drag, new Vector2(pointer.X, pointer.Y), !pointer.Shift) is { } f)
            {
                PushResizeBox(drag, f.Fx, f.Fy, 1.0);
                PumpDrag();
            }
            return;
        }

        if (drag.ControlType == ScreenElementControlType.Resize && drag.Member != null)
        {
            // A real 3D object: scale along the box's own axes around the fixed opposite corner / face. The factor is the one that brings the dragged handle
            // closest to the mouse (the box is projected for every try, so a perspective camera is exact too).
            // A corner always scales all three axes. A face handle scales its own axis, unless the clip's Uniform Scale switch is on: then all three,
            // and holding Shift ignores that switch (one axis).
            double factor = BoxFactor(drag, new Vector2(pointer.X, pointer.Y));
            bool uniform = drag.BoxUniformLock && !pointer.Shift;
            int axes = drag.Handle < 8 || uniform ? 7 : drag.BoxAxes;
            PushResizeBox(drag, (axes & 1) != 0 ? factor : 1.0, (axes & 2) != 0 ? factor : 1.0, (axes & 4) != 0 ? factor : 1.0);
            PumpDrag();
            return;
        }

        if (drag.ControlType == ScreenElementControlType.Resize)
        {
            // The handle opposite to the dragged one stays where it is. Corners keep the shape (uniform) unless Shift is held; a side handle stretches
            // that way (uniform: both ways, Shift: only that way).
            // On several clips a side handle stretches ONE way only (the clips deform with the box); Shift makes it uniform instead.
            bool groupSide = drag.Gizmo.IsGroup && drag.Handle >= 4;
            bool uniform = groupSide ? pointer.Shift : !pointer.Shift;
            (double fx, double fy) = ResizeFactors(drag, new Vector2(pointer.X, pointer.Y), uniform);
            if (snapOn)
                SnapResize(drag, ref fx, ref fy, uniform, snapReach);
            PushResize(drag, fx, fy);
            PumpDrag();
            return;
        }

        if (drag.Handle is ViewerGizmo.AxisX or ViewerGizmo.AxisY or ViewerGizmo.AxisZ)
        {
            // An axis arrow (Global: the world's axis, Local: the object's own): the mouse travel along the arrow becomes world units along that axis
            (Vector2 direction, float gain) = drag.Gizmo.AxisMotion(drag.Handle);
            Vector3 axis = drag.Gizmo.AxisWorldDirection(drag.Handle);
            double along = (dx * direction.X + dy * direction.Y) * gain * (ScenePolicy.CanvasWorldHeight / drag.CanvasPixelHeight);
            double canvasWorldW = ScenePolicy.CanvasWorldHeight * drag.CanvasPixelWidth / drag.CanvasPixelHeight;
            double perX = 100.0 / (ScenePolicy.PositionPercentOfCanvas * canvasWorldW);
            double perY = 100.0 / (ScenePolicy.PositionPercentOfCanvas * ScenePolicy.CanvasWorldHeight) * (ScenePolicy.PositionYPointsDown ? -1.0 : 1.0);
            double perZ = 1.0 / ScenePolicy.PositionZWorldPerUnit;
            PushDrag(drag, Components.X | Components.Y | Components.Z, s => new ParamValue(s.X + along * axis.X * perX, s.Y + along * axis.Y * perY, s.Z + along * axis.Z * perZ, s.W));
            PumpDrag();
            return;
        }

        bool lockX = false, lockY = false;
        if (pointer.Shift)
        {
            if (local)
            {
                // Shift keeps to one of the object's OWN sides (turned with it)
                Vector2 u = drag.Gizmo.AxisU, v = drag.Gizmo.AxisV;
                double alongU = dx * u.X + dy * u.Y, alongV = dx * v.X + dy * v.Y;
                Vector2 along = Math.Abs(alongU) >= Math.Abs(alongV) ? u * (float)alongU : v * (float)alongV;
                dx = along.X;
                dy = along.Y;
                lockX = lockY = true; // no snap lines along a turned side
            }
            else if (Math.Abs(dx) >= Math.Abs(dy))
            {
                // Shift: keep to the horizontal or the vertical, whichever the mouse went further along
                dy = 0;
                lockY = true;
            }
            else
            {
                dx = 0;
                lockX = true;
            }
        }

        if (snapOn)
            SnapMove(drag, ref dx, ref dy, lockX, lockY, snapReach);

        double moveX = dx * drag.UnitsPerPixelX, moveY = dy * drag.UnitsPerPixelY;
        PushDrag(drag, Components.X | Components.Y, s => new ParamValue(s.X + moveX, s.Y + moveY, s.Z, s.W)); // Z (depth) is not touched

        // Show it now, at the display's rate, instead of waiting for Avalonia's next frame callback (which is not tied to the monitor's refresh)
        PumpDrag();
    }

    /// <summary>The pictures the rubber band touches right now (drawn bright, and what the release selects).</summary>
    private static void UpdatePickBand(PickState pick, SurfacePointer pointer)
    {
        pick.Current = new Vector2(pointer.X, pointer.Y);
        Vector2 min = Vector2.Min(new Vector2(pick.Start.X, pick.Start.Y), pick.Current);
        Vector2 max = Vector2.Max(new Vector2(pick.Start.X, pick.Start.Y), pick.Current);
        pick.Hits.Clear();
        foreach (GizmoMember box in pick.Boxes)
        {
            if (box.IntersectsRect(min.X, min.Y, max.X, max.Y))
                pick.Hits.Add(box);
        }
    }

    /// <summary>
    /// A click or a marquee ends: plain replaces the selection, Shift adds to it, Ctrl toggles. A plain click on empty space (or a plain marquee
    /// that touches nothing) clears it. One engine change for all clips.
    /// </summary>
    private static void ApplyPick(PickState pick)
    {
        HashSet<int> picked = [];
        if (pick.Active)
        {
            foreach (GizmoMember hit in pick.Hits)
                picked.Add(hit.Clip.Id);
        }
        else if (pick.HitClip != null)
        {
            picked.Add(pick.HitClip.Id);
        }

        HashSet<int> result;
        if (pick.Start.Ctrl)
        {
            result = [.. pick.Initial];
            foreach (int id in picked)
            {
                if (!result.Add(id))
                    result.Remove(id);
            }
        }
        else if (pick.Start.Shift)
        {
            result = [.. pick.Initial];
            result.UnionWith(picked);
        }
        else
        {
            result = picked;
        }

        if (TimelineContext.Instance.ActiveTimeline is not { } timeline)
            return;

        List<SelectClip> changes = [];
        foreach (Track track in timeline.Tracks)
        {
            foreach (Clip clip in track.Clips)
            {
                bool want = result.Contains(clip.Id);
                bool has = clip.SelectType != ClipSelectType.None;
                if (want != has)
                    changes.Add(new SelectClip(clip, want ? ClipSelectType.Full : ClipSelectType.None));
            }
        }
        if (changes.Count == 0)
            return;

        // Clips and gaps / cuts are never selected together
        if (result.Count > 0)
        {
            TimelineEditor.Gaps.Deselect();
            TimelineEditor.Cuts.Deselect();
        }
        TimelineEditor.Clips.Select(changes);
    }

    // ---- viewer pump ----
    // The frame callback of Avalonia's render loop ticks the viewer only ~40 times a second when idle (measured: 21-25 ms between
    // ticks on a 165 Hz monitor), so hover highlights, marquees and drags followed the mouse in visible steps. While the mouse is over the viewer a
    // small thread waits for the monitor's refresh (DwmFlush) and asks the UI thread for one tick per refresh. It stops by itself a second after the
    // last mouse move. Not used while playing (the playback engine paces the picture then).

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    private Thread? _pumpThread;
    private volatile bool _pumpRun;
    private int _pumpPending;
    private long _lastMouseTicks;

    private void TouchViewerPump()
    {
        _lastMouseTicks = Environment.TickCount64;
        if (_pumpThread != null || !OperatingSystem.IsWindows())
            return;

        _pumpRun = true;
        _pumpThread = new Thread(() =>
        {
            while (_pumpRun && Environment.TickCount64 - Volatile.Read(ref _lastMouseTicks) < 1000)
            {
                long before = Environment.TickCount64;
                try
                {
                    DwmFlush();
                }
                catch (Exception)
                {
                    break; // no DWM: leave it to the frame callback
                }
                if (Environment.TickCount64 - before < 1)
                    Thread.Sleep(3); // DwmFlush returned at once (composition off): do not spin

                // One tick in flight at a time: a slow tick must not queue up more
                if (Interlocked.Exchange(ref _pumpPending, 1) == 0)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        try
                        {
                            if (_pumpRun && !PlaybackManager.Instance.IsPlaying)
                                Tick();
                        }
                        finally
                        {
                            Volatile.Write(ref _pumpPending, 0);
                        }
                    }, DispatcherPriority.Render);
                }
            }
            _pumpThread = null;
        })
        { IsBackground = true, Name = "Viewer refresh pump" };
        _pumpThread.Start();
    }

    private void StopViewerPump()
    {
        _pumpRun = false;
        _pumpThread = null;
    }

    /// <summary>
    /// While the picture is dragged, a mouse move runs the same tick the frame callback runs, but no more often than once per refresh of the
    /// monitor (a 1000 Hz mouse must not run 1000 scene builds a second). The frame callback keeps running too and catches whatever this skipped.
    /// </summary>
    private void PumpDrag()
    {
        double now = _fpsClock.Elapsed.TotalMilliseconds;
        double hz = _surface?.RefreshRate ?? 60.0;
        double interval = 1000.0 / Math.Max(30.0, hz) * 0.9;
        if (now - _lastPumpMs < interval)
            return;
        _lastPumpMs = now;
        Tick();
    }

    private void OnGizmoRelease(SurfacePointer pointer)
    {
        if (_fovScrub is { } scrubbed)
        {
            _fovScrub = null;
            if (!scrubbed.Moved)
                _fovEdit = ""; // a click on the value: type a number
            return;
        }

        if (_pick is { } pick)
        {
            _pick = null;
            if (pick.Active)
                UpdatePickBand(pick, pointer); // what is under the mouse NOW, not at the last move event
            ApplyPick(pick);
            return;
        }

        if (_drag is not { } drag)
            return;
        _drag = null;
        _guides.Clear();
        Commands.EndScrub(drag.Moved); // true: write Position (one undo step); false: it was only a click
    }

    private void OnGizmoCaptureLost()
    {
        _fovScrub = null;
        _pick = null; // the band is dropped, nothing is selected
        if (_drag == null)
            return;
        _drag = null;
        _guides.Clear();
        Commands.EndScrub(false);
    }

    private void OnGizmoLeave()
    {
        _pointer = null;
        _hudHover = null;
        _hoverHit = (ScreenElementControlType.None, -1);
        PumpDrag(); // take the highlight off now
        if (_surface != null)
            _surface.CursorShape = ViewerCursor.Arrow;
    }

    /// <summary>Ends a drag without writing anything (Esc, the window closing, playback starting) and gives the mouse back.</summary>
    private void AbortDrag()
    {
        if (_pick != null)
        {
            _pick = null;
            _surface?.EndCapture();
        }
        if (_drag == null)
            return;
        _drag = null;
        _guides.Clear();
        _surface?.EndCapture();
        if (SessionManager.Instance.Current is EffectScrubSession)
            Commands.EndScrub(false);
    }

    #endregion

    /// <summary>Black (or a message): nothing to decode, and answers still on their way are older than this.</summary>
    private void ShowNothing(PreviewWorker worker, string? message, string? time)
    {
        if (_engine is { Running: true })
            _engine.Stop();
        _serial++;
        _shownSerial = _serial;
        worker.Cancel();
        _surface?.Clear();
        _message.Text = message ?? string.Empty;
        _info.Text = time ?? string.Empty;
    }

    /// <summary>Called on the worker thread: one message to the UI thread at a time, however many frames finish.</summary>
    private void OnPictureShown(PreviewOutcome outcome)
    {
        if (outcome.Summary.Decoded > 0)
            Interlocked.Increment(ref _workerShown); // every picture counts, even when several answers are folded into one UI message
        Volatile.Write(ref _outcome, outcome);
        if (Interlocked.Exchange(ref _outcomePosted, 1) == 0)
            Dispatcher.UIThread.Post(ApplyOutcome, DispatcherPriority.Render);
    }

    /// <summary>UI thread: the worker drew a frame (the picture is already on screen); update the info strip and the fps readout.</summary>
    private void ApplyOutcome()
    {
        Interlocked.Exchange(ref _outcomePosted, 0);

        PreviewOutcome? outcome = Interlocked.Exchange(ref _outcome, null);
        if (outcome == null)
            return;

        if (_engine is { Running: true })
            return; // the playback engine owns the screen

        // An older answer than what the viewer shows now (it went black / to a message meanwhile): ignore it.
        // An answer that is merely not the newest request still counts: while scrubbing that keeps the readout moving.
        if (outcome.Serial < _shownSerial)
            return;
        _shownSerial = outcome.Serial;

        FrameRate rate = TimelineContext.Instance.ActiveTimeline?.FrameRate ?? FrameRate.Fps30;
        string time = Timecode.Format(outcome.Frame, rate);
        DecodeSummary summary = outcome.Summary;

        if (summary.Decoded > 0)
        {
            long shownTotal = Interlocked.Read(ref _workerShown);
            UpdateFps(true, (int)Math.Max(1, shownTotal - _workerShownSeen)); // all pictures drawn since the last message, not just this one
            _workerShownSeen = shownTotal;

            // The strip's text is rebuilt at most ten times a second: at 100+ pictures a second that string work and re-layout was pure UI cost
            double nowMs = _fpsClock.Elapsed.TotalMilliseconds;
            if (nowMs - _outcomeInfoMs < 100.0 && string.IsNullOrEmpty(_message.Text))
                return;
            _outcomeInfoMs = nowMs;

            _message.Text = string.Empty;
            string backend = _surface is { BackendName.Length: > 0 } ? $" [{_surface.BackendName}]" : string.Empty;
            string layers = outcome.Layers > 1 ? $"{outcome.Layers} layers   " : string.Empty;
            string gpu = _surface?.DecoderName ?? string.Empty;
            _info.Text = $"{time}   {layers}{summary.TopAsset}   {(summary.TopUsedProxy ? "proxy" : "original")}   decode {summary.DecodeMs} ms   show {outcome.ShowMs:0.0} ms   GPU {gpu}   zero copy{backend}";
        }
        else
        {
            // Nothing could be decoded (file missing, not a video the GPU can decode, ...): the surface was cleared to black
            _message.Text = summary.FirstError ?? "The picture could not be decoded.";
            _info.Text = time;
        }
    }

    /// <summary>Counts pictures shown and refreshes the on-screen fps once per second (drops to 0 when nothing new is shown).</summary>
    private void UpdateFps(bool shown, int count = 1)
    {
        if (shown)
            _fpsShown += count;

        double now = _fpsClock.Elapsed.TotalMilliseconds;
        double elapsed = now - _fpsWindowStart;
        if (elapsed < 1000)
            return;

        _fpsText.Text = $"{_fpsShown * 1000.0 / elapsed:0.0} fps";
        _fpsShown = 0;
        _fpsWindowStart = now;
    }

    /// <summary>The GPU surface came up (the next tick requests the picture) or failed (say why).</summary>
    private void OnSurfaceStateChanged()
    {
        _hudKey = string.Empty; // a new renderer holds no HUD pictures: send them again
        _hudScale = 0f;
        if (_surface is { State: SurfaceState.Failed })
        {
            _message.Text = "The viewer could not start: " + _surface.FailureReason;
            Debug.WriteLine("GPU viewer failed: " + _surface.FailureReason);
        }
        _hasSignature = false;
    }
}
