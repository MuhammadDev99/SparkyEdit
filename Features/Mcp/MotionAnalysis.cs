namespace SparkyEdit.Mcp;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

/// <summary>A clip's Transform and Opacity at one moment. Position and scale are the clip's own numbers: position in percent of the canvas from the centre (Y down), scale in percent.</summary>
internal readonly record struct MotionSample(double Time, double X, double Y, double ScaleX, double ScaleY, double Rotation, double Opacity);

/// <summary>What the analysis needs to know about one clip. Built by <c>McpMotion</c> from the timeline; built by hand in the self-test.</summary>
internal sealed class MotionClip
{
    public required int Id { get; init; }
    public required string Name { get; init; }

    /// <summary>"Text", "Image", "Video", "Vector", "ThreeD", "Particles" ...</summary>
    public required string Kind { get; init; }

    public int Track { get; init; }
    public required double Start { get; init; }
    public required double End { get; init; }

    /// <summary>The Transform's 3D switch (or a 3D clip): Position is then in world units and cannot be compared with the frame.</summary>
    public bool Is3D { get; init; }

    public required IReadOnlyList<MotionSample> Samples { get; init; }

    /// <summary>Text only: the size of the text at scale 100, in percent of the canvas width / height. Estimated from the font size, so only roughly right.</summary>
    public double? BoxWidthPct { get; init; }

    public double? BoxHeightPct { get; init; }

    public bool IsText => Kind == "Text";
}

internal readonly record struct MotionIssue(string Code, int ClipId, string Text);

/// <summary>
/// Finds what is wrong with an animation from the numbers alone (no picture): clips that never move, never show, leave the frame, or sit on top of each other.
/// Pure, so <c>--motion-test</c> covers it without the editor.
/// </summary>
internal static class MotionAnalysis
{
    // How much a value has to change over the clip before it counts as animated
    public const double PositionEps = 0.05;   // percent of the canvas
    public const double ScaleEps = 0.1;       // percent
    public const double RotationEps = 0.1;    // degrees
    public const double OpacityEps = 0.5;     // percent

    /// <summary>A clip this short (seconds) is a flash or a cut frame: sitting still is what it is for.</summary>
    public const double ShortClip = 1.0;

    private const double HiddenOpacity = 1.0;
    private const double HiddenScale = 0.5;
    private const double OverlapShare = 0.15;

    public static List<MotionIssue> Analyze(IReadOnlyList<MotionClip> clips)
    {
        var issues = new List<MotionIssue>();
        foreach (MotionClip c in clips)
        {
            if (c.Samples.Count == 0)
                continue;
            CheckHidden(c, issues);
            CheckStatic(c, issues);
            if (!c.Is3D)
                CheckFrame(c, issues);
        }
        CheckTextOverlap(clips, issues);
        return issues;
    }

    private static bool Hidden(MotionSample s) => s.Opacity < HiddenOpacity || Math.Max(s.ScaleX, s.ScaleY) < HiddenScale;

    private static void CheckHidden(MotionClip c, List<MotionIssue> issues)
    {
        if (c.Samples.All(Hidden))
            issues.Add(new MotionIssue("INVISIBLE", c.Id, $"INVISIBLE: #{c.Id} {c.Name} has opacity 0 or scale 0 for its whole length ({F(c.Start)}-{F(c.End)} s), so it never shows."));
    }

    private static void CheckStatic(MotionClip c, List<MotionIssue> issues)
    {
        // Video moves by itself, 3D and particles have their own motion, so a still Transform means nothing there.
        if (c.Kind is not ("Text" or "Image" or "Vector"))
            return;
        if (c.End - c.Start < ShortClip || c.Samples.Count < 2 || c.Samples.All(Hidden))
            return;

        bool moves = Range(c.Samples, s => s.X) > PositionEps || Range(c.Samples, s => s.Y) > PositionEps
            || Range(c.Samples, s => s.ScaleX) > ScaleEps || Range(c.Samples, s => s.ScaleY) > ScaleEps
            || Range(c.Samples, s => s.Rotation) > RotationEps || Range(c.Samples, s => s.Opacity) > OpacityEps;
        if (!moves)
            issues.Add(new MotionIssue("STATIC", c.Id, $"STATIC: #{c.Id} {c.Kind} \"{c.Name}\" stays exactly the same for {F(c.End - c.Start)} s (no position, scale, rotation or opacity change). Fine for a backdrop; for a title it reads as dead."));
    }

    private static void CheckFrame(MotionClip c, List<MotionIssue> issues)
    {
        var visible = c.Samples.Where(s => !Hidden(s)).ToList();
        if (visible.Count == 0)
            return;

        if (c.IsText && c.BoxWidthPct is double bw && c.BoxHeightPct is double bh)
        {
            int outside = 0, crossing = 0;
            double worst = 0, worstAt = 0;
            foreach (MotionSample s in visible)
            {
                double halfW = bw * s.ScaleX / 200.0, halfH = bh * s.ScaleY / 200.0;
                double beyond = Math.Max(Math.Max(Math.Abs(s.X) + halfW - 50.0, Math.Abs(s.Y) + halfH - 50.0), 0.0);
                bool gone = Math.Abs(s.X) - halfW >= 50.0 || Math.Abs(s.Y) - halfH >= 50.0;
                if (gone)
                    outside++;
                else if (beyond > 2.0)
                    crossing++;
                if (beyond > worst)
                {
                    worst = beyond;
                    worstAt = s.Time;
                }
            }
            if (outside == visible.Count)
                issues.Add(new MotionIssue("OFFSCREEN", c.Id, $"OFFSCREEN: text #{c.Id} \"{c.Name}\" is outside the frame for its whole length."));
            else if (crossing * 2 > visible.Count)
                issues.Add(new MotionIssue("CLIPPED", c.Id, $"CLIPPED: text #{c.Id} \"{c.Name}\" runs over the frame edge for most of its length (worst {F(worst)} % of the canvas at {F(worstAt)} s). Estimated from the font size."));
            return;
        }

        if (visible.All(s => Math.Abs(s.X) > 50.0 || Math.Abs(s.Y) > 50.0))
            issues.Add(new MotionIssue("OFFSCREEN", c.Id, $"OFFSCREEN?: #{c.Id} {c.Kind} \"{c.Name}\" has its centre outside the frame for its whole length (position {F(visible[0].X)}, {F(visible[0].Y)}). It can still show if it is large: check a frame."));
    }

    private static void CheckTextOverlap(IReadOnlyList<MotionClip> clips, List<MotionIssue> issues)
    {
        List<MotionClip> texts = clips.Where(c => c.IsText && !c.Is3D && c.BoxWidthPct != null && c.Samples.Count > 0).ToList();
        for (int i = 0; i < texts.Count; i++)
        {
            for (int j = i + 1; j < texts.Count; j++)
            {
                MotionClip a = texts[i], b = texts[j];
                double from = Math.Max(a.Start, b.Start), to = Math.Min(a.End, b.End);
                if (to - from < 1e-6)
                    continue;

                const int Steps = 16;
                int hits = 0;
                double firstHit = 0, lastHit = 0;
                for (int k = 0; k < Steps; k++)
                {
                    double t = from + (to - from) * k / (Steps - 1);
                    MotionSample sa = At(a.Samples, t), sb = At(b.Samples, t);
                    if (Hidden(sa) || Hidden(sb) || sa.Opacity < 10 || sb.Opacity < 10)
                        continue;
                    if (OverlapShareOf(a, sa, b, sb) >= OverlapShare)
                    {
                        if (hits++ == 0)
                            firstHit = t;
                        lastHit = t;
                    }
                }
                if (hits >= 2)
                    issues.Add(new MotionIssue("TEXT_OVERLAP", a.Id, $"TEXT OVERLAP: #{a.Id} \"{a.Name}\" and #{b.Id} \"{b.Name}\" cover each other between about {F(firstHit)} and {F(lastHit)} s. Sizes are estimated from the font size."));
            }
        }
    }

    private static double OverlapShareOf(MotionClip a, MotionSample sa, MotionClip b, MotionSample sb)
    {
        double aw = a.BoxWidthPct!.Value * sa.ScaleX / 100.0, ah = a.BoxHeightPct!.Value * sa.ScaleY / 100.0;
        double bw = b.BoxWidthPct!.Value * sb.ScaleX / 100.0, bh = b.BoxHeightPct!.Value * sb.ScaleY / 100.0;
        double ox = Math.Min(sa.X + aw / 2, sb.X + bw / 2) - Math.Max(sa.X - aw / 2, sb.X - bw / 2);
        double oy = Math.Min(sa.Y + ah / 2, sb.Y + bh / 2) - Math.Max(sa.Y - ah / 2, sb.Y - bh / 2);
        if (ox <= 0 || oy <= 0)
            return 0;
        double smaller = Math.Min(aw * ah, bw * bh);
        return smaller <= 1e-9 ? 0 : ox * oy / smaller;
    }

    /// <summary>The value at time <paramref name="t"/>, straight between the two samples around it (clamped at the ends).</summary>
    internal static MotionSample At(IReadOnlyList<MotionSample> samples, double t)
    {
        if (t <= samples[0].Time)
            return samples[0];
        for (int i = 1; i < samples.Count; i++)
        {
            if (t > samples[i].Time)
                continue;
            MotionSample p = samples[i - 1], q = samples[i];
            double k = q.Time - p.Time < 1e-9 ? 1.0 : (t - p.Time) / (q.Time - p.Time);
            double L(double u, double v) => u + (v - u) * k;
            return new MotionSample(t, L(p.X, q.X), L(p.Y, q.Y), L(p.ScaleX, q.ScaleX), L(p.ScaleY, q.ScaleY), L(p.Rotation, q.Rotation), L(p.Opacity, q.Opacity));
        }
        return samples[^1];
    }

    private static double Range(IReadOnlyList<MotionSample> samples, Func<MotionSample, double> f)
    {
        double lo = double.MaxValue, hi = double.MinValue;
        foreach (MotionSample s in samples)
        {
            double v = f(s);
            lo = Math.Min(lo, v);
            hi = Math.Max(hi, v);
        }
        return hi - lo;
    }

    /// <summary>One line per clip: what moves, from where to where, and the samples.</summary>
    public static string Describe(MotionClip c)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"#{c.Id} {c.Kind} \"{c.Name}\" track {c.Track}, {F(c.Start)}-{F(c.End)} s{(c.Is3D ? " (3D)" : string.Empty)}");
        if (c.Samples.Count == 0)
            return sb.ToString();

        var parts = new List<string>();
        void Add(string label, Func<MotionSample, double> f, double eps)
        {
            double r = Range(c.Samples, f);
            string first = F(f(c.Samples[0])), last = F(f(c.Samples[^1]));
            parts.Add(r > eps ? $"{label} {first} -> {last} (range {F(r)})" : $"{label} {first} still");
        }
        Add("x", s => s.X, PositionEps);
        Add("y", s => s.Y, PositionEps);
        Add("scale", s => s.ScaleX, ScaleEps);
        Add("rot", s => s.Rotation, RotationEps);
        Add("opacity", s => s.Opacity, OpacityEps);
        sb.Append(": ").Append(string.Join("; ", parts));
        return sb.ToString();
    }

    /// <summary>The estimated size of a text at scale 100 in percent of the canvas. 0.58 em per character is about right for a bold sans serif; mono and wide fonts are wider.</summary>
    public static (double WidthPct, double HeightPct) EstimateTextBox(string text, double fontSize, double lineSpacing, bool bold, double canvasW, double canvasH)
    {
        string[] lines = (text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        int longest = Math.Max(1, lines.Max(l => l.Length));
        double em = bold ? 0.58 : 0.52;
        double w = longest * fontSize * em;
        double h = lines.Length * fontSize * Math.Max(0.5, lineSpacing) * 1.2;
        return (w / Math.Max(1.0, canvasW) * 100.0, h / Math.Max(1.0, canvasH) * 100.0);
    }

    internal static string F(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);
}
