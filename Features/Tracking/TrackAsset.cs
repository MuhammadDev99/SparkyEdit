namespace SparkyEdit.Tracking;

using SparkyEdit.PlaybackPipeline.FrameScheduling;
using SparkyEdit.TimelinePanel.Core;
using System;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;

/// <summary>
/// Where the pictures behind a track come from: the video asset the point was tracked on, and which moment of that video each sample belongs to
/// (moment of sample n = <see cref="StartSeconds"/> + n * <see cref="SecondsPerFrame"/>; a reversed or sped up clip makes that step negative or bigger than one frame).
/// Worked out when the track is kept, so it still holds after the clip was trimmed, moved or deleted. Only used to SHOW the footage (Assets panel card, Track panel card).
/// </summary>
public readonly record struct TrackFootageInfo(int AssetId, double StartSeconds, double SecondsPerFrame, double FrameRate)
{
    /// <summary>The moment of the video (seconds into the file) that clip-local sample <paramref name="sample"/> shows.</summary>
    public double SecondsOf(int sample) => Math.Max(0.0, StartSeconds + sample * SecondsPerFrame);

    /// <summary>The footage of a clip as it is on the timeline now; null when the clip does not play a video file.</summary>
    public static TrackFootageInfo? FromClip(TlClip clip)
    {
        if (clip.Asset is not SparkyEdit.AssetPanel.VideoAsset video)
            return null;

        double fps = clip.Track?.Timeline?.FrameRate.ToFps() ?? 30.0;
        if (fps <= 0.0)
            fps = 30.0;

        double speed = clip.Speed > 0.0 ? clip.Speed : 1.0;
        double firstSourceFrame = ClipResolver.SourceFrameAt(clip, clip.Start); // the clip's first frame (a reversed clip starts at its last source frame)
        return new TrackFootageInfo(video.Id, Math.Max(0.0, firstSourceFrame / fps), (clip.IsReversed ? -speed : speed) / fps, fps);
    }
}

/// <summary>
/// A finished track kept in the project (the Track panel's library): the samples of ONE point followed through ONE video clip, ready to be dropped on other clips like an effect
/// (see <see cref="TrackLinks"/>). Copied out of the <see cref="PointTrack"/> that was analysed, so a new analysis never changes a track that clips already use.
/// Samples are per CLIP-LOCAL frame of the tracked clip (index 0 = the first frame of that clip on the timeline), in pixels of the source picture, Y down (see <see cref="PointTrack"/>).
/// Only the name changes after creation; everything else is read only.
/// </summary>
public sealed class TrackAsset
{
    public TrackAsset(int id, string name, int sourceClipId, int sourceWidth, int sourceHeight, int patchSize, float[] x, float[] y, SampleState[] state, TrackFootageInfo? footage = null, float[]? x2 = null, float[]? y2 = null, CameraPath? camera = null)
    {
        if (x.Length != y.Length || x.Length != state.Length)
            throw new ArgumentException("The samples of a track must all have the same length.");
        if ((x2 == null) != (y2 == null) || (x2 != null && (x2.Length != x.Length || y2!.Length != x.Length)))
            throw new ArgumentException("The second point of a track must have the same number of samples as the first.");

        Id = id;
        Name = name;
        SourceClipId = sourceClipId;
        SourceWidth = Math.Max(1, sourceWidth);
        SourceHeight = Math.Max(1, sourceHeight);
        PatchSize = patchSize;
        X = x;
        Y = y;
        State = state;
        Footage = footage;
        X2 = x2;
        Y2 = y2;
        if (camera != null && camera.FrameCount != x.Length)
            throw new ArgumentException("The camera path of a track must have the same number of frames as its samples.");
        Camera = camera;

        int first = -1, last = -1, good = 0;
        for (int i = 0; i < state.Length; i++)
        {
            if (state[i] != SampleState.Good)
                continue;
            if (first < 0)
                first = i;
            last = i;
            good++;
        }
        FirstGood = first;
        LastGood = last;
        GoodFrames = good;
    }

    /// <summary>A copy of a finished analysis, as a library item.</summary>
    public static TrackAsset From(int id, string name, PointTrack track, int patchSize, TrackFootageInfo? footage = null)
        => new(id, name, track.ClipId, track.SourceWidth, track.SourceHeight, patchSize, (float[])track.X.Clone(), (float[])track.Y.Clone(), (SampleState[])track.State.Clone(), footage);

    /// <summary>
    /// A copy of two finished analyses of the SAME clip, as ONE library item (a two point track: the middle of the two points moves the clip, the turn of the line between them rotates it,
    /// the change of their distance scales it). <paramref name="a"/> is the first point (X / Y), <paramref name="b"/> the second (X2 / Y2). A frame only counts as found (<see cref="SampleState.Good"/>)
    /// when BOTH points were found on it, so everything that reads <see cref="State"/> (the cards, the offsets) keeps working unchanged.
    /// </summary>
    public static TrackAsset FromPair(int id, string name, PointTrack a, PointTrack b, int patchSize, TrackFootageInfo? footage = null)
    {
        if (a.ClipId != b.ClipId || a.FrameCount != b.FrameCount || a.SourceWidth != b.SourceWidth || a.SourceHeight != b.SourceHeight)
            throw new ArgumentException("Both points must be tracked on the same clip.");

        var state = new SampleState[a.FrameCount];
        for (int i = 0; i < state.Length; i++)
        {
            SampleState sa = a.State[i], sb = b.State[i];
            state[i] = sa == SampleState.Good && sb == SampleState.Good ? SampleState.Good
                : sa == SampleState.None || sb == SampleState.None ? SampleState.None
                : SampleState.Lost;
        }
        return new TrackAsset(id, name, a.ClipId, a.SourceWidth, a.SourceHeight, patchSize, (float[])a.X.Clone(), (float[])a.Y.Clone(), state, footage, (float[])b.X.Clone(), (float[])b.Y.Clone());
    }

    /// <summary>
    /// A camera track (null for a point track): the solved camera of the video, one camera per frame. <see cref="X"/> / <see cref="Y"/> then hold where the origin of the solved world (the spot of the ground in the middle
    /// of the first frame) is seen on every frame, so the card, the preview and a flat clip dropped on it behave like a one point track; a 3D object dropped on it is seen through the solved camera instead (see <see cref="CameraLinks"/>).
    /// </summary>
    public CameraPath? Camera { get; }

    public bool IsCamera => Camera != null;

    /// <summary>A copy of a camera solve, as a library item.</summary>
    public static TrackAsset FromCamera(int id, string name, int sourceClipId, CameraSolution solution, TrackFootageInfo? footage = null)
    {
        int n = Math.Max(1, solution.FrameCount);
        double w = Math.Max(1, solution.Width), h = Math.Max(1, solution.Height);
        double focal = h / 2.0 / Math.Tan(Math.Clamp(solution.VerticalFovDegrees, 1.0, 170.0) * Math.PI / 360.0);
        double cx = (w - 1.0) / 2.0, cy = (h - 1.0) / 2.0;

        var x = new float[n];
        var y = new float[n];
        var state = new SampleState[n];
        var r = new double[n * 9];
        var t = new double[n * 3];
        for (int i = 0; i < n; i++)
        {
            x[i] = (float)cx;
            y[i] = (float)cy;
            if (i >= solution.Solved.Length || !solution.Solved[i])
                continue;

            Array.Copy(solution.R, i * 9, r, i * 9, 9);
            Array.Copy(solution.T, i * 3, t, i * 3, 3);

            // where the origin of the solved world lands in the picture: Xcamera = R * 0 + t = t
            double tz = t[i * 3 + 2];
            if (tz > 1e-3)
            {
                x[i] = (float)(cx + focal * t[i * 3] / tz);
                y[i] = (float)(cy + focal * t[i * 3 + 1] / tz);
                state[i] = float.IsFinite(x[i]) && float.IsFinite(y[i]) ? SampleState.Good : SampleState.Lost;
                if (state[i] != SampleState.Good)
                {
                    x[i] = (float)cx;
                    y[i] = (float)cy;
                }
            }
            else
            {
                state[i] = SampleState.Lost;   // the camera has the origin behind it
            }
        }

        var path = new CameraPath(solution.VerticalFovDegrees, solution.Width, solution.Height, solution.CameraHeight, solution.HasGround, solution.Rms, r, t, solution.Points, solution.Observations, solution.Shades, solution.Ground);
        return new TrackAsset(id, name, sourceClipId, solution.Width, solution.Height, 0, x, y, state, footage, null, null, path);
    }

    /// <summary>Stable within a project (saved). Clips that carry the track remember it by this number.</summary>
    public int Id { get; }

    public string Name { get; internal set; }

    /// <summary>The clip the point was tracked on (the Tracking effect of a clip follows that clip's timing when Match Source Video is on).</summary>
    public int SourceClipId { get; private set; }

    /// <summary>The clip the track belongs to changed (the video was nested into a sequence: it is a new clip there). Use <see cref="TrackLibrary.Retarget"/>.</summary>
    internal void RetargetClip(int clipId) => SourceClipId = clipId;

    public int SourceWidth { get; }
    public int SourceHeight { get; }

    /// <summary>Side of the patch the tracker followed, in picture pixels (only shown).</summary>
    public int PatchSize { get; }

    public float[] X { get; }
    public float[] Y { get; }

    /// <summary>The second point of a two point track (same frames, same units as <see cref="X"/> / <see cref="Y"/>); null for a track of one point.</summary>
    public float[]? X2 { get; }
    public float[]? Y2 { get; }

    /// <summary>True for a two point track: the clip can also follow the rotation and the scale of what was tracked.</summary>
    public bool IsPair => X2 != null && Y2 != null;

    /// <summary>Per frame. For a two point track a frame is Good only when both points were found on it.</summary>
    public SampleState[] State { get; }

    public int FrameCount => X.Length;

    /// <summary>The video the point was followed through (null for a track kept before this was remembered; the card then looks for the source clip on the timeline).</summary>
    public TrackFootageInfo? Footage { get; }

    /// <summary>Length of the tracked range as time, for the Duration column of the Assets panel.</summary>
    public double Seconds => FrameCount / (Footage is { FrameRate: > 0.0 } footage ? footage.FrameRate : 30.0);

    /// <summary>First / last clip-local frame where the point was found; -1 when it never was.</summary>
    public int FirstGood { get; }
    public int LastGood { get; }
    public int GoodFrames { get; }
}
