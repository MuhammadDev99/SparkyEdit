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
    ToggleMove,
    ToggleResize,
    ToggleRotate,
    ToggleCornerPin,
    ToggleEditPivot,   // the Pivot toggle: drag the element's pivot
    TogglePivot,       // Individual Origins <-> Median Point
    ToggleSpace,       // Global <-> Local
    ToggleSnapping,    // the magnet
    ToggleProjection,  // orthographic <-> perspective
    DeleteSelected,
    SelectAll,
    DeselectAll,
}

/// <summary>
/// Shortcuts of the viewport. Like every panel it only gets keys while <see cref="SparkyContext.FocusedPanel"/> is <see cref="AppPanel.Viewport"/>
/// (see <see cref="PanelShortcuts"/>); while it has focus the timeline's, the effect controls' and the asset panel's keys do nothing
/// (transport and undo / redo stay global).
/// </summary>
public sealed class ViewerShortcutManager : IPanelShortcutHandler
{
    public static readonly Dictionary<KeyGesture, ViewerShortcutAction> KeyMap = new()
    {
        [new KeyGesture(Key.M)] = ViewerShortcutAction.ToggleMove,
        [new KeyGesture(Key.S)] = ViewerShortcutAction.ToggleResize,
        [new KeyGesture(Key.R)] = ViewerShortcutAction.ToggleRotate,
        [new KeyGesture(Key.F)] = ViewerShortcutAction.ToggleCornerPin,
        [new KeyGesture(Key.P)] = ViewerShortcutAction.ToggleEditPivot,
        [new KeyGesture(Key.O)] = ViewerShortcutAction.TogglePivot,
        [new KeyGesture(Key.T)] = ViewerShortcutAction.ToggleSpace,
        [new KeyGesture(Key.N)] = ViewerShortcutAction.ToggleSnapping,
        [new KeyGesture(Key.C)] = ViewerShortcutAction.ToggleProjection,
        [new KeyGesture(Key.Delete)] = ViewerShortcutAction.DeleteSelected,
        [new KeyGesture(Key.Back)] = ViewerShortcutAction.DeleteSelected,
        [new KeyGesture(Key.A, KeyModifiers.Control)] = ViewerShortcutAction.SelectAll,
        [new KeyGesture(Key.A, KeyModifiers.Control | KeyModifiers.Shift)] = ViewerShortcutAction.DeselectAll,
        [new KeyGesture(Key.Escape)] = ViewerShortcutAction.DeselectAll,
    };

    private readonly CameraViewerWindow _monitor;

    public static event Action<ViewerShortcutAction>? ShortcutExecuted;

    public ViewerShortcutManager(CameraViewerWindow monitor) => _monitor = monitor;

    public AppPanel Panel => AppPanel.Viewport;

    public bool TryHandle(KeyEventArgs e)
    {
        if (_monitor.HandleFovKey(e))
            return true; // a number is being typed into the FOV value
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
        IClipCommands clips = ClipCommands.Instance;
        switch (action)
        {
            case ViewerShortcutAction.ToggleMove: m.ScreenControls ^= ScreenElementControlType.Move; break;
            case ViewerShortcutAction.ToggleResize: m.ScreenControls ^= ScreenElementControlType.Resize; break;
            case ViewerShortcutAction.ToggleRotate: m.ScreenControls ^= ScreenElementControlType.Rotate; break;
            case ViewerShortcutAction.ToggleCornerPin: m.ScreenControls ^= ScreenElementControlType.CornerPin; break;
            case ViewerShortcutAction.ToggleEditPivot: m.ScreenControls ^= ScreenElementControlType.Pivot; break;
            case ViewerShortcutAction.TogglePivot:
                m.PivotPoint = m.PivotPoint == TransformPivotPoint.IndividualOrigins ? TransformPivotPoint.BoundingBoxCenter : TransformPivotPoint.IndividualOrigins;
                break;
            case ViewerShortcutAction.ToggleSpace:
                m.TransformSpace = m.TransformSpace == TransformSpace.Global ? TransformSpace.Local : TransformSpace.Global;
                break;
            case ViewerShortcutAction.ToggleSnapping: m.Snapping = !m.Snapping; break;
            case ViewerShortcutAction.ToggleProjection:
                m.Projection = m.Projection == ViewportProjection.Orthographic ? ViewportProjection.Perspective : ViewportProjection.Orthographic;
                break;
            case ViewerShortcutAction.DeleteSelected: clips.Delete(); break;
            case ViewerShortcutAction.SelectAll: clips.SelectAll(); break;
            case ViewerShortcutAction.DeselectAll: clips.Deselect(); break;
        }
    }
}
