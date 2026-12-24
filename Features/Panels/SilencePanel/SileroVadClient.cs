namespace SparkyEdit.SilencePanel;

using Newtonsoft.Json.Linq;
using SparkyEdit.AiModels;
using SparkyEdit.Features;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Runs <c>silero_vad_runner.py</c> (Silero VAD + 1ms waveform RMS tail refinement) on CPU.
/// Zero GPU VRAM usage and ~100x faster than realtime.
/// </summary>
internal static class SileroVadClient
{
    private static readonly object Gate = new();
    private static bool _checked;
    private static string? _cachedPython;

    public static bool IsAvailable => FindPython() != null;

    public static void ResetCache()
    {
        lock (Gate)
        {
            _checked = false;
            _cachedPython = null;
        }
    }

    public static string? FindPython()
    {
        lock (Gate)
        {
            if (_checked)
                return _cachedPython;

            var candidates = new List<string>();

            // 1. Managed AI venvs (if user installed CrisperWhisper or Transcribe)
            foreach (string pkg in new[] { AiPackageId.Verbatim, AiPackageId.Transcribe })
            {
                if (AiInstallService.Instance.TryGetInstalled(pkg, out string? py, out _) && !string.IsNullOrEmpty(py))
                    candidates.Add(py);
            }

            // 2. Local crisper_test venv fallback
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(home))
            {
                candidates.Add(Path.Combine(home, ".cache", "crisper_test", ".venv", "bin", "python"));
                candidates.Add(Path.Combine(home, ".cache", "crisper_test", ".venv", "Scripts", "python.exe"));
            }

            // 3. System python
            candidates.Add("python3");
            candidates.Add("python");

            foreach (string py in candidates.Distinct(StringComparer.Ordinal))
            {
                if (CanImportSilero(py))
                {
                    _cachedPython = py;
                    break;
                }
            }

            _checked = true;
            return _cachedPython;
        }
    }

    private static bool CanImportSilero(string pythonExe)
    {
        if (Path.IsPathRooted(pythonExe) && !File.Exists(pythonExe))
            return false;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = pythonExe,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("import silero_vad, torch, numpy");
            AiInstallService.ApplyCleanPythonEnv(psi);

            using Process? p = Process.Start(psi);
            if (p == null)
                return false;
            if (!p.WaitForExit(10_000))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return false;
            }
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static string? FindScript()
    {
        string[] paths =
        [
            Path.Combine(AppContext.BaseDirectory, "Features", "Panels", "SilencePanel", "silero_vad_runner.py"),
            Path.Combine(AppContext.BaseDirectory, "silero_vad_runner.py"),
            Path.Combine(Directory.GetCurrentDirectory(), "Features", "Panels", "SilencePanel", "silero_vad_runner.py"),
        ];
        return paths.FirstOrDefault(File.Exists);
    }

    public static async Task<(bool Ok, List<SpeechWord> Islands, string? Error)> DetectIslandsAsync(
        string wavPath, double startSec, double durationSec, CancellationToken ct, int minSilenceMs = 150)
    {
        string? python = await Task.Run(FindPython, ct);
        if (python == null)
            return (false, [], "silero-vad is not installed in any detected Python environment (run: pip install silero-vad).");

        string? script = FindScript();
        if (script == null)
            return (false, [], "silero_vad_runner.py was not found.");

        var psi = new ProcessStartInfo
        {
            FileName = python,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add(script);
        psi.ArgumentList.Add("--wav");
        psi.ArgumentList.Add(wavPath);
        psi.ArgumentList.Add("--start");
        psi.ArgumentList.Add(startSec.ToString("0.######", CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("--duration");
        psi.ArgumentList.Add(durationSec.ToString("0.######", CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("--threshold");
        psi.ArgumentList.Add("0.5");
        psi.ArgumentList.Add("--min-silence-ms");
        psi.ArgumentList.Add(Math.Max(50, minSilenceMs).ToString(CultureInfo.InvariantCulture));
        AiInstallService.ApplyCleanPythonEnv(psi);

        using var proc = Process.Start(psi);
        if (proc == null)
            return (false, [], "Failed to launch silero_vad_runner.py.");

        using var reg = ct.Register(() =>
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
        });

        Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        Task<string> stderrTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        ct.ThrowIfCancellationRequested();

        string stdout = (await stdoutTask).Trim();
        string stderr = (await stderrTask).Trim();

        // Parse last non-empty JSON line (in case torch prints a warning line first)
        string? jsonLine = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .LastOrDefault(l => l.StartsWith('{') && l.EndsWith('}'));

        if (jsonLine == null)
        {
            string msg = string.IsNullOrEmpty(stderr) ? "Silero VAD returned no output." : stderr;
            return (false, [], msg.Length > 300 ? msg[..300] : msg);
        }

        try
        {
            JObject obj = JObject.Parse(jsonLine);
            if (!(obj.Value<bool?>("ok") ?? false))
                return (false, [], obj.Value<string>("error") ?? "Silero VAD failed.");

            var islands = new List<SpeechWord>();
            if (obj["islands"] is JArray arr)
            {
                foreach (JToken tok in arr)
                {
                    if (tok is JArray { Count: 2 } pair)
                    {
                        double s = (double)pair[0];
                        double e = (double)pair[1];
                        if (e > s)
                            islands.Add(new SpeechWord("[speech]", s, e));
                    }
                }
            }
            return (true, islands, null);
        }
        catch (Exception ex)
        {
            return (false, [], "Failed to parse Silero VAD output: " + ex.Message);
        }
    }
}
