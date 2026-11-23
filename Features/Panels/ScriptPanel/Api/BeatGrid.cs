namespace SparkyEdit.ScriptPanel.Api;

using System;
using System.Collections.Generic;

/// <summary>One stretch between two chosen beats: what a cut-on-the-beat montage places a clip into. Times are timeline seconds.</summary>
public readonly record struct BeatSpan(int Index, double Start, double End)
{
    public double Duration => End - Start;
}

/// <summary>
/// The beats of a stretch of the timeline, as a script sees them (<c>Sparky.Audio.Beats()</c>). Plain data: times in seconds on the timeline.
/// Empty (<see cref="Count"/> == 0) when no steady pulse was found: check <see cref="Reliable"/> before cutting to it.
/// <code>
/// var beats = Sparky.Audio.Beats();
/// foreach (BeatSpan s in beats.Spans(every: 2, endTime: 30)) { /* clip number s.Index goes from s.Start to s.End */ }
/// </code>
/// </summary>
public sealed class BeatGrid
{
    private readonly double[] _times;
    private readonly double[] _downbeats;
    private readonly double _fps;

    public BeatGrid(double bpm, double confidence, double[] times, double[] downbeats, double[] onsets, double[] sections, double[] alternatives, double fps, string? note)
    {
        Bpm = bpm;
        Confidence = confidence;
        _times = times;
        _downbeats = downbeats;
        Onsets = onsets;
        Sections = sections;
        Alternatives = alternatives;
        _fps = fps;
        Note = note;
    }

    /// <summary>Tempo in beats per minute, 0 when none was found.</summary>
    public double Bpm { get; }

    /// <summary>0 to 1. Under about 0.4 the beats are a guess.</summary>
    public double Confidence { get; }

    /// <summary>True when there is a steady pulse with enough beats to cut to (confidence 0.4 or more and at least 4 beats).</summary>
    public bool Reliable => Confidence >= 0.4 && _times.Length >= 4;

    /// <summary>Other plausible readings of the tempo (half and double). Pass <c>minBpm</c> / <c>maxBpm</c> to <c>Sparky.Audio.Beats</c> to pick one.</summary>
    public double[] Alternatives { get; }

    /// <summary>Why the result is empty or doubtful, or null.</summary>
    public string? Note { get; }

    /// <summary>Seconds between two beats, 0 when there is no tempo.</summary>
    public double Period => Bpm > 0 ? 60.0 / Bpm : 0.0;

    public int Count => _times.Length;

    /// <summary>Every beat, in seconds.</summary>
    public double[] Times => (double[])_times.Clone();

    /// <summary>The first beat of each bar (4 beats per bar unless asked otherwise). A guess from where the strongest hits fall.</summary>
    public double[] Downbeats => (double[])_downbeats.Clone();

    /// <summary>Every beat as a frame number at the project's frame rate.</summary>
    public int[] Frames
    {
        get
        {
            var f = new int[_times.Length];
            for (int i = 0; i < f.Length; i++)
                f[i] = (int)Math.Round(_times[i] * _fps);
            return f;
        }
    }

    /// <summary>Strong hits that are not necessarily on the beat (snares, accents, vocal starts), in seconds.</summary>
    public double[] Onsets { get; }

    /// <summary>Big changes in loudness or density (a drop, a breakdown, a new verse), in seconds.</summary>
    public double[] Sections { get; }

    /// <summary>Beat number <paramref name="index"/> in seconds (0 = first). Throws when there is no such beat.</summary>
    public double this[int index] => index >= 0 && index < _times.Length ? _times[index] : throw new ArgumentOutOfRangeException(nameof(index), $"There are {_times.Length} beat(s).");

    /// <summary>Every <paramref name="n"/>th beat, starting at beat number <paramref name="offset"/>: <c>Every(2)</c> is the 1st, 3rd, 5th... beat; <c>Every(2, 1)</c> the 2nd, 4th...</summary>
    public IReadOnlyList<double> Every(int n, int offset = 0)
    {
        if (n < 1)
            throw new ArgumentOutOfRangeException(nameof(n), "n has to be 1 or more.");
        if (offset < 0)
            throw new ArgumentOutOfRangeException(nameof(offset), "offset has to be 0 or more.");
        var list = new List<double>();
        for (int i = offset; i < _times.Length; i += n)
            list.Add(_times[i]);
        return list;
    }

    /// <summary>
    /// The stretches between every <paramref name="every"/>th beat. The last chosen beat only gets a span when <paramref name="endTime"/> is after it
    /// (the span then runs to <paramref name="endTime"/>), so a montage ends where you say, not on a guess.
    /// </summary>
    public IReadOnlyList<BeatSpan> Spans(int every = 1, int offset = 0, double? endTime = null)
    {
        IReadOnlyList<double> chosen = Every(every, offset);
        var spans = new List<BeatSpan>();
        for (int i = 0; i < chosen.Count; i++)
        {
            double start = chosen[i];
            if (endTime != null && start >= endTime.Value)
                break;
            double end = i + 1 < chosen.Count ? chosen[i + 1] : endTime ?? double.NaN;
            if (double.IsNaN(end))
                break;
            if (endTime != null)
                end = Math.Min(end, endTime.Value);
            if (end > start)
                spans.Add(new BeatSpan(spans.Count, start, end));
        }
        return spans;
    }

    /// <summary>The beat closest to <paramref name="time"/>, or NaN when there are no beats.</summary>
    public double Nearest(double time)
    {
        if (_times.Length == 0)
            return double.NaN;
        int i = FirstAfter(time);   // _times[i] > time
        if (i == 0)
            return _times[0];
        if (i == _times.Length)
            return _times[^1];
        return time - _times[i - 1] <= _times[i] - time ? _times[i - 1] : _times[i];
    }

    /// <summary><paramref name="time"/> moved to the nearest beat when that is within <paramref name="maxDistance"/> seconds, otherwise unchanged.</summary>
    public double Snap(double time, double maxDistance = double.PositiveInfinity)
    {
        double n = Nearest(time);
        return !double.IsNaN(n) && Math.Abs(n - time) <= maxDistance ? n : time;
    }

    /// <summary>The first beat after <paramref name="time"/> (strictly), or NaN.</summary>
    public double Next(double time)
    {
        int i = FirstAfter(time);
        return i < _times.Length ? _times[i] : double.NaN;
    }

    /// <summary>The last beat before <paramref name="time"/> (strictly), or NaN.</summary>
    public double Previous(double time)
    {
        int i = FirstAtOrAfter(time);
        return i > 0 ? _times[i - 1] : double.NaN;
    }

    /// <summary>The beats from <paramref name="from"/> up to but not including <paramref name="to"/>.</summary>
    public IReadOnlyList<double> Between(double from, double to)
    {
        var list = new List<double>();
        for (int i = FirstAtOrAfter(from); i < _times.Length && _times[i] < to; i++)
            list.Add(_times[i]);
        return list;
    }

    private int FirstAfter(double t)
    {
        int lo = 0, hi = _times.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (_times[mid] > t)
                hi = mid;
            else
                lo = mid + 1;
        }
        return lo;
    }

    private int FirstAtOrAfter(double t)
    {
        int lo = 0, hi = _times.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (_times[mid] >= t)
                hi = mid;
            else
                lo = mid + 1;
        }
        return lo;
    }

    public override string ToString() =>
        Bpm > 0 ? $"BeatGrid {Bpm:0.#} BPM, {_times.Length} beats, confidence {Confidence:0.##}" : "BeatGrid (no beats found)";
}
