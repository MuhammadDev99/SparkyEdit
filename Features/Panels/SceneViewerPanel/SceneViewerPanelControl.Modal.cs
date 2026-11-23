namespace SparkyEdit.SceneViewerPanel;

using Avalonia.Input;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.ViewerPanel;
using System;
using System.Linq;
using System.Numerics;

/// <summary>
/// Blender-style G / S / R in the Scene Viewer (the camera viewer has the same keys, see CameraViewerWindow.BeginModal).
/// G (grab), R (rotate) and S (scale) transform the selected clips by the mouse with NO button held, from where the mouse is now:
/// a click or Enter / Space confirms (one undo step), Esc or the right button cancels, X / Y / Z keep it to that world (or, in Local space, own) axis
/// (again: free), Shift + X / Y / Z keep it to the plane without that axis (G only). G, S and R switch to another one with the first put back.
/// It is the same drag the on-screen handles start (<see cref="BeginDrag"/>): the snapping, the pivot (Median / Individual), the scrub session and the undo step are shared.
/// With the Motion Path tool in its edit mode and path points selected, the same keys move / turn / scale THOSE POINTS (see SceneViewerPanelControl.Path.cs).
/// </summary>
public sealed partial class SceneViewerPanelControl
{
    private enum ModalKind { None, Grab, Rotate, Scale }

    private enum ModalAxis { None, X, Y, Z, NotX, NotY, NotZ }

    private ModalKind _modal;
    private ModalAxis _modalAxis;
    private SurfacePointer _modalStart; // where the mouse was when the key went down: every axis change measures the WHOLE mouse offset again from here

    /// <summary>True while a G / S / R follows the mouse.</summary>
    private bool ModalRunning => _modal != ModalKind.None;

    private static Tool ToolOf(ModalKind kind) => kind switch { ModalKind.Grab => Tool.Move, ModalKind.Rotate => Tool.Rotate, _ => Tool.Scale };

    /// <summary>The handle id (see BuildGizmo) a G / S / R drag works as: 0 / 1 / 2 = one axis, 10 + k = the plane without axis k, 3 = free (Move, Scale), 4 = around the view axis (Rotate).</summary>
    private static int HandleOf(ModalKind kind, ModalAxis axis) => axis switch
    {
        ModalAxis.X => 0,
        ModalAxis.Y => 1,
        ModalAxis.Z => 2,
        ModalAxis.NotX when kind == ModalKind.Grab => PlaneIdBase,
        ModalAxis.NotY when kind == ModalKind.Grab => PlaneIdBase + 1,
        ModalAxis.NotZ when kind == ModalKind.Grab => PlaneIdBase + 2,
        _ => kind == ModalKind.Rotate ? 4 : 3,
    };

    /// <summary>
    /// Starts a G / S / R on the selection (or, with nothing selected, on the clip under the mouse). False when there is nothing to do:
    /// nothing to transform, another drag or a session is running.
    /// </summary>
    private bool BeginModal(ModalKind kind)
    {
        if (kind == ModalKind.None)
            return false;
        if (_modal == kind && (_drag != null || _pathModal))
            return true; // already running (a held key repeats)
        if (_modal != ModalKind.None)
            AbortDrag(); // G, then R: the second key starts over with the first one put back (like Blender)

        if (_mode != Mode.None || _drag != null || SessionManager.Instance.IsActive || PlaybackManager.Instance.IsPlaying)
            return false;
        if (_surface.State != SurfaceState.Ready)
            return false;

        // Motion Path tool, points selected: the keys move the POINTS (the selection the user can see), never the objects behind them (the edit mode does not matter, like in the flat viewer)
        if (_pathMode && _pathSelected.Count > 0 && BeginPathModal(kind))
            return true;
        if (_pathMode && _pathEdit)
            PathEdit = false; // the edit mode has the objects' controls off: G / S / R go back to placing (the pose is keyed as with any placement)

        // Nothing selected: the clip under the mouse is picked first, so the key does something instead of nothing
        if (_sel.Count == 0 && PickAt(_lastMouse.X, _lastMouse.Y) is { } under)
        {
            SetSelection([under.Clip.Id]);
            _needFull = true;
            Frame(); // the clips are resolved again: _sel holds the picked clip now
        }
        if (_sel.Count == 0)
            return false;
        if (kind == ModalKind.Scale && _sel.All(i => i.IsCamera || i.IsSpeaker))
            return false; // a camera and a speaker have no Scale

        _modalAxis = ModalAxis.None;
        _modalStart = new SurfacePointer(_lastMouse.X, _lastMouse.Y, _shiftHeld, _ctrlHeld);
        if (!StartModalDrag(kind))
            return false;

        _modal = kind;
        _surface.BeginCapture(); // the mouse keeps steering even outside the window
        _geoUploaded = false;
        Frame();
        return true;
    }

    /// <summary>Opens the drag of the current kind / axis, measured from where the mouse was when the key went down.</summary>
    private bool StartModalDrag(ModalKind kind)
    {
        int handle = HandleOf(kind, _modalAxis);
        // (a flat clip has no Z arrow: the key then keeps the free movement)
        if (handle == 2 && !_sel.Any(i => i.ThreeD))
            handle = HandleOf(kind, ModalAxis.None);
        return BeginDrag(handle, _modalStart, ToolOf(kind), modal: true);
    }

    /// <summary>Ends the G / S / R: <paramref name="commit"/> writes it (one undo step, or one Motion Path key step), otherwise everything is put back.</summary>
    private void EndModal(bool commit)
    {
        if (_modal == ModalKind.None)
            return;
        bool onPoints = _pathModal;
        _modal = ModalKind.None;
        _modalAxis = ModalAxis.None;
        _mode = Mode.None;
        _surface.EndCapture();
        if (onPoints)
            EndPathModal(commit);
        else if (commit)
            EndDrag(true);
        else
            AbortDrag();
        _hoverHandle = -1;
        _needFull = true;
        Frame();
    }

    /// <summary>The axis keys: the same key again frees it. Everything is measured again from where the key went down, so the object follows the whole mouse offset in the new direction.</summary>
    private void SetModalAxis(ModalAxis axis)
    {
        _modalAxis = _modalAxis == axis ? ModalAxis.None : axis;
        if (_pathModal)
        {
            UpdatePathModal(_lastPointer);
            Frame();
            return;
        }
        if (_drag == null)
            return;

        // put everything back, then open the drag again with the new constraint
        _dragRot = Matrix4x4.Identity;
        _originSnap = -1;
        _drag = null;
        Commands.EndScrub(false);
        _mode = Mode.None;
        if (!StartModalDrag(_modal))
        {
            EndModal(false);
            return;
        }
        UpdateDrag(_lastPointer);
        Frame();
    }

    /// <summary>Keys while a G / S / R runs. True = taken.</summary>
    private bool HandleModalKey(Key key, KeyModifiers modifiers)
    {
        if (_modal == ModalKind.None)
            return false;
        bool shift = modifiers.HasFlag(KeyModifiers.Shift);
        switch (key)
        {
            case Key.Enter:
            case Key.Space:
                EndModal(true);
                return true;
            case Key.Escape:
                EndModal(false);
                return true;
            case Key.X:
                SetModalAxis(shift ? ModalAxis.NotX : ModalAxis.X);
                return true;
            case Key.Y:
                SetModalAxis(shift ? ModalAxis.NotY : ModalAxis.Y);
                return true;
            case Key.Z:
                SetModalAxis(shift ? ModalAxis.NotZ : ModalAxis.Z);
                return true;
            case Key.V when _pathModal:
                BeginPathRound(); // (V again while it runs does nothing; after G / S / R it starts over)
                return true;
            case Key.G:
                BeginModal(ModalKind.Grab);
                return true;
            case Key.S:
                BeginModal(ModalKind.Scale);
                return true;
            case Key.R:
                BeginModal(ModalKind.Rotate);
                return true;
        }
        return false;
    }

    // ---------------------------------------------------------------- what UpdateDrag asks for ----------------------------------------------------------------

    /// <summary>R: the angle the mouse has gone round the object (as it is seen on the screen) and the axis it turns about: the view axis, or the one picked with X / Y / Z.</summary>
    private void ModalRotation(Drag dr, SurfacePointer pointer, out Vector3 axis, out float angle)
    {
        Vector2 m = new Vector2(pointer.X, pointer.Y) - dr.ModalCenter;
        if (m.LengthSquared() > 1f)
        {
            float now = MathF.Atan2(m.Y, m.X);
            float delta = now - dr.ModalLastAngle;
            while (delta > MathF.PI)
                delta -= 2f * MathF.PI;
            while (delta < -MathF.PI)
                delta += 2f * MathF.PI;
            dr.ModalTurned += delta; // (added up, so it can be turned round more than once)
            dr.ModalLastAngle = now;
        }

        Vector3 toEye = Vector3.Normalize(_cam.Eye - dr.G.Origin);
        axis = dr.Handle < 3 ? dr.G.Axes[dr.Handle] : toEye;
        float facing = Vector3.Dot(axis, toEye);
        float side = dr.Handle < 3 && MathF.Abs(facing) > 0.05f ? MathF.Sign(facing) : 1f; // an axis that points away from the viewer turns the other way round on the screen
        // the screen's Y points down: a turn that looks counter clockwise is a decreasing angle there
        angle = -dr.ModalTurned * side;
    }

    /// <summary>S: how far the mouse is from the object now compared with when the key went down (softened near the object so a start close to it does not jump).</summary>
    private static float ModalScaleFactor(Drag dr, SurfacePointer pointer)
    {
        const float Soft = 30f;
        float distance = Vector2.Distance(new Vector2(pointer.X, pointer.Y), dr.ModalCenter);
        return (distance + Soft) / (dr.ModalStartDistance + Soft);
    }

    /// <summary>The line of the picked axis through the gizmo, so it is clear what the key is doing (drawn with the rest of the geometry).</summary>
    private void BuildModalGuides()
    {
        if (_modal == ModalKind.None || _modalAxis == ModalAxis.None)
            return;
        Vector3 origin;
        Vector3[] axes;
        if (_drag is { } drag)
        {
            origin = drag.G.Origin;
            axes = drag.G.Axes;
        }
        else if (_pathModal)
        {
            origin = _pathModalPivot;
            axes = [Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ];
        }
        else
        {
            return;
        }

        float reach = MathF.Max(8f, _cam.Distance * 8f);
        void Guide(int k)
        {
            Vector4 c = AxisColor(k);
            _geo1.Line(origin - axes[k] * reach, origin + axes[k] * reach, new Vector4(c.X, c.Y, c.Z, 0.85f), 1.5f);
        }
        switch (_modalAxis)
        {
            case ModalAxis.X: Guide(0); break;
            case ModalAxis.Y: Guide(1); break;
            case ModalAxis.Z: Guide(2); break;
            case ModalAxis.NotX: Guide(1); Guide(2); break;
            case ModalAxis.NotY: Guide(0); Guide(2); break;
            case ModalAxis.NotZ: Guide(0); Guide(1); break;
        }
    }
}
