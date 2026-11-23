namespace SparkyEdit.AssetPanel;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

/// <summary>
/// The look of one part of a text. Every member that is null means "as the text itself" (the base look of the asset / Text effect).
/// Only what was changed is stored, so a part that only has a Color still follows the base size.
/// </summary>
public sealed record TextSpanStyle
{
    public double? Size { get; init; }
    public bool? Bold { get; init; }
    public bool? Italic { get; init; }
    public string? FontFamily { get; init; }
    public uint? Color { get; init; }
    public double? OutlineWidth { get; init; }
    public uint? OutlineColor { get; init; }

    public bool IsEmpty => Size == null && Bold == null && Italic == null && FontFamily == null && Color == null && OutlineWidth == null && OutlineColor == null;

    /// <summary>True when something that changes the SHAPE or SIZE of the letters is overridden (the picture layout depends on it); colours alone do not.</summary>
    public bool ChangesLayout => Size != null || Bold != null || Italic != null || FontFamily != null || OutlineWidth != null;

    /// <summary>The members set here win over those of <paramref name="below"/>.</summary>
    public TextSpanStyle OnTopOf(TextSpanStyle below) => new()
    {
        Size = Size ?? below.Size,
        Bold = Bold ?? below.Bold,
        Italic = Italic ?? below.Italic,
        FontFamily = FontFamily ?? below.FontFamily,
        Color = Color ?? below.Color,
        OutlineWidth = OutlineWidth ?? below.OutlineWidth,
        OutlineColor = OutlineColor ?? below.OutlineColor,
    };
}

/// <summary>Characters [Start, End) of the text (line breaks counted as one character) with their own look.</summary>
public sealed record TextSpan(int Start, int End, TextSpanStyle Style);

/// <summary>Operations on lists of <see cref="TextSpan"/>. A list is always sorted, without overlaps, without empty parts and without neighbours of the same look; the lists are never edited, new ones are made.</summary>
public static class TextSpans
{
    public static readonly IReadOnlyList<TextSpan> None = Array.Empty<TextSpan>();

    /// <summary>The text as the spans see it: every kind of line break is a single \n.</summary>
    public static string NormalizeText(string? text) => (text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');

    /// <summary>Cuts to the text length, sorts, resolves overlaps (the earlier part wins), drops empty ones and joins equal neighbours.</summary>
    public static IReadOnlyList<TextSpan> Normalize(IEnumerable<TextSpan>? spans, int length)
    {
        if (spans == null)
            return None;

        List<TextSpan> sorted = spans
            .Where(s => s != null && s.Style != null && !s.Style.IsEmpty)
            .Select(s => new TextSpan(Math.Clamp(s.Start, 0, length), Math.Clamp(s.End, 0, length), s.Style))
            .Where(s => s.End > s.Start)
            .OrderBy(s => s.Start)
            .ToList();

        List<TextSpan> result = new(sorted.Count);
        int floor = 0;
        foreach (TextSpan s in sorted)
        {
            int start = Math.Max(s.Start, floor);
            if (s.End <= start)
                continue;
            TextSpan cut = new(start, s.End, s.Style);
            if (result.Count > 0 && result[^1].End == cut.Start && result[^1].Style == cut.Style)
                result[^1] = new TextSpan(result[^1].Start, cut.End, cut.Style);
            else
                result.Add(cut);
            floor = cut.End;
        }
        return result.Count == 0 ? None : result;
    }

    /// <summary>
    /// The spans after the characters [start, end) were replaced by <paramref name="insertLength"/> new ones. What is typed takes the look of the letter in front of it
    /// (a span that ends where you type grows); parts after the edit move along; parts that are deleted completely disappear.
    /// </summary>
    public static IReadOnlyList<TextSpan> Replace(IReadOnlyList<TextSpan> spans, int length, int start, int end, int insertLength)
    {
        if (spans.Count == 0)
            return spans;

        int del = end - start;
        List<TextSpan> result = new(spans.Count);
        foreach (TextSpan s in spans)
        {
            int ns = s.Start < start ? s.Start : (s.Start >= end ? s.Start - del + insertLength : start + insertLength);

            int ne;
            if (s.End >= end)
                ne = s.End - del + insertLength;
            else if (s.End > start)
                ne = start + (s.Start < start ? insertLength : 0); // ends inside the deleted stretch
            else
                ne = s.End; // ends before the edit

            if (s.End == start && s.Start < start)
                ne = start + insertLength; // typing at the end of a part grows it

            if (ne > ns)
                result.Add(new TextSpan(ns, ne, s.Style));
        }
        return Normalize(result, length - del + insertLength);
    }

    /// <summary>The spans for <paramref name="newText"/> when the text was <paramref name="oldText"/> (the edit is found by comparing the two: the common start and end stay).</summary>
    public static IReadOnlyList<TextSpan> Adapt(IReadOnlyList<TextSpan> spans, string oldText, string newText)
    {
        string a = NormalizeText(oldText), b = NormalizeText(newText);
        if (spans.Count == 0 || a == b)
            return spans;

        int prefix = 0, max = Math.Min(a.Length, b.Length);
        while (prefix < max && a[prefix] == b[prefix])
            prefix++;
        int suffix = 0;
        while (suffix < max - prefix && a[a.Length - 1 - suffix] == b[b.Length - 1 - suffix])
            suffix++;

        return Replace(spans, a.Length, prefix, a.Length - suffix, b.Length - prefix - suffix);
    }

    /// <summary>The look of the part that holds character <paramref name="index"/> (empty = the base look).</summary>
    public static TextSpanStyle StyleAt(IReadOnlyList<TextSpan> spans, int index)
    {
        foreach (TextSpan s in spans)
        {
            if (index >= s.Start && index < s.End)
                return s.Style;
        }
        return new TextSpanStyle();
    }

    /// <summary>
    /// Changes the look of characters [start, end): <paramref name="change"/> gets the current look of each stretch with a different look and returns the new one
    /// (return an empty look to give the stretch back to the base). Parts that cross the edges are cut.
    /// </summary>
    public static IReadOnlyList<TextSpan> Apply(IReadOnlyList<TextSpan> spans, int length, int start, int end, Func<TextSpanStyle, TextSpanStyle> change)
    {
        start = Math.Clamp(start, 0, length);
        end = Math.Clamp(end, start, length);
        if (end == start)
            return spans;

        // cut points: every edge of an existing part plus the two edges of the change
        SortedSet<int> cuts = new() { 0, length, start, end };
        foreach (TextSpan s in spans)
        {
            cuts.Add(s.Start);
            cuts.Add(s.End);
        }

        int[] points = cuts.ToArray();
        List<TextSpan> result = new();
        for (int i = 0; i + 1 < points.Length; i++)
        {
            int a = points[i], b = points[i + 1];
            if (b <= a)
                continue;
            TextSpanStyle style = StyleAt(spans, a);
            if (a >= start && b <= end)
                style = change(style) ?? new TextSpanStyle();
            if (!style.IsEmpty)
                result.Add(new TextSpan(a, b, style));
        }
        return Normalize(result, length);
    }

    /// <summary>A text that changes when any look changes (used in the render key of a picture and to tell lists apart).</summary>
    public static string Key(IReadOnlyList<TextSpan> spans)
    {
        if (spans.Count == 0)
            return string.Empty;
        CultureInfo inv = CultureInfo.InvariantCulture;
        StringBuilder sb = new();
        foreach (TextSpan s in spans)
        {
            TextSpanStyle t = s.Style;
            sb.Append(s.Start).Append(',').Append(s.End).Append(':')
              .Append(t.Size?.ToString("R", inv)).Append('|').Append(t.Bold).Append('|').Append(t.Italic).Append('|').Append(t.FontFamily).Append('|')
              .Append(t.Color).Append('|').Append(t.OutlineWidth?.ToString("R", inv)).Append('|').Append(t.OutlineColor).Append(';');
        }
        return sb.ToString();
    }

    /// <summary>Like <see cref="Key"/> but only with what changes the size of the picture and the places of the letters (colours are left out).</summary>
    public static string LayoutKey(IReadOnlyList<TextSpan> spans)
    {
        if (spans.Count == 0)
            return string.Empty;
        CultureInfo inv = CultureInfo.InvariantCulture;
        StringBuilder sb = new();
        foreach (TextSpan s in spans)
        {
            TextSpanStyle t = s.Style;
            if (!t.ChangesLayout)
                continue;
            sb.Append(s.Start).Append(',').Append(s.End).Append(':')
              .Append(t.Size?.ToString("R", inv)).Append('|').Append(t.Bold).Append('|').Append(t.Italic).Append('|').Append(t.FontFamily).Append('|')
              .Append(t.OutlineWidth?.ToString("R", inv)).Append(';');
        }
        return sb.ToString();
    }
}
