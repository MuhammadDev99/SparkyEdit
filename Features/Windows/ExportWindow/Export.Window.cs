namespace SparkyEdit.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// The export window: renders the active timeline (or the part between an In and an Out point) to a video file, an audio file, a folder of PNG images, or the
/// audio clips to WAV files. Modal while it is open, so the timeline cannot change under a running export. The range starts as the timeline's
/// work area (the I / O points) or, when there is none, the whole timeline; both ends can be typed. The right side always shows what the export will
/// make (picture size, encoder, estimated size). The choices are remembered between sessions (<see cref="ExportPrefs"/>). The work happens in <see cref="ExportJob"/> and <see cref="AudioRangeExport"/>.
/// </summary>
public sealed partial class ExportWindow : ISingleton<ExportWindow>
{
    public static ExportWindow Instance { get; } = new();

    private Window? _window;
    private CancellationTokenSource? _cts;
    private bool _closeWhenDone;

    private ExportPrefs _p = new();
    private ExportMode _mode = ExportMode.Video;
    private string _audioBase = AudioBatchExport.DefaultBaseName;

    private ExportWindow() { }

    public bool IsOpen => _window != null;

    /// <summary>Opens the window set up to export the selected audio clips (or all of them when none is selected) as separate WAV files.</summary>
    public void ShowAudioClips() => Open(ExportMode.AudioClips);

    /// <summary>Opens the window set up to export the active timeline (or its In / Out work area) as a single mixed audio file.</summary>
    public void ShowAudio() => Open(ExportMode.Audio);

    public void Show() => Open(ExportMode.Video);

    private void Open(ExportMode mode)
    {
        if (_window != null)
        {
            _window.Activate();
            return;
        }

        Timeline? timeline = TimelineContext.Instance.ActiveTimeline;
        if (timeline == null)
        {
            Toast(NotificationType.Information, "Open a project first.");
            return;
        }
        if (ExportJob.IsRunning)
            return;

        _mode = mode;
        _p = SettingsStore.Instance.Current.Export ?? new ExportPrefs();

        Window window = Build(timeline);
        _window = window;
        window.Closed += (_, _) =>
        {
            _cts?.Dispose();
            _cts = null;
            _closeWhenDone = false;
            _window = null;
        };

        Window? owner = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (owner != null)
            _ = window.ShowDialog(owner);
        else
            window.Show();
    }

    /// <summary>Changes the remembered choices and saves them with the settings.</summary>
    private void Remember(Func<ExportPrefs, ExportPrefs> change)
    {
        _p = change(_p);
        ExportPrefs now = _p;
        SettingsStore.Instance.Update(s => s with { Export = now });
    }

    // =====================================================================
    // View
    // =====================================================================

    private Window Build(Timeline timeline)
    {
        double fps = timeline.FrameRate.ToFps();
        int duration = TimelineEditor.Timeline.GetDuration(timeline);
        int startFrame = timeline.WorkAreaIn ?? 0;
        int endFrame = timeline.WorkAreaOut ?? duration;
        if (endFrame <= startFrame)
        {
            startFrame = 0;
            endFrame = duration;
        }
        (int canvasW, int canvasH) = ExportJob.CanvasSize(timeline.Width, timeline.Height);
        bool hasWorkArea = timeline.WorkAreaIn.HasValue && timeline.WorkAreaOut.HasValue;
        bool hasText = TimelineEditor.Clips.GetAll(timeline).Any(c => c.Type == ClipType.Text);
        bool busy = false;
        string baseName = SafeFileName(string.IsNullOrWhiteSpace(timeline.Name) ? "Export" : timeline.Name);

        // ---- range ----
        var inBox = Field(new TextBox { Width = 130, Text = startFrame.ToString(CultureInfo.InvariantCulture) });
        var outBox = Field(new TextBox { Width = 130, Text = endFrame.ToString(CultureInfo.InvariantCulture) });
        var inInfo = Muted(string.Empty);
        var outInfo = Muted(string.Empty);
        var durationText = new TextBlock { FontSize = 14, Foreground = ThemeColors.Neutral[14], TextWrapping = TextWrapping.Wrap };

        var rangeBar = new RangeBar((int)Math.Max(1, Math.Round(fps)), f => Describe(f, fps));
        var barScale = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        AddCell(barScale, Muted(Clock(0)), 0, 0);
        AddCell(barScale, Muted(Clock(duration / fps) + " (whole timeline)"), 1, 0);

        // ---- format ----
        var formatCards = default(Control)!;
        var codecDescription = Muted(string.Empty);
        var qualityDescription = Muted(string.Empty);
        var qualityRow = default(StackPanel)!;
        var resolutionRow = default(StackPanel)!;
        var hardwareBox = new ToggleRow("Use the GPU encoder when available (checking...)") { IsChecked = _p.UseHardware };
        var proxyBox = new ToggleRow("Use proxy files when available (faster decode, lower quality)") { IsChecked = _p.UseProxies };
        var tenBitBox = new ToggleRow("10-bit colour") { IsChecked = _p.TenBit };
        var revealBox = new ToggleRow("Show the file in its folder when finished") { IsChecked = _p.RevealWhenDone };
        var hardwareSetting = default(StackPanel)!;
        var tenBitSetting = default(StackPanel)!;
        var preserveAlphaBox = new ToggleRow("Keep transparent background (VP9 yuva420p)") { IsChecked = _p.PreserveAlpha };
        var preserveAlphaSetting = default(StackPanel)!;
        var crfBox = Field(new TextBox
        {
            Text = _p.CustomCrf?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            PlaceholderText = "Auto",
            Width = 140,
            HorizontalAlignment = HorizontalAlignment.Left,
        });
        var crfSetting = default(StackPanel)!;
        // the target bitrate slider of the quality choice: always there; High / Medium / Low move it to a preset, moving it by hand is "Custom"
        var bitrateSlider = new Slider
        {
            Minimum = 0.5,
            Maximum = 50,
            TickFrequency = 0.1,
            IsSnapToTickEnabled = true,
            SmallChange = 0.5,
            LargeChange = 5,
            Width = 380,
            MinHeight = 32,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        SettingsWindow.UseHandCursor(bitrateSlider);
        SettingsWindow.ApplySliderLook(bitrateSlider);
        var bitrateText = new TextBlock { FontSize = 14, FontWeight = FontWeight.Medium, Foreground = ThemeColors.Neutral[14], HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var bitratePill = new Border
        {
            MinWidth = 110,
            Padding = new Thickness(14, 7),
            CornerRadius = new CornerRadius(UiLook.SmallRadius),
            Background = ThemeColors.Neutral[3],
            BorderBrush = ThemeColors.Neutral[5],
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = bitrateText,
        };
        bool syncingSlider = false; // moving the slider from the code (a preset) must not turn the quality into Custom
        bool sliderHeld = false;
        var hwState = new Dictionary<ExportCodec, bool>(); // a codec is in here once its GPU encoder was probed (true = works)
        var hwProbing = new HashSet<ExportCodec>();

        // ---- audio ----
        var audioBox = new ToggleRow("Include the audio") { IsChecked = _p.IncludeAudio };
        var audioCodecRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
        Control audioCodecPill = default!;
        var audioBitrateRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
        Control audioBitratePill = default!;
        var audioSection = default(StackPanel)!;

        // ---- subtitles ----
        Control subtitlePill = default!;

        // ---- output file ----
        string folder = _p.VideoFolder is { Length: > 0 } f && Directory.Exists(f) ? f : SparkyPaths.DefaultVideoExportRoot;
        var pathBox = Field(new TextBox { Text = FreeName(WithFormat(Path.Combine(folder, baseName), _p.Codec), _p.Codec) });
        var browse = new Button { Content = "Browse...", FontSize = 14, Padding = new Thickness(16, 8) };
        TextBlock pathLabel = default!;

        // ---- summary (right side) ----
        var summaryGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 12, RowSpacing = 8 };
        TextBlock sumFile = SummaryRow(summaryGrid, "File", 0);
        TextBlock sumFormat = SummaryRow(summaryGrid, "Format", 1);
        TextBlock sumPicture = SummaryRow(summaryGrid, "Picture", 2, out TextBlock sumPictureKey);
        TextBlock sumLength = SummaryRow(summaryGrid, "Length", 3);
        TextBlock sumAudio = SummaryRow(summaryGrid, "Audio", 4);
        TextBlock sumEncoder = SummaryRow(summaryGrid, "Encoder", 5, out TextBlock sumEncoderKey);
        TextBlock sumSubtitles = SummaryRow(summaryGrid, "Subtitles", 6, out TextBlock sumSubtitlesKey);
        var sumSize = new TextBlock { FontSize = 26, FontWeight = FontWeight.SemiBold, Foreground = ThemeColors.Primary[10] };
        var sumSizeNote = Muted("Estimated size. Busy footage makes files bigger, simple footage smaller.");
        var sumWarning = new TextBlock { FontSize = 13, Foreground = ThemeColors.Warning[8], TextWrapping = TextWrapping.Wrap, IsVisible = false };

        // ---- audio range (single mixed audio file) ----
        var audioFormatDescription = Muted(string.Empty);
        Control audioRangeBitratePill = default!;
        var audioRangeBitrateSetting = default(StackPanel)!;
        string audioFolder = _p.AudioFolder is { Length: > 0 } af && Directory.Exists(af) ? af : SparkyPaths.DefaultAudioExportRoot;
        var audioRangePathBox = Field(new TextBox { Text = FreeAudioName(WithAudioFormat(Path.Combine(audioFolder, baseName), _p.AudioFormat), _p.AudioFormat) });
        var audioRangeBrowse = new Button { Content = "Browse...", FontSize = 14, Padding = new Thickness(16, 8) };
        var audioRevealBox = new ToggleRow("Show the file in its folder when finished") { IsChecked = _p.RevealWhenDone };

        // ---- audio clips (batch export) ----
        List<Clip> allAudio = AudioBatchExport.OnlyAudio(timeline, TimelineEditor.Clips.GetAll(timeline));
        List<Clip> selectedAudio = AudioBatchExport.OnlyAudio(timeline, TimelineEditor.Clips.GetSelected());
        bool useAllAudio = selectedAudio.Count == 0; // the selected clips when there are some, else every audio clip

        List<Clip> AudioSource() => useAllAudio ? allAudio : selectedAudio;

        var audioInfo = Muted(string.Empty);
        var audioNameBox = Field(new TextBox { Width = 260, Text = _audioBase, PlaceholderText = AudioBatchExport.DefaultBaseName });
        var audioFolderBox = Field(new TextBox { Text = audioFolder });
        var audioBrowse = new Button { Content = "Browse...", FontSize = 14, Padding = new Thickness(16, 8) };

        // ---- progress + buttons ----
        var progress = new ProgressBar { Minimum = 0, Maximum = 1, Height = 8 };
        var status = new TextBlock { FontSize = 14, Foreground = ThemeColors.Neutral[13], TextWrapping = TextWrapping.Wrap };
        var progressCard = new StackPanel { Spacing = 8, IsVisible = false, Children = { progress, status } };
        var exportButton = new Button { Content = "Export", FontSize = 14, Padding = new Thickness(28, 8), HorizontalAlignment = HorizontalAlignment.Right };
        exportButton.Classes.Add("accent");
        var addQueueButton = new Button { Content = "Add to Queue", FontSize = 14, Padding = new Thickness(20, 8), HorizontalAlignment = HorizontalAlignment.Right };
        var closeButton = new Button { Content = "Close", FontSize = 14, Padding = new Thickness(20, 8), HorizontalAlignment = HorizontalAlignment.Right };
        var showButton = new Button { Content = "Show in folder", FontSize = 14, Padding = new Thickness(16, 8), IsVisible = false, HorizontalAlignment = HorizontalAlignment.Left };
        var openButton = new Button { Content = "Open file", FontSize = 14, Padding = new Thickness(16, 8), IsVisible = false, HorizontalAlignment = HorizontalAlignment.Left };
        string? lastExported = null;

        var window = new Window
        {
            Title = "Export",
            // Same content scale as the settings window; it can be resized and the page scrolls
            Width = Math.Round(980 * UiLook.StartWindowScale),
            Height = Math.Round(680 * UiLook.StartWindowScale),
            MinWidth = Math.Round(720 * UiLook.StartWindowScale),
            MinHeight = Math.Round(440 * UiLook.StartWindowScale),
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = ThemeColors.Neutral[0],
        };

        // ---- the settings the controls stand for ----

        bool Sequence() => _p.Codec == ExportCodec.PngSequence;

        // Only the Custom quality sets a bitrate; the presets keep the encoder's own quality setting (the slider just shows about what they give)
        int? TargetBitrateKbps() =>
            ExportFormats.HasQuality(_p.Codec) && _p.Quality == ExportQuality.Custom && _p.BitrateKbps > 0 ? _p.BitrateKbps : null;

        ExportSettings MakeSettings(string path, int s, int e) => new()
        {
            OutputPath = path,
            StartFrame = s,
            EndFrame = e,
            Codec = _p.Codec,
            Quality = _p.Quality,
            IncludeAudio = _p.IncludeAudio && ExportFormats.HasAudio(_p.Codec),
            UseHardware = _p.UseHardware,
            UseProxies = _p.UseProxies,
            CustomCrf = ExportFormats.HasQuality(_p.Codec) && _p.CustomCrf is >= 0 and <= 51 ? _p.CustomCrf : null,
            CustomBitrateKbps = TargetBitrateKbps(),
            AudioCodec = _p.AudioCodec,
            AudioBitrateKbps = _p.AudioBitrateKbps,
            ColorDepth = _p.TenBit && ExportFormats.HasTenBit(_p.Codec) ? ExportColorDepth.Bit10 : ExportColorDepth.Bit8,
            OutputShortSide = _p.ShortSide > 0 ? _p.ShortSide : null,
            Subtitles = hasText ? _p.Subtitles : ExportSubtitles.None,
            PreserveAlpha = _p.PreserveAlpha && _p.Codec == ExportCodec.VP9,
        };

        bool TryRange(out int start, out int end)
        {
            end = 0;
            return TryParseTime(inBox.Text ?? string.Empty, fps, out start) && TryParseTime(outBox.Text ?? string.Empty, fps, out end);
        }

        // ---- refreshing ----

        void RefreshSummary()
        {
            bool ok = TryRange(out int s, out int e) && e > s;
            if (!ok)
            {
                s = startFrame;
                e = endFrame;
            }
            bool audioRange = _mode == ExportMode.Audio;
            sumPicture.IsVisible = !audioRange;
            sumPictureKey.IsVisible = !audioRange;
            sumEncoder.IsVisible = !audioRange;
            sumEncoderKey.IsVisible = !audioRange;

            if (audioRange)
            {
                string audioPath = (audioRangePathBox.Text ?? string.Empty).Trim().Trim('"');
                ExportAudioFormat afmt = _p.AudioFormat;
                sumFile.Text = audioPath.Length == 0 ? "-" : Path.GetFileName(Path.TrimEndingDirectorySeparator(audioPath));
                sumFormat.Text = ExportAudioFormats.Label(afmt);
                sumLength.Text = ok ? $"{Clock((e - s) / fps)}  ({e - s:N0} frames)" : "-";
                sumAudio.Text = ExportAudioFormats.SummaryDetail(afmt, _p.AudioBitrateKbps);
                sumSubtitles.IsVisible = false;
                sumSubtitlesKey.IsVisible = false;

                long audioBytes = ok ? ExportAudioFormats.EstimateBytes(afmt, e - s, fps, _p.AudioBitrateKbps) : 0;
                sumSize.Text = ok ? "about " + ExportFormats.FormatBytes(audioBytes) : "-";
                sumSizeNote.Text = "48 kHz stereo mix of all enabled audio tracks in the selected range.";

                sumWarning.IsVisible = false;
                if (ok && audioPath.Length > 0 && FreeSpace(audioPath) is { } audioFree && audioBytes > audioFree * 0.95)
                {
                    sumWarning.Text = $"Only {ExportFormats.FormatBytes(audioFree)} is free on that drive, the export needs about {ExportFormats.FormatBytes(audioBytes)}.";
                    sumWarning.IsVisible = true;
                }
                else if (e > duration + 1)
                {
                    sumWarning.Text = "The Out point is after the last clip: the extra time is exported as silence.";
                    sumWarning.IsVisible = true;
                }
                return;
            }

            string path = (pathBox.Text ?? string.Empty).Trim().Trim('"');
            ExportSettings settings = MakeSettings(path, s, e);
            ExportCodec codec = settings.Codec;
            (int w, int h) = ExportFormats.OutputSize(settings, canvasW, canvasH);

            sumFile.Text = path.Length == 0 ? "-" : Path.GetFileName(Path.TrimEndingDirectorySeparator(path)) + (Sequence() ? "  (folder)" : string.Empty);
            sumFormat.Text = ExportFormats.Label(codec)
                + (ExportFormats.HasQuality(codec) && settings.CustomBitrateKbps is null ? "  -  " + settings.Quality + " quality" : string.Empty)
                + (settings.CustomBitrateKbps is { } kbps ? $"  -  {kbps / 1000.0:0.##} Mbps" : string.Empty)
                + (settings.ColorDepth == ExportColorDepth.Bit10 ? "  -  10-bit" : string.Empty);
            bool scaled = settings.OutputShortSide is not null && (w, h) != ExportFormats.OutputSize(settings with { OutputShortSide = null }, canvasW, canvasH);
            sumPicture.Text = $"{w} x {h}, {ExportFormats.FrameRateText(fps)} fps" + (scaled ? string.Empty : "  (project size)");
            sumLength.Text = ok ? $"{Clock((e - s) / fps)}  ({e - s:N0} frames)" : "-";

            if (!settings.IncludeAudio)
            {
                sumAudio.Text = ExportFormats.HasAudio(codec) ? "None" : "Not in image sequences";
            }
            else
            {
                sumAudio.Text = ExportFormats.EffectiveAudio(settings) switch
                {
                    ExportAudioCodec.Pcm24 => "PCM 24-bit, uncompressed",
                    ExportAudioCodec.Flac => "FLAC, lossless",
                    ExportAudioCodec.Opus => $"Opus, {settings.AudioBitrateKbps} kbps",
                    _ => $"AAC, {settings.AudioBitrateKbps} kbps",
                };
            }

            if (!ExportFormats.HasHardware(codec))
                sumEncoder.Text = Sequence() ? "PNG (lossless)" : "CPU";
            else if (!_p.UseHardware)
                sumEncoder.Text = "CPU";
            else if (hwState.TryGetValue(codec, out bool works))
                sumEncoder.Text = works && ExportFormats.ProvenHardwareEncoder(codec) is { } enc ? "GPU - " + ExportFormats.HardwareLabel(enc) : "CPU (no GPU encoder found)";
            else
                sumEncoder.Text = "Checking the GPU encoder...";

            if (_p.UseProxies)
                sumEncoder.Text += " (proxies)";

            sumSubtitles.Text = settings.Subtitles switch
            {
                ExportSubtitles.Srt => "Saved next to it as .srt",
                ExportSubtitles.Vtt => "Saved next to it as .vtt",
                _ => "None",
            };
            sumSubtitles.IsVisible = hasText;
            sumSubtitlesKey.IsVisible = hasText;
            Grid.SetRow(sumSubtitles, 6);

            long bytes = ok ? ExportFormats.EstimateBytes(settings, canvasW, canvasH, fps) : 0;
            sumSize.Text = ok ? "about " + ExportFormats.FormatBytes(bytes) : "-";
            sumSizeNote.Text = "Estimated size. Busy footage makes files bigger, simple footage smaller.";

            sumWarning.IsVisible = false;
            if (ok && path.Length > 0 && FreeSpace(path) is { } free && bytes > free * 0.95)
            {
                sumWarning.Text = $"Only {ExportFormats.FormatBytes(free)} is free on that drive, the export needs about {ExportFormats.FormatBytes(bytes)}.";
                sumWarning.IsVisible = true;
            }
            else if (e > duration + 1)
            {
                sumWarning.Text = "The Out point is after the last clip: those frames are exported as black.";
                sumWarning.IsVisible = true;
            }
        }

        void RefreshRange()
        {
            bool ok = TryRange(out int s, out int e);
            bool inOk = TryParseTime(inBox.Text ?? string.Empty, fps, out int sOnly);
            bool outOk = TryParseTime(outBox.Text ?? string.Empty, fps, out int eOnly);
            inInfo.Text = inOk ? Describe(sOnly, fps) : "not a time";
            outInfo.Text = outOk ? Describe(eOnly, fps) : "not a time";
            if (!ok)
                durationText.Text = "Enter the In and Out points as a frame number, seconds (12.5s) or a time (0:12.5).";
            else if (e <= s)
                durationText.Text = "The Out point has to be after the In point.";
            else
                durationText.Text = $"Exports {e - s:N0} frames, {(e - s) / fps:0.00} seconds.";
            bool valid = ok && e > s;
            durationText.Foreground = valid ? ThemeColors.Neutral[14] : ThemeColors.Warning[8];

            double total = Math.Max(1, Math.Max(duration, valid ? e : 0));
            rangeBar.Set(total, s, e, valid);
            exportButton.IsEnabled = !busy && (_mode == ExportMode.AudioClips || valid);
            addQueueButton.IsEnabled = !busy && _mode == ExportMode.Video && valid;
            RefreshSummary();
        }

        string BitrateText(int kbps) => (kbps / 1000.0).ToString("0.#", CultureInfo.InvariantCulture) + " Mbps";

        /// <summary>Puts the slider where the chosen quality is: a preset's usual bitrate, or the custom value.</summary>
        void SyncSlider()
        {
            ExportSettings now = MakeSettings(string.Empty, startFrame, endFrame);
            int high = ExportFormats.PresetBitrateKbps(now, ExportQuality.High, canvasW, canvasH, fps);
            int kbps = _p.Quality == ExportQuality.Custom && _p.BitrateKbps > 0 ? _p.BitrateKbps : ExportFormats.PresetBitrateKbps(now, _p.Quality, canvasW, canvasH, fps);
            kbps = Math.Max(500, kbps);

            syncingSlider = true;
            bitrateSlider.Maximum = Math.Max(Math.Ceiling(high * 2 / 10000.0) * 10, Math.Max(20, Math.Ceiling(kbps / 10000.0) * 10));
            bitrateSlider.Value = Math.Clamp(kbps / 1000.0, bitrateSlider.Minimum, bitrateSlider.Maximum);
            bitrateText.Text = BitrateText(kbps);
            syncingSlider = false;
        }

        void RefreshFormat()
        {
            ExportCodec codec = _p.Codec;
            codecDescription.Text = ExportFormats.Describe(codec);
            qualityRow.IsVisible = ExportFormats.HasQuality(codec);
            SyncSlider();
            qualityDescription.Text = _p.Quality switch
            {
                ExportQuality.High => "Looks the same as the original. Biggest file.",
                ExportQuality.Medium => "A good balance for sharing online.",
                ExportQuality.Custom => "Your own target bitrate: how much data each second of video gets.",
                _ => "Smallest file. Compression can be visible in busy scenes.",
            };
            audioSection.IsVisible = ExportFormats.HasAudio(codec);
            audioCodecRow.IsVisible = _p.IncludeAudio && ExportFormats.HasAudio(codec);
            ExportAudioCodec effAudio = ExportFormats.EffectiveAudio(MakeSettings(string.Empty, startFrame, endFrame));
            audioBitrateRow.IsVisible = _p.IncludeAudio && ExportFormats.HasAudio(codec) && effAudio is ExportAudioCodec.Aac or ExportAudioCodec.Opus;
            tenBitSetting.IsVisible = ExportFormats.HasTenBit(codec);
            preserveAlphaSetting.IsVisible = codec == ExportCodec.VP9;
            crfSetting.IsVisible = ExportFormats.HasQuality(codec);
            pathLabel.Text = Sequence() ? "Save into the folder" : "Save as";
            browse.Content = Sequence() ? "Choose folder..." : "Browse...";

            hardwareSetting.IsVisible = ExportFormats.HasHardware(codec);
            if (hwState.TryGetValue(codec, out bool works))
            {
                string? enc = ExportFormats.ProvenHardwareEncoder(codec);
                string reason = HardwareEncoders.ShortReason(codec);
                hardwareBox.Text = works && enc != null
                    ? $"Use the GPU encoder ({ExportFormats.HardwareLabel(enc)}), much faster"
                    : "No GPU encoder could be used, the CPU encodes" + (reason.Length > 0 ? ": " + reason : string.Empty);
                hardwareBox.IsEnabled = !busy && works;
                Avalonia.Controls.ToolTip.SetTip(hardwareBox, HardwareEncoders.Report(codec) is { Length: > 0 } detail ? detail : null);
            }
            else
            {
                hardwareBox.Text = "Use the GPU encoder when available (checking...)";
                hardwareBox.IsEnabled = !busy;
            }

            string current = pathBox.Text ?? string.Empty;
            if (current.Length > 0)
                pathBox.Text = WithFormat(current, codec);
            RefreshSummary();
        }

        async Task ProbeHardwareAsync(ExportCodec codec)
        {
            if (!ExportFormats.HasHardware(codec) || hwState.ContainsKey(codec) || !hwProbing.Add(codec))
                return;
            bool works;
            try
            {
                works = await ExportFormats.HardwareAvailableAsync(codec, CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                works = false;
            }
            hwState[codec] = works;
            if (_window == window)
                RefreshFormat();
        }

        void ChooseCodec(ExportCodec codec)
        {
            Remember(p => p with { Codec = codec });
            RefreshFormat();
            _ = ProbeHardwareAsync(codec);
        }

        // ---- wiring: range ----
        inBox.TextChanged += (_, _) => RefreshRange();
        outBox.TextChanged += (_, _) => RefreshRange();

        Button RangeButton(string text, string tip, Func<(int, int)> get)
        {
            var b = new Button { Content = text, FontSize = 14, Padding = new Thickness(16, 8) };
            ToolTip.SetTip(b, tip);
            b.Click += (_, _) =>
            {
                (int s, int e) = get();
                inBox.Text = s.ToString(CultureInfo.InvariantCulture);
                outBox.Text = e.ToString(CultureInfo.InvariantCulture);
            };
            return b;
        }

        Button workAreaButton = RangeButton("Work area", "The In / Out points set on the timeline (I and O)", () =>
            timeline.WorkAreaIn is int a && timeline.WorkAreaOut is int b && b > a ? (a, b) : (0, duration));
        Button wholeButton = RangeButton("Whole timeline", "From the start to the end of the last clip", () => (0, duration));
        Button playheadButton = RangeButton("Playhead to end", "From the playhead to the end of the last clip", () => (Math.Min(timeline.PlayheadPosition, Math.Max(0, duration - 1)), duration));

        var rangeGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*"),
            RowDefinitions = new RowDefinitions("Auto,Auto"),
            ColumnSpacing = 12,
            RowSpacing = 10,
        };
        AddCell(rangeGrid, Label("In"), 0, 0);
        AddCell(rangeGrid, inBox, 1, 0);
        AddCell(rangeGrid, inInfo, 2, 0);
        AddCell(rangeGrid, Label("Out"), 0, 1);
        AddCell(rangeGrid, outBox, 1, 1);
        AddCell(rangeGrid, outInfo, 2, 1);
        var rangeButtons = new WrapPanel { Orientation = Orientation.Horizontal, Children = { workAreaButton, wholeButton, playheadButton } };
        foreach (Button rb in new[] { workAreaButton, wholeButton, playheadButton })
            rb.Margin = new Thickness(0, 0, 8, 8);

        rangeBar.RangeChanged += (s, e) =>
        {
            inBox.Text = s.ToString(CultureInfo.InvariantCulture);
            outBox.Text = e.ToString(CultureInfo.InvariantCulture);
        };

        // ---- wiring: format ----
        formatCards = CardChoice<ExportCodec>(
            [
                (ExportCodec.H264, "H.264", "MP4, plays everywhere"),
                (ExportCodec.H265, "H.265", "MP4, smaller files"),
                (ExportCodec.ProRes, "ProRes", "MOV, for editing"),
                (ExportCodec.VP9, "VP9", "WebM, for the web"),
                (ExportCodec.PngSequence, "PNG", "Folder of lossless images"),
            ],
            () => _p.Codec,
            ChooseCodec);

        Control qualityChoice = Pill<ExportQuality>(
            [(ExportQuality.High, "High"), (ExportQuality.Medium, "Medium"), (ExportQuality.Low, "Low"), (ExportQuality.Custom, "Custom")],
            () => _p.Quality,
            value =>
            {
                // Custom starts from where the slider is now
                int shown = (int)Math.Round(bitrateSlider.Value * 1000);
                Remember(p => value == ExportQuality.Custom ? p with { Quality = value, BitrateKbps = shown } : p with { Quality = value });
                RefreshFormat();
            });

        void SliderCommitted()
        {
            if (!sliderHeld)
                return;
            sliderHeld = false;
            Remember(p => p); // the value was kept in _p while dragging; this saves it
        }

        bitrateSlider.ValueChanged += (_, _) =>
        {
            if (syncingSlider)
                return;
            int kbps = (int)Math.Round(bitrateSlider.Value * 1000);
            bitrateText.Text = BitrateText(kbps);
            _p = _p with { Quality = ExportQuality.Custom, BitrateKbps = kbps };
            if (qualityChoice.Tag is Action repaint)
                repaint();
            qualityDescription.Text = "Your own target bitrate: how much data each second of video gets.";
            RefreshSummary();
            if (!sliderHeld)
                Remember(p => p); // keys and clicks save at once
        };
        bitrateSlider.AddHandler(InputElement.PointerPressedEvent, (_, _) => sliderHeld = true, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        bitrateSlider.AddHandler(InputElement.PointerReleasedEvent, (_, _) => SliderCommitted(), Avalonia.Interactivity.RoutingStrategies.Bubble | Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        bitrateSlider.AddHandler(InputElement.PointerCaptureLostEvent, (_, _) => SliderCommitted(), Avalonia.Interactivity.RoutingStrategies.Bubble | Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);

        qualityRow = Setting(
            "Quality",
            "Pick a preset, or drag the slider to set your own target bitrate (Custom). Higher quality makes a bigger file.",
            new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    qualityChoice,
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 18, FlowDirection = FlowDirection.LeftToRight, Children = { bitrateSlider, bitratePill } },
                    qualityDescription,
                },
            });

        // sizes the project can be scaled down to (never up: nothing is gained)
        var sides = new List<(int Side, string Label)> { (0, "Project") };
        foreach (int side in new[] { 2160, 1440, 1080, 720, 480 })
        {
            if (side < Math.Min(canvasW, canvasH))
                sides.Add((side, side + "p"));
        }
        if (!sides.Any(x => x.Side == _p.ShortSide))
            Remember(p => p with { ShortSide = 0 });
        Control resolutionChoice = Pill<int>(
            sides.Select(x => (x.Side, x.Label)).ToArray(),
            () => _p.ShortSide,
            value =>
            {
                Remember(p => p with { ShortSide = value });
                SyncSlider();
                RefreshSummary();
            },
            minWidth: 74);
        resolutionRow = Setting("Size", $"The project is {canvasW} x {canvasH}. A smaller size makes a smaller file; the picture is never scaled up.", resolutionChoice);

        hardwareBox.IsCheckedChanged += (_, _) =>
        {
            Remember(p => p with { UseHardware = hardwareBox.IsChecked == true });
            RefreshSummary();
        };
        proxyBox.IsCheckedChanged += (_, _) =>
        {
            Remember(p => p with { UseProxies = proxyBox.IsChecked == true });
            RefreshSummary();
        };
        tenBitBox.IsCheckedChanged += (_, _) =>
        {
            Remember(p => p with { TenBit = tenBitBox.IsChecked == true });
            SyncSlider();
            RefreshSummary();
        };
        preserveAlphaBox.IsCheckedChanged += (_, _) =>
        {
            Remember(p => p with { PreserveAlpha = preserveAlphaBox.IsChecked == true });
            RefreshSummary();
        };
        crfBox.TextChanged += (_, _) =>
        {
            string raw = (crfBox.Text ?? string.Empty).Trim();
            int? parsed = null;
            if (raw.Length > 0 && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) && v is >= 0 and <= 51)
                parsed = v;
            else if (raw.Length > 0)
                return;
            Remember(p => p with { CustomCrf = parsed });
            RefreshSummary();
        };
        bool syncingReveal = false;
        revealBox.IsCheckedChanged += (_, _) =>
        {
            if (syncingReveal)
                return;
            bool val = revealBox.IsChecked == true;
            syncingReveal = true;
            audioRevealBox.IsChecked = val;
            syncingReveal = false;
            Remember(p => p with { RevealWhenDone = val });
        };
        audioRevealBox.IsCheckedChanged += (_, _) =>
        {
            if (syncingReveal)
                return;
            bool val = audioRevealBox.IsChecked == true;
            syncingReveal = true;
            revealBox.IsChecked = val;
            syncingReveal = false;
            Remember(p => p with { RevealWhenDone = val });
        };

        // ---- wiring: audio ----
        audioBox.IsCheckedChanged += (_, _) =>
        {
            Remember(p => p with { IncludeAudio = audioBox.IsChecked == true });
            RefreshFormat();
        };
        audioCodecPill = Pill<ExportAudioCodec>(
            [
                (ExportAudioCodec.Default, "Auto"),
                (ExportAudioCodec.Aac, "AAC"),
                (ExportAudioCodec.Pcm24, "PCM 24"),
                (ExportAudioCodec.Flac, "FLAC"),
                (ExportAudioCodec.Opus, "Opus"),
            ],
            () => _p.AudioCodec,
            value =>
            {
                Remember(p => p with { AudioCodec = value });
                RefreshFormat();
            },
            minWidth: 68);
        audioCodecRow.Children.Add(Label("Audio codec"));
        audioCodecRow.Children.Add(audioCodecPill);
        audioBitratePill = Pill<int>(
            [(128, "128 kbps"), (192, "192 kbps"), (256, "256 kbps"), (320, "320 kbps")],
            () => _p.AudioBitrateKbps,
            value =>
            {
                Remember(p => p with { AudioBitrateKbps = value });
                if (audioRangeBitratePill?.Tag is Action repaintAudio)
                    repaintAudio();
                RefreshSummary();
            },
            minWidth: 84);
        audioBitrateRow.Children.Add(Label("Audio quality"));
        audioBitrateRow.Children.Add(audioBitratePill);
        audioSection = Setting("Audio", "Keep the sound of the timeline in the file.", new StackPanel { Spacing = 10, Children = { audioBox, audioCodecRow, audioBitrateRow } });

        // ---- wiring: subtitles ----
        subtitlePill = Pill<ExportSubtitles>(
            [(ExportSubtitles.None, "None"), (ExportSubtitles.Srt, ".srt file"), (ExportSubtitles.Vtt, ".vtt file")],
            () => _p.Subtitles,
            value =>
            {
                Remember(p => p with { Subtitles = value });
                RefreshSummary();
            });
        var subtitleSetting = Setting("Subtitles", "Save the text clips as a separate subtitle file next to the video, for players and upload sites. The text is already drawn into the picture either way.", subtitlePill);
        subtitleSetting.IsVisible = hasText;

        // ---- wiring: output file ----
        pathBox.TextChanged += (_, _) => RefreshSummary();
        browse.Click += async (_, _) =>
        {
            if (Sequence())
            {
                var folders = await window.StorageProvider.OpenFolderPickerSafeAsync(new FolderPickerOpenOptions { Title = "Create the image folder in", AllowMultiple = false });
                if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } chosen)
                    pathBox.Text = Path.Combine(chosen, Path.GetFileName(Path.TrimEndingDirectorySeparator(pathBox.Text ?? baseName)) is { Length: > 0 } n ? n : baseName);
                return;
            }

            string ext = ExportFormats.Extension(_p.Codec);
            IStorageFile? file = await window.StorageProvider.SaveFilePickerSafeAsync(new FilePickerSaveOptions
            {
                Title = "Export video",
                SuggestedFileName = Path.GetFileName(pathBox.Text ?? baseName + ext),
                DefaultExtension = ext.TrimStart('.'),
                FileTypeChoices = [new FilePickerFileType(ExportFormats.Label(_p.Codec) + " (" + ext + ")") { Patterns = ["*" + ext] }],
                ShowOverwritePrompt = true,
            });
            if (file?.TryGetLocalPath() is { } picked)
                pathBox.Text = WithFormat(picked, _p.Codec);
        };

        // ---- wiring: audio range mode (single mixed audio file) ----
        void RefreshAudioRangeFormat()
        {
            ExportAudioFormat afmt = _p.AudioFormat;
            audioFormatDescription.Text = ExportAudioFormats.Describe(afmt);
            audioRangeBitrateSetting.IsVisible = ExportAudioFormats.HasBitrate(afmt);
            string current = audioRangePathBox.Text ?? string.Empty;
            if (current.Length > 0)
                audioRangePathBox.Text = WithAudioFormat(current, afmt);
            RefreshSummary();
        }

        Control audioFormatCards = CardChoice<ExportAudioFormat>(
            [
                (ExportAudioFormat.Wav, "WAV", "16-bit PCM, uncompressed"),
                (ExportAudioFormat.Wav24, "WAV 24-bit", "24-bit PCM, uncompressed"),
                (ExportAudioFormat.Mp3, "MP3", "Small, plays everywhere"),
                (ExportAudioFormat.Flac, "FLAC", "Lossless compressed"),
                (ExportAudioFormat.Aac, "AAC", "M4A, compact"),
            ],
            () => _p.AudioFormat,
            value =>
            {
                Remember(p => p with { AudioFormat = value });
                RefreshAudioRangeFormat();
            });

        audioRangeBitratePill = Pill<int>(
            [(128, "128 kbps"), (192, "192 kbps"), (256, "256 kbps"), (320, "320 kbps")],
            () => _p.AudioBitrateKbps,
            value =>
            {
                Remember(p => p with { AudioBitrateKbps = value });
                if (audioBitratePill.Tag is Action repaintVideo)
                    repaintVideo();
                RefreshSummary();
            },
            minWidth: 84);
        audioRangeBitrateSetting = Setting("Audio quality", "Higher bitrate gives cleaner audio and a bigger file.", audioRangeBitratePill);

        audioRangePathBox.TextChanged += (_, _) => RefreshSummary();
        audioRangeBrowse.Click += async (_, _) =>
        {
            string ext = ExportAudioFormats.Extension(_p.AudioFormat);
            IStorageFile? file = await window.StorageProvider.SaveFilePickerSafeAsync(new FilePickerSaveOptions
            {
                Title = "Export audio",
                SuggestedFileName = Path.GetFileName(audioRangePathBox.Text ?? baseName + ext),
                DefaultExtension = ext.TrimStart('.'),
                FileTypeChoices = [new FilePickerFileType(ExportAudioFormats.Label(_p.AudioFormat) + " (" + ext + ")") { Patterns = ["*" + ext] }],
                ShowOverwritePrompt = true,
            });
            if (file?.TryGetLocalPath() is { } picked)
                audioRangePathBox.Text = WithAudioFormat(picked, _p.AudioFormat);
        };

        var audioRangePathRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10 };
        AddCell(audioRangePathRow, audioRangePathBox, 0, 0);
        AddCell(audioRangePathRow, audioRangeBrowse, 1, 0);

        StackPanel audioRangePanel = new()
        {
            Spacing = 30,
            Children =
            {
                Setting(
                    "Format",
                    "Exports the mixed audio of the selected range as one 48 kHz stereo file (speed, reverse, fades and enabled tracks applied).",
                    new StackPanel { Spacing = 4, Children = { audioFormatCards, audioFormatDescription } }),
                audioRangeBitrateSetting,
                Setting("Save as", string.Empty, audioRangePathRow),
                Setting("When it is finished", string.Empty, audioRevealBox),
            },
        };

        // ---- wiring: audio clips mode ----
        Control audioSourceChoice = Pill<bool>(
            [(false, "Selected clips"), (true, "All audio clips")],
            () => useAllAudio,
            value =>
            {
                useAllAudio = value;
                RefreshAudio();
            });

        void RefreshAudio()
        {
            int n = AudioSource().Count;
            string b = AudioBatchExport.CleanBaseName(audioNameBox.Text);
            if (n == 0)
            {
                audioInfo.Text = allAudio.Count == 0
                    ? "This timeline has no audio clips."
                    : "No audio clip is selected. Choose \"All audio clips\", or close this window, select clips on the timeline and open it again.";
                audioInfo.Foreground = ThemeColors.Warning[8];
                return;
            }
            audioInfo.Foreground = ThemeColors.Neutral[10];
            audioInfo.Text = (n switch
            {
                1 => $"1 file: {AudioBatchExport.FileName(b, 1)}",
                2 or 3 => $"{n} files: " + string.Join(", ", Enumerable.Range(1, n).Select(i => AudioBatchExport.FileName(b, i))),
                _ => $"{n} files: {AudioBatchExport.FileName(b, 1)}, {AudioBatchExport.FileName(b, 2)} ... {AudioBatchExport.FileName(b, n)}",
            }) + " Numbered in the order the clips start on the timeline.";
        }

        audioNameBox.TextChanged += (_, _) => RefreshAudio();
        audioBrowse.Click += async (_, _) =>
        {
            var folders = await window.StorageProvider.OpenFolderPickerSafeAsync(new FolderPickerOpenOptions { Title = "Export audio clips to", AllowMultiple = false });
            if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } picked)
                audioFolderBox.Text = picked;
        };

        var audioNameRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { Label("Base name"), audioNameBox } };
        var audioFolderRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10 };
        AddCell(audioFolderRow, audioFolderBox, 0, 0);
        AddCell(audioFolderRow, audioBrowse, 1, 0);

        StackPanel audioPanel = new()
        {
            Spacing = 30,
            Children =
            {
                Setting("Audio clips", "Choose which audio clips become files.", new StackPanel { Spacing = 10, Children = { audioSourceChoice, audioInfo } }),
                Setting(
                    "Save as",
                    "Each clip becomes its own WAV file (16-bit stereo, 48 kHz) with its speed, reverse and fades applied.",
                    new StackPanel { Spacing = 10, Children = { audioNameRow, audioFolderRow } }),
            },
        };

        // ---- layout: a scrolling page of settings (like the settings window) and the summary on the right ----
        var pathRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10 };
        AddCell(pathRow, pathBox, 0, 0);
        AddCell(pathRow, browse, 1, 0);

        StackPanel formatSetting = Setting(
            "Format",
            "The kind of file to make. MP4 plays almost everywhere, ProRes is for further editing, VP9 is for the web and PNG makes a folder of lossless images.",
            new StackPanel { Spacing = 4, Children = { formatCards, codecDescription } });
        StackPanel rangeSetting = Setting(
            "Range",
            "The part of the timeline to export. Drag the two knobs, or type a frame number, seconds (12.5s) or a time (0:12.5).",
            new StackPanel { Spacing = 10, Children = { rangeGrid, rangeBar, barScale, rangeButtons, durationText } });
        StackPanel pathSetting = Setting("Save as", string.Empty, pathRow, out pathLabel);
        hardwareSetting = Setting("GPU encoder", "Encoding on the graphics card is much faster than on the CPU.", hardwareBox);
        StackPanel proxySetting = Setting("Proxies", "Decode proxy files instead of the originals when available. Much faster when video decoding is the bottleneck; clips without a proxy still use their original.", proxyBox);
        tenBitSetting = Setting("10-bit colour", "Less banding in gradients. Needs a player that supports 10-bit video.", tenBitBox);
        preserveAlphaSetting = Setting("Transparency", "Preserve alpha channel in VP9 WebM exports.", preserveAlphaBox);
        crfSetting = Setting("Constant quality (CRF)", "Optional 0-51 override (lower = higher quality). Leave blank to use the Quality preset.", crfBox);
        StackPanel revealSetting = Setting("When it is finished", string.Empty, revealBox);

        StackPanel videoPanel = new()
        {
            Spacing = 30,
            Children =
            {
                formatSetting,
                qualityRow,
                resolutionRow,
                audioSection,
                pathSetting,
                new TextBlock { Text = "Advanced", FontSize = 21, FontWeight = FontWeight.SemiBold, Foreground = ThemeColors.Neutral[15], Margin = new Thickness(0, 10, 0, 0) },
                hardwareSetting,
                proxySetting,
                tenBitSetting,
                preserveAlphaSetting,
                crfSetting,
                subtitleSetting,
                revealSetting,
            },
        };

        var summaryPanel = new Border
        {
            Width = 330,
            Background = ThemeColors.Neutral[1],
            BorderBrush = ThemeColors.Neutral[3],
            BorderThickness = new Thickness(1, 0, 0, 0),
            Child = new ScrollViewer
            {
                Content = new StackPanel
                {
                    Margin = new Thickness(26, 30, 26, 24),
                    Spacing = 16,
                    Children =
                    {
                        new TextBlock { Text = "This export", FontSize = 17, FontWeight = FontWeight.SemiBold, Foreground = ThemeColors.Neutral[15] },
                        summaryGrid,
                        new Border { Height = 1, Background = ThemeColors.Neutral[3] },
                        new StackPanel { Spacing = 4, Children = { sumSize, sumSizeNote } },
                        sumWarning,
                    },
                },
            },
        };

        var scroller = new ScrollViewer();

        // ---- mode: one window, three kinds of export ----
        void RefreshMode()
        {
            bool video = _mode == ExportMode.Video;
            bool audioRange = _mode == ExportMode.Audio;
            bool audioClips = _mode == ExportMode.AudioClips;
            videoPanel.IsVisible = video;
            audioRangePanel.IsVisible = audioRange;
            audioPanel.IsVisible = audioClips;
            rangeSetting.IsVisible = video || audioRange;
            summaryPanel.IsVisible = video || audioRange;
            addQueueButton.IsVisible = video;
            syncingReveal = true;
            revealBox.IsChecked = _p.RevealWhenDone;
            audioRevealBox.IsChecked = _p.RevealWhenDone;
            syncingReveal = false;
            if (audioRange)
                RefreshAudioRangeFormat();
            else if (audioClips)
                RefreshAudio();
            RefreshRange();
        }

        Control modeChoice = Pill<ExportMode>(
            [(ExportMode.Video, "Video"), (ExportMode.Audio, "Audio"), (ExportMode.AudioClips, "Audio clips")],
            () => _mode,
            value =>
            {
                _mode = value;
                RefreshMode();
            });

        var inputs = new List<Control>
        {
            inBox, outBox, rangeBar, workAreaButton, wholeButton, playheadButton, formatCards, qualityChoice, bitrateSlider, resolutionChoice, hardwareBox, tenBitBox, preserveAlphaBox, crfBox, revealBox,
            audioBox, audioCodecPill, audioBitratePill, subtitlePill, pathBox, browse, modeChoice,
            audioFormatCards, audioRangeBitratePill, audioRangePathBox, audioRangeBrowse, audioRevealBox,
            audioSourceChoice, audioNameBox, audioFolderBox, audioBrowse,
        };

        void SetBusy(bool value)
        {
            busy = value;
            foreach (Control c in inputs)
                c.IsEnabled = !value && (c != workAreaButton || hasWorkArea);
            closeButton.Content = value ? "Cancel export" : "Close";
            progressCard.IsVisible = value || status.Text?.Length > 0;
            showButton.IsVisible = false;
            openButton.IsVisible = false;
            RefreshFormat(); // the GPU encoder box follows what the probe found
            RefreshRange();  // the Export button follows the range
        }

        // ---- running ----

        void Finished(ExportResult result, string? revealPath, bool isFolder)
        {
            SetBusy(false);
            progress.Value = result.Outcome == ExportOutcome.Done ? 1 : 0;
            progressCard.IsVisible = true;
            ShowStatus(status, result.Message, error: result.Outcome == ExportOutcome.Failed);
            if (result.Outcome == ExportOutcome.Done && revealPath != null)
            {
                status.Foreground = ThemeColors.Success[8];
                lastExported = revealPath;
                showButton.IsVisible = true;
                openButton.IsVisible = !isFolder;
                if (_p.RevealWhenDone)
                    ShowInFolder(revealPath);
            }
            else if (result.Outcome == ExportOutcome.Failed)
            {
                Toast(NotificationType.Error, result.Message);
            }

            if (_closeWhenDone)
                window.Close();
        }

        async Task ExportAudioClipsAsync()
        {
            List<Clip> clips = AudioSource();
            if (clips.Count == 0)
            {
                ShowStatus(status, "There is no audio clip to export.", error: true);
                progressCard.IsVisible = true;
                return;
            }

            string batchName = AudioBatchExport.CleanBaseName(audioNameBox.Text);
            string dir = (audioFolderBox.Text ?? string.Empty).Trim().Trim('"');
            try
            {
                dir = Path.GetFullPath(dir);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                ShowStatus(status, "That is not a valid folder.", error: true);
                progressCard.IsVisible = true;
                return;
            }

            // UI thread: the editor's lists are read here, the files are written on a worker thread
            List<AudioBatchExport.Job>? jobs = AudioBatchExport.Prepare(timeline, clips, batchName, out string? problem);
            if (jobs == null)
            {
                ShowStatus(status, problem ?? "Could not prepare the audio.", error: true);
                progressCard.IsVisible = true;
                return;
            }

            List<string> existing = AudioBatchExport.Existing(jobs, dir);
            if (existing.Count > 0)
            {
                string list = existing.Count <= 4 ? string.Join(", ", existing) : string.Join(", ", existing.Take(3)) + $" and {existing.Count - 3} more";
                if (!await Confirm(window, "Replace the files?", $"{list} already exist{(existing.Count == 1 ? "s" : string.Empty)} in {dir}.", "Replace"))
                    return;
            }

            audioFolderBox.Text = dir;
            _audioBase = batchName;
            Remember(p => p with { AudioFolder = dir });
            audioNameBox.Text = batchName;

            _cts = new CancellationTokenSource();
            SetBusy(true);
            ShowStatus(status, "Starting...", error: false);
            ExportResult result;
            try
            {
                result = await AudioBatchExport.RunAsync(jobs, dir, (done, total, fraction) =>
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        progress.Value = fraction;
                        ShowStatus(status, $"Writing file {Math.Min(done + 1, total)} of {total}...", error: false);
                    }), _cts.Token);
            }
            finally
            {
                _cts?.Dispose();
                _cts = null;
            }

            if (result.Outcome == ExportOutcome.Done)
                Toast(NotificationType.Information, result.Message);
            Finished(result, result.Outcome == ExportOutcome.Done ? Path.Combine(dir, jobs[0].FileName) : null, isFolder: false);
        }

        async Task<(ExportSettings Settings, string Path)?> TryPrepareVideoExportAsync()
        {
            if (!TryRange(out int s, out int e) || e <= s)
            {
                ShowStatus(status, "Fix the In and Out points first.", error: true);
                progressCard.IsVisible = true;
                return null;
            }
            if (e > duration + 1 && !await Confirm(window, "The Out point is after the last clip", "Frames after the last clip are exported as black. Export anyway?", "Export"))
                return null;

            string path = (pathBox.Text ?? string.Empty).Trim().Trim('"');
            if (path.Length == 0 || Path.GetFileName(Path.TrimEndingDirectorySeparator(path)).Length == 0)
            {
                ShowStatus(status, Sequence() ? "Choose the folder for the images." : "Choose where to save the video.", error: true);
                progressCard.IsVisible = true;
                return null;
            }
            try
            {
                path = Path.GetFullPath(WithFormat(path, _p.Codec));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                ShowStatus(status, "That is not a valid file name.", error: true);
                progressCard.IsVisible = true;
                return null;
            }
            pathBox.Text = path;

            if (Sequence())
            {
                if (Directory.Exists(path) && !await Confirm(window, "Replace the folder?", path + " already exists. Its content is deleted and replaced by the new images.", "Replace"))
                    return null;
            }
            else if (File.Exists(path) && !await Confirm(window, "Replace the file?", path + " already exists.", "Replace"))
            {
                return null;
            }

            ExportSettings settings = MakeSettings(path, s, e);
            long bytes = ExportFormats.EstimateBytes(settings, canvasW, canvasH, fps);
            if (FreeSpace(path) is { } free && bytes > free * 0.95
                && !await Confirm(window, "Not much space left", $"Only {ExportFormats.FormatBytes(free)} is free on that drive and the export needs about {ExportFormats.FormatBytes(bytes)}. Export anyway?", "Export"))
                return null;

            string? parent = Path.GetDirectoryName(path);
            if (parent != null)
                Remember(p => p with { VideoFolder = parent });

            return (settings, path);
        }

        async Task ExportVideoAsync()
        {
            if (await TryPrepareVideoExportAsync() is not { } prepared)
                return;

            _cts = new CancellationTokenSource();
            SetBusy(true);
            ShowStatus(status, "Starting...", error: false);
            ExportResult result;
            try
            {
                result = await ExportJob.RunAsync(prepared.Settings, p => ShowProgress(progress, status, p), _cts.Token);
            }
            finally
            {
                _cts?.Dispose();
                _cts = null;
            }

            if (result.Outcome == ExportOutcome.Done && result.Path != null)
                Toast(NotificationType.Information, "Exported " + Path.GetFileName(result.Path));
            Finished(result, result.Outcome == ExportOutcome.Done ? result.Path : null, Sequence());
        }

        async Task ExportAudioRangeAsync()
        {
            if (!TryRange(out int s, out int e) || e <= s)
            {
                ShowStatus(status, "Fix the In and Out points first.", error: true);
                progressCard.IsVisible = true;
                return;
            }

            string path = (audioRangePathBox.Text ?? string.Empty).Trim().Trim('"');
            if (path.Length == 0 || Path.GetFileName(Path.TrimEndingDirectorySeparator(path)).Length == 0)
            {
                ShowStatus(status, "Choose where to save the audio file.", error: true);
                progressCard.IsVisible = true;
                return;
            }
            try
            {
                path = Path.GetFullPath(WithAudioFormat(path, _p.AudioFormat));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                ShowStatus(status, "That is not a valid file name.", error: true);
                progressCard.IsVisible = true;
                return;
            }
            audioRangePathBox.Text = path;

            if (File.Exists(path) && !await Confirm(window, "Replace the file?", path + " already exists.", "Replace"))
                return;

            long bytes = ExportAudioFormats.EstimateBytes(_p.AudioFormat, e - s, fps, _p.AudioBitrateKbps);
            if (FreeSpace(path) is { } free && bytes > free * 0.95
                && !await Confirm(window, "Not much space left", $"Only {ExportFormats.FormatBytes(free)} is free on that drive and the export needs about {ExportFormats.FormatBytes(bytes)}. Export anyway?", "Export"))
                return;

            string? parent = Path.GetDirectoryName(path);
            if (parent != null)
                Remember(p => p with { AudioFolder = parent });

            _cts = new CancellationTokenSource();
            SetBusy(true);
            ShowStatus(status, "Starting...", error: false);
            ExportResult result;
            try
            {
                result = await AudioRangeExport.RunAsync(timeline, s, e, _p.AudioFormat, _p.AudioBitrateKbps, path, (fraction, phase) =>
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        progress.Value = fraction;
                        ShowStatus(status, phase + "...", error: false);
                    }), _cts.Token);
            }
            finally
            {
                _cts?.Dispose();
                _cts = null;
            }

            if (result.Outcome == ExportOutcome.Done && result.Path != null)
                Toast(NotificationType.Information, "Exported " + Path.GetFileName(result.Path));
            Finished(result, result.Outcome == ExportOutcome.Done ? result.Path : null, isFolder: false);
        }

        async Task RunAsync()
        {
            if (busy)
                return;
            if (_mode == ExportMode.AudioClips)
                await ExportAudioClipsAsync();
            else if (_mode == ExportMode.Audio)
                await ExportAudioRangeAsync();
            else
                await ExportVideoAsync();
        }

        exportButton.Click += async (_, _) => await RunAsync();
        addQueueButton.Click += async (_, _) =>
        {
            if (busy || _mode != ExportMode.Video)
                return;
            if (await TryPrepareVideoExportAsync() is not { } prepared)
                return;
            string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(prepared.Path));
            ExportQueue.Instance.Enqueue(name, prepared.Settings);
            Toast(NotificationType.Information, $"Added {name} to Export Queue");
        };

        showButton.Click += (_, _) =>
        {
            if (lastExported != null)
                ShowInFolder(lastExported);
        };
        openButton.Click += (_, _) =>
        {
            if (lastExported != null)
                OpenFile(lastExported);
        };
        closeButton.Click += (_, _) => window.Close();

        // A running export is cancelled first; the window closes when it has stopped (the partial file is removed)
        window.Closing += (_, e) =>
        {
            if (_cts == null)
                return;
            e.Cancel = true;
            _closeWhenDone = true;
            _cts.Cancel();
            ShowStatus(status, "Cancelling...", error: false);
        };
        window.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                window.Close();
                e.Handled = true;
            }
            else if (e.Key == Key.Enter && e.KeyModifiers.HasFlag(KeyModifiers.Control) && exportButton.IsEnabled)
            {
                _ = RunAsync();
                e.Handled = true;
            }
        };

        var buttons = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto,Auto,Auto"), ColumnSpacing = 10 };
        AddCell(buttons, showButton, 0, 0);
        AddCell(buttons, openButton, 1, 0);
        AddCell(buttons, closeButton, 3, 0);
        AddCell(buttons, addQueueButton, 4, 0);
        AddCell(buttons, exportButton, 5, 0);
        ToolTip.SetTip(exportButton, "Ctrl+Enter");
        ToolTip.SetTip(addQueueButton, "Queue this export to run in the background (Export Queue panel)");

        scroller.Content = new StackPanel
        {
            Margin = new Thickness(36, 30, 36, 30),
            Spacing = 30,
            Children = { PageTitle("Export"), modeChoice, rangeSetting, videoPanel, audioRangePanel, audioPanel },
        };

        var footer = new Border
        {
            BorderBrush = ThemeColors.Neutral[3],
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(24, 14),
            Child = new StackPanel { Spacing = 12, Children = { progressCard, buttons } },
        };

        var root = new DockPanel();
        DockPanel.SetDock(footer, Dock.Bottom);
        DockPanel.SetDock(summaryPanel, Dock.Right);
        root.Children.Add(footer);
        root.Children.Add(summaryPanel);
        root.Children.Add(scroller);

        window.Content = new LayoutTransformControl
        {
            LayoutTransform = new ScaleTransform(UiLook.StartWindowScale, UiLook.StartWindowScale),
            Child = root,
        };
        ApplyExportLook(window);
        window.Opened += (_, _) => FitToScreen(window, 980, 680);

        RefreshFormat();
        RefreshMode();
        SetBusy(false);
        _ = ProbeHardwareAsync(_p.Codec);
        return window;
    }

    // =====================================================================
    // Helpers
    // =====================================================================

    private static void ShowInFolder(string path)
    {
        try
        {
            SparkyPaths.RevealInFileManager(path);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // no file manager: nothing to show
        }
    }

    private static void ShowProgress(ProgressBar bar, TextBlock status, ExportProgress p)
    {
        bar.Value = p.Fraction;
        status.Foreground = ThemeColors.Neutral[13];
        if (p.FramesTotal == 0 || p.Phase != "Rendering")
        {
            status.Text = p.Phase + "...";
            return;
        }

        double rate = p.Elapsed.TotalSeconds > 0 ? p.FramesDone / p.Elapsed.TotalSeconds : 0;
        string left = p.Remaining is { } r ? $"  -  {ExportJob.FormatDuration(r)} left" : string.Empty;
        status.Text = $"{p.Fraction * 100:0}%  -  frame {p.FramesDone:N0} of {p.FramesTotal:N0}  -  {rate:0.0} frames/s  -  {ExportJob.FormatDuration(p.Elapsed)} elapsed{left}";
    }

    private static void ShowStatus(TextBlock status, string text, bool error)
    {
        status.Text = text;
        status.Foreground = error ? ThemeColors.Danger[8] : ThemeColors.Neutral[13];
    }

    private static void Toast(NotificationType type, string content) =>
        NotificationPortal.Instance.Show(new Notification { Type = type, Title = "Export", Content = content, DurationMs = 4000 });

    private static async Task<bool> Confirm(Window owner, string title, string message, string confirmText) =>
        await SparkyDialogs.ConfirmAsync(title, message, confirmText, danger: false, owner: owner);
}
