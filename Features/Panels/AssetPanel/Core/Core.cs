namespace SparkyEdit.AssetPanel;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CacheEvent = SparkyEdit.Features.CacheEvent;
using CacheEventType = SparkyEdit.Features.CacheEventType;
using CacheGenerator = SparkyEdit.Features.CacheGenerator;
using CacheOptions = SparkyEdit.Features.CacheOptions;

public class Core : ICoreOperations, ISingleton<Core>
{
    public static Core Instance { get; } = new();

    private readonly ConcurrentDictionary<int, Asset> _projectItems = new();
    private int _revision;

    private sealed class AssetState
    {
        public required Asset Asset { get; init; }
        public AssetStatus Status = AssetStatus.Queued;
        public ProcessingStage CurrentStage = ProcessingStage.Queued;
        public double Progress = 0.0;
        public int? TrackIndex;
        public string? ErrorMessage;
        public bool Usable;

        public AssetProgressUpdate ToSnapshot() => new(
            Asset: Asset,
            Status: Status,
            CurrentStage: CurrentStage,
            Progress: Progress,
            TrackIndex: TrackIndex,
            ErrorMessage: ErrorMessage,
            Usable: Usable
        );
    }

    public static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".mkv", ".avi", ".webm", ".mxf", ".ts", ".m4v", ".gif" // a .gif is conformed to a video by the cache job (see GifMedia)
    };

    public static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".wav", ".aac", ".flac", ".ogg", ".opus", ".m4a", ".wma", ".aiff"
    };

    public static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".tiff", ".tif", ".heic"
    };

    /// <summary>Raised for every progress snapshot of every import, whoever started it (the asset panel listens to this).</summary>
    public event Action<AssetsProgressUpdate>? Progress;

    /// <summary>
    /// Raised (possibly from a background thread) when the cache of an asset that could be used before it was finished (see
    /// <see cref="AssetProgressUpdate.Usable"/>) is complete: clips that already play the original now get the proxy, thumbnails and waveform.
    /// </summary>
    public event Action<Asset>? CacheFinishedAfterUse;

    /// <summary>Raised after assets were removed from the project (the asset panel drops their cards).</summary>
    public event Action<IReadOnlyList<Asset>>? Removed;

    /// <summary>
    /// Counts every change to the asset pool (import, delete, replace). The save service compares it with the value at
    /// the last save to know whether the pool has unsaved changes (importing assets is not a History entry).
    /// </summary>
    public int Revision => Volatile.Read(ref _revision);

    /// <summary>Raised (possibly from a background thread) after the pool changed; <see cref="Revision"/> is already updated.</summary>
    public event Action? PoolChanged;

    /// <summary>Raised after an asset was renamed from outside the asset panel (e.g. a sequence renamed from the timeline); the panel refreshes its card.</summary>
    public event Action<Asset>? Renamed;

    /// <summary>Call after changing <c>asset.Name</c>: marks the pool as changed (unsaved) and tells the asset panel. Must be called on the UI thread.</summary>
    public void NotifyRenamed(Asset asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        Renamed?.Invoke(asset);
        BumpRevision();
    }

    /// <summary>Raised after a model's own settings (<see cref="ModelAsset.TextureFilter"/>) changed; the asset panel redraws its thumbnail.</summary>
    public event Action<ModelAsset>? ModelChanged;

    /// <summary>
    /// Call after changing a model's settings: marks the project as unsaved and tells the asset panel. The viewers notice by themselves (the setting is part of
    /// what decides their picture). Must be called on the UI thread.
    /// </summary>
    public void NotifyModelChanged(ModelAsset model)
    {
        ArgumentNullException.ThrowIfNull(model);
        ModelChanged?.Invoke(model);
        BumpRevision();
    }

    /// <summary>Call after changing <see cref="ModelAsset.SizeMultiplier"/> (the size slider calls it many times a second): marks the project as unsaved and lets the viewers redraw, but leaves the asset panel's thumbnail alone, which does not show the size.</summary>
    public void NotifyModelSizeChanged(ModelAsset model)
    {
        ArgumentNullException.ThrowIfNull(model);
        BumpRevision();
    }

    /// <summary>
    /// Call after changing a <see cref="TextAsset"/> (its text, font, colours ...): marks the project as unsaved. The viewers notice by themselves, because the text's
    /// <see cref="TextAsset.RenderKey"/> is part of what decides their picture. Must be called on the UI thread.
    /// </summary>
    public void NotifyTextChanged(TextAsset text)
    {
        ArgumentNullException.ThrowIfNull(text);
        BumpRevision();
    }

    /// <summary>
    /// Call after changing the movement of a <see cref="SharedTransformAsset"/>: marks the project as unsaved. The viewers notice by themselves, because the movement is part of how every clip that has it looks
    /// (see the clip fingerprint of the change tracker). Must be called on the UI thread.
    /// </summary>
    public void NotifySharedTransformChanged(SharedTransformAsset shared)
    {
        ArgumentNullException.ThrowIfNull(shared);
        BumpRevision();
    }

    public void NotifyMaterialChanged(MaterialAsset material)
    {
        ArgumentNullException.ThrowIfNull(material);
        material.BumpVersion();
        BumpRevision();
    }

    /// <summary>
    /// Call after changing <see cref="ImageAsset.ParticleJson"/> (the particle panel calls it many times a second while a slider is dragged): marks the project as unsaved. The viewers notice by
    /// themselves, because the settings are part of what decides their picture. Must be called on the UI thread.
    /// </summary>
    public void NotifyParticlesChanged(ImageAsset particles)
    {
        ArgumentNullException.ThrowIfNull(particles);
        BumpRevision();
    }

    /// <summary>Marks the asset pool as mutated (e.g. after relinking offline media) so the project is marked dirty.</summary>
    public void MarkPoolMutated() => BumpRevision();

    private void BumpRevision()
    {
        Interlocked.Increment(ref _revision);
        PoolChanged?.Invoke();
    }

    /// <summary>
    /// Replaces the whole pool (project open / new project). The old assets are announced through <see cref="Removed"/>,
    /// the new ones through <see cref="Progress"/> as finished snapshots so the asset panel builds its cards.
    /// <paramref name="failed"/> maps an asset id to the reason it cannot be used (offline media ...); those assets get
    /// a Failed card but stay in the pool so the clips that use them keep their asset.
    /// Must be called on the UI thread.
    /// </summary>
    public void ReplaceAll(IReadOnlyList<Asset> assets, IReadOnlyDictionary<int, string>? failed = null)
    {
        ArgumentNullException.ThrowIfNull(assets);

        var old = _projectItems.Values.ToList();
        _projectItems.Clear();
        if (old.Count > 0)
            Removed?.Invoke(old);

        foreach (var asset in assets)
            _projectItems[asset.Id] = asset;

        if (assets.Count > 0)
        {
            var snapshots = new List<AssetProgressUpdate>(assets.Count);
            foreach (var asset in assets)
            {
                string? error = null;
                bool bad = failed != null && failed.TryGetValue(asset.Id, out error);
                snapshots.Add(new AssetProgressUpdate(
                    Asset: asset,
                    Status: bad ? AssetStatus.Failed : AssetStatus.Ready,
                    CurrentStage: bad ? ProcessingStage.Failed : ProcessingStage.Completed,
                    Progress: bad ? 0.0 : 1.0,
                    ErrorMessage: bad ? error : null));
            }
            Progress?.Invoke(new AssetsProgressUpdate(snapshots, 1.0, true));
        }

        BumpRevision();
    }

    /// <summary>The asset with <paramref name="id"/> in the project pool, or null.</summary>
    public Asset? FindById(int id) => _projectItems.TryGetValue(id, out Asset? asset) ? asset : null;

    /// <summary>True when the file's extension is a video, audio, image or 3D model (.zip / .gltf / .glb) type we can import.</summary>
    /// <summary>The media asset that was imported from this file (full path), or null. Compared without regard to case.</summary>
    public Asset? FindBySourcePath(string fullPath)
    {
        foreach (var asset in _projectItems.Values)
        {
            if (asset is (VideoAsset or AudioAsset or ImageAsset or ModelAsset)
                && string.Equals(asset.SourcePath, fullPath, StringComparison.OrdinalIgnoreCase))
                return asset;
        }

        return null;
    }

    public static bool IsSupported(string path)
    {
        var ext = Path.GetExtension(path);
        return VideoExtensions.Contains(ext) || AudioExtensions.Contains(ext) || ImageExtensions.Contains(ext) || ModelImporter.IsModelSource(path)
            || ext.Equals(".spcustom", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<AssetsResult> LoadMediaAsync(
        IReadOnlyList<string> filePaths,
        Action<AssetsProgressUpdate>? onProgress = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(filePaths);

        if (filePaths.Count == 0)
        {
            return new AssetsResult();
        }

        var itemMap = new Dictionary<string, Asset>(StringComparer.OrdinalIgnoreCase);
        var states = new Dictionary<Asset, AssetState>();
        var initialVideos = new List<VideoAsset>();
        var initialAudios = new List<AudioAsset>();
        var initialImages = new List<ImageAsset>();
        var initialModels = new List<ModelAsset>();
        var initialCustoms = new List<CustomAsset>();

        foreach (var rawPath in filePaths)
        {
            var fullPath = Path.GetFullPath(rawPath);
            if (!File.Exists(fullPath))
                continue;

            var ext = Path.GetExtension(fullPath);
            var name = Path.GetFileName(fullPath);
            var fileLen = new FileInfo(fullPath).Length;

            if (ext.Equals(".spcustom", StringComparison.OrdinalIgnoreCase))
            {
                var custom = CustomAsset.FromFile(fullPath);
                initialCustoms.Add(custom);
                _projectItems[custom.Id] = custom;
                BumpRevision();
                continue;
            }

            if (ModelImporter.IsModelSource(fullPath))
            {
                // A glTF zip / .gltf / .glb: no cache generator involved, ImportModelsAsync unpacks and reads it
                var model = new ModelAsset { Name = name, SourcePath = fullPath, FileSizeBytes = fileLen };
                initialModels.Add(model);
                _projectItems[model.Id] = model;
                BumpRevision();
                continue;
            }

            Asset item;
            if (AudioExtensions.Contains(ext))
            {
                var audio = new AudioAsset
                {
                    Name = name,
                    SourcePath = fullPath,
                    Metadata = new AudioMetadata
                    {
                        FilePath = fullPath,
                        FileName = name,
                        FileSizeBytes = fileLen,
                    },
                };
                initialAudios.Add(audio);
                item = audio;
            }
            else if (ImageExtensions.Contains(ext))
            {
                var img = new ImageAsset
                {
                    Name = name,
                    SourcePath = fullPath,
                    Metadata = new ImageMetadata
                    {
                        FilePath = fullPath,
                        FileName = name,
                        FileSizeBytes = fileLen,
                    },
                };
                initialImages.Add(img);
                item = img;
            }
            else
            {
                var vid = new VideoAsset
                {
                    Name = name,
                    SourcePath = fullPath,
                    Metadata = new VideoMetadata
                    {
                        FilePath = fullPath,
                        FileName = name,
                        FileSizeBytes = fileLen,
                    },
                };
                initialVideos.Add(vid);
                item = vid;
            }

            states[item] = new AssetState { Asset = item };
            _projectItems[item.Id] = item;
            BumpRevision();
            itemMap[fullPath] = item;
        }

        if (itemMap.Count == 0 && initialModels.Count == 0 && initialCustoms.Count == 0)
        {
            return new AssetsResult();
        }

        // Models unpack / parse on a background thread while the cache generator works on the media
        Task modelsTask = initialModels.Count > 0
            ? ImportModelsAsync(initialModels, onProgress, cancellationToken)
            : Task.CompletedTask;

        try
        {
            if (itemMap.Count > 0)
                await RunCliAsync(itemMap, states, ApplyImported, onProgress, quietOnCancel: false, cancellationToken, onProbed: ApplyProbe);
        }
        finally
        {
            await modelsTask;
        }

        if (initialCustoms.Count > 0)
        {
            var customSnaps = initialCustoms
                .Select(c => new AssetProgressUpdate(c, AssetStatus.Ready, ProcessingStage.Completed, 1.0))
                .ToList();
            var customUpdate = new AssetsProgressUpdate(customSnaps, 1.0, true);
            Progress?.Invoke(customUpdate);
            onProgress?.Invoke(customUpdate);
        }

        return new AssetsResult
        {
            Videos = initialVideos,
            Audios = initialAudios,
            Images = initialImages,
            Models = initialModels,
            Customs = initialCustoms,
        };
    }

    /// <summary>
    /// Imports glTF models (zip / .gltf / .glb): unpacks the zip into the cache, finds the model and reads it once (triangle count, proves the file is usable),
    /// reporting progress like the cache generator does (Processing, then Ready or Failed). A model that cannot be read stays in the pool as a Failed card.
    /// </summary>
    private async Task ImportModelsAsync(
        IReadOnlyList<ModelAsset> models,
        Action<AssetsProgressUpdate>? onProgress,
        CancellationToken cancellationToken
    )
    {
        var states = models.Select(m => new AssetState { Asset = m }).ToList();

        void Dispatch(bool finished)
        {
            var snapshots = states.Select(s => s.ToSnapshot()).ToList();
            double total = finished && states.All(s => s.Status == AssetStatus.Ready) ? 1.0 : states.Average(s => s.Progress);
            var update = new AssetsProgressUpdate(snapshots, total, finished);
            Progress?.Invoke(update);
            onProgress?.Invoke(update);
        }

        Dispatch(false);

        foreach (var state in states)
        {
            var model = (ModelAsset)state.Asset;
            state.Status = AssetStatus.Processing;
            state.CurrentStage = ProcessingStage.Model;
            Dispatch(false);

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Run(() => ModelImporter.Prepare(model), cancellationToken);

                state.Status = AssetStatus.Ready;
                state.CurrentStage = ProcessingStage.Completed;
                state.Progress = 1.0;
            }
            catch (OperationCanceledException)
            {
                state.Status = AssetStatus.Failed;
                state.CurrentStage = ProcessingStage.Failed;
                state.ErrorMessage = "Media loading was cancelled by user.";
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                state.Status = AssetStatus.Failed;
                state.CurrentStage = ProcessingStage.Failed;
                state.ErrorMessage = ex.Message;
            }

            Dispatch(false);
        }

        Dispatch(true);
    }

    /// <summary>
    /// Runs the in-process cache generator for <paramref name="itemMap"/> (full source path -> asset), reporting progress for every asset in
    /// <paramref name="states"/>. <paramref name="applyMetadata"/> turns a finished metadata file into asset data: import fills the
    /// asset in place, a cache rebuild merges into an existing asset. <paramref name="quietOnCancel"/> = on cancel report nothing.
    /// </summary>
    private async Task RunCliAsync(
        Dictionary<string, Asset> itemMap,
        Dictionary<Asset, AssetState> states,
        Action<Asset, string> applyMetadata,
        Action<AssetsProgressUpdate>? onProgress,
        bool quietOnCancel,
        CancellationToken cancellationToken,
        Action<Asset, CacheEvent>? onProbed = null
    )
    {
        bool finishedDispatched = false;

        void DispatchProgress(bool finished = false, string? batchError = null)
        {
            if (onProgress == null && Progress == null) return;

            // A silent run (cache rebuild) says nothing once it was cancelled: the project it belonged to may be gone.
            if (quietOnCancel && cancellationToken.IsCancellationRequested) return;

            var snapshots = states.Values.Select(s => s.ToSnapshot()).ToList();
            var totalProgress = finished && states.Values.All(s => s.Status == AssetStatus.Ready)
                ? 1.0
                : (states.Count > 0 ? states.Values.Average(s => s.Progress) : 0.0);

            finishedDispatched |= finished;
            var update = new AssetsProgressUpdate(snapshots, totalProgress, finished, batchError);
            Progress?.Invoke(update);
            onProgress?.Invoke(update);
        }

        // Emit initial queued status
        DispatchProgress();

        var nameToItemQueue = itemMap
            .Values.GroupBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => new Queue<Asset>(g), StringComparer.OrdinalIgnoreCase);

        // Matches a cache event to the asset it belongs to (the generator echoes back the path exactly as passed in)
        Asset? ResolveItem(CacheEvent ev)
        {
            if (!string.IsNullOrEmpty(ev.Source) && itemMap.TryGetValue(ev.Source, out var bySource))
                return bySource;

            var fileName = ev.File;
            if (string.IsNullOrEmpty(fileName))
                return null;

            if (nameToItemQueue.TryGetValue(fileName, out var q) && q.Count > 0)
            {
                return q.Peek();
            }

            return itemMap.Values.FirstOrDefault(i =>
                string.Equals(i.Name, fileName, StringComparison.OrdinalIgnoreCase)
            );
        }

        try
        {
            await foreach (var ev in CacheGenerator.RunAsync(itemMap.Keys.ToList(), new CacheOptions(), cancellationToken))
            {
                if (ev.Type == CacheEventType.BatchComplete)
                {
                    break;
                }

                if (string.IsNullOrEmpty(ev.File))
                    continue;

                var fileName = ev.File;
                var metaFile = ev.MetadataFile;
                var item = ResolveItem(ev);
                if (item == null)
                    continue;

                var state = states[item];

                switch (ev.Type)
                {
                    case CacheEventType.Start:
                        state.Status = AssetStatus.Processing;
                        state.CurrentStage = ProcessingStage.Queued;
                        DispatchProgress();
                        break;

                    case CacheEventType.Probed:
                        // The file was read: its length and tracks are known, so it can be used now (it plays from the original file
                        // until its cache is made). Nothing is made yet, so it stays Processing.
                        if (onProbed != null && (state.Status is AssetStatus.Queued or AssetStatus.Processing))
                        {
                            try
                            {
                                onProbed(item, ev);
                                state.Usable = true;
                            }
                            catch (Exception ex)
                            {
                                Debug.WriteLine($"[Cache] Could not use '{item.Name}' before its cache was made: {ex.Message}");
                            }
                        }

                        state.Status = AssetStatus.Processing;
                        DispatchProgress();
                        break;

                    case CacheEventType.Progress:
                        var (stage, trackIdx) = MediaMetadataParser.ParseStage(ev.Stage ?? "");

                        state.Status = AssetStatus.Processing;
                        state.CurrentStage = stage;
                        state.TrackIndex = trackIdx;
                        state.Progress = ev.Percent / 100.0;
                        DispatchProgress();
                        break;

                    case CacheEventType.Complete:
                    case CacheEventType.Cached:
                        try
                        {
                            if (string.IsNullOrEmpty(metaFile))
                                throw new InvalidOperationException("No metadata file was reported.");

                            applyMetadata(item, metaFile);

                            state.Status = AssetStatus.Ready;
                            state.CurrentStage = ProcessingStage.Completed;
                            state.Progress = 1.0;
                            state.TrackIndex = null;

                            // Clips may already play this asset's original: they pick up the proxy, thumbnails and waveform now
                            if (state.Usable)
                                CacheFinishedAfterUse?.Invoke(item);
                        }
                        catch (Exception ex)
                        {
                            state.Status = AssetStatus.Failed;
                            state.CurrentStage = ProcessingStage.Failed;
                            state.ErrorMessage = $"Metadata load failed: {ex.Message}";
                        }

                        if (
                            nameToItemQueue.TryGetValue(fileName, out var q)
                            && q.Count > 0
                            && q.Peek() == item
                        )
                        {
                            q.Dequeue();
                        }

                        DispatchProgress();
                        break;

                    case CacheEventType.Error:
                        state.Status = AssetStatus.Failed;
                        state.CurrentStage = ProcessingStage.Failed;
                        state.ErrorMessage = string.IsNullOrEmpty(ev.Message) ? "Unknown error" : ev.Message;
                        DispatchProgress();
                        break;
                }
            }

            // Anything that never completed can't have metadata, so it fails
            foreach (var s in states.Values.Where(s =>
                s.Status is AssetStatus.Queued or AssetStatus.Processing))
            {
                s.Status = AssetStatus.Failed;
                s.CurrentStage = ProcessingStage.Failed;
                s.ErrorMessage = "Asset did not finish processing.";
            }

            DispatchProgress(finished: true);
        }
        catch (OperationCanceledException)
        {
            const string cancelMsg = "Media loading was cancelled by user.";
            foreach (var item in itemMap.Values.Where(i => states[i].Status != AssetStatus.Ready))
            {
                states[item].Status = AssetStatus.Failed;
                states[item].CurrentStage = ProcessingStage.Failed;
                states[item].ErrorMessage = cancelMsg;
            }
            if (quietOnCancel)
                finishedDispatched = true;
            else
                DispatchProgress(finished: true, batchError: cancelMsg);
            throw;
        }
        catch (Exception ex)
        {
            foreach (var item in itemMap.Values.Where(i => states[i].Status != AssetStatus.Ready))
            {
                states[item].Status = AssetStatus.Failed;
                states[item].CurrentStage = ProcessingStage.Failed;
                states[item].ErrorMessage = ex.Message;
            }
            DispatchProgress(finished: true, batchError: ex.Message);
            throw;
        }
        finally
        {
            if (!finishedDispatched)
            {
                DispatchProgress(finished: true);
            }
        }
    }

    /// <summary>
    /// Makes the cache files of assets that are ALREADY in the project again (a project was opened and its proxies, thumbnails,
    /// filmstrips or peaks are gone, e.g. the cache was deleted). Unlike <see cref="LoadMediaAsync"/> this creates no assets:
    /// the ones passed in keep their ids (clips point at them) and only get fresh cache data. Nothing is marked as changed.
    /// Returns how many assets could not be rebuilt (their cards go back to Ready, the media itself is fine).
    /// Cancelling is silent (the project may already be closed) and returns 0.
    /// </summary>
    public async Task<int> RegenerateAsync(
        IReadOnlyList<Asset> assets,
        Action<AssetsProgressUpdate>? onProgress = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(assets);

        var itemMap = new Dictionary<string, Asset>(StringComparer.OrdinalIgnoreCase);
        var groups = new Dictionary<string, List<Asset>>(StringComparer.OrdinalIgnoreCase);
        var states = new Dictionary<Asset, AssetState>();

        foreach (var asset in assets)
        {
            if (asset is not (VideoAsset or AudioAsset or ImageAsset) || string.IsNullOrEmpty(asset.SourcePath))
                continue;

            string full;
            try
            {
                full = Path.GetFullPath(asset.SourcePath);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            if (!File.Exists(full))
                continue; // offline media cannot be processed

            // Two assets made from the same file share one generator run
            if (!groups.TryGetValue(full, out var group))
            {
                groups[full] = group = [];
                itemMap[full] = asset;
                states[asset] = new AssetState { Asset = asset };
            }
            group.Add(asset);
        }

        if (itemMap.Count == 0)
            return 0;

        void Apply(Asset item, string metadataFile)
        {
            foreach (var target in groups[Path.GetFullPath(item.SourcePath)])
                MergeRegenerated(target, metadataFile);
        }

        try
        {
            await RunCliAsync(itemMap, states, Apply, onProgress, quietOnCancel: true, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Cache] Rebuild failed: {ex.Message}");
        }

        if (cancellationToken.IsCancellationRequested)
            return 0;

        var notRebuilt = states.Values.Where(s => s.Status != AssetStatus.Ready).ToList();
        if (notRebuilt.Count > 0)
        {
            foreach (var s in notRebuilt)
                Debug.WriteLine($"[Cache] Could not rebuild the cache of '{s.Asset.Name}': {s.ErrorMessage}");

            // The media itself is fine, so the card must not stay on Failed
            var snapshots = notRebuilt
                .Select(s => new AssetProgressUpdate(s.Asset, AssetStatus.Ready, ProcessingStage.Completed, 1.0))
                .ToList();
            var update = new AssetsProgressUpdate(snapshots, 1.0, true);
            Progress?.Invoke(update);
            onProgress?.Invoke(update);
        }

        return notRebuilt.Count;
    }

    /// <summary>
    /// The file was read but its cache is not made yet: gives the asset what placing it needs (length, size, one embedded audio asset per
    /// audio stream). The audio assets are created HERE, with their final identity, so clips made now keep pointing at them when
    /// <see cref="ApplyImported"/> fills them in later. Until then they have no conformed audio, so they are silent.
    /// </summary>
    private static void ApplyProbe(Asset item, CacheEvent ev)
    {
        var duration = TimeSpan.FromSeconds(Math.Max(0.0, ev.DurationSeconds));

        switch (item)
        {
            case VideoAsset video when video.Metadata != null && string.Equals(ev.MediaType, "Video", StringComparison.OrdinalIgnoreCase):
            {
                var old = video.Metadata;
                video.Metadata = new VideoMetadata
                {
                    FilePath = old.FilePath,
                    FileName = old.FileName,
                    FileSizeBytes = old.FileSizeBytes,
                    Duration = duration,
                    Width = ev.Width > 0 ? ev.Width : 1920,
                    Height = ev.Height > 0 ? ev.Height : 1080,
                };

                var tracks = new List<AudioAsset>(ev.AudioTracks);
                for (int i = 0; i < ev.AudioTracks; i++)
                {
                    tracks.Add(new AudioAsset
                    {
                        Name = $"{video.Name} [Track {i + 1}]",
                        Metadata = new AudioMetadata
                        {
                            Duration = duration,
                            Codec = AudioCodec.Pcm,
                            SampleRateHz = 48000,
                            Channels = 2,
                            Layout = ChannelLayout.Stereo,
                            BitDepth = 16,
                        },
                    });
                }

                video.AudioProjectItems = tracks;
                break;
            }

            case AudioAsset audio when audio.Metadata != null && string.Equals(ev.MediaType, "Audio", StringComparison.OrdinalIgnoreCase):
            {
                var old = audio.Metadata;
                audio.Metadata = new AudioMetadata
                {
                    FilePath = old.FilePath,
                    FileName = old.FileName,
                    FileSizeBytes = old.FileSizeBytes,
                    Duration = duration,
                    SampleRateHz = 48000,
                    Channels = 2,
                };
                break;
            }

            case ImageAsset when string.Equals(ev.MediaType, "Image", StringComparison.OrdinalIgnoreCase):
                break; // a still has no length: it is placed with a fixed duration, so it is usable as it is

            default:
                // A file the probe sees as another kind than its extension says is not used early: the asset stays unusable
                // until its cache is complete, exactly like before.
                throw new InvalidOperationException("The file is not what its extension says.");
        }
    }

    /// <summary>
    /// Fills a freshly imported asset from its finished metadata file. A video that was already given its audio assets by
    /// <see cref="ApplyProbe"/> keeps them (clips may use them already): they are filled in instead of replaced.
    /// </summary>
    private static void ApplyImported(Asset item, string metadataFile)
    {
        if (item is VideoAsset { AudioProjectItems.Count: > 0 } video)
            MergeFinished(video, metadataFile);
        else
            MediaMetadataParser.LoadFromJson(item, metadataFile);
    }

    private static void MergeFinished(VideoAsset video, string metadataFile)
    {
        var fresh = new VideoAsset { Name = video.Name, SourcePath = video.SourcePath, Metadata = video.Metadata };
        MediaMetadataParser.LoadFromJson(fresh, metadataFile);

        video.Metadata = fresh.Metadata;
        video.VideoProxyMetadata = fresh.VideoProxyMetadata;
        video.ThumbnailMetadata = fresh.ThumbnailMetadata;
        video.FilmstripInfo = fresh.FilmstripInfo;

        // The tracks match by position. One the cache could not make stays (it is silent); extra ones, if any, are added.
        var tracks = new List<AudioAsset>(video.AudioProjectItems);
        for (int i = 0; i < fresh.AudioProjectItems.Count; i++)
        {
            if (i < tracks.Count)
            {
                tracks[i].Metadata = fresh.AudioProjectItems[i].Metadata;
                tracks[i].PeaksPath = fresh.AudioProjectItems[i].PeaksPath;
                tracks[i].ThumbnailMetadata = fresh.AudioProjectItems[i].ThumbnailMetadata;
            }
            else
            {
                tracks.Add(fresh.AudioProjectItems[i]);
            }
        }

        video.AudioProjectItems = tracks;
    }

    /// <summary>
    /// Copies freshly made cache data onto an existing asset WITHOUT replacing the asset or its embedded audio assets
    /// (<see cref="MediaMetadataParser.LoadFromJson"/> alone would create new audio assets with new ids and clips would lose them).
    /// The asset's own metadata (codec, size, ...) is kept as saved in the project.
    /// </summary>
    private static void MergeRegenerated(Asset target, string metadataFile)
    {
        switch (target)
        {
            case VideoAsset video:
            {
                var fresh = new VideoAsset { Name = video.Name, SourcePath = video.SourcePath, Metadata = video.Metadata };
                MediaMetadataParser.LoadFromJson(fresh, metadataFile);

                video.VideoProxyMetadata = fresh.VideoProxyMetadata;
                video.ThumbnailMetadata = fresh.ThumbnailMetadata;
                video.FilmstripInfo = fresh.FilmstripInfo;

                // Embedded audio tracks match by position
                int tracks = Math.Min(video.AudioProjectItems.Count, fresh.AudioProjectItems.Count);
                for (int i = 0; i < tracks; i++)
                {
                    video.AudioProjectItems[i].Metadata = fresh.AudioProjectItems[i].Metadata;
                    video.AudioProjectItems[i].PeaksPath = fresh.AudioProjectItems[i].PeaksPath;
                    video.AudioProjectItems[i].ThumbnailMetadata = fresh.AudioProjectItems[i].ThumbnailMetadata;
                }
                break;
            }

            case AudioAsset audio:
            {
                var fresh = new AudioAsset { Name = audio.Name, SourcePath = audio.SourcePath, Metadata = audio.Metadata };
                MediaMetadataParser.LoadFromJson(fresh, metadataFile);

                audio.ProxyMetadata = fresh.ProxyMetadata;
                audio.PeaksPath = fresh.PeaksPath;
                audio.ThumbnailMetadata = fresh.ThumbnailMetadata;
                break;
            }

            case ImageAsset image:
            {
                var fresh = new ImageAsset { Name = image.Name, SourcePath = image.SourcePath, Metadata = image.Metadata };
                MediaMetadataParser.LoadFromJson(fresh, metadataFile);

                image.ProxyMetadata = fresh.ProxyMetadata;
                image.ThumbnailMetadata = fresh.ThumbnailMetadata;
                break;
            }
        }
    }

    /// <summary>
    /// Adds an asset that needs no import and no cache files (a sequence) to the pool and announces it as a finished card.
    /// Must be called on the UI thread.
    /// </summary>
    public void Add(Asset asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        if (!_projectItems.TryAdd(asset.Id, asset))
            return;

        Progress?.Invoke(new AssetsProgressUpdate(
            [new AssetProgressUpdate(asset, AssetStatus.Ready, ProcessingStage.Completed, 1.0)],
            1.0,
            true));
        BumpRevision();
    }

    public void Delete(IReadOnlyList<Asset> assets)
    {
        ArgumentNullException.ThrowIfNull(assets);
        var removed = new List<Asset>();
        foreach (var item in assets)
        {
            if (_projectItems.TryRemove(item.Id, out var gone))
                removed.Add(gone);
        }

        if (removed.Count > 0)
        {
            Removed?.Invoke(removed);
            BumpRevision();
        }
    }

    public AssetsResult GetProjectItems()
    {
        var videos = new List<VideoAsset>();
        var audios = new List<AudioAsset>();
        var images = new List<ImageAsset>();
        var sequences = new List<SequenceAsset>();
        var primitives = new List<PrimitiveAsset>();
        var texts = new List<TextAsset>();
        var adjustments = new List<AdjustmentAsset>();
        var models = new List<ModelAsset>();
        var customs = new List<CustomAsset>();
        var sharedTransforms = new List<SharedTransformAsset>();
        var materials = new List<MaterialAsset>();
        var templates = new List<TemplateAsset>();

        foreach (var item in _projectItems.Values)
        {
            switch (item)
            {
                case VideoAsset v:
                    videos.Add(v);
                    break;
                case AudioAsset a:
                    audios.Add(a);
                    break;
                case ImageAsset i:
                    images.Add(i);
                    break;
                case SequenceAsset s:
                    sequences.Add(s);
                    break;
                case PrimitiveAsset p:
                    primitives.Add(p);
                    break;
                case TextAsset t:
                    texts.Add(t);
                    break;
                case AdjustmentAsset adj:
                    adjustments.Add(adj);
                    break;
                case ModelAsset m:
                    models.Add(m);
                    break;
                case CustomAsset c:
                    customs.Add(c);
                    break;
                case SharedTransformAsset st:
                    sharedTransforms.Add(st);
                    break;
                case MaterialAsset mat:
                    materials.Add(mat);
                    break;
                case TemplateAsset tpl:
                    templates.Add(tpl);
                    break;
            }
        }

        return new AssetsResult
        {
            Videos = videos,
            Audios = audios,
            Images = images,
            Sequences = sequences,
            Primitives = primitives,
            Texts = texts,
            Adjustments = adjustments,
            Models = models,
            Customs = customs,
            SharedTransforms = sharedTransforms,
            Materials = materials,
            Templates = templates,
        };
    }
}