namespace SparkyEdit.PlaybackPipeline.AudioOutput;

using System;
using System.Collections.Generic;
using System.Numerics;
using SparkyEdit.PlaybackPipeline.SceneComposition;

/// <summary>Everything about a 3D speaker clip that the GPU needs, frozen on the UI thread (read-only afterwards, so any thread may use it).</summary>
internal sealed class SpatialDesc
{
    public required WavSource Source { get; init; }
    public required double Pos0 { get; init; }
    public required double Step { get; init; }

    /// <summary>Length of the segment in output samples (48 kHz): the sound the GPU renders.</summary>
    public required int Frames { get; init; }

    /// <summary>Speaker + head at the start of block k (block k starts at segment sample k * BlockFrames).</summary>
    public required SpatialKey[] Keys { get; init; }
    public required int BlockFrames { get; init; }

    /// <summary>The solid things of the scene during each stretch of time (the keys point at them).</summary>
    public required SpatialEpoch[] Epochs { get; init; }

    public required SpatialSettings Settings { get; init; }
    public required ulong Hash { get; init; }

    /// <summary>
    /// Identity of the LIVE stream of this clip (<see cref="SpatialLive"/>): source + timing + acoustic settings + position on the timeline. NOT the keys or the room: dragging the speaker or moving the
    /// camera changes what the stream is fed, not which stream it is, so the stream (and its reverb tail) carries on across plan rebuilds.
    /// </summary>
    public required ulong StreamHash { get; init; }

    /// <summary>The speaker's parameter stage (position, yaw, directivity ... over time). Fill is read-only after Freeze, so the live worker thread may call it.</summary>
    public required AudioFxStage Stage { get; init; }

    /// <summary>The listener follows the Scene Viewer's camera (Settings > Audio): the live engine reads <see cref="SceneListener"/> every hop instead of interpolating <see cref="Keys"/>.</summary>
    public bool ViewerListens { get; init; }

    /// <summary>Segment start on the timeline (output samples): the stream's hop 0 is this sample.</summary>
    public long N0 { get; init; }

    /// <summary>Set once by <see cref="SpatialLive.SetPlan"/> before the plan reaches the audio thread: <see cref="StreamHash"/> made unique among the clips of the plan.</summary>
    public ulong LiveKey { get; set; }

    /// <summary>What the Hash was made of (for the 3D speaker debugger, see <see cref="SpatialDebug"/>).</summary>
    public SpatialTrace? Trace { get; init; }
}

internal readonly record struct SpatialKey(Vector3 Speaker, Vector3 Front, Vector3 Head, Vector3 Right, int Epoch);

/// <summary>One mesh instance: <see cref="MeshKey"/> is a <see cref="SparkyEdit.PlaybackPipeline.SceneComposition.ModelData"/> or <see cref="SpatialMeshes.Cube"/>; <see cref="World"/> goes from mesh space to metres.</summary>
internal readonly record struct SpatialInstance(object MeshKey, Matrix4x4 World);

internal sealed class SpatialEpoch
{
    public required SpatialInstance[] Instances { get; init; }
}

internal readonly record struct SpatialSettings(bool Raytrace, bool AlignDirect, float Directivity, float Absorption, int Rays, int Bounces, int IrFrames);

/// <summary>The sound as the listener hears it, rendered by the GPU: stereo, <see cref="Frames"/> long (segment length + reverb tail). Immutable once published.</summary>
internal sealed class SpatialBake
{
    public required float[] L { get; init; }
    public required float[] R { get; init; }
    public int Frames => L.Length;
    public long Bytes => 8L * L.Length;
}

internal static class SpatialMeshes
{
    /// <summary>Key of the built-in cube (edge 1, centred): a cube object of the scene is a wall / box for the sound.</summary>
    public static readonly object Cube = new();
}

/// <summary>Acoustic surfaces. The material of a model part is chosen from its name (glass, wood, carpet ...); everything else is hard plaster / concrete.</summary>
internal static class SpatialMaterials
{
    public const byte Concrete = 0, Wood = 1, Glass = 2, Carpet = 3, Plasterboard = 4, Metal = 5, Soft = 6, Tile = 7;
    public const int Count = 8;

    private static void Add(float[] o, int index, float[] absorb, float scatter, float[] transmit)
    {
        int b = index * NativeAudioRT.MaterialFloats;
        Array.Copy(absorb, 0, o, b, NativeAudioRT.Bands);
        o[b + NativeAudioRT.Bands] = scatter;
        Array.Copy(transmit, 0, o, b + NativeAudioRT.Bands + 1, NativeAudioRT.Bands);
    }

    private static float[] Flat(float v)
    {
        float[] a = new float[NativeAudioRT.Bands];
        Array.Fill(a, v);
        return a;
    }

    /// <summary>The table the GPU library gets (63 Hz .. 8 kHz octave bands; textbook absorption coefficients, rounded).</summary>
    public static float[] BuildTable()
    {
        float[] t = new float[Count * NativeAudioRT.MaterialFloats];
        Add(t, Concrete, [0.01f, 0.01f, 0.012f, 0.02f, 0.02f, 0.03f, 0.04f, 0.05f], 0.15f, Flat(0.0003f));
        Add(t, Wood, [0.15f, 0.15f, 0.11f, 0.10f, 0.07f, 0.06f, 0.07f, 0.08f], 0.20f, [0.05f, 0.04f, 0.03f, 0.02f, 0.015f, 0.01f, 0.008f, 0.005f]);
        Add(t, Glass, [0.18f, 0.18f, 0.06f, 0.04f, 0.03f, 0.02f, 0.02f, 0.02f], 0.05f, [0.10f, 0.08f, 0.05f, 0.03f, 0.02f, 0.01f, 0.008f, 0.005f]);
        Add(t, Carpet, [0.02f, 0.06f, 0.14f, 0.37f, 0.60f, 0.65f, 0.65f, 0.65f], 0.50f, [0.20f, 0.15f, 0.10f, 0.07f, 0.05f, 0.04f, 0.03f, 0.02f]);
        Add(t, Plasterboard, [0.29f, 0.29f, 0.10f, 0.05f, 0.04f, 0.07f, 0.09f, 0.09f], 0.10f, [0.10f, 0.08f, 0.05f, 0.03f, 0.015f, 0.008f, 0.004f, 0.002f]);
        Add(t, Metal, [0.02f, 0.02f, 0.03f, 0.03f, 0.03f, 0.04f, 0.05f, 0.05f], 0.05f, Flat(0.0005f));
        Add(t, Soft, [0.05f, 0.15f, 0.35f, 0.55f, 0.70f, 0.70f, 0.65f, 0.60f], 0.40f, [0.30f, 0.25f, 0.20f, 0.15f, 0.10f, 0.08f, 0.05f, 0.03f]);
        Add(t, Tile, [0.01f, 0.01f, 0.01f, 0.015f, 0.02f, 0.02f, 0.02f, 0.02f], 0.10f, Flat(0.0003f));
        return t;
    }

    public static byte FromName(string? name)
    {
        if (string.IsNullOrEmpty(name))
            return Concrete;
        string n = name.ToLowerInvariant();
        if (Has(n, "glass", "window", "mirror"))
            return Glass;
        if (Has(n, "carpet", "rug"))
            return Carpet;
        if (Has(n, "curtain", "cloth", "fabric", "sofa", "couch", "cushion", "pillow", "bed", "foam", "leather", "upholster", "mattress", "blanket"))
            return Soft;
        if (Has(n, "wood", "oak", "pine", "parquet", "plank", "timber", "door", "table", "desk", "chair", "shelf", "floor", "cabinet"))
            return Wood;
        if (Has(n, "metal", "steel", "iron", "chrome", "alumin", "copper", "brass"))
            return Metal;
        if (Has(n, "tile", "marble", "ceramic", "porcelain"))
            return Tile;
        if (Has(n, "plaster", "drywall", "gypsum", "paint", "wallpaper"))
            return Plasterboard;
        return Concrete;
    }

    private static bool Has(string n, params string[] words)
    {
        foreach (string w in words)
        {
            if (n.Contains(w, StringComparison.Ordinal))
                return true;
        }
        return false;
    }
}

/// <summary>A 64 bit FNV-1a hash of numbers (what makes two speaker jobs "the same job" for the cache).</summary>
internal struct SpatialHasher
{
    private ulong _h;

    public static SpatialHasher Create() => new() { _h = 14695981039346656037UL };

    public void Add(ulong v)
    {
        for (int i = 0; i < 8; i++)
        {
            _h ^= (v >> (i * 8)) & 0xFF;
            _h *= 1099511628211UL;
        }
    }

    public void Add(long v) => Add((ulong)v);
    public void Add(int v) => Add((ulong)(uint)v);
    public void Add(bool v) => Add(v ? 1UL : 0UL);
    public void Add(float v) => Add((ulong)(uint)BitConverter.SingleToInt32Bits(v));
    public void Add(double v) => Add((ulong)BitConverter.DoubleToInt64Bits(v));

    /// <summary>Case-insensitive (Windows paths).</summary>
    public void Add(string? s)
    {
        if (s == null)
        {
            Add(0);
            return;
        }
        Add(s.Length);
        foreach (char c in s)
            Add((int)char.ToUpperInvariant(c));
    }

    public void Add(Vector3 v)
    {
        Add(v.X);
        Add(v.Y);
        Add(v.Z);
    }

    public void Add(Matrix4x4 m)
    {
        Add(m.M11); Add(m.M12); Add(m.M13); Add(m.M14);
        Add(m.M21); Add(m.M22); Add(m.M23); Add(m.M24);
        Add(m.M31); Add(m.M32); Add(m.M33); Add(m.M34);
        Add(m.M41); Add(m.M42); Add(m.M43); Add(m.M44);
    }

    public ulong Value => _h;
}
