namespace SparkyEdit.SlowMoPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SparkyEdit.AiModels;
using SparkyEdit.DepthPanel;
using SparkyEdit.Features;
using SparkyEdit.Helpers;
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
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TlClip = SparkyEdit.TimelinePanel.Core.Clip;
using TlTimeline = SparkyEdit.TimelinePanel.Core.Timeline;

/// <summary>
/// The AI Slow-Mo panel (a tab of <c>ToolPanels</c>): runs RIFE v4.6 on one or more
/// selected video clips (Selected clip, In / Out range, or Entire source), caching per-source
/// high-FPS interpolated MP4 spans for smooth Speed Ramp playback and export.
/// </summary>
public sealed class SlowMoPanelControl : Grid
{
    private sealed record MultOption(string Label, int Multiplier);

    private static readonly MultOption[] MultOptions =
    [
        new("2x (Double Frame Rate)", 2),
        new("4x (Smooth Slow-Mo)", 4),
        new("5x (Ultra Slow-Mo)", 5),
        new("8x (Extreme Slow-Mo)", 8),
    ];

    private readonly EffectCommands _commands = EffectCommands.Instance;
    private readonly AiModelBar _modelBar = new(RifeClient.Model, "RIFE v4.6");

    private readonly ComboBox _rangeBox = RecordStyle.Combo(new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch });
    private readonly TextBlock _sourceSummary = new() { FontSize = 12, Foreground = ThemeColors.Neutral[14], TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _cacheSummary = new() { FontSize = 11, Foreground = ThemeColors.Neutral[10], TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _clipListPanel = new() { Spacing = 4 };
    private readonly Border _clipListBox;

    private readonly ComboBox _multBox = RecordStyle.Combo(new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch });

    private readonly ActionButton _generateBtn = new(RecordIcons.Plus, "Generate Interpolated Frames", ButtonKind.Accent, "Generate missing AI-interpolated frames via RIFE v4.6");
    private readonly ActionButton _regenBtn = new(RecordIcons.Refresh, "Regenerate", ButtonKind.Normal, "Re-run RIFE v4.6 for the selected range even if cached");
    private readonly ActionButton _clearCacheBtn = new(RecordIcons.Trash, "Clear Cache", ButtonKind.Ghost, "Delete cached interpolated frames for the selected source(s)");
    private readonly ActionButton _cancelBtn = new(RecordIcons.Stop, "Cancel", ButtonKind.Record, "Stop after the current span finishes");

    private readonly ProgressBar _busyBar = new() { Minimum = 0, Maximum = 1, Height = 4, IsVisible = false };
    private readonly TextBlock _busyClock = new() { FontSize = 11, Foreground = ThemeColors.Neutral[9], IsVisible = false };
    private readonly TextBlock _status = new() { FontSize = 11, Foreground = ThemeColors.Neutral[10], TextWrapping = TextWrapping.Wrap };

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private Stopwatch? _runWatch;
    private CancellationTokenSource? _cts;

    private bool _running;
    private bool _refreshQueued;

    private List<DepthClipTarget> _targets = [];
    private List<SourceSpanPlan> _sourcePlans = [];

    public SlowMoPanelControl()
    {
        Background = ThemeColors.Neutral[1];
        Focusable = true;

        AddHandler(PointerPressedEvent, (_, _) =>
        {
            SparkyContext.FocusedPanel = AppPanel.SlowMo;
            object? focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
            if (focused is not (TextBox or ComboBox or ComboBoxItem))
                Focus();
        }, RoutingStrategies.Tunnel, handledEventsToo: true);

        var content = new StackPanel { Spacing = 12, Margin = new Thickness(14) };

        // ---- Card 0: Load / Eject AI model ----
        content.Children.Add(_modelBar);

        // ---- Card 1: Source & Range ----
        var sourceCard = new StackPanel { Spacing = 8 };
        sourceCard.Children.Add(AiPanelUi.Heading("Source & Range", RecordIcons.Levels));
        sourceCard.Children.Add(AiPanelUi.SubLabel("Range"));
        _rangeBox.ItemsSource = new[] { "Selected clip", "In / Out", "Entire source" };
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

        // ---- Card 2: Interpolation Settings ----
        var settingsCard = new StackPanel { Spacing = 8 };
        settingsCard.Children.Add(AiPanelUi.Heading("Interpolation Settings"));
        settingsCard.Children.Add(AiPanelUi.SubLabel("Frame multiplier"));
        _multBox.ItemsSource = MultOptions.Select(m => m.Label).ToArray();
        _multBox.SelectedIndex = 1; // 4x default
        settingsCard.Children.Add(_multBox);
        settingsCard.Children.Add(new TextBlock
        {
            Text = "Add the 'Smooth Frames' effect (Effects > Utility) to any video clip to sample these generated frames in both preview and export.",
            FontSize = 11,
            Foreground = ThemeColors.Neutral[10],
            TextWrapping = TextWrapping.Wrap,
        });
        content.Children.Add(AiPanelUi.Card(settingsCard));

        // ---- Actions ----
        var actionSection = new StackPanel { Spacing = 8 };
        var btnRow = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 6 };
        btnRow.Children.Add(_generateBtn);
        btnRow.Children.Add(_regenBtn);
        btnRow.Children.Add(_clearCacheBtn);
        btnRow.Children.Add(_cancelBtn);
        _cancelBtn.IsVisible = false;
        actionSection.Children.Add(btnRow);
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

    private void WireEvents()
    {
        _rangeBox.SelectionChanged += (_, _) => RefreshPlan();
        _multBox.SelectionChanged += (_, _) => RefreshPlan();

        _generateBtn.Click += () => _ = RunAsync(forceRegenerate: false);
        _regenBtn.Click += () => _ = RunAsync(forceRegenerate: true);
        _clearCacheBtn.Click += ClearSelectedCache;
        _cancelBtn.Click += () => _cts?.Cancel();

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
        SlowMoStore.Changed += QueueRefresh;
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
        SlowMoStore.Changed -= QueueRefresh;
        AiInstallService.Instance.Changed -= OnAiInstallChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnAiInstallChanged(string? packageId)
    {
        if (packageId != null && !string.Equals(packageId, AiPackageId.SlowMo, StringComparison.OrdinalIgnoreCase))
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
        if (session is EffectScrubSession || SessionManager.Instance.Current is MarqueeDragSession)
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

    private int SelectedMultiplier => MultOptions[Math.Clamp(_multBox.SelectedIndex, 0, MultOptions.Length - 1)].Multiplier;
    private DepthRangeMode SelectedRangeMode => (DepthRangeMode)Math.Clamp(_rangeBox.SelectedIndex, 0, 2);

    private void UpdateRuntimeHint()
    {
        bool installed = AiInstallService.Instance.TryGetInstalled(AiPackageId.SlowMo, out _, out _);
        if (!installed)
        {
            SetStatus("RIFE v4.6 is not installed yet. Click Install above to download it.", isError: true);
            return;
        }
        SetStatus("Ready. Select one or more video clips on the timeline.", isError: false);
    }

    private void RefreshPlan()
    {
        if (_running)
            return;

        DepthRangeMode mode = SelectedRangeMode;
        int mult = SelectedMultiplier;

        TlTimeline? tl = TimelineContext.Instance.ActiveTimeline;
        if (tl == null)
        {
            _targets = [];
            _sourcePlans = [];
            _sourceSummary.Text = "Open a timeline to select video clips.";
            _sourceSummary.Foreground = ThemeColors.Neutral[9];
            _cacheSummary.Text = string.Empty;
            _clipListBox.IsVisible = false;
            UpdateActionButtons();
            return;
        }

        IReadOnlyList<TlClip> rawTargets = _commands.GetTargets();
        List<TlClip> visualClips = DepthRanges.FindSelectedVisualClips(tl, rawTargets, mode, out bool hasInOutBounds)
            .Where(c => c.Type == ClipType.Video)
            .ToList();

        var targets = new List<DepthClipTarget>();
        foreach (TlClip clip in visualClips)
        {
            string? sourcePath = DepthRanges.SourcePathOf(clip.Asset);
            if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
                continue;

            if (!DepthRanges.TryGetProbedVideo(sourcePath, out _))
                _ = DepthRanges.EnsureProbedAsync(sourcePath, QueueRefresh);

            if (!DepthRanges.ClipToSourceSpan(
                clip,
                tl,
                mode,
                out int startFrame,
                out int endFrame,
                out double sourceFps,
                out int totalFrames,
                out int srcW,
                out int srcH,
                preferOriginal: true))
                continue;

            targets.Add(new DepthClipTarget(
                clip.Id,
                clip.Asset?.Name ?? clip.Type.ToString(),
                sourcePath,
                sourcePath,
                UsingProxy: false,
                IsImage: false,
                clip.Start,
                clip.End,
                startFrame,
                endFrame,
                sourceFps,
                totalFrames,
                srcW,
                srcH));
        }

        _targets = targets;
        _sourcePlans = BuildSourcePlans(targets, mult);

        if (targets.Count == 0)
        {
            _sourceSummary.Text = mode == DepthRangeMode.InOut && !hasInOutBounds
                ? "Timeline In / Out points are not set (or Out <= In)."
                : mode == DepthRangeMode.InOut
                    ? "No video clips overlap the In / Out range."
                    : "Select one or more video clips on the timeline.";
            _sourceSummary.Foreground = ThemeColors.Neutral[9];
            _cacheSummary.Text = string.Empty;
            _clipListBox.IsVisible = false;
            UpdateActionButtons();
            return;
        }

        string names = string.Join(", ", targets.Take(3).Select(t => t.ClipName));
        _sourceSummary.Text = targets.Count == 1
            ? $"{targets[0].ClipName} (f{targets[0].SourceStartFrame}–{targets[0].SourceEndFrame})"
            : $"{targets.Count} clips across {_sourcePlans.Count} source{(_sourcePlans.Count == 1 ? string.Empty : "s")}: {names}{(targets.Count > 3 ? ", ..." : string.Empty)}";
        _sourceSummary.Foreground = ThemeColors.Neutral[14];

        int totalReq = _sourcePlans.Sum(p => p.TotalRequestedFrames);
        int totalCached = _sourcePlans.Sum(p => p.CachedFrames);
        int totalMissing = _sourcePlans.Sum(p => p.MissingFrames);

        if (totalMissing == 0)
        {
            _cacheSummary.Text = $"100% cached at {mult}x ({totalCached} source frames) — ready for Speed Ramp.";
            _cacheSummary.Foreground = ThemeColors.Success[8];
        }
        else if (totalCached > 0)
        {
            _cacheSummary.Text = $"Partial {mult}x cache: {totalCached}/{totalReq} frames · {totalMissing} missing frames to generate.";
            _cacheSummary.Foreground = ThemeColors.Warning[8];
        }
        else
        {
            _cacheSummary.Text = $"Not cached at {mult}x yet · {totalReq} source frames (~{totalReq * mult} output frames).";
            _cacheSummary.Foreground = ThemeColors.Neutral[10];
        }

        PopulateClipList(targets, mult);
        UpdateActionButtons();
    }

    private static List<SourceSpanPlan> BuildSourcePlans(IReadOnlyList<DepthClipTarget> targets, int mult)
    {
        var plans = new List<SourceSpanPlan>();
        foreach (IGrouping<string, DepthClipTarget> group in targets.GroupBy(t => t.SourcePath, StringComparer.OrdinalIgnoreCase))
        {
            DepthClipTarget first = group.First();
            SlowMoSourceMeta? meta = SlowMoStore.TryLoad(first.SourcePath);
            int totalFrames = DepthRanges.TryGetProbedVideo(first.SourcePath, out ProbedVideoInfo probed) && probed.FrameCount > 0
                ? probed.FrameCount
                : (meta?.SourceFrameCount > 0 ? meta.SourceFrameCount : first.SourceTotalFrames);
            List<FrameSpan> requested = DepthRanges.MergeSpans(group.Select(t =>
            {
                int s = Math.Max(0, t.SourceStartFrame);
                int e = totalFrames > 0 ? Math.Min(totalFrames, t.SourceEndFrame) : t.SourceEndFrame;
                return new FrameSpan(s, e);
            }));
            IReadOnlyList<FrameSpan> covered = SlowMoStore.CoveredSpans(first.SourcePath, mult);
            List<FrameSpan> missing = DepthRanges.SubtractCovered(requested, covered, endTolerance: 1, knownTotalFrames: totalFrames);

            int reqCount = requested.Sum(s => s.Length);
            int missCount = missing.Sum(s => s.Length);
            int cachedCount = Math.Max(0, reqCount - missCount);

            plans.Add(new SourceSpanPlan(
                first.SourcePath,
                first.SourcePath,
                false,
                Path.GetFileName(first.SourcePath),
                false,
                probed.Fps > 0 ? probed.Fps : first.SourceFps,
                totalFrames,
                probed.Width > 0 ? probed.Width : first.SourceWidth,
                probed.Height > 0 ? probed.Height : first.SourceHeight,
                requested,
                missing,
                reqCount,
                cachedCount,
                missCount));
        }
        return plans;
    }

    private void PopulateClipList(IReadOnlyList<DepthClipTarget> targets, int mult)
    {
        _clipListPanel.Children.Clear();
        const int MaxShown = 6;
        foreach (DepthClipTarget t in targets.Take(MaxShown))
        {
            SlowMoSourceMeta? meta = SlowMoStore.TryLoad(t.SourcePath);
            int knownTotal = DepthRanges.TryGetProbedVideo(t.SourcePath, out ProbedVideoInfo probed) && probed.FrameCount > 0
                ? probed.FrameCount
                : (meta?.SourceFrameCount > 0 ? meta.SourceFrameCount : t.SourceTotalFrames);
            int spanStart = Math.Max(0, t.SourceStartFrame);
            int spanEnd = knownTotal > 0 ? Math.Min(knownTotal, t.SourceEndFrame) : t.SourceEndFrame;
            IReadOnlyList<FrameSpan> covered = SlowMoStore.CoveredSpans(t.SourcePath, mult);
            int req = Math.Max(1, spanEnd - spanStart);
            int miss = spanEnd <= spanStart
                ? 0
                : DepthRanges.SubtractCovered([new FrameSpan(spanStart, spanEnd)], covered, 1, knownTotal).Sum(s => s.Length);
            int cached = Math.Max(0, req - miss);

            string badgeText;
            IBrush badgeColor;
            if (miss == 0)
            {
                badgeText = $"{mult}x Cached";
                badgeColor = ThemeColors.Success[8];
            }
            else if (cached > 0)
            {
                int pct = (int)Math.Round(100.0 * cached / req);
                badgeText = $"Partial {pct}%";
                badgeColor = ThemeColors.Warning[8];
            }
            else
            {
                badgeText = "New";
                badgeColor = ThemeColors.Neutral[9];
            }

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
                Text = $"f{t.SourceStartFrame}–{t.SourceEndFrame}",
                FontSize = 10,
                Foreground = ThemeColors.Neutral[9],
                VerticalAlignment = VerticalAlignment.Center,
            };
            var badge = new TextBlock
            {
                Text = badgeText,
                FontSize = 10,
                FontWeight = FontWeight.SemiBold,
                Foreground = badgeColor,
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
        int totalMissing = _sourcePlans.Sum(p => p.MissingFrames);
        bool hasAnyCache = _sourcePlans.Any(p => SlowMoStore.TryLoad(p.SourcePath) != null);

        _generateBtn.IsEnabled = !_running && hasTargets && totalMissing > 0;
        _regenBtn.IsEnabled = !_running && hasTargets;
        _clearCacheBtn.IsEnabled = !_running && hasAnyCache;
        _cancelBtn.IsVisible = _running;
    }

    private void ClearSelectedCache()
    {
        if (_running || _sourcePlans.Count == 0)
            return;

        foreach (SourceSpanPlan plan in _sourcePlans)
            SlowMoStore.ClearSource(plan.SourcePath);

        SlowMoCache.NotifyChanged();
        SetStatus("Cleared cached interpolated frames for selected source(s).", isError: false);
        RefreshPlan();
    }

    private async Task RunAsync(bool forceRegenerate)
    {
        if (_running)
            return;

        RefreshPlan();
        if (_targets.Count == 0 || _sourcePlans.Count == 0)
        {
            SetStatus("Select at least one video clip on the timeline.", isError: true);
            return;
        }

        int mult = SelectedMultiplier;

        var workPlans = _sourcePlans.Select(p =>
        {
            List<FrameSpan> spans = forceRegenerate ? p.RequestedSpans : p.MissingSpans;
            return (Plan: p, Spans: spans);
        }).Where(x => x.Spans.Count > 0).ToList();

        if (workPlans.Count == 0)
        {
            SetStatus("Selected range is already cached.", isError: false);
            return;
        }

        if (!AiInstallService.Instance.TryGetInstalled(AiPackageId.SlowMo, out _, out _))
        {
            SetStatus("RIFE v4.6 is not installed yet. Click Install at the top of the panel.", isError: true);
            return;
        }

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        CancellationToken ct = _cts.Token;

        SetBusy(true, indeterminate: false);
        _busyBar.Value = 0;

        int totalFrames = workPlans.Sum(w => w.Spans.Sum(s => s.Length));
        int doneFrames = 0;

        try
        {
            await DepthRanges.EnsureProbedAllAsync(workPlans.Select(w => w.Plan.SourcePath), ct);

            // Load RIFE into VRAM via AiModelManager (automatically ejects any other active AI model).
            if (!RifeClient.IsWorkerRunning)
            {
                SetStatus("Loading RIFE v4.6 into VRAM...", isError: false);
                var (loaded, loadError) = await AiModelManager.LoadAsync(RifeClient.Model);
                ct.ThrowIfCancellationRequested();
                if (!loaded)
                {
                    SetStatus(loadError ?? "Failed to load RIFE v4.6.", isError: true);
                    return;
                }
            }

            string? ffmpegPath = RifeClient.FindFfmpeg();

            foreach ((SourceSpanPlan plan, List<FrameSpan> spans) in workPlans)
            {
                ct.ThrowIfCancellationRequested();

                ProbedVideoInfo probed = DepthRanges.TryGetProbedVideo(plan.SourcePath, out ProbedVideoInfo pi) ? pi : default;
                double srcFps = probed.Fps > 0 ? probed.Fps : (plan.SourceFps > 0 ? plan.SourceFps : 30.0);
                int srcW = probed.Width > 0 ? probed.Width : plan.SourceWidth;
                int srcH = probed.Height > 0 ? probed.Height : plan.SourceHeight;
                int srcCount = probed.FrameCount > 0 ? probed.FrameCount : plan.SourceTotalFrames;

                SlowMoSourceMeta meta = SlowMoStore.LoadOrCreate(plan.SourcePath, srcW, srcH, srcFps, srcCount);
                string cacheDir = meta.CacheDir ?? SlowMoStore.SourceCacheDir(plan.SourcePath);

                foreach (FrameSpan span in spans)
                {
                    ct.ThrowIfCancellationRequested();
                    SetStatus($"Interpolating {plan.SourceName} f{span.Start}–{span.End} ({mult}x)...", isError: false);

                    string outPath = SlowMoStore.SpanOutputPath(cacheDir, span.Start, span.End, mult);
                    RifeSpanResponse resp = await RifeClient.GenerateSpanAsync(new RifeSpanRequest
                    {
                        SourcePath = plan.SourcePath,
                        StartFrame = span.Start,
                        EndFrame = span.End,
                        Multiplier = mult,
                        OutputPath = outPath,
                        FfmpegPath = ffmpegPath,
                        FfmpegLibDir = RifeClient.FindFfmpegLibDir(ffmpegPath),
                    }, ct);

                    if (!resp.Ok)
                    {
                        SetStatus(resp.Error ?? "RIFE interpolation failed.", isError: true);
                        return;
                    }

                    double effFps = resp.SourceFps > 0 ? resp.SourceFps : srcFps;
                    meta.SourceFps = effFps;
                    if (resp.StartFrame == 0 && resp.EndFrame > 0 && resp.EndFrame < span.End)
                        meta.SourceFrameCount = resp.EndFrame;
                    SlowMoStore.UpsertSpan(meta, new SlowMoSpanMeta
                    {
                        StartFrame = resp.StartFrame,
                        EndFrame = resp.EndFrame,
                        StartSec = resp.StartFrame / effFps,
                        EndSec = resp.EndFrame / effFps,
                        Multiplier = mult,
                        OutputFps = resp.OutputFps,
                        File = Path.GetFileName(resp.OutputPath),
                    });

                    doneFrames += Math.Max(0, resp.EndFrame - resp.StartFrame);
                    _busyBar.Value = totalFrames > 0 ? Math.Clamp((double)doneFrames / totalFrames, 0.0, 1.0) : 1.0;
                }
            }

            SlowMoCache.NotifyChanged();
            SetStatus($"Generated {doneFrames} source frames at {mult}x in {_runWatch?.Elapsed.TotalSeconds:0.0} s.", isError: false);
        }
        catch (OperationCanceledException)
        {
            SetStatus("Cancelled.", isError: false);
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, isError: true);
        }
        finally
        {
            SetBusy(false, indeterminate: false);
            RefreshPlan();
        }
    }

    private void SetBusy(bool busy, bool indeterminate)
    {
        _running = busy;
        _busyBar.IsVisible = busy;
        _busyBar.IsIndeterminate = indeterminate;
        _busyClock.IsVisible = busy;
        _rangeBox.IsEnabled = !busy;
        _multBox.IsEnabled = !busy;

        if (busy)
        {
            _runWatch = Stopwatch.StartNew();
            _busyClock.Text = "Elapsed: 0.0 s";
            _timer.Start();
        }
        else
        {
            _timer.Stop();
            _runWatch?.Stop();
        }

        UpdateActionButtons();
    }

    private void SetStatus(string text, bool isError)
    {
        _status.Text = text;
        _status.Foreground = isError ? ThemeColors.Danger[9] : ThemeColors.Neutral[10];
    }
}
