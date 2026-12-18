namespace SparkyEdit.Features;

using System;
using System.IO;
using System.Threading.Tasks;

/// <summary>
/// Changes where the media cache lives. <see cref="CacheConfig"/> owns that setting (see <see cref="SparkyPaths.CacheRoot"/>).
/// </summary>
internal static class CacheLocation
{
    public readonly record struct Result(bool Ok, string Message, string? Root);

    /// <summary>%LOCALAPPDATA%/SparkyEdit/.SparkyEditCache (on the system drive).</summary>
    public static string DefaultRoot => CacheConfig.DefaultRoot;

    /// <summary>Set once the cache was moved in this session. The editor keeps using the old root until it restarts.</summary>
    public static string? PendingRoot { get; private set; }

    /// <summary>The folder the editor will use after the next restart.</summary>
    public static string EffectiveRoot => PendingRoot ?? SparkyPaths.CacheRoot;

    public static bool IsOnSystemDrive(string path)
    {
        if (!OperatingSystem.IsWindows())
            return false;
        try
        {
            string? drive = Path.GetPathRoot(Path.GetFullPath(path));
            string? system = Path.GetPathRoot(Environment.SystemDirectory);
            return !string.IsNullOrEmpty(drive) && string.Equals(drive, system, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>Points the cache at <paramref name="folder"/> (a .SparkyEditCache folder is made inside it). Never throws.</summary>
    public static async Task<Result> SetAsync(string folder)
    {
        CacheConfig.SetPathResult r = await Task.Run(() => CacheConfig.SetPath(folder));
        if (!r.Ok)
            return new Result(false, r.Message, null);
        PendingRoot = r.Root;
        return new Result(true, r.Message, r.Root);
    }
}
