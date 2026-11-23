namespace SparkyEdit.AssetPanel;

using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// The folders of the Assets panel. A folder is only a place to keep assets in the panel (nothing on disk, nothing on the timeline changes): the project remembers
/// which folder every asset is in. A path is the folder names joined with "/" ("Shots/Day 1"); "" is the top of the panel. An asset that is not placed is at the top.
/// Used from the UI thread (the panel, the project load / save). <see cref="Revision"/> grows with every change, the project is unsaved when it differs from the saved one.
/// </summary>
public static class AssetFolders
{
    private static readonly object s_gate = new();
    private static readonly HashSet<string> s_folders = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<int, string> s_place = [];

    private static int s_revision;

    /// <summary>Grows after every change (like <c>RotoLibrary.Revision</c>).</summary>
    public static int Revision => s_revision;

    /// <summary>A folder or a placement changed.</summary>
    public static event Action? Changed;

    /// <summary>The whole set was replaced (a project was opened or a new one started): the panel goes back to the top.</summary>
    public static event Action? Replaced;

    // ---- paths ----

    /// <summary>Forward slashes, no empty parts, no spaces around the names.</summary>
    public static string Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;
        string[] parts = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join('/', parts.Where(p => p != "." && p != ".."));
    }

    public static string Join(string parent, string name)
    {
        string n = Normalize(name);
        string p = Normalize(parent);
        return p.Length == 0 ? n : n.Length == 0 ? p : p + "/" + n;
    }

    public static string ParentOf(string path)
    {
        int slash = path.LastIndexOf('/');
        return slash < 0 ? string.Empty : path[..slash];
    }

    public static string NameOf(string path)
    {
        int slash = path.LastIndexOf('/');
        return slash < 0 ? path : path[(slash + 1)..];
    }

    private static bool IsInside(string path, string folder)
        => folder.Length == 0 || string.Equals(path, folder, StringComparison.OrdinalIgnoreCase) || path.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase);

    // ---- reading ----

    public static bool Exists(string folder)
    {
        lock (s_gate)
            return s_folders.Contains(Normalize(folder));
    }

    /// <summary>The folder directly inside <paramref name="parent"/>, by name.</summary>
    public static IReadOnlyList<string> Children(string parent)
    {
        string p = Normalize(parent);
        lock (s_gate)
        {
            return [.. s_folders
                .Where(f => string.Equals(ParentOf(f), p, StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => NameOf(f), StringComparer.CurrentCultureIgnoreCase)];
        }
    }

    /// <summary>Every folder, in path order (for a "Move to folder" list).</summary>
    public static IReadOnlyList<string> All()
    {
        lock (s_gate)
            return [.. s_folders.OrderBy(f => f, StringComparer.CurrentCultureIgnoreCase)];
    }

    public static string FolderOf(int assetId)
    {
        lock (s_gate)
            return s_place.TryGetValue(assetId, out string? f) ? f : string.Empty;
    }

    /// <summary>How many existing assets are in <paramref name="folder"/> or any folder inside it.</summary>
    public static int CountIn(string folder, Func<int, bool> exists)
    {
        string p = Normalize(folder);
        lock (s_gate)
            return s_place.Count(kv => IsInside(kv.Value, p) && exists(kv.Key));
    }

    // ---- changing ----

    /// <summary>Makes the folder (and the ones above it). Returns its normalised path ("" when the name was empty).</summary>
    public static string Create(string path)
    {
        string p = Normalize(path);
        if (p.Length == 0)
            return p;
        bool changed = false;
        lock (s_gate)
        {
            string walk = string.Empty;
            foreach (string part in p.Split('/'))
            {
                walk = walk.Length == 0 ? part : walk + "/" + part;
                changed |= s_folders.Add(walk);
            }
            // a name that already exists with other letters keeps its own spelling
            p = s_folders.TryGetValue(p, out string? actual) ? actual : p;
        }
        if (changed)
            Raise();
        return p;
    }

    /// <summary>Puts the assets in the folder (made when it does not exist yet); "" = the top.</summary>
    public static void Place(IEnumerable<int> assetIds, string folder)
    {
        string target = Create(folder);
        bool changed = false;
        lock (s_gate)
        {
            foreach (int id in assetIds)
            {
                if (target.Length == 0)
                {
                    changed |= s_place.Remove(id);
                }
                else if (!s_place.TryGetValue(id, out string? now) || !string.Equals(now, target, StringComparison.Ordinal))
                {
                    s_place[id] = target;
                    changed = true;
                }
            }
        }
        if (changed)
            Raise();
    }

    /// <summary>Gives the folder another name (the same place). False when the name is empty or taken.</summary>
    public static bool Rename(string folder, string newName)
    {
        string source = Normalize(folder);
        string name = Normalize(newName.Replace('/', ' ').Replace('\\', ' '));
        if (source.Length == 0 || name.Length == 0)
            return false;
        string to = Join(ParentOf(source), name);
        if (string.Equals(source, to, StringComparison.Ordinal))
            return true;
        lock (s_gate)
        {
            if (!s_folders.Contains(source) || (s_folders.Contains(to) && !string.Equals(source, to, StringComparison.OrdinalIgnoreCase)))
                return false;

            string Moved(string path) => IsInside(path, source) ? to + path[source.Length..] : path;

            string[] renamed = [.. s_folders.Select(Moved)];
            s_folders.Clear();
            foreach (string f in renamed)
                s_folders.Add(f);
            foreach (int id in s_place.Keys.ToArray())
                s_place[id] = Moved(s_place[id]);
        }
        Raise();
        return true;
    }

    /// <summary>
    /// Moves the folders (with everything inside them) into <paramref name="targetParent"/> ("" = the top). A folder is skipped when it does not exist,
    /// when the target is the folder itself or inside it, when it already is in the target, or when the target has a folder of that name. Returns how many moved.
    /// </summary>
    public static int Move(IEnumerable<string> folders, string targetParent)
    {
        string target = Create(targetParent);
        string[] sources = [.. folders.Select(Normalize).Where(f => f.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];
        // a folder inside another cut folder travels with it
        sources = [.. sources.Where(f => !sources.Any(o => !string.Equals(o, f, StringComparison.OrdinalIgnoreCase) && IsInside(f, o)))];
        int moved = 0;
        lock (s_gate)
        {
            foreach (string source in sources)
            {
                if (!s_folders.Contains(source) || IsInside(target, source) || string.Equals(ParentOf(source), target, StringComparison.OrdinalIgnoreCase))
                    continue;
                string to = Join(target, NameOf(source));
                if (s_folders.Contains(to))
                    continue;

                string Moved(string path) => IsInside(path, source) ? to + path[source.Length..] : path;

                string[] renamed = [.. s_folders.Select(Moved)];
                s_folders.Clear();
                foreach (string f in renamed)
                    s_folders.Add(f);
                foreach (int id in s_place.Keys.ToArray())
                    s_place[id] = Moved(s_place[id]);
                moved++;
            }
        }
        if (moved > 0)
            Raise();
        return moved;
    }

    /// <summary>Removes the folder and the ones inside it. The assets that were in them move up to the folder above.</summary>
    public static void Delete(string folder)
    {
        string f = Normalize(folder);
        if (f.Length == 0)
            return;
        string parent = ParentOf(f);
        bool changed = false;
        lock (s_gate)
        {
            changed |= s_folders.RemoveWhere(x => IsInside(x, f)) > 0;
            foreach (int id in s_place.Where(kv => IsInside(kv.Value, f)).Select(kv => kv.Key).ToArray())
            {
                if (parent.Length == 0)
                    s_place.Remove(id);
                else
                    s_place[id] = parent;
                changed = true;
            }
        }
        if (changed)
            Raise();
    }

    // ---- project ----

    /// <summary>What the project file keeps: every folder with the ids of the assets in it (an empty folder is kept too).</summary>
    public static IReadOnlyList<(string Path, int[] Assets)> Snapshot(Func<int, bool> exists)
    {
        lock (s_gate)
        {
            return [.. s_folders
                .OrderBy(f => f, StringComparer.Ordinal)
                .Select(f => (f, s_place.Where(kv => string.Equals(kv.Value, f, StringComparison.OrdinalIgnoreCase) && exists(kv.Key)).Select(kv => kv.Key).OrderBy(i => i).ToArray()))];
        }
    }

    /// <summary>A project was opened (or a new one started): replaces everything. Raises <see cref="Replaced"/>, not <see cref="Changed"/>-driven dirtiness is up to the caller (the saved revision is taken after).</summary>
    public static void ReplaceAll(IEnumerable<(string Path, IEnumerable<int> Assets)>? folders)
    {
        lock (s_gate)
        {
            s_folders.Clear();
            s_place.Clear();
            if (folders != null)
            {
                foreach ((string path, IEnumerable<int> assets) in folders)
                {
                    string p = Normalize(path);
                    if (p.Length == 0)
                        continue;
                    string walk = string.Empty;
                    foreach (string part in p.Split('/'))
                    {
                        walk = walk.Length == 0 ? part : walk + "/" + part;
                        s_folders.Add(walk);
                    }
                    foreach (int id in assets ?? [])
                        s_place[id] = p;
                }
            }
        }
        s_revision++;
        Replaced?.Invoke();
        Changed?.Invoke();
    }

    private static void Raise()
    {
        s_revision++;
        Changed?.Invoke();
    }
}
