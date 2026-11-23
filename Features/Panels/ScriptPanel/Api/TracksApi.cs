namespace SparkyEdit.ScriptPanel.Api;

using SparkyEdit.TimelinePanel.Core;
using System;
using System.Linq;

/// <summary>
/// Track switches. Tracks are numbered from 0 (T1, the bottom) upward; a track exists once a clip needs it.
/// A disabled track is not rendered and not heard; a locked track cannot be edited (clip edits on it are refused or skipped).
/// </summary>
public sealed class TracksApi
{
    internal TracksApi() { }

    public int Count => Ui.Run(() => TimelineApi.Active().Tracks.Count);

    /// <summary>Turns a whole track on or off (off = not rendered, not heard).</summary>
    public void SetEnabled(int track, bool enabled) => Ui.Run(() => TimelineEditor.Tracks.SetEnabled([Get(track)], enabled));

    /// <summary>Locks or unlocks a track.</summary>
    public void SetLocked(int track, bool locked) => Ui.Run(() => TimelineEditor.Tracks.SetLocked([Get(track)], locked));

    public bool IsEnabled(int track) => Ui.Run(() => Get(track).IsEnabled);

    public bool IsLocked(int track) => Ui.Run(() => Get(track).IsLocked);

    /// <summary>Deletes EVERY clip and transition on the track (a locked track is skipped).</summary>
    public void Clear(int track) => Ui.Run(() => TimelineEditor.Tracks.Clear([Get(track)]));

    private static Track Get(int index)
    {
        var tracks = TimelineApi.Active().Tracks;
        if (index < 0 || index >= tracks.Count)
            throw new ArgumentOutOfRangeException(nameof(index), $"There is no track {index}. Tracks 0 to {tracks.Count - 1} exist.");
        return tracks[index];
    }
}
