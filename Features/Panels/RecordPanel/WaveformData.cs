namespace SparkyEdit.RecordPanel;

using System;
using System.Collections.Generic;

/// <summary>
/// The overview of a recording for drawing: per channel, the lowest and highest sample of every bucket of <see cref="FramesPerBucket"/> frames. It grows while recording (the capture thread appends,
/// the UI thread reads, both under one lock) and is a few MB per channel and hour, so a long take stays cheap to draw at any zoom.
/// </summary>
public sealed class WaveformData
{
    /// <summary>5 ms at 48 kHz.</summary>
    public const int FramesPerBucket = 240;

    private readonly object _gate = new();
    private readonly float[][] _min;
    private readonly float[][] _max;
    private readonly float[] _accMin;
    private readonly float[] _accMax;
    private int _accFrames;
    private int _count;
    private long _totalFrames;

    public WaveformData(int channels, int sampleRate)
    {
        Channels = channels;
        SampleRate = sampleRate;
        _min = new float[channels][];
        _max = new float[channels][];
        for (int c = 0; c < channels; c++)
        {
            _min[c] = new float[4096];
            _max[c] = new float[4096];
        }
        _accMin = new float[channels];
        _accMax = new float[channels];
        ResetAccumulator();
    }

    public int Channels { get; }

    public int SampleRate { get; }

    public long TotalFrames
    {
        get
        {
            lock (_gate)
                return _totalFrames;
        }
    }

    public double Seconds => TotalFrames / (double)SampleRate;

    /// <summary>Complete buckets so far.</summary>
    public int BucketCount
    {
        get
        {
            lock (_gate)
                return _count;
        }
    }

    public double BucketsPerSecond => SampleRate / (double)FramesPerBucket;

    private void ResetAccumulator()
    {
        for (int c = 0; c < Channels; c++)
        {
            _accMin[c] = float.MaxValue;
            _accMax[c] = float.MinValue;
        }
        _accFrames = 0;
    }

    /// <summary>Capture thread: adds <paramref name="frames"/> interleaved frames.</summary>
    public void Append(float[] interleaved, int frames)
    {
        int channels = Channels;
        lock (_gate)
        {
            for (int f = 0; f < frames; f++)
            {
                int o = f * channels;
                for (int c = 0; c < channels; c++)
                {
                    float v = interleaved[o + c];
                    if (v < _accMin[c])
                        _accMin[c] = v;
                    if (v > _accMax[c])
                        _accMax[c] = v;
                }

                if (++_accFrames < FramesPerBucket)
                    continue;

                if (_count == _min[0].Length)
                {
                    for (int c = 0; c < channels; c++)
                    {
                        Array.Resize(ref _min[c], _count * 2);
                        Array.Resize(ref _max[c], _count * 2);
                    }
                }
                for (int c = 0; c < channels; c++)
                {
                    _min[c][_count] = _accMin[c];
                    _max[c][_count] = _accMax[c];
                }
                _count++;
                ResetAccumulator();
            }
            _totalFrames += frames;
        }
    }

    /// <summary>
    /// Fills <paramref name="mins"/> / <paramref name="maxs"/> with one lowest / highest value per screen column, for the buckets from <paramref name="startBucket"/> on,
    /// <paramref name="bucketsPerColumn"/> of them per column. A column with no data gets min 1 / max -1 (nothing to draw).
    /// </summary>
    public void GetColumns(int channel, double startBucket, double bucketsPerColumn, int columns, float[] mins, float[] maxs)
    {
        lock (_gate)
        {
            float[] lo = _min[channel];
            float[] hi = _max[channel];
            for (int x = 0; x < columns; x++)
            {
                double b0d = startBucket + (x * bucketsPerColumn);
                int b0 = (int)Math.Floor(b0d);
                int b1 = (int)Math.Ceiling(b0d + bucketsPerColumn);
                if (b1 <= b0)
                    b1 = b0 + 1;
                if (b0 < 0)
                    b0 = 0;
                if (b1 > _count)
                    b1 = _count;
                if (b0 >= b1)
                {
                    mins[x] = 1f;
                    maxs[x] = -1f;
                    continue;
                }

                float mn = float.MaxValue;
                float mx = float.MinValue;
                for (int b = b0; b < b1; b++)
                {
                    if (lo[b] < mn)
                        mn = lo[b];
                    if (hi[b] > mx)
                        mx = hi[b];
                }
                mins[x] = mn;
                maxs[x] = mx;
            }
        }
    }

    /// <summary>The highest absolute sample of a channel between two frames (to within one bucket).</summary>
    public float PeakOver(int channel, long startFrame, long endFrame)
    {
        lock (_gate)
        {
            int b0 = (int)Math.Clamp(startFrame / FramesPerBucket, 0L, (long)_count);
            int b1 = (int)Math.Clamp((endFrame / FramesPerBucket) + 1, 0L, (long)_count);
            float peak = 0f;
            for (int b = b0; b < b1; b++)
                peak = Math.Max(peak, Math.Max(Math.Abs(_min[channel][b]), Math.Abs(_max[channel][b])));
            return peak;
        }
    }

    public float ChannelPeak(int channel) => PeakOver(channel, 0, TotalFrames);

    /// <summary>The first and last frame where any of the channels is louder than <paramref name="threshold"/> (0..1). False when none is.</summary>
    public bool FindSound(IReadOnlyList<int> channels, float threshold, out long first, out long last)
    {
        first = -1;
        last = -1;
        lock (_gate)
        {
            for (int b = 0; b < _count; b++)
            {
                bool loud = false;
                foreach (int c in channels)
                {
                    if (Math.Max(Math.Abs(_min[c][b]), Math.Abs(_max[c][b])) > threshold)
                    {
                        loud = true;
                        break;
                    }
                }
                if (!loud)
                    continue;
                if (first < 0)
                    first = (long)b * FramesPerBucket;
                last = ((long)(b + 1)) * FramesPerBucket;
            }
        }
        return first >= 0;
    }
}
