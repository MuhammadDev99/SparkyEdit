namespace SparkyEdit.Features;

using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>
/// Where the media cache lives: "CacheRoot" in %LOCALAPPDATA%/SparkyEdit/config.json, otherwise
/// %LOCALAPPDATA%/SparkyEdit/.SparkyEditCache. <see cref="SparkyPaths.CacheRoot"/> reads it through <see cref="ReadRoot"/>, and the
/// settings window changes it through <see cref="SetPath"/>. Same file and same rules the old sparkyedit-cache-gen used, so an
/// existing setting keeps working.
/// </summary>
internal static class CacheConfig
{
    public const string FolderName = ".SparkyEditCache";
    private const string AppFolder = "SparkyEdit";

    public readonly record struct SetPathResult(bool Ok, string Message, string? Root);

    private static string AppDir
    {
        get
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(local))
                local = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(local, AppFolder);
        }
    }

    public static string ConfigFile => Path.Combine(AppDir, "config.json");

    /// <summary>%LOCALAPPDATA%/SparkyEdit/.SparkyEditCache (on the system drive).</summary>
    public static string DefaultRoot => Path.Combine(AppDir, FolderName);

    /// <summary>The configured cache folder, or <see cref="DefaultRoot"/> when nothing (valid) is configured.</summary>
    public static string ReadRoot()
    {
        try
        {
            string config = ConfigFile;
            if (File.Exists(config))
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(config));
                foreach (string key in new[] { "CacheRoot", "cache_root" })
                {
                    if (doc.RootElement.TryGetProperty(key, out JsonElement value)
                        && value.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(value.GetString()))
                        return value.GetString()!;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            // Unreadable config: fall back to the default.
        }

        return DefaultRoot;
    }

    /// <summary>Creates the folders the cache is made of.</summary>
    public static void EnsureDirs(string root)
    {
        foreach (string sub in new[]
        {
            "Metadata", "Video", "Audio", "Peaks", "Image",
            Path.Combine("Thumbnails", "Posters"),
            Path.Combine("Thumbnails", "Filmstrips"),
        })
            Directory.CreateDirectory(Path.Combine(root, sub));
    }

    /// <summary>
    /// Points the cache at a new folder (a .SparkyEditCache folder is made inside it). Never throws: a folder that cannot be used
    /// gives an error message. The config file is only rewritten after the folder was created and proven writable, so a bad or
    /// unplugged drive can never leave the cache pointing somewhere unusable.
    /// </summary>
    public static SetPathResult SetPath(string? input)
    {
        string raw = (input ?? string.Empty).Trim().Trim('"').Trim('\'');
        if (raw.Length == 0)
            return new SetPathResult(false, "No cache path was given.", null);
        if (raw.EndsWith(':'))
            raw += "\\";

        string target;
        try
        {
            if (raw == "~" || raw.StartsWith("~/") || raw.StartsWith("~\\"))
                raw = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), raw.Length > 2 ? raw[2..] : string.Empty);
            target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            return new SetPathResult(false, $"'{raw}' is not a valid path: {ex.Message}", null);
        }

        string? anchor = Path.GetPathRoot(target);
        if (!string.IsNullOrEmpty(anchor) && !Directory.Exists(anchor))
            return new SetPathResult(false, $"Drive or location '{anchor}' is not available. Check that it is connected.", null);
        if (File.Exists(target))
            return new SetPathResult(false, $"'{target}' is a file, not a folder.", null);

        string cacheDir = string.Equals(Path.GetFileName(target), FolderName, StringComparison.OrdinalIgnoreCase)
            ? target
            : Path.Combine(target, FolderName);

        try
        {
            EnsureDirs(cacheDir);
            string probe = Path.Combine(cacheDir, $".write_test_{Environment.ProcessId}");
            File.WriteAllBytes(probe, new byte[] { (byte)'o', (byte)'k' });
            File.Delete(probe);
        }
        catch (UnauthorizedAccessException)
        {
            return new SetPathResult(false, $"No permission to write to '{cacheDir}'.", null);
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException)
        {
            return new SetPathResult(false, $"Cannot use '{cacheDir}' as the cache folder: {ex.Message}", null);
        }

        try
        {
            Directory.CreateDirectory(AppDir);
            var config = new JsonObject { ["CacheRoot"] = cacheDir };
            CacheFiles.WriteJsonAtomic(ConfigFile, config);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new SetPathResult(false, $"Could not save the cache setting to '{ConfigFile}': {ex.Message}", null);
        }

        return new SetPathResult(true, "Saved.", cacheDir);
    }
}
