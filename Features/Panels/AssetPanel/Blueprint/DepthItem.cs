namespace SparkyEdit.AssetPanel;

using SparkyEdit.DepthPanel;
using System.IO;

/// <summary>
/// The depth of ONE video or image source as an entry of the asset panel, same idea as <see cref="CaptionItemAsset"/>: it is only a view of the depth files in the
/// project's Depth folder (the one depth media kept per source plus its metadata), which stay the one place the depth lives. It is never in the media pool and never
/// placed as a clip. Generating depth for another part of the same source updates this one card; generated frames are never generated again.
/// The viewer's "Show depth" switch (Depth tab) shows this depth instead of the video for the frames that have it.
/// </summary>
public sealed class DepthItemAsset : Asset
{
    /// <summary>Offset that keeps the ids of depth cards apart from the ids of track, roto and caption cards (all negative).</summary>
    public const int IdBase = 1_600_000_000;

    internal DepthItemAsset(DepthSourceMeta meta, DepthExportRecord record, int number)
    {
        Number = number;
        Id = CardId(number);
        SourcePath = record.GrayPath;
        OriginalSourcePath = meta.SourcePath;
        ModelId = meta.ModelId;
        ProcessRes = meta.ProcessRes;
        IsImage = string.Equals(meta.MediaType, "image", System.StringComparison.OrdinalIgnoreCase);
        Name = Path.GetFileNameWithoutExtension(meta.SourceName) + " depth";
        Fps = meta.SourceFps;
        TotalFrames = meta.SourceFrameCount;
        foreach (DepthFrameSpan span in record.Covered) // what the saved depth media holds (it is rewritten right after new depth is generated)
            CoveredFrames += System.Math.Max(0, span.End - span.Start);
        if (IsImage)
            CoveredFrames = 1;
        DurationSec = Fps > 0 && TotalFrames > 0 ? TotalFrames / Fps : 0;
    }

    public static int CardId(int number) => -(IdBase + number);

    public override AssetType Type => AssetType.Depth;

    /// <summary>Running number of the source in this session (makes the card id).</summary>
    public int Number { get; }

    /// <summary>The video / image the depth was generated for.</summary>
    public string OriginalSourcePath { get; }

    /// <summary>The model and resolution the depth was made with (they are part of where the depth cache lives).</summary>
    public string ModelId { get; }
    public int ProcessRes { get; }

    public bool IsImage { get; }
    public double Fps { get; }
    public int TotalFrames { get; }
    public int CoveredFrames { get; }
    public double DurationSec { get; }

    /// <summary>Changes when the card has to look different (more depth generated, ...): the panel then makes the card again.</summary>
    public string Signature => $"{Name}|{CoveredFrames}|{TotalFrames}|{SourcePath}";

    public string Describe()
    {
        string frames = IsImage ? "Image depth" : $"{CoveredFrames} of {TotalFrames} frames have depth";
        return $"{Name}  (Depth)\n{frames}\n{OriginalSourcePath}\n\nOne depth item per source: generating depth for another part of the same video adds to it.\nTurn on \"Show depth in viewer\" in the Depth tab to see it instead of the video. Use \"Reveal in Explorer\" to open the depth file.";
    }
}
