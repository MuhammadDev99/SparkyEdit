namespace SparkyEdit.PlaybackPipeline.AudioOutput;

using SparkyEdit.AssetPanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.IO;

/// <summary>One stretch of source audio on the (root) timeline, in output samples at 48 kHz. Immutable once built.</summary>
internal sealed class AudioSegment
{
    public long N0;                 // first output sample (timeline)
    public long N1;                 // end (exclusive)
    public required WavSource Source;
    public double Pos0;             // source sample position at N0
    public double Step;             // source samples per output sample (negative = reversed, 1 = normal speed)
    public bool FadeIn = true;      // short fade at a cut; off where the previous segment continues seamlessly
    public bool FadeOut = true;
}

/// <summary>
/// Everything the audio thread needs, flattened out of the timeline on the UI thread: the audio thread never touches the
/// editor's lists. Nested sequences are flattened too (their time mapping is composed into each segment).
/// </summary>
internal sealed class AudioPlan
{
    public static readonly AudioPlan Empty = new([]);

    public AudioSegment[] Segments { get; }

    public AudioPlan(AudioSegment[] segments) => Segments = segments;
}

/// <summary>Keeps the memory-mapped WAVs open while playing. Cleared on stop so the cache generator can rewrite the files. UI thread only.</summary>
internal static class WavCache
{
    private static readonly Dictionary<string, WavSource?> Open = new(StringComparer.OrdinalIgnoreCase);

    public static WavSource? Get(string path)
    {
        if (Open.TryGetValue(path, out WavSource? source))
            return source;
        source = WavSource.Open(path);
        Open[path] = source;
        return source;
    }

    /// <summary>Only call when the audio thread no longer holds any plan that uses these sources (AudioEngine.Stop does that).</summary>
    public static void Clear()
    {
        foreach (WavSource? source in Open.Values)
            source?.Dispose();
        Open.Clear();
    }
}

/// <summary>Turns a timeline into an <see cref="AudioPlan"/>. Must run on the UI thread (it reads the editor's lists).</summary>
internal static class AudioPlanBuilder
{
    private const int MaxNesting = 8;

    public static AudioPlan Build(Timeline root)
    {
        List<AudioSegment> list = [];
        Gather(root, 0.0, 1.0, 0.0, double.PositiveInfinity, 0, list);
        list.Sort((a, b) => a.N0.CompareTo(b.N0));
        MarkSeamlessJoins(list);
        return new AudioPlan([.. list]);
    }

    /// <summary>
    /// Gathers the audio clips of <paramref name="tl"/>. Root time t maps to this timeline's time u = c + d * t, for t in [tA, tB).
    /// </summary>
    private static void Gather(Timeline tl, double c, double d, double tA, double tB, int depth, List<AudioSegment> output)
    {
        double fps = Fps(tl);

        foreach (Track track in tl.Tracks)
        {
            if (!track.IsEnabled)
                continue;

            foreach (Clip clip in track.Clips)
            {
                if (!clip.IsEnabled || clip.Duration <= 0)
                    continue;

                double speed = clip.Speed > 0.0 ? clip.Speed : 1.0;

                if (clip.Type == ClipType.Audio && clip.Asset is AudioAsset audio)
                {
                    if (!Restrict(c, d, clip.Start / fps, clip.End / fps, tA, tB, out double a, out double b))
                        continue;
                    string? wav = WavPathOf(audio);
                    if (wav == null)
                        continue;
                    WavSource? source = WavCache.Get(wav);
                    if (source == null)
                        continue;

                    ClipMap(clip, speed, fps, fps, out double cc, out double cd);

                    // source seconds = cc + cd * u, u = c + d * t  ->  k0 + k1 * t
                    double k0 = cc + cd * c;
                    double k1 = cd * d;

                    long n0 = Math.Max(0, (long)Math.Ceiling(a * AudioEngine.SampleRate));
                    long n1 = (long)Math.Ceiling(b * AudioEngine.SampleRate);
                    if (n1 <= n0)
                        continue;

                    double pos0 = (k0 + k1 * (n0 / (double)AudioEngine.SampleRate)) * source.SampleRate;
                    if (k1 < 0.0)
                        pos0 -= 1.0; // reversed: start on the last sample inside the range, not the first one outside

                    output.Add(new AudioSegment
                    {
                        N0 = n0,
                        N1 = n1,
                        Source = source,
                        Pos0 = pos0,
                        Step = k1 * source.SampleRate / AudioEngine.SampleRate,
                    });
                }
                else if (clip.Type == ClipType.Sequence && clip.Asset is SequenceAsset sequence
                         && depth < MaxNesting && !ReferenceEquals(sequence.Timeline, tl))
                {
                    if (!Restrict(c, d, clip.Start / fps, clip.End / fps, tA, tB, out double a, out double b))
                        continue;

                    // A sequence clip's source is a range of frames of the nested timeline (same rule as ClipResolver)
                    ClipMap(clip, speed, fps, Fps(sequence.Timeline), out double cc, out double cd);
                    Gather(sequence.Timeline, cc + cd * c, cd * d, a, b, depth + 1, output);
                }
            }
        }
    }

    /// <summary>
    /// Time inside the clip's source as a function of the time in the clip's own timeline: src = cc + cd * u (seconds).
    /// Speed and SourceIn are stored in frames (see ClipResolver.SourceFrameAt), hence the fps conversions.
    /// </summary>
    private static void ClipMap(Clip clip, double speed, double outerFps, double innerFps, out double cc, out double cd)
    {
        if (!clip.IsReversed)
        {
            cc = (clip.SourceIn - clip.Start * speed) / innerFps;
            cd = speed * outerFps / innerFps;
        }
        else
        {
            cc = (clip.SourceIn + (clip.Start + clip.Duration) * speed) / innerFps;
            cd = -speed * outerFps / innerFps;
        }
    }

    /// <summary>The root times t in [tA, tB) where u = c + d * t falls in [s0, s1).</summary>
    private static bool Restrict(double c, double d, double s0, double s1, double tA, double tB, out double a, out double b)
    {
        a = b = 0.0;
        if (Math.Abs(d) < 1e-12)
            return false;
        double x0 = (s0 - c) / d;
        double x1 = (s1 - c) / d;
        if (x0 > x1)
            (x0, x1) = (x1, x0);
        a = Math.Max(tA, x0);
        b = Math.Min(tB, x1);
        return b > a;
    }

    /// <summary>Two segments of the same file that continue each other (e.g. after a razor cut) must not get a fade dip at the join.</summary>
    private static void MarkSeamlessJoins(List<AudioSegment> sorted)
    {
        Dictionary<WavSource, AudioSegment> lastOfSource = [];
        foreach (AudioSegment s in sorted)
        {
            if (lastOfSource.TryGetValue(s.Source, out AudioSegment? prev)
                && prev.N1 == s.N0
                && Math.Abs(prev.Step - s.Step) < 1e-9
                && Math.Abs(prev.Pos0 + prev.Step * (prev.N1 - prev.N0) - s.Pos0) < 0.5)
            {
                prev.FadeOut = false;
                s.FadeIn = false;
            }
            lastOfSource[s.Source] = s;
        }
    }

    private static double Fps(Timeline tl)
    {
        double fps = tl.FrameRate.ToFps();
        return fps > 0.0 && !double.IsNaN(fps) && !double.IsInfinity(fps) ? fps : 30.0;
    }

    /// <summary>
    /// The conformed WAV of an audio asset. The cache generator writes Audio/{hash}_{n}.wav next to Peaks/{hash}_{n}.peak, and
    /// the asset loaders do not all keep the WAV path, so it is also derived from the peak file path.
    /// </summary>
    public static string? WavPathOf(AudioAsset asset)
    {
        string? proxy = asset.ProxyMetadata?.FilePath;
        if (!string.IsNullOrEmpty(proxy) && File.Exists(proxy))
            return proxy;

        string? peaks = asset.PeaksPath;
        if (!string.IsNullOrEmpty(peaks))
        {
            string? peakDir = Path.GetDirectoryName(peaks);
            string? cacheRoot = peakDir == null ? null : Path.GetDirectoryName(peakDir);
            if (cacheRoot != null)
            {
                string derived = Path.Combine(cacheRoot, "Audio", Path.GetFileNameWithoutExtension(peaks) + ".wav");
                if (File.Exists(derived))
                    return derived;
            }
        }

        string? own = asset.Metadata?.FilePath;
        if (!string.IsNullOrEmpty(own) && own.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) && File.Exists(own))
            return own;

        return null;
    }
}
