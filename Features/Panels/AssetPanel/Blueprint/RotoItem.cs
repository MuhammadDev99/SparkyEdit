namespace SparkyEdit.AssetPanel;

using SparkyEdit.RotoPanel;

/// <summary>
/// A saved roto effect as an entry of the asset panel (same idea as <see cref="TrackItemAsset"/>): cards, selection, sorting, search and inline rename all work on <see cref="Asset"/>s.
/// It is only a view of the <see cref="RotoAsset"/> in the <see cref="RotoLibrary"/>, which stays the one place the effect lives and is saved: never in the media pool, never placed as a clip.
/// Dragging it onto a clip of the SAME video, or double clicking it, puts the cutout on the clip like an effect (see <see cref="RotoLinkCommands"/>).
/// </summary>
public sealed class RotoItemAsset : Asset
{
    /// <summary>Offset that keeps the ids of roto cards apart from the ids of track cards (both are negative).</summary>
    public const int IdBase = 1_000_000_000;

    public RotoItemAsset(RotoAsset roto)
    {
        Roto = roto;
        Id = CardId(roto.Id);
        Name = roto.Name;
    }

    public static int CardId(int rotoId) => -(IdBase + rotoId);

    public override AssetType Type => AssetType.Roto;

    public RotoAsset Roto { get; }

    public string Describe()
    {
        return $"{Name}  (Roto effect)\n{Roto.CoveredFrames} frames rotoscoped\n\nDrag onto a clip of the same video on the timeline to cut it out, or double-click to use the selected clips.\nMove the pointer over the picture to preview the outline on the video.";
    }
}
