namespace SparkyEdit.TimelinePanel.Core;

using System;
using System.Collections.Generic;

/// <summary>
/// An edit point that can be deleted ("uncut"): the touching clips <see cref="Left"/> and <see cref="Right"/> are the
/// two halves of one clip that was split and never moved, slipped, stretched or changed since, so joining them gives
/// back exactly the clip that was cut. Like gaps, cuts are derived from the clips (a fresh object per scan), so the
/// identity of a cut is the pair of clips it joins.
/// </summary>
public class Cut
{
    public Clip Left { get; init; } = null!;
    public Clip Right { get; init; } = null!;

    public Track Track => Left.Track;

    /// <summary>The frame of the edit point (where <see cref="Left"/> ends and <see cref="Right"/> starts).</summary>
    public int Frame => Left.End;

    public bool IsSelected { get; set; }

    public bool Matches(Cut? other) =>
        other != null && ReferenceEquals(Left, other.Left) && ReferenceEquals(Right, other.Right);
}

public interface ICutOperations
{
    /// <summary>Every deletable cut on the unlocked tracks of the timeline.</summary>
    IReadOnlyList<Cut> GetAll(Timeline? timeline = null);

    /// <summary>
    /// The deletable cut at the given edge of the clip (Head: the cut with the clip before it, Tail: the cut with
    /// the clip after it); null when there is no such cut or it cannot be deleted.
    /// </summary>
    Cut? GetAt(Clip clip, ClipEdge edge);

    /// <summary>True when the two clips are the two halves of one split clip that can be joined again.</summary>
    bool CanDelete(Clip left, Clip right);

    /// <summary>
    /// Deletes the cuts: each pair of clips becomes the one clip it was split from (the left clip grows over the right
    /// one, which is removed). Nothing moves and nothing ripples (one undo step).
    /// </summary>
    void Delete(IReadOnlyList<Cut> cuts);

    // ---- Selection (UI only: never part of history) ----

    /// <summary>The selected cuts that still exist and can still be deleted (an edit can change or remove a cut).</summary>
    IReadOnlyList<Cut> GetSelected();
    bool IsSelected(Cut cut);

    /// <summary>Replaces the selection.</summary>
    void Select(IReadOnlyList<Cut> cuts);

    /// <summary>Adds to the selection (Shift).</summary>
    void Add(IReadOnlyList<Cut> cuts);

    /// <summary>Selects the cut, or deselects it when already selected (Ctrl).</summary>
    void Toggle(Cut cut);
    void Deselect();

    /// <summary>Raised whenever the set of selected cuts changes (the canvas redraws from it).</summary>
    event Action? SelectionChanged;
}
