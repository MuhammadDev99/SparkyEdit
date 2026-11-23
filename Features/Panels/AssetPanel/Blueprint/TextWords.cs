namespace SparkyEdit.AssetPanel;

using System;
using System.Collections.Generic;

/// <summary>
/// How a text reacts to the moment each of its words is SPOKEN (Word Sync). Names are part of the project file as indices: never reorder, only add.
/// </summary>
public enum WordSyncMode
{
    Off,

    /// <summary>The word being said takes the highlight colour, the others keep the text's own.</summary>
    Highlight,

    /// <summary>Karaoke: every word that has been said takes the highlight colour and keeps it.</summary>
    Karaoke,

    /// <summary>The word being said swells and settles (and takes the highlight colour).</summary>
    Pop,

    /// <summary>The word being said jumps up once (and takes the highlight colour).</summary>
    Bounce,

    /// <summary>Only the word being said is at full strength, the other words are dimmed.</summary>
    Focus,

    /// <summary>Words are not there until they are said, then they pop in (the highlight colour on the newest).</summary>
    Reveal,
}

/// <summary>When one word of a text is spoken: seconds counted from the START of the text clip.</summary>
public readonly record struct WordTime(double StartSec, double EndSec);

/// <summary>
/// What Word Sync says about a text at one moment: which word is being said (<see cref="Current"/>, -1 before the first word) and how far into it we are (<see cref="Age"/>, 0 at the word's first
/// instant, 1 once it is over). Render-only, never saved: it is made from the clip's Text effect and the words' times by <see cref="TextWords.StateAt"/>. Always built with <see cref="Create"/>, which keeps
/// the values in range and makes every "off" the same value, so equal looks are equal keys.
/// </summary>
public readonly record struct WordSyncState(WordSyncMode Mode, int Current, double Age, uint Color, double Strength)
{
    public bool IsOn => Mode != WordSyncMode.Off;

    public static WordSyncState Create(WordSyncMode mode, int current, double age, uint color, double strength)
    {
        if (!Enum.IsDefined(mode) || mode == WordSyncMode.Off)
            return default;

        return new WordSyncState(
            mode,
            Math.Max(-1, current),
            Math.Round(Math.Clamp(double.IsFinite(age) ? age : 1.0, 0.0, 1.0) * 50.0) / 50.0, // 50 steps per word: smooth enough, and a handful of pictures per word instead of one per frame
            color,
            Math.Round(Math.Clamp(double.IsFinite(strength) ? strength : 100.0, 0.0, 200.0)));
    }

    /// <summary>True when the highlight colour is used (it is fully transparent when the user does not want one).</summary>
    public bool Tints => (Color >> 24) != 0 && Mode != WordSyncMode.Focus;
}

/// <summary>Words of a text and when they are said: the part of the Word Sync feature that does not depend on drawing.</summary>
public static class TextWords
{
    /// <summary>A word that is shorter than this (seconds) still gets this long to play its motion, so a quick word is not just a flash.</summary>
    public const double MinPlaySeconds = 0.22;

    /// <summary>The words of a text as character ranges [Start, End) of <see cref="TextSpans.NormalizeText"/> (line breaks count as one character): runs of non-white-space.</summary>
    public static List<(int Start, int End)> WordRanges(string? text)
    {
        string t = TextSpans.NormalizeText(text);
        var words = new List<(int, int)>();
        int i = 0;
        while (i < t.Length)
        {
            while (i < t.Length && char.IsWhiteSpace(t[i]))
                i++;
            if (i >= t.Length)
                break;
            int start = i;
            while (i < t.Length && !char.IsWhiteSpace(t[i]))
                i++;
            words.Add((start, i));
        }
        return words;
    }

    /// <summary>
    /// The time of every word of <paramref name="asset"/>'s text. The times the transcript gave are used when there is exactly one per word of the text; otherwise (a text typed by hand,
    /// or a caption whose words were edited) the clip's length is shared among the words in proportion to their letters, so Word Sync still works on any text.
    /// </summary>
    public static IReadOnlyList<WordTime> TimesFor(TextAsset asset, int wordCount, double clipSeconds)
    {
        if (wordCount <= 0)
            return Array.Empty<WordTime>();

        if (asset.WordTimes.Count == wordCount)
            return asset.WordTimes;

        List<(int Start, int End)> ranges = WordRanges(asset.Text);
        double total = 0;
        foreach ((int s, int e) in ranges)
            total += e - s;

        var times = new WordTime[wordCount];
        double at = 0;
        double span = Math.Max(0.1, clipSeconds);
        for (int i = 0; i < wordCount; i++)
        {
            double share = total > 0 && i < ranges.Count ? (ranges[i].End - ranges[i].Start) / total : 1.0 / wordCount;
            times[i] = new WordTime(at, at + (share * span));
            at += share * span;
        }
        return times;
    }

    /// <summary>
    /// The Word Sync of <paramref name="asset"/> at <paramref name="seconds"/> after the start of its clip. The current word is the LAST one that has begun (it stays current until the next one
    /// starts, so a pause between two words does not make the highlight blink off); its age is how far it is through its own time.
    /// </summary>
    public static WordSyncState StateAt(TextAsset asset, double seconds, double clipSeconds, WordSyncMode mode, uint color, double strength)
    {
        if (mode == WordSyncMode.Off)
            return default;

        int count = WordRanges(asset.Text).Count;
        if (count == 0)
            return default;

        IReadOnlyList<WordTime> times = TimesFor(asset, count, clipSeconds);
        int current = -1;
        for (int i = 0; i < times.Count; i++)
        {
            if (times[i].StartSec <= seconds + 1e-6)
                current = i;
            else
                break;
        }

        double age = 1.0;
        if (current >= 0)
        {
            WordTime w = times[current];
            double length = Math.Max(MinPlaySeconds, w.EndSec - w.StartSec);
            age = (seconds - w.StartSec) / length;
        }
        return WordSyncState.Create(mode, current, age, color, strength);
    }

    /// <summary>
    /// The text's spans with the highlight colour on the words Word Sync tints (the current word, or every word said so far for Karaoke) on top of the looks the text already has.
    /// Returns <paramref name="spans"/> itself when no word is tinted.
    /// </summary>
    public static IReadOnlyList<TextSpan> Tinted(IReadOnlyList<TextSpan> spans, string? text, WordSyncState state)
    {
        if (!state.IsOn || !state.Tints || state.Current < 0)
            return spans;

        List<(int Start, int End)> ranges = WordRanges(text);
        int length = TextSpans.NormalizeText(text).Length;
        int first = state.Mode == WordSyncMode.Karaoke ? 0 : state.Current;
        int last = Math.Min(state.Current, ranges.Count - 1);

        IReadOnlyList<TextSpan> result = spans;
        for (int i = first; i <= last; i++)
        {
            uint color = state.Color;
            result = TextSpans.Apply(result, length, ranges[i].Start, ranges[i].End, style => style with { Color = color });
        }
        return result;
    }
}
