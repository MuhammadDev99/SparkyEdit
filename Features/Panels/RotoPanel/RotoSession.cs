namespace SparkyEdit.RotoPanel;

using SparkyEdit.EffectsPanel;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TimelinePanel.Features;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;

/// <summary>
/// What one Track run produced (not saved by itself): the outline of ONE video for every frame that was followed. Keyed by grid frame (grid frame n shows the moment
/// n / <see cref="GridFps"/> seconds of the video file), so any clip of that file can use it whatever part it shows. <see cref="RotoSession.SaveResult"/> keeps it as a roto effect.
/// </summary>
public sealed class RotoTrackResult
{
    public RotoTrackResult(int clipId, int sourceAssetId, int sourceWidth, int sourceHeight, double gridFps, Dictionary<int, Vector2[]> contours)
    {
        ClipId = clipId;
        SourceAssetId = sourceAssetId;
        SourceWidth = sourceWidth;
        SourceHeight = sourceHeight;
        GridFps = gridFps;
        Contours = contours;
    }

    public int ClipId { get; }
    public int SourceAssetId { get; }
    public int SourceWidth { get; }
    public int SourceHeight { get; }
    public double GridFps { get; }

    /// <summary>Outline (closed polygon, picture UV 0..1, y down) per grid frame.</summary>
    public Dictionary<int, Vector2[]> Contours { get; }

    public int Count => Contours.Count;
}

/// <summary>Where a Track run is: following frames, asked to pause (it stops at the next frame), or held.</summary>
public enum RotoRunPhase
{
    Running,
    PauseRequested,
    Paused,
}

public enum RotoToolMode
{
    SmartBrush,
    Polygon,
    Rectangle,
    Ellipse,
}

/// <summary>
/// Shared state and editing actions for the Rotoscoping panel (Smart Brush + manual shapes) and the viewer overlay.
/// Actual mask data lives in <see cref="Clip.Effects"/> as <see cref="RotoMask.DefId"/> instances,
/// so every edit, keyframe, and undo/redo step goes through <see cref="TimelineEditor.Effects"/>.
/// </summary>
public sealed class RotoSession
{
    public static RotoSession Instance { get; } = new();

    private RotoSession() { }

    private bool _isOpen;
    private bool _overlayVisible = true;
    private bool _penMode;
    private RotoToolMode _toolMode = RotoToolMode.SmartBrush;
    private float _brushSizePx = 28f;
    private bool _brushAdd = true;
    private int _activeClipId;
    private EffectRef? _activeMask;
    private int? _selectedPointIndex;

    // Smart Brush per-(clipId, localFrame) strokes, cached RGB grids, and segmentation state
    private readonly Dictionary<(int ClipId, int LocalFrame), List<BrushStroke>> _strokes = [];
    private readonly Dictionary<(int ClipId, int LocalFrame), FrameRgb> _frameCache = [];
    private readonly Dictionary<(int ClipId, int LocalFrame), SmartBrushResult> _lastResults = [];

    private CancellationTokenSource? _propCts;
    private RotoRunPhase _runPhase = RotoRunPhase.Running;
    private System.Threading.Tasks.TaskCompletionSource? _pauseGate;

    // run timing: only the time the run was actually going counts (a pause stops the clock); the estimate follows the recent speed
    private long _activeTicks;          // Stopwatch ticks the run was going, up to _activeSince
    private long _activeSince;          // Stopwatch timestamp the run last started going (0 while paused)
    private double _lastRateProgress;   // progress and active seconds at the last update that moved
    private double _lastRateSeconds;
    private double _progressPerSecond;  // smoothed speed (share of the run per second); 0 until two frames are done
    private int _busyCount;
    private string _busyText = string.Empty;
    private int _runId;
    private bool _isPropagating;
    private double _propProgress;
    private string _propStatus = string.Empty;
    private bool _dimBackgroundWhileEditing = true;

    public event Action? Changed;

    // ---- tracking (the same choices as the Track panel: which frames, and how the follower behaves) ----

    /// <summary>Which frames Track follows the outline through.</summary>
    public SparkyEdit.Tracking.TrackRange Range { get; set; } = SparkyEdit.Tracking.TrackRange.FullClip;

    /// <summary>For <see cref="SparkyEdit.Tracking.TrackRange.Around"/>: seconds before / after the playhead that are followed.</summary>
    public double BeforeSeconds { get; set; } = 5.0;
    public double AfterSeconds { get; set; } = 5.0;

    /// <summary>The behaviour of the follower (sliders of the panel); applies to the NEXT Track.</summary>
    public RotoTuning Tuning { get; private set; } = RotoTuning.Default;

    public void SetTuneEdge(double v) => Tuning = Tuning with { EdgeWidth = (float)Math.Clamp(v, 0.003, 0.08) };
    public void SetTuneAdapt(double v) => Tuning = Tuning with { Adapt = (float)Math.Clamp(v, 0.0, 0.8) };
    public void SetTuneShape(double v) => Tuning = Tuning with { ShapeTrust = (float)Math.Clamp(v, 0.0, 8.0) };
    public void SetTuneSmooth(double v) => Tuning = Tuning with { Smoothness = (float)Math.Clamp(v, 1.0, 20.0) };
    public void SetTuneMaxLost(double v) => Tuning = Tuning with { MaxLost = Math.Clamp((int)Math.Round(v), 0, 100) };
    public void ResetTuning() => Tuning = RotoTuning.Default;

    /// <summary>The last Track run, or null. Never saved by itself: <see cref="SaveResult"/> turns it into a roto effect of the Assets panel.</summary>
    public RotoTrackResult? Result { get; private set; }

    /// <summary>True once <see cref="Result"/> was kept as a roto effect.</summary>
    public bool ResultSaved { get; private set; }

    /// <summary>The roto effect of the Assets panel that <see cref="Result"/> was loaded from or saved as; "Update" then changes that card instead of making a new one. Null: a new result.</summary>
    public int? SavedAssetId { get; private set; }

    public void SetResult(RotoTrackResult? result)
    {
        Result = result;
        _cleared.Clear();
        ResultSaved = false;
        if (result == null)
            SavedAssetId = null;
        Changed?.Invoke();
    }

    /// <summary>Forgets the tracked result, so the next Track starts a new one.</summary>
    public void ClearResult() => SetResult(null);

    /// <summary>
    /// A Track run finished. When there already is a result of the SAME video its frames are kept and only the frames this run followed are replaced: that is how a bad stretch is fixed
    /// (set In / Out around it, paint the correction, Track). A run on another video starts a new result.
    /// </summary>
    public void MergeResult(RotoTrackResult run)
    {
        if (Result is { } old && old.SourceAssetId == run.SourceAssetId && Math.Abs(old.GridFps - run.GridFps) < 0.001)
        {
            var merged = new Dictionary<int, Vector2[]>(old.Contours);
            foreach ((int g, Vector2[] contour) in run.Contours)
                merged[g] = contour;
            Result = new RotoTrackResult(run.ClipId, run.SourceAssetId, run.SourceWidth, run.SourceHeight, run.GridFps, merged);
        }
        else
        {
            Result = run;
            SavedAssetId = null;
        }
        _cleared.Clear();
        ResultSaved = false;
        Changed?.Invoke();
    }

    /// <summary>Opens a saved roto effect for fixing: its outlines become the tracked result, and "Update" writes the changes back to the same card.</summary>
    public void LoadAsset(RotoAsset asset, bool notify = true)
    {
        var contours = new Dictionary<int, Vector2[]>();
        for (int i = 0; i < asset.Contours.Length; i++)
        {
            if (asset.Contours[i] is { Length: >= 3 } c)
                contours[asset.FirstFrame + i] = c;
        }
        Result = new RotoTrackResult(asset.SourceClipId, asset.SourceAssetId, asset.SourceWidth, asset.SourceHeight, asset.GridFps, contours);
        _cleared.Clear();
        SavedAssetId = asset.Id;
        ResultSaved = true;
        if (notify)
            Changed?.Invoke();
    }

    /// <summary>
    /// Keeps <see cref="Result"/> as a new roto effect in the library (so it shows up in the Assets panel) together with the matte settings
    /// (feather, expansion, opacity, invert, smooth curve). Null when there is nothing to keep.
    /// </summary>
    public RotoAsset? SaveResult(string baseName, RotoMatte matte)
    {
        if (Result is not { Count: > 0 } result || ResultSaved)
            return null;

        int first = int.MaxValue, last = int.MinValue;
        foreach (int g in result.Contours.Keys)
        {
            first = Math.Min(first, g);
            last = Math.Max(last, g);
        }

        var contours = new Vector2[]?[last - first + 1];
        foreach ((int g, Vector2[] contour) in result.Contours)
            contours[g - first] = contour;

        RotoAsset asset = SavedAssetId is int savedId && RotoLibrary.Replace(savedId, result.ClipId, result.SourceWidth, result.SourceHeight, result.GridFps, first, contours, matte) is { } updated
            ? updated
            : RotoLibrary.Add(baseName, result.SourceAssetId, result.ClipId, result.SourceWidth, result.SourceHeight, result.GridFps, first, contours, matte);
        SavedAssetId = asset.Id;
        ResultSaved = true;
        if (_trackedClipId == result.ClipId && _trackedInstance >= 0)
            _links[(_trackedClipId, _trackedInstance)] = asset.Id; // the mask the result was tracked from now belongs to this card
        Changed?.Invoke();
        return asset;
    }

    public bool DimBackgroundWhileEditing
    {
        get => _dimBackgroundWhileEditing;
        set
        {
            if (_dimBackgroundWhileEditing == value) return;
            _dimBackgroundWhileEditing = value;
            Changed?.Invoke();
        }
    }

    public bool IsOpen
    {
        get => _isOpen;
        set
        {
            if (_isOpen == value) return;
            _isOpen = value;
            if (!value)
                _penMode = false;
            Changed?.Invoke();
        }
    }

    public bool OverlayVisible
    {
        get => _overlayVisible;
        set
        {
            if (_overlayVisible == value) return;
            _overlayVisible = value;
            Changed?.Invoke();
        }
    }

    public RotoToolMode ToolMode
    {
        get => _toolMode;
        set
        {
            if (_toolMode == value) return;
            _toolMode = value;
            if (value != RotoToolMode.Polygon)
                _penMode = false;
            Changed?.Invoke();
        }
    }

    public float BrushSizePx
    {
        get => _brushSizePx;
        set
        {
            float clamped = Math.Clamp(value, 6f, 160f);
            if (Math.Abs(_brushSizePx - clamped) < 0.01f) return;
            _brushSizePx = clamped;
            Changed?.Invoke();
        }
    }

    private bool _brushEraser;

    /// <summary>True = the brush is the Eraser: it removes the brush strokes it is dragged over.</summary>
    public bool BrushEraser
    {
        get => _brushEraser;
        set
        {
            if (_brushEraser == value) return;
            _brushEraser = value;
            Changed?.Invoke();
        }
    }

    /// <summary>True = Foreground (+) green brush, False = Background (-) red brush.</summary>
    public bool BrushAdd
    {
        get => _brushAdd;
        set
        {
            if (_brushAdd == value) return;
            _brushAdd = value;
            Changed?.Invoke();
        }
    }

    public bool PenMode
    {
        get => _penMode;
        set
        {
            if (_penMode == value) return;
            _penMode = value;
            Changed?.Invoke();
        }
    }

    public int ActiveClipId => _activeClipId;
    public EffectRef? ActiveMask => _activeMask;

    /// <summary>
    /// While the Rotoscoping panel is open, the mask being edited is shown ALONE: the other roto masks of that clip do not cut the picture (masks normally cut it out together).
    /// True for a mask of the target clip that is not the active one (all of them while "+ New roto mask" is waiting for its first stroke). Closing the panel brings them all back.
    /// </summary>
    public bool HidesMask(int clipId, EffectRef fx)
        => IsOpen && _activeClipId == clipId && (_pendingNew || (_activeMask is { } active && active != fx));

    public int? SelectedPointIndex
    {
        get => _selectedPointIndex;
        set
        {
            if (_selectedPointIndex == value) return;
            _selectedPointIndex = value;
            Changed?.Invoke();
        }
    }

    public bool IsPropagating => _isPropagating;

    /// <summary>Counts the Track runs: lets a question asked about one run (Cancel's confirmation) tell whether that run is still the one going.</summary>
    public int RunId => _runId;

    public RotoRunPhase RunPhase => _isPropagating ? _runPhase : RotoRunPhase.Running;

    /// <summary>The run was asked to pause and has not stopped yet (it stops after the frame it is on).</summary>
    public bool IsPauseRequested => _isPropagating && _runPhase == RotoRunPhase.PauseRequested;

    /// <summary>The run is held: the playhead stays on the frame it stopped at, brush strokes can be painted on it, and Resume carries on.</summary>
    public bool IsPaused => _isPropagating && _runPhase == RotoRunPhase.Paused;

    public double PropagateProgress => _propProgress;

    /// <summary>Seconds the run has been going, without the time it was paused.</summary>
    public double ElapsedSeconds
    {
        get
        {
            long ticks = _activeTicks;
            if (_activeSince != 0)
                ticks += System.Diagnostics.Stopwatch.GetTimestamp() - _activeSince;
            return ticks / (double)System.Diagnostics.Stopwatch.Frequency;
        }
    }

    /// <summary>Estimated seconds left, from the recent speed of the run; null while there is not enough to go on.</summary>
    public double? RemainingSeconds
        => _isPropagating && _progressPerSecond > 1e-6 && _propProgress > 0 ? Math.Max(0.0, (1.0 - _propProgress) / _progressPerSecond) : null;

    /// <summary>"Elapsed 0:42  -  about 1:15 left" for the panel (empty when no run is going).</summary>
    public string PropagateTimeText
    {
        get
        {
            if (!_isPropagating)
                return string.Empty;
            string text = $"Elapsed {FormatDuration(ElapsedSeconds)}";
            if (RemainingSeconds is { } left)
                text += $"  -  about {FormatDuration(left)} left";
            else
                text += "  -  estimating the time left...";
            return _runPhase == RotoRunPhase.Paused ? text + "  (paused)" : text;
        }
    }

    private static string FormatDuration(double seconds)
    {
        int total = (int)Math.Round(Math.Max(0.0, seconds));
        int h = total / 3600, m = total % 3600 / 60, s = total % 60;
        return h > 0 ? $"{h}:{m:00}:{s:00}" : $"{m}:{s:00}";
    }

    /// <summary>What the brush is busy with (loading the AI, working out a stroke), or empty. The panel shows it with a moving bar.</summary>
    public string BusyText => _busyText;
    public bool IsBusy => _busyCount > 0;

    /// <summary>Something slow started (a brush stroke is being solved, the AI is loading). Pair with <see cref="EndBusy"/>; the text of the latest call shows.</summary>
    public void BeginBusy(string text)
    {
        _busyCount++;
        _busyText = text;
        Changed?.Invoke();
    }

    /// <summary>The text of what is going on changes while it is still busy (the AI finished loading, the stroke is being worked out).</summary>
    public void UpdateBusy(string text)
    {
        if (_busyCount == 0 || _busyText == text)
            return;
        _busyText = text;
        Changed?.Invoke();
    }

    public void EndBusy()
    {
        if (_busyCount > 0)
            _busyCount--;
        if (_busyCount == 0)
            _busyText = string.Empty;
        Changed?.Invoke();
    }
    public string PropagateStatus => _propStatus;

    public void NotifyChanged() => Changed?.Invoke();

    // "+ New roto mask" was chosen: no mask is active, so the next brush stroke starts a fresh mask instead of changing one that exists
    private bool _pendingNew;

    /// <summary>True while the next stroke starts a new mask on <see cref="TargetClipId"/>.</summary>
    public bool PendingNewMask => _pendingNew && _activeClipId == TargetClipId;

    /// <summary>The one clip the Rotoscoping panel works on (set by the panel: exactly one video or image clip among the selected clips), or -1. The viewer's roto tools only touch this clip.</summary>
    public int TargetClipId { get; set; } = -1;

    /// <summary>A clip the Rotoscoping panel can work on: a video or an image. Audio, text, 3D, particles, adjustment layers and so on are not pictures to cut a subject out of.</summary>
    public static bool IsRotoSource(Clip clip) => (clip.Type is ClipType.Video or ClipType.Image) && SupportsRoto(clip);

    /// <summary>The video / image clips of a selection. Every other clip (the linked audio of a video, a title, ...) is ignored, so it never stops the panel from working.</summary>
    public static List<Clip> RotoSources(IReadOnlyList<Clip> targets)
    {
        var sources = new List<Clip>(targets.Count);
        foreach (Clip c in targets)
        {
            if (IsRotoSource(c))
                sources.Add(c);
        }
        return sources;
    }

    /// <summary>The ONE video or image clip among the selected clips, or null when there is none or more than one. Other kinds of clip in the selection are ignored.</summary>
    public static Clip? SingleRotoClip(IReadOnlyList<Clip> targets)
    {
        Clip? found = null;
        foreach (Clip c in targets)
        {
            if (!IsRotoSource(c))
                continue;
            if (found != null)
                return null; // two pictures selected: ambiguous
            found = c;
        }
        return found;
    }

    public void BeginNewMask(Clip clip)
    {
        _activeClipId = clip.Id;
        _activeMask = null;
        _pendingNew = true;
        _selectedPointIndex = null;
        Changed?.Invoke();
    }

    // Which roto effect (card) a mask of a clip came from / was saved as: (clip id, mask instance) -> card id. Only kept while the app runs.
    private readonly Dictionary<(int Clip, int Instance), int> _links = [];
    private int _trackedClipId = -1;
    private int _trackedInstance = -1;

    public void LinkMask(int clipId, int instance, int assetId) => _links[(clipId, instance)] = assetId;

    /// <summary>The roto effect (card) this mask belongs to, or null for a mask that was never saved.</summary>
    public int? LinkedAssetOf(int clipId, int instance) => _links.TryGetValue((clipId, instance), out int id) ? id : null;

    /// <summary>The mask of this clip that carries this card's outline (when it was made from it or saved as it), or null.</summary>
    public EffectRef? LinkedMask(int clipId, int assetId)
    {
        foreach (((int clip, int instance), int id) in _links)
        {
            if (clip == clipId && id == assetId)
                return new EffectRef(RotoMask.DefId, instance);
        }
        return null;
    }

    // ---- preview of the tracked outline: the viewer shows the followed outline on every frame the run has reached (and afterwards, from <see cref="Result"/>), before anything is saved ----
    private readonly object _previewLock = new();
    private Dictionary<int, Vector2[]>? _live; // the outlines of the run in progress, by grid frame
    private double _liveFps;

    /// <summary>A Track run starts: its outlines are shown as they are found.</summary>
    public void BeginLivePreview(double gridFps)
    {
        lock (_previewLock)
        {
            _live = [];
            _liveFps = gridFps;
        }
    }

    /// <summary>The run found the outline of this grid frame (any thread).</summary>
    public void PublishLive(int gridFrame, Vector2[] contour)
    {
        lock (_previewLock)
        {
            if (_live != null)
                _live[gridFrame] = contour;
        }
    }

    public void EndLivePreview()
    {
        lock (_previewLock)
            _live = null;
    }

    /// <summary>
    /// The outline Track found for this frame of the tracked mask (the live run first, then the finished result), or null: no tracked outline here, so the mask is read as the clip says.
    /// A frame the user painted on keeps what the clip's mask says (the correction shows at once). Any thread.
    /// </summary>
    public Vector2[]? PreviewContour(Clip clip, EffectRef fx, int localFrame)
    {
        if (clip.Id != _trackedClipId || fx.Instance != _trackedInstance || clip.Asset is not SparkyEdit.AssetPanel.VideoAsset video)
            return null;
        if (_isPropagating && _runPhase == RotoRunPhase.Paused && _fresh.Contains((clip.Id, localFrame))
            && !(_strokes.TryGetValue((clip.Id, localFrame), out List<BrushStroke>? freshStrokes) && freshStrokes.Count > 0))
            return EmptyContour; // cleared while paused: no matte on this frame
        if (!_isPropagating && _cleared.Contains((clip.Id, localFrame)))
        {
            bool ownEmpty = IsEmptyContour(ReadOwnContour(clip, fx, localFrame));
            LogRoto($"PreviewContour clip {clip.Id} frame {localFrame}: frame is in the cleared set, own mask empty = {ownEmpty} -> " + (ownEmpty ? "tracker outline HIDDEN" : "tracker outline SHOWN (the mask was changed since the clear, e.g. by Undo)"), dedupe: true);
            if (ownEmpty)
                return null; // Clear Strokes emptied this frame's own mask: the tracker's saved outline must not show through it (Undo changes the mask, so the outline comes back)
        }
        bool following = _isPropagating && _runPhase != RotoRunPhase.Paused; // a paused run shows a correction painted on a frame at once
        if (_strokes.TryGetValue((clip.Id, localFrame), out List<BrushStroke>? strokes) && strokes.Count > 0 && !following)
            return null;
        if (TimelineContext.Instance.ActiveTimeline is not { } timeline)
            return null;

        double fps = timeline.FrameRate.ToFps();
        if (fps <= 0.0)
            fps = 30.0;
        TimeSpan duration = video.Metadata?.Duration ?? TimeSpan.Zero;

        lock (_previewLock)
        {
            Dictionary<int, Vector2[]>? source = _live;
            double gridFps = _liveFps;
            if (source == null || source.Count == 0)
            {
                if (Result is not { Count: > 0 } result || result.SourceAssetId != video.Id)
                    return null;
                source = result.Contours;
                gridFps = result.GridFps;
            }

            int g = (int)Math.Round(SparkyEdit.PlaybackPipeline.FrameScheduling.ClipResolver.SourceSecondsAt(clip, clip.Start + localFrame, fps, duration) * gridFps);
            for (int d = 0; d <= 2; d++)
            {
                if (source.TryGetValue(g + d, out Vector2[]? c) && c.Length >= 3)
                    return c;
                if (d > 0 && source.TryGetValue(g - d, out c) && c.Length >= 3)
                    return c;
            }
            if (_live != null && Result is { Count: > 0 } old && old.SourceAssetId == video.Id && old.Contours.TryGetValue(g, out Vector2[]? oc) && oc.Length >= 3)
                return oc; // frames the run has not reached yet keep the earlier result
        }
        return null;
    }

    /// <summary>Wraps a reader of a roto mask's values: while a tracked outline exists for this frame, the mask reads as that custom outline.</summary>
    public Func<string, ParamValue> WithPreview(Clip clip, EffectRef fx, int localFrame, Func<string, ParamValue> inner)
    {
        if (PreviewContour(clip, fx, localFrame) is not { } contour)
            return inner;
        int count = Math.Min(contour.Length, RotoMask.MaxPoints);
        return key =>
        {
            if (key == EffectMask.ModeKey)
                return new ParamValue(EffectMask.ModeCustom);
            if (key == EffectMask.CountKey)
                return new ParamValue(count);
            if (key.StartsWith(EffectMask.Prefix + "p", StringComparison.Ordinal))
            {
                for (int i = 0; i < count; i++)
                {
                    if (key == EffectMask.PointKey(i))
                        return new ParamValue(contour[i].X, contour[i].Y);
                }
            }
            return inner(key);
        };
    }

    /// <summary>A Track run started from this mask: when the result is saved, that card belongs to this mask.</summary>
    public void NoteTrackedMask(int clipId, EffectRef fx)
    {
        _trackedClipId = clipId;
        _trackedInstance = fx.Instance;
    }

    /// <summary>
    /// The selected mask came from a roto effect of the Assets panel: open that effect as the tracked result, so Track fixes it and Update writes it back.
    /// Never replaces a result that has not been saved yet.
    /// </summary>
    public void AutoPick(Clip clip, EffectRef fx)
    {
        if (IsPropagating || !_links.TryGetValue((clip.Id, fx.Instance), out int id) || SavedAssetId == id)
            return;
        if (Result != null && !ResultSaved)
            return;
        if (RotoLibrary.Find(id) is { } card)
            LoadAsset(card, notify: false);
    }

    public void SelectMask(Clip clip, EffectRef? fx)
    {
        _pendingNew = false;
        _activeClipId = clip.Id;
        _activeMask = fx;
        _selectedPointIndex = null;
        Changed?.Invoke();
    }

    public List<BrushStroke> GetStrokes(int clipId, int localFrame) =>
        _strokes.TryGetValue((clipId, localFrame), out List<BrushStroke>? list) ? list : [];

    public void AddStroke(int clipId, int localFrame, BrushStroke stroke)
    {
        var key = (clipId, localFrame);
        if (!_strokes.TryGetValue(key, out List<BrushStroke>? list))
        {
            list = [];
            _strokes[key] = list;
        }
        list.Add(stroke);
    }

    public void ClearStrokes(int clipId, int localFrame)
    {
        var key = (clipId, localFrame);
        _strokes.Remove(key);
        _lastResults.Remove(key);
        _snaps.RemoveAll(s => s.Clip.Id == clipId && s.Local == localFrame); // nothing to bring back for this frame any more
        Changed?.Invoke();
    }

    // Frames of a paused run that were cleared: no matte there until a new selection is painted (which is solved from scratch, not as a change of the outline the run had found)
    private readonly HashSet<(int ClipId, int Local)> _fresh = [];

    /// <summary>A tiny triangle in the middle: "no matte" that the mask system still accepts as an outline (the picture stays dimmed with Dim BG on).</summary>
    private static readonly Vector2[] EmptyContour = [new(0.5f, 0.5f), new(0.5005f, 0.5f), new(0.5f, 0.5005f)];

    /// <summary>The frame was cleared while this run was paused (even if a selection was painted since).</summary>
    public bool WasClearedWhilePaused(int clipId, int localFrame) => _isPropagating && _fresh.Contains((clipId, localFrame));

    /// <summary>The frame was cleared while paused and has no new selection yet (the next stroke starts a fresh selection).</summary>
    public bool IsFreshFrame(int clipId, int localFrame)
        => _isPropagating && _runPhase == RotoRunPhase.Paused && _fresh.Contains((clipId, localFrame)) && GetLastResult(clipId, localFrame) == null;

    /// <summary>
    /// Clear Strokes while a run is paused: the matte of this frame is cleared completely, so a new selection can be painted from scratch.
    /// The next stroke is solved on its own (not as a change of the old outline) and Resume carries on from that new selection.
    /// </summary>
    public void ClearPausedEdits(Clip clip, int localFrame)
    {
        RecordStrokeState(clip, localFrame);
        ClearStrokes(clip.Id, localFrame);
        _fresh.Add((clip.Id, localFrame));
        _baseContours[(clip.Id, localFrame)] = EmptyContour;
        UpdatePropagation(_propProgress, "Cleared. Paint the new selection on this frame, then Resume.");
    }

    private static string s_lastRotoLog = string.Empty;

    /// <summary>Writes to the SparkyLogger, group "Roto". With dedupe the same line is not written twice in a row (for code that runs every frame).</summary>
    internal static void LogRoto(string message, bool dedupe = false)
    {
        if (dedupe)
        {
            if (message == s_lastRotoLog)
                return;
            s_lastRotoLog = message;
        }
        SparkyLogger.Log(message, "Clear", "Roto");
    }

    /// <summary>One line that says where the outline of this frame comes from (strokes, the clip's own mask, the tracker's saved result) - for the log.</summary>
    public string DescribeFrame(Clip clip, int localFrame)
    {
        EffectRef? fx = ResolveActiveMask(clip)?.Ref;
        int strokes = GetStrokes(clip.Id, localFrame).Count;
        string own = "no active mask";
        string preview = "n/a";
        string maskText = "none";
        if (fx is { } f)
        {
            maskText = "instance " + f.Instance;
            Vector2[]? c = ReadOwnContour(clip, f, localFrame);
            own = c == null ? "not a custom outline" : c.Length + " points" + (IsEmptyContour(c) ? " (EMPTY placeholder)" : string.Empty);
            Vector2[]? p = PreviewContour(clip, f, localFrame);
            preview = p == null ? "none (the clip's own mask is shown)" : p.Length + " points" + (IsEmptyContour(p) ? " (EMPTY placeholder)" : string.Empty);
        }
        string result = Result == null ? "none" : Result.Count + " frames";
        return $"clip {clip.Id} frame {localFrame}: strokes={strokes}, activeMask={maskText}, ownMask={own}, trackerPreview={preview}, inClearedSet={_cleared.Contains((clip.Id, localFrame))}, propagating={_isPropagating}, trackedClip={_trackedClipId}/instance {_trackedInstance}, trackerResult={result}";
    }

    /// <summary>True for the "no matte" placeholder outline (a tiny triangle in the middle) that Clear Strokes writes into a frame.</summary>
    public static bool IsEmptyContour(Vector2[]? contour)
    {
        if (contour == null || contour.Length != 3)
            return false;
        foreach (Vector2 p in contour)
        {
            if (MathF.Abs(p.X - 0.5f) > 0.002f || MathF.Abs(p.Y - 0.5f) > 0.002f)
                return false;
        }
        return true;
    }

    /// <summary>
    /// Clear Strokes while no run is paused: the brush strokes of this frame are dropped AND the matte they (or a Rotoscope run) left on the frame is cleared,
    /// as one undo step. The next stroke starts a new selection from scratch.
    /// </summary>
    // Frames whose matte Clear Strokes emptied (outside a paused run). Forgotten when a new run starts or another result is opened.
    private readonly HashSet<(int ClipId, int Local)> _cleared = [];

    /// <summary>The outline the clip's own mask has on this frame (what the tracker's preview is laid over), or null when it is not a custom outline.</summary>
    private static Vector2[]? ReadOwnContour(Clip clip, EffectRef fx, int localFrame)
    {
        if (clip.Effects == null)
            return null;
        if ((int)Math.Round(ClipEffects.Get(clip.Effects, fx, EffectMask.ModeKey, localFrame).X) != EffectMask.ModeCustom)
            return null;
        int count = Math.Clamp((int)Math.Round(ClipEffects.Get(clip.Effects, fx, EffectMask.CountKey, localFrame).X), 3, RotoMask.MaxPoints);
        var pts = new Vector2[count];
        for (int i = 0; i < count; i++)
        {
            ParamValue p = ClipEffects.Get(clip.Effects, fx, EffectMask.PointKey(i), localFrame);
            pts[i] = new Vector2((float)p.X, (float)p.Y);
        }
        return pts;
    }

    public void ClearFrameMatte(Clip clip, int localFrame)
    {
        LogRoto("ClearFrameMatte start - " + DescribeFrame(clip, localFrame));
        RecordStrokeState(clip, localFrame); // Undo brings the strokes and the matte back together
        var key = (clip.Id, localFrame);
        _strokes.Remove(key);
        _lastResults.Remove(key); // (the remembered states are kept, unlike ClearStrokes: they are what Undo restores)
        _baseContours.Remove(key);
        _cleared.Add(key);

        EffectRef? existing = ResolveActiveMask(clip)?.Ref;
        if (existing == null)
        {
            LogRoto("ClearFrameMatte: the clip has no active roto mask, so only the strokes and the cached result were cleared");
            Changed?.Invoke();
            return;
        }
        bool animated = ClipEffects.IsAnimated(clip.Effects, existing.Value, EffectMask.PointKey(0));
        bool locked = clip.Track is not { IsLocked: false };
        LogRoto($"ClearFrameMatte: writing the empty outline into mask instance {existing.Value.Instance} (animated={animated}, trackLocked={locked}, supportsRoto={SupportsRoto(clip)})");
        CommitContour(clip, existing, EmptyContour, localFrame, animated, "Clear Rotoscope Matte");
        LogRoto("ClearFrameMatte done - " + DescribeFrame(clip, localFrame));
    }

    public void ReplaceStrokes(int clipId, int localFrame, List<BrushStroke> strokes)
    {
        _strokes[(clipId, localFrame)] = strokes;
        Changed?.Invoke();
    }

    // ---- undo / redo of brush strokes ----
    // The strokes live here, the outline they made lives in the clip (and is undone by the timeline's history). So that Undo / Redo bring the strokes back too, every time a stroke is
    // added or erased the strokes are remembered together with the clip's effects they belong to; when the history changes, a frame whose clip effects equal a remembered state gets
    // exactly the strokes of that state.
    private sealed record StrokeSnap(Clip Clip, int Local, ClipEffects? Fx, BrushStroke[] Strokes, SmartBrushResult? Result);

    private readonly List<StrokeSnap> _snaps = [];
    private readonly Dictionary<(int ClipId, int Local), Vector2[]?> _baseContours = [];
    private bool _committing;
    private bool _historyHooked;

    /// <summary>Remembers the strokes of this frame with the clip's effects as they are now (call before and after a stroke / erase).</summary>
    public void RecordStrokeState(Clip clip, int localFrame)
    {
        HookHistory();
        BrushStroke[] strokes = [.. GetStrokes(clip.Id, localFrame)];
        SmartBrushResult? result = GetLastResult(clip.Id, localFrame);
        for (int i = _snaps.Count - 1; i >= 0; i--)
        {
            StrokeSnap last = _snaps[i];
            if (last.Clip != clip || last.Local != localFrame)
                continue;
            if (Equals(last.Fx, clip.Effects) && SameStrokes(last.Strokes, strokes))
                return;
            break;
        }
        _snaps.Add(new StrokeSnap(clip, localFrame, clip.Effects, strokes, result));
        if (_snaps.Count > 400)
            _snaps.RemoveRange(0, 100);
    }

    private static bool SameStrokes(BrushStroke[] a, BrushStroke[] b)
    {
        if (a.Length != b.Length)
            return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (!ReferenceEquals(a[i].Uvs, b[i].Uvs))
                return false;
        }
        return true;
    }

    /// <summary>The outline of this frame before its first brush stroke (what erasing every stroke goes back to), or null.</summary>
    public Vector2[]? GetBaseContour(int clipId, int localFrame) => _baseContours.TryGetValue((clipId, localFrame), out Vector2[]? c) ? c : null;

    public void SetBaseContour(int clipId, int localFrame, Vector2[]? contour) => _baseContours[(clipId, localFrame)] = contour;

    /// <summary>Writes the outline of a brush stroke / erase into the clip (one undo step) and remembers the strokes that belong to it.</summary>
    public void CommitContour(Clip clip, EffectRef? existing, Vector2[] contour, int localFrame, bool animated, string label)
    {
        _committing = true; // the history changes below: the strokes are already what they should be
        try
        {
            ApplyContour(clip, existing, contour, localFrame, ensureAnimated: animated, label: label);
        }
        finally
        {
            _committing = false;
        }
        RecordStrokeState(clip, localFrame);
    }

    private void HookHistory()
    {
        if (_historyHooked)
            return;
        _historyHooked = true;
        History.Instance.Changed += OnHistoryChanged;
    }

    private void OnHistoryChanged()
    {
        if (_committing || _snaps.Count == 0)
            return;

        bool changed = false;
        var done = new HashSet<(Clip, int)>();
        for (int i = _snaps.Count - 1; i >= 0; i--)
        {
            StrokeSnap newest = _snaps[i];
            if (!done.Add((newest.Clip, newest.Local)))
                continue;

            // the newest remembered state of this frame whose clip effects are the ones the clip has now
            for (int j = i; j >= 0; j--)
            {
                StrokeSnap s = _snaps[j];
                if (s.Clip != newest.Clip || s.Local != newest.Local || !Equals(s.Fx, newest.Clip.Effects))
                    continue;
                BrushStroke[] now = [.. GetStrokes(s.Clip.Id, s.Local)];
                if (!SameStrokes(now, s.Strokes))
                {
                    _strokes[(s.Clip.Id, s.Local)] = [.. s.Strokes];
                    if (s.Result != null)
                        _lastResults[(s.Clip.Id, s.Local)] = s.Result;
                    else
                        _lastResults.Remove((s.Clip.Id, s.Local));
                    changed = true;
                }
                break;
            }
        }
        if (changed)
            Changed?.Invoke();
    }

    public FrameRgb? GetCachedFrame(int clipId, int localFrame) =>
        _frameCache.TryGetValue((clipId, localFrame), out FrameRgb? f) ? f : null;

    public void SetCachedFrame(int clipId, int localFrame, FrameRgb frame)
    {
        if (_frameCache.Count > 64)
            _frameCache.Clear();
        _frameCache[(clipId, localFrame)] = frame;
    }

    public SmartBrushResult? GetLastResult(int clipId, int localFrame) =>
        _lastResults.TryGetValue((clipId, localFrame), out SmartBrushResult? r) ? r : null;

    public void SetLastResult(int clipId, int localFrame, SmartBrushResult? result)
    {
        if (result == null)
        {
            _lastResults.Remove((clipId, localFrame));
            return;
        }
        if (_lastResults.Count > 64)
            _lastResults.Clear();
        _lastResults[(clipId, localFrame)] = result;
    }

    public static List<EffectInstance> GetMasks(Clip clip)
    {
        var list = new List<EffectInstance>();
        if (clip.Effects == null)
            return list;
        foreach (EffectInstance inst in clip.Effects.Items)
        {
            if (string.Equals(inst.Ref.DefId, RotoMask.DefId, StringComparison.Ordinal))
                list.Add(inst);
        }
        return list;
    }

    public EffectInstance? ResolveActiveMask(Clip clip)
    {
        if (_pendingNew)
        {
            if (_activeClipId == clip.Id)
                return null; // "+ New roto mask": nothing is active until the first stroke makes it
            _pendingNew = false;
        }

        List<EffectInstance> masks = GetMasks(clip);
        if (masks.Count == 0)
        {
            if (_activeClipId == clip.Id)
            {
                _activeMask = null;
                _selectedPointIndex = null;
            }
            return null;
        }

        if (_activeClipId == clip.Id && _activeMask is { } current)
        {
            foreach (EffectInstance inst in masks)
            {
                if (inst.Ref == current)
                    return inst;
            }
        }

        _activeClipId = clip.Id;
        _activeMask = masks[0].Ref;
        _selectedPointIndex = null;
        return masks[0];
    }

    public static bool SupportsRoto(Clip clip) =>
        clip.Type is ClipType.Video or ClipType.Project or ClipType.Image or ClipType.Text or ClipType.Particles or ClipType.Adjustment;

    public static int NextFreeInstance(Clip clip)
    {
        if (clip.Effects == null)
            return 0;
        var used = new HashSet<int>();
        foreach (EffectInstance inst in clip.Effects.Items)
        {
            if (string.Equals(inst.Ref.DefId, RotoMask.DefId, StringComparison.Ordinal))
                used.Add(inst.Ref.Instance);
        }
        int id = 0;
        while (used.Contains(id))
            id++;
        return id;
    }

    public EffectRef? AddMask(Clip clip, int mode, int localFrame)
    {
        if (!SupportsRoto(clip) || clip.Track is not { IsLocked: false })
            return null;

        var fx = new EffectRef(RotoMask.DefId, NextFreeInstance(clip));
        using (ChangeTracker.Track(label: "Add Rotoscope Mask"))
        {
            TimelineEditor.Effects.AddEffect([clip], fx);
            TimelineEditor.Effects.SetParam([clip], fx, EffectMask.ModeKey, new ParamValue(mode), Components.X, localFrame);
            if (mode == EffectMask.ModeCustom)
                TimelineEditor.Effects.SetParam([clip], fx, EffectMask.SmoothKey, ParamValue.Of(false), Components.X, localFrame);
        }

        _pendingNew = false;
        _activeClipId = clip.Id;
        _activeMask = fx;
        _selectedPointIndex = null;
        Changed?.Invoke();
        return fx;
    }

    public void RemoveMask(Clip clip, EffectRef fx)
    {
        if (clip.Track is not { IsLocked: false })
            return;

        TimelineEditor.Effects.RemoveEffect([clip], fx);
        if (_activeClipId == clip.Id && _activeMask == fx)
        {
            _activeMask = null;
            _selectedPointIndex = null;
        }
        Changed?.Invoke();
    }

    /// <summary>Applies a Smart Brush contour to the active roto mask (creating one if needed) in one undo step.</summary>
    public EffectRef? ApplyContour(Clip clip, EffectRef? existingFx, Vector2[] contour, int localFrame, bool ensureAnimated = false, string label = "Smart Brush")
        => ApplyContourBatch(clip, existingFx, [(localFrame, contour)], ensureAnimated, notify: true, label: label);

    /// <summary>Applies a batch of propagated contours to the active roto mask in a single copy-on-write pass.</summary>
    public EffectRef? ApplyContourBatch(
        Clip clip,
        EffectRef? existingFx,
        IReadOnlyList<(int LocalFrame, Vector2[] Contour)> batch,
        bool ensureAnimated = true,
        bool notify = true,
        string label = "Propagate Rotoscope")
    {
        if (!SupportsRoto(clip) || clip.Track is not { IsLocked: false } || batch.Count == 0)
            return existingFx;

        int maxLen = 0;
        for (int i = 0; i < batch.Count; i++)
        {
            if (batch[i].Contour.Length > maxLen)
                maxLen = batch[i].Contour.Length;
        }
        int count = Math.Min(maxLen, RotoMask.MaxPoints);
        if (count < 3)
            return existingFx;

        EffectRef fx = existingFx ?? new EffectRef(RotoMask.DefId, NextFreeInstance(clip));
        if (existingFx == null && EffectLibrary.IsFull(clip, EffectLibrary.Find(fx.DefId)))
            return null;

        bool? smoothCurve = existingFx == null ? false : null;
        using (ChangeTracker.Track(label: label))
        {
            ClipEffects? next = ClipEffects.WithRotoContours(clip.Effects, fx, batch, count, ensureAnimated, smoothCurve);
            if (!Equals(next, clip.Effects))
                clip.Effects = next;
        }

        _pendingNew = false;
        _activeClipId = clip.Id;
        _activeMask = fx;
        if (notify)
            Changed?.Invoke();
        return fx;
    }

    public bool AddPoint(Clip clip, EffectRef fx, Vector2 uv, int localFrame)
    {
        if (clip.Track is not { IsLocked: false })
            return false;

        int mode = (int)Math.Round(ClipEffects.Get(clip.Effects, fx, EffectMask.ModeKey, localFrame).X);
        int count = (int)Math.Round(ClipEffects.Get(clip.Effects, fx, EffectMask.CountKey, localFrame).X);
        if (mode != EffectMask.ModeCustom || count >= RotoMask.MaxPoints)
            return false;

        using (ChangeTracker.Track(label: "Add Rotoscope Point"))
        {
            TimelineEditor.Effects.SetParam([clip], fx, EffectMask.PointKey(count), new ParamValue(uv.X, uv.Y), Components.X | Components.Y, localFrame);
            TimelineEditor.Effects.SetParam([clip], fx, EffectMask.CountKey, new ParamValue(count + 1), Components.X, localFrame);
        }

        _activeClipId = clip.Id;
        _activeMask = fx;
        _selectedPointIndex = count;
        Changed?.Invoke();
        return true;
    }

    public bool RemovePoint(Clip clip, EffectRef fx, int index, int localFrame)
    {
        if (clip.Track is not { IsLocked: false })
            return false;

        int mode = (int)Math.Round(ClipEffects.Get(clip.Effects, fx, EffectMask.ModeKey, localFrame).X);
        int count = (int)Math.Round(ClipEffects.Get(clip.Effects, fx, EffectMask.CountKey, localFrame).X);
        if (mode != EffectMask.ModeCustom || count <= 3 || index < 0 || index >= count)
            return false;

        using (ChangeTracker.Track(label: "Delete Rotoscope Point"))
        {
            for (int i = index; i < count - 1; i++)
            {
                ParamValue nextVal = ClipEffects.Get(clip.Effects, fx, EffectMask.PointKey(i + 1), localFrame);
                TimelineEditor.Effects.SetParam([clip], fx, EffectMask.PointKey(i), nextVal, Components.X | Components.Y, localFrame);
            }
            TimelineEditor.Effects.SetParam([clip], fx, EffectMask.CountKey, new ParamValue(count - 1), Components.X, localFrame);
        }

        _selectedPointIndex = index < count - 1 ? index : count - 2;
        Changed?.Invoke();
        return true;
    }

    public void ResetShape(Clip clip, EffectRef fx, int localFrame)
    {
        if (clip.Track is not { IsLocked: false })
            return;

        int mode = (int)Math.Round(ClipEffects.Get(clip.Effects, fx, EffectMask.ModeKey, localFrame).X);
        using (ChangeTracker.Track(label: "Reset Rotoscope Shape"))
        {
            if (mode == EffectMask.ModeCustom)
            {
                TimelineEditor.Effects.SetParam([clip], fx, EffectMask.CountKey, new ParamValue(4), Components.X, localFrame);
                for (int i = 0; i < 4; i++)
                    TimelineEditor.Effects.ResetParam([clip], fx, EffectMask.PointKey(i), localFrame);
            }
            else
            {
                TimelineEditor.Effects.ResetParam([clip], fx, EffectMask.Prefix + "center", localFrame);
                TimelineEditor.Effects.ResetParam([clip], fx, EffectMask.Prefix + "size", localFrame);
                TimelineEditor.Effects.ResetParam([clip], fx, EffectMask.Prefix + "rotation", localFrame);
                TimelineEditor.Effects.ResetParam([clip], fx, EffectMask.Prefix + "round", localFrame);
            }
        }
        _selectedPointIndex = null;
        Changed?.Invoke();
    }

    public void KeyAllShape(Clip clip, EffectRef fx, int localFrame)
    {
        if (clip.Track is not { IsLocked: false })
            return;

        int mode = (int)Math.Round(ClipEffects.Get(clip.Effects, fx, EffectMask.ModeKey, localFrame).X);
        using (ChangeTracker.Track(label: "Keyframe Rotoscope Shape"))
        {
            if (mode == EffectMask.ModeCustom)
            {
                int count = Math.Clamp((int)Math.Round(ClipEffects.Get(clip.Effects, fx, EffectMask.CountKey, localFrame).X), 3, RotoMask.MaxPoints);
                for (int i = 0; i < count; i++)
                {
                    string key = EffectMask.PointKey(i);
                    if (!ClipEffects.IsAnimated(clip.Effects, fx, key))
                        TimelineEditor.Effects.SetAnimated([clip], fx, key, true, localFrame);
                    else
                        TimelineEditor.Effects.AddKeyframe([clip], fx, key, localFrame);
                }
            }
            else
            {
                string[] keys = [EffectMask.Prefix + "center", EffectMask.Prefix + "size", EffectMask.Prefix + "rotation"];
                foreach (string key in keys)
                {
                    if (!ClipEffects.IsAnimated(clip.Effects, fx, key))
                        TimelineEditor.Effects.SetAnimated([clip], fx, key, true, localFrame);
                    else
                        TimelineEditor.Effects.AddKeyframe([clip], fx, key, localFrame);
                }
            }
        }
        Changed?.Invoke();
    }

    public CancellationToken BeginPropagation(string status)
    {
        _propCts?.Cancel();
        _propCts?.Dispose();
        _propCts = new CancellationTokenSource();
        _runPhase = RotoRunPhase.Running;
        _pauseGate = null;
        _runId++;
        _isPropagating = true;
        _propProgress = 0;
        _propStatus = status;
        _fresh.Clear();
        _cleared.Clear();
        _activeTicks = 0;
        _activeSince = System.Diagnostics.Stopwatch.GetTimestamp();
        _lastRateProgress = 0;
        _lastRateSeconds = 0;
        _progressPerSecond = 0;
        Changed?.Invoke();
        return _propCts.Token;
    }

    public void UpdatePropagation(double progress, string status)
    {
        _propProgress = Math.Clamp(progress, 0, 1);
        _propStatus = status;
        if (_activeSince != 0 && _propProgress > _lastRateProgress)
        {
            double now = ElapsedSeconds;
            double dt = now - _lastRateSeconds;
            if (_lastRateSeconds == 0)
            {
                // the first frame also pays for loading the AI and the first picture: it only sets the starting point of the speed
                _lastRateProgress = _propProgress;
                _lastRateSeconds = Math.Max(now, 0.001);
            }
            else if (dt > 0.001)
            {
                double rate = (_propProgress - _lastRateProgress) / dt;
                _progressPerSecond = _progressPerSecond <= 0 ? rate : (0.8 * _progressPerSecond) + (0.2 * rate);
                _lastRateProgress = _propProgress;
                _lastRateSeconds = now;
            }
        }
        Changed?.Invoke();
    }

    public void EndPropagation(string status = "")
    {
        _runPhase = RotoRunPhase.Running;
        _pauseGate = null;
        _isPropagating = false;
        _propProgress = 0;
        _propStatus = status;
        _fresh.Clear();
        _activeTicks = 0;
        _activeSince = 0;
        _progressPerSecond = 0;
        Changed?.Invoke();
    }

    public void CancelPropagation()
    {
        _propCts?.Cancel(); // a run that is held (paused) ends too: its gate is cancelled with the token
    }

    /// <summary>Cancels the run with this <see cref="RunId"/> only: a question that was open while that run ended (or another began) cancels nothing.</summary>
    public void CancelPropagation(int runId)
    {
        if (_isPropagating && runId == _runId)
            CancelPropagation();
    }

    /// <summary>The Pause button: the run stops after the frame it is on (see <see cref="EnterPause"/>).</summary>
    public void RequestPause()
    {
        if (!_isPropagating || _runPhase != RotoRunPhase.Running)
            return;
        _runPhase = RotoRunPhase.PauseRequested;
        Changed?.Invoke();
    }

    /// <summary>The Resume button (or a pause that was asked for and not reached yet is taken back).</summary>
    public void Resume()
    {
        if (!_isPropagating || _runPhase == RotoRunPhase.Running)
            return;
        if (_runPhase == RotoRunPhase.Paused && _activeSince == 0)
            _activeSince = System.Diagnostics.Stopwatch.GetTimestamp();
        _runPhase = RotoRunPhase.Running;
        System.Threading.Tasks.TaskCompletionSource? gate = _pauseGate;
        _pauseGate = null;
        Changed?.Invoke();
        gate?.TrySetResult();
    }

    /// <summary>
    /// The run calls this at a frame boundary when <see cref="IsPauseRequested"/>: the run is now paused and the task it returns completes when the user presses Resume.
    /// Cancelling the run while it is held cancels the task (an <see cref="OperationCanceledException"/> where the run awaits it).
    /// </summary>
    public System.Threading.Tasks.Task EnterPause(CancellationToken ct)
    {
        var gate = new System.Threading.Tasks.TaskCompletionSource(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
        _pauseGate = gate;
        _runPhase = RotoRunPhase.Paused;
        if (_activeSince != 0)
        {
            _activeTicks += System.Diagnostics.Stopwatch.GetTimestamp() - _activeSince; // the clock stops while paused
            _activeSince = 0;
        }
        CancellationTokenRegistration registration = ct.Register(static state => ((System.Threading.Tasks.TaskCompletionSource)state!).TrySetCanceled(), gate);
        gate.Task.ContinueWith(_ => registration.Dispose(), System.Threading.Tasks.TaskScheduler.Default);
        Changed?.Invoke();
        return gate.Task;
    }

    public static bool TryFindAdjacentKeyframe(Clip clip, EffectRef fx, int localFrame, int direction, out int targetLocalFrame)
    {
        targetLocalFrame = localFrame;
        if (clip.Effects == null)
            return false;

        EffectInstance? inst = null;
        foreach (EffectInstance item in clip.Effects.Items)
        {
            if (item.Ref == fx)
            {
                inst = item;
                break;
            }
        }
        if (inst == null)
            return false;

        int? best = null;
        foreach (ParamEntry entry in inst.Entries)
        {
            if (!entry.KeysOn || entry.Track == null || entry.Track.Keys.Count == 0)
                continue;
            foreach (Keyframe kf in entry.Track.Keys)
            {
                if (direction < 0 && kf.Frame < localFrame)
                {
                    if (best == null || kf.Frame > best.Value)
                        best = kf.Frame;
                }
                else if (direction > 0 && kf.Frame > localFrame)
                {
                    if (best == null || kf.Frame < best.Value)
                        best = kf.Frame;
                }
            }
        }

        if (best is not { } found)
            return false;
        targetLocalFrame = found;
        return true;
    }
}
