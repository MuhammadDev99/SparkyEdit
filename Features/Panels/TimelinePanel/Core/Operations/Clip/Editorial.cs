namespace SparkyEdit.TimelinePanel.Core;

using System;
using System.Collections.Generic;
using System.Linq;

public partial class ClipOperations
{
    /// <summary>
    /// 3-point Insert edit: splits any clip spanning <paramref name="frame"/> on <paramref name="trackIndex"/>,
    /// shifts all clips at or after <paramref name="frame"/> right by <paramref name="clip"/>'s duration,
    /// and places <paramref name="clip"/> at <paramref name="frame"/> inside a single undo scope.
    /// </summary>
    public void InsertAt(Clip clip, int trackIndex, int frame)
    {
        ArgumentNullException.ThrowIfNull(clip);
        if (trackIndex < 0)
            throw new ArgumentOutOfRangeException(nameof(trackIndex));
        if (frame < 0)
            throw ClipErrors.NegativeFrame(frame);

        using var _ = ChangeTracker.Track(label: "Insert Clip");

        Timeline tl = TimelineOperations.ActiveTimeline;
        Track track = tl.EnsureTrackExists(trackIndex);
        if (track.IsLocked)
            return;

        Clip? spanning = track.Clips.FirstOrDefault(c => c.Start < frame && c.End > frame);
        if (spanning != null)
            Split([new SplitClip(spanning, frame)]);

        foreach (Clip existing in track.Clips.Where(c => c.Start >= frame).OrderByDescending(c => c.Start))
            existing.Start += clip.Duration;

        clip.Start = frame;
        clip.Track = track;
        Add([clip]);
    }

    /// <summary>
    /// 3-point Overwrite edit: clears/trims/splits any clips overlapping [<paramref name="frame"/>, <paramref name="frame"/> + duration)
    /// on <paramref name="trackIndex"/> and places <paramref name="clip"/> at <paramref name="frame"/> inside a single undo scope.
    /// </summary>
    public void OverwriteAt(Clip clip, int trackIndex, int frame)
    {
        ArgumentNullException.ThrowIfNull(clip);
        if (trackIndex < 0)
            throw new ArgumentOutOfRangeException(nameof(trackIndex));
        if (frame < 0)
            throw ClipErrors.NegativeFrame(frame);

        using var _ = ChangeTracker.Track(label: "Overwrite Clip");

        Timeline tl = TimelineOperations.ActiveTimeline;
        Track track = tl.EnsureTrackExists(trackIndex);
        if (track.IsLocked)
            return;

        clip.Start = frame;
        clip.Track = track;
        Add([clip]);
    }
}
