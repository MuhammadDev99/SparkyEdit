namespace SparkyEdit.TimelinePanel.Features;

using Avalonia.Threading;
using SparkyEdit.AssetPanel;
using SparkyEdit.Features;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AssetCore = SparkyEdit.AssetPanel.Core;

/// <summary>
/// The ghost clips of a drop from Explorer. While files are dragged over the timeline nothing is imported, so the clips' lengths are unknown;
/// this reads them in the background (a quick ffprobe each, plus one poster frame for pictures and video) and builds throw-away stand-in
/// assets that the timeline draws exactly like the real clips the drop will make. A file the project already has uses its real asset.
/// The stand-ins are never part of the project (same idea as <c>ParticleDrag.Ghost</c>). One instance per drag: <see cref="Assets"/> stays the
/// same list instance once it is ready, because the timeline tells "still the same drag" by reference. Create on the UI thread.
/// </summary>
internal sealed class ExternalDropPreview : IDisposable
{
    /// <summary>A drop of hundreds of files previews its first ones only (each one costs an ffprobe and an ffmpeg run).</summary>
    private const int MaxFiles = 40;
    private const int ParallelReads = 4;

    /// <summary>
    /// Only the first files get a picture: the timeline's renderer has just 16 thumbnail layers (shared with every filmstrip), and the
    /// ghosts must not push the real clips' thumbnails out. The other ghosts are drawn plain.
    /// </summary>
    private const int MaxPosters = 4;
    private const int PosterTimeoutSeconds = 10;

    private readonly CancellationTokenSource _cts = new();
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "SparkyEdit", "DropPreview", Guid.NewGuid().ToString("N"));
    private readonly List<string> _posters = new();
    private bool _disposed;

    /// <summary>The stand-ins in drop order, or null until they are read. Empty when nothing could be read.</summary>
    public IReadOnlyList<Asset>? Assets { get; private set; }

    /// <summary>The poster frames made so far (files in the temp folder). The timeline hands them back to the renderer before <see cref="Dispose"/> deletes them.</summary>
    public IReadOnlyList<string> PosterPaths
    {
        get
        {
            lock (_posters)
                return _posters.ToArray();
        }
    }

    /// <summary>Raised on the UI thread when <see cref="Assets"/> became available (not raised after <see cref="Dispose"/>).</summary>
    public event Action? Ready;

    /// <summary>The dragged paths (files and folders) this preview was made for.</summary>
    public IReadOnlyList<string> Paths { get; }

    private ExternalDropPreview(IReadOnlyList<string> paths) => Paths = paths;

    public static ExternalDropPreview Start(IReadOnlyList<string> paths)
    {
        var preview = new ExternalDropPreview(paths);
        _ = preview.RunAsync();
        return preview;
    }

    private async Task RunAsync()
    {
        CancellationToken ct = _cts.Token;
        try
        {
            List<string> files = await Task.Run(() => AssetPlacement.ExpandDroppedPaths(Paths, out _), ct);
            if (files.Count > MaxFiles)
                files = files.GetRange(0, MaxFiles);

            var results = new Asset?[files.Count];
            var gate = new SemaphoreSlim(ParallelReads); // not disposed: cancelled tasks may still release it
            var tasks = new List<Task>(files.Count);
            for (int i = 0; i < files.Count; i++)
            {
                int index = i;
                tasks.Add(Task.Run(async () =>
                {
                    await gate.WaitAsync(ct);
                    try
                    {
                        results[index] = await MakeStandInAsync(files[index], index < MaxPosters, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception)
                    {
                        results[index] = null; // not shown; the drop itself reports what cannot be read
                    }
                    finally
                    {
                        gate.Release();
                    }
                }, ct));
            }

            await Task.WhenAll(tasks);
            ct.ThrowIfCancellationRequested();

            var list = new List<Asset>(files.Count);
            foreach (Asset? asset in results)
            {
                if (asset != null)
                    list.Add(asset);
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_disposed)
                    return;
                Assets = list;
                Ready?.Invoke();
            });
        }
        catch (OperationCanceledException)
        {
            // the drag ended before the files were read
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[DropPreview] {ex.Message}");
        }
    }

    /// <summary>The asset the project has for this file, or a stand-in made from what ffprobe reports. Null when the file cannot be previewed.</summary>
    private async Task<Asset?> MakeStandInAsync(string path, bool withPoster, CancellationToken ct)
    {
        Asset? existing = AssetCore.Instance.FindBySourcePath(path);
        if (existing != null)
            return existing;

        string name = Path.GetFileName(path);
        string ext = Path.GetExtension(path);
        long size = SafeLength(path);

        if (ModelImporter.IsModelSource(path))
            return new ModelAsset { Name = name, SourcePath = path, FileSizeBytes = size };

        // The same rule the import uses to pick the kind of asset (Core.LoadMediaAsync)
        bool audio = AssetCore.AudioExtensions.Contains(ext);
        bool image = !audio && AssetCore.ImageExtensions.Contains(ext);

        if (image)
        {
            string? poster = withPoster ? await MakePosterAsync(path, 0.0, 240, 135, ct) : null;
            return new ImageAsset
            {
                Name = name,
                SourcePath = path,
                Metadata = new ImageMetadata { FilePath = path, FileName = name, FileSizeBytes = size },
                ThumbnailMetadata = PosterMetadata(poster, 240, 135),
            };
        }

        JsonNode? probe = await FfmpegTools.ProbeAsync(path, ct);
        CacheProbe.ProbedMedia? info = probe == null ? null : CacheProbe.Describe(probe, path);
        if (info == null)
            return null;

        TimeSpan duration = TimeSpan.FromSeconds(Math.Max(0.0, info.DurationSeconds));

        if (audio)
        {
            // Like the import: an "audio" file whose content is not audio is not usable early
            if (info.MediaType != "Audio")
                return null;

            return new AudioAsset
            {
                Name = name,
                SourcePath = path,
                Metadata = new AudioMetadata { FilePath = path, FileName = name, FileSizeBytes = size, Duration = duration, SampleRateHz = 48000, Channels = 2 },
            };
        }

        if (info.MediaType != "Video")
            return null;

        var tracks = new List<AudioAsset>(info.AudioStreams.Count);
        for (int i = 0; i < info.AudioStreams.Count; i++)
        {
            tracks.Add(new AudioAsset
            {
                Name = $"{name} [Track {i + 1}]",
                Metadata = new AudioMetadata { Duration = duration, Codec = AudioCodec.Pcm, SampleRateHz = 48000, Channels = 2, Layout = ChannelLayout.Stereo, BitDepth = 16 },
            });
        }

        (int tileW, int tileH) = CacheProbe.CalculateTileDimensions(info.Width, info.Height);
        string? videoPoster = withPoster ? await MakePosterAsync(path, info.DurationSeconds * 0.10, tileW, tileH, ct) : null;

        return new VideoAsset
        {
            Name = name,
            SourcePath = path,
            Metadata = new VideoMetadata { FilePath = path, FileName = name, FileSizeBytes = size, Duration = duration, Width = info.Width, Height = info.Height },
            AudioProjectItems = tracks,
            ThumbnailMetadata = PosterMetadata(videoPoster, tileW, tileH),
        };
    }

    /// <summary>One frame of the file as a small JPEG in the preview's temp folder, or null when ffmpeg could not make it (the ghost is then drawn without a picture).</summary>
    private async Task<string?> MakePosterAsync(string source, double seekSeconds, int width, int height, CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(_tempDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        string output = Path.Combine(_tempDir, Guid.NewGuid().ToString("N") + ".jpg");
        foreach (double ss in seekSeconds > 0.0 ? new[] { seekSeconds, 0.0 } : new[] { 0.0 }) // second try without seeking, for very short clips
        {
            var result = await FfmpegTools.RunQuickAsync(new[]
            {
                "-y", "-ss", ss.ToString("F2", CultureInfo.InvariantCulture), "-i", source,
                "-frames:v", "1", "-vf", $"scale={width}:{height}", "-q:v", "3", output,
            }, ct, PosterTimeoutSeconds);

            if (result.Ok && File.Exists(output) && new FileInfo(output).Length > 0)
            {
                lock (_posters)
                    _posters.Add(output);
                return output;
            }
        }

        return null;
    }

    private static ImageMetadata? PosterMetadata(string? path, int width, int height) =>
        path == null
            ? null
            : new ImageMetadata { FilePath = path, FileName = Path.GetFileName(path), Width = width, Height = height, Format = ImageFormat.Jpeg };

    private static long SafeLength(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>Stops reading and removes the poster frames. The timeline must have dropped its ghost clips first.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _cts.Cancel();

        // Best effort and off the UI thread: a poster may still be open in the renderer, and ffmpeg may still be finishing
        string dir = _tempDir;
        _ = Task.Run(async () =>
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    if (Directory.Exists(dir))
                        Directory.Delete(dir, recursive: true);
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    await Task.Delay(500);
                }
            }
        });
    }
}
