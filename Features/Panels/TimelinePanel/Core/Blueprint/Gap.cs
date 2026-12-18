namespace SparkyEdit.TimelinePanel.Core;

using System;
using System.Collections.Generic;

public class Gap
{
    public static int GenerateNextId() => IdGenerator<Gap>.Next();

    private int _id = IdGenerator<Gap>.Next();
    public int Id
    {
        get => _id;
        init
        {
            _id = value;
            IdGenerator<Gap>.Track(value);
        }
    }

    public Track Track { get; set; } = null!;
    public int Start { get; set; }
    public int Duration { get; set; }
    public bool IsSelected { get; set; }

    public int End => Start + Duration;

    /// <summary>
    /// Gaps are derived from the clips (a fresh object per scan), so identity is the span they cover:
    /// same track, same start, same length.
    /// </summary>
    public bool Matches(Gap? other) =>
        other != null && ReferenceEquals(Track, other.Track) && Start == other.Start && Duration == other.Duration;
}

public interface IGapOperations
{
    IReadOnlyList<Gap> GetAll(Timeline? timeline = null);
    Gap? GetAt(Track track, int frame);

    /// <summary>Ripple deletes the gaps: everything after each gap shifts left by the gap's length (one undo step).</summary>
    void Delete(IReadOnlyList<Gap> gaps);

    /// <summary>
    /// Closes every gap on each of the given tracks, one track at a time: its clips slide left (in order, lengths
    /// unchanged) until none has empty space in front of it. Nothing ripples between tracks. Locked tracks are skipped (one undo step).
    /// </summary>
    void Close(IReadOnlyList<Track> tracks);

    // ---- Selection (UI only: never part of history) ----

    /// <summary>The selected gaps that still exist (a gap vanishes as soon as an edit fills or changes it).</summary>
    IReadOnlyList<Gap> GetSelected();
    bool IsSelected(Gap gap);

    /// <summary>Replaces the selection.</summary>
    void Select(IReadOnlyList<Gap> gaps);

    /// <summary>Adds to the selection (Shift).</summary>
    void Add(IReadOnlyList<Gap> gaps);

    /// <summary>Selects the gap, or deselects it when already selected (Ctrl).</summary>
    void Toggle(Gap gap);
    void Deselect();

    /// <summary>Raised whenever the set of selected gaps changes (the canvas redraws from it).</summary>
    event Action? SelectionChanged;
}
