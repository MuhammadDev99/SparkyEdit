namespace SparkyEdit.Tracking;

using System;

public enum SampleState : byte
{
    /// <summary>Not analysed (outside the range that was tracked).</summary>
    None = 0,
    /// <summary>The point was found (confidence at or above the lost threshold).</summary>
    Good = 1,
    /// <summary>The point was not found: X and Y are only the tracker's prediction. Baking skips these frames and lets the keys bridge them.</summary>
    Lost = 2,
}

/// <summary>
/// The raw result of tracking ONE point through ONE video clip: a sample per CLIP-LOCAL frame (index 0 = the first frame of the clip on the timeline),
/// in pixels of the source picture (sub-pixel; the middle of the top left pixel is 0, 0; Y down). It stays separate from keyframes on purpose: raw
/// tracks are noisy and long, and are baked down to a few keys (<see cref="TrackBaker"/>).
/// </summary>
public sealed class PointTrack
{
    public PointTrack(int clipId, int frameCount, int sourceWidth, int sourceHeight, int startFrame, float startX, float startY)
    {
        ClipId = clipId;
        SourceWidth = sourceWidth;
        SourceHeight = sourceHeight;
        StartFrame = startFrame;
        StartX = startX;
        StartY = startY;
        X = new float[frameCount];
        Y = new float[frameCount];
        Confidence = new float[frameCount];
        State = new SampleState[frameCount];
    }

    public int ClipId { get; }
    public int SourceWidth { get; }
    public int SourceHeight { get; }

    /// <summary>The clip-local frame the user put the point on.</summary>
    public int StartFrame { get; }
    public float StartX { get; }
    public float StartY { get; }

    public float[] X { get; }
    public float[] Y { get; }
    public float[] Confidence { get; }
    public SampleState[] State { get; }

    public int FrameCount => X.Length;

    /// <summary>The moment of the video FILE (seconds) each sample belongs to. Null for a track made before this was kept.</summary>
    public double[]? SourceSeconds { get; internal set; }

    /// <summary>One frame of the video file in seconds (how close a moment must be to a sample to count as it).</summary>
    public double SourcePeriod { get; internal set; } = 1.0 / 30.0;

    /// <summary>True when sample n is frame n of clip <see cref="ClipId"/>; false for a track of the whole video file (its samples are frames of the file).</summary>
    public bool ClipLocal { get; internal set; } = true;

    /// <summary>How well the spot the user picked can be tracked (see <see cref="TkInitInfo"/>).</summary>
    public TkInitInfo Init { get; set; }

    /// <summary>True when the picked spot has next to no contrast (under about 4): there is nothing to hold on to and the track will wander.</summary>
    public bool WeakSpot => Init.Texture < 4f;

    /// <summary>Why the analysis ended early (the point left the picture, was lost for too long, a frame could not be decoded); null when it ran to the end of the range.</summary>
    public string? ForwardEnd { get; set; }
    public string? BackwardEnd { get; set; }

    public int GoodFrames { get; private set; }
    public int LostFrames { get; private set; }
    public float MinConfidence { get; private set; } = 1f;

    internal void Set(int frame, float x, float y, float confidence, bool lost)
    {
        X[frame] = x;
        Y[frame] = y;
        Confidence[frame] = confidence;
        State[frame] = lost ? SampleState.Lost : SampleState.Good;
    }

    internal void Copy(int to, int from)
    {
        X[to] = X[from];
        Y[to] = Y[from];
        Confidence[to] = Confidence[from];
        State[to] = State[from];
    }

    /// <summary>The same track in the pixels of a picture of another size (a track made on a proxy, expressed in the pixels of the original). Counts are recomputed.</summary>
    internal PointTrack ScaledTo(int width, int height)
    {
        float sx = width / (float)SourceWidth, sy = height / (float)SourceHeight;
        var t = new PointTrack(ClipId, FrameCount, width, height, StartFrame, (StartX + 0.5f) * sx - 0.5f, (StartY + 0.5f) * sy - 0.5f);
        for (int i = 0; i < FrameCount; i++)
        {
            t.X[i] = (X[i] + 0.5f) * sx - 0.5f;
            t.Y[i] = (Y[i] + 0.5f) * sy - 0.5f;
            t.Confidence[i] = Confidence[i];
            t.State[i] = State[i];
        }
        t.Init = Init;
        t.ForwardEnd = ForwardEnd;
        t.BackwardEnd = BackwardEnd;
        t.SourceSeconds = SourceSeconds;
        t.SourcePeriod = SourcePeriod;
        t.ClipLocal = ClipLocal;
        t.Finish();
        return t;
    }

    /// <summary>Counts the frames once the analysis is done.</summary>
    internal void Finish()
    {
        int good = 0, lost = 0;
        float min = 1f;
        for (int i = 0; i < State.Length; i++)
        {
            if (State[i] == SampleState.Good)
            {
                good++;
                min = Math.Min(min, Confidence[i]);
            }
            else if (State[i] == SampleState.Lost)
            {
                lost++;
            }
        }
        GoodFrames = good;
        LostFrames = lost;
        MinConfidence = good > 0 ? min : 0f;
    }
}
