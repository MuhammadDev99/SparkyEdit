using System;

namespace SparkyEdit.TimelinePanel.Core;

public static class MarkerErrors
{
    // State error: too many markers
    public static InvalidOperationException LimitExceeded(int maxLimit) =>
        new($"The number of markers cannot exceed {maxLimit}.");

    // Argument Range error: markers cannot sit before frame 0
    public static ArgumentOutOfRangeException NegativeFrame(int frame) =>
        new(nameof(frame), frame, "A marker cannot be placed before frame 0.");
}
