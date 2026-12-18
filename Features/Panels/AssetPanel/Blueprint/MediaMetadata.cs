namespace SparkyEdit.AssetPanel;

using System;

public enum InputColorSpace
{
    Auto,
    Rec709,
    Srgb,
    SLog3,
    CLog,
    VLog,
    LogC,
}

public abstract class MediaMetadata
{
    public string FilePath { get; set; } = string.Empty;
    public string FileName { get; init; } = string.Empty;
    public long FileSizeBytes { get; init; }

    [Newtonsoft.Json.JsonProperty(DefaultValueHandling = Newtonsoft.Json.DefaultValueHandling.Ignore)]
    public InputColorSpace ColorSpace { get; set; } = InputColorSpace.Auto;

    public abstract MediaType MediaType { get; }
}

public sealed class VideoMetadata : MediaMetadata
{
    public override MediaType MediaType => MediaType.Video;

    public TimeSpan Duration { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public double FrameRate { get; init; }
    public double PixelAspectRatio { get; init; } = 1.0;
    public VideoRotation Rotation { get; init; } = VideoRotation.Rotate0;

    public VideoCodec Codec { get; init; } = VideoCodec.Unknown;
    public int BitDepth { get; init; } = 8;
    public bool HasAlpha { get; init; }
    public bool IsInterlaced { get; init; }
    public HdrType Hdr { get; init; } = HdrType.None;

    public AudioStreamInfo? EmbeddedAudio { get; init; }
    public bool HasAudio => EmbeddedAudio != null;
}

public sealed class AudioMetadata : MediaMetadata
{
    public override MediaType MediaType => MediaType.Audio;

    public TimeSpan Duration { get; init; }
    public AudioCodec Codec { get; init; } = AudioCodec.Unknown;
    public int SampleRateHz { get; init; }
    public int Channels { get; init; }
    public ChannelLayout Layout { get; init; } = ChannelLayout.Stereo;
    public int? BitDepth { get; init; }
}

public sealed class ImageMetadata : MediaMetadata
{
    public override MediaType MediaType => MediaType.Image;

    public int Width { get; init; }
    public int Height { get; init; }
    public ImageFormat Format { get; init; } = ImageFormat.Unknown;
    public bool HasAlpha { get; init; }
    public int BitDepth { get; init; } = 8;
}

public sealed class AudioStreamInfo
{
    public AudioCodec Codec { get; init; } = AudioCodec.Unknown;
    public int SampleRateHz { get; init; }
    public int Channels { get; init; }
    public ChannelLayout Layout { get; init; } = ChannelLayout.Stereo;
}

public enum MediaType
{
    Video,
    Audio,
    Image,
}

public enum VideoCodec
{
    Unknown,
    H264,
    H265,
    ProRes,
    Dnxhd,
    Av1,
    Vp9,
    MotionJpeg,
}

public enum AudioCodec
{
    Unknown,
    Pcm,
    Aac,
    Mp3,
    Flac,
    Opus,
}

public enum ImageFormat
{
    Unknown,
    Png,
    Jpeg,
    WebP,
    Tiff,
    Bmp,
    Svg,
    Heic,
}

public enum VideoRotation
{
    Rotate0 = 0,
    Rotate90 = 90,
    Rotate180 = 180,
    Rotate270 = 270,
}

public enum ChannelLayout
{
    Mono,
    Stereo,
    Surround51,
    Surround71,
}

public enum HdrType
{
    None,
    Hdr10,
    Hdr10Plus,
    DolbyVision,
    Hlg,
}
