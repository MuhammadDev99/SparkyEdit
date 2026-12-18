namespace SparkyEdit.PlaybackPipeline.AudioOutput;

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

/// <summary>Cross-platform audio playback device backed by native libAudioIO.so (miniaudio).</summary>
internal sealed unsafe class NativeAudioOutput : IDisposable
{
    private const string Dll = "AudioIO";

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void RenderCallback(IntPtr dst, uint frames, IntPtr userData);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void DeviceCallback(IntPtr id, IntPtr name, IntPtr userData);

    private readonly Action<IntPtr, int> _onRender;
    private readonly RenderCallback _pinnedCb;
    private IntPtr _handle;
    private bool _disposed;

    public int SampleRate { get; }
    public int Channels { get; }

    public NativeAudioOutput(int sampleRate, int channels, int latencyMs, Action<IntPtr, int> onRender)
        : this(null, sampleRate, channels, latencyMs, onRender)
    {
    }

    public NativeAudioOutput(string? deviceNameOrId, int sampleRate, int channels, int latencyMs, Action<IntPtr, int> onRender)
    {
        SampleRate = sampleRate;
        Channels = channels;
        _onRender = onRender;
        _pinnedCb = (dst, frames, _) => _onRender(dst, (int)frames);
        try
        {
            _handle = aio_play_create_ex(deviceNameOrId, sampleRate, channels, latencyMs, _pinnedCb, IntPtr.Zero);
        }
        catch (EntryPointNotFoundException)
        {
            _handle = aio_play_create(sampleRate, channels, latencyMs, _pinnedCb, IntPtr.Zero);
        }
        if (_handle == IntPtr.Zero)
            throw new InvalidOperationException("AudioIO playback failed: " + LastError());
    }

    public static List<(string Id, string Name)> ListDevices()
    {
        var list = new List<(string Id, string Name)>();
        try
        {
            DeviceCallback cb = (idPtr, namePtr, _) =>
            {
                string id = Marshal.PtrToStringUTF8(idPtr) ?? string.Empty;
                string name = Marshal.PtrToStringUTF8(namePtr) ?? "Audio Output";
                list.Add((id, name));
            };
            aio_list_playback_devices(cb, IntPtr.Zero);
            GC.KeepAlive(cb);
        }
        catch (EntryPointNotFoundException)
        {
            // Older libAudioIO without playback enumeration
        }
        return list;
    }

    public void Start()
    {
        if (_handle == IntPtr.Zero)
            throw new ObjectDisposedException(nameof(NativeAudioOutput));
        if (aio_play_start(_handle) != 0)
            throw new InvalidOperationException("AudioIO start failed: " + LastError());
    }

    public void Stop()
    {
        if (_handle != IntPtr.Zero)
            aio_play_stop(_handle);
    }

    public ulong PlayedFrames => _handle != IntPtr.Zero ? aio_play_played_frames(_handle) : 0;

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        IntPtr h = _handle;
        _handle = IntPtr.Zero;
        if (h != IntPtr.Zero)
        {
            aio_play_stop(h);
            aio_play_destroy(h);
        }
        GC.KeepAlive(_pinnedCb);
    }

    private static string LastError() => Marshal.PtrToStringAnsi(aio_last_error()) ?? "unknown error";

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int aio_list_playback_devices(DeviceCallback cb, IntPtr userData);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr aio_play_create(int sampleRate, int channels, int latencyMs, RenderCallback cb, IntPtr userData);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr aio_play_create_ex([MarshalAs(UnmanagedType.LPUTF8Str)] string? deviceId, int sampleRate, int channels, int latencyMs, RenderCallback cb, IntPtr userData);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int aio_play_start(IntPtr s);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int aio_play_stop(IntPtr s);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void aio_play_destroy(IntPtr s);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern ulong aio_play_played_frames(IntPtr s);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr aio_last_error();
}

/// <summary>Cross-platform audio capture device backed by native libAudioIO.so (miniaudio).</summary>
internal sealed unsafe class NativeAudioCapture : IDisposable
{
    private const string Dll = "AudioIO";

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void CaptureCallback(IntPtr src, uint frames, uint channels, IntPtr userData);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void DeviceCallback(IntPtr id, IntPtr name, IntPtr userData);

    private readonly Action<IntPtr, int, int> _onCapture;
    private readonly CaptureCallback _pinnedCb;
    private IntPtr _handle;
    private bool _disposed;

    public int SampleRate { get; }
    public int Channels { get; }

    public NativeAudioCapture(string? deviceId, int sampleRate, int channels, Action<IntPtr, int, int> onCapture)
    {
        _onCapture = onCapture;
        _pinnedCb = (src, frames, ch, _) => _onCapture(src, (int)frames, (int)ch);
        _handle = aio_cap_create(deviceId, sampleRate, channels, _pinnedCb, IntPtr.Zero, out int outRate, out int outChannels);
        if (_handle == IntPtr.Zero)
            throw new InvalidOperationException("AudioIO capture failed: " + LastError());
        SampleRate = outRate > 0 ? outRate : 48000;
        Channels = Math.Max(1, outChannels);
    }

    public static List<(string Id, string Name)> ListDevices()
    {
        var list = new List<(string Id, string Name)>();
        DeviceCallback cb = (idPtr, namePtr, _) =>
        {
            string id = Marshal.PtrToStringUTF8(idPtr) ?? string.Empty;
            string name = Marshal.PtrToStringUTF8(namePtr) ?? "Microphone";
            list.Add((id, name));
        };
        aio_list_capture_devices(cb, IntPtr.Zero);
        GC.KeepAlive(cb);
        return list;
    }

    public void Start()
    {
        if (_handle == IntPtr.Zero)
            throw new ObjectDisposedException(nameof(NativeAudioCapture));
        if (aio_cap_start(_handle) != 0)
            throw new InvalidOperationException("AudioIO capture start failed: " + LastError());
    }

    public void Stop()
    {
        if (_handle != IntPtr.Zero)
            aio_cap_stop(_handle);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        IntPtr h = _handle;
        _handle = IntPtr.Zero;
        if (h != IntPtr.Zero)
        {
            aio_cap_stop(h);
            aio_cap_destroy(h);
        }
        GC.KeepAlive(_pinnedCb);
    }

    private static string LastError() => Marshal.PtrToStringAnsi(aio_last_error()) ?? "unknown error";

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int aio_list_capture_devices(DeviceCallback cb, IntPtr userData);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr aio_cap_create([MarshalAs(UnmanagedType.LPUTF8Str)] string? deviceId, int sampleRate, int channels, CaptureCallback cb, IntPtr userData, out int outRate, out int outChannels);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int aio_cap_start(IntPtr c);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int aio_cap_stop(IntPtr c);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void aio_cap_destroy(IntPtr c);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr aio_last_error();
}

/// <summary>Cross-platform enumeration of available audio output and input devices.</summary>
public static class AudioDeviceCatalog
{
    public static List<(string Id, string Name)> ListOutputDevices()
    {
        try
        {
            if (!OperatingSystem.IsWindows())
                return NativeAudioOutput.ListDevices();

            var list = new List<(string Id, string Name)>();
            using var enumerator = new NAudio.CoreAudioApi.MMDeviceEnumerator();
            foreach (NAudio.CoreAudioApi.MMDevice d in enumerator.EnumerateAudioEndPoints(
                NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.DeviceState.Active))
            {
                list.Add((d.ID, d.FriendlyName));
                d.Dispose();
            }
            return list;
        }
        catch
        {
            return [];
        }
    }

    public static List<(string Id, string Name)> ListInputDevices()
    {
        try
        {
            if (!OperatingSystem.IsWindows())
                return NativeAudioCapture.ListDevices();

            var list = new List<(string Id, string Name)>();
            using var enumerator = new NAudio.CoreAudioApi.MMDeviceEnumerator();
            foreach (NAudio.CoreAudioApi.MMDevice d in enumerator.EnumerateAudioEndPoints(
                NAudio.CoreAudioApi.DataFlow.Capture, NAudio.CoreAudioApi.DeviceState.Active))
            {
                list.Add((d.ID, d.FriendlyName));
                d.Dispose();
            }
            return list;
        }
        catch
        {
            return [];
        }
    }

    /// <summary>The name of the device Windows uses when no device is chosen (what "System default" means right now); null when it cannot be told (no device, or not Windows).</summary>
    public static string? DefaultOutputName() => DefaultName(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.Role.Multimedia);

    /// <summary>Same for the microphone (the console role is the one the Record panel opens).</summary>
    public static string? DefaultInputName() => DefaultName(NAudio.CoreAudioApi.DataFlow.Capture, NAudio.CoreAudioApi.Role.Console);

    private static string? DefaultName(NAudio.CoreAudioApi.DataFlow flow, NAudio.CoreAudioApi.Role role)
    {
        if (!OperatingSystem.IsWindows())
            return null;
        try
        {
            using var enumerator = new NAudio.CoreAudioApi.MMDeviceEnumerator();
            using NAudio.CoreAudioApi.MMDevice d = enumerator.GetDefaultAudioEndpoint(flow, role);
            return d.FriendlyName;
        }
        catch
        {
            return null;
        }
    }
}
