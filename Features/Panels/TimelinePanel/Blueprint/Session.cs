namespace SparkyEdit.TimelinePanel;

using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TimelinePanel.Features;
using System.Collections.Generic;

// ==========================================
// 1. ROOT SINGLE ACTIVE SESSION HOLDER
// ==========================================

public interface ISession { }

public static class Session
{
    public static ISession? Current => SessionManager.Instance.Current;
    public static bool IsActive => SessionManager.Instance.IsActive;
    public static void Clear() => SessionManager.Instance.Cancel();
}

// ==========================================
// 1b. EFFECT SCRUB SESSION (dragging a field of the Effect Controls panel)
//     Nothing is written while it runs. Release = ONE SetParam = one undo step. Esc (Session.Clear) = revert.
//     Only the components in Mask mean anything; the others keep each clip's own value.
//     PerClip (viewer on-screen controls on several clips): each clip gets its OWN preview value, so a group moves / scales / turns relative to where each clip is.
//     Companion (viewer "Group" mode: several clips turn / scale as ONE element): a SECOND parameter (Position) that changes together with ParamKey,
//     each clip with its own value, and is written in the same undo step.
// ==========================================

/// <summary>A second parameter an <see cref="EffectScrubSession"/> edits alongside its main one (e.g. Position while Rotation / Scale is dragged on a group).</summary>
public record ScrubCompanion(string Key, Components Mask, IReadOnlyDictionary<int, ParamValue> Values);

public record EffectScrubSession(
    IReadOnlyList<Clip> Clips,
    EffectRef Effect,
    string ParamKey,
    ParamValue Preview,
    Components Mask,
    IReadOnlyDictionary<int, ParamValue>? PerClip = null, // clip id -> that clip's own preview value (viewer controls on several clips); null = Preview for every clip
    ScrubCompanion? Companion = null, // second parameter edited together with ParamKey (viewer Group mode); null = none
    IReadOnlyList<ScrubCompanion>? Extras = null // further parameters edited together (Median Point resize: the Corner Pin points of rotated clips); null = none
) : ISession;

// ==========================================
// 2. CLIP SESSIONS & CONTRACT
// ==========================================

public record ClipDragSession(
    IReadOnlyList<Clip> Clips,
    int FrameDelta,
    int TrackDelta
) : ISession;

public record ClipResizeSession(
    IReadOnlyList<Clip> Clips,
    ClipEdge Edge,
    int FrameDelta
) : ISession;

public record ClipSelectForwardSession(
    IReadOnlyList<Clip> Clips,
    int FrameDelta
) : ISession;

public record ClipSelectBackwardSession(
    IReadOnlyList<Clip> Clips,
    int FrameDelta
) : ISession;

public record ClipRateStretchSession(
    IReadOnlyList<Clip> Clips,
    ClipEdge Edge,
    int FrameDelta
) : ISession;

public record ClipRollingEditSession(
    IReadOnlyList<Clip> Clips,
    ClipEdge Edge,
    int FrameDelta
) : ISession;

public record ClipRippleEditSession(
    IReadOnlyList<Clip> Clips,
    ClipEdge Edge,
    int FrameDelta
) : ISession;

public record ClipSlideSession(
    IReadOnlyList<Clip> Clips,
    int FrameDelta
) : ISession;

public record ClipSlipSession(
    IReadOnlyList<Clip> Clips,
    int FrameDelta
) : ISession;

public interface IClipSessions
{
    bool IsActive { get; }
    void Cancel();

    ClipDragSession? Drag { get; }
    ClipResizeSession? Resize { get; }
    ClipSelectForwardSession? SelectForward { get; }
    ClipSelectBackwardSession? SelectBackward { get; }
    ClipRateStretchSession? RateStretch { get; }
    ClipRollingEditSession? RollingEdit { get; }
    ClipRippleEditSession? RippleEdit { get; }
    ClipSlideSession? Slide { get; }
    ClipSlipSession? Slip { get; }
}

// ==========================================
// 3. TRANSITION SESSIONS & CONTRACT
// ==========================================

public record TransitionDragSession(
    IReadOnlyList<Transition> Transitions,
    int FrameDelta
) : ISession;

public record TransitionResizeSession(
    IReadOnlyList<Transition> Transitions,
    TransitionEdge Edge,
    int FrameDelta
) : ISession;

public interface ITransitionSessions
{
    bool IsActive { get; }
    void Cancel();

    TransitionDragSession? Drag { get; }
    TransitionResizeSession? Resize { get; }
}
// ==========================================
// 4. TRACK SESSIONS & CONTRACT
// ==========================================

public record TrackHeightResizeSession(
    Track Track,
    double StartHeight,
    double NewHeight
) : ISession;

public interface ITrackSessions
{
    bool IsActive { get; }
    void Cancel();

    TrackHeightResizeSession? HeightResize { get; }
}

// ==========================================
// 5. TIMELINE SESSIONS & CONTRACT
// ==========================================

public record TimelineScrubSession(
    Timeline Timeline,
    int StartFrame,
    int NewFrame
) : ISession;

public record MarqueeDragSession(
    Timeline Timeline,
    CanvasRect Marquee,
    IReadOnlyList<Clip>? PreviewSelection = null // clips the band would select right now (timeline order); null = not a clip marquee
) : ISession;


public interface ITimelineSessions
{
    bool IsActive { get; }
    void Cancel();

    TimelineScrubSession? Scrub { get; }
    MarqueeDragSession? MarqueeDrag { get; }
}

// ==========================================
// 6. MARKER SESSIONS & CONTRACT
// ==========================================

public record MarkerDragSession(
    IReadOnlyList<Marker> Markers,
    int FrameDelta
) : ISession;

public interface IMarkerSessions
{
    bool IsActive { get; }
    void Cancel();

    MarkerDragSession? Drag { get; }
}