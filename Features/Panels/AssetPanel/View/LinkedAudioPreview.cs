namespace SparkyEdit.AssetPanel;

using Avalonia.Threading;
using SparkyEdit.Features;
using SparkyEdit.PlaybackPipeline.AudioOutput;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
#if SPARKY_WINDOWS
using NAudio.CoreAudioApi;
using NAudio.Wave;
#endif

/// <summary>
/// Lightweight click-to-preview audio player for SFX/audio files in linked Library folders.
/// Decodes up to 30 seconds via FFmpeg to 48 kHz stereo float PCM and plays through NativeAudioOutput
/// (Linux) or WASAPI (Windows).
/// </summary>
internal static class LinkedAudioPreview
{
    private const int SampleRate = 48000;
    private const int Channels = 2;
    private const int MaxPreviewSeconds = 30;

    private static readonly object Gate = new();
    private static CancellationTokenSource? s_cts;
    private static NativeAudioOutput? s_nativeOut;
#if SPARKY_WINDOWS
    private static WasapiOut? s_wasapiOut;
#endif

    public static string? PlayingPath { get; private set; }
    public static event Action? StateChanged;

    static LinkedAudioPreview()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => StopInternal(notify: false);
    }

    public static bool IsPlaying(string filePath) =>
        PlayingPath != null && string.Equals(PlayingPath, filePath, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    public static void Toggle(string filePath)
    {
        if (IsPlaying(filePath))
        {
            Stop();
            return;
        }

        Stop();
        string? ffmpeg = FfmpegTools.Find("ffmpeg");
        if (string.IsNullOrEmpty(ffmpeg) || !File.Exists(filePath))
            return;

        var cts = new CancellationTokenSource();
        lock (Gate)
        {
            s_cts = cts;
            PlayingPath = filePath;
        }
        StateChanged?.Invoke();

        _ = Task.Run(() => DecodeAndPlayAsync(ffmpeg, filePath, cts));
    }

    public static void Stop() => StopInternal(notify: true);

    private static void StopInternal(bool notify)
    {
        CancellationTokenSource? cts;
        NativeAudioOutput? nativeOut;
#if SPARKY_WINDOWS
        WasapiOut? wasapiOut;
#endif
        bool hadPlaying;

        lock (Gate)
        {
            cts = s_cts;
            s_cts = null;
            nativeOut = s_nativeOut;
            s_nativeOut = null;
#if SPARKY_WINDOWS
            wasapiOut = s_wasapiOut;
            s_wasapiOut = null;
#endif
            hadPlaying = PlayingPath != null;
            PlayingPath = null;
        }

        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }
        try { nativeOut?.Dispose(); } catch { }
#if SPARKY_WINDOWS
        try { wasapiOut?.Stop(); } catch { }
        try { wasapiOut?.Dispose(); } catch { }
#endif

        if (notify && hadPlaying)
            Dispatcher.UIThread.Post(() => StateChanged?.Invoke());
    }

    private static unsafe void DecodeAndPlayAsync(string ffmpegPath, string filePath, CancellationTokenSource cts)
    {
        CancellationToken ct = cts.Token;
        float[]? samples = null;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-nostdin");
            psi.ArgumentList.Add("-v");
            psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(filePath);
            psi.ArgumentList.Add("-t");
            psi.ArgumentList.Add(MaxPreviewSeconds.ToString());
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("f32le");
            psi.ArgumentList.Add("-ac");
            psi.ArgumentList.Add(Channels.ToString());
            psi.ArgumentList.Add("-ar");
            psi.ArgumentList.Add(SampleRate.ToString());
            psi.ArgumentList.Add("pipe:1");

            using var proc = Process.Start(psi);
            if (proc == null)
            {
                StopIfCurrent(cts);
                return;
            }

            using var reg = ct.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            });

            using var ms = new MemoryStream();
            proc.StandardOutput.BaseStream.CopyTo(ms);
            proc.WaitForExit(5000);

            if (ct.IsCancellationRequested || ms.Length < sizeof(float) * Channels)
            {
                StopIfCurrent(cts);
                return;
            }

            byte[] raw = ms.ToArray();
            int sampleCount = raw.Length / sizeof(float);
            samples = new float[sampleCount];
            Buffer.BlockCopy(raw, 0, samples, 0, sampleCount * sizeof(float));
        }
        catch
        {
            StopIfCurrent(cts);
            return;
        }

        if (ct.IsCancellationRequested || samples == null || samples.Length == 0)
        {
            StopIfCurrent(cts);
            return;
        }

        try
        {
#if SPARKY_WINDOWS
            var provider = new BufferSampleProvider(samples, SampleRate, Channels);
            var output = new WasapiOut(AudioClientShareMode.Shared, 80);
            output.Init(provider);
            output.PlaybackStopped += (_, _) => StopIfCurrent(cts);
            lock (Gate)
            {
                if (!ReferenceEquals(s_cts, cts) || ct.IsCancellationRequested)
                {
                    output.Dispose();
                    return;
                }
                s_wasapiOut = output;
            }
            output.Play();
#else
            int pos = 0;
            float[] buf = samples;
            NativeAudioOutput? nativeOut = null;
            nativeOut = new NativeAudioOutput(SampleRate, Channels, 40, (dstPtr, frames) =>
            {
                int need = frames * Channels;
                var dst = new Span<float>((void*)dstPtr, need);
                int avail = buf.Length - pos;
                if (avail <= 0)
                {
                    dst.Clear();
                    Dispatcher.UIThread.Post(() => StopIfCurrent(cts));
                    return;
                }
                int take = Math.Min(need, avail);
                buf.AsSpan(pos, take).CopyTo(dst);
                if (take < need)
                    dst[take..].Clear();
                pos += take;
            });

            lock (Gate)
            {
                if (!ReferenceEquals(s_cts, cts) || ct.IsCancellationRequested)
                {
                    nativeOut.Dispose();
                    return;
                }
                s_nativeOut = nativeOut;
            }
            nativeOut.Start();
#endif
        }
        catch
        {
            StopIfCurrent(cts);
        }
    }

    private static void StopIfCurrent(CancellationTokenSource cts)
    {
        bool match;
        lock (Gate)
            match = ReferenceEquals(s_cts, cts);
        if (match)
            StopInternal(notify: true);
    }

#if SPARKY_WINDOWS
    private sealed class BufferSampleProvider : ISampleProvider
    {
        private readonly float[] _data;
        private int _pos;

        public BufferSampleProvider(float[] data, int sampleRate, int channels)
        {
            _data = data;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            int avail = _data.Length - _pos;
            if (avail <= 0)
                return 0;
            int take = Math.Min(count, avail);
            Array.Copy(_data, _pos, buffer, offset, take);
            _pos += take;
            return take;
        }
    }
#endif
}
