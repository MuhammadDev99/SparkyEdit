namespace SparkyEdit.Features;

using System;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// File helpers of the cache. Every output is written under a temporary name and moved into place only when it is complete, so a
/// crash, a cancel or a second SparkyEdit can never leave a half-written file at a final path.
/// </summary>
internal static class CacheFiles
{
    /// <summary>A live job touches its partial continuously and the ffmpeg stall watchdog is 15 minutes, so anything older is dead.</summary>
    private static readonly TimeSpan StalePartialAge = TimeSpan.FromHours(2);

    private static int _partialCounter;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // ---------------------------------------------------------------------------------------------------------------
    // Atomic writes
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>A unique scratch name next to <paramref name="final"/>, with the same extension so ffmpeg still infers the container.</summary>
    public static string PartialPath(string final)
    {
        string dir = Path.GetDirectoryName(final) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(final);
        string ext = Path.GetExtension(final);
        return Path.Combine(dir, $"{stem}.{Environment.ProcessId}.{Interlocked.Increment(ref _partialCounter)}.partial{ext}");
    }

    /// <summary>A unique scratch folder name inside <paramref name="parent"/>.</summary>
    public static string PartialDir(string parent, string name)
        => Path.Combine(parent, $"{name}.{Environment.ProcessId}.{Interlocked.Increment(ref _partialCounter)}.partial");

    /// <summary>Deletes files or folders. Never throws.</summary>
    public static void Discard(params string[] paths)
    {
        foreach (string path in paths)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
                else if (File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // in use or already gone: a later stale-partial cleanup gets it
            }
        }
    }

    /// <summary>Atomically moves a finished temp file over the final path (retries while the editor still has the old one open).</summary>
    public static async Task CommitAsync(string tmp, string final, CancellationToken ct = default)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(tmp, final, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < 7 && ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(250, ct);
            }
        }
    }

    /// <summary>Synchronous <see cref="CommitAsync"/> for callers that are not async.</summary>
    public static void Commit(string tmp, string final)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(tmp, final, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < 7 && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(250);
            }
        }
    }

    /// <summary>Writes JSON (indented, UTF-8 without BOM) under a temp name, then moves it into place.</summary>
    public static void WriteJsonAtomic(string path, JsonNode data)
    {
        string tmp = PartialPath(path);
        try
        {
            File.WriteAllText(tmp, data.ToJsonString(JsonOptions), new System.Text.UTF8Encoding(false));
            Commit(tmp, path);
        }
        finally
        {
            Discard(tmp);
        }
    }

    public static bool FileOk(string? path)
    {
        try
        {
            return !string.IsNullOrEmpty(path) && new FileInfo(path).Length > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>Removes leftovers of cancelled or crashed runs. Fresh partials may belong to another running SparkyEdit.</summary>
    public static void CleanupStalePartials(string root)
    {
        try
        {
            DateTime cutoff = DateTime.UtcNow - StalePartialAge;
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            string[] entries = Directory.EnumerateFileSystemEntries(root, "*.partial*", options).ToArray();
            foreach (string entry in entries)
            {
                try
                {
                    DateTime written = Directory.Exists(entry) ? Directory.GetLastWriteTimeUtc(entry) : File.GetLastWriteTimeUtc(entry);
                    if (written < cutoff)
                        Discard(entry);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // skip it
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            // no cache folder yet
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Source paths
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The full path of a file with the drive letter and every folder and file name in the case it has on disk (what Python's
    /// Path.resolve() gave). The file id is made from this text, so it has to be stable however the caller spelled the path.
    /// </summary>
    public static string CanonicalPath(string path)
    {
        string full = Path.GetFullPath(path);
        if (!OperatingSystem.IsWindows())
            return full;

        try
        {
            string? root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root))
                return full;

            string current = root.Length >= 2 && root[1] == ':' ? char.ToUpperInvariant(root[0]) + root[1..] : root;
            foreach (string part in full[root.Length..].Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string? actual = Directory.EnumerateFileSystemEntries(current, part)
                    .Select(entry => Path.GetFileName(entry))
                    .FirstOrDefault(n => string.Equals(n, part, StringComparison.OrdinalIgnoreCase));
                current = Path.Combine(current, actual ?? part);
            }
            return current;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return full;
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Cache-relative paths
    //
    // Metadata stores artifact paths relative to the cache root ("Video/abc.mp4", forward slashes) so the whole cache folder can be
    // moved or copied to another drive or machine and stay valid. Entries written by older versions hold absolute paths; those are
    // still read as-is. A path outside the cache root is kept absolute.
    // ---------------------------------------------------------------------------------------------------------------

    private static bool IsAbsolute(string value)
        => Path.IsPathFullyQualified(value)
           || value.StartsWith('/')
           || value.StartsWith("\\\\")
           || (value.Length >= 3 && char.IsAsciiLetter(value[0]) && value[1] == ':' && (value[2] == '\\' || value[2] == '/'));

    public static string ToCacheRelative(string value, string cacheRoot)
    {
        if (string.IsNullOrEmpty(value) || !IsAbsolute(value))
            return value;

        try
        {
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cacheRoot));
            string full = Path.GetFullPath(value);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (full.StartsWith(root + Path.DirectorySeparatorChar, comparison) || full.StartsWith(root + Path.AltDirectorySeparatorChar, comparison))
                return Path.GetRelativePath(root, full).Replace('\\', '/');
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // keep it as it is
        }
        return value;
    }

    public static string FromCacheRelative(string value, string cacheRoot)
    {
        if (string.IsNullOrEmpty(value) || IsAbsolute(value))
            return value;

        string[] parts = value.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        string result = cacheRoot;
        foreach (string part in parts)
            result = Path.Combine(result, part);
        return result;
    }

    /// <summary>A copy of an Artifacts object with <paramref name="map"/> applied to every path it holds.</summary>
    public static JsonObject MapArtifactPaths(JsonObject artifacts, Func<string, string> map)
    {
        var result = new JsonObject();
        foreach (var (key, node) in artifacts)
        {
            if (key == "Filmstrip" && node is JsonObject film)
            {
                var copy = new JsonObject();
                foreach (var (fk, fv) in film)
                {
                    if (fk == "Sheets" && fv is JsonArray sheets)
                        copy[fk] = new JsonArray(sheets.Select(s => MapNode(s, map)).ToArray());
                    else
                        copy[fk] = fv?.DeepClone();
                }
                result[key] = copy;
            }
            else if (node is JsonArray list)
                result[key] = new JsonArray(list.Select(s => MapNode(s, map)).ToArray());
            else
                result[key] = MapNode(node, map);
        }
        return result;
    }

    private static JsonNode? MapNode(JsonNode? node, Func<string, string> map)
    {
        if (node is JsonValue value && value.TryGetValue(out string? text) && text != null)
            return JsonValue.Create(map(text));
        return node?.DeepClone();
    }
}
