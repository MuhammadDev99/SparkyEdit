namespace SparkyEdit.SceneViewerPanel;

using Avalonia.Input;
using SparkyEdit.Paths;
using SparkyEdit.PlaybackPipeline.GpuRendering;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.ViewerPanel;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

public sealed partial class SceneViewerPanelControl
{
    private enum Mode { None, Orbit, Pan, Pending, Marquee, Gizmo, Dead, LeftOrbit, LeftPan, Look, Zoom, PathGrab, PathBand, PathModal }

    private Mode _mode;
    private Vector2 _marqueeStart, _marqueeEnd, _lastMouse;
    private SurfacePointer _press, _lastPointer;
    private bool _pressBody; // the press that is pending landed on a selected clip: dragging it moves the selection (no marquee, no orbit, no deselect)

    // WASD + Q / E: the keys held right now (the window reports key down / key up; the camera moves a little every display frame)
    private readonly HashSet<Key> _fly = [];
    private float _flySpeed = 1f; // the wheel changes it while the right button is held (like Unity)

    // Flying is TIME based: the camera moves by (speed x the real time since the last step), measured with our own high resolution clock. It does not matter
    // which frame rate the display loop manages or whether a mouse event or the display loop draws the frame: the camera is where it should be at that moment.
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private double _flyAt;                  // clock time of the last fly step
    private double _drawAt;                 // clock time right after the last frame was drawn
    private Vector3 _flyVel;                // the camera's velocity now (world units per second): eased towards what the keys ask for
    private const float FlyEase = 0.07f;    // seconds to get to (or come back from) full speed: no jolt when a key goes down or up
    private const double MinMouseFrame = 1.0 / 300; // a mouse reports 500 - 1000 times a second: a mouse event draws only when the last frame is older than this

    /// <summary>A drag on a gizmo handle: everything the mouse is measured against is fixed when the press happens (the scene moves while the scrub session shows its preview).</summary>
    private sealed class Drag
    {
        public required Tool Tool { get; init; }
        public required int Handle { get; init; }
        public required GizmoFrame G { get; init; }
        public required List<Item> Items { get; init; }
        public required Dictionary<int, ParamValue> Starts { get; init; }
        public Dictionary<int, ParamValue> PosStarts { get; } = [];
        public Dictionary<int, Vector3> StartWorld { get; } = [];
        public Dictionary<int, Matrix4x4> StartRot { get; } = [];
        public bool Companion { get; init; }
        public float T0;
        public Vector3 Grab;
        public float LastAngle, Total;
        public Vector3 RotAxis;       // Rotate (ring): the axis the ring turns about
        public Vector2 RotDir;        // Rotate (ring): the direction on the screen the grabbed point of the ring moves in
        public float RotPxPerRad = 1f; // Rotate (ring): how many pixels the mouse has to go along RotDir for one radian
        public Vector3 RotStart; // Rotate: where the mouse ray met the camera-facing plane through the gizmo when it was pressed (relative to the gizmo)
        public Vector2 StartMouse;
        public Matrix4x4 InvBox = Matrix4x4.Identity;
        public Vector3 PlanePoint, PlaneNormal;
        public Vector3 PinStart; // Pin tool: where the gizmo stood when it was grabbed (the pin, or the middle of the selected pins) (world)
        public Dictionary<int, Vector3> PinStarts { get; } = [];     // Pin tool: every selected pin -> where it stood at the press (world)
        public Dictionary<int, ParamValue> PinParams { get; } = [];  // Pin tool: every selected pin -> its parameter value at the press
        public int PinAnchor;                                         // Pin tool: the pin that carries the scrub session
        public Dictionary<int, ParamValue> ScaleParams { get; } = []; // Origin tool: the Scale and Rotation parameters at the press (they decide how far the position follows the anchor)
        public Dictionary<int, ParamValue> RotParams { get; } = [];
        public Dictionary<int, Vector3[]> StartCorners { get; } = [];   // Scale (axis handle): the corners of every clip as they are drawn at the press (pin points in the world)
        public Dictionary<int, Matrix4x4> StartInvBox { get; } = [];    // Scale (axis handle): world -> the clip's unit box at the press, to turn stretched corners back into pin points
        public bool Modal { get; init; }  // a G / S / R (no button held): Rotate turns by the angle round the object on the screen, Scale by the distance from it (see SceneViewerPanelControl.Modal.cs)
        public Vector2 ModalCenter;       // the gizmo's place on the screen
        public float ModalStartDistance;  // how far the mouse was from it when the key went down
        public float ModalLastAngle;      // the mouse's angle round it at the last step (screen angle, Y down)
        public float ModalTurned;         // how far the mouse has gone round it so far (added up, radians)
        public bool Moved;                // the mouse has gone further than a click (the Motion Path tool keys the pose only for a real placement)
    }

    private Drag? _drag;

    // ---------------------------------------------------------------- mouse ----------------------------------------------------------------

    private bool OnPress(SurfacePointer pointer)
    {
        TakeKeyboard();
        _lastMouse = new Vector2(pointer.X, pointer.Y);

        // A G / S / R is running: the click confirms it (the right button cancels, see OnButton)
        if (_modal != ModalKind.None)
        {
            _lastPointer = pointer;
            _ctrlHeld = pointer.Ctrl;
            _shiftHeld = pointer.Shift;
            if (_drag != null)
                UpdateDrag(pointer); // where the mouse is NOW, not at the last move event
            else if (_pathModal)
                UpdatePathModal(pointer);
            EndModal(true);
            return false;
        }

        if (_hud.HitToolbar(pointer.X, pointer.Y, out HudButton? button))
        {
            if (button is { } b)
                ClickButton(b);
            return false; // the toolbar swallows the click
        }
        _hudMore = false; // a click on the scene closes the flyout (and goes on)
        if (_drag != null || _mode != Mode.None || SessionManager.Instance.IsActive)
            return false;

        _lastPointer = pointer;
        _ctrlHeld = pointer.Ctrl;
        _shiftHeld = pointer.Shift;

        // Unity: Alt + left drag orbits (Ctrl + Alt + left drag pans), whatever is under the mouse - handles and clips are not touched
        // (the one exception: Alt + press on a handle of a motion path, which resets it like in the flat viewer)
        if (pointer.Alt)
        {
            if (_pathMode && PathAltPress(pointer))
                return true;
            _mode = pointer.Ctrl ? Mode.LeftPan : Mode.LeftOrbit;
            return true;
        }

        // Particle mode: a press on a handle of an emitter (its body, size, direction or spread) starts shaping it; a press elsewhere works as usual (it can select another particle clip)
        if (_particleMode && ParticlePress(pointer))
            return true;

        // Pose mode: a press on a joint selects that bone, a press on one of its rings starts turning it; a press elsewhere works as usual (it can select another model)
        if (_poseMode && PosePress(pointer))
            return true;

        // Text mode: a press on a text starts / continues typing on it (before the handles: while it is on, the picture of a text belongs to the cursor)
        if (_textMode && TextPress(pointer, out bool keepMouse))
            return keepMouse;

        // Motion Path tool: the points and handles of the paths are what the mouse grabs, with the edit mode on or off (like in the flat viewer); in the edit mode
        // the controls of the objects are off, so a miss starts a marquee over the points
        if (_pathMode && PathPress(pointer))
            return true;

        // Ctrl no longer skips the handles: it inverts the snap while dragging them (a click that is not on a handle still toggles the selection with Ctrl)
        int handle = HitGizmo(pointer.X, pointer.Y);
        if (_tool == Tool.Pin && handle >= PinHandleBase)
        {
            // like the reference: a click selects the pin, its arrows then move it. Shift / Ctrl + click adds the pin to the selection (or takes it out again)
            int clicked = handle - PinHandleBase;
            if (pointer.Shift || pointer.Ctrl)
            {
                if (_sel.Count > 0 && _pinSet.Count == 0)
                    _pinSet.UnionWith(SelectedPins(_sel[0]));
                if (!_pinSet.Add(clicked) && _pinSet.Count > 1)
                    _pinSet.Remove(clicked);
            }
            else
            {
                _pinSet.Clear();
                _pinSet.Add(clicked);
            }
            _pinSel = clicked;
            _hoverHandle = -1;
            return false;
        }
        if (handle >= 0 && BeginDrag(handle, pointer, _tool))
            return true;

        // Motion Path tool: a press on empty space (no object under it) is a marquee over the POINTS of the paths; a click without a drag is still the normal click
        if (_pathMode && !_pathEdit && PickAt(pointer.X, pointer.Y) == null)
        {
            PathBeginBand(pointer, click: true);
            return true;
        }

        _press = pointer;
        _marqueeStart = _marqueeEnd = _lastMouse;

        // A press on a clip that is already selected is the start of moving it, not of a new selection: no marquee, no orbit, no deselect while it is dragged.
        // (Shift / Ctrl keep their meaning: add / remove from the selection. The Pin and Origin tools edit something else than the clips' position.)
        _pressBody = !pointer.Shift && !pointer.Ctrl && _tool is not (Tool.Pin or Tool.Origin) && _sel.Count > 0
            && PickAt(pointer.X, pointer.Y) is { } body && _sel.Contains(body);
        _mode = Mode.Pending;
        return true; // take the mouse until the button is released
    }

    private void OnMove(SurfacePointer pointer)
    {
        _navInputs++;
        Vector2 p = new(pointer.X, pointer.Y);
        Vector2 d = p - _lastMouse;
        _lastMouse = p;
        _lastPointer = pointer;
        _ctrlHeld = pointer.Ctrl;
        _shiftHeld = pointer.Shift;

        if (_textSelect != null)
        {
            TextDrag(pointer); // the mouse is selecting letters
            return;
        }

        if (_emitDrag != null)
        {
            DragEmitter(pointer); // the mouse is shaping an emitter
            return;
        }

        if (_poseDrag != null)
        {
            DragPose(pointer); // the mouse is turning a bone
            return;
        }

        switch (_mode)
        {
            case Mode.Orbit:
                _cam.Orbit(d.X, d.Y);
                Frame(cameraOnly: true); // the clips did not change: skip the scene rebuild, so the drag runs at full frame rate
                return;
            case Mode.Pan:
            case Mode.LeftPan:
                _cam.Pan(d.X, d.Y);
                Frame(cameraOnly: true);
                return;
            case Mode.Look:
                _cam.Look(d.X, d.Y);
                // Draw from here only when the last frame is a bit old; the display loop (OnAnimationFrame) draws the rest. Without this a fast mouse makes
                // hundreds of full frames a second, which starves the display loop and makes the WASD movement stutter.
                // (While the fly loop runs it draws every refresh and picks the new view direction up itself: a second frame here would just wait for the display too.)
                if (!_flyLoop && _clock.Elapsed.TotalSeconds - _drawAt >= MinMouseFrame)
                {
                    AdvanceFly();
                    Frame(cameraOnly: true);
                }
                return;
            case Mode.Zoom:
                _cam.Dolly(d.X - d.Y);
                Frame(cameraOnly: true);
                return;
            case Mode.Gizmo:
                UpdateDrag(pointer);
                Frame();
                return;
            case Mode.PathGrab:
                DragPathGrab(pointer);
                Frame();
                return;
            case Mode.PathModal:
                UpdatePathModal(pointer);
                Frame();
                return;
            case Mode.PathBand:
                DragPathBand(pointer);
                return;
            case Mode.Pending:
                if (_pressBody)
                {
                    if (Vector2.Distance(p, _marqueeStart) <= 4f)
                        return;
                    _pressBody = false;
                    // grab the selection where the press was, then follow the mouse (a free move in the plane facing the camera)
                    if (BeginDrag(3, _press, Tool.Move))
                    {
                        UpdateDrag(pointer);
                        Frame();
                        return;
                    }
                    // nothing could be grabbed: carry on as an ordinary press
                }
                // Unity: a left drag on empty space is the selection box (Shift / Ctrl keep their add / remove meaning); the camera moves with Alt or the other buttons
                if (Vector2.Distance(p, _marqueeStart) > 4f)
                    _mode = Mode.Marquee;
                if (_mode == Mode.Marquee)
                {
                    _marqueeEnd = p;
                    Frame();
                }
                return;
            case Mode.LeftOrbit:
                _cam.Orbit(d.X, d.Y);
                Frame(cameraOnly: true);
                return;
            case Mode.Marquee:
                _marqueeEnd = p;
                Frame();
                return;
            case Mode.Dead:
                return;
        }

        // hover: the toolbar button / gizmo handle under the mouse
        _hudOver = _hud.HitToolbar(pointer.X, pointer.Y, out HudButton? hover);
        _hudHover = hover;
        if (_particleMode)
            UpdateEmitterHover(pointer, hover != null); // the handle of an emitter under the mouse lights up
        if (_poseMode)
            UpdatePoseHover(pointer, hover != null); // the joint / ring under the mouse lights up
        if (_pathMode)
            UpdatePathHover(pointer, hover != null); // the point / handle under the mouse lights up, with the edit mode on or off
        bool pathEditing = _pathMode && _pathEdit;
        _hoverHandle = hover != null || pathEditing || (_pathMode && _pathHover != null) ? -1 : HitGizmo(pointer.X, pointer.Y);
    }

    private void OnRelease(SurfacePointer pointer)
    {
        _textSelect = null;
        if (_emitDrag != null)
            EndEmitterDrag(); // the emitter is written as ONE undo step
        if (_poseDrag != null)
            EndPoseDrag(); // the bone is written as ONE undo step (a keyframe when the stopwatch of its Rotation row is on)
        Mode mode = _mode;
        _mode = Mode.None;
        _pressBody = false;
        _lastPointer = pointer;
        _ctrlHeld = pointer.Ctrl;
        _shiftHeld = pointer.Shift;
        switch (mode)
        {
            case Mode.Gizmo:
                EndDrag(true);
                break;
            case Mode.PathGrab:
                EndPathGrab(pointer);
                break;
            case Mode.PathBand:
                _marqueeEnd = new Vector2(pointer.X, pointer.Y);
                EndPathBand(pointer);
                break;
            case Mode.Pending:
                ClickPick(pointer);
                break;
            case Mode.Marquee:
                _marqueeEnd = new Vector2(pointer.X, pointer.Y);
                MarqueePick(pointer);
                break;
        }
        _hoverHandle = -1;
    }

    private void OnCaptureLost()
    {
        _textSelect = null;
        AbortDrag();
        _mode = Mode.None;
    }

    private void OnLeave()
    {
        _hudHover = null;
        _hudOver = false;
        _hoverHandle = -1;
    }

    // Unity's Scene view: right button = look around (with W A S D / Q E = fly), Alt + right = zoom, middle = pan (Alt + left = orbit, see OnPress)
    private void OnButton(int button, bool down, SurfacePointer pointer)
    {
        if (down)
        {
            TakeKeyboard();
            _lastMouse = new Vector2(pointer.X, pointer.Y);
            if (_modal != ModalKind.None)
            {
                if (button == 1)
                    EndModal(false); // a right click cancels a running G / S / R (and does not start looking around)
                return;
            }
            if (_mode == Mode.None)
                _mode = button == 1 ? (pointer.Alt ? Mode.Zoom : Mode.Look) : Mode.Pan;
        }
        else if ((_mode is Mode.Look or Mode.Zoom && button == 1) || (_mode == Mode.Pan && button == 2))
        {
            _mode = Mode.None;
        }
    }

    // ---------------------------------------------------------------- selection ----------------------------------------------------------------

    private Item? PickAt(float x, float y)
    {
        (Vector3 o, Vector3 d) = _cam.Ray(x, y);
        Item? best = null;
        float bestDist = float.MaxValue;
        foreach (Item item in _items)
        {
            if (item.Clip.IsViewLocked)
                continue; // locked in the viewers: it cannot be picked, the click goes through it

            float dist;
            bool hit;
            if (item.IsCamera)
            {
                // the camera is picked by its body or its lens, within a few pixels of it, whatever the zoom (like a light's icon)
                hit = false;
                if (CameraToWorld() is { } toWorld)
                {
                    Vector3 apex = Vector3.Transform(Vector3.Zero, toWorld);
                    float s = 20f * IconPixel(apex, 0.15f / 20f);
                    Vector3 body = Vector3.Transform(new Vector3(0f, 0f, 1.2f * s), toWorld);
                    Vector2 mouse = new(x, y);
                    hit = (_cam.Project(apex) is { } atLens && Vector2.Distance(atLens, mouse) <= 18f) || (_cam.Project(body) is { } atBody && Vector2.Distance(atBody, mouse) <= 26f);
                }
                dist = Vector3.Distance(_cam.Eye, item.Pos) - 1000f; // in front of anything behind it: the camera must be clickable
            }
            else if (item.IsSpeaker)
            {
                // a speaker is a small icon on the screen: picked within a few pixels of its middle, whatever the zoom
                hit = _cam.Project(item.Pos) is { } atSpeaker && Vector2.Distance(atSpeaker, new Vector2(x, y)) <= 42f;
                dist = Vector3.Distance(_cam.Eye, item.Pos) - 1000f; // in front of anything behind it: the icon must be clickable
            }
            else if (item.IsLight)
            {
                // a light is a small icon on the screen: it is picked within a few pixels of it, whatever the zoom
                hit = SceneSettings.ShowLightIcons && _cam.Project(item.Pos) is { } at && Vector2.Distance(at, new Vector2(x, y)) <= 22f;
                dist = Vector3.Distance(_cam.Eye, item.Pos) - 1000f; // in front of anything behind it: the icon must be clickable
            }
            else if (IsPinned(item))
            {
                // A corner pinned clip is picked where it is DRAWN (the pinned quad / the bent box), so its deformed part can be selected and the part the pin pulled it away from cannot
                Vector3[] pins = PinCorners(item);
                hit = item.IsMesh ? SceneMath.RayHexahedron(o, d, pins, out dist) : SceneMath.RayQuadPoints(o, d, pins, out dist);
            }
            else if (item.IsMesh && !item.Sphere && ModelOf(item) is { } model)
            {
                // An imported model is picked by its REAL triangles, not by its bounding box: the box of a big model (a Minecraft map) covers everything that
                // stands in it, so the clips inside could never be clicked. (The box is used only while the model's hierarchy is still being built.)
                hit = MeshPicker.Raycast(model, item.Box, o, d, out dist);
            }
            else
            {
                hit = !item.IsMesh ? SceneMath.RayQuad(o, d, item.Box, out dist)
                    : item.Sphere ? SceneMath.RaySphere(o, d, item.Box, out dist)
                    : SceneMath.RayBox(o, d, item.Box, out dist);
            }
            if (!hit)
                continue;
            // Flat (2D) pictures all lie in the canvas plane, so their distances are equal up to rounding: within a small tolerance the one drawn LAST (the
            // topmost) wins, otherwise a picture lying under another one could never be picked and the choice between them would be noise
            float tolerance = 0.002f * MathF.Max(1f, _cam.Distance);
            bool better = best == null || dist < bestDist - tolerance || (dist <= bestDist + tolerance && !best.IsMesh && !item.IsMesh);
            if (better)
            {
                best = item;
                bestDist = dist;
            }
        }
        return best;
    }

    /// <summary>The imported model an item draws (null for a picture, a built-in shape or a light).</summary>
    private ModelData? ModelOf(Item item)
    {
        foreach (RenderItem r in _renderItems)
        {
            if (r.Model != null && r.Layer.Source.Clip.Id == item.Clip.Id && r.Layer.Source.Parents is not { Count: > 0 })
                return r.Model;
        }
        return null;
    }

    private static HashSet<int> CurrentSelection()
    {
        HashSet<int> ids = [];
        foreach (Clip clip in TimelineEditor.Clips.GetSelected())
            ids.Add(clip.Id);
        return ids;
    }

    /// <summary>Plain replaces the selection (never with nothing). Shift + click and Ctrl + click toggle the clip (like the reference), Shift + marquee adds, Ctrl + marquee toggles.</summary>
    private static HashSet<int> Combine(HashSet<int> picked, SurfacePointer press, bool click)
    {
        HashSet<int> initial = CurrentSelection();
        if (press.Ctrl || (click && press.Shift))
        {
            foreach (int id in picked)
            {
                if (!initial.Add(id))
                    initial.Remove(id);
            }
            return initial;
        }
        if (press.Shift)
        {
            initial.UnionWith(picked);
            return initial;
        }
        // Only the timeline (or a deselect key) clears the selection: a plain click / marquee on empty space keeps it, and so does a click on a selected clip
        if (picked.Count == 0 || (click && picked.IsSubsetOf(initial)))
            return initial;
        return picked;
    }

    private void ClickPick(SurfacePointer pointer)
    {
        HashSet<int> picked = [];
        if (PickAt(pointer.X, pointer.Y) is { } hit)
            picked.Add(hit.Clip.Id);
        SetSelection(Combine(picked, _press, click: true));
    }

    private void MarqueePick(SurfacePointer pointer)
    {
        Vector2 min = Vector2.Min(_marqueeStart, _marqueeEnd), max = Vector2.Max(_marqueeStart, _marqueeEnd);
        if (_tool == Tool.Pin && _sel.Count > 0)
        {
            // In the Pin tool the box selects PINS of the primary clip (Shift + drag); with Ctrl as well it adds them to the ones already selected
            Vector3[] pinPoints = PinCorners(_sel[0]);
            HashSet<int> boxed = [];
            for (int i = 0; i < pinPoints.Length; i++)
            {
                if (_cam.Project(pinPoints[i]) is { } sp && sp.X >= min.X && sp.X <= max.X && sp.Y >= min.Y && sp.Y <= max.Y)
                    boxed.Add(i);
            }
            if (boxed.Count > 0 || !_press.Ctrl)
            {
                if (_press.Ctrl)
                    _pinSet.UnionWith(boxed);
                else
                {
                    _pinSet.Clear();
                    _pinSet.UnionWith(boxed);
                }
                if (_pinSet.Count > 0 && !_pinSet.Contains(_pinSel))
                    _pinSel = _pinSet.Min();
            }
            return;
        }
        HashSet<int> picked = [];
        foreach (Item item in _items)
        {
            if (item.Clip.IsViewLocked)
                continue;

            Vector2 lo = new(float.MaxValue), hi = new(float.MinValue);
            bool any = false;
            foreach (Vector3 corner in ShapeCorners(item))
            {
                if (_cam.Project(corner) is not { } s)
                    continue;
                lo = Vector2.Min(lo, s);
                hi = Vector2.Max(hi, s);
                any = true;
            }
            if (any && hi.X >= min.X && lo.X <= max.X && hi.Y >= min.Y && lo.Y <= max.Y)
                picked.Add(item.Clip.Id);
        }
        SetSelection(Combine(picked, _press, click: false));
    }

    private void SelectAll()
    {
        HashSet<int> ids = [];
        foreach (Item item in _items)
        {
            if (!item.Clip.IsViewLocked)
                ids.Add(item.Clip.Id);
        }
        SetSelection(ids);
    }

    /// <summary>Makes exactly these clips the selection of the timeline (one engine change for all of them).</summary>
    private static void SetSelection(HashSet<int> result)
    {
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

    // ---------------------------------------------------------------- toolbar and keys ----------------------------------------------------------------

    private void SetTool(Tool tool)
    {
        AbortDrag();
        _tool = tool;
        _hoverHandle = -1;
    }

    private void ClickButton(HudButton button)
    {
        _hudMore = button == HudButton.More && !_hudMore; // the flyout of the hidden buttons: "more" toggles it, any other button closes it
        switch (button)
        {
            case HudButton.More: break;
            case HudButton.Move: SetTool(Tool.Move); break;
            case HudButton.Rotate: SetTool(Tool.Rotate); break;
            case HudButton.Scale: SetTool(Tool.Scale); break;
            case HudButton.Pin: SetTool(_tool == Tool.Pin ? Tool.Move : Tool.Pin); break;
            case HudButton.Origin: SetTool(_tool == Tool.Origin ? Tool.Move : Tool.Origin); break;
            case HudButton.Pivot: TogglePivot(); break;
            case HudButton.Space: _local = !_local; break;
            case HudButton.Text:
                if (!_textMode)
                    SetParticleMode(false);
                SetTextMode(!_textMode);
                break;
            case HudButton.Particle: SetParticleMode(!_particleMode); break;
            case HudButton.Pose: SetPoseMode(!_poseMode); break;
            case HudButton.Path: PathMode = !PathMode; break;
            case HudButton.PhysicsStart: SceneSettings.ShowPhysicsStart = !SceneSettings.ShowPhysicsStart; _needFull = true; break; // draw the world again with / without the physics
            case HudButton.Snap: _snap = !_snap; break;
            case HudButton.SnapOptions: SceneSettingsWindow.Instance.Toggle(SceneViewerWindow.Instance.Handle); break; // the snap steps live in the Scene Settings window now
            case HudButton.MoveDown: _snapMove = Step(MoveLadder, _snapMove, -1); break;
            case HudButton.MoveUp: _snapMove = Step(MoveLadder, _snapMove, 1); break;
            case HudButton.RotateDown: _snapRotate = Step(RotateLadder, _snapRotate, -1); break;
            case HudButton.RotateUp: _snapRotate = Step(RotateLadder, _snapRotate, 1); break;
            case HudButton.ScaleDown: _snapScale = Step(ScaleLadder, _snapScale, -1); break;
            case HudButton.ScaleUp: _snapScale = Step(ScaleLadder, _snapScale, 1); break;
        }
    }

    private void TogglePivot()
    {
        _median = !_median;
        ResetGroupBox();
    }

    /// <summary>A key pressed in the scene viewer's window. True = it was a shortcut of this viewer.</summary>
    private Avalonia.Threading.DispatcherTimer? _rtBenchTimer;

    /// <summary>F8: runs the ray traced sun benchmark. The GPU timing only arrives with frames, so this redraws the scene by itself (same camera) until the benchmark is done.</summary>
    private void StartRtBench()
    {
        if (_rtBenchTimer != null)
            return;
        bool armed = false;
        _surface.WithRenderer(r =>
        {
            r.StartRtBench();
            armed = r.RtBenchActive;
        });
        if (!armed)
            return;
        SparkyLogger.Log("Benchmark of the ray traced sun: keep the camera still (about 40 seconds). The result lines appear in the logger's Shadows group.", "perf", "Shadows");
        _rtBenchTimer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(4) };
        _rtBenchTimer.Tick += (_, _) =>
        {
            bool active = false;
            _surface.WithRenderer(r =>
            {
                r.Redraw();
                active = r.RtBenchActive;
            });
            if (!active)
            {
                _rtBenchTimer?.Stop();
                _rtBenchTimer = null;
            }
        };
        _rtBenchTimer.Start();
    }

    private Avalonia.Threading.DispatcherTimer? _shadowAbTimer;

    /// <summary>F9: one shadow cost A/B probe (shadows Off ~1 s, depth pre pass only ~1 s, then back). It gives the [ShadowCost] block of the logger's ShadowPerformance group its Off baseline.
    /// The GPU timing only arrives with frames, so this redraws the scene by itself (same camera) until the probe is done. Nothing in Scene Settings changes.</summary>
    private void StartShadowAb()
    {
        if (_shadowAbTimer != null)
            return;
        bool armed = false;
        _surface.WithRenderer(r =>
        {
            r.StartShadowAb();
            armed = r.ShadowAbActive;
        });
        if (!armed)
            return;
        _shadowAbTimer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(4) };
        _shadowAbTimer.Tick += (_, _) =>
        {
            bool active = false;
            _surface.WithRenderer(r =>
            {
                r.Redraw();
                active = r.ShadowAbActive;
            });
            if (!active)
            {
                _shadowAbTimer?.Stop();
                _shadowAbTimer = null;
            }
        };
        _shadowAbTimer.Start();
    }

    public bool HandleKey(Key key, KeyModifiers modifiers)
    {
        SyncModifiers(key, modifiers, down: true);
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift)
        {
            RefreshDrag(); // the snap / the Origin tool's point snapping changes with the key, even when the mouse stands still
            return false;
        }

        // A G / S / R is running: its keys come first (Enter / Space confirm, Esc cancels, X / Y / Z pick the axis)
        if (_modal != ModalKind.None && HandleModalKey(key, modifiers))
            return true;

        // Undo / redo: the same history as the timeline (Ctrl + Z / Ctrl + Shift + Z). The scene viewer is an owned window, and the global ShortcutManager
        // skips owned windows, so these keys have to be handled here.
        if (modifiers.HasFlag(KeyModifiers.Control) && !modifiers.HasFlag(KeyModifiers.Alt) && key == Key.Z)
        {
            // History must never rewrite the clips underneath a live preview (a gizmo drag, a marquee, an orbit): consume the key and do nothing
            if (_mode == Mode.None && _drag == null)
            {
                ITimelineCommands timeline = global::SparkyEdit.TimelinePanel.Features.TimelineCommands.Instance;
                if (modifiers.HasFlag(KeyModifiers.Shift))
                    timeline.Redo();
                else
                    timeline.Undo();
                _needFull = true; // what the clips look like now is not what was drawn: draw the world again
            }
            return true;
        }
        // Motion Path tool: B / W / E / Delete / Ctrl + A / Esc act on the path's points (never on the clips)
        // (not while the right button is held: that is flying, and W / E must fly the camera, not toggle corners / path editing)
        if (_pathMode && _mode != Mode.Look && HandlePathKey(key, modifiers))
            return true;

        if (modifiers.HasFlag(KeyModifiers.Control) && key == Key.A)
        {
            SelectAll();
            return true;
        }
        if (key == Key.L && modifiers == (KeyModifiers.Control | KeyModifiers.Shift)) // the log window (this viewer is its own window, so the editor's shortcut does not reach it)
        {
            SparkyLogger.ToggleWindow();
            return true;
        }
        if ((modifiers & (KeyModifiers.Control | KeyModifiers.Alt)) != 0)
            return false;

        if (key == Key.F3) // show / hide the fps and shadow time counters
        {
            ToggleStats();
            return true;
        }

        if (key == Key.F9) // shadow cost A/B probe: gives the logger's [ShadowCost] block its Off baseline (~3 s, camera still)
        {
            StartShadowAb();
            return true;
        }

        if (key == Key.F8) // benchmark: detailed performance log in the "Benchmark" group of the SparkyLogger (F8 again cancels)
        {
            ToggleBenchmark();
            return true;
        }

        // Blender's G / S / R: grab, scale, rotate the selection with the mouse (see SceneViewerPanelControl.Modal.cs). S stays "fly back" while the right button is held.
        if (key is Key.G or Key.S or Key.R && !modifiers.HasFlag(KeyModifiers.Shift) && _mode != Mode.Look && _drag == null && !_textMode)
        {
            ModalKind kind = key == Key.G ? ModalKind.Grab : key == Key.S ? ModalKind.Scale : ModalKind.Rotate;
            if (BeginModal(kind))
                return true;
            if (key != Key.S)
                return true; // (nothing to transform: G and R do nothing; S still flies)
        }

        switch (key)
        {
            case Key.M: // the Motion Path tool (the camera viewer's K)
                PathMode = !PathMode;
                return true;
            // W A S D fly the camera (Q / E: down / up); the movement itself happens every display frame while the keys are held (see Fly)
            case Key.W:
            case Key.A:
            case Key.S:
            case Key.D:
                _fly.Add(key);
                return true;
            // Q / E fly down / up while the right button is held (Look), otherwise tool keys: Q = Move, E = Rotate, R = Scale
            case Key.Q:
            case Key.E:
                if (_mode == Mode.Look)
                {
                    _fly.Add(key);
                    return true;
                }
                SetTool(key == Key.Q ? Tool.Move : Tool.Rotate);
                return true;
            case Key.Delete:
            case Key.Back:
                // never rewrite the clips underneath a live preview (a gizmo drag, a marquee, an orbit)
                if (_mode == Mode.None && _drag == null && _sel.Count > 0)
                {
                    ((global::SparkyEdit.TimelinePanel.IClipCommands)global::SparkyEdit.TimelinePanel.Features.ClipCommands.Instance).Delete();
                    _needFull = true;
                }
                return true;
            case Key.D1:
            case Key.NumPad1: SetTool(Tool.Move); return true;
            case Key.D2:
            case Key.NumPad2: SetTool(Tool.Rotate); return true;
            case Key.D3:
            case Key.NumPad3: SetTool(Tool.Scale); return true;
            case Key.C: SetTool(_tool == Tool.Pin ? Tool.Move : Tool.Pin); return true;
            case Key.O: SetTool(_tool == Tool.Origin ? Tool.Move : Tool.Origin); return true;
            case Key.P: TogglePivot(); return true;
            case Key.X: _local = !_local; return true;
            case Key.T:
                if (!_textMode)
                    SetParticleMode(false);
                SetTextMode(!_textMode);
                return true;
            case Key.J: SetParticleMode(!_particleMode); return true; // the Particle mode (the camera viewer's J)
            case Key.H: SetPoseMode(!_poseMode); return true; // the Pose mode
            case Key.F: FocusSelection(); return true;
            // L saves the camera pose, K goes back to it (to measure performance from exactly the same view after the camera was moved by accident)
            case Key.L: SaveNavPose(); return true;
            case Key.K: RestoreNavPose(); return true;
            case Key.Escape:
                if (_drag != null || _emitDrag != null || _poseDrag != null)
                    AbortDrag();
                else if (_poseMode)
                {
                    if (!ClearPoseBone())
                        SetPoseMode(false); // Esc: first the bone is deselected, then Pose mode is left
                }
                else if (_particleMode)
                    SetParticleMode(false); // Esc leaves Particle mode first
                else
                    SetSelection([]);
                return true;
        }
        return false;
    }

    /// <summary>A key released in the scene viewer's window.</summary>
    public void HandleKeyUp(Key key, KeyModifiers modifiers)
    {
        SyncModifiers(key, modifiers, down: false);
        _fly.Remove(key);
        if (key == Key.W)
            _pathCornerKeyDown = false;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift)
            RefreshDrag();
    }

    /// <summary>The window lost the keyboard (another window came on top, the viewer closed): no key is held any more.</summary>
    public void ReleaseKeys()
    {
        _fly.Clear();
        _pathCornerKeyDown = false;
        bool changed = _ctrlHeld || _shiftHeld;
        _ctrlHeld = _shiftHeld = false;
        if (changed)
            RefreshDrag();
    }

    private void SyncModifiers(Key key, KeyModifiers modifiers, bool down)
    {
        bool ctrl = modifiers.HasFlag(KeyModifiers.Control), shift = modifiers.HasFlag(KeyModifiers.Shift);
        if (key is Key.LeftCtrl or Key.RightCtrl)
            ctrl = down;
        if (key is Key.LeftShift or Key.RightShift)
            shift = down;
        _ctrlHeld = ctrl;
        _shiftHeld = shift;
    }

    /// <summary>Works the drag in progress out again with the keys as they are now (Ctrl flips the snap, Shift snaps the origin) without waiting for the mouse to move.</summary>
    private void RefreshDrag()
    {
        if (_drag == null || _mode != Mode.Gizmo)
            return;
        UpdateDrag(_lastPointer);
        Frame();
    }

    /// <summary>The wheel: dolly towards the orbit point, or - while the right button is held - the fly speed.</summary>
    private void OnWheel(float notches)
    {
        _navInputs++;
        if (_mode == Mode.Look)
            _flySpeed = Math.Clamp(_flySpeed * MathF.Pow(1.2f, notches), 0.1f, 10f);
        else
            _cam.Zoom(notches);
        Frame(cameraOnly: true);
    }

    /// <summary>
    /// One step of the WASD flight for the real time that passed since the previous step. Call it right before drawing a frame. True while the camera
    /// is moving (keys down, or still gliding to a stop after they went up). Moves the camera (and with it the point it orbits) along the view with W / S,
    /// sideways with A / D, down / up with Q / E, only while the right button is held (like Unity). Faster when the camera is far away, Shift = fast,
    /// the wheel sets the speed.
    /// </summary>
    private bool AdvanceFly()
    {
        double now = _clock.Elapsed.TotalSeconds;
        float dt = (float)Math.Clamp(now - _flyAt, 0.0, 0.05); // a hiccup of the UI thread must not throw the camera across the scene
        _flyAt = now;

        if (_mode != Mode.Look || _drag != null)
        {
            _flyVel = Vector3.Zero;
            return false;
        }

        Vector3 wish = Vector3.Zero; // the velocity the keys ask for
        if (_fly.Count > 0)
        {
            Matrix4x4 v = _cam.View;
            Vector3 forward = _cam.Forward, right = new(v.M11, v.M21, v.M31);
            Vector3 move = Vector3.Zero;
            if (_fly.Contains(Key.W)) move += forward;
            if (_fly.Contains(Key.S)) move -= forward;
            if (_fly.Contains(Key.D)) move += right;
            if (_fly.Contains(Key.A)) move -= right;
            if (_fly.Contains(Key.E)) move += Vector3.UnitY;
            if (_fly.Contains(Key.Q)) move -= Vector3.UnitY;
            if (move.LengthSquared() >= 1e-6f)
            {
                float speed = MathF.Max(0.6f, _cam.Distance) * (_shiftHeld ? 2.7f : 0.9f) * _flySpeed;
                wish = Vector3.Normalize(move) * speed;
            }
        }

        // ease the velocity towards the wanted one (exponential, so it feels the same at any frame rate)
        _flyVel += (wish - _flyVel) * (1f - MathF.Exp(-dt / FlyEase));
        if (wish == Vector3.Zero && _flyVel.LengthSquared() < 1e-5f)
        {
            _flyVel = Vector3.Zero;
            return false;
        }

        // No limit on how far the camera may fly from the origin (it used to be clamped to +-80 units): only a guard against a non-finite value
        Vector3 flown = _cam.Target + _flyVel * dt;
        if (float.IsFinite(flown.X) && float.IsFinite(flown.Y) && float.IsFinite(flown.Z))
            _cam.Target = flown;
        return true;
    }

    // The saved navigation pose (L / K) lives in SceneSettings (scene-settings.json): it survives closing the viewer and restarting the application.

    private void SaveNavPose()
    {
        SceneSettings.SavePose(new ScenePose(_cam.Target.X, _cam.Target.Y, _cam.Target.Z, _cam.Yaw, _cam.Pitch, _cam.Distance));
        SparkyLogger.Log("Scene viewer: camera pose saved (K goes back to it).", "perf", "Shadows");
    }

    private void RestoreNavPose()
    {
        if (SceneSettings.SavedPose is not { } pose)
        {
            SparkyLogger.Log("Scene viewer: no camera pose saved yet (press L first).", "perf", "Shadows");
            return;
        }
        if (_drag != null)
            return; // never move the camera under a gizmo drag
        _cam.Target = new Vector3(pose.TargetX, pose.TargetY, pose.TargetZ);
        _cam.Yaw = pose.Yaw;
        _cam.Pitch = Math.Clamp(pose.Pitch, -1.55f, 1.55f);
        _cam.Distance = Math.Clamp(pose.Distance, 0.15f, SceneCamera.MaxDistance);
        _flyVel = Vector3.Zero; // stop any glide, or the camera would drift away from the pose again
        _fly.Clear();
        Frame(cameraOnly: true);
    }

    private void FocusSelection()
    {
        if (FocusCloud())
            return; // a video clip with a solved camera: the camera of the video / the whole cloud (see SceneViewerPanelControl.Cloud.cs)
        List<Item> from = _sel.Count > 0 ? _sel : _items;
        List<Vector3> points = [];
        foreach (Item item in from)
            points.AddRange(ShapeCorners(item));
        if (points.Count == 0)
        {
            _cam.Focus(Vector3.Zero, (float)_canvasWorldW / 2f);
            return;
        }
        Vector3 centre = SceneMath.Median(points);
        float radius = points.Max(p => Vector3.Distance(p, centre));

        // Two modes, like Unity: F frames the selection close; F again (while the camera is still where the last F put it) backs off to a far view,
        // and the next F is close again. Moving the camera or changing the selection starts over with close.
        bool again = _focusAt is { } last
            && Vector3.Distance(last.Target, _cam.Target) < 1e-3f
            && MathF.Abs(last.Distance - _cam.Distance) < 1e-3f
            && Vector3.Distance(last.Centre, centre) < 1e-3f;
        _focusFar = again && !_focusFar;
        _cam.Focus(centre, radius, _focusFar ? 4.5f : 1.25f);
        _focusAt = (_cam.Target, _cam.Distance, centre);
    }

    private bool _focusFar;
    private (Vector3 Target, float Distance, Vector3 Centre)? _focusAt;

    // ---------------------------------------------------------------- gizmo drags ----------------------------------------------------------------

    /// <summary>
    /// Starts a drag of <paramref name="tool"/>'s handle <paramref name="handle"/> (ids: see BuildGizmo). The Move tool with handle 3 is also how a selected clip is
    /// dragged by its body, whatever tool is active.
    /// </summary>
    private bool BeginDrag(int handle, SurfacePointer pointer, Tool tool, bool modal = false)
    {
        EffectRef transform = EffectRegistry.Transform.Ref;
        (Vector3 o, Vector3 dir) = _cam.Ray(pointer.X, pointer.Y);

        List<Item> items;
        string key;
        GizmoFrame g;
        if (tool == Tool.Pin)
        {
            Item primary = _sel[0];
            IReadOnlyList<string> keys = CornerPin.KeysFor(primary.Clip.Type);
            if (PinGizmo() is not { } pinFrame)
                return false;
            items = [primary];
            List<int> selectedPins = SelectedPins(primary);
            key = keys[AnchorPin(primary, selectedPins)]; // handle 0..2 = the arrows of the selected pin(s), 3 = free in the screen plane
            g = pinFrame;
        }
        else
        {
            if (Gizmo() is not { } frame)
                return false;
            g = frame;
            items = [.. _sel];
            key = tool switch { Tool.Move => "position", Tool.Rotate => "rotation", Tool.Origin => "anchor", _ => "scale" };
        }

        Dictionary<int, ParamValue> starts = [];
        foreach (Item item in items)
            starts[item.Clip.Id] = ClipEffects.Get(item.Clip.Effects, transform, key, item.Local);

        // The Origin tool moves the Anchor Point AND the Position (so the picture stays where it is): it needs the Position of every clip as a companion
        bool companion = (tool is Tool.Rotate or Tool.Scale && _median && items.Count > 1) || tool == Tool.Origin;
        Drag drag = new() { Tool = tool, Handle = handle, G = g, Items = items, Starts = starts, Companion = companion, StartMouse = new Vector2(pointer.X, pointer.Y), Modal = modal };
        if (modal)
        {
            // G / S / R: Rotate and Scale are measured round the gizmo on the SCREEN (like Blender), not along a ring or an arrow
            Vector2 mouse0 = new(pointer.X, pointer.Y);
            drag.ModalCenter = _cam.Project(g.Origin) ?? (mouse0 - new Vector2(120f, 0f));
            Vector2 offset0 = mouse0 - drag.ModalCenter;
            drag.ModalStartDistance = offset0.Length();
            drag.ModalLastAngle = MathF.Atan2(offset0.Y, offset0.X);
        }
        foreach (Item item in items)
        {
            drag.StartWorld[item.Clip.Id] = item.Pos;
            drag.StartRot[item.Clip.Id] = item.Rot;
            if (companion)
                drag.PosStarts[item.Clip.Id] = ClipEffects.Get(item.Clip.Effects, transform, "position", item.Local);
            if (tool == Tool.Origin)
            {
                drag.ScaleParams[item.Clip.Id] = ClipEffects.Get(item.Clip.Effects, transform, "scale", item.Local);
                drag.RotParams[item.Clip.Id] = ClipEffects.Get(item.Clip.Effects, transform, "rotation", item.Local);
            }
        }

        // measure the mouse against what it grabbed (the Origin tool moves like the Move tool)
        Tool measure = tool == Tool.Origin ? Tool.Move : tool;
        bool ok = true;
        switch (measure)
        {
            case Tool.Move when handle < 3:
            case Tool.Scale when handle < 3:
                if (modal && measure == Tool.Scale)
                    break; // a G / S / R scales by the distance on the screen, there is no arrow to be measured against
                ok = SceneMath.LineParam(g.Origin, g.Axes[handle], o, dir, out drag.T0);
                if (measure == Tool.Scale)
                    ok &= MathF.Abs(drag.T0) > 0.02f;
                break;
            case Tool.Move when handle >= PlaneIdBase:
            {
                // a square between the arrows: the mouse moves on the plane through the gizmo that has the third axis as its normal
                Vector3 normal = g.Axes[handle - PlaneIdBase];
                drag.PlaneNormal = normal;
                ok = SceneMath.RayPlane(o, dir, g.Origin, normal, out Vector3 planeGrab);
                drag.Grab = planeGrab - g.Origin;
                break;
            }
            case Tool.Move:
                ok = SceneMath.RayPlane(o, dir, g.Origin, _cam.Forward, out Vector3 grab);
                drag.Grab = grab - g.Origin;
                break;
            case Tool.Rotate:
                ok = SceneMath.RayPlane(o, dir, g.Origin, _cam.Forward, out Vector3 rotStart);
                drag.RotStart = rotStart - g.Origin;
                if (ok && handle != 3 && !modal)
                    ok = PrepareRingDrag(drag, g, handle, new Vector2(pointer.X, pointer.Y));
                break;
            case Tool.Pin:
                Item pin = items[0];
                Vector3 pinStart = g.Origin; // the selected pin, or the middle of the selected pins
                drag.PinStart = pinStart;
                {
                    Vector3[] allPins = PinCorners(pin);
                    IReadOnlyList<string> pinKeys = CornerPin.KeysFor(pin.Clip.Type);
                    List<int> chosen = SelectedPins(pin);
                    drag.PinAnchor = AnchorPin(pin, chosen);
                    foreach (int i in chosen)
                    {
                        drag.PinStarts[i] = allPins[i];
                        drag.PinParams[i] = ClipEffects.Get(pin.Clip.Effects, transform, pinKeys[i], pin.Local);
                    }
                }
                if (CornerPin.HasDepth(pin.Clip.Type))
                {
                    drag.PlanePoint = pinStart;
                    drag.PlaneNormal = _cam.Forward;
                }
                else
                {
                    drag.PlanePoint = Vector3.Transform(Vector3.Zero, pin.Box);
                    drag.PlaneNormal = Vector3.Normalize(Vector3.Cross(Vector3.TransformNormal(Vector3.UnitX, pin.Box), Vector3.TransformNormal(Vector3.UnitY, pin.Box)));
                }
                ok = Matrix4x4.Invert(pin.Box, out drag.InvBox);
                if (ok)
                {
                    if (handle < 3)
                    {
                        ok = SceneMath.LineParam(g.Origin, g.Axes[handle], o, dir, out drag.T0);
                    }
                    else
                    {
                        ok = SceneMath.RayPlane(o, dir, drag.PlanePoint, drag.PlaneNormal, out Vector3 pinGrab);
                        drag.Grab = pinGrab - pinStart;
                    }
                }
                break;
        }
        if (!ok)
            return false;

        // An axis stretch of a clip that is turned against the axis cannot be written as Scale alone (it would need a shear): its Corner Pin points carry it.
        // They are worked out from the corners as they are drawn NOW, so they are read before the scrub session starts.
        if (tool == Tool.Scale && handle < 3)
        {
            foreach (Item item in items)
            {
                if (Matrix4x4.Invert(item.Box, out Matrix4x4 inverse))
                {
                    drag.StartCorners[item.Clip.Id] = PinCorners(item);
                    drag.StartInvBox[item.Clip.Id] = inverse;
                    drag.RotParams[item.Clip.Id] = ClipEffects.Get(item.Clip.Effects, transform, "rotation", item.Local);
                }
            }
        }

        // The same session the Effect Controls panel uses while a field is dragged: nothing is written to the clips until release (one undo step)
        Commands.BeginScrub([.. items.Select(i => i.Clip)], transform, key);
        if (SessionManager.Instance.Current is not EffectScrubSession)
            return false;

        _originSnap = -1;
        _drag = drag;
        _mode = Mode.Gizmo;
        return true;
    }

    /// <summary>
    /// Works out how a ring turns under the mouse, from the spot of the ring that was grabbed: the way that spot moves on the screen when the ring turns, and how
    /// fast (pixels per radian). Whether the ring faces the screen or stands edge-on, dragging along it at the grabbed spot turns it, with the spot following the mouse.
    /// </summary>
    private bool PrepareRingDrag(Drag drag, GizmoFrame g, int handle, Vector2 mouse)
    {
        Vector3 axis = handle == 4 ? Vector3.Normalize(_cam.Eye - g.Origin) : g.Axes[handle];
        drag.RotAxis = axis;

        // the grabbed spot: the point of the drawn ring nearest to the mouse
        Vector3? grab = null;
        float best = float.MaxValue;
        foreach (RotateRing ring in RotateRings(g))
        {
            if (ring.Id != handle)
                continue;
            for (int i = 0; i + 1 < ring.Points.Length; i++)
            {
                if (_cam.Project(ring.Points[i]) is not { } a || _cam.Project(ring.Points[i + 1]) is not { } b)
                    continue;
                Vector2 ab = b - a;
                float len2 = ab.LengthSquared();
                float u = len2 > 1e-6f ? Math.Clamp(Vector2.Dot(mouse - a, ab) / len2, 0f, 1f) : 0f;
                float dist = Vector2.Distance(mouse, a + ab * u);
                if (dist < best)
                {
                    best = dist;
                    grab = Vector3.Lerp(ring.Points[i], ring.Points[i + 1], u);
                }
            }
        }
        if (grab is not { } spot)
            return false;

        Vector3 radial = spot - g.Origin;
        float radius = radial.Length();
        if (radius < 1e-6f)
            return false;
        Vector3 tangent = Vector3.Normalize(Vector3.Cross(axis, radial)); // the way the spot moves for a positive turn
        float step = radius * 0.05f;
        if (_cam.Project(spot) is not { } s0 || _cam.Project(spot + tangent * step) is not { } s1)
            return false;

        Vector2 move = s1 - s0;
        float ringPixels = radius / MathF.Max(1e-6f, _cam.WorldPerPixel(g.Origin));
        // where the spot hardly moves on the screen (it goes towards or away from the camera) the speed is held at a floor, so the ring never spins wildly
        drag.RotPxPerRad = MathF.Max(move.Length() / step * radius, 0.35f * ringPixels);
        drag.RotDir = move.Length() > 1e-4f ? Vector2.Normalize(move) : Vector2.UnitX;
        return true;
    }

    // ---- snapping always follows the WORLD grid (never the object's own axes, whatever the Space button says) ----

    private static float Comp(Vector3 v, int k) => k == 0 ? v.X : k == 1 ? v.Y : v.Z;

    private static Vector3 WithComp(Vector3 v, int k, float value) => k == 0 ? v with { X = value } : k == 1 ? v with { Y = value } : v with { Z = value };

    /// <summary>The world axis (0 = X, 1 = Y, 2 = Z) a direction points along the most.</summary>
    private static int DominantAxis(Vector3 dir)
    {
        float ax = MathF.Abs(dir.X), ay = MathF.Abs(dir.Y), az = MathF.Abs(dir.Z);
        return ax >= ay && ax >= az ? 0 : ay >= az ? 1 : 2;
    }

    private static Vector3 SnapToWorld(Vector3 point, float unit)
        => new(MathF.Round(point.X / unit) * unit, MathF.Round(point.Y / unit) * unit, MathF.Round(point.Z / unit) * unit);

    /// <summary>
    /// Moving along an arrow (a world axis, or an object's own axis in Local space): the distance is chosen so the point lands on a line of the world grid
    /// of the world axis the arrow follows the most. For a world arrow this is exactly "the coordinate is a multiple of the step".
    /// </summary>
    private static float SnapAlongAxis(Vector3 origin, Vector3 axis, float dt, float unit)
    {
        int w = DominantAxis(axis);
        float a = Comp(axis, w);
        if (MathF.Abs(a) < 1e-4f)
            return dt;
        float start = Comp(origin, w);
        float target = MathF.Round((start + a * dt) / unit) * unit;
        return (target - start) / a;
    }

    /// <summary>
    /// Moving inside a plane: the two world coordinates that are free on the plane (the third is the one the normal points along the most) go to the world grid,
    /// and the third follows from the plane so the point stays on it.
    /// </summary>
    private static Vector3 SnapOnPlane(Vector3 origin, Vector3 delta, Vector3 normal, float unit)
    {
        int dropped = DominantAxis(normal);
        float nd = Comp(normal, dropped);
        if (MathF.Abs(nd) < 1e-4f)
            return delta;
        Vector3 p = origin + delta;
        float along = 0f;
        for (int k = 0; k < 3; k++)
        {
            if (k == dropped)
                continue;
            float snapped = MathF.Round(Comp(p, k) / unit) * unit;
            p = WithComp(p, k, snapped);
            along += Comp(normal, k) * (snapped - Comp(origin, k));
        }
        p = WithComp(p, dropped, Comp(origin, dropped) - along / nd);
        return p - origin;
    }

    private void UpdateDrag(SurfacePointer pointer)
    {
        if (_drag is not { } dr)
            return;
        if (!dr.Moved && Vector2.Distance(new Vector2(pointer.X, pointer.Y), dr.StartMouse) > 2f)
            dr.Moved = true;
        (Vector3 o, Vector3 dir) = _cam.Ray(pointer.X, pointer.Y);
        bool snap = _snap ^ _ctrlHeld; // Ctrl turns the snapping the other way round (_ctrlHeld follows the mouse messages and the key events)
        GizmoFrame g = dr.G;
        bool any3D = dr.Items.Any(i => i.ThreeD);
        Components positionMask = Components.X | Components.Y | (any3D ? Components.Z : Components.None);
        Dictionary<int, ParamValue> values = [];
        Dictionary<int, ParamValue>? positions = dr.Companion ? [] : null;
        Components mask = Components.X | Components.Y | Components.Z;

        switch (dr.Tool)
        {
            case Tool.Move:
            case Tool.Origin:
                {
                    float unit = MathF.Max(1e-4f, _snapMove);
                    Vector3 delta;
                    if (dr.Handle < 3)
                    {
                        if (!SceneMath.LineParam(g.Origin, g.Axes[dr.Handle], o, dir, out float t))
                            return;
                        float dt = t - dr.T0;
                        if (snap)
                            dt = SnapAlongAxis(g.Origin, g.Axes[dr.Handle], dt, unit); // the grid is the WORLD's, even when the arrow is one of the object's own (Local) axes
                        delta = g.Axes[dr.Handle] * dt;
                    }
                    else if (dr.Handle >= PlaneIdBase)
                    {
                        // a square between two arrows: free on that plane, snapped to the world grid (the plane itself may be an object's own, Local, plane)
                        if (!SceneMath.RayPlane(o, dir, g.Origin, dr.PlaneNormal, out Vector3 planeHit))
                            return;
                        delta = planeHit - g.Origin - dr.Grab;
                        if (snap)
                            delta = SnapOnPlane(g.Origin, delta, dr.PlaneNormal, unit);
                    }
                    else
                    {
                        if (!SceneMath.RayPlane(o, dir, g.Origin, _cam.Forward, out Vector3 hit))
                            return;
                        delta = hit - g.Origin - dr.Grab;
                        if (snap)
                            delta = SnapToWorld(g.Origin + delta, unit) - g.Origin; // the world grid, not steps counted from where the object stood
                    }

                    if (dr.Tool == Tool.Origin)
                    {
                        // Shift: the pivot jumps to the nearest corner / edge middle / face centre / centre of the first clip (on the screen)
                        _originSnap = -1;
                        if (_shiftHeld)
                        {
                            Item first = dr.Items[0];
                            Vector3[] points = OriginSnapPoints(first);
                            int nearest = NearestPoint(points, new Vector2(pointer.X, pointer.Y), OriginSnapHidden(first, points));
                            if (nearest >= 0)
                            {
                                _originSnap = nearest;
                                delta = points[nearest] - dr.StartWorld[first.Clip.Id];
                            }
                        }

                        // the pivot moves by delta in the world; the Position moves with it so the picture stays where it is
                        foreach (Item item in dr.Items)
                        {
                            int id = item.Clip.Id;
                            bool flat = !item.ThreeD;
                            ParamValue anchorStart = dr.Starts[id];
                            if (!Matrix4x4.Invert(ViewerMath.ScaleRotationMatrix(dr.ScaleParams[id], dr.RotParams[id], flat), out Matrix4x4 inverse))
                            {
                                values[id] = anchorStart; // scaled to nothing: no way to tell where a point of the layer is
                                positions![id] = dr.PosStarts[id];
                                continue;
                            }
                            Vector3 startAnchor = ViewerMath.AnchorToLayer(anchorStart, item.LayerW, item.LayerH, flat);
                            Vector3 newAnchor = startAnchor + Vector3.TransformNormal(delta, inverse);
                            values[id] = ViewerMath.LayerToAnchor(newAnchor, anchorStart, item.LayerW, item.LayerH, flat);
                            positions![id] = PositionOf(item, dr.StartWorld[id] + delta, dr.PosStarts[id]);
                        }
                        mask = positionMask;
                        break;
                    }

                    foreach (Item item in dr.Items)
                        values[item.Clip.Id] = PositionOf(item, dr.StartWorld[item.Clip.Id] + delta, dr.Starts[item.Clip.Id]);
                    mask = positionMask;
                    break;
                }

            case Tool.Rotate:
                {
                    // A ring turns by how far the mouse has been slid along it at the spot that was grabbed (see PrepareRingDrag), so it can be pulled on and on without ever
                    // going round it. The free rotation (the grey circle) is three.js TransformControls': the mouse is followed on the plane through the gizmo that faces the camera.
                    bool onPlane = SceneMath.RayPlane(o, dir, g.Origin, _cam.Forward, out Vector3 hit);
                    if (!onPlane && dr.Handle == 3)
                        return;
                    Vector3 pointEnd = hit - g.Origin;
                    Vector3 offset = pointEnd - dr.RotStart;
                    Vector3 eye = Vector3.Normalize(_cam.Eye - g.Origin);
                    float speed = 20f / MathF.Max(1e-6f, Vector3.Distance(_cam.Eye, g.Origin));
                    Vector3 axis = Vector3.UnitY;
                    float angle = 0f;
                    if (dr.Modal)
                    {
                        // R: the angle the mouse has gone round the object on the screen, about the view axis (or the axis X / Y / Z picked)
                        ModalRotation(dr, pointer, out axis, out angle);
                    }
                    else if (dr.Handle == 3)
                    {
                        // free rotation: around the axis the mouse moves across
                        if (offset.LengthSquared() > 1e-12f)
                        {
                            axis = Vector3.Normalize(Vector3.Cross(offset, eye));
                            angle = Vector3.Dot(offset, Vector3.Cross(axis, eye)) * speed;
                        }
                    }
                    else
                    {
                        // a ring: the way the mouse goes along the ring at the spot that was grabbed (fixed at the press, so it never runs out) is the way it turns
                        axis = dr.RotAxis;
                        angle = Vector2.Dot(new Vector2(pointer.X, pointer.Y) - dr.StartMouse, dr.RotDir) / dr.RotPxPerRad;
                    }
                    float rotUnit = MathF.Max(0.01f, _snapRotate) * SceneMath.Deg2Rad;
                    float total = snap ? MathF.Round(angle / rotUnit) * rotUnit : angle;
                    Matrix4x4 r = Matrix4x4.CreateFromAxisAngle(axis, total);
                    _dragRot = r; // the group box turns with the group

                    foreach (Item item in dr.Items)
                    {
                        int id = item.Clip.Id;
                        ParamValue start = dr.Starts[id];
                        if (item.ThreeD)
                        {
                            (double ex, double ey, double ez) = RotationParamsOf(item, dr.StartRot[id] * r);
                            if (snap)
                            {
                                // snap the resulting angles to the WORLD grid (0, 15, 30 ...), not steps counted from where the object stood;
                                // only the angles this drag actually changed are snapped, the others keep their value
                                double deg = MathF.Max(0.01f, _snapRotate);
                                if (Math.Abs(ex - start.X) > 1e-3) ex = Math.Round(ex / deg) * deg;
                                if (Math.Abs(ey - start.Y) > 1e-3) ey = Math.Round(ey / deg) * deg;
                                if (Math.Abs(ez - start.Z) > 1e-3) ez = Math.Round(ez / deg) * deg;
                            }
                            values[id] = start with { X = ex, Y = ey, Z = ez };
                        }
                        else if (MathF.Abs(axis.Z) > 0.99f)
                        {
                            // a flat clip only turns in the canvas plane (Z parameter: clockwise positive)
                            double newZ = start.Z - Math.Sign(axis.Z) * total * SceneMath.Rad2Deg;
                            if (snap)
                            {
                                double deg = MathF.Max(0.01f, _snapRotate);
                                newZ = Math.Round(newZ / deg) * deg; // absolute angle on the world grid
                            }
                            values[id] = start with { Z = newZ };
                        }
                        else
                        {
                            values[id] = start;
                        }
                        if (positions != null)
                            positions[id] = PositionOf(item, g.Origin + Vector3.Transform(dr.StartWorld[id] - g.Origin, r), dr.PosStarts[id]);
                    }
                    break;
                }

            case Tool.Scale:
                {
                    float f;
                    if (dr.Modal)
                    {
                        f = ModalScaleFactor(dr, pointer); // S: how much farther from (or nearer to) the object the mouse is than when the key went down
                    }
                    else if (dr.Handle < 3)
                    {
                        if (!SceneMath.LineParam(g.Origin, g.Axes[dr.Handle], o, dir, out float t))
                            return;
                        f = t / dr.T0;
                    }
                    else
                    {
                        f = MathF.Exp(((pointer.X - dr.StartMouse.X) - (pointer.Y - dr.StartMouse.Y)) * 0.006f);
                    }
                    f = MathF.Max(0.01f, f);
                    if (snap)
                    {
                        // snap the resulting Scale value itself (100% = 1.0, so 0.1 = 10%), not the factor it was multiplied by
                        double unitPct = MathF.Max(0.001f, _snapScale) * 100.0;
                        Item first = dr.Items[0];
                        ParamValue s0 = dr.Starts[first.Clip.Id];
                        double baseValue = s0.X;
                        bool usable = true;
                        if (dr.Handle < 3)
                        {
                            Vector3[] ownFirst = SceneMath.AxesOf(first.Rot);
                            int alongFirst = 0;
                            for (int a = 1; a < 3; a++)
                            {
                                if (MathF.Abs(Vector3.Dot(ownFirst[a], g.Axes[dr.Handle])) > MathF.Abs(Vector3.Dot(ownFirst[alongFirst], g.Axes[dr.Handle])))
                                    alongFirst = a;
                            }
                            usable = MathF.Abs(Vector3.Dot(ownFirst[alongFirst], g.Axes[dr.Handle])) > 0.99995f && !(!first.ThreeD && alongFirst == 2);
                            baseValue = s0[alongFirst];
                        }
                        if (usable && Math.Abs(baseValue) > 1e-9)
                        {
                            double target = Math.Max(unitPct, Math.Round(baseValue * f / unitPct) * unitPct);
                            f = (float)(target / baseValue);
                        }
                    }

                    Dictionary<string, Dictionary<int, ParamValue>>? pinValues = null; // Corner Pin key -> clip id -> value
                    Dictionary<int, ParamValue>? rotValues = null; // clip id -> Rotation (a picture in 3D turns into the plane its stretch puts it in)
                    foreach (Item item in dr.Items)
                    {
                        int id = item.Clip.Id;
                        ParamValue s = dr.Starts[id];
                        if (dr.Handle == 3)
                        {
                            values[id] = new ParamValue(s.X * f, s.Y * f, item.ThreeD ? s.Z * f : s.Z, s.W);
                            if (positions != null)
                                positions[id] = PositionOf(item, g.Origin + (dr.StartWorld[id] - g.Origin) * f, dr.PosStarts[id]);
                            continue;
                        }

                        // One axis handle stretches the clips along THAT axis and nothing else: S = I + (f - 1) * axis * axis^T around the pivot (the gizmo's centre for a
                        // group with the Median pivot, otherwise each clip's own origin). The clips' places move with it, their shapes deform with it.
                        Vector3 axis = g.Axes[dr.Handle];
                        Vector3 pivot = dr.Companion ? g.Origin : dr.StartWorld[id];
                        Vector3 Stretch(Vector3 p) => p + axis * (Vector3.Dot(p - pivot, axis) * (f - 1f));
                        Vector3 shift = Stretch(dr.StartWorld[id]) - dr.StartWorld[id]; // how far the clip's origin travels (zero around its own origin)
                        if (!item.ThreeD)
                            shift.Z = 0f; // a flat clip keeps its depth

                        Vector3[] own = SceneMath.AxesOf(item.Rot);
                        int along = 0;
                        for (int a = 1; a < 3; a++)
                        {
                            if (MathF.Abs(Vector3.Dot(own[a], axis)) > MathF.Abs(Vector3.Dot(own[along], axis)))
                                along = a;
                        }
                        bool aligned = MathF.Abs(Vector3.Dot(own[along], axis)) > 0.99995f;

                        if (aligned || !dr.StartCorners.ContainsKey(id))
                        {
                            // The axis runs along one of the clip's own axes: that one Scale value is the whole stretch (exact)
                            values[id] = !item.ThreeD && along == 2 ? s : s.WithComponent(along, s[along] * f);
                        }
                        else
                        {
                            // The clip is turned against the axis: its Scale stays and its Corner Pin points take the stretch. The points are the corners as drawn at the
                            // press, stretched, then measured in the clip's box as it stands at the press moved by the clip's own travel.
                            values[id] = s;
                            Vector3[] corners = dr.StartCorners[id];
                            IReadOnlyList<string> keys = CornerPin.KeysFor(item.Clip.Type);
                            pinValues ??= [];

                            // A picture that lives in 3D is a flat quad: stretched along a tilted axis it stays flat but lies in a NEW plane, and its 2D pin points cannot leave the old
                            // one. So its Rotation turns the box into the new plane (the stretched X axis, and the stretched Y axis made square to it) and the pin points then only carry
                            // the in-plane stretch / shear, measured in that turned box (which also holds the clip's travel).
                            Matrix4x4 toBox = dr.StartInvBox[id];
                            Vector3 cornerShift = shift;
                            if (item.ThreeD && !item.IsMesh && dr.RotParams.TryGetValue(id, out ParamValue rot0))
                            {
                                Vector3 Lin(Vector3 v) => v + axis * (Vector3.Dot(v, axis) * (f - 1f));
                                Vector3 nx = Vector3.Normalize(Lin(own[0]));
                                Vector3 ly = Lin(own[1]);
                                Vector3 ny = Vector3.Normalize(ly - nx * Vector3.Dot(ly, nx));
                                Vector3 nz = Vector3.Cross(nx, ny);
                                Matrix4x4 turned = new(nx.X, nx.Y, nx.Z, 0f, ny.X, ny.Y, ny.Z, 0f, nz.X, nz.Y, nz.Z, 0f, 0f, 0f, 0f, 1f);
                                if (Matrix4x4.Invert(item.Rot, out Matrix4x4 rotInverse)
                                    && Matrix4x4.Invert(item.Box * Matrix4x4.CreateTranslation(-item.Pos) * rotInverse * turned * Matrix4x4.CreateTranslation(item.Pos + shift), out Matrix4x4 turnedInverse))
                                {
                                    toBox = turnedInverse;
                                    cornerShift = Vector3.Zero;
                                    (double ex, double ey, double ez) = SceneMath.EulerOf(turned);
                                    rotValues ??= [];
                                    rotValues[id] = rot0 with { X = ex, Y = ey, Z = ez };
                                }
                            }

                            for (int k = 0; k < keys.Count && k < corners.Length; k++)
                            {
                                Vector3 l = Vector3.Transform(Stretch(corners[k]) - cornerShift, toBox);
                                ParamValue pin = keys.Count == 8 ? new ParamValue(l.X + 0.5, 0.5 - l.Y, l.Z + 0.5) : new ParamValue(l.X + 0.5, 0.5 - l.Y);
                                if (!pinValues.TryGetValue(keys[k], out Dictionary<int, ParamValue>? perClip))
                                    pinValues[keys[k]] = perClip = [];
                                perClip[id] = pin;
                            }
                        }

                        if (positions != null)
                            positions[id] = PositionOf(item, dr.StartWorld[id] + shift, dr.PosStarts[id]);
                    }

                    if (pinValues != null)
                    {
                        List<ScrubCompanion> extras = [];
                        foreach (KeyValuePair<string, Dictionary<int, ParamValue>> pin in pinValues)
                            extras.Add(new ScrubCompanion(pin.Key, CornerPin.DepthKeys.Contains(pin.Key) ? Components.X | Components.Y | Components.Z : Components.X | Components.Y, pin.Value));
                        if (rotValues != null)
                            extras.Add(new ScrubCompanion("rotation", Components.X | Components.Y | Components.Z, rotValues));
                        ScrubCompanion? main = positions != null ? new ScrubCompanion("position", positionMask, positions) : null;
                        Commands.UpdateScrubPerClip(values, values[dr.Items[0].Clip.Id], mask, main, extras);
                        return;
                    }
                    break;
                }

            case Tool.Pin:
                {
                    Item pin = dr.Items[0];
                    Vector3 delta;
                    if (dr.Handle < 3)
                    {
                        // along one arrow of the pins
                        if (!SceneMath.LineParam(g.Origin, g.Axes[dr.Handle], o, dir, out float t))
                            return;
                        float dt = t - dr.T0;
                        if (snap)
                            dt = SnapAlongAxis(g.Origin, g.Axes[dr.Handle], dt, MathF.Max(1e-4f, _snapMove));
                        delta = g.Axes[dr.Handle] * dt;
                    }
                    else
                    {
                        // free in the screen plane (a picture: in its own plane)
                        if (!SceneMath.RayPlane(o, dir, dr.PlanePoint, dr.PlaneNormal, out Vector3 hit))
                            return;
                        delta = hit - dr.Grab - dr.PinStart;
                        if (snap)
                            delta = SnapOnPlane(dr.PinStart, delta, dr.PlaneNormal, MathF.Max(1e-4f, _snapMove));
                    }

                    // Every selected pin moves by the same delta: the anchor pin is the scrub session's own value, the others ride along as companions
                    IReadOnlyList<string> pinKeys = CornerPin.KeysFor(pin.Clip.Type);
                    bool depth = CornerPin.HasDepth(pin.Clip.Type);
                    Components pinMask = depth ? Components.X | Components.Y | Components.Z : Components.X | Components.Y;
                    ParamValue shown = dr.Starts[pin.Clip.Id];
                    List<ScrubCompanion> pinExtras = [];
                    foreach (KeyValuePair<int, Vector3> start in dr.PinStarts)
                    {
                        Vector3 l = Vector3.Transform(start.Value + delta, dr.InvBox);
                        ParamValue was = dr.PinParams[start.Key];
                        ParamValue now = depth ? new ParamValue(l.X + 0.5, 0.5 - l.Y, l.Z + 0.5, was.W) : new ParamValue(l.X + 0.5, 0.5 - l.Y, was.Z, was.W);
                        if (start.Key == dr.PinAnchor)
                            shown = now;
                        else
                            pinExtras.Add(new ScrubCompanion(pinKeys[start.Key], pinMask, new Dictionary<int, ParamValue> { [pin.Clip.Id] = now }));
                    }
                    Commands.UpdateScrubPerClip(new Dictionary<int, ParamValue> { [pin.Clip.Id] = shown }, shown, pinMask, null, pinExtras.Count > 0 ? pinExtras : null);
                    return;
                }
        }

        ScrubCompanion? companion = positions != null ? new ScrubCompanion("position", positionMask, positions) : null;
        Commands.UpdateScrubPerClip(values, values[dr.Items[0].Clip.Id], mask, companion);
    }

    private void EndDrag(bool commit)
    {
        if (_drag == null)
            return;
        Drag drag = _drag;
        _drag = null;
        _originSnap = -1;
        _pressBody = false;
        if (commit && drag.Tool == Tool.Rotate && drag.Companion)
        {
            // the group box keeps the turn it was given; rebuilt from a quaternion so many turns in a row never leave it skewed
            Quaternion turned = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(_groupRot * _dragRot));
            _groupRot = Matrix4x4.CreateFromQuaternion(turned);
        }
        _dragRot = Matrix4x4.Identity;
        if (commit && _pathMode && drag.Moved && drag.Tool is Tool.Move or Tool.Rotate or Tool.Scale)
        {
            // Motion Path tool: the placement keys the whole pose at the playhead (and the pose it had before, if this is its first move), in the same undo step
            List<Clip> placed = [.. drag.Items.Select(i => i.Clip)];
            PathPose.Commit(placed, _pathStartFrame, Commands.PlayheadFrame, _pathRound, () => Commands.EndScrub(true));
            _needFull = true; // draw the scene again with the new keys
        }
        else
        {
            Commands.EndScrub(commit);
        }
    }

    /// <summary>Cancels a drag in progress (Esc, a tool change, the window closing): nothing is written.</summary>
    private void AbortDrag()
    {
        AbortEmitterDrag();
        AbortPoseDrag();
        _dragRot = Matrix4x4.Identity;
        _originSnap = -1;
        _pressBody = false;
        _modal = ModalKind.None; // (a G / S / R is a drag too: whatever ends the drag ends it)
        _modalAxis = ModalAxis.None;
        AbortPathInteraction();
        if (_drag != null)
        {
            _drag = null;
            Commands.EndScrub(false);
        }
        if (_mode is Mode.Gizmo or Mode.Marquee or Mode.Pending or Mode.Dead or Mode.LeftOrbit or Mode.LeftPan or Mode.PathGrab or Mode.PathBand or Mode.PathModal)
        {
            _mode = Mode.None;
            _surface.EndCapture();
        }
    }
}
