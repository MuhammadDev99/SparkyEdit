namespace SparkyEdit.Features;

using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Manages SparkyEdit's isolated local AI tool installations under <see cref="SparkyPaths.AiModelsRoot"/>.
/// Uses <c>uv</c> + standalone portable CPython + hardlink wheel caching + resumable weight downloads + smoke tests.
/// </summary>
public sealed class AiInstallService : ISingleton<AiInstallService>
{
    public static AiInstallService Instance { get; } = new();

    private static string UvDownloadUrl => OperatingSystem.IsWindows()
        ? "https://github.com/astral-sh/uv/releases/download/0.8.18/uv-x86_64-pc-windows-msvc.zip"
        : "https://github.com/astral-sh/uv/releases/download/0.8.18/uv-x86_64-unknown-linux-gnu.tar.gz";
    private const string VcRedistUrl = "https://aka.ms/vs/17/release/vc_redist.x64.exe";
    private const string ReceiptFileName = "installed.json";

    private static readonly JsonSerializerSettings ReceiptJson = new()
    {
        Formatting = Formatting.Indented,
        Converters = { new StringEnumConverter() },
    };

    private static readonly HttpClient Http = CreateHttpClient();

    private sealed class MutablePackageState
    {
        public AiPackageState State { get; set; } = AiPackageState.NotInstalled;
        public double Progress { get; set; }
        public string StageText { get; set; } = string.Empty;
        public string? ErrorText { get; set; }
        public string? LogPath { get; set; }
        public AiInstallReceipt? Receipt { get; set; }
        public bool PendingRepair { get; set; }
        public bool PendingResume { get; set; }
        public bool PauseRequested { get; set; }
        public bool CancelRequested { get; set; }
        public bool SkipCleanupOnCancel { get; set; }
        public Task? PendingCleanupTask { get; set; }
        public CancellationTokenSource? Cts { get; set; }
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, MutablePackageState> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<(string Id, bool IsRepair, bool IsResume)> _queue = new();

    private string _currentRoot;
    private bool _workerRunning;
    private string? _activeInstallId;
    private Process? _activeProc;
    private AiHardwareInfo _hardware = AiHardwareProbe.Initial;
    private Task<AiHardwareInfo>? _probeTask;

    private AiInstallService()
    {
        foreach (AiPackageSpec spec in AiPackageCatalog.All)
            _states[spec.Id] = new MutablePackageState();

        _currentRoot = SparkyPaths.AiModelsRoot;
        ReloadReceiptsLocked();

        SettingsStore.Instance.Changed += OnSettingsChanged;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => CancelAll();
    }

    /// <summary>Raised when any package state or hardware status changes. Argument is packageId, or null for full refresh.</summary>
    public event Action<string?>? Changed;

    /// <summary>Optional hook registered by <c>AiModelManager</c> to eject a running worker before uninstall deletes its files.</summary>
    public Func<string, Task>? BeforeUninstallAsync { get; set; }

    public AiHardwareInfo Hardware
    {
        get { lock (_gate) return _hardware; }
    }

    public bool HasActiveInstalls
    {
        get
        {
            lock (_gate)
            {
                return _workerRunning || _queue.Count > 0 || _states.Values.Any(s =>
                    s.State is AiPackageState.Queued or AiPackageState.Installing or AiPackageState.Repairing);
            }
        }
    }

    /// <summary>Short human-readable summary of any running/queued AI downloads (empty when idle).</summary>
    public string DescribeActiveDownloads()
    {
        lock (_gate)
        {
            string? activeLabel = null;
            int queued = 0;

            foreach (AiPackageSpec spec in AiPackageCatalog.All)
            {
                if (!_states.TryGetValue(spec.Id, out MutablePackageState? st))
                    continue;
                if (st.State is AiPackageState.Installing or AiPackageState.Repairing)
                {
                    int pct = (int)Math.Round(Math.Clamp(st.Progress, 0.0, 1.0) * 100);
                    activeLabel = $"{spec.Title} ({pct}%)";
                }
                else if (st.State == AiPackageState.Queued)
                {
                    queued++;
                }
            }

            if (activeLabel != null)
                return queued > 0 ? $"{activeLabel} + {queued} queued" : activeLabel;
            if (queued > 0)
                return queued == 1 ? "1 model queued" : $"{queued} models queued";
            return string.Empty;
        }
    }

    public Task<AiHardwareInfo> EnsureHardwareProbedAsync()
    {
        RefreshFromDisk();
        lock (_gate)
        {
            if (_probeTask != null)
                return _probeTask;

            _probeTask = Task.Run(() =>
            {
                AiHardwareInfo probed = AiHardwareProbe.Probe();
                lock (_gate)
                    _hardware = probed;
                NotifyChanged(null);
                return probed;
            });
            return _probeTask;
        }
    }

    public AiPackageSnapshot GetSnapshot(string id)
    {
        RefreshFromDiskIfIdle();
        lock (_gate)
        {
            if (!_states.TryGetValue(id, out MutablePackageState? st))
                return new AiPackageSnapshot(id, AiPackageState.NotInstalled, 0, string.Empty, null, null, null);
            return new AiPackageSnapshot(id, st.State, st.Progress, st.StageText, st.ErrorText, st.LogPath, st.Receipt);
        }
    }

    public (int Installed, int Total, long TotalBytes) GetSummary()
    {
        RefreshFromDiskIfIdle();
        lock (_gate)
        {
            int installed = 0;
            long bytes = 0;
            foreach (AiPackageSpec spec in AiPackageCatalog.All)
            {
                if (_states.TryGetValue(spec.Id, out MutablePackageState? st) && st.State == AiPackageState.Installed)
                {
                    installed++;
                    bytes += st.Receipt?.DiskBytes ?? (long)(spec.EstimatedSizeGb * 1024.0 * 1024.0 * 1024.0);
                }
            }
            return (installed, AiPackageCatalog.All.Count, bytes);
        }
    }

    public bool TryGetInstalled(string id, out string workDir, out string pythonExe)
    {
        workDir = string.Empty;
        pythonExe = string.Empty;

        AiPackageSpec? spec = AiPackageCatalog.TryGet(id);
        if (spec == null)
            return false;

        RefreshFromDiskIfIdle();
        string root;
        lock (_gate)
            root = _currentRoot;

        string toolDir = ToolDir(root, id);
        string receiptPath = Path.Combine(toolDir, ReceiptFileName);
        string py = SparkyPaths.VenvPythonPath(Path.Combine(toolDir, ".venv"));
        string repo = spec.UsesRepoDir ? Path.Combine(toolDir, "repo") : toolDir;

        if (!File.Exists(receiptPath) || !File.Exists(py) || !Directory.Exists(repo))
            return false;

        workDir = repo;
        pythonExe = py;
        return true;
    }

    public bool IsInstalled(string id) => TryGetInstalled(id, out _, out _);

    public void RefreshFromDisk()
    {
        bool changed;
        lock (_gate)
        {
            string targetRoot = SparkyPaths.AiModelsRoot;
            bool rootChanged = !string.Equals(_currentRoot, targetRoot, StringComparison.OrdinalIgnoreCase);
            if (rootChanged && !HasActiveInstallsLocked())
                _currentRoot = targetRoot;

            changed = ReloadReceiptsLocked(preservePaused: !rootChanged);
        }
        if (changed)
            NotifyChanged(null);
    }

    /// <summary>Sanitizes Python environment variables and directs HF/Torch/ModelScope/Temp caches under <see cref="SparkyPaths.AiModelsRoot"/>.</summary>
    public static void ApplyCleanPythonEnv(ProcessStartInfo psi)
    {
        string root = SparkyPaths.AiModelsRoot;
        string hfCache = Path.Combine(root, "cache", "hf");
        string torchCache = Path.Combine(root, "cache", "torch");
        string msCache = Path.Combine(root, "cache", "ms");
        string tmpDir = Path.Combine(root, "cache", "tmp");

        try
        {
            Directory.CreateDirectory(hfCache);
            Directory.CreateDirectory(torchCache);
            Directory.CreateDirectory(msCache);
            Directory.CreateDirectory(tmpDir);
        }
        catch { }

        foreach (string key in new[] { "PYTHONPATH", "PYTHONHOME", "VIRTUAL_ENV", "CONDA_PREFIX", "CONDA_DEFAULT_ENV", "_OLD_VIRTUAL_PATH" })
            psi.Environment.Remove(key);

        psi.Environment["PYTHONNOUSERSITE"] = "1";
        psi.Environment["PYTHONUTF8"] = "1";
        psi.Environment["HF_HUB_DISABLE_SYMLINKS_WARNING"] = "1";
        psi.Environment["CUDA_MODULE_LOADING"] = "LAZY";
        psi.Environment["HF_HOME"] = hfCache;
        ApplyHfTokenFallback(psi, hfCache);
        psi.Environment["TORCH_HOME"] = torchCache;
        psi.Environment["MODELSCOPE_CACHE"] = msCache;
        psi.Environment["TMP"] = tmpDir;
        psi.Environment["TEMP"] = tmpDir;

        GpuCatalog.ApplyAiGpu(psi); // Settings > Graphics > AI GPU
    }

    public void StartInstall(string id, bool isRepair = false)
    {
        AiPackageSpec? spec = AiPackageCatalog.TryGet(id);
        if (spec == null)
            return;

        bool kickWorker = false;
        bool shouldResume = false;
        lock (_gate)
        {
            if (!_states.TryGetValue(id, out MutablePackageState? st))
                return;

            if (st.State is AiPackageState.Queued or AiPackageState.Installing or AiPackageState.Repairing)
                return;

            if (!isRepair && st.State == AiPackageState.Paused)
            {
                shouldResume = true;
            }
            else
            {
                string root = SparkyPaths.AiModelsRoot;
                if (!HasActiveInstallsLocked())
                    _currentRoot = root;

                st.Cts?.Dispose();
                st.Cts = new CancellationTokenSource();
                st.State = AiPackageState.Queued;
                st.PendingRepair = isRepair;
                st.PendingResume = false;
                st.PauseRequested = false;
                st.CancelRequested = false;
                st.SkipCleanupOnCancel = false;
                st.Progress = 0.0;
                st.ErrorText = null;
                st.LogPath = Path.Combine(_currentRoot, "logs", $"{id}.log");
                st.StageText = isRepair ? "Queued for repair..." : "Queued for installation...";

                _queue.Enqueue((id, isRepair, false));
                if (!_workerRunning)
                {
                    _workerRunning = true;
                    kickWorker = true;
                }
            }
        }

        if (shouldResume)
        {
            Resume(id);
            return;
        }

        NotifyChanged(id);
        if (kickWorker)
            _ = Task.Run(ProcessQueueAsync);
    }

    public void Pause(string id)
    {
        CancellationTokenSource? ctsToCancel = null;
        Process? procToKill = null;
        bool wasQueuedOnly = false;

        lock (_gate)
        {
            if (!_states.TryGetValue(id, out MutablePackageState? st))
                return;

            if (st.State == AiPackageState.Queued)
            {
                wasQueuedOnly = true;
                RemoveFromQueueLocked(id);
                st.State = AiPackageState.Paused;
                st.PauseRequested = false;
                st.CancelRequested = false;
                st.PendingResume = false;
                st.ErrorText = null;
                st.StageText = FormatPausedStage(st.Progress);
                st.Cts?.Dispose();
                st.Cts = null;
            }
            else if (st.State is AiPackageState.Installing or AiPackageState.Repairing)
            {
                if (st.PauseRequested || st.CancelRequested)
                    return;

                st.PauseRequested = true;
                st.CancelRequested = false;
                st.StageText = "Pausing...";
                ctsToCancel = st.Cts;
                if (string.Equals(_activeInstallId, id, StringComparison.OrdinalIgnoreCase))
                    procToKill = _activeProc;
            }
            else
            {
                return;
            }
        }

        NotifyChanged(id);

        if (!wasQueuedOnly)
        {
            try { ctsToCancel?.Cancel(); } catch { }
            KillProcessTree(procToKill);
        }
    }

    public void Resume(string id)
    {
        if (AiPackageCatalog.TryGet(id) == null)
            return;

        bool kickWorker = false;
        lock (_gate)
        {
            if (!_states.TryGetValue(id, out MutablePackageState? st) || st.State != AiPackageState.Paused)
                return;

            if (!HasActiveInstallsLocked())
                _currentRoot = SparkyPaths.AiModelsRoot;

            bool isRepair = st.PendingRepair;
            st.Cts?.Dispose();
            st.Cts = new CancellationTokenSource();
            st.State = AiPackageState.Queued;
            st.PendingResume = true;
            st.PauseRequested = false;
            st.CancelRequested = false;
            st.SkipCleanupOnCancel = false;
            st.ErrorText = null;
            st.LogPath = Path.Combine(_currentRoot, "logs", $"{id}.log");
            st.StageText = "Queued to resume...";

            _queue.Enqueue((id, isRepair, true));
            if (!_workerRunning)
            {
                _workerRunning = true;
                kickWorker = true;
            }
        }

        NotifyChanged(id);
        if (kickWorker)
            _ = Task.Run(ProcessQueueAsync);
    }

    public void Cancel(string id)
    {
        CancellationTokenSource? ctsToCancel = null;
        Process? procToKill = null;
        bool handledIdle = false;

        lock (_gate)
        {
            if (!_states.TryGetValue(id, out MutablePackageState? st))
                return;

            if (st.State is AiPackageState.Queued or AiPackageState.Paused)
            {
                handledIdle = true;
                if (st.State == AiPackageState.Queued)
                    RemoveFromQueueLocked(id);

                bool hadReceipt = TryReadReceipt(_currentRoot, AiPackageCatalog.TryGet(id)) != null;
                string toolDir = ToolDir(_currentRoot, id);
                RestoreIdleStateLocked(st, id);
                if (!hadReceipt && Directory.Exists(toolDir))
                    st.PendingCleanupTask = DeleteDirectoryQuietlyAsync(toolDir);
            }
            else if (st.State is AiPackageState.Installing or AiPackageState.Repairing)
            {
                st.PauseRequested = false;
                st.CancelRequested = true;
                st.SkipCleanupOnCancel = false;
                ctsToCancel = st.Cts;
                if (string.Equals(_activeInstallId, id, StringComparison.OrdinalIgnoreCase))
                    procToKill = _activeProc;
                st.StageText = "Cancelling...";
            }
            else
            {
                return;
            }
        }

        NotifyChanged(id);

        if (!handledIdle)
        {
            try { ctsToCancel?.Cancel(); } catch { }
            KillProcessTree(procToKill);
        }
    }

    public void CancelAll()
    {
        List<CancellationTokenSource> toCancel = [];
        Process? procToKill;

        lock (_gate)
        {
            _queue.Clear();
            procToKill = _activeProc;
            foreach (var (id, st) in _states)
            {
                if (st.State == AiPackageState.Queued)
                {
                    RestoreIdleStateLocked(st, id);
                }
                else if (st.Cts != null && st.State is AiPackageState.Installing or AiPackageState.Repairing)
                {
                    st.PauseRequested = false;
                    st.CancelRequested = true;
                    st.SkipCleanupOnCancel = true;
                    toCancel.Add(st.Cts);
                }
            }
        }

        foreach (CancellationTokenSource cts in toCancel)
        {
            try { cts.Cancel(); } catch { }
        }
        KillProcessTree(procToKill);
        NotifyChanged(null);
    }

    public async Task<(bool Ok, string? Error)> UninstallAsync(string id)
    {
        Cancel(id);

        Task? cleanupTask;
        lock (_gate)
            cleanupTask = _states.TryGetValue(id, out MutablePackageState? stCleanup) ? stCleanup.PendingCleanupTask : null;
        if (cleanupTask != null)
        {
            try { await cleanupTask.ConfigureAwait(false); }
            catch { }
        }

        Func<string, Task>? hook = BeforeUninstallAsync;
        if (hook != null)
        {
            try
            {
                await hook(id).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    if (_states.TryGetValue(id, out MutablePackageState? st))
                        st.ErrorText = ex.Message;
                }
                NotifyChanged(id);
                return (false, ex.Message);
            }
        }

        string toolDir;
        lock (_gate)
            toolDir = ToolDir(_currentRoot, id);

        try
        {
            await DeleteDirectoryWithRetriesAsync(toolDir).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                if (_states.TryGetValue(id, out MutablePackageState? st))
                    st.ErrorText = $"Uninstall failed: {ex.Message}";
            }
            NotifyChanged(id);
            return (false, ex.Message);
        }

        lock (_gate)
        {
            if (_states.TryGetValue(id, out MutablePackageState? st))
            {
                st.Receipt = null;
                st.State = AiPackageState.NotInstalled;
                st.Progress = 0;
                st.StageText = string.Empty;
                st.ErrorText = null;
            }
        }
        NotifyChanged(id);
        return (true, null);
    }

    // =========================================================================
    // QUEUE & INSTALL PIPELINE
    // =========================================================================

    private async Task ProcessQueueAsync()
    {
        while (true)
        {
            string id;
            bool isRepair;
            bool isResume;
            double resumeFloor;
            CancellationToken ct;
            string root;

            lock (_gate)
            {
                if (_queue.Count == 0)
                {
                    _workerRunning = false;
                    _activeInstallId = null;
                    return;
                }

                (id, isRepair, isResume) = _queue.Dequeue();
                if (!_states.TryGetValue(id, out MutablePackageState? st) || st.Cts == null || st.Cts.IsCancellationRequested)
                    continue;

                _activeInstallId = id;
                root = _currentRoot;
                ct = st.Cts.Token;
                st.State = isRepair ? AiPackageState.Repairing : AiPackageState.Installing;
                resumeFloor = isResume ? Math.Clamp(st.Progress, 0.0, 0.99) : 0.0;
                st.Progress = isResume ? Math.Max(0.01, resumeFloor) : 0.01;
                st.ErrorText = null;
                st.StageText = isResume
                    ? "Resuming installation..."
                    : (isRepair ? "Preparing repair..." : "Checking system requirements...");
            }

            NotifyChanged(id);
            await RunInstallItemAsync(id, isRepair, isResume, resumeFloor, root, ct).ConfigureAwait(false);

            lock (_gate)
            {
                _activeInstallId = null;
                _activeProc = null;
            }
        }
    }

    private async Task RunInstallItemAsync(string id, bool isRepair, bool isResume, double resumeFloor, string root, CancellationToken ct)
    {
        AiPackageSpec? spec = AiPackageCatalog.TryGet(id);
        if (spec == null)
            return;

        string logPath = Path.Combine(root, "logs", $"{id}.log");
        StreamWriter? log = null;
        string? tempRoot = null;

        void ReportProgress(double p, string stage) => UpdateProgress(id, Math.Max(resumeFloor, p), stage);

        try
        {
            Task? priorCleanup;
            lock (_gate)
                priorCleanup = _states.TryGetValue(id, out MutablePackageState? stCleanup) ? stCleanup.PendingCleanupTask : null;
            if (priorCleanup != null)
            {
                if (!priorCleanup.IsCompleted)
                {
                    ReportProgress(0.01, "Cleaning up previous partial files...");
                    await priorCleanup.WaitAsync(ct).ConfigureAwait(false);
                }
                lock (_gate)
                {
                    if (_states.TryGetValue(id, out MutablePackageState? stCleanup) && ReferenceEquals(stCleanup.PendingCleanupTask, priorCleanup))
                        stCleanup.PendingCleanupTask = null;
                }
            }
            ct.ThrowIfCancellationRequested();

            EnsureRootDirectories(root);
            bool appendLog = isResume && File.Exists(logPath);
            log = new StreamWriter(logPath, append: appendLog, Encoding.UTF8) { AutoFlush = true };
            if (appendLog)
                log.WriteLine();
            log.WriteLine($"=== {(appendLog ? "Resuming " : string.Empty)}SparkyEdit AI {(isRepair ? "Repair" : "Install")}: {spec.Title} ({spec.ModelName}) ===");
            log.WriteLine($"Timestamp (UTC): {DateTime.UtcNow:O}");
            log.WriteLine($"Target root: {root}");

            // Ensure GPU hardware has been probed so the right PyTorch index is chosen.
            AiHardwareInfo hw;
            lock (_gate)
                hw = _hardware;
            if (hw.Status == AiHardwareStatus.Detecting)
                hw = await EnsureHardwareProbedAsync().ConfigureAwait(false);

            AiCompatInfo compat = AiHardwareProbe.Evaluate(spec, hw);
            if (!compat.CanInstall)
                throw new InvalidOperationException(compat.Tooltip);

            if (!isRepair && !isResume)
                EnsureDiskSpace(root, spec.EstimatedSizeGb);

            string toolDir = ToolDir(root, id);
            string venvDir = Path.Combine(toolDir, ".venv");
            string venvPython = SparkyPaths.VenvPythonPath(venvDir);
            string repoDir = spec.UsesRepoDir ? Path.Combine(toolDir, "repo") : toolDir;
            tempRoot = Path.Combine(toolDir, ".sparky_tmp");
            Directory.CreateDirectory(toolDir);
            Directory.CreateDirectory(tempRoot);

            log.WriteLine($"Hardware: status={hw.Status}, gpu='{hw.GpuName}', vram={hw.VramGb:0.0}GB, profile={hw.Profile}");

            // Step 0: Ensure Microsoft Visual C++ Runtime on Windows (no-op on Linux)
            await EnsureVcRuntimeAsync(root, id, log, ct).ConfigureAwait(false);

            // Step 1: Ensure uv.exe (0% -> 8%)
            string uvExe = await EnsureUvAsync(root, id, log, ct).ConfigureAwait(false);

            // Step 2: Isolated portable Python + .venv (8% -> 22%)
            bool hasExistingVenv = (isRepair || isResume)
                && File.Exists(venvPython)
                && File.Exists(Path.Combine(venvDir, "pyvenv.cfg"));
            ReportProgress(0.08, hasExistingVenv
                ? $"Verifying Python {spec.PythonVersion} environment..."
                : $"Creating isolated Python {spec.PythonVersion} environment...");
            var venvArgs = new List<string> { "venv", "--python", spec.PythonVersion, "--python-preference", "only-managed" };
            venvArgs.Add(hasExistingVenv ? "--allow-existing" : "--clear");
            venvArgs.Add(venvDir);
            await RunProcessLoggedAsync(uvExe, venvArgs, toolDir, root, id, log, ct).ConfigureAwait(false);
            if (!File.Exists(venvPython))
                throw new InvalidOperationException($"Virtual environment python was not created at {venvPython}");
            ReportProgress(0.22, $"Python {spec.PythonVersion} environment ready.");

            // Step 3: Repository archive (no Git required) + pinned packages (22% -> 55%)
            if (spec.UsesRepoDir)
            {
                Directory.CreateDirectory(repoDir);
                Directory.CreateDirectory(Path.Combine(repoDir, "checkpoints"));
            }

            if (!string.IsNullOrWhiteSpace(spec.RepoZipUrl))
            {
                string repoMarker = Path.Combine(repoDir, ".sparky_repo_ready");
                if (isResume && !isRepair && File.Exists(repoMarker))
                {
                    log.WriteLine("Reusing existing repository files.");
                }
                else
                {
                    ReportProgress(0.24, $"Downloading {spec.ModelName} source package...");
                    string zipPath = Path.Combine(tempRoot, "repo.zip");
                    await DownloadFileAsync(spec.RepoZipUrl, zipPath, p =>
                        ReportProgress(0.24 + (0.04 * p), $"Downloading {spec.ModelName} source package..."), ct).ConfigureAwait(false);

                    ReportProgress(0.28, $"Extracting {spec.ModelName} source files...");
                    ExtractGitHubArchive(zipPath, repoDir);
                    File.WriteAllText(repoMarker, "1", Encoding.UTF8);
                    try { File.Delete(zipPath); } catch { }
                }
            }

            string torchIndex = AiHardwareProbe.PyTorchIndexUrl(hw.Profile);
            string torchLabel = AiHardwareProbe.ProfileLabel(hw.Profile);
            ReportProgress(0.30, $"Installing PyTorch ({torchLabel})...");
            var torchArgs = new List<string>
            {
                "pip", "install",
                "--python", venvPython,
                "--index-url", torchIndex,
            };
            torchArgs.AddRange(spec.TorchPackages);
            await RunProcessLoggedAsync(uvExe, torchArgs, toolDir, root, id, log, ct).ConfigureAwait(false);

            // Pin installed torch/torchvision/torchaudio exact builds (including +cu128) so PyPI packages never downgrade/replace CUDA torch.
            string constraintsPath = Path.Combine(tempRoot, "torch-constraints.txt");
            await WriteTorchConstraintsAsync(uvExe, venvPython, toolDir, root, constraintsPath, log, ct).ConfigureAwait(false);

            ReportProgress(0.42, "Installing pinned Python packages...");
            var pipArgs = new List<string>
            {
                "pip", "install",
                "--python", venvPython,
                "-c", constraintsPath,
                "--extra-index-url", torchIndex,
                "--index-strategy", "unsafe-best-match",
            };
            pipArgs.AddRange(spec.PipPackages);
            await RunProcessLoggedAsync(uvExe, pipArgs, toolDir, root, id, log, ct).ConfigureAwait(false);
            ReportProgress(0.55, "Packages installed.");

            // Step 4: Resumable weight downloads via ai_fetch_weights.py (55% -> 93%)
            string helperScript = ResolveFetchHelperScript()
                ?? throw new FileNotFoundException("Could not locate ai_fetch_weights.py helper script.");

            if (spec.Weights.Length > 0)
            {
                string fetchManifest = Path.Combine(tempRoot, "fetch_manifest.json");
                WriteFetchManifest(fetchManifest, spec, toolDir);
                ReportProgress(0.56, "Downloading model weights...");

                await RunPythonHelperAsync(
                    venvPython,
                    [helperScript, "--fetch", fetchManifest],
                    toolDir,
                    root,
                    log,
                    json => HandleFetchJsonLine(id, json, resumeFloor),
                    ct).ConfigureAwait(false);
            }

            // Step 5: Smoke test & atomic receipt commit (93% -> 100%)
            ReportProgress(0.94, "Verifying packages and model weights...");
            string smokeManifest = Path.Combine(tempRoot, "smoke_manifest.json");
            WriteSmokeManifest(smokeManifest, spec, toolDir, repoDir, expectCuda: hw.Profile != AiComputeProfile.Cpu);

            string? smokeError = null;
            bool smokeOk = false;
            await RunPythonHelperAsync(
                venvPython,
                [helperScript, "--smoke-test", smokeManifest],
                toolDir,
                root,
                log,
                json =>
                {
                    if (string.Equals((string?)json["type"], "smoke", StringComparison.OrdinalIgnoreCase))
                    {
                        smokeOk = (bool?)json["ok"] ?? false;
                        smokeError = (string?)json["error"];
                    }
                },
                ct).ConfigureAwait(false);

            if (!smokeOk)
                throw new InvalidOperationException(smokeError ?? "Post-install verification failed.");

            try { Directory.Delete(tempRoot, recursive: true); } catch { }
            tempRoot = null;

            ReportProgress(0.99, "Finalizing installation...");
            long diskBytes = ComputeDirectorySize(toolDir);
            var receipt = new AiInstallReceipt
            {
                PackageId = spec.Id,
                SpecVersion = 1,
                Profile = hw.Profile,
                PythonVersion = spec.PythonVersion,
                InstalledAtUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                DiskBytes = diskBytes,
                HasRepoDir = spec.UsesRepoDir,
            };

            string receiptPath = Path.Combine(toolDir, ReceiptFileName);
            string tmpReceipt = receiptPath + ".tmp";
            File.WriteAllText(tmpReceipt, JsonConvert.SerializeObject(receipt, ReceiptJson), Encoding.UTF8);
            File.Move(tmpReceipt, receiptPath, overwrite: true);

            log.WriteLine($"=== Verification passed! Total size: {diskBytes / (1024.0 * 1024.0 * 1024.0):0.00} GB ===");

            lock (_gate)
            {
                if (_states.TryGetValue(id, out MutablePackageState? st))
                {
                    st.State = AiPackageState.Installed;
                    st.Progress = 1.0;
                    st.StageText = string.Empty;
                    st.ErrorText = null;
                    st.PendingRepair = false;
                    st.PendingResume = false;
                    st.PauseRequested = false;
                    st.CancelRequested = false;
                    st.SkipCleanupOnCancel = false;
                    st.Receipt = receipt;
                    st.Cts?.Dispose();
                    st.Cts = null;
                }
            }
            NotifyChanged(id);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            bool paused = false;
            bool startCleanup = false;
            string toolDir = ToolDir(root, id);

            lock (_gate)
            {
                if (_states.TryGetValue(id, out MutablePackageState? st))
                {
                    if (st.PauseRequested && !st.CancelRequested)
                    {
                        paused = true;
                        st.State = AiPackageState.Paused;
                        st.PauseRequested = false;
                        st.CancelRequested = false;
                        st.PendingResume = false;
                        st.PendingRepair = isRepair;
                        st.ErrorText = null;
                        st.StageText = FormatPausedStage(st.Progress);
                        st.Cts?.Dispose();
                        st.Cts = null;
                    }
                    else
                    {
                        bool hadReceipt = TryReadReceipt(root, spec) != null;
                        bool skipClean = st.SkipCleanupOnCancel;
                        RestoreIdleStateLocked(st, id);
                        if (!hadReceipt && !skipClean && Directory.Exists(toolDir))
                        {
                            startCleanup = true;
                            st.PendingCleanupTask = DeleteDirectoryQuietlyAsync(toolDir);
                        }
                    }
                }
            }

            if (startCleanup)
                tempRoot = null;

            log?.WriteLine(paused ? "=== Paused by user ===" : "=== Cancelled by user ===");
            NotifyChanged(id);
        }
        catch (Exception ex)
        {
            log?.WriteLine($"=== FAILED: {ex} ===");
            lock (_gate)
            {
                if (_states.TryGetValue(id, out MutablePackageState? st))
                {
                    st.State = AiPackageState.Failed;
                    st.Progress = 0;
                    st.StageText = string.Empty;
                    st.PendingRepair = false;
                    st.PendingResume = false;
                    st.PauseRequested = false;
                    st.CancelRequested = false;
                    st.SkipCleanupOnCancel = false;
                    st.ErrorText = ex.Message;
                    st.LogPath = logPath;
                    st.Cts?.Dispose();
                    st.Cts = null;
                }
            }
            NotifyChanged(id);
        }
        finally
        {
            log?.Dispose();
            if (tempRoot != null)
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    private async Task EnsureVcRuntimeAsync(string root, string id, StreamWriter log, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || AiHardwareProbe.IsVcRuntimeInstalled())
            return;

        string bundledRedist = Path.Combine(AppContext.BaseDirectory, "redist", "vc_redist.x64.exe");
        string bundledRoot = Path.Combine(AppContext.BaseDirectory, "vc_redist.x64.exe");
        string installerPath;

        if (File.Exists(bundledRedist))
        {
            installerPath = bundledRedist;
            log.WriteLine($"Using bundled VC++ Redistributable: {installerPath}");
        }
        else if (File.Exists(bundledRoot))
        {
            installerPath = bundledRoot;
            log.WriteLine($"Using bundled VC++ Redistributable: {installerPath}");
        }
        else
        {
            string redistCacheDir = Path.Combine(root, "cache", "redist");
            Directory.CreateDirectory(redistCacheDir);
            installerPath = Path.Combine(redistCacheDir, "vc_redist.x64.exe");

            bool needsDownload = !File.Exists(installerPath) || new FileInfo(installerPath).Length < 1_000_000;
            if (needsDownload)
            {
                UpdateProgress(id, 0.01, "Downloading Microsoft Visual C++ Runtime...");
                log.WriteLine($"Downloading VC++ Redistributable from {VcRedistUrl}...");
                await DownloadFileAsync(
                    VcRedistUrl,
                    installerPath,
                    p => UpdateProgress(id, 0.01 + (0.02 * p), "Downloading Microsoft Visual C++ Runtime..."),
                    ct).ConfigureAwait(false);
            }
            else
            {
                log.WriteLine($"Using cached VC++ Redistributable: {installerPath}");
            }
        }

        UpdateProgress(id, 0.03, "Installing Microsoft Visual C++ Runtime...");
        const string args = "/install /quiet /norestart";
        log.WriteLine($"> \"{installerPath}\" {args}");

        var psi = new ProcessStartInfo
        {
            FileName = installerPath,
            Arguments = args,
            UseShellExecute = true,
            Verb = "runas",
            CreateNoWindow = true,
        };

        Process? proc;
        try
        {
            proc = Process.Start(psi);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            throw new InvalidOperationException(
                "Administrator permission is required to install the Microsoft Visual C++ Runtime. Click Install again and approve the prompt.",
                ex);
        }

        if (proc == null)
            throw new InvalidOperationException("Failed to launch Microsoft Visual C++ Runtime installer.");

        using (proc)
        {
            lock (_gate)
                _activeProc = proc;

            using CancellationTokenRegistration reg = ct.Register(() => KillProcessTree(proc));
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            log.WriteLine($"VC++ Redistributable installer exited with code {proc.ExitCode}.");
            if (proc.ExitCode is not (0 or 1638 or 3010) && !AiHardwareProbe.IsVcRuntimeInstalled())
                throw new InvalidOperationException($"Microsoft Visual C++ Runtime installer exited with code {proc.ExitCode}. Open the log for details.");
        }
    }

    private async Task<string> EnsureUvAsync(string root, string id, StreamWriter log, CancellationToken ct)
    {
        string exeName = OperatingSystem.IsWindows() ? "uv.exe" : "uv";
        string bundled = Path.Combine(AppContext.BaseDirectory, "uv", exeName);
        if (File.Exists(bundled))
        {
            log.WriteLine($"Using bundled uv: {bundled}");
            return bundled;
        }

        string binDir = Path.Combine(root, "bin");
        Directory.CreateDirectory(binDir);
        string localUv = Path.Combine(binDir, exeName);
        if (File.Exists(localUv))
        {
            log.WriteLine($"Using cached uv: {localUv}");
            return localUv;
        }

        if (!OperatingSystem.IsWindows())
        {
            string? pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrEmpty(pathEnv))
            {
                foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                {
                    string candidate = Path.Combine(dir.Trim('"'), exeName);
                    if (File.Exists(candidate))
                    {
                        log.WriteLine($"Using system uv: {candidate}");
                        return candidate;
                    }
                }
            }
        }

        UpdateProgress(id, 0.02, "Downloading package manager (uv)...");
        if (OperatingSystem.IsWindows())
        {
            string zipPath = Path.Combine(binDir, $"uv_{Guid.NewGuid():N}.zip");
            string tmpExe = Path.Combine(binDir, $"uv_{Guid.NewGuid():N}.exe.tmp");

            try
            {
                await DownloadFileAsync(UvDownloadUrl, zipPath, p =>
                    UpdateProgress(id, 0.02 + (0.05 * p), "Downloading package manager (uv)..."), ct).ConfigureAwait(false);

                using ZipArchive archive = ZipFile.OpenRead(zipPath);
                ZipArchiveEntry? entry = archive.Entries.FirstOrDefault(e =>
                    string.Equals(Path.GetFileName(e.FullName), "uv.exe", StringComparison.OrdinalIgnoreCase));
                if (entry == null)
                    throw new InvalidDataException("Downloaded uv archive did not contain uv.exe.");

                entry.ExtractToFile(tmpExe, overwrite: true);
                File.Move(tmpExe, localUv, overwrite: true);
                log.WriteLine($"Downloaded uv to: {localUv}");
                return localUv;
            }
            finally
            {
                try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { }
                try { if (File.Exists(tmpExe)) File.Delete(tmpExe); } catch { }
            }
        }

        string tarPath = Path.Combine(binDir, $"uv_{Guid.NewGuid():N}.tar.gz");
        try
        {
            await DownloadFileAsync(UvDownloadUrl, tarPath, p =>
                UpdateProgress(id, 0.02 + (0.05 * p), "Downloading package manager (uv)..."), ct).ConfigureAwait(false);

            var psi = new ProcessStartInfo("tar")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("-xzf");
            psi.ArgumentList.Add(tarPath);
            psi.ArgumentList.Add("-C");
            psi.ArgumentList.Add(binDir);
            psi.ArgumentList.Add("--strip-components=1");
            psi.ArgumentList.Add("--wildcards");
            psi.ArgumentList.Add("*/uv");
            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Could not run tar to extract uv.");
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            if (proc.ExitCode != 0 || !File.Exists(localUv))
                throw new InvalidDataException("Downloaded uv archive did not contain uv.");

            File.SetUnixFileMode(localUv,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            log.WriteLine($"Downloaded uv to: {localUv}");
            return localUv;
        }
        finally
        {
            try { if (File.Exists(tarPath)) File.Delete(tarPath); } catch { }
        }
    }

    private void HandleFetchJsonLine(string id, JObject json, double resumeFloor)
    {
        string? type = (string?)json["type"];
        if (!string.Equals(type, "progress", StringComparison.OrdinalIgnoreCase))
            return;

        int targetIdx = (int?)json["target_index"] ?? 0;
        int targetCount = Math.Max(1, (int?)json["target_count"] ?? 1);
        long done = (long?)json["done"] ?? 0;
        long total = (long?)json["total"] ?? 0;
        string file = (string?)json["file"] ?? "weights";

        double targetFrac = total > 0 ? Math.Clamp(done / (double)total, 0.0, 1.0) : 0.0;
        double overall = Math.Clamp((targetIdx + targetFrac) / targetCount, 0.0, 1.0);
        double progress = Math.Max(resumeFloor, 0.56 + (0.37 * overall));

        string sizePart = total > 0
            ? $" ({FormatBytes(done)} / {FormatBytes(total)})"
            : done > 0 ? $" ({FormatBytes(done)})" : string.Empty;
        string shortFile = file.Length > 28 ? file[..25] + "..." : file;
        UpdateProgress(id, progress, $"Downloading {shortFile}{sizePart}...");
    }

    // =========================================================================
    // SUBPROCESS & ARCHIVE HELPERS
    // =========================================================================

    private async Task RunProcessLoggedAsync(
        string exe,
        IReadOnlyList<string> args,
        string workDir,
        string root,
        string packageId,
        StreamWriter log,
        CancellationToken ct)
    {
        var psi = CreateManagedPsi(exe, args, workDir, root);
        log.WriteLine($"> \"{exe}\" {string.Join(' ', args.Select(QuoteArg))}");

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to launch {Path.GetFileName(exe)}");

        lock (_gate)
            _activeProc = proc;

        using CancellationTokenRegistration reg = ct.Register(() => KillProcessTree(proc));

        Task outTask = PumpTextStreamAsync(proc.StandardOutput, log, null);
        Task errTask = PumpTextStreamAsync(proc.StandardError, log, line =>
        {
            if (line.StartsWith("Installed ", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("Downloading ", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("Resolved ", StringComparison.OrdinalIgnoreCase))
            {
                string trimmed = line.Length > 58 ? line[..55] + "..." : line;
                UpdateStageOnly(packageId, trimmed);
            }
        });

        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        await Task.WhenAll(outTask, errTask).ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"{Path.GetFileName(exe)} exited with code {proc.ExitCode}. Open the log for details.");
    }

    private async Task WriteTorchConstraintsAsync(
        string uvExe,
        string venvPython,
        string workDir,
        string root,
        string outPath,
        StreamWriter log,
        CancellationToken ct)
    {
        var psi = CreateManagedPsi(uvExe, ["pip", "freeze", "--python", venvPython], workDir, root);
        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to inspect installed PyTorch packages.");

        lock (_gate)
            _activeProc = proc;
        using CancellationTokenRegistration reg = ct.Register(() => KillProcessTree(proc));

        Task<string> outTask = proc.StandardOutput.ReadToEndAsync(ct);
        Task<string> errTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        string stdout = await outTask.ConfigureAwait(false);
        string stderr = await errTask.ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(stderr))
            log.WriteLine(stderr);
        ct.ThrowIfCancellationRequested();
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"uv pip freeze exited with code {proc.ExitCode}.");

        var pins = new List<string>();
        foreach (string rawLine in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            int eq = line.IndexOf("==", StringComparison.Ordinal);
            if (eq <= 0)
                continue;
            string name = line[..eq].Trim().ToLowerInvariant();
            if (name is "torch" or "torchvision" or "torchaudio")
                pins.Add(line);
        }

        File.WriteAllLines(outPath, pins, Encoding.UTF8);
        log.WriteLine($"Torch constraints: {string.Join(", ", pins)}");
    }

    private async Task RunPythonHelperAsync(
        string pythonExe,
        IReadOnlyList<string> args,
        string workDir,
        string root,
        StreamWriter log,
        Action<JObject> onJson,
        CancellationToken ct)
    {
        var fullArgs = new List<string>(args.Count + 1) { "-u" };
        fullArgs.AddRange(args);

        var psi = CreateManagedPsi(pythonExe, fullArgs, workDir, root);
        log.WriteLine($"> \"{pythonExe}\" {string.Join(' ', fullArgs.Select(QuoteArg))}");

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to launch Python helper.");

        lock (_gate)
            _activeProc = proc;
        using CancellationTokenRegistration reg = ct.Register(() => KillProcessTree(proc));

        string? jsonFailure = null;
        Task errTask = PumpTextStreamAsync(proc.StandardError, log, null);
        Task outTask = Task.Run(async () =>
        {
            while (true)
            {
                string? line = await proc.StandardOutput.ReadLineAsync().ConfigureAwait(false);
                if (line == null)
                    break;
                if (line.StartsWith("SPARKY_JSON:", StringComparison.Ordinal))
                {
                    string rawJson = line["SPARKY_JSON:".Length..];
                    try
                    {
                        var obj = JObject.Parse(rawJson);
                        string? msgType = (string?)obj["type"];
                        if ((string.Equals(msgType, "done", StringComparison.OrdinalIgnoreCase)
                             || string.Equals(msgType, "smoke", StringComparison.OrdinalIgnoreCase))
                            && !((bool?)obj["ok"] ?? true))
                        {
                            jsonFailure = (string?)obj["error"];
                        }
                        onJson(obj);
                    }
                    catch (Exception ex)
                    {
                        log.WriteLine($"[JSON parse warning] {ex.Message}: {rawJson}");
                    }
                }
                else
                {
                    log.WriteLine(line);
                }
            }
        }, CancellationToken.None);

        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        await Task.WhenAll(outTask, errTask).ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();
        if (proc.ExitCode != 0)
            throw new InvalidOperationException(jsonFailure ?? $"Python helper exited with code {proc.ExitCode}. Open the log for details.");
    }

    private static ProcessStartInfo CreateManagedPsi(string exe, IReadOnlyList<string> args, string workDir, string root)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = workDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (string a in args)
            psi.ArgumentList.Add(a);

        ApplyCleanPythonEnvForRoot(psi, root);
        psi.Environment["UV_CACHE_DIR"] = Path.Combine(root, "cache", "uv");
        psi.Environment["UV_PYTHON_INSTALL_DIR"] = Path.Combine(root, "cache", "python");
        psi.Environment["UV_PYTHON_PREFERENCE"] = "only-managed";
        psi.Environment["UV_NO_PROGRESS"] = "1";
        return psi;
    }

    private static void ApplyCleanPythonEnvForRoot(ProcessStartInfo psi, string root)
    {
        string hfCache = Path.Combine(root, "cache", "hf");
        string torchCache = Path.Combine(root, "cache", "torch");
        string msCache = Path.Combine(root, "cache", "ms");
        string tmpDir = Path.Combine(root, "cache", "tmp");

        Directory.CreateDirectory(hfCache);
        Directory.CreateDirectory(torchCache);
        Directory.CreateDirectory(msCache);
        Directory.CreateDirectory(tmpDir);

        foreach (string key in new[] { "PYTHONPATH", "PYTHONHOME", "VIRTUAL_ENV", "CONDA_PREFIX", "CONDA_DEFAULT_ENV", "_OLD_VIRTUAL_PATH" })
            psi.Environment.Remove(key);

        psi.Environment["PYTHONNOUSERSITE"] = "1";
        psi.Environment["PYTHONUTF8"] = "1";
        psi.Environment["HF_HUB_DISABLE_SYMLINKS_WARNING"] = "1";
        psi.Environment["CUDA_MODULE_LOADING"] = "LAZY";
        psi.Environment["HF_HOME"] = hfCache;
        ApplyHfTokenFallback(psi, hfCache);
        psi.Environment["TORCH_HOME"] = torchCache;
        psi.Environment["MODELSCOPE_CACHE"] = msCache;
        psi.Environment["TMP"] = tmpDir;
        psi.Environment["TEMP"] = tmpDir;
    }

    private static void ApplyHfTokenFallback(ProcessStartInfo psi, string hfCache)
    {
        bool hasToken = psi.Environment.TryGetValue("HF_TOKEN", out string? t) && !string.IsNullOrWhiteSpace(t);
        bool hasTokenPath = psi.Environment.TryGetValue("HF_TOKEN_PATH", out string? tp) && !string.IsNullOrWhiteSpace(tp);
        if (hasToken || hasTokenPath || File.Exists(Path.Combine(hfCache, "token")))
            return;

        string defaultTokenPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".cache",
            "huggingface",
            "token");
        if (File.Exists(defaultTokenPath))
            psi.Environment["HF_TOKEN_PATH"] = defaultTokenPath;
    }

    private static async Task PumpTextStreamAsync(StreamReader reader, StreamWriter log, Action<string>? onLine)
    {
        while (true)
        {
            string? line = await reader.ReadLineAsync().ConfigureAwait(false);
            if (line == null)
                break;
            log.WriteLine(line);
            onLine?.Invoke(line);
        }
    }

    private static async Task DownloadFileAsync(string url, string destPath, Action<double>? onProgress, CancellationToken ct)
    {
        string partPath = destPath + ".part";
        using HttpResponseMessage resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        long? total = resp.Content.Headers.ContentLength;
        await using Stream net = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using (var fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        {
            byte[] buf = new byte[81920];
            long done = 0;
            long lastReportMs = 0;
            var sw = Stopwatch.StartNew();

            while (true)
            {
                int read = await net.ReadAsync(buf, ct).ConfigureAwait(false);
                if (read <= 0)
                    break;
                await fs.WriteAsync(buf.AsMemory(0, read), ct).ConfigureAwait(false);
                done += read;

                if (total > 0 && sw.ElapsedMilliseconds - lastReportMs >= 120)
                {
                    lastReportMs = sw.ElapsedMilliseconds;
                    onProgress?.Invoke(Math.Clamp(done / (double)total.Value, 0.0, 1.0));
                }
            }
        }

        File.Move(partPath, destPath, overwrite: true);
        onProgress?.Invoke(1.0);
    }

    private static void ExtractGitHubArchive(string zipPath, string repoDir)
    {
        Directory.CreateDirectory(repoDir);
        string fullRepoRoot = Path.GetFullPath(repoDir)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;

        using ZipArchive archive = ZipFile.OpenRead(zipPath);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name))
                continue; // directory entry

            string norm = entry.FullName.Replace('\\', '/');
            int firstSlash = norm.IndexOf('/');
            string rel = firstSlash >= 0 ? norm[(firstSlash + 1)..] : norm;
            if (string.IsNullOrWhiteSpace(rel))
                continue;

            string targetPath = Path.GetFullPath(Path.Combine(repoDir, rel.Replace('/', Path.DirectorySeparatorChar)));
            if (!targetPath.StartsWith(fullRepoRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Archive entry escaped target directory: {entry.FullName}");

            string? parent = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);

            entry.ExtractToFile(targetPath, overwrite: true);
        }
    }

    private static void WriteFetchManifest(string outPath, AiPackageSpec spec, string toolDir)
    {
        var targets = new JArray();
        foreach (AiWeightTarget t in spec.Weights)
        {
            var obj = new JObject { ["kind"] = t.Kind };
            if (!string.IsNullOrWhiteSpace(t.RepoId))
                obj["repo_id"] = t.RepoId;
            if (!string.IsNullOrWhiteSpace(t.Filename))
                obj["filename"] = t.Filename;
            if (!string.IsNullOrWhiteSpace(t.Url))
                obj["url"] = t.Url;
            if (!string.IsNullOrWhiteSpace(t.LocalSubdir))
                obj["local_dir"] = Path.Combine(toolDir, t.LocalSubdir.Replace('/', Path.DirectorySeparatorChar));
            if (!string.IsNullOrWhiteSpace(t.DestRelativePath))
                obj["dest_path"] = Path.Combine(toolDir, t.DestRelativePath.Replace('/', Path.DirectorySeparatorChar));
            if (t.IgnorePatterns != null)
                obj["ignore_patterns"] = new JArray(t.IgnorePatterns);
            if (t.AllowPatterns != null)
                obj["allow_patterns"] = new JArray(t.AllowPatterns);
            targets.Add(obj);
        }

        var rootObj = new JObject { ["targets"] = targets };
        File.WriteAllText(outPath, rootObj.ToString(Formatting.Indented), Encoding.UTF8);
    }

    private static void WriteSmokeManifest(string outPath, AiPackageSpec spec, string toolDir, string repoDir, bool expectCuda)
    {
        var sysPaths = new JArray();
        if (spec.UsesRepoDir)
        {
            foreach (string sub in spec.RepoSysPathSubdirs)
            {
                string full = string.IsNullOrWhiteSpace(sub) ? repoDir : Path.Combine(repoDir, sub);
                sysPaths.Add(full);
            }
        }

        var reqFiles = new JArray();
        foreach (string rel in spec.RequiredFiles)
            reqFiles.Add(Path.Combine(toolDir, rel.Replace('/', Path.DirectorySeparatorChar)));

        var rootObj = new JObject
        {
            ["repo_dir"] = spec.UsesRepoDir ? repoDir : toolDir,
            ["sys_paths"] = sysPaths,
            ["required_files"] = reqFiles,
            ["setup_code"] = spec.PostInstallCode ?? string.Empty,
            ["code"] = spec.SmokeTestCode,
            ["expect_cuda"] = expectCuda,
        };
        File.WriteAllText(outPath, rootObj.ToString(Formatting.Indented), Encoding.UTF8);
    }

    // =========================================================================
    // STATE, RECEIPTS & DISK HELPERS
    // =========================================================================

    private void OnSettingsChanged(AppSettings _) => RefreshFromDisk();

    private void RefreshFromDiskIfIdle()
    {
        bool changed = false;
        lock (_gate)
        {
            if (!HasActiveInstallsLocked())
            {
                string target = SparkyPaths.AiModelsRoot;
                bool rootChanged = !string.Equals(_currentRoot, target, StringComparison.OrdinalIgnoreCase);
                if (rootChanged)
                {
                    _currentRoot = target;
                    changed = ReloadReceiptsLocked(preservePaused: !rootChanged);
                }
            }
        }
        if (changed)
            NotifyChanged(null);
    }

    private bool ReloadReceiptsLocked(bool preservePaused = true)
    {
        bool anyChanged = false;
        foreach (AiPackageSpec spec in AiPackageCatalog.All)
        {
            if (!_states.TryGetValue(spec.Id, out MutablePackageState? st))
                continue;
            if (st.State is AiPackageState.Queued or AiPackageState.Installing or AiPackageState.Repairing)
                continue;

            AiInstallReceipt? loaded = TryReadReceipt(_currentRoot, spec);
            if (preservePaused && st.State == AiPackageState.Paused && loaded == null)
                continue;

            AiPackageState nextState = loaded != null ? AiPackageState.Installed : AiPackageState.NotInstalled;

            if (st.State != nextState || st.Receipt?.InstalledAtUtc != loaded?.InstalledAtUtc)
            {
                st.Receipt = loaded;
                st.State = nextState;
                st.Progress = loaded != null ? 1.0 : 0.0;
                st.StageText = string.Empty;
                st.ErrorText = null;
                st.PendingRepair = false;
                st.PendingResume = false;
                st.PauseRequested = false;
                st.CancelRequested = false;
                st.SkipCleanupOnCancel = false;
                anyChanged = true;
            }
        }
        return anyChanged;
    }

    private void RemoveFromQueueLocked(string id)
    {
        var remaining = new Queue<(string Id, bool IsRepair, bool IsResume)>();
        while (_queue.Count > 0)
        {
            var item = _queue.Dequeue();
            if (!string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase))
                remaining.Enqueue(item);
        }
        while (remaining.Count > 0)
            _queue.Enqueue(remaining.Dequeue());
    }

    private void RestoreIdleStateLocked(MutablePackageState st, string id)
    {
        AiInstallReceipt? existing = TryReadReceipt(_currentRoot, AiPackageCatalog.TryGet(id));
        st.Receipt = existing;
        st.State = existing != null ? AiPackageState.Installed : AiPackageState.NotInstalled;
        st.Progress = existing != null ? 1.0 : 0.0;
        st.StageText = string.Empty;
        st.ErrorText = null;
        st.PendingRepair = false;
        st.PendingResume = false;
        st.PauseRequested = false;
        st.CancelRequested = false;
        st.SkipCleanupOnCancel = false;
        st.Cts?.Dispose();
        st.Cts = null;
    }

    private bool HasActiveInstallsLocked() =>
        _workerRunning || _queue.Count > 0 || _states.Values.Any(s =>
            s.State is AiPackageState.Queued or AiPackageState.Installing or AiPackageState.Repairing);

    private void UpdateProgress(string id, double progress, string stageText)
    {
        bool updated = false;
        lock (_gate)
        {
            if (_states.TryGetValue(id, out MutablePackageState? st)
                && st.State is AiPackageState.Installing or AiPackageState.Repairing
                && !st.PauseRequested
                && !st.CancelRequested)
            {
                st.Progress = Math.Clamp(progress, 0.0, 1.0);
                st.StageText = stageText;
                updated = true;
            }
        }
        if (updated)
            NotifyChanged(id);
    }

    private void UpdateStageOnly(string id, string stageText)
    {
        bool updated = false;
        lock (_gate)
        {
            if (_states.TryGetValue(id, out MutablePackageState? st)
                && st.State is AiPackageState.Installing or AiPackageState.Repairing
                && !st.PauseRequested
                && !st.CancelRequested)
            {
                st.StageText = stageText;
                updated = true;
            }
        }
        if (updated)
            NotifyChanged(id);
    }

    private static string FormatPausedStage(double progress)
    {
        double clamped = Math.Clamp(progress, 0.0, 1.0);
        int pct = (int)Math.Round(clamped * 100);
        return pct > 0
            ? $"Paused at {pct}% — click Resume to continue"
            : "Paused — click Resume to continue";
    }

    private static async Task DeleteDirectoryQuietlyAsync(string dir)
    {
        try
        {
            await DeleteDirectoryWithRetriesAsync(dir).ConfigureAwait(false);
        }
        catch { }
    }

    private void NotifyChanged(string? packageId)
    {
        try { Changed?.Invoke(packageId); }
        catch (Exception ex) { Console.Error.WriteLine($"[AiInstallService] Listener error: {ex.Message}"); }
    }

    private static string ToolDir(string root, string id) => Path.Combine(root, "tools", id);

    private static AiInstallReceipt? TryReadReceipt(string root, AiPackageSpec? spec)
    {
        if (spec == null)
            return null;
        string toolDir = ToolDir(root, spec.Id);
        string receiptPath = Path.Combine(toolDir, ReceiptFileName);
        string py = SparkyPaths.VenvPythonPath(Path.Combine(toolDir, ".venv"));
        string workDir = spec.UsesRepoDir ? Path.Combine(toolDir, "repo") : toolDir;

        if (!File.Exists(receiptPath) || !File.Exists(py) || !Directory.Exists(workDir))
            return null;

        try
        {
            string raw = File.ReadAllText(receiptPath, Encoding.UTF8);
            return JsonConvert.DeserializeObject<AiInstallReceipt>(raw, ReceiptJson);
        }
        catch
        {
            return null;
        }
    }

    private static void EnsureRootDirectories(string root)
    {
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.Combine(root, "bin"));
        Directory.CreateDirectory(Path.Combine(root, "logs"));
        Directory.CreateDirectory(Path.Combine(root, "tools"));
        Directory.CreateDirectory(Path.Combine(root, "cache", "uv"));
        Directory.CreateDirectory(Path.Combine(root, "cache", "python"));
        Directory.CreateDirectory(Path.Combine(root, "cache", "hf"));
        Directory.CreateDirectory(Path.Combine(root, "cache", "torch"));
        Directory.CreateDirectory(Path.Combine(root, "cache", "ms"));
        Directory.CreateDirectory(Path.Combine(root, "cache", "tmp"));
    }

    private static void EnsureDiskSpace(string root, double estimatedSizeGb)
    {
        try
        {
            string? driveRoot = Path.GetPathRoot(Path.GetFullPath(root));
            if (string.IsNullOrWhiteSpace(driveRoot))
                return;
            var drive = new DriveInfo(driveRoot);
            if (!drive.IsReady)
                return;
            double freeGb = drive.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
            double minRequired = Math.Max(2.0, estimatedSizeGb * 0.5);
            if (freeGb < minRequired)
            {
                throw new IOException(
                    $"Not enough free space on {driveRoot} ({freeGb:0.1} GB free; need at least {minRequired:0.1} GB). Choose another AI models folder.");
            }
        }
        catch (IOException)
        {
            throw;
        }
        catch { }
    }

    private static async Task DeleteDirectoryWithRetriesAsync(string dir)
    {
        if (!Directory.Exists(dir))
            return;

        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                ClearReadOnlyAttributes(dir);
                Directory.Delete(dir, recursive: true);
                return;
            }
            catch (Exception) when (attempt < 4)
            {
                await Task.Delay(300).ConfigureAwait(false);
            }
        }
    }

    private static void ClearReadOnlyAttributes(string dir)
    {
        try
        {
            foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                FileAttributes attr = File.GetAttributes(file);
                if ((attr & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(file, attr & ~FileAttributes.ReadOnly);
            }
        }
        catch { }
    }

    private static long ComputeDirectorySize(string dir)
    {
        try
        {
            if (!Directory.Exists(dir))
                return 0;
            long total = 0;
            foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(file).Length; }
                catch { }
            }
            return total;
        }
        catch
        {
            return 0;
        }
    }

    private static void KillProcessTree(Process? proc)
    {
        if (proc == null)
            return;
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch { }
    }

    private static string? ResolveFetchHelperScript([CallerFilePath] string callerPath = "")
    {
        if (!string.IsNullOrEmpty(callerPath))
        {
            string? callerDir = Path.GetDirectoryName(callerPath);
            if (!string.IsNullOrEmpty(callerDir))
            {
                string nextToSource = Path.Combine(callerDir, "ai_fetch_weights.py");
                if (File.Exists(nextToSource))
                    return nextToSource;
            }
        }

        string nextToRel = Path.Combine(AppContext.BaseDirectory, "Features", "Shared", "Services", "AiInstaller", "ai_fetch_weights.py");
        if (File.Exists(nextToRel))
            return nextToRel;

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 6 && dir != null; i++, dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "Features", "Shared", "Services", "AiInstaller", "ai_fetch_weights.py");
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("SparkyEdit-AiInstaller/1.0");
        return client;
    }

    private static string QuoteArg(string arg) =>
        arg.Contains(' ') || arg.Contains('"') ? $"\"{arg.Replace("\"", "\\\"")}\"" : arg;

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024)
            return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.00} GB";
        if (bytes >= 1024L * 1024)
            return $"{bytes / (1024.0 * 1024.0):0.0} MB";
        if (bytes >= 1024L)
            return $"{bytes / 1024.0:0} KB";
        return $"{bytes} B";
    }
}
