namespace SparkyEdit.AssetPanel;

using SparkyEdit.Features;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

internal static class MediaMetadataParser
{
    public static (ProcessingStage Stage, int? TrackIndex) ParseStage(string? stageName)
    {
        if (string.IsNullOrWhiteSpace(stageName))
            return (ProcessingStage.Queued, null);

        if (stageName.Equals("VideoProxy", StringComparison.OrdinalIgnoreCase))
            return (ProcessingStage.VideoProxy, null);

        if (stageName.StartsWith("AudioTrack_", StringComparison.OrdinalIgnoreCase))
        {
            var numStr = stageName["AudioTrack_".Length..];
            return (
                ProcessingStage.AudioConform,
                int.TryParse(numStr, out var track) ? track : null
            );
        }

        if (stageName.StartsWith("Peaks_", StringComparison.OrdinalIgnoreCase))
        {
            var numStr = stageName["Peaks_".Length..];
            return (ProcessingStage.AudioPeaks, int.TryParse(numStr, out var track) ? track : null);
        }

        if (stageName.Equals("ImageProxy", StringComparison.OrdinalIgnoreCase))
            return (ProcessingStage.ImageProxy, null);

        if (stageName.Equals("Filmstrip", StringComparison.OrdinalIgnoreCase))
            return (ProcessingStage.Filmstrip, null);

        if (stageName.Equals("Poster", StringComparison.OrdinalIgnoreCase))
            return (ProcessingStage.Poster, null);

        if (stageName.Equals("Complete", StringComparison.OrdinalIgnoreCase))
            return (ProcessingStage.Completed, null);

        return (ProcessingStage.Queued, null);
    }

    /// <summary>
    /// Reads the metadata JSON written by the cache generator and fills the asset with it.
    /// Throws if the file is missing or malformed.
    /// </summary>
    public static void LoadFromJson(Asset item, string metadataJsonPath)
    {
        if (!File.Exists(metadataJsonPath))
            throw new FileNotFoundException("Metadata file not found.", metadataJsonPath);

        using var stream = File.OpenRead(metadataJsonPath);
        using var doc = JsonDocument.Parse(stream);
        var root = doc.RootElement;

        var sourcePath = root.TryGetProperty("SourcePath", out var sp) ? sp.GetString() ?? "" : "";
        var durationSec = root.TryGetProperty("DurationSeconds", out var ds) ? ds.GetDouble() : 0.0;
        var duration = TimeSpan.FromSeconds(durationSec);

        var fileInfo = File.Exists(sourcePath) ? new FileInfo(sourcePath) : null;
        var fileSizeBytes = fileInfo?.Length ?? 0;
        var fileName = Path.GetFileName(sourcePath);

        JsonElement artifacts = default;
        root.TryGetProperty("Artifacts", out artifacts);

        switch (item)
        {
            case VideoAsset videoItem:
                ParseVideo(videoItem, sourcePath, fileName, fileSizeBytes, duration, artifacts);
                break;
            case AudioAsset audioItem:
                ParseAudio(audioItem, sourcePath, fileName, fileSizeBytes, duration, artifacts);
                break;
            case ImageAsset imageItem:
                ParseImage(imageItem, sourcePath, fileName, fileSizeBytes, artifacts);
                break;
        }
    }

    private static void ParseVideo(
        VideoAsset item,
        string srcPath,
        string name,
        long size,
        TimeSpan duration,
        JsonElement artifacts
    )
    {
        FilmstripInfo? filmstrip = null;
        string? posterPath = null;
        string? videoProxyPath = null;
        var audioTracks = new List<string>();
        var peakTracks = new List<string>();
        var audioPosters = new List<string>();

        if (artifacts.ValueKind == JsonValueKind.Object)
        {
            if (
                artifacts.TryGetProperty("VideoProxy", out var vp)
                && vp.ValueKind == JsonValueKind.String
            )
                videoProxyPath = SparkyPaths.ResolveCachePath(vp.GetString());

            if (
                artifacts.TryGetProperty("Poster", out var post)
                && post.ValueKind == JsonValueKind.String
            )
                posterPath = SparkyPaths.ResolveCachePath(post.GetString());

            if (
                artifacts.TryGetProperty("AudioTracks", out var at)
                && at.ValueKind == JsonValueKind.Array
            )
            {
                foreach (var el in at.EnumerateArray())
                    if (el.GetString() is { } s)
                        audioTracks.Add(SparkyPaths.ResolveCachePath(s));
            }

            if (
                artifacts.TryGetProperty("PeakTracks", out var pt)
                && pt.ValueKind == JsonValueKind.Array
            )
            {
                foreach (var el in pt.EnumerateArray())
                    if (el.GetString() is { } s)
                        peakTracks.Add(SparkyPaths.ResolveCachePath(s));
            }

            if (
                artifacts.TryGetProperty("AudioPosters", out var ap)
                && ap.ValueKind == JsonValueKind.Array
            )
            {
                foreach (var el in ap.EnumerateArray())
                    if (el.GetString() is { } s)
                        audioPosters.Add(SparkyPaths.ResolveCachePath(s));
            }

            if (
                artifacts.TryGetProperty("Filmstrip", out var fs)
                && fs.ValueKind == JsonValueKind.Object
            )
            {
                var sheets = new List<string>();
                if (fs.TryGetProperty("Sheets", out var sh) && sh.ValueKind == JsonValueKind.Array)
                {
                    foreach (var s in sh.EnumerateArray())
                        if (s.GetString() is { } str)
                            sheets.Add(SparkyPaths.ResolveCachePath(str));
                }

                filmstrip = new FilmstripInfo
                {
                    TileWidth = fs.GetProperty("TileWidth").GetInt32(),
                    TileHeight = fs.GetProperty("TileHeight").GetInt32(),
                    AspectRatio = fs.GetProperty("AspectRatio").GetDouble(),
                    Columns = fs.GetProperty("Columns").GetInt32(),
                    Rows = fs.GetProperty("Rows").GetInt32(),
                    FramesPerSheet = fs.GetProperty("FramesPerSheet").GetInt32(),
                    SheetWidth = fs.GetProperty("SheetWidth").GetInt32(),
                    SheetHeight = fs.GetProperty("SheetHeight").GetInt32(),
                    IntervalSeconds = fs.GetProperty("IntervalSeconds").GetDouble(),
                    TotalFrames = fs.GetProperty("TotalFrames").GetInt32(),
                    TotalSheets = fs.GetProperty("TotalSheets").GetInt32(),
                    Sheets = sheets,
                };
            }
        }

        item.Metadata = new VideoMetadata
        {
            FilePath = srcPath,
            FileName = name,
            FileSizeBytes = size,
            Duration = duration,
            Width = filmstrip != null ? (int)(filmstrip.TileHeight * filmstrip.AspectRatio) : 1920,
            Height = filmstrip?.TileHeight ?? 1080,
        };

        if (!string.IsNullOrEmpty(videoProxyPath) && File.Exists(videoProxyPath))
        {
            item.VideoProxyMetadata = new VideoMetadata
            {
                FilePath = videoProxyPath,
                FileName = Path.GetFileName(videoProxyPath),
                FileSizeBytes = new FileInfo(videoProxyPath).Length,
                Duration = duration,
                Codec = VideoCodec.H265,
            };
        }

        if (!string.IsNullOrEmpty(posterPath) && File.Exists(posterPath))
        {
            item.ThumbnailMetadata = new ImageMetadata
            {
                FilePath = posterPath,
                FileName = Path.GetFileName(posterPath),
                FileSizeBytes = new FileInfo(posterPath).Length,
                Width = filmstrip?.TileWidth ?? 240,
                Height = filmstrip?.TileHeight ?? 135,
                Format = ImageFormat.Jpeg,
            };
        }

        item.FilmstripInfo = filmstrip;

        var audioItems = new List<AudioAsset>();
        for (var i = 0; i < audioTracks.Count; i++)
        {
            var trackPath = audioTracks[i];
            var pPath = i < peakTracks.Count ? peakTracks[i] : null;
            var apPath = i < audioPosters.Count ? audioPosters[i] : null;

            audioItems.Add(
                new AudioAsset
                {
                    Name = $"{name} [Track {i + 1}]",
                    PeaksPath = pPath,
                    Metadata = new AudioMetadata
                    {
                        FilePath = trackPath,
                        FileName = Path.GetFileName(trackPath),
                        FileSizeBytes = File.Exists(trackPath) ? new FileInfo(trackPath).Length : 0,
                        Duration = duration,
                        Codec = AudioCodec.Pcm,
                        SampleRateHz = 48000,
                        Channels = 2,
                        Layout = ChannelLayout.Stereo,
                        BitDepth = 16,
                    },
                    ThumbnailMetadata = !string.IsNullOrEmpty(apPath)
                        ? new ImageMetadata
                        {
                            FilePath = apPath,
                            FileName = Path.GetFileName(apPath),
                            Format = ImageFormat.Jpeg,
                        }
                        : null,
                }
            );
        }
        item.AudioProjectItems = audioItems;
    }

    private static void ParseAudio(
        AudioAsset item,
        string srcPath,
        string name,
        long size,
        TimeSpan duration,
        JsonElement artifacts
    )
    {
        string? posterPath = null;
        string? audioWavPath = null;
        string? peakPath = null;

        if (artifacts.ValueKind == JsonValueKind.Object)
        {
            if (
                artifacts.TryGetProperty("Poster", out var post)
                && post.ValueKind == JsonValueKind.String
            )
                posterPath = SparkyPaths.ResolveCachePath(post.GetString());

            if (
                artifacts.TryGetProperty("AudioTracks", out var at)
                && at.ValueKind == JsonValueKind.Array
            )
            {
                foreach (var el in at.EnumerateArray())
                {
                    audioWavPath = SparkyPaths.ResolveCachePath(el.GetString());
                    break;
                }
            }

            if (
                artifacts.TryGetProperty("PeakTracks", out var pt)
                && pt.ValueKind == JsonValueKind.Array
            )
            {
                foreach (var el in pt.EnumerateArray())
                {
                    peakPath = SparkyPaths.ResolveCachePath(el.GetString());
                    break;
                }
            }
        }

        item.Metadata = new AudioMetadata
        {
            FilePath = srcPath,
            FileName = name,
            FileSizeBytes = size,
            Duration = duration,
            SampleRateHz = 48000,
            Channels = 2,
        };

        if (!string.IsNullOrEmpty(audioWavPath) && File.Exists(audioWavPath))
        {
            item.ProxyMetadata = new AudioMetadata
            {
                FilePath = audioWavPath,
                FileName = Path.GetFileName(audioWavPath),
                FileSizeBytes = new FileInfo(audioWavPath).Length,
                Duration = duration,
                Codec = AudioCodec.Pcm,
                SampleRateHz = 48000,
                Channels = 2,
                BitDepth = 16,
            };
        }

        item.PeaksPath = peakPath;

        if (!string.IsNullOrEmpty(posterPath) && File.Exists(posterPath))
        {
            item.ThumbnailMetadata = new ImageMetadata
            {
                FilePath = posterPath,
                FileName = Path.GetFileName(posterPath),
                FileSizeBytes = new FileInfo(posterPath).Length,
                Format = ImageFormat.Jpeg,
            };
        }
    }

    private static void ParseImage(
        ImageAsset item,
        string srcPath,
        string name,
        long size,
        JsonElement artifacts
    )
    {
        string? imageProxyPath = null;
        string? posterPath = null;

        if (artifacts.ValueKind == JsonValueKind.Object)
        {
            if (
                artifacts.TryGetProperty("ImageProxy", out var ip)
                && ip.ValueKind == JsonValueKind.String
            )
                imageProxyPath = SparkyPaths.ResolveCachePath(ip.GetString());

            if (
                artifacts.TryGetProperty("Poster", out var post)
                && post.ValueKind == JsonValueKind.String
            )
                posterPath = SparkyPaths.ResolveCachePath(post.GetString());
        }

        item.Metadata = new ImageMetadata
        {
            FilePath = srcPath,
            FileName = name,
            FileSizeBytes = size,
        };

        if (!string.IsNullOrEmpty(imageProxyPath) && File.Exists(imageProxyPath))
        {
            item.ProxyMetadata = new ImageMetadata
            {
                FilePath = imageProxyPath,
                FileName = Path.GetFileName(imageProxyPath),
                FileSizeBytes = new FileInfo(imageProxyPath).Length,
                Format = ImageFormat.Jpeg,
            };
        }

        if (!string.IsNullOrEmpty(posterPath) && File.Exists(posterPath))
        {
            item.ThumbnailMetadata = new ImageMetadata
            {
                FilePath = posterPath,
                FileName = Path.GetFileName(posterPath),
                FileSizeBytes = new FileInfo(posterPath).Length,
                Format = ImageFormat.Jpeg,
            };
        }
    }
}