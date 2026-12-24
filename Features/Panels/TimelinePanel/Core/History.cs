using System;
using System.Collections.Generic;

namespace SparkyEdit.TimelinePanel.Core;

/// <summary>
/// Linear undo/redo, one stack per timeline. See Blueprint/History.cs for the model and rules.
/// Access it as <c>History.Instance</c>. Only the <see cref="IHistory"/> surface is public:
/// recording (<c>Push</c>, <c>IsApplying</c>) is explicit on <see cref="IHistoryRecorder"/> and is
/// only reachable from <see cref="ChangeTracker"/>.
/// </summary>
public sealed class History : IHistory, IHistoryRecorder, ISingleton<History>
{
    public static History Instance { get; } = new();

    private sealed class TimelineStack
    {
        public readonly List<HistoryEntry> Entries = [];

        /// <summary>Number of applied entries: Entries[0..Cursor) are applied, the rest are redo.</summary>
        public int Cursor;

        /// <summary>Cursor value at the last save. Null when that position is no longer reachable.</summary>
        public int? Saved = 0;

        public long Bytes;
    }

    private readonly Dictionary<int, TimelineStack> _stacks = [];
    private int _suspendDepth;
    private bool _applying;

    private History() { }

    public event Action? Changed;

    // ------------------------------------------------------------------------------------
    // IHistory
    // ------------------------------------------------------------------------------------

    public bool Undo() => Apply(undo: true);

    public bool Redo() => Apply(undo: false);

    public bool CanUndo() => CanStep(undo: true);

    public bool CanRedo() => CanStep(undo: false);

    public string? UndoLabel => PeekEntry(undo: true)?.Label;

    public string? RedoLabel => PeekEntry(undo: false)?.Label;

    public void Clear(Timeline? timeline = null)
    {
        Timeline? target = timeline ?? TimelineOperations.ActiveTimelineOrNull;
        if (target == null)
            return;

        if (_stacks.Remove(target.Id))
            Changed?.Invoke();
    }

    public void ClearAll()
    {
        if (_stacks.Count == 0)
            return;

        _stacks.Clear();
        Changed?.Invoke();
    }

    public void MarkSaved(Timeline? timeline = null)
    {
        Timeline? target = timeline ?? TimelineOperations.ActiveTimelineOrNull;
        if (target == null)
            return;

        TimelineStack stack = GetOrCreate(target.Id);
        stack.Saved = stack.Cursor;
        Changed?.Invoke();
    }

    public bool IsDirty(Timeline? timeline = null)
    {
        Timeline? target = timeline ?? TimelineOperations.ActiveTimelineOrNull;
        if (target == null)
            return false;

        // No stack yet means nothing has been recorded since load: clean.
        if (!_stacks.TryGetValue(target.Id, out TimelineStack? stack))
            return false;

        return stack.Saved != stack.Cursor;
    }

    /// <summary>
    /// Skips recording while the returned scope is open (bulk loads, project open). The changes still
    /// emit a normal StateChange; they just never become undo steps. Scopes nest.
    /// Entries recorded earlier may no longer match the timeline afterwards; the integrity check
    /// then clears the stack instead of applying them.
    /// </summary>
    public IDisposable Suspend()
    {
        _suspendDepth++;
        return new SuspendScope(this);
    }

    private sealed class SuspendScope(History owner) : IDisposable
    {
        private History? _owner = owner;

        public void Dispose()
        {
            // Idempotent: a double Dispose must not unbalance the depth counter.
            if (_owner == null)
                return;
            _owner._suspendDepth--;
            _owner = null;
        }
    }

    // ------------------------------------------------------------------------------------
    // IHistoryRecorder (ChangeTracker only)
    // ------------------------------------------------------------------------------------

    bool IHistoryRecorder.IsApplying => _applying;

    bool IHistoryRecorder.IsRecording => !_applying && _suspendDepth == 0;

    void IHistoryRecorder.Push(HistoryEntry entry)
    {
        if (entry.IsEmpty || _applying || _suspendDepth > 0)
            return;

        TimelineStack stack = GetOrCreate(entry.TimelineId);

        // Typing: a run of keystrokes in a Text box is one undo step, not one per letter
        if (TryMergeTextTyping(stack, entry))
        {
            Changed?.Invoke();
            return;
        }

        // Linear history: recording a new entry drops the redo tail.
        if (stack.Cursor < stack.Entries.Count)
        {
            for (int i = stack.Cursor; i < stack.Entries.Count; i++)
                stack.Bytes -= stack.Entries[i].ApproxBytes;
            stack.Entries.RemoveRange(stack.Cursor, stack.Entries.Count - stack.Cursor);

            // The saved position lay inside the dropped tail: it can never be reached again.
            if (stack.Saved > stack.Cursor)
                stack.Saved = null;
        }

        stack.Entries.Add(entry);
        stack.Cursor++;
        _lastTyping = IsTextTyping(entry) ? entry : null;
        _lastTypingTicks = Environment.TickCount64;
        stack.Bytes += entry.ApproxBytes;

        Trim(stack);
        Changed?.Invoke();
    }

    private HistoryEntry? _lastTyping;
    private long _lastTypingTicks;

    private static bool IsTextTyping(HistoryEntry e) =>
        e.Label == "Edit Text" && e.TextEdits.Count > 0 && e.Transitions.Count == 0 && e.Markers.Count == 0 && e.Tracks.Count == 0 && e.SpanEdits.Count == 0 && e.SharedTransformEdits.Count == 0 && e.TimelineBefore is null;

    /// <summary>Folds a text-only keystroke entry into the previous one when it is the same texts and came right after (the first keystroke's entry also holds the copy of a shared text, which stays).</summary>
    private bool TryMergeTextTyping(TimelineStack stack, HistoryEntry entry)
    {
        HistoryEntry? prev = _lastTyping;
        if (prev == null || !IsTextTyping(entry) || entry.Clips.Count > 0)
            return false;
        if (stack.Cursor != stack.Entries.Count || stack.Cursor == 0 || !ReferenceEquals(stack.Entries[stack.Cursor - 1], prev))
            return false;
        if (stack.Saved == stack.Cursor || prev.TimelineId != entry.TimelineId || Environment.TickCount64 - _lastTypingTicks > 1500)
            return false;
        if (prev.TextEdits.Count != entry.TextEdits.Count)
            return false;

        List<TextContentChange> merged = [];
        foreach (TextContentChange p in prev.TextEdits)
        {
            bool found = false;
            foreach (TextContentChange n in entry.TextEdits)
            {
                if (!ReferenceEquals(n.Asset, p.Asset))
                    continue;
                merged.Add(p with { AfterText = n.AfterText, AfterName = n.AfterName, AfterSpans = n.AfterSpans });
                found = true;
                break;
            }
            if (!found)
                return false;
        }

        var combined = new HistoryEntry
        {
            Label = prev.Label,
            TimelineId = prev.TimelineId,
            Clips = prev.Clips,
            Transitions = prev.Transitions,
            Markers = prev.Markers,
            Tracks = prev.Tracks,
            SpanEdits = prev.SpanEdits,
            TextEdits = merged,
            TimelineBefore = prev.TimelineBefore,
            TimelineAfter = prev.TimelineAfter,
            ApproxBytes = prev.ApproxBytes,
        };
        stack.Entries[stack.Cursor - 1] = combined;
        _lastTyping = combined;
        _lastTypingTicks = Environment.TickCount64;
        return true;
    }

    /// <summary>Drops the oldest entries past the entry / byte budget. Always keeps the newest one.</summary>
    private static void Trim(TimelineStack stack)
    {
        int remove = 0;
        long bytes = stack.Bytes;
        int count = stack.Entries.Count;

        while (
            count - remove > 1
            && (count - remove > HistoryLimits.MaxEntries || bytes > HistoryLimits.MaxBytes)
        )
        {
            bytes -= stack.Entries[remove].ApproxBytes;
            remove++;
        }

        if (remove == 0)
            return;

        stack.Entries.RemoveRange(0, remove);
        stack.Bytes = bytes;
        stack.Cursor -= remove;

        if (stack.Saved.HasValue)
        {
            int saved = stack.Saved.Value - remove;
            stack.Saved = saved < 0 ? null : saved;
        }
    }

    // ------------------------------------------------------------------------------------
    // Stack helpers
    // ------------------------------------------------------------------------------------

    private TimelineStack GetOrCreate(int timelineId)
    {
        if (!_stacks.TryGetValue(timelineId, out TimelineStack? stack))
        {
            stack = new TimelineStack();
            _stacks[timelineId] = stack;
        }
        return stack;
    }

    private HistoryEntry? PeekEntry(bool undo)
    {
        Timeline? timeline = TimelineOperations.ActiveTimelineOrNull;
        if (timeline == null || !_stacks.TryGetValue(timeline.Id, out TimelineStack? stack))
            return null;

        int index = undo ? stack.Cursor - 1 : stack.Cursor;
        return index >= 0 && index < stack.Entries.Count ? stack.Entries[index] : null;
    }

    private bool CanStep(bool undo) =>
        !_applying && !ChangeTracker.IsInTransaction && PeekEntry(undo) != null;

    // ------------------------------------------------------------------------------------
    // Apply (Undo = apply the Before side, Redo = apply the After side)
    // ------------------------------------------------------------------------------------

    private bool Apply(bool undo)
    {
        // Preconditions: no re-entrancy, no open tracker transaction.
        // (The "no active interaction session" precondition is enforced by the command layer.)
        if (_applying || ChangeTracker.IsInTransaction)
            return false;

        Timeline? timeline = TimelineOperations.ActiveTimelineOrNull;
        if (timeline == null || !_stacks.TryGetValue(timeline.Id, out TimelineStack? stack))
            return false;

        int index = undo ? stack.Cursor - 1 : stack.Cursor;
        if (index < 0 || index >= stack.Entries.Count)
            return false;

        HistoryEntry entry = stack.Entries[index];
        _lastTyping = null;

        // Phase 1: read-only. Verify the live timeline is exactly the state this entry expects.
        if (entry.TimelineId != timeline.Id || !VerifyIntegrity(entry, timeline, undo))
        {
            SparkyLogger.Log($"'{entry.Label}' no longer matches the timeline; history cleared.", "History", "Timeline");
            Clear(timeline);
            return false;
        }

        // Phase 2: mutate only. Nothing below can legitimately fail, because phase 1 already
        // validated every reference and track index.
        _applying = true;
        try
        {
            using (ChangeTracker.Track(timeline))
            {
                Mutate(entry, timeline, undo);
            }
        }
        catch
        {
            // A half-applied entry cannot be trusted; drop the stack and let the caller report it.
            _stacks.Remove(timeline.Id);
            Changed?.Invoke();
            throw;
        }
        finally
        {
            _applying = false;
        }

        stack.Cursor += undo ? -1 : 1;
        Changed?.Invoke();
        return true;
    }

    private static readonly TrackData DefaultTrackData = new(
        IsEnabled: true,
        IsLocked: false,
        IsTargeted: true,
        IsSyncLocked: true
    );

    private static TrackData ReadTrack(Track track) =>
        new(track.IsEnabled, track.IsLocked, track.IsTargeted, track.IsSyncLocked);

    private static ClipData ReadClip(Clip clip) =>
        new(
            clip.Track.Index,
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

    private static TransitionData ReadTransition(Transition tr) =>
        new(tr.ClipLeft, tr.ClipRight, tr.LeftDuration, tr.RightDuration, tr.Settings, tr.BakedSceneJson);

    private static MarkerData ReadMarker(Marker m) => new(m.Start, m.Name, m.Color);

    private static TimelineData ReadTimeline(Timeline t) =>
        new(t.FrameRate, t.Width, t.Height, t.Name, t.WorkAreaIn, t.WorkAreaOut);

    // ------------------------------------------------------------------------------------
    // Phase 1: integrity check (EDIT fields only; selection / playhead / tool never compared)
    // ------------------------------------------------------------------------------------

    private static bool VerifyIntegrity(HistoryEntry entry, Timeline timeline, bool undo)
    {
        // Membership sets, built once. Reference equality: the entities do not override Equals.
        HashSet<Clip> liveClips = [];
        HashSet<Transition> liveTransitions = [];
        for (int t = 0; t < timeline.Tracks.Count; t++)
        {
            Track track = timeline.Tracks[t];
            for (int i = 0; i < track.Clips.Count; i++)
            {
                liveClips.Add(track.Clips[i]);
            }
            for (int i = 0; i < track.Transitions.Count; i++)
                liveTransitions.Add(track.Transitions[i]);
        }
        HashSet<Marker> liveMarkers = [.. timeline.Markers];

        // A text whose words were edited must still say what the entry expects
        foreach (TextContentChange e in entry.TextEdits)
        {
            string expected = undo ? e.AfterText : e.BeforeText;
            if (!string.Equals(e.Asset.Text, expected, StringComparison.Ordinal))
                return false;
        }

        // A text whose spans were edited must still look the way the entry expects
        foreach (TextSpansChange e in entry.SpanEdits)
        {
            var expected = undo ? e.After : e.Before;
            if (global::SparkyEdit.AssetPanel.TextSpans.Key(e.Asset.Spans) != global::SparkyEdit.AssetPanel.TextSpans.Key(expected))
                return false;
        }

        // A shared transform whose movement was edited must still hold the parameters the entry expects
        foreach (SharedTransformChange e in entry.SharedTransformEdits)
        {
            ClipEffects? expected = undo ? e.After : e.Before;
            if (!EqualityComparer<ClipEffects?>.Default.Equals(e.Asset.Effects, expected) || e.Asset.PivotMode != (undo ? e.PivotAfter : e.PivotBefore))
                return false;
        }

        // The live state must equal the side OPPOSITE to the one we are about to apply.
        foreach (var c in entry.Clips)
        {
            ClipData? expected = undo ? c.After : c.Before;
            ClipData? target = undo ? c.Before : c.After;

            if (expected is null)
            {
                if (liveClips.Contains(c.Entity))
                    return false;
            }
            else
            {
                if (!liveClips.Contains(c.Entity) || ReadClip(c.Entity) != expected.Value)
                    return false;
            }

            if (target is not null && !IsValidTrackIndex(target.Value.TrackIndex))
                return false;
        }

        foreach (var c in entry.Transitions)
        {
            TransitionData? expected = undo ? c.After : c.Before;
            if (expected is null)
            {
                if (liveTransitions.Contains(c.Entity))
                    return false;
            }
            else
            {
                if (
                    !liveTransitions.Contains(c.Entity)
                    || ReadTransition(c.Entity) != expected.Value
                )
                    return false;
            }
        }

        foreach (var c in entry.Markers)
        {
            MarkerData? expected = undo ? c.After : c.Before;
            if (expected is null)
            {
                if (liveMarkers.Contains(c.Entity))
                    return false;
            }
            else
            {
                if (!liveMarkers.Contains(c.Entity) || ReadMarker(c.Entity) != expected.Value)
                    return false;
            }
        }

        foreach (TrackChange tc in entry.Tracks)
        {
            if (!IsValidTrackIndex(tc.Index))
                return false;

            // A track that does not exist is equivalent to a default one (that is what a
            // re-created track looks like).
            TrackData live =
                tc.Index < timeline.Tracks.Count
                    ? ReadTrack(timeline.Tracks[tc.Index])
                    : DefaultTrackData;
            if (live != (undo ? tc.After : tc.Before))
                return false;
        }

        if (entry.TimelineBefore is not null && entry.TimelineAfter is not null)
        {
            TimelineData expected = undo ? entry.TimelineAfter.Value : entry.TimelineBefore.Value;
            if (ReadTimeline(timeline) != expected)
                return false;
        }

        return true;
    }

    private static bool IsValidTrackIndex(int index) => index >= 0 && index < Limits.TrackCount;

    // ------------------------------------------------------------------------------------
    // Phase 2: mutation
    // ------------------------------------------------------------------------------------

    private static void Mutate(HistoryEntry entry, Timeline timeline, bool undo)
    {
        // 0a. Words of a text (edited in place on the asset): the words first, then the looks of the parts that followed the letters, then the automatic name
        foreach (TextContentChange e in entry.TextEdits)
        {
            e.Asset.Text = undo ? e.BeforeText : e.AfterText;
            e.Asset.Spans = undo ? e.BeforeSpans : e.AfterSpans;
            e.Asset.Name = undo ? e.BeforeName : e.AfterName;
            global::SparkyEdit.AssetPanel.Core.Instance.NotifyTextChanged(e.Asset);
        }

        // 0b. Looks of parts of a text (edited in place on the asset)
        foreach (TextSpansChange e in entry.SpanEdits)
        {
            e.Asset.Spans = undo ? e.Before : e.After;
            global::SparkyEdit.AssetPanel.Core.Instance.NotifyTextChanged(e.Asset);
        }

        // 0c. Movement of a shared transform (edited in place on the asset)
        foreach (SharedTransformChange e in entry.SharedTransformEdits)
        {
            e.Asset.Effects = undo ? e.Before : e.After;
            e.Asset.PivotMode = undo ? e.PivotBefore : e.PivotAfter;
            global::SparkyEdit.AssetPanel.Core.Instance.NotifySharedTransformChanged(e.Asset);
        }

        // 1. Make sure every track we are about to write to exists.
        foreach (var c in entry.Clips)
        {
            ClipData? target = undo ? c.Before : c.After;
            if (target is not null)
                timeline.EnsureTrackExists(target.Value.TrackIndex);
        }
        foreach (TrackChange tc in entry.Tracks)
        {
            TrackData target = undo ? tc.Before : tc.After;
            if (tc.Index < timeline.Tracks.Count || target != DefaultTrackData)
                timeline.EnsureTrackExists(tc.Index);
        }

        // 2. Detach every touched transition from the track it currently lives on. This has to
        //    happen before any clip moves, because Transition.Track is derived from its clips.
        foreach (var c in entry.Transitions)
            c.Entity.Track?.Transitions.Remove(c.Entity);

        // 3. Remove every touched clip that is currently live, as one set per track.
        HashSet<Clip> moving = [];
        HashSet<Track> dirtyTracks = [];
        foreach (var c in entry.Clips)
        {
            ClipData? expected = undo ? c.After : c.Before;
            if (expected is null)
                continue;

            moving.Add(c.Entity);
            dirtyTracks.Add(c.Entity.Track);
        }
        foreach (Track track in dirtyTracks)
            track.Clips.RemoveAll(moving.Contains);

        // 4. Write the target values and reinsert. Lock checks and overlap validation are skipped on
        //    purpose: the target state was valid when it was recorded.
        foreach (var c in entry.Clips)
        {
            ClipData? target = undo ? c.Before : c.After;
            if (target is null)
                continue;

            ClipData d = target.Value;
            Clip clip = c.Entity;
            Track track = timeline.Tracks[d.TrackIndex];

            clip.Start = d.Start;
            clip.Duration = d.Duration;
            clip.SourceIn = d.SourceIn;
            clip.Speed = d.Speed;
            clip.IsReversed = d.IsReversed;
            clip.IsEnabled = d.IsEnabled;
            clip.FxEnabled = d.FxEnabled;
            clip.Color = d.Color;
            clip.LinkId = d.LinkId;
            clip.GroupId = d.GroupId;
            clip.Asset = d.Asset;
            clip.Effects = d.Effects;
            clip.IsViewLocked = d.IsViewLocked;
            clip.SharedTransform = d.SharedTransform;
            clip.TemplateClipId = d.TemplateClipId;
            // SelectType is deliberately never touched.

            clip.Track = track;
            track.Clips.Add(clip);
            dirtyTracks.Add(track);
        }

        ClipTemplates.NotifyStructureChanged();

        foreach (Track track in dirtyTracks)
        {
            if (track.Clips.Count > 1)
                track.Clips.Sort(CompareClips);
        }

        // 5. Restore transitions exactly as recorded (UpdateTransitionsForTrack is NOT called: it
        //    would re-validate and could drop or alter what the entry says it should be).
        HashSet<Track> dirtyTransitionTracks = [.. dirtyTracks];
        foreach (var c in entry.Transitions)
        {
            TransitionData? target = undo ? c.Before : c.After;
            if (target is null)
                continue;

            TransitionData d = target.Value;
            Transition tr = c.Entity;
            tr.ClipLeft = d.ClipLeft;
            tr.ClipRight = d.ClipRight;
            tr.LeftDuration = d.LeftDuration;
            tr.RightDuration = d.RightDuration;
            tr.Settings = d.Settings;
            tr.BakedSceneJson = d.BakedSceneJson;
            // IsSelected is deliberately never touched.

            Track? owner = tr.Track;
            if (owner == null)
                continue;

            if (!owner.Transitions.Contains(tr))
                owner.Transitions.Add(tr);
            dirtyTransitionTracks.Add(owner);
        }

        // Clips that moved can change the order of transitions that were not part of the entry.
        foreach (Track track in dirtyTransitionTracks)
        {
            if (track.Transitions.Count > 1)
                track.Transitions.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        }

        // 6. Markers.
        if (entry.Markers.Count > 0)
        {
            HashSet<Marker> removed = [];
            foreach (var c in entry.Markers)
            {
                MarkerData? target = undo ? c.Before : c.After;
                if (target is null)
                {
                    removed.Add(c.Entity);
                    continue;
                }

                MarkerData d = target.Value;
                Marker m = c.Entity;
                m.Start = d.Start;
                m.Name = d.Name;
                m.Color = d.Color;
                // IsSelected is deliberately never touched.

                if (!timeline.Markers.Contains(m))
                    timeline.Markers.Add(m);
            }

            if (removed.Count > 0)
                timeline.Markers.RemoveAll(removed.Contains);

            // Markers are kept in time order so a re-added marker lands where it belongs.
            timeline.Markers.Sort(static (a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.Id.CompareTo(b.Id));
        }

        // 7. Track flags.
        foreach (TrackChange tc in entry.Tracks)
        {
            if (tc.Index >= timeline.Tracks.Count)
                continue; // target is the default state of a track that does not exist

            TrackData d = undo ? tc.Before : tc.After;
            Track track = timeline.Tracks[tc.Index];
            track.IsEnabled = d.IsEnabled;
            track.IsLocked = d.IsLocked;
            track.IsTargeted = d.IsTargeted;
            track.IsSyncLocked = d.IsSyncLocked;
        }

        // 8. Timeline-level edit state (playhead, tool and snapping are not part of history).
        if (entry.TimelineBefore is not null && entry.TimelineAfter is not null)
        {
            TimelineData d = undo ? entry.TimelineBefore.Value : entry.TimelineAfter.Value;
            timeline.FrameRate = d.FrameRate;
            timeline.Width = d.Width;
            timeline.Height = d.Height;
            timeline.Name = d.Name;
            timeline.WorkAreaIn = d.WorkAreaIn;
            timeline.WorkAreaOut = d.WorkAreaOut;
        }

        // 9. Closing the ChangeTracker scope prunes empty trailing tracks and emits one StateChange.
    }

    private static int CompareClips(Clip a, Clip b)
    {
        int c = a.Start.CompareTo(b.Start);
        if (c != 0)
            return c;
        c = a.End.CompareTo(b.End);
        return c != 0 ? c : a.Id.CompareTo(b.Id);
    }
}
