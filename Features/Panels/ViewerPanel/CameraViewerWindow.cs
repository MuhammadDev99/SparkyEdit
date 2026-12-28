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
using SparkyEdit.Paths;
using SparkyEdit.Tracking;
using TimelineViewState = SparkyEdit.TimelinePanel.Features.TimelineViewState;
using ParticleStyling = SparkyEdit.AssetPanel.ParticleStyling;
using SharedTransformAsset = SparkyEdit.AssetPanel.SharedTransformAsset;
using EffectMask = SparkyEdit.EffectsPanel.EffectMask;
using RotoMask = SparkyEdit.RotoPanel.RotoMask;
using RotoSession = SparkyEdit.RotoPanel.RotoSession;
using RotoToolMode = SparkyEdit.RotoPanel.RotoToolMode;
using BrushStroke = SparkyEdit.RotoPanel.BrushStroke;
using FrameRgb = SparkyEdit.RotoPanel.FrameRgb;
using SmartBrushSolver = SparkyEdit.RotoPanel.SmartBrushSolver;
using SmartBrushResult = SparkyEdit.RotoPanel.SmartBrushResult;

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
public sealed partial class CameraViewerWindow : Border
{
    /// <summary>The editor's camera viewer (there is one). The export draws through its surface, and Copy Frame reads from it.</summary>
    public static CameraViewerWindow? Current { get; private set; }

    /// <summary>The GPU surface of the viewer; null where there is no Direct3D (not Windows).</summary>
    public VideoSurface? Surface => _surface;

    private readonly Grid _stage;                // row 0: the picture (the GPU surface)
    private readonly VideoSurface? _surface;     // GPU viewer; null where there is no Direct3D 11 (not Windows)
    private readonly TextBlock _message;
    private string _perfInfo = string.Empty;   // the lines of the performance overlay (Settings > Viewer), set by the preview and playback paths
    private string _perfKey = string.Empty;    // what the overlay picture was built from
    private double _perfBuiltMs;               // _fpsClock time of the last build (the picture is rebuilt at most 4 times a second)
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
    private bool _showingNothing;
    private int _lastProxies; // hash of the proxy paths of the last request (a string was built every tick for it)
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
    private ScreenElementControlType _modalKind;       // Blender-style G / S / R: Move / Resize / Rotate that follows the mouse with NO button held (click / Enter confirms, Esc / right click cancels); None: not running
    private ModalAxis _modalAxis;                      // ... X / Y keeps it to one direction
    private bool _swallowRightUp;                      // the right click that cancelled a G / S / R must not open the frame menu when the button comes up
    private Vector2 _pathPivot;                        // S / R on path points: the middle of the selected points, window pixels
    private bool _particleMode;                           // the Particle tool is on: the emitter of the selected particle clips is drawn on the picture and its handles can be dragged
    private List<EmitterTarget> _emitters = [];           // the particle clips the tool shows controls for (rebuilt every tick)
    private EmitterDrag? _emitterDrag;                    // the emitter handle being dragged
    private (int ClipId, int Handle)? _emitterHover;      // the handle under the mouse
    private bool _maskMode;                               // the Mask tool is on: the mask of the selected clips' effects is drawn on the picture and can be shaped by dragging
    private List<MaskTarget> _masks = [];                 // the masks the tool shows controls for (rebuilt every tick)
    private MaskDrag? _maskDrag;                          // the mask handle being dragged
    private (int ClipId, int Handle)? _maskHover;         // the handle under the mouse
    private MaskTarget? _rotoBrushTarget;                 // target clip for Smart Brush painting in the viewer
    private bool _rotoBrushDragging;
    private bool _rotoBrushFg;
    private readonly List<Vector2> _rotoBrushUvs = [];
    private int _rotoSolveSerial;                         // bumped per Smart Brush solve: only the newest solve may apply its contour
    private int _rotoSolveBusy;                           // Smart Brush solves / erases being worked out right now: a paused Track waits for them to finish before it resumes
    private bool _pathModal;                         // the G is moving the SELECTED PATH POINTS (Motion Path tool), not the picture: _pathGrab is the point it started from, no button is held
    private enum ModalAxis { None, X, Y }
    private (ScreenElementControlType Hit, int Handle) _hoverHit = (ScreenElementControlType.None, -1); // what the mouse was over at the last hover move
    private PickState? _pick;                          // a press that did not land on a control: a click selects, a drag draws a marquee
    private RenderScene? _scene;                       // the scene of the last tick (what a click or a marquee can pick)
    private ScreenElementControlType _controls = ScreenElementControlType.Move; // which on-screen controls are switched on (toggles in the info strip); any combination
    private readonly ViewerHud _hud = new();            // the toolbar in the top left corner of the picture (drawn by the renderer, like the scene viewer's)
    private ViewerHudButton? _hudHover;
    private string _hudKey = string.Empty;
    private bool _hudOver;                              // the mouse is over the toolbar (or its flyout)
    private bool _hudMore;                              // the flyout of the toolbar buttons that do not fit is open
    private float _hudScale;
    private readonly PathOverlay _path = new();        // how the selected clips travel, drawn over the picture (Motion Path tool)
    private bool _pathMode;                             // the Motion Path tool is on: every move / turn / resize of a picture also keys its pose (Position, Rotation, Scale)
    private bool _pathRound = true;                     // Motion Path tool: the keys it makes round the path (Interpolation.Smooth) instead of joining by straight lines
    private int _pathStartFrame;                        // Motion Path tool: the timeline frame where the recording began (the playhead when the tool was switched on)
    private List<Clip> _pathClips = [];                 // Motion Path tool: the clips whose path was shown last; while the path is edited it stays even if the selection is lost
    private bool _pathEdit;                             // Motion Path tool, edit mode: the points and handles of the selected paths can be grabbed (the normal controls are off)
    private bool _pathRounding;                        // the V is running: the mouse sets how round the corners of the selected points get (_pathRoundShare), on top of the G / S / R machinery
    private double _pathRoundShare;
    private List<(Clip Clip, int KeyFrame, Vector3 Knot)> _pathGroupStart = []; // the selected points as they were when the button went down (a drag always offsets THESE, never the preview)
    private PathGrab? _pathGrab;                        // the point / handle under the mouse button
    private readonly HashSet<PathSelection> _pathSelected = [];  // the points that are selected (click, Shift+click adds, Ctrl+click toggles, marquee): their bezier handles are shown (drag a grip to bend the curve next to it), W makes them sharp / smooth
    private PathBand? _pathBand;                        // edit mode: a press on empty space; a drag from there is a marquee over the points
    private PathEditPreview? _pathPreview;              // ... as it is SHOWN while the button is down (written on release)
    private bool _pathGrabMoved;                        // the mouse went further than a click
    private bool _pathGrabReset;                        // Alt+click on a handle: automatic again, on release
    private PathHover? _pathHover;                      // the point / handle under the mouse (it lights up)
    private (float X, float Y) _pathGrabAt;             // where the button went down
    private const int HudToolbarId = 0, HudMoreId = 1, HudPivotSideId = 2, HudTipId = 4, HudPerfId = 5;
    private readonly ViewerToggle _moveToggle;
    private readonly ViewerToggle _resizeToggle;
    private readonly ViewerToggle _rotateToggle;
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
    private bool _safeGuides;
    private bool _overlayShown;                        // the renderer holds an overlay
    private int _overlayFingerprint;                   // what that overlay shows (skip uploading the same thing again)
    private readonly List<OverlayQuad> _overlayQuads = new();
    private OverlayQuad[] _overlayCurrent = [];        // the controls that should be on screen now; a NEW array whenever they change (the renderer compares by reference)
    private double _lastPumpMs;                        // when a mouse move last drove a frame while dragging
    private long _workerShown;                         // pictures the worker really drew (counted on the worker thread)
    private TimelineViewState? _scrubState;            // the timeline's view state as the last tick saw it; PumpScrub reads the playhead through it from the worker thread (two plain fields, a stale read is harmless)
    private int _scrubAskedFrame = int.MinValue;       // the playhead frame the last tick looked at (answered, or found to need no new picture)
    private int _scrubPumpPending;                     // 1 while a scrub tick is on its way to the UI thread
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

    /// <summary>Corner pin with Alt held: how much of the mouse's movement the corner follows (fine control).</summary>
    private const float PinFineFactor = 0.1f;

    /// <summary>Corner pin with Ctrl held: how close (window pixels) the corner must come to the height / column of another corner to jump to it.</summary>
    private const double PinSnapPixels = 24.0;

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
        public GroupDragState? Group { get; init; }                          // Edit group mode: the drag edits this shared transform instead of the clips (see CameraViewerWindow.Group.cs)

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
        public Vector2 PinLastUnits { get; set; }                                      // flat pin: where the mouse was (box units) at the previous move
        public Vector2 PinOffset { get; set; }                                         // flat pin: how far the corner has gone from where it started, added up move by move (so Alt can slow it down at any time)
        public Vector2[]? PinOthers { get; init; }                                     // flat pin: the other three points (box units) as they were, for Ctrl's snapping
        public Vector2 PinLastMouse { get; set; }                                      // 3D pin: the mouse (window pixels) at the previous move
        public Vector2 PinMouseOffset { get; set; }                                    // 3D pin: how far the corner has gone on screen, added up move by move

        // Pivot and the 3D box (resize / corner pin of a real 3D object): the element as it was when the drag began
        public GizmoMember? Member { get; init; }
        public ParamValue PositionStart { get; init; }
        public ParamValue AnchorStart { get; init; }
        public ParamValue ScaleStart { get; init; }
        public ParamValue RotationStart { get; init; }
        public bool ShiftHeld { get; set; }                  // Pivot: Shift is down (the snap points show)
        public int SnapIndex { get; set; } = -1;             // Pivot: the snap point the pivot is on, -1 = free
        public Vector2 PivotScreenStart { get; init; }       // Pivot: where the pivot was on screen
        public IReadOnlyList<PivotMemberStart>? PivotMembers { get; init; }   // Pivot: every element whose pivot moves with the mouse (one, or all the selected ones)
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
    /// <summary>A press on empty space in the path edit mode: a click drops the selection of points, a drag draws a marquee that selects the points inside (Shift adds, Ctrl toggles).</summary>
    private sealed class PathBand
    {
        public required Vector2 Start { get; init; }
        public required HashSet<PathSelection> Initial { get; init; }
        public bool Shift { get; init; }
        public bool Ctrl { get; init; }
        public Vector2 Current { get; set; }
        public bool Active { get; set; }
        public PickState? Click { get; init; }   // outside the edit mode a press that never became a marquee is still the normal click on empty space (picks / clears the pictures)
    }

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
            if ((value & ScreenElementControlType.Text) == 0)
                SparkyEdit.AssetPanel.TextEditSession.End(); // Text mode left: the typing on the picture is over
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

    /// <summary>
    /// The Motion Path tool: while on, placing a picture (a move, a turn or a resize with the normal controls) keys its whole pose (Position, Rotation, Scale) at
    /// the playhead, and the way the selected pictures travel is drawn over the picture. Place it, play, click the picture to stop on a frame, place it again:
    /// that is the path (see <see cref="PathPose"/>, <see cref="PathOverlay"/>).
    /// </summary>
    public bool PathMode
    {
        get => _pathMode;
        set
        {
            if (_pathMode == value)
                return;
            AbortDrag();
            _pathMode = value;
            if (value)
            {
                MaskMode = false;
                TrackMode = false;
            }
            if (!value)
            {
                _pathEdit = false;
                _pathClips = [];
                _pathSelected.Clear();
                _pathBand = null;
                _pathHover = null;
            }
            if (value)
                _pathStartFrame = Commands.PlayheadFrame; // the recording begins where the playhead is now
            _overlayFingerprint = 0; // draw the overlay again (the path shows / hides)
            _hudKey = string.Empty;
            if (_surface != null)
                _surface.CursorShape = ViewerCursor.Arrow;
        }
    }

    /// <summary>
    /// The Particle tool: while on, the emitter of the selected particle clips (its shape, direction and spread) is drawn on the picture and every part of it can be dragged.
    /// The normal move / resize / rotate controls are off meanwhile (see <see cref="ParticleEmitterTool"/>).
    /// </summary>
    public bool ParticleMode
    {
        get => _particleMode;
        set
        {
            if (_particleMode == value)
                return;
            AbortDrag();
            _particleMode = value;
            if (value)
            {
                PathMode = false;
                MaskMode = false;
                TrackMode = false;
            }
            else
                _emitters = [];
            _emitterHover = null;
            _overlayFingerprint = 0;
            _hudKey = string.Empty;
            if (_surface != null)
                _surface.CursorShape = ViewerCursor.Arrow;
        }
    }

    /// <summary>
    /// The Mask tool: while on, the mask of the first masked effect of every selected clip (its shape, centre, size, rotation or points) is drawn on the picture and every part of it can be dragged.
    /// The normal move / resize / rotate controls are off meanwhile (see <see cref="MaskTool"/>).
    /// </summary>
    public bool MaskMode
    {
        get => _maskMode;
        set
        {
            if (_maskMode == value)
                return;
            AbortDrag();
            _maskMode = value;
            if (value)
            {
                PathMode = false;
                ParticleMode = false;
                TrackMode = false;
            }
            else
            {
                _masks = [];
            }
            _maskHover = null;
            _overlayFingerprint = 0;
            _hudKey = string.Empty;
            if (_surface != null)
                _surface.CursorShape = ViewerCursor.Arrow;
        }
    }

    /// <summary>Esc leaves the Mask tool. False when it is off.</summary>
    public bool HandleMaskKey(Avalonia.Input.KeyEventArgs e)
    {
        if (!_maskMode || e.Key != Avalonia.Input.Key.Escape)
            return false;
        MaskMode = false;
        return true;
    }

    private bool RotoActive => RotoSession.Instance.IsOpen && RotoSession.Instance.OverlayVisible && !_maskMode && !_trackMode && !_pathMode && !_particleMode;
    private bool RotoBrushActive => RotoActive && RotoSession.Instance.ToolMode == RotoToolMode.SmartBrush;

    private void OnRotoSessionChanged()
    {
        _overlayFingerprint = 0;
        _hasSignature = false;
        _hudKey = string.Empty;
        if (_surface != null)
            _surface.CursorShape = ViewerCursor.Arrow;
        PumpDrag();
    }

    /// <summary>The masks of the selected clips at this frame (a drag in progress included): for each clip the effect <see cref="MaskTool.PickEffect"/> chooses.</summary>
    private List<MaskTarget> BuildMasks(RenderScene scene, int width, int height, EffectScrubSession? scrub)
    {
        List<MaskTarget> result = [];
        foreach (ViewerGizmo gizmo in ViewerGizmo.FindAll(scene, width, height, null, _pivot, _transformSpace, _boxMemory, scrub))
        {
            foreach (GizmoMember member in gizmo.Members)
            {
                Clip clip = member.Clip;
                int local = member.LocalFrame;
                if (clip.Type == ClipType.Audio || MaskTool.PickEffect(clip, (pickFx, pickKey) => ClipEffects.Get(clip.Effects, pickFx, pickKey, local)) is not { } pick)
                    continue;
                EffectRef maskFx = pick.Ref;
                float aspect = 16f / 9f;
                foreach (RenderLayer layer in scene.Layers)
                {
                    if (layer.Source.Clip.Id == clip.Id && layer.SourceHeight > 0)
                    {
                        aspect = (float)layer.SourceWidth / layer.SourceHeight;
                        break;
                    }
                }
                if (MaskTarget.Make(clip, local, maskFx, member.FrameCorners, aspect, key => SceneBuilder.Param(clip, maskFx, key, local, scrub)) is { } target)
                    result.Add(target);
            }
        }
        return result;
    }

    private MaskTarget? BuildRotoBrushTarget(RenderScene scene, int width, int height, EffectScrubSession? scrub)
    {
        foreach (ViewerGizmo gizmo in ViewerGizmo.FindAll(scene, width, height, null, _pivot, _transformSpace, _boxMemory, scrub))
        {
            foreach (GizmoMember member in gizmo.Members)
            {
                Clip clip = member.Clip;
                if (!RotoSession.SupportsRoto(clip) || clip.Id != RotoSession.Instance.TargetClipId)
                    continue; // the roto tools work on the ONE video clip the Rotoscoping panel has
                int local = member.LocalFrame;
                EffectRef fx = RotoSession.Instance.ResolveActiveMask(clip)?.Ref ?? (RotoSession.Instance.PendingNewMask ? new EffectRef(RotoMask.DefId, RotoSession.NextFreeInstance(clip)) : new EffectRef(RotoMask.DefId, 0));
                float aspect = 16f / 9f;
                foreach (RenderLayer layer in scene.Layers)
                {
                    if (layer.Source.Clip.Id == clip.Id && layer.SourceHeight > 0)
                    {
                        aspect = (float)layer.SourceWidth / layer.SourceHeight;
                        break;
                    }
                }
                return MaskTarget.Make(clip, local, fx, member.FrameCorners, aspect, key => SceneBuilder.Param(clip, fx, key, local, scrub));
            }
        }
        return null;
    }

    /// <summary>
    /// The brush RADIUS as a fraction of the picture WIDTH. The cursor circle is drawn with a radius of
    /// BrushSizePx * PixelScale * 0.5 window pixels, so the stroke must use exactly that radius (it used the full BrushSizePx before,
    /// i.e. seeds twice as big as the circle the user sees). The window circle is measured at the picture centre and converted
    /// through the picture's aspect ratio, so non-square pictures and rotated/scaled clips give the radius that is actually drawn.
    /// </summary>
    private float BrushRadiusUv(MaskTarget target)
    {
        float scale = _surface?.PixelScale ?? 1f;
        if (scale <= 0f)
            scale = 1f;
        float rWin = RotoSession.Instance.BrushSizePx * scale * 0.5f;
        float aspect = target.Aspect > 0.0001f ? target.Aspect : 1f;
        Vector2? centre = target.Window(new Vector2(0.5f, 0.5f));
        if (centre is { } c
            && target.Uv(c.X, c.Y) is { } u0
            && target.Uv(c.X + rWin, c.Y) is { } ux
            && target.Uv(c.X, c.Y + rWin) is { } uy)
        {
            // a picture-UV offset measured in picture widths: x as is, y divided by the aspect (width = aspect * height)
            float rx = MathF.Sqrt(((ux.X - u0.X) * (ux.X - u0.X)) + (((ux.Y - u0.Y) / aspect) * ((ux.Y - u0.Y) / aspect)));
            float ry = MathF.Sqrt(((uy.X - u0.X) * (uy.X - u0.X)) + (((uy.Y - u0.Y) / aspect) * ((uy.Y - u0.Y) / aspect)));
            return Math.Clamp(0.5f * (rx + ry), 0.002f, 0.25f);
        }
        return 0.03f;
    }

    /// <summary>
    /// The cached working-grid frame of this clip frame, or null. The viewer canvas is never read here: it contains the roto dim
    /// (0.35x outside the mask), every layer and the viewer's own scaling. Callers capture the frame offscreen instead
    /// (see <see cref="CaptureUnmaskedFrameAsync"/>), which bypasses the cutout.
    /// </summary>
    private static FrameRgb? TryGetOrCaptureBrushFrame(Clip clip, int localFrame)
        => RotoSession.Instance.GetCachedFrame(clip.Id, localFrame);

    private FrameRgb BuildFrameRgbFromCanvas(Clip clip, int localFrame, byte[] bgra, int cw, int ch)
    {
        Timeline? timeline = TimelineContext.Instance.ActiveTimeline;
        int timelineFrame = clip.Start + localFrame;
        int srcW = cw, srcH = ch;
        Homography? uvToCanvas = null;

        if (timeline != null)
        {
            RenderScene canvasScene;
            RotoMask.BypassClipId = clip.Id;
            try
            {
                canvasScene = SceneBuilder.Build(timeline, timelineFrame, cw, ch, null);
            }
            finally
            {
                RotoMask.BypassClipId = 0;
            }

            foreach (RenderLayer layer in canvasScene.Layers)
            {
                if (layer.Source.Clip.Id == clip.Id && layer.SourceHeight > 0)
                {
                    srcW = layer.SourceWidth;
                    srcH = layer.SourceHeight;
                    break;
                }
            }
            using IDisposable noView = ViewerGizmo.Unzoomed(); // the canvas was read off screen: no viewer zoom / pan in the mapping
            foreach (ViewerGizmo g in ViewerGizmo.FindAll(canvasScene, cw, ch, null, _pivot, _transformSpace, _boxMemory, null))
            {
                foreach (GizmoMember m in g.Members)
                {
                    if (m.Clip.Id == clip.Id && m.FrameCorners.Length >= 4)
                    {
                        uvToCanvas = Homography.SquareToQuad(m.FrameCorners[0], m.FrameCorners[1], m.FrameCorners[2], m.FrameCorners[3]);
                        break;
                    }
                }
                if (uvToCanvas != null)
                    break;
            }
        }
        return FrameRgb.FromCanvas(bgra, cw, ch, srcW, srcH, uvToCanvas);
    }

    private (RenderScene Scene, List<LayerSource> Sources, int SrcW, int SrcH, Homography? UvToCanvas) BuildUnmaskedClipScene(
        Timeline timeline, Clip clip, int localFrame, double? sourceSeconds = null)
    {
        int timelineFrame = clip.Start + localFrame;
        RenderScene scene;
        RotoMask.BypassClipId = clip.Id;
        try
        {
            ResolveResult resolved = ClipResolver.Resolve(timeline, timelineFrame);
            if (sourceSeconds is { } overrideSeconds)
            {
                // a moment of the video the clip does not show at this frame (a Track over the whole video): the clip's layer shows that moment instead
                for (int i = 0; i < resolved.Layers.Count; i++)
                {
                    if (resolved.Layers[i].Clip.Id == clip.Id)
                        resolved.Layers[i] = resolved.Layers[i] with { SourceSeconds = overrideSeconds };
                }
            }
            scene = SceneBuilder.Build(resolved, timelineFrame, timeline.Width, timeline.Height, null);
        }
        finally
        {
            RotoMask.BypassClipId = 0;
        }

        var sources = new List<LayerSource>(scene.Layers.Count);
        int srcW = timeline.Width, srcH = timeline.Height;
        foreach (RenderLayer layer in scene.Layers)
        {
            // The PROXY is read (the original only where a clip has no proxy yet): this scene feeds the Smart Brush and Track, which work on a picture of at most FrameRgb.MaxDim pixels anyway,
            // and the proxy decodes far faster. The export never comes through here: it always reads the original.
            LayerSource source = LayerSource.From(layer.Source, preferProxy: true);
            // The tracked clip is read through a decoder of its OWN (owner id), so the moments Track asks for never fight with the picture the viewer decodes for the playhead
            if (layer.Source.Clip.Id == clip.Id)
                source = source with { Owner = -(clip.Id + 1) };
            sources.Add(source);
            if (layer.Source.Clip.Id == clip.Id && layer.SourceHeight > 0)
            {
                srcW = layer.SourceWidth;
                srcH = layer.SourceHeight;
            }
        }

        Homography? uvToCanvas = null;
        // the picture is rendered off screen and is never zoomed or panned: the viewer's zoom must not be part of the mapping between it and the clip
        using IDisposable noView = ViewerGizmo.Unzoomed();
        foreach (ViewerGizmo g in ViewerGizmo.FindAll(scene, timeline.Width, timeline.Height, null, _pivot, _transformSpace, _boxMemory, null))
        {
            foreach (GizmoMember m in g.Members)
            {
                if (m.Clip.Id == clip.Id && m.FrameCorners.Length >= 4)
                {
                    uvToCanvas = Homography.SquareToQuad(m.FrameCorners[0], m.FrameCorners[1], m.FrameCorners[2], m.FrameCorners[3]);
                    break;
                }
            }
            if (uvToCanvas != null)
                break;
        }

        return (scene, sources, srcW, srcH, uvToCanvas);
    }

    private async void SolveBrushStrokeAsync(Clip clip, int localFrame, BrushStroke stroke)
    {
        Interlocked.Increment(ref _rotoSolveBusy);
        // the panel shows that something is going on: the first stroke of a session also has to load the AI, which takes a while
        bool loadingAi = !SparkyEdit.RotoPanel.SamMtClient.IsWorkerRunning;
        RotoSession.Instance.BeginBusy(loadingAi ? "Loading the AI model (the first brush stroke only)..." : "Processing brush stroke...");
        try
        {
            if (loadingAi)
            {
                await System.Threading.Tasks.Task.Run(SparkyEdit.RotoPanel.SamMtClient.WarmUp);
                RotoSession.Instance.UpdateBusy("Processing brush stroke...");
            }
            await SolveBrushStrokeCoreAsync(clip, localFrame, stroke);
        }
        finally
        {
            RotoSession.Instance.EndBusy();
            Interlocked.Decrement(ref _rotoSolveBusy);
        }
    }

    private async System.Threading.Tasks.Task SolveBrushStrokeCoreAsync(Clip clip, int localFrame, BrushStroke stroke)
    {
        RotoSession session = RotoSession.Instance;
        session.RecordStrokeState(clip, localFrame); // the state before this stroke: Undo goes back to it, strokes included
        if (session.GetStrokes(clip.Id, localFrame).Count == 0)
        {
            EffectRef? before = session.ResolveActiveMask(clip)?.Ref;
            // what erasing all strokes goes back to: on a paused Track's frame that is the outline the follower had found there, otherwise the clip's own mask
            Vector2[]? trackedHere = session.IsPaused && before is { } tb ? session.PreviewContour(clip, tb, localFrame) : null;
            session.SetBaseContour(clip.Id, localFrame, trackedHere ?? (before is { } b ? ReadMaskContour(clip, b, localFrame) : null));
        }
        session.AddStroke(clip.Id, localFrame, stroke);
        FrameRgb? frameRgb = await EnsureBrushFrameAsync(clip, localFrame);

        if (frameRgb == null)
            return;

        if (RotoSession.Instance.IsPaused)
        {
            // a paused Track: every stroke is an edit of its own (see SolvePausedEditAsync)
            await SolvePausedEditAsync(clip, localFrame, stroke, frameRgb);
            return;
        }
        if (RotoSession.Instance.GetLastResult(clip.Id, localFrame) is { } have
            && have.AlphaMask.Length == frameRgb.Width * frameRgb.Height
            && IsFineEdit(stroke, frameRgb.Width, frameRgb.Height))
        {
            // a small stroke on a frame that already has an outline is a fine adjustment: only the part near it changes, solved on a finer picture
            await SolvePausedEditAsync(clip, localFrame, stroke, frameRgb, have.AlphaMask);
            return;
        }

        EffectRef? existing = RotoSession.Instance.ResolveActiveMask(clip)?.Ref;
        float[]? priorMask = null;
        if (existing is { } existingFx && clip.Effects != null)
        {
            int mode = (int)Math.Round(ClipEffects.Get(clip.Effects, existingFx, EffectMask.ModeKey, localFrame).X);
            if (mode == EffectMask.ModeCustom)
            {
                SmartBrushResult? lastRes = RotoSession.Instance.GetLastResult(clip.Id, localFrame);
                priorMask = (lastRes != null && lastRes.AlphaMask.Length == frameRgb.Width * frameRgb.Height)
                    ? lastRes.AlphaMask
                    : RasterizeCurrentRotoToGrid(clip, existingFx, localFrame, frameRgb.Width, frameRgb.Height);
                if (RotoSession.IsEmptyContour(ReadMaskContour(clip, existingFx, localFrame)))
                    priorMask = null; // the frame was cleared: its first stroke is a new selection, not a change of the placeholder
            }
        }

        // solve on a worker thread; a stroke painted meanwhile makes this result stale
        int serial = ++_rotoSolveSerial;
        BrushStroke[] strokes = [.. RotoSession.Instance.GetStrokes(clip.Id, localFrame)];
        FrameRgb solveFrame = frameRgb;
        SmartBrushResult? result = await System.Threading.Tasks.Task.Run(() => SmartBrushSolver.Solve(solveFrame, strokes, priorMask));
        if (result == null || serial != _rotoSolveSerial)
            return;

        RotoSession.Instance.SetLastResult(clip.Id, localFrame, result);
        existing = RotoSession.Instance.ResolveActiveMask(clip)?.Ref;
        bool animated = existing != null && ClipEffects.IsAnimated(clip.Effects, existing.Value, EffectMask.PointKey(0));
        RotoSession.Instance.CommitContour(clip, existing, result.Contour, localFrame, animated, stroke.IsForeground ? "Smart Brush (+)" : "Smart Brush (-)");
    }

    private FrameRgb? _fineFrame;
    private (int ClipId, int Local) _fineKey;

    /// <summary>A stroke that only covers a small part of the picture (at most 12% of its width): it is a fine adjustment, not a new selection.</summary>
    private static bool IsFineEdit(BrushStroke stroke, int gridW, int gridH)
    {
        if (stroke.Uvs.Length == 0)
            return false;
        float minX = float.MaxValue, maxX = float.MinValue, minY = float.MaxValue, maxY = float.MinValue;
        foreach (Vector2 p in stroke.Uvs)
        {
            minX = Math.Min(minX, p.X); maxX = Math.Max(maxX, p.X);
            minY = Math.Min(minY, p.Y); maxY = Math.Max(maxY, p.Y);
        }
        float aspect = gridH > 0 ? (float)gridW / gridH : 1.78f;
        float extent = Math.Max(maxX - minX, (maxY - minY) / aspect) + (2f * stroke.RadiusUv);
        return extent <= 0.12f;
    }

    /// <summary>The unmasked picture of this clip frame on the FINE grid (<see cref="FrameRgb.FineMaxDim"/>), for small brush edits. The last one is kept.</summary>
    private async System.Threading.Tasks.Task<FrameRgb?> EnsureFineFrameAsync(Clip clip, int localFrame)
    {
        if (_fineFrame != null && _fineKey == (clip.Id, localFrame))
            return _fineFrame;
        if (_surface is not { } surface || TimelineContext.Instance.ActiveTimeline is not { } timeline)
            return null;
        var (scene, sources, srcW, srcH, uvToCanvas) = BuildUnmaskedClipScene(timeline, clip, localFrame);
        FrameRgb? fine = await System.Threading.Tasks.Task.Run(() =>
        {
            byte[]? buf = null;
            var items = new List<RenderItem>(sources.Count);
            surface.RenderAndRead(scene, sources, items, drawWhileLoading: true, ref buf, out int w, out int h, out _, out _, restoreShownPicture: true);
            return (buf != null && w > 0 && h > 0) ? FrameRgb.FromCanvas(buf, w, h, srcW, srcH, uvToCanvas, FrameRgb.FineMaxDim) : null;
        });
        if (fine != null)
        {
            _fineFrame = fine;
            _fineKey = (clip.Id, localFrame);
        }
        return fine;
    }

    private readonly System.Threading.SemaphoreSlim _pausedEditGate = new(1, 1);

    /// <summary>
    /// A brush stroke painted while a Track is paused is an edit of its own: it changes the outline as it stands NOW (the tracker's outline plus the edits made before)
    /// only where this one stroke touches it. The strokes of earlier edits are not used again, so they cannot change the new selection.
    /// Edits are worked out one after the other, each from the result of the one before.
    /// </summary>
    private async System.Threading.Tasks.Task SolvePausedEditAsync(Clip clip, int localFrame, BrushStroke stroke, FrameRgb frameRgb, float[]? priorOverride = null)
    {
        await _pausedEditGate.WaitAsync();
        try
        {
            RotoSession session = RotoSession.Instance;
            BrushStroke[] only = [stroke];
            SmartBrushResult? result;
            if (priorOverride == null && session.IsFreshFrame(clip.Id, localFrame))
            {
                // the frame was cleared: the first stroke makes a new selection from scratch
                result = await System.Threading.Tasks.Task.Run(() => SmartBrushSolver.Solve(frameRgb, only, null));
            }
            else
            {
                float[]? prior = priorOverride ?? HeldFramePrior(clip, localFrame, frameRgb.Width, frameRgb.Height);
                if (prior == null)
                    return;
                // the edit is worked out on a finer picture than the tracking uses, so thin gaps and fingers can be followed
                FrameRgb? fine = await EnsureFineFrameAsync(clip, localFrame);
                int cw = frameRgb.Width, ch = frameRgb.Height;
                result = await System.Threading.Tasks.Task.Run(() => fine != null
                    ? SmartBrushSolver.RefineFine(fine, only, prior, cw, ch) ?? SmartBrushSolver.Refine(frameRgb, only, prior)
                    : SmartBrushSolver.Refine(frameRgb, only, prior));
            }
            if (result == null)
                return;

            session.SetLastResult(clip.Id, localFrame, result);
            EffectRef? existing = session.ResolveActiveMask(clip)?.Ref;
            bool animated = existing != null && ClipEffects.IsAnimated(clip.Effects, existing.Value, EffectMask.PointKey(0));
            session.CommitContour(clip, existing, result.Contour, localFrame, animated, stroke.IsForeground ? "Smart Brush (+)" : "Smart Brush (-)");
        }
        finally
        {
            _pausedEditGate.Release();
        }
    }

    internal System.Threading.Tasks.Task<FrameRgb?> CaptureUnmaskedFrameAsync(VideoSurface surface, Timeline timeline, Clip clip, int localFrame, System.Threading.CancellationToken ct, double? sourceSeconds = null)
    {
        var (scene, sources, srcW, srcH, uvToCanvas) = BuildUnmaskedClipScene(timeline, clip, localFrame, sourceSeconds);

        return System.Threading.Tasks.Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            byte[]? buf = null;
            var items = new List<RenderItem>(sources.Count);
            surface.RenderAndRead(scene, sources, items, drawWhileLoading: true, ref buf, out int w, out int h, out _, out _, restoreShownPicture: true);
            return (buf != null && w > 0 && h > 0) ? FrameRgb.FromCanvas(buf, w, h, srcW, srcH, uvToCanvas) : null;
        }, ct);
    }

    private static float[] RasterizeCurrentRotoToGrid(Clip clip, EffectRef fx, int localFrame, int gw, int gh)
    {
        int count = Math.Clamp((int)Math.Round(ClipEffects.Get(clip.Effects, fx, EffectMask.CountKey, localFrame).X), 3, RotoMask.MaxPoints);
        var pts = new Vector2[count];
        for (int i = 0; i < count; i++)
        {
            ParamValue p = ClipEffects.Get(clip.Effects, fx, EffectMask.PointKey(i), localFrame);
            pts[i] = new Vector2((float)p.X, (float)p.Y);
        }
        return RasterizeContourToGrid(pts, gw, gh);
    }

    /// <summary>
    /// While a Track is paused: the outline the tracker had found on this frame as a mask on the working grid (what a correction builds on), or null when no run is paused.
    /// It is the result held for the frame (the follower's own mask), or the contour that was there before the first stroke.
    /// </summary>
    private static float[]? HeldFramePrior(Clip clip, int localFrame, int gw, int gh)
    {
        RotoSession session = RotoSession.Instance;
        if (!session.IsPaused)
            return null;
        SmartBrushResult? held = session.GetLastResult(clip.Id, localFrame);
        if (held != null && held.AlphaMask.Length == gw * gh)
            return held.AlphaMask;
        return session.GetBaseContour(clip.Id, localFrame) is { Length: >= 3 } contour ? RasterizeContourToGrid(contour, gw, gh) : null;
    }

    private static float[] RasterizeContourToGrid(Vector2[] pts, int gw, int gh)
    {
        int count = pts.Length;
        var mask = new float[gw * gh];
        for (int y = 0; y < gh; y++)
        {
            float py = (y + 0.5f) / gh;
            for (int x = 0; x < gw; x++)
            {
                float px = (x + 0.5f) / gw;
                bool inside = false;
                for (int i = 0, j = count - 1; i < count; j = i++)
                {
                    if ((pts[i].Y > py) != (pts[j].Y > py) && px < ((pts[j].X - pts[i].X) * (py - pts[i].Y) / (pts[j].Y - pts[i].Y)) + pts[i].X)
                        inside = !inside;
                }
                if (inside) mask[(y * gw) + x] = 1f;
            }
        }
        return mask;
    }

    /// <summary>The active rotoscope mask of each selected clip at this frame, for editing in the viewer while the Rotoscoping tab is open.</summary>
    private List<MaskTarget> BuildRotoMasks(RenderScene scene, int width, int height, EffectScrubSession? scrub)
    {
        List<MaskTarget> result = [];
        foreach (ViewerGizmo gizmo in ViewerGizmo.FindAll(scene, width, height, null, _pivot, _transformSpace, _boxMemory, scrub))
        {
            foreach (GizmoMember member in gizmo.Members)
            {
                Clip clip = member.Clip;
                int local = member.LocalFrame;
                if (!RotoSession.SupportsRoto(clip) || clip.Id != RotoSession.Instance.TargetClipId || RotoSession.Instance.ResolveActiveMask(clip) is not { } active)
                    continue;
                float aspect = 16f / 9f;
                foreach (RenderLayer layer in scene.Layers)
                {
                    if (layer.Source.Clip.Id == clip.Id && layer.SourceHeight > 0)
                    {
                        aspect = (float)layer.SourceWidth / layer.SourceHeight;
                        break;
                    }
                }
                if (MaskTarget.Make(clip, local, active.Ref, member.FrameCorners, aspect, RotoSession.Instance.WithPreview(clip, active.Ref, local, key => SceneBuilder.Param(clip, active.Ref, key, local, scrub))) is { } target)
                    result.Add(target);
            }
        }
        return result;
    }

    /// <summary>The Mask shape buttons: the selected clips' masks get this shape (clicking the shape they already have switches the mask off). The shape is not animatable, so it is a plain parameter change (one undo step).</summary>
    private void SetMaskShape(int mode)
    {
        foreach (MaskTarget t in _masks)
        {
            if (t.Clip.Track is not { IsLocked: false })
                continue;
            int next = t.Mode == mode ? EffectMask.ModeOff : mode;
            Commands.SetParam([t.Clip], t.Fx, EffectMask.ModeKey, new ParamValue(next), Components.X);
        }
        _overlayFingerprint = 0;
        _hasSignature = false;
    }

    /// <summary>Alt+click with a Custom mask: a new point where the mouse is (the Mask Points count goes up by one). False when there is no Custom mask to add to.</summary>
    private bool AddMaskPoint(SurfacePointer pointer)
    {
        foreach (MaskTarget t in _masks)
        {
            if (t.Mode != EffectMask.ModeCustom || t.Points.Length >= EffectMask.MaxPoints || t.Clip.Track is not { IsLocked: false } || t.Uv(pointer.X, pointer.Y) is not { } uv)
                continue;
            Commands.SetParam([t.Clip], t.Fx, EffectMask.PointKey(t.Points.Length), new ParamValue(uv.X, uv.Y), Components.X | Components.Y);
            Commands.SetParam([t.Clip], t.Fx, EffectMask.CountKey, new ParamValue(t.Points.Length + 1), Components.X);
            _overlayFingerprint = 0;
            _hasSignature = false;
            return true;
        }
        return false;
    }

    private static Components MaskComponents(EffectRef fx, string key)
        => EffectRegistry.FindParam(fx.DefId, key) is { Kind: ParamKind.Vector2 } ? Components.X | Components.Y : Components.X;

    private void DragMask(MaskDrag drag, SurfacePointer pointer)
    {
        if (drag.Target.Uv(pointer.X, pointer.Y) is not { } at)
            return;
        if (!drag.Moved && Math.Abs(pointer.X - drag.StartX) < 2f && Math.Abs(pointer.Y - drag.StartY) < 2f)
            return; // a click without a drag changes nothing
        drag.Moved = true;
        List<(string Key, ParamValue Value)> changes = MaskTool.Drag(drag, at, pointer.Shift, pointer.Ctrl, pointer.Alt);
        if (changes.Count == 0)
            return;
        drag.Changes = changes;

        // The same scrub session a field of the Effect Controls panel uses: nothing is written until the mouse is released (one undo step), the panel and the picture show the value live.
        // One session is on one parameter; the others the drag changes ride along as companions.
        EffectRef fx = drag.Target.Fx;
        int id = drag.Target.Clip.Id;
        if (drag.SessionKey == null)
        {
            Commands.BeginScrub([drag.Target.Clip], fx, changes[0].Key);
            if (SessionManager.Instance.Current is not EffectScrubSession)
            {
                _maskDrag = null;
                _surface?.EndCapture();
                return;
            }
            drag.SessionKey = changes[0].Key;
        }

        ScrubCompanion Companion((string Key, ParamValue Value) c) => new(c.Key, MaskComponents(fx, c.Key), new Dictionary<int, ParamValue> { [id] = c.Value });
        ScrubCompanion? companion = changes.Count > 1 ? Companion(changes[1]) : null;
        List<ScrubCompanion>? extras = null;
        if (changes.Count > 2)
        {
            extras = new List<ScrubCompanion>(changes.Count - 2);
            for (int i = 2; i < changes.Count; i++)
                extras.Add(Companion(changes[i]));
        }
        Commands.UpdateScrubPerClip(new Dictionary<int, ParamValue> { [id] = changes[0].Value }, changes[0].Value, MaskComponents(fx, changes[0].Key), companion, extras);
        _overlayFingerprint = 0;
        _hasSignature = false;
        PumpDrag();
    }

    private void EndMaskDrag(MaskDrag drag)
    {
        _maskDrag = null;
        if (drag.SessionKey != null)
            Commands.EndScrub(drag.Moved); // true: write the values (one undo step)
        _overlayFingerprint = 0;
        _hasSignature = false;
        PumpDrag();
    }

    /// <summary>Drops a mask drag in progress (Esc, a tool switch, a lost mouse): everything goes back to what it was.</summary>
    private void AbortMaskDrag()
    {
        if (_rotoBrushDragging)
        {
            _rotoBrushDragging = false;
            _rotoBrushUvs.Clear();
            _surface?.EndCapture();
            _overlayFingerprint = 0;
            _hasSignature = false;
        }
        if (_maskDrag is not { } drag)
            return;
        _maskDrag = null;
        if (drag.SessionKey != null && SessionManager.Instance.Current is EffectScrubSession)
            Commands.EndScrub(false);
        _surface?.EndCapture();
        _overlayFingerprint = 0;
        _hasSignature = false;
    }

    /// <summary>Esc leaves the Particle tool. False when it is off.</summary>
    public bool HandleParticleKey(Avalonia.Input.KeyEventArgs e)
    {
        if (!_particleMode || e.Key != Avalonia.Input.Key.Escape)
            return false;
        ParticleMode = false;
        return true;
    }

    /// <summary>The particle clips among the pictures at this frame, with the emitter as it is now (a drag in progress included).</summary>
    private List<EmitterTarget> BuildEmitters(RenderScene scene, int width, int height, EffectScrubSession? scrub)
    {
        List<EmitterTarget> result = [];
        foreach (ViewerGizmo gizmo in ViewerGizmo.FindAll(scene, width, height, null, _pivot, _transformSpace, _boxMemory, scrub))
        {
            foreach (GizmoMember member in gizmo.Members)
            {
                if (!ParticleStyling.IsParticleClip(member.Clip))
                    continue;
                ParticleSettings look = _emitterDrag is { } d && d.Target.Clip.Id == member.Clip.Id ? d.Current : ParticleStyling.LookOf(member.Clip, member.LocalFrame);
                if (EmitterTarget.Make(member.Clip, member.LocalFrame, member.FrameCorners, look) is { } target)
                    result.Add(target);
            }
        }
        return result;
    }

    /// <summary>The emitter shape buttons: the selected particle clips get this shape (one undo step).</summary>
    private void SetEmitterShape(ParticleEmitterShape shape)
    {
        List<(Clip Clip, int LocalFrame, ParticleSettings Shape)> edits = [];
        foreach (EmitterTarget t in _emitters)
            edits.Add((t.Clip, t.LocalFrame, WithShape(t.Look, shape)));
        if (edits.Count == 0)
            return;
        ParticleStyling.CommitEmitter(edits, "Emitter shape");
        _overlayFingerprint = 0;
        _hasSignature = false;
    }

    /// <summary>The emitter with a new shape. A Sphere and a Cone need a real size to be seen (the old stubs of a point or a line would leave them a speck), so they get a usable one when they have none.</summary>
    private static ParticleSettings WithShape(ParticleSettings look, ParticleEmitterShape shape)
    {
        ParticleSettings next = look with { Shape = shape };
        if ((shape is ParticleEmitterShape.Sphere or ParticleEmitterShape.Cone) && next.EmitWidth < 0.1)
            next = next with { EmitWidth = 0.1 };
        if (shape == ParticleEmitterShape.Cone && next.EmitHeight < 0.15)
            next = next with { EmitHeight = 0.4 };
        return next;
    }

    private void DragEmitter(EmitterDrag drag, SurfacePointer pointer)
    {
        if (drag.Target.Picture(pointer.X, pointer.Y) is not { } at)
            return;
        if (!drag.Moved && Math.Abs(pointer.X - drag.StartX) < 2f && Math.Abs(pointer.Y - drag.StartY) < 2f)
            return; // a click without a drag changes nothing
        drag.Moved = true;
        drag.Current = ParticleEmitterTool.Drag(drag, at, pointer.Shift, pointer.Alt);
        ParticleStyling.SetLive(new Dictionary<int, ParticleSettings> { [drag.Target.Clip.Id] = drag.Current });
        _overlayFingerprint = 0;
        _hasSignature = false; // the plume follows the mouse
        PumpDrag();
    }

    private void EndEmitterDrag(EmitterDrag drag)
    {
        _emitterDrag = null;
        if (drag.Moved)
            ParticleStyling.CommitEmitter([(drag.Target.Clip, drag.Target.LocalFrame, drag.Current)], "Particle emitter");
        ParticleStyling.SetLive(null); // (after the commit: the picture never jumps back)
        _overlayFingerprint = 0;
        _hasSignature = false;
        PumpDrag();
    }

    /// <summary>Keys of the Motion Path tool (only while it is on): B rounds / straightens the path of the selected clips and of the keys made from now on, W (edit mode) makes the selected points sharp (no handles, no curve) or smooth again, V rounds their corners (move the mouse for how much, a click or Enter confirms), Esc leaves the tool. Every other key is a normal viewer key.</summary>
    public bool HandlePathKey(Avalonia.Input.KeyEventArgs e)
    {
        if (!_pathMode)
            return false;
        switch (e.Key)
        {
            case Avalonia.Input.Key.B when e.KeyModifiers == Avalonia.Input.KeyModifiers.None:
                TogglePathRound();
                return true;
            case Avalonia.Input.Key.W when e.KeyModifiers == Avalonia.Input.KeyModifiers.None && _pathSelected.Count > 0:
                TogglePathCorners();
                return true;
            case Avalonia.Input.Key.V when e.KeyModifiers == Avalonia.Input.KeyModifiers.None && _pathSelected.Count > 0:
                BeginPathRoundModal();
                return true;
            case Avalonia.Input.Key.E when e.KeyModifiers == Avalonia.Input.KeyModifiers.None:
                PathEdit = !_pathEdit;
                return true;
            // Selection keys: with the tool on they act on the path's POINTS. They must never reach the clips (Ctrl+A used to select every clip of the timeline,
            // Delete used to delete the selected clips). Delete / Backspace remove the selected POINTS (their keys); with none selected they are taken and do nothing.
            case Avalonia.Input.Key.A when e.KeyModifiers == Avalonia.Input.KeyModifiers.Control:
                PathSelectAll();
                return true;
            case Avalonia.Input.Key.A when e.KeyModifiers == (Avalonia.Input.KeyModifiers.Control | Avalonia.Input.KeyModifiers.Shift):
                PathDeselectAll();
                return true;
            case Avalonia.Input.Key.Delete or Avalonia.Input.Key.Back:
                if (_pathSelected.Count > 0)
                    DeletePathPoints();
                return true;
            case Avalonia.Input.Key.Escape:
                if (_pathEdit)
                    PathEdit = false; // first back to placing, then out of the tool
                else
                    PathMode = false;
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// The Motion Path tool's edit mode (E): the controls of the pictures are off and every point and every bezier handle of the selected paths can be dragged (a point moves its
    /// key, a handle bends the curve; Alt+click a handle: automatic again). Nothing is ever added or removed here: a point is made by placing the picture at another time.
    /// </summary>
    public bool PathEdit
    {
        get => _pathEdit;
        set
        {
            value &= _pathMode;
            if (_pathEdit == value)
                return;
            AbortDrag();
            _pathEdit = value;
            _overlayFingerprint = 0;
            _hudKey = string.Empty;
            _hasSignature = false;
        }
    }

    /// <summary>
    /// The mouse moved with a point / handle grabbed: shows the path as it will be (nothing is written yet). Modifiers, read on every move:
    /// POINT: Shift = keep to the horizontal or vertical line through where it was, Ctrl = no snapping (the magnet snaps it to the canvas edges and middle and to
    /// the other points, with guide lines), Alt = fine control. HANDLE: Shift = move only this handle (the one on the other side of the point stays where it is; without Shift both move together, mirrored), Ctrl = keep its length (only the direction changes),
    /// Alt = fine control (an Alt+click without a move resets it to automatic). A handle keeps a minimum distance from its point, so it never hides under it. W makes the selected points sharp (no handles, no curve) or smooth again.
    /// </summary>
    private void DragPathGrab(PathGrab grab, SurfacePointer pointer)
    {
        float scale = _surface?.PixelScale ?? 1f;
        if (scale <= 0f)
            scale = 1f;
        float slack = 3f * scale;
        if (!_pathGrabMoved && MathF.Abs(pointer.X - _pathGrabAt.X) < slack && MathF.Abs(pointer.Y - _pathGrabAt.Y) < slack)
            return; // still a click
        _pathGrabMoved = true;
        _pathGrabReset = false; // an Alt+DRAG is fine control; only an Alt+click resets

        Vector2 mouse = new(pointer.X, pointer.Y);
        Vector2 grip = _path.Canvas.ToWindow(grab.Grip); // where the grabbed thing was when the button went down
        Vector2 moved = mouse - new Vector2(_pathGrabAt.X, _pathGrabAt.Y);
        if (_pathModal && _pathRounding)
        {
            UpdatePathRound(mouse, pointer.Alt);
            return;
        }
        if (_pathModal && _modalKind is ScreenElementControlType.Resize or ScreenElementControlType.Rotate)
        {
            DragPathTransform(grab, mouse);
            return;
        }
        // G on selected points: no button is held and the mouse is not on the point, so the point follows the mouse's OFFSET from where G was pressed (like Blender), not the mouse itself
        Vector2 target = pointer.Alt ? grip + (moved * 0.1f) : _pathModal ? grip + moved : mouse;
        _guides.Clear();

        if (grab.Kind == PathGrabKind.Knot)
        {
            bool lockX = false, lockY = false;
            if (_pathModal && _modalAxis == ModalAxis.X)
            {
                target.Y = grip.Y; // X key: horizontal only
                lockY = true;
            }
            else if (_pathModal && _modalAxis == ModalAxis.Y)
            {
                target.X = grip.X; // Y key: vertical only
                lockX = true;
            }
            if (pointer.Shift)
            {
                Vector2 d = target - grip;
                if (MathF.Abs(d.X) >= MathF.Abs(d.Y))
                {
                    target.Y = grip.Y;
                    lockY = true;
                }
                else
                {
                    target.X = grip.X;
                    lockX = true;
                }
            }
            if (_snapping && !pointer.Ctrl && !pointer.Alt)
            {
                List<float> xs = [], ys = [];
                _path.SnapLines(grab, xs, ys, _pathSelected.Count > 1 && _pathSelected.Contains(new PathSelection(grab.Clip.Id, grab.KeyFrame)) ? _pathSelected : null);
                float reach = 8f * scale;
                PathCanvas canvas = _path.Canvas;
                if (!lockX && ViewerMath.Snap([target.X], xs, reach, out float moveX, out float lineX))
                {
                    target.X += moveX;
                    _guides.Add(new SnapGuide(true, lineX, (float)canvas.Top, (float)(canvas.Top + canvas.Height)));
                }
                if (!lockY && ViewerMath.Snap([target.Y], ys, reach, out float moveY, out float lineY))
                {
                    target.Y += moveY;
                    _guides.Add(new SnapGuide(false, lineY, (float)canvas.Left, (float)(canvas.Left + canvas.Width)));
                }
            }
        }
        else
        {
            Vector2 centre = _path.Canvas.ToWindow(grab.Knot);
            Vector2 v = target - centre;
            float length = v.Length();
            if (length > 0.001f)
            {
                if (pointer.Ctrl)
                    length = (grip - centre).Length(); // only the direction changes
                float angle = MathF.Atan2(v.Y, v.X);
                target = centre + (new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * length);
            }
            // A grip never hides under the point: it stays at least MinGripPixels away (W makes a point sharp, with no handles at all)
            float least = PathOverlay.MinGripPixels * scale;
            Vector2 away = target - centre;
            if (away.Length() < least)
            {
                Vector2 heading = away.Length() > 0.001f ? Vector2.Normalize(away) : ((grip - centre).Length() > 0.001f ? Vector2.Normalize(grip - centre) : new Vector2(1f, 0f));
                target = centre + (heading * least);
            }
        }

        Vector3 at = _path.Canvas.FromWindow(target);
        // Shift on a handle: only that side moves; the other side is written as it stands now (so it stops being a mirror). Without Shift: mirrored, as before.
        Vector3 other = grab.Other;
        _pathPreview = grab.Kind switch
        {
            PathGrabKind.Knot => new PathEditPreview(grab.Clip, grab.KeyFrame, new ParamValue(at.X, at.Y), null, null, GroupMoves(grab, at)),
            PathGrabKind.HandleOut => new PathEditPreview(grab.Clip, grab.KeyFrame, null, new ParamValue(at.X - grab.Knot.X, at.Y - grab.Knot.Y),
                pointer.Shift ? new ParamValue(grab.Knot.X - other.X, grab.Knot.Y - other.Y) : null),
            _ => pointer.Shift
                ? new PathEditPreview(grab.Clip, grab.KeyFrame, null, new ParamValue(other.X - grab.Knot.X, other.Y - grab.Knot.Y), new ParamValue(grab.Knot.X - at.X, grab.Knot.Y - at.Y))
                : new PathEditPreview(grab.Clip, grab.KeyFrame, null, new ParamValue(grab.Knot.X - at.X, grab.Knot.Y - at.Y)),
        };
        PathPose.SetLive(_pathPreview); // the picture follows the point (and the handle) while it is dragged
        PumpDrag();
    }

    /// <summary>
    /// S / R on selected path points: every selected point is scaled / turned around their middle (<see cref="_pathPivot"/>) by the mouse, measured from where the key was pressed
    /// (scale = the ratio of the mouse's distances from the middle, turn = the angle the mouse went round it). X / Y keep a scale to one direction. Nothing is written until it is confirmed.
    /// </summary>
    private void DragPathTransform(PathGrab grab, Vector2 mouse)
    {
        Vector2 pivot = _pathPivot;
        Vector2 start = new Vector2(_pathGrabAt.X, _pathGrabAt.Y) - pivot;
        Vector2 now = mouse - pivot;
        Func<Vector2, Vector2> map;
        if (_modalKind == ScreenElementControlType.Rotate)
        {
            double degrees = (Math.Atan2(now.Y, now.X) - Math.Atan2(start.Y, start.X)) * 180.0 / Math.PI;
            map = offset => TurnOffset(offset, degrees);
        }
        else
        {
            float startLength = start.Length();
            float factor = startLength > 1f ? now.Length() / startLength : 1f;
            float fx = _modalAxis == ModalAxis.Y ? 1f : factor;
            float fy = _modalAxis == ModalAxis.X ? 1f : factor;
            map = offset => new Vector2(offset.X * fx, offset.Y * fy);
        }

        Vector3 Place(Vector3 knot)
        {
            Vector2 window = _path.Canvas.ToWindow(knot);
            return _path.Canvas.FromWindow(pivot + map(window - pivot));
        }

        Vector3 primary = Place(grab.Knot);
        List<PathKnotMove> moves = [];
        foreach ((Clip clip, int keyFrame, Vector3 knot) in _pathGroupStart)
        {
            if (clip.Id == grab.Clip.Id && keyFrame == grab.KeyFrame)
                continue;
            Vector3 to = Place(knot);
            moves.Add(new PathKnotMove(clip, keyFrame, new ParamValue(to.X, to.Y)));
        }
        _pathPreview = new PathEditPreview(grab.Clip, grab.KeyFrame, new ParamValue(primary.X, primary.Y), null, null, moves.Count > 0 ? moves : null);
        PathPose.SetLive(_pathPreview);
        PumpDrag();
    }

    /// <summary>
    /// A point that is part of a selection of several is dragged WITH the others: every other selected point gets the same offset as the grabbed one
    /// (null when only this point moves). <paramref name="at"/> is where the grabbed point is going, in position units.
    /// </summary>
    private List<PathKnotMove>? GroupMoves(PathGrab grab, Vector3 at)
    {
        if (_pathSelected.Count < 2 || !_pathSelected.Contains(new PathSelection(grab.Clip.Id, grab.KeyFrame)))
            return null;
        Vector3 delta = at - grab.Knot;
        List<PathKnotMove> moves = [];
        foreach ((Clip clip, int keyFrame, Vector3 knot) in _pathGroupStart)
        {
            if (!_pathSelected.Contains(new PathSelection(clip.Id, keyFrame)))
                continue;
            if (clip.Id == grab.Clip.Id && keyFrame == grab.KeyFrame)
                continue;
            moves.Add(new PathKnotMove(clip, keyFrame, new ParamValue(knot.X + delta.X, knot.Y + delta.Y)));
        }
        return moves.Count > 0 ? moves : null;
    }

    /// <summary>The mouse moved with a marquee over the points started: the points inside the band are selected as it grows (Shift adds to the ones selected before, Ctrl toggles them).</summary>
    private void DragPathBand(PathBand band, SurfacePointer pointer)
    {
        float scale = _surface?.PixelScale ?? 1f;
        if (scale <= 0f)
            scale = 1f;
        band.Current = new Vector2(pointer.X, pointer.Y);
        float slack = 4f * scale;
        if (!band.Active && MathF.Abs(band.Current.X - band.Start.X) < slack && MathF.Abs(band.Current.Y - band.Start.Y) < slack)
            return; // still a click
        band.Active = true;
        List<PathSelection> inside = _path.KnotsInRect(Vector2.Min(band.Start, band.Current), Vector2.Max(band.Start, band.Current));
        _pathSelected.Clear();
        if (band.Ctrl)
        {
            _pathSelected.UnionWith(band.Initial);
            foreach (PathSelection point in inside)
            {
                if (!_pathSelected.Remove(point))
                    _pathSelected.Add(point);
            }
        }
        else
        {
            if (band.Shift)
                _pathSelected.UnionWith(band.Initial);
            _pathSelected.UnionWith(inside);
        }
        PumpDrag();
    }

    /// <summary>Ctrl+A with the Motion Path tool on: every point of the paths shown becomes selected (their handles show, W works on all of them).</summary>
    private void PathSelectAll()
    {
        _pathSelected.Clear();
        _pathSelected.UnionWith(_path.AllKnots());
        _overlayFingerprint = 0;
        PumpDrag(); // now, not with the next tick
    }

    /// <summary>Ctrl+Shift+A with the Motion Path tool on: no point is selected any more.</summary>
    private void PathDeselectAll()
    {
        _pathSelected.Clear();
        _overlayFingerprint = 0;
        PumpDrag();
    }

    /// <summary>Delete: the selected points are removed (their pose keys at that frame), ONE undo step. The selection is dropped, those points are gone.</summary>
    private void DeletePathPoints()
    {
        if (TimelineContext.Instance.ActiveTimeline is not { } timeline)
            return;
        List<(Clip Clip, int KeyFrame)> points = [];
        foreach (Clip clip in timeline.Clips)
        {
            foreach (PathSelection point in _pathSelected)
            {
                if (point.ClipId == clip.Id)
                    points.Add((clip, point.KeyFrame));
            }
        }
        PathPose.DeletePoints(points);
        _pathSelected.Clear();
        _pathHover = null;
        _overlayFingerprint = 0;
        _hasSignature = false; // the picture and the curve are drawn again without them
        PumpDrag();
    }

    /// <summary>W: the selected points become sharp points (no handles, no curve), or smooth again when they all were sharp. ONE undo step.</summary>
    private void TogglePathCorners()
    {
        if (TimelineContext.Instance.ActiveTimeline is not { } timeline)
            return;
        List<(Clip Clip, int KeyFrame)> points = [];
        foreach (Clip clip in timeline.Clips)
        {
            foreach (PathSelection point in _pathSelected)
            {
                if (point.ClipId == clip.Id)
                    points.Add((clip, point.KeyFrame));
            }
        }
        PathPose.SetCorners(points);
        _overlayFingerprint = 0;
        _hasSignature = false; // the points are drawn again, the curve too
        PumpDrag(); // now, not with the next tick
    }

    /// <summary>
    /// V with path points selected: like G / S / R, no button is held; the further the mouse goes from where V was pressed the rounder the corners of the selected points get
    /// (shown live), a click or Enter confirms (ONE undo step), Esc or the right button cancels, Alt = fine control.
    /// </summary>
    private bool BeginPathRoundModal()
    {
        if (!_pathMode || _pathSelected.Count == 0)
            return false;
        if (_pathRounding)
            return true; // already running (a held key repeats)
        if (_pathModal)
            AbortDrag(); // G, then V: the second key starts over with the first one put back
        if (_surface is not { State: SurfaceState.Ready } surface || !BeginPathModal(surface, ScreenElementControlType.Move))
            return false;
        _pathRounding = true;
        _pathRoundShare = PathPose.RoundShareMin;
        ShowPathRound();
        return true;
    }

    private List<(Clip Clip, int KeyFrame)> RoundPoints()
    {
        List<(Clip Clip, int KeyFrame)> points = [];
        foreach ((Clip clip, int keyFrame, Vector3 _) in _pathGroupStart)
            points.Add((clip, keyFrame));
        return points;
    }

    private void ShowPathRound()
    {
        PathPose.SetLiveRound(RoundPoints(), _pathRoundShare);
        _overlayFingerprint = 0;
        _hasSignature = false; // the picture and the curve are drawn again
        PumpDrag();
    }

    /// <summary>The mouse moved during V: 250 pixels away from where V was pressed is the roundest.</summary>
    private void UpdatePathRound(Vector2 mouse, bool fine)
    {
        float scale = _surface?.PixelScale ?? 1f;
        if (scale <= 0f)
            scale = 1f;
        double distance = (mouse - new Vector2(_pathGrabAt.X, _pathGrabAt.Y)).Length() / scale;
        if (fine)
            distance *= 0.1;
        _pathRoundShare = Math.Clamp(distance / 250.0 * PathPose.RoundShareMax, PathPose.RoundShareMin, PathPose.RoundShareMax);
        ShowPathRound();
    }

    /// <summary>The mouse moved with nothing grabbed: finds the point / handle of the path under it, which then lights up.</summary>
    private void UpdatePathHover(VideoSurface surface, SurfacePointer pointer)
    {
        SyncPathCanvas(surface);
        PathGrab? hit = _path.HitTest(new Vector2(pointer.X, pointer.Y), surface.PixelScale);
        PathHover? next = hit is { } found ? new PathHover(found.Clip.Id, found.KeyFrame, found.Kind) : null;
        if (next == _pathHover)
            return;
        _pathHover = next;
        PumpDrag(); // the light follows the mouse at once, not with the next tick
    }

    /// <summary>The mouse button went up on a point / handle: ONE undo step (or nothing, for a click).</summary>
    private void EndPathGrab(PathGrab grab)
    {
        PathEditPreview? preview = _pathPreview;
        bool reset = _pathGrabReset;
        bool rounding = _pathRounding;
        double roundShare = _pathRoundShare;
        List<(Clip Clip, int KeyFrame)> roundPoints = rounding ? RoundPoints() : [];
        _pathRounding = false;
        _pathGrab = null;
        _pathModal = false;
        _modalKind = ScreenElementControlType.None;
        _modalAxis = ModalAxis.None;
        _pathPreview = null;
        PathPose.SetLive(null);
        _pathGrabMoved = false;
        _pathGrabReset = false;
        _pathHover = null; // found again with the next mouse move
        _guides.Clear();
        if (rounding)
            PathPose.CommitRound(roundPoints, roundShare);
        else if (reset)
            PathPose.CommitEdit(grab.Clip, grab.KeyFrame, null, true, null);
        else if (preview is { Group: { Count: > 0 } group } moved && moved.Position is { } position && moved.Handle == null)
        {
            // several points dragged together: ONE undo step for all of them
            List<(Clip Clip, int KeyFrame, ParamValue Position)> all = [(grab.Clip, grab.KeyFrame, position)];
            foreach (PathKnotMove move in group)
                all.Add((move.Clip, move.KeyFrame, move.Position));
            PathPose.CommitMoves(all);
        }
        else if (preview is { } shown)
            PathPose.CommitEdit(grab.Clip, grab.KeyFrame, shown.Position, shown.Handle != null, shown.Handle, shown.HandleIn);
        _overlayFingerprint = 0;
        _hasSignature = false; // the picture is drawn again with the new keys
        PumpDrag();
    }

    /// <summary>Round <-> straight: the setting for the keys to come, and the Position keys of the selected clips right now (ONE undo step).</summary>
    private void TogglePathRound()
    {
        _pathRound = !_pathRound;
        _hudKey = string.Empty; // the tooltip says which one is on
        try
        {
            List<Clip> clips = [.. TimelineEditor.Clips.GetSelected()];
            PathPose.SetRound(clips, _pathRound);
        }
        catch (Exception ex)
        {
            SparkyEdit.TimelinePanel.Features.CommandFailure.Report("Could not change the path", ex);
        }
        _overlayFingerprint = 0;
        _hasSignature = false; // draw the picture again with the new curve
    }

    /// <summary>The frame the picture is showing: while the needle is being dragged the engine playhead only moves on release, so this follows the preview frame (the path's dot and travelled line must follow the needle, not lag behind it).</summary>
    private static int ScrubAwarePlayhead()
    {
        TimelineContext context = TimelineContext.Instance;
        return context.ActiveState is { IsScrubbing: true } state ? state.PlayheadFramePreview : context.ActiveTimeline?.PlayheadPosition ?? 0;
    }

    /// <summary>Reads the selected clips' keys into the path overlay. True when there is a path to show.</summary>
    private bool UpdatePathOverlay()
    {
        List<Clip> clips = [.. TimelineEditor.Clips.GetSelected()];
        if (clips.Count > 0)
            _pathClips = clips;
        else if (_pathEdit && _pathClips.Count > 0)
            clips = _pathClips; // nothing selected, but the path is being edited: it stays

        // The selected clips are the intent: with any clip selected ONLY their paths are shown and can be edited. With nothing selected the path of every picture that moves is on the screen
        if (clips.Count == 0 && TimelineContext.Instance.ActiveTimeline is { } timeline)
        {
            int playhead = ScrubAwarePlayhead();
            HashSet<int> have = [];
            foreach (Clip already in clips)
                have.Add(already.Id);
            foreach (Clip candidate in timeline.Clips)
            {
                if (candidate.Start <= playhead && playhead < candidate.End && !have.Contains(candidate.Id) && PathPose.HasMotion(candidate))
                    clips.Add(candidate);
            }
        }
        double fps = TimelineContext.Instance.ActiveTimeline?.FrameRate.ToFps() ?? 30.0;
        // The scrub that is running (a picture being dragged) is passed in: the path bends with the picture before anything is written
        PathView view = new(ScrubAwarePlayhead(), _pathStartFrame, fps, _pathRound, _pathEdit, SessionManager.Instance.Current as EffectScrubSession, _pathPreview, _pathSelected.Count > 0 ? _pathSelected : null, _pathHover);
        _path.Update(clips, view);
        return _path.HasPath;
    }

    /// <summary>Tells the path overlay where the canvas is inside the window now. True when that changed.</summary>
    private bool SyncPathCanvas(VideoSurface surface)
    {
        if (_scene is not { } scene)
            return false;
        (int width, int height) = surface.PixelSize;
        if (width <= 0 || height <= 0 || scene.CanvasWidth <= 0 || scene.CanvasHeight <= 0)
            return false;
        (double left, double top, double w, double h) = ViewerGizmo.Letterbox(width, height, scene.CanvasWidth, scene.CanvasHeight);
        PathCanvas canvas = new(left, top, w, h);
        if (canvas == _path.Canvas)
            return false;
        _path.Canvas = canvas;
        return true;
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

    private void SetControl(ScreenElementControlType type, bool on) => ScreenControls = on ? _controls | type : _controls & ~type;

    /// <summary>Use the proxy file of an asset when it has one. Turn off to look at the original files.</summary>
    public bool PreferProxy { get; set; } = true;

    public CameraViewerWindow()
    {
        Background = ThemeColors.Neutral[0];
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
        // A native window (the GPU surface) always covers Avalonia controls drawn over it, so the text lives in its own strip below
        _stage = new Grid();
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
        {
            _surface = new VideoSurface();
            _surface.StateChanged += OnSurfaceStateChanged;
            // the mouse on the picture drives the on-screen controls (the surface is a native window: it reports the mouse itself)
            _surface.OnPress = OnGizmoPress;
            _surface.OnMove = OnGizmoMove;
            _surface.OnRelease = OnGizmoRelease;
            _surface.OnCaptureLost = OnGizmoCaptureLost;
            _surface.OnLeave = OnGizmoLeave;
            _surface.OnButton = OnSurfaceButtonModal; // right click: cancels a G / S / R, else Copy Frame / Export; middle button: pan
            _surface.OnWheel = OnSurfaceWheel;     // the wheel zooms the picture under the mouse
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

        if (_surface == null)
            _message.Text = "The viewer needs Windows (GPU video decoding on Direct3D 11).";

        // One independent toggle per control type: Move and Resize can be on alone or together
        _moveToggle = new ViewerToggle("Move", "On-screen control: drag the picture to change its Position") { IsChecked = (_controls & ScreenElementControlType.Move) != 0 };
        _resizeToggle = new ViewerToggle("Resize", "On-screen control: drag a handle to change its Scale (a 3D object gets a 3D box: corners scale all three axes, face centres one axis, or all three while Uniform Scale is on; Shift ignores Uniform Scale). Cannot be on together with Corner Pin") { IsChecked = (_controls & ScreenElementControlType.Resize) != 0 };
        _rotateToggle = new ViewerToggle("Rotate", "On-screen control: drag the round handle above the box to change its Rotation") { IsChecked = (_controls & ScreenElementControlType.Rotate) != 0 };
        _cornerPinToggle = new ViewerToggle("Corner Pin", "Corner pin: drag any corner handle to move just that corner (changes the Pin points of the Transform effect, relative to the element's box; a 3D object has 8 corners). Hold Alt while dragging for fine, slow movement; hold Ctrl to snap the corner to the height (or column) of another corner. Works on one element at a time. Cannot be on together with Resize") { IsChecked = (_controls & ScreenElementControlType.CornerPin) != 0 };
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
        var toggles = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        // (the Move / Resize / ... toggles are the toolbar in the top left corner of the picture, see ViewerHud)

        var strip = new DockPanel { Margin = new Thickness(0, 4, 0, 4), LastChildFill = true };
        DockPanel.SetDock(toggles, Dock.Left);
        strip.Children.Add(toggles);
        // The bar under the picture is gone: its facts are the performance overlay now (Settings > Viewer, drawn by the renderer).
        // Only a message (the viewer could not start, a layer could not be decoded) still needs room, so the strip shows only while there is one.
        // (_fpsText is not on screen any more: it only holds the fps for the overlay.)
        strip.Children.Add(_message);
        strip.IsVisible = !string.IsNullOrEmpty(_message.Text);
        _message.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBlock.TextProperty)
                strip.IsVisible = !string.IsNullOrEmpty(_message.Text);
        };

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
        Current = this;
        SparkyContext.FocusedPanelChanged += OnFocusedPanelChanged;
        SparkyEdit.DepthPanel.DepthView.Changed += OnDepthViewChanged;
        SparkyEdit.SlowMoPanel.SlowMoCache.Changed += OnSlowMoCacheChanged;
        ThemeColors.Changed += OnThemeChanged;
        TrackingSession.Instance.PickingChanged += OnTrackPickingChanged;
        TrackingSession.Instance.Changed += OnTrackSessionChanged;
        RotoSession.Instance.Changed += OnRotoSessionChanged;
        PanelShortcuts.Register(_shortcuts);
        if ((OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) && _surface != null)
        {
            _worker = new PreviewWorker(_surface, OnPictureShown, OperatingSystem.IsLinux() ? PumpScrub : null);
            ImageTextureService.Instance.ImageReady += OnImageReady;   // a still image finished loading in the background: draw again
            TextRasterizer.LayoutReady += OnTextLayoutReady;           // a text look finished building in the background: draw again
            ContentMotionCache.Instance.Changed += OnMotionMeasured;   // Auto Motion Blur: the movement of a frame was measured in the background: draw again with the blur
            DiligentRenderer.PipelinesReady += OnPipelinesReady;       // an effect pipeline finished compiling in the background: the frame was drawn without it, draw again
        }
        _hasSignature = false;
        _showingNothing = false;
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
        else
            SparkyEdit.AssetPanel.TextEditSession.End(); // the keyboard went to another panel: the typing on the picture is over
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        PanelShortcuts.Unregister(_shortcuts);
        _shortcuts.SetHovered(false);
        SparkyContext.FocusedPanelChanged -= OnFocusedPanelChanged;
        ThemeColors.Changed -= OnThemeChanged;
        TrackingSession.Instance.PickingChanged -= OnTrackPickingChanged;
        TrackingSession.Instance.Changed -= OnTrackSessionChanged;
        RotoSession.Instance.Changed -= OnRotoSessionChanged;
        SparkyEdit.AssetPanel.TextEditSession.End();
        _frameLoop = false;
        StopViewerPump();
        SparkyEdit.Features.LiveGpuMonitor.SetActive(false);
        _topLevel = null;
        _timer.Stop();
        AbortDrag();
        _gizmo = null;
        _gizmos = [];
        _scene = null;
        _pointer = null;
        _showingNothing = false;
        _engine?.Dispose();
        _engine = null;
        SparkyEdit.DepthPanel.DepthView.Changed -= OnDepthViewChanged;
        SparkyEdit.SlowMoPanel.SlowMoCache.Changed -= OnSlowMoCacheChanged;
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
            ImageTextureService.Instance.ImageReady -= OnImageReady;
        TextRasterizer.LayoutReady -= OnTextLayoutReady;
        ContentMotionCache.Instance.Changed -= OnMotionMeasured;
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
            DiligentRenderer.PipelinesReady -= OnPipelinesReady;
        _worker?.Dispose();
        _worker = null;
        if (ReferenceEquals(Current, this))
            Current = null;
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>
    /// A still image finished loading (worker thread). The picture signature has not changed, so the next tick would skip the request: forget it
    /// so the picture is asked for again. Unlike <see cref="Refresh"/> this does not retry failed VIDEO files.
    /// </summary>
    private void OnImageReady(string path) => _hasSignature = false;

    /// <summary>The depth view was switched on / off, or the depth behind it changed (any thread): forget the signature so the frame is asked for again.</summary>
    private void OnDepthViewChanged() => _hasSignature = false;

    private void OnSlowMoCacheChanged() => _hasSignature = false;

    /// <summary>A text look finished building on the glyph thread: the picture signature has not changed, so forget it and the next tick draws the frame again with the finished look.</summary>
    private void OnTextLayoutReady() => _hasSignature = false;

    /// <summary>Auto Motion Blur: the footage's movement of a frame somebody asked for was measured (worker thread). The frame was drawn without its blur: forget the signature so the next tick draws it again.</summary>
    private void OnMotionMeasured() => _hasSignature = false;

    /// <summary>An effect pipeline finished compiling on a worker thread (raised from the render thread): the frame shown was drawn without that effect, so forget the signature and the next tick draws it again.</summary>
    private void OnPipelinesReady() => _hasSignature = false;

    /// <summary>Forces a new decode on the next tick, retrying files that failed before (e.g. after the proxy files were rebuilt).</summary>
    public void Refresh()
    {
        _retryFailed = true;
        _hasSignature = false;
        _showingNothing = false;
    }

    private void Tick()
    {
        if (DragDiag.Active)
        {
            long dragT0 = Stopwatch.GetTimestamp();
            try
            {
                using (SelectLog.Time("Tick (whole)"))
                    TickCore();
            }
            finally
            {
                DragDiag.TickDone(dragT0, Stopwatch.GetTimestamp());
            }
            return;
        }
        TickCore();
    }

    private void TickCore()
    {
        using var _ = SparkyEdit.Dev.Perf.PerfRecorder.Span("Viewer.TickCore");
        UpdateFps(false);
        if ((OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) && SparkyEdit.Features.ExportJob.IsRunning)
            return; // an export is drawing through the surface: the viewer waits
        using (SelectLog.Time("Tick: PumpFrame"))
            PlaybackManager.Instance.PumpFrame(); // advance the playhead in step with the display, not with the uneven playback timer
        PreviewWorker? worker = _worker;
        if (worker == null)
            return;

        // Wait until Direct3D is up (or has failed: the message strip says why and nothing can be drawn)
        if (_surface?.State != SurfaceState.Ready)
            return;

        using (SelectLog.Time("Tick: UpdateHud"))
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
        Volatile.Write(ref _scrubState, context.ActiveState);
        Volatile.Write(ref _scrubAskedFrame, frame);

        // Hear the audio at the playhead while scrubbing / stepping (a short burst per move; playback has its own clock)
        using (SelectLog.Time("Tick: ScrubAudio"))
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
        ResolveResult resolved;
        using (SelectLog.Time("Tick: ClipResolver.Resolve"))
            resolved = ClipResolver.Resolve(timeline, frame);
        int canvasWidth = timeline.Width, canvasHeight = timeline.Height; // the project's resolution
        // A field of the Effect Controls panel is being dragged: show its value live (nothing is written to the clips until release)
        EffectScrubSession? scrub = SessionManager.Instance.Current as EffectScrubSession;
        RenderScene scene;
        using (SelectLog.Time("Tick: SceneBuilder.Build"))
            scene = SceneBuilder.Build(resolved, frame, canvasWidth, canvasHeight, scrub);

        // On-screen controls follow the scene (so they also follow a move that is being dragged and has not been written to the clip yet)
        bool gizmoChanged;
        using (SelectLog.Time("Tick: UpdateGizmo"))
            gizmoChanged = UpdateGizmo(scene, scrub);

        using SelectLog.Scope hashScope = SelectLog.Time("Tick: signature + request (rest of the tick)");
        HashCode hash = new();
        hash.Add(timeline);
        hash.Add(canvasWidth); // a new resolution redraws the picture even while paused
        hash.Add(canvasHeight);
        hash.Add(frame);
        hash.Add(resolved.Unsupported.Count);
        hash.Add(PathPose.LiveVersion); // a path point being dragged moves the picture before anything is written
        hash.Add(PreferProxy);
        resolved.HashLightsInto(ref hash); // a light clip appearing / moving changes the lighting
        foreach (SceneLight light in scene.Environment.Lights)
            hash.Add(light); // ... and so does one that is being dragged in the Effect Controls (the scrubbed value is already in the scene)
        hash.Add(scene.Environment.Camera); // the camera clip too (a keyframed or dragged Position / Rotation / Field of View is already in it)
        hash.Add(scene.Environment.Sky); // the Sky clip too (time of day, clouds, weather: dragged values are already in it)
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
        HashCode proxies = new();
        foreach (ResolvedLayer rl in resolved.Layers)
        {
            hash.Add(rl.Clip);
            hash.Add(rl.SourceSeconds);
            hash.Add(rl.Phase); // a transition added, resized or switched to another look re-plans / redraws the frame
            hash.Add(rl.Clip.Effects?.ContentHash ?? 0);
            hash.Add(SparkyEdit.PlaybackPipeline.SceneComposition.LinkResolver.SignatureOf(rl.Clip)); // a Link follows ANOTHER clip: an edit of that clip redraws this one
            hash.Add(rl.Clip.SharedTransform?.Id ?? 0);
            hash.Add((int?)rl.Clip.SharedTransform?.PivotMode ?? 0); // Median Point / Individual Origins changes how the group draws its members
            hash.Add(rl.Clip.SharedTransform?.Effects?.ContentHash ?? 0); // the group's movement is part of how this clip looks: an edit of it (Effect Controls, a drag, undo) redraws the frame
            hash.Add(rl.Clip.TemplateClipId ?? 0);
            if (ClipTemplates.Resolve(rl.Clip, frame) is { } tpl)
            {
                hash.Add(tpl.Id);
                hash.Add(tpl.Start);
                hash.Add(tpl.Duration);
                hash.Add(tpl.FxEnabled);
                hash.Add(tpl.Effects?.ContentHash ?? 0);
            }
            hash.Add(SparkyEdit.TimelinePanel.Core.TextTransitions.SignatureOf(rl.Clip)); // a text transition added, resized or switched to another preset redraws the frame
            if (rl.Parents != null)
            {
                foreach (ParentClip parent in rl.Parents)
                {
                    hash.Add(parent.Clip);
                    hash.Add(parent.Phase);
                    hash.Add(parent.Clip.Effects?.ContentHash ?? 0);
                    hash.Add(SparkyEdit.PlaybackPipeline.SceneComposition.LinkResolver.SignatureOf(parent.Clip));
                }
            }
            if (rl.Adjustments != null)
            {
                foreach (NestedAdjustment adj in rl.Adjustments)
                {
                    hash.Add(adj.Clip);
                    hash.Add(adj.Frame);
                    hash.Add(adj.Clip.Effects?.ContentHash ?? 0);
                    hash.Add(SparkyEdit.PlaybackPipeline.SceneComposition.LinkResolver.SignatureOf(adj.Clip));
                }
            }
            proxies.Add(LayerSource.ProxyPathOf(rl.Asset), StringComparer.OrdinalIgnoreCase);
            if (rl.Asset is SparkyEdit.AssetPanel.ModelAsset filtered)
            {
                hash.Add(filtered.TextureFilter); // a model's texture filtering changed: the picture has to be drawn again
            }
            if (rl.Asset is SparkyEdit.AssetPanel.ModelAsset sized)
                hash.Add(sized.SizeMultiplier);   // so did its size
            if (rl.Asset is SparkyEdit.AssetPanel.TextAsset text)
                hash.Add(text.RenderKey);         // an edited text is another picture
            if (rl.Asset is SparkyEdit.AssetPanel.ImageAsset { ParticleJson: not null } particles)
                hash.Add(particles.ParticleJson); // an edited particle emitter is another picture
            hash.Add(SparkyEdit.PlaybackPipeline.SceneComposition.SceneBuilder.PbrMaterialSignature(rl.Clip));
        }
        int proxyKey = proxies.ToHashCode();
        int signature = hash.ToHashCode();

        if (_hasSignature && signature == _lastSignature && proxyKey == _lastProxies)
        {
            using (SelectLog.Time("Tick: FlushOverlay + RedrawOverlay"))
            {
                if (FlushOverlay() || gizmoChanged)
                    _surface?.RedrawOverlay(); // the picture is the same, only the controls changed (hover, a different selection)
            }
            return;
        }

        if (_hasSignature && _lastProxies != proxyKey)
            _retryFailed = true; // a proxy was built since the last try

        _lastSignature = signature;
        _lastProxies = proxyKey;
        _hasSignature = true;
        string time = Timecode.Format(frame, timeline.FrameRate);

        // No layers is only "nothing to show" without a Sky clip: a Sky paints the backdrop and the weather by itself (a camera + sky timeline is a picture)
        if (scene.Layers.Count == 0 && scene.Environment.Sky == null)
        {
            bool overlayFlushed = FlushOverlay();
            string? message = resolved.Unsupported.Count > 0
                ? $"{resolved.Unsupported[0].Type} clips cannot be previewed yet."
                : null;
            ShowNothing(worker, message, time, overlayFlushed);
            return;
        }

        List<LayerSource> sources = new(scene.Layers.Count);
        foreach (RenderLayer rl in scene.Layers)
            sources.Add(LayerSource.From(rl.Source, PreferProxy));

        _showingNothing = false;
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
                _showingNothing = false;
                _serial++;
            }
            return false;
        }
        _showingNothing = false;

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
            string layers = info.Layers > 1 ? $"{info.Layers} layers\n" : string.Empty;
            string backend = surface.BackendName.Length > 0 ? $"\n{surface.BackendName}, zero copy" : "\nzero copy";
            _perfInfo = $"{layers}prepare {info.DecodeMs} ms\npresent {info.RenderMs:0.0} ms\nGPU {info.Decoder}{backend}";
        }
        return true;
    }

    #region Toolbar (HUD)

    private void ClickHud(ViewerHudButton button)
    {
        _hudMore = button == ViewerHudButton.More && !_hudMore; // the flyout of the hidden buttons: "more" toggles it, any other button closes it
        switch (button)
        {
            case ViewerHudButton.More: break;
            case ViewerHudButton.Move: ScreenControls ^= ScreenElementControlType.Move; break;
            case ViewerHudButton.Resize: ScreenControls ^= ScreenElementControlType.Resize; break;
            case ViewerHudButton.Rotate: ScreenControls ^= ScreenElementControlType.Rotate; break;
            case ViewerHudButton.CornerPin: ScreenControls ^= ScreenElementControlType.CornerPin; break;
            case ViewerHudButton.Pivot: ScreenControls ^= ScreenElementControlType.Pivot; break;
            case ViewerHudButton.Text: ScreenControls ^= ScreenElementControlType.Text; break;
            case ViewerHudButton.Path: PathMode = !PathMode; break;
            case ViewerHudButton.Particle: ParticleMode = !ParticleMode; break;
            case ViewerHudButton.Mask: MaskMode = !MaskMode; break;
            case ViewerHudButton.Track: TrackMode = !TrackMode; break;
            case ViewerHudButton.MaskRectangle: SetMaskShape(EffectMask.ModeRectangle); break;
            case ViewerHudButton.MaskEllipse: SetMaskShape(EffectMask.ModeEllipse); break;
            case ViewerHudButton.MaskCustom: SetMaskShape(EffectMask.ModeCustom); break;
            case ViewerHudButton.ShapePoint: SetEmitterShape(ParticleEmitterShape.Point); break;
            case ViewerHudButton.ShapeLine: SetEmitterShape(ParticleEmitterShape.Line); break;
            case ViewerHudButton.ShapeDisc: SetEmitterShape(ParticleEmitterShape.Disc); break;
            case ViewerHudButton.ShapeBox: SetEmitterShape(ParticleEmitterShape.Box); break;
            case ViewerHudButton.ShapeSphere: SetEmitterShape(ParticleEmitterShape.Sphere); break;
            case ViewerHudButton.ShapeCone: SetEmitterShape(ParticleEmitterShape.Cone); break;
            case ViewerHudButton.Group:
                EditGroup = !EditGroup;
                break;
            case ViewerHudButton.PivotElement:
                SetPivotTarget(false);
                break;
            case ViewerHudButton.PivotShared:
                SetPivotTarget(true);
                break;
            case ViewerHudButton.PivotMode:
                PivotPoint = PivotPoint == TransformPivotPoint.IndividualOrigins ? TransformPivotPoint.BoundingBoxCenter : TransformPivotPoint.IndividualOrigins;
                break;
            case ViewerHudButton.Space:
                TransformSpace = TransformSpace == TransformSpace.Global ? TransformSpace.Local : TransformSpace.Global;
                break;
            case ViewerHudButton.Snap: Snapping = !Snapping; break;
            case ViewerHudButton.SafeGuides:
                _safeGuides = !_safeGuides;
                if (_surface != null)
                    ApplyGizmo(_surface, _gizmos);
                break;
            case ViewerHudButton.Fit: ResetView(); break;
        }
        _hudKey = string.Empty; // draw the buttons again right away
    }

    /// <summary>Redraws the toolbar when what it shows changed and hands the pictures to the renderer. UI thread, every tick (a string compare when nothing changed).</summary>
    private void UpdateHud(VideoSurface surface)
    {
        float scale = surface.PixelScale > 0f ? surface.PixelScale : 1f;
        ViewerHudState state = new(_controls, _pivot == TransformPivotPoint.BoundingBoxCenter, _transformSpace == TransformSpace.Local, _snapping, _hudHover, _pathMode, _pathRound, _pathEdit, ViewerGizmo.ViewZoom != 1.0 || ViewerGizmo.ViewPanX != 0.0 || ViewerGizmo.ViewPanY != 0.0, _particleMode, _emitters.Count > 0 ? (int)_emitters[0].Look.Shape : -1, _maskMode, _masks.Count > 0 ? _masks[0].Mode : -1, _trackMode, _hudMore, (int)(surface.PixelSize.Height / scale), SparkyEdit.SceneViewerPanel.HudTheme.Opacity(_hudOver || _hudMore), Group: GroupHudState(), PivotTarget: PivotTargetHudState(), SafeGuides: _safeGuides);
        string key = state.Key + "|" + scale + "|" + ThemeColors.IsLight;
        bool changed = false;
        if (key != _hudKey)
        {
            _hudKey = key;
            ApplySurroundColor(surface);
            _hud.BuildToolbar(state, scale);
            _hud.BuildPivotSide(state, scale);
            _hud.BuildTip(state, scale);
            changed = true;
        }

        // top left corner, the tooltip to the right of the hovered button
        int gap = (int)(8 * scale);
        int origin = (int)(12 * scale);
        changed |= PlaceHud(_hud.Toolbar, origin, origin);

        // the flyout of the buttons that do not fit: right of the toolbar, level with the "more" button
        float tipLeft = origin + _hud.Toolbar.Width + gap;
        // the Pivot tool's side panel (element pivot | shared transform pivot): right of the toolbar, at its top
        if (_hud.PivotSide.Present)
        {
            changed |= PlaceHud(_hud.PivotSide, (int)tipLeft, origin);
            tipLeft += _hud.PivotSide.Width + gap;
        }
        if (_hud.More.Present && _hud.TryGetRect(ViewerHudButton.More, out _, out float moreY, out _, out _))
        {
            int moreTop = Math.Clamp((int)moreY, gap, Math.Max(gap, surface.PixelSize.Height - _hud.More.Height - gap));
            changed |= PlaceHud(_hud.More, (int)tipLeft, moreTop);
            tipLeft += _hud.More.Width + gap;
        }
        if (_hud.Tip.Present && state.Hover is { } hovered && _hud.TryGetRect(hovered, out float bx, out float by, out float bw, out float bh))
        {
            // a toolbar button: the tooltip goes right of the toolbar (and of the flyout when it is out)
            float left = tipLeft;
            int ph = surface.PixelSize.Height;
            int ty = Math.Clamp((int)(by + bh / 2f - _hud.Tip.Height / 2f), gap, Math.Max(gap, ph - _hud.Tip.Height - gap));
            changed |= PlaceHud(_hud.Tip, (int)left, ty);
        }

        // performance overlay (Settings > Viewer), top right corner
        if (SparkyEdit.Features.SettingsStore.Instance.Current.ShowViewportPerformance)
        {
            SparkyEdit.Features.LiveGpuMonitor.SetActive(true);
            string fps = _fpsText.Text ?? string.Empty;
            string gpuLine = SparkyEdit.Features.LiveGpuMonitor.Summary;
            string perfInfo = string.IsNullOrEmpty(gpuLine)
                ? _perfInfo
                : (string.IsNullOrEmpty(_perfInfo) ? gpuLine : _perfInfo + "\n" + gpuLine);
            string perfKey = fps + "\n" + perfInfo + "|" + scale + "|" + ThemeColors.IsLight;
            double nowMs = _fpsClock.Elapsed.TotalMilliseconds;
            if (perfKey != _perfKey && (!_hud.Perf.Present || nowMs - _perfBuiltMs >= 250.0))
            {
                _perfKey = perfKey;
                _perfBuiltMs = nowMs;
                _hud.BuildPerf(fps, perfInfo, scale);
                changed = true;
            }
            if (_hud.Perf.Present)
                changed |= PlaceHud(_hud.Perf, Math.Max(0, surface.PixelSize.Width - _hud.Perf.Width - origin), origin);
        }
        else
        {
            SparkyEdit.Features.LiveGpuMonitor.SetActive(false);
            if (_hud.Perf.Present)
            {
                _hud.HidePerf();
                _perfKey = string.Empty;
                changed = true;
            }
        }

        if (!changed && !_hud.Toolbar.Upload && !_hud.More.Upload && !_hud.More.Remove && !_hud.PivotSide.Upload && !_hud.PivotSide.Remove && !_hud.Tip.Upload && !_hud.Perf.Upload && !_hud.Toolbar.Remove && !_hud.Tip.Remove && !_hud.Perf.Remove)
            return;

        // What changed is copied now and handed to the render thread: the UI thread never waits for a frame that is being decoded there
        SparkyEdit.SceneViewerPanel.HudOp toolbarOp = SparkyEdit.SceneViewerPanel.HudOp.Take(_hud.Toolbar);
        SparkyEdit.SceneViewerPanel.HudOp moreOp = SparkyEdit.SceneViewerPanel.HudOp.Take(_hud.More);
        SparkyEdit.SceneViewerPanel.HudOp pivotSideOp = SparkyEdit.SceneViewerPanel.HudOp.Take(_hud.PivotSide);
        SparkyEdit.SceneViewerPanel.HudOp tipOp = SparkyEdit.SceneViewerPanel.HudOp.Take(_hud.Tip);
        SparkyEdit.SceneViewerPanel.HudOp perfOp = SparkyEdit.SceneViewerPanel.HudOp.Take(_hud.Perf);
        surface.PostToRenderer(r =>
        {
            toolbarOp.Apply(r, HudToolbarId);
            moreOp.Apply(r, HudMoreId);
            pivotSideOp.Apply(r, HudPivotSideId);
            tipOp.Apply(r, HudTipId);
            perfOp.Apply(r, HudPerfId);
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
            _emitters = _particleMode ? BuildEmitters(scene, width, height, scrub) : [];
            _masks = _maskMode ? BuildMasks(scene, width, height, scrub) : RotoActive ? BuildRotoMasks(scene, width, height, scrub) : [];
            _rotoBrushTarget = RotoBrushActive ? BuildRotoBrushTarget(scene, width, height, scrub) : null;
            _tracks = TracksWanted ? BuildTracks(scene, width, height, scrub) : [];
            if (!_particleMode && !_maskMode && !_trackMode && !RotoActive && _eyeSample == null && !KeyBrushActive && (_controls != ScreenElementControlType.None || (_modalKind != ScreenElementControlType.None && !_pathModal)) && !_pathEdit)
            {
                // Edit group mode: one box around every member of the selected group (axis aligned: the group's own turn is not the box's), with the group's pivot
                SharedTransformAsset? groupMode = GroupModeAsset;
                IReadOnlySet<int>? only = _drag?.ClipIds;
                if (only == null && SessionManager.Instance.Current is MarqueeDragSession { PreviewSelection: { } preview } marquee
                    && ReferenceEquals(marquee.Timeline, TimelineContext.Instance.ActiveTimeline))
                {
                    var previewIds = new HashSet<int>(preview.Count);
                    for (int i = 0; i < preview.Count; i++)
                        previewIds.Add(preview[i].Id);
                    only = previewIds;
                }
                else if (only == null && groupMode != null)
                {
                    only = GroupMemberIds(groupMode);
                }
                next = ViewerGizmo.FindAll(scene, width, height, only, groupMode != null ? TransformPivotPoint.IndividualOrigins : _pivot, _transformSpace, _boxMemory, scrub);
                if (groupMode != null)
                    AttachGroupPivot(next, groupMode, scene.Frame);
                // Median Point shared transforms with the Pivot tool on: show (and let the mouse drag) the anchor they turn about, in group mode or not
                if (groupMode == null)
                    AttachSharedPivot(next, scene.Frame);
            }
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
        _emitters = [];
        _masks = [];
        _tracks = [];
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
        if (_pathMode && _pathHover != null && _drag == null)
            surface.CursorShape = ViewerCursor.Move; // over a point / handle of the path
        if (_particleMode)
            surface.CursorShape = _emitterDrag is { } shaping ? ParticleEmitterTool.CursorFor(shaping.Handle) : _emitterHover is { } over ? ParticleEmitterTool.CursorFor(over.Handle) : ViewerCursor.Arrow;
        if (_maskMode || RotoActive)
            surface.CursorShape = RotoBrushActive ? ViewerCursor.Cross
                : _maskDrag is { } maskShaping ? MaskTool.CursorFor(maskShaping.Handle)
                : _maskHover is { } maskOver ? MaskTool.CursorFor(maskOver.Handle)
                : (RotoActive && RotoSession.Instance.PenMode ? ViewerCursor.Cross : ViewerCursor.Arrow);

        if (TrackHotHandle != TrackTool.HandleNone)
            surface.CursorShape = TrackTool.CursorFor(TrackHotHandle);
        else if (_trackMode)
            surface.CursorShape = ViewerCursor.Cross;

        if (_eyeSample != null || KeyBrushActive)
            surface.CursorShape = ViewerCursor.Cross; // the eyedropper (and the Chroma Key brushes) win over every tool's hover cursor (else the two fight and it flickers)

        bool marquee = _pick is { Active: true } || _pathBand is { Active: true };
        bool pathShown = false;
        if (_pathMode)
        {
            SyncPathCanvas(surface);
            pathShown = UpdatePathOverlay();
        }
        IReadOnlyList<BrushStroke> brushStrokes = RotoBrushActive && _rotoBrushTarget is { } rbt
            ? RotoSession.Instance.GetStrokes(rbt.Clip.Id, rbt.LocalFrame)
            : [];
        bool brushShown = RotoBrushActive && (_pointer != null || brushStrokes.Count > 0 || (_rotoBrushDragging && _rotoBrushUvs.Count > 0));
        bool keyBrushShown = KeyBrushActive;
        bool safeGuidesShown = false;
        double sLeft = 0, sTop = 0, sW = 0, sH = 0;
        if (_safeGuides && _scene is { CanvasWidth: > 0, CanvasHeight: > 0 } safeScene)
        {
            (int sw, int sh) = surface.PixelSize;
            if (sw > 0 && sh > 0)
            {
                (sLeft, sTop, sW, sH) = ViewerGizmo.Letterbox(sw, sh, safeScene.CanvasWidth, safeScene.CanvasHeight);
                safeGuidesShown = true;
            }
        }
        bool has = next.Count > 0 || marquee || _guides.Count > 0 || pathShown || _emitters.Count > 0 || _masks.Count > 0 || _tracks.Count > 0 || brushShown || keyBrushShown || safeGuidesShown;
        HashCode fp = new();
        fp.Add(safeGuidesShown);
        if (safeGuidesShown)
        {
            fp.Add((int)Math.Round(sLeft));
            fp.Add((int)Math.Round(sTop));
            fp.Add((int)Math.Round(sW));
            fp.Add((int)Math.Round(sH));
            fp.Add((int)MathF.Round(surface.PixelScale * 100f));
        }
        foreach (ViewerGizmo g in next)
        {
            bool isActive = ReferenceEquals(g, active);
            bool hot = isActive && hit == ScreenElementControlType.Move && handle == -1; // only the picture itself gets the soft fill, not an axis arrow
            fp.Add(g.Fingerprint(hot, _controls, isActive ? (hit == ScreenElementControlType.CornerPin ? handle + 1000 : handle) : -1, isActive ? PivotSnapDots() : ViewerGizmo.NoSnapDots));
        }
        fp.Add(ParticleEmitterTool.Fingerprint(_emitters, _emitterHover, surface.PixelScale));
        fp.Add(MaskTool.Fingerprint(_masks, _maskHover, surface.PixelScale));
        fp.Add(TrackTool.Fingerprint(_tracks, TrackingSession.Instance, surface.PixelScale, TrackHotHandle, TrackBand));
        fp.Add(RotoBrushActive);
        if (RotoBrushActive)
        {
            fp.Add(_pointer is { } p ? HashCode.Combine((int)MathF.Round(p.X), (int)MathF.Round(p.Y)) : 0);
            fp.Add((int)MathF.Round(RotoSession.Instance.BrushSizePx));
            fp.Add(RotoSession.Instance.BrushAdd);
            fp.Add(RotoSession.Instance.BrushEraser);
            fp.Add(HoverBrushForeground());
            fp.Add(brushStrokes.Count);
            fp.Add(_rotoBrushDragging ? _rotoBrushUvs.Count : 0);
            fp.Add(_rotoBrushFg);
        }
        fp.Add(keyBrushShown);
        if (keyBrushShown)
        {
            fp.Add(KeyBrushFingerprint(CurrentEyedropperFrame()));
            fp.Add(_pointer is { } kp ? HashCode.Combine((int)MathF.Round(kp.X), (int)MathF.Round(kp.Y)) : 0);
        }
        foreach (SnapGuide guide in _guides)
        {
            fp.Add(guide.Vertical);
            fp.Add((int)MathF.Round(guide.Position * 4f));
        }
        int fingerprint = HashCode.Combine(fp.ToHashCode(), marquee ? (_pick is { Active: true } ? PickFingerprint(_pick) : HashCode.Combine((int)MathF.Round(_pathBand!.Start.X), (int)MathF.Round(_pathBand.Start.Y), (int)MathF.Round(_pathBand.Current.X), (int)MathF.Round(_pathBand.Current.Y))) : 0, pathShown ? HashCode.Combine(_path.Version, _path.Canvas) : 0);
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
        if (safeGuidesShown)
            ViewerGizmo.AppendSafeGuides(_overlayQuads, (float)sLeft, (float)sTop, (float)sW, (float)sH, surface.PixelScale);
        foreach (ViewerGizmo g in next)
        {
            bool isActive = ReferenceEquals(g, active);
            bool hot = isActive && hit == ScreenElementControlType.Move && handle == -1;
            g.AppendQuads(_overlayQuads, hot, surface.PixelScale, _controls, isActive ? handle : -1, isActive ? hit : ScreenElementControlType.None, isActive ? PivotSnapDots() : ViewerGizmo.NoSnapDots);
        }
        ViewerGizmo.AppendGuides(_overlayQuads, _guides, surface.PixelScale);
        ParticleEmitterTool.AppendQuads(_overlayQuads, _emitters, _emitterHover, surface.PixelScale);
        MaskTool.AppendQuads(_overlayQuads, _masks, _maskHover, surface.PixelScale, drawHandles: !RotoBrushActive);
        if (RotoBrushActive)
        {
            MaskTool.AppendBrushOverlay(
                _overlayQuads,
                _rotoBrushTarget,
                brushStrokes,
                _rotoBrushDragging ? _rotoBrushUvs : null,
                _rotoBrushFg,
                _pointer is { } ptr ? new Vector2(ptr.X, ptr.Y) : null,
                RotoSession.Instance.BrushSizePx * surface.PixelScale * 0.5f,
                _rotoBrushDragging ? _rotoBrushFg : HoverBrushForeground(),
                surface.PixelScale,
                _rotoBrushDragging ? _rotoBrushEraser : RotoSession.Instance.BrushEraser);
        }
        if (keyBrushShown)
            AppendKeyBrushOverlay(_overlayQuads, surface.PixelScale);
        TrackTool.AppendQuads(_overlayQuads, _tracks, TrackingSession.Instance, surface.PixelScale, TrackHotHandle, TrackBand);
        if (pathShown)
        {
            // The renderer keeps only the first 256 quads: the path gets what the controls left (and keeps room for a selection band)
            _path.AppendQuads(_overlayQuads, surface.PixelScale, PathOverlay.NativeQuadLimit - _overlayQuads.Count - (marquee ? 40 : 0));
        }
        if (_pick is { Active: true } band)
        {
            foreach (GizmoMember inBand in band.Hits)
                ViewerGizmo.AppendBoxOutline(_overlayQuads, inBand, surface.PixelScale, true); // what the band would select
            ViewerGizmo.AppendMarquee(_overlayQuads, new Vector2(band.Start.X, band.Start.Y), band.Current, surface.PixelScale);
        }
        if (_pathBand is { Active: true } drawnBand)
            ViewerGizmo.AppendMarquee(_overlayQuads, drawnBand.Start, drawnBand.Current, surface.PixelScale);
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

    private int _typingClipId = -1;   // the clip whose text is being typed (several clips can share one text asset)
    private long _lastTextPressTicks;
    private GizmoMember? _textSelectBox;   // while the mouse is down on the text being typed: its box (the drag selects letters instead of moving the picture)
    private int _lastTextPressClipId = -1;
    private long _lastWordSelectTicks;     // when a double click last selected a word: a third press right after it selects the line
    private (float X, float Y) _lastWordSelectAt;
    private (float X, float Y) _lastTextPressAt;

    /// <summary>A second press on the same text within 450 ms (and a few pixels): opens the text editor on it.</summary>
    private bool IsTextDoublePress(GizmoMember? top, SurfacePointer pointer)
    {
        if (top?.Clip.Asset is not SparkyEdit.AssetPanel.TextAsset)
        {
            _lastTextPressClipId = -1;
            return false;
        }

        long now = Environment.TickCount64;
        bool again = _lastTextPressClipId == top.Clip.Id
            && now - _lastTextPressTicks <= 450
            && Math.Abs(pointer.X - _lastTextPressAt.X) <= 6 && Math.Abs(pointer.Y - _lastTextPressAt.Y) <= 6;

        _lastTextPressClipId = again ? -1 : top.Clip.Id;
        _lastTextPressTicks = now;
        _lastTextPressAt = (pointer.X, pointer.Y);
        return again;
    }

    /// <summary>The character of the text under the mouse (its picture is mapped onto the box of the layer): -1 when it cannot be told.</summary>
    private static int TextIndexAt(GizmoMember box, SurfacePointer pointer)
    {
        if (box.Clip.Asset is not SparkyEdit.AssetPanel.TextAsset asset)
            return -1;

        // The picture is the text AS STYLED at the playhead (its Text effect is keyframable), so the letters are found in that one
        TimelineContext context = TimelineContext.Instance;
        int playhead = context.ActiveState is { IsScrubbing: true } scrubbing ? scrubbing.PlayheadFramePreview : context.ActiveTimeline?.PlayheadPosition ?? box.Clip.Start;
        SparkyEdit.AssetPanel.TextAsset text = SparkyEdit.AssetPanel.TextStyling.Resolve(asset, box.Clip, playhead - box.Clip.Start);

        // The mouse in the box's own axes: u along the top edge, v down the left edge (0..1 over the picture)
        double ax = box.TopRight.X - box.TopLeft.X, ay = box.TopRight.Y - box.TopLeft.Y;
        double bx = box.BottomLeft.X - box.TopLeft.X, by = box.BottomLeft.Y - box.TopLeft.Y;
        double det = (ax * by) - (ay * bx);
        if (Math.Abs(det) < 1e-6)
            return -1;

        double dx = pointer.X - box.TopLeft.X, dy = pointer.Y - box.TopLeft.Y;
        double u = ((dx * by) - (dy * bx)) / det;
        double v = ((ax * dy) - (ay * dx)) / det;

        (int w, int h) = TextRasterizer.SizeOf(text);
        if (w <= 0 || h <= 0)
            return -1;
        return TextRasterizer.IndexAt(text, u * w * TextRasterizer.Supersample, v * h * TextRasterizer.Supersample);
    }

    private bool OnGizmoPress(SurfacePointer pointer)
    {
        _pointer = (pointer.X, pointer.Y);
        _shortcuts.SetHovered(true);
        if (_eyeSample != null)
            return EyedropperPress(pointer); // the colour eyedropper owns the click: nothing is selected or dragged
        if (KeyBrushActive)
            return KeyBrushPress(pointer);   // so do the Chroma Key brushes
        if (_modalKind != ScreenElementControlType.None)
        {
            EndModal(true, pointer); // G / S / R: the left click confirms (the surface gets the mouse back; this click selects nothing)
            return false;
        }

        if (_surface is not { State: SurfaceState.Ready } surface)
            return false; // (with every control switched off a click still selects: there are just no handles to hit)

        // The toolbar swallows the click
        if (_hud.HitToolbar(pointer.X, pointer.Y, out ViewerHudButton? clicked))
        {
            if (clicked is { } button)
                ClickHud(button);
            return false;
        }
        if (_hudMore)
        {
            _hudMore = false; // a click on the picture closes the flyout (and goes on)
            _hudKey = string.Empty;
        }
        if (_drag != null || _pick != null || SessionManager.Instance.IsActive)
            return false; // never cancel somebody else's drag by starting ours
        if (PlaybackManager.Instance.IsPlaying)
        {
            if (!_pathMode)
                return false;
            // Motion Path tool: a click on the picture while the project plays stops playback ON THIS FRAME and the controls appear at once,
            // so the press goes on like any other press: place the picture (that keys the pose here), then play on
            PlaybackManager.Instance.StopPlayback();
            Tick();
        }

        // Smart Brush rotoscoping: paint directly over the subject (green = foreground, Alt or '-' = background)
        if (RotoBrushActive
            && _rotoBrushTarget is { } brushTarget
            && brushTarget.Clip.Track is { IsLocked: false }
            && brushTarget.Uv(pointer.X, pointer.Y) is { } brushUv)
        {
            _rotoBrushDragging = true;
            _rotoBrushEraser = RotoSession.Instance.BrushEraser;
            _rotoBrushFg = BrushIsForeground(pointer.Ctrl, pointer.Alt); // Ctrl flips the brush, Alt = background
            _rotoBrushUvs.Clear();
            _rotoBrushUvs.Add(brushUv);
            _overlayFingerprint = 0;
            PumpDrag();
            return true;
        }

        // Mask / Rotoscoping tool: a handle (or the inside) of a mask under the mouse is grabbed; Alt+click (or Pen mode) adds a point to a Custom mask.
        // Ctrl may be down when a handle is grabbed (it is a modifier of the drag: size around the middle), but Ctrl+click on the inside of a mask still selects like usual.
        if (_maskMode || RotoActive)
        {
            if (!(pointer.Alt || (RotoActive && RotoSession.Instance.PenMode))
                && MaskTool.HitTest(_masks, pointer.X, pointer.Y, surface.PixelScale) is { } maskHit
                && (!pointer.Ctrl || maskHit.Handle != MaskTool.BodyHandle)
                && maskHit.Target.Clip.Track is { IsLocked: false }
                && maskHit.Target.Uv(pointer.X, pointer.Y) is { } maskStart)
            {
                if (RotoActive && maskHit.Handle >= MaskTool.PointHandleBase)
                    RotoSession.Instance.SelectedPointIndex = maskHit.Handle - MaskTool.PointHandleBase;
                _maskDrag = new MaskDrag(maskHit.Target, maskHit.Handle, maskStart, pointer.X, pointer.Y);
                _maskHover = (maskHit.Target.Clip.Id, maskHit.Handle);
                _overlayFingerprint = 0;
                PumpDrag();
                return true; // keep the mouse: moving it shapes the mask
            }
            if (!pointer.Ctrl && (pointer.Alt || (RotoActive && RotoSession.Instance.PenMode)) && AddMaskPoint(pointer))
                return true;
        }

        // Track tool: a click on the picture of a selected video clip picks the point to follow (the mouse stays held: slide it into place); a click elsewhere selects like usual
        if (_trackMode && !pointer.Ctrl && TryPickTrackPoint(pointer))
            return true;

        // A picked point is on screen: its patch box can be dragged (move) and its grips resize it, without any tool being on
        if (!_trackMode && !_maskMode && !_particleMode && !_pathMode && !pointer.Ctrl && TryGrabTrackHandle(pointer))
            return true;

        // Particle tool: a handle (or the body) of an emitter under the mouse is grabbed; a click elsewhere picks pictures like usual
        if (_particleMode && !pointer.Ctrl
            && ParticleEmitterTool.HitTest(_emitters, pointer.X, pointer.Y, surface.PixelScale) is { } emitterHit
            && emitterHit.Target.Clip.Track is { IsLocked: false }
            && emitterHit.Target.Picture(pointer.X, pointer.Y) is { } emitterStart)
        {
            _emitterDrag = new EmitterDrag(emitterHit.Target, emitterHit.Handle, emitterStart, pointer.X, pointer.Y);
            _emitterHover = (emitterHit.Target.Clip.Id, emitterHit.Handle);
            _overlayFingerprint = 0;
            PumpDrag();
            return true; // keep the mouse: moving it shapes the emitter
        }

        // Motion Path tool: a point of a path under the mouse is grabbed and SELECTED (its two bezier handles show up; drag a grip to bend the curve next to it),
        // and so is a handle of the selected point. In the edit mode (E) every point can be grabbed; otherwise the point at the playhead is left to the picture on it.
        if (_pathMode)
        {
            SyncPathCanvas(surface);
            if (_path.HitTest(new Vector2(pointer.X, pointer.Y), surface.PixelScale) is { } grab)
            {
                if (grab.Kind == PathGrabKind.Knot)
                {
                    PathSelection point = new(grab.Clip.Id, grab.KeyFrame);
                    if (pointer.Ctrl)
                    {
                        if (!_pathSelected.Remove(point))
                            _pathSelected.Add(point);
                    }
                    else if (pointer.Shift)
                    {
                        _pathSelected.Add(point);
                    }
                    else if (!_pathSelected.Contains(point))
                    {
                        _pathSelected.Clear();
                        _pathSelected.Add(point);
                    }
                }
                _pathGrab = grab;
                _pathGroupStart = grab.Kind == PathGrabKind.Knot ? _path.KnotsOf(_pathSelected) : [];
                _pathPreview = null;
                PathPose.SetLive(null);
                _pathGrabMoved = false;
                _pathGrabReset = pointer.Alt && grab.Kind != PathGrabKind.Knot;
                _pathHover = new PathHover(grab.Clip.Id, grab.KeyFrame, grab.Kind);
                _pathGrabAt = (pointer.X, pointer.Y);
                _overlayFingerprint = 0;
                _hasSignature = false;
                PumpDrag(); // the handles show at once, before the mouse moves
                return true; // keep the mouse: moving it drags the point
            }
            if (_pathEdit)
            {
                // A miss in the edit mode: a click drops the selected points, a drag draws a marquee over the points. It must not pick another picture or drop the
                // selection of the clips (E: back to placing)
                _pathBand = new PathBand
                {
                    Start = new Vector2(pointer.X, pointer.Y),
                    Current = new Vector2(pointer.X, pointer.Y),
                    Initial = [.. _pathSelected],
                    Shift = pointer.Shift,
                    Ctrl = pointer.Ctrl,
                };
                return true; // keep the mouse until the button is released
            }
        }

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

        // A click on anything but the text being typed ends the typing
        if (SparkyEdit.AssetPanel.TextEditSession.IsActive && (!ReferenceEquals(top?.Clip.Asset, SparkyEdit.AssetPanel.TextEditSession.Asset) || top?.Clip.Id != _typingClipId))
            SparkyEdit.AssetPanel.TextEditSession.End();

        // While a text is being typed, the mouse works INSIDE it: a press puts the caret, a drag selects letters, a double click selects a word (the picture is not moved meanwhile)
        if (top != null && top.Clip.Asset is SparkyEdit.AssetPanel.TextAsset typing && ReferenceEquals(typing, SparkyEdit.AssetPanel.TextEditSession.Asset) && top.Clip.Id == _typingClipId)
        {
            int at = TextIndexAt(top, pointer);
            if (at >= 0)
            {
                long pressTicks = Environment.TickCount64;
                if (_lastWordSelectTicks != 0 && pressTicks - _lastWordSelectTicks <= 450
                    && Math.Abs(pointer.X - _lastWordSelectAt.X) <= 6 && Math.Abs(pointer.Y - _lastWordSelectAt.Y) <= 6)
                {
                    _lastWordSelectTicks = 0;
                    _lastTextPressClipId = -1;
                    SparkyEdit.AssetPanel.TextEditSession.SelectLine(at); // triple click
                    return false;
                }
                if (IsTextDoublePress(top, pointer))
                {
                    SparkyEdit.AssetPanel.TextEditSession.SelectWord(at);
                    _lastWordSelectTicks = pressTicks;
                    _lastWordSelectAt = (pointer.X, pointer.Y);
                    return false;
                }
                SparkyEdit.AssetPanel.TextEditSession.Place(at, pointer.Shift);
                _textSelectBox = top;
                return true; // keep the mouse: moving it selects
            }
        }

        // Text mode: a click on a text starts typing on the picture (the text belongs to the asset, so every clip that plays it changes; the font, size and colours are in the Effect Controls panel).
        // Outside Text mode texts are never edited here.
        if ((_controls & ScreenElementControlType.Text) != 0 && !pointer.Ctrl && top?.Clip.Asset is SparkyEdit.AssetPanel.TextAsset shared)
        {
            // A duplicated text shares its asset with the original: this clip gets its own copy first, so typing changes only it
            SparkyEdit.AssetPanel.TextAsset editable = shared;
            try
            {
                if (TimelineEditor.Clips.MakeTextUnique(top.Clip) && top.Clip.Asset is SparkyEdit.AssetPanel.TextAsset copy)
                {
                    editable = copy;
                    _hasSignature = false; // draw the picture again with the copy
                }
            }
            catch (Exception ex)
            {
                SparkyEdit.TimelinePanel.Features.CommandFailure.Report("Could not make the text unique", ex);
            }
            SparkyEdit.AssetPanel.TextEditSession.Begin(editable, TopLevel.GetTopLevel(this));
            _typingClipId = top.Clip.Id;
            int at = TextIndexAt(top, pointer);
            if (at >= 0)
            {
                IsTextDoublePress(top, pointer); // remembers this press: a second one on the same text selects a word
                SparkyEdit.AssetPanel.TextEditSession.Place(at, false);
                _textSelectBox = top;
                return true; // keep the mouse: moving it selects
            }
            return false;
        }
        if (top == null)
            _lastTextPressClipId = -1;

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
        PickState click = new()
        {
            Start = pointer,
            Boxes = boxes,
            Initial = initial,
            HitClip = top?.Clip,
            Current = new Vector2(pointer.X, pointer.Y),
        };
        if (_pathMode && top == null)
        {
            // Motion Path tool: a drag that starts on empty space is a marquee over the POINTS of the paths (a click is still the normal click)
            _pathBand = new PathBand
            {
                Start = new Vector2(pointer.X, pointer.Y),
                Current = new Vector2(pointer.X, pointer.Y),
                Initial = [.. _pathSelected],
                Shift = pointer.Shift,
                Ctrl = pointer.Ctrl,
                Click = click,
            };
            return true;
        }
        _pick = click;
        return true; // take the mouse until the button is released
    }

    /// <param name="aboutPivot">Resize only (the S key): the element scales around its pivot / the middle of its box and the size follows the mouse's distance from it, instead of the opposite handle staying put.</param>
    private bool BeginDrag(ViewerGizmo gizmo, ScreenElementControlType type, int handle, SurfacePointer pointer, bool aboutPivot = false)
    {
        bool started = BeginDragCore(gizmo, type, handle, pointer, aboutPivot);
        if (started)
            DragDiag.Begin($"{type} on {gizmo.Members.Count} clip(s), handle {handle}"); // hitch diagnostics: pulse + Select scopes until the release
        return started;
    }

    private bool BeginDragCore(ViewerGizmo gizmo, ScreenElementControlType type, int handle, SurfacePointer pointer, bool aboutPivot = false)
    {
        // Edit group mode: the controls of a shared transform's members move the GROUP. Also the Pivot tool on a Median Point group: its one anchor is the group's.
        SharedTransformAsset? groupShared = GroupModeAsset;
        if (groupShared == null && _pivotShared && type == ScreenElementControlType.Pivot && GroupOf(gizmo) is { PivotMode: SparkyEdit.AssetPanel.SharedPivotMode.Median } medianGroup)
            groupShared = medianGroup;
        if (groupShared != null && ReferenceEquals(GroupOf(gizmo), groupShared))
            return BeginGroupDrag(gizmo, groupShared, type, handle, pointer);

        EffectRef transform = EffectRegistry.Transform.Ref;
        string key = type switch
        {
            ScreenElementControlType.Resize => "scale",
            ScreenElementControlType.Rotate => "rotation",
            ScreenElementControlType.CornerPin => CornerPin.KeysFor(gizmo.Clip.Type)[Math.Clamp(handle, 0, gizmo.PinCount - 1)], // one Pin point per corner handle
            ScreenElementControlType.Pivot => "anchor",
            _ => "position",
        };

        // Every selected clip is edited together, each from its OWN start value (so a group moves / scales / turns relative to where each clip is).
        // The Pivot is the exception: with several clips selected each one has its own pivot marker, and the one under the mouse moves ALONE.
        GizmoMember primaryMember = gizmo.Members[0];
        IReadOnlyList<GizmoMember> editMembers = gizmo.Members;
        if (type == ScreenElementControlType.Pivot && gizmo.IsGroup)
        {
            float nearest = float.MaxValue;
            foreach (GizmoMember m in gizmo.Members)
            {
                if (m.Info?.Pivot is { } at && Vector2.DistanceSquared(at, new Vector2(pointer.X, pointer.Y)) < nearest)
                {
                    nearest = Vector2.DistanceSquared(at, new Vector2(pointer.X, pointer.Y));
                    primaryMember = m;
                }
            }
            editMembers = [primaryMember];
        }
        List<Clip> clips = [];
        Dictionary<int, ParamValue> starts = [];
        foreach (GizmoMember m in editMembers)
        {
            clips.Add(m.Clip);
            starts[m.Clip.Id] = ClipEffects.Get(m.Clip.Effects, transform, key, m.LocalFrame);
        }
        ParamValue start = starts[primaryMember.Clip.Id];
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
            GizmoMember member = primaryMember;
            // Only the pivot that was grabbed moves (see above). A member of a shared transform is drawn with the group's turn / scale on top of its own,
            // so the mouse's move on screen has to be taken back through the group's linear part to get the move in the element's own space.
            int sceneFrame = _scene?.Frame ?? Commands.PlayheadFrame;
            List<PivotMemberStart> pivotMembers = [];
            foreach (GizmoMember m in editMembers)
            {
                if (m.Info is not { Pivot: { } memberScreen } memberInfo)
                    continue;
                Matrix4x4 groupInverse = Matrix4x4.Identity;
                if (SharedTransformMatrix.At(m.Clip, sceneFrame, memberInfo.CanvasW, memberInfo.CanvasH, memberInfo.Flat) is { } groupMatrix)
                {
                    Matrix4x4 linear = groupMatrix;
                    linear.M41 = linear.M42 = linear.M43 = 0f;
                    if (!Matrix4x4.Invert(linear, out groupInverse))
                        groupInverse = Matrix4x4.Identity;
                }
                pivotMembers.Add(new PivotMemberStart(m, memberScreen, starts[m.Clip.Id],
                    ClipEffects.Get(m.Clip.Effects, transform, "position", m.LocalFrame),
                    ClipEffects.Get(m.Clip.Effects, transform, "scale", m.LocalFrame),
                    ClipEffects.Get(m.Clip.Effects, transform, "rotation", m.LocalFrame),
                    groupInverse));
            }
            if (member.Info is not { Pivot: { } pivotScreen } || pivotMembers.Count == 0)
            {
                Commands.EndScrub(false);
                return false;
            }
            _drag = new GizmoDrag
            {
                PrimaryId = member.Clip.Id,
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
                PivotMembers = pivotMembers,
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
                PinLastMouse = new Vector2(pointer.X, pointer.Y),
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
            // The other pin points, for Ctrl: the dragged corner snaps to their height (row) and their column
            Vector2[]? others = null;
            IReadOnlyList<string> pinKeys = CornerPin.KeysFor(gizmo.Clip.Type);
            if (pinKeys.Count == 4)
            {
                int pinned = Math.Clamp(handle, 0, 3);
                others = new Vector2[3];
                int o = 0;
                for (int i = 0; i < 4; i++)
                {
                    if (i == pinned)
                        continue;
                    ParamValue pv = ClipEffects.Get(member.Clip.Effects, transform, pinKeys[i], member.LocalFrame);
                    others[o++] = new Vector2((float)pv.X, (float)pv.Y);
                }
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
                PinLastUnits = startUnits,
                PinOthers = others,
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
            Vector3 opposite = aboutPivot ? Vector3.Zero : -local; // S key: the centre of the box stays where it is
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
            && gizmo.Members[0].Info != null && BeginPlaneResize(gizmo, gizmo.Members[0], handle, pointer, ids, starts, start, transform, aboutPivot) is { } planeDrag)
        {
            // A flat picture in the 3D scene (3D image / video): it has 4 corners but lives in 3D (rotation X / Y, Z, perspective), so the resize is worked out ON ITS PLANE
            _drag = planeDrag;
            return true;
        }

        if (type == ScreenElementControlType.Resize)
        {
            // The handle opposite to the dragged one stays put. Sizes are measured along the box's own sides (they turn with a rotated clip / box).
            // S key: the pivot (one element: its Anchor Point, a group: the middle of the box) stays and the mouse itself is the "handle" (the factor is 1 where the mouse is now)
            Vector2 anchor = aboutPivot ? (gizmo.IsGroup ? gizmo.Center : gizmo.RotationCenter) : gizmo.HandlePoint(ViewerGizmo.OppositeHandle(handle));
            Vector2 handleStart = aboutPivot ? new Vector2(pointer.X, pointer.Y) : gizmo.HandlePoint(handle);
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
        IReadOnlyDictionary<int, ParamValue> starts, ParamValue start, EffectRef transform, bool aboutPivot = false)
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
        Vector3 fixedPoint = aboutPivot ? Vector3.Zero : HandleLayerPoint(ViewerGizmo.OppositeHandle(handle)); // S key: the middle of the picture stays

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
            Anchor = aboutPivot ? gizmo.Center : gizmo.HandlePoint(ViewerGizmo.OppositeHandle(handle)),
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
        IReadOnlyList<PivotMemberStart> members = drag.PivotMembers!;
        Vector2 mouse = new(pointer.X, pointer.Y);
        Vector2 mouseMoved = mouse - new Vector2(drag.Start.X, drag.Start.Y);
        drag.ShiftHeld = pointer.Shift;
        drag.SnapIndex = -1;
        // Shift snaps to the box's corners / middles: that is one element's box, so only with one element
        int snap = pointer.Shift && members.Count == 1 ? drag.Gizmo.NearestSnap(mouse) : -1;

        Dictionary<int, ParamValue> anchors = new(members.Count), positions = new(members.Count);
        ParamValue primary = default;
        bool primarySet = false, allFlat = true;
        foreach (PivotMemberStart m in members)
        {
            MemberSpace info = m.Member.Info!;
            bool flat = info.Flat;
            allFlat &= flat;

            Matrix4x4 scaleRotation = ViewerMath.ScaleRotationMatrix(m.Scale, m.Rotation, flat);
            Vector3 startAnchor = ViewerMath.AnchorToLayer(m.Anchor, info.LayerW, info.LayerH, flat);
            Vector3 newAnchor;
            if (snap >= 0)
            {
                drag.SnapIndex = snap;
                newAnchor = ViewerMath.AnchorToLayer(info.Snaps[snap].Anchor, info.LayerW, info.LayerH, flat);
            }
            else
            {
                // Where the pivot is on screen now (the pointer's move added to where it began), as a move in the world; the shared transform's turn / scale is taken back out of it
                Vector3 from = info.PivotWorld;
                Vector3 target = info.Map.FromWindow(m.ScreenStart + mouseMoved, from.Z);
                Vector3 ownMove = Vector3.TransformNormal(target - from, m.GroupInverse);
                if (flat)
                    ownMove.Z = 0f;
                if (!Matrix4x4.Invert(scaleRotation, out Matrix4x4 inverse))
                    continue; // scaled to nothing: no way to tell where a pixel is in the layer
                newAnchor = startAnchor + Vector3.TransformNormal(ownMove, inverse);
            }

            Vector3 movedInWorld = Vector3.TransformNormal(newAnchor - startAnchor, scaleRotation);
            ParamValue anchor = ViewerMath.LayerToAnchor(newAnchor, m.Anchor, info.LayerW, info.LayerH, flat);
            Vector3 positionWorld = ViewerMath.PositionToWorld(m.Position, info.CanvasW, info.CanvasH, flat) + movedInWorld;
            int id = m.Member.Clip.Id;
            anchors[id] = anchor;
            positions[id] = ViewerMath.WorldToPosition(positionWorld, m.Position, info.CanvasW, info.CanvasH, flat);
            if (!primarySet || id == drag.PrimaryId)
            {
                primary = anchor;
                primarySet = true;
            }
        }
        if (anchors.Count == 0)
            return;

        // The picture stays where it is: Position moves by what the Anchor Point moved
        Components mask = allFlat ? Components.X | Components.Y : Components.X | Components.Y | Components.Z;
        Commands.UpdateScrubPerClip(anchors, primary, mask, new ScrubCompanion("position", mask, positions));
    }

    /// <summary>One element of a pivot drag as it was when the drag began.</summary>
    private sealed record PivotMemberStart(GizmoMember Member, Vector2 ScreenStart, ParamValue Anchor, ParamValue Position, ParamValue Scale, ParamValue Rotation, Matrix4x4 GroupInverse);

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
        _shortcuts.SetHovered(true);
        if (_eyeSample != null)
        {
            EyedropperMove(pointer);
            return;
        }
        if (KeyBrushActive)
        {
            KeyBrushMove(pointer);
            return;
        }
        if (_panning)
        {
            PanBy(pointer.X - _panLast.X, pointer.Y - _panLast.Y);
            _panLast = (pointer.X, pointer.Y);
            return;
        }

        if (_textSelectBox is { } selectBox)
        {
            int at = TextIndexAt(selectBox, pointer);
            if (at >= 0)
                SparkyEdit.AssetPanel.TextEditSession.Extend(at);
            return;
        }

        TouchViewerPump();
        if (_emitterDrag is { } emitterDrag)
        {
            DragEmitter(emitterDrag, pointer);
            return;
        }
        if (_rotoBrushDragging)
        {
            if (_rotoBrushTarget is { } bt && bt.Uv(pointer.X, pointer.Y) is { } buv)
            {
                if (_rotoBrushUvs.Count == 0 || Vector2.Distance(_rotoBrushUvs[^1], buv) >= 0.004f)
                    _rotoBrushUvs.Add(buv);
            }
            PumpDrag();
            return;
        }
        if (_maskDrag is { } maskDrag)
        {
            DragMask(maskDrag, pointer);
            return;
        }
        if (_trackDrag is { } trackDrag)
        {
            DragTrack(trackDrag, pointer);
            return;
        }
        if (_trackMarquee is { } trackMarquee)
        {
            DragTrackMarquee(trackMarquee, pointer);
            return;
        }
        if (_pathGrab is { } pathGrab)
        {
            DragPathGrab(pathGrab, pointer);
            return;
        }
        if (_pathBand is { } pathBand)
        {
            DragPathBand(pathBand, pointer);
            return;
        }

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
            if (_pathMode && surface != null)
                UpdatePathHover(surface, pointer);
            // over the toolbar: its button lights up and the picture's controls stay out of it
            _hudOver = _hud.HitToolbar(pointer.X, pointer.Y, out ViewerHudButton? overButton);
            _hudHover = overButton;
            if (surface != null && _hud.HitToolbar(pointer.X, pointer.Y, out _))
            {
                surface.CursorShape = ViewerCursor.Arrow;
                return;
            }
            if (surface != null && UpdateTrackHover(pointer))
                return; // over the point or a grip of the patch box: the picture's own controls stay out of it
            if (surface != null && _trackMode)
            {
                surface.CursorShape = ViewerCursor.Cross;
                return;
            }
            if (surface != null && (_maskMode || RotoActive))
            {
                if (RotoBrushActive)
                {
                    surface.CursorShape = ViewerCursor.Cross;
                    _maskHover = null;
                    PumpDrag();
                    return;
                }
                (MaskTarget Target, int Handle)? over = MaskTool.HitTest(_masks, pointer.X, pointer.Y, surface.PixelScale);
                (int, int)? now = over is { } o ? (o.Target.Clip.Id, o.Handle) : null;
                surface.CursorShape = over is { } c ? MaskTool.CursorFor(c.Handle) : (RotoActive && RotoSession.Instance.PenMode ? ViewerCursor.Cross : ViewerCursor.Arrow);
                if (now != _maskHover)
                {
                    _maskHover = now;
                    PumpDrag();
                }
                return;
            }
            if (surface != null && _particleMode)
            {
                (EmitterTarget Target, int Handle)? over = ParticleEmitterTool.HitTest(_emitters, pointer.X, pointer.Y, surface.PixelScale);
                (int, int)? now = over is { } o ? (o.Target.Clip.Id, o.Handle) : null;
                surface.CursorShape = over is { } c ? ParticleEmitterTool.CursorFor(c.Handle) : ViewerCursor.Arrow;
                if (now != _emitterHover)
                {
                    _emitterHover = now;
                    PumpDrag();
                }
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
                if (_pathMode && _pathHover != null)
                    surface.CursorShape = ViewerCursor.Move; // over a point / handle of the path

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
        if (drag.Group != null)
        {
            UpdateGroupDrag(drag, pointer);
            PumpDrag();
            return;
        }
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
            // Alt: fine movement, the corner follows the mouse at a tenth of its speed (added up move by move, so pressing or releasing Alt never makes it jump)
            drag.PinMouseOffset += (mouseNow - drag.PinLastMouse) * (pointer.Alt ? PinFineFactor : 1f);
            drag.PinLastMouse = mouseNow;
            Vector3 target = info.Map.FromWindow(drag.HandleStart + drag.PinMouseOffset, drag.PinWorldStart.Z);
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
                // Alt: fine movement, a tenth of the mouse's speed. The way gone is added up move by move, so pressing or releasing Alt in the middle of a drag never makes the corner jump.
                float fine = pointer.Alt ? PinFineFactor : 1f;
                drag.PinOffset += (nowUnits - drag.PinLastUnits) * fine;
                drag.PinLastUnits = nowUnits;
                double du = drag.PinOffset.X, dv = drag.PinOffset.Y;
                if (pointer.Shift)
                {
                    if (Math.Abs(du) >= Math.Abs(dv))
                        dv = 0;
                    else
                        du = 0;
                }
                if (pointer.Ctrl && drag.PinOthers is { Length: > 0 } others)
                {
                    // Ctrl: the corner jumps to the height (and column) of another corner when it is near, so a proper rectangle takes no measuring.
                    // "Near" is a distance on screen (PinSnapPixels), turned into box units with how big a pixel is in the picture's box right now.
                    double perPixel = 0.0;
                    if (drag.PinMember!.ToBoxUnits(pointer.X + 10f, pointer.Y) is { } across && drag.PinMember!.ToBoxUnits(pointer.X, pointer.Y + 10f) is { } down)
                        perPixel = (Vector2.Distance(across, nowUnits) + Vector2.Distance(down, nowUnits)) / 20.0;
                    double reach = perPixel > 0.0 ? perPixel * PinSnapPixels : 0.02;
                    double wantX = drag.StartValue.X + du, wantY = drag.StartValue.Y + dv;
                    double bestX = reach, bestY = reach;
                    foreach (Vector2 other in others)
                    {
                        if (Math.Abs(wantY - other.Y) <= bestY)
                        {
                            bestY = Math.Abs(wantY - other.Y);
                            dv = other.Y - drag.StartValue.Y;
                        }
                        if (Math.Abs(wantX - other.X) <= bestX)
                        {
                            bestX = Math.Abs(wantX - other.X);
                            du = other.X - drag.StartValue.X;
                        }
                    }
                }
                PushDrag(drag, Components.X | Components.Y, s => new ParamValue(s.X + du, s.Y + dv, s.Z, s.W)); // Z (the depth of a 3D element's front face) is not touched
                PumpDrag();
            }
            return;
        }

        float pixelScaleNow = surface?.PixelScale ?? 1f;
        float snapReach = 8f * (pixelScaleNow > 0f ? pixelScaleNow : 1f);
        bool snapOn = _snapping && !pointer.Ctrl; // holding Ctrl ignores snapping

        if (drag.ControlType == ScreenElementControlType.Resize && _modalKind == ScreenElementControlType.Resize && drag.PlaneFromScreen == null && drag.Member == null)
        {
            // Blender's S on a flat element: the size is how far the mouse is from the pivot now, compared with how far it was when S was pressed.
            // X / Y stretch along the box's own horizontal / vertical side only.
            double startDistance = Math.Max(1.0, Vector2.Distance(drag.HandleStart, drag.Anchor));
            double factor = Vector2.Distance(new Vector2(pointer.X, pointer.Y), drag.Anchor) / startDistance;
            (double sx, double sy) = _modalAxis switch
            {
                ModalAxis.X => (factor, 1.0),
                ModalAxis.Y => (1.0, factor),
                _ => (factor, factor),
            };
            PushResize(drag, sx, sy);
            PumpDrag();
            return;
        }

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
        if (_modalAxis == ModalAxis.X)
        {
            dy = 0; // G, then X: only sideways
            lockY = true;
        }
        else if (_modalAxis == ModalAxis.Y)
        {
            dx = 0; // G, then Y: only up / down
            lockX = true;
        }
        else if (pointer.Shift)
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

    /// <summary>Ctrl+A in the viewport: selects every picture that is shown in the viewport now (the clips at the playhead), not the rest of the timeline.</summary>
    public void SelectAllInViewport()
    {
        if (_surface is not { State: SurfaceState.Ready } surface || _scene is not { } scene)
            return;
        (int width, int height) = surface.PixelSize;
        HashSet<int> ids = [];
        foreach (GizmoMember box in ViewerGizmo.FindBoxes(scene, width, height))
            ids.Add(box.Clip.Id);
        SelectClipIds(ids);
    }

    /// <summary>Ctrl+Shift+A in the viewport: no picture is selected.</summary>
    public void DeselectInViewport() => SelectClipIds([]);

    /// <summary>Makes exactly these clips the selection (one engine change); clips and gaps / cuts are never selected together.</summary>
    private static void SelectClipIds(HashSet<int> ids)
    {
        if (TimelineContext.Instance.ActiveTimeline is not { } timeline)
            return;
        List<SelectClip> changes = [];
        foreach (Track track in timeline.Tracks)
        {
            foreach (Clip clip in track.Clips)
            {
                bool want = ids.Contains(clip.Id);
                if (want != (clip.SelectType != ClipSelectType.None))
                    changes.Add(new SelectClip(clip, want ? ClipSelectType.Full : ClipSelectType.None));
            }
        }
        if (changes.Count == 0)
            return;
        if (ids.Count > 0)
        {
            TimelineEditor.Gaps.Deselect();
            TimelineEditor.Cuts.Deselect();
        }
        TimelineEditor.Clips.Select(changes);
    }

    /// <summary>
    /// A click or a marquee ends: plain replaces the selection, Shift adds to it, Ctrl toggles. The selection is kept by a plain click on empty
    /// space (or a plain marquee that touches nothing) and by a plain click on a picture that is already selected. One engine change for all clips.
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

        // Only the timeline (or a deselect shortcut) clears the selection: clicking around in here never loses it
        if (!pick.Start.Ctrl && !pick.Start.Shift && (picked.Count == 0 || (!pick.Active && picked.IsSubsetOf(pick.Initial))))
            return;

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

    /// <summary>Motion Path tool with clips selected: the selected clips say which clips are being edited, so a click or marquee on the picture must not change that selection (only the timeline does).</summary>
    private bool PathKeepsClipSelection => _pathMode && TimelineEditor.Clips.GetSelected().Count > 0;

    private void OnGizmoRelease(SurfacePointer pointer)
    {
        if (_eyeSample != null)
        {
            EyedropperRelease(pointer);
            return;
        }
        if (KeyBrushActive)
        {
            KeyBrushRelease(pointer);
            return;
        }

        if (_textSelectBox != null)
        {
            _textSelectBox = null;
            return;
        }

        if (_emitterDrag is { } emitterEnded)
        {
            EndEmitterDrag(emitterEnded);
            return;
        }

        if (_rotoBrushDragging)
        {
            _rotoBrushDragging = false;
            List<Vector2> pts = [.. _rotoBrushUvs];
            _rotoBrushUvs.Clear();
            _overlayFingerprint = 0;
            PumpDrag();
            if (_rotoBrushTarget is { } bt && pts.Count > 0)
            {
                if (_rotoBrushEraser)
                {
                    EraseStrokesAsync(bt, pts);
                }
                else
                {
                    BrushStroke stroke = new([.. pts], BrushRadiusUv(bt), _rotoBrushFg);
                    SolveBrushStrokeAsync(bt.Clip, bt.LocalFrame, stroke);
                }
            }
            return;
        }

        if (_maskDrag is { } maskEnded)
        {
            EndMaskDrag(maskEnded);
            return;
        }

        if (_trackDrag is { } trackEnded)
        {
            EndTrackDrag(trackEnded);
            return;
        }

        if (_trackMarquee is { } trackBandEnded)
        {
            EndTrackMarquee(trackBandEnded);
            return;
        }

        if (_pathGrab is { } pathGrabbed)
        {
            EndPathGrab(pathGrabbed);
            return;
        }

        if (_pathBand is { } endedBand)
        {
            _pathBand = null;
            if (!endedBand.Active)
            {
                if (!endedBand.Shift && !endedBand.Ctrl)
                    _pathSelected.Clear(); // a click on empty space takes the handles away
                if (endedBand.Click is { } click && !PathKeepsClipSelection)
                    ApplyPick(click);
            }
            _overlayFingerprint = 0;
            _hasSignature = false;
            PumpDrag();
            return;
        }

        if (_pick is { } pick)
        {
            _pick = null;
            if (pick.Active)
                UpdatePickBand(pick, pointer); // what is under the mouse NOW, not at the last move event
            if (!PathKeepsClipSelection)
                ApplyPick(pick);
            else
                PumpDrag(); // (the marquee goes away)
            return;
        }

        if (_drag is not { } drag)
            return;
        _drag = null;
        _guides.Clear();
        if (drag.Group != null)
        {
            EndGroupDrag(drag);
            DragDiag.End();
            return;
        }
        if (_pathMode && drag.Moved && (drag.ControlType is ScreenElementControlType.Move or ScreenElementControlType.Resize or ScreenElementControlType.Rotate))
        {
            // Motion Path tool: the placement keys the whole pose at the playhead (and the pose it had before, if this is its first move), in the same undo step
            List<Clip> placed = [];
            foreach (GizmoMember member in drag.Gizmo.Members)
                placed.Add(member.Clip);
            PathPose.Commit(placed, _pathStartFrame, Commands.PlayheadFrame, _pathRound, () => Commands.EndScrub(true));
            _hasSignature = false; // draw the picture again with the new keys
        }
        else
        {
            Commands.EndScrub(drag.Moved); // true: write Position (one undo step); false: it was only a click
        }
        DragDiag.End();
    }

    private void OnGizmoCaptureLost()
    {
        _pathRounding = false;
        _pathModal = false;
        _modalKind = ScreenElementControlType.None;
        _modalAxis = ModalAxis.None;
        _panning = false;
        _textSelectBox = null;
        _pathGrab = null;
        _pathPreview = null;
        PathPose.SetLive(null);
        AbortMaskDrag();
        AbortTrackDrag();
        _emitterDrag = null;
        ParticleStyling.SetLive(null);
        _guides.Clear();
        _pick = null; // the band is dropped, nothing is selected
        _pathBand = null;
        if (_drag == null)
            return;
        CancelGroupDrag(_drag);
        _drag = null;
        _guides.Clear();
        Commands.EndScrub(false);
        DragDiag.End();
    }

    private void OnGizmoLeave()
    {
        _pointer = null;
        _shortcuts.SetHovered(false);
        _hudHover = null;
        _hudOver = false;
        _hoverHit = (ScreenElementControlType.None, -1);
        _pathHover = null;
        PumpDrag(); // take the highlight off now
        if (_surface != null)
            _surface.CursorShape = ViewerCursor.Arrow;
    }

    #region Blender-style G / S / R

    /// <summary>True while a G / S / R transform follows the mouse (no button held).</summary>
    public bool PathModalActive => _pathModal;

    public bool ModalActive =>_modalKind != ScreenElementControlType.None && (_drag != null || _pathModal);

    /// <summary>
    /// Blender's G (<see cref="ScreenElementControlType.Move"/>), S (<see cref="ScreenElementControlType.Resize"/>) and R (<see cref="ScreenElementControlType.Rotate"/>):
    /// the selection is transformed by the mouse with NO button held, from where the mouse is now. A click or Enter confirms (one undo step), Esc or the right button cancels,
    /// X / Y keep it to one direction. It is the same drag the on-screen handles start, so snapping, groups, Median Point / Individual Origins, 3D and the Motion Path tool all work as there.
    /// Returns false when there is nothing to do (nothing selected, playing, another drag running).
    /// </summary>
    public bool BeginModal(ScreenElementControlType kind)
    {
        ModalLog($"{kind}: BeginModal called");
        if (kind is not (ScreenElementControlType.Move or ScreenElementControlType.Resize or ScreenElementControlType.Rotate))
            return false;
        if (_modalKind == kind && (_drag != null || _pathModal))
            return true; // already running (a held key repeats)
        if (_modalKind != ScreenElementControlType.None)
            AbortDrag(); // G, then R: the second key starts over with the first one put back (like Blender)

        if (_surface is not { State: SurfaceState.Ready } surface)
        {
            ModalLog($"{kind}: refused, the picture surface is not ready");
            return false;
        }

        // Motion Path tool with path points selected: G / S / R move / scale / turn THOSE POINTS (the selection the user can see), never the picture behind them
        if (_pathMode && _pathSelected.Count > 0 && BeginPathModal(surface, kind))
            return true;

        if (_pathEdit && _drag == null && _pathGrab == null && _pathBand == null)
            PathEdit = false; // Motion Path edit mode has the picture's controls off: G / S / R go back to placing (the pose is keyed as with any placement)
        if (_drag != null || _pick != null || _pathGrab != null || _pathBand != null || _panning || _pathEdit
            || SessionManager.Instance.IsActive || PlaybackManager.Instance.IsPlaying || SparkyEdit.AssetPanel.TextEditSession.IsActive)
        {
            ModalLog($"{kind}: refused, busy (drag={_drag != null}, pick={_pick != null}, pathGrab={_pathGrab != null}, pathBand={_pathBand != null}, panning={_panning}, pathEdit={_pathEdit}, session={SessionManager.Instance.IsActive}, playing={PlaybackManager.Instance.IsPlaying}, typing={SparkyEdit.AssetPanel.TextEditSession.IsActive})");
            return false;
        }

        // The controls may be switched off (no gizmo is built then): the transform still works on the selection
        if (_gizmos.Count == 0 && _scene != null)
        {
            (int width, int height) = surface.PixelSize;
            _gizmos = ViewerGizmo.FindAll(_scene, width, height, null, _pivot, _transformSpace, _boxMemory);
        }
        ViewerGizmo? gizmo = _gizmo ?? (_gizmos.Count > 0 ? _gizmos[0] : null);
        if (gizmo == null)
            gizmo = PickForModal(surface, _pointer is { } hover ? new Vector2(hover.X, hover.Y) : null); // nothing selected: the picture under the mouse (or the Motion Path's clips)
        if (gizmo == null)
        {
            List<Clip> selectedNow = [.. TimelineEditor.Clips.GetSelected()];
            int selectedCount = selectedNow.Count;
            ModalLog($"{kind}: refused, nothing to transform (scene={(_scene != null)}, selectedClips={selectedCount}, gizmos={_gizmos.Count}). Select a clip that is visible at the playhead and has its Transform on.");
            return false;
        }

        Vector2 at = _pointer is { } p ? new Vector2(p.X, p.Y) : gizmo.Center;
        SurfacePointer pointer = new(at.X, at.Y, false);
        int handle = kind switch
        {
            ScreenElementControlType.Rotate => ViewerGizmo.RotateHandle,
            ScreenElementControlType.Resize => NearestCornerHandle(gizmo, at),
            _ => -1, // the body of the picture
        };
        if (!BeginDrag(gizmo, kind, handle, pointer, aboutPivot: kind == ScreenElementControlType.Resize))
        {
            ModalLog($"{kind}: refused, BeginDrag failed (no scrub session could be started)");
            return false;
        }
        ModalLog($"{kind}: started on {gizmo.Members.Count} clip(s)");

        _modalKind = kind;
        _modalAxis = ModalAxis.None;
        _gizmo = gizmo;
        _shortcuts.SetHovered(true); // Enter / X / Y go to this viewer from now on, even before the mouse moves
        surface.BeginCapture(); // the mouse keeps steering even outside the window
        _overlayFingerprint = 0;
        _hasSignature = false;
        PumpDrag();
        return true;
    }

    /// <summary>
    /// G / S / R with nothing selected: the clips of the Motion Path tool, else the topmost picture under the mouse, are selected in the timeline and get their controls,
    /// so the key does something instead of nothing. Null when there is no such picture.
    /// </summary>
    private ViewerGizmo? PickForModal(VideoSurface surface, Vector2? at)
    {
        if (_scene is not { } scene || TimelineContext.Instance.ActiveTimeline is not { } timeline)
            return null;
        (int width, int height) = surface.PixelSize;

        HashSet<int> ids = [];
        if (_pathMode)
        {
            foreach (Clip c in _pathClips)
                ids.Add(c.Id);
        }
        if (ids.Count == 0 && at is { } point)
        {
            foreach (GizmoMember box in ViewerGizmo.FindBoxes(scene, width, height))
            {
                if (box.Contains(point.X, point.Y))
                {
                    ids.Add(box.Clip.Id);
                    break; // the topmost
                }
            }
        }
        if (ids.Count == 0)
            return null;

        List<ViewerGizmo> found = ViewerGizmo.FindAll(scene, width, height, ids, _pivot, _transformSpace, _boxMemory);
        if (found.Count == 0)
            return null;

        // Select them in the timeline too, so what is being transformed is visible there
        List<SelectClip> changes = [];
        foreach (Track track in timeline.Tracks)
        {
            foreach (Clip clip in track.Clips)
            {
                bool want = ids.Contains(clip.Id);
                if (want != (clip.SelectType != ClipSelectType.None))
                    changes.Add(new SelectClip(clip, want ? ClipSelectType.Full : ClipSelectType.None));
            }
        }
        if (changes.Count > 0)
        {
            TimelineEditor.Gaps.Deselect();
            TimelineEditor.Cuts.Deselect();
            TimelineEditor.Clips.Select(changes);
        }
        _gizmos = found;
        return found[0];
    }

    /// <summary>
    /// G with path points selected (Motion Path tool): the selected points follow the mouse's offset with NO button held, exactly like dragging one of them
    /// (snapping, Shift / Ctrl / Alt, ONE undo step for all of them); a click or Enter confirms, Esc or the right button cancels, X / Y keep it to one direction.
    /// False when there is nothing it can move now (the selected points are not on screen, busy, playing) so G can fall back to the picture.
    /// </summary>
    private bool BeginPathModal(VideoSurface surface, ScreenElementControlType kind)
    {
        if (_drag != null || _pick != null || _pathGrab != null || _pathBand != null || _panning
            || SessionManager.Instance.IsActive || PlaybackManager.Instance.IsPlaying || SparkyEdit.AssetPanel.TextEditSession.IsActive)
            return false;

        SyncPathCanvas(surface);
        List<(Clip Clip, int KeyFrame, Vector3 Knot)> knots = _path.KnotsOf(_pathSelected);
        if (knots.Count == 0)
            return false; // the selection is stale (those points are not shown): the key moves the picture as before

        Vector2 at = _pointer is { } p ? new Vector2(p.X, p.Y) : _path.Canvas.ToWindow(knots[0].Knot);
        int primary = 0;
        float best = float.MaxValue;
        for (int i = 0; i < knots.Count; i++)
        {
            float d = Vector2.DistanceSquared(_path.Canvas.ToWindow(knots[i].Knot), at);
            if (d < best)
            {
                best = d;
                primary = i;
            }
        }

        (Clip clip, int keyFrame, Vector3 knot) = knots[primary];
        _pathGrab = new PathGrab(clip, keyFrame, PathGrabKind.Knot, knot, knot);
        _pathGroupStart = knots;
        _pathPreview = null;
        PathPose.SetLive(null);
        _pathGrabMoved = true; // no click slack: the point follows the mouse from the first pixel
        _pathGrabReset = false;
        _pathGrabAt = (at.X, at.Y);
        _pathHover = null;
        Vector2 sum = Vector2.Zero;
        foreach (var entry in knots)
            sum += _path.Canvas.ToWindow(entry.Knot);
        _pathPivot = sum / knots.Count; // the middle of the selected points: S and R work around it
        _pathModal = true;
        _modalKind = kind;
        _modalAxis = ModalAxis.None;
        _shortcuts.SetHovered(true); // Enter / X / Y go to this viewer from now on
        surface.BeginCapture(); // the mouse keeps steering even outside the window
        _overlayFingerprint = 0;
        _hasSignature = false;
        ModalLog($"{kind}: started on {knots.Count} path point(s)");
        PumpDrag();
        return true;
    }

    private static void ModalLog(string message) => SparkyLogger.Log(message, "G/S/R", "Viewer");

    /// <summary>The corner handle (0..3, or 0..7 on a 3D object's box) nearest to a window point: what a scale from the middle uses as its "dragged" handle.</summary>
    private static int NearestCornerHandle(ViewerGizmo gizmo, Vector2 at)
    {
        int count = gizmo.IsVolume ? 8 : 4;
        int best = 0;
        float bestDistance = float.MaxValue;
        for (int i = 0; i < count; i++)
        {
            float d = Vector2.DistanceSquared(gizmo.IsVolume ? gizmo.BoxHandlePoint(i) : gizmo.HandlePoint(i), at);
            if (d < bestDistance)
            {
                bestDistance = d;
                best = i;
            }
        }
        return best;
    }

    /// <summary>Ends the G / S / R: <paramref name="commit"/> writes it (one undo step), otherwise everything is put back.</summary>
    private void EndModal(bool commit, SurfacePointer pointer)
    {
        if (_modalKind == ScreenElementControlType.None)
            return;
        _modalKind = ScreenElementControlType.None;
        _modalAxis = ModalAxis.None;
        _pathModal = false; // (the commit below ends the point grab the same way as letting go of a dragged point)
        _surface?.EndCapture();
        if (commit)
            OnGizmoRelease(pointer); // the same end as letting go of a dragged handle
        else
            AbortDrag();
        _overlayFingerprint = 0;
        _hasSignature = false;
        PumpDrag();
    }

    /// <summary>Keys while a G / S / R runs: Enter / Space confirm, X / Y keep to one direction (again: free), G / S / R switch. Esc is the session's (it cancels the drag).</summary>
    public bool HandleModalKey(Avalonia.Input.KeyEventArgs e)
    {
        if (!ModalActive || e.KeyModifiers != Avalonia.Input.KeyModifiers.None)
            return false;

        (float X, float Y) at = _pointer ?? (_pathModal ? _pathGrabAt : (_drag!.Start.X, _drag.Start.Y));
        switch (e.Key)
        {
            case Avalonia.Input.Key.Escape when _pathModal:
                EndModal(false, new SurfacePointer(at.X, at.Y, false)); // (a picture's G / S / R is cancelled by its scrub session; the points have none)
                return true;
            case Avalonia.Input.Key.Enter:
            case Avalonia.Input.Key.Space:
                EndModal(true, new SurfacePointer(at.X, at.Y, false));
                return true;
            case Avalonia.Input.Key.X:
            case Avalonia.Input.Key.Y:
                {
                    ModalAxis axis = e.Key == Avalonia.Input.Key.X ? ModalAxis.X : ModalAxis.Y;
                    if (_modalKind != ScreenElementControlType.Rotate)
                    {
                        _modalAxis = _modalAxis == axis ? ModalAxis.None : axis;
                        OnGizmoMove(new SurfacePointer(at.X, at.Y, false)); // show it now, not with the next mouse move
                    }
                    return true; // (a turn has no direction to pick: the key is taken so it does not toggle something else)
                }
            case Avalonia.Input.Key.V when _pathModal:
                BeginPathRoundModal(); // (V again while it runs does nothing; after G / S / R it starts over)
                return true;
        }

        // The keys that start a G / S / R (the user may have changed them in the Keyboard Shortcuts window) switch a running one to the other kind, or restart it
        foreach ((Avalonia.Input.KeyGesture gesture, ViewerShortcutAction action) in global::SparkyEdit.Features.ShortcutRegistry.Viewer.Active)
        {
            if (!gesture.Matches(e))
                continue;

            switch (action)
            {
                case ViewerShortcutAction.GrabModal:
                    BeginModal(ScreenElementControlType.Move);
                    return true;
                case ViewerShortcutAction.ScaleModal:
                    BeginModal(ScreenElementControlType.Resize);
                    return true;
                case ViewerShortcutAction.RotateModal:
                    BeginModal(ScreenElementControlType.Rotate);
                    return true;
            }
        }
        return false;
    }

    /// <summary>The surface's right / middle button. A right click cancels a running G / S / R or deselects selected clips (and does not open the frame menu); otherwise the normal handling.</summary>
    private void OnSurfaceButtonModal(int button, bool down, SurfacePointer pointer)
    {
        if (button == 1)
        {
            if (down)
            {
                if (_modalKind != ScreenElementControlType.None)
                {
                    EndModal(false, pointer);
                    _swallowRightUp = true;
                    return;
                }
                if (_drag == null && _pick == null && _pathGrab == null && _pathBand == null && _maskDrag == null && _emitterDrag == null
                    && TimelineEditor.Clips.GetSelected().Count > 0)
                {
                    DeselectInViewport();
                    _swallowRightUp = true;
                    return;
                }
                _swallowRightUp = false;
            }
            else if (_swallowRightUp)
            {
                _swallowRightUp = false;
                return;
            }
        }
        OnSurfaceButton(button, down, pointer);
    }

    #endregion

    /// <summary>Ends a drag without writing anything (Esc, the window closing, playback starting) and gives the mouse back.</summary>
    private void AbortDrag()
    {
        _pathRounding = false;
        _pathModal = false;
        _modalKind = ScreenElementControlType.None; // (a G / S / R is a drag too: whatever ends the drag ends it)
        _modalAxis = ModalAxis.None;
        AbortMaskDrag();
        AbortTrackDrag();
        if (_emitterDrag != null)
        {
            _emitterDrag = null;
            ParticleStyling.SetLive(null); // Esc: the emitter goes back to what it was
            _surface?.EndCapture();
            _overlayFingerprint = 0;
            _hasSignature = false;
        }
        if (_pathGrab != null)
        {
            _pathGrab = null;
            _pathPreview = null;
            PathPose.SetLive(null);
            _pathHover = null;
            _guides.Clear();
            _surface?.EndCapture();
            _overlayFingerprint = 0;
        }
        if (_pathBand != null)
        {
            _pathBand = null;
            _surface?.EndCapture();
            _overlayFingerprint = 0;
        }
        if (_pick != null)
        {
            _pick = null;
            _surface?.EndCapture();
        }
        if (_drag == null)
            return;
        CancelGroupDrag(_drag);
        _drag = null;
        _guides.Clear();
        _surface?.EndCapture();
        if (SessionManager.Instance.Current is EffectScrubSession)
            Commands.EndScrub(false);
    }

    #endregion

    /// <summary>Black (or a message): nothing to decode, and answers still on their way are older than this.</summary>
    private void ShowNothing(PreviewWorker worker, string? message, string? time, bool forceClear = false)
    {
        if (_engine is { Running: true })
            _engine.Stop();
        _serial++;
        _shownSerial = _serial;
        worker.Cancel();
        if (!_showingNothing || forceClear)
        {
            _surface?.Clear();
            _showingNothing = true;
        }
        string nextMsg = message ?? string.Empty;
        if (_message.Text != nextMsg)
            _message.Text = nextMsg;
        _perfInfo = string.Empty;
    }

    /// <summary>Called on the worker thread: one message to the UI thread at a time, however many frames finish.</summary>
    private void OnPictureShown(PreviewOutcome outcome)
    {
        if (outcome.Summary.Decoded > 0 || outcome.HasSky)
            Interlocked.Increment(ref _workerShown); // every picture counts, even when several answers are folded into one UI message
        Volatile.Write(ref _outcome, outcome);
        if (Interlocked.Exchange(ref _outcomePosted, 1) == 0)
            Dispatcher.UIThread.Post(ApplyOutcome, DispatcherPriority.Render);
        if (OperatingSystem.IsLinux())
            PumpScrub();
    }

    /// <summary>
    /// Linux, while the playhead is being scrubbed: asks the UI thread for the next picture as soon as the worker starts / finishes one, instead of waiting for Avalonia's next frame
    /// callback (about one per display frame, 90-100 a second here, which capped the scrub at that many pictures however fast the worker is). Windows has its own refresh pump
    /// (TouchViewerPump). Pulled by the worker, so the UI thread plans pictures exactly as fast as they are drawn: one tick in flight at a time, newest playhead wins, and nothing runs
    /// while the playhead stands still (the frame callback keeps its usual job of catching every other change). Called on the worker thread.
    /// </summary>
    private void PumpScrub()
    {
        TimelineViewState? state = Volatile.Read(ref _scrubState);
        if (state is not { IsScrubbing: true } || state.PlayheadFramePreview == Volatile.Read(ref _scrubAskedFrame))
            return;
        if (Interlocked.Exchange(ref _scrubPumpPending, 1) != 0)
            return;
        long devPosted = SparkyEdit.Dev.DevProbe.Begin(); // dev benchmark only
        Dispatcher.UIThread.Post(() =>
        {
            SparkyEdit.Dev.DevProbe.End("viewer.pump-latency (post -> tick starts on the UI thread)", devPosted);
            long devTick = SparkyEdit.Dev.DevProbe.Begin();
            try
            {
                if (_frameLoop && !PlaybackManager.Instance.IsPlaying)
                    Tick();
            }
            finally
            {
                Volatile.Write(ref _scrubPumpPending, 0);
                SparkyEdit.Dev.DevProbe.End("viewer.pump-tick (Tick on the UI thread)", devTick);
            }
        }, DispatcherPriority.Render);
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

        DecodeSummary summary = outcome.Summary;

        // A Sky clip paints the picture by itself (no layer to decode), so a frame with only a Sky is a drawn picture, not a decode failure
        if (summary.Decoded > 0 || outcome.HasSky)
        {
            long shownTotal = Interlocked.Read(ref _workerShown);
            UpdateFps(true, (int)Math.Max(1, shownTotal - _workerShownSeen)); // all pictures drawn since the last message, not just this one
            _workerShownSeen = shownTotal;

            // The strip's text is rebuilt at most ten times a second: at 100+ pictures a second that string work and re-layout was pure UI cost
            double nowMs = _fpsClock.Elapsed.TotalMilliseconds;
            if (nowMs - _outcomeInfoMs < 100.0 && string.IsNullOrEmpty(_message.Text))
                return;
            _outcomeInfoMs = nowMs;

            // Only a Sky drew (every layer failed or there is none): say why a layer failed, but the sky is still on screen
            _message.Text = summary.Decoded == 0 ? summary.FirstError ?? string.Empty : string.Empty;
            string backend = _surface is { BackendName.Length: > 0 } ? $"\n{_surface.BackendName}, zero copy" : "\nzero copy";
            string layers = outcome.Layers > 1 ? $"{outcome.Layers} layers\n" : string.Empty;
            string gpu = _surface?.DecoderName ?? string.Empty;
            _perfInfo = $"{layers}prepare {summary.DecodeMs} ms\nshow {outcome.ShowMs:0.0} ms\nGPU {gpu}{backend}";
        }
        else
        {
            // Nothing could be decoded (file missing, not a video the GPU can decode, ...): the surface was cleared to black
            _message.Text = summary.FirstError ?? "The picture could not be decoded.";
            _perfInfo = string.Empty;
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
    private static void ApplySurroundColor(VideoSurface? surface)
    {
        if (surface == null)
            return;
        bool light = ThemeColors.IsLight;
        float r = light ? 0.90f : 0.22f, g = light ? 0.90f : 0.22f, b = light ? 0.92f : 0.24f;
        surface.PostToRenderer(renderer => renderer.SetSurroundColor(r, g, b));
    }

    private void OnThemeChanged()
    {
        _hudKey = string.Empty;
        _perfKey = string.Empty;
        ApplySurroundColor(_surface);
        if (_surface != null)
        {
            UpdateHud(_surface);
            _surface.RedrawOverlay();
        }
    }

    private void OnSurfaceStateChanged()
    {
        _hudKey = string.Empty; // a new renderer holds no HUD pictures: send them again
        _perfKey = string.Empty;
        _hudScale = 0f;
        if (_surface is { State: SurfaceState.Ready })
            ApplySurroundColor(_surface);
        if (_surface is { State: SurfaceState.Failed })
        {
            _message.Text = "The viewer could not start: " + _surface.FailureReason;
            Debug.WriteLine("GPU viewer failed: " + _surface.FailureReason);
        }
        _hasSignature = false;
    }
}
