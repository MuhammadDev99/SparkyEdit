namespace SparkyEdit.TimelinePanel.Core;

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

public partial class TimelineOperations : ITimelineOperations
{
    private static readonly List<Timeline> timelines = [];

    /// <summary>The timeline the operations act on by default (held by <see cref="TimelineContext"/>); throws when none is open.</summary>
    public static Timeline ActiveTimeline => TimelineContext.Instance.ActiveTimeline ?? throw TimelineErrors.NoActiveTimeline();

    /// <summary>Active timeline or null. For callers that must not throw when none is open.</summary>
    internal static Timeline? ActiveTimelineOrNull => TimelineContext.Instance.ActiveTimeline;

    public Timeline GetActive() => ActiveTimeline;

    public void SetActive(Timeline timeline)
    {
        Add(timeline);
        TimelineContext.Instance.ActiveTimeline = timeline;
    }

    public void Add(Timeline timeline)
    {
        if (!timelines.Contains(timeline))
        {
            timelines.Add(timeline);
        }
    }

    public void Delete(Timeline timeline) { }

    /// <summary>Replaces every timeline (project open / new project) and makes <paramref name="active"/> the one the operations act on.</summary>
    public void ReplaceAll(IReadOnlyList<Timeline> newTimelines, Timeline active)
    {
        ArgumentNullException.ThrowIfNull(newTimelines);
        ArgumentNullException.ThrowIfNull(active);

        ClipOperations.RetiredLinkedTimelines.Clear(); // those belonged to the project that is being replaced
        timelines.Clear();
        timelines.AddRange(newTimelines);
        if (!timelines.Contains(active))
            timelines.Add(active);
        TimelineContext.Instance.ActiveTimeline = active;
    }

    public IReadOnlyList<Timeline> GetAll() => [.. timelines];

    public void SetPlayhead(int frame)
    {
        using var _ = ChangeTracker.Track();
        Timeline target = ActiveTimeline;
        int clamped = Math.Max(0, frame);
        if (target.PlayheadPosition != clamped)
        {
            target.PlayheadPosition = clamped;
        }
    }

    public void StepForward(int frames = 1)
    {
        SetPlayhead(ActiveTimeline.PlayheadPosition + frames);
    }

    public void StepBackward(int frames = 1)
    {
        SetPlayhead(ActiveTimeline.PlayheadPosition - frames);
    }

    public void GoToStart()
    {
        SetPlayhead(0);
    }

    public void GoToEnd()
    {
        int? lastFrame = GetLastClipFrame();
        SetPlayhead(lastFrame ?? 0);
    }

    /// <summary>
    /// Sets the work-area In point. An In point at or after the current Out point replaces it (the Out point is
    /// cleared), so the range is never empty or inverted. Out is exclusive: the area covers [In, Out).
    /// </summary>
    public void SetIn(int frame, Timeline? timeline = null)
    {
        Timeline target = timeline ?? ActiveTimeline;
        if (frame < 0 || frame > Limits.TimelineMaxFrames)
            throw TimelineErrors.FrameOutOfRange(frame);

        int? newOut = target.WorkAreaOut is int o && o <= frame ? null : target.WorkAreaOut;
        if (target.WorkAreaIn == frame && newOut == target.WorkAreaOut)
            return;

        using var _ = ChangeTracker.Track(target, "Mark In");
        target.WorkAreaIn = frame;
        target.WorkAreaOut = newOut;
    }

    /// <summary>Sets the work-area Out point (exclusive). An Out point at or before the current In point clears the In point.</summary>
    public void SetOut(int frame, Timeline? timeline = null)
    {
        Timeline target = timeline ?? ActiveTimeline;
        if (frame < 1 || frame > Limits.TimelineMaxFrames)
            throw TimelineErrors.FrameOutOfRange(frame);

        int? newIn = target.WorkAreaIn is int i && i >= frame ? null : target.WorkAreaIn;
        if (target.WorkAreaOut == frame && newIn == target.WorkAreaIn)
            return;

        using var _ = ChangeTracker.Track(target, "Mark Out");
        target.WorkAreaOut = frame;
        target.WorkAreaIn = newIn;
    }

    public void SetInAtPlayhead()
    {
        SetIn(ActiveTimeline.PlayheadPosition);
    }

    public void SetOutAtPlayhead()
    {
        SetOut(ActiveTimeline.PlayheadPosition);
    }

    /// <summary>Sets In / Out around the selected clips: In = earliest start, Out = latest end.</summary>
    public void SetInOutSelectedClips()
    {
        Timeline target = ActiveTimeline;

        int start = int.MaxValue;
        int end = int.MinValue;
        foreach (Clip clip in target.Clips)
        {
            if (clip.SelectType == ClipSelectType.None)
                continue;

            if (clip.Start < start)
                start = clip.Start;
            if (clip.End > end)
                end = clip.End;
        }

        // Also covers "nothing selected" (start stays int.MaxValue, end stays int.MinValue)
        if (end <= start)
            throw TimelineErrors.NoClipsSelected();

        if (target.WorkAreaIn == start && target.WorkAreaOut == end)
            return;

        using var _ = ChangeTracker.Track(target, "Mark Selection");
        target.WorkAreaIn = start;
        target.WorkAreaOut = end;
    }

    public void ClearIn(Timeline? timeline = null)
    {
        Timeline target = timeline ?? ActiveTimeline;
        if (target.WorkAreaIn == null)
            return;

        using var _ = ChangeTracker.Track(target, "Clear In");
        target.WorkAreaIn = null;
    }

    public void ClearOut(Timeline? timeline = null)
    {
        Timeline target = timeline ?? ActiveTimeline;
        if (target.WorkAreaOut == null)
            return;

        using var _ = ChangeTracker.Track(target, "Clear Out");
        target.WorkAreaOut = null;
    }

    public void ClearInOut(Timeline? timeline = null)
    {
        Timeline target = timeline ?? ActiveTimeline;
        if (target.WorkAreaIn == null && target.WorkAreaOut == null)
            return;

        using var _ = ChangeTracker.Track(target, "Clear In and Out");
        target.WorkAreaIn = null;
        target.WorkAreaOut = null;
    }

    /// <summary>
    /// Removes the work area (In to Out) from the targeted, unlocked tracks and leaves a gap of the same length.
    /// The In / Out points and the playhead stay where they are.
    /// </summary>
    public void Lift() => RemoveWorkArea(ripple: false, label: "Lift");

    /// <summary>
    /// Removes the work area (In to Out) from the targeted, unlocked tracks and closes the hole: what lies behind it
    /// moves left, and sync-locked tracks that are not targeted ripple along. The In / Out points and the playhead stay.
    /// </summary>
    public void Extract() => RemoveWorkArea(ripple: true, label: "Extract");

    private void RemoveWorkArea(bool ripple, string label)
    {
        Timeline target = ActiveTimeline;
        if (target.WorkAreaIn is not int start || target.WorkAreaOut is not int end || end <= start)
            throw TimelineErrors.NoWorkArea();

        ClipOperations.RemoveRange(target, start, end, ripple, label);
    }

    /// <summary>Renames a timeline (the active one when none is given) and refreshes the tab strip. A name is never empty.</summary>
    public void SetName(string name, Timeline? timeline = null)
    {
        Timeline target = timeline ?? ActiveTimeline;
        if (string.IsNullOrWhiteSpace(name) || target.Name == name)
            return;

        target.Name = name;
        TimelineContext.Instance.RefreshTabs?.Invoke();
    }

    public void SetFrameRate(FrameRate frameRate, Timeline? timeline = null)
    {
        Timeline target = timeline ?? ActiveTimeline;
        SetSettings(target.Width, target.Height, frameRate, target);
    }

    public void SetSettings(int width, int height, FrameRate frameRate, Timeline? timeline = null)
    {
        Timeline target = timeline ?? ActiveTimeline;
        int w = Math.Clamp((width + 1) / 2 * 2, 16, 8192);
        int h = Math.Clamp((height + 1) / 2 * 2, 16, 8192);
        if (target.Width == w && target.Height == h && target.FrameRate == frameRate)
            return;

        using var _ = ChangeTracker.Track(target, "Sequence Settings");
        double oldFps = target.FrameRate.ToFps();
        double newFps = frameRate.ToFps();

        target.Width = w;
        target.Height = h;
        target.FrameRate = frameRate;

        if (Math.Abs(newFps - oldFps) > 1e-6 && oldFps > 0.0 && newFps > 0.0)
        {
            double ratio = newFps / oldFps;
            target.PlayheadPosition = Math.Max(0, (int)Math.Round(target.PlayheadPosition * ratio));
            if (target.WorkAreaIn is int wi)
                target.WorkAreaIn = Math.Max(0, (int)Math.Round(wi * ratio));
            if (target.WorkAreaOut is int wo)
                target.WorkAreaOut = Math.Max(0, (int)Math.Round(wo * ratio));

            for (int m = 0; m < target.Markers.Count; m++)
            {
                Marker mk = target.Markers[m];
                mk.Start = Math.Max(0, (int)Math.Round(mk.Start * ratio));
            }

            foreach (Track tr in target.Tracks)
            {
                foreach (Clip clip in tr.Clips)
                {
                    clip.Start = Math.Max(0, (int)Math.Round(clip.Start * ratio));
                    clip.Duration = Math.Max(1, (int)Math.Round(clip.Duration * ratio));
                    clip.SourceIn = Math.Max(0, (int)Math.Round(clip.SourceIn * ratio));
                    if (clip.Effects != null)
                        clip.Effects = RescaleEffects(clip.Effects, ratio);
                }
            }
        }
    }

    private static ClipEffects RescaleEffects(ClipEffects effects, double ratio)
    {
        var items = new List<EffectInstance>(effects.Items.Count);
        foreach (EffectInstance inst in effects.Items)
        {
            bool isRamp = string.Equals(inst.Ref.DefId, ClipEffects.SpeedRampDefId, StringComparison.Ordinal);
            var entries = new List<ParamEntry>(inst.Entries.Count);
            foreach (ParamEntry entry in inst.Entries)
            {
                ParamValue stat = entry.Static;
                if (isRamp && string.Equals(entry.Key, SpeedRamp.SourceSpanKey, StringComparison.Ordinal) && stat.X >= 1.0)
                    stat = new ParamValue(Math.Max(1.0, Math.Round(stat.X * ratio)));

                KeyframeTrack? track = entry.Track;
                if (track != null && track.Keys.Count > 0)
                {
                    var scaledKeys = new List<Keyframe>(track.Keys.Count);
                    foreach (Keyframe k in track.Keys)
                        scaledKeys.Add(k with { Frame = Math.Max(0, (int)Math.Round(k.Frame * ratio)) });
                    track = new KeyframeTrack(scaledKeys);
                }

                entries.Add(new ParamEntry(entry.Key, stat, track, entry.KeysOn));
            }
            items.Add(new EffectInstance(inst.Ref, inst.Enabled, entries));
        }
        return new ClipEffects(items);
    }

    public int GetDuration(Timeline? timeline = null) => GetLastClipFrame(timeline) ?? 0;

    public int? GetLastClipFrame(Timeline? timeline = null)
    {
        Timeline target = timeline ?? ActiveTimeline;
        ReadOnlySpan<Track> tracks = CollectionsMarshal.AsSpan(target.Tracks);

        int maxFrame = 0;
        bool hasClips = false;

        for (int i = 0; i < tracks.Length; i++)
        {
            List<Clip> clips = tracks[i].Clips;
            int count = clips.Count;
            if (count == 0)
                continue;

            int end = clips[count - 1].End;

            if (!hasClips || end > maxFrame)
            {
                maxFrame = end;
                hasClips = true;
            }
        }

        return hasClips ? maxFrame : null;
    }
}
