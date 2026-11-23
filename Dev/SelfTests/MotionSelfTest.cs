namespace SparkyEdit.Dev.SelfTests;

using SparkyEdit.Mcp;
using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// <c>SparkyEdit.exe --motion-test</c> checks the maths behind <c>screenshot_strip</c> and <c>motion_report</c> without media files, a project or a GPU:
/// the filmstrip layout and label drawing, and every check of <see cref="MotionAnalysis"/> on hand-made clips. Exit code 0 = all passed.
/// </summary>
public static class MotionSelfTest
{
    public const string Flag = "--motion-test";

    private static int _failures;

    public static int Run(string[] args)
    {
        _ = args;
        TestStrip();
        TestInterpolation();
        TestAnalysis();
        TestTextBox();

        Console.WriteLine(_failures == 0 ? "motion-test: all passed" : $"motion-test: {_failures} FAILED");
        return _failures == 0 ? 0 : 1;
    }

    private static void Check(string what, bool ok)
    {
        if (!ok)
            _failures++;
        Console.WriteLine((ok ? "  ok   " : "  FAIL ") + what);
    }

    // ---------------------------------------------------------------- strip

    private static StripCell Solid(int w, int h, byte v, string label) => new(Enumerable.Repeat(v, w * h * 3).ToArray(), w, h, label);

    private static void TestStrip()
    {
        Check("strip: 1..4 frames go in one row", StripComposer.AutoColumns(3) == 3 && StripComposer.AutoColumns(4) == 4);
        Check("strip: more than 4 frames wrap at 4", StripComposer.AutoColumns(8) == 4 && StripComposer.AutoColumns(16) == 4);

        var cells = new List<StripCell> { Solid(160, 90, 200, "0s f0"), Solid(160, 90, 100, "1.5s f45"), Solid(160, 90, 50, "3s f90") };
        byte[] rgb = StripComposer.Compose(cells, 2, out int w, out int h);
        (int ew, int eh) = StripComposer.SizeOf(160, 90, 3, 2);
        Check("strip: size matches SizeOf", w == ew && h == eh && rgb.Length == w * h * 3);
        Check("strip: 3 frames in 2 columns = 2 rows", h > 2 * 90);

        int band = 7 * StripComposer.GlyphScale(160) + 2;
        int px(int x, int y) => rgb[(y * w + x) * 3];
        Check("strip: first frame pixels land under its label band", px(4 + 10, 4 + band + 10) == 200);
        Check("strip: second frame is in the second column", px(4 + 160 + 4 + 10, 4 + band + 10) == 100);
        Check("strip: third frame is on the second row", px(4 + 10, 4 + (band + 90 + 4) + band + 10) == 50);
        Check("strip: the gap between frames stays the background", px(4 + 160 + 1, 4 + band + 10) == 24);

        bool anyLabelPixel = false;
        for (int y = 4; y < 4 + band && !anyLabelPixel; y++)
            for (int x = 4; x < 4 + 160; x++)
                if (px(x, y) == 235)
                {
                    anyLabelPixel = true;
                    break;
                }
        Check("strip: the time label draws pixels", anyLabelPixel);

        bool threw = false;
        try { StripComposer.Compose([], 1, out _, out _); } catch (ArgumentException) { threw = true; }
        Check("strip: an empty list is refused", threw);
    }

    // ---------------------------------------------------------------- interpolation

    private static MotionSample S(double t, double x = 0, double y = 0, double scale = 100, double rot = 0, double op = 100) => new(t, x, y, scale, scale, rot, op);

    private static void TestInterpolation()
    {
        var line = new List<MotionSample> { S(0, x: 0), S(2, x: 40) };
        Check("at: halfway", Math.Abs(MotionAnalysis.At(line, 1).X - 20) < 1e-9);
        Check("at: before the first sample = the first", MotionAnalysis.At(line, -1).X == 0);
        Check("at: after the last sample = the last", MotionAnalysis.At(line, 9).X == 40);
        var steps = new List<MotionSample> { S(0, x: 0), S(1, x: 10), S(2, x: 10) };
        Check("at: finds the right segment", Math.Abs(MotionAnalysis.At(steps, 0.5).X - 5) < 1e-9 && MotionAnalysis.At(steps, 1.5).X == 10);
    }

    // ---------------------------------------------------------------- analysis

    private static MotionClip Clip(int id, string kind, double start, double end, List<MotionSample> samples, bool is3D = false, double? bw = null, double? bh = null)
        => new() { Id = id, Name = "c" + id, Kind = kind, Start = start, End = end, Samples = samples, Is3D = is3D, BoxWidthPct = bw, BoxHeightPct = bh };

    private static List<MotionSample> Flat(double from, double to, int n, double x = 0, double y = 0, double scale = 100, double op = 100)
        => Enumerable.Range(0, n).Select(i => S(from + (to - from) * i / (n - 1), x, y, scale, 0, op)).ToList();

    private static bool Has(IEnumerable<MotionIssue> issues, string code, int id) => issues.Any(i => i.Code == code && i.ClipId == id);

    private static void TestAnalysis()
    {
        // STATIC
        var still = Clip(1, "Text", 0, 5, Flat(0, 5, 6), bw: 20, bh: 10);
        Check("static: a still title for 5 s is flagged", Has(MotionAnalysis.Analyze([still]), "STATIC", 1));

        var moving = Clip(2, "Text", 0, 5, Enumerable.Range(0, 6).Select(i => S(i, x: i * 5)).ToList(), bw: 20, bh: 10);
        Check("static: a moving title is not", !Has(MotionAnalysis.Analyze([moving]), "STATIC", 2));

        var fade = Clip(3, "Image", 0, 5, Enumerable.Range(0, 6).Select(i => S(i, op: 20 * i)).ToList());
        Check("static: an opacity fade counts as motion", !Has(MotionAnalysis.Analyze([fade]), "STATIC", 3));

        var flash = Clip(4, "Text", 0, 0.4, Flat(0, 0.4, 3));
        Check("static: a flash shorter than 1 s is fine", !Has(MotionAnalysis.Analyze([flash]), "STATIC", 4));

        var video = Clip(5, "Video", 0, 8, Flat(0, 8, 6));
        Check("static: video is never flagged (it moves by itself)", !Has(MotionAnalysis.Analyze([video]), "STATIC", 5));

        // INVISIBLE
        var gone = Clip(6, "Image", 0, 4, Flat(0, 4, 5, op: 0));
        Check("invisible: opacity 0 all along", Has(MotionAnalysis.Analyze([gone]), "INVISIBLE", 6));
        var zero = Clip(7, "Image", 0, 4, Flat(0, 4, 5, scale: 0));
        Check("invisible: scale 0 all along", Has(MotionAnalysis.Analyze([zero]), "INVISIBLE", 7));
        var appears = Clip(8, "Image", 0, 4, Enumerable.Range(0, 5).Select(i => S(i, op: 25 * i)).ToList());
        Check("invisible: a fade-in that ends visible is fine", !Has(MotionAnalysis.Analyze([appears]), "INVISIBLE", 8));

        // OFFSCREEN / CLIPPED
        var away = Clip(9, "Image", 0, 4, Flat(0, 4, 5, x: 120));
        Check("offscreen: centre far outside for the whole clip", Has(MotionAnalysis.Analyze([away]), "OFFSCREEN", 9));
        var slideIn = Clip(10, "Image", 0, 4, Enumerable.Range(0, 5).Select(i => S(i, x: 120 - 30 * i)).ToList());
        Check("offscreen: sliding in from outside is fine", !Has(MotionAnalysis.Analyze([slideIn]), "OFFSCREEN", 10));
        var away3d = Clip(11, "ThreeD", 0, 4, Flat(0, 4, 5, x: 500), is3D: true);
        Check("offscreen: 3D positions are not compared with the frame", !Has(MotionAnalysis.Analyze([away3d]), "OFFSCREEN", 11));

        var wide = Clip(12, "Text", 0, 4, Flat(0, 4, 5, x: 35), bw: 60, bh: 10);   // spans 5..65 percent from the centre: over the right edge (50)
        Check("clipped: text over the edge for most of its length", Has(MotionAnalysis.Analyze([wide]), "CLIPPED", 12));
        var inside = Clip(13, "Text", 0, 4, Enumerable.Range(0, 5).Select(i => S(i, x: i)).ToList(), bw: 40, bh: 10);
        Check("clipped: text inside the frame is fine", !Has(MotionAnalysis.Analyze([inside]), "CLIPPED", 13));
        var textGone = Clip(14, "Text", 0, 4, Flat(0, 4, 5, x: 90), bw: 20, bh: 10);  // left edge at 80 > 50
        Check("offscreen: text entirely outside", Has(MotionAnalysis.Analyze([textGone]), "OFFSCREEN", 14));

        // TEXT_OVERLAP
        var t1 = Clip(20, "Text", 0, 4, Enumerable.Range(0, 5).Select(i => S(i, y: 0, x: i)).ToList(), bw: 40, bh: 10);
        var t2 = Clip(21, "Text", 1, 4, Enumerable.Range(1, 4).Select(i => S(i, y: 2, x: i)).ToList(), bw: 40, bh: 10);
        Check("overlap: two titles on the same spot", Has(MotionAnalysis.Analyze([t1, t2]), "TEXT_OVERLAP", 20));
        var t3 = Clip(22, "Text", 1, 4, Enumerable.Range(1, 4).Select(i => S(i, y: 30)).ToList(), bw: 40, bh: 10);
        Check("overlap: titles far apart are fine", !Has(MotionAnalysis.Analyze([t1, t3]), "TEXT_OVERLAP", 20));
        var t4 = Clip(23, "Text", 4, 8, Flat(4, 8, 5), bw: 40, bh: 10);
        Check("overlap: titles that never share time are fine", !Has(MotionAnalysis.Analyze([t1, t4]), "TEXT_OVERLAP", 20));
        var t5 = Clip(24, "Text", 1, 4, Enumerable.Range(1, 4).Select(i => S(i, y: 2, op: 0)).ToList(), bw: 40, bh: 10);
        Check("overlap: a hidden title does not count", !Has(MotionAnalysis.Analyze([t1, t5]), "TEXT_OVERLAP", 20));

        // a clean scene gives no issues, an empty sample list does not crash
        Check("clean: a moving title and a moving picture give no issues", MotionAnalysis.Analyze([moving, fade]).Count == 0);
        Check("empty: a clip with no samples is skipped", MotionAnalysis.Analyze([Clip(30, "Text", 0, 3, [])]).Count == 0);

        string line = MotionAnalysis.Describe(moving);
        Check("describe: names the moving value and its ends", line.Contains("x 0 -> 25") && line.Contains("opacity 100 still"));
    }

    private static void TestTextBox()
    {
        (double w, double h) = MotionAnalysis.EstimateTextBox("HELLO", 100, 1.0, bold: true, 1920, 1080);
        Check("textbox: 5 chars of 100 px bold are about 29 / 1920 of the width", Math.Abs(w - 5 * 100 * 0.58 / 1920 * 100) < 1e-9);
        Check("textbox: one line is about 1.2 em tall", Math.Abs(h - 120.0 / 1080 * 100) < 1e-9);
        (_, double h2) = MotionAnalysis.EstimateTextBox("a\nbb\nccc", 50, 1.0, bold: false, 1920, 1080);
        Check("textbox: three lines are three times as tall", Math.Abs(h2 - 3 * 60.0 / 1080 * 100) < 1e-9);
        (double wEmpty, _) = MotionAnalysis.EstimateTextBox(string.Empty, 50, 1.0, bold: false, 1920, 1080);
        Check("textbox: empty text still has a width of one character", wEmpty > 0);
    }
}
