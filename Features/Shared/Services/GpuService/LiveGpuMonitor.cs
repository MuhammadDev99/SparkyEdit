namespace SparkyEdit.Features;

using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading;

/// <summary>
/// Lightweight background poller for NVIDIA GPU 3D / Compute and NVDEC utilization,
/// active only while the Viewer performance overlay is visible.
/// </summary>
internal static class LiveGpuMonitor
{
    private static readonly object s_gate = new();
    private static string s_summary = string.Empty;
    private static Thread? s_thread;
    private static volatile bool s_active;
    private static volatile bool s_unavailable;

    public static string Summary => Volatile.Read(ref s_summary);

    public static void SetActive(bool active)
    {
        if (s_unavailable)
            return;

        lock (s_gate)
        {
            if (active == s_active)
                return;
            s_active = active;
            if (active && s_thread == null)
            {
                s_thread = new Thread(Run) { IsBackground = true, Name = "SparkyEdit live GPU monitor" };
                s_thread.Start();
            }
            else if (!active)
            {
                Volatile.Write(ref s_summary, string.Empty);
            }
        }
    }

    private static void Run()
    {
        while (s_active && !s_unavailable)
        {
            string? output = QueryNvidiaSmi();
            if (output == null)
            {
                s_unavailable = true;
                Volatile.Write(ref s_summary, string.Empty);
                break;
            }

            string parsed = ParseBestGpu(output);
            if (!string.IsNullOrEmpty(parsed))
                Volatile.Write(ref s_summary, parsed);

            for (int i = 0; i < 10 && s_active && !s_unavailable; i++)
                Thread.Sleep(50);
        }

        lock (s_gate)
        {
            s_thread = null;
            if (!s_active)
                Volatile.Write(ref s_summary, string.Empty);
        }
    }

    private static string? QueryNvidiaSmi()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "nvidia-smi",
                Arguments = "--query-gpu=pci.bus_id,utilization.gpu,utilization.decoder,memory.used,clocks.gr,clocks.max.gr --format=csv,noheader,nounits",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using Process? p = Process.Start(psi);
            if (p == null)
                return null;
            string output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(1000) || p.ExitCode != 0)
                return null;
            return output;
        }
        catch
        {
            return null;
        }
    }

    private static string ParseBestGpu(string output)
    {
        string? wantSlot = Environment.GetEnvironmentVariable("SPARKYEDIT_VK_PCI_SLOT");
        double bestVram = -1.0;
        int bestUtil = 0;
        int bestDec = 0;
        bool found = false;

        foreach (string rawLine in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] parts = rawLine.Split(',');
            if (parts.Length < 6)
                continue;

            string pci = parts[0].Trim();
            int util = int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int u) ? u : 0;
            int dec = int.TryParse(parts[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int d) ? d : 0;
            double vram = double.TryParse(parts[3].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : 0.0;
            int curClk = int.TryParse(parts[4].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int c) ? c : 0;
            int maxClk = int.TryParse(parts[5].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int m) ? m : 0;
            int normUtil = maxClk > 0 && curClk > 0
                ? Math.Clamp((int)Math.Round(util * (curClk / (double)maxClk)), 0, 100)
                : util;

            if (!string.IsNullOrWhiteSpace(wantSlot) && pci.Contains(wantSlot.Trim(), StringComparison.OrdinalIgnoreCase))
                return $"GPU 3D {normUtil}%  NVDEC {dec}%";

            if (!found || vram > bestVram)
            {
                found = true;
                bestVram = vram;
                bestUtil = normUtil;
                bestDec = dec;
            }
        }

        return found ? $"GPU 3D {bestUtil}%  NVDEC {bestDec}%" : string.Empty;
    }
}
