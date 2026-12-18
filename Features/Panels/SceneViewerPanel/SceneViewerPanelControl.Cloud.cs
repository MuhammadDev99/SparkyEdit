namespace SparkyEdit.SceneViewerPanel;

using SparkyEdit.PlaybackPipeline.FrameScheduling;
using SparkyEdit.PlaybackPipeline.GpuRendering;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.Tracking;
using System;
using System.Numerics;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;

/// <summary>
/// The SOLVED SCENE of a video: select a video clip that has a camera track (the Track panel's "Solve camera") and the Scene Viewer
///   * flies into the solved camera of the playhead frame (the view stands where the real camera stood and looks where it looked),
///   * draws the point cloud the solver reconstructed (<see cref="CameraPath.Points"/>), the path the camera travelled, the camera of the playhead frame as a pyramid,
///     and the origin of the solved world (the spot of the ground in the middle of the first frame) as three coloured axes.
/// F (Focus) on such a clip toggles between the solved camera and a view of the whole cloud.
/// The ground is always drawn at Y = 0 (ground 0): the real ground as the video showed it, a metre grid, and the origin where a model at Position 0, 0, 0 stands. The point cloud itself is not drawn.
/// Everything is drawn with the viewer's own overlay geometry (<see cref="ViewGeometry"/>), so nothing in the native renderer is involved.
/// The solved world maps to the Scene Viewer's world as <c>sceneWorld = ScenePolicy.ModelUnitWorld * solvedWorld</c> (the same mapping
/// <see cref="CameraPath.PoseAt"/> uses to make the Camera clip), so the cloud lines up with the 3D objects that are dropped on the camera track.
/// </summary>
public sealed partial class SceneViewerPanelControl
{
    /// <summary>Selecting a video clip that has a solved camera flies the view into that camera. Off: the cloud is still drawn but the view stays where it is.</summary>
    private static readonly bool EnterSolvedCameraOnSelect = true;

    private static readonly Vector4 CloudPathColor = new(1.0f, 0.78f, 0.25f, 0.95f);
    private static readonly Vector4 CloudFrustumColor = new(0.35f, 0.85f, 1.0f, 1.0f);

    private TlClip? _cloudClip;                 // the selected video clip whose solved camera is shown (null = none)
    private CameraPath? _cloudPath;             // its solved camera (and points)
    private Vector3[] _cloudWorld = [];         // the points, in the Scene Viewer's world
    private Vector3 _cloudCentre;
    private float _cloudRadius = 1f;            // world units: how far most of the cloud reaches from its middle
    private Vector2 _groundMin, _groundMax;     // the part of the ground (solved X / Z, metres) the cloud shows: where the floor patch is drawn
    private bool _hasGroundPatch;
    private Vector3? _solvedEye;                // where the last "fly into the solved camera" put the eye (F then frames the cloud instead)

    /// <summary>Changes whenever what <see cref="BuildCloudGeometry"/> draws would (the camera shown, the playhead).</summary>
    private int CloudSignature() => _cloudPath == null ? 0 : HashCode.Combine(_cloudPath, _frame, _cloudClip?.Start ?? 0);

    private Timeline? _cloudTimeline;       // the timeline the next field was worked out for
    private bool _cloudInSequence;          // that timeline is the inside of a sequence (a solved scene)

    /// <summary>
    /// Called every frame after the scene was read: finds the solved camera to show and, when it just appeared, flies into it. That is the selected video clip with a camera track, and inside a
    /// sequence (the solved scene made by <see cref="SolvedScene"/>) its video clip even when nothing is selected. A plain video clip is a 2D element of the Scene Viewer (no box, not in
    /// <see cref="_sel"/>), so the clips are read from the timeline itself.
    /// </summary>
    private void UpdateCloud()
    {
        TlClip? clip = null;
        CameraPath? path = null;
        if (TimelineContext.Instance.ActiveTimeline is { } timeline)
        {
            if (!ReferenceEquals(timeline, _cloudTimeline))
            {
                _cloudTimeline = timeline;
                _cloudInSequence = SolvedScene.IsSequenceTimeline(timeline);
            }

            bool pickedSelected = false;
            foreach (TlClip candidate in timeline.Clips)
            {
                if (candidate.Type != ClipType.Video)
                    continue;
                bool selected = candidate.SelectType != ClipSelectType.None;
                if (!selected && !_cloudInSequence)
                    continue;
                if (TrackLibrary.FindCamera(candidate.Id)?.Camera is not { } found)
                    continue;
                if (clip == null || (selected && !pickedSelected))
                {
                    clip = candidate;
                    path = found;
                    pickedSelected = selected;
                }
                if (selected)
                    break;
            }
        }

        bool appeared = !ReferenceEquals(path, _cloudPath);
        if (appeared)
        {
            _cloudPath = path;
            _solvedEye = null;
            if (path != null)
            {
                BuildCloudWorld(path);
            }
            else
            {
                _cloudWorld = [];
                _hasGroundPatch = false;
            }
        }
        _cloudClip = path != null ? clip : null;

        if (appeared && path != null && EnterSolvedCameraOnSelect)
            EnterSolvedCamera();
    }

    private void BuildCloudWorld(CameraPath path)
    {
        float k = (float)ScenePolicy.ModelUnitWorld;
        int n = path.PointCount;
        var world = new Vector3[n];
        Vector3 sum = Vector3.Zero;
        for (int i = 0; i < n; i++)
        {
            var solved = new Vector3(path.Points[i * 3], path.Points[i * 3 + 1], path.Points[i * 3 + 2]);
            world[i] = solved * k;
            sum += world[i];
        }

        _cloudWorld = world;
        FitGroundPatch(path);
        _cloudCentre = n > 0 ? sum / n : Vector3.Zero;
        _cloudRadius = 1f;
        if (n > 0)
        {
            var distance = new float[n];
            for (int i = 0; i < n; i++)
                distance[i] = Vector3.Distance(world[i], _cloudCentre);
            Array.Sort(distance);
            _cloudRadius = Math.Max(0.5f * k, distance[(int)(n * 0.9f)]);
        }
    }

    /// <summary>
    /// Works out how far the ground patch reaches: around the origin, the path of the camera and the points that lie ON the ground (|Y| under 15 cm), with a metre of margin, kept between 6 and
    /// 60 metres wide. There is always a patch when a camera is solved, even when no point lies on the ground: ground 0 is the plane Y = 0 of the solved world.
    /// </summary>
    private void FitGroundPatch(CameraPath path)
    {
        if (path.Ground is { } painted)
        {
            _groundMin = new Vector2(painted.MinX, painted.MinZ);
            _groundMax = new Vector2(painted.MinX + painted.Width * painted.Cell, painted.MinZ + painted.Height * painted.Cell);
            _hasGroundPatch = true;
            return;
        }

        float minX = -3f, maxX = 3f, minZ = -3f, maxZ = 3f;   // the origin and a few metres around it
        for (int i = 0; i < path.PointCount; i++)
        {
            float x = path.Points[i * 3], y = path.Points[i * 3 + 1], z = path.Points[i * 3 + 2];
            if (MathF.Abs(y) > 0.15f)
                continue;
            minX = MathF.Min(minX, x); maxX = MathF.Max(maxX, x);
            minZ = MathF.Min(minZ, z); maxZ = MathF.Max(maxZ, z);
        }
        for (int f = 0; f < path.FrameCount; f += Math.Max(1, path.FrameCount / 100))
        {
            if (!path.IsSolved(f))
                continue;
            Vector3 c = SolvedCentre(path, f, 1f);
            minX = MathF.Min(minX, c.X); maxX = MathF.Max(maxX, c.X);
            minZ = MathF.Min(minZ, c.Z); maxZ = MathF.Max(maxZ, c.Z);
        }

        float cx = 0.5f * (minX + maxX), cz = 0.5f * (minZ + maxZ);
        float hx = Math.Clamp(0.5f * (maxX - minX) + 1f, 3f, 30f), hz = Math.Clamp(0.5f * (maxZ - minZ) + 1f, 3f, 30f);
        _groundMin = new Vector2(MathF.Floor(cx - hx), MathF.Floor(cz - hz));
        _groundMax = new Vector2(MathF.Ceiling(cx + hx), MathF.Ceiling(cz + hz));
        _hasGroundPatch = true;
    }

    /// <summary>
    /// The solved GROUND, so objects can be placed on it: a floor of 1 m tiles (checkered, see through, so the cloud and the camera show through it) at Y = 0, the points that lie on it in green,
    /// and a post of a metre at the origin (where a model at Position 0, 0, 0 stands). When the solver did not find a ground (the camera path is tilted guesswork) the floor is red.
    /// </summary>
    private void DrawGround(CameraPath path, float k, float scale)
    {
        if (!_hasGroundPatch)
            return;

        if (path.Ground is { } real)
        {
            DrawRealGround(real, path.HasGround, k, scale);
            return;
        }

        bool found = path.HasGround;
        Vector4 tileA = found ? new Vector4(0.20f, 0.75f, 0.55f, 0.20f) : new Vector4(0.90f, 0.30f, 0.25f, 0.20f);
        Vector4 tileB = found ? new Vector4(0.10f, 0.40f, 0.35f, 0.12f) : new Vector4(0.55f, 0.15f, 0.15f, 0.12f);
        Vector4 gridLine = found ? new Vector4(0.45f, 1.00f, 0.80f, 0.55f) : new Vector4(1.00f, 0.50f, 0.45f, 0.55f);

        int x0 = (int)_groundMin.X, x1 = (int)_groundMax.X, z0 = (int)_groundMin.Y, z1 = (int)_groundMax.Y;
        // at most about 60 x 60 tiles (two triangles each, plus lines): the buffer of the overlay holds 87 000 triangles
        int step = Math.Max(1, Math.Max(x1 - x0, z1 - z0) / 40);
        for (int x = x0; x < x1; x += step)
        {
            for (int z = z0; z < z1; z += step)
            {
                int xe = Math.Min(x + step, x1), ze = Math.Min(z + step, z1);
                Vector3 a = new Vector3(x, 0f, z) * k, b = new Vector3(xe, 0f, z) * k, c = new Vector3(xe, 0f, ze) * k, d = new Vector3(x, 0f, ze) * k;
                Vector4 col = (((x - x0) / step + (z - z0) / step) & 1) == 0 ? tileA : tileB;
                _geo0.Triangle(a, b, c, col);
                _geo0.Triangle(a, c, d, col);
            }
        }
        for (int x = x0; x <= x1; x += step)
            _geo0.Line(new Vector3(x, 0f, z0) * k, new Vector3(x, 0f, z1) * k, gridLine, 1f * scale);
        for (int z = z0; z <= z1; z += step)
            _geo0.Line(new Vector3(x0, 0f, z) * k, new Vector3(x1, 0f, z) * k, gridLine, 1f * scale);

        // a post of a metre at the origin, with a ring a metre around it: "a cube of 1 m placed at 0, 0, 0 stands here"
        _geo0.Line(Vector3.Zero, new Vector3(0f, k, 0f), new Vector4(1f, 0.30f, 0.30f, 1f), 3f * scale);
        Vector4 ringColor = global::SparkyEdit.Themes.ThemeColors.IsLight ? new Vector4(0.12f, 0.14f, 0.18f, 0.9f) : new Vector4(1f, 1f, 1f, 0.9f);
        Circle(_geo0, Vector3.Zero, Vector3.UnitX, Vector3.UnitZ, 0.5f * k, ringColor, 2f * scale);
    }

    /// <summary>
    /// The REAL ground: every cell of <see cref="GroundTexture"/> is a square of the plane Y = 0 painted with the brightness the video showed there (the median of several pictures, so a person walking
    /// across it is gone), nearly opaque, with a faint line every metre to read distances by, the post and the ring of the origin on top. A cell no picture saw stays empty. A floor the solver did not
    /// find (<paramref name="found"/> false) gets a red tint.
    /// </summary>
    private void DrawRealGround(GroundTexture g, bool found, float k, float scale)
    {
        Vector3 tint = found ? new Vector3(1.00f, 1.00f, 1.00f) : new Vector3(1.00f, 0.60f, 0.55f);
        for (int z = 0; z < g.Height; z++)
        {
            for (int x = 0; x < g.Width; x++)
            {
                byte l = g.Luma[z * g.Width + x];
                float shade = l / 255f;
                float x0 = g.MinX + x * g.Cell, x1 = x0 + g.Cell, z0 = g.MinZ + z * g.Cell, z1 = z0 + g.Cell;
                // a cell no picture saw is a dim neutral grey, so the whole patch of ground 0 is there to see
                var col = l == 0 ? new Vector4(0.16f, 0.18f, 0.20f, 0.55f) : new Vector4(shade * tint.X, shade * tint.Y, shade * tint.Z, 0.96f);
                Vector3 a = new Vector3(x0, 0f, z0) * k, b = new Vector3(x1, 0f, z0) * k, c = new Vector3(x1, 0f, z1) * k, d = new Vector3(x0, 0f, z1) * k;
                _geo0.Triangle(a, b, c, col);
                _geo0.Triangle(a, c, d, col);
            }
        }

        // a faint line every metre, so distances can be read off the real ground (at most ~40 lines each way)
        int step = Math.Max(1, (int)MathF.Ceiling(MathF.Max(_groundMax.X - _groundMin.X, _groundMax.Y - _groundMin.Y) / 40f));
        var line = global::SparkyEdit.Themes.ThemeColors.IsLight ? new Vector4(0.12f, 0.14f, 0.18f, 0.25f) : new Vector4(1f, 1f, 1f, 0.22f);
        for (float x = MathF.Ceiling(_groundMin.X); x <= _groundMax.X; x += step)
            _geo0.Line(new Vector3(x, 0.001f, _groundMin.Y) * k, new Vector3(x, 0.001f, _groundMax.Y) * k, line, 1f * scale);
        for (float z = MathF.Ceiling(_groundMin.Y); z <= _groundMax.Y; z += step)
            _geo0.Line(new Vector3(_groundMin.X, 0.001f, z) * k, new Vector3(_groundMax.X, 0.001f, z) * k, line, 1f * scale);

        // a post of a metre at the origin, with a ring around it: "a cube of 1 m placed at 0, 0, 0 stands here"
        _geo0.Line(Vector3.Zero, new Vector3(0f, k, 0f), new Vector4(1f, 0.30f, 0.30f, 1f), 3f * scale);
        Circle(_geo0, Vector3.Zero, Vector3.UnitX, Vector3.UnitZ, 0.5f * k, new Vector4(1f, 0.25f, 0.25f, 0.95f), 2.5f * scale);
    }

    /// <summary>The centre of the real camera on <paramref name="frame"/> in the Scene Viewer's world: C = -R^T t (metres) times the world units per metre.</summary>
    private static Vector3 SolvedCentre(CameraPath path, int frame, float k)
    {
        ReadOnlySpan<double> r = path.R.AsSpan(frame * 9, 9);
        ReadOnlySpan<double> t = path.T.AsSpan(frame * 3, 3);
        double cx = -(r[0] * t[0] + r[3] * t[1] + r[6] * t[2]);
        double cy = -(r[1] * t[0] + r[4] * t[1] + r[7] * t[2]);
        double cz = -(r[2] * t[0] + r[5] * t[1] + r[8] * t[2]);
        return new Vector3((float)cx, (float)cy, (float)cz) * k;
    }

    /// <summary>The way the real camera looked on <paramref name="frame"/> (camera z axis in the world: the third row of R).</summary>
    private static Vector3 SolvedForward(CameraPath path, int frame)
    {
        ReadOnlySpan<double> r = path.R.AsSpan(frame * 9, 9);
        Vector3 f = new((float)r[6], (float)r[7], (float)r[8]);
        return f.LengthSquared() > 1e-12f ? Vector3.Normalize(f) : -Vector3.UnitZ;
    }

    /// <summary>Puts the view where the real camera stood on the playhead frame and turns it the way the camera looked (the orbit point is one step in front of the eye). False when no camera is solved.</summary>
    private bool EnterSolvedCamera()
    {
        if (_cloudPath is not { } path || _cloudClip is not { } clip)
            return false;
        int frame = path.NearestSolved(_frame - clip.Start);
        if (frame < 0)
            return false;

        float k = (float)ScenePolicy.ModelUnitWorld;
        Vector3 eye = SolvedCentre(path, frame, k);
        Vector3 forward = SolvedForward(path, frame);

        // the free camera: Eye = Target + Distance * (cos p sin y, sin p, cos p cos y), so it looks along -(that)
        float pitch = Math.Clamp(MathF.Asin(Math.Clamp(-forward.Y, -1f, 1f)), -1.55f, 1.55f);
        float yaw = MathF.Atan2(-forward.X, -forward.Z);
        float distance = MathF.Max(0.5f, k);
        _cam.Yaw = yaw;
        _cam.Pitch = pitch;
        _cam.Distance = distance;
        _cam.Target = eye - distance * new Vector3(MathF.Cos(pitch) * MathF.Sin(yaw), MathF.Sin(pitch), MathF.Cos(pitch) * MathF.Cos(yaw));
        _solvedEye = eye;
        return true;
    }

    /// <summary>
    /// F on a clip with a solved camera: the first press flies into the camera, the next one (while the view is still there) backs off to see the whole cloud, and so on.
    /// False when the selection has no solved camera (the normal Focus then runs).
    /// </summary>
    private bool FocusCloud()
    {
        if (_cloudPath == null)
            return false;
        bool atCamera = _solvedEye is { } eye && Vector3.Distance(_cam.Eye, eye) < 0.01f;
        if (atCamera && _cloudWorld.Length > 0)
        {
            _cam.Focus(_cloudCentre, _cloudRadius, 1.5f);
            _solvedEye = null;
            return true;
        }
        return EnterSolvedCamera();
    }

    /// <summary>Draws the cloud, the camera path, the camera of the playhead frame and the origin of the solved world (into <see cref="_geo0"/>, after the grid).</summary>
    private void BuildCloudGeometry()
    {
        if (_cloudPath is not { } path || _cloudClip is not { } clip)
            return;

        float k = (float)ScenePolicy.ModelUnitWorld;
        float scale = PathScale;

        // Everything except the camera of the playhead frame depends only on the view, not on the frame: while scrubbing it is built once and copied
        // (the ground alone is up to 96 x 96 cells = ~18 000 triangles that used to be projected and uploaded again on every scrub step)
        var (sw, sh) = _geo0.Size;
        int staticKey = HashCode.Combine(path, _geo0.ViewProj, sw, sh, scale, _cloudClip?.Start ?? 0);
        int staticFrom = _geo0.Count;
        if (_cloudStatic != null && _cloudStaticKey == staticKey)
        {
            _geo0.Append(_cloudStatic);
        }
        else
        {
            BuildCloudStatic(path, k, scale);
            _cloudStatic = _geo0.Snapshot(staticFrom);
            _cloudStaticKey = staticKey;
        }


        // the camera of the playhead frame
        int at = path.NearestSolved(_frame - clip.Start);
        if (at >= 0)
            DrawSolvedCamera(path, at, k, scale);
    }

    private float[]? _cloudStatic;   // cached vertices of the cloud's frame independent part (ground, origin axes, camera path), valid for _cloudStaticKey
    private int _cloudStaticKey;

    /// <summary>The part of the cloud geometry that does not change with the playhead: ground, origin axes and the path the camera travelled.</summary>
    private void BuildCloudStatic(CameraPath path, float k, float scale)
    {
        DrawGround(path, k, scale);

        // where the origin of the solved world is (the centre of the ground marker, or the ground in the middle of the first frame): X green, Y (up) red, Z blue, as the lines of the ground marker, half a metre long
        float axis = 0.5f * k;
        _geo0.Line(Vector3.Zero, new Vector3(axis, 0f, 0f), new Vector4(0.30f, 1f, 0.40f, 1f), 2.5f * scale);
        _geo0.Line(Vector3.Zero, new Vector3(0f, axis, 0f), new Vector4(1f, 0.30f, 0.30f, 1f), 2.5f * scale);
        _geo0.Line(Vector3.Zero, new Vector3(0f, 0f, axis), new Vector4(0.35f, 0.55f, 1f, 1f), 2.5f * scale);

        // the way the camera went (about 400 segments at most)
        int frames = path.FrameCount;
        int step = Math.Max(1, frames / 400);
        Vector3? previous = null;
        for (int f = 0; f < frames; f += step)
        {
            if (!path.IsSolved(f))
            {
                previous = null;
                continue;
            }
            Vector3 centre = SolvedCentre(path, f, k);
            if (previous is { } from)
                _geo0.Line(from, centre, CloudPathColor, 2f * scale);
            previous = centre;
        }
    }

    private void DrawSolvedCamera(CameraPath path, int frame, float k, float scale)
    {
        Vector3 apex = SolvedCentre(path, frame, k);
        ReadOnlySpan<double> r = path.R.AsSpan(frame * 9, 9);
        Vector3 right = new((float)r[0], (float)r[1], (float)r[2]);   // camera x axis in the world (row 0 of R)
        Vector3 down = new((float)r[3], (float)r[4], (float)r[5]);    // camera y axis (row 1): pictures are y down
        Vector3 forward = SolvedForward(path, frame);

        float depth = MathF.Max(0.25f * k, _cloudRadius * 0.18f);
        float hh = depth * MathF.Tan((float)(path.VerticalFovDegrees * Math.PI / 360.0));
        float hw = hh * path.PictureWidth / (float)Math.Max(1, path.PictureHeight);
        Vector3 mid = apex + forward * depth;
        Vector3[] corner =   // top left, top right, bottom right, bottom left, as the picture is seen
        [
            mid - right * hw - down * hh,
            mid + right * hw - down * hh,
            mid + right * hw + down * hh,
            mid - right * hw + down * hh,
        ];

        for (int i = 0; i < 4; i++)
            _geo0.Line(apex, corner[i], CloudFrustumColor with { W = 0.85f }, 1.5f * scale);
        _geo0.Loop(corner, CloudFrustumColor, 2.4f * scale);

        // "up": a triangle standing on the middle of the top edge
        float tri = hh * 0.22f;
        Vector3 topMid = mid - down * hh;
        _geo0.Loop([topMid - right * tri, topMid + right * tri, topMid - down * (tri * 1.3f)], CloudFrustumColor, 2f * scale);
    }
}
