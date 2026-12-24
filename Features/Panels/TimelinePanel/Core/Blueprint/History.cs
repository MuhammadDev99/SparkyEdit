namespace SparkyEdit.TimelinePanel.Core;

using SparkyEdit.AssetPanel;
using System;
using System.Collections.Generic;

// ==========================================================================================
// HISTORY BLUEPRINT
//
// Model: state-delta history. One ChangeTracker transaction == one HistoryEntry.
// Every entry stores Before/After values per changed entity, so undo and redo share a
// single apply path (apply the Before side or the After side).
//
// Rules this blueprint relies on:
//   1. History records EDIT state only. Selection, playhead, tool and snapping never create
//      an entry. Selection is excluded completely: it is never recorded and never touched
//      by Undo/Redo, so it stays exactly as the user left it.
//   2. Entities are referenced by instance. Undoing a delete reinserts the SAME Clip object,
//      so Id, Asset and Transition.ClipLeft/ClipRight stay valid and no ids are burned.
//   3. Tracks are referenced by INDEX. Track objects are auto-pruned and recreated with new
//      ids, so undo re-resolves them with Timeline.EnsureTrackExists(index).
//   4. Undo/Redo run inside a tracked scope with recording suppressed, so they emit a normal
//      StateChange and SyncManager / canvas / headers update with no extra UI code.
//   5. History is linear. Recording a new entry while redo entries exist truncates them.
// ==========================================================================================

public static class HistoryLimits
{
    public const int MaxEntries = 1_000;
    public const long MaxBytes = 128L * 1024 * 1024; // oldest entries are dropped past this
}

// ------------------------------------------------------------------------------------------
// 1. VALUE SNAPSHOTS (immutable, no object references except where identity matters)
//    Fields NOT listed here are init-only on the entity and kept by instance:
//    Clip.Type, Transition.Type, Transition.Asset. (Clip.Asset is in ClipData: a sequence clip can get its own copy.)
// ------------------------------------------------------------------------------------------

public readonly record struct ClipData(
    int TrackIndex,
    int Start,
    int Duration,
    int SourceIn,
    double Speed,
    bool IsReversed,
    bool IsEnabled,
    bool FxEnabled,
    LabelColor? Color,
    int? LinkId,
    int? GroupId,
    Asset? Asset, // changes only when a sequence clip is made unique (see ClipOperations.MakeSequencesUnique)
    ClipEffects? Effects, // immutable, held by reference; compared structurally
    bool IsViewLocked = false,
    SharedTransformAsset? SharedTransform = null, // the shared transform the clip moves with (held by reference)
    int? TemplateClipId = null // the template clip whose effects this clip inherits live
); // deliberately no SelectType

public readonly record struct TransitionData(
    Clip? ClipLeft,
    Clip? ClipRight,
    int LeftDuration,
    int RightDuration,
    TransitionSettings? Settings, // immutable, compared by value
    string? BakedSceneJson = null // Stage 11: baked 3D mini-scene JSON (null for non-scene transitions)
); // deliberately no IsSelected

public readonly record struct MarkerData(int Start, string Name, LabelColor Color);
// deliberately no IsSelected

/// <summary>The part-of-the-text looks (spans) of a <see cref="TextAsset"/> before / after an edit: the asset is edited in place, so its change is recorded by value here (the spans are immutable).</summary>
public readonly record struct TextSpansChange(TextAsset Asset, IReadOnlyList<TextSpan> Before, IReadOnlyList<TextSpan> After);

/// <summary>The words of a <see cref="TextAsset"/> before / after an edit (with its automatic name and the looks of the parts, which follow the letters): the asset is edited in place, so the change is recorded by value here.</summary>
public readonly record struct TextContentChange(
    TextAsset Asset,
    string BeforeText,
    string AfterText,
    string BeforeName,
    string AfterName,
    IReadOnlyList<TextSpan> BeforeSpans,
    IReadOnlyList<TextSpan> AfterSpans
);

/// <summary>The Transform parameters of a <see cref="SharedTransformAsset"/> before / after an edit: the asset is edited in place, so the change is recorded by value here (ClipEffects is immutable).</summary>
public readonly record struct SharedTransformChange(SharedTransformAsset Asset, ClipEffects? Before, ClipEffects? After, SharedPivotMode PivotBefore = SharedPivotMode.Median, SharedPivotMode PivotAfter = SharedPivotMode.Median);

public readonly record struct TrackData(
    bool IsEnabled,
    bool IsLocked,
    bool IsTargeted,
    bool IsSyncLocked
);

public readonly record struct TimelineData(
    FrameRate FrameRate,
    int Width,
    int Height,
    string Name,
    int? WorkAreaIn,
    int? WorkAreaOut
); // deliberately no PlayheadPosition

// ------------------------------------------------------------------------------------------
// 2. CHANGE SHAPE
//    Before == null            -> entity was added
//    After  == null            -> entity was deleted
//    both present              -> entity was updated
//    Inverting a change = swapping Before and After.
// ------------------------------------------------------------------------------------------

public readonly record struct Change<TEntity, TData>(TEntity Entity, TData? Before, TData? After)
    where TData : struct
{
    public bool IsAdded => Before is null && After is not null;
    public bool IsDeleted => Before is not null && After is null;
    public bool IsUpdated => Before is not null && After is not null;
}

/// <summary>
/// Flag changes on a track that exists both before and after the transaction.
/// Tracks created by auto-expand or removed by auto-prune are NOT recorded: they are derived
/// again when clips are restored (EnsureTrackExists) and when the apply scope ends (Prune).
/// </summary>
public readonly record struct TrackChange(int Index, TrackData Before, TrackData After);

// ------------------------------------------------------------------------------------------
// 3. ENTRY (one undo step)
// ------------------------------------------------------------------------------------------

public sealed class HistoryEntry
{
    public required string Label { get; init; } // "Ripple Delete", "Move Clips", ...
    public required int TimelineId { get; init; }

    public IReadOnlyList<Change<Clip, ClipData>> Clips { get; init; } = [];
    public IReadOnlyList<Change<Transition, TransitionData>> Transitions { get; init; } = [];
    public IReadOnlyList<Change<Marker, MarkerData>> Markers { get; init; } = [];
    public IReadOnlyList<TrackChange> Tracks { get; init; } = [];
    public IReadOnlyList<TextSpansChange> SpanEdits { get; init; } = [];
    public IReadOnlyList<TextContentChange> TextEdits { get; init; } = [];
    public IReadOnlyList<SharedTransformChange> SharedTransformEdits { get; init; } = [];

    public TimelineData? TimelineBefore { get; init; }
    public TimelineData? TimelineAfter { get; init; }

    /// <summary>Estimated size, used for the MaxBytes budget.</summary>
    public long ApproxBytes { get; init; }

    public bool IsEmpty =>
        Clips.Count == 0
        && Transitions.Count == 0
        && Markers.Count == 0
        && Tracks.Count == 0
        && SpanEdits.Count == 0
        && TextEdits.Count == 0
        && SharedTransformEdits.Count == 0
        && TimelineBefore is null;
}

// ------------------------------------------------------------------------------------------
// 4. PUBLIC CONTRACT (implemented by History; reach it through History.Instance)
// ------------------------------------------------------------------------------------------

public interface IHistory
{
    /// <summary>Reverts the newest entry of the active timeline. False if nothing to undo or not allowed right now.</summary>
    bool Undo();

    /// <summary>Re-applies the most recently undone entry. False if nothing to redo or not allowed right now.</summary>
    bool Redo();

    bool CanUndo();
    bool CanRedo();

    /// <summary>Label of the entry Undo/Redo would act on, for menu text ("Undo Ripple Delete").</summary>
    string? UndoLabel { get; }
    string? RedoLabel { get; }

    /// <summary>Drops all entries of a timeline (project close, timeline deleted).</summary>
    void Clear(Timeline? timeline = null);

    /// <summary>Drops the entries of every timeline (project open / new project).</summary>
    void ClearAll();

    /// <summary>Remembers the current position as the saved state. IsDirty compares against it.</summary>
    void MarkSaved(Timeline? timeline = null);
    bool IsDirty(Timeline? timeline = null);

    /// <summary>
    /// Skips recording while the returned scope is open (bulk loads, project open). The changes still
    /// emit a normal StateChange; they just never become undo steps. Scopes nest.
    /// </summary>
    IDisposable Suspend();

    /// <summary>Raised after push, undo, redo, clear or trim, so UI can refresh menus.</summary>
    event Action? Changed;
}

// ------------------------------------------------------------------------------------------
// 5. INTERNAL CONTRACT WITH ChangeTracker
//    ChangeTracker builds the entry at EndTransaction and hands it over. It never reads
//    history state itself.
// ------------------------------------------------------------------------------------------

internal interface IHistoryRecorder
{
    /// <summary>True while Undo/Redo is applying a patch. ChangeTracker must not record then.</summary>
    bool IsApplying { get; }

    /// <summary>False while applying or while a Suspend() scope is open. Sampled once per transaction.</summary>
    bool IsRecording { get; }

    /// <summary>Pushes an entry onto the timeline's stack and truncates its redo tail.</summary>
    void Push(HistoryEntry entry);
}

// ------------------------------------------------------------------------------------------
// 6. APPLY ALGORITHM (Undo = apply Before, Redo = apply After)
//
//   Preconditions: ChangeTracker depth == 0, no active interaction session.
//
//   1. Integrity check: live state of every touched entity must equal the entry's opposite
//      side. Compare EDIT fields only (ClipData / TransitionData / MarkerData), NOT the existing
//      ComputeXFingerprint methods: those include SelectType / IsSelected, so a selection change
//      made after the edit would falsely fail the check.
//      On mismatch: Clear(), notify, return false.
//   2. Open a tracked scope with recording suppressed.
//   3. Ensure tracks exist for every TrackIndex referenced (EnsureTrackExists).
//   4. Remove all added/deleted/updated clips from their current tracks as one set.
//   5. Write the target values, reinsert into target tracks, sort each affected track once.
//      Skip lock checks and overlap validation (the target state was valid by construction).
//   6. Restore transitions from the entry as recorded. Do NOT call UpdateTransitionsForTrack.
//   7. Restore markers, track flags and TimelineData.
//   8. Never read or write SelectType / IsSelected.
//   9. Close the scope: the tracker prunes empty tracks and emits one StateChange.
//  10. Move the stack cursor, raise Changed.
//
// RECORDING (at ChangeTracker.EndTransaction, only when not IsApplying):
//   - Capture a parallel ClipData[] "before" array at BeginTransaction (alongside _clipSlots).
//   - Build the entry from the existing added/updated/deleted lists, but decide "updated"
//     with an EDIT-ONLY comparison (ignore SelectType / IsSelected / playhead).
//   - If the entry IsEmpty, push nothing.
//   - Label: the outermost scope wins. Command layer opens ChangeTracker.Track(label: "...");
//     operations called directly fall back to a default label per operation.
// ------------------------------------------------------------------------------------------