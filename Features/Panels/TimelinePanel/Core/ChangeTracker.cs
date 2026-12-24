using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SparkyEdit.TimelinePanel.Core;

public struct TrackerProfileTelemetry
{
    public double SnapshotAllocNs;
    public double DiffTracksNs;
    public double DeletedScanNs;
    public double TrackDiffNs;
    public double EmitNs;
    public double TotalTrackerNs;
}

public static class ChangeTracker
{
    public static TrackerProfileTelemetry LastProfile;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct ClipSlot
    {
        public Track? Track;
        public Clip? Clip;
        public ulong Fingerprint;
        public int Id;
        public int Start;
        public int Duration;
        public byte Epoch;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct TransitionSlot
    {
        public Transition? Transition;
        public Clip? ClipLeft;
        public Clip? ClipRight;
        public ulong Fingerprint;
        public int Id;
        public int LeftDuration;
        public int RightDuration;
        public TransitionSettings? Settings;
        public string? BakedSceneJson;
        public byte Epoch;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct MarkerSlot
    {
        public Marker? Marker;
        public string? Name;
        public ulong Fingerprint;
        public int Id;
        public int Start;
        public LabelColor Color;
        public byte Epoch;
    }

    private readonly record struct TrackState(
        bool IsEnabled,
        bool IsLocked,
        bool IsTargeted,
        bool IsSyncLocked
    );

    private readonly record struct TimelineState(
        FrameRate FrameRate,
        int Width,
        int Height,
        string Name,
        int PlayheadPosition,
        int? WorkAreaIn,
        int? WorkAreaOut
    );

    private static int _depth = 0;
    private static Timeline? _scopedTimeline;
    private static byte _currentEpoch = 1;

    private static readonly ClipSlot[] _clipSlots = new ClipSlot[Limits.ClipsCount];
    private static readonly ulong[] _clipSnapBits = new ulong[Limits.ClipsCount / 64];
    private static readonly ulong[] _clipSeenBits = new ulong[Limits.ClipsCount / 64];

    private static readonly TransitionSlot[] _transSlots = new TransitionSlot[
        Limits.TransitionsCount
    ];
    private static readonly ulong[] _transSnapBits = new ulong[Limits.TransitionsCount / 64];
    private static readonly ulong[] _transSeenBits = new ulong[Limits.TransitionsCount / 64];

    private static readonly MarkerSlot[] _markerSlots = new MarkerSlot[Limits.MarkerCount];
    private static readonly ulong[] _markerSnapBits = new ulong[Limits.MarkerCount / 64];
    private static readonly ulong[] _markerSeenBits = new ulong[Limits.MarkerCount / 64];

    private static int _snapshotTransCount = 0;
    private static int _snapshotMarkerCount = 0;

    // Edit-only "before" values for history, parallel to _clipSlots. Filled only when recording.
    private static readonly ClipData[] _clipBefore = new ClipData[Limits.ClipsCount];

    private static bool _recording;

    // Edits of the part-of-the-text looks of Text assets made inside the open transaction (the assets are edited in place, so the clip diff cannot see them)
    private static List<TextSpansChange>? _spanEdits;
    // Edits of the words of Text assets made inside the open transaction (same reason: the asset is edited in place)
    private static List<TextContentChange>? _textEdits;
    // Edits of the movement of Shared Transform assets made inside the open transaction (same reason: the asset is edited in place)
    private static List<SharedTransformChange>? _sharedEdits;
    private static string? _label;

    private static readonly TrackData _defaultTrackData = new(true, false, true, true);

    /// <summary>
    /// Records that the part-of-the-text looks (spans) of a Text asset changed inside the open transaction, so the transaction's undo step puts them back.
    /// Does nothing outside a transaction or when nothing is recorded (undo / redo / project load).
    /// </summary>
    public static void RecordTextSpans(
        global::SparkyEdit.AssetPanel.TextAsset asset,
        IReadOnlyList<global::SparkyEdit.AssetPanel.TextSpan> before,
        IReadOnlyList<global::SparkyEdit.AssetPanel.TextSpan> after
    )
    {
        if (_depth == 0 || !_recording)
            return;
        if (global::SparkyEdit.AssetPanel.TextSpans.Key(before) == global::SparkyEdit.AssetPanel.TextSpans.Key(after))
            return;
        (_spanEdits ??= []).Add(new TextSpansChange(asset, before, after));
    }

    /// <summary>
    /// Records that the words of a Text asset changed inside the open transaction, so the transaction's undo step puts them back (the looks of the parts and the automatic name go along).
    /// Does nothing outside a transaction or when nothing is recorded (undo / redo / project load).
    /// </summary>
    public static void RecordTextContent(
        global::SparkyEdit.AssetPanel.TextAsset asset,
        string beforeText,
        string afterText,
        string beforeName,
        string afterName,
        IReadOnlyList<global::SparkyEdit.AssetPanel.TextSpan> beforeSpans,
        IReadOnlyList<global::SparkyEdit.AssetPanel.TextSpan> afterSpans
    )
    {
        if (_depth == 0 || !_recording)
            return;
        if (string.Equals(beforeText, afterText, StringComparison.Ordinal) && string.Equals(beforeName, afterName, StringComparison.Ordinal))
            return;
        (_textEdits ??= []).Add(new TextContentChange(asset, beforeText, afterText, beforeName, afterName, beforeSpans, afterSpans));
    }

    /// <summary>
    /// Records that the movement of a Shared Transform asset changed inside the open transaction, so the transaction's undo step puts it back.
    /// Does nothing outside a transaction or when nothing is recorded (undo / redo / project load).
    /// </summary>
    public static void RecordSharedTransform(
        global::SparkyEdit.AssetPanel.SharedTransformAsset asset,
        ClipEffects? before,
        ClipEffects? after,
        global::SparkyEdit.AssetPanel.SharedPivotMode? pivotBefore = null,
        global::SparkyEdit.AssetPanel.SharedPivotMode? pivotAfter = null
    )
    {
        if (_depth == 0 || !_recording)
            return;
        // A movement edit leaves the pivot mode as it is: it is recorded as it stands, so undoing the edit never changes it
        global::SparkyEdit.AssetPanel.SharedPivotMode modeBefore = pivotBefore ?? asset.PivotMode;
        global::SparkyEdit.AssetPanel.SharedPivotMode modeAfter = pivotAfter ?? asset.PivotMode;
        if (EqualityComparer<ClipEffects?>.Default.Equals(before, after) && modeBefore == modeAfter)
            return;
        (_sharedEdits ??= []).Add(new SharedTransformChange(asset, before, after, modeBefore, modeAfter));
    }

    /// <summary>True while a transaction is open. History refuses to apply an entry then.</summary>
    internal static bool IsInTransaction => _depth > 0;

    private static IHistoryRecorder Recorder => History.Instance;

    private static Dictionary<Track, TrackState>? _beforeTracks;
    private static TimelineState _beforeTimelineState;

    private static long _tSnapStart;
    private static long _tSnapEnd;

    public readonly ref struct Scope
    {
        public void Dispose() => EndTransaction();
    }

    /// <summary>
    /// Opens a transaction. The outermost scope owns the transaction and its history label; an inner
    /// scope only supplies a label when the outer ones gave none.
    /// </summary>
    public static Scope Track(Timeline? timeline = null, string? label = null)
    {
        var target = timeline ?? TimelineOperations.ActiveTimeline;
        BeginTransaction(target, label);
        return new Scope();
    }

    private static void BeginTransaction(Timeline? timeline, string? label)
    {
        if (_depth > 0)
        {
            _label ??= label;
        }
        else if (timeline != null)
        {
            _tSnapStart = Stopwatch.GetTimestamp();

            _label = label;
            _recording = Recorder.IsRecording;
            _spanEdits = null;
            _textEdits = null;
            _sharedEdits = null;

            _scopedTimeline = timeline;
            _snapshotMarkerCount = timeline.Markers.Count;

            _currentEpoch++;
            if (_currentEpoch == 0)
            {
                Array.Clear(_clipSlots, 0, _clipSlots.Length);
                Array.Clear(_transSlots, 0, _transSlots.Length);
                Array.Clear(_markerSlots, 0, _markerSlots.Length);
                _currentEpoch = 1;
            }

            Array.Clear(_clipSnapBits, 0, _clipSnapBits.Length);
            Array.Clear(_clipSeenBits, 0, _clipSeenBits.Length);
            Array.Clear(_transSnapBits, 0, _transSnapBits.Length);
            Array.Clear(_transSeenBits, 0, _transSeenBits.Length);
            Array.Clear(_markerSnapBits, 0, _markerSnapBits.Length);
            Array.Clear(_markerSeenBits, 0, _markerSeenBits.Length);

            _beforeTracks = new Dictionary<Track, TrackState>(timeline.Tracks.Count);

            _snapshotTransCount = 0;
            SnapshotTracksAndContent(
                CollectionsMarshal.AsSpan(timeline.Tracks),
                ref _snapshotTransCount,
                _beforeTracks
            );
            SnapshotMarkers(timeline.Markers);

            _beforeTimelineState = new TimelineState(
                timeline.FrameRate,
                timeline.Width,
                timeline.Height,
                timeline.Name,
                timeline.PlayheadPosition,
                timeline.WorkAreaIn,
                timeline.WorkAreaOut
            );

            _tSnapEnd = Stopwatch.GetTimestamp();
        }

        _depth++;
    }

    private static void EndTransaction()
    {
        // The clips that follow a track (the Tracking effect, "Match Source Video") are written again BEFORE the edit is closed, so their new keys belong to this undo step
        if (_depth == 1 && _scopedTimeline != null && _beforeTracks != null)
            SparkyEdit.Tracking.TrackLinkSync.Run(_scopedTimeline);

        _depth--;

        if (_depth == 0 && _scopedTimeline != null && _beforeTracks != null)
        {
            var timeline = _scopedTimeline;

            // Auto-prune trailing empty tracks at end of transaction
            List<Track> prunedTracks = timeline.PruneTrailingEmptyTracks();

            double nsPerTick = 1_000_000_000.0 / Stopwatch.Frequency;
            long t0 = Stopwatch.GetTimestamp();

            byte epoch = _currentEpoch;

            // Default capacity on purpose: most transactions change a handful of clips, and pre-sizing these to the
            // timeline's clip count made every transaction allocate ~900 KB on the large object heap (which is only
            // collected by full GCs) even when nothing changed. The lists grow on demand when a big edit needs it.
            var addedClips = new List<Clip>();
            var updatedClips = new List<Clip>();
            var deletedClips = new List<Clip>();

            var addedTrans = new List<Transition>();
            var updatedTrans = new List<Transition>(_snapshotTransCount);
            var deletedTrans = new List<Transition>();

            var addedMarkers = new List<Marker>();
            var updatedMarkers = new List<Marker>(_snapshotMarkerCount);
            var deletedMarkers = new List<Marker>();

            // Edit-only change lists for history (null when this transaction is not recorded).
            List<Change<Clip, ClipData>>? histClips = _recording
                ? new List<Change<Clip, ClipData>>()
                : null;
            List<Change<Transition, TransitionData>>? histTrans = _recording
                ? new List<Change<Transition, TransitionData>>()
                : null;
            List<Change<Marker, MarkerData>>? histMarkers = _recording
                ? new List<Change<Marker, MarkerData>>()
                : null;

            long tDiffStart = Stopwatch.GetTimestamp();
            DiffTracksContent(
                CollectionsMarshal.AsSpan(timeline.Tracks),
                epoch,
                addedClips,
                updatedClips,
                addedTrans,
                updatedTrans,
                histClips,
                histTrans
            );
            DiffMarkers(timeline.Markers, epoch, addedMarkers, updatedMarkers, histMarkers);
            long tDiffEnd = Stopwatch.GetTimestamp();

            long tDelStart = Stopwatch.GetTimestamp();
            ScanDeletedClips(deletedClips, histClips);
            if (_snapshotTransCount > 0)
                ScanDeletedTransitions(deletedTrans, histTrans);
            if (_snapshotMarkerCount > 0)
                ScanDeletedMarkers(deletedMarkers, histMarkers);
            long tDelEnd = Stopwatch.GetTimestamp();

            // Track Diffing: detects updated, added, and pruned tracks
            long tTrkStart = Stopwatch.GetTimestamp();
            var updatedTracks = new List<Track>();
            var addedTracks = new List<Track>();
            var deletedTracks = new List<Track>(prunedTracks);

            Span<Track> currentTracks = CollectionsMarshal.AsSpan(timeline.Tracks);
            for (int i = 0; i < currentTracks.Length; i++)
            {
                Track t = currentTracks[i];
                var current = new TrackState(t.IsEnabled, t.IsLocked, t.IsTargeted, t.IsSyncLocked);

                if (_beforeTracks.TryGetValue(t, out var old))
                {
                    if (old != current)
                        updatedTracks.Add(t);
                }
                else
                {
                    addedTracks.Add(t);
                }
            }

            var updatedTimelines = new List<Timeline>();
            var currentTimelineState = new TimelineState(
                timeline.FrameRate,
                timeline.Width,
                timeline.Height,
                timeline.Name,
                timeline.PlayheadPosition,
                timeline.WorkAreaIn,
                timeline.WorkAreaOut
            );

            if (_beforeTimelineState != currentTimelineState)
            {
                updatedTimelines.Add(timeline);
            }
            long tTrkEnd = Stopwatch.GetTimestamp();

            if (_recording)
            {
                RecordHistoryEntry(timeline, prunedTracks, histClips!, histTrans!, histMarkers!, _spanEdits, _textEdits, _sharedEdits);
            }

            long tEmitStart = Stopwatch.GetTimestamp();
            bool hasChanges =
                addedClips.Count > 0
                || updatedClips.Count > 0
                || deletedClips.Count > 0
                || addedTrans.Count > 0
                || updatedTrans.Count > 0
                || deletedTrans.Count > 0
                || addedMarkers.Count > 0
                || updatedMarkers.Count > 0
                || deletedMarkers.Count > 0
                || addedTracks.Count > 0
                || deletedTracks.Count > 0
                || updatedTracks.Count > 0
                || updatedTimelines.Count > 0;

            if (hasChanges)
            {
                if (addedClips.Count > 0 || deletedClips.Count > 0)
                    ClipTemplates.NotifyStructureChanged();

                var change = new StateChange
                {
                    AddedClips = addedClips,
                    UpdatedClips = updatedClips,
                    DeletedClips = deletedClips,

                    AddedTransitions = addedTrans,
                    UpdatedTransitions = updatedTrans,
                    DeletedTransitions = deletedTrans,

                    AddedMarkers = addedMarkers,
                    UpdatedMarkers = updatedMarkers,
                    DeletedMarkers = deletedMarkers,

                    AddedTracks = addedTracks,
                    DeletedTracks = deletedTracks,
                    UpdatedTracks = updatedTracks,

                    UpdatedTimelines = updatedTimelines,
                };

                TimelineEditor.Emit(change);
            }
            long tEmitEnd = Stopwatch.GetTimestamp();

            double snapNs = (_tSnapEnd - _tSnapStart) * nsPerTick;
            double diffNs = (tDiffEnd - tDiffStart) * nsPerTick;
            double delNs = (tDelEnd - tDelStart) * nsPerTick;
            double trkNs = (tTrkEnd - tTrkStart) * nsPerTick;
            double emitNs = (tEmitEnd - tEmitStart) * nsPerTick;
            double totalNs = snapNs + (tEmitEnd - t0) * nsPerTick;

            LastProfile = new TrackerProfileTelemetry
            {
                SnapshotAllocNs = snapNs,
                DiffTracksNs = diffNs,
                DeletedScanNs = delNs,
                TrackDiffNs = trkNs,
                EmitNs = emitNs,
                TotalTrackerNs = totalNs,
            };

            _scopedTimeline = null;
            _recording = false;
            _spanEdits = null;
            _textEdits = null;
            _sharedEdits = null;
            _label = null;
            _beforeTracks = null;
            _snapshotTransCount = 0;
            _snapshotMarkerCount = 0;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization | MethodImplOptions.AggressiveInlining)]
    private static void SnapshotTracksAndContent(
        ReadOnlySpan<Track> tracks,
        ref int totalTransCount,
        Dictionary<Track, TrackState> beforeTracks
    )
    {
        byte epoch = _currentEpoch;
        const int clipMask = Limits.ClipsCount - 1;
        const int transMask = Limits.TransitionsCount - 1;

        for (int i = 0; i < tracks.Length; i++)
        {
            var t = tracks[i];
            beforeTracks[t] = new TrackState(t.IsEnabled, t.IsLocked, t.IsTargeted, t.IsSyncLocked);

            var clips = t.Clips;
            if (clips.Count > 0)
            {
                Span<Clip> span = CollectionsMarshal.AsSpan(clips);
                for (int j = 0; j < span.Length; j++)
                {
                    Clip clip = span[j];
                    int idMasked = clip.Id & clipMask;

                    ref var slot = ref _clipSlots[idMasked];
                    slot.Id = clip.Id;
                    slot.Start = clip.Start;
                    slot.Duration = clip.Duration;
                    slot.Track = clip.Track;
                    slot.Clip = clip;
                    slot.Fingerprint = ComputeClipFingerprint(clip);
                    slot.Epoch = epoch;

                    if (_recording)
                        _clipBefore[idMasked] = ReadClipData(clip, t.Index);

                    _clipSnapBits[idMasked >> 6] |= 1UL << (idMasked & 63);
                }
            }

            var transitions = t.Transitions;
            if (transitions.Count > 0)
            {
                totalTransCount += transitions.Count;
                Span<Transition> span = CollectionsMarshal.AsSpan(transitions);
                for (int j = 0; j < span.Length; j++)
                {
                    Transition tr = span[j];
                    int idMasked = tr.Id & transMask;

                    ref var slot = ref _transSlots[idMasked];
                    slot.Id = tr.Id;
                    slot.LeftDuration = tr.LeftDuration;
                    slot.RightDuration = tr.RightDuration;
                    slot.Settings = tr.Settings;
                    slot.BakedSceneJson = tr.BakedSceneJson;
                    slot.Transition = tr;
                    slot.ClipLeft = tr.ClipLeft;
                    slot.ClipRight = tr.ClipRight;
                    slot.Fingerprint = ComputeTransitionFingerprint(tr);
                    slot.Epoch = epoch;

                    _transSnapBits[idMasked >> 6] |= 1UL << (idMasked & 63);
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization | MethodImplOptions.AggressiveInlining)]
    private static void SnapshotMarkers(List<Marker> markers)
    {
        if (markers.Count == 0)
            return;

        byte epoch = _currentEpoch;
        const int markerMask = Limits.MarkerCount - 1;
        Span<Marker> span = CollectionsMarshal.AsSpan(markers);

        for (int i = 0; i < span.Length; i++)
        {
            Marker m = span[i];
            int idMasked = m.Id & markerMask;

            ref var slot = ref _markerSlots[idMasked];
            slot.Id = m.Id;
            slot.Start = m.Start;
            slot.Marker = m;
            slot.Name = m.Name;
            slot.Color = m.Color;
            slot.Fingerprint = ComputeMarkerFingerprint(m);
            slot.Epoch = epoch;

            _markerSnapBits[idMasked >> 6] |= 1UL << (idMasked & 63);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization | MethodImplOptions.AggressiveInlining)]
    private static void DiffTracksContent(
        ReadOnlySpan<Track> tracks,
        byte epoch,
        List<Clip> addedClips,
        List<Clip> updatedClips,
        List<Transition> addedTrans,
        List<Transition> updatedTrans,
        List<Change<Clip, ClipData>>? histClips,
        List<Change<Transition, TransitionData>>? histTrans
    )
    {
        const int clipMask = Limits.ClipsCount - 1;
        const int transMask = Limits.TransitionsCount - 1;

        for (int i = 0; i < tracks.Length; i++)
        {
            var t = tracks[i];

            var clips = t.Clips;
            if (clips.Count > 0)
            {
                Span<Clip> span = CollectionsMarshal.AsSpan(clips);
                for (int j = 0; j < span.Length; j++)
                {
                    Clip clip = span[j];
                    int idMasked = clip.Id & clipMask;

                    ref var slot = ref _clipSlots[idMasked];
                    if (slot.Epoch == epoch && slot.Id == clip.Id)
                    {
                        _clipSeenBits[idMasked >> 6] |= 1UL << (idMasked & 63);

                        if (
                            slot.Start != clip.Start
                            || slot.Duration != clip.Duration
                            || slot.Track != clip.Track
                            || slot.Fingerprint != ComputeClipFingerprint(clip)
                        )
                        {
                            updatedClips.Add(clip);
                        }

                        // History decides "updated" on EDIT fields only, independent of the UI diff
                        // above: a selection-only change is a StateChange but never an undo step.
                        if (histClips != null)
                        {
                            ClipData before = _clipBefore[idMasked];
                            ClipData after = ReadClipData(clip, t.Index);
                            if (before != after)
                                histClips.Add(new Change<Clip, ClipData>(clip, before, after));
                        }
                    }
                    else
                    {
                        addedClips.Add(clip);
                        histClips?.Add(
                            new Change<Clip, ClipData>(clip, null, ReadClipData(clip, t.Index))
                        );
                    }
                }
            }

            var transitions = t.Transitions;
            if (transitions.Count > 0)
            {
                Span<Transition> span = CollectionsMarshal.AsSpan(transitions);
                for (int j = 0; j < span.Length; j++)
                {
                    Transition tr = span[j];
                    int idMasked = tr.Id & transMask;

                    ref var slot = ref _transSlots[idMasked];
                    if (slot.Epoch == epoch && slot.Id == tr.Id)
                    {
                        _transSeenBits[idMasked >> 6] |= 1UL << (idMasked & 63);

                        if (
                            slot.LeftDuration != tr.LeftDuration
                            || slot.RightDuration != tr.RightDuration
                            || !Equals(slot.Settings, tr.Settings)
                            || !string.Equals(slot.BakedSceneJson, tr.BakedSceneJson, StringComparison.Ordinal)
                            || slot.Fingerprint != ComputeTransitionFingerprint(tr)
                        )
                        {
                            updatedTrans.Add(tr);
                        }

                        if (histTrans != null)
                        {
                            var before = new TransitionData(
                                slot.ClipLeft,
                                slot.ClipRight,
                                slot.LeftDuration,
                                slot.RightDuration,
                                slot.Settings,
                                slot.BakedSceneJson
                            );
                            var after = ReadTransitionData(tr);
                            if (before != after)
                                histTrans.Add(
                                    new Change<Transition, TransitionData>(tr, before, after)
                                );
                        }
                    }
                    else
                    {
                        addedTrans.Add(tr);
                        histTrans?.Add(
                            new Change<Transition, TransitionData>(tr, null, ReadTransitionData(tr))
                        );
                    }
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization | MethodImplOptions.AggressiveInlining)]
    private static void DiffMarkers(
        List<Marker> markers,
        byte epoch,
        List<Marker> addedMarkers,
        List<Marker> updatedMarkers,
        List<Change<Marker, MarkerData>>? histMarkers
    )
    {
        if (markers.Count == 0)
            return;

        const int markerMask = Limits.MarkerCount - 1;
        Span<Marker> span = CollectionsMarshal.AsSpan(markers);

        for (int i = 0; i < span.Length; i++)
        {
            Marker m = span[i];
            int idMasked = m.Id & markerMask;

            ref var slot = ref _markerSlots[idMasked];
            if (slot.Epoch == epoch && slot.Id == m.Id)
            {
                _markerSeenBits[idMasked >> 6] |= 1UL << (idMasked & 63);

                if (slot.Start != m.Start || slot.Fingerprint != ComputeMarkerFingerprint(m))
                {
                    updatedMarkers.Add(m);
                }

                if (histMarkers != null)
                {
                    var before = new MarkerData(slot.Start, slot.Name ?? string.Empty, slot.Color);
                    var after = ReadMarkerData(m);
                    if (before != after)
                        histMarkers.Add(new Change<Marker, MarkerData>(m, before, after));
                }
            }
            else
            {
                addedMarkers.Add(m);
                histMarkers?.Add(new Change<Marker, MarkerData>(m, null, ReadMarkerData(m)));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ScanDeletedClips(
        List<Clip> deletedClips,
        List<Change<Clip, ClipData>>? histClips
    )
    {
        ulong[] snapBits = _clipSnapBits;
        ulong[] seenBits = _clipSeenBits;
        ClipSlot[] slots = _clipSlots;

        for (int k = 0; k < 1024; k++)
        {
            ulong deletedMask = snapBits[k] & ~seenBits[k];
            if (deletedMask == 0)
                continue;

            int baseIndex = k << 6;
            while (deletedMask != 0)
            {
                int bitIndex = BitOperations.TrailingZeroCount(deletedMask);
                Clip? clip = slots[baseIndex | bitIndex].Clip;
                if (clip != null)
                {
                    deletedClips.Add(clip);
                    histClips?.Add(
                        new Change<Clip, ClipData>(clip, _clipBefore[baseIndex | bitIndex], null)
                    );
                }
                deletedMask &= deletedMask - 1;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ScanDeletedTransitions(
        List<Transition> deletedTrans,
        List<Change<Transition, TransitionData>>? histTrans
    )
    {
        ulong[] snapBits = _transSnapBits;
        ulong[] seenBits = _transSeenBits;
        TransitionSlot[] slots = _transSlots;

        for (int k = 0; k < 1024; k++)
        {
            ulong deletedMask = snapBits[k] & ~seenBits[k];
            if (deletedMask == 0)
                continue;

            int baseIndex = k << 6;
            while (deletedMask != 0)
            {
                int bitIndex = BitOperations.TrailingZeroCount(deletedMask);
                ref var slot = ref slots[baseIndex | bitIndex];
                Transition? tr = slot.Transition;
                if (tr != null)
                {
                    deletedTrans.Add(tr);
                    histTrans?.Add(
                        new Change<Transition, TransitionData>(
                            tr,
                            new TransitionData(
                                slot.ClipLeft,
                                slot.ClipRight,
                                slot.LeftDuration,
                                slot.RightDuration,
                                slot.Settings,
                                slot.BakedSceneJson
                            ),
                            null
                        )
                    );
                }
                deletedMask &= deletedMask - 1;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ScanDeletedMarkers(
        List<Marker> deletedMarkers,
        List<Change<Marker, MarkerData>>? histMarkers
    )
    {
        ulong[] snapBits = _markerSnapBits;
        ulong[] seenBits = _markerSeenBits;
        MarkerSlot[] slots = _markerSlots;

        for (int k = 0; k < 1024; k++)
        {
            ulong deletedMask = snapBits[k] & ~seenBits[k];
            if (deletedMask == 0)
                continue;

            int baseIndex = k << 6;
            while (deletedMask != 0)
            {
                int bitIndex = BitOperations.TrailingZeroCount(deletedMask);
                ref var slot = ref slots[baseIndex | bitIndex];
                Marker? m = slot.Marker;
                if (m != null)
                {
                    deletedMarkers.Add(m);
                    histMarkers?.Add(
                        new Change<Marker, MarkerData>(
                            m,
                            new MarkerData(slot.Start, slot.Name ?? string.Empty, slot.Color),
                            null
                        )
                    );
                }
                deletedMask &= deletedMask - 1;
            }
        }
    }

    // ------------------------------------------------------------------------------------
    // History recording
    // ------------------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ClipData ReadClipData(Clip clip, int trackIndex) =>
        new(
            trackIndex,
            clip.Start,
            clip.Duration,
            clip.SourceIn,
            clip.Speed,
            clip.IsReversed,
            clip.IsEnabled,
            clip.FxEnabled,
            clip.Color,
            clip.LinkId,
            clip.GroupId,
            clip.Asset,
            clip.Effects,
            clip.IsViewLocked,
            clip.SharedTransform,
            clip.TemplateClipId
        );

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static TransitionData ReadTransitionData(Transition tr) =>
        new(tr.ClipLeft, tr.ClipRight, tr.LeftDuration, tr.RightDuration, tr.Settings, tr.BakedSceneJson);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static MarkerData ReadMarkerData(Marker m) => new(m.Start, m.Name, m.Color);

    private static TrackData ToTrackData(TrackState s) =>
        new(s.IsEnabled, s.IsLocked, s.IsTargeted, s.IsSyncLocked);

    /// <summary>
    /// Builds the entry from the edit-only change lists and hands it to history. Selection, playhead,
    /// tool and snapping changes never produce content here, so a transaction that only touched those
    /// yields an empty entry and nothing is pushed.
    /// </summary>
    private static void RecordHistoryEntry(
        Timeline timeline,
        List<Track> prunedTracks,
        List<Change<Clip, ClipData>> histClips,
        List<Change<Transition, TransitionData>> histTrans,
        List<Change<Marker, MarkerData>> histMarkers,
        List<TextSpansChange>? spanEdits,
        List<TextContentChange>? textEdits,
        List<SharedTransformChange>? sharedEdits
    )
    {
        // Track flags. A track that does not exist counts as default flags, so a track removed by
        // auto-prune (or created by auto-expand) with non-default flags is still restorable.
        var trackChanges = new List<TrackChange>();
        Span<Track> currentTracks = CollectionsMarshal.AsSpan(timeline.Tracks);
        for (int i = 0; i < currentTracks.Length; i++)
        {
            Track t = currentTracks[i];
            TrackData before = _beforeTracks!.TryGetValue(t, out var old)
                ? ToTrackData(old)
                : _defaultTrackData;
            TrackData after = new(t.IsEnabled, t.IsLocked, t.IsTargeted, t.IsSyncLocked);
            if (before != after)
                trackChanges.Add(new TrackChange(t.Index, before, after));
        }
        for (int i = 0; i < prunedTracks.Count; i++)
        {
            Track p = prunedTracks[i];
            if (_beforeTracks!.TryGetValue(p, out var old) && ToTrackData(old) != _defaultTrackData)
                trackChanges.Add(new TrackChange(p.Index, ToTrackData(old), _defaultTrackData));
        }

        TimelineData? timelineBefore = null;
        TimelineData? timelineAfter = null;
        var b = _beforeTimelineState;
        if (
            b.FrameRate != timeline.FrameRate
            || b.Width != timeline.Width
            || b.Height != timeline.Height
            || b.Name != timeline.Name
            || b.WorkAreaIn != timeline.WorkAreaIn
            || b.WorkAreaOut != timeline.WorkAreaOut
        )
        {
            timelineBefore = new TimelineData(b.FrameRate, b.Width, b.Height, b.Name, b.WorkAreaIn, b.WorkAreaOut);
            timelineAfter = new TimelineData(
                timeline.FrameRate,
                timeline.Width,
                timeline.Height,
                timeline.Name,
                timeline.WorkAreaIn,
                timeline.WorkAreaOut
            );
        }

        var entry = new HistoryEntry
        {
            Label = _label ?? "Edit",
            TimelineId = timeline.Id,
            Clips = histClips,
            Transitions = histTrans,
            Markers = histMarkers,
            Tracks = trackChanges,
            SpanEdits = spanEdits ?? [],
            TextEdits = textEdits ?? [],
            SharedTransformEdits = sharedEdits ?? [],
            TimelineBefore = timelineBefore,
            TimelineAfter = timelineAfter,
            ApproxBytes =
                256
                + histClips.Count * 160L
                + histTrans.Count * 96L
                + histMarkers.Count * 96L
                + trackChanges.Count * 24L
                + (spanEdits?.Count ?? 0) * 256L
                + (textEdits?.Count ?? 0) * 512L
                + (sharedEdits?.Count ?? 0) * 512L,
        };

        Recorder.Push(entry); // ignores empty entries
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ComputeClipFingerprint(Clip clip)
    {
        ulong colorVal = clip.Color.HasValue ? (ulong)((int)clip.Color.Value + 1) : 0UL;

        ulong packed =
            ((ulong)clip.Type & 0x7UL)
            | (((ulong)clip.SelectType & 0x7UL) << 3)
            | ((clip.IsEnabled ? 1UL : 0UL) << 6)
            | ((clip.IsReversed ? 1UL : 0UL) << 7)
            | ((colorVal & 0x1FUL) << 8)
            | ((clip.LinkId.HasValue ? 1UL : 0UL) << 13)
            | ((clip.GroupId.HasValue ? 1UL : 0UL) << 14)
            | ((clip.FxEnabled ? 1UL : 0UL) << 15)
            | ((clip.IsViewLocked ? 1UL : 0UL) << 16);

        // Fold both halves: the low 32 bits alone are 0 for 1.0, 2.0, 0.5, ... so most speed changes
        // would otherwise go unnoticed.
        long speedBits = BitConverter.DoubleToInt64Bits(clip.Speed);

        Clip? resolvedTpl = clip.TemplateClipId != null ? ClipTemplates.Resolve(clip) : null;
        uint h2 =
            (uint)clip.SourceIn
            ^ (uint)(speedBits ^ (speedBits >> 32))
            ^ (uint)(clip.Asset?.Id ?? 0)
            ^ ((uint)(clip.LinkId ?? 0) * 0x9E3779B9u)
            ^ ((uint)(clip.GroupId ?? 0) * 0x85EBCA6Bu)
            ^ ((uint)(clip.SharedTransform?.Id ?? 0) * 0x27D4EB2Fu)
            ^ ((uint)(clip.SharedTransform?.Effects?.ContentHash ?? 0) * 0x165667B1u) // the group's movement is part of how its members look: an edit of it must be visible (StateChange) on every member
            ^ ((uint)(clip.TemplateClipId ?? 0) * 0x517CC1B7u)
            ^ ((uint)(resolvedTpl?.Effects?.ContentHash ?? 0) * 0x9E3779B1u)
            ^ ((resolvedTpl?.FxEnabled ?? true) ? 0u : 0x3C6EF372u)
            ^ ((uint)(clip.Effects?.ContentHash ?? 0) * 0xC2B2AE35u); // an effect edit must be visible: no StateChange / undo step without it

        return packed | ((ulong)h2 << 32);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ComputeTransitionFingerprint(Transition tr)
    {
        ulong packed = (ulong)tr.Type | ((tr.IsSelected ? 1UL : 0UL) << 4);
        uint h2 =
            (uint)(tr.Asset?.Id ?? 0)
            ^ (uint)(tr.ClipLeft?.Id ?? 0)
            ^ (uint)((tr.ClipRight?.Id ?? 0) << 16);
        return packed | ((ulong)h2 << 32);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ComputeMarkerFingerprint(Marker m)
    {
        ulong packed = (ulong)m.Color | ((m.IsSelected ? 1UL : 0UL) << 4);
        uint nameHash = (uint)(m.Name?.GetHashCode(StringComparison.Ordinal) ?? 0);
        return packed | ((ulong)nameHash << 32);
    }
}
