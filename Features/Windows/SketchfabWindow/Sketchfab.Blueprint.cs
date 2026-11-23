namespace SparkyEdit.Features;

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

/// <summary>How the Sketchfab search orders its results.</summary>
public enum SketchfabSort
{
    /// <summary>Sketchfab's own ranking (the default of its search).</summary>
    Relevance,
    MostLiked,
    MostViewed,
    Newest
}

/// <summary>One model of a Sketchfab search result: only what the cards show and what the download needs.</summary>
public sealed record SketchfabModel
{
    public string Uid { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Author { get; init; } = string.Empty;
    public string ThumbnailUrl { get; init; } = string.Empty;

    /// <summary>A bigger picture (about 500 px wide) for the AI's search results; empty when Sketchfab sent none.</summary>
    public string PreviewUrl { get; init; } = string.Empty;
    public string ViewerUrl { get; init; } = string.Empty;
    public int FaceCount { get; init; }
    public int LikeCount { get; init; }
    public int ViewCount { get; init; }
    public bool IsDownloadable { get; init; }
}

public sealed record SketchfabSearchOptions(string Query, SketchfabSort Sort, bool DownloadableOnly);

/// <summary>One page of results. <see cref="NextUrl"/> is null on the last page.</summary>
public sealed record SketchfabPage(IReadOnlyList<SketchfabModel> Models, string? NextUrl);

/// <summary>Where Sketchfab says the file can be fetched from. The URL is temporary (it expires after a few minutes) and must be used without the API token.</summary>
public sealed record SketchfabArchive(string Url, long SizeBytes, string Extension);

/// <summary>
/// Written next to every download (<c>&lt;file&gt;.sketchfab.json</c>): keeps the author and license with the file, because most Sketchfab
/// models are Creative Commons and need credit when they are used, and lets the "Downloaded" list show real names.
/// </summary>
public sealed class SketchfabSidecar
{
    public string Uid { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Author { get; set; } = string.Empty;
    public string License { get; set; } = string.Empty;
    public string ViewerUrl { get; set; } = string.Empty;
    public DateTime DownloadedAtUtc { get; set; }
}

/// <summary>One model as its own page describes it (the same fields as a search result) plus its license label. For the MCP download tool, which has only a uid.</summary>
public sealed record SketchfabModelInfo(SketchfabModel Model, string License);

/// <summary>What the model page says beyond the search result: license, author and a preview picture.</summary>
public sealed record SketchfabDetails(string License, string Author, string ThumbnailUrl);

/// <summary>A problem talking to Sketchfab with a message fit for the user. <see cref="IsAuthProblem"/>: the API token is missing or was refused.</summary>
public sealed class SketchfabException : Exception
{
    public bool IsAuthProblem { get; }

    public SketchfabException(string message, bool isAuthProblem = false, Exception? inner = null) : base(message, inner)
    {
        IsAuthProblem = isAuthProblem;
    }
}

/// <summary>A file in the downloads folder, for the "Downloaded" list.</summary>
public sealed record SketchfabFile(string Path, string DisplayName, string Author, string License, long SizeBytes, DateTime ModifiedUtc);

/// <summary>
/// The downloads folder. <see cref="Root"/> is a setting (<see cref="AppSettings.SketchfabDownloadsFolder"/>), empty = <see cref="SparkyPaths.DefaultSketchfabRoot"/>.
/// File names are "&lt;model name&gt; [&lt;first 8 characters of the uid&gt;].zip", so the same model is never downloaded twice and a file can be matched back to its model.
/// </summary>
public static class SketchfabLibrary
{
    public const string SidecarSuffix = ".sketchfab.json";
    public const string ThumbnailSuffix = ".thumb.jpg";

    /// <summary>The preview picture saved next to a download (made when it is downloaded, or the first time the "Downloaded" list needs it).</summary>
    public static string ThumbPath(string file) => file + ThumbnailSuffix;

    public static string Root
    {
        get
        {
            string custom = SettingsStore.Instance.Current.SketchfabDownloadsFolder;
            return string.IsNullOrWhiteSpace(custom) ? SparkyPaths.DefaultSketchfabRoot : custom.Trim();
        }
    }

    /// <summary>The path a model's archive is saved to (not created yet).</summary>
    public static string PathFor(SketchfabModel model, string extension)
    {
        string name = SparkyPaths.SanitizeName(model.Name);
        if (name.Length > 60)
            name = name[..60].TrimEnd('.', ' ');

        string shortUid = ShortUid(model.Uid);
        return System.IO.Path.Combine(Root, $"{name} [{shortUid}]{extension}");
    }

    private static string ShortUid(string uid) => uid.Length <= 8 ? uid : uid[..8];

    /// <summary>The file already downloaded for <paramref name="uid"/>, or null.</summary>
    public static string? FindFile(string uid)
    {
        try
        {
            string root = Root;
            if (!Directory.Exists(root))
                return null;

            string tag = $"[{ShortUid(uid)}]";
            foreach (string file in Directory.EnumerateFiles(root))
            {
                string ext = System.IO.Path.GetExtension(file);
                if (!ext.Equals(".zip", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".glb", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (System.IO.Path.GetFileNameWithoutExtension(file).EndsWith(tag, StringComparison.OrdinalIgnoreCase) && new FileInfo(file).Length > 0)
                    return file;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }

        return null;
    }

    /// <summary>Everything in the downloads folder that the model import accepts, newest first. Reads the files' metadata, so call it off the UI thread for big folders.</summary>
    public static List<SketchfabFile> List()
    {
        var result = new List<SketchfabFile>();
        try
        {
            string root = Root;
            if (!Directory.Exists(root))
                return result;

            foreach (string file in Directory.EnumerateFiles(root))
            {
                string ext = System.IO.Path.GetExtension(file);
                if (!SparkyEdit.AssetPanel.ModelImporter.SourceExtensions.Contains(ext))
                    continue;

                var info = new FileInfo(file);
                SketchfabSidecar? side = ReadSidecar(file);
                string name = !string.IsNullOrWhiteSpace(side?.Name) ? side!.Name : System.IO.Path.GetFileNameWithoutExtension(file);
                result.Add(new SketchfabFile(file, name, side?.Author ?? string.Empty, side?.License ?? string.Empty, info.Length, info.LastWriteTimeUtc));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        result.Sort((a, b) => b.ModifiedUtc.CompareTo(a.ModifiedUtc));
        return result;
    }

    public static SketchfabSidecar? ReadSidecar(string file)
    {
        try
        {
            string path = file + SidecarSuffix;
            return File.Exists(path)
                ? Newtonsoft.Json.JsonConvert.DeserializeObject<SketchfabSidecar>(File.ReadAllText(path))
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Newtonsoft.Json.JsonException)
        {
            return null;
        }
    }

    public static void WriteSidecar(string file, SketchfabSidecar sidecar)
    {
        try
        {
            File.WriteAllText(file + SidecarSuffix, Newtonsoft.Json.JsonConvert.SerializeObject(sidecar, Newtonsoft.Json.Formatting.Indented));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"[Sketchfab] Could not write the license file for '{file}': {ex.Message}");
        }
    }

    /// <summary>Deletes a downloaded file together with its license file.</summary>
    public static void Delete(string file)
    {
        File.Delete(file);
        foreach (string extra in new[] { file + SidecarSuffix, ThumbPath(file) })
        {
            if (File.Exists(extra))
                File.Delete(extra);
        }
    }
}
