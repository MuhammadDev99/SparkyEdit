using System;

namespace SparkyEdit.TimelinePanel.Core;

public class TimelineEditor : ITimelineEditor
{
    public static IGapOperations Gaps { get; } = new GapOperations();
    public static ICutOperations Cuts { get; } = new CutOperations();
    public static IClipOperations Clips { get; } = new ClipOperations();
    public static IEffectOperations Effects { get; } = new EffectOperations();
    public static ITransitionOperations Transitions { get; } = new TransitionOperations();
    public static IMarkerOperations Markers { get; } = new MarkerOperations();
    public static ITrackOperations Tracks { get; } = new TrackOperations();
    public static ITimelineOperations Timeline { get; } = new TimelineOperations();
    // Fully qualified: inside TimelineEditor the simple name History is this property, not the class.
    public static IHistory History { get; } = SparkyEdit.TimelinePanel.Core.History.Instance;

    // 1. Global event (Project Bin, Tab Bar, Autosave, History)
    public static event Action<StateChange>? OnChange;

    internal static void Emit(StateChange change)
    {
        OnChange?.Invoke(change);
    }

    private TimelineEditor() { }
}
