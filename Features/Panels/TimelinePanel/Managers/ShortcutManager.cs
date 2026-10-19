namespace SparkyEdit.TimelinePanel;

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TimelinePanel.Features;
using System;
using System.Collections.Generic;

public sealed class ShortcutManager
{
    public static ShortcutManager Instance { get; } = new();

    public static event Action<ShortcutAction>? ShortcutExecuted;

    public static readonly Dictionary<KeyGesture, ShortcutAction> KeyMap = new()
    {
        // Trimming & Navigation Layout
        [new KeyGesture(Key.Q)] = ShortcutAction.RippleTrimNext,
        [new KeyGesture(Key.W)] = ShortcutAction.RippleTrimPrevious,
        [new KeyGesture(Key.A)] = ShortcutAction.ZoomIn,
        [new KeyGesture(Key.D)] = ShortcutAction.ZoomOut,
        [new KeyGesture(Key.S)] = ShortcutAction.SplitAtPlayhead,
        [new KeyGesture(Key.Z)] = ShortcutAction.StepBackward,
        [new KeyGesture(Key.Left)] = ShortcutAction.StepBackward,
        [new KeyGesture(Key.X)] = ShortcutAction.StepForward,
        [new KeyGesture(Key.Right)] = ShortcutAction.StepForward,
        [new KeyGesture(Key.E)] = ShortcutAction.ToolTrackSelectForward,
        [new KeyGesture(Key.E, KeyModifiers.Shift)] = ShortcutAction.ToolTrackSelectBackward,
        [new KeyGesture(Key.F)] = ShortcutAction.ToolSelection,
        [new KeyGesture(Key.G)] = ShortcutAction.ToolRateStretch,
        [new KeyGesture(Key.U)] = ShortcutAction.ToolSlide,
        [new KeyGesture(Key.N)] = ShortcutAction.ToolRollingEdit,
        [new KeyGesture(Key.B)] = ShortcutAction.ToolRippleEdit,
        [new KeyGesture(Key.C)] = ShortcutAction.NestClips,
        [new KeyGesture(Key.C, KeyModifiers.Shift)] = ShortcutAction.UnNestClips,
        [new KeyGesture(Key.R)] = ShortcutAction.Delete,
        [new KeyGesture(Key.Delete)] = ShortcutAction.Delete,
        [new KeyGesture(Key.Back)] = ShortcutAction.Delete,
        [new KeyGesture(Key.Y)] = ShortcutAction.MarkInOutSelectedClips,

        // History
        [new KeyGesture(Key.Z, KeyModifiers.Control)] = ShortcutAction.Undo,
        [new KeyGesture(Key.Z, KeyModifiers.Control | KeyModifiers.Shift)] = ShortcutAction.Redo,

        // Clipboard & Selection
        [new KeyGesture(Key.C, KeyModifiers.Control)] = ShortcutAction.Copy,
        [new KeyGesture(Key.V, KeyModifiers.Control)] = ShortcutAction.Paste,
        [new KeyGesture(Key.X, KeyModifiers.Control)] = ShortcutAction.Cut,
        [new KeyGesture(Key.D, KeyModifiers.Control)] = ShortcutAction.Duplicate,
        [new KeyGesture(Key.A, KeyModifiers.Control)] = ShortcutAction.SelectAll,
        [new KeyGesture(Key.A, KeyModifiers.Control | KeyModifiers.Shift)] = ShortcutAction.DeselectAll,
        [new KeyGesture(Key.Escape)] = ShortcutAction.DeselectAll,

        // Playback & Navigation
        [new KeyGesture(Key.Space)] = ShortcutAction.TogglePlayPause,
        [new KeyGesture(Key.Home)] = ShortcutAction.GoToStart,
        [new KeyGesture(Key.End)] = ShortcutAction.GoToEnd,
        // Up / Down move the selected clips one track; with no clip selected they keep navigating (see ExecuteDefaultAction)
        [new KeyGesture(Key.Down)] = ShortcutAction.MoveClipsDown,
        [new KeyGesture(Key.Up)] = ShortcutAction.MoveClipsUp,
        // Shift: exactly one track, overwriting whatever is there
        [new KeyGesture(Key.Down, KeyModifiers.Shift)] = ShortcutAction.MoveClipsDownOverwrite,
        [new KeyGesture(Key.Up, KeyModifiers.Shift)] = ShortcutAction.MoveClipsUpOverwrite,

        // Timeline In / Out
        [new KeyGesture(Key.I)] = ShortcutAction.MarkIn,
        [new KeyGesture(Key.O)] = ShortcutAction.MarkOut,
        [new KeyGesture(Key.X, KeyModifiers.Alt)] = ShortcutAction.ClearInOut,

        // Cutting & Trimming
        [new KeyGesture(Key.K, KeyModifiers.Control)] = ShortcutAction.SplitAtPlayhead,
        [new KeyGesture(Key.Delete, KeyModifiers.Shift)] = ShortcutAction.RippleDelete,
        [new KeyGesture(Key.R, KeyModifiers.Shift)] = ShortcutAction.RippleDelete,
        [new KeyGesture(Key.OemComma)] = ShortcutAction.InsertEdit,
        [new KeyGesture(Key.OemPeriod)] = ShortcutAction.OverwriteEdit,
        [new KeyGesture(Key.OemSemicolon)] = ShortcutAction.Lift,
        [new KeyGesture(Key.OemQuotes)] = ShortcutAction.Extract,

        // Clip Modification
        [new KeyGesture(Key.V)] = ShortcutAction.ToggleClipEnabled,
        [new KeyGesture(Key.T, KeyModifiers.Control)] = ShortcutAction.ToggleClipEnabled,
        [new KeyGesture(Key.L, KeyModifiers.Control)] = ShortcutAction.ToggleClipLink,
        [new KeyGesture(Key.Y, KeyModifiers.Control)] = ShortcutAction.ToggleClipGroup,
        [new KeyGesture(Key.R, KeyModifiers.Control)] = ShortcutAction.SpeedDuration,

        // Markers & View
        [new KeyGesture(Key.M)] = ShortcutAction.AddMarker,
        [new KeyGesture(Key.T)] = ShortcutAction.ToggleSelectType,
        [new KeyGesture(Key.S, KeyModifiers.Shift)] = ShortcutAction.ToggleSnapping,
        [new KeyGesture(Key.OemBackslash)] = ShortcutAction.ZoomToFit,
    };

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
        if (e.Handled) return;

        // Guard 0: owned dialogs (e.g. the marker options window) handle their own keys (Esc / Enter / typing)
        if (topLevel is Window { Owner: not null }) return;

        // Guard 1: Don't trigger shortcuts when typing in editable inputs
        if (topLevel.FocusManager?.GetFocusedElement() is TextBox) return;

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
        if (Session.IsActive || InputDispatcher.Instance.IsDragging) return;

        // The focused panel's own shortcuts come first, and ONLY that panel's: focus on the effect controls means the timeline
        // map below is not consulted for its own keys, focus on the timeline means the effect controls' keys are never offered,
        // focus on the viewport means only the viewport's keys (and the global transport / history keys) do anything.
        if (PanelShortcuts.TryHandle(SparkyContext.FocusedPanel, e))
        {
            e.Handled = true;
            return;
        }

        // Match against key gestures
        foreach (var (gesture, action) in KeyMap)
        {
            if (gesture.Matches(e))
            {
                // Pasting clips / markers only makes sense while the timeline has focus. Where the pointer happens to
                // hover (ruler, track header, lanes) is irrelevant: focus alone decides.
                if (action == ShortcutAction.Paste && SparkyContext.FocusedPanel != AppPanel.Timeline)
                    return;

                // The effect controls panel and the viewport own the keyboard: only the global actions (transport, undo / redo) reach the timeline's
                // handling; every other timeline key is ignored and bubbles to the focused control (the keyframe lanes use Delete, Ctrl+A, Esc).
                if (SparkyContext.FocusedPanel is AppPanel.Effects or AppPanel.Viewport && !IsGlobalAction(action))
                    return;

                // While the asset panel has focus it owns the editing keys (Delete, Ctrl+A, clipboard): they must not reach the
                // timeline's clips. Left unhandled, the key bubbles to the focused panel.
                if (SparkyContext.FocusedPanel == AppPanel.Assets
                    && action is ShortcutAction.Delete or ShortcutAction.RippleDelete or ShortcutAction.SelectAll
                        or ShortcutAction.DeselectAll or ShortcutAction.Copy or ShortcutAction.Cut or ShortcutAction.Duplicate)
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
            or ShortcutAction.StepBackward or ShortcutAction.StepForward or ShortcutAction.GoToStart or ShortcutAction.GoToEnd;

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

            // Transport & Playback
            case ShortcutAction.TogglePlayPause: playback.TogglePlayPause(); break;
            case ShortcutAction.StepForward: playback.StepForward(); break;
            case ShortcutAction.StepBackward: playback.StepBackward(); break;
            case ShortcutAction.GoToStart: playback.GoToStart(); break;
            case ShortcutAction.GoToEnd: playback.GoToEnd(); break;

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