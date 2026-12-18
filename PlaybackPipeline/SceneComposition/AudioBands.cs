namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using SparkyEdit.Mcp;
using SparkyEdit.PlaybackPipeline.AudioOutput;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading.Tasks;

/// <summary>
/// The loudness of three frequency bands of a sound over time, for the Link effect's Bass / Mid / High sources. The waveform peaks that the other audio sources use hold no frequency information,
/// so this reads the sound itself (the conformed cache WAV, the same file the mixer plays) once per file, cuts it into short windows, runs an FFT on each and adds up the energy per band.
/// <para>
/// Bands: Bass 20-150 Hz, Mid 150-2000 Hz, High 2000-16000 Hz. Each band is divided by its own loud level in the file (the 98th percentile), so a bass line and a hi-hat both reach 1 on their loud
/// passages, and a quiet file still moves the Link. The result is a plain array per band (<see cref="HopSeconds"/> apart), so a lookup is two array reads: no analysis happens while playing.
/// </para>
/// <para>
/// It is a pure function of the file: previews and exports read the same numbers. The first use of a file analyses it (about a second for a song); <see cref="Prewarm"/> does that in the background,
/// e.g. when the user picks the source. Opens its own mapping of the WAV, so it never touches the mixer's cache and may run on any thread.
/// </para>
/// </summary>
public static class AudioBands
{
    public const double HopSeconds = 0.02;
    public const int BandCount = 3;

    /// <summary>Band edges in Hz: Bass, Mid and High are [Edges[i], Edges[i + 1]).</summary>
    public static readonly double[] Edges = [20.0, 150.0, 2000.0, 16000.0];

    /// <summary>Below this the band is treated as silence (amplitude, 1 = a full scale sine in the band): a noise floor does not get stretched to 1.</summary>
    private const double NoiseFloor = 0.002;

    public sealed class Envelope
    {
        public float[][] Bands { get; }
        public double HopSecs { get; }
        public double DurationSeconds { get; }

        public Envelope(float[][] bands, double hopSeconds, double durationSeconds)
        {
            Bands = bands;
            HopSecs = hopSeconds;
            DurationSeconds = durationSeconds;
        }

        /// <summary>The band (0 Bass, 1 Mid, 2 High) at a time in the file, 0..1, linearly between the two nearest windows. Outside the file = 0.</summary>
        public double Sample(int band, double seconds)
        {
            if ((uint)band >= (uint)Bands.Length || seconds < 0.0)
                return 0.0;
            float[] a = Bands[band];
            if (a.Length == 0)
                return 0.0;
            double pos = seconds / HopSecs;
            int i = (int)Math.Floor(pos);
            if (i >= a.Length)
                return 0.0;
            double f = pos - i;
            double v0 = a[i];
            double v1 = i + 1 < a.Length ? a[i + 1] : v0;
            return v0 + ((v1 - v0) * f);
        }
    }

    private static readonly ConcurrentDictionary<string, Lazy<Envelope?>> s_cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The analysis of a WAV (made on first use, then kept). Null when the file cannot be read (it is looked at again next time).</summary>
    public static Envelope? Get(string wavPath)
    {
        string key;
        try
        {
            var info = new FileInfo(wavPath);
            if (!info.Exists)
                return null;
            key = wavPath + "|" + info.Length + "|" + info.LastWriteTimeUtc.Ticks; // a rewritten cache file is a new entry
        }
        catch (Exception)
        {
            return null;
        }

        Lazy<Envelope?> lazy = s_cache.GetOrAdd(key, _ => new Lazy<Envelope?>(() => AnalyzeFile(wavPath), true));
        Envelope? env = lazy.Value;
        if (env == null)
        {
            s_cache.TryRemove(key, out _);
            return null;
        }

        // drop the entries of older versions of this file
        foreach (string other in s_cache.Keys)
        {
            if (other != key && other.StartsWith(wavPath + "|", StringComparison.OrdinalIgnoreCase))
                s_cache.TryRemove(other, out _);
        }
        return env;
    }

    /// <summary>Starts the analysis of a file in the background so the first frame that needs it does not wait.</summary>
    public static void Prewarm(string wavPath) => _ = Task.Run(() => Get(wavPath));

    private static Envelope? AnalyzeFile(string wavPath)
    {
        WavSource? wav = WavSource.Open(wavPath);
        if (wav == null)
            return null;
        try
        {
            int rate = wav.SampleRate;
            int n = FftSizeFor(rate);
            int hop = Math.Max(1, (int)Math.Round(rate * HopSeconds));
            long frames = wav.FrameCount;
            int windows = (int)Math.Min(int.MaxValue / 4, (frames + hop - 1) / hop);
            if (windows <= 0)
                return null;

            var reader = new float[n];
            var source = new WindowSource((start, dst) =>
            {
                Array.Clear(dst);
                long from = Math.Max(0, start);
                long to = Math.Min(frames, start + n);
                if (to <= from)
                    return;
                int count = (int)(to - from);
                if (!wav.TryReadMono(reader, count, from, 1.0))
                    throw new ObjectDisposedException(nameof(WavSource));
                Array.Copy(reader, 0, dst, (int)(from - start), count);
            });
            float[][] bands = AnalyzeWindows(source, windows, hop, rate, n);
            return new Envelope(bands, hop / (double)rate, frames / (double)rate);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("AudioBands: could not analyse " + wavPath + ": " + ex.Message);
            return null;
        }
        finally
        {
            wav.Dispose();
        }
    }

    /// <summary>Hands out the n samples of the window that starts at a sample position (zero padded outside the sound). A delegate, so the analysis can run on a synthetic signal in a test.</summary>
    public delegate void WindowReader(long windowStart, float[] destination);

    public sealed class WindowSource
    {
        private readonly WindowReader _read;
        public WindowSource(WindowReader read) => _read = read;
        public void Read(long windowStart, float[] destination) => _read(windowStart, destination);
    }

    private static int FftSizeFor(int sampleRate) => sampleRate <= 24000 ? 1024 : 2048;

    /// <summary>Analyses mono samples held in memory (a test, a short sound).</summary>
    public static Envelope AnalyzeSamples(float[] samples, int sampleRate)
    {
        int n = FftSizeFor(sampleRate);
        int hop = Math.Max(1, (int)Math.Round(sampleRate * HopSeconds));
        int windows = Math.Max(1, (samples.Length + hop - 1) / hop);
        var source = new WindowSource((start, dst) =>
        {
            Array.Clear(dst);
            for (int i = 0; i < n; i++)
            {
                long p = start + i;
                if (p >= 0 && p < samples.Length)
                    dst[i] = samples[p];
            }
        });
        return new Envelope(AnalyzeWindows(source, windows, hop, sampleRate, n), hop / (double)sampleRate, samples.Length / (double)sampleRate);
    }

    private static float[][] AnalyzeWindows(WindowSource source, int windows, int hop, int rate, int n)
    {
        var fft = new FftPlan(n);
        var hann = new double[n];
        double windowSum = 0.0;
        for (int i = 0; i < n; i++)
        {
            hann[i] = 0.5 - (0.5 * Math.Cos(2.0 * Math.PI * i / n));
            windowSum += hann[i];
        }

        // bins of each band
        var first = new int[BandCount];
        var last = new int[BandCount]; // exclusive
        double binHz = rate / (double)n;
        double nyquist = rate / 2.0;
        for (int b = 0; b < BandCount; b++)
        {
            first[b] = Math.Max(1, (int)Math.Ceiling(Edges[b] / binHz));
            last[b] = Math.Min(n / 2, Math.Max(first[b] + 1, (int)Math.Ceiling(Math.Min(Edges[b + 1], nyquist) / binHz)));
        }

        var bands = new float[BandCount][];
        for (int b = 0; b < BandCount; b++)
            bands[b] = new float[windows];

        var buffer = new float[n];
        var re = new double[n];
        var im = new double[n];
        double scale = 2.0 / windowSum; // a full scale sine in one bin comes out as amplitude 1
        for (int w = 0; w < windows; w++)
        {
            long centre = (long)w * hop;
            source.Read(centre - (n / 2), buffer);
            for (int i = 0; i < n; i++)
            {
                re[i] = buffer[i] * hann[i];
                im[i] = 0.0;
            }
            fft.Transform(re, im);
            for (int b = 0; b < BandCount; b++)
            {
                double energy = 0.0;
                for (int k = first[b]; k < last[b]; k++)
                {
                    double a = Math.Sqrt((re[k] * re[k]) + (im[k] * im[k])) * scale;
                    energy += a * a;
                }
                bands[b][w] = (float)Math.Sqrt(energy);
            }
        }

        // each band against its own loud level
        for (int b = 0; b < BandCount; b++)
        {
            float[] a = bands[b];
            float[] sorted = (float[])a.Clone();
            Array.Sort(sorted);
            double reference = sorted[Math.Min(sorted.Length - 1, (int)(sorted.Length * 0.98))];
            double divisor = Math.Max(reference, NoiseFloor);
            for (int i = 0; i < a.Length; i++)
                a[i] = (float)Math.Clamp(a[i] / divisor, 0.0, 1.0);
        }
        return bands;
    }
}
