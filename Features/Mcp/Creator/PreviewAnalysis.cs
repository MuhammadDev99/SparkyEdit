namespace SparkyEdit.Mcp.Creator;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>
/// The text the preview tools add under the picture (VFX Unlock, Stage 02): what kind of shader this is, what it costs, and whether it moves.
/// Pure (strings and numbers in, text out), so it needs no GPU. The classification is ESTIMATED from the source: the renderer's own decision
/// (<c>ClassifyEffectSource</c>, the <c>plan=</c> line) stays in the <c>EffectPerformance</c> log group and is not reachable from C#.
/// </summary>
internal static class PreviewAnalysis
{
    private static readonly Regex MarkerRx = new(@"sparky:([a-z][a-z0-9\-]*)", RegexOptions.Compiled);
    private static readonly Regex FetchRx = new(@"\bFetch\s*\(\s*([^;]*?)\)\s*[;,)\*\+\-/\.]", RegexOptions.Compiled);
    private static readonly Regex LoopRx = new(@"for\s*\([^;]*;\s*[A-Za-z_]\w*\s*(?:<|<=)\s*(\d+)\s*;", RegexOptions.Compiled);
    private static readonly Regex TimeRx = new(@"\b(?:e|t)\.time\b|\b(?:e|t)\.progress\b", RegexOptions.Compiled);

    /// <summary>The <c>sparky:...</c> markers the source declares, in order, without duplicates.</summary>
    public static IReadOnlyList<string> Markers(string source) =>
        MarkerRx.Matches(source).Select(m => "sparky:" + m.Groups[1].Value).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>True when the effect reads <c>e.time</c> (or a transition <c>t.progress / t.time</c>): it is meant to change from frame to frame.</summary>
    public static bool ReadsTime(string source) => TimeRx.IsMatch(source);

    /// <summary>Number of <c>Fetch(...)</c> calls in the text (each is a texture read; in a loop it runs many times).</summary>
    public static int FetchCalls(string source) => Regex.Matches(source, @"\bFetch\s*\(").Count;

    /// <summary>The largest constant loop bound in the source (0 = no loop with a constant bound).</summary>
    public static int LargestLoop(string source)
    {
        int best = 0;
        foreach (Match m in LoopRx.Matches(source))
        {
            if (int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int n))
                best = Math.Max(best, n);
        }
        return best;
    }

    /// <summary>
    /// "pointwise" when every <c>Fetch</c> reads the effect's own pixel (<c>e.uv</c>): it can be fused into a neighbouring pass. Otherwise "pass head": it samples other positions,
    /// so it runs as a pass of its own. An estimate from the text (see the class summary).
    /// </summary>
    public static string Classify(string source)
    {
        bool anyFetch = false;
        foreach (Match m in FetchRx.Matches(source))
        {
            anyFetch = true;
            string arg = Regex.Replace(m.Groups[1].Value, @"\s+", string.Empty);
            if (arg != "e.uv")
                return "pass head (it samples positions other than its own pixel, so it runs as a pass of its own)";
        }
        return anyFetch ? "pointwise (it only reads its own pixel, so it can be fused with its neighbours)" : "pointwise (it never reads the picture: a generator or a colour function)";
    }

    /// <summary>A rough cost line from the source: reads of the picture, the longest loop, and a warning when the product is large.</summary>
    public static string CostHint(string source)
    {
        int fetches = FetchCalls(source), loop = LargestLoop(source);
        var sb = new StringBuilder();
        sb.Append($"Cost hint from the source: {fetches} Fetch call(s)");
        sb.Append(loop > 0 ? $", longest constant loop {loop}" : ", no constant loop");
        sb.Append('.');
        if (fetches > 0 && loop >= 16)
            sb.Append($" A Fetch inside a {loop}-step loop can mean up to {loop} reads per pixel: at 4K that adds up, so downsample or lower the step count if it is slow.");
        else if (loop >= 24)
            sb.Append($" A {loop}-step loop per pixel is heavy at 4K; prefer fewer steps.");
        return sb.ToString();
    }

    /// <summary>
    /// The animation verdict from the per-step differences (<see cref="PreviewPictures.MotionScores"/>) and the largest difference from the first frame.
    /// Says plainly when a shader that reads time does not visibly change, and when one that does not read time changes anyway (it is then driven by a parameter or by progress).
    /// </summary>
    public static string Animation(double[] steps, double spread, bool readsTime, int frameCount)
    {
        if (frameCount < 2)
            return "Animation check: needs at least 2 frames.";

        double mean = steps.Length == 0 ? 0 : steps.Average();
        double max = steps.Length == 0 ? 0 : steps.Max();
        string numbers = $"mean change between frames {mean * 100:0.00} %, largest step {max * 100:0.00} %, first to farthest frame {spread * 100:0.00} %";

        const double Still = 0.0005; // 0.05 % of full scale: below this a person sees no change
        if (spread < Still)
            return readsTime
                ? $"Animation check: this effect does NOT visibly animate ({numbers}) although it reads time. Check that the time is multiplied by a visible speed and that the motion changes pixels, not only their order."
                : $"Animation check: no change over the preview ({numbers}). Fine for a still look; an effect that should move has to use e.time.";

        if (mean < Still * 4 && max < 0.004)
            return $"Animation check: very little motion ({numbers}). It may read as static on screen; raise the speed or the amount if it should move.";

        // Jumps: one step much larger than the typical one means a flash or a cut inside the window
        if (steps.Length >= 4 && mean > 0 && max > mean * 6 && max > 0.02)
            return $"Animation check: it moves ({numbers}), but one step is much larger than the rest: a flash or a jump. Intended?";

        return $"Animation check: it moves ({numbers}).";
    }

    /// <summary>Builds the whole text block that follows the picture.</summary>
    public static string Report(string kind, string source, double medianMs, int cells, int cellWidth, int cellHeight, IReadOnlyList<string> notes)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Kind: {kind}");
        IReadOnlyList<string> markers = Markers(source);
        sb.AppendLine("Markers found: " + (markers.Count == 0 ? "none" : string.Join(", ", markers)));
        sb.AppendLine(CostHint(source));
        sb.AppendLine($"Measured: about {medianMs:0.#} ms per picture at {cellWidth} x {cellHeight} (wall clock of the whole preview call: it includes the read-back, so it is an upper bound, not the GPU time; the real GPU times are in the EffectPerformance log group).");
        foreach (string n in notes)
            sb.AppendLine(n);
        return sb.ToString().TrimEnd();
    }
}
