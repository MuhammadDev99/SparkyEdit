namespace SparkyEdit.TtsPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using SparkyEdit.AiModels;
using SparkyEdit.AssetPanel;
using SparkyEdit.Features;
using SparkyEdit.RecordPanel;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Helpers;
using SparkyEdit.TransitionControlsPanel;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AssetCore = SparkyEdit.AssetPanel.Core;

internal sealed record TtsVoiceOption(string Label, string FilePath);

internal sealed class TtsRequest
{
    [JsonPropertyName("text")]
    public required string Text { get; init; }

    [JsonPropertyName("voice_path")]
    public required string VoicePath { get; init; }

    [JsonPropertyName("output_path")]
    public required string OutputPath { get; init; }

    [JsonPropertyName("lang")]
    public string Lang { get; init; } = "EN";

    [JsonPropertyName("duration_factor")]
    public double DurationFactor { get; init; } = 1.0;

    [JsonPropertyName("emo_mode")]
    public string EmoMode { get; init; } = "voice";

    [JsonPropertyName("emo_vector")]
    public double[]? EmoVector { get; init; }

    [JsonPropertyName("emo_text")]
    public string? EmoText { get; init; }

    [JsonPropertyName("emo_audio_path")]
    public string? EmoAudioPath { get; init; }

    [JsonPropertyName("emo_alpha")]
    public double EmoAlpha { get; init; } = 0.7;
}

internal sealed class TtsResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; init; }

    [JsonPropertyName("output_path")]
    public string OutputPath { get; init; } = string.Empty;

    [JsonPropertyName("duration_sec")]
    public double DurationSec { get; init; }

    [JsonPropertyName("sample_rate")]
    public int SampleRate { get; init; }

    [JsonPropertyName("channels")]
    public int Channels { get; init; }

    [JsonPropertyName("error")]
    public string? Error { get; init; }
}

/// <summary>
/// Persistent Python pipe client shared by SparkyEdit's out-of-process GPU AI workers.
/// Expects a 4-byte ASCII handshake on stdout and length-prefixed UTF-8 JSON packets.
/// Each worker is also an <see cref="IAiModel"/>: its checkpoint is loaded before the handshake, so the worker being up is the
/// model being loaded, and ending the process is what ejects it. <see cref="AiModelManager"/> keeps only one of them up at a time.
/// </summary>
internal sealed class PythonJsonWorker : IAiModel
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _asyncLock = new(1, 1);
    private readonly string _tag;
    private readonly byte[] _magic;
    private readonly Func<string?> _findRepoDir;
    private readonly Func<string?> _findWorkerScript;
    private readonly Action<ProcessStartInfo>? _configureEnv;
    private readonly Func<string, string?>? _resolvePythonExe;
    private readonly string? _packageId;

    private Process? _proc;
    private Process? _liveProc;
    private int _abortRequested;

    /// <summary>Raised on the stderr reader thread whenever the Python worker logs a line.</summary>
    public event Action<string>? OutputLine;
    private Stream? _stdin;
    private Stream? _stdout;
    private DateTime _lastFailUtc = DateTime.MinValue;
    private bool _exitHooked;

    public PythonJsonWorker(
        string tag,
        string magicHeader,
        Func<string?> findRepoDir,
        Func<string?> findWorkerScript,
        Action<ProcessStartInfo>? configureEnv = null,
        Func<string, string?>? resolvePythonExe = null,
        string? packageId = null)
    {
        _tag = tag;
        _magic = Encoding.ASCII.GetBytes(magicHeader);
        _findRepoDir = findRepoDir;
        _findWorkerScript = findWorkerScript;
        _configureEnv = configureEnv;
        _resolvePythonExe = resolvePythonExe;
        _packageId = packageId;
        AiModelManager.Register(this);
    }

    public bool IsRunning
    {
        get
        {
            Process? p = _proc;
            try { return p is { HasExited: false }; }
            catch { return false; }
        }
    }

    // ---- IAiModel: the worker process is the model ----

    string IAiModel.Name => _tag;

    string? IAiModel.PackageId => _packageId;

    bool IAiModel.IsInstalled
    {
        get
        {
            string? repoDir = _findRepoDir();
            string? workerScript = _findWorkerScript();
            if (repoDir == null || workerScript == null)
                return false;
            string? pythonExe = _resolvePythonExe?.Invoke(repoDir) ?? SparkyEdit.Features.SparkyPaths.VenvPythonPath(Path.Combine(repoDir, ".venv"));
            return !string.IsNullOrWhiteSpace(pythonExe) && File.Exists(pythonExe);
        }
    }

    bool IAiModel.IsLoaded => IsRunning;

    /// <summary>A request is being served (or waiting its turn), whoever sent it: a panel or an MCP tool.</summary>
    bool IAiModel.IsBusy => _asyncLock.CurrentCount == 0;

    bool IAiModel.Load(out string? error)
    {
        lock (_gate)
            return EnsureStartedLocked(out error);
    }

    void IAiModel.Eject() => Shutdown();

    public async Task<TResp> CallAsync<TReq, TResp>(
        TReq request,
        Func<string, TResp> makeError,
        CancellationToken ct,
        bool abortProcessOnCancel = false)
    {
        await _asyncLock.WaitAsync(ct).ConfigureAwait(false);
        AiModelManager.NotifyChanged(); // busy
        Volatile.Write(ref _abortRequested, 0);
        try
        {
            using CancellationTokenRegistration cancelReg = abortProcessOnCancel && ct.CanBeCanceled
                ? ct.Register(AbortActiveProcess)
                : default;

            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();

                // Not loaded yet (first use, after an eject, or after another model took the GPU): make this the one model in VRAM
                // first. This runs before the worker's gate is taken, which is what keeps the lock order safe.
                if (!IsRunning && !AiModelManager.Activate(this, out string? loadError))
                {
                    ct.ThrowIfCancellationRequested();
                    return makeError(loadError ?? $"Could not load {_tag}.");
                }

                ct.ThrowIfCancellationRequested();
                return CallLocked(request, makeError, ct);
            }, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _abortRequested, 0);
            _asyncLock.Release();
            AiModelManager.NotifyChanged(); // idle
        }
    }

    private void AbortActiveProcess()
    {
        Volatile.Write(ref _abortRequested, 1);
        Process? p = Volatile.Read(ref _liveProc);
        if (p == null)
            return;
        try
        {
            if (!p.HasExited)
                p.Kill(entireProcessTree: true);
        }
        catch { }
    }

    private TResp CallLocked<TReq, TResp>(TReq request, Func<string, TResp> makeError, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!EnsureStartedLocked(out string? startErr))
            {
                ct.ThrowIfCancellationRequested();
                return makeError(startErr ?? $"Could not start {_tag} Python worker.");
            }

            try
            {
                ct.ThrowIfCancellationRequested();
                byte[] payload = JsonSerializer.SerializeToUtf8Bytes(request);
                Span<byte> lenHdr = stackalloc byte[4];
                BitConverter.TryWriteBytes(lenHdr, (uint)payload.Length);
                _stdin!.Write(lenHdr);
                _stdin.Write(payload, 0, payload.Length);
                _stdin.Flush();

                int status = _stdout!.ReadByte();
                if (status < 0)
                {
                    bool cancelled = ct.IsCancellationRequested || Volatile.Read(ref _abortRequested) != 0;
                    ResetLocked(recordFailure: !cancelled);
                    if (cancelled)
                        throw new OperationCanceledException(ct);
                    return makeError($"{_tag} worker closed unexpectedly.");
                }

                byte[] respHdr = new byte[4];
                _stdout.ReadExactly(respHdr, 0, 4);
                int respLen = BitConverter.ToInt32(respHdr, 0);
                if (respLen <= 0 || respLen > 64 * 1024 * 1024)
                {
                    ResetLocked(recordFailure: true);
                    return makeError($"{_tag} worker returned invalid packet length ({respLen}).");
                }

                byte[] respBytes = new byte[respLen];
                _stdout.ReadExactly(respBytes, 0, respLen);
                TResp? decoded = JsonSerializer.Deserialize<TResp>(respBytes);
                if (decoded == null)
                    return makeError($"{_tag} worker returned empty JSON response.");
                return decoded;
            }
            catch (OperationCanceledException)
            {
                ResetLocked(recordFailure: false);
                throw;
            }
            catch (Exception ex)
            {
                bool cancelled = ct.IsCancellationRequested || Volatile.Read(ref _abortRequested) != 0;
                if (!cancelled)
                    Console.Error.WriteLine($"[{_tag}] Pipe error: {ex.Message}");
                ResetLocked(recordFailure: !cancelled);
                if (cancelled)
                    throw new OperationCanceledException(ct);
                return makeError($"Worker communication error: {ex.Message}");
            }
        }
    }

    private bool EnsureStartedLocked(out string? error)
    {
        error = null;
        if (_proc is { HasExited: false } && _stdin != null && _stdout != null)
            return true;

        ResetLocked(recordFailure: false);
        if ((DateTime.UtcNow - _lastFailUtc).TotalSeconds < 3.0)
        {
            error = $"{_tag} worker failed recently; wait a moment and retry.";
            return false;
        }

        string? repoDir = _findRepoDir();
        string? workerScript = _findWorkerScript();
        if (repoDir == null || workerScript == null)
        {
            _lastFailUtc = DateTime.UtcNow;
            error = $"{_tag} runtime folder or worker script could not be found.";
            return false;
        }

        string? pythonExe = _resolvePythonExe?.Invoke(repoDir) ?? SparkyEdit.Features.SparkyPaths.VenvPythonPath(Path.Combine(repoDir, ".venv"));
        if (string.IsNullOrWhiteSpace(pythonExe) || !File.Exists(pythonExe))
        {
            _lastFailUtc = DateTime.UtcNow;
            error = $"Missing Python environment: {pythonExe}";
            return false;
        }

        if (Volatile.Read(ref _abortRequested) != 0)
        {
            error = $"{_tag} cancelled.";
            return false;
        }

        Process? proc = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = pythonExe,
                Arguments = $"\"{workerScript}\" \"{repoDir}\"",
                WorkingDirectory = repoDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            AiInstallService.ApplyCleanPythonEnv(psi);
            _configureEnv?.Invoke(psi);

            proc = Process.Start(psi);
            if (proc == null)
            {
                _lastFailUtc = DateTime.UtcNow;
                error = $"Failed to launch {pythonExe}";
                return false;
            }

            Volatile.Write(ref _liveProc, proc);
            if (Volatile.Read(ref _abortRequested) != 0)
                throw new OperationCanceledException();

            proc.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                {
                    Console.Error.WriteLine($"[{_tag}] {e.Data}");
                    try { OutputLine?.Invoke(e.Data); } catch { }
                }
            };
            proc.BeginErrorReadLine();

            // A worker that dies on its own (out of memory, a crash) leaves the model unloaded: tell the panels.
            proc.EnableRaisingEvents = true;
            proc.Exited += (_, _) => AiModelManager.NotifyChanged();

            var magic = new byte[_magic.Length];
            proc.StandardOutput.BaseStream.ReadExactly(magic, 0, magic.Length);
            for (int i = 0; i < _magic.Length; i++)
            {
                if (magic[i] != _magic[i])
                    throw new InvalidDataException($"Unexpected {_tag} handshake header.");
            }

            _proc = proc;
            _stdin = proc.StandardInput.BaseStream;
            _stdout = proc.StandardOutput.BaseStream;

            if (!_exitHooked)
            {
                _exitHooked = true;
                AppDomain.CurrentDomain.ProcessExit += (_, _) => Shutdown();
            }

            return true;
        }
        catch (Exception ex)
        {
            bool aborted = ex is OperationCanceledException || Volatile.Read(ref _abortRequested) != 0;
            if (!aborted)
                Console.Error.WriteLine($"[{_tag}] Startup failed: {ex.Message}");
            Interlocked.CompareExchange(ref _liveProc, null, proc);
            try { proc?.Kill(entireProcessTree: true); } catch { }
            try { proc?.Dispose(); } catch { }
            if (!aborted)
                _lastFailUtc = DateTime.UtcNow;
            error = aborted ? $"{_tag} cancelled." : ex.Message;
            return false;
        }
    }

    public void Shutdown()
    {
        lock (_gate)
            ResetLocked(recordFailure: false);
    }

    private void ResetLocked(bool recordFailure)
    {
        if (recordFailure)
            _lastFailUtc = DateTime.UtcNow;
        Volatile.Write(ref _liveProc, null);
        _stdin = null;
        _stdout = null;
        if (_proc != null)
        {
            try { if (!_proc.HasExited) _proc.Kill(entireProcessTree: true); } catch { }
            try { _proc.Dispose(); } catch { }
            _proc = null;
        }
        AiModelManager.NotifyChanged();
    }

    public static string? ResolveWorkerScript(string relSubdir, string fileName, string callerPath)
    {
        if (!string.IsNullOrEmpty(callerPath))
        {
            string? callerDir = Path.GetDirectoryName(callerPath);
            if (!string.IsNullOrEmpty(callerDir))
            {
                string nextToSource = Path.Combine(callerDir, fileName);
                if (File.Exists(nextToSource))
                    return nextToSource;
            }
        }

        string nextToRel = Path.Combine(AppContext.BaseDirectory, relSubdir, fileName);
        if (File.Exists(nextToRel))
            return nextToRel;

        string nextToBin = Path.Combine(AppContext.BaseDirectory, fileName);
        if (File.Exists(nextToBin))
            return nextToBin;

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 6 && dir != null; i++, dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, relSubdir, fileName);
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }
}

/// <summary>
/// Out-of-process GPU client for IndexTTS-2.5 (<c>tts_worker.py</c>).
/// Keeps the checkpoint loaded in VRAM across generations.
/// </summary>
internal static class IndexTtsClient
{
    private static readonly PythonJsonWorker Worker = new(
        "IndexTTS-2.5",
        "ITTS",
        FindRepoDir,
        () => FindWorkerScript(),
        null,
        ResolvePythonExe,
        AiPackageId.Tts);

    public static bool IsWorkerRunning => Worker.IsRunning;

    /// <summary>The IndexTTS-2.5 model, for the Load / Eject buttons.</summary>
    public static IAiModel Model => Worker;

    public static Task<TtsResponse> SynthesizeAsync(TtsRequest request, CancellationToken ct = default) =>
        Worker.CallAsync(request, err => new TtsResponse { Ok = false, Error = err }, ct);

    public static List<TtsVoiceOption> ListVoicePrompts() => ListWavPrompts(includeEmoSamples: false);

    public static List<TtsVoiceOption> ListEmotionPrompts() => ListWavPrompts(includeEmoSamples: true);

    private static List<TtsVoiceOption> ListWavPrompts(bool includeEmoSamples)
    {
        var list = new List<TtsVoiceOption>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string? repoDir = FindRepoDir();
        if (repoDir != null)
        {
            string exDir = Path.Combine(repoDir, "examples");
            if (Directory.Exists(exDir))
            {
                string[] files = Directory.GetFiles(exDir, "*.wav");
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                foreach (string file in files)
                {
                    string name = Path.GetFileName(file);
                    bool isEmo = name.StartsWith("emo_", StringComparison.OrdinalIgnoreCase);
                    if (!includeEmoSamples && isEmo)
                        continue;
                    if (seen.Add(file))
                        list.Add(new TtsVoiceOption(isEmo ? $"[Emotion] {name}" : $"[Built-in] {name}", file));
                }
            }
        }

        // Also include WAV/audio assets currently imported into the open SparkyEdit project.
        foreach (AudioAsset audio in AssetCore.Instance.GetProjectItems().Audios)
        {
            string? path = audio.SourcePath;
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path) && seen.Add(path))
                list.Add(new TtsVoiceOption($"[Project] {audio.Name}", path));
        }

        return list;
    }

    public static string? FindRepoDir()
    {
        string? env = Environment.GetEnvironmentVariable("SPARKY_INDEX_TTS_DIR");
        if (!string.IsNullOrWhiteSpace(env))
        {
            string trimmed = env.Trim();
            if (File.Exists(Path.Combine(trimmed, "checkpoints", "config.yaml")))
                return trimmed;
        }

        if (AiInstallService.Instance.TryGetInstalled(AiPackageId.Tts, out string managedRepo, out _)
            && File.Exists(Path.Combine(managedRepo, "checkpoints", "config.yaml")))
            return managedRepo;

        string bundled = Path.Combine(AppContext.BaseDirectory, "index-tts");
        return File.Exists(Path.Combine(bundled, "checkpoints", "config.yaml")) ? bundled : null;
    }

    public static string? ResolvePythonExe(string repoDir)
    {
        string? envPy = Environment.GetEnvironmentVariable("SPARKY_INDEX_TTS_PYTHON");
        if (!string.IsNullOrWhiteSpace(envPy) && File.Exists(envPy.Trim()))
            return envPy.Trim();

        if (AiInstallService.Instance.TryGetInstalled(AiPackageId.Tts, out string managedRepo, out string managedPy)
            && string.Equals(Path.GetFullPath(repoDir), Path.GetFullPath(managedRepo), StringComparison.OrdinalIgnoreCase))
            return managedPy;

        string venvPy = SparkyEdit.Features.SparkyPaths.VenvPythonPath(Path.Combine(repoDir, ".venv"));
        return File.Exists(venvPy) ? venvPy : null;
    }

    private static string? FindWorkerScript([CallerFilePath] string callerPath = "") =>
        PythonJsonWorker.ResolveWorkerScript(Path.Combine("Features", "Panels", "TtsPanel"), "tts_worker.py", callerPath);
}

internal sealed class BoundSlider
{
    private readonly TransitionSliderField _slider;
    private readonly TextBlock _valueText;
    private readonly Func<double, string> _format;
    private double _value;

    public BoundSlider(TransitionSliderField slider, TextBlock valueText, double initial, Func<double, string> format)
    {
        _slider = slider;
        _valueText = valueText;
        _value = initial;
        _format = format;
    }

    public double Value => _value;

    public void SetValue(double v)
    {
        _value = v;
        _slider.SetValue(v, mixed: false);
        _valueText.Text = _format(v);
    }
}

/// <summary>Shared dark-theme UI and D:\-safe path helpers for SparkyEdit's AI panels.</summary>
internal static class AiPanelUi
{
    public static Border Card(Control child) => new()
    {
        Background = ThemeColors.Neutral[2],
        BorderBrush = ThemeColors.Neutral[4],
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(8),
        Padding = new Thickness(12),
        Child = child,
    };

    public static Control Heading(string text, IconDrawAction? icon = null)
    {
        var label = new TextBlock
        {
            Text = text,
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeColors.Neutral[10],
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (icon == null)
            return label;
        return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 7,
            Children = { new IconView(icon, 15) { IconColor = ThemeColors.Neutral[10], VerticalAlignment = VerticalAlignment.Center }, label },
        };
    }

    public static TextBlock SubLabel(string text) => new()
    {
        Text = text,
        FontSize = 11,
        Foreground = ThemeColors.Neutral[10],
    };

    public static BoundSlider AddSliderRow(
        Panel parent,
        string label,
        double min,
        double max,
        double step,
        double initial,
        Func<double, string> format,
        Action<double>? onChanged = null)
    {
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var title = new TextBlock { Text = label, FontSize = 12, Foreground = ThemeColors.Neutral[12], VerticalAlignment = VerticalAlignment.Center };
        var valText = new TextBlock { Text = format(initial), FontSize = 12, Foreground = ThemeColors.Neutral[13], VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        Grid.SetColumn(valText, 1);
        head.Children.Add(title);
        head.Children.Add(valText);

        var slider = new TransitionSliderField(min, max, step, initial);
        var bound = new BoundSlider(slider, valText, initial, format);

        double startVal = initial;
        slider.ScrubStarted += () => startVal = bound.Value;
        slider.Scrubbed += v =>
        {
            bound.SetValue(v);
            onChanged?.Invoke(v);
        };
        slider.ScrubEnded += commit =>
        {
            if (commit)
                return;
            bound.SetValue(startVal);
            onChanged?.Invoke(startVal);
        };

        var wrap = new StackPanel { Spacing = 2 };
        wrap.Children.Add(head);
        wrap.Children.Add(slider);
        parent.Children.Add(wrap);
        return bound;
    }

    public static string WorkTempFolder()
    {
        string dir = Directory.Exists(@"D:\TTS_Storage")
            ? Path.Combine(@"D:\TTS_Storage\tmp", "SparkyEdit")
            : Path.Combine(Path.GetTempPath(), "SparkyEdit_AI");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static string ProjectSubfolder(string folderName)
    {
        string? project = SaveService.Instance.CurrentPath;
        string? dir = string.IsNullOrEmpty(project) ? null : Path.GetDirectoryName(project);
        return Path.Combine(dir ?? SparkyPaths.DefaultProjectsRoot, folderName);
    }

    public static string UniqueWavPath(string folder, string rawName)
    {
        string safe = SparkyPaths.SanitizeName(rawName);
        if (string.IsNullOrWhiteSpace(safe))
            safe = "Audio";
        string path = Path.Combine(folder, safe + ".wav");
        for (int n = 2; File.Exists(path) && n < 10_000; n++)
            path = Path.Combine(folder, $"{safe} ({n}).wav");
        return path;
    }
}
