namespace SparkyEdit.PlaybackPipeline.AudioOutput;

using SparkyEdit.AssetPanel;
using SparkyEdit.PlaybackPipeline.FrameScheduling;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;

/// <summary>
/// UI thread. Turns a 3D speaker clip (an audio clip whose Transform has the "3D" switch on) into a <see cref="SpatialDesc"/>: where the speaker is over time (its Transform, keyframes included), where the listener is
/// (the camera clip, or the default camera; or the Scene Viewer's camera with <see cref="SceneSettings.ListenerFollowsViewer"/>), and the room around them (the 3D models and cubes of the timeline, at every key).
/// Units: one metre = <see cref="ScenePolicy.ModelUnitWorld"/> world units, so a model made in metres, at Scale 100 %, is its real size.
/// </summary>
internal static class SpatialPlanner
{
    private const int TargetBlock = 12000;      // 0.25 s between filters
    private const int MaxKeys = 96;
    private const long SceneBudgetMs = 400;     // sampling the scene is UI thread work: after this long the rest of the keys reuse the last room / camera

    private static readonly float[] QualityRays = [8000, 30000, 100000, 300000];
    private static readonly int[] QualityBounces = [20, 32, 48, 64];
    private static readonly float[] QualityTail = [1.0f, 1.5f, 2.0f, 2.5f];

    /// <summary>The speaker's position (metres) and front (unit) out of the parameters of the Spatial stage ([1..3] x y z, [4] yaw, [5] pitch). Shared with <see cref="SpatialLive"/>.</summary>
    public static void SpeakerPose(float[] p, out Vector3 speaker, out Vector3 front)
    {
        speaker = new Vector3(p[1], p[2], p[3]);
        float yaw = p[4] * MathF.PI / 180f, pitch = p[5] * MathF.PI / 180f;
        front = Vector3.Normalize(new Vector3(MathF.Sin(yaw) * MathF.Cos(pitch), MathF.Sin(pitch), MathF.Cos(yaw) * MathF.Cos(pitch)));
    }

    /// <summary>Width / height of the canvas of this timeline (what the Transform's Position percent of the canvas is measured against).</summary>
    public static double CanvasAspect(Timeline root)
    {
        int cw = root.Width > 0 ? root.Width : ProjectResolution.DefaultWidth;
        int ch = root.Height > 0 ? root.Height : ProjectResolution.DefaultHeight;
        return cw / (double)Math.Max(1, ch);
    }

    /// <returns>null when the clip has no 3D speaker effect that can ever be on.</returns>
    public static SpatialDesc? TryBuild(Timeline root, AudioSegment seg)
    {
        AudioFxStage? stage = null;
        foreach (AudioFxStage s in seg.Fx!.Stages)
        {
            if (s.Mode == AudioFxModes.Spatial)
            {
                stage = s;
                break;
            }
        }
        if (stage == null || stage.Params.Length < 12)
            return null;
        AudioFxParam threeD = stage.Params[0];
        if (threeD.Track is not { Keys.Count: > 0 } && threeD.Static < 0.5)
            return null; // 3D is off and not animated: plain 2D

        long frames64 = seg.N1 - seg.N0;
        if (frames64 <= 0 || frames64 > int.MaxValue / 2)
            return null;
        int frames = (int)frames64;

        float[] p = new float[AudioFxStage.MaxParams];
        stage.Fill(p, seg.N0);

        int quality = Math.Clamp((int)MathF.Round(p[10]), 0, 3);
        bool raytrace = p[8] >= 0.5f;
        var settings = new SpatialSettings(
            raytrace,
            p[11] >= 0.5f,
            Math.Clamp(p[6] / 100f, 0f, 1f),
            Math.Clamp(p[9] / 100f, 0.1f, 3f),
            (int)QualityRays[quality],
            QualityBounces[quality],
            raytrace ? (int)(QualityTail[quality] * AudioEngine.SampleRate) : 2400);

        int block = Math.Max(TargetBlock, (int)Math.Ceiling(frames / (double)(MaxKeys - 1)));
        int keyCount = (int)Math.Ceiling(frames / (double)block) + 1;

        double fps = AudioPlanBuilder.Fps(root);
        int cw = root.Width > 0 ? root.Width : ProjectResolution.DefaultWidth;
        int ch = root.Height > 0 ? root.Height : ProjectResolution.DefaultHeight;
        float perMetre = (float)ScenePolicy.ModelUnitWorld;   // world units per metre

        // Settings > Audio > "Listener follows the Scene Viewer camera": the ears stand at the viewer's navigation camera instead of the timeline's camera
        bool viewerListens = SceneListener.TryGet(out Vector3 viewerEye, out Vector3 viewerRight);

        var keys = new SpatialKey[keyCount];
        var epochs = new List<SpatialEpoch>();
        SpatialInstance[]? lastInstances = null;
        int lastEpoch = 0;
        Vector3 lastHead = default, lastRight = Vector3.UnitX;
        bool haveScene = false;
        Stopwatch clock = Stopwatch.StartNew();
        int budgetReused = 0;   // keys that reused the previous room / camera because the time budget ran out (makes the key depend on how fast this PC was)

        for (int k = 0; k < keyCount; k++)
        {
            long n = Math.Clamp(seg.N0 + ((long)k * block), seg.N0, seg.N1 - 1);
            stage.Fill(p, n);

            SpeakerPose(p, out Vector3 speaker, out Vector3 front);

            Vector3 head, right;
            if (haveScene && clock.ElapsedMilliseconds > SceneBudgetMs)
            {
                head = lastHead;
                right = lastRight;
                budgetReused++;
            }
            else
            {
                int frame = Math.Max(0, (int)Math.Floor(n / (double)AudioEngine.SampleRate * fps));
                ResolveResult resolved = ClipResolver.Resolve(root, frame);
                SceneCamera? cam = viewerListens ? null : SceneBuilder.CameraOf(resolved, frame, cw, ch);
                if (viewerListens)
                {
                    head = viewerEye / perMetre;
                    right = viewerRight.LengthSquared() > 1e-8f ? Vector3.Normalize(viewerRight) : Vector3.UnitX;
                }
                else if (cam is { } c && Matrix4x4.Invert(c.View, out Matrix4x4 inv))
                {
                    head = Vector3.Transform(new Vector3(0f, 0f, (float)c.Distance), inv) / perMetre;
                    Vector3 rv = Vector3.TransformNormal(Vector3.UnitX, inv);
                    right = rv.LengthSquared() > 1e-8f ? Vector3.Normalize(rv) : Vector3.UnitX;
                }
                else
                {
                    head = new Vector3(0f, 0f, (float)SceneProjection.CameraDistance) / perMetre;
                    right = Vector3.UnitX;
                }

                lastInstances = RoomOf(resolved, frame, cw, ch, perMetre);
                lastHead = head;
                lastRight = right;
                haveScene = true;
                lastEpoch = EpochOf(epochs, lastInstances);
            }

            keys[k] = new SpatialKey(speaker, front, head, right, lastEpoch);
        }

        // nothing moves at all: one filter for the whole sound (much cheaper on the GPU)
        bool still = epochs.Count <= 1;
        for (int k = 1; still && k < keys.Length; k++)
            still = keys[k] == keys[0];
        if (still)
            keys = [keys[0]];

        // The cache key is made of CONTENT only (never object identity: RuntimeHelpers.GetHashCode of the WavSource / ModelData changes whenever
        // WavCache.Clear() or the parsed-model cache replaces the object, which orphaned the finished render and made the speaker silent again).
        // It is built in groups so the 3D speaker debugger can tell which group changed between two builds of the same clip.
        ulong sourceFingerprint = SpatialDebug.SourceFingerprint(seg.Source);

        var hSource = SpatialHasher.Create();
        hSource.Add(sourceFingerprint);

        var hTiming = SpatialHasher.Create();
        hTiming.Add(seg.Pos0);
        hTiming.Add(seg.Step);
        hTiming.Add(frames);
        hTiming.Add(block);

        var hSettings = SpatialHasher.Create();
        hSettings.Add(settings.Raytrace);
        hSettings.Add(settings.AlignDirect);
        hSettings.Add(settings.Directivity);
        hSettings.Add(settings.Absorption);
        hSettings.Add(settings.Rays);
        hSettings.Add(settings.Bounces);
        hSettings.Add(settings.IrFrames);

        // the live stream: the same clip, whatever the speaker / camera / room do (those are fed to it hop by hop)
        var hStream = SpatialHasher.Create();
        hStream.Add(hSource.Value);
        hStream.Add(seg.N0);
        hStream.Add(seg.Pos0);
        hStream.Add(seg.Step);
        hStream.Add(frames);
        hStream.Add(hSettings.Value);

        var hKeys = SpatialHasher.Create();
        hKeys.Add(keys.Length);
        foreach (SpatialKey key in keys)
        {
            hKeys.Add(key.Speaker);
            hKeys.Add(key.Front);
            hKeys.Add(key.Head);
            hKeys.Add(key.Right);
            hKeys.Add(key.Epoch);
        }

        var hRoom = SpatialHasher.Create();
        var hIdentity = SpatialHasher.Create();   // the OLD key input, only shown in the debug log: it changes while the content does not
        hIdentity.Add(RuntimeHelpers.GetHashCode(seg.Source));
        int instanceCount = 0;
        foreach (SpatialEpoch e in epochs)
        {
            hRoom.Add(e.Instances.Length);
            foreach (SpatialInstance inst in e.Instances)
            {
                hRoom.Add(SpatialDebug.MeshFingerprint(inst.MeshKey));
                hRoom.Add(inst.World);
                hIdentity.Add(RuntimeHelpers.GetHashCode(inst.MeshKey));
                instanceCount++;
            }
        }

        var h = SpatialHasher.Create();
        h.Add(hSource.Value);
        h.Add(hTiming.Value);
        h.Add(hSettings.Value);
        h.Add(hKeys.Value);
        h.Add(hRoom.Value);

        SpatialTrace? trace = null;
        if (SpatialDebug.Enabled)
        {
            string clipId = System.IO.Path.GetFileName(seg.Source.FilePath) + "@" + seg.N0;
            trace = new SpatialTrace
            {
                ClipId = clipId,
                Total = h.Value,
                KeyData = keys,
                Parts =
                [
                    ("source", hSource.Value),
                    ("timing", hTiming.Value),
                    ("settings", hSettings.Value),
                    ("keys", hKeys.Value),
                    ("room", hRoom.Value),
                ],
                Facts = $"| {frames / (double)AudioEngine.SampleRate:0.0}s, {keys.Length} key(s) of {keyCount}, {epochs.Count} epoch(s), {instanceCount} instance(s), quality {quality}, {(raytrace ? "ray traced" : "direct only")}, "
                        + $"listener={(viewerListens ? "SCENE VIEWER camera (it moves whenever you navigate the viewer; eye " + viewerEye + ")" : "timeline camera")}, "
                        + $"sceneBudgetReusedKeys={budgetReused}{(budgetReused > 0 ? " (!! the room/camera of those keys depends on how fast this PC was: the key can differ between builds)" : "")}, "
                        + $"objectIdentityHash={(hIdentity.Value & 0xFFFFFFFFUL):x8} (old key input: if THIS changes while the key does not, the old identity key was the bug)",
            };
            SpatialDebug.RecordBuild(trace);
        }

        return new SpatialDesc
        {
            Source = seg.Source,
            Pos0 = seg.Pos0,
            Step = seg.Step,
            Frames = frames,
            Keys = keys,
            BlockFrames = block,
            Epochs = [.. epochs],
            Settings = settings,
            Hash = h.Value,
            StreamHash = hStream.Value,
            Stage = stage,
            ViewerListens = viewerListens,
            N0 = seg.N0,
            Trace = trace,
        };
    }

    /// <summary>The index of an epoch with exactly these instances (a new one when the room changed).</summary>
    private static int EpochOf(List<SpatialEpoch> epochs, SpatialInstance[] instances)
    {
        for (int i = epochs.Count - 1; i >= Math.Max(0, epochs.Count - 4); i--)
        {
            SpatialInstance[] other = epochs[i].Instances;
            if (other.Length != instances.Length)
                continue;
            bool same = true;
            for (int j = 0; same && j < other.Length; j++)
                same = other[j] == instances[j];
            if (same)
                return i;
        }
        epochs.Add(new SpatialEpoch { Instances = instances });
        return epochs.Count - 1;
    }

    /// <summary>The solid things of the 3D scene at one frame, in metres: imported models (their real triangles, materials by name) and cube objects.</summary>
    private static SpatialInstance[] RoomOf(ResolveResult resolved, int frame, int cw, int ch, float perMetre)
    {
        RenderScene scene = SceneBuilder.Build(resolved, frame, cw, ch, null, useCameraClip: false);
        var list = new List<SpatialInstance>();
        Matrix4x4 toMetres = Matrix4x4.CreateScale(1f / perMetre);

        foreach (RenderLayer layer in scene.Layers)
        {
            if (!layer.InScene3D || layer.MeshWorld is not { } world)
                continue;

            if (layer.Source.Asset is ModelAsset model)
            {
                ModelData? data = ModelImporter.TryLoad(model, out _);
                if (data == null || data.Radius <= 1e-9f)
                    continue;
                // file units -> the renderer's unit mesh (centred, diameter 1) -> world -> metres
                Matrix4x4 m = Matrix4x4.CreateTranslation(-data.Center) * Matrix4x4.CreateScale(0.5f / data.Radius) * world * toMetres;
                list.Add(new SpatialInstance(data, m));
            }
            else if (layer.Source.Asset is PrimitiveAsset { Shape: PrimitiveShape.Cube })
            {
                list.Add(new SpatialInstance(SpatialMeshes.Cube, world * toMetres));
            }
        }
        return [.. list];
    }
}
