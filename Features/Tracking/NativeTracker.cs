namespace SparkyEdit.Tracking;

using System;
using System.Runtime.InteropServices;

/// <summary>Options of the point tracker (see Tracker.h). Defaults are the ones of <c>tk_default_options</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct TkOptions
{
    /// <summary>Side of the square patch in pixels, a multiple of 4, 16..64. Bigger = steadier, slower, worse on turning objects.</summary>
    public int PatchSize;
    /// <summary>How far the point may move between two frames, in pixels, 8..256.</summary>
    public int SearchRadius;
    /// <summary>Below this the point counts as lost, 0..1.</summary>
    public float MinConfidence;
    /// <summary>The original patch pulls the result back when it matches at least this well, 0..1.</summary>
    public float AnchorConfidence;
    /// <summary>The tracker reports Stop after this many lost frames in a row.</summary>
    public int MaxLostFrames;
    /// <summary>The recent patch is relearned from frames that match at least this well, 0.5..0.99.</summary>
    public float FollowConfidence;
}

/// <summary>A rectangle of the picture to read (it may reach outside the picture: the border pixels repeat).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct TkRoi
{
    public int X, Y, W, H;
}

[StructLayout(LayoutKind.Sequential)]
public struct TkInitInfo
{
    /// <summary>Contrast of the patch (standard deviation of its luma). Under about 4 there is nothing to hold on to.</summary>
    public float Texture;
    /// <summary>0..1: how sharply the patch matches itself and not its neighbours (a corner is near 1, an edge or a flat area near 0).</summary>
    public float Distinctness;
}

[StructLayout(LayoutKind.Sequential)]
public struct TkResult
{
    public float X, Y;
    public float Confidence;
    public int Lost;
    public int Stop;
}

/// <summary>
/// The point tracker of VideoDecoder.dll (Tracker.cpp): follows ONE point from small windows of luma. Not thread safe per instance;
/// use one instance per thread. Dispose it.
/// <code>
/// using var t = new NativeTracker(options);
/// t.InitRoi(x, y, out TkRoi r);            // read this window of the first picture ...
/// t.Init(luma, r.W, r, x, y, out info);    // ... and learn the patch
/// t.NextRoi(out r);                        // for every next picture: read the window ...
/// t.Track(luma, r.W, r, out TkResult res); // ... and find the point
/// </code>
/// </summary>
public sealed class NativeTracker : IDisposable
{
    private const string Dll = "VideoDecoder";

    /// <summary>Biggest window the tracker will ask for (TK_MAX_ROI).</summary>
    public const int MaxRoi = 1024;

    private IntPtr _handle;

    static NativeTracker()
    {
        // Guards the hand-written structs against Tracker.h (int/float are 4 bytes on x64 and x86)
        if (Marshal.SizeOf<TkOptions>() != 24 || Marshal.SizeOf<TkRoi>() != 16
            || Marshal.SizeOf<TkInitInfo>() != 8 || Marshal.SizeOf<TkResult>() != 20)
            throw new InvalidOperationException("The tracker structs do not match Tracker.h.");
    }

    public static TkOptions DefaultOptions()
    {
        tk_default_options(out TkOptions o);
        return o;
    }

    public NativeTracker(TkOptions options)
    {
        _handle = tk_create(ref options);
        if (_handle == IntPtr.Zero)
            throw new InvalidOperationException("The point tracker could not be created.");
    }

    public void InitRoi(float x, float y, out TkRoi roi)
    {
        tk_init_roi(Handle, x, y, out roi);
    }

    /// <summary>Learns the patch at (x, y). <paramref name="luma"/> is the window <paramref name="roi"/> (8-bit, <paramref name="pitch"/> bytes per row).</summary>
    public unsafe bool Init(ReadOnlySpan<byte> luma, int pitch, in TkRoi roi, float x, float y, out TkInitInfo info)
    {
        TkRoi r = roi;
        fixed (byte* p = luma)
            return tk_init(Handle, p, pitch, &r, x, y, out info) == 0;
    }

    public void NextRoi(out TkRoi roi)
    {
        tk_next_roi(Handle, out roi);
    }

    public unsafe bool Track(ReadOnlySpan<byte> luma, int pitch, in TkRoi roi, out TkResult result)
    {
        TkRoi r = roi;
        fixed (byte* p = luma)
            return tk_track(Handle, p, pitch, &r, out result) == 0;
    }

    /// <summary>Moves the point by hand and relearns the patch there (the original patch is kept).</summary>
    public unsafe bool Correct(ReadOnlySpan<byte> luma, int pitch, in TkRoi roi, float x, float y)
    {
        TkRoi r = roi;
        fixed (byte* p = luma)
            return tk_correct(Handle, p, pitch, &r, x, y) == 0;
    }

    private IntPtr Handle => _handle != IntPtr.Zero ? _handle : throw new ObjectDisposedException(nameof(NativeTracker));

    public void Dispose()
    {
        IntPtr h = _handle;
        _handle = IntPtr.Zero;
        if (h != IntPtr.Zero)
            tk_destroy(h);
    }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void tk_default_options(out TkOptions o);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr tk_create(ref TkOptions o);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void tk_destroy(IntPtr t);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void tk_init_roi(IntPtr t, float x, float y, out TkRoi roi);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe int tk_init(IntPtr t, byte* gray, int pitch, TkRoi* roi, float x, float y, out TkInitInfo info);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void tk_next_roi(IntPtr t, out TkRoi roi);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe int tk_track(IntPtr t, byte* gray, int pitch, TkRoi* roi, out TkResult res);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe int tk_correct(IntPtr t, byte* gray, int pitch, TkRoi* roi, float x, float y);
}
