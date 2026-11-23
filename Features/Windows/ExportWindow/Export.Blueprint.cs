namespace SparkyEdit.Features;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

/// <summary>The video codec (and with it the container) of an export. ffmpeg.exe (next to SparkyEdit, see <see cref="FfmpegTools"/>) does the encoding.</summary>
public enum ExportCodec
{
    H264,
    H265,
    ProRes,
    VP9,
}

public enum ExportQuality
{
    High,
    Medium,
    Low,
}

/// <summary>What to export. The range is [<see cref="StartFrame"/>, <see cref="EndFrame"/>): the end is exclusive, like the timeline's work area (In / Out).</summary>
public sealed record ExportSettings
{
    public required string OutputPath { get; init; }
    public required int StartFrame { get; init; }
    public required int EndFrame { get; init; }
    public ExportCodec Codec { get; init; } = ExportCodec.H264;
    public ExportQuality Quality { get; init; } = ExportQuality.High;
    public bool IncludeAudio { get; init; } = true;

    /// <summary>Encode on the GPU (NVIDIA NVENC) when the codec has a hardware encoder and the GPU / ffmpeg build can do it; otherwise the CPU encoder is used.</summary>
    public bool UseHardware { get; init; } = true;

    public int FrameCount => Math.Max(0, EndFrame - StartFrame);
}

/// <summary>Progress of a running export, reported on the UI thread.</summary>
public readonly record struct ExportProgress(int FramesDone, int FramesTotal, TimeSpan Elapsed, string Phase)
{
    public double Fraction => FramesTotal <= 0 ? 0 : Math.Clamp((double)FramesDone / FramesTotal, 0, 1);

    /// <summary>Estimated time left, or null while there is not enough to go on.</summary>
    public TimeSpan? Remaining => FramesDone >= 5 && FramesTotal > FramesDone
        ? TimeSpan.FromSeconds(Elapsed.TotalSeconds / FramesDone * (FramesTotal - FramesDone))
        : null;
}

public enum ExportOutcome
{
    Done,
    Cancelled,
    Failed,
}

public sealed record ExportResult(ExportOutcome Outcome, string Message, string? Path = null);

/// <summary>The ffmpeg command line of every format. The raw frames come in on stdin (BGRA, the canvas as the renderer draws it), the mixed audio from a temp WAV.</summary>
internal static class ExportFormats
{
    public static string Extension(ExportCodec codec) => codec switch
    {
        ExportCodec.ProRes => ".mov",
        ExportCodec.VP9 => ".webm",
        _ => ".mp4",
    };

    public static string Label(ExportCodec codec) => codec switch
    {
        ExportCodec.H264 => "H.264",
        ExportCodec.H265 => "H.265",
        ExportCodec.ProRes => "ProRes",
        ExportCodec.VP9 => "VP9",
        _ => codec.ToString(),
    };

    public static string Describe(ExportCodec codec) => codec switch
    {
        ExportCodec.H264 => "MP4, plays everywhere",
        ExportCodec.H265 => "MP4, smaller files, needs a newer player",
        ExportCodec.ProRes => "MOV, huge files, for further editing",
        ExportCodec.VP9 => "WebM, for the web",
        _ => string.Empty,
    };

    public static bool HasQuality(ExportCodec codec) => codec != ExportCodec.ProRes;

    /// <summary>NVENC can encode H.264 and H.265 (an RTX 30 series card has no AV1 encoder). ProRes and VP9 stay on the CPU.</summary>
    public static bool HasHardware(ExportCodec codec) => codec is ExportCodec.H264 or ExportCodec.H265;

    public static string HardwareEncoder(ExportCodec codec) => codec == ExportCodec.H265 ? "hevc_nvenc" : "h264_nvenc";

    private static readonly ConcurrentDictionary<ExportCodec, bool> HardwareWorks = new();

    /// <summary>
    /// True when this ffmpeg can really open the NVENC encoder of <paramref name="codec"/> on this machine. Listing the encoders is not enough (a build can contain
    /// h264_nvenc and still fail without an NVIDIA driver), so a 3-frame test clip is encoded. A success is remembered; a failure is tried again next time.
    /// </summary>
    public static async Task<bool> HardwareAvailableAsync(ExportCodec codec, CancellationToken ct)
    {
        if (!HasHardware(codec))
            return false;
        if (HardwareWorks.TryGetValue(codec, out bool known))
            return known;

        (bool ok, _) = await FfmpegTools.RunQuickAsync(
            ["-f", "lavfi", "-i", "color=c=black:s=256x256:r=30:d=0.2", "-frames:v", "3", "-c:v", HardwareEncoder(codec), "-pix_fmt", "yuv420p", "-f", "null", "-"],
            ct, timeoutSec: 20);
        if (ok)
            HardwareWorks[codec] = true;
        return ok;
    }

    /// <summary>The timeline's frame rates are 24 / 30 / 60 nominal, so a plain number is exact for them.</summary>
    public static string FrameRateText(double fps) => fps.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>The whole ffmpeg argument list. <paramref name="audioPath"/> null: no audio track.</summary>
    public static List<string> Arguments(ExportSettings s, int width, int height, double fps, string? audioPath, string outputPath, bool hardware = false)
    {
        List<string> a =
        [
            "-hide_banner", "-loglevel", "error", "-nostats", "-y",
            "-f", "rawvideo", "-pixel_format", "bgra", "-video_size", $"{width}x{height}", "-framerate", FrameRateText(fps), "-i", "pipe:0",
        ];

        if (audioPath != null)
            a.AddRange(["-i", audioPath]);

        a.AddRange(["-map", "0:v:0"]);
        if (audioPath != null)
            a.AddRange(["-map", "1:a:0"]);

        // Even sides (yuv 4:2:0 needs them), BT.709 like every HD picture
        a.AddRange(["-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2:out_color_matrix=bt709:out_range=tv:flags=bicubic"]);
        a.AddRange(["-colorspace", "bt709", "-color_primaries", "bt709", "-color_trc", "bt709", "-color_range", "tv"]);

        int level = (int)s.Quality; // 0 high, 1 medium, 2 low
        switch (s.Codec)
        {
            // NVENC: variable bitrate steered by a constant quality (-cq, like -crf), -b:v 0 so no bitrate cap is applied.
            // p5 + hq is a good speed / quality balance; the cq numbers are chosen to look like the x264 / x265 crf of the CPU path.
            case ExportCodec.H264 when hardware:
                a.AddRange(["-c:v", "h264_nvenc", "-preset", "p5", "-tune", "hq", "-rc", "vbr", "-cq", new[] { "19", "23", "28" }[level], "-b:v", "0", "-spatial-aq", "1", "-pix_fmt", "yuv420p", "-movflags", "+faststart"]);
                break;
            case ExportCodec.H265 when hardware:
                a.AddRange(["-c:v", "hevc_nvenc", "-preset", "p5", "-tune", "hq", "-rc", "vbr", "-cq", new[] { "21", "25", "30" }[level], "-b:v", "0", "-spatial-aq", "1", "-pix_fmt", "yuv420p", "-tag:v", "hvc1", "-movflags", "+faststart"]);
                break;
            case ExportCodec.H264:
                a.AddRange(["-c:v", "libx264", "-preset", "medium", "-crf", new[] { "16", "21", "26" }[level], "-pix_fmt", "yuv420p", "-movflags", "+faststart"]);
                break;
            case ExportCodec.H265:
                a.AddRange(["-c:v", "libx265", "-preset", "medium", "-crf", new[] { "19", "24", "29" }[level], "-pix_fmt", "yuv420p", "-tag:v", "hvc1", "-x265-params", "log-level=error", "-movflags", "+faststart"]);
                break;
            case ExportCodec.ProRes:
                a.AddRange(["-c:v", "prores_ks", "-profile:v", "3", "-pix_fmt", "yuv422p10le"]);
                break;
            case ExportCodec.VP9:
                a.AddRange(["-c:v", "libvpx-vp9", "-b:v", "0", "-crf", new[] { "24", "31", "38" }[level], "-pix_fmt", "yuv420p", "-row-mt", "1", "-deadline", "good", "-cpu-used", "2"]);
                break;
        }

        if (audioPath != null)
        {
            switch (s.Codec)
            {
                case ExportCodec.ProRes:
                    a.AddRange(["-c:a", "pcm_s16le"]);
                    break;
                case ExportCodec.VP9:
                    a.AddRange(["-c:a", "libopus", "-b:a", "160k"]);
                    break;
                default:
                    a.AddRange(["-c:a", "aac", "-b:a", "192k"]);
                    break;
            }
        }

        a.Add(outputPath);
        return a;
    }
}
