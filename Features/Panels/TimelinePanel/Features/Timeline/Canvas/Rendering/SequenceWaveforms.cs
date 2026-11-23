namespace SparkyEdit.TimelinePanel.Features;

using SparkyEdit.AssetPanel;
using SparkyEdit.PlaybackPipeline.AudioOutput;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;

/// <summary>
/// The waveform of a sequence clip: the peaks of the audio clips inside the sequence (at any depth), laid out on the sequence's own time and added together.
/// It is an approximation of the mix (peaks of overlapping clips add up and are clamped at full scale; volume effects and fades are not applied), made from the peak files the audio clips
/// already have, so it needs no decoding. Built on a worker thread from a snapshot taken on the UI thread, then handed to the timeline like any other peak file (see <see cref="WaveformStore"/>).
/// </summary>
public static class SequenceWaveforms
{
    /// <summary>What a path of a sequence's waveform starts with (the rest says which sequence and which state of it).</summary>
    public const string Prefix = "seq:";

    private const int MaxNesting = 8;
    private const double BucketSeconds = 0.005; // 200 buckets / s; coarser levels are made from it
    private const int MaxBuckets = 4_000_000;

    private sealed record Placement(string PeakPath, double Start, double End, double K0, double K1);

    private sealed record Snapshot(List<Placement> Placements, double Duration);

    private static readonly ConcurrentDictionary<string, Snapshot> Snapshots = new(StringComparer.Ordinal);

    public static bool IsSequencePath(string? path) => path != null && path.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>UI thread. True when the sequence has any audio inside (so placing it should bring an audio clip along).</summary>
    public static bool HasAudio(SequenceAsset sequence)
    {
        var placements = new List<Placement>();
        Gather(sequence.Timeline, 0.0, 1.0, 0.0, double.PositiveInfinity, 0, placements);
        return placements.Count > 0;
    }

    /// <summary>
    /// UI thread. The key of the sequence's waveform in its current state (it changes when audio inside is edited, so the timeline asks again for the new one), or null when the sequence has no audio.
    /// </summary>
    public static string? PathFor(SequenceAsset sequence)
    {
        var placements = new List<Placement>();
        Gather(sequence.Timeline, 0.0, 1.0, 0.0, double.PositiveInfinity, 0, placements);
        if (placements.Count == 0)
            return null;

        double duration = 0.0;
        var hash = new HashCode();
        foreach (Placement p in placements)
        {
            duration = Math.Max(duration, p.End);
            hash.Add(p.PeakPath, StringComparer.OrdinalIgnoreCase);
            hash.Add(p.Start);
            hash.Add(p.End);
            hash.Add(p.K0);
            hash.Add(p.K1);
        }

        string key = Prefix + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(sequence).ToString("x") + ":" + hash.ToHashCode().ToString("x");
        if (!Snapshots.ContainsKey(key))
        {
            if (Snapshots.Count > 256)
                Snapshots.Clear(); // a pyramid already made stays in the store; one that is still loading just asks again
            Snapshots.TryAdd(key, new Snapshot(placements, duration));
        }
        return key;
    }

    /// <summary>Same walk as the mixer's (AudioPlanBuilder.Gather): root time t of the sequence maps to the time u = c + d * t of the timeline being walked.</summary>
    private static void Gather(Timeline tl, double c, double d, double tA, double tB, int depth, List<Placement> output)
    {
        double fps = AudioPlanBuilder.Fps(tl);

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
                    if (string.IsNullOrEmpty(audio.PeaksPath))
                        continue;
                    if (!AudioPlanBuilder.Restrict(c, d, clip.Start / fps, clip.End / fps, tA, tB, out double a, out double b))
                        continue;

                    AudioPlanBuilder.ClipMap(clip, speed, fps, fps, out double cc, out double cd);
                    output.Add(new Placement(audio.PeaksPath, a, b, cc + (cd * c), cd * d));
                }
                else if (clip.Type == ClipType.Audio && clip.Asset is SequenceAsset inner && depth < MaxNesting && !ReferenceEquals(inner.Timeline, tl))
                {
                    if (!AudioPlanBuilder.Restrict(c, d, clip.Start / fps, clip.End / fps, tA, tB, out double a, out double b))
                        continue;

                    AudioPlanBuilder.ClipMap(clip, speed, fps, AudioPlanBuilder.Fps(inner.Timeline), out double cc, out double cd);
                    Gather(inner.Timeline, cc + (cd * c), cd * d, a, b, depth + 1, output);
                }
            }
        }
    }

    /// <summary>Worker thread. Builds the pyramid for a key made by <see cref="PathFor"/>; null when the key is unknown (it is asked for again) or nothing could be read.</summary>
    public static WaveformPyramid? Build(string key, Func<string, string> resolvePath)
    {
        if (!Snapshots.TryGetValue(key, out Snapshot? snapshot))
            return null;

        double bucket = Math.Max(BucketSeconds, snapshot.Duration / MaxBuckets);
        int count = (int)Math.Ceiling(snapshot.Duration / bucket) + 1;
        if (count <= 0)
            return null;

        var left = new int[count];
        var right = new int[count];
        var sources = new Dictionary<string, WaveformPyramid?>(StringComparer.OrdinalIgnoreCase);
        var scratch = new Vector2[4096];
        bool any = false;

        foreach (Placement p in snapshot.Placements)
        {
            if (!sources.TryGetValue(p.PeakPath, out WaveformPyramid? pyramid))
                sources[p.PeakPath] = pyramid = WaveformPyramid.Load(resolvePath(p.PeakPath));
            if (pyramid == null)
                continue;

            int first = Math.Max(0, (int)Math.Floor(p.Start / bucket));
            int last = Math.Min(count - 1, (int)Math.Ceiling(p.End / bucket) - 1);
            for (int j = first; j <= last; j += scratch.Length)
            {
                int n = Math.Min(scratch.Length, last - j + 1);
                // column k of this slice covers the sequence time [(j + k) * bucket, (j + k + 1) * bucket)
                pyramid.FillColumns(scratch.AsSpan(0, n), p.K0 + (p.K1 * (j * bucket)), p.K1 * bucket, 0);
                for (int k = 0; k < n; k++)
                {
                    left[j + k] += (int)(scratch[k].X * 32768f);
                    right[j + k] += (int)(scratch[k].Y * 32768f);
                }
                any = true;
            }
        }

        if (!any)
            return null;

        var stereo = new ushort[count * 2];
        for (int i = 0; i < count; i++)
        {
            stereo[i * 2] = (ushort)Math.Min(32768, left[i]);
            stereo[(i * 2) + 1] = (ushort)Math.Min(32768, right[i]);
        }

        if (Snapshots.Count > 0)
            Snapshots.TryRemove(key, out _);
        return WaveformPyramid.FromStereo(stereo, count, bucket);
    }
}
