namespace SparkyEdit.PlaybackPipeline.AudioOutput;

using SparkyEdit.PlaybackPipeline.SceneComposition;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Numerics;
using System.Text;
using System.Threading;

/// <summary>
/// What went into the cache key of one 3D speaker job, split into groups, so two builds of the same clip can be compared.
/// Built on the UI thread by <see cref="SpatialPlanner"/>, read-only afterwards.
/// </summary>
internal sealed class SpatialTrace
{
    /// <summary>The clip, independent of the hash: "file.wav@startSample". Two builds with the same ClipId but different hashes mean the cache key is unstable.</summary>
    public required string ClipId { get; init; }

    /// <summary>The key groups (source, timing, settings, keys, room): which one changed tells what is unstable.</summary>
    public required (string Name, ulong Value)[] Parts { get; init; }

    /// <summary>Human readable facts (sizes, counts, whether the scene time budget cut the sampling short).</summary>
    public required string Facts { get; init; }

    public required ulong Total { get; init; }

    /// <summary>The keys the "keys" group was made of (read-only), so a change can be shown as numbers.</summary>
    public SpatialKey[]? KeyData { get; init; }
}

/// <summary>
/// The 3D speaker debugger. Everything goes to the logger window, group "Audio3D" (title "3D debug"). Turn it off with the environment variable SPARKY_AUDIO3D_DEBUG=0.
///
/// What it answers, in the order a lost speaker happens:
///  1. "plan build"   : every time the audio plan is built, each speaker's key groups, and which group changed since the last build of the same clip (the key is unstable if it did without an edit).
///  2. "submit"       : which speakers the plan wants, and whether each one is already rendered. ORPHAN = a render of the same clip exists in the cache under a different key (the smoking gun).
///  3. "render"       : picked up / started / cancelled / failed / stored, with the key.
///  4. "audio thread" : once a second, how many blocks the audio thread played from the cache and how many it played as silence, and why (see <see cref="SpatialAudioService.DescribeMiss"/>).
///  5. "WavCache"     : when the opened WAV sources are closed (every WavSource object is a new one afterwards).
/// </summary>
internal static class SpatialDebug
{
    private const string Title = "3D debug";
    private const string Group = "Audio3D";

    public static volatile bool Enabled = Environment.GetEnvironmentVariable("SPARKY_AUDIO3D_DEBUG") != "0";

    private static readonly object _l = new();
    private static readonly Dictionary<string, SpatialTrace> LastByClip = new();
    private static readonly Dictionary<ulong, string> ClipOfHash = new();

    // audio thread counters (no allocation, no lock)
    private static long _hit, _miss, _noDesc, _missHash;
    private static long _seenHit, _seenMiss, _seenNoDesc;
    private static int _state;          // 0 idle, 1 playing from cache, 2 silent
    private static int _silentTicks;
    private static Timer? _timer;

    public static void Log(string message)
    {
        if (Enabled)
            SparkyLogger.Log(message, Title, Group);
    }

    public static string Hex(ulong h) => h.ToString("x16");

    public static string? ClipIdOf(ulong hash)
    {
        lock (_l)
            return ClipOfHash.TryGetValue(hash, out string? id) ? id : null;
    }

    // ---------------------------------------------------------------------------------------------------------------------- key inputs (content, never object identity)

    /// <summary>
    /// The identity of a WAV source by what it IS: path, length, format and last write time. NOT the object: <see cref="WavCache.Clear"/> runs on every stop and every scrub release,
    /// so the next plan opens a new <see cref="WavSource"/> object for the very same file.
    /// </summary>
    public static ulong SourceFingerprint(WavSource s)
    {
        var h = SpatialHasher.Create();
        h.Add(s.FilePath);
        h.Add(s.FrameCount);
        h.Add(s.Channels);
        h.Add(s.SampleRate);
        long ticks = 0;
        try
        {
            ticks = File.GetLastWriteTimeUtc(s.FilePath).Ticks; // the cache generator rewrites the file: then it is another sound
        }
        catch
        {
            // a missing timestamp must not break the plan
        }
        h.Add(ticks);
        return h.Value;
    }

    /// <summary>
    /// The identity of a mesh by its content. <see cref="ModelData"/> objects are replaced whenever the parsed-model cache is cleared, so the object is not a key.
    /// </summary>
    public static ulong MeshFingerprint(object meshKey)
    {
        if (ReferenceEquals(meshKey, SpatialMeshes.Cube))
            return 0xC0BEC0BEC0BEC0BEUL;
        if (meshKey is ModelData m)
        {
            var h = SpatialHasher.Create();
            h.Add(m.VertexCount);
            h.Add(m.TriangleCount);
            h.Add(m.Parts.Count);
            h.Add(m.Min);
            h.Add(m.Max);
            h.Add(m.Radius);
            return h.Value;
        }
        return (ulong)RuntimeHelpers.GetHashCode(meshKey);
    }

    // ---------------------------------------------------------------------------------------------------------------------- 1. plan build (UI thread)

    public static void RecordBuild(SpatialTrace t)
    {
        if (!Enabled)
            return;

        SpatialTrace? prev;
        lock (_l)
        {
            if (ClipOfHash.Count > 4096)
                ClipOfHash.Clear();
            ClipOfHash[t.Total] = t.ClipId;
            LastByClip.TryGetValue(t.ClipId, out prev);
            LastByClip[t.ClipId] = t;
        }

        string parts = FormatParts(t);
        if (prev == null)
        {
            Log($"plan build: {t.ClipId} key={Hex(t.Total)} (first build of this clip) [{parts}] {t.Facts}");
        }
        else if (prev.Total == t.Total)
        {
            Log($"plan build: {t.ClipId} key={Hex(t.Total)} UNCHANGED since the last build [{parts}] {t.Facts}");
        }
        else
        {
            var changed = new StringBuilder();
            for (int i = 0; i < t.Parts.Length && i < prev.Parts.Length; i++)
            {
                if (t.Parts[i].Value != prev.Parts[i].Value)
                {
                    if (changed.Length > 0)
                        changed.Append(", ");
                    changed.Append(t.Parts[i].Name);
                }
            }
            if (t.KeyData != null && prev.KeyData != null && t.Parts[3].Value != prev.Parts[3].Value)
                Log($"keys diff: {t.ClipId}: {DiffKeys(prev.KeyData, t.KeyData)}");
            Log($"plan build: {t.ClipId} KEY CHANGED {Hex(prev.Total)} -> {Hex(t.Total)}; changed groups: {(changed.Length == 0 ? "none?!" : changed.ToString())} [{parts}] {t.Facts}. If you did not edit this clip, the changed group is the unstable input: its old render is now orphaned and the speaker is silent until a new render finishes.");
        }
        EnsureTimer();
    }

    private static string V(Vector3 v) => $"({v.X:0.#####}, {v.Y:0.#####}, {v.Z:0.#####})";

    /// <summary>Which component of which key moved between two builds, and by how much (speaker = the Transform, head / right = the listener camera, epoch = the room).</summary>
    private static string DiffKeys(SpatialKey[] a, SpatialKey[] b)
    {
        if (a.Length != b.Length)
            return $"the number of keys changed {a.Length} -> {b.Length} (the 'still' shortcut flipped: something started or stopped moving)";

        int differing = 0, first = -1;
        float dSpeaker = 0, dFront = 0, dHead = 0, dRight = 0;
        int dEpoch = 0;
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i] == b[i])
                continue;
            differing++;
            if (first < 0)
                first = i;
            dSpeaker = MathF.Max(dSpeaker, Vector3.Distance(a[i].Speaker, b[i].Speaker));
            dFront = MathF.Max(dFront, Vector3.Distance(a[i].Front, b[i].Front));
            dHead = MathF.Max(dHead, Vector3.Distance(a[i].Head, b[i].Head));
            dRight = MathF.Max(dRight, Vector3.Distance(a[i].Right, b[i].Right));
            if (a[i].Epoch != b[i].Epoch)
                dEpoch++;
        }
        if (first < 0)
            return "no key differs (only float bit patterns, or the order)";
        SpatialKey x = a[first], y = b[first];
        return $"{differing} of {a.Length} key(s) differ; largest move per component: speaker {dSpeaker:0.#####} m, speaker direction {dFront:0.#####}, listener head {dHead:0.#####} m, listener right {dRight:0.#####}, epoch index differs in {dEpoch}. "
             + $"First differing key #{first}: speaker {V(x.Speaker)} -> {V(y.Speaker)}; front {V(x.Front)} -> {V(y.Front)}; head {V(x.Head)} -> {V(y.Head)}; right {V(x.Right)} -> {V(y.Right)}; epoch {x.Epoch} -> {y.Epoch}";
    }

    private static string FormatParts(SpatialTrace t)
    {
        var sb = new StringBuilder();
        foreach ((string name, ulong value) in t.Parts)
        {
            if (sb.Length > 0)
                sb.Append(' ');
            sb.Append(name).Append('=').Append((value & 0xFFFFFFFFUL).ToString("x8"));
        }
        return sb.ToString();
    }

    // ---------------------------------------------------------------------------------------------------------------------- 4. audio thread (no allocation)

    public static void NoteHit() => Interlocked.Increment(ref _hit);

    public static void NoteMiss(ulong hash)
    {
        Interlocked.Increment(ref _miss);
        Interlocked.Exchange(ref _missHash, (long)hash);
    }

    public static void NoteNoDesc() => Interlocked.Increment(ref _noDesc);

    private static void EnsureTimer()
    {
        if (_timer != null)
            return;
        lock (_l)
            _timer ??= new Timer(Tick, null, 1000, 1000);
    }

    private static void Tick(object? _)
    {
        try
        {
            if (!Enabled)
                return;

            long hit = Interlocked.Read(ref _hit), miss = Interlocked.Read(ref _miss), noDesc = Interlocked.Read(ref _noDesc);
            long dh = hit - _seenHit, dm = miss - _seenMiss, dn = noDesc - _seenNoDesc;
            _seenHit = hit;
            _seenMiss = miss;
            _seenNoDesc = noDesc;

            int state = dm > 0 ? 2 : dh > 0 ? 1 : 0;
            if (dn > 0 && state == 0)
                Log($"audio thread: {dn} block(s) of a 3D clip had NO speaker description (the clip has 3D on but the plan built none): silent.");

            if (state == 2)
            {
                _silentTicks++;
                // report the moment it goes silent, then every 3 seconds while it stays silent
                if (_state != 2 || _silentTicks % 3 == 0)
                {
                    ulong h = (ulong)Interlocked.Read(ref _missHash);
                    Log($"audio thread: SILENT, {dm} block(s) in the last second had no render (and {dh} did). {SpatialAudioService.DescribeMiss(h)}");
                }
            }
            else
            {
                _silentTicks = 0;
                if (state == 1 && _state == 2)
                    Log($"audio thread: speaker is audible again ({dh} block(s) played from the cache).");
                else if (state == 1 && _state != 1)
                    Log($"audio thread: speaker is playing from the cache ({dh} block(s) in the last second).");
            }
            if (state != 0)
                _state = state;
        }
        catch (Exception e)
        {
            SparkyLogger.Log("3D debug tick failed: " + e.Message, Title, Group);
        }
    }
}
