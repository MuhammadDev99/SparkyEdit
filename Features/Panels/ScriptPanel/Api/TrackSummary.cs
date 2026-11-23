namespace SparkyEdit.ScriptPanel.Api;

using SparkyEdit.Tracking;

/// <summary>What <c>clip.TrackPoint(...)</c> found: how many frames the point was followed, where it was lost, and what was written to the pinned clip.</summary>
public sealed class TrackSummary
{
    internal TrackSummary(PointTrack track, BakeResult? bake)
    {
        PictureWidth = track.SourceWidth;
        PictureHeight = track.SourceHeight;
        Frames = track.FrameCount;
        Tracked = track.GoodFrames;
        Lost = track.LostFrames;
        MinConfidence = track.MinConfidence;
        WeakSpot = track.WeakSpot;
        Texture = track.Init.Texture;
        Distinctness = track.Init.Distinctness;
        EndedForward = track.ForwardEnd;
        EndedBackward = track.BackwardEnd;
        Keys = bake?.Keys ?? 0;
        OutsidePinned = bake?.OutsideTarget ?? 0;
    }

    /// <summary>Size of the video picture in pixels. The x / y of <c>TrackPoint</c> are pixels of this picture.</summary>
    public int PictureWidth { get; }
    public int PictureHeight { get; }

    /// <summary>Frames of the clip on the timeline.</summary>
    public int Frames { get; }

    /// <summary>Frames where the point was found.</summary>
    public int Tracked { get; }

    /// <summary>Frames the tracker searched but did not find the point (the pinned clip bridges them with a straight line between the keys around them).</summary>
    public int Lost { get; }

    /// <summary>Lowest match (0..1) of the frames where the point was found. A true match is almost always above 0.85.</summary>
    public float MinConfidence { get; }

    /// <summary>True when the picked spot has almost no contrast: pick a corner or a sharp mark instead, or the track will wander.</summary>
    public bool WeakSpot { get; }

    /// <summary>Contrast of the picked spot (under about 4 is weak) and how sharply it differs from its surroundings (0..1; a corner is near 1, an edge or flat area near 0).</summary>
    public float Texture { get; }
    public float Distinctness { get; }

    /// <summary>Why following forward / backward ended before the end / start of the clip (the point left the picture, was lost for too long, a picture could not be read); null = it ran through.</summary>
    public string? EndedForward { get; }
    public string? EndedBackward { get; }

    /// <summary>Position keyframes written on the pinned clip (0 when nothing was pinned).</summary>
    public int Keys { get; }

    /// <summary>Frames where the point was found but the pinned clip is not there (no key written).</summary>
    public int OutsidePinned { get; }

    public override string ToString() =>
        $"Tracked {Tracked} of {Frames} frames ({Lost} lost, lowest match {MinConfidence:0.00}), {Keys} keys" + (WeakSpot ? ", WEAK SPOT" : "");
}
