namespace SparkyEdit.AssetPanel;

using System;

/// <summary>
/// GIF support in one place. A GIF is imported as a VIDEO asset: the cache job conforms it to a constant frame rate H.265/H.264 mp4
/// (transparency flattened onto black), because the decoder (VideoDecoder.dll) only decodes hardware formats. That mp4 is the
/// asset's "original" for playback AND export (see LayerDecoder.OriginalPathOf), and a GIF clip loops when it is longer than the GIF.
/// </summary>
internal static class GifMedia
{
    public static bool IsGifPath(string? path)
        => !string.IsNullOrEmpty(path) && path.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);

    /// <summary>True for a video asset that was imported from a .gif file.</summary>
    public static bool IsGif(Asset? asset)
        => asset is VideoAsset video && IsGifPath(video.Metadata?.FilePath ?? video.SourcePath);
}
