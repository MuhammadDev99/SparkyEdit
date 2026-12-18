namespace SparkyEdit.Features;

using System;
using System.Diagnostics;
using System.IO;

/// <summary>
/// Manages per-project session lock (<c>.sparky.lock</c>) and autosave sidecar (<c>.sparky.autosave</c>)
/// so an unclean exit leaves an identifiable recovery candidate on next open.
/// </summary>
internal static class CrashRecovery
{
    public const string LockSuffix = ".lock";

    public static string AutosavePathOf(string projectPath) => projectPath + SparkyFormat.AutosaveSuffix;

    public static string LockPathOf(string projectPath) => projectPath + LockSuffix;

    public static void AcquireLock(string projectPath)
    {
        if (string.IsNullOrWhiteSpace(projectPath))
            return;
        try
        {
            string lockPath = LockPathOf(projectPath);
            string? dir = Path.GetDirectoryName(Path.GetFullPath(lockPath));
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(lockPath, $"{Environment.ProcessId}\n{DateTime.UtcNow:O}\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Debug.WriteLine($"[Recovery] Could not acquire lock for '{projectPath}': {ex.Message}");
        }
    }

    public static void ReleaseLock(string projectPath)
    {
        if (string.IsNullOrWhiteSpace(projectPath))
            return;
        TryDelete(LockPathOf(projectPath));
    }

    public static bool IsLockStale(string projectPath)
    {
        if (string.IsNullOrWhiteSpace(projectPath))
            return false;

        string lockPath = LockPathOf(projectPath);
        if (!File.Exists(lockPath))
            return false;

        try
        {
            string[] lines = File.ReadAllLines(lockPath);
            if (lines.Length == 0 || !int.TryParse(lines[0].Trim(), out int pid) || pid <= 0)
                return true;
            if (pid == Environment.ProcessId)
                return false;

            try
            {
                using Process proc = Process.GetProcessById(pid);
                return proc.HasExited;
            }
            catch (ArgumentException)
            {
                return true;
            }
            catch (InvalidOperationException)
            {
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static bool HasPendingRecovery(string projectPath, out string autosavePath)
    {
        autosavePath = AutosavePathOf(projectPath);
        if (string.IsNullOrWhiteSpace(projectPath) || !File.Exists(autosavePath))
            return false;

        try
        {
            if (new FileInfo(autosavePath).Length == 0)
                return false;
            if (!File.Exists(projectPath))
                return true;

            if (File.GetLastWriteTimeUtc(autosavePath) > File.GetLastWriteTimeUtc(projectPath))
                return true;

            return IsLockStale(projectPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static void ClearAutosave(string projectPath)
    {
        if (string.IsNullOrWhiteSpace(projectPath))
            return;
        string autosave = AutosavePathOf(projectPath);
        TryDelete(autosave);
        TryDelete(autosave + SparkyFormat.BackupSuffix);
        TryDelete(autosave + ".tmp");
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"[Recovery] Could not delete '{path}': {ex.Message}");
        }
    }
}
