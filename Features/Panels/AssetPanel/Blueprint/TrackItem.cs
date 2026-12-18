namespace SparkyEdit.AssetPanel;

using SparkyEdit.Tracking;

/// <summary>
/// A saved track as an entry of the asset panel. The panel's cards, selection, sorting, search and inline rename all work on <see cref="Asset"/>s, so a track shows up as one
/// (see <c>AssetPanelControl.SyncTrackCards</c>). It is only a view of the <see cref="TrackAsset"/> in the <see cref="TrackLibrary"/>, which stays the one place the track lives and is saved:
/// it is never in the media pool (nothing to import, process or save here) and it is never placed on the timeline as a clip. Dragging it onto a clip, or double clicking it, puts the track on
/// the clip like an effect instead (see <see cref="TrackLinkCommands"/>).
/// The id is the track's id made negative, so it can never meet the id of a real asset (those only grow from 1).
/// </summary>
public sealed class TrackItemAsset : Asset
{
    public TrackItemAsset(TrackAsset track)
    {
        Track = track;
        Id = -track.Id;
        Name = track.Name;
    }

    public override AssetType Type => AssetType.Track;

    public TrackAsset Track { get; }

    /// <summary>The card's tooltip.</summary>
    public string Describe()
    {
        int lost = 0;
        for (int i = 0; i < Track.FrameCount; i++)
        {
            if (Track.State[i] == SampleState.Lost)
                lost++;
        }

        string frames = $"{Track.GoodFrames} of {Track.FrameCount} frames tracked" + (lost > 0 ? $", {lost} lost" : string.Empty);
        return $"{Name}  (Track)\n{frames}\n\nDrag onto a clip on the timeline to make it follow this point, or double-click to use the selected clips.\nMove the pointer over the picture to preview the track on the video.";
    }
}
