namespace SparkyEdit.Features;

using System;
using System.IO;
using System.Text;
using System.Text.Json;

/// <summary>
/// Where SparkyEdit keeps things on disk. One place, so nothing else hardcodes a folder.
///
///   Projects : &lt;ProjectsRoot&gt;/&lt;Name&gt;/&lt;Name&gt;.sparky   (ProjectsRoot = the setting, or Documents/SparkyEdit)
///   Cache    : CacheConfig (the in-process cache generator). One config file, one reader.
///
/// See "DEFAULT LOCATION" and "CACHE PATHS" in Save.Blueprint.cs.
/// </summary>
public static class SparkyPaths
{
    private const string AppFolder = "SparkyEdit";
    private const int MaxNameLength = 80; // root + name + name + extension must stay well under Windows' 260 characters

    // =========================================================================
    // PROJECTS
    // =========================================================================

    /// <summary>Documents/SparkyEdit. Documents is asked from Windows (it may be redirected to OneDrive or another drive, and it may be localized).</summary>
    public static string DefaultProjectsRoot
    {
        get
        {
            string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (string.IsNullOrEmpty(documents))
                documents = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents");
            return Path.Combine(documents, AppFolder);
        }
    }

    /// <summary>Documents/SparkyEdit/Sketchfab Models: where the Sketchfab window saves downloads unless the user picked another folder.</summary>
    public static string DefaultSketchfabRoot => Path.Combine(DefaultProjectsRoot, "Sketchfab Models");

    /// <summary>Documents/SparkyEdit/Export/Video: default folder for video exports.</summary>
    public static string DefaultVideoExportRoot => Path.Combine(DefaultProjectsRoot, "Export", "Video");

    /// <summary>Documents/SparkyEdit/Export/Audio: default folder for audio exports.</summary>
    public static string DefaultAudioExportRoot => Path.Combine(DefaultProjectsRoot, "Export", "Audio");

    /// <summary>Subfolder automatically created inside any user-chosen AI storage location.</summary>
    public const string AiModelsFolderName = "SparkyEditAI";

    /// <summary>%LOCALAPPDATA%/SparkyEdit/AI: default root for optional local AI models and isolated Python environments.</summary>
    public static string DefaultAiModelsRoot
    {
        get
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return string.IsNullOrWhiteSpace(localAppData)
                ? Path.Combine(DefaultProjectsRoot, "AI")
                : Path.Combine(localAppData, AppFolder, "AI");
        }
    }

    /// <summary>The folder that holds installed AI models and shared caches: the user's setting (normalized), or <see cref="DefaultAiModelsRoot"/>.</summary>
    public static string AiModelsRoot
    {
        get
        {
            string? custom = SettingsStore.Instance.Current.AiModelsFolder;
            return string.IsNullOrWhiteSpace(custom) ? DefaultAiModelsRoot : NormalizeAiModelsFolder(custom);
        }
    }

    /// <summary>
    /// Appends <see cref="AiModelsFolderName"/> (<c>SparkyEditAI</c>) to a picked folder or drive root (e.g. <c>F:\</c> → <c>F:\SparkyEditAI</c>),
    /// avoiding double-nesting when the user selects an existing <c>SparkyEditAI</c> folder or already-initialized AI root.
    /// </summary>
    public static string NormalizeAiModelsFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return DefaultAiModelsRoot;

        string trimmed = path.Trim();
        if (trimmed.Length == 2 && trimmed[1] == ':')
            trimmed += Path.DirectorySeparatorChar;

        try
        {
            string full = Path.GetFullPath(trimmed);
            string noTrailing = Path.TrimEndingDirectorySeparator(full);
            string? root = Path.GetPathRoot(full);
            bool isDriveRoot = !string.IsNullOrEmpty(root)
                && string.Equals(noTrailing, Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase);

            if (!isDriveRoot)
            {
                if (string.Equals(Path.GetFileName(noTrailing), AiModelsFolderName, StringComparison.OrdinalIgnoreCase))
                    return noTrailing;

                if (Directory.Exists(Path.Combine(noTrailing, "tools")) && Directory.Exists(Path.Combine(noTrailing, "cache")))
                    return noTrailing;
            }

            return Path.Combine(isDriveRoot ? root! : noTrailing, AiModelsFolderName);
        }
        catch
        {
            return trimmed;
        }
    }

    /// <summary>Normalizes a user-picked AI models folder and creates it on disk so it exists right away.</summary>
    public static string PrepareAiModelsFolder(string picked)
    {
        if (string.IsNullOrWhiteSpace(picked))
            return string.Empty;

        string resolved = NormalizeAiModelsFolder(picked);
        try
        {
            Directory.CreateDirectory(resolved);
        }
        catch { }
        return resolved;
    }

    /// <summary>The folder that holds one sub-folder per project: the user's setting, or <see cref="DefaultProjectsRoot"/>.</summary>
    public static string ProjectsRoot
    {
        get
        {
            string? custom = SettingsStore.Instance.Current.ProjectsFolder;
            return string.IsNullOrWhiteSpace(custom) ? DefaultProjectsRoot : custom.Trim();
        }
    }

    /// <summary>"Name.sparky" for the save picker, with the name made safe for a file / folder name.</summary>
    public static string SuggestedFileName(string? projectName) => SanitizeName(projectName) + SparkyFormat.Extension;

    /// <summary>
    /// The convention: a project saved directly in <see cref="ProjectsRoot"/> gets its own folder, <c>Root/Name/Name.sparky</c>.
    /// A file saved anywhere else (the user navigated away, or an open project is saved again from its own folder) stays
    /// exactly where the user put it. If <c>Name/Name.sparky</c> already exists the name becomes "Name (2)", "Name (3)" ...,
    /// so choosing a name never overwrites another project without the user knowing (<paramref name="renamed"/> tells the caller).
    /// </summary>
    public static string ResolveSavePath(string pickedPath, out bool renamed)
    {
        renamed = false;
        try
        {
            string full = Path.GetFullPath(pickedPath);
            string? dir = Path.GetDirectoryName(full);
            if (dir == null || !SamePath(dir, ProjectsRoot))
                return full;

            string name = SanitizeName(Path.GetFileNameWithoutExtension(full));
            string unique = name;
            for (int n = 2; File.Exists(Path.Combine(dir, unique, unique + SparkyFormat.Extension)); n++)
                unique = $"{name} ({n})";

            renamed = unique != name;
            return Path.Combine(dir, unique, unique + SparkyFormat.Extension);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return pickedPath; // let the normal write path report whatever is wrong with it
        }
    }

    /// <summary>
    /// Where a NEW project goes: <c>parentFolder/Name/Name.sparky</c>, for any parent folder (unlike <see cref="ResolveSavePath"/>, which only
    /// wraps a file saved directly in <see cref="ProjectsRoot"/>). Same "Name (2)", "Name (3)" ... rule when that file already exists, so a new
    /// project never overwrites another one (<paramref name="renamed"/> tells the caller). Throws like <see cref="Path.GetFullPath(string)"/> for a bad folder.
    /// </summary>
    public static string ResolveNewProjectPath(string parentFolder, string name, out bool renamed)
    {
        string dir = Path.GetFullPath(parentFolder);
        string clean = SanitizeName(name);
        string unique = clean;
        for (int n = 2; n < 10_000 && File.Exists(Path.Combine(dir, unique, unique + SparkyFormat.Extension)); n++)
            unique = $"{clean} ({n})";

        renamed = unique != clean;
        return Path.Combine(dir, unique, unique + SparkyFormat.Extension);
    }

    /// <summary>
    /// Makes a project name usable as a file AND folder name: invalid characters become '_', trailing dots / spaces
    /// (Windows silently drops them) are removed, reserved device names (CON, NUL, COM1 ...) get a '_' prefix, the length is capped.
    /// Never returns an empty string.
    /// </summary>
    public static string SanitizeName(string? name)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder();
        foreach (char c in name ?? string.Empty)
            sb.Append(char.IsControl(c) || Array.IndexOf(invalid, c) >= 0 ? '_' : c);

        string clean = sb.ToString().Trim().TrimEnd('.', ' ');
        if (clean.Length > MaxNameLength)
            clean = clean[..MaxNameLength].TrimEnd('.', ' ');

        if (clean.Length == 0)
            return "Untitled";

        return IsReservedName(clean) ? "_" + clean : clean;
    }

    private static bool IsReservedName(string name)
    {
        int dot = name.IndexOf('.');
        string stem = (dot >= 0 ? name[..dot] : name).TrimEnd().ToUpperInvariant();

        if (stem is "CON" or "PRN" or "AUX" or "NUL")
            return true;

        return stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && stem[3] is >= '1' and <= '9';
    }

    /// <summary>
    /// True when the path is inside a OneDrive folder. Sync clients briefly lock files they are uploading, which can make
    /// the "replace the old file" step of a save fail now and then. Used to explain such a failure to the user.
    /// </summary>
    public static bool IsLikelyCloudSynced(string path)
    {
        try
        {
            string full = Path.GetFullPath(path);

            foreach (string variable in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
            {
                string? root = Environment.GetEnvironmentVariable(variable);
                if (!string.IsNullOrEmpty(root) && IsUnder(full, root))
                    return true;
            }

            foreach (string part in full.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            {
                if (part.StartsWith("OneDrive", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }

        return false;
    }

    // =========================================================================
    // CACHE  (owned by CacheConfig)
    // =========================================================================

    private static string? _cacheRoot;

    /// <summary>
    /// The folder the cache generator writes proxies, thumbnails, peaks and metadata to: "CacheRoot" in
    /// %LOCALAPPDATA%/SparkyEdit/config.json (see <see cref="CacheConfig.SetPath"/>), otherwise
    /// %LOCALAPPDATA%/SparkyEdit/.SparkyEditCache. Read once; restart the editor after changing it.
    /// </summary>
    public static string CacheRoot => _cacheRoot ??= ReadCacheRoot();

    private static string ReadCacheRoot() => CacheConfig.ReadRoot();

    /// <summary>
    /// Turns a path stored in cache metadata or a project into a usable absolute path. The cache generator (and projects)
    /// store artifact paths relative to <see cref="CacheRoot"/> ("Video/abc.mp4") so the cache can be moved or copied
    /// to another drive or machine. Absolute paths (older caches, files outside the cache) are returned unchanged.
    /// </summary>
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(path))]
    public static string? ResolveCachePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path))
            return path;

        string normalized = path.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        return Path.Combine(CacheRoot, normalized);
    }

    /// <summary>
    /// The inverse of <see cref="ResolveCachePath"/>: a path inside the cache becomes "Video/abc.mp4" (forward slashes);
    /// anything else is returned unchanged.
    /// </summary>
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(path))]
    public static string? ToCacheRelativePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path))
            return path;

        try
        {
            string full = Path.GetFullPath(path);
            if (!IsUnder(full, CacheRoot))
                return path;
            return Path.GetRelativePath(CacheRoot, full).Replace('\\', '/');
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }

    // =========================================================================
    // HELPERS
    // =========================================================================

    private static bool SamePath(string a, string b) =>
        string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
            StringComparison.OrdinalIgnoreCase);

    private static bool IsUnder(string path, string root)
    {
        string normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        return path.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Opens the platform file manager revealing <paramref name="path"/> (or opening it if it is a folder).</summary>
    public static void RevealInFileManager(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            string args = File.Exists(path) ? $"/select,\"{path}\"" : $"\"{path}\"";
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", args) { UseShellExecute = true });
            return;
        }

        string target = Directory.Exists(path) ? path : (Path.GetDirectoryName(path) ?? path);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("xdg-open", target) { UseShellExecute = false });
    }

    /// <summary>Path to the python executable inside a virtual environment on the current OS.</summary>
    public static string VenvPythonPath(string venvDir) => OperatingSystem.IsWindows()
        ? Path.Combine(venvDir, "Scripts", "python.exe")
        : Path.Combine(venvDir, "bin", "python");
}
