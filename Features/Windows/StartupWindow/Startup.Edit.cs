namespace SparkyEdit.Features;

using SparkyEdit.AssetPanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

/// <summary>What the Edit page can change about a project that is not open.</summary>
internal sealed record ProjectSettings(string Name, FrameRate FrameRate, int Width, int Height, int SampleRate);

/// <summary>
/// Changes the settings of a project file that is NOT open (the "Edit" button on the startup window): name, frame rate and resolution.
/// Writes the file back the way a normal save does (temp file, previous copy kept as .bak). Blocking: run it off the UI thread.
/// </summary>
internal static class ProjectEditor
{
    /// <summary>A bit under Windows' 260 characters, so the sidecar files (.tmp, .bak) still fit.</summary>
    private const int MaxPathLength = 240;

    /// <summary>The settings stored in the project (its own sequence, the first timeline). The name is the file name, like everywhere else.</summary>
    public static ProjectSettings Read(string path)
    {
        SparkyFile file = SparkyIo.Read(path);
        TimelineDto? first = file.Timelines.FirstOrDefault();
        string name = Path.GetFileNameWithoutExtension(path);
        return first == null
            ? new ProjectSettings(name, FrameRate.Fps30, ProjectResolution.DefaultWidth, ProjectResolution.DefaultHeight, ProjectAudio.DefaultSampleRate)
            : new ProjectSettings(name, first.FrameRate, ProjectResolution.Clamp(first.Width), ProjectResolution.Clamp(first.Height), ProjectAudio.Normalize(first.SampleRate));
    }

    /// <summary>
    /// Applies the settings to the project and returns its (possibly new) path. A new name renames the file, and its folder when the folder
    /// is the project's own (<c>Name/Name.sparky</c>). Frame rate and resolution are set on every timeline (nested sequences follow the project).
    /// Nothing is moved before the file has been read successfully, and a failed rename / write is rolled back.
    /// Throws <see cref="SparkyFileException"/> for file problems, <see cref="InvalidOperationException"/> with a user-facing message otherwise.
    /// </summary>
    public static string Apply(string path, ProjectSettings settings)
    {
        if (!ProjectResolution.IsValid(settings.Width, settings.Height))
            throw new InvalidOperationException($"The resolution must be between {ProjectResolution.Min} x {ProjectResolution.Min} and {ProjectResolution.Max} x {ProjectResolution.Max}.");
        if (Array.IndexOf(ProjectAudio.SampleRates, settings.SampleRate) < 0)
            throw new InvalidOperationException("Choose one of the listed audio sample rates.");
        if (string.IsNullOrWhiteSpace(settings.Name))
            throw new InvalidOperationException("Enter a name for the project.");

        string oldFull = Path.GetFullPath(path);
        string oldName = Path.GetFileNameWithoutExtension(oldFull);
        string newName = SparkyPaths.SanitizeName(settings.Name);

        SparkyFile file = SparkyIo.Read(oldFull); // a bad file fails here, before anything is moved

        int? firstId = file.Timelines.FirstOrDefault()?.Id;
        SparkyFile edited = file with
        {
            Project = file.Project with { Name = newName },
            Timelines =
            [
                .. file.Timelines.Select((t, i) => t with
                {
                    FrameRate = settings.FrameRate,
                    Width = settings.Width,
                    Height = settings.Height,
                    SampleRate = settings.SampleRate,
                    Name = i == 0 ? newName : t.Name, // the project's own sequence is named like the project
                }),
            ],
            Assets =
            [
                .. file.Assets.Select(a => a.Kind == AssetType.Sequence && firstId != null && a.TimelineId == firstId ? a with { Name = newName } : a),
            ],
        };

        // ---- where the project ends up ----
        string dir = Path.GetDirectoryName(oldFull)!;
        bool ownFolder = string.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(dir)), oldName, StringComparison.OrdinalIgnoreCase);
        string newDir = ownFolder ? Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(dir)) ?? dir, newName) : dir;
        string newFull = Path.Combine(newDir, newName + SparkyFormat.Extension);

        bool renaming = !string.Equals(oldFull, newFull, StringComparison.Ordinal);
        bool caseOnly = renaming && string.Equals(oldFull, newFull, StringComparison.OrdinalIgnoreCase);

        if (renaming && !caseOnly)
        {
            if (newFull.Length > MaxPathLength)
                throw new InvalidOperationException("The path to this project would be too long. Choose a shorter name.");
            if (File.Exists(newFull) || (ownFolder && (Directory.Exists(newDir) || File.Exists(newDir))))
                throw new InvalidOperationException($"A project named \"{newName}\" already exists in this location.");
        }

        // ---- move (undoable), then write ----
        var undo = new Stack<Action>();
        try
        {
            if (renaming)
            {
                string current = oldFull;
                if (ownFolder)
                {
                    string from = dir, to = newDir;
                    MoveDirectory(from, to, caseOnly);
                    undo.Push(() => MoveDirectory(to, from, caseOnly));
                    current = Path.Combine(newDir, oldName + SparkyFormat.Extension);
                }

                string fileFrom = current, fileTo = newFull;
                MoveFile(fileFrom, fileTo, caseOnly);
                undo.Push(() => MoveFile(fileTo, fileFrom, caseOnly));

                string bakFrom = fileFrom + SparkyFormat.BackupSuffix, bakTo = fileTo + SparkyFormat.BackupSuffix;
                if (File.Exists(bakFrom))
                {
                    File.Move(bakFrom, bakTo, overwrite: true);
                    undo.Push(() => File.Move(bakTo, bakFrom, overwrite: true));
                }

                string thumbFrom = ProjectThumbnail.PathFor(fileFrom), thumbTo = ProjectThumbnail.PathFor(fileTo);
                if (File.Exists(thumbFrom))
                {
                    File.Move(thumbFrom, thumbTo, overwrite: true);
                    undo.Push(() => File.Move(thumbTo, thumbFrom, overwrite: true));
                }
            }

            SparkyIo.Write(newFull, edited);
            return newFull;
        }
        catch
        {
            while (undo.Count > 0)
            {
                try
                {
                    undo.Pop()();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Keep undoing what can be undone; the original error is the one the user sees.
                }
            }
            throw;
        }
    }

    // A change of letter case only ("film" -> "Film") needs a detour: Windows sees both as the same name.
    private static void MoveFile(string from, string to, bool caseOnly)
    {
        if (!caseOnly)
        {
            File.Move(from, to);
            return;
        }

        string temp = from + ".rename-" + Guid.NewGuid().ToString("N")[..8];
        File.Move(from, temp);
        File.Move(temp, to);
    }

    private static void MoveDirectory(string from, string to, bool caseOnly)
    {
        if (!caseOnly)
        {
            Directory.Move(from, to);
            return;
        }

        string temp = from + ".rename-" + Guid.NewGuid().ToString("N")[..8];
        Directory.Move(from, temp);
        Directory.Move(temp, to);
    }
}
