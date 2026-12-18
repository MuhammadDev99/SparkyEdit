namespace SparkyEdit.Dev.Perf;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;

internal sealed record GpuProcSample(int Pid, string Name, int SmPct, int DecPct);

internal sealed record GpuSample(
    double AtMs,
    int GpuIndex,
    string PciBusId,
    int GpuUtilPct,
    int DecUtilPct,
    int EncUtilPct,
    string PState,
    int ClockMhz,
    double PowerW,
    double VramMiB,
    IReadOnlyList<GpuProcSample> Processes);

/// <summary>
/// Polls <c>nvidia-smi</c> in the background while <see cref="PerfRecorder"/> is recording to capture GPU 3D/SM %,
/// NVDEC %, power/clocks, and per-process SM % (<c>SparkyEdit</c>, <c>Xwayland</c>, etc.).
/// Gracefully disables itself if <c>nvidia-smi</c> is unavailable.
/// </summary>
internal sealed class PerfGpuSampler : IDisposable
{
    private readonly long _startTicks;
    private readonly List<GpuSample> _samples = new();
    private readonly object _lock = new();
    private Thread? _thread;
    private volatile bool _stop;

    public PerfGpuSampler(long startTicks)
    {
        _startTicks = startTicks;
    }

    public void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "PerfRecorder gpu sampler" };
        _thread.Start();
    }

    public void Stop()
    {
        _stop = true;
        _thread?.Join(2000);
    }

    public List<GpuSample> Snapshot()
    {
        lock (_lock)
            return new List<GpuSample>(_samples);
    }

    public void Dispose() => Stop();

    private void Run()
    {
        PerfRecorder.RegisterOwnThread();
        int selfPid = Environment.ProcessId;

        while (!_stop)
        {
            try
            {
                string? summaryOut = RunNvidiaSmi("--query-gpu=index,pci.bus_id,utilization.gpu,utilization.decoder,utilization.encoder,pstate,clocks.gr,power.draw,memory.used --format=csv,noheader,nounits");
                if (summaryOut == null)
                    return; // nvidia-smi not available

                string? pmonOut = RunNvidiaSmi("pmon -c 1");
                double atMs = (Stopwatch.GetTimestamp() - _startTicks) * 1000.0 / Stopwatch.Frequency;
                List<GpuProcSample> procs = ParsePmon(pmonOut, selfPid);
                List<GpuSample> parsed = ParseSummary(atMs, summaryOut, procs);

                if (parsed.Count > 0)
                {
                    lock (_lock)
                    {
                        foreach (GpuSample s in parsed)
                        {
                            if (_samples.Count < 1000)
                                _samples.Add(s);
                        }
                    }
                }
            }
            catch
            {
                return;
            }

            for (int i = 0; i < 10 && !_stop; i++)
                Thread.Sleep(50);
        }
    }

    private static string? RunNvidiaSmi(string args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "nvidia-smi",
                Arguments = args,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using Process? p = Process.Start(psi);
            if (p == null)
                return null;
            string output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(1500) || p.ExitCode != 0)
                return null;
            return output;
        }
        catch
        {
            return null;
        }
    }

    private static List<GpuSample> ParseSummary(double atMs, string output, List<GpuProcSample> allProcs)
    {
        var list = new List<GpuSample>();
        foreach (string rawLine in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] parts = rawLine.Split(',');
            if (parts.Length < 9)
                continue;
            int idx = ParseInt(parts[0]);
            string pci = parts[1].Trim();
            int util = ParseInt(parts[2]);
            int dec = ParseInt(parts[3]);
            int enc = ParseInt(parts[4]);
            string pstate = parts[5].Trim();
            int clk = ParseInt(parts[6]);
            double power = ParseDouble(parts[7]);
            double vram = ParseDouble(parts[8]);
            list.Add(new GpuSample(atMs, idx, pci, util, dec, enc, pstate, clk, power, vram, allProcs));
        }
        return list;
    }

    private static List<GpuProcSample> ParsePmon(string? output, int selfPid)
    {
        var list = new List<GpuProcSample>();
        if (string.IsNullOrWhiteSpace(output))
            return list;

        foreach (string rawLine in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (rawLine.StartsWith('#'))
                continue;
            string[] cols = rawLine.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            // Expected: gpu pid type sm mem enc dec jpg ofa command...
            if (cols.Length < 8)
                continue;
            int pid = ParseInt(cols[1]);
            int sm = ParseInt(cols[3]);
            int dec = ParseInt(cols[6]);
            string cmd = cols.Length >= 10 ? cols[9] : cols[^1];
            bool keep = pid == selfPid
                || sm > 0
                || dec > 0
                || cmd.Contains("Xwayland", StringComparison.OrdinalIgnoreCase)
                || cmd.Contains("gnome-shell", StringComparison.OrdinalIgnoreCase);
            if (keep && pid > 0)
                list.Add(new GpuProcSample(pid, cmd, sm, dec));
        }
        return list;
    }

    private static int ParseInt(string s) =>
        int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : 0;

    private static double ParseDouble(string s) =>
        double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : 0.0;
}
