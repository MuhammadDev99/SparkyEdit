namespace SparkyEdit.PlaybackPipeline.AudioOutput;

using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

/// <summary>Mirrors of the structs of Native\AudioRT\AudioRT.h (pack 4, only 4 byte fields: they are copied to the GPU library as they are).</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct ArtInstanceN
{
    public int Mesh;
    public Matrix4x4 World;   // 16 floats, row-major, row vectors: the same memory as ArtInstance.world
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct ArtEpochN
{
    public IntPtr Instances;  // pinned ArtInstanceN[]
    public int Count;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct ArtKeyframeN
{
    public float Ex, Ey, Ez;      // speaker position
    public float Fx, Fy, Fz;      // speaker front (unit)
    public float Hx, Hy, Hz;      // head position
    public float Rx, Ry, Rz;      // head right (unit)
    public int Epoch;
    public int Pad;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct ArtJobN
{
    public int SampleRate, InFrames, KeyCount, BlockFrames, IrFrames, RaysPerKey, MaxBounces, Raytrace, AlignDirect;
    public float Directivity, AbsorptionScale, ScatterScale, TransmissionScale, AirScale, SpeedOfSound, EarSpacing, EarlySeconds;
    public uint Seed;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct ArtStreamParamsN
{
    public int SampleRate, Hop, IrFrames, MaxBounces, Raytrace, MaxInstances, MaxTaps, SourceRing;
    public float Directivity, AbsorptionScale, ScatterScale, TransmissionScale, AirScale, SpeedOfSound, EarSpacing, EarlySeconds;
    public uint Seed;
}

/// <summary>One hop to queue (see ArtStreamStep in AudioRT.h). Size 8 + 3 * 8 + 4 + 4 + 56 + 2 * 4 = 104 bytes.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct ArtStreamStepN
{
    public long Hop;
    public double SrcPos0;
    public double Delay0;
    public double Delay1;
    public int Flags;     // 0 keep the filter, 1 trace again, 2 rebuild the filter only (head turned)
    public int Rays;
    public ArtKeyframeN Key;
    public float Gain0, Gain1;   // input gain ramp over the hop (0 = 1): keeps the direct level exact between traces
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct ArtStreamResultN
{
    public long Hop;
    public float TraceMs, TotalMs;
    public int Flags, TapCount;
}

/// <summary>
/// AudioRT.dll: the ray traced audio on the GPU (CUDA, NVIDIA only). The DLL sits next to the exe (lib\AudioRT.dll, built by BuildDlls.py --only audio).
/// Without the DLL or without an NVIDIA GPU <see cref="Available"/> is false and the 3D speaker is silent (there is no fallback, see <see cref="SpatialFx"/>).
/// Every call goes through <see cref="SpatialAudioService"/>, which serialises them.
/// </summary>
internal static class NativeAudioRT
{
    private const string Dll = "AudioRT";

    public const int Bands = 8;
    public const int MaterialFloats = 2 * Bands + 1;   // absorb[8], scatter, transmit[8]

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr art_last_error();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int art_init(int device, byte[] nameOut, int nameCapacity);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void art_shutdown();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int art_set_materials(float[] materials, int count);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int art_mesh_create(float[] positions, int vertexCount, uint[] indices, int indexCount, byte[] triMaterial);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void art_mesh_destroy(int mesh);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int art_render(ref ArtJobN job, ArtKeyframeN[] keys, ArtEpochN[] epochs, int epochCount, float[] monoIn, float[] outLeft, float[] outRight, IntPtr cancel);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int art_mesh_prepare(int mesh);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int art_stream_create(ref ArtStreamParamsN p);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void art_stream_destroy(int stream);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int art_stream_set_scene(int stream, ArtInstanceN[]? instances, int count);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int art_stream_push_source(int stream, long absPos, float[] mono, int count);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int art_stream_reset(int stream, ref ArtStreamStepN first, int prerollHops);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int art_stream_step(int stream, ref ArtStreamStepN step);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int art_stream_collect(int stream, int wait, float[] outLeft, float[] outRight, out ArtStreamResultN result);

    public static bool Available { get; private set; }
    public static string DeviceName { get; private set; } = string.Empty;
    public static string LastError { get; private set; } = string.Empty;

    private static bool _tried;

    public static string NativeError()
    {
        try
        {
            IntPtr p = art_last_error();
            return p == IntPtr.Zero ? string.Empty : Marshal.PtrToStringAnsi(p) ?? string.Empty;
        }
        catch
        {
            return LastError;
        }
    }

    /// <summary>Loads the library and starts CUDA on the first NVIDIA GPU. Once: a failure is remembered (the speaker stays silent).</summary>
    public static bool Init()
    {
        if (_tried)
            return Available;
        _tried = true;
        try
        {
            byte[] name = new byte[256];
            int rc = art_init(0, name, name.Length);
            if (rc != 0)
            {
                LastError = NativeError();
                SparkyLogger.Log("3D speaker: the GPU audio ray tracer could not start (" + LastError + "). The 3D speaker stays SILENT (no fallback).", "Audio");
                return false;
            }
            int len = Array.IndexOf(name, (byte)0);
            DeviceName = Encoding.ASCII.GetString(name, 0, len < 0 ? name.Length : len);
            Available = true;
            SparkyLogger.Log("3D speaker: ray traced audio runs on " + DeviceName, "Audio");
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            LastError = e.Message;
            SparkyLogger.Log("3D speaker: AudioRT.dll was not found or is not usable (" + e.Message + "). Build it with  python BuildDlls.py --only audio  (needs the CUDA toolkit). The 3D speaker stays SILENT (no fallback).", "Audio");
        }
        return Available;
    }

    public static bool SetMaterials(float[] flat, int count) => art_set_materials(flat, count) == 0;

    public static int MeshCreate(float[] positions, int vertexCount, uint[] indices, byte[] triMaterial)
        => art_mesh_create(positions, vertexCount, indices, indices.Length, triMaterial);

    public static void MeshDestroy(int mesh) => art_mesh_destroy(mesh);

    public static int Render(ref ArtJobN job, ArtKeyframeN[] keys, ArtEpochN[] epochs, float[] mono, float[] left, float[] right, IntPtr cancel)
        => art_render(ref job, keys, epochs, epochs.Length, mono, left, right, cancel);

    // ---- live streaming (one stream per 3D speaker, see SpatialLive) -----------------------------------------------------------------------------
    // Streams are thread safe against each other on the native side (own CUDA stream + lock per stream); the caller (SpatialLive's worker) uses one stream from one thread.

    /// <summary>Builds the mesh's tree for the streams now instead of on first use (keeps the first hop of a stream cheap). True = ok.</summary>
    public static bool MeshPrepare(int mesh) => art_mesh_prepare(mesh) == 0;

    /// <summary>&gt;= 0: handle, -1: error (see <see cref="NativeError"/>).</summary>
    public static int StreamCreate(ref ArtStreamParamsN p) => art_stream_create(ref p);

    public static void StreamDestroy(int stream) => art_stream_destroy(stream);

    /// <summary>The solid things of the room now. <paramref name="count"/> may be 0 (empty room).</summary>
    public static bool StreamSetScene(int stream, ArtInstanceN[] instances, int count) => art_stream_set_scene(stream, count > 0 ? instances : null, count) == 0;

    /// <summary>Source samples absPos .. absPos + count - 1 (mono, the file's own sample positions).</summary>
    public static bool StreamPushSource(int stream, long absPos, float[] mono, int count) => art_stream_push_source(stream, absPos, mono, count) == 0;

    public static bool StreamReset(int stream, ref ArtStreamStepN first, int prerollHops) => art_stream_reset(stream, ref first, prerollHops) == 0;

    /// <summary>Queues one hop (returns at once). False = error or queue full (more than 8 in flight).</summary>
    public static bool StreamStep(int stream, ref ArtStreamStepN step) => art_stream_step(stream, ref step) == 0;

    /// <summary>1 = a hop came back (hop floats per ear), 0 = not ready / none queued, &lt; 0 = error. wait = true sleeps in an OS wait until the oldest hop is done.</summary>
    public static int StreamCollect(int stream, bool wait, float[] left, float[] right, out ArtStreamResultN result)
        => art_stream_collect(stream, wait ? 1 : 0, left, right, out result);
}
