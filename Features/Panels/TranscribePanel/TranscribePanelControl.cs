namespace SparkyEdit.TranscribePanel;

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
using SparkyEdit.EffectControlsPanel;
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
using CaptionSegment = SparkyEdit.TranscribePanel.TranscriptCue;
using CoreLimits = SparkyEdit.TimelinePanel.Core.Limits;
using TlClip = SparkyEdit.TimelinePanel.Core.Clip;
using TlTimeline = SparkyEdit.TimelinePanel.Core.Timeline;

/// <summary>
/// The Audio Transcription panel (a tab of <c>LeftPanelHost</c>): transcribes timeline audio (including
/// simultaneous 2-speaker overlaps via MossFormer2 + Qwen3-ASR + ForcedAligner) into standard <c>TextAsset</c> clips.
/// </summary>
public sealed class TranscribePanelControl : Grid
{
    private static readonly (string Label, string Code)[] Languages =
    [
        ("Auto-detect", "auto"),
        ("English", "English"),
        ("Chinese", "Chinese"),
        ("Japanese", "Japanese"),
        ("Spanish", "Spanish"),
        ("French", "French"),
        ("German", "German"),
        ("Korean", "Korean"),
        ("Russian", "Russian"),
    ];

    private readonly EffectCommands _commands = EffectCommands.Instance;

    private readonly AiModelBar _modelBar = new(SpeechTranscribeClient.Model, "Qwen3-ASR + ForcedAligner");

    private readonly ComboBox _sourceModeBox = RecordStyle.Combo(new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch });
    private readonly TextBlock _sourceSummary = new() { FontSize = 12, Foreground = ThemeColors.Neutral[14], TextWrapping = TextWrapping.Wrap };
    private readonly ComboBox _langBox = RecordStyle.Combo(new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch });
    private readonly SparkyToggle _separateToggle = new(ToggleState.Off);
    private readonly SparkyToggle _wholeSourceToggle = new(ToggleState.Off);
    private readonly Grid _wholeSourceRow = new() { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8, Margin = new Thickness(0, 2, 0, 2) };
    private readonly StackPanel _rangeRow = new() { Spacing = 2 };
    private BoundSlider? _mergeSlider;
    private BoundSlider? _padSlider;

    private readonly ActionButton _transcribeBtn = new(RecordIcons.Levels, "Transcribe Audio", ButtonKind.Accent, "Extract timeline audio and transcribe with Qwen3-ASR + ForcedAligner");
    private readonly ProgressBar _busyBar = new() { IsIndeterminate = true, Height = 4, IsVisible = false };
    private readonly TextBlock _busyClock = new() { FontSize = 11, Foreground = ThemeColors.Neutral[9], IsVisible = false };
    private readonly TextBlock _status = new() { FontSize = 11, Foreground = ThemeColors.Neutral[10], TextWrapping = TextWrapping.Wrap };

    /// <summary>Look of the Text clips the "Add to timeline" card places (the Text clips of the Transcription tab were removed).</summary>
    private const double CaptionFontSize = 56.0;
    private const double CaptionPosY = 35.0;

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private Stopwatch? _runWatch;
    private bool _running;
    private bool _refreshQueued;

    /// <summary>One transcribed audio clip (or timeline range): fresh from the model, or loaded from its saved transcript.</summary>
    private sealed class ClipTranscript
    {
        public required string Name { get; init; }

        /// <summary>The timeline clip it belongs to (null for an In / Out or full-timeline range).</summary>
        public int? ClipId { get; init; }

        public required TranscribeResponse Result { get; init; }
        public required int BaseStartFrame { get; init; }
        public required int BaseEndFrame { get; init; }
        public string? SrtPath { get; set; }
        public bool FromDisk { get; init; }

        /// <summary>The saved transcript behind it (null when it could not be saved): what the caption editor opens.</summary>
        public StoredTranscript? Stored { get; init; }

        /// <summary>Captions the user edited by hand (used by the "Sentences / lines" grouping; the other groupings use the edited words); null = plain model result.</summary>
        public List<TranscriptCue>? EditedCues { get; init; }
    }

    private readonly List<ClipTranscript> _transcripts = [];

    /// <summary>Saved transcript (or "none" / "out of date") per selected clip id, filled by <see cref="SyncSavedTranscripts"/>.</summary>
    private readonly Dictionary<int, TranscriptLookup> _lookups = [];

    /// <summary>What the last <see cref="SyncSavedTranscripts"/> looked at (selected clips, trims, project): the lookup only runs again when it changes.</summary>
    private string? _selectionKey;

    private readonly TextBlock _savedInfo = new() { FontSize = 11, Foreground = ThemeColors.Success[8], TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly CaptionEditorControl _editor = new();

    private enum Page
    {
        Transcription,
        Captions,
    }

    // Two pages in the panel: Transcription (the model, the audio source, the Text clip settings, the preview) and Captions (pick a saved transcript, audit and edit it)
    private readonly ModeButton _transcriptionBtn = new("\u266A", "Transcription", "Transcribe audio and create Text clips");
    private readonly ModeButton _captionsBtn = new("T", "Captions", "Audit and edit the saved captions");
    private readonly StackPanel _transcriptionPage = new() { Spacing = 12, Margin = new Thickness(14) };
    private readonly StackPanel _captionsPage = new() { Spacing = 12, Margin = new Thickness(14), IsVisible = false };
    private readonly ComboBox _captionPicker = RecordStyle.Combo(new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch });
    private readonly TextBlock _captionsHint = new() { FontSize = 11, Foreground = ThemeColors.Neutral[9], TextWrapping = TextWrapping.Wrap };
    private List<StoredTranscript> _storedList = [];
    private bool _suppressPicker;

    private const string AutoLabel = "Selected audio clip";

    // The "Add to timeline" card: places the captions of every selected audio clip (or of the open transcript) as Text clips
    private readonly SparkyToggle _oneWordToggle = new(ToggleState.Off);
    private readonly StackPanel _lettersRow = new() { Spacing = 2 };
    private BoundSlider? _lettersSlider;
    private BoundSlider? _gapSlider;
    private BoundSlider? _offsetSlider;
    private readonly TextBlock _addInfo = new() { FontSize = 11, Foreground = ThemeColors.Neutral[9], TextWrapping = TextWrapping.Wrap };
    private readonly ActionButton _addBtn = new(RecordIcons.Plus, "Add captions to timeline", ButtonKind.Accent, "Place the captions on the timeline as Text clips") { Height = 38, HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = false };
    private Border? _addCard;
    private string? _addKey;

    /// <summary>True: the Captions page follows the one selected audio clip and opens its saved captions by itself. False: a transcript was picked by hand from the list.</summary>
    private bool _autoMode = true;

    private string? _autoKey;
    private int _storeVersion;
    private bool _closingQuietly;
    private readonly ActionButton _captionsTranscribeBtn = new(RecordIcons.Levels, "Transcribe this audio clip", ButtonKind.Accent, "Go to the Transcription tab to transcribe the selected audio clip")
    {
        Height = 46,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        IsVisible = false,
    };
    private readonly ActionButton _showSrtBtn = new(RecordIcons.Load, "Show SRT in folder", ButtonKind.Normal, "Open the folder that holds the saved .srt file(s)") { IsVisible = false };

    public TranscribePanelControl()
    {
        Background = ThemeColors.Neutral[1];
        Focusable = true;

        AddHandler(PointerPressedEvent, (_, _) => SparkyContext.FocusedPanel = AppPanel.Transcribe, RoutingStrategies.Tunnel, handledEventsToo: true);

        StackPanel content = _transcriptionPage;

        // ---- Card 0: Load / Eject the AI model ----
        content.Children.Add(_modelBar);

        // ---- Card 1: Audio Source & AI Settings ----
        var srcCard = new StackPanel { Spacing = 8 };
        srcCard.Children.Add(AiPanelUi.Heading("Audio Source & AI", RecordIcons.Levels));
        srcCard.Children.Add(AiPanelUi.SubLabel("Source"));
        _sourceModeBox.ItemsSource = new[] { "Selected clip(s)", "Timeline In / Out range", "Full timeline" };
        _sourceModeBox.SelectedIndex = 0;
        srcCard.Children.Add(_sourceModeBox);
        srcCard.Children.Add(_sourceSummary);

        srcCard.Children.Add(AiPanelUi.SubLabel("Language"));
        _langBox.ItemsSource = Languages.Select(l => l.Label).ToArray();
        _langBox.SelectedIndex = 0;
        srcCard.Children.Add(_langBox);

        var sepRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8, Margin = new Thickness(0, 2, 0, 2) };
        var sepText = new StackPanel { Spacing = 2 };
        sepText.Children.Add(new TextBlock { Text = "Separate overlapping speakers", FontSize = 12, Foreground = ThemeColors.Neutral[13] });
        sepText.Children.Add(new TextBlock { Text = "Uses MossFormer2 (2-speaker separation) before Qwen3-ASR", FontSize = 10, Foreground = ThemeColors.Neutral[9], TextWrapping = TextWrapping.Wrap });
        Grid.SetColumn(_separateToggle, 1);
        sepRow.Children.Add(sepText);
        sepRow.Children.Add(_separateToggle);
        srcCard.Children.Add(sepRow);

        // Several clips of one audio file (silence-cut pieces): the file is read once per range, the words of each clip are cut out of it
        var wholeText = new StackPanel { Spacing = 2 };
        wholeText.Children.Add(new TextBlock { Text = "Transcribe the whole source file", FontSize = 12, Foreground = ThemeColors.Neutral[13] });
        wholeText.Children.Add(new TextBlock { Text = "Reads each original audio file from start to end (silences included) once, then cuts the words of the selected clips out of it. Later trims and splits cost nothing.", FontSize = 10, Foreground = ThemeColors.Neutral[9], TextWrapping = TextWrapping.Wrap });
        Grid.SetColumn(_wholeSourceToggle, 1);
        _wholeSourceRow.Children.Add(wholeText);
        _wholeSourceRow.Children.Add(_wholeSourceToggle);
        srcCard.Children.Add(_wholeSourceRow);

        _mergeSlider = AiPanelUi.AddSliderRow(_rangeRow, "Merge cuts closer than", 0, 30, 1, 10, v => v < 0.5 ? "Off" : ((int)Math.Round(v)).ToString(CultureInfo.InvariantCulture) + " s");
        _padSlider = AiPanelUi.AddSliderRow(_rangeRow, "Context padding", 0, 5, 0.5, 1.5, v => v < 0.05 ? "Off" : v.ToString("0.0", CultureInfo.InvariantCulture) + " s");
        _rangeRow.Children.Add(new TextBlock { Text = "Clips of the same file that were cut apart by less than this are transcribed together as one stretch of the original audio, so the model hears the pauses and the sentences. The padding adds real audio around a lone clip. Off / Off = every clip on its own.", FontSize = 10, Foreground = ThemeColors.Neutral[9], TextWrapping = TextWrapping.Wrap });
        srcCard.Children.Add(_rangeRow);
        _wholeSourceToggle.StateChanged += _ => UpdateRangeUi();
        UpdateRangeUi();

        _transcribeBtn.Height = 34;
        _transcribeBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        srcCard.Children.Add(_transcribeBtn);
        srcCard.Children.Add(_busyBar);
        srcCard.Children.Add(_busyClock);
        srcCard.Children.Add(_status);
        srcCard.Children.Add(_savedInfo);
        _showSrtBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        srcCard.Children.Add(_showSrtBtn);
        content.Children.Add(AiPanelUi.Card(srcCard));

        // ---- Captions page: pick a saved transcript, then audit and edit its captions (also opened by "Edit captions" and by a double click on an SRT in the Assets panel) ----
        var pickCard = new StackPanel { Spacing = 8 };
        pickCard.Children.Add(AiPanelUi.Heading("Captions"));
        pickCard.Children.Add(AiPanelUi.SubLabel("Saved captions"));
        pickCard.Children.Add(_captionPicker);
        pickCard.Children.Add(_captionsHint);
        _captionsPage.Children.Add(AiPanelUi.Card(pickCard));
        _captionsPage.Children.Add(_captionsTranscribeBtn);
        _captionsPage.Children.Add(_editor);

        // ---- Add to timeline: works for one audio clip or several at once (the editor itself is for one clip) ----
        var addPanel = new StackPanel { Spacing = 8 };
        addPanel.Children.Add(AiPanelUi.Heading("Add to timeline"));
        addPanel.Children.Add(_addInfo);

        var oneWordRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8, Margin = new Thickness(0, 2, 0, 0) };
        var oneWordText = new TextBlock { Text = "One word per text clip", FontSize = 12, Foreground = ThemeColors.Neutral[13], VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(_oneWordToggle, 1);
        oneWordRow.Children.Add(oneWordText);
        oneWordRow.Children.Add(_oneWordToggle);
        addPanel.Children.Add(oneWordRow);

        _lettersSlider = AiPanelUi.AddSliderRow(_lettersRow, "Letters per text clip", 3, 60, 1, 20, v => ((int)Math.Round(v)).ToString(CultureInfo.InvariantCulture));
        _lettersRow.Children.Add(new TextBlock { Text = "Words are never cut: a clip always shows at least one whole word.", FontSize = 10, Foreground = ThemeColors.Neutral[9], TextWrapping = TextWrapping.Wrap });

        _gapSlider = AiPanelUi.AddSliderRow(_lettersRow, "Max gap between words", 0, 2000, 50, 500, v => v < 25 ? "Off" : ((int)Math.Round(v)).ToString(CultureInfo.InvariantCulture) + " ms");
        _lettersRow.Children.Add(new TextBlock { Text = "Words further apart than this never share a text clip, even if the letters would fit. Off = ignore the gaps.", FontSize = 10, Foreground = ThemeColors.Neutral[9], TextWrapping = TextWrapping.Wrap });
        _oneWordToggle.StateChanged += st => _lettersRow.IsVisible = st != ToggleState.On;
        addPanel.Children.Add(_lettersRow);

        // Applies to every mode (also one word per text clip), so it is outside the letters row
        var offsetRow = new StackPanel { Spacing = 2 };
        _offsetSlider = AiPanelUi.AddSliderRow(offsetRow, "Caption offset", -500, 500, 10, 0, v => (v > 0 ? "+" : string.Empty) + ((int)Math.Round(v)).ToString(CultureInfo.InvariantCulture) + " ms");
        offsetRow.Children.Add(new TextBlock { Text = "Moves every caption earlier (-) or later (+) than the speech.", FontSize = 10, Foreground = ThemeColors.Neutral[9], TextWrapping = TextWrapping.Wrap });
        addPanel.Children.Add(offsetRow);
        addPanel.Children.Add(_addBtn);

        _addCard = AiPanelUi.Card(addPanel);
        _addCard.IsVisible = false;
        _captionsPage.Children.Insert(0, _addCard); // above the Captions card

        var pages = new Grid();
        pages.Children.Add(_transcriptionPage);
        pages.Children.Add(_captionsPage);

        // The same pill switch as the Visual / Text / Audio row of the Effects panel
        _transcriptionBtn.Click += () => ShowPage(Page.Transcription);
        _captionsBtn.Click += () => ShowPage(Page.Captions);
        var modeStrip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        modeStrip.Children.Add(_transcriptionBtn);
        modeStrip.Children.Add(_captionsBtn);
        var modeBar = new Border
        {
            Background = ThemeColors.Neutral[2],
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(6, 3),
            Child = modeStrip,
        };

        RowDefinitions = new RowDefinitions("Auto,*");
        var scroll = new ScrollViewer
        {
            Content = pages,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        Grid.SetRow(modeBar, 0);
        Grid.SetRow(scroll, 1);
        Children.Add(modeBar);
        Children.Add(scroll);

        SetAutoMode(true);
        WireEvents();
        ShowPage(Page.Transcription);
    }

    private void WireEvents()
    {
        _sourceModeBox.SelectionChanged += (_, _) => { UpdateRangeUi(); RefreshSourceSummary(); };
        _transcribeBtn.Click += () => _ = TranscribeAsync();
        _showSrtBtn.Click += ShowSrtInFolder;
        _addBtn.Click += AddCaptionsToTimeline;
        _captionPicker.SelectionChanged += (_, _) => _ = OnCaptionPickedAsync();
        _captionsTranscribeBtn.Click += GoToTranscription;
        _editor.Closed += () =>
        {
            if (_closingQuietly)
                return;
            // The user closed a transcript they had picked by hand: back to following the selected audio clip
            SetAutoMode(true);
            RefreshCaptionPicker();
            RefreshAutoCaptions(reload: true);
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
        TranscriptStore.Changed += OnStoreChanged;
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
        TranscriptStore.Changed -= OnStoreChanged;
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

    private void OnSessionChanged(ISession session)
    {
        if (session is EffectScrubSession)
            return; // a value drag changes no selection (Updated fires on every mouse move)
        // A marquee drag is still running (Updated fires on every mouse move; for Ended / Cancelled the session is already cleared).
        // The saved-transcript lookups only matter for the final selection, so the release (Ended) or Esc (Cancelled) refreshes once.
        if (SessionManager.Instance.Current is MarqueeDragSession)
            return;
        QueueRefresh();
    }

    /// <summary>A transcript was saved / edited / deleted: the selected clips look their saved transcripts up again (not while this panel is transcribing, it keeps what it has).</summary>
    private void OnStoreChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            _storeVersion++;
            _autoKey = null; // the selected clip may have its captions now (or not any more)
            if (_captionsPage.IsVisible)
                RefreshCaptionPicker();
            if (_running)
                return;
            _selectionKey = null;
            QueueRefresh();
        });
    }

    /// <summary>The captions of one timeline clip (its view on the transcript of the audio file): they follow the clip where it is now.</summary>
    private static ClipTranscript ClipTranscriptFor(TlClip clip, StoredTranscript t) => new()
    {
        Name = NameOf(clip),
        ClipId = clip.Id,
        Result = TranscriptStore.ToResponse(t),
        BaseStartFrame = clip.Start,
        BaseEndFrame = clip.End,
        SrtPath = t.SrtPath,
        FromDisk = true,
        Stored = t,
        EditedCues = TranscriptStore.EffectiveCues(t),
    };

    private static ClipTranscript ClipTranscriptFor(StoredTranscript t) => new()
    {
        Name = t.ClipName,
        ClipId = t.ClipId > 0 ? t.ClipId : null,
        Result = TranscriptStore.ToResponse(t),
        BaseStartFrame = t.TimelineStartFrame,
        BaseEndFrame = t.TimelineStartFrame + t.DurationFrames,
        SrtPath = t.SrtPath,
        FromDisk = true,
        Stored = t,
        EditedCues = TranscriptStore.EffectiveCues(t),
    };

    /// <summary>Opens the caption editor for a saved transcript (called from the Assets panel when an SRT card is opened).</summary>
    public void OpenEditor(string jsonPath)
    {
        StoredTranscript? t = TranscriptStore.ReadPath(jsonPath);
        if (t == null)
        {
            SetStatus("That transcript could not be read any more.", isError: true);
            return;
        }
        OpenEditorFor(t);
    }

    /// <summary>The timeline frame where time 0 of a transcript sits (the editor's "go to" and "add at playhead" count from it).</summary>
    private static int EditorBaseStart(StoredTranscript t)
    {
        TlTimeline tl = TimelineEditor.Timeline.GetActive();
        if (t.ClipId > 0 && tl.Clips.FirstOrDefault(c => c.Id == t.ClipId) is { } clip)
            return clip.Start; // the clip may have been moved since it was transcribed

        if (t.IsSource)
        {
            // Times count from the start of the audio file: the first clip that plays the file tells where that start would be on the timeline
            TlClip? first = tl.Clips
                .Where(c => c.Type == ClipType.Audio && string.Equals(TranscriptStore.AssetPathOf(c), t.AssetPath, StringComparison.OrdinalIgnoreCase))
                .OrderBy(c => c.Start).ThenBy(c => c.TrackIndex).FirstOrDefault();
            if (first != null)
                return first.Start - first.SourceIn;
        }
        return t.TimelineStartFrame;
    }

    /// <summary>Opens the caption editor. A transcript picked by hand (<paramref name="explicitPick"/>) switches to the Captions page and stops following the selection; the auto mode opens it quietly.</summary>
    private void OpenEditorFor(StoredTranscript t, bool explicitPick = true)
    {
        if (explicitPick)
        {
            SetAutoMode(false);
            _captionsHint.IsVisible = false;
            _captionsTranscribeBtn.IsVisible = false;
        }

        _editor.Open(t, EditorBaseStart(t), CurrentFps());
        if (explicitPick)
        {
            ShowPage(Page.Captions);
            Dispatcher.UIThread.Post(() => _editor.BringIntoView(), DispatcherPriority.Background);
        }
        UpdateAddCard();
    }

    private void SetAutoMode(bool auto)
    {
        _autoMode = auto;
        _autoKey = null;
        _editor.CanClose = !auto; // following the selection: nothing to close, the editor goes away when the selection changes
    }

    private void ShowPage(Page page)
    {
        _transcriptionPage.IsVisible = page == Page.Transcription;
        _captionsPage.IsVisible = page == Page.Captions;
        _transcriptionBtn.IsActive = page == Page.Transcription;
        _captionsBtn.IsActive = page == Page.Captions;
        if (page == Page.Captions)
        {
            RefreshCaptionPicker();
            RefreshAutoCaptions(reload: true);
        }
    }

    /// <summary>The big Transcribe button of the Captions page: moves to the Transcription page, with the selected clip as its source.</summary>
    private void GoToTranscription()
    {
        _sourceModeBox.SelectedIndex = 0; // Selected clip(s)
        ShowPage(Page.Transcription);
    }

    /// <summary>Fills the list: "Selected audio clip" first, then every saved transcript of the project. Keeps the right entry selected.</summary>
    private void RefreshCaptionPicker()
    {
        string? open = !_autoMode && _editor.IsVisible ? _editor.Transcript?.JsonPath : null;
        _storedList = TranscriptStore.List();

        var labels = new List<string> { AutoLabel };
        labels.AddRange(_storedList.Select(t => t.ClipName + (TranscriptStore.IsEdited(t) ? "  (edited)" : string.Empty)));

        _suppressPicker = true;
        _captionPicker.ItemsSource = labels;
        int at = open == null ? -1 : _storedList.FindIndex(t => string.Equals(t.JsonPath, open, StringComparison.OrdinalIgnoreCase));
        _captionPicker.SelectedIndex = at + 1; // 0 = the selected audio clip
        _suppressPicker = false;
    }

    /// <summary>Every selected audio clip (non-audio clips do not count), in timeline order.</summary>
    private List<TlClip> SelectedAudioClips() =>
        [.. _commands.GetTargets().Where(c => c.Type == ClipType.Audio).DistinctBy(c => c.Id).OrderBy(c => c.Start).ThenBy(c => c.TrackIndex)];

    /// <summary>The one selected audio clip. Clips that are not audio do not count; with none or several selected there is no answer and <paramref name="why"/> says what to do.</summary>
    private TlClip? SingleSelectedAudioClip(out string why)
    {
        List<TlClip> audio = SelectedAudioClips();
        if (audio.Count == 1)
        {
            why = string.Empty;
            return audio[0];
        }
        why = audio.Count == 0
            ? "Select an audio clip on the timeline to see its captions."
            : $"{audio.Count} audio clips are selected. Select a single audio clip to edit its captions.";
        return null;
    }

    /// <summary>
    /// Auto mode: finds the saved captions of the selected audio clip and opens them in the editor. Without captions (or with captions that no longer line up with a trimmed clip)
    /// the page shows a big Transcribe button instead. <paramref name="reload"/> opens the captions again even when they are showing (not over unsaved edits).
    /// </summary>
    private void RefreshAutoCaptions(bool reload = false)
    {
        if (_autoMode)
            RefreshAutoCaptionsCore(reload);
        UpdateAddCard();
    }

    private void RefreshAutoCaptionsCore(bool reload)
    {
        TlClip? clip = SingleSelectedAudioClip(out string why);
        string key = clip == null ? why + string.Join(",", SelectedAudioClips().Select(c => c.Id)) : $"{clip.Id}:{clip.SourceIn}:{clip.Duration}:{clip.Speed:R}:{_storeVersion}";
        if (!reload && key == _autoKey)
            return;
        _autoKey = key;

        TranscriptLookup lookup = clip == null ? new TranscriptLookup(TranscriptMatch.None, null) : TranscriptStore.Find(clip);
        StoredTranscript? usable = lookup.Match == TranscriptMatch.Current ? lookup.Transcript : null;

        bool editing = _editor.IsVisible;
        bool dirty = editing && _editor.IsDirty;
        _captionsTranscribeBtn.IsVisible = false;

        // Already showing these captions: leave them alone (a reload would drop what is being typed)
        bool showingIt = usable != null && editing && string.Equals(TranscriptStore.KeyOf(_editor.Transcript), TranscriptStore.KeyOf(usable), StringComparison.OrdinalIgnoreCase);
        if (showingIt && !(reload && !dirty))
        {
            _captionsHint.IsVisible = false;
            return;
        }

        if (dirty)
        {
            _captionsHint.Text = $"Unsaved changes in {_editor.Transcript?.ClipName}. Save them to follow the selected audio clip.";
            _captionsHint.IsVisible = true;
            _autoKey = null; // look again once they are saved
            return;
        }

        if (usable != null)
        {
            _captionsHint.IsVisible = false;
            OpenEditorFor(usable, explicitPick: false);
            return;
        }

        CloseEditorQuietly();
        if (clip == null)
        {
            _captionsHint.Text = why;
        }
        else
        {
            string name = NameOf(clip);
            _captionsHint.Text = lookup.Match == TranscriptMatch.Stale
                ? $"{name} was trimmed or changed since it was transcribed, so its saved captions no longer line up. Transcribe it again."
                : $"{name} has no transcription yet.";
            _captionsTranscribeBtn.IsVisible = true;
        }
        _captionsHint.IsVisible = true;
    }

    private void CloseEditorQuietly()
    {
        if (!_editor.IsVisible)
            return;
        _closingQuietly = true;
        try
        {
            _editor.Close();
        }
        finally
        {
            _closingQuietly = false;
        }
    }

    /// <summary>What the "Add to timeline" card places: the open transcript when one was picked by hand, else the saved captions of every selected audio clip.</summary>
    private List<ClipTranscript> CaptionsToAdd(out int withoutCaptions)
    {
        withoutCaptions = 0;
        var list = new List<ClipTranscript>();
        if (!_autoMode)
        {
            if (_editor.IsVisible && _editor.Transcript is { } open)
            {
                if (open.IsSource)
                {
                    // The transcript of a whole audio file: the captions of every clip on the timeline that plays it
                    foreach (TlClip c in TimelineEditor.Timeline.GetActive().Clips.Where(x => x.Type == ClipType.Audio).OrderBy(x => x.Start).ThenBy(x => x.TrackIndex))
                    {
                        TranscriptLookup l = TranscriptStore.Find(c);
                        if (l.Match == TranscriptMatch.Current && l.Transcript is { } w && string.Equals(w.JsonPath, open.JsonPath, StringComparison.OrdinalIgnoreCase))
                            list.Add(ClipTranscriptFor(c, w));
                    }
                }
                else
                {
                    list.Add(ClipTranscriptFor(open));
                }
            }
            return list;
        }

        foreach (TlClip clip in SelectedAudioClips())
        {
            TranscriptLookup lookup = TranscriptStore.Find(clip);
            if (lookup.Match == TranscriptMatch.Current && lookup.Transcript is { } t)
            {
                list.Add(ClipTranscriptFor(clip, t));
            }
            else
            {
                withoutCaptions++;
            }
        }
        return list;
    }

    private void UpdateAddCard()
    {
        if (_addCard == null || !_captionsPage.IsVisible)
            return;

        string key = string.Join("|", _autoMode, _storeVersion, _editor.IsVisible ? TranscriptStore.KeyOf(_editor.Transcript) : null,
            string.Join(",", SelectedAudioClips().Select(c => $"{c.Id}:{c.SourceIn}:{c.Duration}:{c.Speed:R}")));
        if (key == _addKey)
            return;
        _addKey = key;

        List<ClipTranscript> items = CaptionsToAdd(out int missing);
        _addCard.IsVisible = items.Count > 0;
        _addBtn.IsEnabled = items.Count > 0;
        _addBtn.Text = items.Count > 1 ? $"Add captions of {items.Count} clips to timeline" : "Add captions to timeline";
        if (items.Count == 0)
            return;

        _addInfo.Text = !_autoMode
            ? (items.Count == 1
                ? $"Adds the captions of {items[0].Name} as Text clips above its audio clip."
                : $"Adds the captions as Text clips above each of the {items.Count} audio clips that play this file.")
            : $"{items.Count} selected audio clip{(items.Count == 1 ? " has" : "s have")} captions."
                + (missing > 0 ? $" {missing} without a transcription {(missing == 1 ? "is" : "are")} skipped." : string.Empty);
    }

    private bool _addingCaptions;

    private void AddCaptionsToTimeline() => _ = AddCaptionsToTimelineAsync();

    private async Task AddCaptionsToTimelineAsync()
    {
        if (_addingCaptions)
            return;
        if (_editor.IsVisible && !_editor.SaveIfDirty())
            return; // could not save: do not place captions that differ from what is on screen

        _addingCaptions = true;
        try
        {
            List<ClipTranscript> items = CaptionsToAdd(out int skipped);
            if (items.Count == 0)
            {
                _addInfo.Text = "None of the selected clips has a saved transcription to take captions from.";
                return;
            }

            PlaceCaptions(items, new LetterSplit(_oneWordToggle.State == ToggleState.On, (int)Math.Round(_lettersSlider?.Value ?? 20), (int)Math.Round(_gapSlider?.Value ?? 0), (int)Math.Round(_offsetSlider?.Value ?? 0)));
            _addInfo.Text = $"Added the captions of {items.Count} clip{(items.Count == 1 ? string.Empty : "s")} to the timeline."
                + (skipped > 0 ? $" {skipped} without a transcription {(skipped == 1 ? "was" : "were")} skipped." : string.Empty);
        }
        finally
        {
            _addingCaptions = false;
            _addKey = null; // the button and its text are worked out again
            UpdateAddCard();
        }
    }

    private async Task OnCaptionPickedAsync()
    {
        if (_suppressPicker)
            return;
        int index = _captionPicker.SelectedIndex;
        if (index < 0 || index > _storedList.Count)
            return;

        if (index == 0)
        {
            if (_autoMode)
                return;
            if (_editor.IsVisible && _editor.IsDirty && !await ConfirmDiscardAsync())
            {
                RefreshCaptionPicker(); // back to the one that is open
                return;
            }
            CloseEditorQuietly();
            SetAutoMode(true);
            RefreshCaptionPicker();
            RefreshAutoCaptions(reload: true);
            return;
        }

        StoredTranscript picked = _storedList[index - 1];
        bool other = !string.Equals(TranscriptStore.KeyOf(_editor.Transcript), TranscriptStore.KeyOf(picked), StringComparison.OrdinalIgnoreCase);
        if (_editor.IsVisible && _editor.IsDirty && other && !await ConfirmDiscardAsync())
        {
            RefreshCaptionPicker();
            return;
        }
        OpenEditorFor(picked);
    }

    private static Task<bool> ConfirmDiscardAsync() =>
        SparkyDialogs.ConfirmAsync("Discard changes?", "The captions have changes that were not saved.", "Discard", danger: true);

    private void QueueRefresh()
    {
        // Hidden tab: nobody sees the button label / saved-transcript info. OnPropertyChanged refreshes once when the panel is shown again.
        if (_refreshQueued || !IsVisible)
            return;
        _refreshQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _refreshQueued = false;
            // Hidden meanwhile, or a marquee drag started: skip (shown again -> OnPropertyChanged, drag ended -> OnSessionChanged)
            if (!IsVisible || SessionManager.Instance.Current is MarqueeDragSession)
                return;
            using var selectLogRefresh = SelectLog.Begin("Transcribe.Refresh (posted)");
            using (SelectLog.Begin("Transcribe.RefreshSourceSummary"))
                RefreshSourceSummary();
            using (SelectLog.Begin("Transcribe.RefreshAutoCaptions"))
                RefreshAutoCaptions();
        }, DispatcherPriority.Background);
    }

    private sealed record AudioTarget(TlClip? Clip, string Name, int StartFrame, int EndFrame);

    private sealed record AudioTargets(bool Valid, string Summary, string? Error, List<AudioTarget> Items, double Fps);

    private AudioTargets ResolveAudioTargets()
    {
        TlTimeline tl = TimelineEditor.Timeline.GetActive();
        double fps = tl.FrameRate.ToFps();
        if (fps <= 0)
            fps = 30.0;

        int mode = _sourceModeBox.SelectedIndex;
        if (mode == 0)
        {
            List<TlClip> clips = FindSelectedAudioClips(tl);
            if (clips.Count == 0)
                return new AudioTargets(false, "Select one or more audio clips (or video clips with audio).", "No audio clip selected.", [], fps);

            var items = clips.Select(c => new AudioTarget(c, NameOf(c), c.Start, c.End)).ToList();
            string summary;
            if (items.Count == 1)
            {
                TlClip c = clips[0];
                summary = $"{items[0].Name} ({c.Start / fps:0.00}s - {c.End / fps:0.00}s)";
            }
            else
            {
                string names = string.Join(", ", items.Take(3).Select(i => i.Name));
                summary = $"{items.Count} audio clips: {names}{(items.Count > 3 ? ", ..." : string.Empty)}";
            }
            return new AudioTargets(true, summary, null, items, fps);
        }

        if (mode == 1)
        {
            if (tl.WorkAreaIn is not int wIn || tl.WorkAreaOut is not int wOut || wOut <= wIn)
                return new AudioTargets(false, "Timeline In / Out points are not set.", "Set In and Out points on the timeline first.", [], fps);

            return new AudioTargets(true, $"In / Out ({wIn / fps:0.00}s - {wOut / fps:0.00}s)", null, [new AudioTarget(null, "In-Out", wIn, wOut)], fps);
        }

        int lastEnd = 0;
        foreach (TlClip c in tl.Clips)
            lastEnd = Math.Max(lastEnd, c.End);
        if (lastEnd <= 0)
            return new AudioTargets(false, "Timeline is empty.", "Timeline has no clips to transcribe.", [], fps);

        return new AudioTargets(true, $"Full timeline (0.00s - {lastEnd / fps:0.00}s)", null, [new AudioTarget(null, "Full-timeline", 0, lastEnd)], fps);
    }

    private static string NameOf(TlClip clip) => clip.Asset?.Name ?? clip.Type.ToString();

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

    private void RefreshSourceSummary()
    {
        AudioTargets targets = ResolveAudioTargets();
        _sourceSummary.Text = targets.Summary;
        _sourceSummary.Foreground = targets.Valid ? ThemeColors.Neutral[14] : ThemeColors.Neutral[9];
        SyncSavedTranscripts(targets);
        UpdateTranscribeButton(targets);
    }

    private bool IsCurrent(AudioTarget item) =>
        item.Clip != null && _lookups.TryGetValue(item.Clip.Id, out TranscriptLookup l) && l.Match == TranscriptMatch.Current;

    private void UpdateTranscribeButton(AudioTargets targets)
    {
        _transcribeBtn.IsEnabled = !_running && targets.Valid;

        if (_sourceModeBox.SelectedIndex != 0 || !targets.Valid)
        {
            _transcribeBtn.Text = "Transcribe Audio";
            return;
        }

        int pending = targets.Items.Count(i => !IsCurrent(i));
        if (pending == 0)
            _transcribeBtn.Text = targets.Items.Count == 1 ? "Re-transcribe Audio" : $"Re-transcribe {targets.Items.Count} Clips";
        else if (targets.Items.Count == 1)
            _transcribeBtn.Text = "Transcribe Audio";
        else
            _transcribeBtn.Text = $"Transcribe {pending} Clip{(pending == 1 ? string.Empty : "s")}";
    }

    private string KeyFor(AudioTargets targets) =>
        _sourceModeBox.SelectedIndex + ":" + string.Join("|", targets.Items.Select(i => i.Clip is { } c ? $"{c.Id}:{c.SourceIn}:{c.Duration}:{c.Speed:R}" : i.Name))
        + "@" + (SaveService.Instance.CurrentPath ?? string.Empty);

    /// <summary>
    /// "Selected clip(s)" mode: looks the selected clips up in the saved transcripts (no AI model involved) and shows what it finds,
    /// so a clip that was transcribed once (in this session or an earlier one) is recognised the moment it is selected.
    /// </summary>
    private void SyncSavedTranscripts(AudioTargets targets)
    {
        if (_running || _sourceModeBox.SelectedIndex != 0 || !targets.Valid)
            return; // keeps the last result on screen while nothing is selected

        string key = KeyFor(targets);
        if (key == _selectionKey)
            return;
        _selectionKey = key;

        _lookups.Clear();
        _transcripts.Clear();
        var staleNames = new List<string>();

        foreach (AudioTarget item in targets.Items)
        {
            if (item.Clip == null)
                continue;

            TranscriptLookup lookup = TranscriptStore.Find(item.Clip);
            _lookups[item.Clip.Id] = lookup;

            if (lookup.Match == TranscriptMatch.Current && lookup.Transcript is { } t)
            {
                _transcripts.Add(new ClipTranscript
                {
                    Name = item.Name,
                    ClipId = item.Clip.Id,
                    Result = TranscriptStore.ToResponse(t),
                    BaseStartFrame = item.Clip.Start,
                    BaseEndFrame = item.Clip.End,
                    SrtPath = t.SrtPath,
                    FromDisk = true,
                    Stored = t,
                    EditedCues = TranscriptStore.EffectiveCues(t),
                });
            }
            else if (lookup.Match == TranscriptMatch.Stale)
            {
                staleNames.Add(item.Name);
            }
        }

        int loaded = _transcripts.Count;
        if (loaded > 0)
        {
            _savedInfo.Foreground = ThemeColors.Success[8];
            _savedInfo.Text = (loaded == 1 ? "Saved transcript found" : $"Saved transcripts found for {loaded} of {targets.Items.Count} clips")
                + " - loaded without the AI model. Add the captions from the Captions tab or re-transcribe.";
            _savedInfo.IsVisible = true;
        }
        else if (staleNames.Count > 0)
        {
            _savedInfo.Foreground = ThemeColors.Neutral[10];
            _savedInfo.Text = $"A saved transcript exists for {string.Join(", ", staleNames)}, but the clip was trimmed or re-timed since. Transcribe again to update it.";
            _savedInfo.IsVisible = true;
        }
        else
        {
            _savedInfo.IsVisible = false;
        }

        if (loaded > 0 && !_running)
            SetStatus(string.Empty, isError: false);

        UpdateSrtButton();
    }

    private void UpdateSrtButton() => _showSrtBtn.IsVisible = _transcripts.Any(t => t.SrtPath != null);

    private sealed record PreparedAudio(string? Error, string? DirectPath, double SourceStartSec, double DurationSec, AudioPlan? Plan, long N0, long N1);

    private static PreparedAudio PrepareAudio(TlTimeline tl, AudioTarget item, double fps)
    {
        (long n0, long n1) = AudioMixdown.SampleRange(tl, item.StartFrame, item.EndFrame);

        if (item.Clip != null)
        {
            AudioPlan? plan = AudioMixdown.PlanForClip(tl, item.Clip, n0, n1);
            if (plan != null)
                return new PreparedAudio(null, null, 0.0, 0.0, plan, n0, n1);

            if (item.Clip.Asset is AudioAsset audioAsset && !string.IsNullOrEmpty(audioAsset.SourcePath) && File.Exists(audioAsset.SourcePath))
            {
                return new PreparedAudio(
                    null,
                    audioAsset.SourcePath,
                    item.Clip.SourceIn / fps,
                    (item.Clip.Duration / fps) * Math.Max(0.01, item.Clip.Speed),
                    null,
                    n0,
                    n1);
            }

            return new PreparedAudio("Clip has no readable audio.", null, 0, 0, null, n0, n1);
        }

        AudioPlan? rangePlan = AudioMixdown.Plan(tl, n0, n1);
        return rangePlan == null
            ? new PreparedAudio("No audible audio clips found in that timeline range.", null, 0, 0, null, n0, n1)
            : new PreparedAudio(null, null, 0.0, 0.0, rangePlan, n0, n1);
    }

    /// <summary>The range settings only apply to selected clips; the sliders hide while the whole source file is read.</summary>
    private void UpdateRangeUi()
    {
        bool clips = _sourceModeBox.SelectedIndex == 0;
        _wholeSourceRow.IsVisible = clips;
        _rangeRow.IsVisible = clips && _wholeSourceToggle.State != ToggleState.On;
    }

    /// <summary>
    /// Transcribes stretches of the original audio files instead of every clip on its own (see <see cref="TranscribeRanges"/>), then cuts each clip's words out of its stretch.
    /// Clips handled here are added to <paramref name="handled"/>; the others (a clip with a speed change, reversed, or whose file is gone, or a stretch the model failed on) are left for the one-by-one loop.
    /// Returns how many stretches went to the model.
    /// </summary>
    private async Task<int> TranscribeRangesAsync(
        List<AudioTarget> work, double fps, string language, bool separate, bool wholeSource, double mergeGapSec, double padSec,
        List<ClipTranscript> fresh, List<string> errors, HashSet<AudioTarget> handled)
    {
        var candidates = new List<TranscribeRanges.RangeClip>();
        var snaps = new Dictionary<int, TranscriptStore.ClipSnap>();
        for (int i = 0; i < work.Count; i++)
        {
            TlClip? clip = work[i].Clip;
            if (clip?.Asset is not AudioAsset audio || string.IsNullOrEmpty(audio.SourcePath) || !File.Exists(audio.SourcePath))
                continue;
            if (clip.IsReversed || Math.Abs(clip.Speed - 1.0) > 1e-6 || clip.Duration <= 0)
                continue; // the words of such a clip cannot be cut out of a transcript of the file

            TranscriptStore.ClipSnap snap = TranscriptStore.Snap(clip);
            snaps[i] = snap;
            candidates.Add(new TranscribeRanges.RangeClip(i, audio.SourcePath, snap.Name, snap.SourceIn / fps, snap.SourceOut / fps, audio.Metadata?.Duration.TotalSeconds ?? 0.0));
        }

        if (candidates.Count == 0)
            return 0;

        List<TranscribeRanges.RangeJob> jobs = TranscribeRanges.Plan(candidates, fps, mergeGapSec, padSec, wholeSource);
        int calls = 0;

        for (int r = 0; r < jobs.Count; r++)
        {
            TranscribeRanges.RangeJob job = jobs[r];
            SetStatus($"Transcribing {(job.Whole ? "source" : "range")} {r + 1} of {jobs.Count}: {job.Name} ({job.LengthSec:0}s, {job.ClipIndexes.Count} clip{(job.ClipIndexes.Count == 1 ? string.Empty : "s")})...", isError: false);

            try
            {
                var req = new TranscribeRequest
                {
                    AudioPath = job.AssetPath,
                    SourceStartSec = job.StartSec,
                    DurationSec = job.LengthSec,
                    Language = language,
                    SeparateSpeakers = separate,
                };

                TranscribeResponse resp = await SpeechTranscribeClient.TranscribeAsync(req);
                calls++;
                if (!resp.Ok)
                {
                    errors.Add($"{job.Name}: {resp.Error ?? "transcription failed"} (its clips are transcribed one by one)");
                    continue;
                }

                int startFrame = (int)Math.Round(job.StartSec * fps);
                int durationFrames = Math.Max(1, (int)Math.Ceiling(job.LengthSec * fps - 1e-6));
                List<int> indexes = job.ClipIndexes;

                // Saves the stretch (kept for later trims and splits), then one transcript per clip cut out of it
                var cut = await Task.Run(() =>
                {
                    StoredTranscript source = TranscriptStore.SaveSourceRange(job.AssetPath, snaps[indexes[0]].AssetId, job.Name, startFrame, durationFrames, fps, language, separate, resp);
                    var made = new List<(int Index, StoredTranscript? Stored)>();
                    foreach (int index in indexes)
                    {
                        try
                        {
                            made.Add((index, TranscriptStore.CutFromSource(source, snaps[index])));
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            made.Add((index, null));
                        }
                    }
                    return made;
                });

                foreach ((int index, StoredTranscript? stored) in cut)
                {
                    AudioTarget item = work[index];
                    if (stored == null)
                    {
                        errors.Add($"{item.Name}: could not save the SRT");
                        continue;
                    }

                    _lookups[item.Clip!.Id] = new TranscriptLookup(TranscriptMatch.Current, stored);
                    handled.Add(item);
                    fresh.Add(new ClipTranscript
                    {
                        Name = item.Name,
                        ClipId = item.Clip.Id,
                        Result = TranscriptStore.ToResponse(stored),
                        BaseStartFrame = item.StartFrame,
                        BaseEndFrame = item.EndFrame,
                        SrtPath = stored.SrtPath,
                        Stored = stored,
                    });
                }
            }
            catch (Exception ex)
            {
                errors.Add($"{job.Name}: {ex.Message}");
            }
        }

        return calls;
    }

    private async Task TranscribeAsync()
    {
        if (_running)
            return;

        AudioTargets targets = ResolveAudioTargets();
        if (!targets.Valid)
        {
            SetStatus(targets.Error ?? "Select a valid audio source.", isError: true);
            return;
        }

        int mode = _sourceModeBox.SelectedIndex;
        SyncSavedTranscripts(targets);

        // Several clips where some already have a saved transcript: only the missing ones go to the model.
        // Everything already transcribed (one clip or all of them): the button says "Re-transcribe", so everything is redone.
        List<AudioTarget> work = targets.Items;
        int skipped = 0;
        if (mode == 0)
        {
            // Clips already transcribed (their words are a view on the transcript of their audio file) are kept: only the missing ones go to the model
            List<AudioTarget> missing = work.Where(i => !IsCurrent(i)).ToList();
            if (missing.Count > 0 && missing.Count < work.Count)
            {
                skipped = work.Count - missing.Count;
                work = missing;
            }
        }

        TlTimeline tl = TimelineEditor.Timeline.GetActive();
        int langIdx = Math.Clamp(_langBox.SelectedIndex, 0, Languages.Length - 1);
        string language = Languages[langIdx].Code;
        bool separate = _separateToggle.State == ToggleState.On;

        bool coldStart = !SpeechTranscribeClient.IsWorkerRunning;
        _running = true;
        _runWatch = Stopwatch.StartNew();
        SetBusyUi(true, coldStart
            ? "Loading Qwen3-ASR + ForcedAligner onto GPU and transcribing (first run ~15-30s)..."
            : "Transcribing audio with word-level timestamps...");
        _timer.Start();

        var fresh = new List<ClipTranscript>();
        var errors = new List<string>();
        int saveFailures = 0;

        int rangeCalls = 0;
        int rangeClips = 0;

        try
        {
            // Pieces of the same audio file are read as stretches of the original file (silences included), not one by one
            bool wholeSource = _wholeSourceToggle.State == ToggleState.On;
            double mergeGapSec = _mergeSlider?.Value ?? 0.0;
            double padSec = _padSlider?.Value ?? 0.0;
            if (mode == 0 && (wholeSource || mergeGapSec >= 0.5 || padSec >= 0.05))
            {
                var handled = new HashSet<AudioTarget>();
                rangeCalls = await TranscribeRangesAsync(work, targets.Fps, language, separate, wholeSource, mergeGapSec, padSec, fresh, errors, handled);
                rangeClips = handled.Count;
                if (handled.Count > 0)
                    work = work.Where(w => !handled.Contains(w)).ToList();
            }

            for (int i = 0; i < work.Count; i++)
            {
                AudioTarget item = work[i];
                if (work.Count > 1)
                    SetStatus($"Transcribing clip {i + 1} of {work.Count}: {item.Name}...", isError: false);

                string? tempWav = null;
                try
                {
                    PreparedAudio prep = PrepareAudio(tl, item, targets.Fps);
                    if (prep.Error != null)
                    {
                        errors.Add($"{item.Name}: {prep.Error}");
                        continue;
                    }

                    string audioPath;
                    if (prep.Plan != null)
                    {
                        tempWav = Path.Combine(AiPanelUi.WorkTempFolder(), $"stt_in_{Guid.NewGuid():N}.wav");
                        AudioPlan plan = prep.Plan;
                        string wavPath = tempWav;
                        await Task.Run(() => AudioMixdown.WriteWav(plan, prep.N0, prep.N1, wavPath, null, CancellationToken.None));
                        audioPath = tempWav;
                    }
                    else
                    {
                        audioPath = prep.DirectPath!;
                    }

                    var req = new TranscribeRequest
                    {
                        AudioPath = audioPath,
                        SourceStartSec = prep.SourceStartSec,
                        DurationSec = prep.DurationSec,
                        Language = language,
                        SeparateSpeakers = separate,
                    };

                    TranscribeResponse resp = await SpeechTranscribeClient.TranscribeAsync(req);
                    if (!resp.Ok)
                    {
                        errors.Add($"{item.Name}: {resp.Error ?? "transcription failed"}");
                        continue;
                    }

                    // Save the SRT + the metadata that ties it to this clip
                    string? srtPath = null;
                    StoredTranscript? stored = null;
                    try
                    {
                        stored = item.Clip != null
                            ? TranscriptStore.SaveForClip(item.Clip, targets.Fps, language, separate, resp)
                            : TranscriptStore.SaveForRange(item.Name, item.StartFrame, item.EndFrame, targets.Fps, language, separate, resp);
                        srtPath = stored.SrtPath;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        saveFailures++;
                        errors.Add($"{item.Name}: could not save the SRT ({ex.Message})");
                    }

                    if (item.Clip != null)
                        _lookups[item.Clip.Id] = new TranscriptLookup(stored != null ? TranscriptMatch.Current : TranscriptMatch.None, stored);

                    fresh.Add(new ClipTranscript
                    {
                        Name = item.Name,
                        ClipId = item.Clip?.Id,
                        Result = resp,
                        BaseStartFrame = item.StartFrame,
                        BaseEndFrame = item.EndFrame,
                        SrtPath = srtPath,
                        Stored = stored,
                    });
                }
                catch (Exception ex)
                {
                    errors.Add($"{item.Name}: {ex.Message}");
                }
                finally
                {
                    if (!string.IsNullOrEmpty(tempWav) && File.Exists(tempWav))
                    {
                        try { File.Delete(tempWav); } catch { }
                    }
                }
            }

            // The result on screen: everything of this selection, in timeline order (the kept transcripts of skipped clips + the new ones)
            var merged = new List<ClipTranscript>();
            foreach (AudioTarget item in targets.Items)
            {
                ClipTranscript? hit = fresh.FirstOrDefault(f => f.ClipId == item.Clip?.Id && f.Name == item.Name)
                    ?? (item.Clip != null ? _transcripts.FirstOrDefault(t => t.ClipId == item.Clip.Id) : null);
                if (hit != null)
                    merged.Add(hit);
            }
            _transcripts.Clear();
            _transcripts.AddRange(merged);
            _selectionKey = KeyFor(targets);

            UpdateSrtButton();

            if (fresh.Count == 0)
            {
                SetStatus(errors.Count > 0 ? string.Join("\n", errors) : "Nothing was transcribed.", isError: true);
                return;
            }

            int totalWords = fresh.Sum(f => f.Result.Speakers.Sum(s => s.Words.Count));
            string langSummary = string.Join(", ", fresh.SelectMany(f => f.Result.Speakers).Select(s => s.Language).Where(l => !string.IsNullOrEmpty(l)).Distinct());
            int savedCount = fresh.Count(f => f.SrtPath != null);
            string saved = savedCount > 0
                ? $" Saved {savedCount} SRT file{(savedCount == 1 ? string.Empty : "s")} to {TranscriptStore.Folder}."
                : string.Empty;
            string skippedText = skipped > 0 ? $" {skipped} clip{(skipped == 1 ? " was" : "s were")} already transcribed (kept)." : string.Empty;
            string errorText = errors.Count > 0 ? "\n" + string.Join("\n", errors) : string.Empty;
            string rangeText = rangeCalls > 0 ? $" {rangeClips} clip{(rangeClips == 1 ? string.Empty : "s")} came from {rangeCalls} stretch{(rangeCalls == 1 ? string.Empty : "es")} of the original audio." : string.Empty;

            SetStatus(
                $"Transcribed {fresh.Count} clip(s), {totalWords} aligned words ({langSummary}) in {_runWatch.Elapsed.TotalSeconds:0.0}s.{rangeText}{saved}{skippedText}{errorText}",
                isError: errors.Count > 0 && saveFailures == errors.Count,
                isSuccess: errors.Count == 0);

            _savedInfo.IsVisible = false;
        }
        catch (Exception ex)
        {
            SetStatus("Transcription error: " + ex.Message, isError: true);
        }
        finally
        {
            _running = false;
            _runWatch = null;
            _timer.Stop();
            SetBusyUi(false, null);
            RefreshSourceSummary();
        }
    }

    private void ShowSrtInFolder()
    {
        string? path = _transcripts.Select(t => t.SrtPath).FirstOrDefault(p => !string.IsNullOrEmpty(p) && File.Exists(p));
        try
        {
            if (path != null)
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            else if (Directory.Exists(TranscriptStore.Folder))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{TranscriptStore.Folder}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            SetStatus("Could not open the folder: " + ex.Message, isError: true);
        }
    }

    private void SetBusyUi(bool busy, string? message)
    {
        _transcribeBtn.IsEnabled = !busy;
        _busyBar.IsVisible = busy;
        _busyClock.IsVisible = busy;
        if (!string.IsNullOrEmpty(message))
            SetStatus(message, isError: false);
    }

    private void SetStatus(string text, bool isError, bool isSuccess = false)
    {
        _status.Foreground = isError ? ThemeColors.Danger[8] : isSuccess ? ThemeColors.Success[8] : ThemeColors.Neutral[10];
        _status.Text = text;
    }

    private double CurrentFps()
    {
        double fps = TimelineEditor.Timeline.GetActive().FrameRate.ToFps();
        return fps > 0 ? fps : 30.0;
    }

    /// <summary>How the Captions tab cuts the words into Text clips: one word each, or as many whole words as fit in <paramref name="MaxLetters"/> letters, never across a pause longer than <paramref name="MaxGapMs"/> ms (0 = no limit). <paramref name="OffsetMs"/> moves every Text clip earlier (negative) or later (positive).</summary>
    private sealed record LetterSplit(bool OneWord, int MaxLetters, int MaxGapMs, int OffsetMs = 0);

    /// <summary>
    /// The captions of a clip per speaker, cut by the "Add to timeline" settings: one word each, or as many whole words as fit in the letter limit
    /// without a pause longer than the gap limit between two of them. Made from the words (the model's words with the edits applied, each with its own timing).
    /// </summary>
    private static List<(int Speaker, List<CaptionSegment> Segments)> GroupsOf(ClipTranscript tr, double fps, LetterSplit split)
    {
        double fallbackEnd = Math.Max(0.2, (tr.BaseEndFrame - tr.BaseStartFrame) / Math.Max(1.0, fps));
        return [.. tr.Result.Speakers.Select(spk => (spk.Speaker, split.OneWord
            ? TranscriptStore.BuildCues(spk, 1, fallbackEnd)
            : TranscriptStore.BuildCuesByLetters(spk, split.MaxLetters, fallbackEnd, split.MaxGapMs / 1000.0)))];
    }

    /// <summary>The times of the words of a caption counted from the caption clip's first frame (<paramref name="clipStartSec"/> after the start of the transcribed audio), never before it.</summary>
    private static List<SparkyEdit.AssetPanel.WordTime> WordTimesFor(IReadOnlyList<TranscribedWord> words, double clipStartSec)
    {
        var times = new List<SparkyEdit.AssetPanel.WordTime>(words.Count);
        foreach (TranscribedWord w in words)
        {
            if (string.IsNullOrWhiteSpace(w.Word))
                continue;
            double start = Math.Max(0.0, w.StartSec - clipStartSec);
            times.Add(new SparkyEdit.AssetPanel.WordTime(start, Math.Max(start, w.EndSec - clipStartSec)));
        }
        return times;
    }

    /// <summary>
    /// Frames of every caption: never before the clip's first frame, never overlapping the caption before it, and never past the end of the
    /// audio clip (a word that ends on the last frame, or a rounded time, must not spill over onto whatever follows the clip).
    /// </summary>
    private static List<(CaptionSegment Seg, int Start, int End)> PlaceSegments(List<CaptionSegment> segments, int baseStart, int limitEnd, double fps, int offsetFrames = 0)
    {
        var placed = new List<(CaptionSegment Seg, int Start, int End)>(segments.Count);
        int prevEnd = baseStart;
        foreach (CaptionSegment seg in segments)
        {
            int start = Math.Max(prevEnd, baseStart + (int)Math.Round(seg.StartSec * fps) + offsetFrames);
            if (start >= limitEnd)
                break; // the rest starts after the clip is over

            int end = Math.Min(limitEnd, Math.Max(start + 1, baseStart + (int)Math.Round(seg.EndSec * fps) + offsetFrames));
            placed.Add((seg, start, end));
            prevEnd = end;
        }
        return placed;
    }

    private void PlaceCaptions(IReadOnlyList<ClipTranscript> transcripts, LetterSplit split)
    {
        if (transcripts.Count == 0)
            return;

        TlTimeline tl = TimelineEditor.Timeline.GetActive();
        double fps = CurrentFps();
        const double fontSize = CaptionFontSize;
        const double basePosY = CaptionPosY;

        // Captions made earlier in this same run are not on the timeline yet, so later clips must not pick their tracks
        var pending = new Dictionary<int, List<(int Start, int End)>>();

        // Captions of these clips that an earlier run put on the timeline: they are replaced, so they do not count as in the way
        var toRemove = new HashSet<TlClip>();

        // True when the unlocked track has no clip overlapping any of the frame ranges (Add would punch holes in whatever is there)
        bool TrackIsFreeFor(int t, List<(int Start, int End)> ranges)
        {
            if (pending.TryGetValue(t, out List<(int Start, int End)>? taken))
            {
                foreach ((int ps, int pe) in taken)
                {
                    foreach ((int rs, int re) in ranges)
                    {
                        if (ps < re && pe > rs)
                            return false;
                    }
                }
            }

            if (t >= tl.Tracks.Count)
                return true;
            if (tl.Tracks[t].IsLocked)
                return false;
            foreach (TlClip other in tl.Tracks[t].Clips)
            {
                if (toRemove.Contains(other))
                    continue;
                foreach ((int rs, int re) in ranges)
                {
                    if (other.Start < re && other.End > rs)
                        return false;
                }
            }
            return true;
        }

        // Nearest track at or above the candidate where all of these captions fit
        int FindCaptionTrack(int candidate, List<(int Start, int End)> ranges)
        {
            for (int t = Math.Max(1, candidate); t < CoreLimits.TrackCount; t++)
            {
                if (TrackIsFreeFor(t, ranges))
                    return t;
            }
            return Math.Clamp(candidate, 1, CoreLimits.TrackCount - 1);
        }

        using var undoScope = ChangeTracker.Track(label: "Add Transcription Text Clips");

        var createdClips = new List<TlClip>();
        var captionFolders = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase); // text assets per folder (named after the source audio)
        var sourcesToLink = new List<(TlClip Source, int LinkId)>();
        int linkedCount = 0;

        foreach (ClipTranscript tr in transcripts)
        {
            // The clip the captions belong to, plus the clips linked to it (its video / sequence), so the captions land
            // directly above the video when there is one, otherwise directly above the audio.
            TlClip? source = tr.ClipId is int sourceId ? tl.Clips.FirstOrDefault(c => c.Id == sourceId) : null;
            var sourceFamily = new List<TlClip>();
            if (source != null)
            {
                sourceFamily.Add(source);
                if (source.LinkId is int srcLink)
                {
                    foreach (TlClip c in tl.Clips)
                    {
                        if (c != source && c.LinkId == srcLink && c.Type != ClipType.Text)
                            sourceFamily.Add(c);
                    }
                }
            }

            // Adding the captions again replaces the ones added before: Text clips grouped (GroupId) and linked to this clip over its range
            if (source?.LinkId is int oldLink)
            {
                foreach (TlClip old in tl.Clips)
                {
                    if (old.Type == ClipType.Text && old.LinkId == oldLink && old.GroupId != null
                        && old.Start < source.End && old.End > source.Start && !old.Track.IsLocked)
                        toRemove.Add(old);
                }
            }

            // The clip may have been moved since it was transcribed (or the transcript was loaded from disk): follow it
            int baseStart = source?.Start ?? tr.BaseStartFrame;

            // Captions never go past the end of the audio clip they belong to (without the clip: the range that was transcribed)
            int limitEnd = source?.End ?? tr.BaseEndFrame;
            if (limitEnd <= baseStart)
                continue;

            // No usable source (In/Out or full-timeline run, or the clip was deleted): above everything
            int firstCandidateTrack = 1;
            if (sourceFamily.Count > 0)
                firstCandidateTrack = sourceFamily.Max(c => c.TrackIndex) + 1;
            else
            {
                foreach (TlClip c in tl.Clips)
                    firstCandidateTrack = Math.Max(firstCandidateTrack, c.TrackIndex + 1);
            }

            int nextTrackSearch = firstCandidateTrack;

            // Second level of grouping: every caption clip shares a LinkId with the source (the audio / video), so moving or
            // selecting the source carries the captions along. Reuse the source's own link (video + audio) when it has one.
            // Nothing is linked when the source's track is locked.
            int? sourceLinkId = null;
            if (source != null && !source.Track.IsLocked)
                sourceLinkId = source.LinkId ?? TlClip.GenerateNextId();

            bool linkedThis = false;

            // Every caption of this audio goes into its own folder of the Assets panel, so thousands of captions do not bury the rest
            string captionFolder = CaptionFolders.FolderFor(source?.Asset?.Name ?? tr.Name);
            if (!captionFolders.TryGetValue(captionFolder, out List<int>? folderIds))
                captionFolders[captionFolder] = folderIds = [];

            foreach ((int speakerNo, List<CaptionSegment> segments) in GroupsOf(tr, fps, split))
            {
                // Frame range of every caption of this speaker, cropped to the clip (the creation loop below uses exactly these)
                List<(CaptionSegment Seg, int Start, int End)> placed = PlaceSegments(segments, baseStart, limitEnd, fps, (int)Math.Round(split.OffsetMs / 1000.0 * fps));
                if (placed.Count == 0)
                    continue;

                var ranges = placed.Select(p => (p.Start, p.End)).ToList();

                int trackIdx = FindCaptionTrack(nextTrackSearch, ranges);
                nextTrackSearch = Math.Min(CoreLimits.TrackCount - 1, trackIdx + 1);
                tl.EnsureTrackExists(trackIdx);

                if (!pending.TryGetValue(trackIdx, out List<(int Start, int End)>? list))
                    pending[trackIdx] = list = [];
                list.AddRange(ranges);

                // First level of grouping: all the captions of this speaker (of this clip) are one group
                int wordGroupId = TlClip.GenerateNextId();

                uint color = speakerNo % 2 == 1 ? 0xFFFFFFFFu : 0xFFFFD54Fu;
                double posY = speakerNo == 1 ? basePosY : Math.Clamp(basePosY - 14.0, -45.0, 45.0);

                foreach ((CaptionSegment seg, int startFrame, int endFrame) in placed)
                {
                    var asset = new TextAsset
                    {
                        Name = TextAsset.NameFor(seg.Text),
                        Text = seg.Text,
                        FontSize = fontSize,
                        Bold = true,
                        Align = SparkyEdit.AssetPanel.TextAlign.Center,
                        Color = color,
                        OutlineWidth = 4.0,
                        OutlineColor = 0xFF000000u,
                        Shadow = true,
                        // When each word is said (seconds from the first frame of THIS clip): what the Word Sync effects follow. A caption without word timing (edited by hand) has none and the words are spread evenly
                        WordTimes = seg.Words is { Count: > 0 } spoken ? WordTimesFor(spoken, (startFrame - baseStart) / fps) : new List<SparkyEdit.AssetPanel.WordTime>(),
                    };
                    AssetCore.Instance.Add(asset);
                    folderIds.Add(asset.Id);

                    ClipEffects? effects = TextStyling.Seed(asset, null);
                    effects = ClipEffects.WithValue(
                        effects,
                        EffectRegistry.Transform.Ref,
                        "position",
                        new ParamValue(0.0, posY, 0.0),
                        Components.X | Components.Y | Components.Z,
                        0,
                        Interpolation.Hold);

                    createdClips.Add(new TlClip
                    {
                        TrackIndex = trackIdx,
                        Type = ClipType.Text,
                        Start = startFrame,
                        Duration = endFrame - startFrame,
                        Asset = asset,
                        Effects = effects,
                        GroupId = wordGroupId,
                        LinkId = sourceLinkId,
                    });
                    linkedThis |= sourceLinkId != null;
                }
            }

            // The source only joins the link once there are captions to link it to
            if (linkedThis && source != null && sourceLinkId is int link)
            {
                linkedCount++;
                if (source.LinkId == null)
                    sourcesToLink.Add((source, link));
            }
        }

        CaptionFolders.Place(captionFolders);

        if (createdClips.Count == 0)
        {
            SetStatus("No non-empty segments to place on timeline.", isError: true);
            return;
        }

        foreach ((TlClip src, int link) in sourcesToLink)
            src.LinkId = link;

        if (toRemove.Count > 0)
            TimelineEditor.Clips.Delete([.. toRemove]);
        TimelineEditor.Clips.Add(createdClips);
        SetStatus(
            linkedCount > 0
                ? $"Added {createdClips.Count} Text clip(s) above {(transcripts.Count == 1 ? "the source clip" : $"{transcripts.Count} source clips")}, grouped and linked to {(transcripts.Count == 1 ? "it" : "them")}."
                    + (toRemove.Count > 0 ? $" Replaced {toRemove.Count} earlier caption clip(s)." : string.Empty)
                : $"Added {createdClips.Count} Text clip(s) to timeline.",
            isError: false,
            isSuccess: true);
    }
}
