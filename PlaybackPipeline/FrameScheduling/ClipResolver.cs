namespace SparkyEdit.PlaybackPipeline.FrameScheduling;

using SparkyEdit.AssetPanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;

/// <summary>A clip that is visible at a timeline frame: a video clip (moment of the file to show) or an image clip (SourceSeconds = 0).</summary>
/// <summary>
/// <paramref name="Parents"/> lists the sequence clips this layer is nested in, outermost first, each with the frame of ITS timeline at which it was
/// evaluated (needed to read the sequence clip's own keyframes). Null for a clip directly on the timeline being resolved.
/// </summary>
public readonly record struct ResolvedLayer(Clip Clip, Asset Asset, double SourceSeconds, IReadOnlyList<ParentClip>? Parents = null);

/// <summary>A sequence clip that contains a resolved layer, and the frame (in the timeline that holds the sequence clip) it was evaluated at.</summary>
public readonly record struct ParentClip(Clip Clip, int Frame);

/// <summary>What the resolver found at one frame.</summary>
public sealed class ResolveResult
{
    /// <summary>Visible video / image clips, topmost first (a higher track number is on top). Clips inside nested sequences are included, at the place of their sequence clip.</summary>
    public List<ResolvedLayer> Layers { get; } = [];

    /// <summary>Visible clips that cannot be shown yet (text, 3D, vector, adjustment...), topmost first.</summary>
    public List<Clip> Unsupported { get; } = [];

    /// <summary>
    /// Visible light clips (a Sun or Light asset on the timeline). They are not layers (nothing is drawn for them, so no decoder / picture belongs to them):
    /// <see cref="SparkyEdit.PlaybackPipeline.SceneComposition.SceneBuilder"/> turns them into the lights of the scene.
    /// </summary>
    public List<ResolvedLayer> Lights { get; } = [];

    /// <summary>Adds what decides the lighting (which light clips, their effects) to a signature hash.</summary>
    public void HashLightsInto(ref HashCode hash)
    {
        hash.Add(Lights.Count);
        hash.Add(SparkyEdit.PlaybackPipeline.SceneComposition.SceneSettings.Version); // the lighting options of the Scene Settings window
        foreach (ResolvedLayer light in Lights)
        {
            hash.Add(light.Clip);
            hash.Add(light.Clip.Effects?.ContentHash ?? 0);
            if (light.Parents != null)
            {
                foreach (ParentClip parent in light.Parents)
                {
                    hash.Add(parent.Clip);
                    hash.Add(parent.Clip.Effects?.ContentHash ?? 0);
                }
            }
        }
    }

    public ResolvedLayer? Top => Layers.Count > 0 ? Layers[0] : null;
}

/// <summary>
/// Works out which clips are visible at the playhead and which moment of the source file each one shows.
/// Pure logic (no decoder, no UI), so it is cheap to call on every scrub. Must run on the UI thread (it reads the editor's lists).
/// </summary>
public static class ClipResolver
{
    private const int MaxNesting = 8;

    /// <summary>
    /// Position inside the source, in timeline frames, that <paramref name="clip"/> shows at <paramref name="frame"/>.
    /// Speed and SourceIn are stored in timeline frames (SourceDuration = Duration * Speed), so no frame rate conversion happens here.
    /// A reversed clip plays the range SourceIn..SourceOut backwards: its first frame shows the last source frame.
    /// For a sequence clip the "source" is the nested timeline, so this is a frame of that timeline.
    /// </summary>
    public static double SourceFrameAt(Clip clip, int frame)
    {
        double speed = clip.Speed > 0.0 ? clip.Speed : 1.0;
        int offset = Math.Clamp(frame - clip.Start, 0, Math.Max(0, clip.Duration - 1));

        return clip.IsReversed
            ? clip.SourceIn + (clip.Duration - 1 - offset) * speed
            : clip.SourceIn + offset * speed;
    }

    /// <summary>Same as <see cref="SourceFrameAt"/> but in seconds of the media file, kept inside the file when its length is known.</summary>
    public static double SourceSecondsAt(Clip clip, int frame, double timelineFps, TimeSpan assetDuration)
    {
        if (timelineFps <= 0.0)
            timelineFps = 30.0;

        double seconds = Math.Max(0.0, SourceFrameAt(clip, frame) / timelineFps);

        if (assetDuration > TimeSpan.Zero)
            seconds = Math.Min(seconds, Math.Max(0.0, assetDuration.TotalSeconds - 0.001));

        return seconds;
    }

    public static bool IsVisibleAt(Clip clip, int frame)
    {
        return clip.IsEnabled && frame >= clip.Start && frame < clip.End;
    }

    public static ResolveResult Resolve(Timeline timeline, int frame)
    {
        ResolveResult result = new();
        ResolveInto(result, timeline, frame, 0, null);
        return result;
    }

    private static void ResolveInto(ResolveResult result, Timeline timeline, int frame, int depth, List<ParentClip>? parents)
    {
        double fps = timeline.FrameRate.ToFps();

        // Top track first: the first clip found is what the viewer shows
        for (int t = timeline.Tracks.Count - 1; t >= 0; t--)
        {
            Track track = timeline.Tracks[t];
            if (!track.IsEnabled)
                continue;

            foreach (Clip clip in track.Clips)
            {
                if (!IsVisibleAt(clip, frame))
                    continue;

                if (clip.Type == ClipType.Audio)
                    continue; // nothing to see

                if (clip.Type == ClipType.Video && clip.Asset is VideoAsset video)
                {
                    TimeSpan duration = video.Metadata?.Duration ?? TimeSpan.Zero;
                    result.Layers.Add(new ResolvedLayer(clip, video, SourceSecondsAt(clip, frame, fps, duration), parents));
                }
                else if (clip.Type == ClipType.Image && clip.Asset is ImageAsset image)
                {
                    result.Layers.Add(new ResolvedLayer(clip, image, 0.0, parents));
                }
                else if (clip.Type == ClipType.ThreeD && clip.Asset is PrimitiveAsset { Shape: PrimitiveShape.Sun or PrimitiveShape.Light })
                {
                    result.Lights.Add(new ResolvedLayer(clip, clip.Asset, 0.0, parents));
                }
                else if (clip.Type == ClipType.ThreeD && clip.Asset is PrimitiveAsset or ModelAsset)
                {
                    result.Layers.Add(new ResolvedLayer(clip, clip.Asset, 0.0, parents));
                }
                else if (clip.Type == ClipType.Sequence && clip.Asset is SequenceAsset sequence)
                {
                    if (depth >= MaxNesting || ReferenceEquals(sequence.Timeline, timeline))
                    {
                        result.Unsupported.Add(clip);
                        continue;
                    }

                    // What the nested timeline shows at this moment (its own tracks, enabled flags and speed rules apply)
                    int innerFrame = Math.Max(0, (int)Math.Floor(SourceFrameAt(clip, frame) + 1e-6));
                    List<ParentClip> chain = parents == null ? [] : [.. parents];
                    chain.Add(new ParentClip(clip, frame));
                    ResolveInto(result, sequence.Timeline, innerFrame, depth + 1, chain);
                }
                else
                {
                    result.Unsupported.Add(clip);
                }
            }
        }
    }
}
