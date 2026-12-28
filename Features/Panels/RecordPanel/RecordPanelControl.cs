namespace SparkyEdit.RecordPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SparkyEdit.AssetPanel;
using SparkyEdit.Features;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Helpers;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using AssetCore = SparkyEdit.AssetPanel.Core;

/// <summary>
/// The Record panel (a tab of the top-left cell, see <c>ToolPanels</c>): record a microphone and add the take to the project's assets.
/// Idle -> (optional level test) -> Recording (live waveform + a meter per channel) -> Review (the whole waveform, play it back, pick which channel to keep, name it)
/// -> Add to assets (or Discard). Every channel is recorded; the choice is made afterwards.
/// </summary>
public sealed class RecordPanelControl : Grid, IPanelShortcutHandler
{
    private enum Phase
    {
        Idle,
        Testing,
        Recording,
        Review,
        Adding,
    }

    private readonly MicRecorder _recorder = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(33) };

    private readonly ComboBox _deviceBox = RecordStyle.Combo(new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch });
    private readonly ActionButton _refreshButton = new(RecordIcons.Refresh, null, ButtonKind.Ghost, "Refresh the list of microphones");
    private readonly ActionButton _testButton = new(RecordIcons.Levels, "Test levels", ButtonKind.Normal, "Check the microphone level without recording");
    private readonly ActionButton _recordButton = new(RecordIcons.Record, "Record", ButtonKind.Record);
    private readonly TextBlock _time = new() { Text = "0:00.0", FontSize = 24, FontWeight = FontWeight.SemiBold, Foreground = ThemeColors.Neutral[15] };
    private readonly StackPanel _meterHost = new() { Spacing = 5 };
    private readonly WaveformView _wave = new();
    private readonly Border _waveHost;
    private readonly StackPanel _review = new() { Spacing = 10, IsVisible = false };
    private readonly ActionButton _playButton = new(RecordIcons.Play, "Play", ButtonKind.Normal);
    private readonly ActionButton _fitButton = new(RecordIcons.Fit, "Fit", ButtonKind.Normal, "Show the whole take");
    private readonly ActionButton _zoomButton = new(RecordIcons.ZoomIn, "Zoom", ButtonKind.Normal, "Zoom the waveform in to the loudest peak (while recording and after)");
    private readonly StackPanel _waveTools = new() { Orientation = Orientation.Horizontal, Spacing = 8, IsVisible = false };
    private readonly ComboBox _keepBox = RecordStyle.Combo(new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch });
    private readonly TextBox _nameBox = RecordStyle.Text(new TextBox());
    private readonly Slider _gainSlider = new() { Minimum = -12, Maximum = 12, Value = 0, TickFrequency = 0.5, IsSnapToTickEnabled = true, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBlock _gainValue = new() { Text = "0.0 dB", FontSize = 11, Foreground = ThemeColors.Neutral[11], VerticalAlignment = VerticalAlignment.Center, MinWidth = 46, TextAlignment = TextAlignment.Right };
    private readonly CheckBox _normalizeBox = new() { Content = "Normalize to -1 dB", FontSize = 12, Foreground = ThemeColors.Neutral[13] };
    private readonly ActionButton _addButton = new(RecordIcons.Plus, "Add to assets", ButtonKind.Accent);
    private readonly ActionButton _discardButton = new(RecordIcons.Trash, "Discard", ButtonKind.Normal);
    private readonly TextBlock _hint = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap, Foreground = ThemeColors.Neutral[10] };
    private readonly TextBlock _reviewHint = new() { FontSize = 10, TextWrapping = TextWrapping.Wrap, Foreground = ThemeColors.Neutral[9], Text = "Wheel zooms, Shift + wheel pans. Click a channel to keep it." };
    private readonly TextBlock _status = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap, Foreground = ThemeColors.Neutral[10] };

    private readonly List<MeterBar> _meters = [];
    private readonly List<ChannelChoice> _choices = [];
    private List<MicDevice> _devices = [];
    private Phase _phase = Phase.Idle;
    private TakeSource? _source;
    private TakePlayback? _playback;
    private bool _building;

    public RecordPanelControl()
    {
        Background = ThemeColors.Neutral[1];

        _waveHost = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            IsVisible = false,
            Child = _wave,
        };

        var content = new StackPanel { Spacing = 12, Margin = new Thickness(14) };

        // ---- microphone ----------------------------------------------------------------------------------------------------
        var micCard = new StackPanel { Spacing = 8 };
        micCard.Children.Add(Heading("Microphone", RecordIcons.Mic));
        var deviceRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6 };
        SetColumn(_deviceBox, 0);
        SetColumn(_refreshButton, 1);
        deviceRow.Children.Add(_deviceBox);
        deviceRow.Children.Add(_refreshButton);
        micCard.Children.Add(deviceRow);
        content.Children.Add(Card(micCard));

        // ---- record ----------------------------------------------------------------------------------------------------------
        var recordCard = new StackPanel { Spacing = 10 };
        var buttonRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        _recordButton.MinWidth = 104;
        _recordButton.Height = 34;
        _testButton.Height = 34;
        buttonRow.Children.Add(_recordButton);
        buttonRow.Children.Add(_testButton);
        recordCard.Children.Add(buttonRow);
        recordCard.Children.Add(_time);
        recordCard.Children.Add(_meterHost);
        recordCard.Children.Add(_hint);

        _playButton.MinWidth = 84;
        _zoomButton.IsActive = _wave.ZoomIn;
        _waveTools.Children.Add(_playButton);
        _waveTools.Children.Add(_fitButton);
        _waveTools.Children.Add(_zoomButton);
        recordCard.Children.Add(_waveTools);
        recordCard.Children.Add(_waveHost);

        // ---- review ----------------------------------------------------------------------------------------------------------
        _review.Children.Add(_reviewHint);
        _review.Children.Add(Heading("Channel to keep"));
        _review.Children.Add(_keepBox);
        _review.Children.Add(Heading("Name"));
        _review.Children.Add(_nameBox);
        _review.Children.Add(Heading("Gain"));
        var gainRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        SetColumn(_gainSlider, 0);
        SetColumn(_gainValue, 1);
        gainRow.Children.Add(_gainSlider);
        gainRow.Children.Add(_gainValue);
        _review.Children.Add(gainRow);
        _review.Children.Add(_normalizeBox);
        _gainSlider.PropertyChanged += (_, e) =>
        {
            if (e.Property == RangeBase.ValueProperty)
                _gainValue.Text = _gainSlider.Value > 0.05 ? $"+{_gainSlider.Value:0.0} dB" : $"{_gainSlider.Value:0.0} dB";
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 4, 0, 0) };
        _addButton.Height = 34;
        _discardButton.Height = 34;
        buttons.Children.Add(_addButton);
        buttons.Children.Add(_discardButton);
        _review.Children.Add(buttons);
        recordCard.Children.Add(_review);
        content.Children.Add(Card(recordCard));

        content.Children.Add(_status);

        Children.Add(new ScrollViewer { Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });

        _refreshButton.Click += LoadDevices;
        _testButton.Click += OnTestClick;
        _recordButton.Click += OnRecordClick;
        _playButton.Click += TogglePlay;
        _fitButton.Click += _wave.FitAll;
        _zoomButton.Click += () =>
        {
            _wave.ZoomIn = !_wave.ZoomIn;
            _zoomButton.IsActive = _wave.ZoomIn;
            _wave.Refresh();
        };

        // a press in this panel gives it the keyboard (Space plays / pauses here, not in the timeline) and the panel takes keyboard focus
        Focusable = true;
        AddHandler(PointerPressedEvent, (_, _) =>
        {
            SparkyContext.FocusedPanel = AppPanel.Record;
            if (FocusManagerOwnsNoTextInput())
                Focus();
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        PanelShortcuts.Register(this);
        _addButton.Click += () => _ = AddAsync();
        _discardButton.Click += Discard;
        _keepBox.SelectionChanged += (_, _) => OnChoiceChanged();
        _wave.LaneClicked += OnLaneClicked;
        _wave.SeekRequested += OnSeek;
        _timer.Tick += (_, _) => Tick();
        _recorder.Stopped += error => Dispatcher.UIThread.Post(() => OnStopped(error));
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            // Runs on whatever thread ends the process, NOT the UI thread: it must not touch a control or the DispatcherTimer (Avalonia throws "a different thread owns it" and the exit becomes a crash)
            ReleasePlayerResources();
            _recorder.Dispose(); // the temporary recording goes with the app
        };

        LoadDevices();
        SetPhase(Phase.Idle);
        _hint.Text = "Press Record to start, or Test levels to check the microphone first. Every channel is recorded; afterwards you choose which one to keep.";
    }

    // ---- keyboard -----------------------------------------------------------------------------------------------------------------

    AppPanel IPanelShortcutHandler.Panel => AppPanel.Record;

    /// <summary>Only offered keys while this panel has focus (see <see cref="PanelShortcuts"/>): Space plays / pauses the take being reviewed.</summary>
    bool IPanelShortcutHandler.TryHandle(KeyEventArgs e)
    {
        if (e.Key != Key.Space || e.KeyModifiers != KeyModifiers.None || _phase != Phase.Review)
            return false;

        // typing a name or operating a drop-down: Space belongs to that control
        object? focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        if (focused is TextBox or ComboBox or ComboBoxItem)
            return false;

        TogglePlay();
        return true;
    }

    /// <summary>The panel takes keyboard focus on a press, unless a text box / drop-down of it already has it.</summary>
    private bool FocusManagerOwnsNoTextInput()
    {
        object? focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        return focused is not (TextBox or ComboBox or ComboBoxItem);
    }

    // ---- small ui helpers ---------------------------------------------------------------------------------------------------------

    private static Border Card(Control child) => new()
    {
        Background = ThemeColors.Neutral[2],
        BorderBrush = ThemeColors.Neutral[4],
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(8),
        Padding = new Thickness(12),
        Child = child,
    };

    private static Control Heading(string text, IconDrawAction? icon = null)
    {
        var label = new TextBlock { Text = text, FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = ThemeColors.Neutral[10], VerticalAlignment = VerticalAlignment.Center };
        if (icon == null)
            return label;
        return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 7,
            Children = { new IconView(icon, 15) { IconColor = ThemeColors.Neutral[10], VerticalAlignment = VerticalAlignment.Center }, label },
        };
    }

    // ---- devices ----------------------------------------------------------------------------------------------------------------

    private void LoadDevices()
    {
        try
        {
            _devices = MicRecorder.ListDevices();
        }
        catch (Exception ex)
        {
            _devices = [];
            _status.Text = "Could not list the microphones: " + ex.Message;
        }

        var names = new List<string> { "Default microphone" };
        foreach (MicDevice d in _devices)
            names.Add(d.Name);
        _deviceBox.ItemsSource = names;
        _deviceBox.SelectedIndex = 0;
        if (_devices.Count == 0 && string.IsNullOrEmpty(_status.Text))
            _status.Text = "No microphone found. Plug one in and press Refresh.";
    }

    private string? SelectedDeviceId() =>
        _deviceBox.SelectedIndex > 0 && _deviceBox.SelectedIndex - 1 < _devices.Count ? _devices[_deviceBox.SelectedIndex - 1].Id : null;

    private bool OpenMicrophone(bool record)
    {
        try
        {
            _recorder.Start(SelectedDeviceId(), record);
            return true;
        }
        catch (Exception ex)
        {
            _status.Foreground = ThemeColors.Danger[8];
            _status.Text = "Could not open the microphone: " + ex.Message + " (Windows Settings > Privacy > Microphone must allow desktop apps.)";
            return false;
        }
    }

    // ---- level test / recording -----------------------------------------------------------------------------------------------

    private void OnTestClick()
    {
        if (_phase == Phase.Testing)
        {
            _recorder.Stop(); // OnStopped -> Idle
            return;
        }
        if (_phase != Phase.Idle)
            return;

        if (!OpenMicrophone(record: false))
            return;
        BuildMeters(_recorder.Channels);
        _status.Foreground = ThemeColors.Neutral[10];
        _status.Text = string.Empty;
        SetPhase(Phase.Testing);
        _timer.Start();
    }

    private bool _confirming;

    private void OnRecordClick()
    {
        if (_phase == Phase.Recording)
        {
            _recorder.Stop(); // OnStopped -> Review
            return;
        }
        if (_phase == Phase.Review)
        {
            _ = ConfirmRecordAgainAsync();
            return;
        }
        if (_phase == Phase.Idle || _phase == Phase.Testing)
            StartRecording();
    }

    /// <summary>The take in review has not been added to the assets (adding it ends the review), so recording again would lose it: ask first.</summary>
    private async Task ConfirmRecordAgainAsync()
    {
        if (_confirming)
            return;
        _confirming = true;
        bool confirmed;
        try
        {
            confirmed = await SparkyDialogs.ConfirmAsync(
                "Record again?",
                "This recording has not been added to the assets yet. If you record again it will be lost.",
                "Record again",
                danger: true);
        }
        catch (Exception)
        {
            confirmed = false;
        }
        finally
        {
            _confirming = false;
        }

        if (confirmed && _phase == Phase.Review)
            StartRecording();
    }

    private void StartRecording()
    {
        ReleasePlayer();
        _wave.Clear();
        if (_phase == Phase.Testing)
        {
            _recorder.BeginWriting(); // the microphone is already open
        }
        else if (!OpenMicrophone(record: true))
        {
            if (_phase == Phase.Review)
                FinishTake(); // the old take was already released; do not leave a dead review on screen
            return;
        }

        BuildMeters(_recorder.Channels);
        _wave.ShowLive(_recorder.Waveform!, LaneLabels(_recorder.Channels));
        _status.Foreground = ThemeColors.Neutral[10];
        _status.Text = string.Empty;
        SetPhase(Phase.Recording);
        _timer.Start();
    }

    private void OnStopped(Exception? error)
    {
        bool wasRecording = _phase == Phase.Recording;
        if (_phase != Phase.Recording && _phase != Phase.Testing)
            return;

        _timer.Stop();
        Tick();
        if (error != null)
        {
            _status.Foreground = ThemeColors.Danger[8];
            _status.Text = (wasRecording ? "The recording stopped: " : "The microphone stopped: ") + error.Message;
        }
        else if (_recorder.WriteError != null)
        {
            _status.Foreground = ThemeColors.Danger[8];
            _status.Text = "The disk refused the recording (" + _recorder.WriteError + "). The part recorded until then is kept.";
        }

        if (!wasRecording)
        {
            _wave.Clear();
            SetPhase(Phase.Idle);
            return;
        }

        WaveformData? data = _recorder.Waveform;
        if (data == null || _recorder.Frames < _recorder.SampleRate / 20) // under 50 ms: nothing worth keeping
        {
            _wave.Clear();
            _recorder.DiscardTake();
            if (error == null && string.IsNullOrEmpty(_status.Text))
                _status.Text = "Nothing was recorded.";
            SetPhase(Phase.Idle);
            return;
        }

        EnterReview(data);
    }

    private void EnterReview(WaveformData data)
    {
        _building = true;
        BuildChoices();
        _building = false;

        _wave.ShowReview(data, LaneLabels(data.Channels));

        ReleasePlayer();
        _source = new TakeSource(_recorder.RawPath!, data.Channels, data.SampleRate, data.TotalFrames);
        _source.SetRange(0, data.TotalFrames);
        _playback = new TakePlayback(_source);
        _playback.Finished += () => Dispatcher.UIThread.Post(OnPlaybackFinished);
        try
        {
            _playback.Prepare();
        }
        catch (Exception)
        {
            // no speakers or exclusive use: Play reports the error when it is pressed
        }
        OnChoiceChanged();

        _nameBox.Text = "Recording " + DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture);
        SetPhase(Phase.Review);
    }

    private void ReleasePlayer()
    {
        _timer.Stop();
        ReleasePlayerResources();
        SetPlayButton(false);
    }

    /// <summary>Frees the playback device and the source. Touches no control, so it is safe from any thread (the process-exit handler).</summary>
    private void ReleasePlayerResources()
    {
        _playback?.Dispose();
        _playback = null;
        _source?.Dispose();
        _source = null;
    }

    private void SetPlayButton(bool playing)
    {
        _playButton.Text = playing ? "Pause" : "Play";
        _playButton.Icon = playing ? (IconDrawAction)RecordIcons.Pause : RecordIcons.Play;
    }

    private static string[] LaneLabels(int channels)
    {
        var labels = new string[channels];
        for (int c = 0; c < channels; c++)
            labels[c] = channels == 1 ? "Mic" : channels == 2 ? (c == 0 ? "Left" : "Right") : "Ch " + (c + 1);
        return labels;
    }

    private void BuildMeters(int channels)
    {
        _meterHost.Children.Clear();
        _meters.Clear();
        string[] labels = LaneLabels(channels);
        for (int c = 0; c < channels; c++)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("42,*"), Height = 14 };
            var text = new TextBlock { Text = labels[c], FontSize = 10, Foreground = ThemeColors.Neutral[10], VerticalAlignment = VerticalAlignment.Center };
            var bar = new MeterBar();
            SetColumn(text, 0);
            SetColumn(bar, 1);
            row.Children.Add(text);
            row.Children.Add(bar);
            _meterHost.Children.Add(row);
            _meters.Add(bar);
        }
    }

    private void Tick()
    {
        if (_phase == Phase.Review || _phase == Phase.Adding)
        {
            if (_source != null)
            {
                long pos = _source.Position;
                _wave.Playhead = pos;
                _time.Text = TimeText(pos) + " / " + TimeText(_recorder.Frames);
                _wave.Refresh();
            }
            return;
        }

        _time.Text = WaveformView.FormatTime(_recorder.Seconds);
        float[] peaks = _recorder.TakePeaks();
        for (int i = 0; i < _meters.Count && i < peaks.Length; i++)
            _meters[i].Push(peaks[i]);
        if (_phase == Phase.Recording)
            _wave.Refresh();
    }

    private string TimeText(long frames) => WaveformView.FormatTime(frames / (double)Math.Max(1, _recorder.SampleRate));

    // ---- review: channel, playback -------------------------------------------------------------------------------------------------

    /// <summary>The "Channel to keep" list of the finished take. A channel that never got any sound says so, so the right one is easy to find.</summary>
    private void BuildChoices()
    {
        int channels = _recorder.Channels;
        float[] max = _recorder.MaxPeaks();
        _choices.Clear();
        var labels = new List<string>();

        if (channels == 1)
        {
            _choices.Add(new ChannelChoice(ChannelMode.Single, 0));
            labels.Add("The microphone (mono)");
        }
        else
        {
            for (int c = 0; c < channels; c++)
            {
                string side = channels == 2 ? (c == 0 ? " (left)" : " (right)") : string.Empty;
                string silent = c < max.Length && max[c] < 0.01f ? "  - no sound" : string.Empty;
                _choices.Add(new ChannelChoice(ChannelMode.Single, c));
                labels.Add($"Channel {c + 1}{side} only, on both sides{silent}");
            }
            _choices.Add(new ChannelChoice(ChannelMode.Stereo));
            labels.Add(channels == 2 ? "Both channels as recorded (stereo)" : "Channels 1 + 2 as stereo");
            _choices.Add(new ChannelChoice(ChannelMode.MixMono));
            labels.Add("Mix all channels to mono");
        }

        _keepBox.ItemsSource = labels;
        ChannelChoice suggested = _recorder.Suggest();
        int index = _choices.IndexOf(suggested);
        _keepBox.SelectedIndex = index >= 0 ? index : 0;

        if (channels > 1 && suggested.Mode == ChannelMode.Single)
            _status.Text = $"Only channel {suggested.Index + 1} had sound, so it is preselected.";
    }

    private ChannelChoice CurrentChoice()
    {
        int sel = _keepBox.SelectedIndex;
        return sel >= 0 && sel < _choices.Count ? _choices[sel] : new ChannelChoice(ChannelMode.Stereo);
    }

    private void OnChoiceChanged()
    {
        if (_building || _source == null)
            return;
        _source.SetChoice(CurrentChoice());
        int channels = _recorder.Channels;
        var kept = new bool[channels];
        foreach (int c in CurrentChoice().UsedChannels(channels))
            kept[c] = true;
        _wave.Highlight = kept;
        _wave.Refresh();
    }

    private void OnLaneClicked(int lane)
    {
        if (_recorder.Channels > 1 && lane >= 0 && lane < _recorder.Channels)
            _keepBox.SelectedIndex = lane; // the "Channel n only" entries come first
    }

    private void OnSeek(long frame)
    {
        if (_source == null)
            return;
        long pos = Math.Clamp(frame, 0L, Math.Max(0L, _recorder.Frames - 1));
        _source.Position = pos;
        _wave.Playhead = pos;
        _time.Text = TimeText(pos) + " / " + TimeText(_recorder.Frames);
        _wave.Refresh();
    }

    private void TogglePlay()
    {
        if (_playback == null || _source == null)
            return;
        try
        {
            if (_playback.IsPlaying)
            {
                _playback.Pause();
                SetPlayButton(false);
                _timer.Stop();
                return;
            }
            _playback.Play();
            SetPlayButton(true);
            _timer.Start();
        }
        catch (Exception ex)
        {
            _status.Foreground = ThemeColors.Danger[8];
            _status.Text = "Could not play the take: " + ex.Message;
        }
    }

    private void OnPlaybackFinished()
    {
        SetPlayButton(false);
        _timer.Stop();
        if (_source != null)
        {
            _source.Position = 0;
            _wave.Playhead = 0;
            _time.Text = TimeText(0) + " / " + TimeText(_recorder.Frames);
            _wave.Refresh();
        }
    }

    // ---- add / discard ------------------------------------------------------------------------------------------------------

    private async Task AddAsync()
    {
        if (_phase != Phase.Review || _recorder.RawPath == null)
            return;

        ChannelChoice choice = CurrentChoice();
        long frames = _recorder.Frames;
        double gainDb = _gainSlider.Value;
        bool normalize = _normalizeBox.IsChecked == true;

        _playback?.Pause();
        SetPlayButton(false);
        _timer.Stop();
        SetPhase(Phase.Adding);
        _status.Foreground = ThemeColors.Neutral[10];
        _status.Text = "Adding...";
        try
        {
            string wav = UniquePath(RecordingsFolder(), SparkyPaths.SanitizeName(_nameBox.Text));
            Directory.CreateDirectory(Path.GetDirectoryName(wav)!);
            await Task.Run(() => _recorder.WriteSelection(wav, choice, 0, frames, gainDb, normalize));

            AssetsResult result = await AssetCore.Instance.LoadMediaAsync([wav]);
            bool added = result.Audios.Count > 0;
            _status.Foreground = added ? ThemeColors.Success[8] : ThemeColors.Danger[8];
            _status.Text = added ? $"Added \"{Path.GetFileName(wav)}\" to the assets." : "The recording was saved but could not be imported.";
            if (added)
            {
                FinishTake();
                return;
            }
        }
        catch (Exception ex)
        {
            _status.Foreground = ThemeColors.Danger[8];
            _status.Text = "Could not add the recording: " + ex.Message;
        }
        SetPhase(Phase.Review); // the take is kept: try again or pick another channel
    }

    private void Discard()
    {
        if (_phase != Phase.Review)
            return;
        FinishTake();
        _status.Text = string.Empty;
    }

    /// <summary>Drops the take (player first: it holds the temporary file open) and goes back to Idle.</summary>
    private void FinishTake()
    {
        ReleasePlayer();
        _wave.Clear();
        _recorder.DiscardTake();
        _gainSlider.Value = 0;
        _normalizeBox.IsChecked = false;
        SetPhase(Phase.Idle);
    }

    /// <summary>Next to the project file (Recordings/), so the take travels with the project; before the first save: Documents/SparkyEdit/Recordings.</summary>
    private static string RecordingsFolder()
    {
        string? project = SaveService.Instance.CurrentPath;
        string? dir = string.IsNullOrEmpty(project) ? null : Path.GetDirectoryName(project);
        return Path.Combine(dir ?? SparkyPaths.DefaultProjectsRoot, "Recordings");
    }

    private static string UniquePath(string folder, string name)
    {
        string path = Path.Combine(folder, name + ".wav");
        for (int n = 2; File.Exists(path) && n < 10_000; n++)
            path = Path.Combine(folder, $"{name} ({n}).wav");
        return path;
    }

    private void SetPhase(Phase phase)
    {
        _phase = phase;
        bool idle = phase == Phase.Idle;
        bool testing = phase == Phase.Testing;
        bool recording = phase == Phase.Recording;
        bool review = phase == Phase.Review;
        bool adding = phase == Phase.Adding;

        _recordButton.IsVisible = !adding;
        _recordButton.Text = recording ? "Stop" : review ? "Record again" : "Record";
        _recordButton.Icon = recording ? (IconDrawAction)RecordIcons.Stop : RecordIcons.Record;
        _testButton.IsVisible = idle || testing;
        _testButton.Text = testing ? "Stop test" : "Test levels";
        _testButton.Icon = testing ? (IconDrawAction)RecordIcons.Stop : RecordIcons.Levels;
        _deviceBox.IsEnabled = idle || review;
        _refreshButton.IsEnabled = idle;
        _review.IsVisible = review || adding;
        _review.IsEnabled = review;
        _meterHost.IsVisible = testing || recording;
        _waveHost.IsVisible = recording || review || adding;
        _waveTools.IsVisible = recording || review || adding;
        _playButton.IsVisible = review || adding;
        _fitButton.IsVisible = review || adding;
        _playButton.IsEnabled = review;
        _fitButton.IsEnabled = review;
        _hint.IsVisible = idle;
        if (idle)
            _time.Text = "0:00.0";
        else if (review)
            _time.Text = TimeText(0) + " / " + TimeText(_recorder.Frames);
    }

    /// <summary>A level bar: the peak (in dB, -60 .. 0) with a slow fall, red at the top.</summary>
    private sealed class MeterBar : Control
    {
        private float _level;
        private bool _clip;

        public void Push(float peak)
        {
            float db = peak <= 1e-6f ? -60f : 20f * MathF.Log10(peak);
            float v = Math.Clamp((db + 60f) / 60f, 0f, 1f);
            _level = MathF.Max(v, _level * 0.88f);
            _clip = peak >= 0.99f || (_clip && v > 0.95f);
            InvalidateVisual();
        }

        public override void Render(DrawingContext context)
        {
            Rect all = new(Bounds.Size);
            context.DrawRectangle(ThemeColors.Neutral[3], null, all, 3, 3);
            if (_level > 0.001f)
                context.DrawRectangle(_clip ? ThemeColors.Danger[8] : ThemeColors.Success[8], null, new Rect(0, 0, all.Width * _level, all.Height), 3, 3);
        }
    }
}
