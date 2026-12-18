namespace SparkyEdit.Dev;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;

/// <summary>
/// What the GPU did. "Util" is nvidia-smi's utilization.gpu of the whole card: the share of time any engine was busy, whoever's work it was (the desktop
/// compositor included). The viewer's HUD shows it as "GPU 3D" after scaling it by clock / max clock (<see cref="HudAvg"/>). Baseline is the same number
/// measured before the test started to scrub, with SparkyEdit open and idle, so the part that scrubbing adds is <see cref="DeltaAvg"/>.
/// ProcSm is SparkyEdit's own SM share from nvidia-smi pmon (one sample per second), so the compositor and other programs are not in it.
/// </summary>
internal sealed record DevGpuSummary(string Name, int Samples, double UtilAvg, double UtilP95, double UtilMax, double HudAvg, double HudMax,
    double DecoderAvg, double PowerAvgW, int BaselineSamples, double BaselineAvg, double DeltaAvg,
    int ProcSamples, double ProcSmAvg, double ProcSmMax, double ProcDecAvg)
{
    /// <summary>Core (graphics) clock in MHz while the measure phase ran: average, lowest and highest sample, and the card's top clock. The utilization is only comparable between runs at the same clock,
    /// so a run whose card clocked down (or up) shows it here. <see cref="IdleClkAvg"/> is the clock during the idle baseline (0 = no idle samples).</summary>
    public double ClkAvg { get; init; }
    public double ClkMin { get; init; }
    public double ClkMax { get; init; }
    public double ClkTop { get; init; }
    public double IdleClkAvg { get; init; }
    /// <summary>Utilization recomputed as if the core had run at its top clock (util x clock / top clock): the number to compare between runs whose clocks differ. Same as the HUD number, unrounded.</summary>
    public double UtilAtTopClkAvg { get; init; }
    public double[] SeriesClk { get; init; } = Array.Empty<double>();

    /// <summary>Samples of the measure phase for the chart, seconds since the measure phase started: the card's "GPU 3D" as the viewer HUD shows it (utilization scaled by clock / max clock).</summary>
    public double[] SeriesT { get; init; } = Array.Empty<double>();
    public double[] SeriesHud { get; init; } = Array.Empty<double>();
    /// <summary>The raw utilization.gpu of the whole card, same times as <see cref="SeriesT"/>.</summary>
    public double[] SeriesUtil { get; init; } = Array.Empty<double>();
    /// <summary>SparkyEdit's own SM share (pmon, one value per second), seconds since the measure phase started.</summary>
    public double[] ProcT { get; init; } = Array.Empty<double>();
    public double[] ProcSm { get; init; } = Array.Empty<double>();
}

/// <summary>
/// Streams <c>nvidia-smi -lms</c> (one long-lived process, so sampling does not spawn a process per sample and does not disturb the measurement) and
/// <c>nvidia-smi pmon</c>. Every sample is stamped with the seconds since <see cref="Start"/>, so the caller can cut out the idle part (baseline) and the
/// measure phase afterwards. Linux / NVIDIA only: without nvidia-smi <see cref="Start"/> returns false and <see cref="Summarize"/> null.
/// </summary>
internal sealed class DevGpuSampler : IDisposable
{
    private sealed record Row(double T, int Gpu, string Pci, string Name, double Util, double Dec, double Clk, double MaxClk, double MemMiB, double PowerW);

    private readonly object _lock = new();
    private readonly List<Row> _rows = new();
    private readonly List<(double T, int Sm, int Dec)> _proc = new();
    private long _startTicks;
    private Process? _smi;
    private Process? _pmon;
    private Thread? _smiThread;
    private Thread? _pmonThread;
    private bool _started;

    /// <summary>Seconds since <see cref="Start"/>.</summary>
    public double Now => (Stopwatch.GetTimestamp() - _startTicks) / (double)Stopwatch.Frequency;

    public bool Start()
    {
        if (_started)
            return true;
        _startTicks = Stopwatch.GetTimestamp();
        _smi = Launch("--query-gpu=index,pci.bus_id,name,utilization.gpu,utilization.decoder,clocks.gr,clocks.max.gr,memory.used,power.draw --format=csv,noheader,nounits -lms 50");
        if (_smi == null)
            return false;
        _started = true;
        _smiThread = new Thread(() => Pump(_smi, ParseSmi)) { IsBackground = true, Name = "dev gpu sampler" };
        _smiThread.Start();

        // One line per process per second (pmon's smallest delay)
        _pmon = Launch("pmon -s u -d 1");
        if (_pmon != null)
        {
            _pmonThread = new Thread(() => Pump(_pmon, ParsePmon)) { IsBackground = true, Name = "dev gpu pmon" };
            _pmonThread.Start();
        }
        return true;
    }

    private static Process? Launch(string args)
    {
        try
        {
            return Process.Start(new ProcessStartInfo
            {
                FileName = "nvidia-smi",
                Arguments = args,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            });
        }
        catch
        {
            return null; // no nvidia-smi
        }
    }

    private static void Pump(Process process, Action<string> parse)
    {
        try
        {
            string? line;
            while ((line = process.StandardOutput.ReadLine()) != null)
            {
                try { parse(line); } catch { }
            }
        }
        catch
        {
            // killed
        }
    }

    private static double D(string s) => double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : 0;

    private void ParseSmi(string line)
    {
        string[] p = line.Split(',');
        if (p.Length < 9)
            return;
        var row = new Row(Now, (int)D(p[0]), p[1].Trim(), p[2].Trim(), D(p[3]), D(p[4]), D(p[5]), D(p[6]), D(p[7]), D(p[8]));
        lock (_lock)
            _rows.Add(row);
    }

    private void ParsePmon(string line)
    {
        if (line.TrimStart().StartsWith('#'))
            return;
        string[] c = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        // gpu pid type sm mem enc dec jpg ofa command
        if (c.Length < 8 || !int.TryParse(c[1], out int pid) || pid != Environment.ProcessId)
            return;
        double t = Now;
        lock (_lock)
            _proc.Add((t, (int)D(c[3]), (int)D(c[6])));
    }

    /// <summary>Stops the nvidia-smi processes (what was sampled stays available to <see cref="Summarize"/>).</summary>
    public void Stop()
    {
        foreach (Process? p in new[] { _smi, _pmon })
        {
            try { p?.Kill(true); } catch { }
        }
        _smiThread?.Join(1000);
        _pmonThread?.Join(1000);
    }

    /// <summary>
    /// The samples between <paramref name="from"/> and <paramref name="to"/> (seconds since Start), compared with the idle ones between
    /// <paramref name="baseFrom"/> and <paramref name="baseTo"/>. Null when nvidia-smi gave nothing.
    /// </summary>
    public DevGpuSummary? Summarize(double from, double to, double baseFrom, double baseTo)
    {
        List<Row> rows;
        List<(double T, int Sm, int Dec)> proc;
        lock (_lock)
        {
            rows = new List<Row>(_rows);
            proc = new List<(double, int, int)>(_proc);
        }
        if (rows.Count == 0)
            return null;

        // The card the viewer draws on: SPARKYEDIT_VK_PCI_SLOT if set, else the one with the most VRAM in use (same rule as the HUD's LiveGpuMonitor)
        string? wantSlot = Environment.GetEnvironmentVariable("SPARKYEDIT_VK_PCI_SLOT");
        int gpu = rows.GroupBy(r => r.Gpu)
            .OrderByDescending(g => !string.IsNullOrWhiteSpace(wantSlot) && g.First().Pci.Contains(wantSlot!.Trim(), StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(g => g.Max(r => r.MemMiB))
            .First().Key;
        List<Row> card = rows.Where(r => r.Gpu == gpu).ToList();
        List<Row> during = card.Where(r => r.T >= from && r.T <= to).ToList();
        List<Row> idle = card.Where(r => r.T >= baseFrom && r.T <= baseTo).ToList();
        if (during.Count == 0)
            return null;

        double[] util = during.Select(r => r.Util).OrderBy(v => v).ToArray();
        double[] hud = during.Select(r => r.MaxClk > 0 && r.Clk > 0 ? Math.Clamp(Math.Round(r.Util * (r.Clk / r.MaxClk)), 0, 100) : r.Util).ToArray();
        double baseline = idle.Count > 0 ? idle.Average(r => r.Util) : 0;
        List<(double T, int Sm, int Dec)> mine = proc.Where(x => x.T >= from && x.T <= to + 1.0).ToList(); // pmon prints the second that just ended
        return new DevGpuSummary(
            card[0].Name,
            during.Count,
            util.Average(),
            util[Math.Min(util.Length - 1, (int)(util.Length * 0.95))],
            util[^1],
            hud.Average(),
            hud.Max(),
            during.Average(r => r.Dec),
            during.Average(r => r.PowerW),
            idle.Count,
            baseline,
            idle.Count > 0 ? util.Average() - baseline : double.NaN,
            mine.Count,
            mine.Count > 0 ? mine.Average(x => x.Sm) : 0,
            mine.Count > 0 ? mine.Max(x => x.Sm) : 0,
            mine.Count > 0 ? mine.Average(x => x.Dec) : 0)
        {
            ClkAvg = during.Average(r => r.Clk),
            ClkMin = during.Min(r => r.Clk),
            ClkMax = during.Max(r => r.Clk),
            ClkTop = during.Max(r => r.MaxClk),
            IdleClkAvg = idle.Count > 0 ? idle.Average(r => r.Clk) : 0,
            UtilAtTopClkAvg = during.Average(r => r.MaxClk > 0 && r.Clk > 0 ? r.Util * (r.Clk / r.MaxClk) : r.Util),
            SeriesClk = during.Select(r => r.Clk).ToArray(),
            SeriesT = during.Select(r => r.T - from).ToArray(),
            SeriesHud = during.Select(r => r.MaxClk > 0 && r.Clk > 0 ? Math.Clamp(Math.Round(r.Util * (r.Clk / r.MaxClk)), 0, 100) : r.Util).ToArray(),
            SeriesUtil = during.Select(r => r.Util).ToArray(),
            ProcT = mine.Select(x => x.T - from).ToArray(),
            ProcSm = mine.Select(x => (double)x.Sm).ToArray(),
        };
    }

    public void Dispose()
    {
        foreach (Process? p in new[] { _smi, _pmon })
        {
            try { p?.Kill(true); } catch { }
            try { p?.Dispose(); } catch { }
        }
    }
}
