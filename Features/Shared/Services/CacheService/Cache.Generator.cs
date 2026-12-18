namespace SparkyEdit.Features;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

/// <summary>
/// Makes the media cache (video proxies, conformed audio, waveform peaks, image proxies, filmstrips, posters, metadata) in-process.
/// Replaces the old external sparkyedit-cache-gen tool: same cache folder layout, same file ids, same metadata and peak formats, so
/// an existing cache stays valid. It still runs ffmpeg and ffprobe as child processes (see <see cref="FfmpegTools"/>).
/// </summary>
internal static class CacheGenerator
{
    public static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mp4", ".mov", ".mkv", ".avi", ".webm", ".mxf", ".ts", ".m4v", ".gif" };

    public static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mp3", ".wav", ".aac", ".flac", ".ogg", ".opus", ".m4a", ".wma", ".aiff" };

    public static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".tiff", ".tif", ".heic" };

    private static bool IsMedia(string path)
    {
        string ext = Path.GetExtension(path);
        return VideoExtensions.Contains(ext) || AudioExtensions.Contains(ext) || ImageExtensions.Contains(ext);
    }

    /// <summary>
    /// Makes the cache for <paramref name="inputs"/> (files, or folders whose media files are taken) and streams what happens.
    /// The last event is <see cref="CacheEventType.BatchComplete"/>. Cancelling <paramref name="ct"/> stops every ffmpeg and throws
    /// <see cref="OperationCanceledException"/> to the reader. Never throws otherwise: problems arrive as error events.
    /// </summary>
    public static async IAsyncEnumerable<CacheEvent> RunAsync(
        IEnumerable<string> inputs, CacheOptions options, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var channel = Channel.CreateUnbounded<CacheEvent>(new UnboundedChannelOptions { SingleReader = true });
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        List<string> inputList = inputs.ToList();

        Task producer = Task.Run(async () =>
        {
            try
            {
                await ProduceAsync(inputList, options, channel.Writer, cts.Token);
            }
            catch (OperationCanceledException)
            {
                // the reader asked to stop
            }
            catch (Exception ex)
            {
                channel.Writer.TryWrite(new CacheEvent(CacheEventType.Error, Message: $"Unexpected error: {ex.GetType().Name}: {ex.Message}"));
                channel.Writer.TryWrite(new CacheEvent(CacheEventType.BatchComplete));
            }
            finally
            {
                channel.Writer.TryComplete();
            }
        });

        try
        {
            await foreach (CacheEvent ev in channel.Reader.ReadAllAsync(ct))
                yield return ev;
        }
        finally
        {
            cts.Cancel(); // a reader that stops early (or is cancelled) stops the work too
            await producer;
        }
    }

    private static async Task ProduceAsync(List<string> inputs, CacheOptions options, ChannelWriter<CacheEvent> writer, CancellationToken ct)
    {
        void Emit(CacheEvent ev) => writer.TryWrite(ev);

        string cacheRoot = CacheConfig.ReadRoot();
        CacheConfig.EnsureDirs(cacheRoot);
        CacheFiles.CleanupStalePartials(cacheRoot);

        // ----- what to do: files, or the media files of folders
        var rawFiles = new List<string>();
        foreach (string item in inputs)
        {
            try
            {
                if (Directory.Exists(item))
                    rawFiles.AddRange(Directory.EnumerateFiles(item).Where(IsMedia).OrderBy(p => p, StringComparer.OrdinalIgnoreCase));
                else if (File.Exists(item))
                    rawFiles.Add(item);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Emit(new CacheEvent(CacheEventType.Error, Source: item, File: Path.GetFileName(item), Message: $"Failed to scan {item}: {ex.Message}"));
            }
        }

        if (rawFiles.Count == 0)
        {
            Emit(new CacheEvent(CacheEventType.Info, Message: "No valid media files found to process."));
            Emit(new CacheEvent(CacheEventType.BatchComplete));
            return;
        }

        // ----- the same file spelled two ways is one file
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var scanned = new List<(CacheTarget Target, string ContentHash)>();
        foreach (string raw in rawFiles)
        {
            ct.ThrowIfCancellationRequested();
            string canonical;
            try
            {
                canonical = CacheFiles.CanonicalPath(raw);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
            {
                Emit(new CacheEvent(CacheEventType.Error, File: Path.GetFileName(raw), Source: raw, Message: $"Failed to scan {Path.GetFileName(raw)}: {ex.Message}"));
                continue;
            }
            if (!seen.Add(canonical))
                continue;

            try
            {
                long size = new FileInfo(canonical).Length;
                string id = CacheHash.FileId(canonical, size);
                string contentHash = CacheHash.ContentHash(canonical);
                scanned.Add((new CacheTarget(canonical, raw, id), contentHash));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                string name = Path.GetFileName(canonical);
                Emit(new CacheEvent(CacheEventType.Error, File: name, Source: raw, Message: $"Failed to scan {name}: {ex.Message}"));
            }
        }

        // ----- already cached / same content as something cached / needs making
        var groups = new Dictionary<string, List<CacheTarget>>();
        var groupOrder = new List<string>();
        foreach (var (target, contentHash) in scanned)
        {
            string metaPath = Path.Combine(cacheRoot, "Metadata", target.Id + ".json");
            string contentRef = Path.Combine(cacheRoot, "Metadata", $"content_{contentHash}.json");

            if (!options.Overwrite)
            {
                if (CacheMetadata.LoadValid(metaPath) != null)
                {
                    Emit(new CacheEvent(CacheEventType.Cached, target.Name, target.Source, target.Id, MetadataFile: metaPath));
                    continue;
                }

                JsonObject? canonicalMeta = CacheMetadata.LoadValid(contentRef);
                if (canonicalMeta != null && TryLinkDuplicate(target, contentHash, canonicalMeta, cacheRoot, out string linkedMeta))
                {
                    Emit(new CacheEvent(CacheEventType.Complete, target.Name, target.Source, target.Id, MetadataFile: linkedMeta));
                    continue;
                }
            }

            if (!groups.TryGetValue(contentHash, out List<CacheTarget>? list))
            {
                groups[contentHash] = list = new List<CacheTarget>();
                groupOrder.Add(contentHash);
            }
            list.Add(target);
        }

        int concurrency = Math.Clamp(options.Concurrency, 1, 10);
        Emit(new CacheEvent(CacheEventType.BatchStart, Message: $"{rawFiles.Count} files, {groupOrder.Count} to make, {concurrency} at a time"));

        // ----- make what is missing
        if (groupOrder.Count > 0)
        {
            string? missing = FfmpegTools.MissingTool();
            if (missing != null)
            {
                foreach (CacheTarget t in groupOrder.SelectMany(h => groups[h]))
                    Emit(new CacheEvent(CacheEventType.Error, t.Name, t.Source, t.Id,
                        Message: $"Required tool '{missing}' was not found next to SparkyEdit or in PATH."));
            }
            else
            {
                var jobs = groupOrder.Select(h =>
                    new CacheJob(groups[h][0], groups[h].Skip(1).ToList(), h, cacheRoot, options.Overwrite, Emit, ct)).ToList();

                // Every file is read first (a quick ffprobe each, several at once), so the editor knows the length of ALL of them and can
                // already use their originals long before the first proxy is done. Without this, files beyond the first few would only be
                // read when an earlier file's proxy has finished. A file that cannot be read keeps its failure: its own job reports it below.
                await Parallel.ForEachAsync(
                    jobs,
                    new ParallelOptions { MaxDegreeOfParallelism = Math.Max(concurrency, 8), CancellationToken = ct },
                    async (job, _) =>
                    {
                        try
                        {
                            await job.ProbeAsync();
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception)
                        {
                            // reported as an error event by job.RunAsync
                        }
                    });

                await Parallel.ForEachAsync(
                    jobs,
                    new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = ct },
                    async (job, _) => await job.RunAsync());
            }
        }

        Emit(new CacheEvent(CacheEventType.BatchComplete));
    }

    /// <summary>Gives a file with the same content as an already cached one its own metadata file, pointing at the existing artifacts.</summary>
    private static bool TryLinkDuplicate(CacheTarget target, string contentHash, JsonObject canonical, string cacheRoot, out string metaPath)
    {
        metaPath = Path.Combine(cacheRoot, "Metadata", target.Id + ".json");
        try
        {
            var timings = new JsonObject { ["Total"] = 0.0, ["Deduplicated"] = true };
            CacheMetadata.Create(
                metaPath, target.Id, contentHash, target.FullPath,
                canonical["MediaType"] is JsonValue mt && mt.TryGetValue(out string? mediaType) ? mediaType : "Unknown",
                CacheProbe.Number(canonical["DurationSeconds"]) ?? 0.0,
                canonical["Format"],
                canonical["Artifacts"] as JsonObject ?? new JsonObject(),
                timings);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
