using Avalonia;
using System;
using System.Collections.Immutable;

namespace SparkyEdit;

public enum ShortcutAction
{
    // History
    Undo,
    Redo,

    // Clipboard & Selection
    Copy,
    Paste,
    Cut,
    Duplicate,
    SelectAll,
    DeselectAll,

    // Playback & Transport
    TogglePlayPause,
    StepForward,
    StepBackward,
    GoToStart,
    GoToEnd,
    GoToNextEdit,
    GoToPreviousEdit,
    GoToNextKeyframe,
    GoToPreviousKeyframe,
    PlaybackFaster,
    PlaybackSlower,
    PlaybackNormalSpeed,

    // Timeline In / Out
    MarkIn,
    MarkOut,
    MarkInOutSelectedClips,
    ClearInOut,

    // Edit Operations
    SplitAtPlayhead,
    Delete,
    RippleDelete,
    RippleTrimNext,
    RippleTrimPrevious,
    InsertEdit,
    OverwriteEdit,
    Lift,
    Extract,
    NestClips,
    UnNestClips,
    MoveClipsUp,
    MoveClipsDown,
    MoveClipsUpOverwrite,
    MoveClipsDownOverwrite,

    // Tools
    ToolTrackSelectForward,
    ToolTrackSelectBackward,
    ToolSelection,
    ToolRateStretch,
    ToolSlide,
    ToolRollingEdit,
    ToolRippleEdit,

    // Clip Modification
    ToggleClipEnabled,
    ToggleClipLink,
    ToggleClipGroup,
    SpeedDuration,

    // Markers & View
    AddMarker,
    ToggleSnapping,
    ToggleSelectionFollowsPlayhead,
    ToggleSelectType,
    ZoomIn,
    ZoomOut,
    ZoomToFit,

    // Lifecycle
    CancelDrag,
    CancelInteraction
}

[Flags]
public enum Modifiers
{
    None = 0,
    Shift = 1 << 0,
    Ctrl = 1 << 1,
    Alt = 1 << 2,
    Meta = 1 << 3,
}

public enum MouseButton
{
    None,
    Primary,
    Secondary,
    Middle
}

public readonly record struct UIPoint(
    double X,
    double Y
);

public readonly record struct IntersectingElement(Visual element, UIPoint LocalPoint);

public readonly record struct InputContext(
    UIPoint ScreenPoint,
    Modifiers Modifiers,
    MouseButton Button,
    ImmutableArray<IntersectingElement> IntersectingElementsSnapshot
);

public enum InputPhase
{
    Begin,
    Update,
    End,
    Cancel
}

public interface IInputListener
{
    bool Click(InputPhase phase, InputContext ctx) => false;
    void Hover(InputPhase phase, InputContext ctx) { }
    void Drag(InputPhase phase, InputContext ctx) { }
    void DragOver(InputPhase phase, object data, InputContext ctx) { }

    void Wheel(double delta, InputContext ctx) { }
    void DoubleClick(InputContext ctx) { }
    void ContextMenu(InputContext ctx) { }
    bool Shortcut(ShortcutAction action) => false;
    void Focus(InputPhase phase) { }
}