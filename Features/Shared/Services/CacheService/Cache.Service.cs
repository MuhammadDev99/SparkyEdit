namespace SparkyEdit.Features;

using System;
using System.IO;
using System.Linq;
using System.Threading;

/// <summary>
/// Questions about the shared media cache that the UI asks before it offers something (see <see cref="CacheMaintenance"/> for
/// measuring and emptying it). The cache is shared by all projects, so while a project is open it is in use.
/// </summary>
internal static class CacheService
{
    /// <summary>True when no file is in the cache folder (or the folder does not exist). Stops at the first file it finds, so it is cheap.</summary>
    public static bool IsCacheEmpty
    {
        get
        {
            try
            {
                string root = CacheMaintenance.Root;
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                    return true;

                var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
                return !Directory.EnumerateFiles(root, "*", options).Any();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return true; // cannot be listed: nothing to delete
            }
        }
    }

    private static int _busy;

    /// <summary>Something is working on the cache right now (deleting it, or making it again after a project was opened).</summary>
    public static bool IsBusy => Volatile.Read(ref _busy) > 0;

    /// <summary>Raised (possibly from a background thread) after <see cref="IsBusy"/> may have changed.</summary>
    public static event Action? BusyChanged;

    /// <summary>Marks the cache as busy until the returned scope is disposed. Wrap every long operation on the cache in one.</summary>
    public static IDisposable BeginBusy()
    {
        Interlocked.Increment(ref _busy);
        BusyChanged?.Invoke();
        return new BusyScope();
    }

    private sealed class BusyScope : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            Interlocked.Decrement(ref _busy);
            BusyChanged?.Invoke();
        }
    }

    /// <summary>A project is open, so it is using the cache.</summary>
    public static bool HasActiveProject => SparkyContext.ActiveProject != null;

    /// <summary>The cache may be deleted: no project is open, nothing else is working on it, and there is something to delete.</summary>
    public static bool CanDelete => !HasActiveProject && !IsCacheEmpty && !IsBusy;
}
