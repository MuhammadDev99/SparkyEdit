namespace SparkyEdit.TimelinePanel.Core;

using SparkyEdit.AssetPanel;
using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// Builds synced multi-angle <see cref="SequenceAsset"/>s and performs live-cut angle switching.
/// </summary>
internal static class MulticamOps
{
    public static SequenceAsset CreateMulticamSequence(
        string name,
        IReadOnlyList<(Asset Asset, int DurationFrames, int OffsetFrames)> angles,
        FrameRate fps = FrameRate.Fps30,
        int width = 1920,
        int height = 1080)
    {
        if (angles.Count == 0)
            throw new ArgumentException("At least one angle is required.", nameof(angles));

        var timeline = new Timeline
        {
            Name = name,
            FrameRate = fps,
            Width = width,
            Height = height,
        };

        for (int i = 0; i < angles.Count; i++)
        {
            (Asset asset, int dur, int offset) = angles[i];
            Track track = timeline.EnsureTrackExists(i);
            track.IsEnabled = i == 0;

            ClipType type = asset.Type switch
            {
                AssetType.Audio => ClipType.Audio,
                AssetType.Image => ClipType.Image,
                _ => ClipType.Video,
            };

            var clip = new Clip
            {
                Type = type,
                Asset = asset,
                Track = track,
                Start = Math.Max(0, offset),
                Duration = Math.Max(1, dur),
                IsEnabled = i == 0,
            };
            track.Clips.Add(clip);
        }

        return new SequenceAsset
        {
            Name = name,
            Timeline = timeline,
        };
    }

    public static void SwitchAngle(Timeline multicamTimeline, int frame, int activeTrackIndex)
    {
        ArgumentNullException.ThrowIfNull(multicamTimeline);
        if (activeTrackIndex < 0 || activeTrackIndex >= multicamTimeline.Tracks.Count)
            throw new ArgumentOutOfRangeException(nameof(activeTrackIndex));

        using var _ = ChangeTracker.Track(timeline: multicamTimeline, label: "Switch Multicam Angle");

        foreach (Track track in multicamTimeline.Tracks)
        {
            if (track.IsLocked)
                continue;

            bool enable = track.Index == activeTrackIndex;
            track.IsEnabled = true; // per-clip IsEnabled controls the cut at this frame

            Clip? spanning = track.Clips.FirstOrDefault(c => c.Start < frame && c.End > frame);
            if (spanning != null)
            {
                int leftDur = frame - spanning.Start;
                int rightDur = spanning.End - frame;
                bool wasEnabled = spanning.IsEnabled;

                spanning.Duration = leftDur;
                spanning.IsEnabled = wasEnabled;

                var right = new Clip
                {
                    Type = spanning.Type,
                    Asset = spanning.Asset,
                    Track = track,
                    Start = frame,
                    Duration = rightDur,
                    SourceIn = spanning.SourceIn + leftDur,
                    Speed = spanning.Speed,
                    IsReversed = spanning.IsReversed,
                    IsEnabled = enable,
                };
                track.Clips.Add(right);
            }
            else
            {
                foreach (Clip c in track.Clips.Where(c => c.Start >= frame))
                    c.IsEnabled = enable;
            }
        }
    }
}
