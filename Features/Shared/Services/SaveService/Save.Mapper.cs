namespace SparkyEdit.Features;

using SparkyEdit.AssetPanel;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AssetCore = SparkyEdit.AssetPanel.Core;
using CoreLimits = SparkyEdit.TimelinePanel.Core.Limits; // plain "Limits" is the SparkyEdit.Limits namespace from here
using TimelineViewState = SparkyEdit.TimelinePanel.Features.TimelineViewState;

/// <summary>
/// Live model &lt;-&gt; DTOs: the only place that knows both sides.
/// <see cref="Snapshot"/> copies values out of the running app (UI thread, no IO).
/// <see cref="Build"/> turns a parsed file into a complete, detached project (any thread, never touches the engine):
/// it enforces the invariants the engine normally guarantees (sorted, non-overlapping clips per track, valid ids,
/// valid references) and repairs or drops what breaks them, reporting every drop as a <see cref="LoadWarning"/>.
/// </summary>
internal static class SparkyMapper
{
    // =========================================================================
    // SNAPSHOT  (live model -> DTOs)
    // =========================================================================

    /// <summary>Must run on the UI thread. Only copies values, so the result is safe to serialize on another thread.</summary>
    public static SparkyFile Snapshot(string projectName, string writtenBy, string targetPath)
    {
        string? baseDir = Path.GetDirectoryName(Path.GetFullPath(targetPath));
        IReadOnlyList<Timeline> timelines = TimelineEditor.Timeline.GetAll();

        // Every asset that matters: the pool, plus everything a clip / transition points at (transition assets and
        // embedded audio are not in the pool), plus the embedded audio of videos.
        var assets = new SortedDictionary<int, Asset>();
        var pool = new HashSet<int>();

        void Collect(Asset? asset)
        {
            if (asset == null || !assets.TryAdd(asset.Id, asset))
                return;
            if (asset is VideoAsset v)
            {
                foreach (AudioAsset audio in v.AudioProjectItems)
                    Collect(audio);
            }
        }

        AssetsResult items = AssetCore.Instance.GetProjectItems();
        foreach (Asset a in items.Videos.Cast<Asset>().Concat(items.Audios).Concat(items.Images).Concat(items.Sequences).Concat(items.Primitives).Concat(items.Models))
        {
            pool.Add(a.Id);
            Collect(a);
        }

        foreach (Timeline timeline in timelines)
        {
            foreach (Clip clip in timeline.Clips)
                Collect(clip.Asset);
            foreach (Transition transition in timeline.Transitions)
                Collect(transition.Asset);
        }

        TimelineViewState? view = TimelineContext.Instance.ActiveState;

        return new SparkyFile
        {
            WrittenBy = writtenBy,
            SavedAtUtc = DateTime.UtcNow.ToString("O"),
            Project = new ProjectDto
            {
                Name = projectName,
                ActiveTimelineId = TimelineOperations.ActiveTimelineOrNull?.Id,
            },
            Assets = [.. assets.Values.Select(a => ToDto(a, pool.Contains(a.Id), baseDir))],
            Timelines = [.. timelines.Select(t => ToDto(t, view != null && ReferenceEquals(view.Timeline, t) ? view : null))],
        };
    }

    private static AssetDto ToDto(Asset asset, bool inPool, string? baseDir)
    {
        MediaSourceDto? source = null;
        if (!string.IsNullOrEmpty(asset.SourcePath))
        {
            string? relative = null;
            try
            {
                if (baseDir != null)
                {
                    string r = Path.GetRelativePath(baseDir, asset.SourcePath);
                    relative = Path.IsPathRooted(r) ? null : r; // a different drive stays absolute-only
                }
            }
            catch (ArgumentException) { }

            long size = asset switch
            {
                VideoAsset v => v.Metadata?.FileSizeBytes ?? 0,
                AudioAsset a => a.Metadata?.FileSizeBytes ?? 0,
                ImageAsset i => i.Metadata?.FileSizeBytes ?? 0,
                ModelAsset m => m.FileSizeBytes,
                _ => 0,
            };

            source = new MediaSourceDto { AbsolutePath = asset.SourcePath, RelativePath = relative, SizeBytes = size };
        }

        return asset switch
        {
            VideoAsset v => new AssetDto
            {
                Id = v.Id,
                Kind = AssetType.Video,
                Name = v.Name,
                InPool = inPool,
                Source = source,
                Video = v.Metadata,
                VideoProxy = SaveCachePaths.ToRelative(v.VideoProxyMetadata),
                Thumbnail = SaveCachePaths.ToRelative(v.ThumbnailMetadata),
                Filmstrip = SaveCachePaths.ToRelative(v.FilmstripInfo),
                EmbeddedAudioAssetIds = [.. v.AudioProjectItems.Select(a => a.Id)],
            },
            AudioAsset a => new AssetDto
            {
                Id = a.Id,
                Kind = AssetType.Audio,
                Name = a.Name,
                InPool = inPool,
                Source = source,
                Audio = a.Metadata,
                AudioProxy = SaveCachePaths.ToRelative(a.ProxyMetadata),
                Thumbnail = SaveCachePaths.ToRelative(a.ThumbnailMetadata),
                PeaksPath = SparkyPaths.ToCacheRelativePath(a.PeaksPath),
            },
            ImageAsset i => new AssetDto
            {
                Id = i.Id,
                Kind = AssetType.Image,
                Name = i.Name,
                InPool = inPool,
                Source = source,
                Image = i.Metadata,
                ImageProxy = SaveCachePaths.ToRelative(i.ProxyMetadata),
                Thumbnail = SaveCachePaths.ToRelative(i.ThumbnailMetadata),
            },
            SequenceAsset s => new AssetDto
            {
                Id = s.Id,
                Kind = AssetType.Sequence,
                Name = s.Name,
                InPool = inPool,
                TimelineId = s.Timeline.Id,
            },
            ModelAsset m => new AssetDto
            {
                Id = m.Id,
                Kind = AssetType.ThreeD,
                Name = m.Name,
                InPool = inPool,
                Source = source,
                Model = new ModelDto { Entry = m.Entry, Triangles = m.TriangleCount, TextureFilter = (int)m.TextureFilter, SizeMultiplier = m.SizeMultiplier },
            },
            PrimitiveAsset pr => new AssetDto
            {
                Id = pr.Id,
                Kind = AssetType.ThreeD,
                Name = pr.Name,
                InPool = inPool,
                Shape = pr.Shape,
            },
            _ => new AssetDto
            {
                Id = asset.Id,
                Kind = asset.Type,
                Name = asset.Name,
                InPool = inPool,
                Source = source,
            },
        };
    }

    private static TimelineDto ToDto(Timeline timeline, TimelineViewState? view) =>
        new()
        {
            Id = timeline.Id,
            Name = timeline.Name,
            FrameRate = timeline.FrameRate,
            Width = timeline.Width,
            Height = timeline.Height,
            SampleRate = timeline.SampleRate,
            PlayheadPosition = timeline.PlayheadPosition,
            WorkAreaIn = timeline.WorkAreaIn,
            WorkAreaOut = timeline.WorkAreaOut,
            Tracks = [.. timeline.Tracks.Select(t => ToDto(t))],
            Markers =
            [
                .. timeline.Markers.Select(m => new MarkerDto { Id = m.Id, Start = m.Start, Name = m.Name, Color = m.Color }),
            ],
            View = view == null
                ? null
                : new TimelineViewDto
                {
                    Zoom = view.Zoom,
                    ScrollX = view.ScrollOffsetX,
                    ScrollY = view.ScrollOffsetY,
                    TrackHeights = [.. view.Tracks.Select(t => t.Height)],
                },
        };

    private static TrackDto ToDto(Track track) =>
        new()
        {
            Index = track.Index,
            IsEnabled = track.IsEnabled,
            IsLocked = track.IsLocked,
            IsTargeted = track.IsTargeted,
            IsSyncLocked = track.IsSyncLocked,
            Clips =
            [
                .. track.Clips.Select(c => new ClipDto
                {
                    Id = c.Id,
                    Type = c.Type,
                    AssetId = c.Asset?.Id,
                    Start = c.Start,
                    Duration = c.Duration,
                    SourceIn = c.SourceIn,
                    Speed = c.Speed,
                    IsReversed = c.IsReversed,
                    IsEnabled = c.IsEnabled,
                    FxEnabled = c.FxEnabled,
                    Color = c.Color,
                    LinkId = c.LinkId,
                    GroupId = c.GroupId,
                    Effects = EffectsToDto(c.Effects),
                }),
            ],
            Transitions =
            [
                .. track.Transitions.Select(t => new TransitionDto
                {
                    Id = t.Id,
                    AssetId = t.Asset.Id,
                    Type = t.Type,
                    ClipLeftId = t.ClipLeft?.Id,
                    ClipRightId = t.ClipRight?.Id,
                    LeftDuration = t.LeftDuration,
                    RightDuration = t.RightDuration,
                }),
            ],
        };

    // =========================================================================
    // BUILD  (DTOs -> detached live model)
    // =========================================================================

    /// <summary>
    /// Builds the whole project in memory. Safe on a background thread. Nothing is registered anywhere: the caller swaps
    /// the result in (or throws it away). Repairable problems go to <paramref name="warnings"/>.
    /// </summary>
    public static LoadedProject Build(SparkyFile file, string? sparkyPath, List<LoadWarning> warnings)
    {
        string? baseDir = sparkyPath == null ? null : Path.GetDirectoryName(Path.GetFullPath(sparkyPath));

        // ---- assets ----
        var byId = new Dictionary<int, Asset>();
        var failed = new Dictionary<int, string>();
        var poolAssets = new List<Asset>();
        var missingCacheIds = new HashSet<int>();

        foreach (AssetDto dto in file.Assets.OrderBy(a => a.Id))
        {
            if (byId.ContainsKey(dto.Id))
            {
                warnings.Add(new(LoadWarningKind.DuplicateId, $"Asset id {dto.Id} appears twice; the second one was ignored.", dto.Id));
                continue;
            }

            Asset? asset = BuildAsset(dto, baseDir, warnings, failed, missingCacheIds);
            if (asset == null)
                continue;

            byId[dto.Id] = asset;
            if (dto.InPool && dto.Kind is AssetType.Video or AssetType.Audio or AssetType.Image or AssetType.Sequence or AssetType.ThreeD)
                poolAssets.Add(asset);
        }

        // Embedded audio of videos (second pass: the audio assets exist now)
        foreach (AssetDto dto in file.Assets)
        {
            if (dto.EmbeddedAudioAssetIds.Count == 0 || !byId.TryGetValue(dto.Id, out Asset? a) || a is not VideoAsset video)
                continue;

            var audios = new List<AudioAsset>();
            foreach (int audioId in dto.EmbeddedAudioAssetIds)
            {
                if (byId.TryGetValue(audioId, out Asset? audio) && audio is AudioAsset au)
                    audios.Add(au);
                else
                    warnings.Add(new(LoadWarningKind.DanglingAssetRef, $"Video '{video.Name}' lost its embedded audio (asset {audioId} is missing).", dto.Id));
            }
            video.AudioProjectItems = audios;
        }

        // Assets whose media is there but whose cache files are gone get their cache made again when the project is opened.
        // Embedded audio tracks (they have no media of their own) are rebuilt through the video they came from.
        var embeddedAudioIds = new HashSet<int>(file.Assets.SelectMany(d => d.EmbeddedAudioAssetIds));
        var cacheMissing = new List<Asset>();
        foreach (AssetDto dto in file.Assets)
        {
            if (!byId.TryGetValue(dto.Id, out Asset? a) || failed.ContainsKey(dto.Id) || embeddedAudioIds.Contains(dto.Id))
                continue;
            if (a is not (VideoAsset or AudioAsset or ImageAsset) || string.IsNullOrEmpty(a.SourcePath))
                continue;

            bool missing = missingCacheIds.Contains(dto.Id)
                || (a is VideoAsset v && v.AudioProjectItems.Any(au => missingCacheIds.Contains(au.Id)));
            if (missing)
                cacheMissing.Add(a);
        }

        // ---- timelines ----
        var timelines = new List<Timeline>();
        var views = new Dictionary<int, TimelineViewDto>();
        var timelineIds = new HashSet<int>();

        foreach (TimelineDto dto in file.Timelines)
        {
            if (!timelineIds.Add(dto.Id))
                throw new SparkyFileException(SparkyFileErrorCode.Corrupt, $"The project contains two timelines with id {dto.Id}.");

            timelines.Add(BuildTimeline(dto, byId, warnings));
            if (dto.View != null)
                views[dto.Id] = dto.View;
        }

        if (timelines.Count == 0)
            timelines.Add(new Timeline { Name = "Main Sequence" });

        // Sequence assets play the timeline their dto names
        foreach (AssetDto dto in file.Assets)
        {
            if (dto.Kind != AssetType.Sequence || !byId.TryGetValue(dto.Id, out Asset? a) || a is not SequenceAsset sequence)
                continue;

            Timeline? target = dto.TimelineId is int timelineId ? timelines.FirstOrDefault(t => t.Id == timelineId) : null;
            if (target == null)
            {
                warnings.Add(new(LoadWarningKind.DanglingAssetRef, $"Sequence '{sequence.Name}' lost its timeline; it is empty now.", dto.Id));
                target = new Timeline { Name = sequence.Name, FrameRate = timelines[0].FrameRate, Width = timelines[0].Width, Height = timelines[0].Height, SampleRate = timelines[0].SampleRate };
                timelines.Add(target);
            }
            sequence.Timeline = target;
            if (!string.IsNullOrWhiteSpace(sequence.Name))
                target.Name = sequence.Name; // the sequence and its timeline share one name (the tab shows it)
        }

        Timeline active =
            (file.Project.ActiveTimelineId is int activeId ? timelines.FirstOrDefault(t => t.Id == activeId) : null)
            ?? timelines[0];

        return new LoadedProject
        {
            Name = string.IsNullOrWhiteSpace(file.Project.Name) ? "Untitled" : file.Project.Name,
            PoolAssets = poolAssets,
            FailedAssets = failed,
            Timelines = timelines,
            Active = active,
            Views = views,
            CacheMissingAssets = cacheMissing,
        };
    }

    // ---- assets ----

    private static Asset? BuildAsset(
        AssetDto dto,
        string? baseDir,
        List<LoadWarning> warnings,
        Dictionary<int, string> failed,
        HashSet<int> missingCacheIds
    )
    {
        // Where is the media now? absolute path first, then relative to the project file (moved together).
        string path = dto.Source?.AbsolutePath ?? string.Empty;
        bool needsMedia = (dto.Kind is AssetType.Video or AssetType.Audio or AssetType.Image) || (dto.Kind == AssetType.ThreeD && dto.Model != null);

        if (needsMedia && path.Length > 0)
        {
            string? found = null;
            if (File.Exists(path))
                found = path;
            else if (baseDir != null && !string.IsNullOrEmpty(dto.Source?.RelativePath))
            {
                try
                {
                    string candidate = Path.GetFullPath(Path.Combine(baseDir, dto.Source!.RelativePath!));
                    if (File.Exists(candidate))
                        found = candidate;
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
            }

            if (found == null)
            {
                failed[dto.Id] = $"Media file not found: {path}";
                warnings.Add(new(LoadWarningKind.MediaMissing, $"'{dto.Name}' is offline: {path}", dto.Id));
            }
            else
            {
                path = found;
                long expected = dto.Source?.SizeBytes ?? 0;
                if (expected > 0 && new FileInfo(found).Length != expected)
                    warnings.Add(new(LoadWarningKind.MediaChanged, $"'{dto.Name}' has changed since the project was saved.", dto.Id));
            }
        }
        else if (needsMedia)
        {
            failed[dto.Id] = "The project has no media path for this asset.";
        }

        string name = string.IsNullOrEmpty(dto.Name) ? Path.GetFileName(path) : dto.Name;

        Asset? asset;
        switch (dto.Kind)
        {
            case AssetType.Video:
                if (dto.Video is not { Width: > 0 })
                    failed.TryAdd(dto.Id, "The asset was not fully processed when the project was saved.");
                asset = new VideoAsset
                {
                    Id = dto.Id,
                    Name = name,
                    SourcePath = path,
                    Metadata = dto.Video ?? new VideoMetadata { FilePath = path, FileName = name },
                    VideoProxyMetadata = SaveCachePaths.ToAbsolute(dto.VideoProxy),
                    ThumbnailMetadata = SaveCachePaths.ToAbsolute(dto.Thumbnail),
                    FilmstripInfo = SaveCachePaths.ToAbsolute(dto.Filmstrip),
                };
                break;

            case AssetType.Audio:
                if (dto.Audio is not { SampleRateHz: > 0 })
                    failed.TryAdd(dto.Id, "The asset was not fully processed when the project was saved.");
                asset = new AudioAsset
                {
                    Id = dto.Id,
                    Name = name,
                    SourcePath = path,
                    Metadata = dto.Audio ?? new AudioMetadata { FilePath = path, FileName = name },
                    ProxyMetadata = SaveCachePaths.ToAbsolute(dto.AudioProxy),
                    ThumbnailMetadata = SaveCachePaths.ToAbsolute(dto.Thumbnail),
                    PeaksPath = SparkyPaths.ResolveCachePath(dto.PeaksPath),
                };
                break;

            case AssetType.Image:
                // Unlike video / audio, an image's Width / Height are never filled in by the metadata parser (it only records the
                // file path and size), so "Width > 0" would flag every image. A missing metadata block is the real "not processed" case.
                if (dto.Image is null)
                    failed.TryAdd(dto.Id, "The asset was not fully processed when the project was saved.");
                asset = new ImageAsset
                {
                    Id = dto.Id,
                    Name = name,
                    SourcePath = path,
                    Metadata = dto.Image ?? new ImageMetadata { FilePath = path, FileName = name },
                    ProxyMetadata = SaveCachePaths.ToAbsolute(dto.ImageProxy),
                    ThumbnailMetadata = SaveCachePaths.ToAbsolute(dto.Thumbnail),
                };
                break;

            case AssetType.ThreeD:
                // An imported glTF: its source (zip / .gltf / .glb) is found above like the media of a video. The unpacked copy in the cache is made again on demand.
                if (dto.Model != null)
                {
                    return new ModelAsset
                    {
                        Id = dto.Id,
                        Name = name,
                        SourcePath = path,
                        Entry = dto.Model.Entry,
                        TriangleCount = dto.Model.Triangles,
                        FileSizeBytes = dto.Source?.SizeBytes ?? 0,
                        SizeMultiplier = dto.Model.SizeMultiplier > 0.0 && double.IsFinite(dto.Model.SizeMultiplier) ? dto.Model.SizeMultiplier : 1.0,
                        TextureFilter = Enum.IsDefined((SparkyEdit.PlaybackPipeline.SceneComposition.ModelTextureFilter)dto.Model.TextureFilter)
                            ? (SparkyEdit.PlaybackPipeline.SceneComposition.ModelTextureFilter)dto.Model.TextureFilter
                            : SparkyEdit.PlaybackPipeline.SceneComposition.ModelTextureFilter.Smooth,
                    };
                }
                return new PrimitiveAsset { Id = dto.Id, Name = name, Shape = dto.Shape ?? PrimitiveShape.Cube };

            case AssetType.Transition:
                return new TransitionAsset { Id = dto.Id, Name = name };

            case AssetType.Sequence:
                // The timeline is attached once every timeline is built (LinkSequences)
                return new SequenceAsset { Id = dto.Id, Name = name };

            default:
                warnings.Add(new(LoadWarningKind.UnsupportedAsset, $"'{dto.Name}' ({dto.Kind}) cannot be restored by this version.", dto.Id));
                return null;
        }

        // Derived files (proxies, thumbnails, filmstrip, peaks): a missing one is not an error. Opening the project makes
        // them again (LoadedProject.CacheMissingAssets); the warning is only logged, the user is told when the rebuild starts.
        if (MissingCacheFile(dto))
        {
            missingCacheIds.Add(dto.Id);
            warnings.Add(new(LoadWarningKind.CacheMissing, $"Cache files of '{name}' are missing; they are made again.", dto.Id));
        }

        return asset;
    }

    private static bool MissingCacheFile(AssetDto dto)
    {
        // Cache paths are stored relative to the cache root (older files hold absolute ones): resolve before looking.
        static bool Gone(string? p) => !string.IsNullOrEmpty(p) && !File.Exists(SparkyPaths.ResolveCachePath(p));

        return Gone(dto.Thumbnail?.FilePath)
            || Gone(dto.PeaksPath)
            || Gone(dto.VideoProxy?.FilePath)
            || Gone(dto.AudioProxy?.FilePath)
            || Gone(dto.ImageProxy?.FilePath)
            || (dto.Filmstrip is { Sheets.Count: > 0 } f && Gone(f.Sheets[0]));
    }

    // ---- timelines ----

    private static Timeline BuildTimeline(TimelineDto dto, Dictionary<int, Asset> assets, List<LoadWarning> warnings)
    {
        var timeline = new Timeline
        {
            Id = dto.Id,
            Name = dto.Name ?? string.Empty,
            FrameRate = dto.FrameRate,
            Width = ProjectResolution.Clamp(dto.Width),
            Height = ProjectResolution.Clamp(dto.Height),
            SampleRate = ProjectAudio.Normalize(dto.SampleRate),
            PlayheadPosition = Math.Max(0, dto.PlayheadPosition),
        };

        // Work area: In in [0, max], Out in [1, max], and In < Out, otherwise it is cleared
        int? wIn = dto.WorkAreaIn is int i && i >= 0 && i <= CoreLimits.TimelineMaxFrames ? i : null;
        int? wOut = dto.WorkAreaOut is int o && o >= 1 && o <= CoreLimits.TimelineMaxFrames ? o : null;
        if (wIn.HasValue && wOut.HasValue && wOut.Value <= wIn.Value)
        {
            wIn = null;
            wOut = null;
        }
        timeline.WorkAreaIn = wIn;
        timeline.WorkAreaOut = wOut;

        var clipsById = new Dictionary<int, Clip>();
        var usedTrackIndexes = new HashSet<int>();

        foreach (TrackDto trackDto in dto.Tracks.OrderBy(t => t.Index))
        {
            if (trackDto.Index < 0 || trackDto.Index >= CoreLimits.TrackCount)
            {
                warnings.Add(new(LoadWarningKind.InvalidTrack, $"Track {trackDto.Index} is out of range and was dropped.", trackDto.Index));
                continue;
            }
            if (!usedTrackIndexes.Add(trackDto.Index))
            {
                warnings.Add(new(LoadWarningKind.DuplicateId, $"Track {trackDto.Index} appears twice; the second one was ignored.", trackDto.Index));
                continue;
            }

            Track track = timeline.EnsureTrackExists(trackDto.Index);
            track.IsEnabled = trackDto.IsEnabled;
            track.IsLocked = trackDto.IsLocked;
            track.IsTargeted = trackDto.IsTargeted;
            track.IsSyncLocked = trackDto.IsSyncLocked;

            BuildClips(trackDto, track, assets, clipsById, warnings);
        }

        // Transitions need every clip of the timeline to exist (they only ever point at clips of their own track)
        foreach (TrackDto trackDto in dto.Tracks)
        {
            if (trackDto.Index < 0 || trackDto.Index >= timeline.Tracks.Count)
                continue;
            BuildTransitions(trackDto, timeline.Tracks[trackDto.Index], assets, clipsById, warnings);
        }

        // Markers
        var markerIds = new HashSet<int>();
        foreach (MarkerDto m in dto.Markers.OrderBy(m => m.Start))
        {
            if (m.Start < 0 || m.Start > CoreLimits.TimelineMaxFrames)
            {
                warnings.Add(new(LoadWarningKind.InvalidClip, $"Marker '{m.Name}' is outside the timeline and was dropped.", m.Id));
                continue;
            }
            if (!markerIds.Add(m.Id))
            {
                warnings.Add(new(LoadWarningKind.DuplicateId, $"Marker id {m.Id} appears twice; the second one was ignored.", m.Id));
                continue;
            }
            timeline.Markers.Add(new Marker { Id = m.Id, Start = m.Start, Name = m.Name ?? string.Empty, Color = m.Color });
        }

        // The engine never keeps empty tracks beyond the minimum
        timeline.PruneTrailingEmptyTracks();
        return timeline;
    }

    private static void BuildClips(
        TrackDto trackDto,
        Track track,
        Dictionary<int, Asset> assets,
        Dictionary<int, Clip> clipsById,
        List<LoadWarning> warnings
    )
    {
        var accepted = new List<Clip>(trackDto.Clips.Count);

        foreach (ClipDto c in trackDto.Clips)
        {
            if (
                c.Start < 0
                || c.Duration < 0
                || c.SourceIn < 0
                || (long)c.Start + c.Duration > CoreLimits.TimelineMaxFrames
                || double.IsNaN(c.Speed)
                || double.IsInfinity(c.Speed)
                || c.Speed <= 0
            )
            {
                warnings.Add(new(LoadWarningKind.InvalidClip, $"Clip {c.Id} has invalid timing and was dropped.", c.Id));
                continue;
            }

            Asset? asset = null;
            if (c.AssetId is int assetId && !assets.TryGetValue(assetId, out asset))
            {
                warnings.Add(new(LoadWarningKind.DanglingAssetRef, $"Clip {c.Id} uses asset {assetId}, which is not in the project; the clip was dropped.", c.Id));
                continue;
            }

            if (clipsById.ContainsKey(c.Id))
            {
                warnings.Add(new(LoadWarningKind.DuplicateId, $"Clip id {c.Id} appears twice; the second one was dropped.", c.Id));
                continue;
            }

            // Link / group ids come from the clip id generator: make sure new ids can never collide with loaded ones
            if (c.LinkId is int link)
                IdGenerator<Clip>.Track(link);
            if (c.GroupId is int group)
                IdGenerator<Clip>.Track(group);

            var clip = new Clip
            {
                Id = c.Id,
                Type = c.Type,
                Track = track,
                Asset = asset,
                Start = c.Start,
                Duration = c.Duration,
                SourceIn = c.SourceIn,
                Speed = c.Speed,
                IsReversed = c.IsReversed,
                IsEnabled = c.IsEnabled,
                FxEnabled = c.FxEnabled,
                Color = c.Color,
                LinkId = c.LinkId,
                GroupId = c.GroupId,
                Effects = EffectsFromDto(c.Effects, c.Type, c.Id, warnings),
                SelectType = ClipSelectType.None,
            };
            accepted.Add(clip);
            clipsById[clip.Id] = clip;
        }

        // The engine keeps every track sorted and free of overlaps (GetLastClipFrame reads clips[^1])
        accepted.Sort((a, b) => a.Start.CompareTo(b.Start)); // List.Sort is unstable, but equal starts overlap anyway
        int previousEnd = 0;
        foreach (Clip clip in accepted)
        {
            if (clip.Start < previousEnd)
            {
                warnings.Add(new(LoadWarningKind.OverlappingClips, $"Clip {clip.Id} overlapped another clip on track {track.Index + 1} and was dropped.", clip.Id));
                clipsById.Remove(clip.Id);
                continue;
            }

            track.Clips.Add(clip);
            previousEnd = clip.End;
        }
    }

    // =========================================================================
    // EFFECTS  (ClipEffects <-> DTOs)
    // =========================================================================

    private static IReadOnlyList<EffectDto>? EffectsToDto(ClipEffects? effects)
    {
        if (effects == null || effects.Items.Count == 0)
            return null;

        var result = new List<EffectDto>(effects.Items.Count);
        foreach (EffectInstance inst in effects.Items)
        {
            var parameters = new List<ParamDto>(inst.Entries.Count);
            foreach (ParamEntry entry in inst.Entries)
            {
                ParamDef? def = EffectRegistry.FindParam(inst.Ref.DefId, entry.Key);
                if (def == null)
                    continue;

                int count = ComponentsInfo.CountOf(def.Kind);
                parameters.Add(new ParamDto { Key = entry.Key, Value = ValueToArray(entry.Static, count), Keys = KeysToDto(entry.Track, count), KeysOff = entry.Track != null && !entry.KeysOn });
            }

            result.Add(new EffectDto { Id = inst.Ref.DefId, Instance = inst.Ref.Instance, Enabled = inst.Enabled, Params = parameters });
        }
        return result;
    }

    private static IReadOnlyList<KeyframeDto>? KeysToDto(KeyframeTrack? track, int count)
    {
        if (track == null)
            return null;

        var keys = new List<KeyframeDto>(track.Keys.Count);
        foreach (Keyframe k in track.Keys)
            keys.Add(new KeyframeDto { Frame = k.Frame, Value = ValueToArray(k.Value, count), Out = k.Out, Curve = CurveToDto(k) });
        return keys;
    }

    /// <summary>[t, p, t, p ...] of the key's speed curve; null when it has none (a Hold key never has one).</summary>
    private static IReadOnlyList<double>? CurveToDto(Keyframe k)
    {
        if (k.Curve == null || k.Out != Interpolation.Linear)
            return null;

        var flat = new List<double>(k.Curve.Handles.Count * 2);
        foreach (CurveHandle h in k.Curve.Handles)
        {
            flat.Add(h.T);
            flat.Add(h.P);
        }
        return flat;
    }

    /// <summary>The curve of a key, normalised as always. null = constant speed. <paramref name="valid"/> = false when the data was malformed (odd count, not a number): the key then runs at constant speed.</summary>
    private static SpeedCurve? CurveFromDto(IReadOnlyList<double>? flat, out bool valid)
    {
        valid = true;
        if (flat == null || flat.Count == 0)
            return null;
        if (flat.Count % 2 != 0)
        {
            valid = false;
            return null;
        }

        var handles = new List<CurveHandle>(flat.Count / 2);
        for (int i = 0; i + 1 < flat.Count; i += 2)
        {
            if (!double.IsFinite(flat[i]) || !double.IsFinite(flat[i + 1]))
            {
                valid = false;
                return null;
            }
            handles.Add(new CurveHandle(flat[i], flat[i + 1]));
        }
        return SpeedCurve.Create(handles);
    }

    private static double[] ValueToArray(ParamValue value, int count)
    {
        var array = new double[count];
        for (int i = 0; i < count; i++)
            array[i] = value[i];
        return array;
    }

    private static bool TryReadValue(IReadOnlyList<double>? values, ParamDef def, out ParamValue value)
    {
        value = def.Default;
        if (values == null || values.Count == 0)
            return true;

        double x = 0, y = 0, z = 0, w = 0;
        for (int i = 0; i < values.Count && i < 4; i++)
        {
            if (!double.IsFinite(values[i]))
                return false;
            switch (i)
            {
                case 0: x = values[i]; break;
                case 1: y = values[i]; break;
                case 2: z = values[i]; break;
                default: w = values[i]; break;
            }
        }

        value = def.Clamp(new ParamValue(x, y, z, w)); // out-of-range numbers are clamped, not rejected
        return true;
    }

    /// <summary>Unknown effect id (or wrong clip type): dropped with a warning. Unknown param key: ignored. Out-of-range: clamped. Unsorted / duplicate keys: sorted / last wins.</summary>
    private static ClipEffects? EffectsFromDto(IReadOnlyList<EffectDto>? dtos, ClipType clipType, int clipId, List<LoadWarning> warnings)
    {
        if (dtos == null || dtos.Count == 0)
            return null;

        var instances = new List<EffectInstance>(dtos.Count);
        var seen = new HashSet<(string, int)>();
        foreach (EffectDto dto in dtos)
        {
            EffectDef? def = dto.Id == null ? null : EffectRegistry.Find(dto.Id);
            if (def == null || !def.AppliesToType(clipType))
            {
                warnings.Add(new(LoadWarningKind.InvalidEffect, $"Clip {clipId} has the effect '{dto.Id}', which this build does not have for that clip; the effect was dropped.", clipId));
                continue;
            }
            if (!seen.Add((dto.Id!, dto.Instance)))
                continue;

            var entries = new Dictionary<string, ParamEntry>(StringComparer.Ordinal);
            foreach (ParamDto p in dto.Params)
            {
                ParamDef? param = p.Key == null ? null : def.FindParam(p.Key);
                if (param == null)
                    continue;

                if (!TryReadValue(p.Value, param, out ParamValue staticValue))
                {
                    warnings.Add(new(LoadWarningKind.InvalidEffect, $"Clip {clipId}: '{def.Name} / {param.Label}' has an invalid number; the parameter was reset.", clipId));
                    continue;
                }

                KeyframeTrack? track = null;
                if (p.Keys is { Count: 0 } && param.Animatable && !p.KeysOff)
                {
                    track = new KeyframeTrack([]); // keyframing switched on, no key set yet
                }
                else if (p.Keys is { Count: > 0 } keyDtos && param.Animatable)
                {
                    var byFrame = new SortedDictionary<int, Keyframe>();
                    bool bad = false;
                    bool badCurve = false;
                    foreach (KeyframeDto k in keyDtos)
                    {
                        if (k.Frame < 0 || !TryReadValue(k.Value, param, out ParamValue keyValue))
                        {
                            bad = true;
                            continue;
                        }
                        Interpolation interp = param.IsInterpolable ? k.Out : Interpolation.Hold;
                        SpeedCurve? curve = null;
                        if (interp == Interpolation.Linear)
                        {
                            curve = CurveFromDto(k.Curve, out bool curveOk);
                            badCurve |= !curveOk;
                        }
                        byFrame[k.Frame] = new Keyframe(k.Frame, keyValue, interp, curve);
                    }
                    if (badCurve)
                        warnings.Add(new(LoadWarningKind.InvalidEffect, $"Clip {clipId}: '{def.Name} / {param.Label}' had an invalid speed curve; it now moves at constant speed.", clipId));
                    if (bad)
                        warnings.Add(new(LoadWarningKind.InvalidEffect, $"Clip {clipId}: '{def.Name} / {param.Label}' had invalid keyframes; they were dropped.", clipId));
                    if (byFrame.Count > 0)
                        track = new KeyframeTrack([.. byFrame.Values]);
                }

                entries[param.Key] = new ParamEntry(param.Key, staticValue, track, track == null || !p.KeysOff);
            }

            instances.Add(new EffectInstance(new EffectRef(def.Id, dto.Instance), dto.Enabled, [.. entries.Values]));
        }

        return ClipEffects.Create(instances);
    }

    private static void BuildTransitions(
        TrackDto trackDto,
        Track track,
        Dictionary<int, Asset> assets,
        Dictionary<int, Clip> clipsById,
        List<LoadWarning> warnings
    )
    {
        var seen = new HashSet<int>();

        foreach (TransitionDto t in trackDto.Transitions)
        {
            if (!assets.TryGetValue(t.AssetId, out Asset? asset))
            {
                warnings.Add(new(LoadWarningKind.DanglingAssetRef, $"Transition {t.Id} uses asset {t.AssetId}, which is not in the project; it was dropped.", t.Id));
                continue;
            }

            Clip? left = null;
            Clip? right = null;
            bool ok =
                (t.ClipLeftId is not int l || (clipsById.TryGetValue(l, out left) && ReferenceEquals(left.Track, track)))
                && (t.ClipRightId is not int r || (clipsById.TryGetValue(r, out right) && ReferenceEquals(right.Track, track)));

            ok &= t.Type switch
            {
                TransitionType.Between => left != null && right != null,
                TransitionType.Head => right != null,
                TransitionType.Tail => left != null,
                _ => false,
            };

            ok &=
                t.LeftDuration >= 0
                && t.RightDuration >= 0
                && t.LeftDuration + t.RightDuration <= CoreLimits.MaxTransitionLength;

            if (!ok)
            {
                warnings.Add(new(LoadWarningKind.DanglingClipRef, $"Transition {t.Id} lost its clips and was dropped.", t.Id));
                continue;
            }

            if (!seen.Add(t.Id))
            {
                warnings.Add(new(LoadWarningKind.DuplicateId, $"Transition id {t.Id} appears twice; the second one was dropped.", t.Id));
                continue;
            }

            track.Transitions.Add(new Transition
            {
                Id = t.Id,
                Asset = asset,
                Type = t.Type,
                ClipLeft = left,
                ClipRight = right,
                LeftDuration = t.LeftDuration,
                RightDuration = t.RightDuration,
            });
        }
    }
}
