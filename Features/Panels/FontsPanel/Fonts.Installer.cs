namespace SparkyEdit.Features;

#if SPARKY_WINDOWS
using Microsoft.Win32;
#endif
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

/// <summary>
/// Installs fonts for the CURRENT USER only (no administrator rights): the file goes to %LOCALAPPDATA%\Microsoft\Windows\Fonts and is registered under
/// HKCU\Software\Microsoft\Windows NT\CurrentVersion\Fonts. A small list (Fonts/installed.json) remembers which files SparkyEdit put there, so "Remove"
/// only ever deletes its own files. The Text tool reads the font list once at start, so new fonts show up there after a restart.
/// </summary>
public static class FontsInstaller
{
    private const string RegistryKeyPath = @"Software\Microsoft\Windows NT\CurrentVersion\Fonts";
    private static readonly object s_lock = new();

    public static bool IsSupported => OperatingSystem.IsWindows() || OperatingSystem.IsLinux();

    public static string UserFontsDir => OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Windows", "Fonts")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "fonts", "SparkyEdit");

    private sealed class Record
    {
        /// <summary>All files of the family, as they are named in the user's font folder.</summary>
        public List<string> Files { get; set; } = new();

        /// <summary>The files SparkyEdit copied there itself (the others were already there and stay when the font is removed).</summary>
        public List<string> Owned { get; set; } = new();
    }

    private static string ManifestPath => Path.Combine(FontsLibrary.Root, "installed.json");

    private static Dictionary<string, Record> ReadManifest()
    {
        try
        {
            if (File.Exists(ManifestPath))
                return JsonConvert.DeserializeObject<Dictionary<string, Record>>(File.ReadAllText(ManifestPath)) ?? new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }

        return new Dictionary<string, Record>(StringComparer.OrdinalIgnoreCase);
    }

    private static void WriteManifest(Dictionary<string, Record> manifest)
    {
        Directory.CreateDirectory(FontsLibrary.Root);
        File.WriteAllText(ManifestPath, JsonConvert.SerializeObject(manifest, Formatting.Indented));
    }

    /// <summary>The ids of the families that are installed (every file still there).</summary>
    public static HashSet<string> InstalledIds()
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        lock (s_lock)
        {
            foreach ((string id, Record rec) in ReadManifest())
            {
                if (rec.Files.Count > 0 && rec.Files.All(f => File.Exists(Path.Combine(UserFontsDir, f))))
                    result.Add(id);
            }
        }

        return result;
    }

    public static void Install(string id, IReadOnlyList<string> sourceFiles)
    {
        if (!IsSupported)
            throw new FontsException("Installing fonts is only supported on Windows.");

        lock (s_lock)
        {
            try
            {
                Directory.CreateDirectory(UserFontsDir);
                var record = new Record();
                foreach (string source in sourceFiles)
                {
                    string name = Path.GetFileName(source);
                    string target = Path.Combine(UserFontsDir, name);
                    if (!File.Exists(target))
                    {
                        File.Copy(source, target);
                        record.Owned.Add(name);
                    }

                    Register(target);
                    record.Files.Add(name);
                }

                Dictionary<string, Record> manifest = ReadManifest();
                manifest[id] = record;
                WriteManifest(manifest);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new FontsException("The font could not be installed: " + ex.Message, ex);
            }
        }
    }

    /// <summary>Removes the registration and the files SparkyEdit installed. Returns false when a file is still in use (it is deleted at the next restart of the programs using it).</summary>
    public static bool Uninstall(string id)
    {
        if (!IsSupported)
            return false;

        lock (s_lock)
        {
            Dictionary<string, Record> manifest = ReadManifest();
            if (!manifest.TryGetValue(id, out Record? record))
                return true;

            bool allGone = true;
            foreach (string name in record.Files)
            {
                string path = Path.Combine(UserFontsDir, name);
                Unregister(path);
                if (!record.Owned.Contains(name, StringComparer.OrdinalIgnoreCase))
                    continue;

                try { if (File.Exists(path)) File.Delete(path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { allGone = false; }
            }

            manifest.Remove(id);
            try { WriteManifest(manifest); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return allGone;
        }
    }

#if SPARKY_WINDOWS
    [SupportedOSPlatform("windows")]
    private static void RegisterCore(string path)
    {
        using RegistryKey key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath, writable: true)
            ?? throw new FontsException("Could not open the font list of Windows.");
        key.SetValue(Path.GetFileNameWithoutExtension(path) + " (TrueType)", path, RegistryValueKind.String);
        AddFontResourceW(path);
    }

    [SupportedOSPlatform("windows")]
    private static void UnregisterCore(string path)
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath, writable: true);
        key?.DeleteValue(Path.GetFileNameWithoutExtension(path) + " (TrueType)", throwOnMissingValue: false);
        RemoveFontResourceW(path);
    }

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern int AddFontResourceW(string path);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern bool RemoveFontResourceW(string path);
#endif

    private static void RefreshLinuxFontCache()
    {
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("fc-cache", "-f")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            p?.WaitForExit(5000);
        }
        catch { }
    }

    private static void Register(string path)
    {
#if SPARKY_WINDOWS
        if (OperatingSystem.IsWindows())
            RegisterCore(path);
#else
        if (OperatingSystem.IsLinux())
            RefreshLinuxFontCache();
#endif
    }

    private static void Unregister(string path)
    {
#if SPARKY_WINDOWS
        if (OperatingSystem.IsWindows())
            UnregisterCore(path);
#else
        if (OperatingSystem.IsLinux())
            RefreshLinuxFontCache();
#endif
    }
}
