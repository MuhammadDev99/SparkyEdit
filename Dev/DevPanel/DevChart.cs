namespace SparkyEdit.Dev;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using System;
using System.Globalization;
using System.Linq;

/// <summary>
/// The frame-rate chart of a dev benchmark: frame time per frame (top) and frames per second over 250 ms windows (bottom), with the monitor's
/// refresh interval, 60 Hz and 30 Hz as reference lines. The same control is shown in the dev panel and rendered to chart.png, so what the
/// developer sees and what the AI harness reads are the same picture. Pure drawing: no state besides the report it shows.
/// </summary>
internal sealed class DevChart : Control
{
    private readonly DevReport _report;
    private static readonly Typeface Font = new("monospace");

    public const int PixelWidth = 1200;
    public const int PixelHeight = 520;

    /// <summary>Height of the GPU panel below the fps panel (only when the test sampled the GPU).</summary>
    private const int GpuExtra = 250;

    /// <summary>The goal line of the GPU panel, percent.</summary>
    private const double GpuGoalPercent = 5.0;

    /// <summary>Chart height for this report: taller when a GPU panel is added.</summary>
    public static int HeightFor(DevReport r) => r.Gpu is { SeriesT.Length: > 0 } ? PixelHeight + GpuExtra : PixelHeight;

    public DevChart(DevReport report)
    {
        _report = report;
        Width = PixelWidth;
        Height = HeightFor(report);
    }

    public override void Render(DrawingContext ctx)
    {
        DevReport r = _report;
        double w = Bounds.Width, h = Bounds.Height;
        ctx.DrawRectangle(new SolidColorBrush(Color.FromRgb(22, 24, 28)), null, new Rect(0, 0, w, h));

        double left = 62, right = 14, top = 34;
        double plotW = w - left - right;
        double topH = 270, gap = 36;
        bool hasGpu = r.Gpu is { SeriesT.Length: > 0 };
        double botTop = top + topH + gap, botH = (hasGpu ? PixelHeight : h) - botTop - 24;

        double target = r.MonitorHz > 1 ? r.MonitorHz : 60;
        double targetMs = 1000.0 / target;

        // Time range: the measure phase and the capture phase after it
        double t0 = r.MeasureStartSeconds;
        double t1 = r.Times.Length > 0 ? r.Times[^1] : t0 + 1;
        double span = Math.Max(0.5, t1 - t0);

        Text(ctx, $"{r.TestName}   measure phase: {r.AvgFps:0.0} fps avg   p50 {r.P50:0.0} ms   p95 {r.P95:0.0} ms   p99 {r.P99:0.0} ms   worst {r.WorstMs:0.0} ms   monitor {target:0.#} Hz",
            left, 8, 13, Brushes.White);

        // ---------- frame time ----------
        double yMax = Math.Clamp(Math.Ceiling(r.WorstMs * 1.1 / 10) * 10, 20, 150);
        double Y(double ms) => top + topH - Math.Min(ms, yMax) / yMax * topH;
        double X(double t) => left + (t - t0) / span * plotW;

        Frame(ctx, left, top, plotW, topH);
        // capture phase shading
        if (r.CaptureStartSeconds > t0)
        {
            double cx = X(r.CaptureStartSeconds);
            ctx.DrawRectangle(new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)), null, new Rect(cx, top, left + plotW - cx, topH));
            Text(ctx, "screenshots (slower on purpose)", cx + 6, top + 4, 11, new SolidColorBrush(Color.FromRgb(170, 170, 170)));
        }
        RefLine(ctx, left, plotW, Y(targetMs), yMax > targetMs, Color.FromRgb(70, 200, 110), $"{targetMs:0.0} ms ({target:0.#} Hz)");
        RefLine(ctx, left, plotW, Y(1000.0 / 60), yMax > 1000.0 / 60, Color.FromRgb(230, 170, 50), "16.7 ms (60)");
        RefLine(ctx, left, plotW, Y(1000.0 / 30), yMax > 1000.0 / 30, Color.FromRgb(220, 80, 80), "33.3 ms (30)");
        for (int i = 0; i <= 4; i++)
        {
            double ms = yMax * i / 4;
            Text(ctx, $"{ms:0}", 8, Y(ms) - 7, 11, Brushes.Gray);
        }
        Text(ctx, "frame ms", 8, top - 20, 11, Brushes.Gray);

        // One vertical line per pixel column, from the fastest to the slowest frame in it (1000 frames never turn into a smear)
        var line = new Pen(new SolidColorBrush(Color.FromRgb(110, 170, 255)), 1);
        int n = r.Times.Length;
        int cols = (int)plotW;
        double[] lo = new double[cols + 1], hi = new double[cols + 1];
        Array.Fill(lo, double.MaxValue);
        for (int i = 0; i < n; i++)
        {
            if (r.Times[i] < t0)
                continue;
            int c = (int)((r.Times[i] - t0) / span * plotW);
            if (c < 0 || c > cols)
                continue;
            lo[c] = Math.Min(lo[c], r.FrameMs[i]);
            hi[c] = Math.Max(hi[c], r.FrameMs[i]);
        }
        for (int c = 0; c <= cols; c++)
        {
            if (lo[c] == double.MaxValue)
                continue;
            double x = left + c + 0.5;
            ctx.DrawLine(line, new Point(x, Y(hi[c])), new Point(x, Y(lo[c]) + 1));
        }

        // ---------- fps over 250 ms ----------
        const double win = 0.25;
        int bins = Math.Max(1, (int)Math.Ceiling(span / win));
        int[] count = new int[bins];
        for (int i = 0; i < n; i++)
        {
            if (r.Times[i] < t0)
                continue;
            int b = (int)((r.Times[i] - t0) / win);
            if (b >= 0 && b < bins)
                count[b]++;
        }
        double fpsMax = Math.Max(target * 1.15, 30);
        for (int b = 0; b < bins; b++)
            fpsMax = Math.Max(fpsMax, count[b] / win * 1.05);
        fpsMax = Math.Ceiling(fpsMax / 30) * 30;
        double FY(double fps) => botTop + botH - Math.Min(fps, fpsMax) / fpsMax * botH;

        Frame(ctx, left, botTop, plotW, botH);
        RefLine(ctx, left, plotW, FY(target), true, Color.FromRgb(70, 200, 110), $"{target:0.#} fps");
        RefLine(ctx, left, plotW, FY(60), fpsMax > 60, Color.FromRgb(230, 170, 50), "60 fps");
        for (int i = 0; i <= 4; i++)
        {
            double f = fpsMax * i / 4;
            Text(ctx, $"{f:0}", 8, FY(f) - 7, 11, Brushes.Gray);
        }
        Text(ctx, "fps (250 ms windows)", 8, botTop - 20, 11, Brushes.Gray);

        var fpsPen = new Pen(new SolidColorBrush(Color.FromRgb(255, 160, 90)), 2);
        for (int b = 1; b < bins; b++)
        {
            double xa = left + (b - 0.5) * win / span * plotW, xb = left + (b + 0.5) * win / span * plotW;
            ctx.DrawLine(fpsPen, new Point(xa, FY(count[b - 1] / win)), new Point(xb, FY(count[b] / win)));
        }

        double axisY = botTop + botH;

        // ---------- GPU 3D ----------
        if (hasGpu)
        {
            DevGpuSummary g = r.Gpu!;
            double gTop = botTop + botH + 40, gH = GpuExtra - 64;
            double gMax = Math.Max(20, g.SeriesHud.Max() * 1.15);
            gMax = Math.Ceiling(gMax / 10) * 10;
            double GY(double pct) => gTop + gH - Math.Min(pct, gMax) / gMax * gH;
            // The GPU samples only cover the measure phase: x is seconds since it started, same scale as the panels above
            double GX(double secs) => left + secs / span * plotW;

            Frame(ctx, left, gTop, plotW, gH);
            // Everything above the goal line is a miss: tint it red
            ctx.DrawRectangle(new SolidColorBrush(Color.FromArgb(28, 220, 80, 80)), null, new Rect(left, gTop, plotW, GY(GpuGoalPercent) - gTop));
            RefLine(ctx, left, plotW, GY(GpuGoalPercent), true, Color.FromRgb(220, 80, 80), $"{GpuGoalPercent:0} % goal");
            if (!double.IsNaN(g.DeltaAvg) && g.BaselineSamples > 0)
                RefLine(ctx, left, plotW, GY(g.BaselineAvg), true, Color.FromRgb(150, 150, 150), $"idle {g.BaselineAvg:0.#} %");
            for (int i = 0; i <= 4; i++)
            {
                double v = gMax * i / 4;
                Text(ctx, $"{v:0}", 8, GY(v) - 7, 11, Brushes.Gray);
            }
            Text(ctx, "GPU 3D %", 8, gTop - 20, 11, Brushes.Gray);
            Text(ctx, $"as the viewer HUD shows it: avg {g.HudAvg:0.0} %, max {g.HudMax:0} %", left + 150, gTop - 20, 11, g.HudAvg <= GpuGoalPercent ? Brushes.White : new SolidColorBrush(Color.FromRgb(255, 120, 120)));

            var cardPen = new Pen(new SolidColorBrush(Color.FromRgb(110, 170, 255)), 2);
            for (int i = 1; i < g.SeriesT.Length; i++)
                ctx.DrawLine(cardPen, new Point(GX(g.SeriesT[i - 1]), GY(g.SeriesHud[i - 1])), new Point(GX(g.SeriesT[i]), GY(g.SeriesHud[i])));
            axisY = gTop + gH;
        }

        // time axis
        for (int s = 0; s <= (int)span; s++)
        {
            double x = X(t0 + s);
            ctx.DrawLine(new Pen(Brushes.Gray, 1), new Point(x, axisY), new Point(x, axisY + 4));
            Text(ctx, $"{s}s", x - 6, axisY + 5, 11, Brushes.Gray);
        }
    }

    private static void Frame(DrawingContext ctx, double x, double y, double w, double h) =>
        ctx.DrawRectangle(null, new Pen(new SolidColorBrush(Color.FromRgb(70, 74, 82)), 1), new Rect(x, y, w, h));

    private static void RefLine(DrawingContext ctx, double left, double plotW, double y, bool visible, Color color, string label)
    {
        if (!visible)
            return;
        var pen = new Pen(new SolidColorBrush(color), 1, new DashStyle(new double[] { 4, 4 }, 0));
        ctx.DrawLine(pen, new Point(left, y), new Point(left + plotW, y));
        Text(ctx, label, left + plotW - 150, y - 14, 11, new SolidColorBrush(color));
    }

    private static void Text(DrawingContext ctx, string text, double x, double y, double size, IBrush brush)
    {
        var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Font, size, brush);
        ctx.DrawText(ft, new Point(x, y));
    }
}
