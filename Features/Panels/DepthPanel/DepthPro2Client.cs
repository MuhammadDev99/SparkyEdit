namespace SparkyEdit.DepthPanel;

using SparkyEdit.AiModels;
using SparkyEdit.Features;
using SparkyEdit.TtsPanel;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

internal sealed class DepthAnchorSpec
{
    [JsonPropertyName("file")]
    public required string File { get; init; }

    [JsonPropertyName("start")]
    public int Start { get; init; }

    [JsonPropertyName("end")]
    public int End { get; init; }
}

internal sealed class DepthImageRequest
{
    [JsonPropertyName("op")]
    public string Op => "generate_image";

    [JsonPropertyName("source_path")]
    public required string SourcePath { get; init; }

    [JsonPropertyName("model_id")]
    public required string ModelId { get; init; }

    [JsonPropertyName("process_res")]
    public int ProcessRes { get; init; } = 1280;

    [JsonPropertyName("cache_dir")]
    public required string CacheDir { get; init; }

    [JsonPropertyName("export_gray_path")]
    public string ExportGrayPath { get; init; } = string.Empty;

    [JsonPropertyName("export_vis_path")]
    public string ExportVisPath { get; init; } = string.Empty;

    [JsonPropertyName("preview_path")]
    public string PreviewPath { get; init; } = string.Empty;
}

internal sealed class DepthImageResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; init; }

    [JsonPropertyName("width")]
    public int Width { get; init; }

    [JsonPropertyName("height")]
    public int Height { get; init; }

    [JsonPropertyName("depth_width")]
    public int DepthWidth { get; init; }

    [JsonPropertyName("depth_height")]
    public int DepthHeight { get; init; }

    [JsonPropertyName("disp_low")]
    public double DispLow { get; init; }

    [JsonPropertyName("disp_high")]
    public double DispHigh { get; init; }

    [JsonPropertyName("segment_file")]
    public string SegmentFile { get; init; } = string.Empty;

    [JsonPropertyName("elapsed_sec")]
    public double ElapsedSec { get; init; }

    [JsonPropertyName("error")]
    public string? Error { get; init; }
}

internal sealed class DepthVideoSpanRequest
{
    [JsonPropertyName("op")]
    public string Op => "generate_video_span";

    [JsonPropertyName("source_path")]
    public required string SourcePath { get; init; }

    [JsonPropertyName("model_id")]
    public required string ModelId { get; init; }

    [JsonPropertyName("process_res")]
    public int ProcessRes { get; init; } = 1280;

    [JsonPropertyName("window_size")]
    public int WindowSize { get; init; } = 16;

    [JsonPropertyName("overlap")]
    public int Overlap { get; init; } = 4;

    [JsonPropertyName("start_frame")]
    public int StartFrame { get; init; }

    [JsonPropertyName("end_frame")]
    public int EndFrame { get; init; }

    [JsonPropertyName("cache_dir")]
    public required string CacheDir { get; init; }

    [JsonPropertyName("left_anchor")]
    public DepthAnchorSpec? LeftAnchor { get; init; }

    [JsonPropertyName("right_anchor")]
    public DepthAnchorSpec? RightAnchor { get; init; }
}

internal sealed class DepthVideoSpanResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; init; }

    [JsonPropertyName("width")]
    public int Width { get; init; }

    [JsonPropertyName("height")]
    public int Height { get; init; }

    [JsonPropertyName("fps")]
    public double Fps { get; init; }

    [JsonPropertyName("total_frames")]
    public int TotalFrames { get; init; }

    [JsonPropertyName("depth_width")]
    public int DepthWidth { get; init; }

    [JsonPropertyName("depth_height")]
    public int DepthHeight { get; init; }

    [JsonPropertyName("start_frame")]
    public int StartFrame { get; init; }

    [JsonPropertyName("end_frame")]
    public int EndFrame { get; init; }

    [JsonPropertyName("segment_file")]
    public string SegmentFile { get; init; } = string.Empty;

    [JsonPropertyName("disp_low")]
    public double DispLow { get; init; }

    [JsonPropertyName("disp_high")]
    public double DispHigh { get; init; }

    [JsonPropertyName("elapsed_sec")]
    public double ElapsedSec { get; init; }

    [JsonPropertyName("error")]
    public string? Error { get; init; }
}

internal sealed class DepthExportSegmentSpec
{
    [JsonPropertyName("start")]
    public int Start { get; init; }

    [JsonPropertyName("end")]
    public int End { get; init; }

    [JsonPropertyName("file")]
    public required string File { get; init; }
}

internal sealed class DepthExportRequest
{
    [JsonPropertyName("media_type")]
    public required string MediaType { get; init; }

    [JsonPropertyName("source_path")]
    public required string SourcePath { get; init; }

    [JsonPropertyName("segments")]
    public required List<DepthExportSegmentSpec> Segments { get; init; }

    [JsonPropertyName("start_frame")]
    public int StartFrame { get; init; }

    [JsonPropertyName("end_frame")]
    public int EndFrame { get; init; }

    [JsonPropertyName("disp_low")]
    public double DispLow { get; init; }

    [JsonPropertyName("disp_high")]
    public double DispHigh { get; init; }

    [JsonPropertyName("export_gray_path")]
    public string ExportGrayPath { get; init; } = string.Empty;

    [JsonPropertyName("export_vis_path")]
    public string ExportVisPath { get; init; } = string.Empty;

    [JsonPropertyName("preview_path")]
    public string PreviewPath { get; init; } = string.Empty;

    [JsonPropertyName("ffmpeg_path")]
    public string? FfmpegPath { get; init; }

    /// <summary>The depth video of a whole source: frames that have no depth yet are written black instead of failing the export.</summary>
    [JsonPropertyName("allow_gaps")]
    public bool AllowGaps { get; init; }
}

internal sealed class DepthExportResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; init; }

    [JsonPropertyName("frames_written")]
    public int FramesWritten { get; init; }

    [JsonPropertyName("width")]
    public int Width { get; init; }

    [JsonPropertyName("height")]
    public int Height { get; init; }

    [JsonPropertyName("fps")]
    public double Fps { get; init; }

    [JsonPropertyName("export_gray_path")]
    public string ExportGrayPath { get; init; } = string.Empty;

    [JsonPropertyName("export_vis_path")]
    public string ExportVisPath { get; init; } = string.Empty;

    [JsonPropertyName("preview_path")]
    public string PreviewPath { get; init; } = string.Empty;

    [JsonPropertyName("error")]
    public string? Error { get; init; }
}

/// <summary>
/// Out-of-process GPU client and CPU-only cached exporter for Depth Pro 2 (<c>depth_worker.py</c>).
/// </summary>
internal static class DepthPro2Client
{
    private static readonly PythonJsonWorker Worker = new(
        "Depth Pro 2",
        "DP2D",
        FindRepoDir,
        () => FindWorkerScript(),
        ConfigureEnv,
        ResolvePythonExe,
        AiPackageId.Depth);

    public static IAiModel Model => Worker;

    public static bool IsWorkerRunning => Worker.IsRunning;

    public static Task<DepthImageResponse> GenerateImageAsync(DepthImageRequest request, CancellationToken ct = default) =>
        Worker.CallAsync(request, err => new DepthImageResponse { Ok = false, Error = err }, ct);

    public static Task<DepthVideoSpanResponse> GenerateVideoSpanAsync(DepthVideoSpanRequest request, CancellationToken ct = default) =>
        Worker.CallAsync(request, err => new DepthVideoSpanResponse { Ok = false, Error = err }, ct);

    public static async Task<DepthExportResponse> ExportCachedAsync(DepthExportRequest request, CancellationToken ct = default)
    {
        string? repoDir = FindRepoDir();
        string? workerScript = FindWorkerScript();
        string? pythonExe = repoDir != null ? ResolvePythonExe(repoDir) : null;

        if (workerScript == null)
            return new DepthExportResponse { Ok = false, Error = "depth_worker.py could not be found." };
        if (string.IsNullOrWhiteSpace(pythonExe) || !File.Exists(pythonExe))
            return new DepthExportResponse { Ok = false, Error = "Depth Pro 2 Python environment could not be found." };

        string reqPath = Path.Combine(AiPanelUi.WorkTempFolder(), $"dp2_export_{Guid.NewGuid():N}.json");
        try
        {
            await File.WriteAllBytesAsync(reqPath, JsonSerializer.SerializeToUtf8Bytes(request), ct).ConfigureAwait(false);

            var psi = new ProcessStartInfo
            {
                FileName = pythonExe,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = repoDir ?? Path.GetDirectoryName(workerScript)!,
            };
            psi.ArgumentList.Add(workerScript);
            psi.ArgumentList.Add("--export");
            psi.ArgumentList.Add(reqPath);
            AiInstallService.ApplyCleanPythonEnv(psi);
            ConfigureEnv(psi);

            using var proc = Process.Start(psi);
            if (proc == null)
                return new DepthExportResponse { Ok = false, Error = $"Failed to launch {pythonExe}" };

            using CancellationTokenRegistration reg = ct.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            });

            Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync();
            Task<string> stderrTask = proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);

            string stdout = (await stdoutTask.ConfigureAwait(false)).Trim();
            string stderr = (await stderrTask.ConfigureAwait(false)).Trim();

            if (!string.IsNullOrEmpty(stdout))
            {
                string[] lines = stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
                for (int i = lines.Length - 1; i >= 0; i--)
                {
                    string line = lines[i].Trim();
                    if (!line.StartsWith('{'))
                        continue;
                    DepthExportResponse? parsed = JsonSerializer.Deserialize<DepthExportResponse>(line);
                    if (parsed != null)
                        return parsed;
                }
            }

            string errMsg = !string.IsNullOrWhiteSpace(stderr)
                ? stderr
                : $"depth_worker --export exited with code {proc.ExitCode}.";
            return new DepthExportResponse { Ok = false, Error = errMsg };
        }
        catch (OperationCanceledException)
        {
            return new DepthExportResponse { Ok = false, Error = "Depth export cancelled." };
        }
        catch (Exception ex)
        {
            return new DepthExportResponse { Ok = false, Error = ex.Message };
        }
        finally
        {
            try
            {
                if (File.Exists(reqPath))
                    File.Delete(reqPath);
            }
            catch { }
        }
    }

    public static string? FindRepoDir()
    {
        string? env = Environment.GetEnvironmentVariable("SPARKY_DEPTHPRO2_DIR");
        if (IsDepthPro2Repo(env))
            return env!.Trim();

        if (AiInstallService.Instance.TryGetInstalled(AiPackageId.Depth, out string managedRepo, out _)
            && IsDepthPro2Repo(managedRepo))
            return managedRepo;

        string bundled = Path.Combine(AppContext.BaseDirectory, "ml-depth-pro-2");
        return IsDepthPro2Repo(bundled) ? bundled : null;
    }

    public static string? ResolvePythonExe(string repoDir)
    {
        string? envPy = Environment.GetEnvironmentVariable("SPARKY_DEPTHPRO2_PYTHON");
        if (!string.IsNullOrWhiteSpace(envPy) && File.Exists(envPy.Trim()))
            return envPy.Trim();

        if (AiInstallService.Instance.TryGetInstalled(AiPackageId.Depth, out string managedRepo, out string managedPy)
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

    public static string? FindFfprobe()
    {
        string bundled = Path.Combine(AppContext.BaseDirectory, "ffmpeg-tools", "ffprobe.exe");
        if (File.Exists(bundled))
            return bundled;
        return FfmpegTools.Find("ffprobe");
    }

    public static bool IsEnvironmentAvailable()
    {
        string? repo = FindRepoDir();
        return repo != null && ResolvePythonExe(repo) != null && FindWorkerScript() != null;
    }

    private static bool IsDepthPro2Repo(string? dir) =>
        !string.IsNullOrWhiteSpace(dir) && Directory.Exists(Path.Combine(dir.Trim(), "src", "depth_pro_2"));

    private static void ConfigureEnv(ProcessStartInfo psi)
    {
        psi.Environment["HF_HUB_DISABLE_SYMLINKS_WARNING"] = "1";
        psi.Environment["CUDA_MODULE_LOADING"] = "LAZY";
        psi.Environment["OPENCV_VIDEOIO_PRIORITY_MSMF"] = "0";
        psi.Environment["OPENCV_FFMPEG_CAPTURE_OPTIONS"] = "hwaccel;none";

        string? torchHome = Environment.GetEnvironmentVariable("SPARKY_DEPTHPRO2_TORCH_HOME");
        if (!string.IsNullOrWhiteSpace(torchHome))
            psi.Environment["TORCH_HOME"] = torchHome.Trim();

        string? hfHome = Environment.GetEnvironmentVariable("SPARKY_DEPTHPRO2_HF_HOME");
        if (!string.IsNullOrWhiteSpace(hfHome))
            psi.Environment["HF_HOME"] = hfHome.Trim();
    }

    private static string? FindWorkerScript([CallerFilePath] string callerPath = "") =>
        PythonJsonWorker.ResolveWorkerScript(Path.Combine("Features", "Panels", "DepthPanel"), "depth_worker.py", callerPath);
}
