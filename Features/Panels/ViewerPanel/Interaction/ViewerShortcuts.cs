namespace SparkyEdit.ViewerPanel;

using Avalonia.Input;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Features;
using System;
using System.Collections.Generic;
using SparkyEdit.PlaybackPipeline.SceneComposition;

/// <summary>What the keyboard can do in the viewport.</summary>
public enum ViewerShortcutAction
{
    GrabModal,         // G: Blender-style move - the selection follows the mouse until a click (Enter confirms, Esc / right click cancels)
    ScaleModal,        // S: ... scale
    RotateModal,       // R: ... rotate
    ToggleMove,
    ToggleResize,
    ToggleRotate,
    ToggleCornerPin,
    ToggleEditPivot,   // the Pivot toggle: drag the element's pivot
    ToggleText,        // the Text toggle: click a text to type on it
    ResetView,         // Home: zoom 100% (fit the window) and no pan
    ToggleParticle,    // the Particle tool: shape the emitter of a particle clip on the picture
    ToggleMask,        // the Mask tool: shape the mask of a clip's effect on the picture
    ToggleTrack,       // the Track tool: pick the point of a clip's picture to follow
    TogglePath,        // the Motion Path tool: placing a picture keys its pose, the path is drawn on the picture
    TogglePivot,       // Individual Origins <-> Median Point
    ToggleSpace,       // Global <-> Local
    ToggleSnapping,    // the magnet
    SelectAllInViewport,  // Ctrl+A: every picture shown in the viewport at the playhead (not the rest of the timeline)
    DeselectInViewport,   // Ctrl+Shift+A
}

/// <summary>
/// Shortcuts of the viewport. Like every panel it only gets keys while <see cref="SparkyContext.FocusedPanel"/> is <see cref="AppPanel.Viewport"/>
/// (see <see cref="PanelShortcuts"/>); while it has focus the timeline's, the effect controls' and the asset panel's keys do nothing
/// (transport and undo / redo stay global).
/// </summary>
public sealed class ViewerShortcutManager : IPanelShortcutHandler
{
    private static ViewerShortcutManager? _hovered; // the viewer the mouse is over (or is steering a G / S / R in)

    /// <summary>The viewport's keys: the defaults (Features/Windows/ShortcutsWindow/Shortcuts.Defaults.cs) with the user's own changes from the Keyboard Shortcuts window.</summary>
    public static IReadOnlyDictionary<KeyGesture, ViewerShortcutAction> KeyMap => global::SparkyEdit.Features.ShortcutRegistry.Viewer.Active;

    private readonly CameraViewerWindow _monitor;

    public static event Action<ViewerShortcutAction>? ShortcutExecuted;

    public ViewerShortcutManager(CameraViewerWindow monitor) => _monitor = monitor;

    public AppPanel Panel => AppPanel.Viewport;

    /// <summary>The viewer tells whether the mouse is over its picture (only a RUNNING G / S / R uses this, to get its Enter / X / Y keys; keys never go to a panel just because the mouse is over it).</summary>
    public void SetHovered(bool over)
    {
        if (over)
            _hovered = this;
        else if (ReferenceEquals(_hovered, this))
            _hovered = null;
    }

    /// <summary>The keys of a G / S / R that is running (Enter, X, Y, G / S / R). The rest of the shortcuts are suspended while a drag runs, so this is offered the key before that check.</summary>
    /// <summary>For the log: is a viewer hovered, and is a G / S / R running in it.</summary>
    public static string DebugState => _hovered is { } viewer ? $"viewerHovered=yes, modalActive={viewer._monitor.ModalActive}" : "viewerHovered=NO (the mouse has not moved over the picture)";

    public static bool TryHandleModal(KeyEventArgs e) => _hovered is { } viewer && viewer._monitor.HandleModalKey(e);

    /// <summary>The keys of a G that moves path points (no scrub session runs then, so the session guards never see it).</summary>
    public static bool TryHandlePathModal(KeyEventArgs e) => _hovered is { } viewer && viewer._monitor.PathModalActive && viewer._monitor.HandleModalKey(e);

    public bool TryHandle(KeyEventArgs e)
    {
        if (SparkyEdit.AssetPanel.TextEditSession.HandleKey(e))
            return true; // a text is being typed on the picture: letters, Backspace, arrows and Esc belong to it
        if (_monitor.HandlePathKey(e))
            return true; // the Motion Path tool is on: B (round / straight), E (edit the path) and Esc belong to it
        if (_monitor.HandleParticleKey(e))
            return true; // the Particle tool is on: Esc belongs to it
        if (_monitor.HandleMaskKey(e))
            return true; // the Mask tool is on: Esc belongs to it
        if (_monitor.HandleTrackKey(e))
            return true; // the Track tool is on: Esc belongs to it
        foreach ((KeyGesture gesture, ViewerShortcutAction action) in KeyMap)
        {
            if (!gesture.Matches(e))
                continue;

            Execute(action);
            ShortcutExecuted?.Invoke(action);
            return true; // a key of this panel is consumed even when there is nothing to act on
        }
        return false;
    }

    private void Execute(ViewerShortcutAction action)
    {
        CameraViewerWindow m = _monitor;
        switch (action)
        {
            case ViewerShortcutAction.GrabModal: m.BeginModal(ScreenElementControlType.Move); break;
            case ViewerShortcutAction.ScaleModal: m.BeginModal(ScreenElementControlType.Resize); break;
            case ViewerShortcutAction.RotateModal: m.BeginModal(ScreenElementControlType.Rotate); break;
            case ViewerShortcutAction.ToggleMove: m.ScreenControls ^= ScreenElementControlType.Move; break;
            case ViewerShortcutAction.ToggleResize: m.ScreenControls ^= ScreenElementControlType.Resize; break;
            case ViewerShortcutAction.ToggleRotate: m.ScreenControls ^= ScreenElementControlType.Rotate; break;
            case ViewerShortcutAction.ToggleCornerPin: m.ScreenControls ^= ScreenElementControlType.CornerPin; break;
            case ViewerShortcutAction.ToggleEditPivot: m.ScreenControls ^= ScreenElementControlType.Pivot; break;
            case ViewerShortcutAction.ToggleText: m.ScreenControls ^= ScreenElementControlType.Text; break;
            case ViewerShortcutAction.TogglePath: m.PathMode = !m.PathMode; break;
            case ViewerShortcutAction.ToggleParticle: m.ParticleMode = !m.ParticleMode; break;
            case ViewerShortcutAction.ToggleMask: m.MaskMode = !m.MaskMode; break;
            case ViewerShortcutAction.ToggleTrack: m.TrackMode = !m.TrackMode; break;
            case ViewerShortcutAction.ResetView: m.ResetView(); break;
            case ViewerShortcutAction.TogglePivot:
                m.PivotPoint = m.PivotPoint == TransformPivotPoint.IndividualOrigins ? TransformPivotPoint.BoundingBoxCenter : TransformPivotPoint.IndividualOrigins;
                break;
            case ViewerShortcutAction.ToggleSpace:
                m.TransformSpace = m.TransformSpace == TransformSpace.Global ? TransformSpace.Local : TransformSpace.Global;
                break;
            case ViewerShortcutAction.ToggleSnapping: m.Snapping = !m.Snapping; break;
            case ViewerShortcutAction.SelectAllInViewport: m.SelectAllInViewport(); break;
            case ViewerShortcutAction.DeselectInViewport: m.DeselectInViewport(); break;
        }
    }
}
