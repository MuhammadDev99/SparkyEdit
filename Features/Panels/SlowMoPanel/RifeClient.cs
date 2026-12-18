namespace SparkyEdit.SlowMoPanel;

using SparkyEdit.AiModels;
using SparkyEdit.Features;
using SparkyEdit.TtsPanel;
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

internal sealed class RifeSpanRequest
{
    [JsonPropertyName("op")]
    public string Op => "generate_span";

    [JsonPropertyName("source_path")]
    public required string SourcePath { get; init; }

    [JsonPropertyName("start_frame")]
    public int StartFrame { get; init; }

    [JsonPropertyName("end_frame")]
    public int EndFrame { get; init; }

    [JsonPropertyName("multiplier")]
    public int Multiplier { get; init; } = 4;

    [JsonPropertyName("output_path")]
    public required string OutputPath { get; init; }

    [JsonPropertyName("ffmpeg_path")]
    public string? FfmpegPath { get; init; }

    [JsonPropertyName("ffmpeg_lib_dir")]
    public string? FfmpegLibDir { get; init; }

    [JsonPropertyName("ensemble")]
    public bool Ensemble { get; init; }
}

internal sealed class RifeSpanResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; init; }

    [JsonPropertyName("output_path")]
    public string OutputPath { get; init; } = string.Empty;

    [JsonPropertyName("source_fps")]
    public double SourceFps { get; init; }

    [JsonPropertyName("output_fps")]
    public double OutputFps { get; init; }

    [JsonPropertyName("width")]
    public int Width { get; init; }

    [JsonPropertyName("height")]
    public int Height { get; init; }

    [JsonPropertyName("start_frame")]
    public int StartFrame { get; init; }

    [JsonPropertyName("end_frame")]
    public int EndFrame { get; init; }

    [JsonPropertyName("frames_written")]
    public int FramesWritten { get; init; }

    [JsonPropertyName("elapsed_sec")]
    public double ElapsedSec { get; init; }

    [JsonPropertyName("error")]
    public string? Error { get; init; }
}

/// <summary>
/// Out-of-process persistent GPU client for RIFE v4.6 (<c>rife_worker.py</c>).
/// </summary>
internal static class RifeClient
{
    private static readonly PythonJsonWorker Worker = new(
        "RIFE v4.6",
        "RIFE",
        FindToolDir,
        () => FindWorkerScript(),
        ConfigureEnv,
        ResolvePythonExe,
        AiPackageId.SlowMo);

    public static IAiModel Model => Worker;

    public static bool IsWorkerRunning => Worker.IsRunning;

    public static Task<RifeSpanResponse> GenerateSpanAsync(RifeSpanRequest request, CancellationToken ct = default) =>
        Worker.CallAsync(request, err => new RifeSpanResponse { Ok = false, Error = err }, ct);

    public static string? FindToolDir()
    {
        string? envWeights = Environment.GetEnvironmentVariable("SPARKY_RIFE_WEIGHTS");
        if (!string.IsNullOrWhiteSpace(envWeights) && File.Exists(envWeights.Trim()))
        {
            string? weightsDir = Path.GetDirectoryName(envWeights.Trim());
            string? toolDir = weightsDir != null ? Path.GetDirectoryName(weightsDir) : null;
            if (!string.IsNullOrEmpty(toolDir) && Directory.Exists(toolDir))
                return toolDir;
        }

        return AiInstallService.Instance.TryGetInstalled(AiPackageId.SlowMo, out string managedDir, out _)
            ? managedDir
            : null;
    }

    public static string? ResolvePythonExe(string toolDir)
    {
        string? envPy = Environment.GetEnvironmentVariable("SPARKY_RIFE_PYTHON");
        if (!string.IsNullOrWhiteSpace(envPy) && File.Exists(envPy.Trim()))
            return envPy.Trim();

        if (AiInstallService.Instance.TryGetInstalled(AiPackageId.SlowMo, out string managedDir, out string managedPy)
            && string.Equals(Path.GetFullPath(toolDir), Path.GetFullPath(managedDir), StringComparison.OrdinalIgnoreCase))
            return managedPy;

        string winVenv = Path.Combine(toolDir, ".venv", "Scripts", "python.exe");
        if (File.Exists(winVenv))
            return winVenv;

        string linuxVenv = Path.Combine(toolDir, ".venv", "bin", "python");
        return File.Exists(linuxVenv) ? linuxVenv : null;
    }

    public static string? FindFfmpeg() => FfmpegTools.Find("ffmpeg");

    public static string? FindFfmpegLibDir(string? ffmpegPath) =>
        !OperatingSystem.IsWindows() && !string.IsNullOrWhiteSpace(ffmpegPath) && FfmpegTools.IsBundled(ffmpegPath)
            ? AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)
            : null;

    private static void ConfigureEnv(ProcessStartInfo psi)
    {
        psi.Environment["CUDA_MODULE_LOADING"] = "LAZY";
        psi.Environment["OPENCV_VIDEOIO_PRIORITY_MSMF"] = "0";
        psi.Environment["OPENCV_FFMPEG_CAPTURE_OPTIONS"] = "hwaccel;none";

        if (AiInstallService.Instance.TryGetInstalled(AiPackageId.SlowMo, out string managedDir, out _))
        {
            string weights = Path.Combine(managedDir, "weights", "flownet.pkl");
            if (File.Exists(weights))
                psi.Environment["SPARKY_RIFE_WEIGHTS"] = weights;
        }
    }

    private static string? FindWorkerScript([CallerFilePath] string callerPath = "") =>
        PythonJsonWorker.ResolveWorkerScript(Path.Combine("Features", "Panels", "SlowMoPanel"), "rife_worker.py", callerPath);
}
