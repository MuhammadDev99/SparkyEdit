namespace SparkyEdit.AssetPanel;

using SparkyEdit.Features;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TimelinePanel.Features;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

public sealed record CachedMediaResult(
    IReadOnlyList<Clip> Clips,
    IReadOnlyList<ClipViewState> ClipViews
);

public static class SparkyCacheLoader
{
    /// <summary>Where the cache generator writes (see <see cref="SparkyPaths.CacheRoot"/>). Not hardcoded: it follows CacheConfig.</summary>
    public static string DefaultCacheDirectory => SparkyPaths.CacheRoot;

    public static CachedMediaResult? LoadFromMetadataFile(
        string metadataJsonPath,
        Timeline timeline,
        int startFrame,
        int videoTrackIndex = 0,
        int audioTrackStartIndex = 1
    )
    {
        if (!File.Exists(metadataJsonPath))
            return null;

        try
        {
            string json = File.ReadAllText(metadataJsonPath);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string mediaType = root.GetProperty("MediaType").GetString() ?? "Video";
            string sourceName = root.TryGetProperty("SourceName", out var sn)
                ? sn.GetString() ?? "Unknown"
                : "Unknown";
            double durationSeconds = root.TryGetProperty("DurationSeconds", out var ds)
                ? ds.GetDouble()
                : 0.0;
            var durationSpan = TimeSpan.FromSeconds(durationSeconds);

            int fps = (int)Math.Round(timeline.FrameRate.ToFps());
            if (fps <= 0)
                fps = 30;

            int durationFrames = Math.Max(1, (int)Math.Round(durationSeconds * fps));

            var artifacts = root.GetProperty("Artifacts");
            string? poster =
                artifacts.TryGetProperty("Poster", out var p) && p.ValueKind == JsonValueKind.String
                    ? SparkyPaths.ResolveCachePath(p.GetString())
                    : null;
            string? imageProxy =
                artifacts.TryGetProperty("ImageProxy", out var ip)
                && ip.ValueKind == JsonValueKind.String
                    ? SparkyPaths.ResolveCachePath(ip.GetString())
                    : null;

            FilmstripInfo? filmstrip = null;
            if (
                artifacts.TryGetProperty("Filmstrip", out var fs)
                && fs.ValueKind == JsonValueKind.Object
            )
            {
                double interval = fs.TryGetProperty("IntervalSeconds", out var iv)
                    ? iv.GetDouble()
                    : 2.0;
                int totalFrames = fs.TryGetProperty("TotalFrames", out var tf) ? tf.GetInt32() : 0;
                int framesPerSheet = fs.TryGetProperty("FramesPerSheet", out var fpsheet)
                    ? fpsheet.GetInt32()
                    : 64;
                int cols = fs.TryGetProperty("Columns", out var c) ? c.GetInt32() : 8;
                int rows = fs.TryGetProperty("Rows", out var r) ? r.GetInt32() : 8;

                List<string> sheetList = [];
                if (
                    fs.TryGetProperty("Sheets", out var sheetsArray)
                    && sheetsArray.ValueKind == JsonValueKind.Array
                )
                {
                    foreach (var s in sheetsArray.EnumerateArray())
                    {
                        string? sp = SparkyPaths.ResolveCachePath(s.GetString());
                        if (!string.IsNullOrEmpty(sp))
                            sheetList.Add(sp);
                    }
                }

                filmstrip = new FilmstripInfo
                {
                    IntervalSeconds = interval,
                    TotalFrames = totalFrames,
                    FramesPerSheet = framesPerSheet,
                    Columns = cols,
                    Rows = rows,
                    Sheets = sheetList,
                };
            }

            List<string> peakTracks = [];
            if (
                artifacts.TryGetProperty("PeakTracks", out var pt)
                && pt.ValueKind == JsonValueKind.Array
            )
            {
                foreach (var peak in pt.EnumerateArray())
                {
                    string? peakPath = SparkyPaths.ResolveCachePath(peak.GetString());
                    if (!string.IsNullOrEmpty(peakPath))
                        peakTracks.Add(peakPath);
                }
            }

            var createdClips = new List<Clip>();
            var createdViews = new List<ClipViewState>();

            bool hasMultipleStreams = (
                mediaType.Equals("Video", StringComparison.OrdinalIgnoreCase)
                && peakTracks.Count > 0
            );
            int? sharedLinkId = hasMultipleStreams ? Clip.GenerateNextId() : null;

            if (mediaType.Equals("Video", StringComparison.OrdinalIgnoreCase))
            {

                var vAsset = new VideoAsset
                {
                    Id = Asset.GenerateNextId(),
                    Name = sourceName,
                    FilmstripInfo = filmstrip,
                    Metadata = new VideoMetadata { FileName = sourceName, Duration = durationSpan },
                };

                var vClip = new Clip
                {
                    TrackIndex = videoTrackIndex,
                    Type = ClipType.Video,
                    Start = startFrame,
                    Duration = durationFrames,
                    Asset = vAsset,
                    LinkId = sharedLinkId,
                };

                createdClips.Add(vClip);
                createdViews.Add(
                    new ClipViewState
                    {
                        Model = vClip,
                        Title = sourceName,
                        PosterPath = poster,
                        Filmstrip = filmstrip,
                        FilmstripMode = SettingsStore.Instance.Current.ClipVideoFilmstripLook.ToDisplayMode(),
                    }
                );

                for (int a = 0; a < peakTracks.Count; a++)
                {
                    var aAsset = new AudioAsset
                    {
                        Id = Asset.GenerateNextId(),
                        Name = $"{sourceName} [Audio {a + 1}]",
                        PeaksPath = peakTracks[a],
                        Metadata = new AudioMetadata
                        {
                            FileName = sourceName,
                            Duration = durationSpan,
                        },
                    };

                    var aClip = new Clip
                    {
                        TrackIndex = audioTrackStartIndex,
                        Type = ClipType.Audio,
                        Start = startFrame,
                        Duration = durationFrames,
                        Asset = aAsset,
                        LinkId = sharedLinkId,
                    };

                    createdClips.Add(aClip);
                    createdViews.Add(
                        new ClipViewState
                        {
                            Model = aClip,
                            Title = $"{sourceName} [Audio {a + 1}]",
                            PeakFilePath = peakTracks[a],
                            FilmstripMode = FilmstripDisplayMode.None,
                        }
                    );
                }
            }
            else if (mediaType.Equals("Audio", StringComparison.OrdinalIgnoreCase))
            {
                string? firstPeak = peakTracks.Count > 0 ? peakTracks[0] : null;

                var aAsset = new AudioAsset
                {
                    Id = Asset.GenerateNextId(),
                    Name = sourceName,
                    PeaksPath = firstPeak,
                    Metadata = new AudioMetadata { FileName = sourceName, Duration = durationSpan },
                };

                var aClip = new Clip
                {
                    TrackIndex = audioTrackStartIndex,
                    Type = ClipType.Audio,
                    Start = startFrame,
                    Duration = durationFrames,
                    Asset = aAsset,
                };

                createdClips.Add(aClip);
                createdViews.Add(
                    new ClipViewState
                    {
                        Model = aClip,
                        Title = sourceName,
                        PeakFilePath = firstPeak,
                        FilmstripMode = FilmstripDisplayMode.None,
                    }
                );
            }
            else if (mediaType.Equals("Image", StringComparison.OrdinalIgnoreCase))
            {
                int stillDuration = fps * 5;

                var imgAsset = new ImageAsset
                {
                    Id = Asset.GenerateNextId(),
                    Name = sourceName,
                    Metadata = new ImageMetadata { FileName = sourceName },
                };

                var imgClip = new Clip
                {
                    TrackIndex = videoTrackIndex,
                    Type = ClipType.Image,
                    Start = startFrame,
                    Duration = stillDuration,
                    Asset = imgAsset,
                };

                createdClips.Add(imgClip);
                createdViews.Add(
                    new ClipViewState
                    {
                        Model = imgClip,
                        Title = sourceName,
                        PosterPath = poster ?? imageProxy,
                        FilmstripMode = FilmstripDisplayMode.HeadFrameOnly,
                    }
                );
            }

            return new CachedMediaResult(createdClips, createdViews);
        }
        catch (Exception ex)
        {
            SparkyLogger.Log(
                $"Failed to parse '{metadataJsonPath}': {ex.Message}",
                "SparkyCacheLoader",
                "Assets"
            );
            return null;
        }
    }
}
