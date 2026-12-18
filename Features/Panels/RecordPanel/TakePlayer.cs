namespace SparkyEdit.RecordPanel;

using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using System;
using System.IO;

/// <summary>
/// The take as a stereo sample stream for the preview: reads the raw file, keeps the chosen channel(s) (same <see cref="TakeMixer"/> as the export), plays only between
/// <see cref="In"/> and <see cref="Out"/> and applies the gain. Everything that can change while it plays (position, choice, gain, range) is guarded by one lock.
/// </summary>
public sealed class TakeSource : ISampleProvider, IDisposable
{
    private readonly object _gate = new();
    private readonly FileStream _file;
    private readonly int _channels;
    private byte[] _bytes = [];
    private float[] _src = [];
    private float[] _dst = [];
    private long _pos;
    private long _in;
    private long _out;
    private float _gain = 1f;
    private ChannelChoice _choice;

    public TakeSource(string rawPath, int channels, int sampleRate, long totalFrames)
    {
        _file = new FileStream(rawPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        _channels = channels;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 2);
        _out = totalFrames;
    }

    public WaveFormat WaveFormat { get; }

    public long Position
    {
        get
        {
            lock (_gate)
                return _pos;
        }
        set
        {
            lock (_gate)
                _pos = Math.Max(0, value);
        }
    }

    public long In
    {
        get
        {
            lock (_gate)
                return _in;
        }
    }

    public long Out
    {
        get
        {
            lock (_gate)
                return _out;
        }
    }

    public void SetRange(long start, long end)
    {
        lock (_gate)
        {
            _in = start;
            _out = end;
        }
    }

    public void SetChoice(ChannelChoice choice)
    {
        lock (_gate)
            _choice = choice;
    }

    public void SetGain(float gain)
    {
        lock (_gate)
            _gain = gain;
    }

    public int Read(float[] buffer, int offset, int count)
    {
        lock (_gate)
        {
            int frames = count / 2;
            long remaining = _out - _pos;
            if (remaining <= 0 || frames <= 0)
                return 0;
            frames = (int)Math.Min(frames, remaining);

            int needBytes = frames * _channels * sizeof(float);
            if (_bytes.Length < needBytes)
            {
                _bytes = new byte[needBytes];
                _src = new float[frames * _channels];
                _dst = new float[frames * 2];
            }

            _file.Position = _pos * _channels * sizeof(float);
            int read = _file.Read(_bytes, 0, needBytes);
            int got = read / (_channels * sizeof(float));
            if (got == 0)
                return 0;

            Buffer.BlockCopy(_bytes, 0, _src, 0, got * _channels * sizeof(float));
            TakeMixer.ToStereo(_src, got, _channels, _choice, _dst);
            for (int i = 0; i < got * 2; i++)
                buffer[offset + i] = Math.Clamp(_dst[i] * _gain, -1f, 1f);

            _pos += got;
            return got * 2;
        }
    }

    public void Dispose()
    {
        lock (_gate)
            _file.Dispose();
    }
}

/// <summary>Plays a <see cref="TakeSource"/> on the default speakers (WASAPI, shared mode), resampled to what the speakers run at.</summary>
public sealed class TakePlayback : IDisposable
{
    private readonly TakeSource _source;
    private WasapiOut? _out;
    private SparkyEdit.PlaybackPipeline.AudioOutput.NativeAudioOutput? _nativeOut;
    private float[] _nativeScratch = [];

    public TakePlayback(TakeSource source) => _source = source;

    public bool IsPlaying { get; private set; }

    /// <summary>Raised when the playback reached the end of the range.</summary>
    public event Action? Finished;

    /// <summary>Opens the output ahead of the first Play, so the click does not wait for WASAPI to start.</summary>
    public void Prepare()
    {
        if (_out == null && _nativeOut == null)
            Open();
    }

    public void Play()
    {
        if (_out == null && _nativeOut == null)
            Open();
        if (_source.Position < _source.In || _source.Position >= _source.Out)
            _source.Position = _source.In;
        if (_nativeOut != null)
            _nativeOut.Start();
        else
            _out!.Play();
        IsPlaying = true;
    }

    public void Pause()
    {
        _nativeOut?.Stop();
        _out?.Pause();
        IsPlaying = false;
    }

    private unsafe void Open()
    {
        string preferred = SparkyEdit.Features.SettingsStore.Instance.Current.AudioOutputDevice ?? string.Empty;
        if (!OperatingSystem.IsWindows())
        {
            int sr = _source.WaveFormat.SampleRate;
            string? devName = string.IsNullOrEmpty(preferred) ? null : preferred;
            SparkyEdit.PlaybackPipeline.AudioOutput.NativeAudioOutput? nativeOut = null;
            nativeOut = new SparkyEdit.PlaybackPipeline.AudioOutput.NativeAudioOutput(devName, sr, 2, 100, (dstPtr, frames) =>
            {
                int need = frames * 2;
                if (_nativeScratch.Length < need)
                    _nativeScratch = new float[need];
                int read = _source.Read(_nativeScratch, 0, need);
                var dst = new Span<float>((void*)dstPtr, need);
                if (read > 0)
                    _nativeScratch.AsSpan(0, read).CopyTo(dst);
                if (read < need)
                    dst[read..].Clear();
                if (read == 0)
                {
                    bool ended = IsPlaying;
                    IsPlaying = false;
                    nativeOut?.Stop();
                    if (ended)
                        Finished?.Invoke();
                }
            });
            _nativeOut = nativeOut;
            return;
        }

        MMDevice? chosen = null;
        using (var enumerator = new MMDeviceEnumerator())
        {
            if (!string.IsNullOrEmpty(preferred))
            {
                foreach (MMDevice d in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
                {
                    if (string.Equals(d.FriendlyName, preferred, StringComparison.Ordinal))
                    {
                        chosen = d;
                        break;
                    }
                    d.Dispose();
                }
            }
            chosen ??= enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        }

        int rate = chosen.AudioClient.MixFormat.SampleRate;

        ISampleProvider provider = _source;
        if (rate != _source.WaveFormat.SampleRate)
            provider = new WdlResamplingSampleProvider(provider, rate);

        var output = new WasapiOut(chosen, AudioClientShareMode.Shared, true, 100);
        output.Init(new SampleToWaveProvider(provider));
        output.PlaybackStopped += (_, _) =>
        {
            // the sound ran out (end of the range): the output is spent, the next Play opens a new one
            bool ended = IsPlaying;
            IsPlaying = false;
            if (ReferenceEquals(_out, output))
            {
                _out = null;
                output.Dispose();
            }
            if (ended)
                Finished?.Invoke();
        };
        _out = output;
    }

    public void Dispose()
    {
        SparkyEdit.PlaybackPipeline.AudioOutput.NativeAudioOutput? nativeOut = _nativeOut;
        _nativeOut = null;
        if (nativeOut != null)
            try { nativeOut.Dispose(); } catch { }

        WasapiOut? output = _out;
        _out = null;
        IsPlaying = false;
        if (output != null)
        {
            try
            {
                output.Stop();
            }
            catch (Exception)
            {
            }
            output.Dispose();
        }
    }
}
