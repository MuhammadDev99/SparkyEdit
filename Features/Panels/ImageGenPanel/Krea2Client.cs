namespace SparkyEdit.ImageGenPanel;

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

internal sealed class ImageGenRequest
{
    [JsonPropertyName("prompt")]
    public required string Prompt { get; init; }

    [JsonPropertyName("output_path")]
    public required string OutputPath { get; init; }

    [JsonPropertyName("width")]
    public int Width { get; init; } = 768;

    [JsonPropertyName("height")]
    public int Height { get; init; } = 768;

    [JsonPropertyName("steps")]
    public int Steps { get; init; } = 4;

    [JsonPropertyName("seed")]
    public long Seed { get; init; } = -1;
}

internal sealed class ImageGenResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; init; }

    [JsonPropertyName("output_path")]
    public string OutputPath { get; init; } = string.Empty;

    [JsonPropertyName("width")]
    public int Width { get; init; }

    [JsonPropertyName("height")]
    public int Height { get; init; }

    [JsonPropertyName("steps")]
    public int Steps { get; init; }

    [JsonPropertyName("seed")]
    public long Seed { get; init; }

    [JsonPropertyName("elapsed_sec")]
    public double ElapsedSec { get; init; }

    [JsonPropertyName("error")]
    public string? Error { get; init; }
}

/// <summary>
/// Out-of-process persistent Python client for Krea-2-Turbo (W4A4 Nunchaku).
/// </summary>
internal static class Krea2Client
{
    private static readonly PythonJsonWorker Worker = new(
        "ImageGen",
        "KREA",
        FindVenvDir,
        () => FindWorkerScript(),
        ConfigureEnv,
        ResolvePythonExe,
        AiPackageId.ImageGen);

    public static bool IsRunning => Worker.IsRunning;

    /// <summary>The Krea-2-Turbo model, for the Load / Eject buttons.</summary>
    public static IAiModel Model => Worker;

    public static Task<ImageGenResponse> GenerateAsync(ImageGenRequest request, CancellationToken ct = default) =>
        Worker.CallAsync(request, err => new ImageGenResponse { Ok = false, Error = err }, ct);

    public static string? FindVenvDir()
    {
        string? envPy = Environment.GetEnvironmentVariable("SPARKY_KREA2_PYTHON");
        if (!string.IsNullOrWhiteSpace(envPy) && File.Exists(envPy.Trim()))
        {
            string? scriptsDir = Path.GetDirectoryName(envPy.Trim());
            string? venvDir = scriptsDir != null ? Path.GetDirectoryName(scriptsDir) : null;
            if (venvDir != null && Directory.Exists(venvDir))
                return venvDir;
        }

        return AiInstallService.Instance.TryGetInstalled(AiPackageId.ImageGen, out string managedToolDir, out _)
            ? managedToolDir
            : null;
    }

    public static string? ResolvePythonExe(string workDir)
    {
        string? envPy = Environment.GetEnvironmentVariable("SPARKY_KREA2_PYTHON");
        if (!string.IsNullOrWhiteSpace(envPy) && File.Exists(envPy.Trim()))
            return envPy.Trim();

        string nestedVenv = Path.Combine(workDir, ".venv", "Scripts", "python.exe");
        if (File.Exists(nestedVenv))
            return nestedVenv;

        string directVenv = Path.Combine(workDir, "Scripts", "python.exe");
        return File.Exists(directVenv) ? directVenv : null;
    }

    private static void ConfigureEnv(ProcessStartInfo psi)
    {
        psi.Environment["HF_HUB_DISABLE_SYMLINKS_WARNING"] = "1";
    }

    private static string? FindWorkerScript([CallerFilePath] string callerPath = "") =>
        PythonJsonWorker.ResolveWorkerScript(Path.Combine("Features", "Panels", "ImageGenPanel"), "image_gen_worker.py", callerPath);
}
