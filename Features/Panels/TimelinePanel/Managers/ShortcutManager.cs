namespace SparkyEdit.TimelinePanel;

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TimelinePanel.Features;
using SparkyEdit.ViewerPanel;
using System;
using System.Collections.Generic;

public sealed class ShortcutManager
{
    public static ShortcutManager Instance { get; } = new();

    public static event Action<ShortcutAction>? ShortcutExecuted;

    /// <summary>The timeline's keys: the defaults (Features/Windows/ShortcutsWindow/Shortcuts.Defaults.cs) with the user's own changes from the Keyboard Shortcuts window.</summary>
    public static IReadOnlyDictionary<KeyGesture, ShortcutAction> KeyMap => global::SparkyEdit.Features.ShortcutRegistry.Timeline.Active;

    private ShortcutManager()
    {
        InputElement.KeyDownEvent.AddClassHandler<TopLevel>(
            HandleKeyDown,
            RoutingStrategies.Tunnel,
            handledEventsToo: false
        );
    }

    public void Initialize() { }

    private static void HandleKeyDown(TopLevel topLevel, KeyEventArgs e)
    {
        if (e.KeyModifiers == KeyModifiers.None && e.Key is Key.G or Key.S or Key.R)
        {
            bool ownedDialog = topLevel is Window { Owner: not null };
            string focusedControl = topLevel.FocusManager?.GetFocusedElement()?.GetType().Name ?? "none";
            SparkyLogger.Log($"{e.Key} arrived: handled={e.Handled}, ownedDialog={ownedDialog}, focusedControl={focusedControl}, focusedPanel={SparkyContext.FocusedPanel}, session={Session.IsActive}, {ViewerShortcutManager.DebugState}", "G/S/R", "Viewer");
        }
        if (e.Handled) return;

        // Guard 0: owned dialogs (e.g. the marker options window) handle their own keys (Esc / Enter / typing)
        if (topLevel is Window { Owner: not null }) return;

        // Guard 1: Don't trigger shortcuts when typing in editable inputs
        if (topLevel.FocusManager?.GetFocusedElement() is TextBox) return;

        // A G on selected path points (Motion Path tool) has no scrub session, so its Esc / Enter / X / Y are taken here, before anything else sees them
        if (ViewerShortcutManager.TryHandlePathModal(e))
        {
            e.Handled = true;
            return;
        }

        // Guard 2: Cancel active drag / interaction on Escape
        if (e.Key == Key.Escape)
        {
            if (InputDispatcher.Instance.IsDragging)
            {
                e.Handled = true;
                InputDispatcher.Instance.CancelDrag();
                ShortcutExecuted?.Invoke(ShortcutAction.CancelDrag);
                return;
            }

            if (Session.IsActive)
            {
                e.Handled = true;
                Session.Clear();
                ShortcutExecuted?.Invoke(ShortcutAction.CancelInteraction);
                return;
            }
        }

        // Guard 3: Suppress shortcuts during an active modal drag/scrub
        if (Session.IsActive || InputDispatcher.Instance.IsDragging)
        {
            // ... except the keys of the viewer's own G / S / R that is running (Enter confirms, X / Y pick a direction, Esc is handled above)
            if (ViewerShortcutManager.TryHandleModal(e))
                e.Handled = true;
            return;
        }

        // The focused panel's own shortcuts come first, and ONLY that panel's: focus on the effect controls means the timeline
        // map below is not consulted for its own keys, focus on the timeline means the effect controls' keys are never offered,
        // focus on the viewport means only the viewport's keys (and the global transport / history keys) do anything.
        if (PanelShortcuts.TryHandle(SparkyContext.FocusedPanel, e))
        {
            e.Handled = true;
            return;
        }

        // The record panel owns the keyboard completely: not even the transport keys (Space) reach the timeline from there.
        // Left unhandled, the key goes on to the focused control of the panel.
        if (SparkyContext.FocusedPanel == AppPanel.Record)
            return;

        // Match against key gestures
        foreach (var (gesture, action) in KeyMap)
        {
            if (gesture.Matches(e))
            {
                // Pasting clips / markers only makes sense while the timeline has focus. Where the pointer happens to
                // hover (ruler, track header, lanes) is irrelevant: focus alone decides.
                if (action == ShortcutAction.Paste && SparkyContext.FocusedPanel != AppPanel.Timeline)
                    return;

                // A panel only gets its keys while IT has the focus. This map is the timeline's: outside the timeline only the global actions (transport, undo / redo)
                // get through. Every other timeline key is ignored (not handled: it bubbles to the focused control, e.g. the keyframe lanes use Delete, Ctrl+A, Esc), whether
                // the focus is on another panel or on nothing (a click on the toolbar or the empty window).
                if (SparkyContext.FocusedPanel != AppPanel.Timeline && !IsGlobalAction(action))
                    return;

                e.Handled = true;

                // 1. Dispatch to priority listeners (e.g., TransitionListener or ClipListener consumes Delete)
                if (!InputDispatcher.Instance.DispatchShortcut(action))
                {
                    // 2. Fallback to default domain operations
                    ExecuteDefaultAction(action);
                }

                ShortcutExecuted?.Invoke(action);
                return;
            }
        }
    }

    /// <summary>Actions that work whichever panel has focus: playback / playhead movement and history.</summary>
    private static bool IsGlobalAction(ShortcutAction action) =>
        action is ShortcutAction.Undo or ShortcutAction.Redo or ShortcutAction.TogglePlayPause
            or ShortcutAction.StepBackward or ShortcutAction.StepForward or ShortcutAction.GoToStart or ShortcutAction.GoToEnd
            or ShortcutAction.GoToPreviousKeyframe or ShortcutAction.GoToNextKeyframe
            or ShortcutAction.PlaybackFaster or ShortcutAction.PlaybackSlower or ShortcutAction.PlaybackNormalSpeed;

    private static void ExecuteDefaultAction(ShortcutAction action)
    {
        IClipCommands clipCmd = ClipCommands.Instance;
        ITimelineCommands timelineCmd = TimelineCommands.Instance;
        IMarkerCommands markerCmd = MarkerCommands.Instance;
        var playback = PlaybackManager.Instance;

        switch (action)
        {
            // History
            case ShortcutAction.Undo: timelineCmd.Undo(); break;
            case ShortcutAction.Redo: timelineCmd.Redo(); break;

            // Selection
            case ShortcutAction.SelectAll: clipCmd.SelectAll(); break;
            case ShortcutAction.DeselectAll: clipCmd.Deselect(); break;

            // Clipboard
            case ShortcutAction.Copy: clipCmd.Copy(); break;
            case ShortcutAction.Cut: clipCmd.Cut(); break;
            case ShortcutAction.Paste: clipCmd.Paste(); break;
            case ShortcutAction.Duplicate:
                clipCmd.Copy();
                clipCmd.Paste();
                break;

            // Clip Edit & Trimming
            case ShortcutAction.SplitAtPlayhead: clipCmd.SplitAtPlayhead(); break;
            case ShortcutAction.Delete: clipCmd.Delete(); break;
            case ShortcutAction.RippleDelete: clipCmd.RippleDelete(); break;
            case ShortcutAction.RippleTrimPrevious: clipCmd.RippleTrimPrevious(); break;
            case ShortcutAction.RippleTrimNext: clipCmd.RippleTrimNext(); break;
            case ShortcutAction.NestClips: clipCmd.Nest(); break;
            case ShortcutAction.UnNestClips: clipCmd.UnNest(); break;

            // Clip State Modifications
            case ShortcutAction.ToggleClipEnabled: clipCmd.ToggleEnabled(); break;
            case ShortcutAction.ToggleClipLink: clipCmd.ToggleLink(); break;
            case ShortcutAction.ToggleClipGroup: clipCmd.ToggleGroup(); break;
            case ShortcutAction.SpeedDuration: break;

            // Navigation
            // Up / Down: move the selected clips between tracks, otherwise jump left to right: Up = next edit point, Down = previous
            case ShortcutAction.MoveClipsUp:
                if (!clipCmd.MoveUp())
                    clipCmd.GoToNext();
                break;
            case ShortcutAction.MoveClipsDown:
                if (!clipCmd.MoveDown())
                    clipCmd.GoToPrevious();
                break;
            case ShortcutAction.MoveClipsUpOverwrite: clipCmd.MoveUp(overwrite: true); break;
            case ShortcutAction.MoveClipsDownOverwrite: clipCmd.MoveDown(overwrite: true); break;
            case ShortcutAction.GoToNextEdit: clipCmd.GoToNext(); break;
            case ShortcutAction.GoToPreviousEdit: clipCmd.GoToPrevious(); break;
            case ShortcutAction.GoToNextKeyframe: EffectCommands.Instance.GoToAnyKeyframe(EffectCommands.Instance.GetTargets(), forward: true); break;
            case ShortcutAction.GoToPreviousKeyframe: EffectCommands.Instance.GoToAnyKeyframe(EffectCommands.Instance.GetTargets(), forward: false); break;

            // Transport & Playback
            case ShortcutAction.TogglePlayPause: playback.TogglePlayPause(); break;
            case ShortcutAction.StepForward: playback.StepForward(); break;
            case ShortcutAction.StepBackward: playback.StepBackward(); break;
            case ShortcutAction.GoToStart: playback.GoToStart(); break;
            case ShortcutAction.GoToEnd: playback.GoToEnd(); break;
            case ShortcutAction.PlaybackFaster: playback.FasterPlayback(); break;
            case ShortcutAction.PlaybackSlower: playback.SlowerPlayback(); break;
            case ShortcutAction.PlaybackNormalSpeed: playback.SetPlaybackSpeed(1.0); break;

            // Viewport & Zoom
            case ShortcutAction.ZoomIn: timelineCmd.ZoomIn(); break;
            case ShortcutAction.ZoomOut: timelineCmd.ZoomOut(); break;
            case ShortcutAction.ZoomToFit: timelineCmd.ZoomToFit(); break;

            // Timeline In / Out & 3-Point Editing
            case ShortcutAction.MarkIn: timelineCmd.MarkIn(); break;
            case ShortcutAction.MarkOut: timelineCmd.MarkOut(); break;
            case ShortcutAction.MarkInOutSelectedClips: timelineCmd.MarkSelection(); break;
            case ShortcutAction.ClearInOut: timelineCmd.ClearInOut(); break;
            case ShortcutAction.InsertEdit: timelineCmd.Insert(); break;
            case ShortcutAction.OverwriteEdit: timelineCmd.Overwrite(); break;
            case ShortcutAction.Lift: timelineCmd.Lift(); break;
            case ShortcutAction.Extract: timelineCmd.Extract(); break;

            // Tools & Snapping
            case ShortcutAction.ToggleSnapping: timelineCmd.ToggleSnapping(); break;
            case ShortcutAction.ToggleSelectionFollowsPlayhead: timelineCmd.ToggleSelectionFollowsPlayhead(); break;
            case ShortcutAction.ToggleSelectType: timelineCmd.ToggleSelectType(); break;
            case ShortcutAction.ToolSelection: timelineCmd.SetTool(TimelineTool.Selection); break;
            case ShortcutAction.ToolTrackSelectForward: timelineCmd.SetTool(TimelineTool.TrackSelectForward); break;
            case ShortcutAction.ToolTrackSelectBackward: timelineCmd.SetTool(TimelineTool.TrackSelectBackward); break;
            case ShortcutAction.ToolRateStretch: timelineCmd.SetTool(TimelineTool.RateStretch); break;
            case ShortcutAction.ToolSlide: timelineCmd.SetTool(TimelineTool.Slide); break;
            case ShortcutAction.ToolRollingEdit: timelineCmd.SetTool(TimelineTool.RollingEdit); break;
            case ShortcutAction.ToolRippleEdit: timelineCmd.SetTool(TimelineTool.RippleEdit); break;

            // Markers
            case ShortcutAction.AddMarker: markerCmd.Add(); break;
        }
    }
}