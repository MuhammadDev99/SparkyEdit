using System;

namespace SparkyEdit.TimelinePanel.Core;

public static class TimelineErrors
{
    // State error:
    public static InvalidOperationException NoActiveTimeline() => new($"Active timeline is null.");

    // Argument Range error: frame cannot be used for this operation (e.g. a negative In point, or an Out point at frame 0)
    public static ArgumentOutOfRangeException FrameOutOfRange(int frame) =>
        new(nameof(frame), frame, $"Frame {frame} is outside the valid range for this operation.");

    // Illegal operation: the range is derived from the selection, and nothing usable is selected
    public static InvalidOperationException NoClipsSelected() => new("No clips are selected.");

    // Illegal operation: Lift / Extract work on the area between the In and the Out point, and one of them is missing
    public static InvalidOperationException NoWorkArea() => new("Set an In point and an Out point first.");
}
