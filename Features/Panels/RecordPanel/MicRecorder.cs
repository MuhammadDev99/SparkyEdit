namespace SparkyEdit.RecordPanel;

using NAudio.CoreAudioApi;
using NAudio.Wave;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

/// <summary>A microphone (capture device) the user can pick.</summary>
public sealed record MicDevice(string Id, string Name);

/// <summary>What to keep of a recording: one channel (played on both sides), the first two channels as stereo, or all channels mixed to mono.</summary>
public enum ChannelMode
{
    Single,
    Stereo,
    MixMono,
}

public readonly record struct ChannelChoice(ChannelMode Mode, int Index = 0)
{
    /// <summary>The channels of the recording this choice uses.</summary>
    public List<int> UsedChannels(int channels)
    {
        var list = new List<int>();
        switch (Mode)
        {
            case ChannelMode.Single:
                list.Add(Math.Clamp(Index, 0, channels - 1));
                break;
            case ChannelMode.Stereo:
                list.Add(0);
                if (channels > 1)
                    list.Add(1);
                break;
            default:
                for (int c = 0; c < channels; c++)
                    list.Add(c);
                break;
        }
        return list;
    }
}

/// <summary>Turns interleaved frames of any channel count into the stereo that is kept (used by the preview and by the export, so what is heard is what is added).</summary>
public static class TakeMixer
{
    public static void ToStereo(float[] src, int frames, int channels, ChannelChoice choice, float[] dst)
    {
        int pick = Math.Clamp(choice.Index, 0, channels - 1);
        int right = Math.Min(1, channels - 1);
        for (int f = 0; f < frames; f++)
        {
            int o = f * channels;
            float l;
            float r;
            switch (choice.Mode)
            {
                case ChannelMode.Stereo:
                    l = src[o];
                    r = src[o + right];
                    break;
                case ChannelMode.MixMono:
                    float sum = 0f;
                    for (int c = 0; c < channels; c++)
                        sum += src[o + c];
                    l = r = sum / channels;
                    break;
                default:
                    l = r = src[o + pick];
                    break;
            }
            dst[f * 2] = l;
            dst[(f * 2) + 1] = r;
        }
    }
}

/// <summary>
/// Records a microphone with WASAPI. EVERY channel of the device is recorded (raw 32 bit float samples go to a temporary file, so a long take does not fill the memory) and a
/// <see cref="WaveformData"/> overview is built for drawing. Which channel to KEEP is decided afterwards (see <see cref="WriteSelection"/>).
/// The capture can run without recording (<c>Start(id, record: false)</c>): that is the level test, nothing is written. Windows only.
/// </summary>
public sealed class MicRecorder : IDisposable
{
    /// <summary>KSDATAFORMAT_SUBTYPE_IEEE_FLOAT: what a WASAPI shared-mode format says when its samples are 32 bit floats.</summary>
    private static readonly Guid IeeeFloatSubFormat = new("00000003-0000-0010-8000-00aa00389b71");

    private readonly object _gate = new();      // the meter peaks
    private readonly object _writeGate = new(); // the raw file and the waveform
    private MMDevice? _device;
    private WasapiCapture? _capture;
    private SparkyEdit.PlaybackPipeline.AudioOutput.NativeAudioCapture? _nativeCapture;
    private FileStream? _raw;
    private float[] _scratch = new float[4096];
    private float[] _peak = [];
    private float[] _maxPeak = [];
    private bool _isFloat;
    private int _bits;
    private volatile bool _writing;

    /// <summary>Raised when the capture ended (null = stopped on purpose; else why it stopped by itself, e.g. the microphone was unplugged).</summary>
    public event Action<Exception?>? Stopped;

    /// <summary>The microphone is open (recording or testing).</summary>
    public bool IsCapturing { get; private set; }

    /// <summary>Samples are being kept.</summary>
    public bool IsRecording => _writing;

    public int Channels { get; private set; }

    public int SampleRate { get; private set; }

    /// <summary>The temporary file with the raw interleaved float samples of the take (all channels).</summary>
    public string? RawPath { get; private set; }

    public WaveformData? Waveform { get; private set; }

    /// <summary>Set when the disk refused a write (full, removed): the take up to that point is kept.</summary>
    public string? WriteError { get; private set; }

    public long Frames => Waveform?.TotalFrames ?? 0;

    public double Seconds => SampleRate > 0 ? Frames / (double)SampleRate : 0.0;

    public static List<MicDevice> ListDevices()
    {
        var list = new List<MicDevice>();
        if (!OperatingSystem.IsWindows())
        {
            foreach ((string id, string name) in SparkyEdit.PlaybackPipeline.AudioOutput.NativeAudioCapture.ListDevices())
                list.Add(new MicDevice(id, name));
            return list;
        }
        using var enumerator = new MMDeviceEnumerator();
        foreach (MMDevice d in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
        {
            list.Add(new MicDevice(d.ID, d.FriendlyName));
            d.Dispose();
        }
        return list;
    }

    /// <summary>
    /// Opens the microphone (null id = the default one). With <paramref name="record"/> the samples are kept from the first buffer on; without, it only feeds the meters.
    /// Throws when the microphone cannot be opened (none, in use, or blocked by the Windows privacy settings).
    /// </summary>
    public void Start(string? deviceId, bool record)
    {
        if (IsCapturing)
            return;

        if (string.IsNullOrEmpty(deviceId))
        {
            string preferred = SparkyEdit.Features.SettingsStore.Instance.Current.AudioInputDevice ?? string.Empty;
            if (!string.IsNullOrEmpty(preferred))
                deviceId = preferred;
        }

        if (!OperatingSystem.IsWindows())
        {
            var cap = new SparkyEdit.PlaybackPipeline.AudioOutput.NativeAudioCapture(deviceId, 48000, 0, OnNativeCapture);
            _nativeCapture = cap;
            Channels = cap.Channels;
            SampleRate = cap.SampleRate;
            _bits = 32;
            _isFloat = true;

            lock (_gate)
            {
                _peak = new float[Channels];
                _maxPeak = new float[Channels];
            }

            try
            {
                if (record)
                    BeginWriting();
                cap.Start();
            }
            catch
            {
                _writing = false;
                ReleaseCapture();
                DiscardTake();
                throw;
            }
            IsCapturing = true;
            return;
        }

        using var enumerator = new MMDeviceEnumerator();
        if (deviceId == null)
        {
            _device = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
        }
        else
        {
            foreach (MMDevice d in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                if (string.Equals(d.ID, deviceId, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(d.FriendlyName, deviceId, StringComparison.Ordinal))
                {
                    _device = d;
                    break;
                }
                d.Dispose();
            }
            _device ??= enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
        }
        _capture = new WasapiCapture(_device);

        WaveFormat wf = _capture.WaveFormat;
        Channels = Math.Max(1, wf.Channels);
        SampleRate = wf.SampleRate;
        _bits = wf.BitsPerSample;
        _isFloat = wf.Encoding == WaveFormatEncoding.IeeeFloat || (wf is WaveFormatExtensible ext && ext.SubFormat == IeeeFloatSubFormat);

        lock (_gate)
        {
            _peak = new float[Channels];
            _maxPeak = new float[Channels];
        }

        _capture.DataAvailable += OnData;
        _capture.RecordingStopped += OnStopped;
        try
        {
            if (record)
                BeginWriting();
            _capture.StartRecording();
        }
        catch
        {
            _writing = false;
            ReleaseCapture();
            DiscardTake();
            throw;
        }
        IsCapturing = true;
    }

    /// <summary>Starts keeping samples (a new take) on an open microphone.</summary>
    public void BeginWriting()
    {
        DiscardTake();
        lock (_gate)
            Array.Clear(_maxPeak);

        string path = Path.Combine(Path.GetTempPath(), "sparkyedit_rec_" + Guid.NewGuid().ToString("N") + ".f32");
        lock (_writeGate)
        {
            _raw = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
            Waveform = new WaveformData(Channels, SampleRate);
            RawPath = path;
            WriteError = null;
            _writing = true;
        }
    }

    /// <summary>Stops keeping samples and closes the microphone.</summary>
    public void Stop()
    {
        EndWriting();
        if (!OperatingSystem.IsWindows())
        {
            ReleaseCapture();
            IsCapturing = false;
            Stopped?.Invoke(null);
            return;
        }
        if (IsCapturing)
            _capture?.StopRecording(); // OnStopped follows
    }

    private void EndWriting()
    {
        lock (_writeGate)
        {
            _writing = false;
            _raw?.Flush();
            _raw?.Dispose();
            _raw = null;
        }
    }

    /// <summary>The level of every channel since the last call (0..1, then reset to 0), for the meters.</summary>
    public float[] TakePeaks()
    {
        lock (_gate)
        {
            float[] copy = (float[])_peak.Clone();
            Array.Clear(_peak);
            return copy;
        }
    }

    /// <summary>The loudest level every channel reached in the take (0..1).</summary>
    public float[] MaxPeaks()
    {
        lock (_gate)
            return (float[])_maxPeak.Clone();
    }

    /// <summary>
    /// What to preselect: when exactly one of several channels got any sound (a microphone on input 2 of an interface, say) that one is kept,
    /// else the first two channels as stereo (or the only channel).
    /// </summary>
    public ChannelChoice Suggest()
    {
        float[] max = MaxPeaks();
        if (max.Length <= 1)
            return new ChannelChoice(ChannelMode.Single, 0);

        int active = -1;
        int count = 0;
        for (int i = 0; i < max.Length; i++)
        {
            if (max[i] < 0.01f) // quieter than -40 dB: nothing is plugged in there
                continue;
            active = i;
            count++;
        }
        return count == 1 ? new ChannelChoice(ChannelMode.Single, active) : new ChannelChoice(ChannelMode.Stereo);
    }

    private unsafe void OnNativeCapture(IntPtr srcPtr, int frames, int channels)
    {
        if (frames <= 0 || srcPtr == IntPtr.Zero)
            return;
        int count = frames * channels;
        if (_scratch.Length < count)
            _scratch = new float[count];
        new ReadOnlySpan<float>((void*)srcPtr, count).CopyTo(_scratch);
        ProcessFloatSamples(frames);
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0)
            return;

        int bytesPerSample = Math.Max(1, _bits / 8);
        int frames = e.BytesRecorded / (bytesPerSample * Channels);
        int count = frames * Channels;
        if (_scratch.Length < count)
            _scratch = new float[count];

        byte[] b = e.Buffer;
        for (int i = 0; i < count; i++)
        {
            int o = i * bytesPerSample;
            float v;
            if (_isFloat && bytesPerSample == 4)
                v = BitConverter.ToSingle(b, o);
            else if (bytesPerSample == 2)
                v = BitConverter.ToInt16(b, o) / 32768f;
            else if (bytesPerSample == 3)
                v = (((b[o + 2] << 24) | (b[o + 1] << 16) | (b[o] << 8)) >> 8) / 8388608f;
            else if (bytesPerSample == 4)
                v = BitConverter.ToInt32(b, o) / 2147483648f;
            else
                v = 0f;

            _scratch[i] = v;
        }

        ProcessFloatSamples(frames);
    }

    private void ProcessFloatSamples(int frames)
    {
        int count = frames * Channels;
        float[] peaks = new float[Channels];
        for (int i = 0; i < count; i++)
        {
            float a = MathF.Abs(_scratch[i]);
            int ch = i % Channels;
            if (a > peaks[ch])
                peaks[ch] = a;
        }

        bool writing = false;
        lock (_writeGate)
        {
            if (_writing && _raw != null)
            {
                try
                {
                    _raw.Write(MemoryMarshal.AsBytes(_scratch.AsSpan(0, count)));
                    Waveform!.Append(_scratch, frames);
                    writing = true;
                }
                catch (IOException ex)
                {
                    WriteError = ex.Message;
                    _writing = false;
                }
            }
        }

        lock (_gate)
        {
            for (int c = 0; c < Channels; c++)
            {
                if (peaks[c] > _peak[c])
                    _peak[c] = peaks[c];
                if (writing && peaks[c] > _maxPeak[c])
                    _maxPeak[c] = peaks[c];
            }
        }
    }

    private void OnStopped(object? sender, StoppedEventArgs e)
    {
        IsCapturing = false;
        EndWriting();
        ReleaseCapture();
        Stopped?.Invoke(e.Exception);
    }

    private void ReleaseCapture()
    {
        if (_nativeCapture != null)
        {
            _nativeCapture.Dispose();
            _nativeCapture = null;
        }
        if (_capture != null)
        {
            _capture.DataAvailable -= OnData;
            _capture.RecordingStopped -= OnStopped;
            _capture.Dispose();
            _capture = null;
        }
        _device?.Dispose();
        _device = null;
    }

    /// <summary>Forgets the take and deletes its temporary file (close any <see cref="TakeSource"/> on it first).</summary>
    public void DiscardTake()
    {
        EndWriting();
        string? path;
        lock (_writeGate)
        {
            path = RawPath;
            RawPath = null;
            Waveform = null;
        }
        if (path != null)
        {
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// Writes the part of the take to keep as a stereo 32 bit float WAV (what the editor imports): the frames from <paramref name="startFrame"/> to <paramref name="endFrame"/>,
    /// the chosen channel(s), then the gain (or, with <paramref name="normalize"/>, the gain that brings the peak to -1 dB), with a 2 ms fade at both ends so the cut does not click.
    /// </summary>
    public void WriteSelection(string wavPath, ChannelChoice choice, long startFrame, long endFrame, double gainDb, bool normalize)
    {
        string? rawPath = RawPath;
        if (rawPath == null || !File.Exists(rawPath))
            throw new InvalidOperationException("There is no recording.");

        int channels = Channels;
        long total = Frames;
        startFrame = Math.Clamp(startFrame, 0, total);
        endFrame = Math.Clamp(endFrame, 0, total);
        if (endFrame <= startFrame)
            throw new InvalidOperationException("The selected part is empty.");

        float gain = (float)Math.Pow(10.0, gainDb / 20.0);
        if (normalize)
        {
            float peak = ScanPeak(rawPath, channels, choice, startFrame, endFrame);
            if (peak > 1e-6f)
                gain = (float)(Math.Pow(10.0, -1.0 / 20.0) / peak);
        }

        int fade = Math.Max(1, (int)(SampleRate * 0.002));
        long length = endFrame - startFrame;

        using var writer = new WaveFileWriter(wavPath, WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 2));
        ReadBlocks(rawPath, channels, startFrame, endFrame, (src, frames, done) =>
        {
            float[] dst = new float[frames * 2];
            TakeMixer.ToStereo(src, frames, channels, choice, dst);
            for (int f = 0; f < frames; f++)
            {
                long i = done + f;
                float g = gain;
                if (i < fade)
                    g *= (i + 1) / (float)(fade + 1);
                long fromEnd = length - 1 - i;
                if (fromEnd < fade)
                    g *= (fromEnd + 1) / (float)(fade + 1);
                dst[f * 2] = Math.Clamp(dst[f * 2] * g, -1f, 1f);
                dst[(f * 2) + 1] = Math.Clamp(dst[(f * 2) + 1] * g, -1f, 1f);
            }
            writer.WriteSamples(dst, 0, frames * 2);
        });
    }

    private static float ScanPeak(string rawPath, int channels, ChannelChoice choice, long startFrame, long endFrame)
    {
        float peak = 0f;
        ReadBlocks(rawPath, channels, startFrame, endFrame, (src, frames, _) =>
        {
            float[] dst = new float[frames * 2];
            TakeMixer.ToStereo(src, frames, channels, choice, dst);
            for (int i = 0; i < dst.Length; i++)
                peak = Math.Max(peak, Math.Abs(dst[i]));
        });
        return peak;
    }

    /// <summary>Reads the raw file from startFrame to endFrame in blocks; <paramref name="block"/> gets the frames, their count and how many frames came before.</summary>
    private static void ReadBlocks(string rawPath, int channels, long startFrame, long endFrame, Action<float[], int, long> block)
    {
        using var input = new FileStream(rawPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        input.Seek(startFrame * channels * sizeof(float), SeekOrigin.Begin);

        const int framesPerBlock = 4096;
        byte[] bytes = new byte[framesPerBlock * channels * sizeof(float)];
        float[] src = new float[framesPerBlock * channels];
        long done = 0;
        long want = endFrame - startFrame;
        while (done < want)
        {
            int framesWanted = (int)Math.Min(framesPerBlock, want - done);
            int read = input.Read(bytes, 0, framesWanted * channels * sizeof(float));
            int frames = read / (channels * sizeof(float));
            if (frames == 0)
                break;
            Buffer.BlockCopy(bytes, 0, src, 0, frames * channels * sizeof(float));
            block(src, frames, done);
            done += frames;
        }
    }

    public void Dispose()
    {
        if (IsCapturing)
            _capture?.StopRecording();
        EndWriting();
        ReleaseCapture();
        DiscardTake();
    }
}
