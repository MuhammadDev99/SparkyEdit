namespace SparkyEdit.Mcp.Creator;

using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

internal sealed record CodeClipOptions
{
    public required string Language { get; init; } // "python" | "node"
    public required string Code { get; init; }
    public string Name { get; init; } = "CodeClip";
    public int Width { get; init; } = 1280;
    public int Height { get; init; } = 720;
    public int Fps { get; init; } = 24;
    public double Duration { get; init; } = 3.0;
    public string OutputExt { get; init; } = ".mp4";
}

internal sealed record CodeClipResult(string Path, bool CacheHit);

/// <summary>
/// Opt-in (<c>--mcp-allow-code</c>) runner for Python/Node clip-generation scripts.
/// Scripts write their output video/audio to <c>SPARKY_OUT</c>, cached by content hash.
/// </summary>
internal static class CodeClipRunner
{
    public static string OutputFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "SparkyEdit", "MCP CodeClips");

    public static string ComputeHash(CodeClipOptions o)
    {
        string key = $"{o.Language}|{o.Width}x{o.Height}|{o.Fps}|{o.Duration.ToString("0.###", CultureInfo.InvariantCulture)}|{o.OutputExt}\n{o.Code}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return Convert.ToHexString(hash[..16]).ToLowerInvariant();
    }

    public static async Task<CodeClipResult> RunAsync(CodeClipOptions o, CancellationToken ct)
    {
        string lang = o.Language.Trim().ToLowerInvariant();
        if (lang is not ("python" or "node"))
            throw new ArgumentException($"Unsupported language '{o.Language}'. Valid: python, node.");

        string ext = o.OutputExt.StartsWith('.') ? o.OutputExt : "." + o.OutputExt;
        Directory.CreateDirectory(OutputFolder);
        string hash = ComputeHash(o with { Language = lang, OutputExt = ext });
        string outPath = Path.Combine(OutputFolder, $"code_{hash}{ext}");
        if (File.Exists(outPath) && new FileInfo(outPath).Length > 0)
            return new CodeClipResult(outPath, CacheHit: true);

        string exe = lang == "python"
            ? (OperatingSystem.IsWindows() ? "python" : "python3")
            : (Environment.GetEnvironmentVariable("SPARKY_NODE") ?? "node");

        string tmpDir = Path.Combine(Path.GetTempPath(), "sparkyedit-code-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        string scriptPath = Path.Combine(tmpDir, lang == "python" ? "clip.py" : "clip.mjs");
        string tmpOut = Path.Combine(tmpDir, "output" + ext);

        try
        {
            await File.WriteAllTextAsync(scriptPath, o.Code, Encoding.UTF8, ct);
            var psi = new ProcessStartInfo(exe)
            {
                WorkingDirectory = tmpDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add(scriptPath);
            psi.Environment["SPARKY_OUT"] = tmpOut;
            psi.Environment["SPARKY_WIDTH"] = o.Width.ToString(CultureInfo.InvariantCulture);
            psi.Environment["SPARKY_HEIGHT"] = o.Height.ToString(CultureInfo.InvariantCulture);
            psi.Environment["SPARKY_FPS"] = o.Fps.ToString(CultureInfo.InvariantCulture);
            psi.Environment["SPARKY_DURATION"] = o.Duration.ToString("0.###", CultureInfo.InvariantCulture);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(120));

            using Process proc = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {exe}.");
            Task<string> stderrTask = proc.StandardError.ReadToEndAsync(timeout.Token);
            await proc.WaitForExitAsync(timeout.Token);
            string stderr = await stderrTask;
            if (proc.ExitCode != 0)
                throw new InvalidOperationException($"Code clip ({lang}) failed: {stderr.Trim()}");
            if (!File.Exists(tmpOut) || new FileInfo(tmpOut).Length == 0)
                throw new InvalidOperationException("Script exited 0 but did not write a non-empty file to SPARKY_OUT.");

            if (File.Exists(outPath)) File.Delete(outPath);
            File.Move(tmpOut, outPath);
            return new CodeClipResult(outPath, CacheHit: false);
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }
}
