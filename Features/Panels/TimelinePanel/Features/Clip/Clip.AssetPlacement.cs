namespace SparkyEdit.TimelinePanel.Features;

using SparkyEdit.AssetPanel;
using SparkyEdit.Features;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AssetCore = SparkyEdit.AssetPanel.Core;
using TlClip = SparkyEdit.TimelinePanel.Core.Clip;
using CoreLimits = SparkyEdit.TimelinePanel.Core.Limits; // plain "Limits" is the SparkyEdit.Limits namespace from here

/// <summary>
/// Puts assets from the asset panel on the timeline. The assets are laid end to end starting at the playhead,
/// as one undo step ("Add Assets"). Video and stills go on the video track, their audio (linked) and stand-alone
/// audio on the audio tracks underneath. Existing clips in the way are overwritten (same as Clips.Add). Locked tracks
/// are never used: the video and its audio move together to the nearest free tracks over or under them.
/// </summary>
public static class AssetPlacement
{
    private const int FirstAudioTrack = 0; // T1..: audio sits directly under the video lane
    private const double StillSeconds = 5.0;

    /// <summary>Supplies the assets the "Overwrite" shortcut places (wired by the main window to the asset panel).</summary>
    public static Func<IReadOnlyList<Asset>>? SelectedAssets { get; set; }

    // ---- Ctrl+C in the asset panel / Ctrl+V on the timeline ----
    private static IReadOnlyList<Asset>? s_copied;
    private static object? s_clipboardAtCopy;

    /// <summary>The asset panel's Ctrl+C: remembers the assets so that Ctrl+V on the timeline lays them at the playhead (nothing is copied inside the asset panel).</summary>
    public static void SetCopied(IReadOnlyList<Asset> assets)
    {
        s_copied = assets;
        s_clipboardAtCopy = TimelineClipboard.Current; // clips copied on the timeline afterwards replace the clipboard: then THEY are what Ctrl+V pastes
        SparkyEdit.EffectControlsPanel.EffectShortcutManager.ClearTimelinePastePriority();
    }

    public static void ClearCopied()
    {
        s_copied = null;
        s_clipboardAtCopy = null;
    }

    /// <summary>Ctrl+V on the timeline: places the assets copied in the asset panel at the playhead. False when there are none, or when clips were copied on the timeline since.</summary>
    public static bool TryPasteCopied()
    {
        var assets = s_copied;
        if (assets == null || assets.Count == 0 || !ReferenceEquals(TimelineClipboard.Current, s_clipboardAtCopy))
            return false;

        PlaceAtPlayhead(assets);
        return true;
    }

    public static void PlaceSelectedAtPlayhead()
    {
        var assets = SelectedAssets?.Invoke();
        if (assets == null || assets.Count == 0)
        {
            Playhead.Buzz();
            return;
        }

        PlaceAtPlayhead(assets);
    }

    /// <summary>True when any clip on the active timeline plays this asset (or one of its audio tracks).</summary>
    public static bool IsInUse(Asset asset)
    {
        foreach (var clip in TimelineEditor.Clips.GetAll())
        {
            if (clip.Asset == null)
                continue;
            if (ReferenceEquals(clip.Asset, asset))
                return true;
            if (asset is VideoAsset v && clip.Asset is AudioAsset a && v.AudioProjectItems.Contains(a))
                return true;
        }

        return false;
    }

    public static void PlaceAtPlayhead(IReadOnlyList<Asset> assets) => PlaceAt(assets, null);

    /// <summary>
    /// One clip a drop would create. <see cref="Group"/> ties a video to its audio (-1 = not linked).
    /// <see cref="Source"/> is set for a clip of an edited clip asset: the clip of its snapshot, whose edits (cut, speed, effects ...) the new clip takes over. Null = a fresh clip of <see cref="Asset"/>.
    /// </summary>
    public readonly record struct PlannedClip(int Track, ClipType Type, int Start, int Frames, Asset Asset, int Group, TlClip? Source = null);

    /// <summary>
    /// Where the assets would land if dropped at <paramref name="startFrame"/> (the playhead when null): laid end to end,
    /// audio on the tracks directly under the video lane (no empty tracks in between). Shared by the drop and by the
    /// timeline's ghost preview so the preview is exactly what the drop does.
    /// </summary>
    public static List<PlannedClip> Plan(IReadOnlyList<Asset> assets, int? startFrame, int? hoverTrack, out int skipped)
    {
        var timeline = TimelineEditor.Timeline.GetActive();
        double fps = timeline.FrameRate.ToFps();
        if (fps <= 0)
            fps = 30.0;

        // The video lane sits right above the audio lanes it needs (T1 audio / T2 video for the usual single audio track)
        int audioLanes = 0;
        foreach (var asset in assets)
        {
            int lanes = asset switch
            {
                VideoAsset v => v.AudioProjectItems.Count,
                AudioAsset => 1,
                EditedClipAsset ec => ec.NeedsVideoLane ? Math.Max(0, ec.TrackLevels - 1) : 0, // its lowest track is that many lanes under its top one
                SequenceAsset sq => sq.Contains(timeline) ? 0 : (SequenceWaveforms.HasAudio(sq) ? 1 : 0), // a sequence with sound brings an audio clip
                _ => 0,
            };
            audioLanes = Math.Max(audioLanes, lanes);
        }
        // Without a hovered track (shortcut): T1 audio / T2 video for the usual single audio track.
        // With one (drop): video and stills go on the hovered track, their audio directly below it; audio-only assets go
        // on the hovered track when nothing else is dropped, otherwise right under the video lane.
        bool hasVisual = assets.Any(a => a is EditedClipAsset ec ? ec.NeedsVideoLane : a is VideoAsset or ImageAsset or SequenceAsset or PrimitiveAsset or ModelAsset or TextAsset or AdjustmentAsset or TemplateAsset or CustomAsset);

        // The drop is one block of adjacent tracks: the top track (video lane, or the audio-only track) and, when there
        // is something visual, the audio lanes directly under it
        int span = hasVisual ? audioLanes : 0;
        int top;
        if (hoverTrack is int hovered)
        {
            hovered = Math.Max(0, hovered);
            top = hasVisual ? Math.Max(hovered, audioLanes) : hovered; // the audio tracks under it must exist (T1 is the lowest)
        }
        else
        {
            top = hasVisual ? Math.Max(1, audioLanes) : FirstAudioTrack;
        }

        // A locked track never swallows a clip of the drop (a video without its audio, or the other way round): the
        // whole block moves as one to the nearest spot over or under the locked tracks, so video and audio stay
        // directly on top of each other with no empty track between them. Tracks that don't exist yet are free.
        var existingTracks = timeline.Tracks;
        bool BlockFits(int t)
        {
            if (t - span < 0 || t >= CoreLimits.TrackCount)
                return false;
            for (int i = t - span; i <= t; i++)
            {
                if (i < existingTracks.Count && existingTracks[i].IsLocked)
                    return false;
            }
            return true;
        }

        if (!BlockFits(top))
        {
            for (int k = 1; k < CoreLimits.TrackCount; k++)
            {
                if (BlockFits(top + k)) { top += k; break; } // over the locked track(s)
                if (BlockFits(top - k)) { top -= k; break; } // under them
            }
        }

        int videoTrack = top;
        int audioOnlyTrack = Math.Max(0, hasVisual ? top - 1 : top);

        int cursor = Math.Max(0, startFrame ?? timeline.PlayheadPosition);
        var plan = new List<PlannedClip>();
        HashSet<Asset>? usedTemplateAssets = null;
        skipped = 0;
        int group = 0;

        foreach (var asset in assets)
        {
            int frames;
            switch (asset)
            {
                case VideoAsset v:
                {
                    frames = ToFrames(v.Metadata?.Duration ?? TimeSpan.Zero, fps);
                    if (frames <= 0) { skipped++; continue; }

                    int g = v.AudioProjectItems.Count > 0 ? group++ : -1;
                    plan.Add(new PlannedClip(videoTrack, ClipType.Video, cursor, frames, v, g));

                    // Audio 0 right under the video, further audio tracks below it
                    for (int a = 0; a < v.AudioProjectItems.Count; a++)
                        plan.Add(new PlannedClip(videoTrack - 1 - a, ClipType.Audio, cursor, frames, v.AudioProjectItems[a], g));
                    break;
                }

                case AudioAsset au:
                {
                    frames = ToFrames(au.Metadata?.Duration ?? TimeSpan.Zero, fps);
                    if (frames <= 0) { skipped++; continue; }

                    plan.Add(new PlannedClip(audioOnlyTrack, ClipType.Audio, cursor, frames, au, -1));
                    break;
                }

                case ImageAsset img:
                {
                    frames = Math.Max(1, (int)Math.Round(fps * StillSeconds));
                    // A particle emitter is a clip of its own type (an image is only its white carrier)
                    plan.Add(new PlannedClip(videoTrack, img.ParticleJson != null ? ClipType.Particles : ClipType.Image, cursor, frames, img, -1));
                    break;
                }

                case EditedClipAsset edited:
                {
                    // Not nested: the clips it was saved from come back as they were edited, on the same tracks relative to each other (its top track on the video lane,
                    // the tracks it had under that right below it). A clip that plays a sequence which contains this timeline would play inside itself: the whole asset is skipped.
                    frames = edited.DurationFrames;
                    if (frames <= 0 || edited.Timeline.Clips.Any(c => c.Asset is SequenceAsset inner && inner.Contains(timeline))) { skipped++; continue; }

                    int lowest = edited.NeedsVideoLane ? videoTrack - (edited.TrackLevels - 1) : audioOnlyTrack;
                    Dictionary<int, int> groups = [];
                    foreach (TlClip part in edited.Timeline.Clips)
                    {
                        if (part.Asset == null)
                            continue;

                        int g = -1;
                        if (part.LinkId is int link)
                        {
                            if (!groups.TryGetValue(link, out g))
                                groups[link] = g = group++;
                        }
                        plan.Add(new PlannedClip(lowest + part.Track.Index, part.Type, cursor + part.Start, part.Duration, part.Asset, g, part));
                    }
                    break;
                }

                case ProjectAsset project:
                {
                    // Dropped exactly like a video: its length is in ITS OWN frame rate, so it is converted to this timeline's rate (a 24 fps project of 48 frames lasts 2 s here too)
                    // A project cannot play inside itself (directly or through sequences / projects nested in it)
                    double projectFps = Math.Max(1.0, project.Timeline.FrameRate.ToFps());
                    frames = (int)Math.Round(project.DurationFrames / projectFps * fps);
                    if (frames <= 0 || project.Contains(timeline)) { skipped++; continue; }

                    // Like a video with sound: the picture is a Project clip, the sound an Audio clip of the same project right under it, the two linked
                    int pg = SequenceWaveforms.HasAudio(project) ? group++ : -1;
                    plan.Add(new PlannedClip(videoTrack, ClipType.Project, cursor, frames, project, pg));
                    if (pg >= 0)
                        plan.Add(new PlannedClip(videoTrack - 1, ClipType.Audio, cursor, frames, project, pg));
                    break;
                }

                case SequenceAsset seq:
                {
                    // A sequence cannot play inside itself (directly or through sequences nested in it)
                    frames = seq.DurationFrames;
                    if (frames <= 0 || seq.Contains(timeline)) { skipped++; continue; }

                    // Like a video with sound: the picture is a Sequence clip, the sound an Audio clip of the same sequence right under it, the two linked
                    int sg = SequenceWaveforms.HasAudio(seq) ? group++ : -1;
                    plan.Add(new PlannedClip(videoTrack, ClipType.Sequence, cursor, frames, seq, sg));
                    if (sg >= 0)
                        plan.Add(new PlannedClip(videoTrack - 1, ClipType.Audio, cursor, frames, seq, sg));
                    break;
                }

                case PrimitiveAsset or ModelAsset:
                {
                    frames = Math.Max(1, (int)Math.Round(fps * StillSeconds));
                    plan.Add(new PlannedClip(videoTrack, ClipType.ThreeD, cursor, frames, asset, -1));
                    break;
                }

                case TextAsset:
                {
                    frames = Math.Max(1, (int)Math.Round(fps * StillSeconds));
                    plan.Add(new PlannedClip(videoTrack, ClipType.Text, cursor, frames, asset, -1));
                    break;
                }

                case AdjustmentAsset:
                {
                    frames = Math.Max(1, (int)Math.Round(fps * StillSeconds));
                    plan.Add(new PlannedClip(videoTrack, ClipType.Adjustment, cursor, frames, asset, -1));
                    break;
                }

                case TemplateAsset tplAsset:
                {
                    usedTemplateAssets ??= [];
                    TemplateAsset placed = (ClipTemplates.IsAssetInTimeline(timeline, tplAsset) || !usedTemplateAssets.Add(tplAsset))
                        ? ClipTemplates.CreateUniqueCopy(tplAsset)
                        : tplAsset;
                    usedTemplateAssets.Add(placed);
                    frames = Math.Max(1, (int)Math.Round(fps * StillSeconds));
                    plan.Add(new PlannedClip(videoTrack, ClipType.Template, cursor, frames, placed, -1));
                    break;
                }

                case CustomAsset cu:
                {
                    frames = Math.Max(1, (int)Math.Round(fps * cu.DefaultDuration.TotalSeconds));
                    plan.Add(new PlannedClip(videoTrack, ClipType.Custom, cursor, frames, cu, -1));
                    break;
                }

                default:
                    skipped++;
                    continue;
            }

            cursor += frames;
        }

        return plan;
    }

    /// <summary>Lays the assets end to end from <paramref name="startFrame"/> (the playhead when null), as one undo step.</summary>
    public static void PlaceAt(IReadOnlyList<Asset> assets, int? startFrame, int? hoverTrack = null)
    {
        try
        {
            var plan = Plan(assets, startFrame, hoverTrack, out int skipped);

            var linkIds = new Dictionary<int, int>();
            var groupIds = new Dictionary<int, int>();
            var clips = new List<TlClip>();
            var made = new Dictionary<TlClip, TlClip>(); // the clip of an edited clip's snapshot -> the clip placed for it
            foreach (var p in plan)
            {
                int? linkId = null;
                if (p.Group >= 0)
                {
                    if (!linkIds.TryGetValue(p.Group, out int id))
                        linkIds[p.Group] = id = TlClip.GenerateNextId();
                    linkId = id;
                }

                if (p.Source is { } saved)
                {
                    // A clip of an edited clip: the same edits as the clip it was saved from (it only has a new place and new link / group ids)
                    int? groupId = null;
                    if (saved.GroupId is int savedGroup)
                    {
                        if (!groupIds.TryGetValue(savedGroup, out int gid))
                            groupIds[savedGroup] = gid = TlClip.GenerateNextId();
                        groupId = gid;
                    }

                    var placed = new TlClip
                    {
                        TrackIndex = p.Track,
                        Type = p.Type,
                        Start = p.Start,
                        Duration = p.Frames,
                        Asset = p.Asset,
                        Speed = saved.Speed,
                        IsReversed = saved.IsReversed,
                        SourceIn = saved.SourceIn,
                        Look = saved.Look,
                        LinkId = linkId,
                        GroupId = groupId,
                    };
                    clips.Add(placed);
                    made[saved] = placed;
                    continue;
                }

                clips.Add(new TlClip
                {
                    TrackIndex = p.Track,
                    Type = p.Type,
                    Start = p.Start,
                    Duration = p.Frames,
                    Asset = p.Asset,
                    LinkId = linkId,
                    Effects = p.Asset is TextAsset styledText ? TextStyling.Seed(styledText, null) // the look of a text is its Text effect
                        : p.Type == ClipType.Particles && p.Asset is ImageAsset emitter ? ParticleStyling.SeedNew(emitter) // so is the look of a particle emitter: its Particles effect
                        : p.Type == ClipType.Custom && p.Asset is CustomAsset world ? CustomWorldStyling.SeedNew(world) // a world with real 3D content starts in the 3D scene (Transform > 3D on)
                        : null,
                });
            }

            if (clips.Count > 0)
            {
                // The outermost scope names the undo step
                using var _ = ChangeTracker.Track(label: "Add Assets");
                TimelineEditor.Clips.Add(clips);
                PlaceSavedTransitions(made);
                EnsureCameraForWorlds(clips); // same undo step
            }

            if (skipped > 0)
            {
                NotificationPortal.Instance.Show(new Notification
                {
                    Type = NotificationType.Warning,
                    Title = "Add to timeline",
                    Content = skipped == 1 ? "1 asset has no duration and was skipped." : $"{skipped} assets have no duration and were skipped.",
                    DurationMs = 6000,
                });
            }
        }
        catch (Exception ex)
        {
            CommandFailure.Report("Could not add assets to the timeline", ex);
        }
    }

    /// <summary>
    /// The transitions of the edited clips that were just placed: every transition of the snapshot whose clips all went onto the timeline is made again between
    /// their copies (see <paramref name="made"/>). Part of the undo step of the drop.
    /// </summary>
    /// <summary>
    /// A custom world with real 3D content lives in the 3D scene, and the Viewer only shows the 3D scene through a Camera clip (the Scene Viewer has its own free camera). So when such a world was just placed and no Camera clip
    /// overlaps it, a default Camera clip covering it goes on a new track above everything, so the person sees the world in the Viewer straight away. An existing Camera clip is never touched or duplicated.
    /// </summary>
    private static void EnsureCameraForWorlds(List<TlClip> placed)
    {
        var worlds = placed.Where(c => c.Type == ClipType.Custom && c.Asset is CustomAsset { Manifest.ProvidesWorld: true }).ToList();
        if (worlds.Count == 0)
            return;

        int from = worlds.Min(c => c.Start), to = worlds.Max(c => c.End);
        var all = TimelineEditor.Clips.GetAll();
        if (all.Any(c => c.Asset is PrimitiveAsset { Shape: PrimitiveShape.Camera } && c.Start < to && c.End > from))
            return;

        var used = AssetCore.Instance.GetProjectItems().Primitives.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string name = "Camera";
        for (int i = 2; used.Contains(name); i++)
            name = $"Camera {i}";
        var asset = new PrimitiveAsset { Name = name, Shape = PrimitiveShape.Camera };

        int top = 0;
        foreach (TlClip c in all)
            top = Math.Max(top, c.TrackIndex + 1);
        top = Math.Min(Math.Max(1, top), CoreLimits.TrackCount - 1);

        AssetCore.Instance.Add(asset);
        TimelineEditor.Clips.Add([new TlClip { TrackIndex = top, Type = ClipType.ThreeD, Start = from, Duration = Math.Max(1, to - from), Asset = asset }]);
    }

    private static void PlaceSavedTransitions(Dictionary<TlClip, TlClip> made)
    {
        if (made.Count == 0)
            return;

        var transitions = new List<Transition>();
        var touched = new HashSet<Track>();
        var seenTracks = new HashSet<Track>();
        foreach (TlClip saved in made.Keys)
        {
            if (saved.Track == null || !seenTracks.Add(saved.Track))
                continue;

            foreach (Transition tr in saved.Track.Transitions)
            {
                TlClip? left = null;
                TlClip? right = null;
                bool ok = (tr.ClipLeft == null || made.TryGetValue(tr.ClipLeft, out left))
                    && (tr.ClipRight == null || made.TryGetValue(tr.ClipRight, out right))
                    && (tr.ClipLeft != null || tr.ClipRight != null);
                if (!ok)
                    continue;

                // A clip that was overwritten by the drop's neighbours (or left out because its track is locked) takes its transition with it
                if ((left != null && !ClipOperations.IsClipAlive(left)) || (right != null && !ClipOperations.IsClipAlive(right)))
                    continue;

                if (tr.Type == TransitionType.Between && (left == null || right == null || left.Track != right.Track || left.End != right.Start))
                    continue;

                int leftDuration = left != null ? Math.Min(tr.LeftDuration, left.Duration) : 0;
                int rightDuration = right != null ? Math.Min(tr.RightDuration, right.Duration) : 0;
                if (leftDuration + rightDuration <= 0
                    || (tr.Type == TransitionType.Head && rightDuration <= 0)
                    || (tr.Type == TransitionType.Tail && leftDuration <= 0))
                    continue;

                transitions.Add(new Transition
                {
                    Asset = tr.Asset,
                    Type = tr.Type,
                    ClipLeft = left,
                    ClipRight = right,
                    LeftDuration = leftDuration,
                    RightDuration = rightDuration,
                    Settings = tr.Settings,
                });
                touched.Add((left ?? right)!.Track);
            }
        }

        if (transitions.Count == 0)
            return;

        TimelineEditor.Transitions.Add(transitions);
        foreach (Track track in touched)
            ClipOperations.UpdateTransitionsForTrack(track);
    }

    // =========================================================================
    // FILES DROPPED STRAIGHT ONTO THE TIMELINE
    // =========================================================================

    /// <summary>How long a drop waits for its files to be read (a quick ffprobe each) before it places what it has.</summary>
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Files (or folders) dropped from Explorer onto the timeline: imports the ones the project does not have yet and lays them end to end at
    /// <paramref name="frame"/> / <paramref name="track"/>, as one undo step like any other drop. The clips are placed as soon as the files have
    /// been READ (length and audio tracks known), NOT when their proxies are made: until then they play from the original file, and
    /// pick up proxy, thumbnails and waveform when the cache is complete (see <c>Core.CacheFinishedAfterUse</c>).
    /// A file that cannot be read is reported and left out; the others are still placed. Call on the UI thread.
    /// </summary>
    public static async Task ImportAndPlaceAsync(IReadOnlyList<string> droppedPaths, int frame, int track)
    {
        try
        {
            // 1. Files and the supported files inside folders, each once, in the order they were dropped
            var files = ExpandDroppedPaths(droppedPaths, out int unsupported, message => ShowOnUi(NotificationType.Warning, "Add to timeline", message));

            if (unsupported > 0)
                ShowOnUi(NotificationType.Warning, "Add to timeline", unsupported == 1 ? "1 file isn't a supported media type." : $"{unsupported} files aren't supported media types.");
            if (files.Count == 0)
                return;

            // 2. Files the project has already are placed as they are; the others are imported
            var core = AssetCore.Instance;
            var targets = new Dictionary<string, Asset?>(StringComparer.OrdinalIgnoreCase);
            var fresh = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string f in files)
            {
                Asset? existing = core.FindBySourcePath(f);
                targets[f] = existing;
                if (existing == null)
                    fresh.Add(f);
            }

            // What the import reports for the assets of this drop (progress snapshots can arrive from background threads)
            var gate = new object();
            var latest = new Dictionary<int, AssetProgressUpdate>();
            var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            // Call with the gate held
            bool Placeable(Asset asset) =>
                latest.TryGetValue(asset.Id, out var u)
                    ? u.Status == AssetStatus.Ready || (u.Status == AssetStatus.Processing && u.Usable)
                    : HasLength(asset);

            bool Failed(Asset asset) => latest.TryGetValue(asset.Id, out var u) && u.Status == AssetStatus.Failed;

            // Every imported file of the drop is decided: read (placeable) or failed
            bool AllDecided()
            {
                foreach (var (path, asset) in targets)
                {
                    if (!fresh.Contains(path))
                        continue;
                    if (asset == null || !(Placeable(asset) || Failed(asset)))
                        return false;
                }

                return true;
            }

            void OnProgress(AssetsProgressUpdate update)
            {
                lock (gate)
                {
                    foreach (var snapshot in update.AssetProgressUpdates)
                    {
                        string source = snapshot.Asset.SourcePath;
                        if (!fresh.Contains(source))
                            continue;

                        latest[snapshot.Asset.Id] = snapshot;
                        if (targets.TryGetValue(source, out var known) && known == null)
                            targets[source] = snapshot.Asset;
                    }

                    if (AllDecided())
                        settled.TrySetResult();
                }
            }

            Task? load = null;
            core.Progress += OnProgress;
            try
            {
                if (fresh.Count > 0)
                {
                    // Runs on after the clips are placed: the cache is made while they already play the originals
                    load = core.LoadMediaAsync([.. fresh], ReportImportFailures);
                    _ = load.ContinueWith(_ => settled.TrySetResult(), TaskScheduler.Default); // an import that ends (or fails) decides everything left
                }

                lock (gate)
                {
                    if (AllDecided())
                        settled.TrySetResult();
                }

                await Task.WhenAny(settled.Task, Task.Delay(ReadTimeout));
            }
            finally
            {
                core.Progress -= OnProgress;
                if (load != null)
                    _ = ObserveImportAsync(load);
            }

            // 3. Place what can be used, in the order it was dropped
            var placeable = new List<Asset>();
            var unread = new List<string>();
            var notReady = new List<string>();
            lock (gate)
            {
                foreach (string f in files)
                {
                    Asset? asset = targets[f];
                    if (asset != null && Placeable(asset))
                        placeable.Add(asset);
                    else if (asset != null && Failed(asset))
                        continue; // reported by the import
                    else if (fresh.Contains(f))
                        unread.Add(Path.GetFileName(f));
                    else
                        notReady.Add(asset?.Name ?? Path.GetFileName(f));
                }
            }

            if (unread.Count > 0)
                ShowOnUi(NotificationType.Warning, "Add to timeline", unread.Count == 1 ? $"'{unread[0]}' could not be read in time and was not added." : $"{unread.Count} files could not be read in time and were not added.");
            if (notReady.Count > 0)
                ShowOnUi(NotificationType.Information, "Add to timeline", notReady.Count == 1 ? $"'{notReady[0]}' is not ready to be placed yet." : $"{notReady.Count} files are not ready to be placed yet.");

            if (placeable.Count > 0)
                PlaceAt(placeable, frame, track);
        }
        catch (Exception ex)
        {
            CommandFailure.Report("Could not add the dropped files to the timeline", ex);
        }
    }

    /// <summary>
    /// The files of a drop from Explorer: the supported files themselves and the supported files inside dropped folders, each once, in the
    /// order they were dropped. <paramref name="unsupported"/> counts what was left out. Used by the drop and by its ghost preview, so both agree.
    /// </summary>
    internal static List<string> ExpandDroppedPaths(IReadOnlyList<string> droppedPaths, out int unsupported, Action<string>? folderProblem = null)
    {
        var files = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        unsupported = 0;
        foreach (string raw in droppedPaths)
        {
            string full;
            try
            {
                full = Path.GetFullPath(raw);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                unsupported++;
                continue;
            }

            if (Directory.Exists(full))
            {
                try
                {
                    var inside = Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories)
                        .Where(p => AssetCore.IsSupported(p) && !p.EndsWith(ModelImporter.ZipExtension, StringComparison.OrdinalIgnoreCase)) // zips inside a folder are not auto-imported as models
                        .OrderBy(p => p, StringComparer.OrdinalIgnoreCase);
                    foreach (string f in inside)
                    {
                        if (seen.Add(f))
                            files.Add(f);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    folderProblem?.Invoke($"Could not read folder: {ex.Message}");
                }
            }
            else if (File.Exists(full) && AssetCore.IsSupported(full))
            {
                if (seen.Add(full))
                    files.Add(full);
            }
            else
            {
                unsupported++;
            }
        }

        return files;
    }

    /// <summary>The asset knows its length (a still image has none and does not need one).</summary>
    private static bool HasLength(Asset asset) => asset switch
    {
        VideoAsset v => v.Metadata != null && v.Metadata.Duration > TimeSpan.Zero,
        AudioAsset a => a.Metadata != null && a.Metadata.Duration > TimeSpan.Zero,
        _ => true,
    };

    private static void ReportImportFailures(AssetsProgressUpdate update)
    {
        if (!update.Finished)
            return;

        foreach (var a in update.AssetProgressUpdates)
        {
            if (a.Status != AssetStatus.Failed)
                continue;

            string title = a.Asset is ModelAsset ? $"Could not add 3D model \"{a.Asset.Name}\"" : a.Asset.Name;
            string reason = a.ErrorMessage ?? "Processing failed.";
            if (a.Usable)
                reason += " The file may already be on the timeline: it plays from the original, without proxy, thumbnails or waveform.";
            ShowOnUi(NotificationType.Error, title, reason);
        }
    }

    /// <summary>The import runs for as long as the cache is made: this only makes sure its failure is not lost.</summary>
    private static async Task ObserveImportAsync(Task load)
    {
        try
        {
            await load;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ShowOnUi(NotificationType.Error, "Media load failed", ex.Message);
        }
    }

    private static void ShowOnUi(NotificationType type, string title, string content)
    {
        void Show() => NotificationPortal.Instance.Show(new Notification { Type = type, Title = title, Content = content, DurationMs = 8000 });

        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
            Show();
        else
            Avalonia.Threading.Dispatcher.UIThread.Post(Show);
    }

    private static int ToFrames(TimeSpan duration, double fps) =>
        duration <= TimeSpan.Zero ? 0 : Math.Max(1, (int)Math.Round(duration.TotalSeconds * fps));
}
