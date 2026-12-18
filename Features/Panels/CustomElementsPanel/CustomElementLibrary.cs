namespace SparkyEdit.CustomElementsPanel;

using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

/// <summary>
/// The Custom Elements on disk: every sub folder of a <c>CustomElements</c> folder that holds a <c>clip.spcustom</c> is one element (a small stateless custom-clip worker: a time counter, a tree, fireworks ...).
/// An element is an ordinary custom clip (see docs/ai/subsystems/custom-clip-contract.md), so this class only finds and names them; adding one to a project goes through the asset panel's own import.
/// The manifest may carry two extra fields the contract ignores: <c>description</c> (the tooltip) and <c>previewTime</c> (the second shown on the card while nobody points at it).
/// </summary>
internal static class CustomElementLibrary
{
    /// <summary>Environment variable that points at the folder of elements (for a build that runs from somewhere else).</summary>
    public const string FolderEnvVar = "SPARKY_CUSTOM_ELEMENTS";

    internal sealed record Element(
        string Name,
        string Description,
        string ManifestPath,
        string Folder,
        string[] Command,
        double Fps,
        double Duration,
        double PreviewTime,
        bool WorkerReady);

    /// <summary>The folder of elements: the environment variable, else the nearest <c>CustomElements</c> folder above the exe or the working directory. Null if there is none.</summary>
    public static string? FindFolder()
    {
        string? fromEnv = Environment.GetEnvironmentVariable(FolderEnvVar);
        if (!string.IsNullOrWhiteSpace(fromEnv) && Directory.Exists(fromEnv))
            return Path.GetFullPath(fromEnv);

        foreach (string start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            DirectoryInfo? dir = new(start);
            for (int i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
            {
                string candidate = Path.Combine(dir.FullName, "CustomElements");
                if (Directory.Exists(candidate))
                    return candidate;
            }
        }
        return null;
    }

    /// <summary>Every element found, by name. A manifest that cannot be read is skipped (the asset panel reports a broken clip when it is imported).</summary>
    public static IReadOnlyList<Element> Load(string folder)
    {
        List<Element> found = [];
        foreach (string dir in Directory.EnumerateDirectories(folder))
        {
            string manifest = Path.Combine(dir, "clip.spcustom");
            if (!File.Exists(manifest))
                continue;
            try
            {
                JObject root = JObject.Parse(File.ReadAllText(manifest));
                string name = ((string?)root["name"])?.Trim() is { Length: > 0 } n ? n : Path.GetFileName(dir);
                string description = ((string?)root["description"])?.Trim() ?? string.Empty;
                string[] command = (root["command"] as JArray)?.Select(t => t.ToString()).ToArray() ?? [];
                double fps = Math.Clamp((double?)root["fps"] ?? 30.0, 1.0, 120.0);
                double duration = Math.Clamp((double?)root["duration"] ?? 10.0, 0.1, 3600.0);
                double previewTime = Math.Clamp((double?)root["previewTime"] ?? duration * 0.4, 0.0, duration);
                string fullDir = Path.GetFullPath(dir);
                bool ready = command.Length > 0 && File.Exists(Path.GetFullPath(Path.Combine(fullDir, command[0])));
                found.Add(new Element(name, description, Path.GetFullPath(manifest), fullDir, command, fps, duration, previewTime, ready));
            }
            catch (Exception)
            {
                // not a readable manifest: not an element
            }
        }
        return found.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>A time in seconds as the card shows it while scrubbing ("3.2 s").</summary>
    public static string FormatTime(double seconds) => seconds.ToString("0.0", CultureInfo.InvariantCulture) + " s";
}
