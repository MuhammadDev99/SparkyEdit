namespace SparkyEdit.SilencePanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SparkyEdit.AssetPanel;
using SparkyEdit.Helpers;
using SparkyEdit.PlaybackPipeline.AudioOutput;
using SparkyEdit.RecordPanel;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TimelinePanel.Features;
using SparkyEdit.TtsPanel;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using CoreLimits = SparkyEdit.TimelinePanel.Core.Limits;
using TlTrack = SparkyEdit.TimelinePanel.Core.Track;
using TlClip = SparkyEdit.TimelinePanel.Core.Clip;
using TlTimeline = SparkyEdit.TimelinePanel.Core.Timeline;

/// <summary>
/// The Silence panel (a tab of <c>LeftPanelHost</c>): select audio clips on the timeline, drag the sliders (threshold, shortest silence, padding,
/// shortest sound) and press Trim. The graph shows what would be removed while you drag. Trimming cuts every selected clip (and the video linked to it)
/// at the silences and deletes them, optionally closing the gaps, as one undo step.
/// </summary>
public sealed class SilencePanelControl : Grid
{
    private readonly EffectCommands _commands = EffectCommands.Instance;

    private readonly TextBlock _sourceSummary = new() { FontSize = 12, Foreground = ThemeColors.Neutral[14], TextWrapping = TextWrapping.Wrap };
    private readonly SilencePreview _preview = new();
    private readonly TextBlock _stats = new() { FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = ThemeColors.Neutral[13], TextWrapping = TextWrapping.Wrap };

    private BoundSlider _thresholdSlider = null!;
    private BoundSlider _minSilenceSlider = null!;
    private BoundSlider _paddingSlider = null!;
    private BoundSlider _minSoundSlider = null!;

    private readonly SparkyToggle _rippleToggle = new(ToggleState.On);
    private readonly SparkyToggle _linkedToggle = new(ToggleState.On);

    private readonly ActionButton _autoBtn = new(null, "Auto threshold", ButtonKind.Normal, "Pick a threshold from the quietest and loudest parts of the selected clips");
    private readonly ActionButton _resetBtn = new(null, "Reset", ButtonKind.Ghost, "Put the sliders back to their defaults");
    private readonly ActionButton _trimBtn = new(RecordIcons.Levels, "Trim Silence", ButtonKind.Accent, "Cut the silences out of the selected clips (one undo step)");
    private readonly ProgressBar _busyBar = new() { IsIndeterminate = true, Height = 4, IsVisible = false };
    private readonly TextBlock _status = new() { FontSize = 11, Foreground = ThemeColors.Neutral[10], TextWrapping = TextWrapping.Wrap };

    private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(80) };

    private const double DefaultThresholdDb = -40.0;
    private const double DefaultMinSilenceMs = 400.0;
    private const double DefaultPaddingMs = 100.0;
    private const double DefaultMinSoundMs = 30.0;

    /// <summary>A selected audio clip as it was when it was looked at: the numbers the level graph depends on are copied, so a worker thread never reads a clip the user is editing.</summary>
    private sealed record Target(TlClip Clip, string Name, string Wav, string Key, int SourceIn, int Duration, double Speed, bool Reversed);

    /// <summary>The envelope of every selected clip, kept while the clip's audio, trim and speed stay the same (moving a clip does not change it).</summary>
    private readonly Dictionary<string, float[]> _envelopes = [];

    private List<Target> _targets = [];
    private int _skippedClips;

    private sealed record PlanItem(Target Target, float[] Db, List<SilenceCut> Cuts);

    private List<PlanItem> _plan = [];

    private bool _refreshQueued;
    private int _version;
    private int _busyCount;
    private bool _trimming;

    public SilencePanelControl()
    {
        Background = ThemeColors.Neutral[1];
        Focusable = true;

        AddHandler(PointerPressedEvent, (_, _) => SparkyContext.FocusedPanel = AppPanel.Silence, RoutingStrategies.Tunnel, handledEventsToo: true);

        var content = new StackPanel { Spacing = 12, Margin = new Thickness(14) };

        // ---- Card 1: what is selected + what would happen ----
        var sourceCard = new StackPanel { Spacing = 8 };
        sourceCard.Children.Add(AiPanelUi.Heading("Trim Silence", RecordIcons.Levels));
        sourceCard.Children.Add(_sourceSummary);
        sourceCard.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Child = _preview,
        });
        sourceCard.Children.Add(_stats);
        content.Children.Add(AiPanelUi.Card(sourceCard));

        // ---- Card 2: the sliders ----
        var sliderCard = new StackPanel { Spacing = 8 };
        sliderCard.Children.Add(AiPanelUi.Heading("Detection"));
        _thresholdSlider = AiPanelUi.AddSliderRow(sliderCard, "Threshold (quieter than this is silence)", -80, -10, 1, DefaultThresholdDb,
            v => v.ToString("0", CultureInfo.InvariantCulture) + " dB", _ => ScheduleRecompute());
        _minSilenceSlider = AiPanelUi.AddSliderRow(sliderCard, "Shortest silence to cut", 50, 3000, 10, DefaultMinSilenceMs,
            v => FormatMs(v), _ => ScheduleRecompute());
        _paddingSlider = AiPanelUi.AddSliderRow(sliderCard, "Padding kept around sounds", 0, 500, 10, DefaultPaddingMs,
            v => FormatMs(v), _ => ScheduleRecompute());
        _minSoundSlider = AiPanelUi.AddSliderRow(sliderCard, "Ignore sounds shorter than", 0, 500, 10, DefaultMinSoundMs,
            v => FormatMs(v), _ => ScheduleRecompute());

        var helperRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 6, Margin = new Thickness(0, 4, 0, 0) };
        Grid.SetColumn(_autoBtn, 1);
        Grid.SetColumn(_resetBtn, 2);
        helperRow.Children.Add(_autoBtn);
        helperRow.Children.Add(_resetBtn);
        sliderCard.Children.Add(helperRow);
        content.Children.Add(AiPanelUi.Card(sliderCard));

        // ---- Card 3: options + the button ----
        var trimCard = new StackPanel { Spacing = 8 };
        trimCard.Children.Add(AiPanelUi.Heading("Trim"));
        trimCard.Children.Add(ToggleRow("Ripple (close the gaps)", "Everything behind a cut moves up. Off leaves empty gaps.", _rippleToggle));
        trimCard.Children.Add(ToggleRow("Cut linked video too", "The picture linked to an audio clip is cut at the same places, so they stay in sync.", _linkedToggle));
        _trimBtn.Height = 34;
        _trimBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        trimCard.Children.Add(_trimBtn);
        trimCard.Children.Add(_busyBar);
        trimCard.Children.Add(_status);
        content.Children.Add(AiPanelUi.Card(trimCard));

        Children.Add(new ScrollViewer
        {
            Content = content,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        });

        _debounce.Tick += (_, _) =>
        {
            _debounce.Stop();
            Recompute();
        };
        _autoBtn.Click += AutoThreshold;
        _resetBtn.Click += ResetSliders;
        _trimBtn.Click += () => _ = TrimAsync();
        _rippleToggle.StateChanged += _ => UpdateStats();
        _linkedToggle.StateChanged += _ => UpdateStats();

        UpdateTrimButton();
    }

    private static string FormatMs(double v) => v >= 1000 ? (v / 1000.0).ToString("0.00", CultureInfo.InvariantCulture) + " s" : v.ToString("0", CultureInfo.InvariantCulture) + " ms";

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

    // ------------------------------------------------------------------ keeping up with the timeline

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        SyncManager.Instance.StateChangeApplied += OnStateChange;
        SessionManager.Instance.Updated += OnSessionChanged;
        SessionManager.Instance.Ended += OnSessionChanged;
        SessionManager.Instance.Cancelled += OnSessionChanged;
        TimelineContext.Instance.ActiveTimelineChanged += QueueRefresh;
        SparkyContext.ActiveProjectChanged += QueueRefresh;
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
        base.OnDetachedFromVisualTree(e);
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

    // A value drag (EffectScrubSession: the viewer's move / scale / rotate, an Effect Controls field) changes no selection and no audio: nothing to re-read, and it fires on every mouse move
    private void OnSessionChanged(ISession session)
    {
        if (session is EffectScrubSession)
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
            if (IsVisible)
            {
                using var selectLogRefresh = SelectLog.Begin("Silence.Refresh (posted, until its first await)");
                _ = RefreshAsync();
            }
        }, DispatcherPriority.Background);
    }

    private void ScheduleRecompute()
    {
        _debounce.Stop();
        _debounce.Start();
    }

    private double CurrentFps()
    {
        TlTimeline? tl = TimelineContext.Instance.ActiveTimeline;
        double fps = tl?.FrameRate.ToFps() ?? 0.0;
        return fps > 0 ? fps : 30.0;
    }

    // ------------------------------------------------------------------ the selected clips

    /// <summary>Every selected audio clip, plus the audio linked to each selected video / sequence clip. Each clip once, in timeline order.</summary>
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

    private List<Target> ResolveTargets()
    {
        _skippedClips = 0;
        var result = new List<Target>();
        TlTimeline? tl = TimelineContext.Instance.ActiveTimeline;
        if (tl == null)
            return result;

        foreach (TlClip clip in FindSelectedAudioClips(tl))
        {
            string? wav = clip.Asset is AudioAsset audio ? AudioPlanBuilder.WavPathOf(audio) : null;
            if (wav == null)
            {
                _skippedClips++; // a nested sequence's sound, or audio whose cache has not finished
                continue;
            }

            double speed = clip.Speed > 0 ? clip.Speed : 1.0;
            string key = string.Join("|", wav, clip.SourceIn.ToString(CultureInfo.InvariantCulture), clip.Duration.ToString(CultureInfo.InvariantCulture),
                speed.ToString("R", CultureInfo.InvariantCulture), clip.IsReversed ? "r" : "f");
            result.Add(new Target(clip, clip.Asset?.Name ?? "Audio", wav, key, clip.SourceIn, clip.Duration, speed, clip.IsReversed));
        }

        return result;
    }

    private async Task RefreshAsync()
    {
        int version = ++_version;
        double fps = CurrentFps();
        List<Target> targets = ResolveTargets();
        _targets = targets;

        List<Target> missing = targets.Where(t => !_envelopes.ContainsKey(t.Key)).DistinctBy(t => t.Key).ToList();
        if (missing.Count > 0)
        {
            SetBusy(true);
            _status.Text = "Reading audio levels...";
            List<(string Key, float[]? Db)> computed;
            try
            {
                computed = await Task.Run(() =>
                {
                    var list = new List<(string, float[]?)>(missing.Count);
                    foreach (Target m in missing)
                        list.Add((m.Key, SilenceDetector.Envelope(m.Wav, m.SourceIn, m.Duration, m.Speed, m.Reversed, fps)));
                    return list;
                });
            }
            finally
            {
                SetBusy(false);
            }

            if (_envelopes.Count > 300)
                _envelopes.Clear();
            foreach ((string key, float[]? db) in computed)
            {
                if (db != null)
                    _envelopes[key] = db;
            }

            if (version == _version)
                _status.Text = string.Empty;
        }

        if (version == _version)
            Recompute();
    }

    private void SetBusy(bool busy)
    {
        _busyCount = Math.Max(0, _busyCount + (busy ? 1 : -1));
        _busyBar.IsVisible = _busyCount > 0;
        UpdateTrimButton();
    }

    // ------------------------------------------------------------------ detection

    private SilenceSettings CurrentSettings() => new(_thresholdSlider.Value, _minSilenceSlider.Value, _paddingSlider.Value, _minSoundSlider.Value);

    private void Recompute()
    {
        double fps = CurrentFps();
        SilenceSettings settings = CurrentSettings();

        var plan = new List<PlanItem>(_targets.Count);
        foreach (Target t in _targets)
        {
            if (!_envelopes.TryGetValue(t.Key, out float[]? db))
                continue;
            plan.Add(new PlanItem(t, db, SilenceDetector.FindCuts(db, t.Clip.Start, t.Clip.End, fps, settings)));
        }

        _plan = plan;

        // Summary of the selection
        if (_targets.Count == 0)
        {
            _sourceSummary.Text = _skippedClips > 0
                ? $"{_skippedClips} selected audio clip{(_skippedClips == 1 ? " has" : "s have")} no audio file to read yet (nested sequence, or still being cached)."
                : "Select one or more audio clips (or video clips with audio) on the timeline.";
            _sourceSummary.Foreground = ThemeColors.Neutral[9];
        }
        else
        {
            string names = string.Join(", ", _targets.Take(3).Select(t => t.Name));
            _sourceSummary.Text = _targets.Count == 1
                ? _targets[0].Name
                : $"{_targets.Count} audio clips: {names}{(_targets.Count > 3 ? ", ..." : string.Empty)}";
            if (_skippedClips > 0)
                _sourceSummary.Text += $"  ({_skippedClips} skipped: no audio file)";
            _sourceSummary.Foreground = ThemeColors.Neutral[14];
        }

        // Graph: every clip's windows, red where the settings would cut
        var segments = new List<SilencePreview.Segment>(plan.Count);
        foreach (PlanItem p in plan)
        {
            var cut = new bool[p.Db.Length];
            foreach (SilenceCut c in p.Cuts)
            {
                // frames -> windows of this clip
                int w0 = (int)Math.Floor((c.StartFrame - p.Target.Clip.Start) / fps / SilenceDetector.WindowSeconds + 1e-6);
                int w1 = (int)Math.Ceiling((c.EndFrame - p.Target.Clip.Start) / fps / SilenceDetector.WindowSeconds - 1e-6);
                for (int w = Math.Max(0, w0); w < Math.Min(cut.Length, w1); w++)
                    cut[w] = true;
            }
            segments.Add(new SilencePreview.Segment(p.Db, cut));
        }
        _preview.Set(segments, settings.ThresholdDb);

        UpdateStats();
    }

    private void UpdateStats()
    {
        double fps = CurrentFps();
        int cutCount = _plan.Sum(p => p.Cuts.Count);
        long removedFrames = _plan.Sum(p => p.Cuts.Sum(c => (long)(c.EndFrame - c.StartFrame)));
        long totalFrames = _plan.Sum(p => (long)p.Target.Duration);

        if (_plan.Count == 0)
        {
            _stats.Text = string.Empty;
        }
        else if (cutCount == 0)
        {
            _stats.Text = "No silence found with these settings.";
        }
        else
        {
            double pct = totalFrames > 0 ? 100.0 * removedFrames / totalFrames : 0.0;
            _stats.Text = $"{cutCount} silence{(cutCount == 1 ? string.Empty : "s")} to cut: {removedFrames / fps:0.0} s of {totalFrames / fps:0.0} s ({pct:0}%)";
        }

        UpdateTrimButton();
    }

    private void UpdateTrimButton()
    {
        bool ready = !_trimming && _busyCount == 0 && _plan.Any(p => p.Cuts.Count > 0);
        _trimBtn.IsEnabled = ready;
        int n = _plan.Sum(p => p.Cuts.Count);
        _trimBtn.Text = n > 0 ? $"Trim {n} Silence{(n == 1 ? string.Empty : "s")}" : "Trim Silence";
    }

    private void ResetSliders()
    {
        _thresholdSlider.SetValue(DefaultThresholdDb);
        _minSilenceSlider.SetValue(DefaultMinSilenceMs);
        _paddingSlider.SetValue(DefaultPaddingMs);
        _minSoundSlider.SetValue(DefaultMinSoundMs);
        Recompute();
    }

    /// <summary>Picks a threshold between the noise floor (the quietest tenth of the clips) and the speech level (the loudest few percent).</summary>
    private void AutoThreshold()
    {
        var all = new List<float>();
        foreach (Target t in _targets)
        {
            if (_envelopes.TryGetValue(t.Key, out float[]? db))
                all.AddRange(db);
        }

        if (all.Count < 10)
        {
            _status.Text = "Select audio clips first.";
            _status.Foreground = ThemeColors.Neutral[10];
            return;
        }

        float[] sorted = [.. all];
        Array.Sort(sorted);
        double floor = sorted[(int)(sorted.Length * 0.10)];
        double loud = sorted[Math.Min(sorted.Length - 1, (int)(sorted.Length * 0.95))];
        double threshold = Math.Clamp(Math.Round(floor + ((loud - floor) * 0.20)), -70.0, -25.0);

        _thresholdSlider.SetValue(threshold);
        _status.Text = $"Threshold set to {threshold:0} dB (noise floor about {floor:0} dB, speech about {loud:0} dB).";
        _status.Foreground = ThemeColors.Neutral[10];
        Recompute();
    }

    // ------------------------------------------------------------------ trimming

    private async Task TrimAsync()
    {
        if (_trimming || _busyCount > 0)
            return;

        _debounce.Stop();

        // The clips may have been trimmed / replaced since the graph was made: look again before cutting anything
        List<Target> live = ResolveTargets();
        if (!live.Select(t => t.Key).SequenceEqual(_targets.Select(t => t.Key)))
        {
            SetStatus("The selection changed. Reading it again, press Trim once more.", isError: false);
            QueueRefresh();
            return;
        }

        Recompute(); // the sliders as they are right now
        List<PlanItem> work = _plan.Where(p => p.Cuts.Count > 0).ToList();
        if (work.Count == 0)
        {
            SetStatus("No silence found with these settings.", isError: false);
            return;
        }

        _trimming = true;
        UpdateTrimButton();
        try
        {
            await Task.Yield(); // let the button repaint before the edit
            (int cuts, double removedSeconds, bool rippleBlocked, int lockedSkipped) = ApplyTrim(work, _rippleToggle.IsOn, _linkedToggle.IsOn);
            string text = $"Removed {cuts} silence{(cuts == 1 ? string.Empty : "s")} ({removedSeconds:0.0} s). Ctrl+Z undoes it in one step.";
            if (rippleBlocked)
                text += " The gaps could not be closed (clips behind would overlap), so they were left empty.";
            if (lockedSkipped > 0)
                text += $" {lockedSkipped} clip{(lockedSkipped == 1 ? string.Empty : "s")} on locked tracks {(lockedSkipped == 1 ? "was" : "were")} left alone.";
            SetStatus(text, isError: false, isSuccess: true);
        }
        catch (Exception ex)
        {
            SetStatus("Could not trim: " + ex.Message + " If part of it was applied, Ctrl+Z undoes it.", isError: true);
        }
        finally
        {
            _trimming = false;
            QueueRefresh();
        }
    }

    /// <summary>
    /// Cuts every clip of <paramref name="work"/> (and the clips linked to it) at the edges of its silences, deletes the pieces inside the silences and,
    /// with <paramref name="ripple"/>, closes the holes. One undo step. Runs on the UI thread.
    /// </summary>
    private static (int Cuts, double RemovedSeconds, bool RippleBlocked, int LockedSkipped) ApplyTrim(List<PlanItem> work, bool ripple, bool includeLinked)
    {
        TlTimeline timeline = TimelineEditor.Timeline.GetActive();
        double fps = timeline.FrameRate.ToFps();
        if (fps <= 0)
            fps = 30.0;

        // 1. Who gets cut where: the audio clip itself and, with "linked", the clips that share its link (the picture of a video)
        var famCuts = new Dictionary<TlClip, List<SilenceCut>>();
        int lockedSkipped = 0;
        int totalCuts = 0;
        long removedFrames = 0;

        void Give(TlClip clip, List<SilenceCut> cuts)
        {
            if (clip.Track == null || clip.Track.IsLocked)
            {
                lockedSkipped++;
                return;
            }
            if (!famCuts.TryGetValue(clip, out List<SilenceCut>? list))
            {
                list = [];
                famCuts[clip] = list;
            }
            list.AddRange(cuts);
        }

        foreach (PlanItem item in work)
        {
            TlClip clip = item.Target.Clip;
            if (clip.Track == null || clip.Track.IsLocked)
            {
                lockedSkipped++;
                continue;
            }

            totalCuts += item.Cuts.Count;
            removedFrames += item.Cuts.Sum(c => (long)(c.EndFrame - c.StartFrame));
            Give(clip, item.Cuts);

            if (includeLinked && clip.LinkId is int link)
            {
                foreach (TlClip other in timeline.Clips)
                {
                    if (!ReferenceEquals(other, clip) && other.LinkId == link && !work.Any(w => ReferenceEquals(w.Target.Clip, other)))
                        Give(other, item.Cuts);
                }
            }
        }

        if (famCuts.Count == 0)
            throw new InvalidOperationException("All the selected clips are on locked tracks.");

        // 2. The cut frames inside each clip, last first: the original clip stays the left piece, so it still holds all the earlier cuts
        var bounds = new Dictionary<TlClip, List<int>>();
        int newPieces = 0;
        foreach ((TlClip clip, List<SilenceCut> cuts) in famCuts)
        {
            var frames = new SortedSet<int>();
            foreach (SilenceCut c in cuts)
            {
                if (c.StartFrame > clip.Start && c.StartFrame < clip.End)
                    frames.Add(c.StartFrame);
                if (c.EndFrame > clip.Start && c.EndFrame < clip.End)
                    frames.Add(c.EndFrame);
            }
            if (frames.Count > 0)
            {
                bounds[clip] = [.. frames.Reverse()];
                newPieces += frames.Count;
            }
        }

        if (timeline.ClipCount + newPieces > CoreLimits.ClipsCount)
            throw new InvalidOperationException($"The timeline would hold more than {CoreLimits.ClipsCount:N0} clips.");

        var rangesByTrack = new Dictionary<TlTrack, List<SilenceCut>>();
        foreach ((TlClip clip, List<SilenceCut> cuts) in famCuts)
        {
            if (!rangesByTrack.TryGetValue(clip.Track, out List<SilenceCut>? list))
            {
                list = [];
                rangesByTrack[clip.Track] = list;
            }
            list.AddRange(cuts);
        }

        bool rippleBlocked = false;
        using var scope = ChangeTracker.Track(timeline, "Trim Silence");

        // 3. Cut. One pass per cut frame: pass k cuts every clip that still has a k-th frame left
        var famIds = new HashSet<int>(famCuts.Keys.Select(c => c.Id));
        var before = new HashSet<int>(timeline.Clips.Select(c => c.Id));

        // The link / group ids as they are now. Split hands out new ids per pass, and each pass cuts different clips at different
        // frames (the audio's k-th cut is not the caption's k-th cut), so the ids it leaves behind tie pieces to the wrong neighbours.
        // They are rebuilt by position after the cuts (RelinkAfterCut)
        var origins = new List<(TlTrack Track, int Start, int End, int Id)>();
        foreach (TlClip clip in famCuts.Keys)
            origins.Add((clip.Track, clip.Start, clip.End, clip.Id));
        Dictionary<int, (int? Link, int? Group)> idsBefore = SnapshotLinkIds(timeline, famCuts.Keys);
        int passes = bounds.Count == 0 ? 0 : bounds.Values.Max(b => b.Count);
        for (int k = 0; k < passes; k++)
        {
            var splits = new List<SplitClip>();
            foreach ((TlClip clip, List<int> frames) in bounds)
            {
                if (frames.Count > k)
                    splits.Add(new SplitClip(clip, frames[k]));
            }
            if (splits.Count > 0)
                TimelineEditor.Clips.Split(splits);
        }

        foreach (TlClip clip in timeline.Clips)
        {
            if (!before.Contains(clip.Id) && rangesByTrack.ContainsKey(clip.Track))
                famIds.Add(clip.Id); // a piece the cuts made
        }

        RelinkAfterCut(timeline, famIds, origins, idsBefore);

        // 4. Delete the pieces that lie inside a silence
        var toDelete = new List<TlClip>();
        foreach ((TlTrack track, List<SilenceCut> ranges) in rangesByTrack)
        {
            foreach (TlClip clip in track.Clips)
            {
                if (!famIds.Contains(clip.Id))
                    continue;
                foreach (SilenceCut r in ranges)
                {
                    if (clip.Start >= r.StartFrame && clip.End <= r.EndFrame)
                    {
                        toDelete.Add(clip);
                        break;
                    }
                }
            }
        }

        if (toDelete.Count > 0)
        {
            var deleted = new HashSet<int>(toDelete.Select(c => c.Id));
            try
            {
                TimelineEditor.Clips.Delete(toDelete, ripple);
            }
            catch (InvalidOperationException) when (ripple)
            {
                // Closing the holes would make clips overlap (or push one before the start): leave the holes
                rippleBlocked = true;
                TimelineEditor.Clips.Delete(toDelete, false);
            }

            // 5. What is left of the cut clips stays selected, so the sliders can be tried again on the result
            var kept = new List<SelectClip>();
            foreach (TlClip clip in timeline.Clips)
            {
                if (famIds.Contains(clip.Id) && !deleted.Contains(clip.Id))
                    kept.Add(new SelectClip(clip, ClipSelectType.Full));
            }
            TimelineEditor.Clips.Deselect();
            if (kept.Count > 0)
                TimelineEditor.Clips.Select(kept);
        }

        return (totalCuts, removedFrames / fps, rippleBlocked, lockedSkipped);
    }

    /// <summary>
    /// The link / group ids, before any cut, of every clip the cuts can touch: the clips that are cut, everything that shares a link
    /// with one of them, and everything that shares a group with one of those.
    /// </summary>
    private static Dictionary<int, (int? Link, int? Group)> SnapshotLinkIds(TlTimeline timeline, IEnumerable<TlClip> cutClips)
    {
        var links = new HashSet<int>();
        var groups = new HashSet<int>();
        foreach (TlClip clip in cutClips)
        {
            if (clip.LinkId is int l)
                links.Add(l);
            if (clip.GroupId is int g)
                groups.Add(g);
        }

        List<TlClip> all = timeline.Clips.ToList();
        foreach (TlClip clip in all)
        {
            if (clip.LinkId is int l && links.Contains(l) && clip.GroupId is int g)
                groups.Add(g);
        }

        var result = new Dictionary<int, (int? Link, int? Group)>();
        foreach (TlClip clip in all)
        {
            if ((clip.LinkId is int l && links.Contains(l)) || (clip.GroupId is int g && groups.Contains(g)))
                result[clip.Id] = (clip.LinkId, clip.GroupId);
        }
        return result;
    }

    /// <summary>
    /// Rebuilds the link and group ids after the cuts, by position. Before the trim one link tied an audio clip to its captions (and to
    /// the picture of a video); after it, every kept piece of audio (with the picture piece over the same frames) is one link together
    /// with the caption pieces that lie inside it, and the captions of one speaker inside one piece are one group. Pieces never stay
    /// tied to a neighbour piece, and a link or group left with a single clip is dropped.
    /// Only families that have an audio / video piece to anchor to are rebuilt; the rest go back to the ids they had before the trim.
    /// </summary>
    private static void RelinkAfterCut(
        TlTimeline timeline,
        HashSet<int> famIds,
        List<(TlTrack Track, int Start, int End, int Id)> origins,
        Dictionary<int, (int? Link, int? Group)> idsBefore)
    {
        // Ids a clip had before the trim: a piece made by a cut takes them from the clip it was cut from
        (int? Link, int? Group) OriginalIds(TlClip clip)
        {
            if (idsBefore.TryGetValue(clip.Id, out (int? Link, int? Group) known))
                return known;
            if (famIds.Contains(clip.Id))
            {
                foreach ((TlTrack track, int start, int end, int id) in origins)
                {
                    if (ReferenceEquals(track, clip.Track) && clip.Start >= start && clip.Start < end && idsBefore.TryGetValue(id, out (int? Link, int? Group) fromOrigin))
                        return fromOrigin;
                }
            }
            return (null, null);
        }

        // 1. Undo what Split did to the ids
        var all = new List<(TlClip Clip, int? Link, int? Group)>();
        foreach (TlClip clip in timeline.Clips.ToList())
        {
            if (!famIds.Contains(clip.Id) && !idsBefore.ContainsKey(clip.Id))
                continue;
            (int? link, int? group) = OriginalIds(clip);
            clip.LinkId = link;
            clip.GroupId = group;
            all.Add((clip, link, group));
        }

        // 2. One family per original link; clips on locked tracks are not touched
        foreach (IGrouping<int, (TlClip Clip, int? Link, int? Group)> family in all.Where(a => a.Link != null && !a.Clip.Track.IsLocked).GroupBy(a => a.Link!.Value))
        {
            List<(TlClip Clip, int? Link, int? Group)> members = [.. family];

            // The anchors: the audio / video pieces. Those over the same frames (the sound and the picture of one piece) are one segment
            List<IGrouping<(int Start, int End), (TlClip Clip, int? Link, int? Group)>> segs = members
                .Where(m => m.Clip.Type != ClipType.Text)
                .GroupBy(m => (m.Clip.Start, m.Clip.End))
                .OrderBy(g => g.Key.Start)
                .ToList();
            if (segs.Count == 0)
                continue;

            var segIndex = new Dictionary<(int, int), int>();
            for (int s = 0; s < segs.Count; s++)
                segIndex[segs[s].Key] = s;

            int SegmentOf(TlClip clip)
            {
                if (clip.Type != ClipType.Text && segIndex.TryGetValue((clip.Start, clip.End), out int own))
                    return own;

                int best = 0;
                long bestDistance = long.MaxValue;
                for (int s = 0; s < segs.Count; s++)
                {
                    (int start, int end) = segs[s].Key;
                    if (clip.Start >= start && clip.Start < end)
                        return s;
                    long distance = clip.Start < start ? start - clip.Start : clip.Start - end;
                    if (distance < bestDistance)
                    {
                        bestDistance = distance;
                        best = s;
                    }
                }
                return best;
            }

            var memberSet = new HashSet<TlClip>(members.Select(m => m.Clip));
            int linkKey = family.Key;
            bool linkHasOutsiders = all.Any(a => a.Link == linkKey && !memberSet.Contains(a.Clip));

            // 3. Links: one per segment
            var segLink = new int[segs.Count];
            var segCount = new int[segs.Count];
            for (int s = 0; s < segs.Count; s++)
                segLink[s] = s == 0 && !linkHasOutsiders ? linkKey : TlClip.GenerateNextId();
            foreach (var m in members)
                segCount[SegmentOf(m.Clip)]++;
            foreach (var m in members)
            {
                int s = SegmentOf(m.Clip);
                m.Clip.LinkId = segCount[s] >= 2 ? segLink[s] : null;
            }

            // 4. Groups: the members of one group inside one segment
            foreach (IGrouping<int, (TlClip Clip, int? Link, int? Group)> byGroup in members.Where(m => m.Group != null).GroupBy(m => m.Group!.Value))
            {
                int groupKey = byGroup.Key;
                bool groupHasOutsiders = all.Any(a => a.Group == groupKey && !memberSet.Contains(a.Clip));
                bool first = true;
                foreach (IGrouping<int, (TlClip Clip, int? Link, int? Group)> inSegment in byGroup.GroupBy(m => SegmentOf(m.Clip)).OrderBy(g => g.Key))
                {
                    List<(TlClip Clip, int? Link, int? Group)> list = [.. inSegment];
                    int? id = list.Count < 2 ? null : first && !groupHasOutsiders ? groupKey : TlClip.GenerateNextId();
                    first = false;
                    foreach (var m in list)
                        m.Clip.GroupId = id;
                }
            }
        }
    }

    private void SetStatus(string text, bool isError, bool isSuccess = false)
    {
        _status.Foreground = isError ? ThemeColors.Danger[8] : isSuccess ? ThemeColors.Success[8] : ThemeColors.Neutral[10];
        _status.Text = text;
    }
}
