namespace SparkyEdit.AssetPanel;

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Looks through folders the user dropped on the Assets panel and counts what would be imported, BEFORE anything is imported (a whole drive or the Desktop can be dropped by accident).
/// Runs on a worker thread, can be cancelled, stops at <see cref="MaxFiles"/> supported files or <see cref="MaxEntries"/> entries looked at, and does not follow links / junctions
/// (they can lead back into the folder itself) or enter hidden and system folders.
/// </summary>
public sealed class FolderScan
{
    public const int MaxFiles = 5000;
    public const int MaxEntries = 400_000;

    /// <summary>Every supported file with the folder it is in, relative to what was dropped and including the dropped folder's own name ("Shots/Day 1").</summary>
    public List<(string File, string Folder)> Files { get; } = [];

    /// <summary>How many folders hold at least one supported file.</summary>
    public int FolderCount { get; private set; }

    /// <summary>Files that were looked at and are not supported media (skipped).</summary>
    public int Skipped { get; private set; }

    public long Bytes { get; private set; }

    /// <summary>Stopped before everything was looked at (too many files or entries): there is more than the list holds.</summary>
    public bool Stopped { get; private set; }

    /// <summary>A dropped folder is a whole drive or a big known folder (the user profile, Desktop, Documents, Downloads): worth a warning.</summary>
    public bool Broad { get; private set; }

    public static Task<FolderScan> RunAsync(IReadOnlyList<string> roots, CancellationToken cancel = default)
        => Task.Run(() => Scan(roots, cancel), cancel);

    private static FolderScan Scan(IReadOnlyList<string> roots, CancellationToken cancel)
    {
        var result = new FolderScan();
        var foldersWithFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int looked = 0;

        foreach (string root in roots)
        {
            string full = Path.GetFullPath(root);
            if (IsBroad(full))
                result.Broad = true;

            string rootName = new DirectoryInfo(full).Name.Trim('\\', '/', ':');
            if (string.IsNullOrWhiteSpace(rootName))
                rootName = full.Trim('\\', '/', ':'); // a drive: "C"
            if (string.IsNullOrWhiteSpace(rootName))
                rootName = "Folder";

            var stack = new Stack<(string Dir, string Folder)>();
            stack.Push((full, AssetFolders.Normalize(rootName)));

            while (stack.Count > 0)
            {
                cancel.ThrowIfCancellationRequested();
                (string dir, string folder) = stack.Pop();

                try
                {
                    foreach (string file in Directory.EnumerateFiles(dir))
                    {
                        if (++looked > MaxEntries)
                        {
                            result.Stopped = true;
                            goto Done;
                        }
                        if (Core.IsSupported(file) && !file.EndsWith(ModelImporter.ZipExtension, StringComparison.OrdinalIgnoreCase)) // a zip inside a folder is not taken as a model
                        {
                            if (result.Files.Count >= MaxFiles)
                            {
                                result.Stopped = true;
                                goto Done;
                            }
                            result.Files.Add((file, folder));
                            foldersWithFiles.Add(folder);
                            try { result.Bytes += new FileInfo(file).Length; } catch (IOException) { }
                        }
                        else
                        {
                            result.Skipped++;
                        }
                    }

                    foreach (string sub in Directory.EnumerateDirectories(dir))
                    {
                        if (++looked > MaxEntries)
                        {
                            result.Stopped = true;
                            goto Done;
                        }
                        FileAttributes attributes;
                        try { attributes = File.GetAttributes(sub); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System)) != 0)
                            continue;
                        stack.Push((sub, AssetFolders.Join(folder, Path.GetFileName(sub))));
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // a folder that cannot be read is left out
                }
            }
        }

    Done:
        result.FolderCount = foldersWithFiles.Count;
        return result;
    }

    private static bool IsBroad(string full)
    {
        string trimmed = full.TrimEnd('\\', '/');
        if (string.Equals(Path.GetPathRoot(full)?.TrimEnd('\\', '/'), trimmed, StringComparison.OrdinalIgnoreCase))
            return true; // a drive
        foreach (Environment.SpecialFolder special in new[]
        {
            Environment.SpecialFolder.UserProfile,
            Environment.SpecialFolder.DesktopDirectory,
            Environment.SpecialFolder.MyDocuments,
            Environment.SpecialFolder.Windows,
            Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86,
        })
        {
            string path = Environment.GetFolderPath(special);
            if (!string.IsNullOrEmpty(path) && string.Equals(path.TrimEnd('\\', '/'), trimmed, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        string downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        return string.Equals(downloads.TrimEnd('\\', '/'), trimmed, StringComparison.OrdinalIgnoreCase);
    }
}
