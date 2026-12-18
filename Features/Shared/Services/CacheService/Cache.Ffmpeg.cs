namespace SparkyEdit.Features;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Runs the ffmpeg / ffprobe executables. Every call has no stdin, a stall watchdog (long jobs) or a timeout (short jobs), and its
/// stderr tail is kept for diagnostics. Cancelling the token kills the process tree. The tools are looked for next to SparkyEdit
/// first, then on PATH.
/// </summary>
internal static class FfmpegTools
{
    public const int StallTimeoutSec = 900; // kill an ffmpeg that produced no output at all for this long
    public const int QuickTimeoutSec = 300; // posters, single images
    public const int ProbeTimeoutSec = 60;

    private static readonly ConcurrentDictionary<string, string> Found = new();

    /// <summary>Full path of "ffmpeg" / "ffprobe", or null when it is neither next to SparkyEdit nor on PATH.</summary>
    public static string? Find(string tool)
    {
        if (Found.TryGetValue(tool, out string? known) && File.Exists(known))
            return known;

        string[] names = OperatingSystem.IsWindows() ? new[] { tool + ".exe", tool + ".cmd", tool + ".bat" } : new[] { tool };

        foreach (string name in names)
        {
            string bundledTools = Path.Combine(AppContext.BaseDirectory, "ffmpeg-tools", name);
            if (File.Exists(bundledTools))
                return Found[tool] = bundledTools;

            string candidate = Path.Combine(AppContext.BaseDirectory, name);
            if (File.Exists(candidate))
                return Found[tool] = candidate;
        }

        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (string name in names)
            {
                try
                {
                    string candidate = Path.Combine(dir.Trim('"'), name);
                    if (File.Exists(candidate))
                        return Found[tool] = candidate;
                }
                catch (ArgumentException)
                {
                    // a malformed PATH entry
                }
            }
        }
        return null;
    }

    /// <summary>True when <paramref name="exe"/> is one of the tools that ship with SparkyEdit (they need SparkyEdit's own FFmpeg libraries, a system ffmpeg must not get them).</summary>
    public static bool IsBundled(string exe)
    {
        try
        {
            string baseDir = Path.GetFullPath(AppContext.BaseDirectory);
            return Path.GetFullPath(exe).StartsWith(baseDir, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>The first "ffmpeg" / "ffprobe" on PATH that is not the bundled one, or null. A different build can have an encoder the bundled one cannot use (an NVENC API newer than the user's driver, for example).</summary>
    public static string? FindOnPath(string tool)
    {
        string[] names = OperatingSystem.IsWindows() ? new[] { tool + ".exe" } : new[] { tool };
        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (string name in names)
            {
                try
                {
                    string candidate = Path.Combine(dir.Trim('"'), name);
                    if (File.Exists(candidate) && !IsBundled(candidate))
                        return candidate;
                }
                catch (ArgumentException)
                {
                    // a malformed PATH entry
                }
            }
        }
        return null;
    }

    /// <summary>The first of ffmpeg / ffprobe that cannot be found, or null when both can.</summary>
    public static string? MissingTool() => Find("ffmpeg") == null ? "ffmpeg" : Find("ffprobe") == null ? "ffprobe" : null;

    /// <param name="exe">A specific executable to run instead of the one <see cref="Find"/> picks (the encoder the GPU probe proved works).</param>
    public static ProcessStartInfo CreateStartInfo(string tool, IEnumerable<string> args, bool binaryStdout = false, string? exe = null)
    {
        string fileName = exe ?? Find(tool) ?? tool;
        var info = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (!binaryStdout)
            info.StandardOutputEncoding = Encoding.UTF8;
        if (!OperatingSystem.IsWindows() && IsBundled(fileName))
        {
            // only the bundled tools use SparkyEdit's FFmpeg libraries; a system ffmpeg has its own and would break with ours
            string baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            string existing = Environment.GetEnvironmentVariable("LD_LIBRARY_PATH") ?? string.Empty;
            info.Environment["LD_LIBRARY_PATH"] = string.IsNullOrEmpty(existing)
                ? baseDir
                : baseDir + Path.PathSeparator + existing;
        }
        foreach (string a in args)
            info.ArgumentList.Add(a);
        return info;
    }

    public static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // already gone
        }
    }

    /// <summary>Drains stderr (so the pipe can never fill up) and keeps the last lines.</summary>
    public sealed class StderrTail
    {
        private readonly Queue<string> _lines = new();
        private readonly Task _reader;
        private long _lastActivity = Stopwatch.GetTimestamp();

        public StderrTail(StreamReader stream) => _reader = ReadAsync(stream);

        public long LastActivityTimestamp => Interlocked.Read(ref _lastActivity);

        private async Task ReadAsync(StreamReader stream)
        {
            try
            {
                while (await stream.ReadLineAsync() is { } raw)
                {
                    string line = raw.TrimEnd();
                    if (line.Length > 0)
                    {
                        lock (_lines)
                        {
                            _lines.Enqueue(line);
                            while (_lines.Count > 30)
                                _lines.Dequeue();
                        }
                    }
                    Interlocked.Exchange(ref _lastActivity, Stopwatch.GetTimestamp());
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                // the process was killed
            }
        }

        public string Text()
        {
            _reader.Wait(TimeSpan.FromSeconds(2));
            string joined;
            lock (_lines)
                joined = string.Join(" | ", _lines);
            return joined.Length > 700 ? joined[^700..] : joined;
        }
    }

    /// <summary>
    /// Runs ffmpeg with progress (0-99 while running, 100 on success). Returns the success flag and the stderr tail.
    /// Cancelling <paramref name="ct"/> kills ffmpeg and throws <see cref="OperationCanceledException"/>.
    /// </summary>
    public static async Task<(bool Ok, string Message)> RunAsync(
        IReadOnlyList<string> args, double totalDuration, Action<int>? onProgress, CancellationToken ct)
    {
        var full = new List<string> { "-hide_banner", "-nostdin", "-nostats", "-progress", "pipe:1" };
        full.AddRange(args);

        using var process = new Process { StartInfo = CreateStartInfo("ffmpeg", full) };
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return (false, $"could not start ffmpeg: {ex.Message}");
        }

        var tail = new StderrTail(process.StandardError);
        long lastStdout = Stopwatch.GetTimestamp();
        bool stalled = false;
        using var done = new CancellationTokenSource();

        using var killOnCancel = ct.Register(() => Kill(process));

        Task watchdog = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    await Task.Delay(5000, done.Token);
                    long last = Math.Max(Interlocked.Read(ref lastStdout), tail.LastActivityTimestamp);
                    if (Stopwatch.GetElapsedTime(last).TotalSeconds > StallTimeoutSec)
                    {
                        stalled = true;
                        Kill(process);
                        return;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // the job ended
            }
        });

        int lastPct = -1;
        try
        {
            while (await process.StandardOutput.ReadLineAsync() is { } raw)
            {
                Interlocked.Exchange(ref lastStdout, Stopwatch.GetTimestamp());
                string line = raw.Trim();
                if (line.StartsWith("out_time_us=", StringComparison.Ordinal) && totalDuration > 0 && onProgress != null)
                {
                    string val = line["out_time_us=".Length..].Trim();
                    if (long.TryParse(val, NumberStyles.None, CultureInfo.InvariantCulture, out long micro))
                    {
                        int pct = Math.Min(99, Math.Max(0, (int)(micro / 1_000_000.0 / totalDuration * 100)));
                        if (pct != lastPct)
                        {
                            lastPct = pct;
                            onProgress(pct);
                        }
                    }
                }
            }
            await process.WaitForExitAsync(CancellationToken.None);
        }
        finally
        {
            done.Cancel();
            Kill(process);
            await watchdog;
        }

        ct.ThrowIfCancellationRequested();

        bool ok = process.ExitCode == 0 && !stalled;
        string msg = tail.Text();
        if (stalled)
            msg = $"ffmpeg stalled for {StallTimeoutSec}s and was stopped. {msg}";
        if (ok)
            onProgress?.Invoke(100);
        return (ok, msg);
    }

    /// <summary>Short ffmpeg job without progress (posters, single images). Output is thrown away; stderr is returned on failure.</summary>
    public static async Task<(bool Ok, string Message)> RunQuickAsync(
        IReadOnlyList<string> args, CancellationToken ct, int timeoutSec = QuickTimeoutSec)
    {
        var full = new List<string> { "-hide_banner", "-nostdin", "-v", "error" };
        full.AddRange(args);

        using var process = new Process { StartInfo = CreateStartInfo("ffmpeg", full) };
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return (false, $"could not start ffmpeg: {ex.Message}");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
        using var killOnCancel = timeout.Token.Register(() => Kill(process));

        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(CancellationToken.None);
            await Task.WhenAll(stdout, stderr);
        }
        finally
        {
            Kill(process);
        }

        ct.ThrowIfCancellationRequested();
        if (timeout.IsCancellationRequested)
            return (false, $"timed out after {timeoutSec}s");

        string text = string.Join(' ', (await stderr).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (text.Length > 500)
            text = text[^500..];
        return (process.ExitCode == 0, text);
    }

    /// <summary>Runs ffprobe and returns its output text, or null when it failed or timed out.</summary>
    private static async Task<string?> ProbeTextAsync(IReadOnlyList<string> args, CancellationToken ct, Action<string>? failed = null)
    {
        using var process = new Process { StartInfo = CreateStartInfo("ffprobe", args) };
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            failed?.Invoke($"could not start '{process.StartInfo.FileName}': {ex.Message}");
            return null;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(ProbeTimeoutSec));
        using var killOnCancel = timeout.Token.Register(() => Kill(process));

        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(CancellationToken.None);
            await Task.WhenAll(stdout, stderr);
        }
        finally
        {
            Kill(process);
        }

        ct.ThrowIfCancellationRequested();
        if (timeout.IsCancellationRequested)
        {
            failed?.Invoke($"'{process.StartInfo.FileName}' timed out after {ProbeTimeoutSec}s");
            return null;
        }
        if (process.ExitCode != 0)
        {
            string err = string.Join(' ', (await stderr).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (err.Length > 300)
                err = err[..300];
            failed?.Invoke($"'{process.StartInfo.FileName}' exited with code {process.ExitCode} {err}".TrimEnd());
            return null;
        }
        return await stdout;
    }

    /// <summary>All streams and the container of a file as ffprobe reports them, or null when it cannot be read.</summary>
    public static async Task<JsonNode?> ProbeAsync(string path, CancellationToken ct, Action<string>? failed = null)
    {
        string? text = await ProbeTextAsync(new[] { "-v", "error", "-show_streams", "-show_format", "-of", "json", path }, ct, failed);
        if (string.IsNullOrWhiteSpace(text))
        {
            if (text != null)
                failed?.Invoke("ffprobe printed nothing");
            return null;
        }
        try
        {
            return JsonNode.Parse(text);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>Runs ffprobe with these arguments and returns what it printed, or null when it failed or timed out.</summary>
    public static Task<string?> ProbeRawAsync(IReadOnlyList<string> args, CancellationToken ct) => ProbeTextAsync(args, ct);

    /// <summary>Container duration in seconds, 0 when unknown.</summary>
    public static async Task<double> ProbeDurationAsync(string path, CancellationToken ct)
    {
        string? text = await ProbeTextAsync(new[] { "-v", "error", "-show_entries", "format=duration", "-of", "json", path }, ct);
        if (string.IsNullOrWhiteSpace(text))
            return 0.0;
        try
        {
            return CacheProbe.PositiveDouble(JsonNode.Parse(text)?["format"]?["duration"]);
        }
        catch (System.Text.Json.JsonException)
        {
            return 0.0;
        }
    }
}
