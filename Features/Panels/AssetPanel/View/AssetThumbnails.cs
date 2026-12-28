namespace SparkyEdit.AssetPanel;

using Avalonia.Media.Imaging;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading.Tasks;

/// <summary>
/// Decodes poster / image files into small bitmaps off the UI thread and keeps them, so scrolling,
/// filtering and rebuilding cards never decode the same file twice.
/// </summary>
internal static class AssetThumbnails
{
    private static readonly ConcurrentDictionary<string, Bitmap> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static async Task<Bitmap?> LoadAsync(string? path, int decodeWidth = 256)
    {
        if (string.IsNullOrEmpty(path))
            return null;

        if (Cache.TryGetValue(path, out var hit))
            return hit;

        var bmp = await Task.Run<Bitmap?>(() =>
        {
            try
            {
                if (!File.Exists(path))
                    return null;

                using var fs = File.OpenRead(path);
                return Bitmap.DecodeToWidth(fs, decodeWidth, BitmapInterpolationMode.MediumQuality);
            }
            catch (Exception ex)
            {
                SparkyEdit.Features.CrashReportService.Instance.ReportNonFatalException(ex, "thumbnail_load_error");
                return null;
            }
        });

        if (bmp != null)
            Cache[path] = bmp;

        return bmp;
    }
}
