namespace SparkyEdit.PlaybackPipeline.AudioOutput;

using SparkyEdit.PlaybackPipeline.SceneComposition;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Threading;

/// <summary>
/// The LIVE 3D speaker: while the timeline plays, the GPU renders each 3D speaker hop by hop (1024 samples = 21 ms) a few hops ahead of the audio playhead, from where the speaker, the listener
/// and the room are RIGHT THEN. A speaker that moves (its Transform keyframes), a camera that moves, a car that drives through the room all work, with Doppler, because the direct sound is read
/// from the source with a moving delay and the room filter is re-traced whenever a pose changed (see Native\AudioRT\AudioRT.h, art_stream_*).
///
/// Threads
///   UI / engine:   <see cref="SetPlan"/> (the plan being played), <see cref="Submit"/> (a plan was built: meshes are prepared in the background), <see cref="Prime"/> / <see cref="Stop"/> (playback starts, seeks, stops).
///   Worker:        ONE below-normal thread. It owns every native stream call (create, reset, step, collect, destroy), so a stream is never used from two threads at once.
///   Audio thread:  <see cref="PublishPlayhead"/> and <see cref="TryFill"/>: lock free, no allocation. It only reads the finished hops from a per-stream ring.
///
/// There is NO fallback: a hop that is not ready when the audio thread needs it is silence (counted and logged by <see cref="SpatialDebug"/>), never a different sound.
/// The stream's timeline is the SEGMENT's own output samples (hop m = segment samples [m * Hop, (m + 1) * Hop)), and the source is pushed already resampled / reversed into that timeline, so clip speed,
/// reverse and the file's sample rate need no special handling in the native code.
/// </summary>
internal static class SpatialLive
{
    public const int Hop = 2048;   // 43 ms at 48 kHz: half the per-hop fixed GPU cost (launches, filter swap, FFT setup) of 1024; the direct sound / Doppler still follows the poses at every hop

    private const int OutSlots = 64;                          // finished hops kept per stream (1.4 s)
    private const int MinLead = 2;                            // hops kept queued beyond the one the audio thread is playing when all is well (~85 ms) ...
    private const int MaxLead = 6;                            // ... and when the GPU is struggling (~255 ms): every miss raises a stream's lead, a clean stretch lowers it again
    private const long LeadCalmTicks = 4;                     // seconds without a miss before the lead goes down by one hop
    private const double MaxDelayStep = 0.12 * Hop;           // samples the direct delay may change in ONE hop (12 % Doppler): a camera that jumped, or a burst of hops after a stall, must not chirp
    private const float ListenerSmooth = 0.4f;                // share of the gap to the viewer camera the delay's listener position closes per hop
    private const long RetryTicksDiv = 10;                    // a failed stream is retried after 1/10 s (it used to be 2 s of silence)
    private const int MaxInFlight = 3;                        // on the GPU at once
    private const int LeadSamples = AudioEngine.SampleRate / 2;   // a stream is created / warmed up this long before its clip starts
    private const int KeepAfterSamples = 2 * AudioEngine.SampleRate;   // ... and kept this long after its clip ended
    private const float SpeedOfSound = 343f;
    private const int PushChunk = 4096;
    private const int MaxInstances = 1024;
    private const int Pre = 16;                               // ART_PRE of the native resampler
    private const double HopMs = Hop * 1000.0 / AudioEngine.SampleRate;
    // GPU budget: the tracer is the expensive part, so it is bounded HARD (no table entry above 1500 rays, never more than LiveMaxBounces bounces) and the governor below can only go DOWN from the
    // planner's setting or up to this small ceiling, it can no longer grow quality until the GPU is busy.
    private static readonly int[] RayTable = [512, 1000, 1500];
    private const int LiveMaxBounces = 10;
    private const float LiveMaxTailSeconds = 1.0f;                 // the convolution cost grows with the tail (partitions per hop)
    // Re-trace cadence. It is driven by TIME, never by "the camera stood still": anything that moved (camera, speaker, cars, doors) is picked up at the next due re-trace, so a busy city street is traced
    // at the cadence, an empty static scene is not traced at all (nothing changed, the filter is still exact). The direct sound (delay / Doppler) is computed on the CPU for EVERY hop regardless.
    private const double TraceIntervalMs = 100.0;                  // regular re-trace period while something changes (~10 Hz)
    private const double TraceMinIntervalMs = 40.0;                // shortest gap even in an emergency (one hop at the 2048 hop)
    private const float TraceJumpMetres = 1.5f;                    // moved this far since the last trace: the filter is wrong, do not wait for the cadence
    private const float TraceJumpDegrees = 35f;                    // the speaker / head turned this much since the last trace: same

    // ---------------------------------------------------------------------------------------------------------------------- streams

    private sealed class LiveStream
    {
        public LiveStream(ulong key)
        {
            Key = key;
            OutL = new float[OutSlots][];
            OutR = new float[OutSlots][];
            OutId = new long[OutSlots];
            for (int i = 0; i < OutSlots; i++)
            {
                OutL[i] = new float[Hop];
                OutR[i] = new float[Hop];
                OutId[i] = -1;
            }
        }

        public readonly ulong Key;
        public volatile SpatialDesc Desc = null!;

        // output ring: written by the worker, read by the audio thread (see TryFill)
        public readonly float[][] OutL, OutR;
        public readonly long[] OutId;
        public long Misses;                       // audio thread: samples that were not ready (reset by the 5 s report)
        public long MissTotal;                    // audio thread: the same, never reset (the worker raises the lead when it grows)
        public volatile bool ForceReset;          // Prime: restart at the playhead
        public volatile bool Retired;             // the plan no longer has this clip: the worker destroys the stream
        public volatile bool Dead;                // creation failed (no GPU ...): never retried for this stream
        public long ReadyUpTo = -1;               // highest hop collected (Volatile)

        // ---- worker only
        public int Handle = -1;
        public bool Primed;
        public long NextHop, FirstHop;
        public int InFlight;
        public long PushedEnd;
        public bool CarryValid;
        public double Carry;
        public double DRef;
        public long MissSeen, LeadTs;
        public int Lead = MinLead + 1;
        public bool DRefValid;
        public Vector3 SmHead;
        public bool SmValid;
        public int RayLevel = 1, GoodStreak;
        public int Rays = RayTable[1];
        public long RetryAt;
        public int MaxInst;

        public bool HaveTrace;
        public float GainRef = 1f, GainCarry = 1f;     // distance (m) the filter in effect was traced at / input gain at the end of the last queued hop
        public long LastTraceHop = long.MinValue;     // hop of the last filter rebuild (cadence)
        public Vector3 TracedSpeaker, TracedFront, TracedHead, SynthRight;

        public ArtInstanceN[] SceneBuf = new ArtInstanceN[8];
        public ArtInstanceN[] LastScene = new ArtInstanceN[8];
        public int LastSceneCount = -1;

        public SpatialDesc? MeshDesc;
        public int[][] MeshIds = [];

        public readonly float[] CL = new float[Hop], CR = new float[Hop];
        public readonly float[] P = new float[AudioFxStage.MaxParams];
        public float[] Mono = new float[PushChunk];

        // stats (worker)
        public int StatHops;
        public double StatMs, StatMaxMs;
        public int StatRetraces;
        public long StatTs = Stopwatch.GetTimestamp();
    }

    private static readonly object _lock = new();
    private static Dictionary<ulong, LiveStream> _streams = [];       // copy on write: the audio thread reads it without a lock
    private static LiveStream[] _snapshot = [];
    private static readonly List<LiveStream> _retired = [];
    private static readonly List<SpatialDesc> _prep = [];
    private static readonly HashSet<int> _prepared = [];              // worker only
    private static Thread? _worker;

    private static long _playhead;                                    // timeline sample the audio thread plays next (Volatile)
    private static volatile bool _playing;
    private static volatile bool _holdPublish;                        // Prime is running: the audio thread's (old) position must not override the new one

    /// <summary>Audio thread, every block, before it mixes: the timeline sample it is about to play. No lock.</summary>
    public static void PublishPlayhead(long sample)
    {
        if (!_holdPublish)
            Volatile.Write(ref _playhead, sample);
    }

    // ---------------------------------------------------------------------------------------------------------------------- plan

    /// <summary>A plan was built (UI thread): get the meshes of its rooms ready in the background, so the first hop of a speaker does not wait for a BVH.</summary>
    public static void Submit(List<SpatialDesc> descs)
    {
        if (descs.Count == 0)
            return;
        lock (_lock)
        {
            _prep.AddRange(descs);
            EnsureWorkerLocked();
            Monitor.PulseAll(_lock);
        }
    }

    /// <summary>
    /// The plan the audio thread is about to use (engine lock, before it is current). Every 3D speaker of it is a stream; a stream that already runs for the same clip (same <see cref="SpatialDesc.StreamHash"/>)
    /// carries on with the NEW description (edited speaker / room / camera), so dragging a slider is heard within ~150 ms and does not restart the sound.
    /// </summary>
    public static void SetPlan(AudioPlan plan)
    {
        lock (_lock)
        {
            var occurrences = new Dictionary<ulong, int>();
            var next = new Dictionary<ulong, LiveStream>();
            foreach (AudioSegment seg in plan.Segments)
            {
                if (seg.Spatial is not { } d || seg.SpatialOffline)
                    continue;
                occurrences.TryGetValue(d.StreamHash, out int n);
                occurrences[d.StreamHash] = n + 1;
                ulong key = n == 0 ? d.StreamHash : d.StreamHash ^ (0x9E3779B97F4A7C15UL * (ulong)n);   // two identical clips on top of each other are two streams
                d.LiveKey = key;
                if (!_streams.TryGetValue(key, out LiveStream? st) && !next.TryGetValue(key, out st))
                    st = new LiveStream(key);
                st.Desc = d;
                next[key] = st;
            }
            foreach (KeyValuePair<ulong, LiveStream> kv in _streams)
            {
                if (!next.ContainsKey(kv.Key))
                {
                    kv.Value.Retired = true;
                    _retired.Add(kv.Value);
                }
            }
            _streams = next;
            _snapshot = [.. next.Values];
            if (next.Count > 0 || _retired.Count > 0)
                EnsureWorkerLocked();
            Monitor.PulseAll(_lock);
        }
    }

    // ---------------------------------------------------------------------------------------------------------------------- transport

    /// <summary>
    /// Playback starts at <paramref name="startSample"/> (or jumps there): every speaker that is sounding or about to sound restarts at that point, with its reverb history primed from the source before it.
    /// Blocks up to <paramref name="timeoutMs"/> until the first hops of the speakers that sound at that very moment are ready (UI thread; the audio thread is not involved).
    /// The audio thread's own playhead is ignored from here until <see cref="ReleaseHold"/> (the engine calls it once it has moved its render position), so a block rendered at the OLD position
    /// cannot send the streams back there.
    /// </summary>
    public static void Prime(long startSample, int timeoutMs = 220)
    {
        _holdPublish = true;
        Volatile.Write(ref _playhead, startSample);
        _playing = true;

        LiveStream[] streams = _snapshot;
        if (streams.Length == 0)
            return;

        {

            var waitFor = new List<(LiveStream St, long Hop)>();
            foreach (LiveStream st in streams)
            {
                SpatialDesc d = st.Desc;
                long rel = startSample - d.N0;
                if (rel < -LeadSamples || rel >= d.Frames)
                    continue;
                st.ForceReset = true;
                if (rel >= 0 && !st.Dead)
                    waitFor.Add((st, Math.Min(rel / Hop + 1, LastHop(d))));
            }
            lock (_lock)
            {
                EnsureWorkerLocked();
                Monitor.PulseAll(_lock);
            }

            long t0 = Stopwatch.GetTimestamp();
            while (true)
            {
                bool all = true;
                foreach ((LiveStream st, long hop) in waitFor)
                {
                    if (!st.Dead && (st.ForceReset || Volatile.Read(ref st.ReadyUpTo) < hop))
                        all = false;
                }
                if (all)
                    break;
                if ((Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency > timeoutMs)
                {
                    SpatialDebug.Log($"live: Prime timed out after {timeoutMs} ms: the first hops of {waitFor.Count} speaker(s) were not ready (they are silent until they are)");
                    break;
                }
                Thread.Sleep(1);
            }
        }
    }

    /// <summary>The engine moved its render position to <paramref name="sample"/> (after <see cref="Prime"/>): the audio thread's playhead counts again.</summary>
    public static void ReleaseHold(long sample)
    {
        Volatile.Write(ref _playhead, sample);
        _holdPublish = false;
    }

    /// <summary>Playback stopped: the worker stops queueing hops (what is on the GPU finishes). Streams stay alive for a quick restart.</summary>
    public static void Stop()
    {
        _playing = false;
    }

    // ---------------------------------------------------------------------------------------------------------------------- audio thread

    /// <summary>
    /// Audio thread. Copies the stream's finished samples [pos, pos + count) of the segment into l / r; what is not ready is zero. Returns how many samples were NOT ready (0 = all good).
    /// No lock, no allocation: the finished hops sit in a ring that the worker fills (an entry is invalidated before it is overwritten, so a torn read is detected).
    /// </summary>
    public static int TryFill(SpatialDesc desc, long pos, float[] l, float[] r, int count)
    {
        if (!_streams.TryGetValue(desc.LiveKey, out LiveStream? st))
        {
            Array.Clear(l, 0, count);
            Array.Clear(r, 0, count);
            return count;
        }

        int missing = 0;
        int i = 0;
        while (i < count)
        {
            long n = pos + i;
            long hop = n / Hop;
            int off = (int)(n - (hop * Hop));
            int take = Math.Min(count - i, Hop - off);
            int slot = (int)(hop % OutSlots);
            bool ok = false;
            if (Volatile.Read(ref st.OutId[slot]) == hop)
            {
                Array.Copy(st.OutL[slot], off, l, i, take);
                Array.Copy(st.OutR[slot], off, r, i, take);
                ok = Volatile.Read(ref st.OutId[slot]) == hop;
            }
            if (!ok)
            {
                Array.Clear(l, i, take);
                Array.Clear(r, i, take);
                missing += take;
            }
            i += take;
        }
        if (missing > 0)
        {
            Interlocked.Add(ref st.Misses, missing);
            Interlocked.Add(ref st.MissTotal, missing);
        }
        return missing;
    }

    // ---------------------------------------------------------------------------------------------------------------------- worker

    private static void EnsureWorkerLocked()
    {
        if (_worker != null)
            return;
        _worker = new Thread(WorkerLoop) { IsBackground = true, Name = "SpatialAudioLive", Priority = ThreadPriority.BelowNormal };
        _worker.Start();
    }

    private static long LastHop(SpatialDesc d) => Math.Max(0, (d.Frames - 1) / Hop);

    private static long FloorDiv(long a, long b) => a >= 0 ? a / b : -((-a + b - 1) / b);

    private static void WorkerLoop()
    {
        long lastReport = Stopwatch.GetTimestamp();
        while (true)
        {
            LiveStream[] streams;
            List<LiveStream>? retired = null;
            List<SpatialDesc>? prep = null;
            lock (_lock)
            {
                streams = _snapshot;
                if (_retired.Count > 0)
                {
                    retired = [.. _retired];
                    _retired.Clear();
                }
                if (_prep.Count > 0)
                {
                    prep = [.. _prep];
                    _prep.Clear();
                }
            }

            if (retired != null)
            {
                foreach (LiveStream st in retired)
                    Destroy(st);
            }
            if (prep != null)
            {
                foreach (SpatialDesc d in prep)
                {
                    try { PrepareMeshes(d); }
                    catch (Exception e) { SparkyLogger.Log("3D speaker: preparing the room failed: " + e.Message, "Audio"); }
                }
            }

            foreach (LiveStream st in streams)
            {
                try
                {
                    Service(st);
                }
                catch (Exception e)
                {
                    SparkyLogger.Log("3D speaker (live): " + e.Message, "Audio");
                    st.Primed = false;
                    st.RetryAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency / RetryTicksDiv;
                }
            }

            // sleep in the GPU's wait (no spinning) while something is on its way, otherwise a short nap
            LiveStream? busy = null;
            int busyCount = 0;
            foreach (LiveStream st in streams)
            {
                if (st.Handle >= 0 && st.InFlight > 0)
                {
                    busy ??= st;
                    busyCount++;
                }
            }
            if (busyCount > 1)
            {
                // several speakers on the GPU: never sit in the wait of one while another has a finished hop (Service polls them all), just a very short nap
                lock (_lock)
                    Monitor.Wait(_lock, 1);
            }
            else if (busy != null)
            {
                try
                {
                    CollectOne(busy, block: true);
                }
                catch (Exception e)
                {
                    SparkyLogger.Log("3D speaker (live): " + e.Message, "Audio");
                    busy.Primed = false;
                    busy.InFlight = 0;
                    busy.RetryAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency / RetryTicksDiv;
                }
            }
            else
            {
                lock (_lock)
                    Monitor.Wait(_lock, _playing ? 3 : 40);
            }

            long now = Stopwatch.GetTimestamp();
            if (now - lastReport > Stopwatch.Frequency * 5)
            {
                lastReport = now;
                foreach (LiveStream st in streams)
                    Report(st);
            }
        }
    }

    private static void Report(LiveStream st)
    {
        if (st.StatHops == 0 && Interlocked.Read(ref st.Misses) == 0)
            return;
        SpatialDesc d = st.Desc;
        long missed = Interlocked.Exchange(ref st.Misses, 0);
        SpatialDebug.Log($"live: {d.Trace?.ClipId ?? SpatialDebug.Hex(st.Key)}: {st.StatHops} hop(s) in 5 s, GPU {(st.StatHops > 0 ? st.StatMs / st.StatHops : 0):0.0} ms avg / {st.StatMaxMs:0.0} ms max of {HopMs:0.0} ms, {st.StatRetraces} retrace(s), {st.Rays} rays, {missed} sample(s) were NOT ready when the audio thread needed them");
        st.StatHops = 0;
        st.StatMs = 0;
        st.StatMaxMs = 0;
        st.StatRetraces = 0;
    }

    private static void Destroy(LiveStream st)
    {
        if (st.Handle >= 0)
        {
            try { NativeAudioRT.StreamDestroy(st.Handle); }
            catch { /* the library is gone */ }
        }
        st.Handle = -1;
        st.Primed = false;
        st.InFlight = 0;
    }

    /// <summary>One pass over a stream: collect what is finished, decide whether it must (re)start, queue more hops.</summary>
    private static void Service(LiveStream st)
    {
        SpatialDesc d = st.Desc;
        long ph = Volatile.Read(ref _playhead);
        long rel = ph - d.N0;

        if (st.Handle >= 0 && st.InFlight > 0)
        {
            while (st.InFlight > 0 && CollectOne(st, block: false)) { }
        }

        // far away from the clip (before it, or well after it): the GPU memory goes back
        if (rel < -2 * LeadSamples || rel >= d.Frames + KeepAfterSamples)
        {
            if (st.Handle >= 0 && st.InFlight == 0)
                Destroy(st);
            return;
        }
        bool near = rel >= -LeadSamples && rel < d.Frames;
        if (!near || !_playing || st.Dead)
            return;
        if (st.RetryAt != 0 && Stopwatch.GetTimestamp() < st.RetryAt)
            return;
        st.RetryAt = 0;

        long phHop = FloorDiv(rel, Hop);
        long phClamped = Math.Max(0, phHop);
        AdaptLead(st);

        if (st.Primed)
        {
            bool reset = st.ForceReset
                         || phClamped < st.FirstHop - 4                  // jumped back (a catch-up restart starts a few hops ahead of the playhead, hence the slack)
                         || phHop > st.NextHop                           // the audio thread is already past everything that was queued: catch up
                         || st.NextHop > phClamped + st.Lead + MaxInFlight + 4;   // jumped back far enough that the queue is far ahead
            if (reset)
            {
                // finish what is on the GPU (its hops are of no use) before restarting
                while (st.InFlight > 0 && CollectOne(st, block: true)) { }
                st.Primed = false;
            }
        }

        if (!st.Primed)
        {
            long hop = st.ForceReset ? phClamped : phClamped + (phHop >= 0 ? 2 + (st.Lead >> 2) : 0);   // a catch-up restart lands a little further ahead when the GPU is struggling
            if (hop > LastHop(d))
                return;
            Reset(st, d, hop);
        }

        long target = Math.Min(phHop + st.Lead, LastHop(d));
        while (st.NextHop <= target && st.InFlight < MaxInFlight)
            QueueHop(st, d, st.NextHop);
    }

    /// <summary>Worker. The lead (hops queued ahead of the playhead) follows the GPU: a miss raises it by 2 hops at once, 4 clean seconds lower it by one. Low latency when all is well, a cushion when it is not.</summary>
    private static void AdaptLead(LiveStream st)
    {
        long now = Stopwatch.GetTimestamp();
        long total = Interlocked.Read(ref st.MissTotal);
        if (st.LeadTs == 0)
            st.LeadTs = now;
        if (total != st.MissSeen)
        {
            st.MissSeen = total;
            st.Lead = Math.Min(MaxLead, st.Lead + 2);
            st.LeadTs = now;
        }
        else if (st.Lead > MinLead && now - st.LeadTs > Stopwatch.Frequency * LeadCalmTicks)
        {
            st.Lead--;
            st.LeadTs = now;
        }
    }

    // ---------------------------------------------------------------------------------------------------------------------- poses

    private static void SpeakerAt(SpatialDesc d, LiveStream st, long s, out Vector3 speaker, out Vector3 front)
    {
        d.Stage.Fill(st.P, d.N0 + s);
        SpatialPlanner.SpeakerPose(st.P, out speaker, out front);
    }

    /// <summary>The ears at segment sample <paramref name="s"/>: the Scene Viewer's camera right now (when the listener follows it), else the camera of the timeline (the keys, 0.25 s apart, interpolated).</summary>
    private static void ListenerAt(SpatialDesc d, long s, bool viewerLive, Vector3 viewerEye, Vector3 viewerRight, out Vector3 head, out Vector3 right)
    {
        if (viewerLive)
        {
            head = viewerEye / (float)ScenePolicy.ModelUnitWorld;
            right = viewerRight.LengthSquared() > 1e-8f ? Vector3.Normalize(viewerRight) : Vector3.UnitX;
            return;
        }

        SpatialKey[] keys = d.Keys;
        if (keys.Length <= 1)
        {
            head = keys[0].Head;
            right = keys[0].Right;
            return;
        }
        double kf = s / (double)d.BlockFrames;
        int k0 = (int)Math.Min(Math.Max(kf, 0.0), keys.Length - 1);
        int k1 = Math.Min(k0 + 1, keys.Length - 1);
        float t = (float)Math.Clamp(kf - k0, 0.0, 1.0);
        head = Vector3.Lerp(keys[k0].Head, keys[k1].Head, t);
        Vector3 rv = Vector3.Lerp(keys[k0].Right, keys[k1].Right, t);
        right = rv.LengthSquared() > 1e-8f ? Vector3.Normalize(rv) : keys[k0].Right;
    }

    private static bool ViewerLive(SpatialDesc d, out Vector3 eye, out Vector3 right)
    {
        eye = default;
        right = Vector3.UnitX;
        return d.ViewerListens && SceneListener.TryGet(out eye, out right);
    }

    private static double DelayAt(SpatialDesc d, LiveStream st, Vector3 speaker, Vector3 head)
    {
        double samples = Vector3.Distance(speaker, head) / SpeedOfSound * AudioEngine.SampleRate;
        return d.Settings.AlignDirect ? samples - st.DRef : samples;
    }

    private static float AngleDeg(Vector3 a, Vector3 b)
    {
        float dot = Math.Clamp(Vector3.Dot(a, b), -1f, 1f);
        return MathF.Acos(dot) * 180f / MathF.PI;
    }

    private static ArtKeyframeN KeyOf(Vector3 speaker, Vector3 front, Vector3 head, Vector3 right) => new()
    {
        Ex = speaker.X, Ey = speaker.Y, Ez = speaker.Z,
        Fx = front.X, Fy = front.Y, Fz = front.Z,
        Hx = head.X, Hy = head.Y, Hz = head.Z,
        Rx = right.X, Ry = right.Y, Rz = right.Z,
    };

    // ---------------------------------------------------------------------------------------------------------------------- room

    /// <summary>Makes the meshes of every instance of the description known to the GPU library (and builds their trees now). Worker thread.</summary>
    private static int[][] PrepareMeshes(SpatialDesc d)
    {
        if (!SpatialAudioService.EnsureGpu())
            return [];
        var ids = new int[d.Epochs.Length][];
        for (int e = 0; e < ids.Length; e++)
        {
            SpatialInstance[] inst = d.Epochs[e].Instances;
            ids[e] = new int[inst.Length];
            for (int i = 0; i < inst.Length; i++)
            {
                int id = SpatialAudioService.MeshId(inst[i].MeshKey);
                ids[e][i] = id;
                if (id >= 0 && _prepared.Add(id))
                    NativeAudioRT.MeshPrepare(id);
            }
        }
        return ids;
    }

    private static Matrix4x4 Blend(Matrix4x4 a, Matrix4x4 b, float t)
    {
        if (t <= 0f || a == b)
            return a;
        if (t >= 1f)
            return b;
        if (Matrix4x4.Decompose(a, out Vector3 sa, out Quaternion qa, out Vector3 ta) && Matrix4x4.Decompose(b, out Vector3 sb, out Quaternion qb, out Vector3 tb))
        {
            return Matrix4x4.CreateScale(Vector3.Lerp(sa, sb, t)) * Matrix4x4.CreateFromQuaternion(Quaternion.Slerp(qa, qb, t)) * Matrix4x4.CreateTranslation(Vector3.Lerp(ta, tb, t));
        }
        return Matrix4x4.Lerp(a, b, t);
    }

    private static bool Close(Matrix4x4 a, Matrix4x4 b)
    {
        return MathF.Abs(a.M11 - b.M11) < 1e-4f && MathF.Abs(a.M12 - b.M12) < 1e-4f && MathF.Abs(a.M13 - b.M13) < 1e-4f && MathF.Abs(a.M14 - b.M14) < 1e-4f
            && MathF.Abs(a.M21 - b.M21) < 1e-4f && MathF.Abs(a.M22 - b.M22) < 1e-4f && MathF.Abs(a.M23 - b.M23) < 1e-4f && MathF.Abs(a.M24 - b.M24) < 1e-4f
            && MathF.Abs(a.M31 - b.M31) < 1e-4f && MathF.Abs(a.M32 - b.M32) < 1e-4f && MathF.Abs(a.M33 - b.M33) < 1e-4f && MathF.Abs(a.M34 - b.M34) < 1e-4f
            && MathF.Abs(a.M41 - b.M41) < 1e-3f && MathF.Abs(a.M42 - b.M42) < 1e-3f && MathF.Abs(a.M43 - b.M43) < 1e-3f && MathF.Abs(a.M44 - b.M44) < 1e-4f;
    }

    /// <summary>
    /// The solid things of the room at segment sample <paramref name="s"/>: the epoch of the key before it; between two keys with a different epoch but the same things (a moving car) their matrices are blended.
    /// Sends the room to the GPU library when it differs from what it has. True = the room changed (the filter must be traced again).
    /// </summary>
    private static bool UpdateScene(SpatialDesc d, LiveStream st, long s, bool force)
    {
        if (!ReferenceEquals(st.MeshDesc, d))
        {
            st.MeshIds = PrepareMeshes(d);
            st.MeshDesc = d;
        }
        if (d.Epochs.Length == 0 || st.MeshIds.Length != d.Epochs.Length)
            return PushScene(st, 0, force);

        int e0, e1;
        float t;
        SpatialKey[] keys = d.Keys;
        if (keys.Length <= 1)
        {
            e0 = e1 = keys[0].Epoch;
            t = 0f;
        }
        else
        {
            double kf = s / (double)d.BlockFrames;
            int k0 = (int)Math.Min(Math.Max(kf, 0.0), keys.Length - 1);
            int k1 = Math.Min(k0 + 1, keys.Length - 1);
            e0 = keys[k0].Epoch;
            e1 = keys[k1].Epoch;
            t = (float)Math.Clamp(kf - k0, 0.0, 1.0);
        }
        e0 = Math.Clamp(e0, 0, d.Epochs.Length - 1);
        e1 = Math.Clamp(e1, 0, d.Epochs.Length - 1);

        SpatialInstance[] a = d.Epochs[e0].Instances;
        SpatialInstance[] b = d.Epochs[e1].Instances;
        bool blend = e0 != e1 && a.Length == b.Length;
        for (int i = 0; blend && i < a.Length; i++)
            blend = ReferenceEquals(a[i].MeshKey, b[i].MeshKey);

        int[] ids = st.MeshIds[e0];
        int count = 0;
        if (st.SceneBuf.Length < a.Length)
            st.SceneBuf = new ArtInstanceN[Math.Max(a.Length, st.SceneBuf.Length * 2)];
        for (int i = 0; i < a.Length && count < MaxInstances; i++)
        {
            if (ids[i] < 0)
                continue;
            st.SceneBuf[count++] = new ArtInstanceN { Mesh = ids[i], World = blend ? Blend(a[i].World, b[i].World, t) : a[i].World };
        }
        return PushScene(st, count, force);
    }

    private static bool PushScene(LiveStream st, int count, bool force)
    {
        bool same = !force && count == st.LastSceneCount;
        for (int i = 0; same && i < count; i++)
            same = st.SceneBuf[i].Mesh == st.LastScene[i].Mesh && Close(st.SceneBuf[i].World, st.LastScene[i].World);
        if (same)
            return false;

        if (!NativeAudioRT.StreamSetScene(st.Handle, st.SceneBuf, count))
            throw new InvalidOperationException("the room could not be sent to the GPU (" + NativeAudioRT.NativeError() + ")");
        if (st.LastScene.Length < count)
            st.LastScene = new ArtInstanceN[st.SceneBuf.Length];
        Array.Copy(st.SceneBuf, st.LastScene, count);
        st.LastSceneCount = count;
        return true;
    }

    // ---------------------------------------------------------------------------------------------------------------------- source

    /// <summary>Makes sure the stream's source ring holds the clip's sound (in segment time, resampled / reversed) up to segment sample <paramref name="end"/>. False = the file is not readable right now.</summary>
    private static bool EnsurePushed(LiveStream st, SpatialDesc d, long end)
    {
        while (st.PushedEnd < end)
        {
            long start = st.PushedEnd;
            int n = PushChunk;
            if (st.Mono.Length < n)
                st.Mono = new float[n];
            Array.Clear(st.Mono, 0, n);
            long from = Math.Max(start, 0);
            long to = Math.Min(start + n, d.Frames);
            if (to > from)
            {
                // the same read as the offline path (WavSource.TryReadMono), only in pieces
                if (from != start)
                    throw new InvalidOperationException("source position before the clip");
                if (!d.Source.TryReadMono(st.Mono, (int)(to - from), d.Pos0 + (d.Step * from), d.Step))
                    return false;
            }
            if (!NativeAudioRT.StreamPushSource(st.Handle, start, st.Mono, n))
                throw new InvalidOperationException("the sound could not be sent to the GPU (" + NativeAudioRT.NativeError() + ")");
            st.PushedEnd = start + n;
        }
        return true;
    }

    // ---------------------------------------------------------------------------------------------------------------------- stream life

    private static void EnsureCreated(LiveStream st, SpatialDesc d)
    {
        if (st.Handle >= 0)
            return;
        if (!SpatialAudioService.EnsureGpu())
        {
            st.Dead = true;
            throw new InvalidOperationException("the GPU audio ray tracer is not available" + (NativeAudioRT.LastError.Length > 0 ? " (" + NativeAudioRT.LastError + ")" : "") + ". The 3D speaker stays silent (no fallback).");
        }

        int maxInstances = 16;
        foreach (SpatialEpoch e in d.Epochs)
            maxInstances = Math.Max(maxInstances, e.Instances.Length);
        maxInstances = Math.Min(MaxInstances, maxInstances * 2);

        SpatialSettings s = d.Settings;
        var p = new ArtStreamParamsN
        {
            SampleRate = AudioEngine.SampleRate,
            Hop = Hop,
            IrFrames = Math.Max(2 * Hop, Math.Min(s.IrFrames, (int)(LiveMaxTailSeconds * AudioEngine.SampleRate))),
            MaxBounces = Math.Clamp(Math.Min(s.Bounces, LiveMaxBounces), 1, LiveMaxBounces),
            Raytrace = s.Raytrace ? 1 : 0,
            MaxInstances = maxInstances,
            MaxTaps = 0,
            SourceRing = 0,
            Directivity = s.Directivity,
            AbsorptionScale = s.Absorption,
            ScatterScale = 1f,
            TransmissionScale = 1f,
            AirScale = 1f,
            SpeedOfSound = SpeedOfSound,
            EarSpacing = 0.18f,
            EarlySeconds = 0.08f,
            Seed = (uint)(d.StreamHash & 0xFFFFFFFF) | 1u,
        };
        int h = NativeAudioRT.StreamCreate(ref p);
        if (h < 0)
        {
            st.Dead = true;
            throw new InvalidOperationException("the GPU stream could not be created (" + NativeAudioRT.NativeError() + "). The 3D speaker stays silent (no fallback).");
        }
        st.Handle = h;
        st.MaxInst = maxInstances;
        st.LastSceneCount = -1;
        st.MeshDesc = null;
        st.DRefValid = false;
        st.RayLevel = Math.Min(1, RayTable.Length - 1);
        st.Rays = Math.Min(RayTable[st.RayLevel], Math.Max(256, s.Rays));
        SparkyLogger.Log($"3D speaker: live stream started on {NativeAudioRT.DeviceName} ({(s.Raytrace ? "ray traced" : "direct only")}, tail {p.IrFrames / (double)AudioEngine.SampleRate:0.0} s, up to {st.Rays} rays per update)", "Audio");
    }

    private static void Reset(LiveStream st, SpatialDesc d, long hop)
    {
        EnsureCreated(st, d);
        st.ForceReset = false;

        long s0 = hop * Hop;
        bool viewer = ViewerLive(d, out Vector3 eye, out Vector3 viewerRight);

        // the constant part of the delay (what AlignDirect removes): the distance at the START of the clip, so every seek lands on the same alignment
        // (taken ONCE per stream: a restart in the middle of a camera flight must not move the alignment, that was a jump in time at every restart)
        if (!st.DRefValid)
        {
            SpeakerAt(d, st, 0, out Vector3 spk00, out _);
            ListenerAt(d, 0, viewer, eye, viewerRight, out Vector3 head00, out _);
            st.DRef = Vector3.Distance(spk00, head00) / SpeedOfSound * AudioEngine.SampleRate;
            st.DRefValid = true;
        }

        SpeakerAt(d, st, s0, out Vector3 spk, out Vector3 front);
        ListenerAt(d, s0, viewer, eye, viewerRight, out Vector3 head, out Vector3 right);
        double delay0 = DelayAt(d, st, spk, head);
        double delay1 = delay0;   // the first hop of a stream starts with a steady delay; the next one carries its own change

        int preroll = (int)Math.Min(hop, (Math.Max(2 * Hop, Math.Min(d.Settings.IrFrames, (int)(LiveMaxTailSeconds * AudioEngine.SampleRate))) + Hop - 1) / Hop);

        // the source the history and the first hops read
        long pushStart = Math.Max(0, s0 - ((long)(preroll + 1) * Hop) - (long)Math.Ceiling(Math.Abs(delay0)) - 64);
        st.PushedEnd = pushStart;
        if (!EnsurePushed(st, d, s0 + (2L * Hop) + 64 + (long)Math.Ceiling(Math.Max(0.0, -delay0))))
            throw new InvalidOperationException("the sound file is not readable right now");

        for (int i = 0; i < OutSlots; i++)
            Volatile.Write(ref st.OutId[i], -1);

        UpdateScene(d, st, s0, force: true);

        var step = new ArtStreamStepN
        {
            Hop = hop,
            SrcPos0 = s0,
            Delay0 = delay0,
            Delay1 = delay1,
            Flags = 1,
            Rays = st.Rays,
            Key = KeyOf(spk, front, head, right),
        };
        if (!NativeAudioRT.StreamReset(st.Handle, ref step, preroll))
            throw new InvalidOperationException("the GPU stream could not be restarted (" + NativeAudioRT.NativeError() + ")");

        st.Primed = true;
        st.FirstHop = hop;
        st.NextHop = hop;
        st.InFlight = 0;
        st.Carry = delay0;      // the first queued hop goes on from the delay the restart used (no step in the Doppler)
        st.CarryValid = true;
        st.SmHead = head;
        st.SmValid = true;
        st.HaveTrace = true;
        st.LastTraceHop = hop;
        st.GainRef = MathF.Max(Vector3.Distance(spk, head), 0.25f);
        st.GainCarry = 1f;
        st.TracedSpeaker = spk;
        st.TracedFront = front;
        st.TracedHead = head;
        st.SynthRight = right;
        Volatile.Write(ref st.ReadyUpTo, hop - 1);
        SpatialDebug.Log($"live: {d.Trace?.ClipId ?? SpatialDebug.Hex(st.Key)} (re)started at hop {hop} (segment sample {s0}), {preroll} hop(s) of history, delay {delay0:0.0} samples");
    }

    private static void QueueHop(LiveStream st, SpatialDesc d, long hop)
    {
        long s0 = hop * Hop, s1 = s0 + Hop;
        bool viewer = ViewerLive(d, out Vector3 eye, out Vector3 viewerRight);

        SpeakerAt(d, st, s0, out Vector3 spk, out Vector3 front);
        ListenerAt(d, s0, viewer, eye, viewerRight, out Vector3 head, out Vector3 right);
        SpeakerAt(d, st, s1, out Vector3 spkEnd, out _);
        ListenerAt(d, s1, viewer, eye, viewerRight, out Vector3 headEnd, out _);

        // delay1 of this hop is delay0 of the next one (the native code relies on it): the change over the hop is the Doppler shift
        // The viewer camera is sampled whenever the worker gets to queue a hop, and after a stall several hops are queued at once with the SAME pose and the next one with a pose that moved a long way:
        // that jump would be squeezed into one hop as a huge Doppler chirp. So the listener of the DELAY closes only part of the gap per hop (in audio time, not wall time), and the delay may change
        // by at most MaxDelayStep samples per hop. The ray traced room still uses the true pose.
        Vector3 delayHead = headEnd;
        if (viewer)
        {
            st.SmHead = st.SmValid ? st.SmHead + ((headEnd - st.SmHead) * ListenerSmooth) : headEnd;
            st.SmValid = true;
            delayHead = st.SmHead;
        }
        double delay0 = st.CarryValid ? st.Carry : DelayAt(d, st, spk, head);
        double delay1 = DelayAt(d, st, spkEnd, delayHead);
        delay1 = Math.Clamp(delay1, delay0 - MaxDelayStep, delay0 + MaxDelayStep);
        st.Carry = delay1;
        st.CarryValid = true;

        if (!EnsurePushed(st, d, s1 + 64 + (long)Math.Ceiling(Math.Max(0.0, -Math.Min(delay0, delay1)))))
            throw new InvalidOperationException("the sound file is not readable right now");

        bool sceneChanged = UpdateScene(d, st, s0, force: false);

        // What changed since the last trace (tiny thresholds: this only detects "something moved", it does not decide WHEN to trace)
        bool changed = sceneChanged
            || Vector3.DistanceSquared(spk, st.TracedSpeaker) > 0.02f * 0.02f
            || Vector3.DistanceSquared(head, st.TracedHead) > 0.02f * 0.02f
            || AngleDeg(front, st.TracedFront) > 2f;
        // sceneChanged is true as soon as one instance matrix moved (a car 100 m away too): that is correct for the filter, but it must not mean "trace every hop"
        bool jumped = Vector3.DistanceSquared(spk, st.TracedSpeaker) > TraceJumpMetres * TraceJumpMetres
            || Vector3.DistanceSquared(head, st.TracedHead) > TraceJumpMetres * TraceJumpMetres
            || AngleDeg(front, st.TracedFront) > TraceJumpDegrees;
        double sinceMs = (hop - st.LastTraceHop) * HopMs;
        bool due = sinceMs >= TraceIntervalMs || (jumped && sinceMs >= TraceMinIntervalMs);

        int flags = 0;
        if (changed && due)
        {
            flags = 1;
            st.LastTraceHop = hop;
            st.TracedSpeaker = spk;
            st.TracedFront = front;
            st.TracedHead = head;
            st.SynthRight = right;
            st.StatRetraces++;
        }
        else if (due && AngleDeg(right, st.SynthRight) > 2f)
        {
            flags = 2;   // the head turned: the filter is rebuilt for the new ear positions (no new trace), at the same cadence
            st.LastTraceHop = hop;
            st.SynthRight = right;
        }

        // The filter holds the direct level of the pose it was traced at (1 / distance) and is only rebuilt ~10x a second. Between rebuilds the input is scaled by tracedDistance / distanceNow, so the direct sound
        // follows the movement at EVERY hop (no steps at the re-trace rate). Over a re-trace hop the filter fades from the old to the new one, the reference distance moves with it. The gain is carried from hop to
        // hop like the delay (the viewer camera is sampled whenever a hop is queued) and may change by at most ~3 dB per hop.
        float distNow1 = MathF.Max(Vector3.Distance(spkEnd, delayHead), 0.25f);
        float gainRefEnd = flags == 1 ? MathF.Max(Vector3.Distance(spk, head), 0.25f) : st.GainRef;
        float gain0 = st.GainCarry;
        float gain1 = Math.Clamp(gainRefEnd / distNow1, gain0 * 0.7f, gain0 / 0.7f);
        gain1 = Math.Clamp(gain1, 0.05f, 20f);
        st.GainRef = gainRefEnd;
        st.GainCarry = gain1;

        var step = new ArtStreamStepN
        {
            Hop = hop,
            SrcPos0 = s0,
            Delay0 = delay0,
            Delay1 = delay1,
            Flags = flags,
            Rays = st.Rays,
            Key = KeyOf(spk, front, head, right),
            Gain0 = gain0,
            Gain1 = gain1,
        };
        if (!NativeAudioRT.StreamStep(st.Handle, ref step))
            throw new InvalidOperationException("a hop could not be queued on the GPU (" + NativeAudioRT.NativeError() + ")");
        st.NextHop = hop + 1;
        st.InFlight++;
    }

    /// <summary>Takes the oldest finished hop off the GPU into the output ring. False = nothing finished (or nothing queued).</summary>
    private static bool CollectOne(LiveStream st, bool block)
    {
        if (st.Handle < 0 || st.InFlight <= 0)
            return false;
        int rc = NativeAudioRT.StreamCollect(st.Handle, block, st.CL, st.CR, out ArtStreamResultN res);
        if (rc < 0)
            throw new InvalidOperationException("collecting a hop failed (" + NativeAudioRT.NativeError() + ")");
        if (rc == 0)
            return false;

        int slot = (int)(res.Hop % OutSlots);
        Volatile.Write(ref st.OutId[slot], -1);   // invalidate first: a reader that is copying this slot sees the id change
        Array.Copy(st.CL, st.OutL[slot], Hop);
        Array.Copy(st.CR, st.OutR[slot], Hop);
        Volatile.Write(ref st.OutId[slot], res.Hop);
        Volatile.Write(ref st.ReadyUpTo, res.Hop);
        st.InFlight--;

        st.StatHops++;
        st.StatMs += res.TotalMs;
        st.StatMaxMs = Math.Max(st.StatMaxMs, res.TotalMs);

        // rays follow the GPU, but only inside the small RayTable: a trace may take about 3 % of a hop (the cadence makes that ~1 % of the GPU on average); much less and it goes up one level, never above the table
        if (res.TraceMs > 0f)
        {
            SpatialDesc d = st.Desc;
            double budget = 0.03 * HopMs;
            if ((res.TraceMs > budget || res.TotalMs > 0.1 * HopMs) && st.RayLevel > 0)
            {
                st.RayLevel = Math.Max(0, st.RayLevel - (res.TraceMs > 2 * budget || res.TotalMs > 0.3 * HopMs ? 2 : 1));   // far too slow: two steps at once, the hops are already late
                st.GoodStreak = 0;
            }
            else if (res.TraceMs < 0.4 * budget && st.RayLevel < RayTable.Length - 1)
            {
                if (++st.GoodStreak >= 8)
                {
                    st.RayLevel++;
                    st.GoodStreak = 0;
                }
            }
            else
            {
                st.GoodStreak = 0;
            }
            st.Rays = Math.Min(RayTable[st.RayLevel], Math.Max(256, d.Settings.Rays));
        }
        return true;
    }
}
