namespace SparkyEdit.VocalIsolatorPanel;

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

internal sealed class VocalIsolatorRequest
{
    [JsonPropertyName("audio_path")]
    public required string AudioPath { get; init; }

    [JsonPropertyName("vocals_path")]
    public required string VocalsPath { get; init; }

    [JsonPropertyName("noise_path")]
    public required string NoisePath { get; init; }

    [JsonPropertyName("source_start_sec")]
    public double SourceStartSec { get; init; }

    [JsonPropertyName("duration_sec")]
    public double DurationSec { get; init; }

    [JsonPropertyName("chunk_seconds")]
    public double ChunkSeconds { get; init; } = 8.0;

    [JsonPropertyName("overlap_seconds")]
    public double OverlapSeconds { get; init; } = 2.0;

    [JsonPropertyName("ffmpeg_path")]
    public string? FfmpegPath { get; init; }
}

internal sealed class VocalIsolatorResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; init; }

    [JsonPropertyName("vocals_path")]
    public string VocalsPath { get; init; } = string.Empty;

    [JsonPropertyName("noise_path")]
    public string NoisePath { get; init; } = string.Empty;

    [JsonPropertyName("duration_sec")]
    public double DurationSec { get; init; }

    [JsonPropertyName("sample_rate")]
    public int SampleRate { get; init; }

    [JsonPropertyName("elapsed_sec")]
    public double ElapsedSec { get; init; }

    [JsonPropertyName("peak_vram_mb")]
    public double PeakVramMb { get; init; }

    [JsonPropertyName("error")]
    public string? Error { get; init; }
}

/// <summary>
/// Out-of-process GPU client for Inworld Voice Isolator (<c>vocal_isolator_worker.py</c>).
/// Keeps the checkpoint loaded in VRAM across requests and integrates with <see cref="AiModelManager"/>.
/// </summary>
internal static class VocalIsolatorClient
{
    private static readonly PythonJsonWorker Worker = new(
        "Inworld Voice Isolator",
        "VISO",
        FindRepoDir,
        () => FindWorkerScript(),
        ConfigureEnv,
        ResolvePythonExe,
        AiPackageId.VocalIsolator);

    public static IAiModel Model => Worker;

    public static bool IsWorkerRunning => Worker.IsRunning;

    public static Task<VocalIsolatorResponse> IsolateAsync(VocalIsolatorRequest request, CancellationToken ct = default) =>
        Worker.CallAsync(request, err => new VocalIsolatorResponse { Ok = false, Error = err }, ct, abortProcessOnCancel: true);

    public static string? FindRepoDir()
    {
        string? env = Environment.GetEnvironmentVariable("SPARKY_VOICE_ISOLATOR_DIR");
        if (IsVoiceIsolatorRepo(env))
            return env!.Trim();
        if (!string.IsNullOrWhiteSpace(env))
        {
            string nested = Path.Combine(env.Trim(), "voice-isolator");
            if (IsVoiceIsolatorRepo(nested))
                return nested;
        }

        if (AiInstallService.Instance.TryGetInstalled(AiPackageId.VocalIsolator, out string managedRepo, out _)
            && IsVoiceIsolatorRepo(managedRepo))
            return managedRepo;

        string bundled = Path.Combine(AppContext.BaseDirectory, "voice-isolator");
        return IsVoiceIsolatorRepo(bundled) ? bundled : null;
    }

    public static string? ResolvePythonExe(string repoDir)
    {
        string? envPy = Environment.GetEnvironmentVariable("SPARKY_VOICE_ISOLATOR_PYTHON");
        if (!string.IsNullOrWhiteSpace(envPy) && File.Exists(envPy.Trim()))
            return envPy.Trim();

        if (AiInstallService.Instance.TryGetInstalled(AiPackageId.VocalIsolator, out string managedRepo, out string managedPy)
            && string.Equals(Path.GetFullPath(repoDir), Path.GetFullPath(managedRepo), StringComparison.OrdinalIgnoreCase))
            return managedPy;

        string repoVenv = Path.Combine(repoDir, ".venv", "Scripts", "python.exe");
        if (File.Exists(repoVenv))
            return repoVenv;

        string? parentDir = Path.GetDirectoryName(repoDir);
        if (!string.IsNullOrEmpty(parentDir))
        {
            string parentVenv = Path.Combine(parentDir, ".venv", "Scripts", "python.exe");
            if (File.Exists(parentVenv))
                return parentVenv;
        }

        return null;
    }

    public static string? FindFfmpeg()
    {
        string bundled = Path.Combine(AppContext.BaseDirectory, "ffmpeg-tools", "ffmpeg.exe");
        if (File.Exists(bundled))
            return bundled;
        return FfmpegTools.Find("ffmpeg");
    }

    public static bool IsEnvironmentAvailable()
    {
        string? repo = FindRepoDir();
        return repo != null && ResolvePythonExe(repo) != null && FindWorkerScript() != null;
    }

    private static bool IsVoiceIsolatorRepo(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir))
            return false;
        string trimmed = dir.Trim();
        return Directory.Exists(Path.Combine(trimmed, "src", "inworld", "voice_isolation"))
            || File.Exists(Path.Combine(trimmed, "pyproject.toml"));
    }

    private static void ConfigureEnv(ProcessStartInfo psi)
    {
        psi.Environment["HF_HUB_DISABLE_SYMLINKS_WARNING"] = "1";
        psi.Environment["CUDA_MODULE_LOADING"] = "LAZY";

        string? hfHome = Environment.GetEnvironmentVariable("SPARKY_VOICE_ISOLATOR_HF_HOME");
        if (!string.IsNullOrWhiteSpace(hfHome))
            psi.Environment["HF_HOME"] = hfHome.Trim();
    }

    private static string? FindWorkerScript([CallerFilePath] string callerPath = "") =>
        PythonJsonWorker.ResolveWorkerScript(Path.Combine("Features", "Panels", "VocalIsolatorPanel"), "vocal_isolator_worker.py", callerPath);
}
