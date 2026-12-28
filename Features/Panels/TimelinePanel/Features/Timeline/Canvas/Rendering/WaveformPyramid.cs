namespace SparkyEdit.TimelinePanel.Features;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;

/// <summary>
/// Per-channel peak amplitude data for one audio file, stored as a multi-resolution pyramid.
/// Level 0 is the cache file's native resolution (e.g. ~3000 buckets/s). Each further level is
/// <see cref="Factor"/>x coarser, so any zoom level reads only a handful of buckets per screen pixel and
/// quality is independent of the file's length. Only |amplitude| is kept (the display is a one-sided
/// volume graph). Files whose channels are identical are collapsed to a single (mono) channel.
/// </summary>
public sealed class WaveformPyramid
{
    public const int Factor = 4;

    private readonly ushort[][] _levels; // interleaved per channel: [ch0, ch1, ch0, ch1, ...] amplitude 0..32768
    private readonly int[] _lengths;     // buckets per level

    public int Channels { get; }         // 1 (mono) or 2 (stereo)
    public double Level0BucketSeconds { get; }
    public double DurationSeconds { get; }
    public long SizeBytes { get; }

    private WaveformPyramid(ushort[][] levels, int[] lengths, int channels, double bucketSeconds)
    {
        _levels = levels;
        _lengths = lengths;
        Channels = channels;
        Level0BucketSeconds = bucketSeconds;
        DurationSeconds = lengths[0] * bucketSeconds;
        long bytes = 0;
        foreach (var l in levels) bytes += (long)l.Length * 2;
        SizeBytes = bytes;
    }

    // ------------------------------------------------------------------ loading

    /// <summary>Reads a Sparky "PEAK" v1 file and builds the pyramid. Returns null on failure.</summary>
    public static WaveformPyramid? Load(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16, FileOptions.SequentialScan);
            Span<byte> header = stackalloc byte[20];
            if (fs.Read(header) < 20) return null;

            if (BitConverter.ToUInt32(header) != 0x4B414550) return null; // "PEAK"
            int fileChannels = BitConverter.ToUInt16(header[6..]);
            uint sampleRate = BitConverter.ToUInt32(header[8..]);
            uint samplesPerBucket = BitConverter.ToUInt32(header[12..]);
            uint declaredBuckets = BitConverter.ToUInt32(header[16..]);
            if (fileChannels < 1 || sampleRate == 0 || samplesPerBucket == 0) return null;

            int bytesPerBucket = fileChannels * 4; // per channel: i16 min, i16 max
            long available = (fs.Length - 20) / bytesPerBucket;
            int buckets = (int)Math.Min(declaredBuckets, Math.Min(available, int.MaxValue / 2));
            if (buckets <= 0) return null;

            // Always read as 2 channels (mono files duplicate into both), then collapse if they are identical.
            var stereo = new ushort[(long)buckets * 2];
            bool identical = true;
            const int ChunkBuckets = 1 << 15;
            byte[] buf = new byte[ChunkBuckets * bytesPerBucket];
            int done = 0;

            while (done < buckets)
            {
                int want = Math.Min(ChunkBuckets, buckets - done);
                int need = want * bytesPerBucket;
                int got = 0;
                while (got < need)
                {
                    int r = fs.Read(buf, got, need - got);
                    if (r <= 0) break;
                    got += r;
                }
                int have = got / bytesPerBucket;
                if (have == 0) break;

                for (int i = 0; i < have; i++)
                {
                    int o = i * bytesPerBucket;
                    int l = Math.Max(Math.Abs((int)BitConverter.ToInt16(buf, o)), Math.Abs((int)BitConverter.ToInt16(buf, o + 2)));
                    int r = l;
                    if (fileChannels >= 2)
                        r = Math.Max(Math.Abs((int)BitConverter.ToInt16(buf, o + 4)), Math.Abs((int)BitConverter.ToInt16(buf, o + 6)));
                    if (l != r) identical = false;
                    int di = (done + i) * 2;
                    stereo[di] = (ushort)l;
                    stereo[di + 1] = (ushort)r;
                }
                done += have;
                if (have < want) break;
            }

            if (done <= 0) return null;
            return Build(stereo, done, identical, (double)samplesPerBucket / sampleRate);
        }
        catch
        {
            return null;
        }
    }


    /// <summary>
    /// A pyramid made in memory (the mixed audio of a sequence): <paramref name="stereo"/> holds <paramref name="count"/> buckets of (left, right) amplitude 0..32768, interleaved.
    /// Identical channels collapse to one, like a loaded file.
    /// </summary>
    public static WaveformPyramid? FromStereo(ushort[] stereo, int count, double bucketSeconds)
    {
        if (count <= 0 || bucketSeconds <= 0 || stereo.Length < count * 2)
            return null;

        bool identical = true;
        for (int i = 0; i < count; i++)
        {
            if (stereo[i * 2] != stereo[(i * 2) + 1])
            {
                identical = false;
                break;
            }
        }
        return Build(stereo, count, identical, bucketSeconds);
    }

    private static WaveformPyramid Build(ushort[] stereo, int done, bool identical, double bucketSeconds)
    {
        int buckets = stereo.Length / 2;
        int channels = identical ? 1 : 2;
        ushort[] level0;
        if (channels == 2)
        {
            level0 = done == buckets ? stereo : stereo[..(done * 2)];
        }
        else
        {
            level0 = new ushort[done];
            for (int i = 0; i < done; i++) level0[i] = stereo[i * 2];
        }

        var levels = new List<ushort[]> { level0 };
        var lengths = new List<int> { done };
        while (lengths[^1] > Factor)
        {
            ushort[] src = levels[^1];
            int srcLen = lengths[^1];
            int dstLen = (srcLen + Factor - 1) / Factor;
            var dst = new ushort[dstLen * channels];
            for (int d = 0; d < dstLen; d++)
            {
                int s0 = d * Factor;
                int s1 = Math.Min(srcLen, s0 + Factor);
                for (int c = 0; c < channels; c++)
                {
                    ushort m = 0;
                    for (int s = s0; s < s1; s++)
                    {
                        ushort v = src[s * channels + c];
                        if (v > m) m = v;
                    }
                    dst[d * channels + c] = m;
                }
            }
            levels.Add(dst);
            lengths.Add(dstLen);
        }

        return new WaveformPyramid([.. levels], [.. lengths], channels, bucketSeconds);
    }

    // ------------------------------------------------------------------ querying

    /// <summary>
    /// Fills <paramref name="dst"/> with one pair per screen pixel column: x = left (or only) channel peak,
    /// y = right channel peak, both linear 0..1 (1.0 = full scale, no gain applied).
    /// Column j covers source time [srcStart + j*s, srcStart + (j+1)*s) where s = <paramref name="srcSecPerPixel"/>
    /// (negative for reversed clips). Columns are addressed by absolute clip-local pixel index so the
    /// waveform stays perfectly stable while scrolling.
    /// </summary>
    public void FillColumns(Span<Vector2> dst, double srcStart, double srcSecPerPixel, int firstColumn)
    {
        double step = Math.Abs(srcSecPerPixel);
        if (step < 1e-12) step = 1e-12;

        // Coarsest level whose bucket is not wider than one pixel -> every pixel covers >= 1 bucket
        // (so no peak is ever skipped) and at most ~Factor+1 buckets (so it stays cheap).
        int level = 0;
        double bucketSec = Level0BucketSeconds;
        while (level + 1 < _levels.Length && bucketSec * Factor <= step)
        {
            level++;
            bucketSec *= Factor;
        }

        ushort[] data = _levels[level];
        int len = _lengths[level];
        int ch = Channels;
        const float Scale = 1.0f / 32768.0f;
        bool subBucket = step < bucketSec; // zoomed in beyond the file's native resolution -> interpolate

        for (int k = 0; k < dst.Length; k++)
        {
            double j = firstColumn + k;
            double t0 = srcStart + j * srcSecPerPixel;
            double t1 = t0 + srcSecPerPixel;
            double lo = Math.Min(t0, t1);
            double hi = Math.Max(t0, t1);

            if (hi <= 0 || lo >= DurationSeconds)
            {
                dst[k] = default;
                continue;
            }

            float aL, aR;
            if (subBucket)
            {
                // Linear interpolation between neighbouring buckets: smooth instead of stair-stepped.
                double p = ((lo + hi) * 0.5) / bucketSec - 0.5;
                int i0 = (int)Math.Floor(p);
                float f = (float)(p - i0);
                int a = Math.Clamp(i0, 0, len - 1);
                int b = Math.Clamp(i0 + 1, 0, len - 1);
                aL = data[a * ch] + (data[b * ch] - data[a * ch]) * f;
                aR = ch == 2 ? data[a * ch + 1] + (data[b * ch + 1] - data[a * ch + 1]) * f : aL;
            }
            else
            {
                int a = (int)Math.Floor(lo / bucketSec);
                int b = (int)Math.Ceiling(hi / bucketSec) - 1;
                a = Math.Clamp(a, 0, len - 1);
                b = Math.Clamp(Math.Max(a, b), a, len - 1);
                ushort mL = 0, mR = 0;
                for (int i = a; i <= b; i++)
                {
                    if (data[i * ch] > mL) mL = data[i * ch];
                    if (ch == 2 && data[i * ch + 1] > mR) mR = data[i * ch + 1];
                }
                aL = mL;
                aR = ch == 2 ? mR : aL;
            }

            dst[k] = new Vector2(Math.Min(1.0f, aL * Scale), Math.Min(1.0f, aR * Scale));
        }
    }

    /// <summary>Returns the maximum linear peak amplitude (0..1) across all channels within [<paramref name="startSec"/>, <paramref name="endSec"/>].</summary>
    public float MaxPeakInRange(double startSec, double endSec)
    {
        double lo = Math.Max(0.0, Math.Min(startSec, endSec));
        double hi = Math.Min(DurationSeconds, Math.Max(startSec, endSec));
        if (hi <= lo || _levels.Length == 0 || _lengths[0] == 0)
            return 0f;

        ushort[] data = _levels[0];
        int len = _lengths[0];
        int ch = Channels;
        int a = Math.Clamp((int)Math.Floor(lo / Level0BucketSeconds), 0, len - 1);
        int b = Math.Clamp((int)Math.Ceiling(hi / Level0BucketSeconds) - 1, a, len - 1);
        ushort maxVal = 0;
        for (int i = a; i <= b; i++)
        {
            int idx = i * ch;
            if (data[idx] > maxVal) maxVal = data[idx];
            if (ch == 2 && data[idx + 1] > maxVal) maxVal = data[idx + 1];
        }
        return Math.Min(1.0f, maxVal / 32768.0f);
    }
}

/// <summary>
/// Loads peak files on a background thread and caches the resulting pyramids (LRU, size-capped).
/// The render thread never blocks on disk: until a file is ready, <see cref="TryGet"/> returns null.
/// </summary>
public sealed class WaveformStore : IDisposable
{
    private sealed class Entry
    {
        public WaveformPyramid? Pyramid;
        public bool Failed;
        public long LastUsed;
        public int Attempts;        // loads tried so far for this path (1 = first try)
        public long FailedAtMs;     // Environment.TickCount64 of the last failure
    }

    // A load can fail for a transient reason (peak file missing or still being written when it was first requested).
    // It is retried a few times, spaced out, instead of staying "failed" until the app restarts.
    private const int MaxLoadAttempts = 3;
    private const int RetryAfterMs = 1500;

    private const long MaxBytes = 1L << 30; // 1 GiB of CPU-side peak data

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string, string> _resolvePath;
    private long _tick;
    private bool _disposed;

    /// <summary>Raised (on a worker thread) after a peak file finished loading, so the view can redraw.</summary>
    public event Action? Loaded;

    public WaveformStore(Func<string, string> resolvePath) => _resolvePath = resolvePath;

    public WaveformPyramid? TryGet(string path)
    {
        if (_disposed || string.IsNullOrEmpty(path)) return null;

        int attempts = 1;
        if (_entries.TryGetValue(path, out var existing))
        {
            existing.LastUsed = ++_tick;

            bool canRetry = existing.Failed
                && existing.Attempts < MaxLoadAttempts
                && Environment.TickCount64 - existing.FailedAtMs >= RetryAfterMs;
            if (!canRetry)
                return existing.Pyramid;

            // Forget the failed entry and load again below
            if (!_entries.TryRemove(new KeyValuePair<string, Entry>(path, existing)))
                return null;
            attempts = existing.Attempts + 1;
        }

        var entry = new Entry { LastUsed = ++_tick, Attempts = attempts };
        if (!_entries.TryAdd(path, entry)) return null;

        Task.Run(() =>
        {
            var pyramid = SequenceWaveforms.IsSequencePath(path) ? SequenceWaveforms.Build(path, _resolvePath) : WaveformPyramid.Load(_resolvePath(path));
            if (pyramid == null)
            {
                entry.FailedAtMs = Environment.TickCount64;
                entry.Failed = true;

                // Nothing else would redraw the view once the retry delay has passed
                if (entry.Attempts < MaxLoadAttempts && !_disposed)
                    Task.Delay(RetryAfterMs + 50).ContinueWith(_ => { if (!_disposed) Loaded?.Invoke(); });
            }
            else
            {
                entry.Pyramid = pyramid;
                Evict();
            }
            if (!_disposed) Loaded?.Invoke();
        });
        return null;
    }

    /// <summary>Drops the entries whose load failed (and their retry counters), so they load again. Used after the cache was rebuilt.</summary>
    public void ForgetFailed()
    {
        foreach (var kv in _entries.Where(k => k.Value.Failed))
            _entries.TryRemove(kv);
    }

    private void Evict()
    {
        long total = 0;
        foreach (var e in _entries.Values) total += e.Pyramid?.SizeBytes ?? 0;
        if (total <= MaxBytes) return;

        foreach (var kv in _entries.Where(k => k.Value.Pyramid != null).OrderBy(k => k.Value.LastUsed))
        {
            if (total <= MaxBytes) break;
            if (_entries.TryRemove(kv.Key, out var removed))
                total -= removed.Pyramid?.SizeBytes ?? 0;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _entries.Clear();
    }
}