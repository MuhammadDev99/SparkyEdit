namespace SparkyEdit.TimelinePanel.Features;

using SparkyEdit.AssetPanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;

// =========================================================================
// 1. GEOMETRIC PRIMITIVES
// =========================================================================

public readonly record struct CanvasRect(float StartX, float StartY, float EndX, float EndY)
{
    public float MinX => MathF.Min(StartX, EndX);
    public float MaxX => MathF.Max(StartX, EndX);
    public float MinY => MathF.Min(StartY, EndY);
    public float MaxY => MathF.Max(StartY, EndY);

    public float Width => MaxX - MinX;
    public float Height => MaxY - MinY;

    public bool Contains(float x, float y) => x >= MinX && x <= MaxX && y >= MinY && y <= MaxY;

    public bool Intersects(CanvasRect other) =>
        MinX <= other.MaxX && MaxX >= other.MinX && MinY <= other.MaxY && MaxY >= other.MinY;

    public static CanvasRect FromDimensions(float x, float y, float width, float height) =>
        new(x, y, x + width, y + height);
}

// =========================================================================
// 2. HIT-TESTING & INTERACTION TYPES
// =========================================================================

public enum EdgeZone : byte
{
    Left,
    Right,
}

public enum CanvasHitTargetType : byte
{
    None = 0,
    Ruler,
    TrackLane,
    ClipBody,
    ClipHeadEdge,
    ClipTailEdge,
    TransitionBody,
    TransitionLeftEdge,
    TransitionRightEdge,
    TransitionHotspot,
    Marker,
    Gap,
}

public readonly record struct ClipHit(
    Clip Clip,
    ClipEdge? Edge = null,
    EdgeZone? EdgeZone = null
);

public readonly record struct TransitionHit(
    Transition Transition,
    TransitionEdge? Edge = null,
    EdgeZone? EdgeZone = null,
    bool IsOverHotspot = false
);

public readonly record struct MarkerHit(
    Marker Marker
);

public readonly record struct TrackLaneHit(
    Track Track
);

public readonly record struct TimelineCanvasHit(
    CanvasHitTargetType TargetType = CanvasHitTargetType.None,
    int Frame = 0,
    float LocalX = 0f,
    float LocalY = 0f,
    ClipHit? ClipHit = null,
    TransitionHit? TransitionHit = null,
    MarkerHit? MarkerHit = null,
    TrackLaneHit? TrackLaneHit = null,
    Gap? Gap = null
)
{
    public Clip? Clip => ClipHit?.Clip;
    public Transition? Transition => TransitionHit?.Transition;
    public Marker? Marker => MarkerHit?.Marker;

    public bool HasHit => TargetType != CanvasHitTargetType.None;

    public bool IsClip =>
        TargetType is CanvasHitTargetType.ClipBody
                   or CanvasHitTargetType.ClipHeadEdge
                   or CanvasHitTargetType.ClipTailEdge;

    public bool IsTransition =>
        TargetType is CanvasHitTargetType.TransitionBody
                   or CanvasHitTargetType.TransitionLeftEdge
                   or CanvasHitTargetType.TransitionRightEdge
                   or CanvasHitTargetType.TransitionHotspot;

    public bool IsRuler => TargetType == CanvasHitTargetType.Ruler;
    public bool IsTrack => TargetType == CanvasHitTargetType.TrackLane;
    public bool IsGap => TargetType == CanvasHitTargetType.Gap;
    public bool IsMarker => TargetType == CanvasHitTargetType.Marker;

    public static readonly TimelineCanvasHit Empty = new(CanvasHitTargetType.None, 0, 0f, 0f);
}

// =========================================================================
// 3. FILMSTRIP & VIEW STATE MODELS
// =========================================================================

public enum FilmstripDisplayMode : byte
{
    None = 0,
    HeadFrameOnly = 1,
    Continuous = 2
}

public static class FilmstripExtensions
{
    public static (int SheetIndex, int TileInSheet) GetLocation(this FilmstripInfo filmstrip, double timeSeconds)
    {
        if (filmstrip.IntervalSeconds <= 0.0 || filmstrip.Sheets.Count == 0 || filmstrip.FramesPerSheet <= 0)
            return (0, 0);

        int globalFrameIdx = (int)Math.Floor(timeSeconds / filmstrip.IntervalSeconds);
        globalFrameIdx = Math.Clamp(globalFrameIdx, 0, Math.Max(0, filmstrip.TotalFrames - 1));

        int sheetIdx = globalFrameIdx / filmstrip.FramesPerSheet;
        int tileInSheet = globalFrameIdx % filmstrip.FramesPerSheet;

        return (Math.Clamp(sheetIdx, 0, filmstrip.Sheets.Count - 1), tileInSheet);
    }
}

/// <summary>Shared mapping and formatting for the draggable audio clip volume line on the timeline canvas.</summary>
public static class AudioClipVolumeLine
{
    public const float HeaderHeightLogical = 18f;
    public const float BodyPadLogical = 2f;
    public const float MinBodyHeightLogical = 14f;

    /// <summary>Maps dB (+15 .. 0 .. -60) to normalized Y inside the waveform body (0 = top / +15 dB, 0.25 = 0 dB, 1 = bottom / -60 dB).</summary>
    public static float NormFromDb(double db)
    {
        if (db >= 0.0)
            return 0.25f * (1f - Math.Clamp((float)(db / 15.0), 0f, 1f));
        return 0.25f + 0.75f * Math.Clamp((float)(-db / 60.0), 0f, 1f);
    }

    /// <summary>Inverse of <see cref="NormFromDb"/>; values at the very bottom snap to silence (-96 dB).</summary>
    public static double DbFromNorm(float norm)
    {
        norm = Math.Clamp(norm, 0f, 1f);
        if (norm >= 0.995f)
            return -96.0;
        if (norm <= 0.25f)
            return (1.0 - norm / 0.25) * 15.0;
        return -((norm - 0.25) / 0.75) * 60.0;
    }

    public static string FormatDb(double db) =>
        db <= -95.5 ? "-∞ dB" : db > 0.0 ? $"+{db:F1} dB" : $"{db:F1} dB";
}

public class ClipViewState
{
    public required Clip Model { get; init; }
    public ClipSelectType ClipHighlightArea { get; set; } = ClipSelectType.None;

    public string Title { get; set; } = string.Empty;
    public float TitleWidth { get; set; } = 0.0f;

    /// <summary>
    /// The row of the title atlas that holds this clip's name (0..127), deduplicated by unique title and assigned by TextAtlasManager.UpdateDynamicTitles every frame.
    /// -1 = no row (more than 128 distinct titles exist and this clip did not get a slot): the clip then shows "Unknown" instead of its name.
    /// </summary>
    public int TitleSlot { get; set; } = -1;
    public FilmstripDisplayMode FilmstripMode { get; set; } = FilmstripDisplayMode.HeadFrameOnly;

    public string? PeakFilePath { get; set; }
    public string? PosterPath { get; set; }
    public FilmstripInfo? Filmstrip { get; set; }

    public string? ThumbnailPath
    {
        get => PosterPath ?? (Filmstrip != null && Filmstrip.Sheets.Count > 0 ? Filmstrip.Sheets[0] : null);
        set => PosterPath = value;
    }

    public bool IsPreview { get; set; } = false;
    public int StartFramePreview { get; set; } = 0;
    public int EndFramePreview { get; set; } = 0;
    public int SourceInPreview { get; set; } = 0;

    /// <summary>
    /// Speed the clip will have after the running edit (rate stretch). Null = the clip keeps the speed of its model.
    /// Only read while <see cref="IsPreview"/> is set (written only by <see cref="RateStretchInteractions"/>).
    /// </summary>
    public double? SpeedPreview { get; set; } = null;
    public int TrackIndexPreview { get; set; } = 0;
    public bool IsDragging { get; set; } = false;
    public bool IsResizing { get; set; } = false;
    /// <summary>Live clip Volume (dB) while dragging the timeline volume line. Null = read from model.</summary>
    public float? VolumeDbPreview { get; set; } = null;
    /// <summary>True when hovering or dragging the timeline volume line of this audio clip.</summary>
    public bool IsVolumeLineHot { get; set; } = false;

    /// <summary>
    /// Alt-drag: the clip stays where it is (drawn normally) and only a ghost follows the pointer; the release
    /// creates a copy there. Only meaningful together with <see cref="IsPreview"/> + <see cref="IsDragging"/>.
    /// </summary>
    public bool IsDuplicatePreview { get; set; } = false;

    /// <summary>The running resize shrinks this clip away: it will be deleted on release (drawn faded red).</summary>
    public bool IsDeletePreview { get; set; } = false;

    /// <summary>
    /// The running resize is asking this clip's <see cref="ResizeEdge"/> to extend further than it can (start of the
    /// source media, frame 0 or the timeline end). The edge glow turns red as feedback.
    /// </summary>
    public bool ResizeAtLimit { get; set; } = false;

    /// <summary>Edge under the pointer (written only by <see cref="TimelineHoverState"/>). Null = none.</summary>
    public ClipEdge? HoverEdge { get; set; } = null;

    /// <summary>Edge being dragged while <see cref="IsResizing"/> (written only by the resize interaction).</summary>
    public ClipEdge? ResizeEdge { get; set; } = null;

    /// <summary>Razor tool: the frame a click would cut this clip at (a cut line is drawn there). Null = none (written only by <see cref="RazorInteractions"/>).</summary>
    public int? RazorCutFrame { get; set; } = null;
}

public class GapViewState
{
    public required Gap Model { get; init; }
}

public class CutViewState
{
    public required Cut Model { get; init; }
}

public class TrackViewState
{
    public required Track Model { get; init; }
    public double Height { get; set; } = 50.0;
    public bool IsHovered { get; set; } = false;
}

public enum TransitionHighlight : byte
{
    None,
    LeftEdge,
    RightEdge,
    Hotspot,
}

public class TransitionViewState
{
    public required Transition Model { get; init; }
    public TransitionHighlight Highlight { get; set; } = TransitionHighlight.None;
    public bool IsHovered { get; set; } = false;
    public string Title { get; set; } = string.Empty;

    public bool IsPreview { get; set; } = false;
    public int LeftDurationPreview { get; set; } = 0;
    public int RightDurationPreview { get; set; } = 0;
    public bool IsDragging { get; set; } = false;
    public bool IsResizing { get; set; } = false;
    public bool IsHidden { get; set; } = false;

    /// <summary>Drop preview of a transition card being dragged over the timeline: drawn translucent, not engine-owned.</summary>
    public bool IsGhost { get; set; } = false;
}

public class MarkerViewState
{
    public required Marker Model { get; init; }
    public bool IsHovered { get; set; } = false;
}

public class TimelineViewState
{
    public required Timeline Timeline { get; set; }

    /// <summary>Gap mode: the gap under the pointer (a click would select it); null when none.</summary>
    public Gap? HoveredGap { get; set; }

    /// <summary>Cut mode: the cut under the pointer (a click would select it); null when none.</summary>
    public Cut? HoveredCut { get; set; }

    /// <summary>Clips can only be dragged / trimmed in Clips mode (<see cref="TimelineContext.SelectType"/>); Gap, Cut and Edges modes are for selecting only.</summary>
    public bool CanEditClips => TimelineContext.Instance.SelectType == TimelineSelectType.FullClip;

    public IReadOnlyList<ClipViewState> Clips { get; set; } = [];
    public IReadOnlyList<TrackViewState> Tracks { get; set; } = [];
    public IReadOnlyList<TransitionViewState> Transitions { get; set; } = [];

    public IReadOnlyList<MarkerViewState> Markers { get; set; } = [];
    public IReadOnlyList<GapViewState> GapViewState { get; set; } = [];
    public IReadOnlyList<CutViewState> CutViewState { get; set; } = [];

    public IReadOnlyList<int> SnapGuideFrames { get; set; } = [];

    /// <summary>An effect card is being dragged over the timeline: the clips that WILL get the effect when it is dropped (drawn tinted green with a green border). Null = no effect drag.</summary>
    public IReadOnlySet<Clip>? EffectDropTargets { get; set; }

    /// <summary>An effect card is being dragged over this clip but it cannot take the effect (wrong kind of clip, has it already, chain full): drawn tinted red with a red border.</summary>
    public Clip? EffectDropBlocked { get; set; }

    /// <summary>The marker under the pointer (drawn lightened); null when none.</summary>
    public Marker? HoveredMarker { get; set; }

    /// <summary>Markers being dragged and the live frame offset applied to them (view only, the engine is untouched until release).</summary>
    public IReadOnlySet<Marker>? MarkerDragSet { get; set; }
    public int MarkerDragDelta { get; set; }
    public CanvasRect? ActiveMarquee { get; set; }

    private float _zoom = 1.0f;

    /// <summary>Pixels per frame (logical pixels). Changing it raises <see cref="ZoomChanged"/>, so views that must match the timeline's zoom (the keyframe lanes) can follow.</summary>
    public float Zoom
    {
        get => _zoom;
        set
        {
            if (_zoom == value)
                return;
            _zoom = value;
            ZoomChanged?.Invoke(this);
        }
    }

    /// <summary>Raised (on the thread that changed it, normally the UI thread) after any timeline view's zoom changed. The argument is the view whose zoom it was.</summary>
    public static event Action<TimelineViewState>? ZoomChanged;

    public float ScrollOffsetX { get; set; } = 0.0f;
    public float ScrollOffsetY { get; set; } = 0.0f;

    // Backward-compatible alias
    public float ScrollOffset
    {
        get => ScrollOffsetX;
        set => ScrollOffsetX = value;
    }

    public float ViewportWidth { get; set; } = 0.0f;
    public float ViewportHeight { get; set; } = 0.0f;

    public bool IsPreview { get; set; } = false;

    /// <summary>
    /// Preview only: how many tracks beyond the current top track a clip drag is hovering over. They do not
    /// exist in the engine yet (the Move creates them on release), so the layout draws them above the top
    /// track at <see cref="Config.DefaultTrackHeight"/>. Always 0 outside a clip drag.
    /// </summary>
    public int PreviewExtraTracks { get; set; } = 0;

    /// <summary>
    /// True while the playhead is being scrubbed. The needle is drawn at <see cref="PlayheadFramePreview"/>
    /// instead of the engine's PlayheadPosition. Deliberately separate from <see cref="IsPreview"/>, which
    /// switches the scene builder onto its (slow) per-clip preview lookups.
    /// </summary>
    public bool IsScrubbing { get; set; } = false;
    public int PlayheadFramePreview { get; set; } = 0;

    /// <summary>
    /// Sideways offset of the playhead needle and cap in logical pixels, purely visual. Driven by
    /// <c>Playhead.Buzz()</c>; 0 otherwise. Never affects the engine's PlayheadPosition or hit-testing.
    /// </summary>
    public float PlayheadOffsetPx { get; set; } = 0.0f;

    /// <summary>How red the playhead is drawn, 0 (normal colour) to 1 (full red). Driven by <c>Playhead.Buzz()</c>.</summary>
    public float PlayheadAlert { get; set; } = 0.0f;

    /// <summary>When true, stereo waveforms are drawn as one combined lane (loudest of L/R) instead of two.</summary>
    public bool CombineWaveformChannels { get; set; } = false;
    public bool ShowAudioLoudness { get; set; } = true;
}

// =========================================================================
// 4. TIMELINE CANVAS CONTRACT
// =========================================================================

public interface ITimelineCanvas
{
    // --- State & Viewport ---
    TimelineViewState State { get; set; }
    float DpiScale { get; }

    float Zoom { get; set; }
    float ScrollOffsetX { get; set; }
    float ScrollOffsetY { get; set; }

    // --- Cursor & Input Coordinates ---
    float CursorLocalX { get; }
    float CursorLocalY { get; }

    float ViewportWidth { get; }
    float ViewportHeight { get; }

    // --- Direct Spatial Queries ---
    TimelineCanvasHit HitTest(float localX, float localY);
    TimelineCanvasHit HitTestAtCursor() => HitTest(CursorLocalX, CursorLocalY);

    void GetClipsInRect(CanvasRect rect, List<Clip> results);

    // Coordinate conversion utilities
    float FrameToLocalX(float frame);
    float LocalXToFrame(float localX);
    float TrackIndexToLocalY(int trackIndex);
    int LocalYToTrackIndex(float localY);

    // --- Lifecycle & Presentation ---
    void Invalidate();
}

public abstract class TimelineCanvas : Avalonia.Controls.NativeControlHost, ITimelineCanvas
{
    public TimelineViewState State { get; set; }

    public float Zoom
    {
        get => State.Zoom;
        set => State.Zoom = value;
    }

    public float ScrollOffsetX
    {
        get => State.ScrollOffsetX;
        set => State.ScrollOffsetX = value;
    }

    public float ScrollOffsetY
    {
        get => State.ScrollOffsetY;
        set => State.ScrollOffsetY = value;
    }

    public float CursorLocalX { get; protected set; }
    public float CursorLocalY { get; protected set; }

    public float ViewportWidth => (float)Bounds.Width;
    public float ViewportHeight => (float)Bounds.Height;

    public abstract float DpiScale { get; }

    protected TimelineCanvas(TimelineViewState initialState)
    {
        State = initialState ?? throw new ArgumentNullException(nameof(initialState));
    }

    public abstract TimelineCanvasHit HitTest(float localX, float localY);

    public virtual TimelineCanvasHit HitTestAtCursor() => HitTest(CursorLocalX, CursorLocalY);

    public abstract void GetClipsInRect(CanvasRect rect, List<Clip> results);

    public virtual float FrameToLocalX(float frame) => (frame * State.Zoom) - State.ScrollOffsetX;

    public virtual float LocalXToFrame(float localX) =>
        State.Zoom > 0.0f ? (localX + State.ScrollOffsetX) / State.Zoom : 0.0f;

    public abstract float TrackIndexToLocalY(int trackIndex);
    public abstract int LocalYToTrackIndex(float localY);

    public abstract void Invalidate();
}