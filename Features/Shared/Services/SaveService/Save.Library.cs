namespace SparkyEdit.Features;

using Newtonsoft.Json;
using SparkyEdit.AssetPanel;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using AssetCore = SparkyEdit.AssetPanel.Core;

/// <summary>Where new ids come from when assets / timelines are copied (the library has counters of its own, a project uses the live generators).</summary>
internal sealed class LibraryIds
{
    public required Func<int> Asset { get; init; }
    public required Func<int> Timeline { get; init; }
    public required Func<int> Clip { get; init; }
    public required Func<int> Transition { get; init; }
    public required Func<int> Marker { get; init; }
}

/// <summary>What <see cref="SparkyMapper.InstantiateFromLibrary"/> put into the open project.</summary>
internal sealed class LibraryImport
{
    /// <summary>Assets that are new in the project (already added to the pool), in the order they were asked for.</summary>
    public List<Asset> Added { get; } = [];

    /// <summary>Assets the project already had for the same file (nothing was added for them).</summary>
    public List<Asset> AlreadyThere { get; } = [];

    /// <summary>For every library asset that was asked for: the project asset that stands for it now (a new one, or the one the project already had). Library ids are the keys.</summary>
    public Dictionary<int, Asset> ByLibraryId { get; } = [];

    /// <summary>Library assets whose media is offline: not added.</summary>
    public List<string> Offline { get; } = [];

    /// <summary>Added assets whose cache files (proxy, thumbnails, waveform) are gone: the caller makes them again.</summary>
    public List<Asset> CacheMissing { get; } = [];
}

/// <summary>
/// The library part of the mapper. The library is a .sparky file of its own (%AppData%/SparkyEdit/Library/library.sparky) that holds assets, the timelines of the
/// sequences among them, and folders: exactly the pieces of a project file, so reading, writing and rebuilding all go through the code a project uses.
/// Ids inside the library file belong to the library only: they are made new when an asset goes into the library and made new again when it goes into a project.
/// </summary>
internal static partial class SparkyMapper
{
    // =========================================================================
    // CAPTURE  (live assets -> a small file)
    // =========================================================================

    /// <summary>True for the assets that are views of other data (tracks, roto effects, captions): they are never saved to the library.</summary>
    internal static bool CanSaveToLibrary(Asset asset) => asset is not (TrackItemAsset or RotoItemAsset or CaptionItemAsset or DepthItemAsset);

    /// <summary>
    /// Must run on the UI thread. Copies <paramref name="top"/> and everything they need (the audio of a video, the clips, transitions and nested sequences of a sequence)
    /// into a file of their own. The assets that were asked for have InPool = true, the ones they only need have InPool = false. Ids are the live ones.
    /// </summary>
    internal static SparkyFile CaptureForLibrary(IReadOnlyList<Asset> top)
    {
        var assets = new SortedDictionary<int, Asset>();
        var timelines = new Dictionary<int, Timeline>();
        var topIds = new HashSet<int>();

        void Collect(Asset? asset)
        {
            if (asset == null || !CanSaveToLibrary(asset) || !assets.TryAdd(asset.Id, asset))
                return;

            if (asset is VideoAsset video)
            {
                foreach (AudioAsset audio in video.AudioProjectItems)
                    Collect(audio);
            }

            if (asset is SequenceAsset sequence && sequence is not ProjectAsset { LinkedFile: not null })
            {
                timelines[sequence.Timeline.Id] = sequence.Timeline;
                foreach (Clip clip in sequence.Timeline.Clips)
                {
                    Collect(clip.Asset);
                    Collect(clip.SharedTransform);
                }
                foreach (Transition transition in sequence.Timeline.Transitions)
                {
                    Collect(transition.Asset);
                    if (SparkyEdit.TransitionsPanel.TransitionSfx.TryParseAssetId(transition.Settings?.Sound, out int soundAssetId))
                        Collect(AssetCore.Instance.FindById(soundAssetId));
                }
            }
        }

        foreach (Asset asset in top)
        {
            if (!CanSaveToLibrary(asset))
                continue;
            Collect(asset);
            if (assets.ContainsKey(asset.Id))
                topIds.Add(asset.Id);
        }

        string? ownDir = ProjectContext.Instance.Path is { } projectPath ? Path.GetDirectoryName(Path.GetFullPath(projectPath)) : null;

        var dtos = new List<AssetDto>();
        foreach (Asset asset in assets.Values)
        {
            AssetDto dto = ToDto(asset, topIds.Contains(asset.Id), null);
            // A linked project is found again by its path, which has to mean the same thing in every project
            if (!string.IsNullOrEmpty(dto.LinkedFile) && !Path.IsPathRooted(dto.LinkedFile) && ownDir != null)
                dto = dto with { LinkedFile = Path.GetFullPath(Path.Combine(ownDir, dto.LinkedFile)) };
            dtos.Add(dto);
        }

        var timelineDtos = new List<TimelineDto>();
        foreach (Timeline timeline in timelines.Values)
            timelineDtos.Add(ToDto(timeline, null));

        return new SparkyFile
        {
            WrittenBy = "Library",
            SavedAtUtc = DateTime.UtcNow.ToString("O"),
            Project = new ProjectDto { Name = "Library" },
            Assets = dtos,
            Timelines = timelineDtos,
        };
    }

    // =========================================================================
    // DUPLICATES  (what makes two assets "the same thing")
    // =========================================================================

    private static string Sha(string text) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>
    /// A text that is the same for two assets that are the same thing, whatever their ids: a media file is its path, a text is its look and wording, a built-in object its shape,
    /// a sequence its name and what is on its timeline. The library keeps one asset per key.
    /// </summary>
    internal static string LibraryKey(AssetDto dto, IReadOnlyDictionary<int, AssetDto> assets, IReadOnlyDictionary<int, TimelineDto> timelines, HashSet<int>? visiting = null)
    {
        string path = (dto.Source?.AbsolutePath ?? string.Empty).Replace('\\', '/').ToLowerInvariant();

        switch (dto.Kind)
        {
            case AssetType.Video:
            case AssetType.Audio:
            case AssetType.Image:
                if (!string.IsNullOrEmpty(dto.ParticleJson))
                    return "particles|" + Sha(dto.ParticleJson);
                return dto.Kind + "|" + path;

            case AssetType.ThreeD:
                return dto.Model != null
                    ? "model|" + path + "|" + (dto.Model.Entry ?? string.Empty)
                    : "primitive|" + (dto.Shape ?? PrimitiveShape.Cube);

            case AssetType.Text:
                return "text|" + Sha(JsonConvert.SerializeObject(dto.Text) + "|" + dto.Name);

            case AssetType.AdjustmentLayer:
                return "adjustment|" + dto.Name;

            case AssetType.Template:
                return "template|" + dto.Name;

            case AssetType.SharedTransform:
                return "shared|" + Sha(JsonConvert.SerializeObject(dto.SharedEffects) + "|" + dto.Name);

            case AssetType.Transition:
                return "transition|" + dto.TransitionId + "|" + dto.TextPresetId + "|" + dto.Style;

            case AssetType.Sequence:
            case AssetType.Project:
            case AssetType.EditedClip:
                {
                    if (!string.IsNullOrEmpty(dto.LinkedFile))
                        return "linked|" + dto.LinkedFile.Replace('\\', '/').ToLowerInvariant();

                    visiting ??= [];
                    if (!visiting.Add(dto.Id))
                        return "cycle|" + dto.Name;

                    var sb = new StringBuilder();
                    sb.Append(dto.Kind).Append('|').Append(dto.Name).Append('|');
                    if (dto.TimelineId is int timelineId && timelines.TryGetValue(timelineId, out TimelineDto? timeline))
                    {
                        sb.Append(timeline.FrameRate).Append('|').Append(timeline.Width).Append('x').Append(timeline.Height).Append('|');
                        foreach (TrackDto track in timeline.Tracks.OrderBy(t => t.Index))
                        {
                            foreach (ClipDto clip in track.Clips)
                            {
                                string what = clip.AssetId is int assetId && assets.TryGetValue(assetId, out AssetDto? used)
                                    ? LibraryKey(used, assets, timelines, visiting)
                                    : "-";
                                sb.Append(track.Index).Append(':').Append(clip.Type).Append(':').Append(clip.Start).Append(':').Append(clip.Duration).Append(':')
                                    .Append(clip.SourceIn).Append(':').Append(clip.Speed.ToString("R", CultureInfo.InvariantCulture)).Append(':')
                                    .Append(clip.Effects?.Count ?? 0).Append(':').Append(what).Append(';');
                            }
                        }
                    }
                    visiting.Remove(dto.Id);
                    return "timeline|" + Sha(sb.ToString());
                }

            default:
                return dto.Kind + "|" + dto.Name + "|" + path;
        }
    }

    // =========================================================================
    // CLOSURE + REMAP
    // =========================================================================

    /// <summary>The ids of <paramref name="roots"/> and of every asset they need: embedded audio, the assets on the clips and transitions of a sequence (and of the sequences inside it), transition sounds.</summary>
    internal static HashSet<int> LibraryClosure(IEnumerable<int> roots, IReadOnlyDictionary<int, AssetDto> assets, IReadOnlyDictionary<int, TimelineDto> timelines)
    {
        var result = new HashSet<int>();

        void Add(int id)
        {
            if (!assets.TryGetValue(id, out AssetDto? dto) || !result.Add(id))
                return;

            foreach (int audio in dto.EmbeddedAudioAssetIds)
                Add(audio);

            if (dto.TimelineId is int timelineId && timelines.TryGetValue(timelineId, out TimelineDto? timeline))
            {
                foreach (TrackDto track in timeline.Tracks)
                {
                    foreach (ClipDto clip in track.Clips)
                    {
                        if (clip.AssetId is int assetId)
                            Add(assetId);
                        if (clip.SharedTransformId is int sharedId)
                            Add(sharedId);
                    }
                    foreach (TransitionDto transition in track.Transitions)
                    {
                        Add(transition.AssetId);
                        if (SparkyEdit.TransitionsPanel.TransitionSfx.TryParseAssetId(transition.Sound, out int soundAssetId))
                            Add(soundAssetId);
                    }
                }
            }
        }

        foreach (int id in roots)
            Add(id);
        return result;
    }

    /// <summary>
    /// Copies assets and the timelines they play under new ids. <paramref name="reused"/> maps assets that already exist at the destination (not copied, only pointed at);
    /// <paramref name="aliases"/> maps an asset to another one of this batch that is the same thing (also not copied). Returns what has to be added.
    /// </summary>
    internal static (List<AssetDto> Assets, List<TimelineDto> Timelines) RemapIds(
        IReadOnlyList<AssetDto> assets,
        IReadOnlyList<TimelineDto> timelines,
        IReadOnlyDictionary<int, int> reused,
        IReadOnlyDictionary<int, int> aliases,
        LibraryIds ids,
        out Dictionary<int, int> assetMap)
    {
        assetMap = new Dictionary<int, int>(reused);
        var copied = new List<AssetDto>();

        foreach (AssetDto dto in assets)
        {
            if (assetMap.ContainsKey(dto.Id) || aliases.ContainsKey(dto.Id))
                continue;
            assetMap[dto.Id] = ids.Asset();
            copied.Add(dto);
        }
        foreach ((int dup, int first) in aliases)
        {
            if (assetMap.TryGetValue(first, out int target))
                assetMap[dup] = target;
        }

        Dictionary<int, int> map = assetMap; // (a local: an out parameter cannot be used inside a lambda)

        var timelineIds = new Dictionary<int, int>();
        foreach (AssetDto dto in copied)
        {
            if (dto.TimelineId is int t && !timelineIds.ContainsKey(t) && timelines.Any(x => x.Id == t))
                timelineIds[t] = ids.Timeline();
        }

        var newAssets = new List<AssetDto>();
        foreach (AssetDto dto in copied)
        {
            newAssets.Add(dto with
            {
                Id = map[dto.Id],
                TimelineId = dto.TimelineId is int t && timelineIds.TryGetValue(t, out int nt) ? nt : dto.TimelineId,
                EmbeddedAudioAssetIds = [.. dto.EmbeddedAudioAssetIds.Select(i => map.TryGetValue(i, out int n) ? n : i)],
            });
        }

        string? RemapSound(string? sound) =>
            SparkyEdit.TransitionsPanel.TransitionSfx.TryParseAssetId(sound, out int soundId) && map.TryGetValue(soundId, out int soundNew)
                ? SparkyEdit.TransitionsPanel.TransitionSfx.AssetSound(soundNew)
                : sound;

        var newTimelines = new List<TimelineDto>();
        foreach (TimelineDto timeline in timelines)
        {
            if (!timelineIds.TryGetValue(timeline.Id, out int newTimelineId))
                continue;

            var clipIds = new Dictionary<int, int>();
            int ClipId(int old)
            {
                if (!clipIds.TryGetValue(old, out int made))
                    clipIds[old] = made = ids.Clip();
                return made;
            }

            var tracks = new List<TrackDto>();
            foreach (TrackDto track in timeline.Tracks)
            {
                var clips = new List<ClipDto>();
                foreach (ClipDto clip in track.Clips)
                {
                    clips.Add(clip with
                    {
                        Id = ClipId(clip.Id),
                        AssetId = clip.AssetId is int a && map.TryGetValue(a, out int na) ? na : clip.AssetId,
                        SharedTransformId = clip.SharedTransformId is int sh && map.TryGetValue(sh, out int nsh) ? nsh : clip.SharedTransformId,
                        LinkId = clip.LinkId is int link ? ClipId(link) : null,
                        GroupId = clip.GroupId is int group ? ClipId(group) : null,
                    });
                }

                var transitions = new List<TransitionDto>();
                foreach (TransitionDto transition in track.Transitions)
                {
                    transitions.Add(transition with
                    {
                        Id = ids.Transition(),
                        AssetId = map.TryGetValue(transition.AssetId, out int ta) ? ta : transition.AssetId,
                        ClipLeftId = transition.ClipLeftId is int left ? ClipId(left) : null,
                        ClipRightId = transition.ClipRightId is int right ? ClipId(right) : null,
                        Sound = RemapSound(transition.Sound),
                    });
                }

                tracks.Add(track with { Clips = clips, Transitions = transitions });
            }

            newTimelines.Add(timeline with
            {
                Id = newTimelineId,
                Tracks = tracks,
                Markers = [.. timeline.Markers.Select(m => m with { Id = ids.Marker() })],
            });
        }

        return (newAssets, newTimelines);
    }

    // =========================================================================
    // INSTANTIATE  (library -> the open project)
    // =========================================================================

    private static bool IsMedia(AssetDto dto) =>
        string.IsNullOrEmpty(dto.ParticleJson)
        && (dto.Kind is AssetType.Video or AssetType.Audio or AssetType.Image || (dto.Kind == AssetType.ThreeD && dto.Model != null))
        && !string.IsNullOrEmpty(dto.Source?.AbsolutePath);

    private static bool SameKind(AssetDto dto, Asset asset) => dto.Kind switch
    {
        AssetType.Video => asset is VideoAsset,
        AssetType.Audio => asset is AudioAsset,
        AssetType.Image => asset is ImageAsset,
        AssetType.ThreeD => asset is ModelAsset,
        _ => false,
    };

    /// <summary>
    /// Must run on the UI thread. Puts the library assets <paramref name="topIds"/> (ids of the library file) into the open project as new assets with new ids: they are added to the
    /// asset pool and the timelines of sequences are registered. A media file the project already has is not added twice (the existing asset is reported instead).
    /// </summary>
    internal static LibraryImport InstantiateFromLibrary(SparkyFile library, IReadOnlyList<int> topIds)
    {
        var result = new LibraryImport();
        Dictionary<int, AssetDto> byId = library.Assets.GroupBy(a => a.Id).ToDictionary(g => g.Key, g => g.First());
        Dictionary<int, TimelineDto> timelineById = library.Timelines.GroupBy(t => t.Id).ToDictionary(g => g.Key, g => g.First());

        // Media the project already has is used as it is
        var wanted = new List<int>();
        foreach (int id in topIds)
        {
            if (!byId.TryGetValue(id, out AssetDto? dto))
                continue;

            if (IsMedia(dto) && AssetCore.Instance.FindBySourcePath(Path.GetFullPath(dto.Source!.AbsolutePath)) is { } existing && SameKind(dto, existing))
            {
                result.AlreadyThere.Add(existing);
                result.ByLibraryId[id] = existing;
                continue;
            }
            wanted.Add(id);
        }
        if (wanted.Count == 0)
            return result;

        HashSet<int> closure = LibraryClosure(wanted, byId, timelineById);
        var wantedSet = new HashSet<int>(wanted);
        List<AssetDto> slice = [.. library.Assets.Where(a => closure.Contains(a.Id)).Select(a => a with { InPool = wantedSet.Contains(a.Id) })];
        HashSet<int> usedTimelines = [.. slice.Where(a => a.TimelineId != null).Select(a => a.TimelineId!.Value)];
        List<TimelineDto> sliceTimelines = [.. library.Timelines.Where(t => usedTimelines.Contains(t.Id))];

        var ids = new LibraryIds
        {
            Asset = Asset.GenerateNextId,
            Timeline = Timeline.GenerateNextId,
            Clip = Clip.GenerateNextId,
            Transition = Transition.GenerateNextId,
            Marker = Marker.GenerateNextId,
        };
        (List<AssetDto> newAssets, List<TimelineDto> newTimelines) = RemapIds(slice, sliceTimelines, new Dictionary<int, int>(), new Dictionary<int, int>(), ids, out Dictionary<int, int> assetMap);

        var file = new SparkyFile
        {
            Project = new ProjectDto { Name = "Library" },
            Assets = newAssets,
            Timelines = newTimelines,
        };

        LoadedProject loaded = Build(file, null, []);

        // Sequences (and the ones inside them) play timelines that must be known to the editor, like the ones of an opened project
        HashSet<int> madeTimelineIds = [.. newTimelines.Select(t => t.Id)];
        foreach (Timeline timeline in loaded.Timelines.Where(t => madeTimelineIds.Contains(t.Id)))
            TimelineEditor.Timeline.Add(timeline);

        // In the order they were asked for
        var poolById = loaded.PoolAssets.ToDictionary(a => a.Id);
        foreach (int id in wanted)
        {
            if (!assetMap.TryGetValue(id, out int newId) || !poolById.TryGetValue(newId, out Asset? asset))
                continue;

            if (loaded.FailedAssets.ContainsKey(asset.Id))
            {
                result.Offline.Add(asset.Name);
                continue;
            }

            AssetCore.Instance.Add(asset);
            result.Added.Add(asset);
            result.ByLibraryId[id] = asset;
        }

        HashSet<int> addedIds = [.. result.Added.Select(a => a.Id)];
        result.CacheMissing.AddRange(loaded.CacheMissingAssets.Where(a => addedIds.Contains(a.Id)));
        return result;
    }
}
