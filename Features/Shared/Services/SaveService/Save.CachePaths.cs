namespace SparkyEdit.Features;

using SparkyEdit.AssetPanel;
using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// Copies of asset metadata with their CACHE paths rewritten (proxies, thumbnails, filmstrip sheets). Projects store these
/// relative to <see cref="SparkyPaths.CacheRoot"/> so they survive a moved cache folder or another machine; on load they are
/// resolved back to absolute paths. Source media paths (Video / Audio / Image) are not cache files and are never touched here.
/// The metadata classes are init-only, so a rewrite is a copy. If a property is added to one of them, add it below too.
/// </summary>
internal static class SaveCachePaths
{
    // ---- to project (absolute -> cache-relative) ----

    public static VideoMetadata? ToRelative(VideoMetadata? m) => Map(m, Rel);
    public static AudioMetadata? ToRelative(AudioMetadata? m) => Map(m, Rel);
    public static ImageMetadata? ToRelative(ImageMetadata? m) => Map(m, Rel);
    public static FilmstripInfo? ToRelative(FilmstripInfo? m) => Map(m, Rel);

    // ---- from project (cache-relative -> absolute; absolute paths from older files pass through) ----

    public static VideoMetadata? ToAbsolute(VideoMetadata? m) => Map(m, Abs);
    public static AudioMetadata? ToAbsolute(AudioMetadata? m) => Map(m, Abs);
    public static ImageMetadata? ToAbsolute(ImageMetadata? m) => Map(m, Abs);
    public static FilmstripInfo? ToAbsolute(FilmstripInfo? m) => Map(m, Abs);

    private static string Rel(string path) => SparkyPaths.ToCacheRelativePath(path);

    private static string Abs(string path) => SparkyPaths.ResolveCachePath(path);

    private static VideoMetadata? Map(VideoMetadata? m, Func<string, string> f) =>
        m is null
            ? null
            : new VideoMetadata
            {
                FilePath = f(m.FilePath),
                FileName = m.FileName,
                FileSizeBytes = m.FileSizeBytes,
                Duration = m.Duration,
                Width = m.Width,
                Height = m.Height,
                FrameRate = m.FrameRate,
                PixelAspectRatio = m.PixelAspectRatio,
                Rotation = m.Rotation,
                Codec = m.Codec,
                BitDepth = m.BitDepth,
                HasAlpha = m.HasAlpha,
                IsInterlaced = m.IsInterlaced,
                Hdr = m.Hdr,
                EmbeddedAudio = m.EmbeddedAudio,
            };

    private static AudioMetadata? Map(AudioMetadata? m, Func<string, string> f) =>
        m is null
            ? null
            : new AudioMetadata
            {
                FilePath = f(m.FilePath),
                FileName = m.FileName,
                FileSizeBytes = m.FileSizeBytes,
                Duration = m.Duration,
                Codec = m.Codec,
                SampleRateHz = m.SampleRateHz,
                Channels = m.Channels,
                Layout = m.Layout,
                BitDepth = m.BitDepth,
            };

    private static ImageMetadata? Map(ImageMetadata? m, Func<string, string> f) =>
        m is null
            ? null
            : new ImageMetadata
            {
                FilePath = f(m.FilePath),
                FileName = m.FileName,
                FileSizeBytes = m.FileSizeBytes,
                Width = m.Width,
                Height = m.Height,
                Format = m.Format,
                HasAlpha = m.HasAlpha,
                BitDepth = m.BitDepth,
            };

    private static FilmstripInfo? Map(FilmstripInfo? m, Func<string, string> f) =>
        m is null
            ? null
            : new FilmstripInfo
            {
                TileWidth = m.TileWidth,
                TileHeight = m.TileHeight,
                AspectRatio = m.AspectRatio,
                Columns = m.Columns,
                Rows = m.Rows,
                FramesPerSheet = m.FramesPerSheet,
                SheetWidth = m.SheetWidth,
                SheetHeight = m.SheetHeight,
                IntervalSeconds = m.IntervalSeconds,
                TotalFrames = m.TotalFrames,
                TotalSheets = m.TotalSheets,
                Sheets = [.. m.Sheets.Select(f)],
            };
}
