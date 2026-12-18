namespace SparkyEdit.Features;

using Avalonia.Threading;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetCore = SparkyEdit.AssetPanel.Core;

/// <summary>
/// Saves and loads a project (.sparky). See Save.Blueprint.cs for the format, the rules and the algorithms.
/// Every command runs on the UI thread; file IO and parsing run on a background task. One command at a time
/// (<see cref="_gate"/>), so two writers can never race and a save never sees a half-swapped project.
/// </summary>
public sealed class SaveService : ISaveOperations, ISingleton<SaveService>
{
    public static SaveService Instance { get; } = new();

    private static readonly string WriterId =
        $"SparkyEdit {typeof(SaveService).Assembly.GetName().Version?.ToString(3) ?? "?"}";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _savedPoolRevision;
    private int _savedTrackRevision;
    private int _savedRotoRevision;
    private int _savedFolderRevision;
    private int _savedCustomRevision;

    /// <summary>Changes whenever the custom effects or transitions were made or replaced by the user (the project then has unsaved changes).</summary>
    private static int CustomRevision => SparkyEdit.EffectsPanel.EffectLibrary.CustomRevision + SparkyEdit.TransitionsPanel.TransitionLibrary.CustomRevision;
    private bool _forceDirty; // the last save failed: whatever History says, the file on disk is not up to date
    private bool _lastDirty;

    private SaveService()
    {
        _savedPoolRevision = AssetCore.Instance.Revision;

        // Anything that can change "is there something to lose?": undo history (edits, undo, redo, save marks) and the asset pool
        TimelineEditor.History.Changed += OnDirtySourceChanged;
        AssetCore.Instance.PoolChanged += OnDirtySourceChanged;
        SparkyEdit.Tracking.TrackLibrary.Changed += OnDirtySourceChanged;
        SparkyEdit.RotoPanel.RotoLibrary.Changed += OnDirtySourceChanged;
        SparkyEdit.EffectsPanel.EffectLibrary.Changed += OnDirtySourceChanged;
        SparkyEdit.TransitionsPanel.TransitionLibrary.Changed += OnDirtySourceChanged;
        SparkyEdit.AssetPanel.AssetFolders.Changed += OnDirtySourceChanged;
        ProjectContext.Instance.Changed += () => StateChanged?.Invoke();
    }

    public string? CurrentPath => ProjectContext.Instance.Path;

    public bool IsDirty => ComputeDirty();

    /// <summary>True while a save / open / new is running (they run one at a time).</summary>
    public bool IsBusy => _gate.CurrentCount == 0;

    public event Action? StateChanged;
    public event Action<SaveResult>? Saved;
    public event Action<LoadResult>? Opened;

    // =========================================================================
    // DIRTY TRACKING
    // =========================================================================

    private bool ComputeDirty()
    {
        if (_forceDirty || AssetCore.Instance.Revision != Volatile.Read(ref _savedPoolRevision) || SparkyEdit.Tracking.TrackLibrary.Revision != _savedTrackRevision || SparkyEdit.RotoPanel.RotoLibrary.Revision != _savedRotoRevision || SparkyEdit.AssetPanel.AssetFolders.Revision != _savedFolderRevision || CustomRevision != _savedCustomRevision)
            return true;

        foreach (Timeline timeline in TimelineEditor.Timeline.GetAll())
        {
            if (TimelineEditor.History.IsDirty(timeline))
                return true;
        }
        return false;
    }

    /// <summary>May be raised from a background thread (asset import), so hop to the UI thread first.</summary>
    private void OnDirtySourceChanged()
    {
        if (Dispatcher.UIThread.CheckAccess())
            RefreshDirty();
        else
            Dispatcher.UIThread.Post(RefreshDirty);
    }

    private void RefreshDirty()
    {
        bool dirty = ComputeDirty();
        if (dirty == _lastDirty)
            return;

        _lastDirty = dirty;
        StateChanged?.Invoke();
    }

    // =========================================================================
    // SAVE
    // =========================================================================

    public async Task<SaveResult> SaveAsync(CancellationToken ct = default)
    {
        string? path = CurrentPath;
        return path == null ? await SaveAsAsync(ct) : await SaveToAsync(path, makeCurrent: true, ct);
    }

    public async Task<SaveResult> SaveAsAsync(CancellationToken ct = default)
    {
        // The picker opens in the open project's own folder, or in the projects root (Documents/SparkyEdit by default)
        string? startFolder = CurrentPath != null ? Path.GetDirectoryName(CurrentPath) : null;
        startFolder ??= SparkyPaths.ProjectsRoot;

        string? picked = await SparkyDialogs.PickSavePathAsync(SparkyPaths.SuggestedFileName(ProjectContext.Instance.Name), startFolder);
        if (picked == null)
            return new SaveResult(SaveOutcome.Cancelled);

        // Saved directly in the projects root -> Root/Name/Name.sparky (a folder per project). Anywhere else: as chosen.
        string path = SparkyPaths.ResolveSavePath(WithExtension(picked), out bool renamed);
        if (renamed)
        {
            Notify(
                NotificationType.Information,
                "Project name already in use",
                $"Saved as \"{Path.GetFileNameWithoutExtension(path)}\" so the existing project is not overwritten."
            );
        }

        return await SaveToAsync(path, makeCurrent: true, ct);
    }

    public Task<SaveResult> SaveCopyAsync(string path, CancellationToken ct = default) =>
        SaveToAsync(WithExtension(path), makeCurrent: false, ct);

    /// <summary>Writes the autosave sidecar without clearing dirty state or overwriting the main project file.</summary>
    public async Task<SaveResult> SaveAutosaveAsync(CancellationToken ct = default)
    {
        string? path = CurrentPath;
        if (path == null)
            return new SaveResult(SaveOutcome.Cancelled);

        await _gate.WaitAsync(ct);
        try
        {
            string autosavePath = CrashRecovery.AutosavePathOf(path);
            SparkyFile file = SparkyMapper.Snapshot(ProjectContext.Instance.Name, WriterId, path);
            try
            {
                await Task.Run(() => SparkyIo.Write(autosavePath, file), CancellationToken.None);
                return new SaveResult(SaveOutcome.Saved, autosavePath);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[AutoSave] Failed writing '{autosavePath}': {ex.Message}");
                return new SaveResult(SaveOutcome.Failed, autosavePath, ex);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public void OnCleanShutdown()
    {
        string? path = CurrentPath;
        if (path == null)
            return;

        CrashRecovery.ReleaseLock(path);
        if (!IsDirty)
            CrashRecovery.ClearAutosave(path);
    }

    private async Task<SaveResult> SaveToAsync(string path, bool makeCurrent, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            // 1. UI thread: copy everything out of the live model. From here on the user may keep editing.
            string name = makeCurrent ? Path.GetFileNameWithoutExtension(path) : ProjectContext.Instance.Name;
            SparkyFile file = SparkyMapper.Snapshot(name, WriterId, path);
            // Linked projects that were edited in their own tab: their changes go into their own files after this one
            List<LinkedWrite> linkedWrites = makeCurrent ? SparkyMapper.SnapshotLinkedWrites(path) : [];

            if (makeCurrent)
            {
                // The saved state is the one just snapshotted, so edits made while the file is being written
                // correctly stay "unsaved". A failed write undoes this below through _forceDirty.
                _savedPoolRevision = AssetCore.Instance.Revision;
                _savedTrackRevision = SparkyEdit.Tracking.TrackLibrary.Revision;
                _savedRotoRevision = SparkyEdit.RotoPanel.RotoLibrary.Revision;
                _savedFolderRevision = SparkyEdit.AssetPanel.AssetFolders.Revision;
                _savedCustomRevision = CustomRevision;
                // (an edited linked project is marked saved once its own file is written, below)
                HashSet<Timeline> pendingLinked = [.. linkedWrites.Select(l => l.Project.Timeline)];
                foreach (Timeline timeline in TimelineEditor.Timeline.GetAll())
                {
                    if (!pendingLinked.Contains(timeline))
                        TimelineEditor.History.MarkSaved(timeline);
                }
            }

            // 2. Background: serialize + atomic write
            try
            {
                await Task.Run(() => SparkyIo.Write(path, file), CancellationToken.None);
            }
            catch (Exception ex)
            {
                SparkyFileError error = ex is SparkyFileException sfe
                    ? sfe.Error
                    : new SparkyFileError(SparkyFileErrorCode.WriteFailed, $"Could not save '{path}': {ex.Message}", ex);

                Debug.WriteLine($"[Save] {error.Code}: {error.Message}");
                if (makeCurrent)
                    _forceDirty = true;

                string message = error.Message;
                if (error.Code == SparkyFileErrorCode.WriteFailed && SparkyPaths.IsLikelyCloudSynced(path))
                    message += "\nThis folder is synced by OneDrive, which can briefly lock files. Try saving again in a moment.";

                Notify(NotificationType.Error, "Could not save project", message);
                var failed = new SaveResult(SaveOutcome.Failed, path, error.Inner ?? ex);
                RefreshDirty();
                Saved?.Invoke(failed);
                return failed;
            }

            // 2b. The linked projects edited in a tab: each one is written into its own file
            bool linkedFailed = false;
            foreach (LinkedWrite linked in linkedWrites)
            {
                try
                {
                    await Task.Run(() => SparkyMapper.WriteLinked(linked), CancellationToken.None);
                    TimelineEditor.History.MarkSaved(linked.Project.Timeline);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SparkyFileException)
                {
                    linkedFailed = true;
                    Debug.WriteLine($"[Save] linked project '{linked.Project.Name}': {ex.Message}");
                    Notify(NotificationType.Error, "Could not save linked project", $"'{linked.Project.Name}': {ex.Message}");
                }
            }

            // 3. UI thread again: the file is on disk
            if (makeCurrent)
            {
                _forceDirty = linkedFailed; // a linked project that could not be written stays unsaved
                ProjectContext.Instance.Name = name;
                ProjectContext.Instance.Path = path;

                // Save As gave the project a new name: its own sequence (the first timeline) follows it
                IReadOnlyList<Timeline> all = TimelineEditor.Timeline.GetAll();
                if (all.Count > 0)
                    TimelineEditor.Timeline.SetName(name, all[0]);

                CrashRecovery.ClearAutosave(path);
                CrashRecovery.AcquireLock(path);
            }

            var result = new SaveResult(SaveOutcome.Saved, path);
            RefreshDirty();
            StateChanged?.Invoke();
            Saved?.Invoke(result);

            // The startup window shows the playhead frame of the last save. Fire and forget: it never delays or fails a save.
            if (makeCurrent)
                _ = ProjectThumbnail.CaptureAsync(path);
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    // =========================================================================
    // OPEN / NEW
    // =========================================================================

    public async Task<LoadResult> OpenAsync(string? path = null, CancellationToken ct = default)
    {
        if (!await ConfirmCanDiscardAsync())
            return new LoadResult(LoadOutcome.Cancelled);

        path ??= await SparkyDialogs.PickOpenPathAsync(SparkyPaths.ProjectsRoot);
        if (path == null)
            return new LoadResult(LoadOutcome.Cancelled);

        // Leaving the current project: its thumbnail gets the last playhead frame (only once the user has really chosen to go on)
        await ProjectThumbnail.CaptureOnLeaveAsync(CurrentPath);

        bool useAutosave = false;
        string loadPath = path;
        if (CrashRecovery.HasPendingRecovery(path, out string autosavePath))
        {
            bool recover = await SparkyDialogs.ConfirmAsync(
                "Recover unsaved changes?",
                $"An autosave was found for '{Path.GetFileNameWithoutExtension(path)}'.\n\nRecover the autosaved session or discard it and open the last saved file?",
                "Recover",
                danger: false,
                cancelText: "Discard"
            );
            if (recover)
            {
                loadPath = autosavePath;
                useAutosave = true;
            }
            else
            {
                CrashRecovery.ClearAutosave(path);
            }
        }

        await _gate.WaitAsync(ct);
        try
        {
            var warnings = new List<LoadWarning>();
            LoadedProject project;

            try
            {
                // Read, migrate, validate and build everything off the UI thread. Nothing of the open project is touched yet.
                project = await Task.Run(
                    () =>
                    {
                        SparkyFile file = SparkyIo.Read(loadPath);
                        SparkyValidator.Preflight(file);
                        return SparkyMapper.Build(file, path, warnings);
                    },
                    ct
                );
            }
            catch (OperationCanceledException)
            {
                return new LoadResult(LoadOutcome.Cancelled);
            }
            catch (Exception ex)
            {
                SparkyFileError error = ex is SparkyFileException sfe
                    ? sfe.Error
                    : new SparkyFileError(SparkyFileErrorCode.Corrupt, $"The project could not be loaded: {ex.Message}", ex);

                Debug.WriteLine($"[Open] {error.Code}: {error.Message}");
                Notify(NotificationType.Error, "Could not open project", error.Message);
                var failed = new LoadResult(LoadOutcome.Failed, path, Error: error);
                Opened?.Invoke(failed);
                return failed;
            }

            // The project is complete and valid: swap it in (UI thread, one place)
            Swap(project, path);
            if (useAutosave)
            {
                _forceDirty = true;
                RefreshDirty();
                StateChanged?.Invoke();
            }
            _ = ProjectThumbnail.CaptureWhenReadyAsync(path); // gives projects without a thumbnail one as soon as the viewer is ready

            foreach (LoadWarning w in warnings)
                Debug.WriteLine($"[Open] {w.Kind}: {w.Message}");

            // Missing cache files are not a problem for the user: they are made again right now (see below).
            var problems = warnings.Where(w => w.Kind != LoadWarningKind.CacheMissing).ToList();
            if (problems.Count > 0)
            {
                string first = string.Join("\n", problems.Take(2).Select(w => w.Message));
                string more = problems.Count > 2 ? $"\n...and {problems.Count - 2} more." : string.Empty;
                Notify(
                    NotificationType.Warning,
                    problems.Count == 1 ? "Opened with 1 problem" : $"Opened with {problems.Count} problems",
                    first + more,
                    durationMs: 9000
                );
            }

            if (project.CacheMissingAssets.Count > 0)
                StartCacheRegeneration(project.CacheMissingAssets);

            var result = new LoadResult(
                problems.Count > 0 ? LoadOutcome.LoadedWithWarnings : LoadOutcome.Loaded,
                path,
                warnings
            );
            Opened?.Invoke(result);
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    // =========================================================================
    // CACHE REBUILD
    // =========================================================================

    private CancellationTokenSource? _regenCts;

    /// <summary>
    /// The project was opened and the cache files of some assets are gone (cache deleted, or moved away). Makes them again in
    /// the background: the project is already usable, the cards show progress and the timeline picks the files up when done.
    /// Cancelled when another project is swapped in.
    /// </summary>
    private void StartCacheRegeneration(IReadOnlyList<SparkyEdit.AssetPanel.Asset> assets)
    {
        var cts = new CancellationTokenSource();
        _regenCts = cts;

        Notify(
            NotificationType.Information,
            "Rebuilding media cache",
            assets.Count == 1
                ? $"The cache of '{assets[0].Name}' was missing. It is being made again."
                : $"The cache of {assets.Count} files was missing. It is being made again."
        );

        _ = RegenerateCacheAsync(assets, cts, CacheService.BeginBusy());
    }

    private async Task RegenerateCacheAsync(IReadOnlyList<SparkyEdit.AssetPanel.Asset> assets, CancellationTokenSource cts, IDisposable busy)
    {
        try
        {
            int failed = await AssetCore.Instance.RegenerateAsync(assets, cancellationToken: cts.Token);
            if (cts.IsCancellationRequested)
                return;

            // Clips and the renderer copied / remembered the old (missing) paths: look again
            TimelineContext.Instance.RefreshCachedMedia?.Invoke();

            if (failed > 0)
            {
                Notify(
                    NotificationType.Warning,
                    "Media cache not fully rebuilt",
                    failed == 1
                        ? "1 file could not be processed again. It stays usable, but may show no thumbnail or waveform."
                        : $"{failed} files could not be processed again. They stay usable, but may show no thumbnails or waveforms.",
                    durationMs: 9000
                );
            }
        }
        catch (OperationCanceledException)
        {
            // another project was opened
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Cache] Rebuild failed: {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_regenCts, cts))
                _regenCts = null;
            cts.Dispose();
            busy.Dispose();
        }
    }

    public async Task<bool> NewProjectAsync()
    {
        if (!await ConfirmCanDiscardAsync())
            return false;

        await ProjectThumbnail.CaptureOnLeaveAsync(CurrentPath);

        await _gate.WaitAsync();
        try
        {
            // The project's own sequence is named like the project
            var timeline = new Timeline { Name = "Untitled" };
            Swap(
                new LoadedProject
                {
                    Name = "Untitled",
                    PoolAssets = [],
                    FailedAssets = new Dictionary<int, string>(),
                    Timelines = [timeline],
                    Active = timeline,
                    Views = new Dictionary<int, TimelineViewDto>(),
                },
                path: null
            );

            Opened?.Invoke(new LoadResult(LoadOutcome.Loaded));
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> NewProjectAsync(NewProjectOptions options)
    {
        string path;
        try
        {
            // Resolved again here (not trusted from the window): two instances may have raced for the same name since the preview.
            path = SparkyPaths.ResolveNewProjectPath(options.Folder, options.Name, out _);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            Notify(NotificationType.Error, "Could not create project", $"The folder '{options.Folder}' is not valid.");
            return false;
        }

        await ProjectThumbnail.CaptureOnLeaveAsync(CurrentPath);

        await _gate.WaitAsync();
        try
        {
            // The project's own sequence is named like the project
            var timeline = new Timeline
            {
                Name = Path.GetFileNameWithoutExtension(path),
                FrameRate = options.FrameRate,
                Width = ProjectResolution.Clamp(options.Width),
                Height = ProjectResolution.Clamp(options.Height),
                SampleRate = ProjectAudio.Normalize(options.SampleRate),
            };
            Swap(
                new LoadedProject
                {
                    Name = Path.GetFileNameWithoutExtension(path),
                    PoolAssets = [],
                    FailedAssets = new Dictionary<int, string>(),
                    Timelines = [timeline],
                    Active = timeline,
                    Views = new Dictionary<int, TimelineViewDto>(),
                },
                path: null
            );
            Opened?.Invoke(new LoadResult(LoadOutcome.Loaded));
        }
        finally
        {
            _gate.Release(); // SaveToAsync takes the same (non-reentrant) gate
        }

        // The first save gives the project its path (-> recent list) and creates its folder. If it fails the project stays open
        // and unsaved, and SaveToAsync has already told the user.
        SaveResult saved = await SaveToAsync(path, makeCurrent: true, CancellationToken.None);
        return saved.Outcome == SaveOutcome.Saved;
    }

    /// <summary>
    /// Replaces the whole app state with a finished project. Order matters (see the blueprint, section 6): engine data
    /// first, then history, then the panels that draw it. Loading is not an edit, so no undo step is recorded.
    /// </summary>
    private void Swap(LoadedProject project, string? path)
    {
        // Things that still point at the old project
        _regenCts?.Cancel(); // a cache rebuild of the old project must not report into the new one
        PlaybackManager.Instance.StopPlayback();
        if (SessionManager.Instance.IsActive)
            SessionManager.Instance.Cancel();
        TimelineClipboard.Current = null;

        // The first timeline is the project's own sequence: it always carries the project's name (older files called it "Main Sequence")
        if (project.Timelines.Count > 0 && !string.IsNullOrWhiteSpace(project.Name))
            project.Timelines[0].Name = project.Name;

        SparkyEdit.AssetPanel.AssetFolders.ReplaceAll(project.AssetFolders.Select(f => (f.Path, (IEnumerable<int>)f.Assets))); // before the pool: the panel then knows the folders when its cards are made
        AssetCore.Instance.ReplaceAll(project.PoolAssets, project.FailedAssets);
        TimelineEditor.Timeline.ReplaceAll(project.Timelines, project.Active);
        SparkyEdit.Tracking.TrackLibrary.ReplaceAll(project.TrackAssets);
        SparkyEdit.RotoPanel.RotoLibrary.ReplaceAll(project.RotoAssets);
        // The custom effects and transitions belong to the project: the ones of the project that was open go, the ones saved in this one come in (built-in ones are never touched)
        SparkyEdit.EffectsPanel.EffectLibrary.ReplaceProjectCustom(project.CustomEffects);
        SparkyEdit.TransitionsPanel.TransitionLibrary.ReplaceProjectCustom(project.CustomTransitions);
        foreach (Timeline timeline in project.Timelines)
            SparkyEdit.Tracking.TrackLinkSync.Prime(timeline);

        TimelineEditor.History.ClearAll();
        foreach (Timeline timeline in project.Timelines)
            TimelineEditor.History.MarkSaved(timeline);

        project.Views.TryGetValue(project.Active.Id, out TimelineViewDto? view);
        TimelineContext.Instance.RebindTimeline?.Invoke(project.Active, view);

        _savedPoolRevision = AssetCore.Instance.Revision;
        _savedTrackRevision = SparkyEdit.Tracking.TrackLibrary.Revision;
        _savedRotoRevision = SparkyEdit.RotoPanel.RotoLibrary.Revision;
        _savedFolderRevision = SparkyEdit.AssetPanel.AssetFolders.Revision;
        _savedCustomRevision = CustomRevision;
        _forceDirty = false;
        string? previousPath = ProjectContext.Instance.Path;
        if (previousPath != null && !string.Equals(previousPath, path, StringComparison.OrdinalIgnoreCase))
            CrashRecovery.ReleaseLock(previousPath);
        if (path != null)
            CrashRecovery.AcquireLock(path);
        ProjectContext.Instance.Name = project.Name;
        ProjectContext.Instance.Path = path;
        SparkyContext.ActiveProject = ProjectContext.Instance;

        RefreshDirty();
        StateChanged?.Invoke();
    }

    // =========================================================================
    // UNSAVED CHANGES GUARD
    // =========================================================================

    public async Task<bool> ConfirmCanDiscardAsync()
    {
        if (!IsDirty)
            return true;

        switch (await SparkyDialogs.AskSaveChangesAsync(ProjectContext.Instance.Name))
        {
            case SaveChoice.DontSave:
                return true;
            case SaveChoice.Save:
                return (await SaveAsync()).Outcome == SaveOutcome.Saved;
            default:
                return false;
        }
    }

    // =========================================================================
    // HELPERS
    // =========================================================================

    /// <summary>Always ends in ".sparky". A name that merely contains a dot ("My.Film") is not mistaken for having an extension.</summary>
    private static string WithExtension(string path) =>
        path.EndsWith(SparkyFormat.Extension, StringComparison.OrdinalIgnoreCase) ? path : path + SparkyFormat.Extension;

    private static void Notify(NotificationType type, string title, string content, int durationMs = 6000) =>
        NotificationPortal.Instance.Show(
            new Notification
            {
                Type = type,
                Title = title,
                Content = content,
                DurationMs = durationMs,
            }
        );
}
