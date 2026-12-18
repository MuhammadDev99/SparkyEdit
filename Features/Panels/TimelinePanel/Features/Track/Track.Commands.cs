using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;

namespace SparkyEdit.TimelinePanel.Features;

/// <summary>
/// Track commands. The parameterless per-track toggles act on the track under the pointer, or on the
/// targeted tracks when the pointer is not over a track; every one of them also has an overload taking the track
/// explicitly, for context menus (where the pointer is on the menu, not on the track).
/// </summary>
public class TrackCommands : ITrackCommands, ISingleton<TrackCommands>
{
    public static TrackCommands Instance { get; } = new();

    // ==========================================
    // PER-TRACK TOGGLES (hovered track, else targeted tracks)
    // ==========================================

    public void ToggleEnabled() =>
        Run("Could not toggle tracks", () => Toggle(ResolveTargets(), t => t.IsEnabled, TimelineEditor.Tracks.SetEnabled));

    public void ToggleLocked() =>
        Run("Could not lock tracks", () => Toggle(ResolveTargets(), t => t.IsLocked, TimelineEditor.Tracks.SetLocked));

    public void ToggleTargeted() =>
        Run("Could not target tracks", () => Toggle(ResolveTargets(), t => t.IsTargeted, TimelineEditor.Tracks.SetTargeted));

    public void ToggleSyncLocked() =>
        Run("Could not sync-lock tracks", () => Toggle(ResolveTargets(), t => t.IsSyncLocked, TimelineEditor.Tracks.SetSyncLocked));

    public void ToggleEnabled(Track track) =>
        Run("Could not toggle track", () => Toggle([track], t => t.IsEnabled, TimelineEditor.Tracks.SetEnabled));

    public void ToggleLocked(Track track) =>
        Run("Could not lock track", () => Toggle([track], t => t.IsLocked, TimelineEditor.Tracks.SetLocked));

    public void ToggleTargeted(Track track) =>
        Run("Could not target track", () => Toggle([track], t => t.IsTargeted, TimelineEditor.Tracks.SetTargeted));

    public void ToggleSyncLocked(Track track) =>
        Run("Could not sync-lock track", () => Toggle([track], t => t.IsSyncLocked, TimelineEditor.Tracks.SetSyncLocked));

    // ==========================================
    // GLOBAL TOGGLES (every track)
    // ==========================================

    public void ToggleAllEnabled() => Run("Could not toggle tracks", TimelineEditor.Tracks.ToggleAllEnabled);

    public void ToggleAllLocked() => Run("Could not lock tracks", TimelineEditor.Tracks.ToggleAllLocked);

    public void ToggleAllTargeted() => Run("Could not target tracks", TimelineEditor.Tracks.ToggleAllTargeted);

    public void ToggleAllSyncLocked() => Run("Could not sync-lock tracks", TimelineEditor.Tracks.ToggleAllSyncLocked);

    // ==========================================
    // MANAGEMENT
    // ==========================================

    /// <summary>
    /// Removes every clip and transition from the track under the pointer. Deliberately has no "targeted tracks"
    /// fallback: tracks are targeted by default, so that would silently wipe the whole timeline.
    /// </summary>
    public void Clear()
    {
        Run(
            "Could not clear track",
            () =>
            {
                if (TimelineHoverState.Instance.Current.Track?.Track is { } hovered)
                    ClearTrack(hovered);
            }
        );
    }

    public void Clear(Track track) => Run("Could not clear track", () => ClearTrack(track));

    /// <summary>
    /// Closes every gap on the track under the pointer: its clips slide left until none has empty space in front of
    /// it. Like Clear, deliberately has no "targeted tracks" fallback: tracks are targeted by default.
    /// </summary>
    public void CloseGaps()
    {
        Run(
            "Could not close gaps",
            () =>
            {
                if (TimelineHoverState.Instance.Current.Track?.Track is { } hovered)
                    CloseTrackGaps(hovered);
            }
        );
    }

    public void CloseGaps(Track track) => Run("Could not close gaps", () => CloseTrackGaps(track));

    // ==========================================
    // HELPERS
    // ==========================================

    private static void ClearTrack(Track track)
    {
        if (track.IsLocked)
            throw ClipErrors.TrackLocked(track.Label);

        TimelineEditor.Tracks.Clear([track]);
    }

    private static void CloseTrackGaps(Track track)
    {
        if (track.IsLocked)
            throw ClipErrors.TrackLocked(track.Label);

        TimelineEditor.Gaps.Close([track]);
    }

    /// <summary>The track under the pointer; when the pointer is not over a track, the targeted tracks.</summary>
    private static IReadOnlyList<Track> ResolveTargets()
    {
        if (TimelineHoverState.Instance.Current.Track?.Track is { } hovered)
            return [hovered];

        return TimelineEditor.Tracks.GetTargeted();
    }

    /// <summary>
    /// Same rule as the ToggleAll* operations and the clip toggles: if any of the tracks has the flag on, switch it
    /// off for all of them; otherwise switch it on for all of them.
    /// </summary>
    private static void Toggle(
        IReadOnlyList<Track> tracks,
        Func<Track, bool> isOn,
        Action<IReadOnlyList<Track>, bool> set
    )
    {
        if (tracks.Count == 0)
            return;

        bool anyOn = false;
        for (int i = 0; i < tracks.Count; i++)
        {
            if (isOn(tracks[i]))
            {
                anyOn = true;
                break;
            }
        }

        set(tracks, !anyOn);
    }

    private static void Run(string errorTitle, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            CommandFailure.Report(errorTitle, ex);
        }
    }
}
