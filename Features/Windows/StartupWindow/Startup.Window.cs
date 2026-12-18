namespace SparkyEdit.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TimelinePanel.Helpers;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// The window shown before the editor: start a new project or continue a recent one. It only CHOOSES (see <see cref="StartupChoice"/>);
/// <see cref="AppLauncher"/> builds the editor and SaveService does the opening / creating. Built in code, like <see cref="SettingsWindow"/>.
/// It never touches the editor engine (rule 1 of Startup.Blueprint.cs), which is what keeps it quick to show.
/// </summary>
public sealed class StartupWindow : IStartupOperations, ISingleton<StartupWindow>
{
    public static StartupWindow Instance { get; } = new();

    private enum RowStatus
    {
        Checking,
        Available,
        Missing,
        Unreadable,
    }

    private sealed record StatusInfo(
        RowStatus Status,
        DateTime? LastWriteUtc = null,
        string? Problem = null,
        long? SizeBytes = null,
        DateTime? CreatedUtc = null,
        bool HasAutosave = false);

    private sealed record Row(string Path, string Name, bool IsRecent, bool IsPinned, string? LastOpenedUtc, DateTime? ScannedWriteUtc, long? ScannedSize);

    private static readonly string[] SortLabels = ["Last opened", "Last edited", "Name", "Size"];

    // ---- state ----
    private Window? _window;
    private TaskCompletionSource<StartupChoice>? _result;
    private readonly CancellationTokenSource _lifeCts = new();
    private CancellationTokenSource? _scanCts;
    private bool _completed;
    private bool _busy;
    private bool _rebuildQueued;
    private bool _scanning;
    private StartupPage _page = StartupPage.Home;

    private IReadOnlyList<DiscoveredProject> _discovered = [];
    private string? _scannedRoot;
    private readonly Dictionary<string, StatusInfo> _status = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Border> _rowBorders = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Control> _rowButtons = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Row> _visibleRows = new(StringComparer.OrdinalIgnoreCase);
    private List<string> _visibleOrder = [];
    private string? _selectedPath;
    private string? _hoverPath;
    private readonly Dictionary<string, int> _rowVisual = new(StringComparer.OrdinalIgnoreCase); // 0 plain, 1 hovered, 2 selected
    private (StartupSort Sort, bool Reversed) _sortShown;

    // ---- controls ----
    private ContentControl _host = null!;
    private Control _homePage = null!;
    private Control _newPage = null!;
    private Border _messageStrip = null!;
    private TextBlock _messageText = null!;
    private TextBox _searchBox = null!;
    private StackPanel _listPanel = null!;
    private ComboBox _sortBox = null!;
    private Button _sortDirection = null!;
    private bool _refreshingSort;
    private Border _loadingOverlay = null!;
    private TextBlock _loadingText = null!;

    private TextBox _nameBox = null!;
    private TextBox _folderBox = null!;
    private ComboBox _rateBox = null!;
    private ComboBox _sampleBox = null!;
    private ComboBox _editSampleBox = null!;
    private string _editSaveError = string.Empty;
    private TextBlock _previewText = null!;
    private TextBlock _noteText = null!;
    private TextBlock _errorText = null!;
    private Button _createButton = null!;
    private bool _nameTouched;
    private bool _newPageShownOnce;
    private Action? _refreshEditSummary; // updates the preview panel of the Edit page
    private Action? _refreshNewSummary; // updates the preview panel of the New page (aspect frame, name, format, path)
    private bool _folderChosenByUser;
    private NumericUpDown _widthBox = null!;
    private NumericUpDown _heightBox = null!;

    // ---- edit page ----
    private Control _editPage = null!;
    private TextBlock _editTitle = null!;
    private TextBlock _editPath = null!;
    private TextBlock _editError = null!;
    private NumericUpDown _editWidthBox = null!;
    private NumericUpDown _editHeightBox = null!;
    private Button _editSaveButton = null!;
    private string? _editingPath;
    private TextBox _editNameBox = null!;
    private ComboBox _editRateBox = null!;
    private TextBlock _editNote = null!;
    private ProjectSettings? _editOriginal;

    // ---- AI models page ----
    private StartupAiModelsPage _aiModelsPage = null!;
    private Button _aiModelsButton = null!;
    private TextBlock _aiModelsCountText = null!;
    private bool _allowCloseWhileDownloading;
    private bool _promptingDownloadClose;

    private static readonly FrameRate[] FrameRates = Enum.GetValues<FrameRate>();

    private StartupWindow() { }

    /// <summary>The window itself (created on first use). The launcher sets it as the application's main window.</summary>
    public Window Window => _window ??= Build();

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // =========================================================================
    // PUBLIC CONTRACT
    // =========================================================================

    public Task<StartupChoice> ShowAsync(StartupPage page = StartupPage.Home, string? notice = null)
    {
        _result = new TaskCompletionSource<StartupChoice>(TaskCreationOptions.RunContinuationsAsynchronously);
        Window window = Window;

        ShowPage(page);
        if (notice != null)
            ShowMessage(notice);

        RebuildList(); // visible at once, from the recent list only
        if (!window.IsVisible)
            window.Show();

        // After the first paint: file checks and the folder scan
        Dispatcher.UIThread.Post(StartBackgroundWork, DispatcherPriority.Background);
        return _result.Task;
    }

    /// <summary>Closes the window without it counting as "Quit". Called by the launcher once the editor is up.</summary>
    internal void CloseWindow()
    {
        Complete(new StartupChoice(StartupAction.Quit)); // no-op when a choice was already made
        _window?.Close();
    }

    private void Complete(StartupChoice choice)
    {
        if (_completed)
            return;

        _completed = true;
        _result?.TrySetResult(choice);
    }

    // =========================================================================
    // BACKGROUND WORK: file status + projects folder scan
    // =========================================================================

    private void StartBackgroundWork()
    {
        if (_completed || _lifeCts.IsCancellationRequested)
            return;

        _ = ProbeManyAsync(RecentProjectsStore.Instance.Items.Select(r => r.Path).ToList());
        StartScan();
    }

    /// <summary>Reads size / times / autosave of each file off the UI thread, then updates the list once.</summary>
    private async Task ProbeManyAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
            return;

        try
        {
            List<(string Path, StatusInfo Info)> infos = await Task.Run(() => paths.Select(p => (p, ProbeFile(p))).ToList());
            if (_lifeCts.IsCancellationRequested)
                return;

            foreach ((string path, StatusInfo info) in infos)
            {
                if (_status.TryGetValue(path, out StatusInfo? existing) && existing.Status == RowStatus.Unreadable)
                    continue; // a header check said no during this session: that stays

                _status[path] = info;
            }
            QueueRebuild();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Startup] Could not check the project files: {ex.Message}");
        }
    }

    private static StatusInfo ProbeFile(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists
                ? new StatusInfo(RowStatus.Available, file.LastWriteTimeUtc, null, file.Length, file.CreationTimeUtc, ProjectDeleter.HasAutosave(path))
                : new StatusInfo(RowStatus.Missing);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new StatusInfo(RowStatus.Missing);
        }
    }

    private async void StartScan()
    {
        CancellationTokenSource? cts = null;
        try
        {
            _scanCts?.Cancel();
            cts = CancellationTokenSource.CreateLinkedTokenSource(_lifeCts.Token);
            _scanCts = cts;
            CancellationToken token = cts.Token;

            string root = SparkyPaths.ProjectsRoot;
            _scannedRoot = root;
            _scanning = true;
            QueueRebuild();

            IReadOnlyList<DiscoveredProject> found = await ProjectScanner.Instance.ScanAsync(root, token);
            if (token.IsCancellationRequested)
                return; // the window closed or the folder changed: drop the result

            _discovered = found;
            _scanning = false;
            QueueRebuild();
            _ = ProbeManyAsync(found.Select(d => RecentProjectsStore.NormalizePath(d.Path)).ToList());
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Startup] Scan failed: {ex.Message}");
            if (cts != null && ReferenceEquals(_scanCts, cts))
            {
                _scanning = false;
                QueueRebuild();
            }
        }
    }

    private void QueueRebuild()
    {
        if (_rebuildQueued)
            return;

        _rebuildQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _rebuildQueued = false;
            if (!_lifeCts.IsCancellationRequested)
                RebuildList();
        });
    }

    private void OnRecentChanged() => QueueRebuild();

    private void OnSettingsChanged(AppSettings settings)
    {
        RefreshSortControls();
        if (_sortShown != (settings.StartupSort, settings.StartupSortReversed))
        {
            _sortShown = (settings.StartupSort, settings.StartupSortReversed);
            QueueRebuild();
        }

        // The Settings window can be open on top of this one: a new projects folder means a new scan (and a new default location).
        if (!Same(_scannedRoot, SparkyPaths.ProjectsRoot))
        {
            StartScan();
            if (!_folderChosenByUser)
            {
                _folderBox.Text = SparkyPaths.ProjectsRoot;
                UpdateNewPage();
            }
        }
    }

    // =========================================================================
    // VIEW
    // =========================================================================

    private Window Build()
    {
        var window = new Window
        {
            Title = "SparkyEdit",
            Width = Math.Round(900 * UiLook.StartWindowScale),
            Height = Math.Round(560 * UiLook.StartWindowScale),
            MinWidth = Math.Round(760 * UiLook.StartWindowScale),
            MinHeight = Math.Round(480 * UiLook.StartWindowScale),
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Background = ThemeColors.Neutral[0],
        };
        UiLook.FadeButtons(window); // hover / press colours fade, like in the settings window

        _homePage = BuildHomePage();
        _newPage = BuildNewPage();
        _editPage = BuildEditPage();
        _aiModelsPage = new StartupAiModelsPage();
        _aiModelsPage.BackRequested += () => ShowPage(StartupPage.Home);
        _aiModelsPage.CountsChanged += UpdateAiModelsButtonBadge;
        _host = new ContentControl { Content = _homePage };

        _messageText = new TextBlock
        {
            FontSize = 11,
            Foreground = ThemeColors.Neutral[15],
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var dismiss = new Button
        {
            Content = StartupIcons.Make(StartupIcons.Close, ThemeColors.Neutral[15], 12),
            Padding = new Thickness(8, 4),
            Background = Brushes.Transparent,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(dismiss, "Dismiss");
        dismiss.Click += (_, _) => _messageStrip.IsVisible = false;
        var messageIcon = StartupIcons.Make(StartupIcons.Warning, ThemeColors.Neutral[15], 14);
        messageIcon.Margin = new Thickness(0, 0, 8, 0);
        var messageGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        Grid.SetColumn(_messageText, 1);
        Grid.SetColumn(dismiss, 2);
        messageGrid.Children.Add(messageIcon);
        messageGrid.Children.Add(_messageText);
        messageGrid.Children.Add(dismiss);
        _messageStrip = new Border
        {
            IsVisible = false,
            Background = ThemeColors.Danger[6],
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(12, 6, 6, 6),
            Margin = new Thickness(20, 12, 20, 0),
            Child = messageGrid,
        };

        var right = new DockPanel();
        DockPanel.SetDock(_messageStrip, Dock.Top);
        right.Children.Add(_messageStrip);
        right.Children.Add(_host);

        Control topBar = BuildTopBar();
        var root = new DockPanel();
        DockPanel.SetDock(topBar, Dock.Top);
        root.Children.Add(topBar);
        root.Children.Add(right);

        // The loading overlay sits on top of everything: it blocks clicks while a project is opening / being created / deleted.
        _loadingText = new TextBlock
        {
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeColors.Neutral[15],
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 460,
        };
        _loadingOverlay = new Border
        {
            IsVisible = false,
            Child = new Grid
            {
                Children =
                {
                    // the scrim is the theme's own deepest surface (so the Neutral[15] text on it always reads), 84 % opaque like before
                    new Border { Background = ThemeColors.Neutral[1], Opacity = 0.84 },
                    new StackPanel
                    {
                        VerticalAlignment = VerticalAlignment.Center,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Spacing = 14,
                        Children =
                        {
                            new Spinner(36, ThemeColors.Primary[9]) { HorizontalAlignment = HorizontalAlignment.Center },
                            _loadingText,
                            new TextBlock
                            {
                                Text = Loc.T("Large projects can take a moment."),
                                FontSize = 11,
                                Foreground = ThemeColors.Neutral[10],
                                HorizontalAlignment = HorizontalAlignment.Center,
                            },
                        },
                    },
                },
            },
        };

        var layers = new Grid { Focusable = true };
        layers.Children.Add(root);
        layers.Children.Add(_loadingOverlay);
        // The whole page is laid out at a larger scale (text, icons, buttons, spacing together) so it reads as big as the settings window.
        // The window is larger by the same factor, so the content area keeps the proportions the pages were designed for.
        window.Content = new LayoutTransformControl
        {
            LayoutTransform = new ScaleTransform(UiLook.StartWindowScale, UiLook.StartWindowScale),
            Child = layers,
        };

        window.AddHandler(InputElement.KeyDownEvent, OnKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        window.Closing += (_, e) =>
        {
            if (!_completed && !_allowCloseWhileDownloading && AiInstallService.Instance.HasActiveInstalls)
            {
                e.Cancel = true;
                if (!_promptingDownloadClose)
                    _ = HandleDownloadCloseAsync(window);
            }
        };
        window.Closed += (_, _) =>
        {
            SettingsStore.Instance.Changed -= OnSettingsChanged;
            RecentProjectsStore.Instance.Changed -= OnRecentChanged;
            _aiModelsPage.Dispose();
            _lifeCts.Cancel();
            Complete(new StartupChoice(StartupAction.Quit)); // closed without a choice = the app exits
        };
        // Clicking on empty space (or a project row) should leave a text box. Avalonia keeps the focus there otherwise, since none of those are focusable.
        // Clicks on a button or another control move the focus on their own before this runs, so only a still-focused text box is cleared.
        window.AddHandler(InputElement.PointerPressedEvent, (object? _, PointerPressedEventArgs e) =>
        {
            if (window.FocusManager?.GetFocusedElement() is TextBox && (e.Source as Visual)?.FindAncestorOfType<TextBox>(true) == null)
                layers.Focus(); // this version has no ClearFocus: hand the focus to the (focusable) root panel instead
        }, Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
        window.Opened += (_, _) => FocusHome();

        _sortShown = (SettingsStore.Instance.Current.StartupSort, SettingsStore.Instance.Current.StartupSortReversed);
        RefreshSortControls();
        SettingsStore.Instance.Changed += OnSettingsChanged;
        RecentProjectsStore.Instance.Changed += OnRecentChanged;
        return window;
    }

    /// <summary>Shows the busy overlay with this text, or hides it (null).</summary>
    private void SetLoading(string? text)
    {
        _loadingText.Text = text ?? string.Empty;
        _loadingOverlay.IsVisible = text != null;
    }

    /// <summary>The horizontal bar at the top: logo + name + version on the left, New / Open next to them, Settings on the right.</summary>
    private Control BuildTopBar()
    {
        string version = typeof(StartupWindow).Assembly.GetName().Version?.ToString(3) ?? "?";

        var newButton = MakeButton("New project", StartupIcons.Plus, primary: true);
        newButton.HorizontalAlignment = HorizontalAlignment.Left;
        newButton.Click += (_, _) => ShowPage(StartupPage.New);

        var openButton = MakeButton("Open project...", StartupIcons.FolderOpen);
        openButton.HorizontalAlignment = HorizontalAlignment.Left;
        openButton.Click += async (_, _) => await PickAndOpenAsync();

        (int installedAi, int totalAi) = _aiModelsPage.Counts;
        _aiModelsCountText = new TextBlock
        {
            Text = $"{installedAi}/{totalAi}",
            FontSize = 10,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeColors.Neutral[11],
            VerticalAlignment = VerticalAlignment.Center,
        };
        var aiCountPill = new Border
        {
            Background = ThemeColors.Neutral[3],
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(6, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _aiModelsCountText,
        };
        _aiModelsButton = MakeButton("AI Models", StartupIcons.Sparkles, ghost: true);
        _aiModelsButton.HorizontalAlignment = HorizontalAlignment.Right;
        _aiModelsButton.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 7,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                StartupIcons.Labeled(StartupIcons.Sparkles, "AI Models", ThemeColors.Neutral[14], 15, 8, 13),
                aiCountPill,
            },
        };
        ToolTip.SetTip(_aiModelsButton, "Install or manage optional local AI tools");
        _aiModelsButton.Click += (_, _) => ShowPage(_page == StartupPage.AiModels ? StartupPage.Home : StartupPage.AiModels);

        var settingsButton = MakeButton("Settings", StartupIcons.Gear, ghost: true);
        settingsButton.HorizontalAlignment = HorizontalAlignment.Right;
        ToolTip.SetTip(settingsButton, "Settings (Ctrl+,)");
        settingsButton.Click += (_, _) => SettingsWindow.Instance.Show(origin: SettingsOrigin.Startup);

        var rightActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { _aiModelsButton, settingsButton },
        };

        // The brand mark: the SparkyEdit icon
        Control logo = global::SparkyEdit.AppIcon.CreateLogo(32);

        // The version as a small pill next to the name
        var versionBadge = new Border
        {
            Background = ThemeColors.Neutral[3],
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(7, 1, 7, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = "v" + version, FontSize = 10, Foreground = ThemeColors.Neutral[10] },
        };

        var title = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                logo,
                new TextBlock
                {
                    Text = "SparkyEdit",
                    FontSize = 18,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = ThemeColors.Neutral[15],
                    VerticalAlignment = VerticalAlignment.Center,
                },
                versionBadge,
            },
        };

        // The brand is a button too: a click goes back to the start page (the project list).
        var brand = new Border
        {
            Child = title,
            Background = Brushes.Transparent, // a transparent fill is what makes the empty parts clickable
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 4),
            Margin = new Thickness(-8, -4), // the padding does not move the layout
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        ToolTip.SetTip(brand, "Start page");
        brand.PointerEntered += (_, _) => brand.Background = ThemeColors.Neutral[3];
        brand.PointerExited += (_, _) => brand.Background = Brushes.Transparent;
        brand.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(brand).Properties.IsLeftButtonPressed)
                return;
            ShowPage(StartupPage.Home);
            e.Handled = true;
        };

        // A thin vertical rule separates the brand from the actions
        var divider = new Border
        {
            Width = 1,
            Height = 22,
            Margin = new Thickness(20, 0, 20, 0),
            Background = ThemeColors.Neutral[4],
            VerticalAlignment = VerticalAlignment.Center,
        };

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { divider, newButton, openButton },
        };

        var layout = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto"),
            Margin = new Thickness(20, 12),
        };
        Grid.SetColumn(actions, 1);
        Grid.SetColumn(rightActions, 3);
        layout.Children.Add(brand);
        layout.Children.Add(actions);
        layout.Children.Add(rightActions);

        return new Border
        {
            Background = ThemeColors.Neutral[1],
            BorderBrush = ThemeColors.Neutral[3],
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = layout,
        };
    }

    /// <summary>A button with the icon + text on it. Primary = the accent fill; ghost = no fill or border until hovered (for quiet actions like Settings);
    /// otherwise a raised dark button. All three get their own hover / pressed colours, so the Fluent template's grey does not leak in.</summary>
    private static Button MakeButton(string text, IconDrawAction icon, bool primary = false, bool ghost = false)
    {
        IBrush foreground = primary ? ThemeColors.OnStrong : ThemeColors.Neutral[14];
        IBrush fill = primary ? ThemeColors.Primary[8] : ghost ? Brushes.Transparent : ThemeColors.Neutral[3];
        // The raised button turns accent blue on hover, exactly like the buttons of the settings window
        IBrush fillHover = primary ? ThemeColors.Primary[9] : ghost ? ThemeColors.Neutral[3] : ThemeColors.Primary[1];
        IBrush fillPressed = primary ? ThemeColors.Primary[7] : ghost ? ThemeColors.Neutral[4] : ThemeColors.Primary[2];
        IBrush border = primary || ghost ? Brushes.Transparent : ThemeColors.Neutral[6];
        IBrush borderHover = primary || ghost ? Brushes.Transparent : ThemeColors.Primary[7];

        var button = new Button
        {
            Content = StartupIcons.Labeled(icon, text, foreground, 15, 8, 13),
            Padding = new Thickness(14, 0),
            Height = UiLook.StartButtonHeight,
            MinHeight = UiLook.StartButtonHeight,
            CornerRadius = new CornerRadius(UiLook.ControlRadius),
            FontWeight = primary ? FontWeight.SemiBold : FontWeight.Medium,
            Background = fill,
            Foreground = foreground,
            BorderBrush = border,
            BorderThickness = new Thickness(UiLook.BorderWidth),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        button.Resources["ButtonBackground"] = fill;
        button.Resources["ButtonBackgroundPointerOver"] = fillHover;
        button.Resources["ButtonBackgroundPressed"] = fillPressed;
        button.Resources["ButtonBorderBrush"] = border;
        button.Resources["ButtonBorderBrushPointerOver"] = borderHover;
        button.Resources["ButtonBorderBrushPressed"] = borderHover;
        button.Resources["ButtonForeground"] = foreground;
        button.Resources["ButtonForegroundPointerOver"] = foreground;
        button.Resources["ButtonForegroundPressed"] = foreground;
        return button;
    }

    // ---- Home page ----

    private Control BuildHomePage()
    {
        const double ToolbarHeight = UiLook.StartButtonHeight;
        const double ToolbarRadius = UiLook.ControlRadius; // same as the project rows below

        // ---- search: a rounded field with the magnifier inside and a clear button that only shows while there is text ----
        var clearButton = MakeFlatButton(StartupIcons.Make(StartupIcons.Close, ThemeColors.Neutral[11], 11), 24);
        clearButton.IsVisible = false;
        clearButton.Margin = new Thickness(0, 0, 5, 0);
        ToolTip.SetTip(clearButton, "Clear search");

        _searchBox = new TextBox
        {
            PlaceholderText = Loc.T("Search projects..."),
            FontSize = 14,
            Height = ToolbarHeight,
            MinHeight = ToolbarHeight,
            Padding = new Thickness(4, 0, 8, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(ToolbarRadius),
            Background = ThemeColors.Neutral[2],
            Foreground = ThemeColors.Neutral[14],
            BorderBrush = ThemeColors.Neutral[6],
            BorderThickness = new Thickness(UiLook.BorderWidth),
            InnerLeftContent = new Border { Margin = new Thickness(12, 0, 6, 0), Child = StartupIcons.Make(StartupIcons.Search, ThemeColors.Neutral[10], 15) },
            InnerRightContent = clearButton,
        };
        // The Fluent template swaps these in on hover / focus; keep them dark, with the accent only on focus
        _searchBox.Resources["TextControlBackgroundPointerOver"] = ThemeColors.Neutral[3];
        _searchBox.Resources["TextControlBackgroundFocused"] = ThemeColors.Neutral[1];
        _searchBox.Resources["TextControlBorderBrushPointerOver"] = ThemeColors.Neutral[7];
        _searchBox.Resources["TextControlBorderBrushFocused"] = ThemeColors.Primary[8];
        _searchBox.Resources["TextControlPlaceholderForeground"] = ThemeColors.Neutral[9];
        _searchBox.Resources["TextControlPlaceholderForegroundPointerOver"] = ThemeColors.Neutral[10];
        _searchBox.Resources["TextControlPlaceholderForegroundFocused"] = ThemeColors.Neutral[9];
        _searchBox.TextChanged += (_, _) =>
        {
            clearButton.IsVisible = !string.IsNullOrEmpty(_searchBox.Text);
            RebuildList();
        };
        clearButton.Click += (_, _) =>
        {
            _searchBox.Text = string.Empty;
            _searchBox.Focus();
        };

        // ---- sort: one grouped control ("Sort by [Last opened v] | [v Newest first]") instead of three loose widgets ----
        _sortBox = new ComboBox
        {
            ItemsSource = SortLabels,
            FontSize = 12,
            MinWidth = 112,
            Height = ToolbarHeight - 6,
            MinHeight = ToolbarHeight - 6,
            Padding = new Thickness(8, 0, 6, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(ToolbarRadius - 2),
            Background = Brushes.Transparent,
            Foreground = ThemeColors.Neutral[14],
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(0),
        };
        foreach (string key in new[] { "ComboBoxBackground", "ComboBoxBackgroundUnfocused", "ComboBoxBackgroundFocused" })
            _sortBox.Resources[key] = Brushes.Transparent;
        foreach (string key in new[] { "ComboBoxBackgroundPointerOver", "ComboBoxBackgroundPressed" })
            _sortBox.Resources[key] = ThemeColors.Neutral[4];
        foreach (string key in new[] { "ComboBoxBorderBrush", "ComboBoxBorderBrushPointerOver", "ComboBoxBorderBrushPressed", "ComboBoxBorderBrushFocused" })
            _sortBox.Resources[key] = Brushes.Transparent;
        OpenDropDownBelow(_sortBox);
        _sortBox.Resources["ComboBoxDropDownBackground"] = ThemeColors.Neutral[2];
        _sortBox.Resources["ComboBoxDropDownBorderBrush"] = ThemeColors.Neutral[5];
        _sortBox.Resources["ComboBoxItemBackgroundPointerOver"] = ThemeColors.Neutral[5];
        _sortBox.Resources["ComboBoxItemBackgroundPressed"] = ThemeColors.Neutral[5];
        _sortBox.Resources["ComboBoxItemBackgroundSelected"] = ThemeColors.Neutral[4];
        _sortBox.Resources["ComboBoxItemBackgroundSelectedPointerOver"] = ThemeColors.Neutral[5];
        _sortBox.Resources["ComboBoxItemBackgroundSelectedPressed"] = ThemeColors.Neutral[5];
        ToolTip.SetTip(_sortBox, "Sort projects by");
        _sortBox.SelectionChanged += (_, _) =>
        {
            if (_refreshingSort || _sortBox.SelectedIndex < 0 || _sortBox.SelectedIndex >= SortLabels.Length)
                return;
            var sort = (StartupSort)_sortBox.SelectedIndex;
            SettingsStore.Instance.Update(s => s with { StartupSort = sort });
        };

        // MinWidth fits the longest label ("Smallest first"), so the group does not change width when the sort does
        _sortDirection = MakeFlatButton(null, ToolbarHeight - 6);
        _sortDirection.MinWidth = 126;
        _sortDirection.Padding = new Thickness(10, 0);
        _sortDirection.HorizontalContentAlignment = HorizontalAlignment.Center;
        _sortDirection.CornerRadius = new CornerRadius(ToolbarRadius - 2);
        _sortDirection.Click += (_, _) => SettingsStore.Instance.Update(s => s with { StartupSortReversed = !s.StartupSortReversed });

        var sortCaption = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 7,
            Margin = new Thickness(9, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Children =
            {
                StartupIcons.Make(StartupIcons.SortDescending, ThemeColors.Neutral[10], 14),
                new TextBlock { Text = Loc.T("Sort by"), FontSize = 11, Foreground = ThemeColors.Neutral[10], VerticalAlignment = VerticalAlignment.Center },
            },
        };
        var divider = new Border
        {
            Width = 1,
            Margin = new Thickness(3, 7),
            Background = ThemeColors.Neutral[5],
        };

        var sortGroup = new Border
        {
            Height = ToolbarHeight,
            Padding = new Thickness(2),
            CornerRadius = new CornerRadius(ToolbarRadius),
            Background = ThemeColors.Neutral[2],
            BorderBrush = ThemeColors.Neutral[6],
            BorderThickness = new Thickness(UiLook.BorderWidth),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children = { sortCaption, _sortBox, divider, _sortDirection },
            },
        };

        var toolbar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(20, 16, 20, 10),
        };
        _searchBox.Margin = new Thickness(0, 0, 12, 0);
        Grid.SetColumn(sortGroup, 1);
        toolbar.Children.Add(_searchBox);
        toolbar.Children.Add(sortGroup);

        _listPanel = new StackPanel { Spacing = 4, Margin = new Thickness(14, 0, 14, 16), Background = Brushes.Transparent };

        var page = new DockPanel { Background = Brushes.Transparent };
        // A click on empty space (not on a row, button, text box or scroll bar) clears the selection. Rows mark their own clicks as handled.
        page.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(page).Properties.IsLeftButtonPressed || e.Handled)
                return;
            var source = e.Source as Visual;
            if (source?.FindAncestorOfType<Button>() != null
                || source?.FindAncestorOfType<TextBox>() != null
                || source?.FindAncestorOfType<Avalonia.Controls.Primitives.ScrollBar>() != null)
                return;
            if (_selectedPath != null)
            {
                _selectedPath = null;
                UpdateSelection();
            }
        };
        DockPanel.SetDock(toolbar, Dock.Top);
        page.Children.Add(toolbar);
        page.Children.Add(new ScrollViewer { Content = _listPanel });
        return page;
    }

    /// <summary>A borderless button that only shows a fill on hover / press: for the controls inside the search and sort fields.
    /// <paramref name="content"/> may be null when it is set later. Square (<paramref name="height"/> x <paramref name="height"/>) when it has content now.</summary>
    private static Button MakeFlatButton(Control? content, double height)
    {
        var button = new Button
        {
            Content = content,
            Height = height,
            MinHeight = height,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(5),
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = ThemeColors.Neutral[13],
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        if (content != null)
            button.Width = height;
        button.Resources["ButtonBackground"] = Brushes.Transparent;
        button.Resources["ButtonBackgroundPointerOver"] = ThemeColors.Neutral[4];
        button.Resources["ButtonBackgroundPressed"] = ThemeColors.Neutral[5];
        button.Resources["ButtonBorderBrush"] = Brushes.Transparent;
        button.Resources["ButtonBorderBrushPointerOver"] = Brushes.Transparent;
        button.Resources["ButtonBorderBrushPressed"] = Brushes.Transparent;
        return button;
    }

    private static string DirectionLabel(StartupSort sort, bool reversed) => sort switch
    {
        StartupSort.Name => reversed ? "Z to A" : "A to Z",
        StartupSort.Size => reversed ? "Smallest first" : "Largest first",
        _ => reversed ? "Oldest first" : "Newest first",
    };

    /// <summary>Puts the stored sort into the combo box and the direction button.</summary>
    private void RefreshSortControls()
    {
        if (_sortBox == null || _sortDirection == null)
            return;

        AppSettings settings = SettingsStore.Instance.Current;
        _refreshingSort = true;
        _sortBox.SelectedIndex = Math.Clamp((int)settings.StartupSort, 0, SortLabels.Length - 1);
        _refreshingSort = false;

        string label = DirectionLabel(settings.StartupSort, settings.StartupSortReversed);
        _sortDirection.Content = StartupIcons.Labeled(
            StartupIcons.Choose(settings.StartupSortReversed, StartupIcons.ChevronUp, StartupIcons.ChevronDown), label, ThemeColors.Neutral[13], 12, 7, 12);
        ToolTip.SetTip(_sortDirection, "Reverse the order (" + label + ")");
    }

    // ---- sorting ----

    private StatusInfo? StatusOf(Row row) => _status.TryGetValue(row.Path, out StatusInfo? status) ? status : null;

    private DateTime WrittenOf(Row row) => StatusOf(row)?.LastWriteUtc ?? row.ScannedWriteUtc ?? DateTime.MinValue;

    private long SizeOf(Row row) => StatusOf(row)?.SizeBytes ?? row.ScannedSize ?? -1;

    private DateTime OpenedOf(Row row) =>
        DateTime.TryParse(row.LastOpenedUtc, null, System.Globalization.DateTimeStyles.RoundtripKind, out DateTime opened) ? opened.ToUniversalTime() : WrittenOf(row);

    /// <summary>Natural order: newest / largest / A to Z first. Ties fall back to the name, then the path, so the list never jumps around.</summary>
    private int CompareRows(Row a, Row b)
    {
        AppSettings settings = SettingsStore.Instance.Current;
        int result = settings.StartupSort switch
        {
            StartupSort.Name => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name),
            StartupSort.Size => SizeOf(b).CompareTo(SizeOf(a)),
            StartupSort.LastEdited => WrittenOf(b).CompareTo(WrittenOf(a)),
            _ => OpenedOf(b).CompareTo(OpenedOf(a)),
        };
        if (settings.StartupSortReversed)
            result = -result;
        if (result == 0)
            result = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        if (result == 0)
            result = StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path);
        return result;
    }

    /// <summary>Rebuilds the two lists from the recent store, the scan result and the file status. Cheap: both lists are small.</summary>
    private void RebuildList()
    {
        if (_listPanel == null)
            return;

        string filter = _searchBox.Text?.Trim() ?? string.Empty;
        bool Matches(Row r) =>
            filter.Length == 0
            || r.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || r.Path.Contains(filter, StringComparison.OrdinalIgnoreCase);

        List<Row> rows = RecentProjectsStore.Instance.Items
            .Select(i => new Row(i.Path, i.Name, true, i.IsPinned, i.LastOpenedUtc, null, null))
            .ToList();
        var known = new HashSet<string>(rows.Select(r => r.Path), StringComparer.OrdinalIgnoreCase);
        rows.AddRange(
            _discovered
                .Select(d => new Row(RecentProjectsStore.NormalizePath(d.Path), d.Name, false, false, null, d.LastWriteUtc, d.SizeBytes))
                .Where(r => !known.Contains(r.Path)));

        bool anything = rows.Count > 0;
        rows = rows.Where(Matches).OrderByDescending(r => r.IsPinned).ThenBy(r => r, Comparer<Row>.Create(CompareRows)).ToList(); // one list, pinned stay on top

        _listPanel.Children.Clear();
        _rowBorders.Clear();
        _rowButtons.Clear();
        _visibleRows.Clear();
        _visibleOrder = [];
        _rowVisual.Clear();
        _hoverPath = null; // the old controls are gone; the next pointer move sets it again

        foreach (Row row in rows)
            AddRow(row);

        bool searching = filter.Length > 0;
        if (rows.Count == 0)
        {
            if (_scanning && !searching && !anything)
                _listPanel.Children.Add(LoadingState());
            else
                _listPanel.Children.Add(EmptyState(anything ? $"No projects match \"{filter}\"." : "No projects yet", anything));
        }
        else if (_scanning && !searching)
        {
            _listPanel.Children.Add(ScanFooter());
        }

        // Nothing is selected by default. The selection is dropped when its row is gone. While searching, the first match is
        // selected so that typing a name and pressing Enter still opens it. Up / Down select from the top when nothing is selected.
        if (_selectedPath != null && !_visibleRows.ContainsKey(_selectedPath))
            _selectedPath = null;
        if (_selectedPath == null && searching && _visibleOrder.Count > 0)
            _selectedPath = _visibleOrder[0];
        UpdateSelection();
    }

    /// <summary>Small "still looking" line under the list while the projects folder is being scanned.</summary>
    private static Control ScanFooter() =>
        new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(10, 10, 0, 0),
            Children =
            {
                new Spinner(12, ThemeColors.Neutral[10]) { VerticalAlignment = VerticalAlignment.Center },
                new TextBlock { Text = Loc.T("Looking for more projects..."), FontSize = 11, Foreground = ThemeColors.Neutral[9], VerticalAlignment = VerticalAlignment.Center },
            },
        };

    private static Control LoadingState() =>
        new StackPanel
        {
            Spacing = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 90, 0, 0),
            Children =
            {
                new Spinner(28, ThemeColors.Primary[9]) { HorizontalAlignment = HorizontalAlignment.Center },
                new TextBlock { Text = Loc.T("Looking for your projects..."), FontSize = 12, Foreground = ThemeColors.Neutral[10], HorizontalAlignment = HorizontalAlignment.Center },
            },
        };

    private Control EmptyState(string title, bool isFilter)
    {
        var panel = new StackPanel { Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 70, 0, 0) };
        var icon = StartupIcons.Make(StartupIcons.Choose(isFilter, StartupIcons.Search, StartupIcons.Project), ThemeColors.Neutral[7], 40);
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.Margin = new Thickness(0, 0, 0, 6);
        panel.Children.Add(icon);
        panel.Children.Add(new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeight.SemiBold, Foreground = ThemeColors.Neutral[13], HorizontalAlignment = HorizontalAlignment.Center });
        if (!isFilter)
        {
            panel.Children.Add(new TextBlock { Text = Loc.T("Create a new project to get started."), FontSize = 11, Foreground = ThemeColors.Neutral[10], HorizontalAlignment = HorizontalAlignment.Center });
            var create = MakeButton("New project", StartupIcons.Plus, primary: true);
            create.HorizontalAlignment = HorizontalAlignment.Center;
            create.Margin = new Thickness(0, 8, 0, 0);
            create.Click += (_, _) => ShowPage(StartupPage.New);
            panel.Children.Add(create);
        }
        return panel;
    }

    private void AddRow(Row row)
    {
        StatusInfo status = StatusOf(row) ?? new StatusInfo(row.IsRecent ? RowStatus.Checking : RowStatus.Available, row.ScannedWriteUtc, SizeBytes: row.ScannedSize);
        bool missing = status.Status == RowStatus.Missing;
        bool broken = missing || status.Status == RowStatus.Unreadable;

        // The picture of the playhead frame at the last save (ProjectThumbnail). The letter tile is what shows until it is loaded,
        // and stays when there is none (a project saved by an older build, or never saved with the viewer open).
        var tile = new Border
        {
            Width = ThumbWidth,
            Height = ThumbHeight,
            CornerRadius = new CornerRadius(UiLook.ControlRadius),
            ClipToBounds = true,
            Background = broken ? ThemeColors.Neutral[5] : ThemeColors.Primary[8],
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (broken)
        {
            Control warning = StartupIcons.Make(StartupIcons.Warning, ThemeColors.Danger[9], 36);
            warning.HorizontalAlignment = HorizontalAlignment.Center;
            warning.VerticalAlignment = VerticalAlignment.Center;
            tile.Child = warning;
        }
        else
        {
            tile.Child = new TextBlock
            {
                Text = row.Name.Length > 0 ? char.ToUpperInvariant(row.Name[0]).ToString() : "?",
                FontSize = 52,
                FontWeight = FontWeight.SemiBold,
                Foreground = ThemeColors.OnStrong,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            LoadThumbnail(row.Path, tile);
        }

        // name line: [pin] Name
        var nameLine = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        var nameText = new TextBlock
        {
            Text = row.Name,
            FontSize = 20,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeColors.Neutral[15],
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(nameText, 1);
        if (row.IsPinned)
        {
            Control pinIcon = StartupIcons.Make(StartupIcons.PinFilled, ThemeColors.Primary[9], 16);
            pinIcon.Margin = new Thickness(0, 0, 8, 0);
            ToolTip.SetTip(pinIcon, "Pinned");
            nameLine.Children.Add(pinIcon);
        }
        nameLine.Children.Add(nameText);

        // path line: [folder] path
        var pathLine = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        Control pathIcon = StartupIcons.Make(StartupIcons.Folder, ThemeColors.Neutral[9], 15);
        pathIcon.Margin = new Thickness(0, 0, 7, 0);
        var pathText = new TextBlock
        {
            Text = TrimMiddle(row.Path, 78),
            FontSize = 13,
            Foreground = ThemeColors.Neutral[9],
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(pathText, 1);
        pathLine.Children.Add(pathIcon);
        pathLine.Children.Add(pathText);

        var lines = new StackPanel { Spacing = 8, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(20, 0, 8, 0) };
        lines.Children.Add(nameLine);
        lines.Children.Add(pathLine);
        lines.Children.Add(InfoLine(row, status));

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, // one bar: Pin, Edit, Show in folder, Delete
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0, // shown while the row is hovered or selected (UpdateRowVisuals)
        };
        if (row.IsRecent)
        {
            Button pin = SmallButton(StartupIcons.Choose(row.IsPinned, StartupIcons.PinFilled, StartupIcons.Pin), row.IsPinned ? "Unpin" : "Pin");
            ToolTip.SetTip(pin, row.IsPinned ? "Stop keeping this project at the top" : "Keep this project at the top of the list");
            pin.Click += (_, _) => RecentProjectsStore.Instance.SetPinned(row.Path, !row.IsPinned);
            buttons.Children.Add(pin);
        }
        if (!broken)
        {
            Button edit = SmallButton(StartupIcons.Pencil, "Edit");
            ToolTip.SetTip(edit, "Change the name, frame rate or resolution of this project");
            edit.Click += (_, _) => BeginEdit(row);
            buttons.Children.Add(edit);
        }
        Button show = SmallButton(StartupIcons.FolderOpen, "Show in folder");
        show.Click += (_, _) => ShowInFolder(row.Path);
        buttons.Children.Add(show);

        Button delete = SmallButton(StartupIcons.Trash, missing ? "Remove" : "Delete", ThemeColors.Danger[9], danger: true);
        ToolTip.SetTip(delete, missing ? "The file is gone. Removes this entry from the list." : "Permanently deletes this project from your disk (Del).");
        delete.Click += (_, _) => ConfirmDelete(row);
        buttons.Children.Add(delete);

        foreach (Control child in buttons.Children)
        {
            if (child is Button b)
            {
                b.HorizontalAlignment = HorizontalAlignment.Left;
                b.HorizontalContentAlignment = HorizontalAlignment.Center;
            }
        }

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), VerticalAlignment = VerticalAlignment.Center };
        // The buttons sit in the same column as the name / path / info lines, as the last line under them
        buttons.Margin = new Thickness(0, 6, 0, 0);
        lines.Children.Add(buttons);
        Grid.SetColumn(lines, 1);
        grid.Children.Add(tile);
        grid.Children.Add(lines);

        var border = new Border
        {
            Padding = new Thickness(14, 12),
            MinHeight = RowMinHeight, // 50% taller than the old 115 px row; the thumbnail and text are scaled up to fill it
            CornerRadius = new CornerRadius(UiLook.ControlRadius),
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(UiLook.BorderWidth),
            Opacity = missing ? 0.7 : 1.0,
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = grid,
        };
        border.PointerEntered += (_, _) =>
        {
            _hoverPath = row.Path;
            UpdateRowVisuals();
        };
        border.PointerExited += (_, _) =>
        {
            if (Same(_hoverPath, row.Path))
                _hoverPath = null;
            UpdateRowVisuals();
        };
        border.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(border).Properties.IsLeftButtonPressed)
                return;
            if ((e.Source as Visual)?.FindAncestorOfType<Button>() != null)
                return; // a row button handles its own click

            _selectedPath = row.Path;
            UpdateSelection();
            if (e.ClickCount == 2)
                OpenPath(row.Path);
            e.Handled = true;
        };

        _listPanel.Children.Add(border);
        _rowBorders[row.Path] = border;
        _rowButtons[row.Path] = buttons;
        _visibleRows[row.Path] = row;
        _visibleOrder.Add(row.Path);
    }

    /// <summary>The line of small facts under the path: edited, size, last opened, created, a recovery copy, or what is wrong.</summary>
    private static Control InfoLine(Row row, StatusInfo status)
    {
        var panel = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, -16, 0) }; // cancels the last chip's right margin so Created does not wrap early

        void Add(Control icon, string text, IBrush brush, string? tip = null)
        {
            var chip = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                Margin = new Thickness(0, 2, 16, 0), // tight enough that Edited / size / Opened / Created stay on one line
                Children = { icon, new TextBlock { Text = text, FontSize = 13, Foreground = brush, VerticalAlignment = VerticalAlignment.Center } },
            };
            if (tip != null)
                ToolTip.SetTip(chip, tip);
            panel.Children.Add(chip);
        }

        void AddIcon(IconDrawAction icon, string text, IBrush? brush = null, string? tip = null)
        {
            brush ??= ThemeColors.Neutral[10];
            Add(StartupIcons.Make(icon, brush, 15), text, brush, tip);
        }

        bool hasOpened = DateTime.TryParse(row.LastOpenedUtc, null, System.Globalization.DateTimeStyles.RoundtripKind, out DateTime opened);

        switch (status.Status)
        {
            case RowStatus.Checking:
                Add(new Spinner(15, ThemeColors.Neutral[10]) { VerticalAlignment = VerticalAlignment.Center }, "Checking...", ThemeColors.Neutral[10]);
                return panel;

            case RowStatus.Missing:
                AddIcon(StartupIcons.Warning, "File not found", ThemeColors.Danger[10]);
                if (hasOpened)
                    AddIcon(StartupIcons.Clock, "Last opened " + Ago(opened), tip: opened.ToLocalTime().ToString("f"));
                return panel;

            case RowStatus.Unreadable:
                AddIcon(StartupIcons.Warning, status.Problem ?? "This project cannot be opened.", ThemeColors.Danger[10]);
                return panel;
        }

        DateTime? written = status.LastWriteUtc ?? row.ScannedWriteUtc;
        if (written != null)
            AddIcon(StartupIcons.Pencil, "Edited " + Ago(written.Value), tip: written.Value.ToLocalTime().ToString("f"));

        long? size = status.SizeBytes ?? row.ScannedSize;
        if (size != null)
            AddIcon(StartupIcons.Disk, SizeText.Format(size.Value), tip: "Size of the project file. Media is not counted.");

        if (hasOpened)
            AddIcon(StartupIcons.Clock, "Opened " + Ago(opened), tip: opened.ToLocalTime().ToString("f"));

        if (status.CreatedUtc != null)
            AddIcon(StartupIcons.Calendar, "Created " + status.CreatedUtc.Value.ToLocalTime().ToString("d MMM yyyy"));

        if (status.HasAutosave)
            AddIcon(StartupIcons.Floppy, "Recovery copy available", ThemeColors.Warning[8], "An autosave sits next to this project. It is offered when you open the project.");

        return panel;
    }

    /// <summary>The small action buttons under a project row (Pin, Edit, Show in folder, Delete): a soft raised pill with a thin outline,
    /// lighter on hover. The danger one (Delete) is tinted red at rest and a stronger red on hover.</summary>
    private static Button SmallButton(IconDrawAction icon, string text, IBrush? color = null, bool danger = false)
    {
        IBrush fill = danger ? ThemeColors.Danger[1] : ThemeColors.Neutral[3];
        IBrush fillHover = danger ? ThemeColors.Danger[3] : ThemeColors.Primary[1];
        IBrush fillPressed = danger ? ThemeColors.Danger[2] : ThemeColors.Primary[2];
        IBrush border = danger ? ThemeColors.Danger[3] : ThemeColors.Neutral[6];
        IBrush borderHover = danger ? ThemeColors.Danger[5] : ThemeColors.Primary[7];
        IBrush foreground = color ?? ThemeColors.Neutral[13];

        var button = new Button
        {
            Content = StartupIcons.Labeled(icon, text, foreground, 15, 8, 13),
            Padding = new Thickness(13, 0),
            Height = 32,
            MinHeight = 32,
            CornerRadius = new CornerRadius(UiLook.SmallRadius),
            FontWeight = FontWeight.Medium,
            Background = fill,
            BorderBrush = border,
            BorderThickness = new Thickness(UiLook.BorderWidth),
            VerticalContentAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        button.Resources["ButtonBackground"] = fill;
        button.Resources["ButtonBackgroundPointerOver"] = fillHover;
        button.Resources["ButtonBackgroundPressed"] = fillPressed;
        button.Resources["ButtonBorderBrush"] = border;
        button.Resources["ButtonBorderBrushPointerOver"] = borderHover;
        button.Resources["ButtonBorderBrushPressed"] = borderHover;
        button.Resources["ButtonForeground"] = foreground;
        button.Resources["ButtonForegroundPointerOver"] = foreground;
        button.Resources["ButtonForegroundPressed"] = foreground;
        return button;
    }

    private const double ThumbWidth = 208;
    private const double RowMinHeight = 140; // floor only; the content (thumbnail + padding) sets the real height, about 150 px
    private const double ThumbHeight = 117; // 16:9 (the saved thumbnail is 320 px wide, so this stays sharp)

    // path -> the picture and the file's write time it came from. A rebuilt list shows the cached picture at once (no flicker),
    // then a background check swaps it when the thumbnail file has changed (a save while the window is open).
    private readonly Dictionary<string, (DateTime Stamp, Bitmap Picture)> _thumbnails = new(StringComparer.OrdinalIgnoreCase);

    private void LoadThumbnail(string projectPath, Border tile)
    {
        DateTime known = default;
        if (_thumbnails.TryGetValue(projectPath, out var cached))
        {
            known = cached.Stamp;
            ShowThumbnail(tile, cached.Picture);
        }

        _ = Task.Run(() =>
        {
            try
            {
                string file = ProjectThumbnail.PathFor(projectPath);
                var info = new FileInfo(file);
                if (!info.Exists || info.LastWriteTimeUtc == known)
                    return;

                DateTime stamp = info.LastWriteTimeUtc;
                Bitmap picture;
                using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    picture = new Bitmap(stream);

                Dispatcher.UIThread.Post(() =>
                {
                    _thumbnails[projectPath] = (stamp, picture);
                    ShowThumbnail(tile, picture);
                });
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Startup] thumbnail of {projectPath}: {ex.Message}"); // keep the letter tile
            }
        });
    }

    private static void ShowThumbnail(Border tile, Bitmap picture)
    {
        tile.Background = Brushes.Black;
        tile.Child = new Image { Source = picture, Stretch = Stretch.UniformToFill, Width = ThumbWidth, Height = ThumbHeight };
    }

    // selected row: a faint blue wash over the background and a soft blue outline (one brush per theme; the row picks the one of the theme it is styled in)
    private static readonly IBrush SelectedRowFillDark = new SolidColorBrush(Color.FromRgb(0x14, 0x20, 0x2d));
    private static readonly IBrush SelectedRowFillLight = new SolidColorBrush(Color.FromRgb(0xdc, 0xeb, 0xf8));
    private static readonly IBrush SelectedRowBorder = new SolidColorBrush(Color.FromArgb(0x99, 0x26, 0x81, 0xC7));
    private static IBrush SelectedRowFill => ThemeColors.IsLight ? SelectedRowFillLight : SelectedRowFillDark;

    /// <summary>Hover and selection look of every row. Only rows whose state changed are touched, so nothing repaints needlessly (no flicker).</summary>
    private void UpdateRowVisuals()
    {
        foreach (var (path, border) in _rowBorders)
        {
            bool selected = Same(path, _selectedPath);
            bool hovered = Same(path, _hoverPath);
            int state = selected ? 2 : hovered ? 1 : 0;
            if (_rowVisual.TryGetValue(path, out int shown) && shown == state)
                continue;
            _rowVisual[path] = state;

            border.Background = state == 2 ? SelectedRowFill : state == 1 ? ThemeColors.Neutral[2] : Brushes.Transparent;
            border.BorderBrush = state == 2 ? SelectedRowBorder : state == 1 ? ThemeColors.Neutral[4] : Brushes.Transparent;

            // The buttons stay clickable; they are only invisible. Toggling hit-testing under the pointer is what made the row flicker.
            if (_rowButtons.TryGetValue(path, out Control? buttons))
                buttons.Opacity = state == 0 ? 0 : 1;
        }
    }

    private void UpdateSelection()
    {
        UpdateRowVisuals();

        if (_selectedPath != null && _rowBorders.TryGetValue(_selectedPath, out Border? selected))
            selected.BringIntoView();
    }

    private void MoveSelection(int delta)
    {
        if (_visibleOrder.Count == 0)
            return;

        int index = _selectedPath == null ? -1 : _visibleOrder.FindIndex(p => Same(p, _selectedPath));
        index = Math.Clamp(index + delta, 0, _visibleOrder.Count - 1);
        _selectedPath = _visibleOrder[index];
        UpdateSelection();
    }

    private static string Ago(DateTime utc)
    {
        TimeSpan span = DateTime.UtcNow - utc.ToUniversalTime();
        static string Plural(int n, string unit) => n == 1 ? $"1 {unit} ago" : $"{n} {unit}s ago";

        if (span.TotalMinutes < 1)
            return "just now";
        if (span.TotalHours < 1)
            return Plural((int)span.TotalMinutes, "minute");
        if (span.TotalDays < 1)
            return Plural((int)span.TotalHours, "hour");
        if (span.TotalDays < 30)
            return Plural((int)span.TotalDays, "day");
        return "on " + utc.ToLocalTime().ToString("d MMM yyyy");
    }

    /// <summary>Long paths keep their start (drive, folder) and their end (file name), the middle becomes "...".</summary>
    private static string TrimMiddle(string text, int max)
    {
        if (text.Length <= max)
            return text;
        int head = max / 3;
        int tail = max - head - 3;
        return text[..head] + "..." + text[^tail..];
    }

    // ---- New page ----

    private Control BuildNewPage()
    {
        const double InputHeight = 38;
        const double InputFont = 14;

        Action RefreshPresets = () => { }; // replaced by BuildPresetRow below; the resolution boxes call it when they change

        _nameBox = new TextBox { Text = "Untitled", FontSize = InputFont, MinHeight = InputHeight, VerticalContentAlignment = VerticalAlignment.Center };
        _nameBox.TextChanged += (_, _) =>
        {
            _nameTouched = true;
            UpdateNewPage();
        };

        _sampleBox = MakeSampleRateBox(ProjectAudio.DefaultSampleRate);
        _sampleBox.FontSize = InputFont;
        _sampleBox.MinHeight = InputHeight;
        _sampleBox.MinWidth = 0;
        _sampleBox.HorizontalAlignment = HorizontalAlignment.Stretch;
        _sampleBox.SelectionChanged += (_, _) => UpdateNewPage();

        _rateBox = new ComboBox
        {
            ItemsSource = FrameRates.Select(FrameRateLabel).ToList(),
            SelectedIndex = Array.IndexOf(FrameRates, FrameRate.Fps30),
            MinWidth = 0,
            MinHeight = InputHeight,
            FontSize = InputFont,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        _rateBox.SelectionChanged += (_, _) => UpdateNewPage();

        (_widthBox, _heightBox) = (MakeResolutionBox(ProjectResolution.DefaultWidth), MakeResolutionBox(ProjectResolution.DefaultHeight));
        foreach (NumericUpDown box in new[] { _widthBox, _heightBox })
        {
            box.FontSize = InputFont;
            box.MinHeight = InputHeight;
            box.MinWidth = 130;
            box.ValueChanged += (_, _) =>
            {
                UpdateNewPage();
                RefreshPresets();
            };
        }

        _folderBox = new TextBox { FontSize = InputFont, MinHeight = InputHeight, VerticalContentAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Stretch };
        _folderBox.TextChanged += (_, _) => UpdateNewPage();
        _folderBox.AddHandler(InputElement.KeyDownEvent, (_, _) => _folderChosenByUser = true, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        StyleInput(_nameBox);
        StyleInput(_folderBox);
        StyleInput(_rateBox);
        StyleInput(_sampleBox);

        var browse = new Button
        {
            Content = StartupIcons.Labeled(StartupIcons.FolderOpen, "Browse...", ThemeColors.Neutral[14], 16, 9, 13),
            Padding = new Thickness(18, 0),
            Height = InputHeight,
            MinHeight = InputHeight,
            Margin = new Thickness(10, 0, 0, 0),
            CornerRadius = new CornerRadius(8),
            FontWeight = FontWeight.Medium,
            Background = ThemeColors.Neutral[4],
            BorderBrush = ThemeColors.Neutral[6],
            BorderThickness = new Thickness(1),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        browse.Resources["ButtonBackground"] = ThemeColors.Neutral[4];
        browse.Resources["ButtonBackgroundPointerOver"] = ThemeColors.Neutral[5];
        browse.Resources["ButtonBackgroundPressed"] = ThemeColors.Neutral[3];
        browse.Resources["ButtonBorderBrush"] = ThemeColors.Neutral[6];
        browse.Resources["ButtonBorderBrushPointerOver"] = ThemeColors.Neutral[8];
        browse.Resources["ButtonBorderBrushPressed"] = ThemeColors.Neutral[8];
        browse.Resources["ButtonForeground"] = ThemeColors.Neutral[14];
        browse.Resources["ButtonForegroundPointerOver"] = ThemeColors.Neutral[15];
        browse.Resources["ButtonForegroundPressed"] = ThemeColors.Neutral[14];
        browse.Click += async (_, _) =>
        {
            string current = _folderBox.Text?.Trim() ?? string.Empty;
            string? picked = await SparkyDialogs.PickFolderAsync("Choose where to keep the project", Directory.Exists(current) ? current : SparkyPaths.ProjectsRoot);
            if (string.IsNullOrEmpty(picked))
                return;
            _folderChosenByUser = true;
            _folderBox.Text = picked;
        };

        var folderRow = new DockPanel();
        DockPanel.SetDock(browse, Dock.Right);
        folderRow.Children.Add(browse);
        folderRow.Children.Add(_folderBox);

        _previewText = new TextBlock { FontSize = 12, Foreground = ThemeColors.Neutral[13], TextWrapping = TextWrapping.Wrap };
        _noteText = new TextBlock { FontSize = 12, Foreground = ThemeColors.Neutral[10], TextWrapping = TextWrapping.Wrap };
        _errorText = new TextBlock { FontSize = 12, Foreground = ThemeColors.Danger[10], TextWrapping = TextWrapping.Wrap };

        var back = new Button
        {
            Content = StartupIcons.Labeled(StartupIcons.Back, "Back", ThemeColors.Neutral[13], 16, 9, 14),
        };
        StyleGhostButton(back);
        back.Click += (_, _) => ShowPage(StartupPage.Home);
        _createButton = new Button
        {
            Content = StartupIcons.Labeled(StartupIcons.Check, "Create project", ThemeColors.OnStrong, 16, 9, 14),
        };
        StylePrimaryButton(_createButton);
        _createButton.Click += (_, _) => CreateProject();

        // ---- left side: the form, no card, sections separated by a caption and a hairline ----

        var presets = BuildPresetRow(_widthBox, _heightBox);
        Control presetRow = presets.Row;
        RefreshPresets = presets.Refresh;

        Control resolutionControl = MakeResolutionControl(_widthBox, _heightBox, presetRow);

        Control heading = MakeHeading(StartupIcons.Project, "New project", "Choose a name, the format and where to keep it.");

        var form = new StackPanel
        {
            Spacing = 30,
            Children =
            {
                heading,
                Section("PROJECT", NewField("Name", _nameBox)),
                Section(
                    "FORMAT",
                    NewField("Resolution", resolutionControl),
                    Pair(NewField("Frame rate", _rateBox), NewField("Audio sample rate", _sampleBox))),
                Section("LOCATION", NewField("Save in", folderRow)),
            },
        };

        // ---- right side: a live preview of what is being created ----

        Control preview = BuildPreviewCard("Will be saved as", [_previewText, _noteText, _errorText], out Action<string?, (int Width, int Height)?, string, string> showPreview);
        _refreshNewSummary = () => showPreview(
            _nameBox.Text,
            ReadResolution(_widthBox, _heightBox),
            _rateBox.SelectedItem as string ?? "-",
            _sampleBox.SelectedItem as string ?? "-");

        Control page = BuildFormPage(form, preview, back, _createButton);

        _refreshNewSummary();
        RefreshPresets();

        return page;
    }

    // ---- building blocks shared by the New and Edit pages ----

    private const double PreviewWidth = 300;

    /// <summary>Big accent tile with an icon, the page title and a one-line subtitle.</summary>
    private static Control MakeHeading(IconDrawAction icon, string title, string subtitle)
    {
        Control headingIcon = StartupIcons.Make(icon, ThemeColors.OnStrong, 36);
        headingIcon.HorizontalAlignment = HorizontalAlignment.Center;
        headingIcon.VerticalAlignment = VerticalAlignment.Center;
        return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 16,
            Children =
            {
                new Border
                {
                    Width = 56,
                    Height = 56,
                    CornerRadius = new CornerRadius(14),
                    // flat accent tile, no gradient or edge highlight; the glyph fills most of it
                    Background = ThemeColors.Primary[8],
                    BorderThickness = new Thickness(0),
                    Child = headingIcon,
                },
                new StackPanel
                {
                    Spacing = 2,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        new TextBlock { Text = title, FontSize = 26, FontWeight = FontWeight.SemiBold, Foreground = ThemeColors.Neutral[15] },
                        new TextBlock { Text = subtitle, FontSize = 13, Foreground = ThemeColors.Neutral[10] },
                    },
                },
            },
        };
    }

    /// <summary>A form section: a small caption with a hairline, then its fields.</summary>
    private static Control Section(string title, params Control[] children)
    {
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        var caption = new TextBlock
        {
            Text = title,
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeColors.Neutral[9],
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0),
        };
        var line = new Border { Height = 1, Background = ThemeColors.Neutral[4], VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(line, 1);
        header.Children.Add(caption);
        header.Children.Add(line);

        var section = new StackPanel { Spacing = 18 };
        section.Children.Add(header);
        foreach (Control child in children)
            section.Children.Add(child);
        return section;
    }

    private static Control NewField(string label, Control control, string? hint = null)
    {
        var field = new StackPanel
        {
            Spacing = 7,
            Children = { new TextBlock { Text = label, FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = ThemeColors.Neutral[11] }, control },
        };
        if (hint != null)
            field.Children.Add(new TextBlock { Text = hint, FontSize = 12, Foreground = ThemeColors.Neutral[9] });
        return field;
    }

    private static Control Pair(Control left, Control right)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,20,*") };
        Grid.SetColumn(right, 2);
        grid.Children.Add(left);
        grid.Children.Add(right);
        return grid;
    }

    /// <summary>Quick sizes under the resolution boxes. Refresh highlights the one that matches the boxes.</summary>
    private static (Control Row, Action Refresh) BuildPresetRow(NumericUpDown widthBox, NumericUpDown heightBox)
    {
        (string Label, int W, int H)[] presets =
        [
            ("720p", 1280, 720), ("1080p", 1920, 1080), ("1440p", 2560, 1440), ("4K", 3840, 2160), ("Vertical", 1080, 1920), ("Square", 1080, 1080),
        ];
        var presetButtons = new List<(Button Button, int W, int H)>();

        void Refresh()
        {
            (int Width, int Height)? current = ReadResolution(widthBox, heightBox);
            foreach (var (button, w, h) in presetButtons)
            {
                bool on = current != null && current.Value.Width == w && current.Value.Height == h;
                button.Background = on ? ThemeColors.Primary[8] : Brushes.Transparent;
                button.BorderBrush = on ? ThemeColors.Primary[8] : ThemeColors.Neutral[5];
                button.Foreground = on ? ThemeColors.OnStrong : ThemeColors.Neutral[12];
            }
        }

        var row = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var (label, w, h) in presets)
        {
            var button = new Button
            {
                Content = new TextBlock { Text = label, FontSize = 12 },
                Padding = new Thickness(12, 5),
                Margin = new Thickness(0, 0, 6, 6),
                CornerRadius = new CornerRadius(14),
                BorderThickness = new Thickness(1),
            };
            ToolTip.SetTip(button, $"{w} \u00D7 {h}");
            int pw = w, ph = h;
            button.Click += (_, _) =>
            {
                widthBox.Value = pw;
                heightBox.Value = ph;
            };
            presetButtons.Add((button, w, h));
            row.Children.Add(button);
        }
        Refresh();
        return (row, Refresh);
    }

    private static Control MakeResolutionControl(NumericUpDown widthBox, NumericUpDown heightBox, Control presetRow) =>
        new StackPanel
        {
            Spacing = 10,
            Children =
            {
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 10,
                    Children =
                    {
                        NumberField(widthBox),
                        new TextBlock { Text = "\u00D7", FontSize = 16, Foreground = ThemeColors.Neutral[11], VerticalAlignment = VerticalAlignment.Center },
                        NumberField(heightBox),
                        new TextBlock { Text = "pixels", FontSize = 12, Foreground = ThemeColors.Neutral[9], VerticalAlignment = VerticalAlignment.Center },
                    },
                },
                presetRow,
            },
        };

    private static string AspectLabel(int w, int h)
    {
        int a = w, b = h;
        while (b != 0)
            (a, b) = (b, a % b);
        int rw = w / a, rh = h / a;
        return rw <= 21 && rh <= 21 ? $"{rw}:{rh}" : $"{(double)w / h:0.##}:1";
    }

    /// <summary>The card on the right: an aspect-ratio frame, the name, resolution / frame rate / audio, and a caption with free-form lines under it.
    /// <paramref name="refresh"/> updates it (name, size or null when invalid, frame rate text, audio text).</summary>
    private static Control BuildPreviewCard(string caption, Control[] detailLines, out Action<string?, (int Width, int Height)?, string, string> refresh)
    {
        var aspectText = new TextBlock
        {
            FontSize = 13,
            Foreground = ThemeColors.Neutral[9],
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var aspectRect = new Border
        {
            Background = Brushes.Black,
            BorderBrush = ThemeColors.Neutral[7],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            ClipToBounds = true,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Width = 240,
            Height = 135,
            Child = aspectText,
            Transitions = new Avalonia.Animation.Transitions
            {
                new Avalonia.Animation.DoubleTransition { Property = Layoutable.WidthProperty, Duration = TimeSpan.FromMilliseconds(160) },
                new Avalonia.Animation.DoubleTransition { Property = Layoutable.HeightProperty, Duration = TimeSpan.FromMilliseconds(160) },
            },
        };
        var stage = new Border { Height = 176, CornerRadius = new CornerRadius(8), Background = ThemeColors.Neutral[0], Child = aspectRect };

        var nameTitle = new TextBlock { FontSize = 18, FontWeight = FontWeight.SemiBold, Foreground = ThemeColors.Neutral[15], TextTrimming = TextTrimming.CharacterEllipsis };
        var sumRes = new TextBlock();
        var sumRate = new TextBlock();
        var sumAudio = new TextBlock();

        Control Stat(string label, TextBlock value)
        {
            value.FontSize = 13;
            value.FontWeight = FontWeight.SemiBold;
            value.Foreground = ThemeColors.Neutral[14];
            value.HorizontalAlignment = HorizontalAlignment.Right;
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            Grid.SetColumn(value, 1);
            grid.Children.Add(new TextBlock { Text = label, FontSize = 12, Foreground = ThemeColors.Neutral[10] });
            grid.Children.Add(value);
            return grid;
        }

        Control Divider() => new Border { Height = 1, Background = ThemeColors.Neutral[5], Opacity = 0.6 };

        refresh = (nameText, size, rate, audio) =>
        {
            if (size is { } sz)
            {
                double scale = Math.Min(240.0 / sz.Width, 150.0 / sz.Height);
                aspectRect.Width = Math.Max(28, Math.Round(sz.Width * scale));
                aspectRect.Height = Math.Max(28, Math.Round(sz.Height * scale));
                aspectText.Text = AspectLabel(sz.Width, sz.Height);
                sumRes.Text = $"{sz.Width} \u00D7 {sz.Height}";
            }
            else
            {
                aspectText.Text = "?";
                sumRes.Text = "Invalid size";
            }

            sumRate.Text = rate;
            sumAudio.Text = audio;
            string name = nameText?.Trim() ?? string.Empty;
            nameTitle.Text = name.Length > 0 ? name : "Untitled";
        };

        var details = new StackPanel { Spacing = 4, Children = { new TextBlock { Text = caption, FontSize = 12, Foreground = ThemeColors.Neutral[10] } } };
        foreach (Control line in detailLines)
            details.Children.Add(line);

        // A gradient stop holds a plain Color (not a brush), so it does not follow a theme switch by itself: it is re-coloured on ThemeColors.Changed.
        var topStop = new GradientStop(ThemeColors.Neutral[4].Color, 0);
        var bottomStop = new GradientStop(ThemeColors.Neutral[2].Color, 1);
        void recolor()
        {
            topStop.Color = ThemeColors.Neutral[4].Color;
            bottomStop.Color = ThemeColors.Neutral[2].Color;
        }

        var card = new Border
        {
            Width = PreviewWidth,
            VerticalAlignment = VerticalAlignment.Top,
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(20),
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops = { topStop, bottomStop },
            },
            Child = new StackPanel
            {
                Spacing = 16,
                Children =
                {
                    stage,
                    nameTitle,
                    Divider(),
                    new StackPanel { Spacing = 10, Children = { Stat("Resolution", sumRes), Stat("Frame rate", sumRate), Stat("Audio", sumAudio) } },
                    Divider(),
                    details,
                },
            },
        };
        card.AttachedToVisualTree += (_, _) =>
        {
            ThemeColors.Changed += recolor;
            recolor();
        };
        card.DetachedFromVisualTree += (_, _) => ThemeColors.Changed -= recolor;
        return card;
    }

    /// <summary>Form on the left, preview card on the right, and Back / main action pinned to the bottom of the window (outside the scroll area).</summary>
    private static Control BuildFormPage(Control form, Control preview, Button back, Button primary)
    {
        var columns = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions($"*,36,{PreviewWidth}"),
            MaxWidth = 960,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(28, 28, 28, 24),
        };
        Grid.SetColumn(preview, 2);
        columns.Children.Add(form);
        columns.Children.Add(preview);

        var footerRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            MaxWidth = 960,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Children = { back, primary },
        };
        Grid.SetColumn(primary, 2);
        var footer = new Border
        {
            Background = ThemeColors.Neutral[1],
            BorderBrush = ThemeColors.Neutral[3],
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(28, 14),
            Child = footerRow,
        };

        var page = new DockPanel();
        DockPanel.SetDock(footer, Dock.Bottom);
        page.Children.Add(footer);
        page.Children.Add(new ScrollViewer { Content = columns });
        return page;
    }

    // ---- resolution inputs (shared by the New and Edit pages) ----

    /// <summary>Flat dark look for text boxes and combo boxes: soft border, lighter on hover, blue on focus, rounded corners.
    /// Done with the Fluent theme's own resource keys on the control, so only this control changes.</summary>
    private static void StyleInput(Control control)
    {
        var r = control.Resources;
        // text box
        r["TextControlBackground"] = ThemeColors.Neutral[1];
        r["TextControlBackgroundPointerOver"] = ThemeColors.Neutral[2];
        r["TextControlBackgroundFocused"] = ThemeColors.Neutral[1];
        r["TextControlBorderBrush"] = ThemeColors.Neutral[5];
        r["TextControlBorderBrushPointerOver"] = ThemeColors.Neutral[7];
        r["TextControlBorderBrushFocused"] = ThemeColors.Primary[8];
        // combo box (the closed box, the open list and its rows)
        r["ComboBoxBackground"] = ThemeColors.Neutral[1];
        r["ComboBoxBackgroundPointerOver"] = ThemeColors.Neutral[2];
        r["ComboBoxBackgroundPressed"] = ThemeColors.Neutral[2];
        r["ComboBoxBackgroundUnfocused"] = ThemeColors.Neutral[1];
        r["ComboBoxBorderBrush"] = ThemeColors.Neutral[5];
        r["ComboBoxBorderBrushPointerOver"] = ThemeColors.Neutral[7];
        r["ComboBoxBorderBrushPressed"] = ThemeColors.Primary[8];
        r["ComboBoxBackgroundBorderBrushFocused"] = ThemeColors.Primary[8];
        r["ComboBoxDropDownGlyphForeground"] = ThemeColors.Neutral[11];
        r["ComboBoxDropDownBackground"] = ThemeColors.Neutral[3];
        r["ComboBoxDropDownBorderBrush"] = ThemeColors.Neutral[5];
        r["ComboBoxItemBackgroundPointerOver"] = ThemeColors.Neutral[5];
        r["ComboBoxItemBackgroundPressed"] = ThemeColors.Neutral[6];
        r["ComboBoxItemBackgroundSelected"] = ThemeColors.Primary[4];
        r["ComboBoxItemBackgroundSelectedPointerOver"] = ThemeColors.Primary[5];
        r["ComboBoxItemBackgroundSelectedPressed"] = ThemeColors.Primary[5];

        if (control is Avalonia.Controls.Primitives.TemplatedControl templated)
            templated.CornerRadius = new CornerRadius(UiLook.ControlRadius);
        if (control is TextBox)
            ((TextBox)control).Padding = new Thickness(14, 0);
        else if (control is ComboBox combo)
        {
            combo.Padding = new Thickness(14, 0, 10, 0);
            OpenDropDownBelow(combo);
        }
    }

    /// <summary>Makes a ComboBox list drop down under the box instead of Fluent's "selected row sits over the box" placement
    /// (which also flips the long fps list upward). The list is capped so it fits below and scrolls instead.</summary>
    private static void OpenDropDownBelow(ComboBox combo)
    {
        combo.MaxDropDownHeight = 320;
        void Apply(Avalonia.Controls.Primitives.Popup popup)
        {
            popup.Placement = PlacementMode.Bottom;
            popup.VerticalOffset = 4;
            popup.HorizontalOffset = 0;
        }
        combo.TemplateApplied += (_, e) =>
        {
            if (e.NameScope.Find<Avalonia.Controls.Primitives.Popup>("PART_Popup") is not { } popup)
                return;
            Apply(popup);
            // the ComboBox may re-place the popup as it opens; set it again once it is up
            popup.Opened += (_, _) => Apply(popup);
        };
    }

    /// <summary>Main action button (Create, Save): solid blue, rounded, lighter on hover, dimmed when disabled.</summary>
    private static void StylePrimaryButton(Button button)
    {
        button.Height = 42;
        button.MinHeight = 42;
        button.Padding = new Thickness(26, 0);
        button.CornerRadius = new CornerRadius(UiLook.ControlRadius);
        button.BorderThickness = new Thickness(0);
        button.Background = ThemeColors.Primary[8];
        button.Foreground = ThemeColors.OnStrong;
        button.FontWeight = FontWeight.SemiBold;
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        button.VerticalContentAlignment = VerticalAlignment.Center;
        button.Cursor = new Cursor(StandardCursorType.Hand);

        var r = button.Resources;
        r["ButtonBackground"] = ThemeColors.Primary[8];
        r["ButtonBackgroundPointerOver"] = ThemeColors.Primary[9];
        r["ButtonBackgroundPressed"] = ThemeColors.Primary[7];
        r["ButtonBackgroundDisabled"] = ThemeColors.Primary[8];
        r["ButtonForeground"] = ThemeColors.OnStrong;
        r["ButtonForegroundPointerOver"] = ThemeColors.OnStrong;
        r["ButtonForegroundPressed"] = ThemeColors.OnStrong;
        r["ButtonForegroundDisabled"] = ThemeColors.OnStrong;
        r["ButtonBorderBrush"] = Brushes.Transparent;
        r["ButtonBorderBrushPointerOver"] = Brushes.Transparent;
        r["ButtonBorderBrushPressed"] = Brushes.Transparent;
        r["ButtonBorderBrushDisabled"] = Brushes.Transparent;

        // the icon and text carry their own colors, so a disabled button is dimmed as a whole
        button.PropertyChanged += (_, e) =>
        {
            if (e.Property == InputElement.IsEnabledProperty)
                button.Opacity = button.IsEnabled ? 1.0 : 0.4;
        };
    }

    /// <summary>Secondary button (Back): no fill, thin outline, a soft fill on hover.</summary>
    private static void StyleGhostButton(Button button)
    {
        button.Height = 42;
        button.MinHeight = 42;
        button.Padding = new Thickness(22, 0);
        button.CornerRadius = new CornerRadius(UiLook.ControlRadius);
        button.BorderThickness = new Thickness(1);
        button.Background = Brushes.Transparent;
        button.BorderBrush = ThemeColors.Neutral[6];
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        button.VerticalContentAlignment = VerticalAlignment.Center;
        button.Cursor = new Cursor(StandardCursorType.Hand);

        var r = button.Resources;
        r["ButtonBackground"] = Brushes.Transparent;
        r["ButtonBackgroundPointerOver"] = ThemeColors.Primary[1];
        r["ButtonBackgroundPressed"] = ThemeColors.Primary[2];
        r["ButtonBorderBrush"] = ThemeColors.Neutral[6];
        r["ButtonBorderBrushPointerOver"] = ThemeColors.Primary[7];
        r["ButtonBorderBrushPressed"] = ThemeColors.Primary[6];
    }

    /// <summary>A number box with one border of its own and a small up / down stepper on the right (the stock spinner is two boxy
    /// bordered buttons). The NumericUpDown itself stays the control the rest of the code reads and writes.</summary>
    private static Control NumberField(NumericUpDown box, double width = 150)
    {
        const double Height = 38;

        box.ShowButtonSpinner = false;
        box.BorderThickness = new Thickness(0);
        box.Background = Brushes.Transparent;
        box.MinWidth = 0;
        box.MinHeight = 0;
        // the text box inside draws no border or fill; the container below does
        foreach (string key in new[]
                 {
                     "TextControlBackground", "TextControlBackgroundPointerOver", "TextControlBackgroundFocused",
                     "TextControlBorderBrush", "TextControlBorderBrushPointerOver", "TextControlBorderBrushFocused",
                 })
            box.Resources[key] = Brushes.Transparent;

        RepeatButton Step(IconDrawAction icon, int direction)
        {
            var button = new RepeatButton
            {
                Content = StartupIcons.Make(icon, ThemeColors.Neutral[11], 12),
                Padding = new Thickness(0),
                MinWidth = 0,
                MinHeight = 0,
                Height = Height / 2 - 1,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(0),
                Focusable = false, // keep the focus (and the caret) in the number
            };
            foreach (string prefix in new[] { "Button", "RepeatButton" })
            {
                button.Resources[prefix + "Background"] = Brushes.Transparent;
                button.Resources[prefix + "BackgroundPointerOver"] = ThemeColors.Neutral[5];
                button.Resources[prefix + "BackgroundPressed"] = ThemeColors.Neutral[6];
                button.Resources[prefix + "BorderBrush"] = Brushes.Transparent;
                button.Resources[prefix + "BorderBrushPointerOver"] = Brushes.Transparent;
                button.Resources[prefix + "BorderBrushPressed"] = Brushes.Transparent;
            }
            button.Click += (_, _) =>
            {
                decimal value = box.Value ?? box.Minimum;
                box.Value = Math.Clamp(value + direction * box.Increment, box.Minimum, box.Maximum);
            };
            return button;
        }

        var stepper = new StackPanel { Children = { Step(StartupIcons.ChevronUp, 1), Step(StartupIcons.ChevronDown, -1) } };
        var divider = new Border { Width = 1, Margin = new Thickness(0, 7), Background = ThemeColors.Neutral[4] };

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,28") };
        Grid.SetColumn(divider, 1);
        Grid.SetColumn(stepper, 2);
        box.Margin = new Thickness(8, 0, 0, 0);
        box.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(box);
        grid.Children.Add(divider);
        grid.Children.Add(stepper);

        var container = new Border
        {
            Width = width,
            Height = Height,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = ThemeColors.Neutral[5],
            Background = ThemeColors.Neutral[1],
            ClipToBounds = true,
            Child = grid,
        };

        bool focused = false, hovered = false;
        void Refresh() =>
            container.BorderBrush = focused ? ThemeColors.Primary[8] : hovered ? ThemeColors.Neutral[7] : ThemeColors.Neutral[5];
        container.PointerEntered += (_, _) =>
        {
            hovered = true;
            Refresh();
        };
        container.PointerExited += (_, _) =>
        {
            hovered = false;
            Refresh();
        };
        box.GotFocus += (_, _) =>
        {
            focused = true;
            Refresh();
        };
        box.LostFocus += (_, _) =>
        {
            focused = false;
            Refresh();
        };
        return container;
    }

    private static NumericUpDown MakeResolutionBox(int value) =>
        new()
        {
            Minimum = ProjectResolution.Min,
            Maximum = ProjectResolution.Max,
            Value = value,
            Increment = 1,
            FormatString = "0",
            FontSize = 12,
            MinWidth = 120,
            ParsingNumberStyle = System.Globalization.NumberStyles.Integer,
        };

    private static ComboBox MakeSampleRateBox(int rate) =>
        new()
        {
            ItemsSource = ProjectAudio.SampleRates.Select(ProjectAudio.Label).ToList(),
            SelectedIndex = Math.Max(0, Array.IndexOf(ProjectAudio.SampleRates, rate)),
            MinWidth = 160,
            FontSize = 12,
        };

    private static int SampleRateOf(ComboBox box) =>
        box.SelectedIndex >= 0 && box.SelectedIndex < ProjectAudio.SampleRates.Length ? ProjectAudio.SampleRates[box.SelectedIndex] : ProjectAudio.DefaultSampleRate;

    /// <summary>The chosen size, or null while a box is empty / unreadable / out of range.</summary>
    private static (int Width, int Height)? ReadResolution(NumericUpDown width, NumericUpDown height)
    {
        if (width.Value is not decimal w || height.Value is not decimal h)
            return null;

        int wi = (int)Math.Round(w), hi = (int)Math.Round(h);
        return ProjectResolution.IsValid(wi, hi) ? (wi, hi) : null;
    }

    private static string FrameRateLabel(FrameRate rate) => rate.ToString()[3..].Replace('_', '.') + " fps";

    private FrameRate SelectedFrameRate => _rateBox.SelectedIndex >= 0 && _rateBox.SelectedIndex < FrameRates.Length ? FrameRates[_rateBox.SelectedIndex] : FrameRate.Fps30;

    private NewProjectCheck CurrentCheck() => NewProjectValidator.Check(_nameBox.Text, _folderBox.Text);

    private void UpdateNewPage()
    {
        if (_previewText == null)
            return;

        _refreshNewSummary?.Invoke();
        NewProjectCheck check = CurrentCheck();
        _errorText.Text = string.Empty;
        _noteText.Text = string.Empty;
        bool sizeOk = ReadResolution(_widthBox, _heightBox) != null;
        _createButton.IsEnabled = check.Problem == NewProjectProblem.None && sizeOk && !_busy;

        if (check.Problem == NewProjectProblem.None)
        {
            _previewText.Text = check.FinalPath?.Replace("\\", "\\\u200B"); // a zero-width space after each backslash: the path wraps between folders
            if (check.WillRename)
                _noteText.Text = $"A project named \"{_nameBox.Text?.Trim()}\" already exists, so this one will be saved as \"{Path.GetFileNameWithoutExtension(check.FinalPath)}\".";
            return;
        }

        _previewText.Text = string.Empty;
        // An empty name is not an error until the user has typed something and deleted it.
        if (check.Problem != NewProjectProblem.NameEmpty || _nameTouched)
            _errorText.Text = check.Message ?? string.Empty;
    }

    private async void CreateProject()
    {
        if (_busy || _completed)
            return;

        try
        {
            NewProjectCheck check = CurrentCheck();
            (int Width, int Height)? size = ReadResolution(_widthBox, _heightBox);
            if (check.Problem != NewProjectProblem.None || size == null)
            {
                UpdateNewPage();
                if (size == null)
                    _errorText.Text = $"The resolution must be between {ProjectResolution.Min} x {ProjectResolution.Min} and {ProjectResolution.Max} x {ProjectResolution.Max}.";
                return;
            }

            _busy = true;
            _createButton.IsEnabled = false;

            string name = _nameBox.Text!.Trim();
            string folder = _folderBox.Text!.Trim();
            FrameRate rate = SelectedFrameRate;

            SetLoading($"Creating \"{name}\"...");
            string? problem = await Task.Run(() => NewProjectValidator.CheckWritable(folder));
            if (problem != null)
            {
                _previewText.Text = string.Empty;
                _errorText.Text = $"This folder cannot be used: {problem}";
                return;
            }

            RecentProjectsStore.Instance.LastFrameRate = rate;
            Complete(new StartupChoice(StartupAction.NewProject, New: new NewProjectOptions(name, rate, folder, size.Value.Width, size.Value.Height, SampleRateOf(_sampleBox)))); // the overlay stays until the editor replaces this window
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[StartupWindow] CreateProject failed: {ex}");
            ShowMessage($"Could not create the project: {ex.Message}");
        }
        finally
        {
            _busy = false;
            if (!_completed)
            {
                SetLoading(null);
                UpdateNewPage();
            }
        }
    }

    // =========================================================================
    // PAGES, MESSAGES, ACTIONS
    // =========================================================================

    private async Task HandleDownloadCloseAsync(Window window)
    {
        _promptingDownloadClose = true;
        try
        {
            AiCloseDownloadChoice choice = await AiDownloadCloseDialog.AskAsync(window);
            if (choice == AiCloseDownloadChoice.KeepOpen)
                return;

            if (choice == AiCloseDownloadChoice.CancelAndExit)
            {
                AiInstallService.Instance.CancelAll();
                _allowCloseWhileDownloading = true;
                window.Close();
                return;
            }

            AiDownloadTrayController.Instance.MinimizeForDownloads(
                window,
                onRestored: () => _allowCloseWhileDownloading = false,
                onExitRequested: () =>
                {
                    _allowCloseWhileDownloading = true;
                    Complete(new StartupChoice(StartupAction.Quit));
                    window.Close();
                });
        }
        finally
        {
            _promptingDownloadClose = false;
        }
    }

    private void UpdateAiModelsButtonBadge(int installed, int total)
    {
        if (_aiModelsCountText != null)
            _aiModelsCountText.Text = $"{installed}/{total}";
    }

    private void UpdateAiModelsButtonState()
    {
        if (_aiModelsButton == null)
            return;

        bool active = _page == StartupPage.AiModels;
        IBrush fill = active ? ThemeColors.Primary[2] : Brushes.Transparent;
        IBrush fillHover = active ? ThemeColors.Primary[3] : ThemeColors.Neutral[3];
        IBrush fillPressed = active ? ThemeColors.Primary[4] : ThemeColors.Neutral[4];
        IBrush border = active ? ThemeColors.Primary[4] : Brushes.Transparent;
        IBrush borderHover = active ? ThemeColors.Primary[5] : Brushes.Transparent;

        _aiModelsButton.Background = fill;
        _aiModelsButton.BorderBrush = border;
        _aiModelsButton.Resources["ButtonBackground"] = fill;
        _aiModelsButton.Resources["ButtonBackgroundPointerOver"] = fillHover;
        _aiModelsButton.Resources["ButtonBackgroundPressed"] = fillPressed;
        _aiModelsButton.Resources["ButtonBorderBrush"] = border;
        _aiModelsButton.Resources["ButtonBorderBrushPointerOver"] = borderHover;
        _aiModelsButton.Resources["ButtonBorderBrushPressed"] = borderHover;
    }

    private void ShowPage(StartupPage page)
    {
        _page = page;
        _host.Content = page switch
        {
            StartupPage.New => _newPage,
            StartupPage.Edit => _editPage,
            StartupPage.AiModels => _aiModelsPage,
            _ => _homePage,
        };
        UpdateAiModelsButtonState();

        if (page == StartupPage.New)
        {
            if (!_newPageShownOnce)
            {
                _newPageShownOnce = true;
                _rateBox.SelectedIndex = Array.IndexOf(FrameRates, RecentProjectsStore.Instance.LastFrameRate);
                if (_rateBox.SelectedIndex < 0)
                    _rateBox.SelectedIndex = Array.IndexOf(FrameRates, FrameRate.Fps30);
            }
            if (!_folderChosenByUser)
                _folderBox.Text = SparkyPaths.ProjectsRoot;

            UpdateNewPage();
            Dispatcher.UIThread.Post(() =>
            {
                _nameBox.Focus();
                _nameBox.SelectAll();
            });
        }
        else if (page == StartupPage.Edit)
        {
            Dispatcher.UIThread.Post(() =>
            {
                _editNameBox.Focus();
                _editNameBox.SelectAll();
            });
        }
        else if (page == StartupPage.AiModels)
        {
            _aiModelsPage.OnShown();
        }
        else
        {
            FocusHome();
        }
    }

    // =========================================================================
    // EDIT PAGE  (settings of a project that is not open: name, frame rate, resolution)
    // =========================================================================

    private Control BuildEditPage()
    {
        const double InputHeight = 38;
        const double InputFont = 14;

        _editNameBox = new TextBox { FontSize = InputFont, MinHeight = InputHeight, VerticalContentAlignment = VerticalAlignment.Center };
        _editSampleBox = MakeSampleRateBox(ProjectAudio.DefaultSampleRate);
        _editRateBox = new ComboBox { ItemsSource = FrameRates.Select(FrameRateLabel).ToList() };
        foreach (ComboBox box in new[] { _editRateBox, _editSampleBox })
        {
            box.FontSize = InputFont;
            box.MinHeight = InputHeight;
            box.MinWidth = 0;
            box.HorizontalAlignment = HorizontalAlignment.Stretch;
        }
        StyleInput(_editNameBox);
        StyleInput(_editRateBox);
        StyleInput(_editSampleBox);

        Action refreshPresets = () => { };
        (_editWidthBox, _editHeightBox) = (MakeResolutionBox(ProjectResolution.DefaultWidth), MakeResolutionBox(ProjectResolution.DefaultHeight));
        foreach (NumericUpDown box in new[] { _editWidthBox, _editHeightBox })
        {
            box.FontSize = InputFont;
            box.MinHeight = InputHeight;
            box.MinWidth = 130;
            box.ValueChanged += (_, _) =>
            {
                UpdateEditPage();
                refreshPresets();
            };
        }

        _editTitle = new TextBlock { FontSize = 12, Foreground = ThemeColors.Neutral[10], TextWrapping = TextWrapping.Wrap };
        _editPath = new TextBlock { FontSize = 12, Foreground = ThemeColors.Neutral[13], TextWrapping = TextWrapping.Wrap };
        _editNote = new TextBlock { FontSize = 12, Foreground = ThemeColors.Warning[8], TextWrapping = TextWrapping.Wrap };
        _editError = new TextBlock { FontSize = 12, Foreground = ThemeColors.Danger[10], TextWrapping = TextWrapping.Wrap };

        var back = new Button { Content = StartupIcons.Labeled(StartupIcons.Back, "Back", ThemeColors.Neutral[13], 16, 9, 14) };
        StyleGhostButton(back);
        back.Click += (_, _) => ShowPage(StartupPage.Home);
        _editSaveButton = new Button { Content = StartupIcons.Labeled(StartupIcons.Check, "Save changes", ThemeColors.OnStrong, 16, 9, 14) };
        StylePrimaryButton(_editSaveButton);
        _editSaveButton.Click += (_, _) => SaveEdit();

        _editNameBox.TextChanged += (_, _) => UpdateEditPage();
        _editRateBox.SelectionChanged += (_, _) => UpdateEditPage();
        _editSampleBox.SelectionChanged += (_, _) => UpdateEditPage();

        var presets = BuildPresetRow(_editWidthBox, _editHeightBox);
        refreshPresets = presets.Refresh;

        // ---- left side: the same form as the New page (there is no location: the project stays where it is) ----

        Control heading = MakeHeading(StartupIcons.Pencil, "Edit project", "Change the name, the format or the audio of this project.");
        var form = new StackPanel
        {
            Spacing = 30,
            Children =
            {
                heading,
                Section("PROJECT", NewField("Name", _editNameBox)),
                Section(
                    "FORMAT",
                    NewField("Resolution", MakeResolutionControl(_editWidthBox, _editHeightBox, presets.Row)),
                    Pair(NewField("Frame rate", _editRateBox), NewField("Audio sample rate", _editSampleBox))),
                new TextBlock
                {
                    Text = "The changes are written to the project file. The previous version is kept next to it as a .bak file.",
                    FontSize = 12,
                    Foreground = ThemeColors.Neutral[9],
                    TextWrapping = TextWrapping.Wrap,
                },
            },
        };

        // ---- right side: live preview ----

        Control preview = BuildPreviewCard("Project file", [_editPath, _editTitle, _editNote, _editError], out Action<string?, (int Width, int Height)?, string, string> showPreview);
        _refreshEditSummary = () => showPreview(
            _editNameBox.Text,
            ReadResolution(_editWidthBox, _editHeightBox),
            _editRateBox.SelectedItem as string ?? "-",
            _editSampleBox.SelectedItem as string ?? "-");

        _refreshEditSummary();
        refreshPresets();
        return BuildFormPage(form, preview, back, _editSaveButton);
    }

    private FrameRate EditedFrameRate => _editRateBox.SelectedIndex >= 0 && _editRateBox.SelectedIndex < FrameRates.Length ? FrameRates[_editRateBox.SelectedIndex] : FrameRate.Fps30;

    /// <summary>What the page currently says, or null while something is invalid.</summary>
    private ProjectSettings? ReadEditSettings()
    {
        (int Width, int Height)? size = ReadResolution(_editWidthBox, _editHeightBox);
        if (size == null || string.IsNullOrWhiteSpace(_editNameBox.Text))
            return null;

        return new ProjectSettings(_editNameBox.Text.Trim(), EditedFrameRate, size.Value.Width, size.Value.Height, SampleRateOf(_editSampleBox));
    }

    /// <param name="keepSaveError">True only right after a failed save: the reason stays visible until the user changes something.</param>
    private void UpdateEditPage(bool keepSaveError = false)
    {
        if (_editSaveButton == null || _editOriginal == null || _editingPath == null)
            return;

        _refreshEditSummary?.Invoke();
        if (!keepSaveError)
            _editSaveError = string.Empty;
        _editError.Text = _editSaveError;
        _editNote.Text = string.Empty;
        _editTitle.Text = string.Empty;

        if (string.IsNullOrWhiteSpace(_editNameBox.Text))
            _editError.Text = "Enter a name for the project.";
        else if (ReadResolution(_editWidthBox, _editHeightBox) == null)
            _editError.Text = $"The resolution must be between {ProjectResolution.Min} x {ProjectResolution.Min} and {ProjectResolution.Max} x {ProjectResolution.Max}.";

        string typed = _editNameBox.Text?.Trim() ?? string.Empty;
        string clean = SparkyPaths.SanitizeName(typed);
        _editPath.Text = _editingPath;
        if (typed.Length > 0 && !string.Equals(clean, Path.GetFileNameWithoutExtension(_editingPath), StringComparison.Ordinal))
            _editTitle.Text = clean != typed ? $"The file will be renamed to \"{clean}\" (characters that cannot be used in a file name are replaced)." : $"The file{(IsOwnFolder(_editingPath) ? " and its folder" : string.Empty)} will be renamed to \"{clean}\".";

        if (EditedFrameRate != _editOriginal.FrameRate)
            _editNote.Text = "Changing the frame rate keeps every clip at the same frame positions, so clips will play for a different length of time.";

        _editSaveButton.IsEnabled = ReadEditSettings() != null && !_busy;
    }

    private static bool IsOwnFolder(string path) =>
        string.Equals(Path.GetFileName(Path.GetDirectoryName(path)), Path.GetFileNameWithoutExtension(path), StringComparison.OrdinalIgnoreCase);

    /// <summary>Shows why a save failed, on the page and in the message strip, until the user changes something.</summary>
    private void FailEdit(string message)
    {
        _editSaveError = "Could not save the changes: " + message;
        ShowMessage(_editSaveError);
    }

    /// <summary>Reads the project's current settings off the UI thread, then shows the Edit page.</summary>
    private async void BeginEdit(Row row)
    {
        if (_busy || _completed)
            return;

        _busy = true;
        SetLoading($"Reading \"{row.Name}\"...");
        try
        {
            if (ProjectDeleter.HasAutosave(row.Path))
            {
                ShowMessage($"\"{row.Name}\" has a recovery copy (autosave). Open the project once to restore or discard it before editing its settings.");
                return;
            }

            ProjectSettings settings = await Task.Run(() => ProjectEditor.Read(row.Path));
            _editingPath = row.Path;
            _editOriginal = settings;
            _editNameBox.Text = settings.Name;
            _editRateBox.SelectedIndex = Math.Max(0, Array.IndexOf(FrameRates, settings.FrameRate));
            _editWidthBox.Value = settings.Width;
            _editHeightBox.Value = settings.Height;
            _editSampleBox.SelectedIndex = Math.Max(0, Array.IndexOf(ProjectAudio.SampleRates, settings.SampleRate));
            _editSaveError = string.Empty;
            _messageStrip.IsVisible = false;
            _busy = false;
            ShowPage(StartupPage.Edit);
            UpdateEditPage();
        }
        catch (SparkyFileException ex)
        {
            ShowMessage(ex.Error.Message);
        }
        catch (Exception ex)
        {
            ShowMessage($"Could not read the project: {ex.Message}");
        }
        finally
        {
            SetLoading(null);
            _busy = false;
        }
    }

    private async void SaveEdit()
    {
        if (_busy || _completed || _editingPath == null || _editOriginal == null)
            return;

        ProjectSettings? next = ReadEditSettings();
        if (next == null)
        {
            UpdateEditPage();
            return;
        }

        string path = _editingPath;
        if (next == _editOriginal)
        {
            ShowPage(StartupPage.Home); // nothing changed
            return;
        }

        _busy = true;
        _editSaveButton.IsEnabled = false;
        SetLoading($"Saving \"{_editOriginal.Name}\"...");
        try
        {
            string newPath = await Task.Run(() => ProjectEditor.Apply(path, next));
            _busy = false;

            if (!Same(newPath, path))
            {
                RecentProjectsStore.Instance.Replace(path, newPath);
                _status.Remove(path);
                _discovered = _discovered.Where(d => !Same(RecentProjectsStore.NormalizePath(d.Path), path)).ToList();
                if (Same(_selectedPath, path))
                    _selectedPath = RecentProjectsStore.NormalizePath(newPath);
                StartScan(); // a project found in the projects folder is now under its new name
            }

            _editingPath = null;
            ShowPage(StartupPage.Home);
            ShowMessage($"\"{Path.GetFileNameWithoutExtension(newPath)}\" was saved ({next.Width} x {next.Height}, {FrameRateLabel(next.FrameRate)}).", isError: false);
            _ = ProbeManyAsync([RecentProjectsStore.NormalizePath(newPath)]); // its edited time / size changed
            QueueRebuild();
        }
        catch (SparkyFileException ex)
        {
            FailEdit(ex.Error.Message);
        }
        catch (Exception ex)
        {
            FailEdit(ex.Message);
        }
        finally
        {
            SetLoading(null);
            _busy = false;
            UpdateEditPage(keepSaveError: true);
        }
    }

    private void FocusHome() => Dispatcher.UIThread.Post(() => { if (_page == StartupPage.Home) _searchBox.Focus(); });

    private void ShowMessage(string text, bool isError = true)
    {
        _messageText.Text = text;
        _messageStrip.Background = isError ? ThemeColors.Danger[6] : ThemeColors.Neutral[5];
        _messageStrip.IsVisible = true;
    }

    private async Task PickAndOpenAsync()
    {
        if (_busy || _completed)
            return;

        try
        {
            string? path = await SparkyDialogs.PickOpenPathAsync(SparkyPaths.ProjectsRoot);
            if (path != null)
                OpenPath(path);
        }
        catch (Exception ex)
        {
            ShowMessage($"Could not open the file picker: {ex.Message}");
        }
    }

    /// <summary>Checks the header off the UI thread. OK = the window completes with the choice; a clear no = inline message, window stays.</summary>
    private async void OpenPath(string path)
    {
        if (_busy || _completed)
            return;

        _busy = true;
        SetLoading($"Opening \"{Path.GetFileNameWithoutExtension(path)}\"...");
        try
        {
            await Task.Run(() => SparkyIo.PeekHeader(path));
            Complete(new StartupChoice(StartupAction.OpenProject, Path: RecentProjectsStore.NormalizePath(path))); // the overlay stays until the editor replaces this window
        }
        catch (SparkyFileException ex)
        {
            SetLoading(null);
            string key = RecentProjectsStore.NormalizePath(path);
            _status[key] = ex.Error.Code == SparkyFileErrorCode.NotFound
                ? new StatusInfo(RowStatus.Missing)
                : new StatusInfo(RowStatus.Unreadable, Problem: ex.Error.Message);
            ShowMessage(ex.Error.Message);
            QueueRebuild();
        }
        catch (Exception ex)
        {
            SetLoading(null);
            ShowMessage($"Could not open the project: {ex.Message}");
        }
        finally
        {
            _busy = false;
        }
    }

    /// <summary>
    /// Asks first, then deletes the project from the disk (file + its backup / autosave copies, and its folder when that is left empty)
    /// and takes it off the recent list. The media cache is never touched. A project whose file is already gone is only taken off the list.
    /// </summary>
    private async void ConfirmDelete(Row row)
    {
        if (_busy || _completed)
            return;

        _busy = true; // no second dialog or Open while this one is up
        try
        {
            bool exists = File.Exists(row.Path);

            bool confirmed = exists
                ? await SparkyDialogs.ConfirmAsync(
                    $"Delete \"{row.Name}\"?",
                    $"This permanently deletes the project from your disk, including its backup and autosave copies:\n{row.Path}\n\n"
                    + "It cannot be undone. Media files that the project used are not deleted.",
                    "Delete")
                : await SparkyDialogs.ConfirmAsync(
                    $"Remove \"{row.Name}\" from the list?",
                    "The project file no longer exists on your disk, so there is nothing to delete. Only the list entry is removed.",
                    "Remove",
                    danger: false);
            if (!confirmed)
                return;

            if (exists)
            {
                SetLoading($"Deleting \"{row.Name}\"...");
                ProjectDeleter.Result result = await Task.Run(() => ProjectDeleter.Delete(row.Path));
                if (!result.Ok)
                {
                    ShowMessage(result.Message);
                    if (File.Exists(row.Path))
                        return; // still there: it stays in the list

                    // The project file itself is gone, only a copy next to it could not be deleted: the list entry goes anyway.
                }
                else if (result.FolderKept)
                {
                    ShowMessage($"\"{row.Name}\" was deleted. Its folder was kept because it still contains other files.", isError: false);
                }
            }

            RecentProjectsStore.Instance.Remove(row.Path);
            _status.Remove(row.Path);
            _discovered = _discovered.Where(d => !Same(RecentProjectsStore.NormalizePath(d.Path), row.Path)).ToList();
            QueueRebuild();
        }
        catch (Exception ex)
        {
            ShowMessage($"Could not delete the project: {ex.Message}");
        }
        finally
        {
            SetLoading(null);
            _busy = false;
        }
    }

    private void ShowInFolder(string path)
    {
        try
        {
            if (File.Exists(path))
                SparkyPaths.RevealInFileManager(path);
            else if (Path.GetDirectoryName(path) is { } dir && Directory.Exists(dir))
                SparkyPaths.RevealInFileManager(dir);
            else
                ShowMessage("The folder of this project does not exist.");
        }
        catch (Exception ex)
        {
            ShowMessage($"Could not open the folder: {ex.Message}");
        }
    }

    // =========================================================================
    // KEYS  (the window handles them itself: InputDispatcher belongs to the editor)
    // =========================================================================

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (_loadingOverlay.IsVisible)
        {
            e.Handled = true; // busy: nothing else may start
            return;
        }

        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control) && !e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        bool onButton = e.Source is Button;
        bool inTextBox = e.Source is TextBox;

        if (ctrl && e.Key == Key.OemComma)
        {
            SettingsWindow.Instance.Show(origin: SettingsOrigin.Startup);
            e.Handled = true;
        }
        else if (ctrl && e.Key == Key.N)
        {
            ShowPage(StartupPage.New);
            e.Handled = true;
        }
        else if (ctrl && e.Key == Key.O)
        {
            _ = PickAndOpenAsync();
            e.Handled = true;
        }
        else if (ctrl && e.Key == Key.F)
        {
            ShowPage(StartupPage.Home);
            _searchBox.Focus();
            _searchBox.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (_page is StartupPage.New or StartupPage.Edit or StartupPage.AiModels)
            {
                ShowPage(StartupPage.Home);
                e.Handled = true;
            }
            else if (!string.IsNullOrEmpty(_searchBox.Text))
            {
                _searchBox.Text = string.Empty;
                e.Handled = true;
            }
            else if (_page == StartupPage.Home && _selectedPath != null)
            {
                _selectedPath = null; // Esc clears the selection
                UpdateSelection();
                e.Handled = true;
            }
        }
        else if (_page == StartupPage.Home && e.Key is Key.Up or Key.Down)
        {
            MoveSelection(e.Key == Key.Up ? -1 : 1);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && !onButton)
        {
            if (_page == StartupPage.New)
                CreateProject();
            else if (_page == StartupPage.Edit)
                SaveEdit();
            else if (_page == StartupPage.Home && _selectedPath != null)
                OpenPath(_selectedPath);
            e.Handled = true;
        }
        else if (e.Key == Key.Delete && _page == StartupPage.Home && !inTextBox && _selectedPath != null
                 && _visibleRows.TryGetValue(_selectedPath, out Row? row))
        {
            ConfirmDelete(row);
            e.Handled = true;
        }
    }
}
