namespace SparkyEdit.Tracking;

using SparkyEdit.PlaybackPipeline.FrameScheduling;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;

/// <summary>
/// The solved camera of a video, kept inside a <see cref="TrackAsset"/> (a "camera track"): one camera per CLIP-LOCAL frame of the tracked clip, as the camera solver gave it
/// (see <see cref="CameraSolution"/>: <c>Xcamera = R * Xworld + t</c>, camera x right, y down, z forward; world Y up, ground at Y = 0, 1 unit = 1 metre, the first frame's camera looks along -Z).
/// Read only. Frames the solver could not solve are <see cref="IsSolved"/> = false.
/// </summary>
public sealed class CameraPath
{
    public CameraPath(double verticalFovDegrees, int pictureWidth, int pictureHeight, double cameraHeight, bool hasGround, double rms, double[] r, double[] t, float[]? points = null, float[]? observations = null, float[]? shades = null, GroundTexture? ground = null)
    {
        if (t.Length % 3 != 0 || r.Length != t.Length * 3)
            throw new ArgumentException("A camera path needs 9 rotation numbers and 3 translation numbers per frame.");

        VerticalFovDegrees = verticalFovDegrees;
        PictureWidth = Math.Max(1, pictureWidth);
        PictureHeight = Math.Max(1, pictureHeight);
        CameraHeight = cameraHeight;
        HasGround = hasGround;
        Rms = rms;
        R = r;
        T = t;
        Points = points != null && points.Length % 3 == 0 ? points : Array.Empty<float>();
        Observations = observations ?? Array.Empty<float>();
        Shades = shades != null && shades.Length == Points.Length / 3 ? shades : Array.Empty<float>();
        Ground = ground;
    }

    /// <summary>Debug (not saved, so empty after a project is opened): the features the solver followed, 5 floats each: track, clip-local frame, x, y (pixels of the solved picture), used (1 = became a 3D point).</summary>
    public float[] Observations { get; }

    /// <summary>The 3D points the solver reconstructed (a sparse point cloud of what the video shows): 3 numbers each (x, y, z), in the same world as the cameras (Y up, ground at Y = 0, metres). Empty for a track kept by an older build.</summary>
    public float[] Points { get; }

    public int PointCount => Points.Length / 3;

    /// <summary>How bright the video was where each point of <see cref="Points"/> was seen, 0 (black) .. 1 (white), one number per point (the splats of the Scene Viewer are shaded with it). Empty for a track kept by an older build.</summary>
    public float[] Shades { get; }

    /// <summary>What the real ground looked like (a top view of the plane Y = 0, made from several pictures of the video; people walking across it are gone). Null for a track kept by an older build.</summary>
    public GroundTexture? Ground { get; }

    /// <summary>The same camera as a <see cref="CameraSolution"/> (what <see cref="CameraTrackBuilder"/> makes a Camera clip from), for the clip <paramref name="clipId"/>.</summary>
    public CameraSolution ToSolution(int clipId)
    {
        int n = FrameCount;
        var solved = new bool[n];
        int count = 0;
        for (int i = 0; i < n; i++)
        {
            solved[i] = IsSolved(i);
            if (solved[i])
                count++;
        }
        return new CameraSolution
        {
            ClipId = clipId,
            Width = PictureWidth,
            Height = PictureHeight,
            FrameCount = n,
            VerticalFovDegrees = VerticalFovDegrees,
            Rms = Rms,
            HasGround = HasGround,
            PointCount = PointCount,
            SolvedFrames = count,
            CameraHeight = CameraHeight,
            Solved = solved,
            R = R,
            T = T,
            Points = Points,
            Shades = Shades,
            Ground = Ground,
            Observations = Observations,
        };
    }

    /// <summary>Vertical field of view of the lens the solver found (or was given), degrees, for the PICTURE of the video.</summary>
    public double VerticalFovDegrees { get; }

    /// <summary>Size of the picture the solver saw (only the ratio matters here).</summary>
    public int PictureWidth { get; }
    public int PictureHeight { get; }

    /// <summary>Metres the camera was above the ground on the first frame (it only sets the size of the world).</summary>
    public double CameraHeight { get; }

    public bool HasGround { get; }

    /// <summary>Reprojection error of the solve, pixels.</summary>
    public double Rms { get; }

    /// <summary>9 numbers per frame (row major world -> camera rotation). All zero for a frame that was not solved.</summary>
    public double[] R { get; }

    /// <summary>3 numbers per frame (world -> camera translation).</summary>
    public double[] T { get; }

    public int FrameCount => T.Length / 3;

    /// <summary>A solved camera has a rotation matrix whose first number is not exactly 0 and a finite translation; an unsolved frame is stored as zeros.</summary>
    public bool IsSolved(int frame)
    {
        if (frame < 0 || frame >= FrameCount)
            return false;
        int o = frame * 9;
        // a real rotation always has a unit row, so the sum of the squares of the first row is 1; zeros mean "no camera"
        return R[o] * R[o] + R[o + 1] * R[o + 1] + R[o + 2] * R[o + 2] > 0.5 && double.IsFinite(T[frame * 3]) && double.IsFinite(T[frame * 3 + 1]) && double.IsFinite(T[frame * 3 + 2]);
    }

    /// <summary>The solved frame closest to <paramref name="frame"/> (the frame itself when it is solved); -1 when none is.</summary>
    public int NearestSolved(int frame)
    {
        int n = FrameCount;
        if (n == 0)
            return -1;
        frame = Math.Clamp(frame, 0, n - 1);
        if (IsSolved(frame))
            return frame;
        for (int d = 1; d < n; d++)
        {
            if (IsSolved(frame - d))
                return frame - d;
            if (IsSolved(frame + d))
                return frame + d;
        }
        return -1;
    }

    /// <summary>
    /// The Position and Rotation values (the Transform parameters of a camera clip) and the vertical field of view (degrees, of the CANVAS) that make a Camera clip see the world the way this camera did on
    /// <paramref name="frame"/>. The same numbers the Camera clip of the old "Solve camera" got; all of them go through <see cref="ScenePolicy"/>, so a changed convention there is followed
    /// (the mapping is the inverse of <see cref="SceneBuilder.CameraPose"/>). <paramref name="frame"/> must be solved.
    /// </summary>
    public void PoseAt(int frame, int canvasWidth, int canvasHeight, out ParamValue position, out ParamValue rotation, out double fieldOfView)
    {
        double canvasAspect = canvasWidth > 0 && canvasHeight > 0 ? (double)canvasWidth / canvasHeight : 16.0 / 9.0;
        double pictureAspect = (double)PictureWidth / PictureHeight;

        // The camera's field of view is the one of the CANVAS (vertical). A picture that is fitted into the canvas fills only part of it when the aspects differ.
        double fill = Math.Min(1.0, canvasAspect / pictureAspect);
        double tanCanvas = Math.Tan(VerticalFovDegrees * Math.PI / 360.0) / fill;
        fieldOfView = Math.Clamp(2.0 * Math.Atan(tanCanvas) * 180.0 / Math.PI, SceneProjection.MinFieldOfViewDegrees, SceneProjection.MaxFieldOfViewDegrees);
        double distance = SceneProjection.DistanceFor(fieldOfView);

        double k = ScenePolicy.ModelUnitWorld;                                   // world units per metre
        double canvasWorldW = ScenePolicy.CanvasWorldHeight * canvasAspect;
        double yDown = ScenePolicy.PositionYPointsDown ? -1.0 : 1.0;
        double signX = ScenePolicy.CameraPitchTiltsDown ? -1.0 : 1.0;
        double signY = ScenePolicy.CameraYawPansRight ? -1.0 : 1.0;
        double signZ = ScenePolicy.RotationZClockwise ? -1.0 : 1.0;

        ReadOnlySpan<double> r = R.AsSpan(frame * 9, 9);
        ReadOnlySpan<double> t = T.AsSpan(frame * 3, 3);

        // camera centre in the solved world (metres): C = -R^T t
        double cx = -(r[0] * t[0] + r[3] * t[1] + r[6] * t[2]);
        double cy = -(r[1] * t[0] + r[4] * t[1] + r[7] * t[2]);
        double cz = -(r[2] * t[0] + r[5] * t[1] + r[8] * t[2]);

        // camera -> world in the app's camera convention (looks down -Z, Y up): M = R^T * diag(1, -1, -1)
        double m02 = -r[6];
        double m10 = r[1], m11 = -r[4], m12 = -r[7];
        double m20 = r[2];
        double m22 = -r[8];
        double m00 = r[0];

        // M = Ry(yaw) * Rx(pitch) * Rz(roll)
        double pitch = Math.Asin(Math.Clamp(-m12, -1.0, 1.0));
        double yaw, roll;
        if (Math.Abs(Math.Cos(pitch)) > 1e-6)
        {
            yaw = Math.Atan2(m02, m22);
            roll = Math.Atan2(m10, m11);
        }
        else
        {
            yaw = Math.Atan2(-m20, m00);
            roll = 0.0;
        }

        rotation = new ParamValue(pitch * 180.0 / Math.PI * signX, yaw * 180.0 / Math.PI * signY, roll * 180.0 / Math.PI * signZ);

        // Position: an offset from the default camera, which sits on +Z at `distance`
        position = new ParamValue(
            k * cx * 100.0 / (ScenePolicy.PositionPercentOfCanvas * canvasWorldW),
            k * cy / (yDown * 0.01 * ScenePolicy.CanvasWorldHeight * ScenePolicy.PositionPercentOfCanvas),
            (k * cz - distance) / ScenePolicy.PositionZWorldPerUnit);
    }
}

/// <summary>
/// A camera track (<see cref="TrackAsset.Camera"/>) dropped on a 3D object (a cube, a model ...): while that object is on screen, the 3D scene is seen through the solved camera of the video, so the object stays
/// where it was put in the video's world (position 0, 0, 0 = on the ground in front of the first frame). Used by <see cref="SceneBuilder.CameraOf"/> when the timeline has no camera clip of its own
/// (a Camera clip on the timeline still wins, so it can be used to override the solved camera).
/// </summary>
public static class CameraLinks
{
    /// <summary>The solved camera of the topmost 3D clip at <paramref name="frame"/> that carries a camera track; null when there is none.</summary>
    public static SceneCamera? CameraOf(ResolveResult resolved, int frame, int canvasWidth, int canvasHeight, EffectScrubSession? scrub)
    {
        if (TrackLibrary.Count == 0)
            return null;

        EffectRef link = EffectRegistry.TrackLink.Ref;
        foreach (ResolvedLayer layer in resolved.Layers)   // topmost first
        {
            if (layer.Parents is { Count: > 0 })
                continue;

            TlClip clip = layer.Clip;
            if (!ClipEffects.HasEffect(clip.Effects, EffectRegistry.TrackLinkId) || !ClipEffects.IsEnabled(clip.Effects, link))
                continue;
            TrackAsset? asset = TrackLinks.AssetOf(clip);
            CameraPath? path = asset?.Camera;
            if (asset == null || path == null)
                continue;

            int local = frame - clip.Start;
            if (!RenderMode.IsThreeD(clip, local))
                continue;

            // which frame of the tracked video this frame shows (the same rule as TrackOffset: Match Source Video = the video's own timing, Time Offset lags / leads)
            int delay = (int)Math.Round(SceneBuilder.ParamCore(clip, link, "delay", local, scrub).X);
            int sample;
            if (TrackLinks.MatchesSource(clip) && clip.Track?.Timeline is Timeline timeline && TrackLinks.FindSource(timeline, asset.SourceClipId) is { } source)
                sample = frame - delay - source.Start;
            else
                sample = local - delay + Math.Max(0, asset.FirstGood);

            int solved = path.NearestSolved(sample);   // outside the video or on a frame that could not be solved: the nearest camera holds
            if (solved < 0)
                continue;

            path.PoseAt(solved, canvasWidth, canvasHeight, out ParamValue position, out ParamValue rotation, out double fov);
            double cWorldW = ScenePolicy.CanvasWorldHeight * canvasWidth / Math.Max(1, canvasHeight);
            return SceneBuilder.CameraPoseFrom(position, rotation, fov, perspective: true, cWorldW, ScenePolicy.CanvasWorldHeight);
        }
        return null;
    }
}
