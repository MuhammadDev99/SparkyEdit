namespace SparkyEdit.TtsPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using SparkyEdit.AiModels;
using SparkyEdit.AssetPanel;
using SparkyEdit.Features;
using SparkyEdit.RecordPanel;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Features;
using SparkyEdit.TimelinePanel.Helpers;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using AssetCore = SparkyEdit.AssetPanel.Core;

/// <summary>
/// The Text-to-Speech panel (a tab of <c>ToolPanels</c>): generates expressive speech via IndexTTS-2.5,
/// lets the user audition the waveform, and imports/places the resulting WAV onto the timeline.
/// </summary>
public sealed class TtsPanelControl : Grid, IPanelShortcutHandler
{
    private static readonly string[] EmotionLabels =
    [
        "Happy", "Angry", "Sad", "Afraid", "Disgusted", "Melancholic", "Surprised", "Calm",
    ];

    private static readonly (string Name, double[] Vec)[] EmotionPresets =
    [
        ("Custom", [0, 0, 0, 0, 0, 0, 0, 0]),
        ("Calm Narrator", [0, 0, 0, 0, 0, 0, 0, 1.0]),
        ("Angry Villain", [0, 0.9, 0, 0, 0, 0, 0.4, 0]),
        ("Sad / Crying", [0, 0, 0.9, 0.2, 0, 0.5, 0, 0]),
        ("Panicked / Terrified", [0, 0, 0.1, 1.0, 0, 0, 0.6, 0]),
        ("Manic Joy", [1.0, 0.3, 0, 0, 0, 0, 0.5, 0]),
        ("Disgusted / Sarcastic", [0, 0.2, 0, 0, 1.0, 0, 0, 0]),
        ("Surprised", [0.2, 0, 0, 0.2, 0, 0, 1.0, 0]),
    ];

    private readonly AiModelBar _modelBar = new(IndexTtsClient.Model, "IndexTTS-2.5");

    private readonly ComboBox _voiceBox = RecordStyle.Combo(new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch });
    private readonly ActionButton _refreshVoicesBtn = new(RecordIcons.Refresh, null, ButtonKind.Ghost, "Refresh available speaker voices and project audio assets");
    private readonly ActionButton _previewVoiceBtn = new(RecordIcons.Play, "Preview", ButtonKind.Normal, "Play or stop the selected voice reference WAV");
    private readonly ComboBox _langBox = RecordStyle.Combo(new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch });
    private BoundSlider _speedSlider = null!;

    private readonly TextBox _scriptBox = RecordStyle.Text(new TextBox
    {
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        MinHeight = 84,
        MaxHeight = 160,
        Watermark = "Enter dialogue or narration text to speak...",
    });

    private readonly ComboBox _emoModeBox = RecordStyle.Combo(new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch });
    private readonly StackPanel _slidersPanel = new() { Spacing = 8, IsVisible = false };
    private readonly ComboBox _presetBox = RecordStyle.Combo(new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch });
    private readonly BoundSlider[] _emoSliders = new BoundSlider[8];

    private readonly StackPanel _emoTextPanel = new() { Spacing = 8, IsVisible = false };
    private readonly TextBox _emoTextBox = RecordStyle.Text(new TextBox { Watermark = "e.g. Extremely terrified, panicking and gasping in fear!" });

    private readonly StackPanel _emoAudioPanel = new() { Spacing = 8, IsVisible = false };
    private readonly ComboBox _emoAudioBox = RecordStyle.Combo(new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch });

    private readonly StackPanel _alphaHost = new() { Spacing = 4, IsVisible = false };
    private BoundSlider _emoAlphaSlider = null!;

    private readonly ActionButton _generateBtn = new(RecordIcons.Mic, "Generate Speech", ButtonKind.Accent, "Synthesize speech using IndexTTS-2.5 on GPU");
    private readonly ProgressBar _busyBar = new() { IsIndeterminate = true, Height = 4, IsVisible = false };
    private readonly TextBlock _busyClock = new() { FontSize = 11, Foreground = ThemeColors.Neutral[9], IsVisible = false };
    private readonly TextBlock _status = new() { FontSize = 11, Foreground = ThemeColors.Neutral[10], TextWrapping = TextWrapping.Wrap };

    private readonly StackPanel _reviewCardBody = new() { Spacing = 10 };
    private readonly Border _reviewCard;
    private readonly WaveformView _wave = new();
    private readonly ActionButton _playBtn = new(RecordIcons.Play, "Play", ButtonKind.Normal);
    private readonly ActionButton _fitBtn = new(RecordIcons.Fit, "Fit", ButtonKind.Normal, "Show full waveform");
    private readonly ActionButton _zoomBtn = new(RecordIcons.ZoomIn, "Zoom", ButtonKind.Normal, "Scale waveform to loudest peak");
    private readonly TextBlock _reviewTime = new() { FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = ThemeColors.Neutral[14], VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBox _nameBox = RecordStyle.Text(new TextBox { Watermark = "Audio clip name" });
    private readonly ActionButton _addTimelineBtn = new(RecordIcons.Plus, "Add to Timeline", ButtonKind.Accent, "Import WAV into assets and place at playhead");
    private readonly ActionButton _addAssetsBtn = new(null, "Add to Assets", ButtonKind.Normal, "Import WAV into project assets without placing on timeline");
    private readonly ActionButton _discardBtn = new(RecordIcons.Trash, "Discard", ButtonKind.Ghost);

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private List<TtsVoiceOption> _voices = [];
    private List<TtsVoiceOption> _emoAudios = [];
    private bool _syncing;
    private bool _generating;
    private Stopwatch? _genWatch;

    private string? _generatedWavPath;
    private long _generatedFrames;
    private int _generatedRate;

    // Lightweight WAV preview player (used both for generated speech and voice reference preview).
    private readonly object _playGate = new();
    private WaveFileReader? _playReader;
    private WasapiOut? _playOut;
    private SparkyEdit.PlaybackPipeline.AudioOutput.NativeAudioOutput? _nativePlayOut;
    private float[] _nativePlayScratch = [];
    private bool _playingGenerated;
    private bool _playingVoiceRef;

    public TtsPanelControl()
    {
        Background = ThemeColors.Neutral[1];
        Focusable = true;
        _scriptBox.VerticalContentAlignment = VerticalAlignment.Top;

        AddHandler(PointerPressedEvent, (_, _) =>
        {
            SparkyContext.FocusedPanel = AppPanel.Tts;
            if (FocusManagerOwnsNoTextInput())
                Focus();
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        PanelShortcuts.Register(this);

        var content = new StackPanel { Spacing = 12, Margin = new Thickness(14) };

        // ---- Card 0: Load / Eject the AI model ----
        content.Children.Add(_modelBar);

        // ---- Card 1: Voice & Delivery ----
        var voiceCard = new StackPanel { Spacing = 8 };
        voiceCard.Children.Add(AiPanelUi.Heading("Voice & Delivery", RecordIcons.Mic));
        voiceCard.Children.Add(AiPanelUi.SubLabel("Speaker Voice Reference"));
        var voiceRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 6 };
        SetColumn(_voiceBox, 0);
        SetColumn(_refreshVoicesBtn, 1);
        SetColumn(_previewVoiceBtn, 2);
        voiceRow.Children.Add(_voiceBox);
        voiceRow.Children.Add(_refreshVoicesBtn);
        voiceRow.Children.Add(_previewVoiceBtn);
        voiceCard.Children.Add(voiceRow);

        voiceCard.Children.Add(AiPanelUi.SubLabel("Language"));
        _langBox.ItemsSource = new[] { "English (EN)", "Chinese (ZH)" };
        _langBox.SelectedIndex = 0;
        voiceCard.Children.Add(_langBox);

        _speedSlider = AiPanelUi.AddSliderRow(
            voiceCard,
            "Duration Factor (< 1.0 faster, > 1.0 slower)",
            0.55,
            1.80,
            0.05,
            1.00,
            v => v.ToString("0.00", CultureInfo.InvariantCulture) + "x");
        content.Children.Add(AiPanelUi.Card(voiceCard));

        // ---- Card 2: Script & Emotion ----
        var scriptCard = new StackPanel { Spacing = 8 };
        scriptCard.Children.Add(AiPanelUi.Heading("Script & Acting"));
        scriptCard.Children.Add(_scriptBox);
        scriptCard.Children.Add(AiPanelUi.SubLabel("Emotion Control Mode"));
        _emoModeBox.ItemsSource = new[]
        {
            "From speaker voice",
            "Emotion sliders & presets",
            "Text emotion prompt (AI)",
            "Emotion reference audio",
        };
        _emoModeBox.SelectedIndex = 0;
        scriptCard.Children.Add(_emoModeBox);

        // Sliders mode
        _slidersPanel.Children.Add(AiPanelUi.SubLabel("Emotion Preset"));
        _presetBox.ItemsSource = EmotionPresets.Select(p => p.Name).ToArray();
        _presetBox.SelectedIndex = 0;
        _slidersPanel.Children.Add(_presetBox);
        for (int i = 0; i < EmotionLabels.Length; i++)
        {
            int idx = i;
            _emoSliders[i] = AiPanelUi.AddSliderRow(
                _slidersPanel,
                EmotionLabels[i],
                0.0,
                1.0,
                0.05,
                0.0,
                v => v.ToString("0.00", CultureInfo.InvariantCulture),
                _ => OnEmotionSliderMoved());
            _ = idx;
        }
        scriptCard.Children.Add(_slidersPanel);

        // Text emotion mode
        _emoTextPanel.Children.Add(AiPanelUi.SubLabel("Acting / Emotion Direction Prompt"));
        _emoTextPanel.Children.Add(_emoTextBox);
        scriptCard.Children.Add(_emoTextPanel);

        // Emotion reference audio mode
        _emoAudioPanel.Children.Add(AiPanelUi.SubLabel("Emotion Reference Audio"));
        _emoAudioPanel.Children.Add(_emoAudioBox);
        scriptCard.Children.Add(_emoAudioPanel);

        // Shared alpha slider for Text / Audio modes
        _emoAlphaSlider = AiPanelUi.AddSliderRow(
            _alphaHost,
            "Emotion Strength (Alpha)",
            0.0,
            1.0,
            0.05,
            0.70,
            v => v.ToString("0.00", CultureInfo.InvariantCulture));
        scriptCard.Children.Add(_alphaHost);

        _generateBtn.Height = 34;
        _generateBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        scriptCard.Children.Add(_generateBtn);
        scriptCard.Children.Add(_busyBar);
        scriptCard.Children.Add(_busyClock);
        scriptCard.Children.Add(_status);
        content.Children.Add(AiPanelUi.Card(scriptCard));

        // ---- Card 3: Review & Placement ----
        _reviewCardBody.Children.Add(AiPanelUi.Heading("Generated Speech"));
        var waveTools = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,*"), ColumnSpacing = 6 };
        _playBtn.MinWidth = 80;
        _zoomBtn.IsActive = _wave.ZoomIn;
        _reviewTime.HorizontalAlignment = HorizontalAlignment.Right;
        SetColumn(_playBtn, 0);
        SetColumn(_fitBtn, 1);
        SetColumn(_zoomBtn, 2);
        SetColumn(_reviewTime, 3);
        waveTools.Children.Add(_playBtn);
        waveTools.Children.Add(_fitBtn);
        waveTools.Children.Add(_zoomBtn);
        waveTools.Children.Add(_reviewTime);
        _reviewCardBody.Children.Add(waveTools);

        var waveBorder = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Child = _wave,
        };
        _reviewCardBody.Children.Add(waveBorder);

        _reviewCardBody.Children.Add(AiPanelUi.SubLabel("Clip / Asset Name"));
        _reviewCardBody.Children.Add(_nameBox);

        var placeRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 6 };
        _addTimelineBtn.Height = 34;
        _addTimelineBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        _addAssetsBtn.Height = 34;
        _discardBtn.Height = 34;
        SetColumn(_addTimelineBtn, 0);
        SetColumn(_addAssetsBtn, 1);
        SetColumn(_discardBtn, 2);
        placeRow.Children.Add(_addTimelineBtn);
        placeRow.Children.Add(_addAssetsBtn);
        placeRow.Children.Add(_discardBtn);
        _reviewCardBody.Children.Add(placeRow);

        _reviewCard = AiPanelUi.Card(_reviewCardBody);
        _reviewCard.IsVisible = false;
        content.Children.Add(_reviewCard);

        Children.Add(new ScrollViewer
        {
            Content = content,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        });

        WireEvents();
        RefreshVoiceLists();
        UpdateEmotionModeUi();
    }

    AppPanel IPanelShortcutHandler.Panel => AppPanel.Tts;

    bool IPanelShortcutHandler.TryHandle(KeyEventArgs e)
    {
        if (e.Key != Key.Space || e.KeyModifiers != KeyModifiers.None || _generatedWavPath == null)
            return false;
        if (!FocusManagerOwnsNoTextInput())
            return false;
        TogglePlayGenerated();
        return true;
    }

    private bool FocusManagerOwnsNoTextInput()
    {
        object? focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        return focused is not (TextBox or ComboBox or ComboBoxItem);
    }

    private void WireEvents()
    {
        _refreshVoicesBtn.Click += RefreshVoiceLists;
        _previewVoiceBtn.Click += TogglePlayVoiceRef;
        _emoModeBox.SelectionChanged += (_, _) => UpdateEmotionModeUi();
        _presetBox.SelectionChanged += (_, _) => ApplyEmotionPreset();
        _generateBtn.Click += () => _ = GenerateAsync();

        _playBtn.Click += TogglePlayGenerated;
        _fitBtn.Click += _wave.FitAll;
        _zoomBtn.Click += () =>
        {
            _wave.ZoomIn = !_wave.ZoomIn;
            _zoomBtn.IsActive = _wave.ZoomIn;
            _wave.Refresh();
        };
        _wave.SeekRequested += SeekGenerated;
        _addTimelineBtn.Click += () => _ = ImportGeneratedAsync(placeOnTimeline: true);
        _addAssetsBtn.Click += () => _ = ImportGeneratedAsync(placeOnTimeline: false);
        _discardBtn.Click += DiscardGenerated;

        _timer.Tick += (_, _) => TickUi();
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            // Runs on whatever thread ends the process, NOT the UI thread: it must not touch a control or the DispatcherTimer.
            ReleasePlaybackResources();
            DeleteTempFile();
        };
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AssetCore.Instance.PoolChanged += OnAssetPoolChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        AssetCore.Instance.PoolChanged -= OnAssetPoolChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnAssetPoolChanged() => Dispatcher.UIThread.Post(RefreshVoiceLists, DispatcherPriority.Background);

    private void RefreshVoiceLists()
    {
        string? prevVoice = SelectedOption(_voiceBox, _voices)?.FilePath;
        string? prevEmo = SelectedOption(_emoAudioBox, _emoAudios)?.FilePath;

        _voices = IndexTtsClient.ListVoicePrompts();
        _emoAudios = IndexTtsClient.ListEmotionPrompts();

        _voiceBox.ItemsSource = _voices.Select(v => v.Label).ToArray();
        _voiceBox.SelectedIndex = Math.Max(0, _voices.FindIndex(v => string.Equals(v.FilePath, prevVoice, StringComparison.OrdinalIgnoreCase)));

        _emoAudioBox.ItemsSource = _emoAudios.Select(v => v.Label).ToArray();
        _emoAudioBox.SelectedIndex = Math.Max(0, _emoAudios.FindIndex(v => string.Equals(v.FilePath, prevEmo, StringComparison.OrdinalIgnoreCase)));

        if (_voices.Count == 0)
            SetStatus("IndexTTS-2.5 is not available yet. Click Download above to install it.", isError: true);
    }

    private static TtsVoiceOption? SelectedOption(ComboBox box, List<TtsVoiceOption> items)
    {
        int i = box.SelectedIndex;
        return i >= 0 && i < items.Count ? items[i] : null;
    }

    private void UpdateEmotionModeUi()
    {
        int mode = _emoModeBox.SelectedIndex;
        _slidersPanel.IsVisible = mode == 1;
        _emoTextPanel.IsVisible = mode == 2;
        _emoAudioPanel.IsVisible = mode == 3;
        _alphaHost.IsVisible = mode is 2 or 3;
    }

    private void ApplyEmotionPreset()
    {
        if (_syncing)
            return;
        int idx = _presetBox.SelectedIndex;
        if (idx <= 0 || idx >= EmotionPresets.Length)
            return;

        _syncing = true;
        try
        {
            double[] vec = EmotionPresets[idx].Vec;
            for (int i = 0; i < _emoSliders.Length; i++)
                _emoSliders[i].SetValue(vec[i]);
        }
        finally
        {
            _syncing = false;
        }
    }

    private void OnEmotionSliderMoved()
    {
        if (_syncing)
            return;
        _syncing = true;
        try
        {
            _presetBox.SelectedIndex = 0;
        }
        finally
        {
            _syncing = false;
        }
    }

    private async Task GenerateAsync()
    {
        if (_generating)
            return;

        string text = (_scriptBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(text))
        {
            SetStatus("Enter script text before generating speech.", isError: true);
            return;
        }

        TtsVoiceOption? voice = SelectedOption(_voiceBox, _voices);
        if (voice == null || !File.Exists(voice.FilePath))
        {
            SetStatus("Select a valid speaker voice WAV.", isError: true);
            return;
        }

        StopPlayback();
        DeleteTempFile();

        string outWav = Path.Combine(AiPanelUi.WorkTempFolder(), $"tts_{Guid.NewGuid():N}.wav");
        string emoMode = _emoModeBox.SelectedIndex switch
        {
            1 => "sliders",
            2 => "text",
            3 => "audio",
            _ => "voice",
        };

        var req = new TtsRequest
        {
            Text = text,
            VoicePath = voice.FilePath,
            OutputPath = outWav,
            Lang = _langBox.SelectedIndex == 1 ? "ZH" : "EN",
            DurationFactor = _speedSlider.Value,
            EmoMode = emoMode,
            EmoVector = _emoSliders.Select(s => s.Value).ToArray(),
            EmoText = _emoTextBox.Text,
            EmoAudioPath = SelectedOption(_emoAudioBox, _emoAudios)?.FilePath,
            EmoAlpha = _emoAlphaSlider.Value,
        };

        bool coldStart = !IndexTtsClient.IsWorkerRunning;
        _generating = true;
        _genWatch = Stopwatch.StartNew();
        SetBusyUi(true, coldStart
            ? "Loading IndexTTS-2.5 onto GPU and generating speech (first run ~15-30s)..."
            : "Generating speech...");
        _timer.Start();

        try
        {
            TtsResponse resp = await IndexTtsClient.SynthesizeAsync(req);
            if (!resp.Ok || !File.Exists(resp.OutputPath))
            {
                SetStatus(resp.Error ?? "TTS generation failed.", isError: true);
                return;
            }

            _generatedWavPath = resp.OutputPath;
            _nameBox.Text = SuggestClipName(text);
            LoadGeneratedWaveform(resp.OutputPath);
            _reviewCard.IsVisible = true;
            SetStatus($"Generated {resp.DurationSec:0.00}s audio ({resp.SampleRate} Hz) in {_genWatch.Elapsed.TotalSeconds:0.1}s.", isError: false, isSuccess: true);
        }
        catch (Exception ex)
        {
            SetStatus("Generation failed: " + ex.Message, isError: true);
        }
        finally
        {
            _generating = false;
            _genWatch = null;
            SetBusyUi(false, null);
            if (!_playingGenerated && !_playingVoiceRef)
                _timer.Stop();
        }
    }

    private void SetBusyUi(bool busy, string? message)
    {
        _generateBtn.IsEnabled = !busy;
        _busyBar.IsVisible = busy;
        _busyClock.IsVisible = busy;
        _addTimelineBtn.IsEnabled = !busy;
        _addAssetsBtn.IsEnabled = !busy;
        if (!string.IsNullOrEmpty(message))
            SetStatus(message, isError: false);
    }

    private void SetStatus(string text, bool isError, bool isSuccess = false)
    {
        _status.Foreground = isError ? ThemeColors.Danger[8] : isSuccess ? ThemeColors.Success[8] : ThemeColors.Neutral[10];
        _status.Text = text;
    }

    private void LoadGeneratedWaveform(string wavPath)
    {
        using var reader = new WaveFileReader(wavPath);
        int ch = reader.WaveFormat.Channels;
        int sr = reader.WaveFormat.SampleRate;
        var data = new WaveformData(ch, sr);
        ISampleProvider sp = reader.ToSampleProvider();
        float[] buf = new float[4096 * ch];
        int read;
        while ((read = sp.Read(buf, 0, buf.Length)) > 0)
            data.Append(buf, read / ch);

        _generatedFrames = data.TotalFrames;
        _generatedRate = sr;

        string[] labels = ch == 1 ? ["Voice"] : ["Left", "Right"];
        _wave.ShowReview(data, labels);
        _wave.Highlight = Enumerable.Repeat(true, ch).ToArray();
        _wave.Playhead = 0;
        _wave.Refresh();
        UpdateTimeLabel(0);
    }

    private void UpdateTimeLabel(long currentFrame)
    {
        double curSec = currentFrame / (double)Math.Max(1, _generatedRate);
        double totSec = _generatedFrames / (double)Math.Max(1, _generatedRate);
        _reviewTime.Text = $"{WaveformView.FormatTime(curSec)} / {WaveformView.FormatTime(totSec)}";
    }

    private void TogglePlayVoiceRef()
    {
        if (_playingVoiceRef)
        {
            StopPlayback();
            return;
        }
        TtsVoiceOption? voice = SelectedOption(_voiceBox, _voices);
        if (voice == null || !File.Exists(voice.FilePath))
            return;
        if (!voice.FilePath.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
        {
            SetStatus("Reference preview supports WAV files directly.", isError: false);
            return;
        }
        StartPlayback(voice.FilePath, isGenerated: false);
    }

    private void TogglePlayGenerated()
    {
        if (_playingGenerated)
        {
            StopPlayback();
            return;
        }
        if (_generatedWavPath == null || !File.Exists(_generatedWavPath))
            return;
        StartPlayback(_generatedWavPath, isGenerated: true);
    }

    private void SeekGenerated(long frame)
    {
        if (_generatedRate <= 0)
            return;
        long clamped = Math.Clamp(frame, 0L, Math.Max(0L, _generatedFrames - 1));
        lock (_playGate)
        {
            if (_playingGenerated && _playReader != null)
                _playReader.Position = clamped * _playReader.WaveFormat.BlockAlign;
        }
        _wave.Playhead = clamped;
        _wave.Refresh();
        UpdateTimeLabel(clamped);
    }

    private unsafe void StartPlayback(string wavPath, bool isGenerated)
    {
        StopPlayback();
        try
        {
            var reader = new WaveFileReader(wavPath);
            ISampleProvider provider = reader.ToSampleProvider();
            if (provider.WaveFormat.Channels == 1)
                provider = new MonoToStereoSampleProvider(provider);

            if (!OperatingSystem.IsWindows())
            {
                SparkyEdit.PlaybackPipeline.AudioOutput.NativeAudioOutput? nativeOut = null;
                nativeOut = new SparkyEdit.PlaybackPipeline.AudioOutput.NativeAudioOutput(
                    provider.WaveFormat.SampleRate, 2, 100, (dstPtr, frames) =>
                    {
                        int need = frames * 2;
                        if (_nativePlayScratch.Length < need)
                            _nativePlayScratch = new float[need];
                        int read = provider.Read(_nativePlayScratch, 0, need);
                        var dst = new Span<float>((void*)dstPtr, need);
                        if (read > 0)
                            _nativePlayScratch.AsSpan(0, read).CopyTo(dst);
                        if (read < need)
                            dst[read..].Clear();
                        if (read == 0)
                            Dispatcher.UIThread.Post(() =>
                            {
                                if (ReferenceEquals(_nativePlayOut, nativeOut))
                                    StopPlayback();
                            });
                    });

                lock (_playGate)
                {
                    _playReader = reader;
                    _nativePlayOut = nativeOut;
                    _playingGenerated = isGenerated;
                    _playingVoiceRef = !isGenerated;
                }

                _previewVoiceBtn.Text = isGenerated ? "Preview" : "Stop";
                _previewVoiceBtn.Icon = isGenerated ? RecordIcons.Play : RecordIcons.Stop;
                _playBtn.Text = isGenerated ? "Stop" : "Play";
                _playBtn.Icon = isGenerated ? RecordIcons.Stop : RecordIcons.Play;

                nativeOut.Start();
                _timer.Start();
                return;
            }

            int mixRate;
            using (var enumerator = new MMDeviceEnumerator())
            using (MMDevice device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia))
                mixRate = device.AudioClient.MixFormat.SampleRate;

            if (provider.WaveFormat.SampleRate != mixRate)
                provider = new WdlResamplingSampleProvider(provider, mixRate);

            var output = new WasapiOut(AudioClientShareMode.Shared, 100);
            output.Init(new SampleToWaveProvider(provider));
            output.PlaybackStopped += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(_playOut, output))
                    StopPlayback();
            });

            lock (_playGate)
            {
                _playReader = reader;
                _playOut = output;
                _playingGenerated = isGenerated;
                _playingVoiceRef = !isGenerated;
            }

            _previewVoiceBtn.Text = isGenerated ? "Preview" : "Stop";
            _previewVoiceBtn.Icon = isGenerated ? RecordIcons.Play : RecordIcons.Stop;
            _playBtn.Text = isGenerated ? "Stop" : "Play";
            _playBtn.Icon = isGenerated ? RecordIcons.Stop : RecordIcons.Play;

            output.Play();
            _timer.Start();
        }
        catch (Exception ex)
        {
            StopPlayback();
            SetStatus("Could not play audio: " + ex.Message, isError: true);
        }
    }

    /// <summary>Stops and disposes the active playback output and wave reader without touching any Avalonia controls (safe from <c>ProcessExit</c>).</summary>
    private void ReleasePlaybackResources()
    {
        WasapiOut? output;
        SparkyEdit.PlaybackPipeline.AudioOutput.NativeAudioOutput? nativeOut;
        WaveFileReader? reader;
        lock (_playGate)
        {
            output = _playOut;
            nativeOut = _nativePlayOut;
            reader = _playReader;
            _playOut = null;
            _nativePlayOut = null;
            _playReader = null;
            _playingGenerated = false;
            _playingVoiceRef = false;
        }

        if (nativeOut != null)
        {
            try { nativeOut.Dispose(); } catch { }
        }
        if (output != null)
        {
            try { output.Stop(); } catch { }
            try { output.Dispose(); } catch { }
        }
        if (reader != null)
        {
            try { reader.Dispose(); } catch { }
        }
    }

    private void StopPlayback()
    {
        ReleasePlaybackResources();

        _previewVoiceBtn.Text = "Preview";
        _previewVoiceBtn.Icon = RecordIcons.Play;
        _playBtn.Text = "Play";
        _playBtn.Icon = RecordIcons.Play;
        if (!_generating)
            _timer.Stop();
    }

    private void TickUi()
    {
        if (_generating && _genWatch != null)
            _busyClock.Text = $"Elapsed: {_genWatch.Elapsed.TotalSeconds:0.0} s";

        lock (_playGate)
        {
            if (_playingGenerated && _playReader != null && _playReader.WaveFormat.BlockAlign > 0)
            {
                long frame = _playReader.Position / _playReader.WaveFormat.BlockAlign;
                _wave.Playhead = frame;
                _wave.Refresh();
                UpdateTimeLabel(frame);
            }
        }
    }

    private async Task ImportGeneratedAsync(bool placeOnTimeline)
    {
        if (_generatedWavPath == null || !File.Exists(_generatedWavPath))
            return;

        StopPlayback();
        SetBusyUi(true, placeOnTimeline ? "Adding speech to timeline..." : "Importing speech to assets...");

        try
        {
            string destFolder = AiPanelUi.ProjectSubfolder("TTS");
            Directory.CreateDirectory(destFolder);
            string destWav = AiPanelUi.UniqueWavPath(destFolder, _nameBox.Text ?? "TTS Voice");
            File.Copy(_generatedWavPath, destWav, overwrite: false);

            AssetsResult result = await AssetCore.Instance.LoadMediaAsync([destWav]);
            AudioAsset? imported = result.Audios.FirstOrDefault();
            if (imported == null)
            {
                SetStatus("Speech WAV was saved, but import failed.", isError: true);
                return;
            }

            if (placeOnTimeline)
                AssetPlacement.PlaceAtPlayhead([imported]);

            DiscardGenerated();
            SetStatus(
                placeOnTimeline
                    ? $"Added \"{imported.Name}\" to assets and placed at playhead."
                    : $"Added \"{imported.Name}\" to project assets.",
                isError: false,
                isSuccess: true);
        }
        catch (Exception ex)
        {
            SetStatus("Could not import speech: " + ex.Message, isError: true);
        }
        finally
        {
            SetBusyUi(false, null);
        }
    }

    private void DiscardGenerated()
    {
        StopPlayback();
        DeleteTempFile();
        _wave.Clear();
        _reviewCard.IsVisible = false;
        _generatedFrames = 0;
        _generatedRate = 0;
    }

    private void DeleteTempFile()
    {
        string? p = _generatedWavPath;
        _generatedWavPath = null;
        if (!string.IsNullOrEmpty(p) && File.Exists(p))
        {
            try { File.Delete(p); } catch { }
        }
    }

    private static string SuggestClipName(string script)
    {
        string cleaned = Regex.Replace(script, @"[^\w\s-]+", " ").Trim();
        string[] words = cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string prefix = words.Length == 0 ? "TTS Voice" : string.Join(' ', words.Take(5));
        return prefix.Length > 40 ? prefix[..40].Trim() : prefix;
    }
}
