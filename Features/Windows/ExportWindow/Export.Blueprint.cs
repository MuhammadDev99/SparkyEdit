namespace SparkyEdit.Features;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

/// <summary>The video codec (and with it the container) of an export. ffmpeg.exe (next to SparkyEdit, see <see cref="FfmpegTools"/>) does the encoding.</summary>
public enum ExportCodec
{
    H264,
    H265,
    ProRes,
    VP9,
    ProRes4444,
    PngSequence,
}

public enum ExportQuality
{
    High,
    Medium,
    Low,

    /// <summary>The user's own target bitrate (<see cref="ExportSettings.CustomBitrateKbps"/>). Appended last: the numbers are the file format.</summary>
    Custom,
}

public enum ExportAudioCodec
{
    Default,
    Aac,
    Pcm24,
    Flac,
    Opus,
}

public enum ExportColorDepth
{
    Bit8,
    Bit10,
}

/// <summary>A subtitle file written next to the export from the timeline's text clips (never burned in: the text clips are already drawn into the picture).</summary>
public enum ExportSubtitles
{
    None,
    Srt,
    Vtt,
}

/// <summary>The format of a standalone timeline/range audio export.</summary>
public enum ExportAudioFormat
{
    Wav,
    Wav24,
    Mp3,
    Flac,
    Aac,
}

/// <summary>
/// What the export window remembers between sessions (saved inside <see cref="AppSettings"/>, so never rename a member: the names are the file format).
/// </summary>
public sealed record ExportPrefs
{
    public ExportCodec Codec { get; init; } = ExportCodec.H264;
    public ExportQuality Quality { get; init; } = ExportQuality.High;
    public bool IncludeAudio { get; init; } = true;
    public bool UseHardware { get; init; } = true;
    public bool UseProxies { get; init; }
    public bool TenBit { get; init; }
    public int AudioBitrateKbps { get; init; } = 192;

    /// <summary>The target bitrate of the "Custom" quality, in kbps. 0 = not chosen yet.</summary>
    public int BitrateKbps { get; init; }

    /// <summary>The short side of the picture in pixels (1080 for 1080p). 0 = the project's own size.</summary>
    public int ShortSide { get; init; }

    public ExportSubtitles Subtitles { get; init; } = ExportSubtitles.None;
    public bool RevealWhenDone { get; init; }
    public string VideoFolder { get; init; } = string.Empty;
    public string AudioFolder { get; init; } = string.Empty;
    public ExportAudioFormat AudioFormat { get; init; } = ExportAudioFormat.Wav;
    public bool PreserveAlpha { get; init; }
    public ExportAudioCodec AudioCodec { get; init; } = ExportAudioCodec.Default;
    public int? CustomCrf { get; init; }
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

    /// <summary>Encode on the GPU when the codec has a hardware encoder and the GPU / ffmpeg build can do it; otherwise the CPU encoder is used.</summary>
    public bool UseHardware { get; init; } = true;

    /// <summary>Decode proxy files instead of originals when available (faster decode, lower quality).</summary>
    public bool UseProxies { get; init; }

    public int? CustomCrf { get; init; }
    public int? CustomBitrateKbps { get; init; }
    public ExportAudioCodec AudioCodec { get; init; } = ExportAudioCodec.Default;
    public int AudioBitrateKbps { get; init; } = 192;
    public ExportColorDepth ColorDepth { get; init; } = ExportColorDepth.Bit8;

    /// <summary>Scale the picture so its short side has this many pixels (never up-scaled). Null = the project's own size.</summary>
    public int? OutputShortSide { get; init; }

    /// <summary>A subtitle file written next to the export when the timeline has text clips in the range.</summary>
    public ExportSubtitles Subtitles { get; init; } = ExportSubtitles.None;

    public bool PreserveAlpha { get; init; } = false;
    public string? SubtitleBurnInPath { get; init; }
    public string? SubtitleSidecarPath { get; init; }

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
        ExportCodec.ProRes or ExportCodec.ProRes4444 => ".mov",
        ExportCodec.VP9 => ".webm",
        ExportCodec.PngSequence => ".png",
        _ => ".mp4",
    };

    public static string Label(ExportCodec codec) => codec switch
    {
        ExportCodec.H264 => "H.264",
        ExportCodec.H265 => "H.265",
        ExportCodec.ProRes => "ProRes 422 HQ",
        ExportCodec.VP9 => "VP9",
        ExportCodec.ProRes4444 => "ProRes 4444",
        ExportCodec.PngSequence => "PNG sequence",
        _ => codec.ToString(),
    };

    public static string Describe(ExportCodec codec) => codec switch
    {
        ExportCodec.H264 => "MP4, plays everywhere",
        ExportCodec.H265 => "MP4, smaller files, 10-bit capable",
        ExportCodec.ProRes => "MOV, 10-bit 4:2:2 for further editing",
        ExportCodec.VP9 => "WebM, for the web (alpha supported)",
        ExportCodec.ProRes4444 => "MOV, 10-bit 4:4:4:4",
        ExportCodec.PngSequence => "A folder of lossless PNG images, one per frame",
        _ => string.Empty,
    };

    public static bool HasQuality(ExportCodec codec) => codec is not (ExportCodec.ProRes or ExportCodec.ProRes4444 or ExportCodec.PngSequence);

    /// <summary>Hardware encoders can accelerate H.264 and H.265 (NVENC, AMF, QSV, VAAPI). ProRes and VP9 stay on the CPU.</summary>
    public static bool HasHardware(ExportCodec codec) => codec is ExportCodec.H264 or ExportCodec.H265;

    public static IReadOnlyList<string> HardwareCandidates(ExportCodec codec, bool isWindows) =>
        HasHardware(codec) ? HardwareEncoders.Candidates(codec, isWindows, GpuVendors.None) : [];

    /// <summary>The hardware encoder to put in the command line: the proven one, else the first candidate (only used before a probe ran, e.g. by tests).</summary>
    public static string HardwareEncoder(ExportCodec codec)
    {
        if (HardwareEncoders.Proven(codec) is { } proven)
            return proven.Encoder;

        IReadOnlyList<string> candidates = HardwareCandidates(codec, OperatingSystem.IsWindows());
        return candidates.Count > 0 ? candidates[0] : string.Empty;
    }

    /// <summary>
    /// True when this machine can encode <paramref name="codec"/> on a GPU (NVIDIA NVENC, AMD AMF / VAAPI, Intel Quick Sync / VAAPI). Listing encoders is not
    /// enough, so each candidate encodes a few real frames with the export's own command line; see <see cref="HardwareEncoders"/>.
    /// </summary>
    public static Task<bool> HardwareAvailableAsync(ExportCodec codec, CancellationToken ct) => HardwareEncoders.ResolveAsync(codec, ct);

    /// <summary>The ffmpeg scale filter: even sides (yuv 4:2:0 needs them), BT.709 like every HD picture, and the short side set to <see cref="ExportSettings.OutputShortSide"/> when that is smaller than the canvas.</summary>
    internal static string ScaleFilter(ExportSettings s, int width, int height)
    {
        bool png = s.Codec == ExportCodec.PngSequence;
        string tail = png ? ":flags=bicubic" : ":out_color_matrix=bt709:out_range=tv:flags=bicubic";
        if (s.OutputShortSide is int side && side > 0 && side < Math.Min(width, height))
            return width >= height ? $"scale=-2:{side}{tail}" : $"scale={side}:-2{tail}";
        return "scale=trunc(iw/2)*2:trunc(ih/2)*2" + tail;
    }

    /// <summary>The size of the finished picture for a canvas of <paramref name="width"/> x <paramref name="height"/>, as <see cref="ScaleFilter"/> makes it.</summary>
    public static (int Width, int Height) OutputSize(ExportSettings s, int width, int height)
    {
        if (s.OutputShortSide is int side && side > 0 && side < Math.Min(width, height))
        {
            double k = (double)side / Math.Min(width, height);
            int other = Math.Max(2, (int)Math.Round(Math.Max(width, height) * k / 2) * 2);
            return width >= height ? (other, side) : (side, other);
        }
        return (Math.Max(2, width / 2 * 2), Math.Max(2, height / 2 * 2));
    }

    /// <summary>The audio codec the file gets when the settings say Default.</summary>
    public static ExportAudioCodec EffectiveAudio(ExportSettings s) => s.AudioCodec != ExportAudioCodec.Default ? s.AudioCodec : s.Codec switch
    {
        ExportCodec.ProRes or ExportCodec.ProRes4444 => ExportAudioCodec.Pcm24,
        ExportCodec.VP9 => ExportAudioCodec.Opus,
        _ => ExportAudioCodec.Aac,
    };

    public static bool HasAudio(ExportCodec codec) => codec != ExportCodec.PngSequence;

    /// <summary>The audio bitrate only matters for the lossy audio codecs (AAC, Opus).</summary>
    public static bool HasAudioBitrate(ExportCodec codec) => codec is ExportCodec.H264 or ExportCodec.H265 or ExportCodec.VP9;

    /// <summary>10-bit colour: HEVC and VP9 only (H.264 10-bit plays almost nowhere).</summary>
    public static bool HasTenBit(ExportCodec codec) => codec is ExportCodec.H265 or ExportCodec.VP9;

    /// <summary>A person-readable name for an ffmpeg hardware encoder ("hevc_nvenc" -> "NVIDIA NVENC").</summary>
    public static string HardwareLabel(string encoder)
    {
        if (encoder.EndsWith("_nvenc", StringComparison.Ordinal))
            return "NVIDIA NVENC";
        if (encoder.EndsWith("_amf", StringComparison.Ordinal))
            return "AMD AMF";
        if (encoder.EndsWith("_qsv", StringComparison.Ordinal))
            return "Intel Quick Sync";
        if (encoder.EndsWith("_vaapi", StringComparison.Ordinal))
            return "VAAPI";
        return encoder;
    }

    /// <summary>The hardware encoder already proven to work for <paramref name="codec"/> on this machine, or null (not probed yet, or none works).</summary>
    public static string? ProvenHardwareEncoder(ExportCodec codec) => HardwareEncoders.Proven(codec)?.Encoder;

    /// <summary>The bits per pixel a quality preset aims for (the codec and quality decide; real footage can be half or double).</summary>
    public static double BitsPerPixel(ExportCodec codec, ExportQuality quality, bool tenBit)
    {
        int level = Math.Min((int)quality, 2);
        double bpp = codec switch
        {
            ExportCodec.ProRes => 3.6,
            ExportCodec.ProRes4444 => 5.4,
            ExportCodec.H265 => new[] { 0.075, 0.042, 0.024 }[level],
            ExportCodec.VP9 => new[] { 0.08, 0.045, 0.026 }[level],
            _ => new[] { 0.12, 0.07, 0.04 }[level],
        };
        return tenBit && HasTenBit(codec) ? bpp * 1.2 : bpp;
    }

    /// <summary>About how many kbps a quality preset gives for this picture size and frame rate (what the Custom slider shows while a preset is chosen).</summary>
    public static int PresetBitrateKbps(ExportSettings s, ExportQuality quality, int canvasWidth, int canvasHeight, double fps)
    {
        (int w, int h) = OutputSize(s, canvasWidth, canvasHeight);
        return (int)Math.Round(BitsPerPixel(s.Codec, quality, s.ColorDepth == ExportColorDepth.Bit10) * w * h * fps / 1000.0);
    }

    /// <summary>
    /// A rough size of the finished file, for the "about 120 MB" line of the window. Video is worked out from bits per pixel (quality and codec decide the
    /// figure; real footage can be half or double), audio from its bitrate. A custom target bitrate is exact.
    /// </summary>
    public static long EstimateBytes(ExportSettings s, int canvasWidth, int canvasHeight, double fps)
    {
        (int w, int h) = OutputSize(s, canvasWidth, canvasHeight);
        double seconds = s.FrameCount / Math.Max(1.0, fps);
        double pixelRate = (double)w * h * fps;
        double videoBytes;
        if (s.Codec == ExportCodec.PngSequence)
        {
            videoBytes = (double)w * h * 1.2 * s.FrameCount;
        }
        else if (s.CustomBitrateKbps is > 0)
        {
            videoBytes = s.CustomBitrateKbps.Value * 1000.0 / 8 * seconds;
        }
        else
        {
            double bpp = BitsPerPixel(s.Codec, s.Quality, s.ColorDepth == ExportColorDepth.Bit10);
            videoBytes = pixelRate * bpp / 8 * seconds;
        }

        double audioBytes = 0;
        if (s.IncludeAudio && HasAudio(s.Codec))
        {
            audioBytes = EffectiveAudio(s) switch
            {
                ExportAudioCodec.Pcm24 => 48000.0 * 2 * 3 * seconds,
                ExportAudioCodec.Flac => 48000.0 * 2 * 2 * 0.6 * seconds,
                _ => Math.Clamp(s.AudioBitrateKbps, 64, 512) * 1000.0 / 8 * seconds,
            };
        }
        return (long)(videoBytes + audioBytes);
    }

    public static string FormatBytes(long bytes)
    {
        double b = Math.Max(0, bytes);
        if (b >= 1024.0 * 1024 * 1024)
            return (b / (1024.0 * 1024 * 1024)).ToString("0.0", CultureInfo.InvariantCulture) + " GB";
        if (b >= 1024.0 * 1024 * 10)
            return (b / (1024.0 * 1024)).ToString("0", CultureInfo.InvariantCulture) + " MB";
        if (b >= 1024.0 * 1024)
            return (b / (1024.0 * 1024)).ToString("0.0", CultureInfo.InvariantCulture) + " MB";
        return Math.Max(1, (long)(b / 1024)).ToString(CultureInfo.InvariantCulture) + " KB";
    }

    /// <summary>The timeline's frame rates are 24 / 30 / 60 nominal, so a plain number is exact for them.</summary>
    public static string FrameRateText(double fps) => fps.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>True when the GPU can convert BGRA -> NV12 (BT.709 TV range) and downscale directly, bypassing CPU swscale in ffmpeg.</summary>
    public static bool CanUseRawNv12(ExportSettings s) =>
        (s.Codec == ExportCodec.H264 || (s.Codec == ExportCodec.H265 && s.ColorDepth == ExportColorDepth.Bit8))
        && string.IsNullOrWhiteSpace(s.SubtitleBurnInPath);

    /// <summary>The whole ffmpeg argument list. <paramref name="audioPath"/> null: no audio track. <paramref name="vaapiDevice"/>: the DRM render node a VAAPI encoder uses (Linux). <paramref name="rawNv12"/>: stdin carries GPU-converted, already-scaled BT.709 TV-range NV12.</summary>
    public static List<string> Arguments(ExportSettings s, int width, int height, double fps, string? audioPath, string outputPath, bool hardware = false, string? hardwareEncoderOverride = null, string? vaapiDevice = null, bool rawNv12 = false)
    {
        string? hwEnc = hardware && HasHardware(s.Codec) ? (hardwareEncoderOverride ?? HardwareEncoder(s.Codec)) : null;
        bool isVaapi = hwEnc != null && hwEnc.EndsWith("_vaapi", StringComparison.Ordinal);
        bool keepAudio = audioPath != null && s.Codec != ExportCodec.PngSequence;
        (int inW, int inH) = rawNv12 ? OutputSize(s, width, height) : (width, height);

        List<string> a = ["-hide_banner", "-loglevel", "error", "-nostats", "-y"];
        if (isVaapi)
            a.AddRange(["-vaapi_device", vaapiDevice ?? HardwareEncoders.VaapiDevices().FirstOrDefault() ?? "/dev/dri/renderD128"]);

        a.AddRange(["-f", "rawvideo", "-pixel_format", rawNv12 ? "nv12" : "bgra", "-video_size", $"{inW}x{inH}", "-framerate", FrameRateText(fps), "-i", "pipe:0"]);

        if (keepAudio)
            a.AddRange(["-i", audioPath!]);

        a.AddRange(["-map", "0:v:0"]);
        if (keepAudio)
            a.AddRange(["-map", "1:a:0"]);

        if (rawNv12)
        {
            if (isVaapi)
                a.AddRange(["-vf", "hwupload"]);
        }
        else
        {
            // Even sides (yuv 4:2:0 needs them), BT.709 like every HD picture
            string vf = ScaleFilter(s, width, height);
            if (!string.IsNullOrWhiteSpace(s.SubtitleBurnInPath))
            {
                string escaped = s.SubtitleBurnInPath.Replace("\\", "/").Replace(":", "\\:").Replace("'", "\\'");
                vf += $",subtitles='{escaped}'";
            }
            if (isVaapi)
                vf += ",format=nv12,hwupload";
            a.AddRange(["-vf", vf]);
        }
        if (s.Codec != ExportCodec.PngSequence)
            a.AddRange(["-colorspace", "bt709", "-color_primaries", "bt709", "-color_trc", "bt709", "-color_range", "tv"]);

        int level = Math.Min((int)s.Quality, 2); // 0 high, 1 medium, 2 low (Custom uses the target bitrate, the low row is only a fallback)
        bool tenBit = s.ColorDepth == ExportColorDepth.Bit10;
        if (hardware && !string.IsNullOrEmpty(hwEnc))
        {
            string q = s.CustomCrf?.ToString(CultureInfo.InvariantCulture) ?? (s.Codec == ExportCodec.H265
                ? new[] { "21", "25", "30" }[level]
                : new[] { "19", "23", "28" }[level]);
            string pixFmt = tenBit && s.Codec == ExportCodec.H265 && hwEnc.EndsWith("_nvenc", StringComparison.Ordinal)
                ? "p010le"
                : (rawNv12 ? "nv12" : "yuv420p");

            if (hwEnc.EndsWith("_nvenc", StringComparison.Ordinal))
            {
                if (s.CustomBitrateKbps is > 0)
                    a.AddRange(["-c:v", hwEnc, "-preset", "p5", "-tune", "hq", "-rc", "vbr", "-b:v", $"{s.CustomBitrateKbps}k", "-spatial-aq", "1", "-pix_fmt", pixFmt]);
                else
                    a.AddRange(["-c:v", hwEnc, "-preset", "p5", "-tune", "hq", "-rc", "vbr", "-cq", q, "-b:v", "0", "-spatial-aq", "1", "-pix_fmt", pixFmt]);
            }
            else if (hwEnc.EndsWith("_amf", StringComparison.Ordinal))
            {
                string amfPix = rawNv12 ? "nv12" : "yuv420p";
                if (s.CustomBitrateKbps is > 0)
                    a.AddRange(["-c:v", hwEnc, "-quality", "quality", "-rc", "vbr_peak", "-b:v", $"{s.CustomBitrateKbps}k", "-maxrate", $"{(long)s.CustomBitrateKbps * 3 / 2}k", "-pix_fmt", amfPix]);
                else
                    a.AddRange(["-c:v", hwEnc, "-quality", "quality", "-rc", "cqp", "-qp_i", q, "-qp_p", q, "-pix_fmt", amfPix]);
            }
            else if (hwEnc.EndsWith("_qsv", StringComparison.Ordinal))
            {
                if (s.CustomBitrateKbps is > 0)
                    a.AddRange(["-c:v", hwEnc, "-preset", "medium", "-b:v", $"{s.CustomBitrateKbps}k", "-pix_fmt", "nv12"]);
                else
                    a.AddRange(["-c:v", hwEnc, "-preset", "medium", "-global_quality", q, "-pix_fmt", "nv12"]);
            }
            else if (isVaapi)
            {
                if (s.CustomBitrateKbps is > 0)
                    a.AddRange(["-c:v", hwEnc, "-rc_mode", "VBR", "-b:v", $"{s.CustomBitrateKbps}k"]);
                else
                    a.AddRange(["-c:v", hwEnc, "-rc_mode", "CQP", "-qp", q]);
            }

            if (s.Codec == ExportCodec.H265)
                a.AddRange(["-tag:v", "hvc1"]);
            a.AddRange(["-movflags", "+faststart"]);
        }
        else
        {
            switch (s.Codec)
            {
                case ExportCodec.H264:
                {
                    string crf = s.CustomCrf?.ToString(CultureInfo.InvariantCulture) ?? new[] { "16", "21", "26" }[level];
                    a.AddRange(["-c:v", "libx264", "-preset", "medium"]);
                    if (s.CustomBitrateKbps is > 0)
                        a.AddRange(["-b:v", $"{s.CustomBitrateKbps}k"]);
                    else
                        a.AddRange(["-crf", crf]);
                    a.AddRange(["-pix_fmt", "yuv420p", "-movflags", "+faststart"]);
                    break;
                }
                case ExportCodec.H265:
                {
                    string crf = s.CustomCrf?.ToString(CultureInfo.InvariantCulture) ?? new[] { "19", "24", "29" }[level];
                    string pixFmt = tenBit ? "yuv420p10le" : "yuv420p";
                    a.AddRange(["-c:v", "libx265", "-preset", "medium"]);
                    if (s.CustomBitrateKbps is > 0)
                        a.AddRange(["-b:v", $"{s.CustomBitrateKbps}k"]);
                    else
                        a.AddRange(["-crf", crf]);
                    a.AddRange(["-pix_fmt", pixFmt, "-tag:v", "hvc1", "-x265-params", "log-level=error", "-movflags", "+faststart"]);
                    break;
                }
                case ExportCodec.ProRes:
                    a.AddRange(["-c:v", "prores_ks", "-profile:v", "3", "-pix_fmt", "yuv422p10le"]);
                    break;
                case ExportCodec.ProRes4444:
                    a.AddRange(["-c:v", "prores_ks", "-profile:v", "4", "-pix_fmt", "yuva444p10le"]);
                    break;
                case ExportCodec.PngSequence:
                    a.AddRange(["-c:v", "png", "-pix_fmt", "rgba", "-start_number", "1"]);
                    break;
                case ExportCodec.VP9:
                {
                    string crf = s.CustomCrf?.ToString(CultureInfo.InvariantCulture) ?? new[] { "24", "31", "38" }[level];
                    string pixFmt = s.PreserveAlpha ? "yuva420p" : (tenBit ? "yuv420p10le" : "yuv420p");
                    a.AddRange(["-c:v", "libvpx-vp9", "-b:v", s.CustomBitrateKbps is > 0 ? $"{s.CustomBitrateKbps}k" : "0", "-crf", crf, "-pix_fmt", pixFmt, "-row-mt", "1", "-deadline", "good", "-cpu-used", "2"]);
                    break;
                }
            }
        }

        if (keepAudio)
        {
            ExportAudioCodec effectiveAudio = s.AudioCodec;
            if (effectiveAudio == ExportAudioCodec.Default)
            {
                effectiveAudio = s.Codec switch
                {
                    ExportCodec.ProRes or ExportCodec.ProRes4444 => ExportAudioCodec.Pcm24,
                    ExportCodec.VP9 => ExportAudioCodec.Opus,
                    _ => ExportAudioCodec.Aac,
                };
            }

            switch (effectiveAudio)
            {
                case ExportAudioCodec.Pcm24:
                    a.AddRange(["-c:a", "pcm_s24le"]);
                    break;
                case ExportAudioCodec.Flac:
                    a.AddRange(["-c:a", "flac"]);
                    break;
                case ExportAudioCodec.Opus:
                    a.AddRange(["-c:a", "libopus", "-b:a", $"{Math.Clamp(s.AudioBitrateKbps, 64, 512)}k"]);
                    break;
                default:
                    a.AddRange(["-c:a", "aac", "-b:a", $"{Math.Clamp(s.AudioBitrateKbps, 64, 512)}k"]);
                    break;
            }
        }

        a.Add(outputPath);
        return a;
    }
}

/// <summary>Extensions, labels, size estimates, and ffmpeg arguments for standalone range audio exports.</summary>
internal static class ExportAudioFormats
{
    public static string Extension(ExportAudioFormat format) => format switch
    {
        ExportAudioFormat.Mp3 => ".mp3",
        ExportAudioFormat.Flac => ".flac",
        ExportAudioFormat.Aac => ".m4a",
        _ => ".wav",
    };

    public static string Label(ExportAudioFormat format) => format switch
    {
        ExportAudioFormat.Wav => "WAV (16-bit)",
        ExportAudioFormat.Wav24 => "WAV (24-bit)",
        ExportAudioFormat.Mp3 => "MP3",
        ExportAudioFormat.Flac => "FLAC",
        ExportAudioFormat.Aac => "AAC (M4A)",
        _ => format.ToString(),
    };

    public static string Describe(ExportAudioFormat format) => format switch
    {
        ExportAudioFormat.Wav => "Uncompressed 16-bit PCM, 48 kHz stereo",
        ExportAudioFormat.Wav24 => "Uncompressed 24-bit PCM, 48 kHz stereo",
        ExportAudioFormat.Mp3 => "Compressed, plays everywhere (48 kHz stereo)",
        ExportAudioFormat.Flac => "Lossless compressed, 24-bit, 48 kHz stereo",
        ExportAudioFormat.Aac => "Compressed M4A, small files (48 kHz stereo)",
        _ => string.Empty,
    };

    public static string SummaryDetail(ExportAudioFormat format, int audioBitrateKbps)
    {
        int bitrate = Math.Clamp(audioBitrateKbps, 64, 512);
        return format switch
        {
            ExportAudioFormat.Wav => "48 kHz stereo, 16-bit PCM",
            ExportAudioFormat.Wav24 => "48 kHz stereo, 24-bit PCM",
            ExportAudioFormat.Flac => "48 kHz stereo, 24-bit lossless",
            ExportAudioFormat.Mp3 or ExportAudioFormat.Aac => $"48 kHz stereo, {bitrate} kbps",
            _ => "48 kHz stereo",
        };
    }

    public static bool HasBitrate(ExportAudioFormat format) => format is ExportAudioFormat.Mp3 or ExportAudioFormat.Aac;

    public static bool NeedsFfmpeg(ExportAudioFormat format) => format is ExportAudioFormat.Mp3 or ExportAudioFormat.Flac or ExportAudioFormat.Aac;

    public static long EstimateBytes(ExportAudioFormat format, int frameCount, double fps, int audioBitrateKbps)
    {
        double seconds = Math.Max(0, frameCount) / Math.Max(1.0, fps);
        return format switch
        {
            ExportAudioFormat.Wav => (long)(48000.0 * 2 * 2 * seconds) + 44,
            ExportAudioFormat.Wav24 => (long)(48000.0 * 2 * 3 * seconds) + 44,
            ExportAudioFormat.Flac => (long)(48000.0 * 2 * 3 * 0.55 * seconds),
            _ => (long)(Math.Clamp(audioBitrateKbps, 64, 512) * 1000.0 / 8 * seconds),
        };
    }

    public static List<string> Arguments(ExportAudioFormat format, string wavInputPath, string outputPath, int audioBitrateKbps)
    {
        int bitrate = Math.Clamp(audioBitrateKbps, 64, 512);
        List<string> a = ["-hide_banner", "-loglevel", "error", "-nostats", "-y", "-i", wavInputPath, "-vn"];
        switch (format)
        {
            case ExportAudioFormat.Mp3:
                a.AddRange(["-c:a", "libmp3lame", "-b:a", $"{bitrate}k"]);
                break;
            case ExportAudioFormat.Flac:
                a.AddRange(["-c:a", "flac"]);
                break;
            case ExportAudioFormat.Aac:
                a.AddRange(["-c:a", "aac", "-b:a", $"{bitrate}k", "-movflags", "+faststart"]);
                break;
        }
        a.Add(outputPath);
        return a;
    }
}
