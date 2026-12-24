namespace SparkyEdit.TranscribePanel;

using SparkyEdit.AiModels;
using SparkyEdit.Features;
using SparkyEdit.TtsPanel;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

internal sealed class TranscribeRequest
{
    [JsonPropertyName("audio_path")]
    public required string AudioPath { get; init; }

    [JsonPropertyName("source_start_sec")]
    public double SourceStartSec { get; init; }

    [JsonPropertyName("duration_sec")]
    public double DurationSec { get; init; }

    [JsonPropertyName("language")]
    public string Language { get; init; } = "auto";

    [JsonPropertyName("separate_speakers")]
    public bool SeparateSpeakers { get; init; }
}

internal sealed class TranscribedWord
{
    [JsonPropertyName("word")]
    public string Word { get; init; } = string.Empty;

    [JsonPropertyName("start_sec")]
    public double StartSec { get; init; }

    [JsonPropertyName("end_sec")]
    public double EndSec { get; init; }
}

internal sealed class TranscribedGap
{
    [JsonPropertyName("start_sec")]
    public double StartSec { get; init; }

    [JsonPropertyName("end_sec")]
    public double EndSec { get; init; }

    [JsonPropertyName("sound_sec")]
    public double SoundSec { get; init; }
}

internal sealed class TranscribedSpeaker
{
    [JsonPropertyName("gaps")]
    public List<TranscribedGap> Gaps { get; init; } = [];

    [JsonPropertyName("speaker")]
    public int Speaker { get; init; }

    [JsonPropertyName("language")]
    public string Language { get; init; } = string.Empty;

    [JsonPropertyName("text")]
    public string Text { get; init; } = string.Empty;

    [JsonPropertyName("words")]
    public List<TranscribedWord> Words { get; init; } = [];
}

internal sealed class TranscribeResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; init; }

    [JsonPropertyName("duration_sec")]
    public double DurationSec { get; init; }

    [JsonPropertyName("speakers")]
    public List<TranscribedSpeaker> Speakers { get; init; } = [];

    [JsonPropertyName("error")]
    public string? Error { get; init; }
}

/// <summary>
/// Out-of-process GPU client for Qwen3-ASR-1.7B + Qwen3-ForcedAligner-0.6B + MossFormer2_SS_16K (<c>transcribe_worker.py</c>).
/// Keeps checkpoints resident in VRAM across transcription runs.
/// </summary>
internal static class SpeechTranscribeClient
{
    private static readonly PythonJsonWorker Worker = new(
        "Qwen3-ASR",
        "QASR",
        FindRepoDir,
        () => FindWorkerScript(),
        null,
        ResolvePythonExe,
        AiPackageId.Transcribe);

    // CrisperWhisper: same request / response shape as the Qwen worker, its own venv and process
    private static readonly PythonJsonWorker Verbatim = new(
        "CrisperWhisper",
        "CRSP",
        () => AiInstallService.Instance.TryGetInstalled(AiPackageId.Verbatim, out string repo, out _) ? repo : null,
        () => FindVerbatimScript(),
        null,
        _ => AiInstallService.Instance.TryGetInstalled(AiPackageId.Verbatim, out _, out string py) ? py : null,
        AiPackageId.Verbatim);

    public static Task<TranscribeResponse> TranscribeVerbatimAsync(TranscribeRequest request, CancellationToken ct = default) =>
        SpeechTranscriptCache.GetAsync("crisper", request,
            (r, c) => Verbatim.CallAsync(r, err => new TranscribeResponse { Ok = false, Error = err }, c), ct);

    private static string? FindVerbatimScript([CallerFilePath] string callerPath = "") =>
        PythonJsonWorker.ResolveWorkerScript(Path.Combine("Features", "Panels", "TranscribePanel"), "crisper_worker.py", callerPath);

    public static bool IsWorkerRunning => Worker.IsRunning;
    public static bool IsVerbatimRunning => Verbatim.IsRunning;

    /// <summary>Forwards stderr progress/log lines from both Qwen3-ASR and CrisperWhisper workers.</summary>
    public static event Action<string>? ProgressLog
    {
        add { Worker.OutputLine += value; Verbatim.OutputLine += value; }
        remove { Worker.OutputLine -= value; Verbatim.OutputLine -= value; }
    }

    /// <summary>The Qwen3-ASR + ForcedAligner model (MossFormer2 loads inside the same process when speaker separation is first used), for the Load / Eject buttons.</summary>
    public static IAiModel Model => Worker;

    public static Task<TranscribeResponse> TranscribeAsync(TranscribeRequest request, CancellationToken ct = default) =>
        SpeechTranscriptCache.GetAsync("qwen", request,
            (r, c) => Worker.CallAsync(r, err => new TranscribeResponse { Ok = false, Error = err }, c), ct);

    public static string? FindRepoDir()
    {
        string? env = Environment.GetEnvironmentVariable("SPARKY_STT_DIR");
        if (!string.IsNullOrWhiteSpace(env))
        {
            string trimmed = env.Trim();
            if (Directory.Exists(Path.Combine(trimmed, "checkpoints", "Qwen3-ASR-1.7B")))
                return trimmed;
        }

        if (AiInstallService.Instance.TryGetInstalled(AiPackageId.Transcribe, out string managedRepo, out _)
            && Directory.Exists(Path.Combine(managedRepo, "checkpoints", "Qwen3-ASR-1.7B")))
            return managedRepo;

        string bundled = Path.Combine(AppContext.BaseDirectory, "SpeechToText");
        return Directory.Exists(Path.Combine(bundled, "checkpoints", "Qwen3-ASR-1.7B")) ? bundled : null;
    }

    public static string? ResolvePythonExe(string repoDir)
    {
        string? envPy = Environment.GetEnvironmentVariable("SPARKY_STT_PYTHON");
        if (!string.IsNullOrWhiteSpace(envPy) && File.Exists(envPy.Trim()))
            return envPy.Trim();

        if (AiInstallService.Instance.TryGetInstalled(AiPackageId.Transcribe, out string managedRepo, out string managedPy)
            && string.Equals(Path.GetFullPath(repoDir), Path.GetFullPath(managedRepo), StringComparison.OrdinalIgnoreCase))
            return managedPy;

        string venvPy = Path.Combine(repoDir, ".venv", "Scripts", "python.exe");
        return File.Exists(venvPy) ? venvPy : null;
    }

    private static string? FindWorkerScript([CallerFilePath] string callerPath = "") =>
        PythonJsonWorker.ResolveWorkerScript(Path.Combine("Features", "Panels", "TranscribePanel"), "transcribe_worker.py", callerPath);
}
