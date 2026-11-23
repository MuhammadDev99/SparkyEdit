namespace SparkyEdit.AssetPanel;

using SparkyEdit.Features;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

/// <summary>
/// The asset LIBRARY: assets (and folders of them) kept for every project, next to the project's own pool. It lives in one file,
/// <c>%AppData%/SparkyEdit/Library/library.sparky</c>, written in the project file format (assets, the timelines of sequences, folders), so it is read and rebuilt by the same code.
/// Nothing is shared by id: saving to the library COPIES an asset in, adding it to a project copies it out again. The library keeps each thing once (see <see cref="SparkyMapper.LibraryKey"/>):
/// a file is its path, a text its look and wording, a sequence its name and content.
/// Used from the UI thread only.
/// </summary>
internal static class AssetLibrary
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SparkyEdit", "Library", "library.sparky");

    // ---- what is stored (the file) ----
    private static List<AssetDto> s_assets = [];
    private static List<TimelineDto> s_timelines = [];
    private static readonly HashSet<string> s_folders = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<int, string> s_place = [];

    // ---- what is derived from it (rebuilt after every change) ----
    private static List<Asset> s_built = [];
    private static Dictionary<int, string> s_failed = [];
    private static Dictionary<string, int> s_keys = [];   // every asset of the file by its key
    private static HashSet<int> s_topIds = [];             // the assets that show in the library (the others are only needed by sequences)

    private static bool s_loaded;

    /// <summary>The library changed (assets or folders).</summary>
    public static event Action? Changed;

    // =========================================================================
    // LOAD / SAVE
    // =========================================================================

    private static void EnsureLoaded()
    {
        if (s_loaded)
            return;
        s_loaded = true;

        try
        {
            if (File.Exists(FilePath))
            {
                SparkyFile file = SparkyIo.Read(FilePath);
                s_assets = [.. file.Assets];
                s_timelines = [.. file.Timelines];
                foreach (AssetFolderDto folder in file.AssetFolders ?? [])
                {
                    string path = AssetFolders.Normalize(folder.Path);
                    if (path.Length == 0)
                        continue;
                    CreateFolderPath(path);
                    foreach (int id in folder.Assets)
                        s_place[id] = path;
                }
            }
        }
        catch (Exception ex)
        {
            // A damaged library must not stop the app: it starts empty (the file is only replaced by the next save, the .bak of the previous one stays)
            Debug.WriteLine($"Library could not be read: {ex.Message}");
            s_assets = [];
            s_timelines = [];
            s_folders.Clear();
            s_place.Clear();
        }

        Rebuild();
    }

    private static SparkyFile ToFile() => new()
    {
        WrittenBy = "Library",
        SavedAtUtc = DateTime.UtcNow.ToString("O"),
        Project = new ProjectDto { Name = "Library" },
        Assets = s_assets,
        Timelines = s_timelines,
        AssetFolders =
        [
            .. s_folders
                .OrderBy(f => f, StringComparer.Ordinal)
                .Select(f => new AssetFolderDto
                {
                    Path = f,
                    Assets = [.. s_place.Where(kv => string.Equals(kv.Value, f, StringComparison.OrdinalIgnoreCase) && s_topIds.Contains(kv.Key)).Select(kv => kv.Key).OrderBy(i => i)],
                }),
        ],
    };

    private static void Persist()
    {
        try
        {
            SparkyIo.Write(FilePath, ToFile());
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Library could not be saved: {ex.Message}");
        }
    }

    /// <summary>Makes the asset objects (the cards show these) and the dedupe keys from what is stored.</summary>
    private static void Rebuild()
    {
        var byId = s_assets.GroupBy(a => a.Id).ToDictionary(g => g.Key, g => g.First());
        var timelineById = s_timelines.GroupBy(t => t.Id).ToDictionary(g => g.Key, g => g.First());

        s_keys = [];
        foreach (AssetDto dto in s_assets)
            s_keys.TryAdd(SparkyMapper.LibraryKey(dto, byId, timelineById), dto.Id);
        s_topIds = [.. s_assets.Where(a => a.InPool).Select(a => a.Id)];

        try
        {
            LoadedProject loaded = SparkyMapper.Build(ToFile(), null, []);
            s_built = [.. loaded.PoolAssets.OrderBy(a => a.Id)];
            s_failed = new Dictionary<int, string>(loaded.FailedAssets);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Library could not be rebuilt: {ex.Message}");
            s_built = [];
            s_failed = [];
        }
    }

    private static void Commit()
    {
        Rebuild();
        Persist();
        Changed?.Invoke();
    }

    // =========================================================================
    // READING
    // =========================================================================

    /// <summary>The assets of the library, oldest first (the cards are made from these).</summary>
    public static IReadOnlyList<Asset> Assets
    {
        get
        {
            EnsureLoaded();
            return s_built;
        }
    }

    /// <summary>Why an asset of the library cannot be used (its media is offline), or null.</summary>
    public static string? FailureOf(int id)
    {
        EnsureLoaded();
        return s_failed.TryGetValue(id, out string? why) ? why : null;
    }

    /// <summary>True when the library already holds this asset (the same file, text, sequence ...).</summary>
    public static bool IsSaved(Asset asset)
    {
        EnsureLoaded();
        if (!SparkyMapper.CanSaveToLibrary(asset))
            return false;
        SparkyFile capture = SparkyMapper.CaptureForLibrary([asset]);
        var byId = capture.Assets.ToDictionary(a => a.Id);
        var timelineById = capture.Timelines.ToDictionary(t => t.Id);
        if (!byId.TryGetValue(asset.Id, out AssetDto? dto))
            return false;
        return s_keys.TryGetValue(SparkyMapper.LibraryKey(dto, byId, timelineById), out int id) && s_topIds.Contains(id);
    }

    // =========================================================================
    // FOLDERS  (paths like "Shots/Day 1"; "" is the top)
    // =========================================================================

    private static bool IsInside(string path, string folder)
        => folder.Length == 0 || string.Equals(path, folder, StringComparison.OrdinalIgnoreCase) || path.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase);

    private static string CreateFolderPath(string path)
    {
        string walk = string.Empty;
        foreach (string part in path.Split('/'))
        {
            walk = walk.Length == 0 ? part : walk + "/" + part;
            s_folders.Add(walk);
        }
        return s_folders.TryGetValue(path, out string? actual) ? actual : path;
    }

    public static bool FolderExists(string folder)
    {
        EnsureLoaded();
        return s_folders.Contains(AssetFolders.Normalize(folder));
    }

    public static IReadOnlyList<string> Children(string parent)
    {
        EnsureLoaded();
        string p = AssetFolders.Normalize(parent);
        return [.. s_folders
            .Where(f => string.Equals(AssetFolders.ParentOf(f), p, StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => AssetFolders.NameOf(f), StringComparer.CurrentCultureIgnoreCase)];
    }

    public static IReadOnlyList<string> AllFolders()
    {
        EnsureLoaded();
        return [.. s_folders.OrderBy(f => f, StringComparer.CurrentCultureIgnoreCase)];
    }

    public static string FolderOf(int id)
    {
        EnsureLoaded();
        return s_place.TryGetValue(id, out string? folder) && s_topIds.Contains(id) ? folder : string.Empty;
    }

    /// <summary>How many library assets are in <paramref name="folder"/> or any folder inside it.</summary>
    public static int CountIn(string folder)
    {
        EnsureLoaded();
        string p = AssetFolders.Normalize(folder);
        return s_place.Count(kv => IsInside(kv.Value, p) && s_topIds.Contains(kv.Key));
    }

    /// <summary>The ids of the assets in <paramref name="folder"/> and the folders inside it.</summary>
    public static IReadOnlyList<int> IdsIn(string folder)
    {
        EnsureLoaded();
        string p = AssetFolders.Normalize(folder);
        return [.. s_place.Where(kv => IsInside(kv.Value, p) && s_topIds.Contains(kv.Key)).Select(kv => kv.Key).OrderBy(i => i)];
    }

    public static string CreateFolder(string path)
    {
        EnsureLoaded();
        string p = AssetFolders.Normalize(path);
        if (p.Length == 0)
            return p;
        int before = s_folders.Count;
        string made = CreateFolderPath(p);
        if (s_folders.Count != before)
            Commit();
        return made;
    }

    public static void Place(IEnumerable<int> ids, string folder)
    {
        EnsureLoaded();
        string target = AssetFolders.Normalize(folder);
        if (target.Length > 0)
            target = CreateFolderPath(target);

        foreach (int id in ids)
        {
            if (!s_topIds.Contains(id))
                continue;
            if (target.Length == 0)
                s_place.Remove(id);
            else
                s_place[id] = target;
        }
        Commit(); // (a new folder may have been made even when nothing moved)
    }

    public static bool RenameFolder(string folder, string newName)
    {
        EnsureLoaded();
        string source = AssetFolders.Normalize(folder);
        string name = AssetFolders.Normalize(newName.Replace('/', ' ').Replace('\\', ' '));
        if (source.Length == 0 || name.Length == 0)
            return false;
        string to = AssetFolders.Join(AssetFolders.ParentOf(source), name);
        if (string.Equals(source, to, StringComparison.Ordinal))
            return true;
        if (!s_folders.Contains(source) || (s_folders.Contains(to) && !string.Equals(source, to, StringComparison.OrdinalIgnoreCase)))
            return false;

        string Moved(string path) => IsInside(path, source) ? to + path[source.Length..] : path;

        string[] renamed = [.. s_folders.Select(Moved)];
        s_folders.Clear();
        foreach (string f in renamed)
            s_folders.Add(f);
        foreach (int id in s_place.Keys.ToArray())
            s_place[id] = Moved(s_place[id]);
        Commit();
        return true;
    }

    /// <summary>Removes the folder and the ones inside it; the assets that were in them move up to the folder above (nothing is deleted).</summary>
    public static void DeleteFolder(string folder)
    {
        EnsureLoaded();
        string f = AssetFolders.Normalize(folder);
        if (f.Length == 0)
            return;
        string parent = AssetFolders.ParentOf(f);
        s_folders.RemoveWhere(x => IsInside(x, f));
        foreach (int id in s_place.Where(kv => IsInside(kv.Value, f)).Select(kv => kv.Key).ToArray())
        {
            if (parent.Length == 0)
                s_place.Remove(id);
            else
                s_place[id] = parent;
        }
        Commit();
    }

    // =========================================================================
    // SAVE TO LIBRARY
    // =========================================================================

    /// <summary>What a save did: assets that are new in the library, and ones it already had.</summary>
    public readonly record struct SaveResult(int Added, int AlreadySaved);

    /// <summary>
    /// Copies the assets (and what sequences among them need) into the library. An asset the library already has is not saved again.
    /// <paramref name="folderOf"/> says in which library folder a new asset goes (by the asset's id in the project; missing = the top);
    /// <paramref name="folders"/> are folders to make even when nothing is in them. Must run on the UI thread.
    /// </summary>
    public static SaveResult Save(IReadOnlyList<Asset> assets, IReadOnlyDictionary<int, string>? folderOf = null, IEnumerable<string>? folders = null)
    {
        EnsureLoaded();

        foreach (string folder in folders ?? [])
        {
            string p = AssetFolders.Normalize(folder);
            if (p.Length > 0)
                CreateFolderPath(p);
        }

        List<Asset> saveable = [.. assets.Where(SparkyMapper.CanSaveToLibrary)];
        if (saveable.Count == 0)
        {
            Commit();
            return new SaveResult(0, 0);
        }

        SparkyFile capture = SparkyMapper.CaptureForLibrary(saveable);
        Dictionary<int, AssetDto> byId = capture.Assets.ToDictionary(a => a.Id);
        Dictionary<int, TimelineDto> timelineById = capture.Timelines.ToDictionary(t => t.Id);
        string KeyOf(int id) => SparkyMapper.LibraryKey(byId[id], byId, timelineById);

        int alreadySaved = 0;
        int promoted = 0;
        var newTops = new List<int>();
        var topKeys = new HashSet<string>();
        foreach (int id in capture.Assets.Where(a => a.InPool).Select(a => a.Id))
        {
            string key = KeyOf(id);
            if (s_keys.TryGetValue(key, out int libraryId))
            {
                alreadySaved++;
                // saved before only because a sequence needed it: now the user asked for it, so it shows up
                int at = s_assets.FindIndex(a => a.Id == libraryId);
                if (at >= 0 && !s_assets[at].InPool)
                {
                    s_assets[at] = s_assets[at] with { InPool = true };
                    alreadySaved--;
                    promoted++;
                    if (folderOf != null && folderOf.TryGetValue(id, out string? promotedFolder) && AssetFolders.Normalize(promotedFolder).Length > 0)
                        s_place[libraryId] = CreateFolderPath(AssetFolders.Normalize(promotedFolder));
                }
                continue;
            }
            if (!topKeys.Add(key))
            {
                alreadySaved++; // the same thing twice in one go
                continue;
            }
            newTops.Add(id);
        }

        int added = newTops.Count;
        if (added > 0)
        {
            HashSet<int> closure = SparkyMapper.LibraryClosure(newTops, byId, timelineById);

            // Everything the new assets need that the library has (or that appears twice here) is pointed at, not copied again
            var reused = new Dictionary<int, int>();
            var aliases = new Dictionary<int, int>();
            var firstOfKey = new Dictionary<string, int>();
            foreach (int id in closure.OrderBy(i => i))
            {
                string key = KeyOf(id);
                if (s_keys.TryGetValue(key, out int libraryId))
                    reused[id] = libraryId;
                else if (firstOfKey.TryGetValue(key, out int first))
                    aliases[id] = first;
                else
                    firstOfKey[key] = id;
            }

            int nextAsset = s_assets.Select(a => a.Id).DefaultIfEmpty(0).Max();
            int nextTimeline = s_timelines.Select(t => t.Id).DefaultIfEmpty(0).Max();
            int nextClip = 0;
            int nextTransition = 0;
            int nextMarker = 0;
            var ids = new LibraryIds
            {
                Asset = () => ++nextAsset,
                Timeline = () => ++nextTimeline,
                Clip = () => ++nextClip,
                Transition = () => ++nextTransition,
                Marker = () => ++nextMarker,
            };

            List<AssetDto> toCopy = [.. capture.Assets.Where(a => closure.Contains(a.Id))];
            (List<AssetDto> newAssets, List<TimelineDto> newTimelines) = SparkyMapper.RemapIds(toCopy, capture.Timelines, reused, aliases, ids, out Dictionary<int, int> assetMap);

            // (an asset that was only needed so far and that a new top is the same as keeps its place: the top flag is set above)
            s_assets.AddRange(newAssets);
            s_timelines.AddRange(newTimelines);

            foreach (int id in newTops)
            {
                if (folderOf == null || !folderOf.TryGetValue(id, out string? folder) || !assetMap.TryGetValue(id, out int libraryId))
                    continue;
                string target = AssetFolders.Normalize(folder);
                if (target.Length > 0)
                    s_place[libraryId] = CreateFolderPath(target);
            }
        }

        Commit();
        return new SaveResult(added + promoted, alreadySaved);
    }

    // =========================================================================
    // REMOVE
    // =========================================================================

    /// <summary>Takes assets out of the library (projects that used them keep their own copies). What only they needed goes too.</summary>
    public static void Remove(IReadOnlyCollection<int> ids)
    {
        EnsureLoaded();
        if (ids.Count == 0)
            return;

        for (int i = 0; i < s_assets.Count; i++)
        {
            if (ids.Contains(s_assets[i].Id) && s_assets[i].InPool)
                s_assets[i] = s_assets[i] with { InPool = false };
        }
        foreach (int id in ids)
            s_place.Remove(id);

        // What no remaining asset needs is dropped: reachable = what the assets that still show need
        var byId = s_assets.GroupBy(a => a.Id).ToDictionary(g => g.Key, g => g.First());
        var timelineById = s_timelines.GroupBy(t => t.Id).ToDictionary(g => g.Key, g => g.First());
        HashSet<int> keep = SparkyMapper.LibraryClosure(s_assets.Where(a => a.InPool).Select(a => a.Id), byId, timelineById);
        s_assets = [.. s_assets.Where(a => keep.Contains(a.Id))];
        HashSet<int> usedTimelines = [.. s_assets.Where(a => a.TimelineId != null).Select(a => a.TimelineId!.Value)];
        s_timelines = [.. s_timelines.Where(t => usedTimelines.Contains(t.Id))];
        foreach (int id in s_place.Keys.Where(k => !keep.Contains(k)).ToArray())
            s_place.Remove(id);

        Commit();
    }

    // =========================================================================
    // ADD TO PROJECT
    // =========================================================================

    /// <summary>
    /// Copies library assets (ids of <see cref="Assets"/>) into the open project: they appear in its Assets panel as new assets. A file the project already has is not added twice.
    /// Must run on the UI thread.
    /// </summary>
    internal static LibraryImport AddToProject(IReadOnlyList<int> ids)
    {
        EnsureLoaded();
        return SparkyMapper.InstantiateFromLibrary(ToFile(), [.. ids.Where(s_topIds.Contains)]);
    }
}
