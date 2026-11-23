namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using HarfBuzzSharp;
using SkiaSharp;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;

/// <summary>One positioned glyph of a shaped line: <see cref="X"/> / <see cref="Y"/> are the pen position of the glyph (pixels, Y down) relative to the line's left edge and baseline.</summary>
internal readonly record struct ShapedGlyph(int TypefaceId, ushort GlyphId, float X, float Y, int Source = 0);

/// <summary>A stretch [Start, End) of a line that is shaped with one font at one size (the looks of the parts of a text that change the letters' shapes or sizes).</summary>
internal readonly record struct ShapeRun(int Start, int End, string Family, bool Bold, bool Italic, float Px, SKTypeface Typeface);

/// <summary>
/// One line of text, shaped: glyphs in VISUAL (left-to-right on screen) order (each knows the character of the line it comes from, <see cref="ShapedGlyph.Source"/>) plus, for the caret, the selection and hit-testing, the clusters
/// (the stretch of the text that a group of glyphs stands for, e.g. a ligature, and where it sits on screen).
/// </summary>
internal sealed class ShapedLine
{
    internal readonly record struct Cluster(int Start, int End, float X0, float X1, bool Rtl);

    private readonly string _text;
    private readonly Cluster[] _clusters;

    public ShapedLine(string text, float width, bool rtl, ShapedGlyph[] glyphs, Cluster[] clusters)
    {
        _text = text;
        Width = width;
        Rtl = rtl;
        Glyphs = glyphs;
        _clusters = clusters;
    }

    public float Width { get; }

    /// <summary>The line's own direction (first strong letter).</summary>
    public bool Rtl { get; }

    public ShapedGlyph[] Glyphs { get; }

    private static float PosIn(Cluster c, int index)
    {
        int len = Math.Max(1, c.End - c.Start);
        float f = Math.Clamp((index - c.Start) / (float)len, 0f, 1f);
        return c.Rtl ? c.X1 - (f * (c.X1 - c.X0)) : c.X0 + (f * (c.X1 - c.X0));
    }

    /// <summary>X on screen of the caret standing before text index <paramref name="index"/> (inside a ligature: interpolated).</summary>
    public float CaretX(int index)
    {
        index = Math.Clamp(index, 0, _text.Length);
        if (_clusters.Length == 0)
            return 0f;

        foreach (Cluster c in _clusters)
        {
            if (c.Start == index && c.End > c.Start)
                return PosIn(c, index);
        }
        foreach (Cluster c in _clusters)
        {
            if (c.Start < index && index <= c.End)
                return PosIn(c, index);
        }

        Cluster nearest = _clusters[0];
        int best = int.MaxValue;
        foreach (Cluster c in _clusters)
        {
            int d = Math.Abs(c.Start - index);
            if (d < best)
            {
                best = d;
                nearest = c;
            }
        }
        return PosIn(nearest, nearest.Start);
    }

    private bool IsStop(int i) => i >= _text.Length || !char.IsLowSurrogate(_text[i]);

    /// <summary>The text index whose caret is closest to screen position <paramref name="x"/>.</summary>
    public int NearestIndex(float x)
    {
        int best = 0;
        float bestDistance = float.MaxValue;
        for (int i = 0; i <= _text.Length; i++)
        {
            if (!IsStop(i))
                continue;
            float d = Math.Abs(CaretX(i) - x);
            if (d < bestDistance)
            {
                bestDistance = d;
                best = i;
            }
        }
        return best;
    }

    /// <summary>The caret positions of the line from the visual left to the visual right (positions that look the same are listed once).</summary>
    public int[] VisualStops()
    {
        List<(float X, int I)> all = new(_text.Length + 1);
        for (int i = 0; i <= _text.Length; i++)
        {
            if (IsStop(i))
                all.Add((CaretX(i), i));
        }
        all.Sort((a, b) => a.X != b.X ? a.X.CompareTo(b.X) : a.I.CompareTo(b.I));

        List<int> stops = new(all.Count);
        float last = float.NaN;
        foreach ((float X, int I) in all)
        {
            if (stops.Count > 0 && Math.Abs(X - last) < 0.01f)
                continue;
            stops.Add(I);
            last = X;
        }
        return stops.ToArray();
    }

    /// <summary>The screen stretches covered by the text range [<paramref name="from"/>, <paramref name="to"/>): one in plain text, several where the range crosses a change of direction.</summary>
    public List<(float X0, float X1)> SelectionSpans(int from, int to)
    {
        List<(float X0, float X1)> spans = new();
        foreach (Cluster c in _clusters)
        {
            int a = Math.Max(from, c.Start);
            int b = Math.Min(to, c.End);
            if (a >= b)
                continue;
            float xa = PosIn(c, a);
            float xb = PosIn(c, b);
            spans.Add((Math.Min(xa, xb), Math.Max(xa, xb)));
        }
        spans.Sort((p, q) => p.X0.CompareTo(q.X0));

        List<(float X0, float X1)> merged = new();
        foreach ((float X0, float X1) s in spans)
        {
            if (merged.Count > 0 && s.X0 <= merged[^1].X1 + 0.5f)
                merged[^1] = (merged[^1].X0, Math.Max(merged[^1].X1, s.X1));
            else
                merged.Add(s);
        }
        return merged;
    }
}

/// <summary>
/// Turns a line of text into positioned glyphs: Arabic / Hebrew letters are joined and mirrored by HarfBuzz, the line is cut into runs by direction (<see cref="TextBidi"/>) and by font
/// (a letter the chosen font does not have comes from a system fallback font), and the runs are put in visual order. Plain lines (Latin and such, nothing to join or reorder) take a cheap path
/// that is the same as drawing with Skia alone.
/// </summary>
internal static class TextShaping
{
    private static readonly object s_lock = new();
    private static readonly List<SKTypeface> s_faces = new();
    private static readonly Dictionary<(string Family, int Weight, int Slant), int> s_faceIds = new();
    private static readonly Dictionary<int, (HarfBuzzSharp.Font Font, int Upem)> s_hbFonts = new();
    private static readonly Dictionary<(int BaseId, int Cp), int> s_fallback = new();
    private static readonly ConcurrentDictionary<(string Family, bool Bold, bool Italic, float Px, string Line), ShapedLine> s_cache = new();

    /// <summary>Gives a typeface a stable number (the same font always gets the same one); glyph ids are only meaningful together with it.</summary>
    internal static int Register(SKTypeface typeface, bool ownsDuplicate = false)
    {
        lock (s_lock)
        {
            var key = (typeface.FamilyName ?? string.Empty, typeface.FontWeight, (int)typeface.FontSlant);
            if (s_faceIds.TryGetValue(key, out int id))
            {
                if (ownsDuplicate && !ReferenceEquals(s_faces[id], typeface))
                    typeface.Dispose();
                return id;
            }
            id = s_faces.Count;
            s_faces.Add(typeface);
            s_faceIds[key] = id;
            return id;
        }
    }

    internal static SKTypeface TypefaceOf(int id)
    {
        lock (s_lock)
            return s_faces[id];
    }

    private static (HarfBuzzSharp.Font Font, int Upem) HbFontOf(int id)
    {
        lock (s_lock)
        {
            if (s_hbFonts.TryGetValue(id, out var found))
                return found;

            using SKStreamAsset stream = s_faces[id].OpenStream(out int ttcIndex);
            int length = stream.Length;
            IntPtr mem = Marshal.AllocHGlobal(length);
            stream.Read(mem, length);
            var blob = new Blob(mem, length, MemoryMode.ReadOnly, () => Marshal.FreeHGlobal(mem));
            blob.MakeImmutable();
            var face = new Face(blob, ttcIndex);
            int upem = Math.Max(16, face.UnitsPerEm);
            var font = new HarfBuzzSharp.Font(face);
            font.SetScale(upem, upem);
            var entry = (font, upem);
            s_hbFonts[id] = entry;
            return entry;
        }
    }

    /// <summary>Code points that need bidi / joining / mark handling (combining marks, Hebrew, Arabic and the scripts after them, joiners, bidi controls).</summary>
    private static bool NeedsComplex(int cp) =>
        (cp >= 0x0300 && cp <= 0x036F) || (cp >= 0x0590 && cp < 0x2000) || (cp >= 0x200B && cp <= 0x200F) ||
        (cp >= 0x202A && cp <= 0x202E) || (cp >= 0x2060 && cp <= 0x206F) || cp >= 0xFB1D;

    private static int CodePointAt(string s, int i, out int units)
    {
        if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
        {
            units = 2;
            return char.ConvertToUtf32(s[i], s[i + 1]);
        }
        units = 1;
        return s[i];
    }

    /// <summary>True when <paramref name="line"/> needs bidi / joining / marks or a fallback font (Arabic, Hebrew, emoji ...); false for plain text that Skia alone draws correctly.</summary>
    internal static bool NeedsShaping(string line, SKTypeface baseTypeface)
    {
        for (int i = 0; i < line.Length;)
        {
            int cp = CodePointAt(line, i, out int units);
            i += units;
            if (cp < 0x20)
                continue;
            if (NeedsComplex(cp) || baseTypeface.GetGlyph(cp) == 0)
                return true;
        }
        return false;
    }

    internal static ShapedLine Shape(string line, string family, bool bold, bool italic, float px, SKTypeface baseTypeface)
    {
        var key = (family, bold, italic, px, line);
        if (s_cache.TryGetValue(key, out ShapedLine? cached))
            return cached;

        ShapedLine result;
        lock (s_lock)
            result = ShapeLocked(line, family, bold, italic, px, baseTypeface);

        if (s_cache.Count > 4096)
            s_cache.Clear();
        s_cache[key] = result;
        return result;
    }

    private static readonly ConcurrentDictionary<string, ShapedLine> s_runCache = new(StringComparer.Ordinal);

    /// <summary>
    /// A line whose parts have different sizes / fonts / weights: every <see cref="ShapeRun"/> is shaped with its own font and size, the whole line goes through bidi and joining
    /// together (so a right-to-left word is reordered correctly next to a bigger word). A word that changes size in the MIDDLE is cut there and not joined across the cut.
    /// </summary>
    internal static ShapedLine Shape(string line, ShapeRun[] runs)
    {
        if (runs.Length == 1)
            return Shape(line, runs[0].Family, runs[0].Bold, runs[0].Italic, runs[0].Px, runs[0].Typeface);

        CultureInfo inv = CultureInfo.InvariantCulture;
        string key = line + "\u001e" + string.Join('\u001f', Array.ConvertAll(runs, r => string.Join(':', r.Start, r.End, r.Family, r.Bold ? 1 : 0, r.Italic ? 1 : 0, r.Px.ToString("R", inv))));
        if (s_runCache.TryGetValue(key, out ShapedLine? cached))
            return cached;

        ShapedLine result;
        lock (s_lock)
            result = line.Length == 0 ? new ShapedLine(line, 0f, false, [], []) : ShapeComplex(line, runs);

        if (s_runCache.Count > 4096)
            s_runCache.Clear();
        s_runCache[key] = result;
        return result;
    }

    private static ShapedLine ShapeLocked(string line, string family, bool bold, bool italic, float px, SKTypeface baseTypeface)
    {
        int n = line.Length;
        int baseId = Register(baseTypeface);
        if (n == 0)
            return new ShapedLine(line, 0f, false, [], []);

        bool simple = true;
        for (int i = 0; i < n && simple;)
        {
            int cp = CodePointAt(line, i, out int units);
            i += units;
            if (cp < 0x20)
                continue;
            if (NeedsComplex(cp) || baseTypeface.GetGlyph(cp) == 0)
                simple = false;
        }

        return simple
            ? ShapeSimple(line, px, baseId)
            : ShapeComplex(line, [new ShapeRun(0, n, family, bold, italic, px, baseTypeface)]);
    }

    private static ShapedLine ShapeSimple(string line, float px, int baseId)
    {
        SKTypeface tf = s_faces[baseId];
        using var font = new SKFont(tf, px) { Edging = SKFontEdging.Antialias, Subpixel = true };
        ushort[] glyphs = font.GetGlyphs(line);
        float[] widths = new float[glyphs.Length];
        font.GetGlyphWidths(glyphs, widths, (SKRect[]?)null);

        List<ShapedGlyph> shaped = new(glyphs.Length);
        List<ShapedLine.Cluster> clusters = new(glyphs.Length);
        float pen = 0f;
        int g = 0;
        for (int i = 0; i < line.Length && g < glyphs.Length;)
        {
            _ = CodePointAt(line, i, out int units);
            shaped.Add(new ShapedGlyph(baseId, glyphs[g], pen, 0f, i));
            clusters.Add(new ShapedLine.Cluster(i, i + units, pen, pen + widths[g], false));
            pen += widths[g];
            g++;
            i += units;
        }
        return new ShapedLine(line, pen, false, shaped.ToArray(), clusters.ToArray());
    }

    private readonly record struct Piece(int Start, int End, int Level, int FaceId, int Run = 0);

    private static int FallbackFace(int cp, int baseId, string family, bool bold, bool italic)
    {
        if (s_fallback.TryGetValue((baseId, cp), out int cached))
            return cached;

        int id = baseId;
        try
        {
            SKFontStyle style = new(bold ? SKFontStyleWeight.Bold : SKFontStyleWeight.Normal, SKFontStyleWidth.Normal, italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright);
            SKTypeface? match = SKFontManager.Default.MatchCharacter(family, style, [], cp) ?? SKFontManager.Default.MatchCharacter(cp);
            if (match != null)
                id = Register(match, ownsDuplicate: true);
        }
        catch
        {
            id = baseId;
        }
        s_fallback[(baseId, cp)] = id;
        return id;
    }

    private static ShapedLine ShapeComplex(string line, ShapeRun[] runs)
    {
        int n = line.Length;
        byte[] levels = TextBidi.ResolveLevels(line, out bool paragraphRtl, out _);

        // which run (size / font) each unit belongs to, and the number of each run's own typeface
        int[] runOf = new int[n];
        int[] baseIds = new int[runs.Length];
        for (int r = 0; r < runs.Length; r++)
        {
            baseIds[r] = Register(runs[r].Typeface);
            for (int k = Math.Max(0, runs[r].Start); k < Math.Min(n, runs[r].End); k++)
                runOf[k] = r;
        }

        // which font draws each unit: the run's own, else a fallback; marks, joiners and blanks stay with the letter before them so a word is not cut
        int[] face = new int[n];
        int prev = baseIds[runOf[0]];
        for (int i = 0; i < n;)
        {
            int cp = CodePointAt(line, i, out int units);
            int baseId = baseIds[runOf[i]];
            ShapeRun run = runs[runOf[i]];
            SKTypeface baseTf = s_faces[baseId];
            UnicodeCategory cat = CharUnicodeInfo.GetUnicodeCategory(cp);
            bool sticky = cat is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format or UnicodeCategory.SpaceSeparator || cp < 0x20;
            int id;
            if (sticky && i > 0)
                id = prev;
            else if (baseTf.GetGlyph(cp) != 0 || cp < 0x20)
                id = baseId;
            else
                id = FallbackFace(cp, baseId, run.Family, run.Bold, run.Italic);
            for (int k = 0; k < units; k++)
                face[i + k] = id;
            prev = id;
            i += units;
        }

        // runs of equal level, font and size, in logical order
        List<Piece> pieces = new();
        int s = 0;
        for (int i = 1; i <= n; i++)
        {
            if (i == n || levels[i] != levels[s] || face[i] != face[s] || runOf[i] != runOf[s])
            {
                pieces.Add(new Piece(s, i, levels[s], face[s], runOf[s]));
                s = i;
            }
        }

        // L2: from the highest level down to the lowest odd one, reverse every stretch at that level or above
        int count = pieces.Count;
        int[] order = new int[count];
        for (int i = 0; i < count; i++)
            order[i] = i;
        int max = 0, minOdd = int.MaxValue;
        foreach (Piece p in pieces)
        {
            max = Math.Max(max, p.Level);
            if ((p.Level & 1) == 1)
                minOdd = Math.Min(minOdd, p.Level);
        }
        for (int lvl = max; lvl >= minOdd && lvl >= 1; lvl--)
        {
            for (int i = 0; i < count;)
            {
                if (pieces[order[i]].Level < lvl)
                {
                    i++;
                    continue;
                }
                int j = i;
                while (j + 1 < count && pieces[order[j + 1]].Level >= lvl)
                    j++;
                Array.Reverse(order, i, j - i + 1);
                i = j + 1;
            }
        }

        List<ShapedGlyph> glyphs = new(n);
        List<ShapedLine.Cluster> clusters = new(n);
        float pen = 0f;
        foreach (int idx in order)
            ShapePiece(line, pieces[idx], runs[pieces[idx].Run].Px, ref pen, glyphs, clusters);

        return new ShapedLine(line, pen, paragraphRtl, glyphs.ToArray(), clusters.ToArray());
    }

    private static void ShapePiece(string line, Piece piece, float px, ref float pen, List<ShapedGlyph> glyphs, List<ShapedLine.Cluster> clusters)
    {
        bool rtl = (piece.Level & 1) == 1;
        (HarfBuzzSharp.Font hb, int upem) = HbFontOf(piece.FaceId);
        float f = px / upem;

        using var buffer = new HarfBuzzSharp.Buffer();
        buffer.AddUtf16(line, piece.Start, piece.End - piece.Start);
        buffer.Direction = rtl ? Direction.RightToLeft : Direction.LeftToRight;
        buffer.GuessSegmentProperties();
        hb.Shape(buffer);

        GlyphInfo[] infos = buffer.GlyphInfos;
        GlyphPosition[] poss = buffer.GlyphPositions;

        // group the glyphs of one cluster (they are next to each other on screen)
        List<(int Cluster, float X0, float X1)> groups = new();
        for (int i = 0; i < infos.Length; i++)
        {
            float x = pen;
            glyphs.Add(new ShapedGlyph(piece.FaceId, (ushort)infos[i].Codepoint, x + (poss[i].XOffset * f), -poss[i].YOffset * f, (int)infos[i].Cluster));
            pen += poss[i].XAdvance * f;

            int cl = (int)infos[i].Cluster;
            if (groups.Count > 0 && groups[^1].Cluster == cl)
                groups[^1] = (cl, groups[^1].X0, pen);
            else
                groups.Add((cl, x, pen));
        }

        // a cluster's text range runs up to the next cluster value (or the end of the piece)
        List<int> values = new();
        foreach (var g in groups)
            values.Add(g.Cluster);
        values.Sort();
        foreach (var g in groups)
        {
            int at = values.IndexOf(g.Cluster);
            int end = piece.End;
            for (int k = at + 1; k < values.Count; k++)
            {
                if (values[k] != g.Cluster)
                {
                    end = values[k];
                    break;
                }
            }
            clusters.Add(new ShapedLine.Cluster(g.Cluster, end, g.X0, g.X1, rtl));
        }
    }
}
