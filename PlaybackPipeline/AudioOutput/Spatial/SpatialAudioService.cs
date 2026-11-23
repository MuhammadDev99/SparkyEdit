namespace SparkyEdit.PlaybackPipeline.AudioOutput;

using SparkyEdit.PlaybackPipeline.SceneComposition;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;

/// <summary>
/// The OFFLINE side of the 3D speakers (export) and the GPU / mesh bookkeeping the live engine uses.
/// Playback does not render here any more: <see cref="SpatialLive"/> renders each speaker hop by hop while it plays. <see cref="Submit"/> only lets it prepare the meshes of a new plan.
/// Export: <see cref="RenderBlocking"/> renders every speaker of the plan in one go (the whole clip, <c>art_render</c>) and marks its segments <see cref="AudioSegment.SpatialOffline"/>, so
/// <see cref="SpatialFx"/> plays the finished render (<see cref="TryGet"/>) instead of the live stream, and the file never has silence in it.
/// Every offline native call and every mesh registration happens under <see cref="_gpu"/>, one at a time.
/// </summary>
internal static class SpatialAudioService
{
    private const long CacheBytes = 768L * 1024 * 1024;

    private static readonly ConcurrentDictionary<ulong, SpatialBake> Cache = new();
    private static readonly Queue<ulong> CacheOrder = new();
    private static long _cacheBytes;

    private static readonly object _gpu = new();
    private static readonly Dictionary<object, int> Meshes = new();   // under _gpu
    private static bool _materialsSet;                                // under _gpu
    private static readonly HashSet<ulong> Failed = [];               // under _gpu
    private static readonly ConcurrentDictionary<ulong, byte> FailedMirror = new();   // the same, readable without _gpu (debugger)

    private static readonly object _q = new();
    private static HashSet<ulong> _wanted = [];

    /// <summary>The rendered sound of a job, or null (not rendered yet, or no GPU): the speaker is silent.</summary>
    public static SpatialBake? TryGet(ulong hash) => Cache.TryGetValue(hash, out SpatialBake? b) ? b : null;

    /// <summary>True when the GPU library works (known after the first render was tried).</summary>
    public static bool GpuAvailable => NativeAudioRT.Available;

    /// <summary>UI thread. A plan was built: the live engine gets the meshes of its rooms ready in the background. Nothing is rendered here (playback is live, see <see cref="SpatialLive"/>).</summary>
    public static void Submit(List<SpatialDesc> descs)
    {
        lock (_q)
        {
            HashSet<ulong> previousWanted = _wanted;
            _wanted = [];
            foreach (SpatialDesc d in descs)
                _wanted.Add(d.Hash);

            if (SpatialDebug.Enabled)
                DebugSubmitLocked(descs, previousWanted);
            ReportLocked(descs);
        }
        SpatialLive.Submit(descs);
    }

    /// <summary>Starts the GPU library once and gives it the material table. False = no GPU / no AudioRT.dll (see <see cref="NativeAudioRT.LastError"/>): the speaker is silent. Any thread.</summary>
    public static bool EnsureGpu()
    {
        lock (_gpu)
        {
            if (!NativeAudioRT.Init())
                return false;
            if (!_materialsSet)
            {
                if (!NativeAudioRT.SetMaterials(SpatialMaterials.BuildTable(), SpatialMaterials.Count))
                {
                    SparkyLogger.Log("3D speaker: materials rejected (" + NativeAudioRT.NativeError() + ")", "Audio");
                    return false;
                }
                _materialsSet = true;
            }
            return true;
        }
    }

    /// <summary>The GPU library's id of a mesh (a model or the cube), made on first use. -1 = it has no triangles. Any thread (waits for an export render in progress).</summary>
    public static int MeshId(object key)
    {
        lock (_gpu)
            return MeshOf(key);
    }

    /// <summary>Under <see cref="_q"/>. The debugger's view of one Submit: what is wanted, what is already rendered, what dropped out, and ORPHANS (a render of the same clip under another key).</summary>
    private static void DebugSubmitLocked(List<SpatialDesc> descs, HashSet<ulong> previousWanted)
    {
        SpatialDebug.Log($"submit: plan wants {descs.Count} speaker(s) (played LIVE on the GPU, see 'live:' lines); the offline cache (export) holds {Cache.Count} render(s), {_cacheBytes / (1024 * 1024)} MB");
        foreach (SpatialDesc d in descs)
            SpatialDebug.Log($"submit:   {d.Trace?.ClipId ?? "?"} stream={SpatialDebug.Hex(d.StreamHash)} key={SpatialDebug.Hex(d.Hash)}{(Cache.ContainsKey(d.Hash) ? " (an offline render exists too)" : string.Empty)}");
        foreach (ulong old in previousWanted)
        {
            if (!_wanted.Contains(old))
                SpatialDebug.Log($"submit:   no longer wanted: {SpatialDebug.ClipIdOf(old) ?? "?"} key={SpatialDebug.Hex(old)}");
        }
    }

    /// <summary>For the debugger (any thread): why is this key silent right now?</summary>
    public static string DescribeMiss(ulong hash)
    {
        bool wanted;
        lock (_q)
            wanted = _wanted.Contains(hash);
        string clip = SpatialDebug.ClipIdOf(hash) ?? "?";
        string gpu = NativeAudioRT.Available ? "GPU ready (" + NativeAudioRT.DeviceName + ")" : "GPU NOT available (" + NativeAudioRT.LastError + ")";
        return $"clip={clip} key={SpatialDebug.Hex(hash)} wantedByPlan={wanted} {gpu}; live hops that were not ready when the audio thread needed them are silent (the 'live:' lines say how long the GPU took per hop). "
             + (!wanted ? "The playing plan is NOT the one last built (a newer plan replaced it, or the engine still plays an old plan). " : string.Empty);
    }

    private static string _lastReport = string.Empty;

    /// <summary>Under <see cref="_q"/>. No fallback exists, so every state a speaker can be silent in is written to the log (once per change): wanted / ready / waiting, and whether the GPU ray tracer works.</summary>
    private static void ReportLocked(List<SpatialDesc> descs)
    {
        if (descs.Count == 0)
        {
            _lastReport = string.Empty;
            return;
        }
        string gpu = NativeAudioRT.Available ? "GPU ready (" + NativeAudioRT.DeviceName + ")" : "GPU not started yet";
        string report = $"3D speaker: {descs.Count} in the plan, rendered live while playing; {gpu}. A hop the GPU has not finished in time is silent (no fallback).";
        if (report != _lastReport)
        {
            _lastReport = report;
            SparkyLogger.Log(report, "Audio");
        }
    }

    /// <summary>Export: renders every 3D speaker of the plan that is not rendered yet, and returns when all are done (a speaker that cannot be rendered throws: an export never silently has a missing speaker).</summary>
    public static void RenderBlocking(AudioPlan plan, CancellationToken ct, Action<double>? progress = null)
    {
        List<SpatialDesc> todo = [];
        foreach (AudioSegment s in plan.Segments)
        {
            if (s.Spatial == null)
                continue;
            s.SpatialOffline = true;   // this plan is exported: its 3D speakers play the finished render, not a live stream
            if (!Cache.ContainsKey(s.Spatial.Hash))
                todo.Add(s.Spatial);
        }

        for (int i = 0; i < todo.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            SpatialDesc d = todo[i];
            lock (_gpu)
            {
                if (!Cache.ContainsKey(d.Hash) && !Failed.Contains(d.Hash))
                    RenderLocked(d, new int[1], publish: true);
            }
            progress?.Invoke((i + 1) / (double)todo.Count);

            // no fallback: a speaker that could not be rendered (no GPU, no AudioRT.dll, a failed or cancelled render) fails the export instead of leaving silence in the file
            if (!Cache.ContainsKey(d.Hash))
                throw new InvalidOperationException("A 3D speaker could not be rendered (" + (NativeAudioRT.Available ? "the GPU render failed, see the log" : "the GPU audio ray tracer is not available: " + NativeAudioRT.LastError) + "), so the export was stopped.");
        }
    }

    // ---------------------------------------------------------------------------------------------------------------------- the render

    private static void MarkFailed(SpatialDesc d, string why)
    {
        Failed.Add(d.Hash);
        FailedMirror[d.Hash] = 1;
        SpatialDebug.Log($"render FAILED for {d.Trace?.ClipId ?? "?"} key={SpatialDebug.Hex(d.Hash)} ({why}). This key is never retried: the speaker stays silent until the plan produces another key (edit the clip).");
    }

    private static void RenderLocked(SpatialDesc d, int[] cancelFlag, bool publish)
    {
        if (!EnsureGpu())
        {
            MarkFailed(d, "see the log line before this one");
            return;
        }

        // meshes
        var epochs = new ArtEpochN[d.Epochs.Length];
        var pins = new GCHandle[d.Epochs.Length];
        GCHandle flagPin = GCHandle.Alloc(cancelFlag, GCHandleType.Pinned);
        try
        {
            for (int e = 0; e < d.Epochs.Length; e++)
            {
                SpatialInstance[] src = d.Epochs[e].Instances;
                var list = new List<ArtInstanceN>(src.Length);
                foreach (SpatialInstance inst in src)
                {
                    int mesh = MeshOf(inst.MeshKey);
                    if (mesh >= 0)
                        list.Add(new ArtInstanceN { Mesh = mesh, World = inst.World });
                }
                ArtInstanceN[] arr = list.ToArray();
                if (arr.Length > 0)
                {
                    pins[e] = GCHandle.Alloc(arr, GCHandleType.Pinned);
                    epochs[e] = new ArtEpochN { Instances = pins[e].AddrOfPinnedObject(), Count = arr.Length };
                }
                else
                {
                    epochs[e] = new ArtEpochN { Instances = IntPtr.Zero, Count = 0 };
                }
            }

            var keys = new ArtKeyframeN[d.Keys.Length];
            for (int k = 0; k < keys.Length; k++)
            {
                SpatialKey key = d.Keys[k];
                keys[k] = new ArtKeyframeN
                {
                    Ex = key.Speaker.X, Ey = key.Speaker.Y, Ez = key.Speaker.Z,
                    Fx = key.Front.X, Fy = key.Front.Y, Fz = key.Front.Z,
                    Hx = key.Head.X, Hy = key.Head.Y, Hz = key.Head.Z,
                    Rx = key.Right.X, Ry = key.Right.Y, Rz = key.Right.Z,
                    Epoch = Math.Clamp(key.Epoch, 0, Math.Max(0, epochs.Length - 1)),
                };
            }

            float[] mono = new float[d.Frames];
            if (!d.Source.TryReadMono(mono, mono.Length, d.Pos0, d.Step))
            {
                SparkyLogger.Log("3D speaker: render skipped, the sound file could not be read (closed, or still being cached). It is rendered when the audio plan is built again.", "Audio");
                SpatialDebug.Log($"render: NOT RENDERED {d.Trace?.ClipId ?? "?"} key={SpatialDebug.Hex(d.Hash)}: TryReadMono failed (WavSource closed by WavCache.Clear while queued, or the file is being rewritten). Nothing retries this until the next plan build, so the speaker stays silent meanwhile.");
                return;
            }

            SpatialSettings s = d.Settings;
            SparkyLogger.Log($"3D speaker: offline render for the export started ({d.Frames / (double)AudioEngine.SampleRate:0.0} s of sound, {keys.Length} keys, {s.Rays} rays each, {(s.Raytrace ? "ray traced" : "direct only")}); the export waits for it", "Audio");
            var job = new ArtJobN
            {
                SampleRate = AudioEngine.SampleRate,
                InFrames = d.Frames,
                KeyCount = keys.Length,
                BlockFrames = d.BlockFrames,
                IrFrames = s.IrFrames,
                RaysPerKey = s.Rays,
                MaxBounces = s.Bounces,
                Raytrace = s.Raytrace ? 1 : 0,
                AlignDirect = s.AlignDirect ? 1 : 0,
                Directivity = s.Directivity,
                AbsorptionScale = s.Absorption,
                ScatterScale = 1f,
                TransmissionScale = 1f,
                AirScale = 1f,
                SpeedOfSound = 343f,
                EarSpacing = 0.18f,
                EarlySeconds = 0.08f,
                Seed = (uint)(d.Hash & 0xFFFFFFFF) | 1u,
            };

            float[] left = new float[d.Frames + s.IrFrames];
            float[] right = new float[d.Frames + s.IrFrames];
            long t0 = Stopwatch.GetTimestamp();
            int rc = NativeAudioRT.Render(ref job, keys, epochs, mono, left, right, flagPin.AddrOfPinnedObject());
            double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;

            if (rc != 0)
            {
                if (cancelFlag[0] != 0)
                {
                    SparkyLogger.Log("3D speaker: render cancelled (the plan changed while it ran). It is rendered again when wanted.", "Audio");
                    SpatialDebug.Log($"render: CANCELLED {d.Trace?.ClipId ?? "?"} key={SpatialDebug.Hex(d.Hash)} (the plan no longer wanted this key; if you did not edit the clip, the key changed between plan builds)");
                    return;
                }
                SparkyLogger.Log("3D speaker: GPU render failed (" + NativeAudioRT.NativeError() + ")", "Audio");
                MarkFailed(d, "see the log line before this one");
                return;
            }

            // the sound after the end of the clip is not played: keep the segment's length only
            Array.Resize(ref left, d.Frames);
            Array.Resize(ref right, d.Frames);
            SparkyLogger.Log($"3D speaker: rendered {d.Frames / (double)AudioEngine.SampleRate:0.0} s of sound ({keys.Length} keys, {s.Rays} rays each) in {ms:0} ms on {NativeAudioRT.DeviceName}", "Audio");
            if (publish)
            {
                Store(d.Hash, new SpatialBake { L = left, R = right });
                SpatialDebug.Log($"render: STORED {d.Trace?.ClipId ?? "?"} key={SpatialDebug.Hex(d.Hash)} in {ms:0} ms; offline cache now {Cache.Count} render(s), {_cacheBytes / (1024 * 1024)} MB");
            }
        }
        finally
        {
            flagPin.Free();
            foreach (GCHandle p in pins)
            {
                if (p.IsAllocated)
                    p.Free();
            }
        }
    }

    private static void Store(ulong hash, SpatialBake bake)
    {
        lock (CacheOrder)
        {
            Cache[hash] = bake;
            CacheOrder.Enqueue(hash);
            _cacheBytes += bake.Bytes;
            while (_cacheBytes > CacheBytes && CacheOrder.Count > 1)
            {
                ulong old = CacheOrder.Dequeue();
                if (old != hash && Cache.TryRemove(old, out SpatialBake? gone))
                {
                    _cacheBytes -= gone.Bytes;
                    SpatialDebug.Log($"cache: EVICTED {SpatialDebug.ClipIdOf(old) ?? "?"} key={SpatialDebug.Hex(old)} ({gone.Bytes / (1024 * 1024)} MB) to stay under {CacheBytes / (1024 * 1024)} MB");
                }
            }
        }
    }

    // ---------------------------------------------------------------------------------------------------------------------- meshes

    private static int MeshOf(object key)
    {
        if (Meshes.TryGetValue(key, out int id))
            return id;

        id = key is ModelData model ? CreateModelMesh(model) : CreateCubeMesh();
        Meshes[key] = id;
        return id;
    }

    private static int CreateCubeMesh()
    {
        float[] pos =
        [
            -.5f, -.5f, -.5f,  .5f, -.5f, -.5f,  .5f, .5f, -.5f,  -.5f, .5f, -.5f,
            -.5f, -.5f, .5f,   .5f, -.5f, .5f,   .5f, .5f, .5f,   -.5f, .5f, .5f,
        ];
        uint[] idx = [0, 1, 2, 0, 2, 3, 4, 6, 5, 4, 7, 6, 0, 4, 5, 0, 5, 1, 3, 2, 6, 3, 6, 7, 0, 3, 7, 0, 7, 4, 1, 5, 6, 1, 6, 2];
        byte[] mat = new byte[12];
        return NativeAudioRT.MeshCreate(pos, 8, idx, mat);
    }

    private static int CreateModelMesh(ModelData model)
    {
        int vertexTotal = 0, indexTotal = 0;
        foreach (ModelPart part in model.Parts)
        {
            vertexTotal += part.Positions.Length;
            indexTotal += part.Indices.Length / 3 * 3;
        }
        if (vertexTotal == 0 || indexTotal == 0)
            return -1;

        float[] pos = new float[vertexTotal * 3];
        uint[] idx = new uint[indexTotal];
        byte[] mat = new byte[indexTotal / 3];
        int v = 0, ii = 0, tri = 0;
        foreach (ModelPart part in model.Parts)
        {
            byte m = SpatialMaterials.FromName(part.Material.Name);
            Vector3[] p = part.Positions;
            for (int i = 0; i < p.Length; i++)
            {
                pos[((v + i) * 3) + 0] = p[i].X;
                pos[((v + i) * 3) + 1] = p[i].Y;
                pos[((v + i) * 3) + 2] = p[i].Z;
            }
            int n = part.Indices.Length / 3 * 3;
            for (int i = 0; i < n; i++)
                idx[ii + i] = (uint)(v + part.Indices[i]);
            for (int t = 0; t < n / 3; t++)
                mat[tri + t] = m;
            v += p.Length;
            ii += n;
            tri += n / 3;
        }
        return NativeAudioRT.MeshCreate(pos, vertexTotal, idx, mat);
    }
}
