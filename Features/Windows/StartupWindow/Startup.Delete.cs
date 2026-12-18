namespace SparkyEdit.Features;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

/// <summary>Short, human text for sizes (shared by the startup window and the settings window).</summary>
internal static class SizeText
{
    public static string Format(long bytes)
    {
        if (bytes < 1024)
            return bytes + " B";

        string[] units = ["KB", "MB", "GB", "TB"];
        double value = bytes;
        int unit = -1;
        do
        {
            value /= 1024;
            unit++;
        }
        while (value >= 1024 && unit < units.Length - 1);

        return value.ToString(value >= 100 ? "0" : "0.#", System.Globalization.CultureInfo.CurrentCulture) + " " + units[unit];
    }
}

/// <summary>
/// Deletes a project from the disk: the .sparky file and its own sidecars (.bak, .tmp, .autosave), then its folder when that folder is
/// empty afterwards. Anything else in the folder (media the user put there) is left alone. It never touches the media cache.
/// Blocking: call it from a background thread.
/// </summary>
internal static class ProjectDeleter
{
    public readonly record struct Result(bool Ok, string Message, bool FolderKept);

    public static Result Delete(string path)
    {
        try
        {
            string full = Path.GetFullPath(path);
            if (!full.EndsWith(SparkyFormat.Extension, StringComparison.OrdinalIgnoreCase))
                return new Result(false, "This is not a SparkyEdit project file.", false);

            string[] files =
            [
                full,
                full + SparkyFormat.BackupSuffix,
                full + ".tmp",
                full + SparkyFormat.AutosaveSuffix,
                ProjectThumbnail.PathFor(full),
                ProjectThumbnail.PathFor(full) + ".tmp",
            ];

            var problems = new List<string>();
            foreach (string file in files)
            {
                try
                {
                    if (!File.Exists(file))
                        continue;

                    FileAttributes attributes = File.GetAttributes(file);
                    if ((attributes & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
                    File.Delete(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    problems.Add($"{Path.GetFileName(file)}: {ex.Message}");
                }
            }

            if (problems.Count > 0)
                return new Result(false, "Could not delete everything. " + string.Join(" ", problems), false);

            // The folder-per-project convention: <root>/<Name>/<Name>.sparky. Remove the <Name> folder only if nothing is left in it.
            bool kept = false;
            string? dir = Path.GetDirectoryName(full);
            if (dir != null
                && Path.GetPathRoot(dir) is { } root
                && !string.Equals(Path.TrimEndingDirectorySeparator(dir), Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase)
                && Directory.Exists(dir))
            {
                string leaf = Path.GetFileName(Path.TrimEndingDirectorySeparator(dir));
                if (string.Equals(leaf, Path.GetFileNameWithoutExtension(full), StringComparison.OrdinalIgnoreCase))
                {
                    if (Directory.EnumerateFileSystemEntries(dir).Any())
                        kept = true;
                    else
                        Directory.Delete(dir);
                }
            }

            return new Result(true, "Deleted.", kept);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new Result(false, ex.Message, false);
        }
    }

    /// <summary>True when an autosave copy sits next to the project (work that was never saved into the file itself).</summary>
    public static bool HasAutosave(string projectPath)
    {
        try
        {
            return File.Exists(projectPath + SparkyFormat.AutosaveSuffix);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }
}

/// <summary>
/// Reads the size of, and empties, the shared media cache folder (see <see cref="SparkyPaths.CacheRoot"/>). The settings window only
/// offers this when no project is open and the cache is not empty (see <see cref="CacheService"/>); a project opened later rebuilds what is missing.
/// </summary>
internal static class CacheMaintenance
{
    /// <summary>The name the cache generator gives the folder. Only a folder with exactly this name is ever emptied.</summary>
    public const string FolderName = ".SparkyEditCache";

    public readonly record struct Result(bool Ok, string Message, int FilesDeleted, long BytesFreed);

    /// <summary>The cache the editor is using right now.</summary>
    public static string Root => SparkyPaths.CacheRoot;

    /// <summary>Total size and file count. Never throws; unreadable parts count as zero.</summary>
    public static Task<(long Bytes, int Files)> MeasureAsync(string root) => Task.Run(() => Measure(root));

    private static (long Bytes, int Files) Measure(string root)
    {
        long bytes = 0;
        int files = 0;
        try
        {
            if (!Directory.Exists(root))
                return (0, 0);

            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (string file in Directory.EnumerateFiles(root, "*", options))
            {
                try
                {
                    bytes += new FileInfo(file).Length;
                    files++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // gone or locked: skip it
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // the folder cannot be listed: report what was counted
        }
        return (bytes, files);
    }

    /// <summary>Deletes everything inside the cache folder (the folder itself stays). Files that are in use are skipped and counted as failed.</summary>
    public static Task<Result> ClearAsync(string root) => Task.Run(() => Clear(root));

    private static Result Clear(string root)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(root))
                return new Result(false, "The cache folder is not known.", 0, 0);

            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            if (!string.Equals(Path.GetFileName(full), FolderName, StringComparison.OrdinalIgnoreCase))
                return new Result(false, $"Refusing to clear \"{full}\": it is not a {FolderName} folder.", 0, 0);

            if (!Directory.Exists(full))
                return new Result(true, "The cache is already empty.", 0, 0);

            int deleted = 0;
            int failed = 0;
            long freed = 0;

            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (string file in Directory.EnumerateFiles(full, "*", options))
            {
                try
                {
                    var info = new FileInfo(file);
                    long length = info.Length;
                    if (info.IsReadOnly)
                        info.IsReadOnly = false;
                    info.Delete();
                    deleted++;
                    freed += length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failed++;
                }
            }

            // Empty sub-folders go too (deepest first), the cache folder itself stays.
            var folders = new List<string>(Directory.EnumerateDirectories(full, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }));
            folders.Sort((a, b) => b.Length.CompareTo(a.Length));
            foreach (string folder in folders)
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(folder).Any())
                        Directory.Delete(folder);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // in use: leave it
                }
            }

            if (failed > 0)
                return new Result(false, $"Deleted {deleted} files ({SizeText.Format(freed)}), but {failed} could not be deleted because they are in use. Close the project and try again.", deleted, freed);

            return new Result(true, deleted == 0 ? "The cache was already empty." : $"Deleted {deleted} files ({SizeText.Format(freed)}).", deleted, freed);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new Result(false, "Could not clear the cache: " + ex.Message, 0, 0);
        }
    }
}
