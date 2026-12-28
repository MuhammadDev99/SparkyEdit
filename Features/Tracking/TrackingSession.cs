namespace SparkyEdit.Tracking;

using Avalonia.Threading;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;

/// <summary>Which frames Track follows the marker through.</summary>
public enum TrackRange
{
    /// <summary>Every frame of the selected clip.</summary>
    FullClip,
    /// <summary>Every frame of the video FILE, whatever part of it the clip shows. Done once: every clip of the file can use the result.</summary>
    FullVideo,
    /// <summary>The timeline's In / Out points (work area), as far as they cover the clip.</summary>
    WorkArea,
    /// <summary>From <see cref="TrackingSession.BeforeSeconds"/> before the marker's frame to <see cref="TrackingSession.AfterSeconds"/> after it.</summary>
    Around,
}

/// <summary>
/// The state of the Track panel and of the viewer's Track tool, in ONE place (both only read and write this): which point of which clip was picked,
/// the tracker options, the running analysis, the finished <see cref="PointTrack"/> and the clip it will be pinned to. UI thread only
/// (the analysis itself runs on a worker and comes back through the dispatcher). Never saved: a track is a working result, the keys it bakes are what stays.
/// </summary>
public sealed class TrackingSession
{
    public static TrackingSession Instance { get; } = new();

    private TrackingSession() { }

    /// <summary>Anything the panel shows changed (pick, spot quality, progress, result, target).</summary>
    public event Action? Changed;

    /// <summary>The viewer's Track tool should switch on / off (see <see cref="Picking"/>).</summary>
    public event Action? PickingChanged;

    // ---- the tool -------------------------------------------------------------------------------------------------------------------

    /// <summary>True while the next click on the picture picks the point (the viewer shows the Track tool).</summary>
    public bool Picking { get; private set; }

    /// <summary>The Track tab is on screen: the viewer draws the picked point and the track over the picture.</summary>
    public bool PanelOpen { get; set; }

    /// <summary>Makes the viewer draw the picked point and the track again (a patch size or a tab change moved them).</summary>
    public void RedrawOverlay()
    {
        Version++;
        Changed?.Invoke();
    }

    public void SetPicking(bool on)
    {
        if (Picking == on)
            return;
        Picking = on;
        PickingChanged?.Invoke();
        Changed?.Invoke();
    }

    // ---- the points -----------------------------------------------------------------------------------------------------------------

    private readonly List<TrackPoint> _points = [];
    private TrackPoint? _active;
    private int _nextPointId = 1;
    private readonly HashSet<int> _hydratedAssetIds = [];

    internal void ResetHydrated() => _hydratedAssetIds.Clear();
    private int _defaultPatch = 32;

    /// <summary>Every tracking position in the viewport, in the order they were added.</summary>
    public IReadOnlyList<TrackPoint> Points => _points;

    /// <summary>The position that Track follows (the one the panel's drop down shows); null when there is none.</summary>
    public TrackPoint? Active => _active;

    /// <summary>
    /// Which point of the active marker the arrow keys, the box size and the grips act on: 0 = the first point, 1 = the second one (only with <see cref="HasSecond"/>).
    /// A marker is ONE thing on the picture: one point, or two points that are tracked together (rotation and scale as well as position).
    /// </summary>
    public int Anchor { get; private set; }

    /// <summary>The point of the active marker that is being edited (the first one, or the second one when that was chosen).</summary>
    public TrackPoint? Current => (Anchor == 1 && _active?.Partner is { } second) ? second : _active;

    /// <summary>The active marker has a second point (a two point marker).</summary>
    public bool HasSecond => _active?.Partner != null;

    /// <summary>The boxes of both points of a marker keep the same size (changing one changes the other).</summary>
    public bool LinkPatch { get; private set; } = true;

    public void SetLinkPatch(bool on)
    {
        if (LinkPatch == on)
            return;
        LinkPatch = on;
        Version++;
        Changed?.Invoke();
    }

    /// <summary>Chooses which point of the active marker is edited (1 is ignored for a marker with one point).</summary>
    public void SetAnchor(int anchor)
    {
        int wanted = anchor == 1 && HasSecond ? 1 : 0;
        if (Anchor == wanted)
            return;
        Anchor = wanted;
        if (Current is { } now)
            _defaultPatch = now.Patch;
        Version++;
        Changed?.Invoke();
    }

    /// <summary>The clip the active point was placed on.</summary>
    public TlClip? Source => _active?.Source;

    public bool HasPick => _active != null;
    public int SourceClipId => _active?.Source.Id ?? -1;

    /// <summary>The clip-local frame the active point was placed on (0 = the first frame of the clip on the timeline).</summary>
    public int PickFrame => Current?.Frame ?? 0;

    /// <summary>Where on the picture (fractions 0..1 from the left / from the top).</summary>
    public float PickU => Current?.U ?? 0.5f;

    public float PickV => Current?.V ?? 0.5f;

    /// <summary>Bumped on every change the viewer's overlay has to redraw for.</summary>
    public int Version { get; private set; }

    /// <summary>How well the active spot can be tracked; null until the probe came back (or when it failed).</summary>
    public TkInitInfo? Spot => _active?.Spot;

    public bool Probing => _active?.Probing ?? false;

    /// <summary>Adds a new tracking position (it becomes the active one). Any number can exist.</summary>
    public TrackPoint? SetPick(TlClip clip, int localFrame, float u, float v)
    {
        if (IsRunning)
            return null;
        var point = new TrackPoint
        {
            Id = _nextPointId++,
            Source = clip,
            Frame = Math.Max(0, localFrame),
            SourceSeconds = TrackSpace.SecondsAt(clip, Math.Max(0, localFrame)),
            U = Math.Clamp(u, 0f, 1f),
            V = Math.Clamp(v, 0f, 1f),
            Patch = _defaultPatch,
        };
        _points.Add(point);
        _active = point;
        _selected.Clear();
        _selected.Add(point);
        Anchor = 0;
        Message = null;
        Version++;
        Changed?.Invoke();
        StartProbe(point);
        return point;
    }

    // ---- the ground marker: five ordinary markers (box, grips, arrow keys: everything a marker has), tinted: the four corners of a wall and a point on the floor ---------------------------

    /// <summary>
    /// The five points of the ground marker, numbered as they are drawn:
    /// 1 <see cref="GroundCentre"/> the corner where the wall meets the floor (the origin); 2 <see cref="GroundX"/> the other end of the wall's bottom edge (along the floor, the +X axis);
    /// 3 <see cref="GroundTop"/> the top of the wall above point 2; 4 <see cref="GroundUp"/> the top of the wall above point 1; 5 <see cref="GroundZ"/> a point on the floor away from the wall
    /// (along its other floor direction). 1, 2, 3, 4 are the four corners of the WALL, a vertical rectangle: its two vertical edges (1-4 and 2-3) are parallel, so they give the exact "up"
    /// without any right angle; point 5 gives the other direction on the floor.
    /// </summary>
    public const int GroundCentre = 1, GroundX = 2, GroundTop = 3, GroundUp = 4, GroundZ = 5;

    /// <summary>How many points a ground marker has.</summary>
    public const int GroundPointCount = 5;

    /// <summary>True: the viewer draws what the 4-point marker found (the square and a 1 m cube standing on it, seen through the camera that was worked out).</summary>
    public bool PreviewTracking { get; private set; } = true;

    public void SetPreviewTracking(bool on)
    {
        if (PreviewTracking == on)
            return;
        PreviewTracking = on;
        Version++;
        Changed?.Invoke();
        RedrawOverlay();
    }

    /// <summary>True when all five points of a ground marker exist.</summary>
    public bool HasGroundMarker => GroundPoint(GroundCentre) != null && GroundPoint(GroundX) != null && GroundPoint(GroundZ) != null && GroundPoint(GroundUp) != null && GroundPoint(GroundTop) != null;

    /// <summary>The point with this role (<see cref="GroundCentre"/> ...), or null.</summary>
    public TrackPoint? GroundPoint(int role)
    {
        foreach (TrackPoint p in _points)
        {
            if (p.GroundRole == role && p.Owner == null)
                return p;
        }
        return null;
    }

    /// <summary>
    /// Puts a ground marker on <paramref name="localFrame"/> of the clip (one that exists is replaced): FIVE ordinary 1-point markers, drawn in the colours white, green, yellow, red and blue
    /// (see <see cref="GroundCentre"/> for what each is): the four corners of a wall, and a point on the floor.
    /// </summary>
    public void AddGroundMarker(TlClip clip, int localFrame)
    {
        if (IsRunning)
            return;
        RemoveGroundMarker();
        (float U, float V)[] spots = [(0.50f, 0.70f), (0.22f, 0.78f), (0.22f, 0.56f), (0.50f, 0.58f), (0.80f, 0.76f)];   // 1 the corner, 2 the wall's other bottom corner, 3 its top, 4 the top above the corner, 5 a floor point
        TrackPoint? centre = null;
        for (int i = 0; i < GroundPointCount; i++)
        {
            TrackPoint? p = SetPick(clip, localFrame, spots[i].U, spots[i].V);
            if (p == null)
                return;
            p.GroundRole = i + 1;
            if (i == 0)
                centre = p;
        }
        SelectPoint(centre);
    }

    public void RemoveGroundMarker()
    {
        if (IsRunning)
            return;
        foreach (TrackPoint p in _points.ToArray())
        {
            if (p.GroundRole > 0 && p.Owner == null)
                RemovePoint(p);
        }
    }

    /// <summary>True: the marker is an INWARD corner (the corner of a room: the space is on the camera's side of it). False: an OUTWARD corner (the corner of something that stands there: the space is behind it).</summary>
    public bool GroundInward { get; private set; } = true;

    public void SetGroundInward(bool inward)
    {
        if (GroundInward == inward)
            return;
        GroundInward = inward;
        Version++;
        Changed?.Invoke();
        RedrawOverlay();
    }

    /// <summary>
    /// The three points around the corner that the solve and the box are built on: the floor point at the other end of the wall's bottom edge (point 2), the floor point away from the wall
    /// (point 5) and the top of the wall above the corner (point 4). They are told apart by their NUMBER (their colour: green, blue, red), not by where they are. Null when the marker is incomplete.
    /// </summary>
    public (TrackPoint FloorA, TrackPoint FloorB, TrackPoint Up)? GroundArms()
    {
        TrackPoint? a = GroundPoint(GroundX), b = GroundPoint(GroundZ), up = GroundPoint(GroundUp);
        if (GroundPoint(GroundCentre) == null || a == null || b == null || up == null)
            return null;
        return (a, b, up);
    }

    /// <summary>
    /// The kind of marker a click on the picture makes: false = a 1-point marker (one point, follows position), true = a 2-point marker (two points, also follows rotation and scale).
    /// It is whichever kind of marker was added last, so the 1-point / 2-point marker buttons of the panel also choose what the next click puts down.
    /// </summary>
    public bool NextMarkerIsTwoPoint { get; private set; }

    /// <summary>
    /// Adds a marker of the chosen kind (it becomes the active one) and remembers the kind for the next click on the picture. A 1-point marker is one point at (u, v);
    /// a 2-point marker is two points that live in the same marker: the first at (u, v), the second beside it. The first point stays the one that is edited.
    /// </summary>
    public TrackPoint? AddMarker(TlClip clip, int localFrame, float u, float v, bool twoPoint)
    {
        if (IsRunning)
            return null;
        TrackPoint? point = SetPick(clip, localFrame, u, v);
        if (point == null)
            return null;
        if (twoPoint)
        {
            SetTwoPoint(true);
            SetAnchor(0);
        }
        NextMarkerIsTwoPoint = twoPoint;
        return point;
    }

    /// <summary>
    /// Markers belong to the VIDEO, not to one clip: when <paramref name="clip"/> shows the same file as the clip a marker was put on, the marker moves to this clip, on the frame that shows
    /// the same moment of the video (-1 when the clip does not show it), together with the part of its result this clip covers. Does nothing while a track runs.
    /// </summary>
    public void BindToClip(TlClip? clip)
    {
        if (clip == null || IsRunning || clip.Type != ClipType.Video)
            return;

        bool changed = false;
        foreach (TrackPoint p in _points)
        {
            if (p.Source.Id == clip.Id || !TrackSpace.SameVideo(p.Source, clip))
                continue;
            p.Source = clip;
            p.Frame = TrackSpace.FrameAt(clip, p.SourceSeconds) ?? -1;
            if (p.Raw != null)
                p.Result = p.ViewFor(clip);
            changed = true;
        }

        changed |= HydrateFromLibrary(clip);

        if (changed)
        {
            Version++;
            Changed?.Invoke();
        }
    }

    private bool HydrateFromLibrary(TlClip clip)
    {
        if (TrackLibrary.Count == 0)
            return false;

        int videoId = (clip.Asset as SparkyEdit.AssetPanel.VideoAsset)?.Id ?? 0;
        bool added = false;

        foreach (TrackAsset asset in TrackLibrary.Items)
        {
            if (asset.IsCamera || asset.FirstGood < 0 || asset.FrameCount == 0 || _hydratedAssetIds.Contains(asset.Id))
                continue;

            bool alreadyPresent = false;
            foreach (TrackPoint existing in _points)
            {
                if (existing.SavedAssetId == asset.Id)
                {
                    alreadyPresent = true;
                    break;
                }
            }
            if (alreadyPresent)
                continue;

            bool matches = asset.SourceClipId == clip.Id;
            if (!matches && videoId > 0 && asset.Footage is { AssetId: > 0, SecondsPerFrame: not 0.0 } ft && ft.AssetId == videoId && clip.Duration > 0)
            {
                double t0 = ft.SecondsOf(0);
                double t1 = ft.SecondsOf(asset.FrameCount - 1);
                double minTrackSec = Math.Min(t0, t1), maxTrackSec = Math.Max(t0, t1);
                double c0 = TrackSpace.SecondsAt(clip, 0);
                double c1 = TrackSpace.SecondsAt(clip, clip.Duration - 1);
                double minClipSec = Math.Min(c0, c1), maxClipSec = Math.Max(c0, c1);
                matches = maxTrackSec >= minClipSec && minTrackSec <= maxClipSec;
            }
            if (!matches)
                continue;

            _hydratedAssetIds.Add(asset.Id);

            int refIdx = asset.FirstGood;
            float sw = Math.Max(1, asset.SourceWidth), sh = Math.Max(1, asset.SourceHeight);
            int patch = Math.Clamp(asset.PatchSize > 0 ? asset.PatchSize : 32, MinPatch, MaxPatch);
            double srcSec = asset.Footage is { SecondsPerFrame: not 0.0 } fInfo
                ? fInfo.SecondsOf(refIdx)
                : TrackSpace.SecondsAt(clip, Math.Clamp(refIdx, 0, Math.Max(0, clip.Duration - 1)));
            int localFrame = TrackSpace.FrameAt(clip, srcSec) ?? -1;

            PointTrack rawA = PointTrackFromAsset(clip.Id, asset, secondPoint: false);
            var p1 = new TrackPoint
            {
                Id = _nextPointId++,
                Source = clip,
                Frame = localFrame,
                SourceSeconds = srcSec,
                U = Math.Clamp((asset.X[refIdx] + 0.5f) / sw, 0f, 1f),
                V = Math.Clamp((asset.Y[refIdx] + 0.5f) / sh, 0f, 1f),
                Patch = patch,
                Raw = rawA,
                PictureWidth = asset.SourceWidth,
                PictureHeight = asset.SourceHeight,
                SavedAssetId = asset.Id,
            };
            p1.Result = p1.ViewFor(clip) ?? rawA;
            p1.SavedResult = p1.Result;

            if (asset.IsPair)
            {
                PointTrack rawB = PointTrackFromAsset(clip.Id, asset, secondPoint: true);
                var p2 = new TrackPoint
                {
                    Id = _nextPointId++,
                    Owner = p1,
                    Source = clip,
                    Frame = localFrame,
                    SourceSeconds = srcSec,
                    U = Math.Clamp((asset.X2![refIdx] + 0.5f) / sw, 0f, 1f),
                    V = Math.Clamp((asset.Y2![refIdx] + 0.5f) / sh, 0f, 1f),
                    Patch = patch,
                    Raw = rawB,
                    PictureWidth = asset.SourceWidth,
                    PictureHeight = asset.SourceHeight,
                };
                p2.Result = p2.ViewFor(clip) ?? rawB;
                p1.Partner = p2;
                p1.SavedPartnerResult = p2.Result;
                _points.Add(p1);
                _points.Add(p2);
            }
            else
            {
                _points.Add(p1);
            }
            added = true;
        }

        return added;
    }

    private static PointTrack PointTrackFromAsset(int clipId, TrackAsset asset, bool secondPoint)
    {
        int n = asset.FrameCount;
        int refIdx = asset.FirstGood;
        float[] xs = secondPoint ? asset.X2! : asset.X;
        float[] ys = secondPoint ? asset.Y2! : asset.Y;
        var pt = new PointTrack(clipId, n, asset.SourceWidth, asset.SourceHeight, refIdx, xs[refIdx], ys[refIdx]);
        Array.Copy(xs, pt.X, n);
        Array.Copy(ys, pt.Y, n);
        Array.Copy(asset.State, pt.State, n);
        if (asset.Footage is { SecondsPerFrame: not 0.0 } footage)
        {
            var secs = new double[n];
            for (int i = 0; i < n; i++)
                secs[i] = footage.SecondsOf(i);
            pt.SourceSeconds = secs;
            pt.SourcePeriod = Math.Abs(footage.SecondsPerFrame);
            pt.ClipLocal = false;
        }
        else
        {
            pt.ClipLocal = true;
        }
        return pt;
    }

    // ---- the selection ----------------------------------------------------------------------------------------------------------------

    // The markers that are selected (the point that stands for a marker). Track follows all of them; the ACTIVE one is the one the panel and the grips show, and it is always among them.
    private readonly HashSet<TrackPoint> _selected = [];

    /// <summary>True: the viewer draws every marker of the picture. False: only the selected ones.</summary>
    public bool ShowAllMarkers { get; private set; } = false;

    public void SetShowAllMarkers(bool on)
    {
        if (ShowAllMarkers == on)
            return;
        ShowAllMarkers = on;
        Version++;
        Changed?.Invoke();
    }

    /// <summary>How many markers are selected.</summary>
    public int SelectedCount => _selected.Count;

    public bool IsSelected(TrackPoint point) => _selected.Contains(point.Owner ?? point);

    /// <summary>The selected markers, in the order they were added.</summary>
    public List<TrackPoint> SelectedMarkers()
    {
        var list = new List<TrackPoint>(_selected.Count);
        foreach (TrackPoint p in _points)
        {
            if (p.Owner == null && _selected.Contains(p))
                list.Add(p);
        }
        return list;
    }

    /// <summary>A marker has been tracked (its point, or its second point, has a result).</summary>
    public static bool IsTracked(TrackPoint marker)
    {
        marker = marker.Owner ?? marker;
        return marker.Result != null || marker.Partner?.Result != null;
    }

    /// <summary>The active marker has never been tracked (or its track was thrown away by moving it): it has no frame of its own, so it can be put down on any frame.</summary>
    public bool ActiveIsUntracked => _active != null && !IsTracked(_active);

    /// <summary>Makes <paramref name="point"/> the active marker (the selection is left to the caller).</summary>
    private void SetActive(TrackPoint point)
    {
        _active = point;
        Anchor = 0;
        _defaultPatch = point.Patch;
        Message = null;
        if (point.Spot == null && !point.Probing)
            StartProbe(point);
    }

    /// <summary>Makes <paramref name="point"/> the one marker that is selected and active.</summary>
    public void SelectPoint(TrackPoint? point)
    {
        if (point?.Owner != null)
            point = point.Owner; // the second point of a marker selects the marker
        if (IsRunning || point == null || !_points.Contains(point))
            return;
        if (ReferenceEquals(point, _active) && _selected.Count == 1)
            return;
        _selected.Clear();
        _selected.Add(point);
        if (!ReferenceEquals(point, _active))
            SetActive(point);
        Version++;
        Changed?.Invoke();
    }

    /// <summary>Shift + click: adds the marker to the selection (it becomes the active one) or, when it is selected, takes it out.</summary>
    public void ToggleSelect(TrackPoint point)
    {
        point = point.Owner ?? point;
        if (IsRunning || !_points.Contains(point))
            return;
        if (_selected.Contains(point))
        {
            if (_selected.Count == 1)
                return; // the last one stays: use Deselect (or click the empty picture) to drop everything
            _selected.Remove(point);
            if (ReferenceEquals(_active, point))
                SetActive(SelectedMarkers()[0]);
        }
        else
        {
            _selected.Add(point);
            SetActive(point);
        }
        Version++;
        Changed?.Invoke();
    }

    /// <summary>
    /// Selects exactly these markers (or, <paramref name="additive"/>, adds them to the selection). The active marker stays when it is still selected, else the first of them becomes it.
    /// An empty list with <paramref name="additive"/> false drops the selection.
    /// </summary>
    public void SelectMarkers(IEnumerable<TrackPoint> markers, bool additive)
    {
        if (IsRunning)
            return;
        var wanted = new List<TrackPoint>();
        foreach (TrackPoint m in markers)
        {
            TrackPoint owner = m.Owner ?? m;
            if (_points.Contains(owner) && !wanted.Contains(owner))
                wanted.Add(owner);
        }

        if (!additive)
            _selected.Clear();
        foreach (TrackPoint m in wanted)
            _selected.Add(m);

        if (_selected.Count == 0)
        {
            _active = null;
            Anchor = 0;
            Message = null;
        }
        else if (_active == null || !_selected.Contains(_active))
        {
            SetActive(SelectedMarkers()[0]);
        }
        Version++;
        Changed?.Invoke();
    }

    /// <summary>Selects every marker of the picture the active marker is on (or of the first marker's clip when none is active).</summary>
    public void SelectAllMarkers()
    {
        int clipId = _active?.Source.Id ?? (_points.Count > 0 ? _points[0].Source.Id : -1);
        var all = new List<TrackPoint>();
        foreach (TrackPoint p in _points)
        {
            if (p.Owner == null && p.Source.Id == clipId)
                all.Add(p);
        }
        SelectMarkers(all, additive: false);
    }

    /// <summary>No marker is active or selected (the selected clip has none); the markers themselves stay.</summary>
    public void Deselect()
    {
        if (IsRunning || (_active == null && _selected.Count == 0))
            return;
        _active = null;
        _selected.Clear();
        Anchor = 0;
        Message = null;
        Version++;
        Changed?.Invoke();
    }

    /// <summary>
    /// A marker that was never tracked has no frame of its own: when it is picked up on another frame, that frame becomes the one it sits on (and Track starts from).
    /// Does nothing for a marker that was tracked: moving that one throws its track away, it keeps its frame until then.
    /// </summary>
    public void RebaseActiveToFrame(int localFrame)
    {
        if (_active != null)
            RebaseActiveToFrame(_active.Source, localFrame);
    }

    public bool ActiveNeedsRetrack => _active is { NeedsRetrack: true };

    public bool HasExistingSavedAsset => _active is { SavedAssetId: > 0 } p && TrackLibrary.Find(p.SavedAssetId) != null;

    private static int NearestTimeIndex(double[] times, double target)
    {
        int lo = 0, hi = times.Length - 1;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (times[mid] < target)
                lo = mid + 1;
            else
                hi = mid;
        }
        if (lo > 0 && Math.Abs(times[lo - 1] - target) < Math.Abs(times[lo] - target))
            return lo - 1;
        return lo;
    }

    private static void StampPointIntoRaw(TrackPoint p)
    {
        if (p.Raw is not { FrameCount: > 0 } raw || p.Frame < 0)
            return;

        int idx = -1;
        if (!raw.ClipLocal && raw.SourceSeconds is { Length: > 0 } secs)
        {
            double step = secs.Length > 1 ? Math.Abs(secs[1] - secs[0]) : Math.Max(raw.SourcePeriod, 1.0 / 30.0);
            double tolerance = Math.Max(0.6 * step, 0.002);
            int j = NearestTimeIndex(secs, p.SourceSeconds);
            if (Math.Abs(secs[j] - p.SourceSeconds) <= tolerance)
                idx = j;
        }
        else if (raw.ClipLocal && p.Frame < raw.FrameCount)
        {
            idx = p.Frame;
        }

        if (idx >= 0)
        {
            raw.X[idx] = p.U * raw.SourceWidth - 0.5f;
            raw.Y[idx] = p.V * raw.SourceHeight - 0.5f;
            raw.State[idx] = SampleState.Good;
            p.ClearViewCache();
            p.Result = p.ViewFor(p.Source) ?? raw;
        }
    }

    public void RebaseActiveToFrame(TlClip clip, int localFrame)
    {
        if (IsRunning || _active is not { } marker)
            return;
        int frame = Math.Max(0, localFrame);
        if (marker.Source.Id == clip.Id && marker.Frame == frame)
            return;

        bool wasTracked = IsTracked(marker);
        foreach (TrackPoint p in MarkerPoints())
        {
            if (wasTracked)
            {
                PointTrack? view = p.Source.Id == clip.Id ? p.Result : p.ViewFor(clip);
                if (view is { FrameCount: > 0 })
                {
                    int f = Math.Clamp(frame, 0, view.FrameCount - 1);
                    if (view.State[f] == SampleState.None)
                    {
                        int best = -1;
                        for (int d = 1; d < view.FrameCount && best < 0; d++)
                        {
                            if (f - d >= 0 && view.State[f - d] != SampleState.None)
                                best = f - d;
                            else if (f + d < view.FrameCount && view.State[f + d] != SampleState.None)
                                best = f + d;
                        }
                        if (best >= 0)
                            f = best;
                    }
                    if (view.State[f] != SampleState.None)
                    {
                        p.U = Math.Clamp((view.X[f] + 0.5f) / Math.Max(1, view.SourceWidth), 0f, 1f);
                        p.V = Math.Clamp((view.Y[f] + 0.5f) / Math.Max(1, view.SourceHeight), 0f, 1f);
                    }
                }
            }
            p.Source = clip;
            p.Frame = frame;
            p.SourceSeconds = TrackSpace.SecondsAt(clip, frame);
            p.Spot = null;
            if (p.Raw != null)
                p.Result = p.ViewFor(clip) ?? p.Raw;
        }
        Version++;
        Changed?.Invoke();
    }

    // ---- copy / paste -----------------------------------------------------------------------------------------------------------------

    /// <summary>The shape of a copied marker: its points and boxes (never its track).</summary>
    private sealed record MarkerClip(bool TwoPoint, float U1, float V1, float U2, float V2, int Patch1, int Patch2);

    private List<MarkerClip> _clipboard = [];

    public int ClipboardCount => _clipboard.Count;

    /// <summary>Copies the selected markers (where they are and how big their boxes are). Returns how many.</summary>
    public int CopySelected()
    {
        var copied = new List<MarkerClip>();
        foreach (TrackPoint m in SelectedMarkers())
            copied.Add(new MarkerClip(m.Partner != null, m.U, m.V, m.Partner?.U ?? 0f, m.Partner?.V ?? 0f, m.Patch, m.Partner?.Patch ?? m.Patch));
        if (copied.Count > 0)
            _clipboard = copied;
        return copied.Count;
    }

    /// <summary>
    /// Puts the copied markers on <paramref name="clip"/>, on the frame <paramref name="localFrame"/>, in the places they were copied from, and selects them.
    /// When a pasted marker would land exactly on one that is there, they all move a little to the side, so a paste is always visible. Returns how many were made.
    /// </summary>
    public int PasteMarkers(TlClip clip, int localFrame)
    {
        if (IsRunning || _clipboard.Count == 0)
            return 0;

        // the first offset that keeps everything inside the picture and off the markers that are already there
        float dx = 0f;
        for (int k = 0; k <= 20; k++)
        {
            float candidate = ((k + 1) / 2) * 0.03f * (k % 2 == 1 ? 1f : -1f);
            if (PasteFits(clip, candidate))
            {
                dx = candidate;
                break;
            }
        }

        var made = new List<TrackPoint>();
        foreach (MarkerClip c in _clipboard)
        {
            TrackPoint? marker = AddMarker(clip, localFrame, Math.Clamp(c.U1 + dx, 0f, 1f), Math.Clamp(c.V1 + dx, 0f, 1f), c.TwoPoint);
            if (marker == null)
                continue;
            if (c.TwoPoint)
                MoveAnchors(Math.Clamp(c.U1 + dx, 0f, 1f), Math.Clamp(c.V1 + dx, 0f, 1f), Math.Clamp(c.U2 + dx, 0f, 1f), Math.Clamp(c.V2 + dx, 0f, 1f), commit: false);
            SetPatchSizes(c.Patch1, c.Patch2, commit: false);
            made.Add(marker);
        }

        foreach (TrackPoint m in made)
        {
            StartProbe(m);
            if (m.Partner != null)
                StartProbe(m.Partner);
        }
        SelectMarkers(made, additive: false);
        return made.Count;
    }

    /// <summary>Would the clipboard, moved by (<paramref name="d"/>, <paramref name="d"/>), stay inside the picture and clear of the markers of the clip?</summary>
    private bool PasteFits(TlClip clip, float d)
    {
        foreach (MarkerClip c in _clipboard)
        {
            if (!Inside(c.U1 + d, c.V1 + d) || (c.TwoPoint && !Inside(c.U2 + d, c.V2 + d)))
                return false;
        }
        foreach (TrackPoint p in _points)
        {
            if (p.Source.Id != clip.Id)
                continue;
            foreach (MarkerClip c in _clipboard)
            {
                if (Near(p, c.U1 + d, c.V1 + d) || (c.TwoPoint && Near(p, c.U2 + d, c.V2 + d)))
                    return false;
            }
        }
        return true;

        static bool Inside(float u, float v) => u >= 0f && u <= 1f && v >= 0f && v <= 1f;
        static bool Near(TrackPoint p, float u, float v) => Math.Abs(p.U - u) < 0.004f && Math.Abs(p.V - v) < 0.004f;
    }

    /// <summary>Removes every selected marker. Returns how many.</summary>
    public int RemoveSelected()
    {
        if (IsRunning)
            return 0;
        List<TrackPoint> doomed = SelectedMarkers();
        foreach (TrackPoint m in doomed)
            RemovePoint(m);
        return doomed.Count;
    }

    /// <summary>Removes a marker (both of its points; all five points of a ground marker). The second point of a marker stands for its marker.</summary>
    public void RemovePoint(TrackPoint point)
    {
        if (IsRunning)
            return;
        if (point.GroundRole > 0 && point.Owner == null)
        {
            foreach (TrackPoint other in _points.ToArray())
            {
                if (other.GroundRole > 0 && other.Owner == null && !ReferenceEquals(other, point))
                    RemoveOne(other);
            }
        }
        RemoveOne(point);
    }

    private void RemoveOne(TrackPoint point)
    {
        if (point.Owner != null)
            point = point.Owner;
        if (!_points.Contains(point))
            return;
        if (point.Partner is { } second)
        {
            second.ProbeToken++;
            _points.Remove(second);
        }
        int index = _points.IndexOf(point);
        _points.RemoveAt(index);
        point.ProbeToken++;
        ClearPartnerRefs(point);
        _selected.Remove(point);
        if (ReferenceEquals(_active, point))
        {
            _active = null;
            Anchor = 0;
            // another marker of the selection takes over, else the next one, else the one before
            if (_selected.Count > 0)
                _active = SelectedMarkers()[0];
            for (int i = index; i < _points.Count && _active == null; i++)
            {
                if (_points[i].Owner == null)
                    _active = _points[i];
            }
            for (int i = Math.Min(index, _points.Count) - 1; i >= 0 && _active == null; i--)
            {
                if (_points[i].Owner == null)
                    _active = _points[i];
            }
            if (_active != null)
                _selected.Add(_active);
        }
        Message = null;
        Version++;
        Changed?.Invoke();
    }

    // ---- the second point of a marker --------------------------------------------------------------------------------------------------

    /// <summary>
    /// The second point of the active marker (null = the marker is one point). The two points are tracked together, so the result also knows how the picture turned and grew
    /// and a clip can follow rotation and scale as well as position. It belongs to its marker: it has no entry of its own in the panel.
    /// </summary>
    public TrackPoint? Partner => _active?.Partner;

    /// <summary>The finished track of the second point; null until it was tracked.</summary>
    public PointTrack? PartnerResult => _active?.Partner?.Result;

    /// <summary>
    /// Gives the active marker a second point (or takes it away again). The new point appears next to the first one, on the same frame and with the same box,
    /// and becomes the one that is edited.
    /// </summary>
    public void SetTwoPoint(bool on)
    {
        if (IsRunning || _active is not { } first || on == (first.Partner != null))
            return;

        if (on)
        {
            float u = first.U + 0.2f <= 0.95f ? first.U + 0.2f : first.U - 0.2f;
            var second = new TrackPoint
            {
                Id = _nextPointId++,
                Source = first.Source,
                Frame = first.Frame,
                SourceSeconds = first.SourceSeconds,
                U = Math.Clamp(u, 0f, 1f),
                V = first.V,
                Patch = first.Patch,
                PictureWidth = first.PictureWidth,
                PictureHeight = first.PictureHeight,
                Owner = first,
            };
            _points.Add(second);
            first.Partner = second;
            Anchor = 1;
            Message = null;
            Version++;
            Changed?.Invoke();
            StartProbe(second);
        }
        else
        {
            TrackPoint second = first.Partner!;
            second.ProbeToken++;
            _points.Remove(second);
            second.Owner = null;
            first.Partner = null;
            Anchor = 0;
            Message = null;
            Version++;
            Changed?.Invoke();
        }
    }

    /// <summary>Length (picture pixels) and angle (degrees, clockwise positive like Rotation Z) of the line from the first to the second point of the active marker.</summary>
    public (double Length, double Angle)? MarkerLine
    {
        get
        {
            if (_active is not { Partner: { } second } first)
                return null;
            (int w, int h) = SourceSize;
            if (w <= 0 || h <= 0)
                return null;
            double dx = (second.U - first.U) * w, dy = (second.V - first.V) * h;
            return (Math.Sqrt(dx * dx + dy * dy), Math.Atan2(dy, dx) * 180.0 / Math.PI);
        }
    }

    private void ClearPartnerRefs(TrackPoint gone)
    {
        foreach (TrackPoint p in _points)
        {
            if (ReferenceEquals(p.Partner, gone))
                p.Partner = null;
        }
        gone.Partner = null;
        gone.Owner = null;
    }

    /// <summary>Removes the active point.</summary>
    public void ClearPick()
    {
        if (_active != null)
            RemovePoint(_active);
    }

    // ---- exact editing of the pick (panel fields, viewer handles, arrow keys) ------------------------------------------------------

    /// <summary>Size of the real picture of the picked clip in pixels (what the tracker reads); 0 when there is no pick.</summary>
    public (int Width, int Height) SourceSize
    {
        get
        {
            if (Result is { } track)
                return (track.SourceWidth, track.SourceHeight);
            if (_active == null)
                return (0, 0);
            if (_active is { PictureWidth: > 0 } active)
                return (active.PictureWidth, active.PictureHeight);
            if (Source?.Asset is SparkyEdit.AssetPanel.VideoAsset { Metadata: { } m } && m.Width > 0 && m.Height > 0)
                return m.Rotation is SparkyEdit.AssetPanel.VideoRotation.Rotate90 or SparkyEdit.AssetPanel.VideoRotation.Rotate270 ? (m.Height, m.Width) : (m.Width, m.Height);
            return (0, 0);
        }
    }

    /// <summary>The picked point in picture pixels: the middle of the top left pixel is (0, 0), like the tracker counts. 0 when the size is not known.</summary>
    public double PickX => SourceSize.Width > 0 ? PickU * SourceSize.Width - 0.5 : 0.0;

    public double PickY => SourceSize.Height > 0 ? PickV * SourceSize.Height - 0.5 : 0.0;

    /// <summary>
    /// Moves the picked point (same clip, same frame) to <paramref name="u"/>, <paramref name="v"/> (fractions of the picture). The old track belongs to the old point and is dropped.
    /// <paramref name="commit"/> false while a mouse drag is going on: only the overlay follows, the spot is checked once on the release (<see cref="CommitPick"/>).
    /// </summary>
    public void MovePick(float u, float v, bool commit = true)
    {
        if (IsRunning || Current is not { } point)
            return;
        u = Math.Clamp(u, 0f, 1f);
        v = Math.Clamp(v, 0f, 1f);
        if (u == point.U && v == point.V)
            return;
        point.U = u;
        point.V = v;
        Moved(point, commit);
    }

    /// <summary>A point of the active marker was moved: stamp it into the track without wiping other clips, and mark it ready for retracking.</summary>
    private void Moved(TrackPoint point, bool commit)
    {
        TrackPoint owner = point.Owner ?? point;
        if (owner.Raw != null)
        {
            owner.NeedsRetrack = true;
            if (commit)
                StampPointIntoRaw(point);
            Message = null;
        }
        point.Spot = null;
        Version++;
        Changed?.Invoke();
        if (commit)
            CommitPick();
        else
        {
            point.Probing = false;
            point.ProbeToken++;
        }
    }

    /// <summary>Puts both points of the active two point marker on new spots at once (fractions of the picture). Ignored for a marker of one point.</summary>
    public void MoveAnchors(float u1, float v1, float u2, float v2, bool commit = true)
    {
        if (IsRunning || _active is not { Partner: { } second } first)
            return;
        u1 = Math.Clamp(u1, 0f, 1f);
        v1 = Math.Clamp(v1, 0f, 1f);
        u2 = Math.Clamp(u2, 0f, 1f);
        v2 = Math.Clamp(v2, 0f, 1f);
        if (u1 == first.U && v1 == first.V && u2 == second.U && v2 == second.V)
            return;
        first.U = u1;
        first.V = v1;
        second.U = u2;
        second.V = v2;
        if (first.Raw != null || second.Raw != null)
        {
            first.NeedsRetrack = true;
            if (commit)
            {
                StampPointIntoRaw(first);
                StampPointIntoRaw(second);
            }
        }
        first.Spot = null;
        second.Spot = null;
        Message = null;
        Version++;
        Changed?.Invoke();
        if (commit)
            CommitPick();
        else
        {
            foreach (TrackPoint p in MarkerPoints())
            {
                p.Probing = false;
                p.ProbeToken++;
            }
        }
    }

    /// <summary>
    /// Moves the whole marker so that the middle of its points is at (<paramref name="centerU"/>, <paramref name="centerV"/>): the points keep their distance and angle.
    /// The marker stops at the edge of the picture. For a marker of one point this is <see cref="MovePick"/>.
    /// </summary>
    public void MoveMarker(float centerU, float centerV, bool commit = true)
    {
        if (IsRunning || _active is not { } first)
            return;
        if (first.Partner is not { } second)
        {
            MovePick(centerU, centerV, commit);
            return;
        }
        float du = centerU - (first.U + second.U) / 2f;
        float dv = centerV - (first.V + second.V) / 2f;
        du = Math.Clamp(du, -Math.Min(first.U, second.U), 1f - Math.Max(first.U, second.U));
        dv = Math.Clamp(dv, -Math.Min(first.V, second.V), 1f - Math.Max(first.V, second.V));
        MoveAnchors(first.U + du, first.V + dv, second.U + du, second.V + dv, commit);
    }

    private IEnumerable<TrackPoint> MarkerPoints()
    {
        if (_active == null)
            yield break;
        yield return _active;
        if (_active.Partner != null)
            yield return _active.Partner;
    }

    /// <summary>Puts the point on picture pixel (<paramref name="x"/>, <paramref name="y"/>); fractions of a pixel are fine.</summary>
    public void SetPickPixels(double x, double y, bool commit = true)
    {
        (int w, int h) = SourceSize;
        if (w <= 0 || h <= 0)
            return;
        x = Math.Clamp(x, 0.0, w - 1.0);
        y = Math.Clamp(y, 0.0, h - 1.0);
        MovePick((float)((x + 0.5) / w), (float)((y + 0.5) / h), commit);
    }

    /// <summary>Moves the point by whole picture pixels (arrow keys, the + / - buttons).</summary>
    public void NudgePick(double dxPixels, double dyPixels)
    {
        if (Source == null)
            return;
        SetPickPixels(PickX + dxPixels, PickY + dyPixels);
    }

    /// <summary>A drag ended: check the spot now (once).</summary>
    public void CommitPick()
    {
        if (Source == null || IsRunning || Current is not { } now)
            return;
        if (_active is { NeedsRetrack: true } owner)
        {
            StampPointIntoRaw(owner);
            if (owner.Partner is { } partner)
                StampPointIntoRaw(partner);
        }
        StartProbe(now);
        foreach (TrackPoint p in MarkerPoints())
        {
            if (!ReferenceEquals(p, now) && p.Spot == null)
                StartProbe(p);
        }
        Changed?.Invoke();
    }

    private void StartProbe(TrackPoint point)
    {
        PointTrackRequest req;
        try
        {
            req = BuildRequest(point, forTrack: false);
        }
        catch (Exception)
        {
            return; // not a video clip: the Track button explains it
        }

        int token = ++point.ProbeToken;
        point.Probing = true;
        Task.Run(() =>
        {
            (int Width, int Height)? size = PointTrackJob.ReadSize(req.Path);
            TkInitInfo? info = null;
            try
            {
                info = PointTrackJob.Probe(req);
            }
            catch (Exception)
            {
                // the probe is only a hint
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (token != point.ProbeToken)
                    return;
                if (size is { } real)
                {
                    point.PictureWidth = real.Width;
                    point.PictureHeight = real.Height;
                }
                point.Probing = false;
                point.Spot = info;
                Changed?.Invoke();
            });
        });
    }

    // ---- options --------------------------------------------------------------------------------------------------------------------

    public const int MinPatch = 8;
    public const int MaxPatch = 64;

    /// <summary>Side of the patch in pixels (a multiple of 4, 16..64: what the tracker can hold) of the point that is being edited.</summary>
    public int PatchSize => Current?.Patch ?? _defaultPatch;

    /// <summary>The nearest size the tracker accepts (a multiple of 4, 16..64).</summary>
    public static int SnapPatch(double size) => Math.Clamp((int)Math.Round(size / 4.0) * 4, MinPatch, MaxPatch);

    /// <summary>
    /// Sets the patch size (snapped to what the tracker accepts) of the point that is being edited, and of the other point of its marker while the boxes are linked.
    /// A finished track stays: it is only replaced when Track runs again.
    /// <paramref name="commit"/> false while a mouse drag is going on (the spot is checked once on the release, see <see cref="CommitPick"/>).
    /// </summary>
    public void SetPatchSize(double size, bool commit = true)
    {
        if (IsRunning)
            return;
        int snapped = SnapPatch(size);
        List<TrackPoint> targets = [];
        if (LinkPatch)
            targets.AddRange(MarkerPoints());
        else if (Current != null)
            targets.Add(Current);

        if (targets.Count == 0)
        {
            if (snapped == _defaultPatch)
                return;
            _defaultPatch = snapped;
            Version++;
            Changed?.Invoke();
            return;
        }

        bool changed = false;
        foreach (TrackPoint p in targets)
        {
            if (p.Patch == snapped)
                continue;
            p.Patch = snapped;
            p.Spot = null;
            changed = true;
        }
        if (!changed)
            return;
        _defaultPatch = snapped;
        Version++;
        Changed?.Invoke();
        if (commit && HasPick)
            CommitPick();
    }

    /// <summary>Sets the boxes of the two points of the active marker one by one (a drag that is cancelled puts them back). The second size is ignored for a marker of one point.</summary>
    public void SetPatchSizes(int first, int second, bool commit = true)
    {
        if (IsRunning || _active is not { } a)
            return;
        bool changed = false;
        int one = SnapPatch(first);
        if (a.Patch != one)
        {
            a.Patch = one;
            a.Spot = null;
            changed = true;
        }
        if (a.Partner is { } b && b.Patch != SnapPatch(second))
        {
            b.Patch = SnapPatch(second);
            b.Spot = null;
            changed = true;
        }
        if (!changed)
            return;
        Version++;
        Changed?.Invoke();
        if (commit)
            CommitPick();
    }

    /// <summary>Which frames Track follows the marker through.</summary>
    public TrackRange Range { get; set; } = TrackRange.FullClip;

    /// <summary>For <see cref="TrackRange.Around"/>: how many seconds before and after the marker's frame are tracked.</summary>
    public double BeforeSeconds { get; set; } = 5.0;

    public double AfterSeconds { get; set; } = 5.0;

    /// <summary>
    /// The options of one analysis. How far the point may move between two frames is not a setting: it is worked out from the footage, see <see cref="InferSearchRadius"/>.
    /// (While a point is lost the native tracker also searches wider by itself, up to twice as far, so a fast moment does not need a bigger default.)
    /// </summary>
    private TkOptions BuildOptions(int patch, TlClip clip, Timeline timeline, bool wholeVideo)
    {
        TkOptions o = NativeTracker.DefaultOptions();
        o.PatchSize = Math.Clamp(patch / 4 * 4, MinPatch, MaxPatch);
        o.SearchRadius = Math.Clamp((int)Math.Round(InferSearchRadius(clip, timeline, wholeVideo) * TuneSearch), 8, 256); // the worked out radius, scaled by the "Search range" slider
        o.MinConfidence = TuneMatch;
        o.FollowConfidence = TuneFollow;
        o.AnchorConfidence = TuneAnchor;
        o.MaxLostFrames = TuneMaxLost;
        return o;
    }

    // ---- tracking behaviour (the sliders of the panel; they apply to the NEXT track, a finished one is left alone) --------------------------

    public const float DefaultMatch = 0.75f, DefaultFollow = 0.82f, DefaultAnchor = 0.78f, DefaultSearch = 1f;
    public const int DefaultMaxLost = 60;

    /// <summary>How well the patch must match for the point to count as found (below it: lost).</summary>
    public float TuneMatch { get; private set; } = DefaultMatch;

    /// <summary>How good a match must be for the recent look of the point to be relearned (lower follows a turning object further).</summary>
    public float TuneFollow { get; private set; } = DefaultFollow;

    /// <summary>How well the very first look of the point must match to pull the track back onto it (the drift guard).</summary>
    public float TuneAnchor { get; private set; } = DefaultAnchor;

    /// <summary>Scale of the search range that is worked out from the footage.</summary>
    public float TuneSearch { get; private set; } = DefaultSearch;

    /// <summary>Lost frames in a row after which the track ends.</summary>
    public int TuneMaxLost { get; private set; } = DefaultMaxLost;

    public void SetTuneMatch(double v) => TuneMatch = (float)Math.Clamp(v, 0.5, 0.95);
    public void SetTuneFollow(double v) => TuneFollow = (float)Math.Clamp(v, 0.5, 0.99);
    public void SetTuneAnchor(double v) => TuneAnchor = (float)Math.Clamp(v, 0.5, 0.99);
    public void SetTuneSearch(double v) => TuneSearch = (float)Math.Clamp(v, 0.25, 4.0);
    public void SetTuneMaxLost(double v) => TuneMaxLost = Math.Clamp((int)Math.Round(v), 1, 1000);

    public void ResetTuning()
    {
        TuneMatch = DefaultMatch;
        TuneFollow = DefaultFollow;
        TuneAnchor = DefaultAnchor;
        TuneSearch = DefaultSearch;
        TuneMaxLost = DefaultMaxLost;
    }

    /// <summary>
    /// How far (in pixels of the ORIGINAL picture) the tracked thing may move between two analysed frames. 96 px is the reference: a 1080p picture sampled 30 times a second.
    /// It grows with the size of the picture (the same movement is more pixels in 4K) and with the time between two samples (a slow frame rate, or a clip sped up, jumps further
    /// between frames; a 60 fps video barely moves). A whole-video track samples every frame of the file; a clip samples the timeline's frames, stepped by the clip's speed.
    /// </summary>
    private static int InferSearchRadius(TlClip clip, Timeline timeline, bool wholeVideo)
    {
        const double ReferenceRadius = 96.0;
        const double ReferencePixels = 1920.0 * 1080.0;
        const double ReferenceFps = 30.0;

        double pixels = ReferencePixels;
        double videoFps = 0.0;
        if (clip.Asset is SparkyEdit.AssetPanel.VideoAsset { Metadata: { } m })
        {
            if (m.Width > 0 && m.Height > 0)
                pixels = (double)m.Width * m.Height;
            videoFps = m.FrameRate;
        }

        double timelineFps = timeline.FrameRate.ToFps();
        if (timelineFps <= 0.0)
            timelineFps = ReferenceFps;

        // seconds of VIDEO between two analysed frames
        double step = wholeVideo
            ? 1.0 / (videoFps > 0.0 ? videoFps : timelineFps)
            : Math.Abs(clip.Speed > 0.0 ? clip.Speed : 1.0) / timelineFps;

        double size = Math.Sqrt(pixels / ReferencePixels);          // 1 at 1080p, 2 at 4K, the same for a portrait picture
        double time = Math.Clamp(step * ReferenceFps, 0.5, 3.0);    // 1 at 30 fps, 0.5 at 60 fps, 1.25 at 24 fps
        return (int)Math.Clamp(Math.Round(ReferenceRadius * size * time), 32.0, 256.0);
    }

    // ---- the run --------------------------------------------------------------------------------------------------------------------

    public bool IsRunning { get; private set; }
    public double Progress { get; private set; }

    /// <summary>The last result (a finished or cancelled run, or an error); null when there is nothing to say.</summary>
    public string? Message { get; private set; }

    public PointTrack? Result => _active?.Result;

    private CancellationTokenSource? _cts;

    /// <summary>The request for <paramref name="point"/>. <paramref name="forTrack"/> false: only the moment of the marker (the spot probe), whatever the range is.</summary>
    private PointTrackRequest BuildRequest(TrackPoint point, bool forTrack)
        => BuildRequest(point, forTrack, null, out _, out _);

    private PointTrackRequest BuildRequest(TrackPoint point, bool forTrack, IReadOnlyList<TlClip>? spanClips, out int overwriteFirst, out int overwriteLast, bool forwardOnly = false)
    {
        overwriteFirst = -1;
        overwriteLast = -1;
        TlClip clip = point.Source;
        if (clip.Track?.Timeline is not Timeline timeline)
            throw new InvalidOperationException("The clip is not on a timeline any more.");
        double fps = timeline.FrameRate.ToFps();
        if (fps <= 0.0)
            fps = 30.0;
        bool wholeVideo = point.Frame < 0 || (forTrack && Range == TrackRange.FullVideo);

        // Multiple selected clips from the same video (or retracking an existing source-time track) with Full clip: stay in source-time so retracking merges cleanly
        if (forTrack && Range == TrackRange.FullClip && (spanClips is { Count: > 1 } || point.Raw is { ClipLocal: false }) && clip.Asset != null)
        {
            IReadOnlyList<TlClip> effectiveSpan = spanClips is { Count: > 0 } ? spanClips : [clip];
            double minSec = double.PositiveInfinity, maxSec = double.NegativeInfinity;
            int assetId = clip.Asset.Id;
            foreach (TlClip c in effectiveSpan)
            {
                if (c.Type != ClipType.Video || c.Duration <= 0 || c.Asset == null)
                    continue;
                if (!ReferenceEquals(c.Asset, clip.Asset) && !(assetId > 0 && c.Asset.Id == assetId))
                    continue;
                double s0 = TrackSpace.SecondsAt(c, 0);
                double s1 = TrackSpace.SecondsAt(c, c.Duration - 1);
                minSec = Math.Min(minSec, Math.Min(s0, s1));
                maxSec = Math.Max(maxSec, Math.Max(s0, s1));
            }
            if (double.IsFinite(minSec) && double.IsFinite(maxSec) && minSec <= maxSec)
            {
                TkOptions spanOptions = BuildOptions(point.Patch, clip, timeline, wholeVideo: true);
                PointTrackRequest spanReq = PointTrackRequest.FromVideo(clip, point.SourceSeconds, point.U, point.V, spanOptions);
                double videoFps = spanReq.SourceSeconds.Length > 1 ? 1.0 / Math.Max(1e-6, spanReq.SourceSeconds[1] - spanReq.SourceSeconds[0]) : fps;
                int spanFirst = Math.Clamp((int)Math.Floor(minSec * videoFps), 0, spanReq.SourceSeconds.Length - 1);
                int spanLast = Math.Clamp((int)Math.Ceiling(maxSec * videoFps), 0, spanReq.SourceSeconds.Length - 1);
                if (forwardOnly)
                {
                    spanFirst = spanReq.StartFrame;
                    spanLast = Math.Max(spanLast, spanReq.StartFrame);
                    overwriteFirst = spanFirst;
                    overwriteLast = spanLast;
                }
                else
                {
                    overwriteFirst = spanFirst;
                    overwriteLast = spanLast;
                    spanFirst = Math.Min(spanFirst, spanReq.StartFrame);
                    spanLast = Math.Max(spanLast, spanReq.StartFrame);
                }
                return spanReq.WithRange(spanFirst, spanLast).AsNormalized();
            }
        }

        TkOptions options = BuildOptions(point.Patch, clip, timeline, wholeVideo);

        // the marker is on a moment of the video this clip does not show: only a track of the whole video can start there
        if (point.Frame < 0)
        {
            if (forTrack && Range != TrackRange.FullVideo)
                throw new InvalidOperationException("This marker sits on a moment of the video that this clip does not show. Choose Full video, or add the marker on a frame of this clip.");
            PointTrackRequest vidReq = PointTrackRequest.FromVideo(clip, point.SourceSeconds, point.U, point.V, options);
            if (forwardOnly)
            {
                overwriteFirst = vidReq.StartFrame;
                overwriteLast = vidReq.SourceSeconds.Length - 1;
                return vidReq.WithRange(overwriteFirst, overwriteLast).AsNormalized();
            }
            return vidReq.AsNormalized();
        }

        if (!forTrack)
            return PointTrackRequest.From(clip, point.Frame / fps, point.U, point.V, true, true, options).AsNormalized();

        if (Range == TrackRange.FullVideo)
        {
            PointTrackRequest vidReq = PointTrackRequest.FromVideo(clip, point.SourceSeconds, point.U, point.V, options);
            if (forwardOnly)
            {
                overwriteFirst = vidReq.StartFrame;
                overwriteLast = vidReq.SourceSeconds.Length - 1;
                return vidReq.WithRange(overwriteFirst, overwriteLast).AsNormalized();
            }
            return vidReq.AsNormalized();
        }

        PointTrackRequest request = PointTrackRequest.From(clip, point.Frame / fps, point.U, point.V, true, !forwardOnly, options);
        int count = Math.Max(1, clip.Duration);
        int first = 0, last = count - 1;
        switch (Range)
        {
            case TrackRange.WorkArea:
                if (timeline.WorkAreaIn is not { } workIn || timeline.WorkAreaOut is not { } workOut || workOut <= workIn)
                    throw new InvalidOperationException("Set In and Out points on the timeline first.");
                first = Math.Max(0, workIn - clip.Start);
                last = Math.Min(count - 1, workOut - 1 - clip.Start);
                if (last < first)
                    throw new InvalidOperationException("The In / Out range does not cover this clip.");
                break;
            case TrackRange.Around:
                first = Math.Max(0, point.Frame - (int)Math.Round(Math.Max(0.0, BeforeSeconds) * fps));
                last = Math.Min(count - 1, point.Frame + (int)Math.Round(Math.Max(0.0, AfterSeconds) * fps));
                break;
        }
        if (forwardOnly)
        {
            first = Math.Clamp(request.StartFrame, 0, count - 1);
            last = Math.Max(last, first);
            overwriteFirst = first;
            overwriteLast = last;
        }
        return request.WithRange(first, last).AsNormalized();
    }

    /// <summary>
    /// Tracks every selected marker of the active marker's picture, one after the other (the progress bar covers all of them). A 2-point marker (see <see cref="SetTwoPoint"/>)
    /// tracks its second point right after its first. When <paramref name="spanClips"/> holds several clips of the same video, the Full clip range spans all of them in source time.
    /// </summary>
    public void Start(IReadOnlyList<TlClip>? spanClips = null, bool forwardOnly = false)
    {
        if (IsRunning || _active == null)
            return;

        int clipId = _active.Source.Id;
        var runs = new List<TrackPoint>();
        foreach (TrackPoint marker in _points)
        {
            if (marker.Owner != null || !_selected.Contains(marker) || marker.Source.Id != clipId)
                continue;
            runs.Add(marker);
            if (marker.Partner is { } second && _points.Contains(second) && second.Source.Id == clipId)
                runs.Add(second);
        }
        if (runs.Count == 0)
            return;

        Message = null;
        RunQueue(runs, 0, spanClips, forwardOnly);
    }

    private void RunQueue(List<TrackPoint> runs, int index, IReadOnlyList<TlClip>? spanClips, bool forwardOnly = false)
    {
        double span = 1.0 / runs.Count;
        RunPoint(runs[index], index * span, span, index + 1 < runs.Count ? () => RunQueue(runs, index + 1, spanClips, forwardOnly) : null, spanClips, forwardOnly);
    }

    /// <summary>
    /// One analysis. <paramref name="progressFrom"/> / <paramref name="progressSpan"/>: the part of the progress bar this run fills (a pair fills it in two halves).
    /// <paramref name="then"/> runs on the UI thread right after a run that FINISHED (not after a cancel or an error), still inside the same "running" state.
    /// </summary>
    internal static PointTrack MergeTracks(PointTrack previousRaw, PointTrack fresh, int overwriteFirst, int overwriteLast)
    {
        if (!fresh.ClipLocal && fresh.SourceSeconds is { Length: > 0 } newSecs && previousRaw.SourceSeconds is { Length: > 0 } oldSecs)
        {
            if (previousRaw.ClipLocal)
            {
                double oldStep = oldSecs.Length > 1 ? Math.Abs(oldSecs[1] - oldSecs[0]) : Math.Max(previousRaw.SourcePeriod, 1.0 / 30.0);
                double oldTol = Math.Max(0.6 * oldStep, 0.002);
                for (int i = 0; i < Math.Min(fresh.FrameCount, newSecs.Length); i++)
                {
                    bool outsideOverwrite = overwriteFirst >= 0 && (i < overwriteFirst || i > overwriteLast);
                    if (overwriteFirst >= 0 ? !outsideOverwrite : fresh.State[i] != SampleState.None)
                        continue;
                    int j = NearestTimeIndex(oldSecs, newSecs[i]);
                    if (j >= 0 && j < previousRaw.FrameCount && previousRaw.State[j] != SampleState.None && Math.Abs(oldSecs[j] - newSecs[i]) <= oldTol)
                    {
                        fresh.X[i] = previousRaw.X[j];
                        fresh.Y[i] = previousRaw.Y[j];
                        fresh.Confidence[i] = previousRaw.Confidence[j];
                        fresh.State[i] = previousRaw.State[j];
                    }
                }
            }
            else
            {
                double step = newSecs.Length > 1 ? Math.Abs(newSecs[1] - newSecs[0]) : Math.Max(fresh.SourcePeriod, 1.0 / 30.0);
                double tolerance = Math.Max(0.6 * step, 0.002);
                int oldCount = Math.Min(previousRaw.FrameCount, oldSecs.Length);
                for (int j = 0; j < oldCount; j++)
                {
                    if (previousRaw.State[j] == SampleState.None)
                        continue;
                    int i = NearestTimeIndex(newSecs, oldSecs[j]);
                    if (i < 0 || i >= fresh.FrameCount || Math.Abs(newSecs[i] - oldSecs[j]) > tolerance)
                        continue;
                    bool outsideOverwrite = overwriteFirst >= 0 && (i < overwriteFirst || i > overwriteLast);
                    if (overwriteFirst >= 0 ? outsideOverwrite : fresh.State[i] == SampleState.None)
                    {
                        fresh.X[i] = previousRaw.X[j];
                        fresh.Y[i] = previousRaw.Y[j];
                        fresh.Confidence[i] = previousRaw.Confidence[j];
                        fresh.State[i] = previousRaw.State[j];
                    }
                }
            }
        }
        else if (fresh.ClipLocal && previousRaw.ClipLocal && previousRaw.ClipId == fresh.ClipId && previousRaw.FrameCount == fresh.FrameCount)
        {
            for (int i = 0; i < fresh.FrameCount; i++)
            {
                bool outsideOverwrite = overwriteFirst >= 0 && (i < overwriteFirst || i > overwriteLast);
                if ((overwriteFirst >= 0 ? outsideOverwrite : fresh.State[i] == SampleState.None) && previousRaw.State[i] != SampleState.None)
                {
                    fresh.X[i] = previousRaw.X[i];
                    fresh.Y[i] = previousRaw.Y[i];
                    fresh.Confidence[i] = previousRaw.Confidence[i];
                    fresh.State[i] = previousRaw.State[i];
                }
            }
        }
        fresh.Finish();
        return fresh;
    }

    private void RunPoint(TrackPoint point, double progressFrom, double progressSpan, Action? then, IReadOnlyList<TlClip>? spanClips = null, bool forwardOnly = false)
    {
        PointTrackRequest req;
        int overwriteFirst, overwriteLast;
        try
        {
            req = BuildRequest(point, forTrack: true, spanClips, out overwriteFirst, out overwriteLast, forwardOnly);
        }
        catch (Exception ex)
        {
            IsRunning = false;
            Message = "Tracking failed: " + ex.Message;
            Version++;
            Changed?.Invoke();
            return;
        }

        int clipId = point.Source.Id;
        PointTrack? previousRaw = point.Raw;
        var cts = new CancellationTokenSource();
        _cts = cts;
        IsRunning = true;
        Progress = progressFrom;
        Version++;
        Changed?.Invoke();

        IProgress<double> progress = new System.Progress<double>(p =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(_cts, cts))
                    return;
                Progress = progressFrom + p * progressSpan;
                Changed?.Invoke();
            });
        });

        Task.Run(() =>
        {
            PointTrack? track = null;
            string? error = null;
            bool cancelled = false;
            try
            {
                track = PointTrackJob.Run(req, progress, cts.Token);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(_cts, cts))
                    return;
                _cts = null;

                bool finished = !cancelled && error == null && track != null && track.ClipId == clipId;
                if (finished)
                {
                    // Merge the newly tracked range into any existing track so good tracking on other clips is preserved
                    PointTrack finalTrack = previousRaw != null ? MergeTracks(previousRaw, track!, overwriteFirst, overwriteLast) : track!;
                    point.ClearViewCache();
                    point.Raw = finalTrack;
                    point.Result = point.ViewFor(point.Source) ?? finalTrack;
                    point.Spot = finalTrack.Init;
                }

                if (finished && then != null)
                {
                    // a pair: stay "running" and go straight on with the second point
                    cts.Dispose();
                    then();
                    return;
                }

                if (finished)
                    (point.Owner ?? point).NeedsRetrack = false;

                IsRunning = false;
                Progress = 1;
                if (cancelled)
                    Message = "Tracking was cancelled.";
                else if (error != null)
                    Message = "Tracking failed: " + error;
                Version++;
                Changed?.Invoke();
                cts.Dispose();
            });
        });
    }

    public void Cancel()
    {
        _cts?.Cancel();
    }

    // ---- keeping the result as a track (the library) ---------------------------------------------------------------------------------

    /// <summary>
    /// The default of the "Match Source Video" switch for a track that is put on a clip (the switch of a clip then lives in its Tracking effect). On: the clip's keys follow the tracked video's timing,
    /// so moving either clip keeps the point; off: plain keyframes that belong to the clip alone.
    /// </summary>
    public bool MatchSource { get; private set; } = false;

    public void SetMatchSource(bool on)
    {
        if (MatchSource == on)
            return;
        MatchSource = on;
        Changed?.Invoke();
    }

    /// <summary>The marker's current result is kept as a card in the track library.</summary>
    private static bool MarkerSaved(TrackPoint p) => p is { Result: { } result, SavedAssetId: > 0 } && ReferenceEquals(result, p.SavedResult)
        && ReferenceEquals(p.Partner?.Result, p.SavedPartnerResult) && (p.Partner != null) == (p.SavedPartnerResult != null) && TrackLibrary.Find(p.SavedAssetId) != null;

    /// <summary>The marker has something new to keep: a tracked point, and, for a 2-point marker, a tracked second point as well.</summary>
    private static bool MarkerCanSave(TrackPoint p) => p.Result is { GoodFrames: > 0 } && !MarkerSaved(p) && (p.Partner == null || p.Partner.Result is { GoodFrames: > 0 });

    /// <summary>True when the active point's current result is kept as a card in the track library.</summary>
    public bool IsSaved => _active != null && MarkerSaved(_active);

    /// <summary>True when there is something new to keep: a tracked point, and, when a partner is chosen, a tracked partner as well.</summary>
    public bool CanSaveTrack => _active != null && MarkerCanSave(_active);

    /// <summary>How many of the selected markers have a result that is not kept yet.</summary>
    public int SelectedSavableCount
    {
        get
        {
            int n = 0;
            foreach (TrackPoint m in SelectedMarkers())
            {
                if (MarkerCanSave(m))
                    n++;
            }
            return n;
        }
    }

    /// <summary>True when at least one frame was found for BOTH points (a two point track needs that).</summary>
    private static bool FoundTogether(PointTrack a, PointTrack b)
    {
        int n = Math.Min(a.FrameCount, b.FrameCount);
        for (int i = 0; i < n; i++)
        {
            if (a.State[i] == SampleState.Good && b.State[i] == SampleState.Good)
                return true;
        }
        return false;
    }

    /// <summary>Keeps the finished track in the project's library. UI thread. Throws with a message the panel can show.</summary>
    public TrackAsset SaveAsTrack(string baseName)
    {
        if (_active is not { } active)
            throw new InvalidOperationException("Track the point first.");
        return SaveMarker(active, baseName);
    }

    /// <summary>
    /// Keeps the result of every selected marker that has one that is not kept yet, one card each. Returns how many cards were made; <paramref name="error"/> says why the first one
    /// that could not be kept was left out (null when none failed).
    /// </summary>
    public int SaveSelectedTracks(string baseName, out string? error)
    {
        error = null;
        int saved = 0;
        foreach (TrackPoint marker in SelectedMarkers())
        {
            if (!MarkerCanSave(marker))
                continue;
            try
            {
                SaveMarker(marker, baseName);
                saved++;
            }
            catch (InvalidOperationException ex)
            {
                error ??= ex.Message;
            }
        }
        return saved;
    }

    private TrackAsset SaveMarker(TrackPoint point, string baseName)
    {
        if (point is not { Result: { GoodFrames: > 0 } track })
            throw new InvalidOperationException("Track the point first.");

        TrackPoint? partner = point.Partner;
        PointTrack? partnerTrack = partner?.Result;
        if (partner != null)
        {
            if (partnerTrack is not { GoodFrames: > 0 })
                throw new InvalidOperationException("Press Track to follow both points.");
            if (!FoundTogether(track, partnerTrack))
                throw new InvalidOperationException("The two points were never found on the same frames. Move them onto clearer spots and track again.");
        }

        // Source-time track (multi-clip same-source or FullVideo): save the tracked source-time slice so it can be dropped onto any clip of the same video
        TrackFootageInfo? footage;
        PointTrack saveA = track;
        PointTrack? saveB = partnerTrack;
        if (point.Raw is { ClipLocal: false, SourceSeconds: { Length: > 0 } secs } raw
            && (partner == null || (partner.Raw is { ClipLocal: false } pr && pr.FrameCount == raw.FrameCount)))
        {
            PointTrack? rawB = partner?.Raw;
            int first = -1, last = -1;
            int n = Math.Min(raw.FrameCount, secs.Length);
            for (int i = 0; i < n; i++)
            {
                bool has = raw.State[i] != SampleState.None || (rawB != null && rawB.State[i] != SampleState.None);
                if (!has)
                    continue;
                if (first < 0)
                    first = i;
                last = i;
            }
            if (first >= 0)
            {
                saveA = SliceTrack(raw, first, last);
                saveB = rawB != null ? SliceTrack(rawB, first, last) : null;
                int assetId = (point.Source.Asset as SparkyEdit.AssetPanel.VideoAsset)?.Id ?? 0;
                double startSec = secs[first];
                double stepSec = last > first && Math.Abs(secs[last] - secs[first]) > 1e-6
                    ? (secs[last] - secs[first]) / (last - first)
                    : (secs.Length > 1 && Math.Abs(secs[1] - secs[0]) > 1e-6
                        ? secs[1] - secs[0]
                        : (raw.SourcePeriod > 0.0 ? raw.SourcePeriod : 1.0 / 30.0));
                double vFps = stepSec > 0.0 ? 1.0 / stepSec : 30.0;
                footage = assetId > 0 ? new TrackFootageInfo(assetId, startSec, stepSec, vFps) : TrackFootageInfo.FromClip(point.Source);
            }
            else
            {
                footage = TrackFootageInfo.FromClip(point.Source);
            }
        }
        else
        {
            footage = TrackFootageInfo.FromClip(point.Source);
        }

        TrackAsset asset;
        if (point.SavedAssetId > 0 && TrackLibrary.Find(point.SavedAssetId) is { } existing)
        {
            TrackAsset updated = saveB != null
                ? TrackAsset.FromPair(existing.Id, existing.Name, saveA, saveB, point.Patch, footage)
                : TrackAsset.From(existing.Id, existing.Name, saveA, point.Patch, footage);
            asset = TrackLibrary.Update(existing.Id, updated);
        }
        else
        {
            asset = saveB != null
                ? TrackLibrary.AddPair(saveA, saveB, point.Patch, baseName, footage)
                : TrackLibrary.Add(saveA, point.Patch, baseName, footage);
        }

        point.NeedsRetrack = false;
        point.SavedResult = track;
        point.SavedPartnerResult = partnerTrack;
        point.SavedAssetId = asset.Id;
        _hydratedAssetIds.Add(asset.Id);
        Message = null;
        Changed?.Invoke();
        return asset;
    }

    private static PointTrack SliceTrack(PointTrack src, int first, int last)
    {
        int len = Math.Max(1, last - first + 1);
        int start = Math.Clamp(src.StartFrame - first, 0, len - 1);
        var sliced = new PointTrack(src.ClipId, len, src.SourceWidth, src.SourceHeight, start, src.StartX, src.StartY);
        Array.Copy(src.X, first, sliced.X, 0, len);
        Array.Copy(src.Y, first, sliced.Y, 0, len);
        Array.Copy(src.Confidence, first, sliced.Confidence, 0, len);
        Array.Copy(src.State, first, sliced.State, 0, len);
        if (src.SourceSeconds is { } srcSecs && srcSecs.Length >= first + len)
        {
            var slicedSecs = new double[len];
            Array.Copy(srcSecs, first, slicedSecs, 0, len);
            sliced.SourceSeconds = slicedSecs;
        }
        sliced.Init = src.Init;
        sliced.SourcePeriod = src.SourcePeriod;
        sliced.ClipLocal = false;
        return sliced;
    }

    /// <summary>Removes the saved card of the active point from the library (the clips that already carry it keep their keyframes).</summary>
    public void DeleteSavedTrack()
    {
        if (_active is not { SavedAssetId: > 0 } point)
            return;
        TrackLibrary.Remove(point.SavedAssetId);
        point.SavedAssetId = 0;
        point.SavedResult = null;
        point.SavedPartnerResult = null;
        Message = null;
        Changed?.Invoke();
    }

    // ---- pinning (straight onto one clip, without keeping the track) -----------------------------------------------------------------

    /// <summary>The clip the track is pinned to (a sticker, a title, a mask clip ...).</summary>
    public TlClip? Target { get; private set; }

    public void SetTarget(TlClip? clip)
    {
        Target = clip;
        Changed?.Invoke();
    }

    /// <summary>Keeps the Target / Source from pointing at a clip that is gone (the timeline changed). Cheap; call it when the editor reports changes.</summary>
    public void DropGoneClips()
    {
        bool changed = false;
        if (!IsRunning)
        {
            for (int i = _points.Count - 1; i >= 0; i--)
            {
                if (_points[i].Source.Track?.Timeline != null)
                    continue;
                _points[i].ProbeToken++;
                if (ReferenceEquals(_active, _points[i]))
                {
                    _active = null;
                    Anchor = 0;
                }
                _selected.Remove(_points[i]);
                TrackPoint gone = _points[i];
                _points.RemoveAt(i);
                ClearPartnerRefs(gone);
                changed = true;
            }
        }
        if (Target != null && Target.Track?.Timeline == null)
        {
            Target = null;
            changed = true;
        }
        if (changed)
        {
            Version++;
            Changed?.Invoke();
        }
    }

    /// <summary>Writes the Position keys of the track into the target (one undo step). UI thread. Throws with a message the panel can show.</summary>
    public BakeResult Pin()
    {
        if (Result is not { } track || Source is not { } source)
            throw new InvalidOperationException("Track the point first.");
        if (Target is not { } target)
            throw new InvalidOperationException("Choose the clip that should follow the point.");
        if (ReferenceEquals(target, source))
            throw new InvalidOperationException("Choose another clip than the one that was tracked.");

        BakeResult result = TrackBaker.BakeToPosition(track, source, target);
        Message = result.Keys == 0
            ? "Nothing was pinned: the clip to pin does not overlap the tracked frames."
            : $"Pinned: {result.Keys} keys on Position.";
        Changed?.Invoke();
        return result;
    }
}

/// <summary>One point of a tracking marker in the viewport: where it sits on which clip, the size of its patch, and what the tracker found for it.</summary>
public sealed class TrackPoint
{
    public int Id { get; init; }

    /// <summary>The clip the marker is shown on (a marker belongs to the video: it moves to the selected clip of the same file, see <see cref="TrackingSession.BindToClip"/>).</summary>
    public required TlClip Source { get; set; }

    /// <summary>The clip-local frame of <see cref="Source"/> the marker sits on; -1 when this clip does not show that moment of the video.</summary>
    public int Frame { get; set; }

    /// <summary>The moment of the video FILE the marker was put on (seconds).</summary>
    public double SourceSeconds { get; set; }
    public float U { get; set; }
    public float V { get; set; }
    public int Patch { get; set; } = 32;

    private PointTrack? _result;

    /// <summary>What the tracker found, per frame of <see cref="Source"/> (a view of <see cref="Raw"/>). Clearing it clears <see cref="Raw"/> as well.</summary>
    public PointTrack? Result
    {
        get => _result;
        set
        {
            _result = value;
            if (value == null)
                Raw = null;
        }
    }

    /// <summary>The analysis as it came out of the job: samples at moments of the video file, which any clip of the file can be shown through.</summary>
    public PointTrack? Raw { get; set; }

    private readonly Dictionary<int, (PointTrack Raw, PointTrack View, int Duration, int Start, double First, double Last)> _views = [];

    /// <summary>The result as <paramref name="clip"/> sees it (one sample per frame of the clip); the same object again while nothing changed, so a saved card stays recognised.</summary>
    public PointTrack? ViewFor(TlClip clip)
    {
        if (Raw is not { } raw)
            return null;
        int duration = Math.Max(1, clip.Duration);
        double first = TrackSpace.SecondsAt(clip, 0), last = TrackSpace.SecondsAt(clip, duration - 1);
        if (_views.TryGetValue(clip.Id, out var cached) && ReferenceEquals(cached.Raw, raw) && cached.Duration == duration && cached.Start == clip.Start
            && cached.First == first && cached.Last == last)
            return cached.View;
        PointTrack view = TrackSpace.ViewFor(raw, clip);
        _views[clip.Id] = (raw, view, duration, clip.Start, first, last);
        return view;
    }

    public TkInitInfo? Spot { get; set; }
    public bool Probing { get; set; }
    public int ProbeToken { get; set; }
    public int PictureWidth { get; set; }
    public int PictureHeight { get; set; }
    public PointTrack? SavedResult { get; set; }
    public int SavedAssetId { get; set; }

    public bool NeedsRetrack { get; set; }

    internal void ClearViewCache() => _views.Clear();

    /// <summary>The second point of this marker (a two point marker); null = the marker is this point alone. Always a point of the same clip, created and removed with the marker.</summary>
    public TrackPoint? Partner { get; set; }

    /// <summary>For the second point of a marker: the marker's first point. Null for the point that stands for a marker.</summary>
    public TrackPoint? Owner { get; set; }

    public bool IsSecondary => Owner != null;

    /// <summary>0 = an ordinary marker. 1..5 = one of the five points of the GROUND MARKER (see <see cref="TrackingSession.AddGroundMarker"/>): 1 centre, 2 and 3 the floor ends, 4 up, 5 the far corner of the floor square.</summary>
    public int GroundRole { get; set; }

    /// <summary>The partner's result that was kept together with <see cref="SavedResult"/> (null when the saved card is a one point track).</summary>
    public PointTrack? SavedPartnerResult { get; set; }
}
