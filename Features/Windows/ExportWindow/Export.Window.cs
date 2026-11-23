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
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// The export window: renders the active timeline (or the part between an In and an Out point) to a video file. Modal while it is open, so the
/// timeline cannot change under a running export. The range starts as the timeline's work area (the I / O points) or, when there is none, the whole timeline;
/// both ends can be typed. The work happens in <see cref="ExportJob"/>.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ExportWindow : ISingleton<ExportWindow>
{
    public static ExportWindow Instance { get; } = new();

    private Window? _window;
    private CancellationTokenSource? _cts;
    private bool _closeWhenDone;

    // remembered while the app runs
    private ExportCodec _codec = ExportCodec.H264;
    private ExportQuality _quality = ExportQuality.High;
    private bool _audio = true;
    private bool _hardware = true;
    private string? _lastFolder;
    private ExportMode _mode = ExportMode.Video;
    private string _audioBase = AudioBatchExport.DefaultBaseName;
    private string? _audioFolder;

    private ExportWindow() { }

    public bool IsOpen => _window != null;

    /// <summary>Opens the window set up to export the selected audio clips (or all of them when none is selected) as separate WAV files.</summary>
    public void ShowAudioClips()
    {
        if (_window != null)
        {
            _window.Activate();
            return;
        }
        _mode = ExportMode.AudioClips;
        Show();
    }

    public void Show()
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

        // ---- range ----
        var inBox = new TextBox { Width = 110, FontSize = 12, Text = startFrame.ToString(CultureInfo.InvariantCulture) };
        var outBox = new TextBox { Width = 110, FontSize = 12, Text = endFrame.ToString(CultureInfo.InvariantCulture) };
        var inInfo = Muted(string.Empty);
        var outInfo = Muted(string.Empty);
        var durationText = new TextBlock { FontSize = 12, Foreground = ThemeColors.Neutral[14], TextWrapping = TextWrapping.Wrap };

        bool TryRange(out int start, out int end)
        {
            end = 0;
            return TryParseTime(inBox.Text ?? string.Empty, fps, out start) && TryParseTime(outBox.Text ?? string.Empty, fps, out end);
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
            durationText.Foreground = ok && e > s ? ThemeColors.Neutral[14] : ThemeColors.Warning[8];
        }

        inBox.TextChanged += (_, _) => RefreshRange();
        outBox.TextChanged += (_, _) => RefreshRange();

        Button RangeButton(string text, string tip, Func<(int, int)> get)
        {
            var b = new Button { Content = text, FontSize = 11, Padding = new Thickness(10, 4) };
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
            ColumnSpacing = 10,
            RowSpacing = 8,
        };
        AddCell(rangeGrid, Label("In"), 0, 0);
        AddCell(rangeGrid, inBox, 1, 0);
        AddCell(rangeGrid, inInfo, 2, 0);
        AddCell(rangeGrid, Label("Out"), 0, 1);
        AddCell(rangeGrid, outBox, 1, 1);
        AddCell(rangeGrid, outInfo, 2, 1);

        var rangeButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { workAreaButton, wholeButton, playheadButton } };

        // ---- audio ----
        var audioBox = new CheckBox { Content = "Include the audio", IsChecked = _audio, FontSize = 12 };
        audioBox.IsCheckedChanged += (_, _) => _audio = audioBox.IsChecked == true;

        // ---- output file ----
        string folder = _lastFolder is { } f && Directory.Exists(f) ? f : Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (string.IsNullOrEmpty(folder))
            folder = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string baseName = SafeFileName(string.IsNullOrWhiteSpace(timeline.Name) ? "Export" : timeline.Name);
        var pathBox = new TextBox { FontSize = 12, Text = Path.Combine(folder, baseName + ExportFormats.Extension(_codec)) };
        var browse = new Button { Content = "Browse...", FontSize = 11, Padding = new Thickness(10, 4) };

        // ---- format ----
        var codecDescription = Muted(string.Empty);
        var hardwareBox = new CheckBox { Content = "Use the GPU encoder (NVIDIA NVENC) when available", IsChecked = _hardware, FontSize = 12 };
        hardwareBox.IsCheckedChanged += (_, _) => _hardware = hardwareBox.IsChecked == true;
        var qualityRow = new StackPanel { Spacing = 6 };

        // The extension of the file follows the codec; ProRes has no quality choice
        void RefreshFormat()
        {
            string text = pathBox.Text ?? string.Empty;
            if (text.Length > 0)
                pathBox.Text = Path.ChangeExtension(text, ExportFormats.Extension(_codec));
            codecDescription.Text = ExportFormats.Describe(_codec);
            qualityRow.IsVisible = ExportFormats.HasQuality(_codec);
            hardwareBox.IsVisible = ExportFormats.HasHardware(_codec);
        }

        Control codecChoice = Segmented<ExportCodec>(
            [(ExportCodec.H264, "H.264"), (ExportCodec.H265, "H.265"), (ExportCodec.ProRes, "ProRes"), (ExportCodec.VP9, "VP9")],
            () => _codec,
            value =>
            {
                _codec = value;
                RefreshFormat();
            });
        Control qualityChoice = Segmented<ExportQuality>(
            [(ExportQuality.High, "High"), (ExportQuality.Medium, "Medium"), (ExportQuality.Low, "Low")],
            () => _quality,
            value => _quality = value);
        qualityRow.Children.Add(Label("Quality"));
        qualityRow.Children.Add(qualityChoice);

        // ---- audio clips (batch export) ----
        List<Clip> allAudio = AudioBatchExport.OnlyAudio(timeline, TimelineEditor.Clips.GetAll(timeline));
        List<Clip> selectedAudio = AudioBatchExport.OnlyAudio(timeline, TimelineEditor.Clips.GetSelected());
        bool useAllAudio = selectedAudio.Count == 0; // the selected clips when there are some, else every audio clip

        List<Clip> AudioSource() => useAllAudio ? allAudio : selectedAudio;

        var audioInfo = Muted(string.Empty);
        var audioNameBox = new TextBox { Width = 200, FontSize = 12, Text = _audioBase, PlaceholderText = AudioBatchExport.DefaultBaseName };
        string audioFolder = _audioFolder is { } af && Directory.Exists(af) ? af : Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
        if (string.IsNullOrEmpty(audioFolder))
            audioFolder = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var audioFolderBox = new TextBox { FontSize = 12, Text = audioFolder };
        var audioBrowse = new Button { Content = "Browse...", FontSize = 11, Padding = new Thickness(10, 4) };

        Control audioSourceChoice = Segmented<bool>(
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
            audioInfo.Foreground = ThemeColors.Neutral[11];
            audioInfo.Text = (n switch
            {
                1 => $"1 file: {AudioBatchExport.FileName(b, 1)}",
                2 or 3 => $"{n} files: " + string.Join(", ", Enumerable.Range(1, n).Select(i => AudioBatchExport.FileName(b, i))),
                _ => $"{n} files: {AudioBatchExport.FileName(b, 1)}, {AudioBatchExport.FileName(b, 2)} ... {AudioBatchExport.FileName(b, n)}",
            }) + " Numbered in the order the clips start on the timeline.";
        }

        audioNameBox.TextChanged += (_, _) => RefreshAudio();

        var audioNameRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { Label("Base name"), audioNameBox } };
        var audioFolderRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        AddCell(audioFolderRow, audioFolderBox, 0, 0);
        AddCell(audioFolderRow, audioBrowse, 1, 0);

        StackPanel audioPanel = new()
        {
            Spacing = 18,
            Children =
            {
                Section("Audio clips", audioSourceChoice, audioInfo),
                Section("Save as", audioNameRow, audioFolderRow, Muted("Each clip becomes its own WAV file (16-bit stereo, 48 kHz) with its speed, reverse and fades applied.")),
            },
        };

        // ---- mode: one window, two kinds of export; the video sections are filled in at the end (layout) ----
        StackPanel videoPanel = new() { Spacing = 18 };

        void RefreshMode()
        {
            videoPanel.IsVisible = _mode == ExportMode.Video;
            audioPanel.IsVisible = _mode == ExportMode.AudioClips;
            if (_mode == ExportMode.AudioClips)
                RefreshAudio();
        }

        Control modeChoice = Segmented<ExportMode>(
            [(ExportMode.Video, "Video"), (ExportMode.AudioClips, "Audio clips")],
            () => _mode,
            value =>
            {
                _mode = value;
                RefreshMode();
            });

        // ---- progress + buttons ----
        var progress = new ProgressBar { Minimum = 0, Maximum = 1, Height = 6, IsVisible = false };
        var status = new TextBlock { FontSize = 12, Foreground = ThemeColors.Neutral[13], TextWrapping = TextWrapping.Wrap };
        var exportButton = new Button
        {
            Content = "Export",
            FontSize = 12,
            Padding = new Thickness(22, 7),
            Background = ThemeColors.Cyan[8],
            Foreground = ThemeColors.OnAccent,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var closeButton = new Button { Content = "Close", FontSize = 12, Padding = new Thickness(18, 7), HorizontalAlignment = HorizontalAlignment.Right };
        var showButton = new Button { Content = "Show in folder", FontSize = 11, Padding = new Thickness(10, 4), IsVisible = false, HorizontalAlignment = HorizontalAlignment.Left };
        string? lastExported = null;
        var inputs = new List<Control> { inBox, outBox, workAreaButton, wholeButton, playheadButton, codecChoice, qualityChoice, hardwareBox, audioBox, pathBox, browse, modeChoice, audioSourceChoice, audioNameBox, audioFolderBox, audioBrowse };

        var window = new Window
        {
            Title = "Export",
            Width = 580,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = ThemeColors.Neutral[0],
        };

        void SetBusy(bool busy)
        {
            foreach (Control c in inputs)
                c.IsEnabled = !busy && (c != workAreaButton || hasWorkArea);
            exportButton.IsEnabled = !busy;
            closeButton.Content = busy ? "Cancel export" : "Close";
            progress.IsVisible = busy;
            showButton.IsVisible = false;
        }

        browse.Click += async (_, _) =>
        {
            string ext = ExportFormats.Extension(_codec);
            IStorageFile? file = await window.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export video",
                SuggestedFileName = Path.GetFileName(pathBox.Text ?? baseName + ext),
                DefaultExtension = ext.TrimStart('.'),
                FileTypeChoices = [new FilePickerFileType(ExportFormats.Label(_codec) + " (" + ext + ")") { Patterns = ["*" + ext] }],
                ShowOverwritePrompt = true,
            });
            if (file?.TryGetLocalPath() is { } picked)
                pathBox.Text = Path.ChangeExtension(picked, ext);
        };

        audioBrowse.Click += async (_, _) =>
        {
            var folders = await window.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Export audio clips to", AllowMultiple = false });
            if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } picked)
                audioFolderBox.Text = picked;
        };

        async Task ExportAudioClipsAsync()
        {
            List<Clip> clips = AudioSource();
            if (clips.Count == 0)
            {
                ShowStatus(status, "There is no audio clip to export.", error: true);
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
                return;
            }

            // UI thread: the editor's lists are read here, the files are written on a worker thread
            List<AudioBatchExport.Job>? jobs = AudioBatchExport.Prepare(timeline, clips, batchName, out string? problem);
            if (jobs == null)
            {
                ShowStatus(status, problem ?? "Could not prepare the audio.", error: true);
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
            _audioFolder = dir;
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

            SetBusy(false);
            progress.Value = result.Outcome == ExportOutcome.Done ? 1 : 0;
            ShowStatus(status, result.Message, error: result.Outcome == ExportOutcome.Failed);
            if (result.Outcome == ExportOutcome.Done)
            {
                lastExported = Path.Combine(dir, jobs[0].FileName);
                showButton.IsVisible = true;
                Toast(NotificationType.Information, result.Message);
            }
            else if (result.Outcome == ExportOutcome.Failed)
            {
                Toast(NotificationType.Error, result.Message);
            }

            if (_closeWhenDone)
                window.Close();
        }

        exportButton.Click += async (_, _) =>
        {
            if (_mode == ExportMode.AudioClips)
            {
                await ExportAudioClipsAsync();
                return;
            }

            if (!TryRange(out int s, out int e) || e <= s)
            {
                ShowStatus(status, "Fix the In and Out points first.", error: true);
                return;
            }
            if (e > duration + 1 && !await Confirm(window, "The Out point is after the last clip", "Frames after the last clip are exported as black. Export anyway?", "Export"))
                return;

            string path = (pathBox.Text ?? string.Empty).Trim().Trim('"');
            if (path.Length == 0 || Path.GetFileName(path).Length == 0)
            {
                ShowStatus(status, "Choose where to save the video.", error: true);
                return;
            }
            try
            {
                path = Path.GetFullPath(Path.ChangeExtension(path, ExportFormats.Extension(_codec)));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                ShowStatus(status, "That is not a valid file name.", error: true);
                return;
            }
            pathBox.Text = path;
            if (File.Exists(path) && !await Confirm(window, "Replace the file?", path + " already exists.", "Replace"))
                return;

            _lastFolder = Path.GetDirectoryName(path);
            ExportSettings settings = new()
            {
                OutputPath = path,
                StartFrame = s,
                EndFrame = e,
                Codec = _codec,
                Quality = _quality,
                IncludeAudio = _audio,
                UseHardware = _hardware,
            };

            _cts = new CancellationTokenSource();
            SetBusy(true);
            ShowStatus(status, "Starting...", error: false);
            ExportResult result;
            try
            {
                result = await ExportJob.RunAsync(settings, p => ShowProgress(progress, status, p), _cts.Token);
            }
            finally
            {
                _cts?.Dispose();
                _cts = null;
            }

            SetBusy(false);
            progress.Value = result.Outcome == ExportOutcome.Done ? 1 : 0;
            ShowStatus(status, result.Message, error: result.Outcome == ExportOutcome.Failed);
            if (result.Outcome == ExportOutcome.Done && result.Path != null)
            {
                lastExported = result.Path;
                showButton.IsVisible = true;
                Toast(NotificationType.Information, "Exported " + Path.GetFileName(result.Path));
            }
            else if (result.Outcome == ExportOutcome.Failed)
            {
                Toast(NotificationType.Error, result.Message);
            }

            if (_closeWhenDone)
                window.Close();
        };

        showButton.Click += (_, _) =>
        {
            if (lastExported == null)
                return;
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + lastExported + "\"") { UseShellExecute = true });
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // no explorer: nothing to show
            }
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
        };

        // ---- layout ----
        var buttons = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"), ColumnSpacing = 10 };
        AddCell(buttons, showButton, 0, 0);
        AddCell(buttons, closeButton, 2, 0);
        AddCell(buttons, exportButton, 3, 0);

        var pathRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        AddCell(pathRow, pathBox, 0, 0);
        AddCell(pathRow, browse, 1, 0);

        videoPanel.Children.Add(Section("Range", rangeGrid, rangeButtons, durationText));
        videoPanel.Children.Add(Section("Format", codecChoice, codecDescription, qualityRow, hardwareBox));
        videoPanel.Children.Add(audioBox);
        videoPanel.Children.Add(Section("Save as", pathRow, Muted($"{canvasW} x {canvasH} at {ExportFormats.FrameRateText(fps)} fps, the project's settings")));

        var root = new StackPanel
        {
            Margin = new Thickness(28, 24, 28, 22),
            Spacing = 18,
            Children =
            {
                modeChoice,
                videoPanel,
                audioPanel,
                new StackPanel { Spacing = 8, Children = { progress, status } },
                buttons,
            },
        };
        window.Content = root;

        RefreshFormat();
        RefreshRange();
        RefreshMode();
        SetBusy(false);
        return window;
    }

    // =====================================================================
    // Helpers
    // =====================================================================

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
        string left = p.Remaining is { } r ? ", " + ExportJob.FormatDuration(r) + " left" : string.Empty;
        status.Text = $"Rendering frame {p.FramesDone:N0} of {p.FramesTotal:N0} ({rate:0.0} frames/s{left})";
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

    private static TextBlock Label(string text) =>
        new() { Text = text, FontSize = 12, Foreground = ThemeColors.Neutral[14], VerticalAlignment = VerticalAlignment.Center };

    private static TextBlock Muted(string text) =>
        new() { Text = text, FontSize = 11, Foreground = ThemeColors.Neutral[11], VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };

    private static StackPanel Section(string title, params Control[] content)
    {
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = ThemeColors.Neutral[14] });
        foreach (Control c in content)
            panel.Children.Add(c);
        return panel;
    }

    private static void AddCell(Grid grid, Control control, int column, int row)
    {
        Grid.SetColumn(control, column);
        Grid.SetRow(control, row);
        grid.Children.Add(control);
    }

    /// <summary>A segmented "pick one" control: the chosen segment is highlighted and <paramref name="set"/> is called when another is clicked.</summary>
    private static Control Segmented<T>((T Value, string Label)[] options, Func<T> get, Action<T> set)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left };
        var segments = new List<(Border Border, TextBlock Text, T Value)>();

        void Refresh()
        {
            T current = get();
            foreach (var (border, text, value) in segments)
            {
                bool on = EqualityComparer<T>.Default.Equals(value, current);
                border.Background = on ? ThemeColors.Cyan[8] : ThemeColors.Neutral[3];
                text.Foreground = on ? ThemeColors.OnAccent : ThemeColors.Neutral[13];
            }
        }

        for (int i = 0; i < options.Length; i++)
        {
            var (value, label) = options[i];
            var text = new TextBlock { Text = label, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var border = new Border
            {
                MinWidth = 84,
                Padding = new Thickness(14, 6),
                CornerRadius = new CornerRadius(i == 0 ? 4 : 0, i == options.Length - 1 ? 4 : 0, i == options.Length - 1 ? 4 : 0, i == 0 ? 4 : 0),
                BorderBrush = ThemeColors.Neutral[5],
                BorderThickness = new Thickness(1, 1, i == options.Length - 1 ? 1 : 0, 1),
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = text,
            };
            T captured = value;
            border.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(border).Properties.IsLeftButtonPressed)
                    return;
                set(captured);
                Refresh();
                e.Handled = true;
            };
            segments.Add((border, text, value));
            row.Children.Add(border);
        }

        Refresh();
        return row;
    }

    private static string Describe(int frame, double fps) => $"{frame / fps:0.00} s";

    /// <summary>A frame number ("120"), seconds ("12.5s") or a time ("1:05", "0:01:05.5").</summary>
    internal static bool TryParseTime(string text, double fps, out int frame)
    {
        frame = 0;
        text = text.Trim();
        if (text.Length == 0)
            return false;

        if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out frame))
            return true;

        double seconds;
        if (text.EndsWith('s') || text.EndsWith('S'))
        {
            if (!double.TryParse(text[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out seconds) || seconds < 0)
                return false;
        }
        else
        {
            string[] parts = text.Split(':');
            if (parts.Length is < 2 or > 3)
                return false;
            seconds = 0;
            for (int i = 0; i < parts.Length; i++)
            {
                if (i == parts.Length - 1)
                {
                    if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out double sec) || sec < 0)
                        return false;
                    seconds = seconds * 60 + sec;
                }
                else
                {
                    if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out int unit))
                        return false;
                    seconds = seconds * 60 + unit;
                }
            }
        }

        double result = Math.Round(seconds * fps);
        if (result > int.MaxValue)
            return false;
        frame = (int)result;
        return true;
    }

    private static string SafeFileName(string name)
    {
        foreach (char c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        name = name.Trim().TrimEnd('.');
        return name.Length == 0 ? "Export" : name;
    }
}
