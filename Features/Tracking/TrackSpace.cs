namespace SparkyEdit.Tracking;

using SparkyEdit.AssetPanel;
using SparkyEdit.PlaybackPipeline.FrameScheduling;
using SparkyEdit.TimelinePanel.Core;
using System;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;

/// <summary>
/// Moments of a video FILE (source seconds) against frames of a CLIP that shows it. Markers and tracks belong to the video: a clip only shows part of it (trim, speed, reverse),
/// so every clip of the same file finds a marker, and a sample of a track, through the source time.
/// </summary>
internal static class TrackSpace
{
    /// <summary>Both are video clips of the same file.</summary>
    public static bool SameVideo(TlClip a, TlClip b)
    {
        if (a.Type != ClipType.Video || b.Type != ClipType.Video)
            return false;
        if (ReferenceEquals(a.Asset, b.Asset))
            return true;
        return a.Asset is VideoAsset va && b.Asset is VideoAsset vb
            && !string.IsNullOrEmpty(va.SourcePath) && string.Equals(va.SourcePath, vb.SourcePath, StringComparison.OrdinalIgnoreCase);
    }

    private static double TimelineFps(TlClip clip)
    {
        double fps = clip.Track?.Timeline is Timeline timeline ? timeline.FrameRate.ToFps() : 30.0;
        return fps > 0.0 ? fps : 30.0;
    }

    /// <summary>One frame of the video file in seconds (the clip's own frame rate when the file does not say).</summary>
    private static double VideoPeriod(TlClip clip)
    {
        double fps = clip.Asset is VideoAsset { Metadata: { } m } && m.FrameRate > 0.0 ? m.FrameRate : TimelineFps(clip);
        return 1.0 / fps;
    }

    /// <summary>The moment of the video file shown by clip-local frame <paramref name="localFrame"/> (0 = the first frame of the clip on the timeline).</summary>
    public static double SecondsAt(TlClip clip, int localFrame)
    {
        TimeSpan duration = clip.Asset is VideoAsset { Metadata: { } m } ? m.Duration : TimeSpan.Zero;
        return ClipResolver.SourceSecondsAt(clip, clip.Start + localFrame, TimelineFps(clip), duration);
    }

    /// <summary>The clip-local frame that shows the moment <paramref name="seconds"/> of the video file; null when the clip does not reach it (it is trimmed away).</summary>
    public static int? FrameAt(TlClip clip, double seconds)
    {
        int n = clip.Duration;
        if (n <= 0)
            return null;

        double first = SecondsAt(clip, 0), last = SecondsAt(clip, n - 1);
        bool ascending = last >= first;
        double period = VideoPeriod(clip);
        if (seconds < Math.Min(first, last) - period || seconds > Math.Max(first, last) + period)
            return null;

        // the first frame whose moment is at or after the wanted one (the other way round for a reversed clip)
        int lo = 0, hi = n - 1;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            double s = SecondsAt(clip, mid);
            if (ascending ? s < seconds : s > seconds)
                lo = mid + 1;
            else
                hi = mid;
        }

        int best = lo;
        if (lo > 0 && Math.Abs(SecondsAt(clip, lo - 1) - seconds) < Math.Abs(SecondsAt(clip, lo) - seconds))
            best = lo - 1;
        return best;
    }

    /// <summary>Index of the entry of the sorted array <paramref name="values"/> nearest to <paramref name="wanted"/>.</summary>
    private static int Nearest(double[] values, bool ascending, double wanted)
    {
        int lo = 0, hi = values.Length - 1;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (ascending ? values[mid] < wanted : values[mid] > wanted)
                lo = mid + 1;
            else
                hi = mid;
        }
        if (lo > 0 && Math.Abs(values[lo - 1] - wanted) < Math.Abs(values[lo] - wanted))
            return lo - 1;
        return lo;
    }

    /// <summary>
    /// The track as the clip sees it: one sample per clip-local frame (what baking, saving and the viewer use). A track made on this very clip is returned as it is; a track of
    /// the whole video, or of another clip of the same file, is resampled through the source time (frames the track does not reach stay "not analysed").
    /// </summary>
    public static PointTrack ViewFor(PointTrack raw, TlClip clip)
    {
        int n = Math.Max(1, clip.Duration);
        if (raw.ClipLocal && raw.ClipId == clip.Id && raw.FrameCount == n)
            return raw;

        double[]? times = raw.SourceSeconds;
        if (times == null || times.Length != raw.FrameCount || times.Length == 0)
            return raw;

        var secs = new double[n];
        for (int i = 0; i < n; i++)
            secs[i] = SecondsAt(clip, i);

        bool ascending = times[^1] >= times[0];
        double tolerance = Math.Max(0.6 * raw.SourcePeriod, 0.001);
        int start = FrameAt(clip, times[Math.Clamp(raw.StartFrame, 0, times.Length - 1)]) ?? 0;

        var view = new PointTrack(clip.Id, n, raw.SourceWidth, raw.SourceHeight, start, raw.StartX, raw.StartY);
        for (int i = 0; i < n; i++)
        {
            int j = Nearest(times, ascending, secs[i]);
            if (Math.Abs(times[j] - secs[i]) > tolerance || raw.State[j] == SampleState.None)
                continue;
            view.X[i] = raw.X[j];
            view.Y[i] = raw.Y[j];
            view.Confidence[i] = raw.Confidence[j];
            view.State[i] = raw.State[j];
        }

        view.Init = raw.Init;
        view.ForwardEnd = raw.ForwardEnd;
        view.BackwardEnd = raw.BackwardEnd;
        view.SourceSeconds = secs;
        view.SourcePeriod = raw.SourcePeriod;
        view.ClipLocal = true;
        view.Finish();
        return view;
    }
}
