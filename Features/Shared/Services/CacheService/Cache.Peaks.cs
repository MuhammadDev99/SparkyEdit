namespace SparkyEdit.Features;

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Waveform peak files (read by the editor's WaveformCache).
/// Header = "PEAK", u16 version, u16 channels, u32 sample rate, u32 samples per bucket, u32 bucket count (little endian, 20 bytes);
/// then per bucket and channel: i16 min, i16 max.
/// </summary>
internal static class CachePeaks
{
    public const int SampleRate = 48000;
    public const int Channels = 2;
    public const int SamplesPerBucket = 16; // ~3000 buckets/s (~86 MB per hour of stereo)
    public const int HeaderSize = 20;

    private static byte[] Header(int buckets)
    {
        byte[] head = new byte[HeaderSize];
        head[0] = (byte)'P';
        head[1] = (byte)'E';
        head[2] = (byte)'A';
        head[3] = (byte)'K';
        BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(6), Channels);
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(8), SampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(12), SamplesPerBucket);
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(16), (uint)buckets);
        return head;
    }

    /// <summary>True if <paramref name="path"/> is a complete peak file at the current resolution.</summary>
    public static bool IsCurrent(string path)
    {
        try
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            byte[] head = new byte[HeaderSize];
            int read = 0;
            while (read < HeaderSize)
            {
                int n = f.Read(head, read, HeaderSize - read);
                if (n <= 0)
                    return false;
                read += n;
            }

            if (head[0] != 'P' || head[1] != 'E' || head[2] != 'A' || head[3] != 'K')
                return false;
            ushort version = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(4));
            ushort ch = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(6));
            uint rate = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(8));
            uint spb = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(12));
            uint buckets = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(16));
            if (version != 1 || ch != Channels || rate != SampleRate || spb != SamplesPerBucket || buckets == 0)
                return false;
            return f.Length == HeaderSize + (long)buckets * ch * 4;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Reduces interleaved little-endian s16 stereo to one (min, max) pair per channel and bucket of <paramref name="spb"/> frames.
    /// The last bucket may be shorter. Returns the number of buckets written to <paramref name="output"/>.
    /// </summary>
    internal static int Reduce(ReadOnlySpan<short> samples, int channels, int spb, short[] output)
    {
        int frames = samples.Length / channels;
        int buckets = 0;
        int o = 0;
        for (int start = 0; start < frames; start += spb)
        {
            int end = Math.Min(frames, start + spb);
            for (int c = 0; c < channels; c++)
            {
                short min = short.MaxValue;
                short max = short.MinValue;
                for (int f = start; f < end; f++)
                {
                    short s = samples[f * channels + c];
                    if (s < min) min = s;
                    if (s > max) max = s;
                }
                output[o++] = min;
                output[o++] = max;
            }
            buckets++;
        }
        return buckets;
    }

    /// <summary>
    /// ffmpeg decodes <paramref name="audioPath"/> to raw 48 kHz stereo s16; buckets are reduced in streamed chunks (constant memory,
    /// works for any length). The file is written under a temp name and moved into place only when complete.
    /// </summary>
    public static async Task<(bool Ok, string Message)> GenerateAsync(
        string audioPath, string peakPath, double totalDuration, Action<int>? onProgress, CancellationToken ct)
    {
        const int frameBytes = Channels * 2;
        const int chunkBytes = SamplesPerBucket * 65536 * frameBytes; // always whole buckets
        long expectedFrames = totalDuration > 0 ? (long)(totalDuration * SampleRate) : 0;

        string tmp = CacheFiles.PartialPath(peakPath);
        var args = new List<string>
        {
            "-v", "error", "-hide_banner", "-nostdin", "-i", audioPath,
            "-vn", "-map", "0:a:0", "-ac", Channels.ToString(), "-ar", SampleRate.ToString(),
            "-f", "s16le", "-acodec", "pcm_s16le", "pipe:1",
        };

        using var process = new System.Diagnostics.Process { StartInfo = FfmpegTools.CreateStartInfo("ffmpeg", args, binaryStdout: true) };
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return (false, $"could not start ffmpeg: {ex.Message}");
        }

        using var killOnCancel = ct.Register(() => FfmpegTools.Kill(process));
        var tail = new FfmpegTools.StderrTail(process.StandardError);

        long frames = 0;
        int buckets = 0;
        int lastPct = -1;
        bool ok = false;
        try
        {
            byte[] raw = new byte[chunkBytes];
            short[] reduced = new short[(chunkBytes / frameBytes / SamplesPerBucket + 1) * Channels * 2];
            Stream pipe = process.StandardOutput.BaseStream;

            using (var pf = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await pf.WriteAsync(Header(0), ct); // patched at the end

                while (true)
                {
                    int filled = 0;
                    while (filled < chunkBytes)
                    {
                        int n = await pipe.ReadAsync(raw.AsMemory(filled, chunkBytes - filled), CancellationToken.None);
                        if (n <= 0)
                            break;
                        filled += n;
                    }
                    if (filled == 0)
                        break;

                    int usable = filled - filled % frameBytes;
                    if (usable > 0)
                    {
                        int nb = Reduce(MemoryMarshal.Cast<byte, short>(raw.AsSpan(0, usable)), Channels, SamplesPerBucket, reduced);
                        await pf.WriteAsync(MemoryMarshal.AsBytes(reduced.AsSpan(0, nb * Channels * 2)).ToArray(), ct);
                        frames += usable / frameBytes;
                        buckets += nb;

                        if (onProgress != null && expectedFrames > 0)
                        {
                            int pct = (int)Math.Min(99, frames * 100 / expectedFrames);
                            if (pct != lastPct)
                            {
                                lastPct = pct;
                                onProgress(pct);
                            }
                        }
                    }

                    if (filled < chunkBytes)
                        break; // end of the stream
                }

                await process.WaitForExitAsync(CancellationToken.None);
                ok = process.ExitCode == 0 && buckets > 0;
                if (ok)
                {
                    pf.Seek(0, SeekOrigin.Begin);
                    await pf.WriteAsync(Header(buckets), ct);
                }
            }

            ct.ThrowIfCancellationRequested();

            if (ok)
            {
                await CacheFiles.CommitAsync(tmp, peakPath, ct);
                onProgress?.Invoke(100);
            }
            return (ok, ok ? string.Empty : (tail.Text() is { Length: > 0 } text ? text : "no audio data"));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, $"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            FfmpegTools.Kill(process);
            CacheFiles.Discard(tmp);
        }
    }
}
