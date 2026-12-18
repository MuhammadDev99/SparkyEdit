namespace SparkyEdit.TimelinePanel.Features;

using SparkyEdit.TimelinePanel.Core;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// Finds and removes the clips that use assets, in EVERY timeline of the project (the project's own sequence and all
/// nested sequences), not just the one on screen. Used by the asset panel before it deletes an asset that is in use.
/// A video's audio tracks count as the video (they are assets of their own, see <c>VideoAsset.AudioProjectItems</c>).
/// </summary>
public static class AssetUsage
{
    /// <summary>The asset ids that count as "these assets": the assets themselves plus the audio tracks of any video among them.</summary>
    private static HashSet<int> Ids(IReadOnlyList<SparkyEdit.AssetPanel.Asset> assets)
    {
        HashSet<int> ids = [];
        foreach (var asset in assets)
        {
            ids.Add(asset.Id);
            if (asset is SparkyEdit.AssetPanel.VideoAsset video)
            {
                foreach (var audio in video.AudioProjectItems)
                    ids.Add(audio.Id);
            }
        }

        return ids;
    }

    /// <summary>Every timeline of the project, the ones of sequences that are about to be deleted left out (they disappear with their sequence).</summary>
    private static List<Timeline> Timelines(IReadOnlyList<SparkyEdit.AssetPanel.Asset> beingDeleted)
    {
        HashSet<Timeline> doomed = [.. beingDeleted.OfType<SparkyEdit.AssetPanel.SequenceAsset>().Select(s => s.Timeline)];

        List<Timeline> all = [.. TimelineEditor.Timeline.GetAll()];
        foreach (var sequence in SparkyEdit.AssetPanel.Core.Instance.GetProjectItems().Sequences)
        {
            if (!all.Contains(sequence.Timeline))
                all.Add(sequence.Timeline);
        }

        all.RemoveAll(doomed.Contains);
        return all;
    }

    private static List<(Timeline Timeline, Clip Clip)> Find(IReadOnlyList<SparkyEdit.AssetPanel.Asset> assets)
    {
        HashSet<int> ids = Ids(assets);
        List<(Timeline, Clip)> found = [];
        foreach (Timeline timeline in Timelines(assets))
        {
            foreach (Clip clip in timeline.Clips)
            {
                if (clip.Asset != null && ids.Contains(clip.Asset.Id))
                    found.Add((timeline, clip));
            }
        }

        return found;
    }

    public static SparkyEdit.AssetPanel.AssetUsageInfo Describe(IReadOnlyList<SparkyEdit.AssetPanel.Asset> assets)
    {
        var found = Find(assets);
        List<string> names = [.. found.Select(f => f.Timeline.Name).Distinct()];
        return new SparkyEdit.AssetPanel.AssetUsageInfo(found.Count, names);
    }

    /// <summary>
    /// Deletes every clip that uses the assets, in all timelines (locked tracks included: the user confirmed). On the timeline on
    /// screen the removal goes through the change tracker so the view follows; the undo history is cleared afterwards, because
    /// undoing would bring back clips whose asset no longer exists.
    /// </summary>
    public static void RemoveClips(IReadOnlyList<SparkyEdit.AssetPanel.Asset> assets)
    {
        var found = Find(assets);
        if (found.Count == 0)
            return;

        foreach (var group in found.GroupBy(f => f.Timeline))
        {
            HashSet<Clip> doomed = [.. group.Select(f => f.Clip)];

            void Remove()
            {
                foreach (Track track in doomed.Select(c => c.Track).Distinct().ToList())
                {
                    track.Clips.RemoveAll(doomed.Contains);
                    ClipOperations.UpdateTransitionsForTrack(track);
                }
            }

            if (ReferenceEquals(group.Key, TimelineContext.Instance.ActiveTimeline))
            {
                using var _ = ChangeTracker.Track(group.Key, "Delete Asset Clips");
                Remove();
            }
            else
            {
                Remove();
            }
        }

        SparkyEdit.TimelinePanel.Core.History.Instance.ClearAll();
        TimelineContext.Instance.ActiveCanvas?.Invalidate();
    }
}
