namespace SparkyEdit.Features;

using Avalonia.Input;
using SparkyEdit.EffectControlsPanel;
using SparkyEdit.ViewerPanel;
using System.Collections.Generic;

/// <summary>
/// The factory keys of every panel, with the name and group each action has in the shortcuts window. The order is the order of the window.
/// The FIRST key of an action is the one menus and tooltips show as its hint (Delete shows "Del", not "R").
/// What each panel does with a key lives in its shortcut manager; this file only says which keys start what.
/// Actions that have no key by default (empty list) can still be given one in the window.
/// </summary>
internal static class ShortcutDefaults
{
    private const KeyModifiers None = KeyModifiers.None;
    private const KeyModifiers Ctrl = KeyModifiers.Control;
    private const KeyModifiers Shift = KeyModifiers.Shift;
    private const KeyModifiers Alt = KeyModifiers.Alt;
    private const KeyModifiers CtrlShift = KeyModifiers.Control | KeyModifiers.Shift;

    private static KeyGesture K(Key key, KeyModifiers modifiers = None) => new(key, modifiers);

    // =====================================================================
    // Timeline
    // =====================================================================

    public static IEnumerable<ShortcutDef<ShortcutAction>> Timeline()
    {
        static ShortcutDef<ShortcutAction> D(ShortcutAction action, string category, string label, params KeyGesture[] keys) => new(action, category, label, keys);

        return
        [
            // History
            D(ShortcutAction.Undo, "History", "Undo", K(Key.Z, Ctrl)),
            D(ShortcutAction.Redo, "History", "Redo", K(Key.Z, CtrlShift)),

            // Clipboard & Selection
            D(ShortcutAction.Copy, "Clipboard & Selection", "Copy", K(Key.C, Ctrl)),
            D(ShortcutAction.Cut, "Clipboard & Selection", "Cut", K(Key.X, Ctrl)),
            D(ShortcutAction.Paste, "Clipboard & Selection", "Paste at playhead", K(Key.V, Ctrl)),
            D(ShortcutAction.Duplicate, "Clipboard & Selection", "Duplicate", K(Key.D, Ctrl)),
            D(ShortcutAction.SelectAll, "Clipboard & Selection", "Select all", K(Key.A, Ctrl)),
            D(ShortcutAction.DeselectAll, "Clipboard & Selection", "Deselect all", K(Key.A, CtrlShift), K(Key.Escape)),

            // Playback & Navigation (these also work while another panel has focus)
            D(ShortcutAction.TogglePlayPause, "Playback & Navigation", "Play / Pause", K(Key.Space)),
            D(ShortcutAction.StepForward, "Playback & Navigation", "Step forward one frame", K(Key.Right), K(Key.X)),
            D(ShortcutAction.StepBackward, "Playback & Navigation", "Step back one frame", K(Key.Left), K(Key.Z)),
            D(ShortcutAction.GoToStart, "Playback & Navigation", "Go to start", K(Key.Home)),
            D(ShortcutAction.GoToEnd, "Playback & Navigation", "Go to end", K(Key.End)),
            D(ShortcutAction.GoToNextEdit, "Playback & Navigation", "Go to next edit point"),
            D(ShortcutAction.GoToPreviousEdit, "Playback & Navigation", "Go to previous edit point"),
            D(ShortcutAction.GoToNextKeyframe, "Playback & Navigation", "Go to next keyframe", K(Key.Right, Ctrl)),
            D(ShortcutAction.GoToPreviousKeyframe, "Playback & Navigation", "Go to previous keyframe", K(Key.Left, Ctrl)),
            D(ShortcutAction.PlaybackFaster, "Playback & Navigation", "Playback faster (0.25x to 8x)", K(Key.OemCloseBrackets)),
            D(ShortcutAction.PlaybackSlower, "Playback & Navigation", "Playback slower", K(Key.OemOpenBrackets)),
            D(ShortcutAction.PlaybackNormalSpeed, "Playback & Navigation", "Playback at normal speed", K(Key.OemCloseBrackets, Ctrl)),

            // Timeline In / Out
            D(ShortcutAction.MarkIn, "In / Out", "Set In at playhead", K(Key.I)),
            D(ShortcutAction.MarkOut, "In / Out", "Set Out at playhead", K(Key.O)),
            D(ShortcutAction.MarkInOutSelectedClips, "In / Out", "Set In / Out to selected clips", K(Key.Y)),
            D(ShortcutAction.ClearInOut, "In / Out", "Clear In and Out", K(Key.X, Alt)),

            // Edit Operations
            D(ShortcutAction.SplitAtPlayhead, "Editing", "Split at playhead", K(Key.S), K(Key.K, Ctrl)),
            D(ShortcutAction.Delete, "Editing", "Delete", K(Key.Delete), K(Key.R), K(Key.Back)),
            D(ShortcutAction.RippleDelete, "Editing", "Ripple delete", K(Key.Delete, Shift), K(Key.R, Shift)),
            D(ShortcutAction.RippleTrimNext, "Editing", "Ripple trim next edit to playhead", K(Key.Q)),
            D(ShortcutAction.RippleTrimPrevious, "Editing", "Ripple trim previous edit to playhead", K(Key.W)),
            D(ShortcutAction.InsertEdit, "Editing", "Insert", K(Key.OemComma)),
            D(ShortcutAction.OverwriteEdit, "Editing", "Overwrite", K(Key.OemPeriod)),
            D(ShortcutAction.Lift, "Editing", "Lift (remove In to Out, leave a gap)", K(Key.OemSemicolon)),
            D(ShortcutAction.Extract, "Editing", "Extract (remove In to Out, close the gap)", K(Key.OemQuotes)),
            D(ShortcutAction.NestClips, "Editing", "Nest clips", K(Key.C)),
            D(ShortcutAction.UnNestClips, "Editing", "Unnest sequences", K(Key.C, Shift)),
            D(ShortcutAction.MoveClipsUp, "Editing", "Move clips up a track (nothing selected: next edit point)", K(Key.Up)),
            D(ShortcutAction.MoveClipsDown, "Editing", "Move clips down a track (nothing selected: previous edit point)", K(Key.Down)),
            D(ShortcutAction.MoveClipsUpOverwrite, "Editing", "Move clips up exactly one track, overwriting", K(Key.Up, Shift)),
            D(ShortcutAction.MoveClipsDownOverwrite, "Editing", "Move clips down exactly one track, overwriting", K(Key.Down, Shift)),

            // Tools
            D(ShortcutAction.ToolSelection, "Tools", "Selection tool", K(Key.F)),
            D(ShortcutAction.ToolTrackSelectForward, "Tools", "Track Select Forward tool", K(Key.E)),
            D(ShortcutAction.ToolTrackSelectBackward, "Tools", "Track Select Backward tool", K(Key.E, Shift)),
            D(ShortcutAction.ToolRateStretch, "Tools", "Rate Stretch tool", K(Key.G)),
            D(ShortcutAction.ToolSlide, "Tools", "Slide tool", K(Key.U)),
            D(ShortcutAction.ToolRollingEdit, "Tools", "Rolling Edit tool", K(Key.N)),
            D(ShortcutAction.ToolRippleEdit, "Tools", "Ripple Edit tool", K(Key.B)),

            // Clip Modification
            D(ShortcutAction.ToggleClipEnabled, "Clips", "Enable / disable clips", K(Key.V), K(Key.T, Ctrl)),
            D(ShortcutAction.ToggleClipLink, "Clips", "Link / unlink clips", K(Key.L, Ctrl)),
            D(ShortcutAction.ToggleClipGroup, "Clips", "Group / ungroup clips", K(Key.Y, Ctrl)),
            D(ShortcutAction.SpeedDuration, "Clips", "Speed / duration", K(Key.R, Ctrl)),

            // Markers & View
            D(ShortcutAction.AddMarker, "Markers & View", "Add marker at playhead", K(Key.M)),
            D(ShortcutAction.ToggleSnapping, "Markers & View", "Snapping on / off", K(Key.S, Shift)),
            D(ShortcutAction.ToggleSelectionFollowsPlayhead, "Markers & View", "Selection follows playhead on / off", K(Key.F, Shift)),
            D(ShortcutAction.ToggleSelectType, "Markers & View", "Next select type (clips, edges, gaps, cuts)", K(Key.T)),
            D(ShortcutAction.ZoomIn, "Markers & View", "Zoom in", K(Key.A)),
            D(ShortcutAction.ZoomOut, "Markers & View", "Zoom out", K(Key.D)),
            D(ShortcutAction.ZoomToFit, "Markers & View", "Zoom to fit", K(Key.OemBackslash)),
        ];
    }

    // =====================================================================
    // Effect Controls
    // =====================================================================

    public static IEnumerable<ShortcutDef<EffectShortcutAction>> Effects()
    {
        static ShortcutDef<EffectShortcutAction> D(EffectShortcutAction action, string category, string label, params KeyGesture[] keys) => new(action, category, label, keys);

        return
        [
            // Keyframes
            D(EffectShortcutAction.ToggleKeyframe, "Keyframes", "Add / remove a keyframe (active parameter)", K(Key.K)),
            D(EffectShortcutAction.InsertKeyframe, "Keyframes", "Add a keyframe (active parameter)", K(Key.S)),
            D(EffectShortcutAction.InsertKeyframesAll, "Keyframes", "Add a keyframe to every animated parameter", K(Key.W)),
            D(EffectShortcutAction.ToggleAnimation, "Keyframes", "Animation on / off (stopwatch)", K(Key.K, Shift)),
            D(EffectShortcutAction.DeleteKeyframes, "Keyframes", "Delete selected keyframes or effects", K(Key.Delete), K(Key.R), K(Key.Back)),
            D(EffectShortcutAction.DeleteKeyframesAtPlayhead, "Keyframes", "Delete every keyframe at the playhead", K(Key.R, Shift)),

            // Navigate
            D(EffectShortcutAction.PreviousKeyframe, "Go to keyframe", "Previous keyframe (active parameter)", K(Key.J)),
            D(EffectShortcutAction.NextKeyframe, "Go to keyframe", "Next keyframe (active parameter)", K(Key.L)),
            D(EffectShortcutAction.PreviousAnyKeyframe, "Go to keyframe", "Previous keyframe (any parameter)", K(Key.Down)),
            D(EffectShortcutAction.NextAnyKeyframe, "Go to keyframe", "Next keyframe (any parameter)", K(Key.Up)),

            // Clipboard
            D(EffectShortcutAction.CopyKeyframes, "Clipboard", "Copy keyframes or selected effects", K(Key.C, Ctrl)),
            D(EffectShortcutAction.CutKeyframes, "Clipboard", "Cut keyframes or selected effects", K(Key.X, Ctrl)),
            D(EffectShortcutAction.PasteKeyframes, "Clipboard", "Paste keyframes or effects", K(Key.V, Ctrl)),

            // Reset
            D(EffectShortcutAction.ResetParam, "Reset", "Reset the active parameter", K(Key.Back, Ctrl)),
            D(EffectShortcutAction.ResetEffect, "Reset", "Reset the whole effect", K(Key.Back, CtrlShift)),

            // Lanes
            D(EffectShortcutAction.ZoomIn, "Keyframe lanes", "Zoom in", K(Key.A)),
            D(EffectShortcutAction.ZoomOut, "Keyframe lanes", "Zoom out", K(Key.D)),
            D(EffectShortcutAction.ZoomToFit, "Keyframe lanes", "Zoom to fit", K(Key.OemBackslash)),
        ];
    }

    // =====================================================================
    // Viewer
    // =====================================================================

    public static IEnumerable<ShortcutDef<ViewerShortcutAction>> Viewer()
    {
        static ShortcutDef<ViewerShortcutAction> D(ViewerShortcutAction action, string category, string label, params KeyGesture[] keys) => new(action, category, label, keys);

        return
        [
            // Blender-style: the picture under the mouse follows the mouse until a click
            D(ViewerShortcutAction.GrabModal, "Move with the mouse (picture under the mouse)", "Grab: move", K(Key.G)),
            D(ViewerShortcutAction.ScaleModal, "Move with the mouse (picture under the mouse)", "Scale", K(Key.S)),
            D(ViewerShortcutAction.RotateModal, "Move with the mouse (picture under the mouse)", "Rotate", K(Key.R)),

            // Tools (the buttons of the viewer)
            D(ViewerShortcutAction.ToggleMove, "Tools", "Move handles on / off", K(Key.M)),
            D(ViewerShortcutAction.ToggleResize, "Tools", "Resize handles on / off", K(Key.S, Shift)),
            D(ViewerShortcutAction.ToggleRotate, "Tools", "Rotate handle on / off", K(Key.R, Shift)),
            D(ViewerShortcutAction.ToggleCornerPin, "Tools", "Corner Pin on / off", K(Key.F)),
            D(ViewerShortcutAction.ToggleEditPivot, "Tools", "Pivot on / off", K(Key.P)),
            D(ViewerShortcutAction.ToggleText, "Tools", "Text on / off", K(Key.X)),
            D(ViewerShortcutAction.TogglePath, "Tools", "Motion Path tool", K(Key.K)),
            D(ViewerShortcutAction.ToggleParticle, "Tools", "Particle tool", K(Key.J)),
            D(ViewerShortcutAction.ToggleMask, "Tools", "Mask tool", K(Key.L)),
            D(ViewerShortcutAction.ToggleTrack, "Tools", "Track tool", K(Key.Q)),

            // View & transform options
            D(ViewerShortcutAction.ResetView, "View & options", "Fit the picture to the window", K(Key.Home)),
            D(ViewerShortcutAction.TogglePivot, "View & options", "Pivot: Individual Origins / Median Point", K(Key.O)),
            D(ViewerShortcutAction.ToggleSpace, "View & options", "Space: Global / Local", K(Key.T)),
            D(ViewerShortcutAction.ToggleSnapping, "View & options", "Snapping on / off", K(Key.N)),

            // Selection (only the pictures that are in the viewport)
            D(ViewerShortcutAction.SelectAllInViewport, "Selection", "Select all pictures in the viewport", K(Key.A, Ctrl)),
            D(ViewerShortcutAction.DeselectInViewport, "Selection", "Deselect all pictures in the viewport", K(Key.A, CtrlShift)),
        ];
    }
}
