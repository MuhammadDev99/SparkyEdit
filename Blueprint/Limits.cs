using System;
using System.Collections.Generic;

namespace SparkyEdit.Limits;


public static class Media
{
    // ==========================================
    // Media Extension Categories
    // ==========================================
    public static readonly string[] SupportedVideoExtensions =
    [
        ".mp4",
        ".mov",
        ".mkv",
        ".avi",
        ".webm",
        ".wmv",
        ".m4v",
        ".gif"
    ];

    public static readonly string[] SupportedAudioExtensions =
    [
        ".mp3",
        ".wav",
        ".aac",
        ".flac",
        ".ogg",
        ".m4a",
        ".wma",
        ".aiff"
    ];

    public static readonly string[] SupportedImageExtensions =
    [
        ".png",
        ".jpg",
        ".jpeg",
        ".webp",
        ".bmp",
        ".tiff"
    ];

    // ==========================================
    // Combined Supported Extensions
    // ==========================================
    public static readonly string[] SupportedFileExtensions =
    [
        .. SupportedVideoExtensions,
        .. SupportedAudioExtensions,
        .. SupportedImageExtensions
    ];

    // Case-insensitive lookup set for O(1) validation
    private static readonly HashSet<string> SupportedExtensionSet =
        new(SupportedFileExtensions, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Checks whether the specified file extension is supported (e.g. ".mp4" or "mp4").
    /// </summary>
    public static bool IsSupportedExtension(string extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
            return false;

        string normalized = extension.StartsWith('.') ? extension : $".{extension}";
        return SupportedExtensionSet.Contains(normalized);
    }
}