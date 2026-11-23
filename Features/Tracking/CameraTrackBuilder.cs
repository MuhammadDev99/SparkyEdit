namespace SparkyEdit.Tracking;

using SparkyEdit.AssetPanel;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using AssetCore = global::SparkyEdit.AssetPanel.Core;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;

/// <summary>What making the camera clip did.</summary>
public sealed class CameraBuildResult
{
    public TlClip? Clip { get; init; }
    public int Keys { get; init; }
    /// <summary>The field of view (vertical, degrees) the camera clip got.</summary>
    public double Fov { get; init; }
    /// <summary>Something the user should know (the field of view had to be limited ...); null when all went well.</summary>
    public string? Note { get; init; }
    public string? Problem { get; init; }
}

/// <summary>
/// Turns a <see cref="CameraSolution"/> into a Camera clip of the timeline: one Position and one Rotation key per solved frame, and the field of view of the lens.
/// The solved world has the ground at Y = 0 and 1 unit = 1 metre, so a 3D model placed at Position 0, 0, 0 stands on the ground in front of the first frame's camera, and a model of 1 file unit
/// is one metre tall (<see cref="ScenePolicy.ModelUnitWorld"/> is the same metre). The 3D clips of the timeline then move with the video; the video itself stays a flat picture behind them.
/// All numbers go through <see cref="ScenePolicy"/>, so a changed convention there is followed (the mapping is the inverse of <see cref="SceneBuilder.CameraPose"/>).
/// </summary>
public static class CameraTrackBuilder
{
    /// <summary>Makes the camera clip next to <paramref name="source"/> (on a new track above everything), as ONE undo step. UI thread.</summary>
    public static CameraBuildResult Create(TlClip source, CameraSolution solution, Timeline? into = null)
    {
        if (source.Track?.Timeline is not Timeline timeline)
            return new CameraBuildResult { Problem = "The video clip is not on a timeline any more." };

        int frames = Math.Min(Math.Max(1, source.Duration), solution.FrameCount);
        if (frames < 2)
            return new CameraBuildResult { Problem = "The clip is too short." };

        string? note = null;

        // ---- the lens. The camera's field of view is the one of the CANVAS (vertical). A picture that is fitted into the canvas fills only part of it when the aspects differ.
        double canvasAspect = timeline.Width > 0 && timeline.Height > 0 ? (double)timeline.Width / timeline.Height : 16.0 / 9.0;
        double pictureAspect = solution.Width > 0 && solution.Height > 0 ? (double)solution.Width / solution.Height : canvasAspect;
        double fill = Math.Min(1.0, canvasAspect / pictureAspect);   // share of the canvas height the picture covers
        double tanCanvas = Math.Tan(solution.VerticalFovDegrees * Math.PI / 360.0) / fill;
        double fov = 2.0 * Math.Atan(tanCanvas) * 180.0 / Math.PI;
        if (!double.IsFinite(fov))
            return new CameraBuildResult { Problem = "The solved lens is not usable." };
        double clamped = Math.Clamp(fov, SceneProjection.MinFieldOfViewDegrees, SceneProjection.MaxFieldOfViewDegrees);
        if (Math.Abs(clamped - fov) > 0.5)
            note = $"The lens ({fov:0}°) is outside what the Camera clip allows, so it was limited to {clamped:0}°: the 3D objects will not stick perfectly.";
        fov = clamped;
        double distance = SceneProjection.DistanceFor(fov);

        // ---- the path
        double k = ScenePolicy.ModelUnitWorld;                                   // world units per metre
        double canvasWorldW = ScenePolicy.CanvasWorldHeight * canvasAspect;
        double yDown = ScenePolicy.PositionYPointsDown ? -1.0 : 1.0;
        double signX = ScenePolicy.CameraPitchTiltsDown ? -1.0 : 1.0;
        double signY = ScenePolicy.CameraYawPansRight ? -1.0 : 1.0;
        double signZ = ScenePolicy.RotationZClockwise ? -1.0 : 1.0;

        var positionKeys = new List<Keyframe>(frames);
        var rotationKeys = new List<Keyframe>(frames);
        double prevX = 0, prevY = 0, prevZ = 0;
        bool havePrev = false;
        for (int i = 0; i < frames; i++)
        {
            if (!solution.Solved[i])
                continue;

            ReadOnlySpan<double> r = solution.R.AsSpan(i * 9, 9);
            ReadOnlySpan<double> t = solution.T.AsSpan(i * 3, 3);

            // camera centre in the solved world (metres): C = -R^T t
            double cx = -(r[0] * t[0] + r[3] * t[1] + r[6] * t[2]);
            double cy = -(r[1] * t[0] + r[4] * t[1] + r[7] * t[2]);
            double cz = -(r[2] * t[0] + r[5] * t[1] + r[8] * t[2]);

            // camera -> world in the app's camera convention (looks down -Z, Y up): M = R^T * diag(1, -1, -1)
            double m00 = r[0], m01 = -r[3], m02 = -r[6];
            double m10 = r[1], m11 = -r[4], m12 = -r[7];
            double m20 = r[2], m21 = -r[5], m22 = -r[8];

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

            // The Rotation parameter in degrees (the camera clip's signs, see SceneBuilder.CameraPose), kept continuous from frame to frame
            double rotX = pitch * 180.0 / Math.PI * signX;
            double rotY = yaw * 180.0 / Math.PI * signY;
            double rotZ = roll * 180.0 / Math.PI * signZ;
            if (havePrev)
            {
                rotX = Unwrap(rotX, prevX);
                rotY = Unwrap(rotY, prevY);
                rotZ = Unwrap(rotZ, prevZ);
            }
            prevX = rotX;
            prevY = rotY;
            prevZ = rotZ;
            havePrev = true;

            // Position: an offset from the default camera, which sits on +Z at `distance`
            double positionX = k * cx * 100.0 / (ScenePolicy.PositionPercentOfCanvas * canvasWorldW);
            double positionY = k * cy / (yDown * 0.01 * ScenePolicy.CanvasWorldHeight * ScenePolicy.PositionPercentOfCanvas);
            double positionZ = (k * cz - distance) / ScenePolicy.PositionZWorldPerUnit;

            positionKeys.Add(new Keyframe(i, new ParamValue(positionX, positionY, positionZ), Interpolation.Linear));
            rotationKeys.Add(new Keyframe(i, new ParamValue(rotX, rotY, rotZ), Interpolation.Linear));
        }
        if (positionKeys.Count < 2)
            return new CameraBuildResult { Problem = "Not enough solved frames to make a camera." };

        EffectRef transform = EffectRegistry.Transform.Ref;
        EffectRef lens = EffectRegistry.Camera.Ref;
        ClipEffects? fx = ClipEffects.WithKeysInserted(null, transform, "position", positionKeys);
        fx = ClipEffects.WithKeysInserted(fx, transform, "rotation", rotationKeys);
        fx = ClipEffects.WithValue(fx, lens, "fov", new ParamValue(fov), Components.X, 0, Interpolation.Linear);

        // ---- the clip: a Camera asset on a new track above everything (the camera of the highest track frames the scene)
        var used = AssetCore.Instance.GetProjectItems().Primitives.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string name = "Solved Camera";
        for (int i = 2; used.Contains(name); i++)
            name = $"Solved Camera {i}";
        var asset = new PrimitiveAsset { Name = name, Shape = PrimitiveShape.Camera };

        int top = 0;
        foreach (TlClip c in timeline.Clips)
            top = Math.Max(top, c.TrackIndex + 1);
        top = Math.Min(Math.Max(1, top), Limits.TrackCount - 1);

        var clip = new TlClip
        {
            TrackIndex = top,
            Type = ClipType.ThreeD,
            Start = source.Start,
            Duration = frames,
            Asset = asset,
            Effects = fx,
        };

        if (into != null && !ReferenceEquals(into, TimelineOperations.ActiveTimeline))
        {
            // a timeline that is not on screen (the inside of a sequence that was just made): the clip goes straight in, no separate undo step
            Track lane = into.EnsureTrackExists(top);
            clip.Track = lane;
            AssetCore.Instance.Add(asset);
            lane.Clips.Add(clip);
            lane.Clips.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        }
        else
        {
            using (ChangeTracker.Track(timeline, "Solve camera"))
            {
                AssetCore.Instance.Add(asset);
                TimelineEditor.Clips.Add([clip]);
            }
        }

        return new CameraBuildResult { Clip = clip, Keys = positionKeys.Count, Fov = fov, Note = note };
    }

    /// <summary>The angle equal to <paramref name="value"/> (mod 360) that is closest to <paramref name="previous"/>.</summary>
    private static double Unwrap(double value, double previous)
    {
        double d = value - previous;
        d -= 360.0 * Math.Round(d / 360.0);
        return previous + d;
    }
}
