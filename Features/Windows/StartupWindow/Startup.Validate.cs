namespace SparkyEdit.Features;

using System;
using System.IO;

/// <summary>
/// The checks behind the "New project" page. <see cref="Check"/> is pure (no disk writes) so it can run on every keystroke;
/// <see cref="CheckWritable"/> touches the disk and runs once, when the user presses Create.
/// </summary>
internal static class NewProjectValidator
{
    /// <summary>A bit under Windows' 260 characters, so the sidecar files (.tmp, .bak) still fit.</summary>
    private const int MaxPathLength = 240;

    /// <summary>What would be created for this name and parent folder: the exact path SaveService will use, or what is wrong.</summary>
    public static NewProjectCheck Check(string? name, string? folder)
    {
        if (string.IsNullOrWhiteSpace(name))
            return new NewProjectCheck(NewProjectProblem.NameEmpty, Message: "Enter a name for the project.");

        if (string.IsNullOrWhiteSpace(folder))
            return new NewProjectCheck(NewProjectProblem.FolderEmpty, Message: "Choose the folder to keep the project in.");

        string parent = folder.Trim();
        if (parent.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || !Path.IsPathFullyQualified(parent))
        {
            return new NewProjectCheck(
                NewProjectProblem.FolderInvalid,
                Message: "The location must be a full folder path, for example C:\\Users\\you\\Documents\\SparkyEdit."
            );
        }

        try
        {
            string path = SparkyPaths.ResolveNewProjectPath(parent, name, out bool renamed);
            if (path.Length > MaxPathLength)
            {
                return new NewProjectCheck(
                    NewProjectProblem.FolderInvalid,
                    Message: "The path to this project would be too long. Choose a shorter name or a shallower folder."
                );
            }

            return new NewProjectCheck(NewProjectProblem.None, path, renamed);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new NewProjectCheck(NewProjectProblem.FolderInvalid, Message: "That folder path is not valid.");
        }
    }

    /// <summary>
    /// Creates the folder if needed and proves it can be written to (creates and deletes a temp file).
    /// Null = fine, otherwise a message for the user. Blocking: run it off the UI thread.
    /// </summary>
    public static string? CheckWritable(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            string probe = Path.Combine(folder, ".sparky-write-test-" + Guid.NewGuid().ToString("N"));
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return "SparkyEdit is not allowed to write to this folder.";
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
        {
            return ex.Message;
        }
    }
}
