namespace SparkyEdit.TimelinePanel.Features;

using SparkyEdit.AssetPanel;
using SparkyEdit.Features;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Linq;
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

    /// <summary>One clip a drop would create. <see cref="Group"/> ties a video to its audio (-1 = not linked).</summary>
    public readonly record struct PlannedClip(int Track, ClipType Type, int Start, int Frames, Asset Asset, int Group);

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
                _ => 0,
            };
            audioLanes = Math.Max(audioLanes, lanes);
        }
        // Without a hovered track (shortcut): T1 audio / T2 video for the usual single audio track.
        // With one (drop): video and stills go on the hovered track, their audio directly below it; audio-only assets go
        // on the hovered track when nothing else is dropped, otherwise right under the video lane.
        bool hasVisual = assets.Any(a => a is VideoAsset or ImageAsset or SequenceAsset or PrimitiveAsset or ModelAsset);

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
                    plan.Add(new PlannedClip(videoTrack, ClipType.Image, cursor, frames, img, -1));
                    break;
                }

                case SequenceAsset seq:
                {
                    // A sequence cannot play inside itself (directly or through sequences nested in it)
                    frames = seq.DurationFrames;
                    if (frames <= 0 || seq.Contains(timeline)) { skipped++; continue; }

                    plan.Add(new PlannedClip(videoTrack, ClipType.Sequence, cursor, frames, seq, -1));
                    break;
                }

                case PrimitiveAsset or ModelAsset:
                {
                    frames = Math.Max(1, (int)Math.Round(fps * StillSeconds));
                    plan.Add(new PlannedClip(videoTrack, ClipType.ThreeD, cursor, frames, asset, -1));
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
            var clips = new List<TlClip>();
            foreach (var p in plan)
            {
                int? linkId = null;
                if (p.Group >= 0)
                {
                    if (!linkIds.TryGetValue(p.Group, out int id))
                        linkIds[p.Group] = id = TlClip.GenerateNextId();
                    linkId = id;
                }

                clips.Add(new TlClip
                {
                    TrackIndex = p.Track,
                    Type = p.Type,
                    Start = p.Start,
                    Duration = p.Frames,
                    Asset = p.Asset,
                    LinkId = linkId,
                });
            }

            if (clips.Count > 0)
            {
                // The outermost scope names the undo step
                using var _ = ChangeTracker.Track(label: "Add Assets");
                TimelineEditor.Clips.Add(clips);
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

    private static int ToFrames(TimeSpan duration, double fps) =>
        duration <= TimeSpan.Zero ? 0 : Math.Max(1, (int)Math.Round(duration.TotalSeconds * fps));
}
