using SparkyEdit.TimelinePanel.Core;
using System.Collections.Generic;

namespace SparkyEdit.TimelinePanel;

public class TimelineSync : IUISyncable<Timeline>, ISingleton<TimelineSync>
{
    public static TimelineSync Instance { get; } = new();

    public void Add(IReadOnlyList<Timeline> items)
    {
        throw new System.NotImplementedException();
    }

    public void Refresh(IReadOnlyList<Timeline> items)
    {
        // Timeline-level state (playhead, tool, snapping...) is read straight from the model by the canvas,
        // which SyncManager invalidates after every change, so there is no view state to patch here.
        // This used to throw, which made every SetPlayhead (playback tick, scrub commit) blow up.
    }

    public void Remove(IReadOnlyList<Timeline> items)
    {
        throw new System.NotImplementedException();
    }
}
