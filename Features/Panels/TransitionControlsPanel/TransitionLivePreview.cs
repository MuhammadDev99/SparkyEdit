namespace SparkyEdit.TransitionControlsPanel;

using SparkyEdit.TimelinePanel.Core;
using System.Collections.Generic;

/// <summary>
/// The settings a transition shows WHILE ONE OF ITS FIELDS IS BEING DRAGGED in the Transition Controls panel: nothing is written to the project until release
/// (one undo step), but the viewer has to follow the drag. The panel puts the settings here, <c>ClipResolver</c> reads them first, so the frame is drawn with them and
/// its signature changes (the viewer redraws, also while paused). Cleared on release / cancel. A hint to the picture only: never saved, never in History.
/// Read from the playback threads too: the map is replaced as a whole (copy on write), readers never lock.
/// </summary>
public static class TransitionLivePreview
{
    private static volatile Dictionary<int, TransitionSettings?>? _map;

    /// <summary>True (and the settings, null = defaults) when the transition with this id is being dragged right now.</summary>
    public static bool TryGet(int transitionId, out TransitionSettings? settings)
    {
        Dictionary<int, TransitionSettings?>? map = _map;
        if (map != null && map.TryGetValue(transitionId, out settings))
            return true;
        settings = null;
        return false;
    }

    public static void Set(IReadOnlyList<int> transitionIds, IReadOnlyList<TransitionSettings?> settings)
    {
        var map = new Dictionary<int, TransitionSettings?>(transitionIds.Count);
        for (int i = 0; i < transitionIds.Count && i < settings.Count; i++)
            map[transitionIds[i]] = settings[i];
        _map = map;
    }

    public static void Clear() => _map = null;
}
