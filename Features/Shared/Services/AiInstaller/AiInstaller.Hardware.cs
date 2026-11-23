namespace SparkyEdit.Features;

using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Detects local NVIDIA GPU capabilities, driver version, and VC++ runtime presence in pure C#,
/// and maps each <see cref="AiPackageSpec"/> to a PyTorch wheel index and compatibility badge.
/// </summary>
public static class AiHardwareProbe
{
    public static AiHardwareInfo Initial { get; } = new(
        AiHardwareStatus.Detecting,
        string.Empty,
        0,
        0,
        0,
        HasVcRuntime: CheckVcRuntime(),
        AiComputeProfile.Cpu);

    public static AiHardwareInfo Probe(CancellationToken ct = default)
    {
        bool hasVcRuntime = CheckVcRuntime();
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "nvidia-smi",
                Arguments = "--query-gpu=name,driver_version,memory.total,compute_cap --format=csv,noheader,nounits",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            using Process? proc = Process.Start(psi);
            if (proc == null)
                return CpuOnly(hasVcRuntime);

            string output = string.Empty;
            Task readTask = Task.Run(() => { output = proc.StandardOutput.ReadToEnd(); }, CancellationToken.None);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(3000);

            try
            {
                proc.WaitForExitAsync(timeoutCts.Token).GetAwaiter().GetResult();
                readTask.Wait(500);
            }
            catch
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                return CpuOnly(hasVcRuntime);
            }

            if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(output))
                return CpuOnly(hasVcRuntime);

            string? firstLine = output
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault();
            if (string.IsNullOrWhiteSpace(firstLine))
                return CpuOnly(hasVcRuntime);

            string[] parts = firstLine.Split(',');
            if (parts.Length < 4)
                return CpuOnly(hasVcRuntime);

            string name = parts[0].Trim();
            double.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double driver);
            double.TryParse(parts[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double vramMb);
            double.TryParse(parts[3].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double computeCap);
            double vramGb = vramMb / 1024.0;

            if (driver > 0 && driver < 528)
                return new AiHardwareInfo(AiHardwareStatus.NvidiaDriverOld, name, vramGb, driver, computeCap, hasVcRuntime, AiComputeProfile.Cpu);

            if (computeCap > 0 && computeCap < 7.0)
                return new AiHardwareInfo(AiHardwareStatus.NvidiaPascal, name, vramGb, driver, computeCap, hasVcRuntime, AiComputeProfile.Cu126);

            if ((computeCap >= 12.0 && driver > 0 && driver < 570) || (driver > 0 && driver < 550))
                return new AiHardwareInfo(AiHardwareStatus.NvidiaDriverOld, name, vramGb, driver, computeCap, hasVcRuntime, AiComputeProfile.Cu128);

            return new AiHardwareInfo(AiHardwareStatus.NvidiaReady, name, vramGb, driver, computeCap, hasVcRuntime, AiComputeProfile.Cu128);
        }
        catch
        {
            return CpuOnly(hasVcRuntime);
        }
    }

    public static string PyTorchIndexUrl(AiComputeProfile profile) => profile switch
    {
        AiComputeProfile.Cu128 => "https://download.pytorch.org/whl/cu128",
        AiComputeProfile.Cu126 => "https://download.pytorch.org/whl/cu126",
        _ => "https://download.pytorch.org/whl/cpu",
    };

    public static string ProfileLabel(AiComputeProfile profile) => profile switch
    {
        AiComputeProfile.Cu128 => "CUDA 12.8",
        AiComputeProfile.Cu126 => "CUDA 12.6",
        _ => "CPU",
    };

    public static AiCompatInfo Evaluate(AiPackageSpec spec, AiHardwareInfo hw)
    {
        switch (hw.Status)
        {
            case AiHardwareStatus.Detecting:
                return new AiCompatInfo(AiCompatLevel.Ready, "Checking GPU...", "Detecting local GPU capabilities.", CanInstall: !spec.NvidiaOnly);

            case AiHardwareStatus.NvidiaDriverOld:
            {
                double minDriver = hw.ComputeCap >= 12.0 ? 570 : 550;
                return new AiCompatInfo(
                    AiCompatLevel.Warning,
                    $"Driver {minDriver:0}+ needed",
                    $"NVIDIA driver {hw.DriverVersion:0.##} detected. Update to driver {minDriver:0}+ for reliable GPU acceleration.",
                    CanInstall: true);
            }

            case AiHardwareStatus.NvidiaPascal:
                if (spec.NvidiaOnly && hw.ComputeCap < spec.MinComputeCap)
                {
                    return new AiCompatInfo(
                        AiCompatLevel.Unsupported,
                        "Requires RTX GPU",
                        $"{spec.ModelName} uses Nunchaku Turing/Ampere/Ada/Blackwell kernels (compute {spec.MinComputeCap:0.0}+; detected {hw.ComputeCap:0.0}).",
                        CanInstall: false);
                }
                return new AiCompatInfo(
                    AiCompatLevel.Ready,
                    "CUDA 12.6 Ready",
                    $"Runs accelerated on {hw.GpuName} via CUDA 12.6.",
                    CanInstall: true);

            case AiHardwareStatus.NvidiaReady:
                if (spec.NvidiaOnly && hw.ComputeCap > 0 && hw.ComputeCap + 0.01 < spec.MinComputeCap)
                {
                    return new AiCompatInfo(
                        AiCompatLevel.Unsupported,
                        "Requires RTX GPU",
                        $"{spec.ModelName} requires compute capability {spec.MinComputeCap:0.0}+ (detected {hw.ComputeCap:0.0}).",
                        CanInstall: false);
                }
                if (hw.VramGb > 0 && hw.VramGb + 0.25 < spec.MinVramGb)
                {
                    return new AiCompatInfo(
                        AiCompatLevel.Warning,
                        $"Needs {spec.MinVramGb:0} GB VRAM",
                        $"Detected {hw.VramGb:0.#} GB VRAM on {hw.GpuName}; {spec.MinVramGb:0} GB+ is recommended.",
                        CanInstall: true);
                }
                return new AiCompatInfo(
                    AiCompatLevel.Ready,
                    "GPU Ready",
                    $"Runs accelerated on {hw.GpuName} ({hw.VramGb:0.#} GB VRAM).",
                    CanInstall: true);

            default:
                return spec.NvidiaOnly
                    ? new AiCompatInfo(
                        AiCompatLevel.Unsupported,
                        "Requires NVIDIA GPU",
                        $"{spec.ModelName} uses NVIDIA CUDA kernels and requires an NVIDIA RTX GPU ({spec.MinVramGb:0} GB+ VRAM).",
                        CanInstall: false)
                    : new AiCompatInfo(
                        AiCompatLevel.SlowFallback,
                        "CPU Mode (slower)",
                        "No compatible NVIDIA GPU detected. Runs on CPU at reduced speed.",
                        CanInstall: true);
        }
    }

    private static bool CheckVcRuntime()
    {
        try
        {
            return File.Exists(Path.Combine(Environment.SystemDirectory, "vcruntime140_1.dll"))
                || File.Exists(Path.Combine(Environment.SystemDirectory, "vcruntime140.dll"));
        }
        catch
        {
            return true;
        }
    }

    private static AiHardwareInfo CpuOnly(bool hasVcRuntime) =>
        new(AiHardwareStatus.CpuOnly, string.Empty, 0, 0, 0, hasVcRuntime, AiComputeProfile.Cpu);
}
