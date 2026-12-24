namespace SparkyEdit.AssetPanel;

using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

/// <summary>
/// Persists disk folders linked into the Assets panel's Library view (e.g. an SFX or meme library folder).
/// Stored separately in <c>%AppData%/SparkyEdit/Library/linked_folders.json</c> so <c>.sparky</c> project
/// files and <c>library.sparky</c> never change and nothing is probed until a folder is opened.
/// </summary>
internal static class LinkedFoldersStore
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "SparkyEdit",
        "Library",
        "linked_folders.json");

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static readonly List<string> s_folders = [];
    private static bool s_loaded;

    public static event Action? Changed;

    public static IReadOnlyList<string> Folders
    {
        get
        {
            EnsureLoaded();
            return s_folders;
        }
    }

    public static bool Add(string folderPath)
    {
        EnsureLoaded();
        string normalized = Normalize(folderPath);
        if (normalized.Length == 0 || !Directory.Exists(normalized))
            return false;

        if (s_folders.Any(f => PathComparer.Equals(f, normalized)))
            return false;

        s_folders.Add(normalized);
        Save();
        Changed?.Invoke();
        return true;
    }

    public static bool Remove(string folderPath)
    {
        EnsureLoaded();
        string normalized = Normalize(folderPath);
        int idx = s_folders.FindIndex(f => PathComparer.Equals(f, normalized));
        if (idx < 0)
            return false;

        s_folders.RemoveAt(idx);
        Save();
        Changed?.Invoke();
        return true;
    }

    private static void EnsureLoaded()
    {
        if (s_loaded)
            return;
        s_loaded = true;

        try
        {
            if (!File.Exists(FilePath))
                return;

            string json = File.ReadAllText(FilePath);
            List<string>? raw = JsonConvert.DeserializeObject<List<string>>(json);
            if (raw == null)
                return;

            var seen = new HashSet<string>(PathComparer);
            foreach (string entry in raw)
            {
                string norm = Normalize(entry);
                if (norm.Length > 0 && seen.Add(norm))
                    s_folders.Add(norm);
            }
        }
        catch
        {
            s_folders.Clear();
        }
    }

    private static void Save()
    {
        try
        {
            string? dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string temp = FilePath + ".tmp";
            string json = JsonConvert.SerializeObject(s_folders, Formatting.Indented);
            File.WriteAllText(temp, json);
            File.Move(temp, FilePath, overwrite: true);
        }
        catch
        {
            // Keep in-memory list active even if writing failed.
        }
    }

    public static string Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;

        try
        {
            string full = Path.GetFullPath(path.Trim());
            string root = Path.GetPathRoot(full) ?? string.Empty;
            if (!string.Equals(full, root, StringComparison.Ordinal))
                full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return full;
        }
        catch
        {
            return string.Empty;
        }
    }
}
