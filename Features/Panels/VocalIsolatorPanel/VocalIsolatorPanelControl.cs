namespace SparkyEdit.VocalIsolatorPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SparkyEdit.AiModels;
using SparkyEdit.AssetPanel;
using SparkyEdit.Features;
using SparkyEdit.Helpers;
using SparkyEdit.PlaybackPipeline.AudioOutput;
using SparkyEdit.RecordPanel;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TimelinePanel.Features;
using SparkyEdit.TimelinePanel.Helpers;
using SparkyEdit.TtsPanel;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetCore = SparkyEdit.AssetPanel.Core;
using CoreLimits = SparkyEdit.TimelinePanel.Core.Limits;
using TlClip = SparkyEdit.TimelinePanel.Core.Clip;
using TlTimeline = SparkyEdit.TimelinePanel.Core.Timeline;
using TlTrack = SparkyEdit.TimelinePanel.Core.Track;

/// <summary>
/// The Vocal Isolator panel (a tab of <c>LeftPanelHost</c>): runs Inworld Voice Isolator on selected
/// timeline audio clips (caching vocals &amp; noise WAV stems per project), imports both stems into Assets,
/// places them onto free tracks, and optionally deletes the split original audio clip(s) in one undo step.
/// </summary>
public sealed class VocalIsolatorPanelControl : Grid
{
    private const double OverlapSeconds = 2.0;

    private readonly EffectCommands _commands = EffectCommands.Instance;
    private readonly AiModelBar _modelBar = new(VocalIsolatorClient.Model, "Inworld Voice Isolator");

    private readonly ComboBox _rangeBox = RecordStyle.Combo(new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch });
    private readonly TextBlock _sourceSummary = new() { FontSize = 12, Foreground = ThemeColors.Neutral[14], TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _cacheSummary = new() { FontSize = 11, Foreground = ThemeColors.Neutral[10], TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _clipListPanel = new() { Spacing = 4 };
    private readonly Border _clipListBox;

    private readonly SparkyToggle _deleteOriginalToggle = new(ToggleState.On);
    private readonly SparkyToggle _keepLinkedToggle = new(ToggleState.On);
    private readonly BoundSlider _chunkSlider;

    private readonly ActionButton _generateBtn = new(RecordIcons.Plus, "Generate", ButtonKind.Accent, "Isolate vocals & noise (reuses cache when valid), push both audio tracks, and delete original");
    private readonly ActionButton _regenBtn = new(RecordIcons.Refresh, "Regenerate", ButtonKind.Normal, "Re-run Voice Isolator even if cached");
    private readonly ActionButton _clearCacheBtn = new(RecordIcons.Trash, "Clear Cache", ButtonKind.Ghost, "Delete cached vocals & noise files for the selected source(s)");
    private readonly ActionButton _cancelBtn = new(RecordIcons.Stop, "Cancel", ButtonKind.Record, "Cancel vocal isolation immediately");

    private readonly ProgressBar _busyBar = new() { Minimum = 0, Maximum = 1, Height = 4, IsVisible = false };
    private readonly TextBlock _busyClock = new() { FontSize = 11, Foreground = ThemeColors.Neutral[9], IsVisible = false };
    private readonly TextBlock _status = new() { FontSize = 11, Foreground = ThemeColors.Neutral[10], TextWrapping = TextWrapping.Wrap };

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private Stopwatch? _runWatch;
    private CancellationTokenSource? _cts;

    private bool _running;
    private bool _refreshQueued;

    private sealed record IsolationTarget(
        int ClipId,
        string ClipName,
        string DisplayStem,
        string InputPath,
        string CacheDir,
        int TimelineStart,
        int TimelineDuration,
        double StartSec,
        double DurSec);

    private sealed record IsolationJob(
        string CacheDir,
        string InputPath,
        string DisplayStem,
        double StartSec,
        double DurSec,
        CachedStems? Cached);

    private List<IsolationTarget> _targets = [];
    private List<IsolationJob> _jobs = [];
    private int _lockedSkipped;
    private int _unsupportedSkipped;
    private int _ignoredStemSkipped;
    private bool _confirmingCancel;

    public VocalIsolatorPanelControl()
    {
        Background = ThemeColors.Neutral[1];
        Focusable = true;

        AddHandler(PointerPressedEvent, (_, _) =>
        {
            SparkyContext.FocusedPanel = AppPanel.VocalIsolator;
            object? focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
            if (focused is not (TextBox or ComboBox or ComboBoxItem))
                Focus();
        }, RoutingStrategies.Tunnel, handledEventsToo: true);

        var content = new StackPanel { Spacing = 12, Margin = new Thickness(14) };

        // ---- Card 0: Load / Eject AI model ----
        content.Children.Add(_modelBar);

        // ---- Card 1: Source & Cache ----
        var sourceCard = new StackPanel { Spacing = 8 };
        sourceCard.Children.Add(AiPanelUi.Heading("Vocal Isolator", RecordIcons.Levels));
        sourceCard.Children.Add(AiPanelUi.SubLabel("Range"));
        _rangeBox.ItemsSource = new[] { "Whole source (shared cache)", "Selected clip only" };
        _rangeBox.SelectedIndex = 0;
        sourceCard.Children.Add(_rangeBox);
        sourceCard.Children.Add(_sourceSummary);
        sourceCard.Children.Add(_cacheSummary);

        _clipListBox = new Border
        {
            Background = ThemeColors.Neutral[1],
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 6),
            IsVisible = false,
            Child = _clipListPanel,
        };
        sourceCard.Children.Add(_clipListBox);
        content.Children.Add(AiPanelUi.Card(sourceCard));

        // ---- Card 2: Options ----
        var optionsCard = new StackPanel { Spacing = 8 };
        optionsCard.Children.Add(AiPanelUi.Heading("Options"));
        optionsCard.Children.Add(ToggleRow(
            "Delete original audio clip",
            "Remove the split audio clip from the timeline (Ctrl+Z restores it).",
            _deleteOriginalToggle));
        optionsCard.Children.Add(ToggleRow(
            "Keep linked to video",
            "Keep vocals & noise linked to the clip's video so moves and cuts stay in sync.",
            _keepLinkedToggle));
        _chunkSlider = AiPanelUi.AddSliderRow(
            optionsCard,
            "Chunk size (8 s = best quality, 4 s = less VRAM)",
            4,
            8,
            2,
            8,
            v => $"{v:0} s",
            _ => RefreshPlan());
        content.Children.Add(AiPanelUi.Card(optionsCard));

        // ---- Action & Progress ----
        var actionSection = new StackPanel { Spacing = 8 };
        _generateBtn.Height = 36;
        _generateBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        actionSection.Children.Add(_generateBtn);

        var secondaryRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,Auto"), ColumnSpacing = 6 };
        _regenBtn.Height = 30;
        _regenBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        _clearCacheBtn.Height = 30;
        _clearCacheBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        _cancelBtn.Height = 30;
        _cancelBtn.IsVisible = false;
        SetColumn(_regenBtn, 0);
        SetColumn(_clearCacheBtn, 1);
        SetColumn(_cancelBtn, 2);
        secondaryRow.Children.Add(_regenBtn);
        secondaryRow.Children.Add(_clearCacheBtn);
        secondaryRow.Children.Add(_cancelBtn);
        actionSection.Children.Add(secondaryRow);

        actionSection.Children.Add(_busyBar);
        actionSection.Children.Add(_busyClock);
        actionSection.Children.Add(_status);
        content.Children.Add(actionSection);

        Children.Add(new ScrollViewer
        {
            Content = content,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        });

        WireEvents();
        UpdateRuntimeHint();
        RefreshPlan();
    }

    private static Control ToggleRow(string title, string hint, SparkyToggle toggle)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8, Margin = new Thickness(0, 2, 0, 2) };
        var text = new StackPanel { Spacing = 2 };
        text.Children.Add(new TextBlock { Text = title, FontSize = 12, Foreground = ThemeColors.Neutral[13] });
        text.Children.Add(new TextBlock { Text = hint, FontSize = 10, Foreground = ThemeColors.Neutral[9], TextWrapping = TextWrapping.Wrap });
        Grid.SetColumn(toggle, 1);
        toggle.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(text);
        row.Children.Add(toggle);
        return row;
    }

    private void WireEvents()
    {
        _rangeBox.SelectionChanged += (_, _) => RefreshPlan();
        _generateBtn.Click += () => _ = RunAsync(forceRegenerate: false);
        _regenBtn.Click += () => _ = RunAsync(forceRegenerate: true);
        _clearCacheBtn.Click += ClearSelectedCache;
        _cancelBtn.Click += () => _ = ConfirmCancelAsync();

        _timer.Tick += (_, _) =>
        {
            if (_running && _runWatch != null)
                _busyClock.Text = $"Elapsed: {_runWatch.Elapsed.TotalSeconds:0.0} s";
        };
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        SyncManager.Instance.StateChangeApplied += OnStateChange;
        SessionManager.Instance.Updated += OnSessionChanged;
        SessionManager.Instance.Ended += OnSessionChanged;
        SessionManager.Instance.Cancelled += OnSessionChanged;
        TimelineContext.Instance.ActiveTimelineChanged += QueueRefresh;
        SparkyContext.ActiveProjectChanged += QueueRefresh;
        VocalIsolatorStore.Changed += QueueRefresh;
        AiInstallService.Instance.Changed += OnAiInstallChanged;
        QueueRefresh();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        SyncManager.Instance.StateChangeApplied -= OnStateChange;
        SessionManager.Instance.Updated -= OnSessionChanged;
        SessionManager.Instance.Ended -= OnSessionChanged;
        SessionManager.Instance.Cancelled -= OnSessionChanged;
        TimelineContext.Instance.ActiveTimelineChanged -= QueueRefresh;
        SparkyContext.ActiveProjectChanged -= QueueRefresh;
        VocalIsolatorStore.Changed -= QueueRefresh;
        AiInstallService.Instance.Changed -= OnAiInstallChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnAiInstallChanged(string? packageId)
    {
        if (packageId != null && !string.Equals(packageId, AiPackageId.VocalIsolator, StringComparison.OrdinalIgnoreCase))
            return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_running)
                UpdateRuntimeHint();
        });
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty && IsVisible)
            QueueRefresh();
    }

    private void OnStateChange(StateChange change)
    {
        if (change.UpdatedClips.Count > 0 || change.AddedClips.Count > 0 || change.DeletedClips.Count > 0
            || change.UpdatedTracks.Count > 0 || change.AddedTimelines.Count > 0 || change.DeletedTimelines.Count > 0
            || change.UpdatedTimelines.Count > 0)
            QueueRefresh();
    }

    private void OnSessionChanged(ISession session)
    {
        if (session is EffectScrubSession)
            return;
        if (SessionManager.Instance.Current is MarqueeDragSession)
            return;
        QueueRefresh();
    }

    private void QueueRefresh()
    {
        if (_refreshQueued)
            return;
        _refreshQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _refreshQueued = false;
            if (!IsVisible || _running || SessionManager.Instance.Current is MarqueeDragSession)
                return;
            RefreshPlan();
        }, DispatcherPriority.Background);
    }

    private bool WholeSourceMode => _rangeBox.SelectedIndex == 0;
    private double SelectedChunkSeconds => Math.Clamp(Math.Round(_chunkSlider.Value), 4.0, 8.0);

    private void UpdateRuntimeHint()
    {
        if (!VocalIsolatorClient.IsEnvironmentAvailable())
        {
            SetStatus("Inworld Voice Isolator is not available yet. Click Download above to install it.", isError: true);
            return;
        }
        SetStatus("Ready. Select one or more audio (or linked video) clips on the timeline.", isError: false);
    }

    private List<TlClip> FindSelectedAudioClips(TlTimeline tl)
    {
        var found = new List<TlClip>();
        var seen = new HashSet<int>();

        void Add(TlClip c)
        {
            if (c.Type == ClipType.Audio && seen.Add(c.Id))
                found.Add(c);
        }

        IReadOnlyList<TlClip> targets = _commands.GetTargets();
        foreach (TlClip c in targets)
        {
            if (c.Type == ClipType.Audio)
                Add(c);
        }

        foreach (TlClip c in targets)
        {
            if (c.Type is ClipType.Video or ClipType.Project or ClipType.Sequence && c.LinkId is int linkId)
            {
                foreach (TlClip other in tl.Clips)
                {
                    if (other.Type == ClipType.Audio && other.LinkId == linkId)
                        Add(other);
                }
            }
        }

        return [.. found.OrderBy(c => c.Start).ThenBy(c => c.TrackIndex)];
    }

    private static string? ResolveAudioInputPath(TlClip clip, TlTimeline tl)
    {
        if (clip.Asset is AudioAsset audio)
        {
            string? wav = AudioPlanBuilder.WavPathOf(audio);
            if (!string.IsNullOrWhiteSpace(wav) && File.Exists(wav))
                return wav;

            if (!string.IsNullOrWhiteSpace(audio.SourcePath) && File.Exists(audio.SourcePath))
                return audio.SourcePath;

            if (!string.IsNullOrWhiteSpace(audio.Metadata?.FilePath) && File.Exists(audio.Metadata.FilePath))
                return audio.Metadata.FilePath;
        }

        if (clip.LinkId is int linkId)
        {
            foreach (TlClip other in tl.Clips)
            {
                if (other.LinkId == linkId && other.Asset is VideoAsset video
                    && !string.IsNullOrWhiteSpace(video.SourcePath) && File.Exists(video.SourcePath))
                    return video.SourcePath;
            }
        }

        return null;
    }

    private static string DisplayStemOf(TlClip clip, string inputPath)
    {
        string raw = clip.Asset?.Name ?? Path.GetFileNameWithoutExtension(inputPath);
        if (string.IsNullOrWhiteSpace(raw))
            return "Audio";
        string ext = Path.GetExtension(raw);
        if (!string.IsNullOrEmpty(ext) && AssetCore.IsSupported("a" + ext))
        {
            string withoutExt = Path.GetFileNameWithoutExtension(raw);
            if (!string.IsNullOrWhiteSpace(withoutExt))
                return withoutExt;
        }
        return raw;
    }

    private static bool IsIgnoredVocalIsolatorClip(TlClip clip)
    {
        if (clip.Asset is not AudioAsset audio)
            return false;
        return audio.IgnoreInVocalIsolator
            || VocalIsolatorStore.IsGeneratedStemPath(audio.SourcePath)
            || VocalIsolatorStore.IsGeneratedStemPath(audio.Metadata?.FilePath);
    }

    private void RefreshPlan()
    {
        if (_running)
            return;

        TlTimeline? tl = TimelineContext.Instance.ActiveTimeline;
        if (tl == null)
        {
            _targets = [];
            _jobs = [];
            _lockedSkipped = 0;
            _unsupportedSkipped = 0;
            _ignoredStemSkipped = 0;
            _sourceSummary.Text = "Open a timeline to select audio clips.";
            _sourceSummary.Foreground = ThemeColors.Neutral[9];
            _cacheSummary.Text = string.Empty;
            _clipListBox.IsVisible = false;
            UpdateActionButtons();
            return;
        }

        double fps = tl.FrameRate.ToFps();
        if (fps <= 0)
            fps = 30.0;

        bool wholeSource = WholeSourceMode;
        double chunkSeconds = SelectedChunkSeconds;

        var targets = new List<IsolationTarget>();
        int lockedSkipped = 0;
        int unsupportedSkipped = 0;
        int ignoredStemSkipped = 0;

        foreach (TlClip clip in FindSelectedAudioClips(tl))
        {
            if (IsIgnoredVocalIsolatorClip(clip))
            {
                ignoredStemSkipped++;
                continue;
            }

            if (clip.Track == null || clip.Track.IsLocked)
            {
                lockedSkipped++;
                continue;
            }

            string? inputPath = ResolveAudioInputPath(clip, tl);
            if (string.IsNullOrWhiteSpace(inputPath))
            {
                unsupportedSkipped++;
                continue;
            }

            double speed = clip.Speed > 0 && double.IsFinite(clip.Speed) ? clip.Speed : 1.0;
            double startSec = wholeSource ? 0.0 : Math.Max(0.0, clip.SourceIn / fps);
            int sourceDurFrames = Math.Max(1, (int)Math.Round(clip.Duration * speed));
            double durSec = wholeSource ? 0.0 : Math.Max(1.0 / fps, sourceDurFrames / fps);
            string cacheDir = VocalIsolatorStore.CacheDirFor(inputPath, wholeSource, startSec, durSec);
            string clipName = clip.Asset?.Name ?? "Audio";
            string displayStem = DisplayStemOf(clip, inputPath);

            targets.Add(new IsolationTarget(
                clip.Id,
                clipName,
                displayStem,
                inputPath,
                cacheDir,
                clip.Start,
                clip.Duration,
                startSec,
                durSec));
        }

        var jobs = new List<IsolationJob>();
        foreach (IGrouping<string, IsolationTarget> group in targets.GroupBy(t => t.CacheDir, StringComparer.OrdinalIgnoreCase))
        {
            IsolationTarget first = group.First();
            CachedStems? cached = VocalIsolatorStore.TryGetValid(first.InputPath, wholeSource, first.StartSec, first.DurSec, chunkSeconds);
            jobs.Add(new IsolationJob(first.CacheDir, first.InputPath, first.DisplayStem, first.StartSec, first.DurSec, cached));
        }

        _targets = targets;
        _jobs = jobs;
        _lockedSkipped = lockedSkipped;
        _unsupportedSkipped = unsupportedSkipped;
        _ignoredStemSkipped = ignoredStemSkipped;

        if (targets.Count == 0)
        {
            _sourceSummary.Text = lockedSkipped > 0
                ? "Selected audio clip(s) are on locked tracks."
                : unsupportedSkipped > 0
                    ? "Selected clip's audio is not readable yet (wait for media cache or use a file-backed audio clip)."
                    : ignoredStemSkipped > 0
                        ? "Selected audio is already isolated (Vocals / Noise stems are ignored)."
                        : "Select one or more audio (or linked video) clips on the timeline.";
            _sourceSummary.Foreground = ThemeColors.Neutral[9];
            _cacheSummary.Text = string.Empty;
            _clipListBox.IsVisible = false;
            UpdateActionButtons();
            return;
        }

        double totalSec = targets.Sum(t => t.TimelineDuration) / fps;
        string names = string.Join(", ", targets.Take(3).Select(t => t.ClipName));
        string extra = string.Empty;
        if (lockedSkipped > 0)
            extra += $" · {lockedSkipped} locked skipped";
        if (unsupportedSkipped > 0)
            extra += $" · {unsupportedSkipped} unreadable skipped";
        if (ignoredStemSkipped > 0)
            extra += $" · {ignoredStemSkipped} isolated stem{(ignoredStemSkipped == 1 ? string.Empty : "s")} ignored";

        _sourceSummary.Text = (targets.Count == 1
            ? $"{targets[0].ClipName} ({totalSec:0.1} s)"
            : $"{targets.Count} audio clips ({totalSec:0.1} s total): {names}{(targets.Count > 3 ? ", ..." : string.Empty)}")
            + extra;
        _sourceSummary.Foreground = ThemeColors.Neutral[14];

        int cachedCount = jobs.Count(j => j.Cached != null);
        int missingCount = jobs.Count - cachedCount;

        if (missingCount == 0)
        {
            _cacheSummary.Text = "Cached: vocals & noise ready (instant replace).";
            _cacheSummary.Foreground = ThemeColors.Success[8];
        }
        else if (cachedCount > 0)
        {
            _cacheSummary.Text = $"Partial cache: {cachedCount}/{jobs.Count} cached · {missingCount} to isolate.";
            _cacheSummary.Foreground = ThemeColors.Warning[8];
        }
        else
        {
            _cacheSummary.Text = $"Not cached yet — will isolate {jobs.Count} source{(jobs.Count == 1 ? string.Empty : "s")} with Inworld Voice Isolator.";
            _cacheSummary.Foreground = ThemeColors.Neutral[10];
        }

        PopulateClipList(targets, jobs, fps);
        UpdateActionButtons();
    }

    private void PopulateClipList(IReadOnlyList<IsolationTarget> targets, IReadOnlyList<IsolationJob> jobs, double fps)
    {
        _clipListPanel.Children.Clear();
        var cacheLookup = jobs.ToDictionary(j => j.CacheDir, j => j.Cached != null, StringComparer.OrdinalIgnoreCase);

        const int MaxShown = 6;
        foreach (IsolationTarget t in targets.Take(MaxShown))
        {
            bool isCached = cacheLookup.TryGetValue(t.CacheDir, out bool c) && c;
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8 };
            var name = new TextBlock
            {
                Text = t.ClipName,
                FontSize = 11,
                Foreground = ThemeColors.Neutral[13],
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var span = new TextBlock
            {
                Text = $"{t.TimelineDuration / fps:0.1} s",
                FontSize = 10,
                Foreground = ThemeColors.Neutral[9],
                VerticalAlignment = VerticalAlignment.Center,
            };
            var badge = new TextBlock
            {
                Text = isCached ? "Cached" : "New",
                FontSize = 10,
                FontWeight = FontWeight.SemiBold,
                Foreground = isCached ? ThemeColors.Success[8] : ThemeColors.Neutral[9],
                VerticalAlignment = VerticalAlignment.Center,
            };
            SetColumn(name, 0);
            SetColumn(span, 1);
            SetColumn(badge, 2);
            row.Children.Add(name);
            row.Children.Add(span);
            row.Children.Add(badge);
            _clipListPanel.Children.Add(row);
        }

        if (targets.Count > MaxShown)
        {
            _clipListPanel.Children.Add(new TextBlock
            {
                Text = $"+{targets.Count - MaxShown} more selected",
                FontSize = 10,
                Foreground = ThemeColors.Neutral[9],
            });
        }

        _clipListBox.IsVisible = true;
    }

    private void UpdateActionButtons()
    {
        bool hasTargets = _targets.Count > 0;
        bool hasAnyCache = _jobs.Any(j => j.Cached != null);

        _generateBtn.IsEnabled = !_running && hasTargets;
        _generateBtn.Text = !hasTargets
            ? "Generate"
            : _jobs.All(j => j.Cached != null)
                ? "Apply Cached Vocals & Noise"
                : "Generate";

        _regenBtn.IsEnabled = !_running && hasTargets;
        _clearCacheBtn.IsEnabled = !_running && hasAnyCache;
        _cancelBtn.IsVisible = _running;
        _rangeBox.IsEnabled = !_running;
    }

    private void ClearSelectedCache()
    {
        if (_running || _jobs.Count == 0)
            return;

        foreach (IsolationJob job in _jobs)
            VocalIsolatorStore.Clear(job.CacheDir);

        SetStatus($"Cleared vocal isolator cache for {_jobs.Count} item{(_jobs.Count == 1 ? string.Empty : "s")}.", isError: false);
        RefreshPlan();
    }

    private async Task ConfirmCancelAsync()
    {
        if (!_running || _confirmingCancel)
            return;

        _confirmingCancel = true;
        try
        {
            bool confirmed = await SparkyDialogs.ConfirmAsync(
                "Cancel vocal isolation?",
                "Vocal isolation will stop immediately and any in-progress clip will be discarded.",
                "Cancel isolation",
                danger: true,
                owner: TopLevel.GetTopLevel(this) as Window,
                cancelText: "Keep running");

            if (confirmed && _running)
                _cts?.Cancel();
        }
        finally
        {
            _confirmingCancel = false;
        }
    }

    private async Task RunAsync(bool forceRegenerate)
    {
        if (_running)
            return;

        RefreshPlan();
        if (_targets.Count == 0 || _jobs.Count == 0)
        {
            SetStatus(_ignoredStemSkipped > 0
                ? "Selected audio is already isolated (Vocals / Noise stems are ignored)."
                : "Select one or more audio (or linked video) clips on the timeline.", isError: true);
            return;
        }

        bool wholeSource = WholeSourceMode;
        bool deleteOriginal = _deleteOriginalToggle.IsOn;
        bool keepLinked = _keepLinkedToggle.IsOn;
        double chunkSeconds = SelectedChunkSeconds;

        List<IsolationTarget> targetsSnapshot = [.. _targets];
        List<IsolationJob> jobsSnapshot = [.. _jobs];

        bool needsGpu = forceRegenerate || jobsSnapshot.Any(j => j.Cached == null);
        if (needsGpu && !VocalIsolatorClient.IsEnvironmentAvailable())
        {
            SetStatus("Inworld Voice Isolator runtime not found (check voice-isolator repo and .venv Python env).", isError: true);
            return;
        }

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        CancellationToken ct = _cts.Token;

        int gpuJobsTotal = forceRegenerate ? jobsSnapshot.Count : jobsSnapshot.Count(j => j.Cached == null);
        int totalSteps = gpuJobsTotal + 2; // GPU jobs + media import + timeline update
        int doneSteps = 0;
        var sw = Stopwatch.StartNew();

        bool coldStart = needsGpu && !VocalIsolatorClient.IsWorkerRunning;
        SetBusyUi(true, totalSteps, coldStart
            ? "Loading Inworld Voice Isolator onto GPU..."
            : needsGpu
                ? "Isolating vocals & noise..."
                : "Applying cached stems...", indeterminate: coldStart);

        var resolvedByCacheDir = new Dictionary<string, (string VocalsPath, string NoisePath)>(StringComparer.OrdinalIgnoreCase);
        int generatedCount = 0;
        int cachedHitCount = 0;
        string? activeVocalsPath = null;
        string? activeNoisePath = null;

        try
        {
            string? ffmpegPath = VocalIsolatorClient.FindFfmpeg();

            foreach (IsolationJob job in jobsSnapshot)
            {
                ct.ThrowIfCancellationRequested();

                if (!forceRegenerate && job.Cached is { } cached)
                {
                    resolvedByCacheDir[job.CacheDir] = (cached.VocalsPath, cached.NoisePath);
                    cachedHitCount++;
                    continue;
                }

                bool avoidExisting = forceRegenerate || Directory.Exists(job.CacheDir);
                (string vocalsPath, string noisePath) = VocalIsolatorStore.PrepareOutputPaths(
                    job.CacheDir,
                    job.DisplayStem,
                    wholeSource,
                    job.StartSec,
                    job.DurSec,
                    avoidExistingPaths: avoidExisting,
                    isPathInUse: p => AssetCore.Instance.FindBySourcePath(p) != null);

                SetProgress(
                    doneSteps,
                    totalSteps,
                    $"Isolating {job.DisplayStem} ({generatedCount + 1}/{Math.Max(1, gpuJobsTotal)})...",
                    indeterminate: generatedCount == 0 && coldStart);

                activeVocalsPath = vocalsPath;
                activeNoisePath = noisePath;
                VocalIsolatorResponse resp = await VocalIsolatorClient.IsolateAsync(new VocalIsolatorRequest
                {
                    AudioPath = job.InputPath,
                    VocalsPath = vocalsPath,
                    NoisePath = noisePath,
                    SourceStartSec = wholeSource ? 0.0 : job.StartSec,
                    DurationSec = wholeSource ? 0.0 : job.DurSec,
                    ChunkSeconds = chunkSeconds,
                    OverlapSeconds = OverlapSeconds,
                    FfmpegPath = ffmpegPath,
                }, ct);

                if (!resp.Ok || !File.Exists(vocalsPath) || !File.Exists(noisePath))
                {
                    SetStatus(resp.Error ?? $"Failed isolating audio for {job.DisplayStem}.", isError: true);
                    return;
                }

                VocalIsolatorMeta meta = VocalIsolatorStore.BuildMeta(
                    job.InputPath,
                    wholeSource,
                    job.StartSec,
                    job.DurSec,
                    chunkSeconds,
                    OverlapSeconds,
                    vocalsPath,
                    noisePath,
                    resp.DurationSec,
                    resp.SampleRate);
                VocalIsolatorStore.Save(job.CacheDir, meta);
                activeVocalsPath = null;
                activeNoisePath = null;

                resolvedByCacheDir[job.CacheDir] = (vocalsPath, noisePath);
                generatedCount++;
                doneSteps++;
            }

            ct.ThrowIfCancellationRequested();

            // Import generated/cached WAV stems into Assets (reusing any already-imported AudioAsset).
            SetProgress(doneSteps, totalSteps, "Importing Vocals & Noise into Assets...", indeterminate: false);
            var assetByPath = new Dictionary<string, AudioAsset>(StringComparer.OrdinalIgnoreCase);
            var pathsToImport = new List<string>();
            var seenImport = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach ((string vocalsPath, string noisePath) in resolvedByCacheDir.Values)
            {
                foreach (string path in new[] { vocalsPath, noisePath })
                {
                    if (AssetCore.Instance.FindBySourcePath(path) is AudioAsset existing)
                        assetByPath[path] = existing;
                    else if (seenImport.Add(path))
                        pathsToImport.Add(path);
                }
            }

            if (pathsToImport.Count > 0)
            {
                AssetsResult imported = await AssetCore.Instance.LoadMediaAsync(pathsToImport, cancellationToken: ct);
                foreach (AudioAsset audio in imported.Audios)
                {
                    string key = !string.IsNullOrWhiteSpace(audio.SourcePath)
                        ? audio.SourcePath
                        : audio.Metadata?.FilePath ?? string.Empty;
                    if (!string.IsNullOrEmpty(key))
                        assetByPath[key] = audio;
                }

                // Fallback lookup in case paths normalized differently.
                foreach (string path in pathsToImport)
                {
                    if (!assetByPath.ContainsKey(path) && AssetCore.Instance.FindBySourcePath(path) is AudioAsset found)
                        assetByPath[path] = found;
                }
            }

            foreach ((string vocalsPath, string noisePath) in resolvedByCacheDir.Values)
            {
                if (assetByPath.TryGetValue(vocalsPath, out AudioAsset? vocalsAsset))
                    vocalsAsset.IgnoreInVocalIsolator = true;
                if (assetByPath.TryGetValue(noisePath, out AudioAsset? noiseAsset))
                    noiseAsset.IgnoreInVocalIsolator = true;
            }

            doneSteps++;
            SetProgress(doneSteps, totalSteps, "Updating timeline tracks...", indeterminate: false);

            int replacedCount = ApplyTimelineReplacement(
                targetsSnapshot,
                resolvedByCacheDir,
                assetByPath,
                wholeSource,
                deleteOriginal,
                keepLinked);

            sw.Stop();
            string modeNote = generatedCount > 0 && cachedHitCount > 0
                ? $"isolated {generatedCount}, reused {cachedHitCount} cached"
                : generatedCount > 0
                    ? $"isolated {generatedCount}"
                    : $"reused {cachedHitCount} cached (0 GPU)";
            string deleteNote = deleteOriginal
                ? "Original audio clip deleted (Ctrl+Z undoes in one step)."
                : "Original audio clip kept.";

            SetStatus(
                $"Done in {sw.Elapsed.TotalSeconds:0.1}s · {modeNote} · pushed {replacedCount * 2} clips (Vocals + Noise). {deleteNote}",
                isError: false,
                isSuccess: true);
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(activeVocalsPath);
            TryDeleteFile(activeNoisePath);
            SetStatus($"Cancelled after {sw.Elapsed.TotalSeconds:0.1}s.", isError: false);
        }
        catch (Exception ex)
        {
            SetStatus("Vocal isolation failed: " + ex.Message, isError: true);
        }
        finally
        {
            SetBusyUi(false, 1, null);
            RefreshPlan();
        }
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch { }
    }

    private static int ApplyTimelineReplacement(
        IReadOnlyList<IsolationTarget> targets,
        IReadOnlyDictionary<string, (string VocalsPath, string NoisePath)> stemsByCacheDir,
        IReadOnlyDictionary<string, AudioAsset> assetByPath,
        bool wholeSource,
        bool deleteOriginal,
        bool keepLinked)
    {
        TlTimeline tl = TimelineEditor.Timeline.GetActive();

        var livePairs = new List<(TlClip Orig, AudioAsset Vocals, AudioAsset Noise)>();
        foreach (IsolationTarget t in targets)
        {
            TlClip? live = tl.Clips.FirstOrDefault(c => c.Id == t.ClipId);
            if (live == null || live.Type != ClipType.Audio || live.Track == null || live.Track.IsLocked)
                continue;
            if (!stemsByCacheDir.TryGetValue(t.CacheDir, out var paths))
                continue;
            if (!assetByPath.TryGetValue(paths.VocalsPath, out AudioAsset? vocalsAsset))
                continue;
            if (!assetByPath.TryGetValue(paths.NoisePath, out AudioAsset? noiseAsset))
                continue;
            livePairs.Add((live, vocalsAsset, noiseAsset));
        }

        if (livePairs.Count == 0)
            throw new InvalidOperationException("No eligible target clips remained on unlocked tracks.");

        int netAdded = deleteOriginal ? livePairs.Count : livePairs.Count * 2;
        if (tl.ClipCount + netAdded > CoreLimits.ClipsCount)
            throw new InvalidOperationException($"The timeline would hold more than {CoreLimits.ClipsCount:N0} clips.");

        using var scope = ChangeTracker.Track(tl, "Vocal Isolator");

        List<TlClip> toDelete = deleteOriginal ? [.. livePairs.Select(p => p.Orig)] : [];
        var deleteIds = new HashSet<int>(toDelete.Select(c => c.Id));
        var pending = new Dictionary<int, List<(int Start, int End)>>();

        bool TrackIsFree(int t, int start, int end)
        {
            if (t < 0 || t >= CoreLimits.TrackCount)
                return false;
            if (t < tl.Tracks.Count)
            {
                TlTrack tr = tl.Tracks[t];
                if (tr.IsLocked)
                    return false;
                foreach (TlClip other in tr.Clips)
                {
                    if (deleteIds.Contains(other.Id))
                        continue;
                    if (other.Start < end && other.End > start)
                        return false;
                }
            }
            if (pending.TryGetValue(t, out List<(int Start, int End)>? taken))
            {
                foreach ((int ps, int pe) in taken)
                {
                    if (ps < end && pe > start)
                        return false;
                }
            }
            return true;
        }

        int FindNearestFreeTrack(int nearTrack, int start, int end)
        {
            for (int t = nearTrack - 1; t >= 0; t--)
            {
                if (TrackIsFree(t, start, end))
                    return t;
            }
            for (int t = nearTrack + 1; t < CoreLimits.TrackCount; t++)
            {
                if (TrackIsFree(t, start, end))
                    return t;
            }
            return Math.Clamp(nearTrack, 0, CoreLimits.TrackCount - 1);
        }

        void ReserveTrackRange(int t, int start, int end)
        {
            if (!pending.TryGetValue(t, out List<(int Start, int End)>? list))
                pending[t] = list = [];
            list.Add((start, end));
        }

        var createdClips = new List<TlClip>(livePairs.Count * 2);

        foreach ((TlClip orig, AudioAsset vocalsAsset, AudioAsset noiseAsset) in livePairs)
        {
            int vocalsTrack = deleteOriginal && TrackIsFree(orig.TrackIndex, orig.Start, orig.End)
                ? orig.TrackIndex
                : FindNearestFreeTrack(orig.TrackIndex, orig.Start, orig.End);
            ReserveTrackRange(vocalsTrack, orig.Start, orig.End);

            int noiseTrack = FindNearestFreeTrack(vocalsTrack, orig.Start, orig.End);
            ReserveTrackRange(noiseTrack, orig.Start, orig.End);

            tl.EnsureTrackExists(vocalsTrack);
            tl.EnsureTrackExists(noiseTrack);

            int sourceIn = wholeSource ? orig.SourceIn : 0;
            int? linkId = keepLinked ? orig.LinkId : null;

            createdClips.Add(new TlClip
            {
                TrackIndex = vocalsTrack,
                Type = ClipType.Audio,
                Start = orig.Start,
                Duration = orig.Duration,
                Asset = vocalsAsset,
                SourceIn = sourceIn,
                Speed = orig.Speed,
                IsReversed = orig.IsReversed,
                Color = orig.Color,
                IsEnabled = orig.IsEnabled,
                IsViewLocked = orig.IsViewLocked,
                FxEnabled = orig.FxEnabled,
                Effects = orig.Effects,
                GroupId = orig.GroupId,
                LinkId = linkId,
            });

            createdClips.Add(new TlClip
            {
                TrackIndex = noiseTrack,
                Type = ClipType.Audio,
                Start = orig.Start,
                Duration = orig.Duration,
                Asset = noiseAsset,
                SourceIn = sourceIn,
                Speed = orig.Speed,
                IsReversed = orig.IsReversed,
                Color = orig.Color,
                IsEnabled = orig.IsEnabled,
                IsViewLocked = orig.IsViewLocked,
                FxEnabled = orig.FxEnabled,
                Effects = orig.Effects,
                GroupId = orig.GroupId,
                LinkId = linkId,
            });
        }

        if (toDelete.Count > 0)
            TimelineEditor.Clips.Delete(toDelete, ripple: false);

        TimelineEditor.Clips.Add(createdClips);
        TimelineEditor.Clips.Deselect();
        TimelineEditor.Clips.Select([.. createdClips.Select(c => new SelectClip(c, ClipSelectType.Full))]);

        return livePairs.Count;
    }

    private void SetBusyUi(bool busy, int totalSteps, string? status, bool indeterminate = false)
    {
        _running = busy;
        _busyBar.IsVisible = busy;
        _busyBar.IsIndeterminate = indeterminate;
        _busyBar.Maximum = Math.Max(1, totalSteps);
        _busyBar.Value = 0;
        _busyClock.IsVisible = busy;

        if (busy)
        {
            _runWatch = Stopwatch.StartNew();
            _busyClock.Text = "Elapsed: 0.0 s";
            _timer.Start();
            if (!string.IsNullOrEmpty(status))
                SetStatus(status, isError: false);
        }
        else
        {
            _timer.Stop();
            _runWatch = null;
        }

        UpdateActionButtons();
    }

    private void SetProgress(int done, int total, string status, bool indeterminate)
    {
        _busyBar.IsIndeterminate = indeterminate;
        _busyBar.Maximum = Math.Max(1, total);
        _busyBar.Value = Math.Clamp(done, 0, Math.Max(1, total));
        SetStatus(status, isError: false);
    }

    private void SetStatus(string text, bool isError, bool isSuccess = false)
    {
        _status.Text = text;
        _status.Foreground = isError
            ? ThemeColors.Danger[9]
            : isSuccess
                ? ThemeColors.Success[9]
                : ThemeColors.Neutral[10];
    }
}
