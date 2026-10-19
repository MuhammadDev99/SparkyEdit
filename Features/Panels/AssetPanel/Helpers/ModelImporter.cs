namespace SparkyEdit.AssetPanel;

using SparkyEdit.Features;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;

/// <summary>
/// Turns a glTF zip (or a loose .gltf / .glb) into a <see cref="ModelAsset"/> and gives the renderers the parsed <see cref="ModelData"/>.
/// A zip is unpacked ONCE into &lt;cache&gt;/Models/&lt;id&gt;/ because a .gltf needs its .bin and image files next to it; the unpacked copy is only
/// a cache: when it is gone (cache cleared) <see cref="ResolvePath"/> unpacks the zip again from <see cref="Asset.SourcePath"/>.
/// Thread-safe. Every problem with the file is an <see cref="InvalidDataException"/> (or <see cref="IOException"/>) with a message fit for the user.
/// </summary>
public static class ModelImporter
{
    public const string ZipExtension = ".zip";

    public static readonly HashSet<string> ModelExtensions = new(StringComparer.OrdinalIgnoreCase) { ".gltf", ".glb" };

    /// <summary>All extensions the "3D models" import accepts.</summary>
    public static readonly HashSet<string> SourceExtensions = new(StringComparer.OrdinalIgnoreCase) { ".zip", ".gltf", ".glb" };

    private const int MaxEntries = 50_000;
    private const long MaxUnpackedBytes = 4L * 1024 * 1024 * 1024;
    private const string DoneMarker = ".sparky-unpacked";

    private static readonly object ExtractLock = new();

    /// <summary>True for a file the model import handles (.zip, .gltf, .glb).</summary>
    public static bool IsModelSource(string path) => SourceExtensions.Contains(Path.GetExtension(path));

    // =========================================================================
    // IMPORT
    // =========================================================================

    /// <summary>
    /// Prepares <paramref name="asset"/> for use: unpacks the zip, finds the model, reads it once to count its triangles.
    /// Slow (disk + parsing): call from a background thread. Throws when the file holds no usable model.
    /// </summary>
    public static void Prepare(ModelAsset asset)
    {
        ArgumentNullException.ThrowIfNull(asset);

        string source = asset.SourcePath;
        if (!File.Exists(source))
            throw new FileNotFoundException("The file does not exist any more.", source);

        asset.FileSizeBytes = new FileInfo(source).Length;

        string ext = Path.GetExtension(source);
        if (string.Equals(ext, ZipExtension, StringComparison.OrdinalIgnoreCase))
        {
            string folder = UnpackedFolder(asset);
            string? entry = Unpack(source, folder);
            asset.Entry = entry ?? throw new InvalidDataException("The zip contains no .gltf or .glb file.");
            asset.ModelPath = Path.Combine(folder, asset.Entry.Replace('/', Path.DirectorySeparatorChar));
        }
        else
        {
            asset.Entry = null;
            asset.ModelPath = source;
        }

        ModelData data = Load(asset.ModelPath);
        asset.TriangleCount = data.TriangleCount;
        asset.Diameter = data.Radius * 2f;
    }

    /// <summary>
    /// The .gltf / .glb to read for <paramref name="asset"/>, made again from the source when it is missing (project just opened, cache cleared).
    /// Returns an empty string when it cannot be made (the zip is gone or damaged). Never throws.
    /// </summary>
    public static string ResolvePath(ModelAsset asset)
    {
        ArgumentNullException.ThrowIfNull(asset);

        try
        {
            string current = asset.ModelPath;
            if (!string.IsNullOrEmpty(current) && File.Exists(current))
                return current;

            string source = asset.SourcePath;
            if (string.IsNullOrEmpty(source) || !File.Exists(source))
                return string.Empty;

            if (!string.Equals(Path.GetExtension(source), ZipExtension, StringComparison.OrdinalIgnoreCase))
            {
                asset.ModelPath = source;
                return source;
            }

            string folder = UnpackedFolder(asset);
            string? entry = Unpack(source, folder);
            if (entry == null)
                return string.Empty;

            // The project remembers where the model is inside the zip; trust that when it is still there
            if (!string.IsNullOrEmpty(asset.Entry))
            {
                string saved = Path.Combine(folder, asset.Entry.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(saved))
                    entry = asset.Entry;
            }

            asset.Entry = entry;
            asset.ModelPath = Path.Combine(folder, entry.Replace('/', Path.DirectorySeparatorChar));
            return File.Exists(asset.ModelPath) ? asset.ModelPath : string.Empty;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            System.Diagnostics.Debug.WriteLine($"[Model] Could not open '{asset.Name}': {ex.Message}");
            return string.Empty;
        }
    }

    // =========================================================================
    // ZIP
    // =========================================================================

    private static string UnpackedFolder(ModelAsset asset)
    {
        string full = Path.GetFullPath(asset.SourcePath);
        long size = new FileInfo(full).Length;
        return Path.Combine(SparkyPaths.CacheRoot, "Models", CacheHash.FileId(full, size));
    }

    /// <summary>
    /// Unpacks <paramref name="zipPath"/> into <paramref name="folder"/> (skipped when it was unpacked completely before) and returns the model
    /// file inside it as a forward-slash path relative to the folder, or null when the zip holds none.
    /// </summary>
    private static string? Unpack(string zipPath, string folder)
    {
        lock (ExtractLock)
        {
            string marker = Path.Combine(folder, DoneMarker);
            if (File.Exists(marker))
            {
                string? known = FindModelOnDisk(folder);
                if (known != null)
                    return known;
            }

            // A half-unpacked folder (crash, full disk) is thrown away and done again
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
            Directory.CreateDirectory(folder);

            string root = Path.GetFullPath(folder);
            string rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;

            try
            {
                using ZipArchive zip = ZipFile.OpenRead(zipPath);

                if (zip.Entries.Count > MaxEntries)
                    throw new InvalidDataException("The zip holds too many files.");

                long total = 0;
                foreach (ZipArchiveEntry entry in zip.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name))
                        continue; // a folder entry

                    total += entry.Length;
                    if (total > MaxUnpackedBytes)
                        throw new InvalidDataException("The zip is too large to unpack.");

                    // Zip-slip guard: an entry such as "../../x" must never leave the folder
                    string destination = Path.GetFullPath(Path.Combine(root, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
                    if (!destination.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
                        continue;

                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    entry.ExtractToFile(destination, overwrite: true);
                }

                File.WriteAllText(marker, "ok");
            }
            catch
            {
                try { Directory.Delete(folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                throw;
            }

            return FindModelOnDisk(folder);
        }
    }

    /// <summary>The model closest to the top of the unpacked folder (.glb before .gltf, then by name), as a forward-slash relative path.</summary>
    private static string? FindModelOnDisk(string folder)
    {
        if (!Directory.Exists(folder))
            return null;

        string root = Path.GetFullPath(folder);

        return Directory
            .EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(f => ModelExtensions.Contains(Path.GetExtension(f)))
            .Select(f => Path.GetRelativePath(root, f).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(rel => !rel.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase))
            .OrderBy(rel => rel.Count(c => c == '/'))
            .ThenBy(rel => string.Equals(Path.GetExtension(rel), ".glb", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(rel => rel, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

    // =========================================================================
    // PARSED MODELS
    // =========================================================================

    private const int MaxCachedModels = 6;

    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, ModelData> Parsed = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The parsed model for a .gltf / .glb path. Parsed once and kept (a few models at most); the same instance is shared, never modify it.</summary>
    public static ModelData Load(string modelPath)
    {
        string key = Path.GetFullPath(modelPath);

        lock (CacheLock)
        {
            if (Parsed.TryGetValue(key, out ModelData? hit))
                return hit;
        }

        ModelData data = GltfLoader.Load(key); // outside the lock: parsing can take a while

        lock (CacheLock)
        {
            if (Parsed.Count >= MaxCachedModels)
                Parsed.Clear();
            Parsed[key] = data;
        }
        return data;
    }

    /// <summary>
    /// The model's size in file units (diameter of its bounding sphere): what the scene scales the unit-sized upload by so the model keeps its original size.
    /// Read from the model once and remembered on the asset. Returns 1 when the model cannot be read.
    /// </summary>
    public static float DiameterOf(ModelAsset asset)
    {
        ArgumentNullException.ThrowIfNull(asset);

        if (asset.Diameter > 1e-9f)
            return asset.Diameter;

        ModelData? data = TryLoad(asset, out _);
        float diameter = data != null ? data.Radius * 2f : 0f;
        if (diameter > 1e-9f && float.IsFinite(diameter))
        {
            asset.Diameter = diameter;
            return diameter;
        }
        return 1f;
    }

    /// <summary>The parsed model of <paramref name="asset"/>, or null when it cannot be read (offline source, damaged file).</summary>
    public static ModelData? TryLoad(ModelAsset asset, out string? error)
    {
        error = null;
        string path = ResolvePath(asset);
        if (path.Length == 0)
        {
            error = "The 3D model file is missing.";
            return null;
        }

        try
        {
            return Load(path);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return null;
        }
    }

    /// <summary>The parsed model for a path from <see cref="ResolvePath"/>; null when the path is empty or the file cannot be read.</summary>
    public static ModelData? TryLoad(string modelPath, out string? error)
    {
        error = null;
        if (string.IsNullOrEmpty(modelPath))
        {
            error = "The 3D model file is missing.";
            return null;
        }

        try
        {
            return Load(modelPath);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return null;
        }
    }
}
