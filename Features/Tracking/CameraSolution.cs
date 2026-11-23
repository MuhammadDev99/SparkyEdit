namespace SparkyEdit.Tracking;

/// <summary>
/// The camera of every frame of a clip. Frames are CLIP-LOCAL (0 = the first frame of the clip). Rotation <see cref="R"/> (9 numbers, row major) and translation
/// <see cref="T"/> (3) turn a WORLD point into the camera: <c>Xcamera = R * Xworld + t</c>, camera x right, y down, z forward. World: Y up, ground at Y = 0, X right,
/// Z toward the viewer, 1 unit = 1 metre; the camera of the first frame looks along -Z and is <see cref="CameraHeight"/> above the ground.
/// </summary>
public sealed class CameraSolution
{
    public int ClipId { get; init; }
    /// <summary>Size of the picture the solver saw (any aspect-preserving size: only the ratio and the field of view matter).</summary>
    public int Width { get; init; }
    public int Height { get; init; }
    public int FrameCount { get; init; }
    public double VerticalFovDegrees { get; init; }
    /// <summary>The lens the solve was GIVEN (horizontal field of view, degrees).</summary>
    public double LensGiven { get; init; }
    /// <summary>True when <see cref="LensGiven"/> came from the lens cache and not from the user.</summary>
    public bool LensFromCache { get; init; }
    public double Rms { get; init; }
    public bool HasGround { get; init; }
    /// <summary>0 = no ground marker was given, 1 = the ground and the origin come from the marker, 2 = the marker could not be used (see <see cref="MarkerNote"/>).</summary>
    public int MarkerStatus { get; init; }
    public string MarkerNote { get; init; } = string.Empty;
    public double GroundFraction { get; init; }
    public int PointCount { get; init; }
    public int SolvedFrames { get; init; }
    public double CameraHeight { get; init; }
    /// <summary>Per clip-local frame: has a solved camera.</summary>
    public bool[] Solved { get; init; } = [];
    /// <summary>9 numbers per clip-local frame.</summary>
    public double[] R { get; init; } = [];
    /// <summary>3 numbers per clip-local frame.</summary>
    public double[] T { get; init; } = [];
    /// <summary>The reconstructed 3D points (the sparse point cloud): 3 numbers each (x, y, z in the solved world, metres), outliers removed and thinned. May be empty.</summary>
    public float[] Points { get; init; } = [];
    /// <summary>How bright the video was where each of <see cref="Points"/> was seen (0..1, one number per point; the Scene Viewer's Gaussian splats are shaded with it). May be empty.</summary>
    public float[] Shades { get; init; } = [];
    /// <summary>The real ground seen from above (see <see cref="GroundTexture"/>), or null when it could not be made.</summary>
    public GroundTexture? Ground { get; init; }
    /// <summary>Debug: every followed feature on every frame, 5 floats each: track, CLIP-LOCAL frame, x, y (pixels of the solved picture), used (1: it became a 3D point). Not saved. May be empty.</summary>
    public float[] Observations { get; init; } = [];
}
