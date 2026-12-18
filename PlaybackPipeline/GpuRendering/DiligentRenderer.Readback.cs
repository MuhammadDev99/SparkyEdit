namespace SparkyEdit.PlaybackPipeline.GpuRendering;

using System;
using System.Runtime.InteropServices;

/// <summary>
/// CPU readback of the finished canvas (SR_ReadCanvas in SceneRenderer.dll): the picture at the project's resolution, before it is letterboxed into the
/// window, without the viewer's on-screen controls. Used by the export and by Copy Frame. Waits for the GPU, so it is not for the display path.
/// </summary>
public sealed unsafe partial class DiligentRenderer
{
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_ReadCanvas(IntPtr renderer, byte* dst, int dstPitch, int dstCapacity, int* width, int* height);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SR_SetCaptureBackBuffer(IntPtr renderer, int enabled);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SR_ReadBackBuffer(IntPtr renderer, byte* dst, int dstPitch, int dstCapacity, int* width, int* height);

    private const string OutdatedDll = "SceneRenderer.dll is too old for export (it has no SR_ReadCanvas). Rebuild it with BuildDlls.py.";

    /// <summary>Why the last readback failed (empty when it did not).</summary>
    public string ReadbackError { get; private set; } = string.Empty;

    /// <summary>The size of the canvas that a readback returns (the project's resolution, at most 8192 on a side). False when nothing has been drawn yet.</summary>
    public bool TryGetCanvasSize(out int width, out int height)
    {
        width = height = 0;
        if (_handle == IntPtr.Zero)
            return FailRead("The renderer is not running.");

        try
        {
            int w = 0, h = 0;
            int found;
            {
                IntPtr native = _handle;
                (found, w, h) = RenderThread.Invoke(() =>
                {
                    int rw = 0, rh = 0;
                    int result = SR_ReadCanvas(native, null, 0, 0, &rw, &rh);
                    return (result, rw, rh);
                });
            }
            if (found == 0)
                return FailRead(NativeReadError("There is no finished picture to read."));
            width = w;
            height = h;
            ReadbackError = string.Empty;
            return true;
        }
        catch (EntryPointNotFoundException)
        {
            return FailRead(OutdatedDll);
        }
    }

    /// <summary>
    /// Reads the canvas into <paramref name="bgra"/> (BGRA8, top row first, width * 4 bytes per row; the array is replaced when it is null or too small).
    /// Call it right after <see cref="Render"/>, in the same render thread job (RenderThread.Invoke) when it has to be the picture just drawn, so the picture is the one that was just drawn.
    /// </summary>
    public bool TryReadCanvas(ref byte[]? bgra, out int width, out int height)
    {
        if (!TryGetCanvasSize(out width, out height))
            return false;

        int pitch = width * 4;
        long needed = (long)pitch * height;
        if (needed > int.MaxValue)
            return FailRead("The picture is too big to read back.");
        if (bgra == null || bgra.Length < needed)
            bgra = new byte[needed];

        try
        {
            int w = 0, h = 0;
            int ok;
            fixed (byte* p = bgra)
            {
                IntPtr native = _handle;
                IntPtr dst = (IntPtr)p; // pinned by the fixed block: the call below waits for the render thread, so the array stays put meanwhile
                int length = bgra.Length;
                (ok, w, h) = RenderThread.Invoke(() =>
                {
                    int rw = 0, rh = 0;
                    int result = SR_ReadCanvas(native, (byte*)dst, pitch, length, &rw, &rh);
                    return (result, rw, rh);
                });
            }
            if (ok == 0)
                return FailRead(NativeReadError("The picture could not be read back from the GPU."));
            width = w;
            height = h;
            ReadbackError = string.Empty;
            return true;
        }
        catch (EntryPointNotFoundException)
        {
            return FailRead(OutdatedDll);
        }
    }

    public void SetCaptureBackBuffer(bool enabled)
    {
        if (_handle == IntPtr.Zero)
            return;
        try
        {
            IntPtr native = _handle;
            int flag = enabled ? 1 : 0;
            RenderThread.Invoke(() => SR_SetCaptureBackBuffer(native, flag));
        }
        catch (EntryPointNotFoundException) { }
    }

    public bool TryReadBackBuffer(ref byte[]? bgra, out int width, out int height)
    {
        width = height = 0;
        if (_handle == IntPtr.Zero)
            return FailRead("The renderer is not running.");

        try
        {
            IntPtr native = _handle;
            var (found, w, h) = RenderThread.Invoke(() =>
            {
                int rw = 0, rh = 0;
                int result = SR_ReadBackBuffer(native, null, 0, 0, &rw, &rh);
                return (result, rw, rh);
            });
            if (found == 0 || w <= 0 || h <= 0)
                return FailRead(NativeReadError("No captured backbuffer available."));

            int pitch = w * 4;
            long needed = (long)pitch * h;
            if (needed > int.MaxValue)
                return FailRead("The backbuffer is too big to read back.");
            if (bgra == null || bgra.Length < needed)
                bgra = new byte[needed];

            int ok;
            fixed (byte* p = bgra)
            {
                IntPtr dst = (IntPtr)p;
                int length = bgra.Length;
                (ok, w, h) = RenderThread.Invoke(() =>
                {
                    int rw = 0, rh = 0;
                    int result = SR_ReadBackBuffer(native, (byte*)dst, pitch, length, &rw, &rh);
                    return (result, rw, rh);
                });
            }
            if (ok == 0)
                return FailRead(NativeReadError("Could not read captured backbuffer."));
            width = w;
            height = h;
            ReadbackError = string.Empty;
            return true;
        }
        catch (EntryPointNotFoundException)
        {
            return FailRead(OutdatedDll);
        }
    }

    private static string NativeReadError(string fallback)
    {
        string text = LastError();
        return string.IsNullOrWhiteSpace(text) ? fallback : text;
    }

    private bool FailRead(string message)
    {
        ReadbackError = message;
        return false;
    }
}
