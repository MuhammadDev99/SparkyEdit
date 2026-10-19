namespace SparkyEdit.AssetPanel;

using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Linq;

public enum AssetStatus
{
    Queued,
    Processing,
    Ready,
    Failed,
}

public enum AssetType
{
    Folder,
    Video,
    Audio,
    Image,
    Text,
    AdjustmentLayer,
    Sequence,
    Vector,
    ThreeD,
    Transition,
}

public enum ProcessingStage
{
    Queued,
    VideoProxy,
    AudioConform,
    AudioPeaks,
    ImageProxy,
    Filmstrip,
    Poster,
    Completed,
    Failed,
    Model,
}

public record AssetProgressUpdate(
    Asset Asset,
    AssetStatus Status,
    ProcessingStage CurrentStage,
    double Progress,
    int? TrackIndex = null,
    string? ErrorMessage = null

);
public record AssetsProgressUpdate(
    IReadOnlyList<AssetProgressUpdate> AssetProgressUpdates,
    double Progress,
    bool Finished,
    string? ErrorMessage = null
);

public abstract class Asset
{
    public static int GenerateNextId() => IdGenerator<Asset>.Next();

    private int? _id;

    public int Id
    {
        get => _id ??= IdGenerator<Asset>.Next();
        init
        {
            _id = value;
            IdGenerator<Asset>.Track(value);
        }
    }

    public abstract AssetType Type { get; }
    public string Name { get; set; } = string.Empty;
    public string SourcePath { get; init; } = string.Empty;
    public ImageMetadata? ThumbnailMetadata { get; set; }
}

public class VideoAsset : Asset
{
    public override AssetType Type => AssetType.Video;

    public VideoMetadata Metadata { get; set; } = null!;
    public VideoMetadata? VideoProxyMetadata { get; set; }
    public IReadOnlyList<AudioAsset> AudioProjectItems { get; set; } = [];
    public FilmstripInfo? FilmstripInfo { get; set; }
}

public class AudioAsset : Asset
{
    public override AssetType Type => AssetType.Audio;

    public AudioMetadata Metadata { get; set; } = null!;
    public AudioMetadata? ProxyMetadata { get; set; }
    public string? PeaksPath { get; set; }
}

public class ImageAsset : Asset
{
    public override AssetType Type => AssetType.Image;

    public ImageMetadata Metadata { get; set; } = null!;
    public ImageMetadata? ProxyMetadata { get; set; }
}

/// <summary>
/// A sequence in the asset panel: a timeline that can be placed as a clip inside another timeline (a nested sequence).
/// Every clip that plays this asset shares the SAME timeline, so a change to the sequence shows in all of them (copy / paste
/// and duplicate keep sharing it). "Make Unique" gives a clip its own copy.
/// </summary>
public class SequenceAsset : Asset
{
    public override AssetType Type => AssetType.Sequence;

    /// <summary>The sequence itself. Never null once the project is built (a sequence whose timeline is lost gets an empty one).</summary>
    public Timeline Timeline { get; set; } = new();

    /// <summary>Length of the sequence in frames: the end of its last clip.</summary>
    public int DurationFrames
    {
        get
        {
            int end = 0;
            foreach (Clip clip in Timeline.Clips)
                end = Math.Max(end, clip.End);
            return end;
        }
    }

    /// <summary>Length of the sequence as time (for the Duration column).</summary>
    public TimeSpan Duration => TimeSpan.FromSeconds(DurationFrames / Math.Max(1.0, Timeline.FrameRate.ToFps()));

    /// <summary>True when <paramref name="timeline"/> is this sequence or sits inside it (directly or through other sequences). Used to stop a sequence from being placed into itself.</summary>
    public bool Contains(Timeline timeline)
    {
        return Contains(timeline, []);
    }

    private bool Contains(Timeline timeline, HashSet<SequenceAsset> visited)
    {
        if (ReferenceEquals(Timeline, timeline))
            return true;
        if (!visited.Add(this))
            return false;

        foreach (Clip clip in Timeline.Clips)
        {
            if (clip.Asset is SequenceAsset inner && inner.Contains(timeline, visited))
                return true;
        }
        return false;
    }
}

/// <summary>The built-in 3D objects the asset panel can add without importing a file. Names are part of the project file: never rename a member.</summary>
public enum PrimitiveShape
{
    Cube,
    Sphere,

    /// <summary>A light source, not an object: parallel rays like the sun. The clip's Rotation aims it, Opacity is its strength. Nothing is drawn for it.</summary>
    Sun,

    /// <summary>A light source, not an object: a bulb. The clip's Position places it, Scale is its reach, Opacity is its strength. Nothing is drawn for it.</summary>
    Light,
}

public static class PrimitiveShapeInfo
{
    /// <summary>true for <see cref="PrimitiveShape.Sun"/> and <see cref="PrimitiveShape.Light"/>: they light the scene instead of being drawn.</summary>
    public static bool IsLight(this PrimitiveShape shape) => shape is PrimitiveShape.Sun or PrimitiveShape.Light;
}

/// <summary>
/// A built-in 3D object (cube or sphere), or a light source (sun, light), in the asset panel. Nothing to import or process, so it is ready the moment it is added (like a
/// <see cref="SequenceAsset"/>). It plays as a <see cref="ClipType.ThreeD"/> clip, drawn by <c>PrimitiveRasterizer</c>; the clip's Transform moves it.
/// </summary>
public class PrimitiveAsset : Asset
{
    public override AssetType Type => AssetType.ThreeD;

    public PrimitiveShape Shape { get; init; } = PrimitiveShape.Cube;
}

public class TransitionAsset : Asset
{
    public override AssetType Type => AssetType.Transition;
}
