namespace SparkyEdit.DepthPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using SparkyEdit.AiModels;
using SparkyEdit.AssetPanel;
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
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetCore = SparkyEdit.AssetPanel.Core;
using TlClip = SparkyEdit.TimelinePanel.Core.Clip;
using TlTimeline = SparkyEdit.TimelinePanel.Core.Timeline;

/// <summary>
/// The Depth Generation panel (a tab of <c>LeftPanelHost</c>): runs Depth Pro 2 on one or more
/// selected video/image clips (Entire clip, In/Out range, or Entire source), caching per-source depth
/// metadata and segments so already-generated frames are never computed again.
/// </summary>
public sealed class DepthPanelControl : Grid
{
    private sealed record ModelOption(string Label, string Id);
    private sealed record ResOption(string Label, int ProcessRes);

    private static readonly ModelOption[] ModelOptions =
    [
        new("Depth Pro 2 S (24M · Fast)", "depthpro2-s"),
        new("Depth Pro 2 B (97M · Quality)", "depthpro2-b"),
    ];

    private static readonly ResOption[] ResOptions =
    [
        new("1280 px (720p · Balanced)", 1280),
        new("896 px (Fast)", 896),
        new("1920 px (1080p · High Detail)", 1920),
    ];

    private readonly EffectCommands _commands = EffectCommands.Instance;
    private readonly AiModelBar _modelBar = new(DepthPro2Client.Model, "Depth Pro 2");

    private readonly ComboBox _rangeBox = RecordStyle.Combo(new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch });
    private readonly TextBlock _sourceSummary = new() { FontSize = 12, Foreground = ThemeColors.Neutral[14], TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _cacheSummary = new() { FontSize = 11, Foreground = ThemeColors.Neutral[10], TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _clipListPanel = new() { Spacing = 4 };
    private readonly Border _clipListBox;

    private readonly ComboBox _modelBox = RecordStyle.Combo(new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch });
    private readonly ComboBox _resBox = RecordStyle.Combo(new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch });
    private readonly BoundSlider _windowSlider;
    private readonly BoundSlider _overlapSlider;

    private readonly ActionButton _generateBtn = new(RecordIcons.Plus, "Generate Depth", ButtonKind.Accent, "Generate missing depth spans via Depth Pro 2 (reuses cached segments)");
    private readonly ActionButton _regenBtn = new(RecordIcons.Refresh, "Regenerate", ButtonKind.Normal, "Re-run Depth Pro 2 for the selected range even if cached");
    private readonly ActionButton _clearCacheBtn = new(RecordIcons.Trash, "Clear Cache", ButtonKind.Ghost, "Delete cached depth metadata and segments for the selected source(s)");
    private readonly ActionButton _cancelBtn = new(RecordIcons.Stop, "Cancel", ButtonKind.Record, "Stop after the current span finishes");

    private readonly ProgressBar _busyBar = new() { Minimum = 0, Maximum = 1, Height = 4, IsVisible = false };
    private readonly TextBlock _busyClock = new() { FontSize = 11, Foreground = ThemeColors.Neutral[9], IsVisible = false };
    private readonly TextBlock _status = new() { FontSize = 11, Foreground = ThemeColors.Neutral[10], TextWrapping = TextWrapping.Wrap };

    private readonly CheckBox _showDepthBox = new()
    {
        Content = "Show depth in viewer",
        FontSize = 12,
        VerticalAlignment = VerticalAlignment.Center,
        Focusable = false, // a focused checkbox would keep Space / arrows after a click elsewhere (the timeline is native and never takes the focus away)
    };
    private bool _syncingShowDepth;

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private Stopwatch? _runWatch;
    private CancellationTokenSource? _cts;

    private bool _running;
    private bool _refreshQueued;

    private List<DepthClipTarget> _targets = [];
    private List<SourceSpanPlan> _sourcePlans = [];

    public DepthPanelControl()
    {
        Background = ThemeColors.Neutral[1];
        Focusable = true;

        AddHandler(PointerPressedEvent, (_, _) =>
        {
            SparkyContext.FocusedPanel = AppPanel.DepthGen;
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
        _rangeBox.ItemsSource = new[] { "Entire clip", "In / Out", "Entire source" };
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

        // ---- Card 2: Model & Quality ----
        var qualityCard = new StackPanel { Spacing = 8 };
        qualityCard.Children.Add(AiPanelUi.Heading("Model & Quality"));

        qualityCard.Children.Add(AiPanelUi.SubLabel("Model"));
        _modelBox.ItemsSource = ModelOptions.Select(m => m.Label).ToArray();
        _modelBox.SelectedIndex = 0;
        qualityCard.Children.Add(_modelBox);

        qualityCard.Children.Add(AiPanelUi.SubLabel("Processing resolution"));
        _resBox.ItemsSource = ResOptions.Select(r => r.Label).ToArray();
        _resBox.SelectedIndex = 0;
        qualityCard.Children.Add(_resBox);

        _windowSlider = AiPanelUi.AddSliderRow(
            qualityCard,
            "Window size",
            4,
            24,
            2,
            16,
            v => $"{(int)Math.Round(v)} frames");
        _overlapSlider = AiPanelUi.AddSliderRow(
            qualityCard,
            "Window overlap",
            0,
            8,
            1,
            4,
            v => $"{(int)Math.Round(v)} frames");


        content.Children.Add(AiPanelUi.Card(qualityCard));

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

        // ---- Card 3: Depth view ----
        // The depth itself is saved automatically: ONE depth item per video / image source in the Assets panel (more depth generated for the
        // same source is added to it). This switch shows it in the viewer instead of the video, for the frames that have depth.
        var viewBody = new StackPanel { Spacing = 6 };
        viewBody.Children.Add(AiPanelUi.Heading("Depth View"));
        viewBody.Children.Add(_showDepthBox);
        viewBody.Children.Add(new TextBlock
        {
            Text = "Frames that have depth show it instead of the video. Frames without depth keep showing the video. The export always uses the video.",
            FontSize = 11,
            Foreground = ThemeColors.Neutral[10],
            TextWrapping = TextWrapping.Wrap,
        });
        _showDepthBox.IsChecked = DepthView.Enabled;
        content.Children.Add(AiPanelUi.Card(viewBody));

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
        _modelBox.SelectionChanged += (_, _) => RefreshPlan();
        _resBox.SelectionChanged += (_, _) => RefreshPlan();

        _generateBtn.Click += () => _ = RunAsync(forceRegenerate: false);
        _regenBtn.Click += () => _ = RunAsync(forceRegenerate: true);
        _clearCacheBtn.Click += ClearSelectedCache;
        _cancelBtn.Click += () => _cts?.Cancel();
        _showDepthBox.IsCheckedChanged += (_, _) =>
        {
            if (!_syncingShowDepth)
                DepthView.Enabled = _showDepthBox.IsChecked == true;
        };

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
        DepthStore.Changed += QueueRefresh;
        DepthView.Changed += OnDepthViewChanged;
        AiInstallService.Instance.Changed += OnAiInstallChanged;
        OnDepthViewChanged();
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
        DepthStore.Changed -= QueueRefresh;
        DepthView.Changed -= OnDepthViewChanged;
        AiInstallService.Instance.Changed -= OnAiInstallChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnAiInstallChanged(string? packageId)
    {
        if (packageId != null && !string.Equals(packageId, AiPackageId.Depth, StringComparison.OrdinalIgnoreCase))
            return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_running)
                UpdateRuntimeHint();
        });
    }

    /// <summary>The depth view was switched somewhere else (double click on a depth card): the switch follows.</summary>
    private void OnDepthViewChanged()
    {
        void Apply()
        {
            _syncingShowDepth = true;
            _showDepthBox.IsChecked = DepthView.Enabled;
            _syncingShowDepth = false;
        }

        if (Dispatcher.UIThread.CheckAccess())
            Apply();
        else
            Dispatcher.UIThread.Post(Apply);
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

    private string SelectedModelId => ModelOptions[Math.Clamp(_modelBox.SelectedIndex, 0, ModelOptions.Length - 1)].Id;
    private int SelectedProcessRes => ResOptions[Math.Clamp(_resBox.SelectedIndex, 0, ResOptions.Length - 1)].ProcessRes;
    private DepthRangeMode SelectedRangeMode => (DepthRangeMode)Math.Clamp(_rangeBox.SelectedIndex, 0, 2);

    private void UpdateRuntimeHint()
    {
        if (!DepthPro2Client.IsEnvironmentAvailable())
        {
            SetStatus("Depth Pro 2 is not available yet. Click Download above to install it.", isError: true);
            return;
        }
        SetStatus("Ready. Select one or more video/image clips on the timeline.", isError: false);
    }

    private void RefreshPlan()
    {
        if (_running)
            return;

        DepthRangeMode mode = SelectedRangeMode;
        string modelId = SelectedModelId;
        int processRes = SelectedProcessRes;

        TlTimeline? tl = TimelineContext.Instance.ActiveTimeline;
        if (tl == null)
        {
            _targets = [];
            _sourcePlans = [];
            _sourceSummary.Text = "Open a timeline to select video or image clips.";
            _sourceSummary.Foreground = ThemeColors.Neutral[9];
            _cacheSummary.Text = string.Empty;
            _clipListBox.IsVisible = false;
            UpdateActionButtons();
            return;
        }

        IReadOnlyList<TlClip> rawTargets = _commands.GetTargets();
        List<TlClip> visualClips = DepthRanges.FindSelectedVisualClips(tl, rawTargets, mode, out bool hasInOutBounds);

        var targets = new List<DepthClipTarget>();
        foreach (TlClip clip in visualClips)
        {
            string? sourcePath = DepthRanges.SourcePathOf(clip.Asset);
            string? decodePath = DepthRanges.DecodePathOf(clip.Asset, out bool usingProxy);
            if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(decodePath))
                continue;

            DepthSourceMeta? existingMeta = DepthStore.Load(sourcePath, modelId, processRes, decodePath);
            if (clip.Type == ClipType.Video && !DepthRanges.TryGetProbedVideo(decodePath, out _))
                _ = DepthRanges.EnsureProbedAsync(decodePath, QueueRefresh);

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
                existingMeta))
                continue;

            targets.Add(new DepthClipTarget(
                clip.Id,
                clip.Asset?.Name ?? clip.Type.ToString(),
                sourcePath,
                decodePath,
                usingProxy,
                clip.Type == ClipType.Image,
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
        _sourcePlans = BuildSourcePlans(targets, modelId, processRes);

        if (targets.Count == 0)
        {
            _sourceSummary.Text = mode == DepthRangeMode.InOut && !hasInOutBounds
                ? "Timeline In / Out points are not set (or Out <= In)."
                : mode == DepthRangeMode.InOut
                    ? "No video or image clips overlap the In / Out range."
                    : "Select one or more video or image clips on the timeline.";
            _sourceSummary.Foreground = ThemeColors.Neutral[9];
            _cacheSummary.Text = string.Empty;
            _clipListBox.IsVisible = false;
            UpdateActionButtons();
            return;
        }

        string names = string.Join(", ", targets.Take(3).Select(t => t.ClipName));
        string proxyTag = targets.All(t => t.UsingProxy) ? " · proxy" : " · original (proxy pending)";
        _sourceSummary.Text = (targets.Count == 1
            ? $"{targets[0].ClipName} ({FormatTargetSpan(targets[0])})"
            : $"{targets.Count} clips across {_sourcePlans.Count} source{(_sourcePlans.Count == 1 ? string.Empty : "s")}: {names}{(targets.Count > 3 ? ", ..." : string.Empty)}")
            + proxyTag;
        _sourceSummary.Foreground = ThemeColors.Neutral[14];

        int totalReq = _sourcePlans.Sum(p => p.TotalRequestedFrames);
        int totalCached = _sourcePlans.Sum(p => p.CachedFrames);
        int totalMissing = _sourcePlans.Sum(p => p.MissingFrames);

        if (totalMissing == 0)
        {
            _cacheSummary.Text = $"100% cached ({totalCached} frame{(totalCached == 1 ? string.Empty : "s")}) — nothing to generate.";
            _cacheSummary.Foreground = ThemeColors.Success[8];
        }
        else if (totalCached > 0)
        {
            _cacheSummary.Text = $"Partial cache: {totalCached}/{totalReq} frames cached · {totalMissing} missing frame{(totalMissing == 1 ? string.Empty : "s")} to generate.";
            _cacheSummary.Foreground = ThemeColors.Warning[8];
        }
        else
        {
            _cacheSummary.Text = $"Not cached yet · {totalReq} frame{(totalReq == 1 ? string.Empty : "s")} to generate.";
            _cacheSummary.Foreground = ThemeColors.Neutral[10];
        }

        PopulateClipList(targets, modelId, processRes);
        UpdateActionButtons();
    }

    private static List<SourceSpanPlan> BuildSourcePlans(
        IReadOnlyList<DepthClipTarget> targets,
        string modelId,
        int processRes)
    {
        var plans = new List<SourceSpanPlan>();
        foreach (IGrouping<string, DepthClipTarget> group in targets.GroupBy(t => t.SourcePath, StringComparer.OrdinalIgnoreCase))
        {
            DepthClipTarget first = group.First();
            DepthSourceMeta? meta = DepthStore.Load(first.SourcePath, modelId, processRes, first.DecodePath);
            int totalFrames = DepthRanges.TryGetProbedVideo(first.DecodePath, out ProbedVideoInfo probed) && probed.FrameCount > 0
                ? probed.FrameCount
                : (meta?.SourceFrameCount > 0 ? meta.SourceFrameCount : first.SourceTotalFrames);
            List<FrameSpan> requested = DepthRanges.MergeSpans(group.Select(t =>
            {
                int s = Math.Max(0, t.SourceStartFrame);
                int e = totalFrames > 0 ? Math.Min(totalFrames, t.SourceEndFrame) : t.SourceEndFrame;
                return new FrameSpan(s, e);
            }));
            IReadOnlyList<FrameSpan> covered = meta?.CoveredSpans() ?? [];
            List<FrameSpan> missing = DepthRanges.SubtractCovered(requested, covered, endTolerance: 1, knownTotalFrames: totalFrames);

            int reqCount = requested.Sum(s => s.Length);
            int missCount = missing.Sum(s => s.Length);
            int cachedCount = Math.Max(0, reqCount - missCount);

            plans.Add(new SourceSpanPlan(
                first.SourcePath,
                first.DecodePath,
                first.UsingProxy,
                Path.GetFileName(first.SourcePath),
                first.IsImage,
                meta?.SourceFps > 0 ? meta.SourceFps : first.SourceFps,
                totalFrames,
                meta?.SourceWidth > 0 ? meta.SourceWidth : first.SourceWidth,
                meta?.SourceHeight > 0 ? meta.SourceHeight : first.SourceHeight,
                requested,
                missing,
                reqCount,
                cachedCount,
                missCount));
        }
        return plans;
    }

    private void PopulateClipList(IReadOnlyList<DepthClipTarget> targets, string modelId, int processRes)
    {
        _clipListPanel.Children.Clear();
        const int MaxShown = 6;
        foreach (DepthClipTarget t in targets.Take(MaxShown))
        {
            DepthSourceMeta? meta = DepthStore.Load(t.SourcePath, modelId, processRes, t.DecodePath);
            int knownTotal = DepthRanges.TryGetProbedVideo(t.DecodePath, out ProbedVideoInfo probed) && probed.FrameCount > 0
                ? probed.FrameCount
                : (meta?.SourceFrameCount > 0 ? meta.SourceFrameCount : t.SourceTotalFrames);
            int spanStart = Math.Max(0, t.SourceStartFrame);
            int spanEnd = knownTotal > 0 ? Math.Min(knownTotal, t.SourceEndFrame) : t.SourceEndFrame;
            int req = Math.Max(1, spanEnd - spanStart);
            int miss = meta == null
                ? req
                : spanEnd <= spanStart
                    ? 0
                    : DepthRanges.SubtractCovered([new FrameSpan(spanStart, spanEnd)], meta.CoveredSpans(), 1, knownTotal).Sum(s => s.Length);
            int cached = Math.Max(0, req - miss);

            string badgeText;
            IBrush badgeColor;
            if (miss == 0)
            {
                badgeText = "Cached";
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
                Text = FormatTargetSpan(t),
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

    private static string FormatTargetSpan(DepthClipTarget t) =>
        t.IsImage ? "Image" : $"f{t.SourceStartFrame}–{t.SourceEndFrame}";

    private void UpdateActionButtons()
    {
        bool hasTargets = _targets.Count > 0;
        int totalMissing = _sourcePlans.Sum(p => p.MissingFrames);
        bool hasAnyCache = _sourcePlans.Any(p =>
            DepthStore.Load(p.SourcePath, SelectedModelId, SelectedProcessRes, p.DecodePath) != null);

        // everything cached AND already saved in the depth item of every source: nothing left to do
        bool allSaved = hasTargets && _sourcePlans.All(p =>
        {
            DepthSourceMeta? m = DepthStore.Load(p.SourcePath, SelectedModelId, SelectedProcessRes, p.DecodePath);
            return m != null && DepthStore.IsSourceMediaCurrent(m);
        });

        _generateBtn.IsEnabled = !_running && hasTargets && !(totalMissing == 0 && allSaved);
        _generateBtn.Text = !hasTargets
            ? "Generate Depth"
            : totalMissing > 0
                ? $"Generate Depth ({totalMissing} frame{(totalMissing == 1 ? string.Empty : "s")})"
                : allSaved
                    ? "Depth up to date"
                    : "Save Depth to Assets";

        _regenBtn.IsEnabled = !_running && hasTargets;
        _clearCacheBtn.IsEnabled = !_running && hasAnyCache;
        _cancelBtn.IsVisible = _running;
        _rangeBox.IsEnabled = !_running;
        _modelBox.IsEnabled = !_running;
        _resBox.IsEnabled = !_running;
    }

    private void ClearSelectedCache()
    {
        if (_running || _sourcePlans.Count == 0)
            return;

        string modelId = SelectedModelId;
        int processRes = SelectedProcessRes;
        foreach (SourceSpanPlan plan in _sourcePlans)
            DepthStore.Clear(plan.SourcePath, modelId, processRes);

        SetStatus($"Cleared depth cache for {_sourcePlans.Count} source{(_sourcePlans.Count == 1 ? string.Empty : "s")}.", isError: false);
        RefreshPlan();
    }

    private async Task RunAsync(bool forceRegenerate)
    {
        if (_running)
            return;

        RefreshPlan();
        if (_targets.Count == 0 || _sourcePlans.Count == 0)
        {
            SetStatus("Select one or more video or image clips first.", isError: true);
            return;
        }

        string[] unprobed = _targets
            .Where(t => !t.IsImage && !DepthRanges.TryGetProbedVideo(t.DecodePath, out _))
            .Select(t => t.DecodePath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (unprobed.Length > 0)
        {
            await DepthRanges.EnsureProbedAllAsync(unprobed, CancellationToken.None);
            RefreshPlan();
            if (_targets.Count == 0 || _sourcePlans.Count == 0)
            {
                SetStatus("Select one or more video or image clips first.", isError: true);
                return;
            }
        }

        if (!DepthPro2Client.IsEnvironmentAvailable())
        {
            SetStatus("Depth Pro 2 is not available yet. Click Download above to install it.", isError: true);
            return;
        }

        string modelId = SelectedModelId;
        int processRes = SelectedProcessRes;
        int windowSize = Math.Clamp((int)Math.Round(_windowSlider.Value), 4, 24);
        int overlap = Math.Clamp((int)Math.Round(_overlapSlider.Value), 0, Math.Min(8, windowSize - 1));

        List<SourceSpanPlan> plansSnapshot = [.. _sourcePlans];

        // Split long video spans into bounded segments so RAM stays low (~0.3-0.7 GB per segment),
        // progress updates smoothly, and Cancel stops cleanly while keeping finished chunks cached.
        const int MaxVideoSegmentFrames = 180;
        const int MinTailFrames = 32;

        static IEnumerable<FrameSpan> SplitSpan(FrameSpan span, bool isImage)
        {
            if (isImage || span.Length <= MaxVideoSegmentFrames + MinTailFrames)
            {
                yield return span;
                yield break;
            }

            int cursor = span.Start;
            while (cursor < span.End)
            {
                int remaining = span.End - cursor;
                int chunkEnd = remaining <= MaxVideoSegmentFrames + MinTailFrames
                    ? span.End
                    : cursor + MaxVideoSegmentFrames;
                yield return new FrameSpan(cursor, chunkEnd);
                cursor = chunkEnd;
            }
        }

        var workSpans = new List<(SourceSpanPlan Source, FrameSpan Span, bool UseLeftAnchor, bool UseRightAnchor)>();
        int reusedFrames = 0;
        foreach (SourceSpanPlan sp in plansSnapshot)
        {
            if (forceRegenerate)
            {
                foreach (FrameSpan req in sp.RequestedSpans)
                {
                    int chunkIdx = 0;
                    foreach (FrameSpan chunk in SplitSpan(req, sp.IsImage))
                    {
                        workSpans.Add((sp, chunk, UseLeftAnchor: chunkIdx > 0, UseRightAnchor: false));
                        chunkIdx++;
                    }
                }
            }
            else
            {
                reusedFrames += sp.CachedFrames;
                foreach (FrameSpan miss in sp.MissingSpans)
                {
                    foreach (FrameSpan chunk in SplitSpan(miss, sp.IsImage))
                        workSpans.Add((sp, chunk, UseLeftAnchor: true, UseRightAnchor: true));
                }
            }
        }

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        CancellationToken ct = _cts.Token;

        int totalSteps = workSpans.Count + plansSnapshot.Count;
        int doneSteps = 0;
        int generatedFrames = 0;
        var sw = Stopwatch.StartNew();

        bool needsGpu = workSpans.Count > 0;
        bool coldStart = needsGpu && !DepthPro2Client.IsWorkerRunning;
        SetBusyUi(true, totalSteps, coldStart
            ? "Loading Depth Pro 2 onto GPU..."
            : needsGpu
                ? "Generating depth maps..."
                : "Exporting cached depth (0 GPU / CPU-only)...", indeterminate: coldStart);

        try
        {
            // Step A: Generate only uncovered (or forced) spans via GPU worker.
            for (int i = 0; i < workSpans.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                (SourceSpanPlan source, FrameSpan span, bool useLeftAnchor, bool useRightAnchor) = workSpans[i];
                string cacheDir = DepthStore.CacheDirFor(source.SourcePath, modelId, processRes);

                if (source.IsImage)
                {
                    SetProgress(doneSteps, totalSteps, $"Generating image depth: {source.SourceName}...", indeterminate: i == 0 && coldStart);
                    string imageDepthPath = DepthStore.SourceMediaPathFor(cacheDir, source.SourceName, isImage: true);

                    DepthImageResponse resp = await DepthPro2Client.GenerateImageAsync(new DepthImageRequest
                    {
                        SourcePath = source.DecodePath,
                        ModelId = modelId,
                        ProcessRes = processRes,
                        CacheDir = cacheDir,
                        ExportGrayPath = imageDepthPath,
                        ExportVisPath = string.Empty,
                        PreviewPath = string.Empty,
                    }, ct);

                    if (!resp.Ok)
                    {
                        SetStatus(resp.Error ?? $"Failed generating depth for {source.SourceName}.", isError: true);
                        return;
                    }

                    DepthSourceMeta saved = DepthStore.RecordSegment(
                        source.SourcePath,
                        source.SourceName,
                        source.DecodePath,
                        source.UsingProxy,
                        "image",
                        modelId,
                        processRes,
                        resp.Width,
                        resp.Height,
                        0.0,
                        1,
                        resp.DepthWidth,
                        resp.DepthHeight,
                        0,
                        1,
                        resp.SegmentFile,
                        resp.DispLow,
                        resp.DispHigh,
                        replaceAllExisting: forceRegenerate);

                    DepthStore.RecordExport(saved, DepthStore.SourceExportKey, imageDepthPath, string.Empty, string.Empty);
                    generatedFrames += 1;
                }
                else
                {
                    DepthAnchorSpec? leftAnchor = null;
                    DepthAnchorSpec? rightAnchor = null;
                    if (useLeftAnchor || useRightAnchor)
                    {
                        DepthSourceMeta? existing = DepthStore.Load(source.SourcePath, modelId, processRes, source.DecodePath);
                        if (existing != null)
                        {
                            (DepthSegmentMeta? left, DepthSegmentMeta? right) = DepthRanges.FindBoundaryAnchors(span, existing.Segments);
                            if (useLeftAnchor && left != null)
                                leftAnchor = new DepthAnchorSpec { File = left.File, Start = left.Start, End = left.End };
                            if (useRightAnchor && right != null)
                                rightAnchor = new DepthAnchorSpec { File = right.File, Start = right.Start, End = right.End };
                        }
                    }

                    SetProgress(
                        doneSteps,
                        totalSteps,
                        $"Generating {source.SourceName} frames {span.Start}–{span.End} ({i + 1}/{workSpans.Count})...",
                        indeterminate: i == 0 && coldStart);

                    DepthVideoSpanResponse resp = await DepthPro2Client.GenerateVideoSpanAsync(new DepthVideoSpanRequest
                    {
                        SourcePath = source.DecodePath,
                        ModelId = modelId,
                        ProcessRes = processRes,
                        WindowSize = windowSize,
                        Overlap = overlap,
                        StartFrame = span.Start,
                        EndFrame = span.End,
                        CacheDir = cacheDir,
                        LeftAnchor = leftAnchor,
                        RightAnchor = rightAnchor,
                    }, ct);

                    if (!resp.Ok)
                    {
                        SetStatus(resp.Error ?? $"Failed generating depth for {source.SourceName} [{span.Start}..{span.End}).", isError: true);
                        return;
                    }

                    DepthStore.RecordSegment(
                        source.SourcePath,
                        source.SourceName,
                        source.DecodePath,
                        source.UsingProxy,
                        "video",
                        modelId,
                        processRes,
                        resp.Width,
                        resp.Height,
                        resp.Fps,
                        resp.TotalFrames,
                        resp.DepthWidth,
                        resp.DepthHeight,
                        resp.StartFrame,
                        resp.EndFrame,
                        resp.SegmentFile,
                        resp.DispLow,
                        resp.DispHigh);

                    generatedFrames += Math.Max(0, resp.EndFrame - resp.StartFrame);
                }

                doneSteps++;
            }

            // Step B: keep ONE depth media per source (a full length video that is black where nothing was generated yet, a PNG for an image).
            // It is rewritten from the cached segments (CPU only, 0 GPU) whenever the cache holds depth it lacks, so it only ever grows;
            // a source whose media is already current is not touched.
            int savedSources = await SaveSourceMediaAsync(plansSnapshot, modelId, processRes, doneSteps, totalSteps, ct);

            sw.Stop();
            string where = $"{plansSnapshot.Count} depth item{(plansSnapshot.Count == 1 ? string.Empty : "s")} in Assets";
            string summary = generatedFrames > 0 && reusedFrames > 0
                ? $"Done in {sw.Elapsed.TotalSeconds:0.1}s · generated {generatedFrames} new frame{(generatedFrames == 1 ? string.Empty : "s")}, reused {reusedFrames} cached · {where}."
                : generatedFrames > 0
                    ? $"Done in {sw.Elapsed.TotalSeconds:0.1}s · generated {generatedFrames} frame{(generatedFrames == 1 ? string.Empty : "s")} · {where}."
                    : savedSources > 0
                        ? $"Saved from cache in {sw.Elapsed.TotalSeconds:0.1}s · reused {reusedFrames} cached frame{(reusedFrames == 1 ? string.Empty : "s")} (0 GPU) · {where}."
                        : $"Already up to date · reused {reusedFrames} cached frame{(reusedFrames == 1 ? string.Empty : "s")} (0 GPU).";

            SetStatus(summary, isError: false, isSuccess: true);
        }
        catch (OperationCanceledException)
        {
            // what was generated before the cancel still goes into the depth items
            try { await SaveSourceMediaAsync(plansSnapshot, modelId, processRes, 0, 1, CancellationToken.None); }
            catch { }
            SetStatus($"Cancelled after {sw.Elapsed.TotalSeconds:0.1}s. Completed spans were saved.", isError: false);
        }
        catch (Exception ex)
        {
            SetStatus("Depth generation failed: " + ex.Message, isError: true);
        }
        finally
        {
            SetBusyUi(false, 1, null);
            RefreshPlan();
        }
    }

    /// <summary>
    /// Writes (or updates) the ONE depth media of every source from its cached segments, and records it so the Assets panel shows one depth item per source
    /// and the viewer's depth view can use it. A source whose media already holds all cached depth is skipped. Returns how many were written.
    /// </summary>
    private async Task<int> SaveSourceMediaAsync(
        IReadOnlyList<SourceSpanPlan> plans,
        string modelId,
        int processRes,
        int doneSteps,
        int totalSteps,
        CancellationToken ct)
    {
        string? ffmpegPath = DepthPro2Client.FindFfmpeg();
        int written = 0;

        foreach (SourceSpanPlan plan in plans)
        {
            ct.ThrowIfCancellationRequested();
            DepthSourceMeta? meta = DepthStore.Load(plan.SourcePath, modelId, processRes, plan.DecodePath);
            if (meta == null || meta.Segments.Count == 0)
            {
                doneSteps++;
                continue;
            }

            if (DepthStore.IsSourceMediaCurrent(meta)) // (any newly generated depth made it stale)
            {
                doneSteps++;
                continue;
            }

            string cacheDir = meta.CacheDir ?? DepthStore.CacheDirFor(plan.SourcePath, modelId, processRes);
            string mediaPath = plan.IsImage
                ? DepthStore.SourceMediaPathFor(cacheDir, plan.SourceName, isImage: true)
                : DepthStore.NewSourceVideoPath(cacheDir, plan.SourceName);
            int totalFrames = Math.Max(plan.SourceTotalFrames, meta.SourceFrameCount);

            SetProgress(doneSteps, totalSteps, $"Saving depth: {plan.SourceName}...", indeterminate: false);

            DepthExportResponse resp = await DepthPro2Client.ExportCachedAsync(new DepthExportRequest
            {
                MediaType = plan.IsImage ? "image" : "video",
                SourcePath = plan.DecodePath,
                Segments = meta.Segments.Select(s => new DepthExportSegmentSpec
                {
                    Start = s.Start,
                    End = s.End,
                    File = s.File,
                }).ToList(),
                StartFrame = 0,
                EndFrame = plan.IsImage ? 1 : Math.Max(1, totalFrames),
                DispLow = meta.GlobalDispLow,
                DispHigh = meta.GlobalDispHigh,
                ExportGrayPath = mediaPath,
                ExportVisPath = string.Empty,
                PreviewPath = string.Empty,
                FfmpegPath = ffmpegPath,
                AllowGaps = !plan.IsImage,
            }, ct);

            if (!resp.Ok)
                throw new InvalidOperationException(resp.Error ?? $"Saving the depth of {plan.SourceName} failed.");

            DepthStore.RecordExport(meta, DepthStore.SourceExportKey, mediaPath, string.Empty, string.Empty);
            if (!plan.IsImage)
                DepthStore.DeleteOldSourceMedia(cacheDir, plan.SourceName, mediaPath);
            written++;
            doneSteps++;
        }

        return written;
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
