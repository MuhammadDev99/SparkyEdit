namespace SparkyEdit.Mcp;

using System;
using System.Collections.Generic;

/// <summary>One frame of a filmstrip: RGB pixels (top row first) and the label drawn above it.</summary>
internal readonly record struct StripCell(byte[] Rgb, int Width, int Height, string Label);

/// <summary>Optional beat-tick and energy bar drawn along the bottom of a filmstrip.</summary>
internal readonly record struct BeatOverlay(double StartSeconds, double EndSeconds, double[] Beats, double[]? Energy = null);

/// <summary>
/// Puts several frames into ONE picture, each with its time written above it (a built-in 3x5 pixel font: the editor has no image library for screenshots).
/// Pure: no GPU and no editor, so it is covered by <c>--motion-test</c>.
/// </summary>
internal static class StripComposer
{
    private const int Gap = 4;
    private const byte Background = 24;

    // 3 wide, 5 tall, row by row ('#' = pixel). Only what a time label needs.
    private static readonly Dictionary<char, string[]> Glyphs = new()
    {
        ['0'] = ["###", "# #", "# #", "# #", "###"],
        ['1'] = [" # ", "## ", " # ", " # ", "###"],
        ['2'] = ["###", "  #", "###", "#  ", "###"],
        ['3'] = ["###", "  #", "###", "  #", "###"],
        ['4'] = ["# #", "# #", "###", "  #", "  #"],
        ['5'] = ["###", "#  ", "###", "  #", "###"],
        ['6'] = ["###", "#  ", "###", "# #", "###"],
        ['7'] = ["###", "  #", "  #", "  #", "  #"],
        ['8'] = ["###", "# #", "###", "# #", "###"],
        ['9'] = ["###", "# #", "###", "  #", "###"],
        ['.'] = ["   ", "   ", "   ", "   ", " # "],
        ['-'] = ["   ", "   ", "###", "   ", "   "],
        ['s'] = ["   ", " ##", "## ", "  #", "## "],
        ['f'] = [" ##", "#  ", "###", "#  ", "#  "],
        ['#'] = ["# #", "###", "# #", "###", "# #"],
        ['d'] = ["  #", "  #", "###", "# #", "###"],
        ['%'] = ["# #", "  #", " # ", "#  ", "# #"],
        [' '] = ["   ", "   ", "   ", "   ", "   "],
    };

    /// <summary>Columns for <paramref name="count"/> frames when the caller does not say: one row up to 4 frames, then 4 per row.</summary>
    public static int AutoColumns(int count) => Math.Clamp(count <= 4 ? count : 4, 1, 8);

    /// <summary>The label glyph scale for a cell of this width (3 px per font pixel at 480 wide).</summary>
    public static int GlyphScale(int cellWidth) => Math.Max(1, cellWidth / 160);

    /// <summary>Width and height of the finished picture, so a caller can check the size before drawing.</summary>
    public static (int Width, int Height) SizeOf(int cellW, int cellH, int count, int columns)
    {
        columns = Math.Clamp(columns, 1, Math.Max(1, count));
        int rows = (count + columns - 1) / columns;
        int band = BandHeight(cellW);
        return (Gap + columns * (cellW + Gap), Gap + rows * (band + cellH + Gap));
    }

    private static int BandHeight(int cellW) => 7 * GlyphScale(cellW) + 2;

    public static byte[] Compose(IReadOnlyList<StripCell> cells, int columns, out int width, out int height) =>
        Compose(cells, columns, out width, out height, null);

    public static byte[] Compose(IReadOnlyList<StripCell> cells, int columns, out int width, out int height, BeatOverlay? beatOverlay)
    {
        if (cells.Count == 0)
            throw new ArgumentException("There is nothing to put in the strip.");

        const int BeatBarHeight = 26;
        int cellW = cells[0].Width, cellH = cells[0].Height;
        (width, height) = SizeOf(cellW, cellH, cells.Count, columns);
        int baseHeight = height;
        if (beatOverlay != null)
            height += BeatBarHeight + Gap;
        columns = Math.Clamp(columns, 1, cells.Count);
        int band = BandHeight(cellW);
        int scale = GlyphScale(cellW);

        var rgb = new byte[width * height * 3];
        Array.Fill(rgb, Background);

        for (int i = 0; i < cells.Count; i++)
        {
            int col = i % columns, row = i / columns;
            int x0 = Gap + col * (cellW + Gap);
            int y0 = Gap + row * (band + cellH + Gap);

            DrawText(rgb, width, height, x0 + scale, y0 + 1 + scale / 2, cells[i].Label, scale);
            CopyFrame(rgb, width, height, x0, y0 + band, cells[i], cellW, cellH);
        }

        if (beatOverlay is { } bo)
            DrawBeatBar(rgb, width, height, Gap, baseHeight, width - 2 * Gap, BeatBarHeight, bo);

        return rgb;
    }

    private static void DrawBeatBar(byte[] dst, int dstW, int dstH, int x0, int y0, int barW, int barH, BeatOverlay bo)
    {
        if (barW <= 4 || bo.EndSeconds <= bo.StartSeconds)
            return;

        // dark track background
        for (int y = y0; y < y0 + barH && y < dstH; y++)
        {
            for (int x = x0; x < x0 + barW && x < dstW; x++)
            {
                int o = (y * dstW + x) * 3;
                dst[o] = 16; dst[o + 1] = 18; dst[o + 2] = 24;
            }
        }

        double span = bo.EndSeconds - bo.StartSeconds;
        // optional audio energy envelope
        if (bo.Energy is { Length: > 1 } energy)
        {
            for (int x = 0; x < barW; x++)
            {
                int idx = Math.Clamp((int)((double)x / (barW - 1) * (energy.Length - 1)), 0, energy.Length - 1);
                double e = Math.Clamp(energy[idx], 0.0, 1.0);
                int h = Math.Max(1, (int)Math.Round(e * (barH - 4)));
                int px = x0 + x;
                for (int dy = 0; dy < h; dy++)
                {
                    int py = y0 + barH - 2 - dy;
                    if (px < dstW && py < dstH)
                    {
                        int o = (py * dstW + px) * 3;
                        dst[o] = 65; dst[o + 1] = 135; dst[o + 2] = 220;
                    }
                }
            }
        }

        // beat ticks in bright amber
        foreach (double beat in bo.Beats)
        {
            if (beat < bo.StartSeconds || beat > bo.EndSeconds)
                continue;
            int bx = x0 + (int)Math.Round((beat - bo.StartSeconds) / span * (barW - 1));
            for (int dx = 0; dx < 2; dx++)
            {
                int px = bx + dx;
                if (px < x0 || px >= x0 + barW || px >= dstW)
                    continue;
                for (int y = y0 + 2; y < y0 + barH - 2 && y < dstH; y++)
                {
                    int o = (y * dstW + px) * 3;
                    dst[o] = 255; dst[o + 1] = 195; dst[o + 2] = 60;
                }
            }
        }
    }

    private static void CopyFrame(byte[] dst, int dstW, int dstH, int x0, int y0, StripCell cell, int cellW, int cellH)
    {
        int w = Math.Min(cell.Width, cellW), h = Math.Min(cell.Height, cellH);
        for (int y = 0; y < h && y0 + y < dstH; y++)
            Buffer.BlockCopy(cell.Rgb, y * cell.Width * 3, dst, ((y0 + y) * dstW + x0) * 3, w * 3);
    }

    private static void DrawText(byte[] dst, int dstW, int dstH, int x, int y, string text, int scale)
    {
        foreach (char raw in text)
        {
            char c = char.ToLowerInvariant(raw);
            if (!Glyphs.TryGetValue(c, out string[]? rows))
                rows = Glyphs[' '];
            for (int gy = 0; gy < 5; gy++)
            {
                for (int gx = 0; gx < 3; gx++)
                {
                    if (rows[gy][gx] != '#')
                        continue;
                    for (int sy = 0; sy < scale; sy++)
                    {
                        for (int sx = 0; sx < scale; sx++)
                        {
                            int px = x + gx * scale + sx, py = y + gy * scale + sy;
                            if (px < 0 || py < 0 || px >= dstW || py >= dstH)
                                continue;
                            int o = (py * dstW + px) * 3;
                            dst[o] = dst[o + 1] = dst[o + 2] = 235;
                        }
                    }
                }
            }
            x += 4 * scale;
        }
    }
}
