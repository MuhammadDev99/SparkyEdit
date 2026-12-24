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
internal static partial class SparkyMapper
{
    // =========================================================================
    // SNAPSHOT  (live model -> DTOs)
    // =========================================================================

    /// <summary>Must run on the UI thread. Only copies values, so the result is safe to serialize on another thread.</summary>
    public static SparkyFile Snapshot(string projectName, string writtenBy, string targetPath)
    {
        string? baseDir = Path.GetDirectoryName(Path.GetFullPath(targetPath));
        // The timeline of a linked project lives in its own file: it is not written here (only the path is, see ProjectAsset.LinkedFile)
        HashSet<Timeline> linkedTimelines = [.. AssetCore.Instance.GetProjectItems().Sequences.OfType<ProjectAsset>().Where(p => p.LinkedFile != null).Select(p => p.Timeline), .. ClipOperations.RetiredLinkedTimelines];
        IReadOnlyList<Timeline> timelines = [.. TimelineEditor.Timeline.GetAll().Where(t => !linkedTimelines.Contains(t))];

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
        foreach (Asset a in items.Videos.Cast<Asset>().Concat(items.Audios).Concat(items.Images).Concat(items.Sequences).Concat(items.Primitives).Concat(items.Texts).Concat(items.Adjustments).Concat(items.Templates).Concat(items.Models).Concat(items.SharedTransforms).Concat(items.Materials))
        {
            // A particle emitter belongs to the clips that play it, never to the pool: the ones no clip uses any more are left out of the file (they were never shown), the used ones are collected through their clips below.
            if (a is ImageAsset { ParticleJson: not null })
                continue;

            pool.Add(a.Id);
            Collect(a);
        }

        foreach (Timeline timeline in timelines)
        {
            foreach (Clip clip in timeline.Clips)
            {
                Collect(clip.Asset);
                Collect(clip.SharedTransform);   // normally in the pool already; a clip of a sequence keeps its group even when the pool no longer lists it
                int matId = (int)Math.Round(ClipEffects.Get(clip.Effects, EffectRegistry.Material.Ref, "materialAsset", 0).X);
                if (matId > 0)
                    Collect(AssetCore.Instance.FindById(matId));
            }
            foreach (Transition transition in timeline.Transitions)
            {
                Collect(transition.Asset);
                if (SparkyEdit.TransitionsPanel.TransitionSfx.TryParseAssetId(transition.Settings?.Sound, out int soundAssetId))
                    Collect(AssetCore.Instance.FindById(soundAssetId));
            }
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
            TrackAssets = [.. SparkyEdit.Tracking.TrackLibrary.Items.Select(t => ToDto(t))],
            RotoAssets = [.. SparkyEdit.RotoPanel.RotoLibrary.Items.Select(r => ToDto(r))],
            AssetFolders = [.. SparkyEdit.AssetPanel.AssetFolders.Snapshot(id => assets.ContainsKey(id)).Select(f => new AssetFolderDto { Path = f.Path, Assets = f.Assets })],
            CustomEffects = SparkyEdit.EffectsPanel.EffectLibrary.CustomEmbeddedJson(),
            CustomTransitions = SparkyEdit.TransitionsPanel.TransitionLibrary.CustomEmbeddedJson(),
        };
    }

    // =========================================================================
    // LINKED PROJECTS  (edits made in the tab of a linked project go back into its own file)
    // =========================================================================

    private static void CollectAsset(SortedDictionary<int, Asset> assets, Asset? asset)
    {
        if (asset == null || !assets.TryAdd(asset.Id, asset))
            return;
        if (asset is VideoAsset v)
        {
            foreach (AudioAsset audio in v.AudioProjectItems)
                CollectAsset(assets, audio);
        }
    }

    /// <summary>
    /// Must run on the UI thread. One entry for every linked project whose timeline was edited since the last save: its timeline and the assets its clips use,
    /// copied as DTOs (paths relative to the linked file). <see cref="WriteLinked"/> merges them into that file.
    /// </summary>
    internal static List<LinkedWrite> SnapshotLinkedWrites(string targetPath)
    {
        var result = new List<LinkedWrite>();
        HashSet<Timeline> registered = [.. TimelineEditor.Timeline.GetAll()];
        string? ownDir = Path.GetDirectoryName(Path.GetFullPath(ProjectContext.Instance.Path ?? targetPath));

        foreach (ProjectAsset project in AssetCore.Instance.GetProjectItems().Sequences.OfType<ProjectAsset>())
        {
            Timeline timeline = project.Timeline;
            if (string.IsNullOrEmpty(project.LinkedFile)
                || !registered.Contains(timeline)
                || ClipOperations.RetiredLinkedTimelines.Contains(timeline)
                || !TimelineEditor.History.IsDirty(timeline))
                continue;

            string full = Path.IsPathRooted(project.LinkedFile) || ownDir == null ? project.LinkedFile : Path.GetFullPath(Path.Combine(ownDir, project.LinkedFile));
            string? otherDir = Path.GetDirectoryName(Path.GetFullPath(full));

            var assets = new SortedDictionary<int, Asset>();
            foreach (Clip clip in timeline.Clips)
            {
                CollectAsset(assets, clip.Asset);
                CollectAsset(assets, clip.SharedTransform);
            }
            foreach (Transition transition in timeline.Transitions)
            {
                CollectAsset(assets, transition.Asset);
                if (SparkyEdit.TransitionsPanel.TransitionSfx.TryParseAssetId(transition.Settings?.Sound, out int soundAssetId))
                    CollectAsset(assets, AssetCore.Instance.FindById(soundAssetId));
            }

            result.Add(new LinkedWrite(project, full, ToDto(timeline, null), [.. assets.Values.Select(a => ToDto(a, false, otherDir))]));
        }

        return result;
    }

    /// <summary>
    /// Writes an edited linked project back: the other file is read again, its timeline and the assets that timeline uses are replaced, everything else in it is kept.
    /// Any thread. Throws <see cref="IOException"/> (with a message for the user) when that cannot be done safely.
    /// </summary>
    internal static void WriteLinked(LinkedWrite write)
    {
        if (!File.Exists(write.FullPath))
            throw new IOException($"the file {write.FullPath} was not found.");

        long stamp = File.GetLastWriteTimeUtc(write.FullPath).Ticks;
        if (write.Project.LinkedStamp != 0 && stamp != write.Project.LinkedStamp)
            throw new IOException("its file was changed outside SparkyEdit after it was loaded. Nothing was written; use Reload Linked Project (this drops the edits) or copy your clips out first.");

        SparkyFile other = SparkyIo.Read(write.FullPath);

        var assets = other.Assets.ToList();
        foreach (AssetDto dto in write.Assets)
        {
            bool ownTimeline = dto.Kind is AssetType.Sequence or AssetType.Project or AssetType.EditedClip && string.IsNullOrEmpty(dto.LinkedFile);
            int at = assets.FindIndex(a => a.Id == dto.Id);
            if (at < 0)
            {
                if (ownTimeline)
                    throw new IOException($"'{dto.Name}' is a sequence made inside this project; a linked project cannot get new sequences from here.");
                assets.Add(dto);
                continue;
            }

            AssetDto old = assets[at];
            if (old.Kind != dto.Kind || !string.Equals(old.Name, dto.Name, StringComparison.Ordinal))
                throw new IOException($"asset #{dto.Id} ('{dto.Name}') clashes with a different asset of that file. Nothing was written.");
            if (ownTimeline)
                continue; // the timeline of a sequence inside it stays as it is in that file
            assets[at] = dto with { InPool = old.InPool };
        }

        var timelines = other.Timelines.ToList();
        int index = timelines.FindIndex(t => t.Id == write.Timeline.Id);
        if (index < 0 && other.Project.ActiveTimelineId is int activeId)
            index = timelines.FindIndex(t => t.Id == activeId);
        if (index < 0)
            index = 0;

        if (timelines.Count == 0)
            timelines.Add(write.Timeline);
        else
            timelines[index] = write.Timeline with { Id = timelines[index].Id, Name = timelines[index].Name, View = timelines[index].View };

        SparkyIo.Write(write.FullPath, other with { Assets = assets, Timelines = timelines, SavedAtUtc = DateTime.UtcNow.ToString("O") });
        write.Project.LinkedStamp = File.GetLastWriteTimeUtc(write.FullPath).Ticks;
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
                IgnoreInVocalIsolator = a.IgnoreInVocalIsolator,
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
                ParticleJson = i.ParticleJson,
            },
            CustomAsset cu => new AssetDto
            {
                Id = cu.Id,
                Kind = AssetType.Custom,
                Name = cu.Name,
                InPool = inPool,
                Source = source,
            },
            ProjectAsset pj => new AssetDto   // (before SequenceAsset: a project is one)
            {
                Id = pj.Id,
                Kind = AssetType.Project,
                Name = pj.Name,
                InPool = inPool,
                TimelineId = pj.LinkedFile == null ? pj.Timeline.Id : null,
                LinkedFile = pj.LinkedFile,
            },
            EditedClipAsset ec => new AssetDto   // (before SequenceAsset: an edited clip is one; its snapshot is saved as a timeline like a sequence's)
            {
                Id = ec.Id,
                Kind = AssetType.EditedClip,
                Name = ec.Name,
                InPool = inPool,
                TimelineId = ec.Timeline.Id,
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
            TextAsset tx => new AssetDto
            {
                Id = tx.Id,
                Kind = AssetType.Text,
                Name = tx.Name,
                InPool = inPool,
                Text = new TextDto
                {
                    Text = tx.Text,
                    FontFamily = tx.FontFamily,
                    FontSize = tx.FontSize,
                    Bold = tx.Bold,
                    Italic = tx.Italic,
                    Align = (int)tx.Align,
                    LineSpacing = tx.LineSpacing,
                    Color = tx.Color,
                    OutlineWidth = tx.OutlineWidth,
                    OutlineColor = tx.OutlineColor,
                    Shadow = tx.Shadow,
                    Spans = [.. tx.Spans.Select(s => new TextSpanDto
                    {
                        Start = s.Start,
                        End = s.End,
                        Size = s.Style.Size,
                        Bold = s.Style.Bold,
                        Italic = s.Style.Italic,
                        FontFamily = s.Style.FontFamily,
                        Color = s.Style.Color,
                        OutlineWidth = s.Style.OutlineWidth,
                        OutlineColor = s.Style.OutlineColor,
                    })],
                    WordTimes = [.. tx.WordTimes.Select(w => new WordTimeDto { Start = w.StartSec, End = w.EndSec })],
                },
            },
            TransitionAsset tr => new AssetDto
            {
                Id = tr.Id,
                Kind = AssetType.Transition,
                Name = tr.Name,
                InPool = inPool,
                Style = tr.Kind,
                TransitionId = tr.DefinitionId,
                TextPresetId = tr.TextPresetId,
                TransitionDefinition = (SparkyEdit.TransitionsPanel.TransitionLibrary.ShaderFor(tr) ?? SparkyEdit.TransitionsPanel.TransitionLibrary.AudioFor(tr))?.ToEmbeddedJson(),
            },
            TemplateAsset tpl => new AssetDto
            {
                Id = tpl.Id,
                Kind = AssetType.Template,
                Name = tpl.Name,
                InPool = inPool,
            },
            SharedTransformAsset st => new AssetDto
            {
                Id = st.Id,
                Kind = AssetType.SharedTransform,
                Name = st.Name,
                InPool = inPool,
                SharedEffects = EffectsToDto(st.Effects),
                SharedPivot = st.PivotMode == global::SparkyEdit.AssetPanel.SharedPivotMode.Individual ? 1 : null,
            },
            MaterialAsset mat => new AssetDto
            {
                Id = mat.Id,
                Kind = AssetType.Material,
                Name = mat.Name,
                InPool = inPool,
                Material = new MaterialDto
                {
                    BaseColor = mat.BaseColor,
                    Metallic = mat.Metallic,
                    Roughness = mat.Roughness,
                    Opacity = mat.Opacity,
                    NormalStrength = mat.NormalStrength,
                    AoStrength = mat.AoStrength,
                    EmissiveColor = mat.EmissiveColor,
                    EmissiveStrength = mat.EmissiveStrength,
                    UvTiling = mat.UvTiling,
                    AlbedoMapPath = mat.AlbedoMapPath,
                    MetallicMapPath = mat.MetallicMapPath,
                    RoughnessMapPath = mat.RoughnessMapPath,
                    OpacityMapPath = mat.OpacityMapPath,
                    NormalMapPath = mat.NormalMapPath,
                    AoMapPath = mat.AoMapPath,
                    EmissiveMapPath = mat.EmissiveMapPath,
                },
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
            AudioGainDb = track.AudioGainDb,
            AudioPan = track.AudioPan,
            IsMuted = track.IsMuted,
            IsSolo = track.IsSolo,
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
                    IsViewLocked = c.IsViewLocked,
                    FxEnabled = c.FxEnabled,
                    Color = c.Color,
                    LinkId = c.LinkId,
                    GroupId = c.GroupId,
                    SharedTransformId = c.SharedTransform?.Id,
                    TemplateClipId = c.TemplateClipId,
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
                    Params = TransitionParamsToDto(t),
                    Curve = t.Settings?.Curve is { IsLinear: false } curve ? CurveToDto(curve) : null,
                    Sound = t.Settings?.Sound,
                    SoundVolume = t.Settings is { } ts && ts.SoundVolume != TransitionSettings.DefaultSoundVolume ? ts.SoundVolume : null,
                    SoundStretch = t.Settings is { SoundStretch: true } ? true : null,
                    BakedScene = t.BakedSceneJson,
                }),
            ],
        };

    /// <summary>The parameters of a transition that differ from its look's defaults, by the name the .sptrans file gives them. Null when none do.</summary>
    private static Dictionary<string, double>? TransitionParamsToDto(Transition t)
    {
        if (t.Settings == null)
            return null;

        SparkyEdit.TransitionsPanel.TransitionDefinition? def = SparkyEdit.TransitionControlsPanel.TransitionSettingsMath.DefinitionOf(t);
        TransitionSettings defaults = SparkyEdit.TransitionControlsPanel.TransitionSettingsMath.Effective(def, null);
        Dictionary<string, double>? result = null;
        for (int i = 0; i < TransitionSettings.MaxPairParams; i++)
        {
            if (t.Settings[i] == defaults[i])
                continue;
            string name = def != null && i < def.Params.Count ? def.Params[i].Name : "#" + i;
            (result ??= new Dictionary<string, double>())[name] = t.Settings[i];
        }
        return result;
    }

    /// <summary>The settings a saved transition stands for: the saved values by name on top of the look's defaults (clamped to its ranges), plus the speed curve. Null = defaults.</summary>
    private static TransitionSettings? TransitionSettingsFromDto(TransitionDto t, Asset asset)
    {
        SparkyEdit.TransitionsPanel.TransitionDefinition? def = asset is SparkyEdit.AssetPanel.TransitionAsset ta ? SparkyEdit.TransitionsPanel.TransitionLibrary.Resolve(ta) : null;
        TransitionSettings settings = SparkyEdit.TransitionControlsPanel.TransitionSettingsMath.Effective(def, null);

        if (t.Params != null)
        {
            foreach ((string name, double value) in t.Params)
            {
                int index = -1;
                if (def != null)
                {
                    for (int i = 0; i < def.Params.Count; i++)
                    {
                        if (string.Equals(def.Params[i].Name, name, StringComparison.Ordinal))
                        {
                            index = i;
                            break;
                        }
                    }
                }
                else if (name.Length >= 2 && name[0] == '#' && int.TryParse(name.AsSpan(1), out int parsed) && parsed >= 0 && parsed < TransitionSettings.MaxPairParams)
                {
                    index = parsed;
                }

                if (index < 0)
                    continue; // a parameter this version of the look no longer has
                float v = def != null && index < def.Params.Count ? SparkyEdit.TransitionControlsPanel.TransitionSettingsMath.Clamp(def.Params[index], value) : (float)value;
                settings = settings.WithParam(index, double.IsFinite(v) ? v : 0f);
            }
        }

        SpeedCurve? curve = CurveFromDto(t.Curve, out _); // malformed data = constant speed, like a key
        return SparkyEdit.TransitionControlsPanel.TransitionSettingsMath.Normalize(def, settings with { Curve = curve, Sound = t.Sound == "none" ? null : t.Sound, SoundVolume = t.SoundVolume is { } sv ? SparkyEdit.TransitionControlsPanel.TransitionSettingsMath.ClampVolume(sv) : TransitionSettings.DefaultSoundVolume, SoundStretch = t.SoundStretch == true });
    }

    // =========================================================================
    // BUILD  (DTOs -> detached live model)
    // =========================================================================

    /// <summary>
    /// Builds the whole project in memory. Safe on a background thread. Nothing is registered anywhere: the caller swaps
    /// the result in (or throws it away). Repairable problems go to <paramref name="warnings"/>.
    /// </summary>
    [ThreadStatic] private static int s_linkDepth;

    /// <summary>How many linked projects may be read through each other (a linked file that itself links another ...). Deeper ones are left empty.</summary>
    private const int MaxLinkDepth = 4;

    /// <summary>
    /// Reads the timeline a linked project plays from its own file (its active timeline). Null, with a warning, when the file is missing, damaged, is this very file or is nested too deep:
    /// the project is then empty (the path is kept, so it works again when the file is back).
    /// </summary>
    internal static Timeline? LoadLinkedTimeline(ProjectAsset project, string path, string? baseDir, string? ownPath, List<LoadWarning> warnings, int assetId)
    {
        project.LinkedFile = path;
        string full = Path.IsPathRooted(path) || baseDir == null ? path : Path.GetFullPath(Path.Combine(baseDir, path));

        if (ownPath != null && string.Equals(Path.GetFullPath(ownPath), Path.GetFullPath(full), StringComparison.OrdinalIgnoreCase))
        {
            warnings.Add(new(LoadWarningKind.DanglingAssetRef, $"Project '{project.Name}' links to the project file it is in; it is empty.", assetId));
            return null;
        }
        if (s_linkDepth >= MaxLinkDepth)
        {
            warnings.Add(new(LoadWarningKind.DanglingAssetRef, $"Project '{project.Name}' is linked too deep (projects linking projects); it is empty.", assetId));
            return null;
        }
        if (!File.Exists(full))
        {
            warnings.Add(new(LoadWarningKind.DanglingAssetRef, $"The file of linked project '{project.Name}' was not found: {full}", assetId));
            return null;
        }

        s_linkDepth++;
        try
        {
            SparkyFile other = SparkyIo.Read(full);
            LoadedProject loaded = Build(other, full, []);
            project.LinkedStamp = File.GetLastWriteTimeUtc(full).Ticks;
            Timeline timeline = loaded.Active;
            timeline.Name = project.Name;
            return timeline;
        }
        catch (Exception ex) when (ex is SparkyFileException or IOException or UnauthorizedAccessException)
        {
            warnings.Add(new(LoadWarningKind.DanglingAssetRef, $"The file of linked project '{project.Name}' could not be read: {ex.Message}", assetId));
            return null;
        }
        finally
        {
            s_linkDepth--;
        }
    }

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
            if (dto.InPool && dto.Kind is AssetType.Video or AssetType.Audio or AssetType.Image or AssetType.Sequence or AssetType.Project or AssetType.EditedClip or AssetType.ThreeD or AssetType.Text or AssetType.AdjustmentLayer or AssetType.Template or AssetType.Custom or AssetType.SharedTransform or AssetType.Material)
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

        // Sequence assets (and projects) play the timeline their dto names; a linked project plays the one in its own file
        foreach (AssetDto dto in file.Assets)
        {
            if (dto.Kind is not (AssetType.Sequence or AssetType.Project or AssetType.EditedClip) || !byId.TryGetValue(dto.Id, out Asset? a) || a is not SequenceAsset sequence)
                continue;

            Timeline? target = a is ProjectAsset linkedProject && !string.IsNullOrEmpty(dto.LinkedFile)
                ? LoadLinkedTimeline(linkedProject, dto.LinkedFile, baseDir, sparkyPath, warnings, dto.Id)
                : (dto.TimelineId is int timelineId ? timelines.FirstOrDefault(t => t.Id == timelineId) : null);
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
            TrackAssets = [.. (file.TrackAssets ?? []).Select(t => FromDto(t, warnings)).OfType<SparkyEdit.Tracking.TrackAsset>()],
            RotoAssets = [.. (file.RotoAssets ?? []).Select(r => FromDto(r, warnings)).OfType<SparkyEdit.RotoPanel.RotoAsset>()],
            AssetFolders = [.. (file.AssetFolders ?? []).Where(f => !string.IsNullOrWhiteSpace(f.Path))],
            CustomEffects = [.. (file.CustomEffects ?? []).Where(t => !string.IsNullOrWhiteSpace(t))],
            CustomTransitions = [.. (file.CustomTransitions ?? []).Where(t => !string.IsNullOrWhiteSpace(t))],
        };
    }

    // ---- tracks (Track panel) ----

    private static TrackAssetDto ToDto(SparkyEdit.Tracking.TrackAsset track)
    {
        static string Floats(float[] values)
        {
            var bytes = new byte[values.Length * sizeof(float)];
            Buffer.BlockCopy(values, 0, bytes, 0, bytes.Length);
            return Convert.ToBase64String(bytes);
        }

        var states = new byte[track.State.Length];
        for (int i = 0; i < states.Length; i++)
            states[i] = (byte)track.State[i];

        return new TrackAssetDto
        {
            Id = track.Id,
            Name = track.Name,
            SourceClipId = track.SourceClipId,
            SourceWidth = track.SourceWidth,
            SourceHeight = track.SourceHeight,
            PatchSize = track.PatchSize,
            X = Floats(track.X),
            Y = Floats(track.Y),
            X2 = track.X2 != null ? Floats(track.X2) : null,
            Y2 = track.Y2 != null ? Floats(track.Y2) : null,
            State = Convert.ToBase64String(states),
            SourceAssetId = track.Footage?.AssetId,
            MediaStartSeconds = track.Footage?.StartSeconds,
            MediaSecondsPerFrame = track.Footage?.SecondsPerFrame,
            FrameRate = track.Footage?.FrameRate,
            CamFov = track.Camera?.VerticalFovDegrees,
            CamHeight = track.Camera?.CameraHeight,
            CamRms = track.Camera?.Rms,
            CamGround = track.Camera?.HasGround,
            CamR = track.Camera != null ? Floats(Array.ConvertAll(track.Camera.R, v => (float)v)) : null,
            CamT = track.Camera != null ? Floats(Array.ConvertAll(track.Camera.T, v => (float)v)) : null,
            CamPts = track.Camera is { PointCount: > 0 } ? Floats(track.Camera.Points) : null,
            CamShade = track.Camera is { PointCount: > 0, Shades.Length: > 0 } ? Floats(track.Camera.Shades) : null,
            CamGroundTex = track.Camera?.Ground is { } groundTex ? Convert.ToBase64String(groundTex.Luma) : null,
            CamGroundInfo = track.Camera?.Ground is { } groundInfo ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{groundInfo.MinX};{groundInfo.MinZ};{groundInfo.Cell};{groundInfo.Width};{groundInfo.Height}") : null,
        };
    }

    /// <summary>A damaged track is dropped with a warning (the clips that used it keep their keyframes).</summary>
    private static SparkyEdit.Tracking.TrackAsset? FromDto(TrackAssetDto dto, List<LoadWarning> warnings)
    {
        try
        {
            static float[] Floats(string text)
            {
                byte[] bytes = Convert.FromBase64String(text);
                var values = new float[bytes.Length / sizeof(float)];
                Buffer.BlockCopy(bytes, 0, values, 0, values.Length * sizeof(float));
                return values;
            }

            float[] x = Floats(dto.X);
            float[] y = Floats(dto.Y);
            byte[] raw = Convert.FromBase64String(dto.State);
            if (x.Length != y.Length || x.Length != raw.Length)
                throw new FormatException("The samples of the track do not match.");

            // the second point of a two point track (missing in a track of one point)
            float[]? x2 = null, y2 = null;
            if (!string.IsNullOrEmpty(dto.X2) && !string.IsNullOrEmpty(dto.Y2))
            {
                x2 = Floats(dto.X2);
                y2 = Floats(dto.Y2);
                if (x2.Length != x.Length || y2.Length != x.Length)
                    throw new FormatException("The second point of the track does not match.");
            }

            var states = new SparkyEdit.Tracking.SampleState[raw.Length];
            for (int i = 0; i < raw.Length; i++)
                states[i] = raw[i] is 1 or 2 ? (SparkyEdit.Tracking.SampleState)raw[i] : SparkyEdit.Tracking.SampleState.None;

            SparkyEdit.Tracking.TrackFootageInfo? footage = null;
            if (dto.SourceAssetId is { } assetId && dto.MediaStartSeconds is { } start && dto.MediaSecondsPerFrame is { } perFrame && double.IsFinite(start) && double.IsFinite(perFrame))
                footage = new SparkyEdit.Tracking.TrackFootageInfo(assetId, start, perFrame, dto.FrameRate is > 0.0 ? dto.FrameRate.Value : 30.0);

            // the solved camera of a camera track (missing in a track of a point)
            SparkyEdit.Tracking.CameraPath? camera = null;
            if (!string.IsNullOrEmpty(dto.CamR) && !string.IsNullOrEmpty(dto.CamT) && dto.CamFov is { } fov && double.IsFinite(fov))
            {
                double[] r = Array.ConvertAll(Floats(dto.CamR), v => (double)v);
                double[] t = Array.ConvertAll(Floats(dto.CamT), v => (double)v);
                float[]? points = !string.IsNullOrEmpty(dto.CamPts) ? Floats(dto.CamPts) : null;
                float[]? shades = !string.IsNullOrEmpty(dto.CamShade) ? Floats(dto.CamShade) : null;
                SparkyEdit.Tracking.GroundTexture? ground = null;
                if (!string.IsNullOrEmpty(dto.CamGroundTex) && !string.IsNullOrEmpty(dto.CamGroundInfo))
                {
                    string[] parts = dto.CamGroundInfo.Split(';');
                    if (parts.Length == 5
                        && float.TryParse(parts[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float gMinX)
                        && float.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float gMinZ)
                        && float.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float gCell)
                        && int.TryParse(parts[3], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int gW)
                        && int.TryParse(parts[4], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int gH))
                    {
                        byte[] gLuma = Convert.FromBase64String(dto.CamGroundTex);
                        if (gW > 0 && gH > 0 && gCell > 0f && gLuma.Length == gW * gH)
                            ground = new SparkyEdit.Tracking.GroundTexture(gMinX, gMinZ, gCell, gW, gH, gLuma);
                    }
                }
                camera = new SparkyEdit.Tracking.CameraPath(fov, dto.SourceWidth, dto.SourceHeight, dto.CamHeight ?? 1.5, dto.CamGround ?? false, dto.CamRms ?? 0.0, r, t, points, null, shades, ground);
            }

            return new SparkyEdit.Tracking.TrackAsset(dto.Id, string.IsNullOrWhiteSpace(dto.Name) ? "Track" : dto.Name, dto.SourceClipId, dto.SourceWidth, dto.SourceHeight, dto.PatchSize, x, y, states, footage, x2, y2, camera);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException)
        {
            warnings.Add(new(LoadWarningKind.InvalidEffect, $"Track '{dto.Name}' could not be read and was left out.", dto.Id));
            return null;
        }
    }

    // ---- roto effects (Assets panel) ----

    private static RotoAssetDto ToDto(SparkyEdit.RotoPanel.RotoAsset roto)
    {
        int frames = roto.Contours.Length;
        var counts = new byte[frames * sizeof(ushort)];
        int total = 0;
        for (int i = 0; i < frames; i++)
        {
            int n = roto.Contours[i]?.Length ?? 0;
            BitConverter.TryWriteBytes(counts.AsSpan(i * sizeof(ushort), sizeof(ushort)), (ushort)Math.Min(n, ushort.MaxValue));
            total += n;
        }

        var points = new byte[total * 2 * sizeof(float)];
        int at = 0;
        for (int i = 0; i < frames; i++)
        {
            if (roto.Contours[i] is not { } contour)
                continue;
            foreach (System.Numerics.Vector2 p in contour)
            {
                BitConverter.TryWriteBytes(points.AsSpan(at, sizeof(float)), p.X);
                BitConverter.TryWriteBytes(points.AsSpan(at + sizeof(float), sizeof(float)), p.Y);
                at += 2 * sizeof(float);
            }
        }

        return new RotoAssetDto
        {
            Id = roto.Id,
            Name = roto.Name,
            SourceAssetId = roto.SourceAssetId,
            SourceClipId = roto.SourceClipId,
            SourceWidth = roto.SourceWidth,
            SourceHeight = roto.SourceHeight,
            GridFps = roto.GridFps,
            FirstFrame = roto.FirstFrame,
            Counts = Convert.ToBase64String(counts),
            Points = Convert.ToBase64String(points),
            Feather = roto.Matte.Feather,
            Expansion = roto.Matte.Expansion,
            Opacity = roto.Matte.Opacity,
            Invert = roto.Matte.Invert,
            Smooth = roto.Matte.Smooth,
        };
    }

    /// <summary>A damaged roto effect is dropped with a warning (the clips that carry its cutout keep their keyframes).</summary>
    private static SparkyEdit.RotoPanel.RotoAsset? FromDto(RotoAssetDto dto, List<LoadWarning> warnings)
    {
        try
        {
            byte[] counts = Convert.FromBase64String(dto.Counts);
            byte[] points = Convert.FromBase64String(dto.Points);
            if (counts.Length % sizeof(ushort) != 0 || points.Length % (2 * sizeof(float)) != 0)
                throw new FormatException("The outlines of the roto effect do not match.");

            int frames = counts.Length / sizeof(ushort);
            var contours = new System.Numerics.Vector2[frames][];
            int at = 0;
            for (int i = 0; i < frames; i++)
            {
                int n = BitConverter.ToUInt16(counts, i * sizeof(ushort));
                if (n == 0)
                    continue;
                if (at + n * 2 * sizeof(float) > points.Length)
                    throw new FormatException("The outlines of the roto effect are cut short.");

                var contour = new System.Numerics.Vector2[n];
                for (int p = 0; p < n; p++)
                {
                    float u = BitConverter.ToSingle(points, at);
                    float v = BitConverter.ToSingle(points, at + sizeof(float));
                    if (!float.IsFinite(u) || !float.IsFinite(v))
                        throw new FormatException("An outline of the roto effect holds a bad number.");
                    contour[p] = new System.Numerics.Vector2(u, v);
                    at += 2 * sizeof(float);
                }
                contours[i] = contour;
            }

            var matte = new SparkyEdit.RotoPanel.RotoMatte(dto.Feather, dto.Expansion, dto.Opacity, dto.Invert, dto.Smooth);
            return new SparkyEdit.RotoPanel.RotoAsset(dto.Id, string.IsNullOrWhiteSpace(dto.Name) ? "Roto" : dto.Name, dto.SourceAssetId, dto.SourceClipId, dto.SourceWidth, dto.SourceHeight, dto.GridFps, dto.FirstFrame, contours, matte);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException)
        {
            warnings.Add(new(LoadWarningKind.InvalidEffect, $"Roto effect '{dto.Name}' could not be read and was left out.", dto.Id));
            return null;
        }
    }

    // ---- assets ----

    /// <summary>A Quad's white picture is made by the program (see <c>QuadCarrier</c>), not by the user: when its file is gone (the folder was cleaned, another machine) it is written again instead of the quad going offline.</summary>
    private static void RestoreQuadCarrier(string path)
    {
        try
        {
            if (File.Exists(path))
                return;
            string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (dir != null && string.Equals(Path.TrimEndingDirectorySeparator(dir), Path.TrimEndingDirectorySeparator(SparkyEdit.AssetPanel.QuadCarrier.Folder), StringComparison.OrdinalIgnoreCase))
                SparkyEdit.AssetPanel.QuadCarrier.Ensure(Path.GetFileName(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // the asset then simply reports its media as missing, like any other file
        }
    }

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
            if (dto.Kind == AssetType.Image)
                RestoreQuadCarrier(path);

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
                    IgnoreInVocalIsolator = dto.IgnoreInVocalIsolator,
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
                    ParticleJson = string.IsNullOrEmpty(dto.ParticleJson) ? null : dto.ParticleJson,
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

            case AssetType.Text:
                {
                    TextDto t = dto.Text ?? new TextDto();
                    return new TextAsset
                    {
                        Id = dto.Id,
                        Name = name,
                        Text = t.Text,
                        FontFamily = t.FontFamily,
                        FontSize = t.FontSize,
                        Bold = t.Bold,
                        Italic = t.Italic,
                        Align = (SparkyEdit.AssetPanel.TextAlign)t.Align,
                        LineSpacing = t.LineSpacing,
                        Color = t.Color,
                        OutlineWidth = t.OutlineWidth,
                        OutlineColor = t.OutlineColor,
                        Shadow = t.Shadow,
                        // (after Text: the spans are cut to the length of the text)
                        Spans = [.. t.Spans.Select(s => new SparkyEdit.AssetPanel.TextSpan(s.Start, s.End, new SparkyEdit.AssetPanel.TextSpanStyle
                        {
                            Size = s.Size,
                            Bold = s.Bold,
                            Italic = s.Italic,
                            FontFamily = s.FontFamily,
                            Color = s.Color,
                            OutlineWidth = s.OutlineWidth,
                            OutlineColor = s.OutlineColor,
                        }))],
                        WordTimes = [.. t.WordTimes.Select(w => new SparkyEdit.AssetPanel.WordTime(w.Start, w.End))],
                    };
                }

            case AssetType.Transition:
                // A shader transition that this machine does not have comes with the project (see TransitionLibrary.RegisterEmbedded)
                if (!string.IsNullOrEmpty(dto.TransitionDefinition))
                    SparkyEdit.TransitionsPanel.TransitionLibrary.RegisterEmbedded(dto.TransitionDefinition);
                return new TransitionAsset
                {
                    Id = dto.Id,
                    Name = name,
                    Kind = dto.Style is TransitionKind style && Enum.IsDefined(style) ? style : TransitionKind.CrossDissolve,
                    DefinitionId = string.IsNullOrEmpty(dto.TransitionId) ? null : dto.TransitionId,
                    TextPresetId = string.IsNullOrEmpty(dto.TextPresetId) ? null : dto.TextPresetId,
                };

            case AssetType.AdjustmentLayer:
                return new AdjustmentAsset { Id = dto.Id, Name = name };

            case AssetType.Template:
                return new TemplateAsset { Id = dto.Id, Name = name };

            case AssetType.SharedTransform:
                // The group's movement is a Transform effect; a 2D clip type is what its parameters are checked against
                return new SharedTransformAsset { Id = dto.Id, Name = name, Effects = EffectsFromDto(dto.SharedEffects, ClipType.Image, dto.Id, warnings), PivotMode = dto.SharedPivot == 1 ? global::SparkyEdit.AssetPanel.SharedPivotMode.Individual : global::SparkyEdit.AssetPanel.SharedPivotMode.Median };

            case AssetType.Material:
                {
                    MaterialDto m = dto.Material ?? new MaterialDto();
                    return new MaterialAsset
                    {
                        Id = dto.Id,
                        Name = name,
                        BaseColor = m.BaseColor,
                        Metallic = m.Metallic,
                        Roughness = m.Roughness,
                        Opacity = Math.Clamp(m.Opacity, 0.0, 1.0),
                        NormalStrength = m.NormalStrength,
                        AoStrength = m.AoStrength,
                        EmissiveColor = m.EmissiveColor,
                        EmissiveStrength = m.EmissiveStrength,
                        UvTiling = m.UvTiling,
                        AlbedoMapPath = m.AlbedoMapPath,
                        MetallicMapPath = m.MetallicMapPath,
                        RoughnessMapPath = m.RoughnessMapPath,
                        OpacityMapPath = m.OpacityMapPath,
                        NormalMapPath = m.NormalMapPath,
                        AoMapPath = m.AoMapPath,
                        EmissiveMapPath = m.EmissiveMapPath,
                    };
                }

            case AssetType.Sequence:
                // The timeline is attached once every timeline is built (LinkSequences)
                return new SequenceAsset { Id = dto.Id, Name = name };

            case AssetType.EditedClip:
                // Same: the snapshot of the clips is the timeline the dto names, attached later
                return new EditedClipAsset { Id = dto.Id, Name = name };

            case AssetType.Project:
                // Same: the timeline is attached later (embedded: the one the dto names; linked: read from the other file)
                return new ProjectAsset { Id = dto.Id, Name = name, LinkedFile = string.IsNullOrEmpty(dto.LinkedFile) ? null : dto.LinkedFile };

            case AssetType.Custom:
                {
                    string customPath = path ?? string.Empty;
                    var ca = string.IsNullOrEmpty(customPath) ? new CustomAsset { Id = dto.Id, Name = name } : CustomAsset.FromFile(customPath);
                    if (ca.Id != dto.Id)
                    {
                        var restored = new CustomAsset { Id = dto.Id, Name = ca.Name, SourcePath = customPath, FileSizeBytes = dto.Source?.SizeBytes ?? 0 };
                        restored.ReloadManifest();
                        return restored;
                    }
                    return ca;
                }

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

        // A video that was saved before its cache was made (it could be placed as soon as it was read) has no proxy at all:
        // that is "missing" too, otherwise it would stay without proxy, thumbnails and (silent) audio forever.
        return (dto.Kind == AssetType.Video && dto.VideoProxy == null)
            || Gone(dto.Thumbnail?.FilePath)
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
            track.AudioGainDb = Math.Clamp(trackDto.AudioGainDb, -60f, 12f);
            track.AudioPan = Math.Clamp(trackDto.AudioPan, -1f, 1f);
            track.IsMuted = trackDto.IsMuted;
            track.IsSolo = trackDto.IsSolo;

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

            // The shared transform the clip moves with: a missing one only costs the clip its group (it stays on the timeline, drawn by its own Transform alone)
            SharedTransformAsset? sharedTransform = null;
            if (c.SharedTransformId is int sharedId)
            {
                if (assets.TryGetValue(sharedId, out Asset? sharedAsset) && sharedAsset is SharedTransformAsset foundShared)
                    sharedTransform = foundShared;
                else
                    warnings.Add(new(LoadWarningKind.DanglingAssetRef, $"Clip {c.Id} moved with shared transform {sharedId}, which is not in the project; the clip lost it.", c.Id));
            }

            // Particle clips saved while an emitter was still a picture clip (Image + an emitter asset) become Particles clips
            ClipType clipType = c.Type == ClipType.Image && asset is ImageAsset { ParticleJson: not null } ? ClipType.Particles : c.Type;

            var clip = new Clip
            {
                Id = c.Id,
                Type = clipType,
                Track = track,
                Asset = asset,
                Start = c.Start,
                Duration = c.Duration,
                SourceIn = c.SourceIn,
                Speed = c.Speed,
                IsReversed = c.IsReversed,
                IsEnabled = c.IsEnabled,
                IsViewLocked = c.IsViewLocked,
                FxEnabled = c.FxEnabled,
                Color = c.Color,
                LinkId = c.LinkId,
                GroupId = c.GroupId,
                SharedTransform = sharedTransform,
                TemplateClipId = c.TemplateClipId,
                Effects = EffectsFromDto(c.Effects, clipType, c.Id, warnings),
                SelectType = ClipSelectType.None,
            };
            // A text clip's look is its Text effect: texts saved before the effect existed take their asset's look
            if (clip.Type == ClipType.Text && clip.Asset is TextAsset styled)
                clip.Effects = TextStyling.Seed(styled, clip.Effects);
            // Likewise a particle clip's look is its Particles effect: clips saved before it existed take the look of their emitter
            if (clip.Type == ClipType.Particles && clip.Asset is ImageAsset { ParticleJson: not null } emitter)
                clip.Effects = ParticleStyling.SeedLoaded(emitter, clip.Effects);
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

            result.Add(new EffectDto
            {
                Id = inst.Ref.DefId,
                Instance = inst.Ref.Instance,
                Enabled = inst.Enabled,
                Params = parameters,
                Definition = SparkyEdit.EffectsPanel.EffectLibrary.Find(inst.Ref.DefId)?.EmbeddedJson, // an effect of the Effects panel comes with the project
            });
        }
        return result;
    }

    private static IReadOnlyList<KeyframeDto>? KeysToDto(KeyframeTrack? track, int count)
    {
        if (track == null)
            return null;

        var keys = new List<KeyframeDto>(track.Keys.Count);
        foreach (Keyframe k in track.Keys)
            keys.Add(new KeyframeDto { Frame = k.Frame, Value = ValueToArray(k.Value, count), Out = k.Out, Curve = CurveToDto(k), Handle = k.Out == Interpolation.Smooth && k.Handle is { } h ? ValueToArray(h, count) : null, HandleIn = k.Out == Interpolation.Smooth && k.HandleIn is { } hi ? ValueToArray(hi, count) : null });
        return keys;
    }

    /// <summary>[t, p, t, p ...] of the key's speed curve; null when it has none (a Hold key never has one).</summary>
    private static IReadOnlyList<double>? CurveToDto(Keyframe k)
    {
        if (k.Curve == null || k.Out == Interpolation.Hold)
            return null;
        return CurveToDto(k.Curve);
    }

    private static IReadOnlyList<double> CurveToDto(SpeedCurve curve)
    {
        var flat = new List<double>(curve.Handles.Count * 2);
        foreach (CurveHandle h in curve.Handles)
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
            // An effect of the Effects panel that this machine does not have comes with the project (see EffectLibrary.RegisterEmbedded)
            if (dto.Definition != null)
                SparkyEdit.EffectsPanel.EffectLibrary.RegisterEmbedded(dto.Definition);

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
                        if (interp != Interpolation.Hold)
                        {
                            curve = CurveFromDto(k.Curve, out bool curveOk);
                            badCurve |= !curveOk;
                        }
                        ParamValue? handle = null;
                        if (interp == Interpolation.Smooth && k.Handle is { Count: > 0 } && TryReadValue(k.Handle, param, out ParamValue handleValue))
                            handle = handleValue;
                        ParamValue? handleIn = null;
                        if (interp == Interpolation.Smooth && k.HandleIn is { Count: > 0 } && TryReadValue(k.HandleIn, param, out ParamValue handleInValue))
                            handleIn = handleInValue;
                        byFrame[k.Frame] = new Keyframe(k.Frame, keyValue, interp, curve, handle, handleIn);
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
                Settings = TransitionSettingsFromDto(t, asset),
                BakedSceneJson = t.BakedScene,
            });
        }
    }
}

/// <summary>An edited linked project and what goes back into its file (see <see cref="SparkyMapper.WriteLinked"/>).</summary>
internal sealed record LinkedWrite(ProjectAsset Project, string FullPath, TimelineDto Timeline, IReadOnlyList<AssetDto> Assets);
