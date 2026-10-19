namespace SparkyEdit.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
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
            Width = 900,
            Height = 560,
            MinWidth = 760,
            MinHeight = 480,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Background = ThemeColors.Neutral[0],
        };

        _homePage = BuildHomePage();
        _newPage = BuildNewPage();
        _editPage = BuildEditPage();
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

        Control sidebar = BuildSidebar();
        var root = new DockPanel();
        DockPanel.SetDock(sidebar, Dock.Left);
        root.Children.Add(sidebar);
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
            Background = new SolidColorBrush(Color.FromArgb(214, 13, 13, 13)),
            Child = new StackPanel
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
                        Text = "Large projects can take a moment.",
                        FontSize = 11,
                        Foreground = ThemeColors.Neutral[10],
                        HorizontalAlignment = HorizontalAlignment.Center,
                    },
                },
            },
        };

        var layers = new Grid();
        layers.Children.Add(root);
        layers.Children.Add(_loadingOverlay);
        window.Content = layers;

        window.AddHandler(InputElement.KeyDownEvent, OnKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        window.Closed += (_, _) =>
        {
            SettingsStore.Instance.Changed -= OnSettingsChanged;
            RecentProjectsStore.Instance.Changed -= OnRecentChanged;
            _lifeCts.Cancel();
            Complete(new StartupChoice(StartupAction.Quit)); // closed without a choice = the app exits
        };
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

    private Control BuildSidebar()
    {
        string version = typeof(StartupWindow).Assembly.GetName().Version?.ToString(3) ?? "?";

        var newButton = MakeButton("New project", StartupIcons.Plus, primary: true);
        newButton.Click += (_, _) => ShowPage(StartupPage.New);

        var openButton = MakeButton("Open project...", StartupIcons.FolderOpen);
        openButton.Click += async (_, _) => await PickAndOpenAsync();

        var settingsButton = MakeButton("Settings", StartupIcons.Gear);
        ToolTip.SetTip(settingsButton, "Settings (Ctrl+,)");
        settingsButton.Click += (_, _) => SettingsWindow.Instance.Show(origin: SettingsOrigin.Startup);

        var logo = new Border
        {
            Width = 28,
            Height = 28,
            CornerRadius = new CornerRadius(6),
            Background = ThemeColors.Primary[8],
            Child = StartupIcons.Make(StartupIcons.Project, ThemeColors.Neutral[15], 16),
        };
        ((Control)logo.Child).HorizontalAlignment = HorizontalAlignment.Center;

        var title = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Children =
            {
                logo,
                new TextBlock
                {
                    Text = "SparkyEdit",
                    FontSize = 20,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = ThemeColors.Neutral[15],
                    VerticalAlignment = VerticalAlignment.Center,
                },
            },
        };

        var top = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                title,
                new TextBlock { Text = "v" + version, FontSize = 11, Foreground = ThemeColors.Neutral[9], Margin = new Thickness(38, 0, 0, 16) },
                newButton,
                openButton,
            },
        };
        var bottom = new StackPanel { Spacing = 8, Children = { settingsButton } };

        var layout = new DockPanel { Margin = new Thickness(16) };
        DockPanel.SetDock(bottom, Dock.Bottom);
        layout.Children.Add(bottom);
        layout.Children.Add(top);

        return new Border
        {
            Width = 220,
            Background = ThemeColors.Neutral[1],
            BorderBrush = ThemeColors.Neutral[3],
            BorderThickness = new Thickness(0, 0, 1, 0),
            Child = layout,
        };
    }

    private static Button MakeButton(string text, IconDrawAction icon, bool primary = false)
    {
        IBrush foreground = primary ? ThemeColors.Neutral[15] : ThemeColors.Neutral[14];
        var button = new Button
        {
            Content = StartupIcons.Labeled(icon, text, foreground),
            Padding = new Thickness(12, 7),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
        };
        if (primary)
        {
            button.Background = ThemeColors.Primary[8];
            button.Foreground = ThemeColors.Neutral[15];
        }
        return button;
    }

    // ---- Home page ----

    private Control BuildHomePage()
    {
        _searchBox = new TextBox
        {
            PlaceholderText = "Search projects...",
            FontSize = 12,
            InnerLeftContent = new Border { Margin = new Thickness(10, 0, 0, 0), Child = StartupIcons.Make(StartupIcons.Search, ThemeColors.Neutral[10], 14) },
        };
        _searchBox.TextChanged += (_, _) => RebuildList();

        _sortBox = new ComboBox { ItemsSource = SortLabels, FontSize = 12, MinWidth = 120, VerticalAlignment = VerticalAlignment.Stretch };
        ToolTip.SetTip(_sortBox, "Sort projects by");
        _sortBox.SelectionChanged += (_, _) =>
        {
            if (_refreshingSort || _sortBox.SelectedIndex < 0 || _sortBox.SelectedIndex >= SortLabels.Length)
                return;
            var sort = (StartupSort)_sortBox.SelectedIndex;
            SettingsStore.Instance.Update(s => s with { StartupSort = sort });
        };

        _sortDirection = new Button { Padding = new Thickness(10, 6), VerticalAlignment = VerticalAlignment.Stretch };
        _sortDirection.Click += (_, _) => SettingsStore.Instance.Update(s => s with { StartupSortReversed = !s.StartupSortReversed });

        var sortIcon = StartupIcons.Make(StartupIcons.SortDescending, ThemeColors.Neutral[10], 14);
        sortIcon.Margin = new Thickness(0, 0, 8, 0);

        var toolbar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto"),
            Margin = new Thickness(20, 16, 20, 8),
        };
        _sortBox.Margin = new Thickness(0, 0, 6, 0);
        _searchBox.Margin = new Thickness(0, 0, 14, 0);
        Grid.SetColumn(sortIcon, 1);
        Grid.SetColumn(_sortBox, 2);
        Grid.SetColumn(_sortDirection, 3);
        toolbar.Children.Add(_searchBox);
        toolbar.Children.Add(sortIcon);
        toolbar.Children.Add(_sortBox);
        toolbar.Children.Add(_sortDirection);

        _listPanel = new StackPanel { Spacing = 2, Margin = new Thickness(14, 0, 14, 16) };

        var page = new DockPanel();
        DockPanel.SetDock(toolbar, Dock.Top);
        page.Children.Add(toolbar);
        page.Children.Add(new ScrollViewer { Content = _listPanel });
        return page;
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
            StartupIcons.Choose(settings.StartupSortReversed, StartupIcons.ChevronUp, StartupIcons.ChevronDown), label, ThemeColors.Neutral[13], 12, 6, 11);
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

        if (_selectedPath == null || !_visibleRows.ContainsKey(_selectedPath))
            _selectedPath = _visibleOrder.Count > 0 ? _visibleOrder[0] : null;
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
                new TextBlock { Text = "Looking for more projects...", FontSize = 11, Foreground = ThemeColors.Neutral[9], VerticalAlignment = VerticalAlignment.Center },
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
                new TextBlock { Text = "Looking for your projects...", FontSize = 12, Foreground = ThemeColors.Neutral[10], HorizontalAlignment = HorizontalAlignment.Center },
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
            panel.Children.Add(new TextBlock { Text = "Create a new project to get started.", FontSize = 11, Foreground = ThemeColors.Neutral[10], HorizontalAlignment = HorizontalAlignment.Center });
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

        var tile = new Border
        {
            Width = 38,
            Height = 38,
            CornerRadius = new CornerRadius(7),
            Background = broken ? ThemeColors.Neutral[5] : ThemeColors.Primary[8],
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (broken)
        {
            Control warning = StartupIcons.Make(StartupIcons.Warning, ThemeColors.Danger[9], 18);
            warning.HorizontalAlignment = HorizontalAlignment.Center;
            tile.Child = warning;
        }
        else
        {
            tile.Child = new TextBlock
            {
                Text = row.Name.Length > 0 ? char.ToUpperInvariant(row.Name[0]).ToString() : "?",
                FontSize = 16,
                FontWeight = FontWeight.SemiBold,
                Foreground = ThemeColors.Neutral[15],
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
        }

        // name line: [pin] Name
        var nameLine = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        var nameText = new TextBlock
        {
            Text = row.Name,
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeColors.Neutral[15],
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(nameText, 1);
        if (row.IsPinned)
        {
            Control pinIcon = StartupIcons.Make(StartupIcons.PinFilled, ThemeColors.Primary[9], 12);
            pinIcon.Margin = new Thickness(0, 0, 6, 0);
            ToolTip.SetTip(pinIcon, "Pinned");
            nameLine.Children.Add(pinIcon);
        }
        nameLine.Children.Add(nameText);

        // path line: [folder] path
        var pathLine = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        Control pathIcon = StartupIcons.Make(StartupIcons.Folder, ThemeColors.Neutral[9], 12);
        pathIcon.Margin = new Thickness(0, 0, 6, 0);
        var pathText = new TextBlock
        {
            Text = TrimMiddle(row.Path, 78),
            FontSize = 11,
            Foreground = ThemeColors.Neutral[9],
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(pathText, 1);
        pathLine.Children.Add(pathIcon);
        pathLine.Children.Add(pathText);

        var lines = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 8, 0) };
        lines.Children.Add(nameLine);
        lines.Children.Add(pathLine);
        lines.Children.Add(InfoLine(row, status));

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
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

        Button delete = SmallButton(StartupIcons.Trash, missing ? "Remove" : "Delete", ThemeColors.Danger[9]);
        ToolTip.SetTip(delete, missing ? "The file is gone. Removes this entry from the list." : "Permanently deletes this project from your disk (Del).");
        delete.Click += (_, _) => ConfirmDelete(row);
        buttons.Children.Add(delete);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        Grid.SetColumn(lines, 1);
        Grid.SetColumn(buttons, 2);
        grid.Children.Add(tile);
        grid.Children.Add(lines);
        grid.Children.Add(buttons);

        var border = new Border
        {
            Padding = new Thickness(10, 8),
            CornerRadius = new CornerRadius(7),
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(1),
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
        var panel = new WrapPanel { Orientation = Orientation.Horizontal };

        void Add(Control icon, string text, IBrush brush, string? tip = null)
        {
            var chip = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                Margin = new Thickness(0, 1, 16, 0),
                Children = { icon, new TextBlock { Text = text, FontSize = 11, Foreground = brush, VerticalAlignment = VerticalAlignment.Center } },
            };
            if (tip != null)
                ToolTip.SetTip(chip, tip);
            panel.Children.Add(chip);
        }

        void AddIcon(IconDrawAction icon, string text, IBrush? brush = null, string? tip = null)
        {
            brush ??= ThemeColors.Neutral[10];
            Add(StartupIcons.Make(icon, brush, 12), text, brush, tip);
        }

        bool hasOpened = DateTime.TryParse(row.LastOpenedUtc, null, System.Globalization.DateTimeStyles.RoundtripKind, out DateTime opened);

        switch (status.Status)
        {
            case RowStatus.Checking:
                Add(new Spinner(12, ThemeColors.Neutral[10]) { VerticalAlignment = VerticalAlignment.Center }, "Checking...", ThemeColors.Neutral[10]);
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

    private static Button SmallButton(IconDrawAction icon, string text, IBrush? color = null) =>
        new()
        {
            Content = StartupIcons.Labeled(icon, text, color ?? ThemeColors.Neutral[13], 12, 5, 10),
            Padding = new Thickness(8, 4),
            Background = Brushes.Transparent,
        };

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

            border.Background = state == 2 ? ThemeColors.Neutral[3] : state == 1 ? ThemeColors.Neutral[2] : Brushes.Transparent;
            border.BorderBrush = state == 2 ? ThemeColors.Primary[6] : state == 1 ? ThemeColors.Neutral[5] : Brushes.Transparent;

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
        _nameBox = new TextBox { Text = "Untitled", FontSize = 12 };
        _nameBox.TextChanged += (_, _) =>
        {
            _nameTouched = true;
            UpdateNewPage();
        };

        _sampleBox = MakeSampleRateBox(ProjectAudio.DefaultSampleRate);

        _rateBox = new ComboBox
        {
            ItemsSource = FrameRates.Select(FrameRateLabel).ToList(),
            SelectedIndex = Array.IndexOf(FrameRates, FrameRate.Fps30),
            MinWidth = 160,
            FontSize = 12,
        };

        (_widthBox, _heightBox) = (MakeResolutionBox(ProjectResolution.DefaultWidth), MakeResolutionBox(ProjectResolution.DefaultHeight));
        _widthBox.ValueChanged += (_, _) => UpdateNewPage();
        _heightBox.ValueChanged += (_, _) => UpdateNewPage();

        _folderBox = new TextBox { FontSize = 12, HorizontalAlignment = HorizontalAlignment.Stretch };
        _folderBox.TextChanged += (_, _) => UpdateNewPage();
        _folderBox.AddHandler(InputElement.KeyDownEvent, (_, _) => _folderChosenByUser = true, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        var browse = new Button
        {
            Content = StartupIcons.Labeled(StartupIcons.FolderOpen, "Browse...", fontSize: 11),
            Padding = new Thickness(12, 6),
            Margin = new Thickness(8, 0, 0, 0),
        };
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

        _previewText = new TextBlock { FontSize = 11, Foreground = ThemeColors.Neutral[13], TextWrapping = TextWrapping.Wrap };
        _noteText = new TextBlock { FontSize = 11, Foreground = ThemeColors.Neutral[10], TextWrapping = TextWrapping.Wrap };
        _errorText = new TextBlock { FontSize = 11, Foreground = ThemeColors.Danger[10], TextWrapping = TextWrapping.Wrap };

        var back = new Button { Content = StartupIcons.Labeled(StartupIcons.Back, "Back"), Padding = new Thickness(16, 7) };
        back.Click += (_, _) => ShowPage(StartupPage.Home);
        _createButton = new Button
        {
            Content = StartupIcons.Labeled(StartupIcons.Check, "Create", ThemeColors.Neutral[15]),
            Padding = new Thickness(16, 7),
            Background = ThemeColors.Primary[8],
            Foreground = ThemeColors.Neutral[15],
        };
        _createButton.Click += (_, _) => CreateProject();

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0),
            Children = { back, _createButton },
        };

        Control Field(IconDrawAction icon, string label, Control control) =>
            new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 7,
                        Children =
                        {
                            StartupIcons.Make(icon, ThemeColors.Neutral[11], 13),
                            new TextBlock { Text = label, FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = ThemeColors.Neutral[14], VerticalAlignment = VerticalAlignment.Center },
                        },
                    },
                    control,
                },
            };

        var heading = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Children =
            {
                StartupIcons.Make(StartupIcons.Project, ThemeColors.Primary[9], 20),
                new TextBlock { Text = "New project", FontSize = 16, FontWeight = FontWeight.SemiBold, Foreground = ThemeColors.Neutral[15], VerticalAlignment = VerticalAlignment.Center },
            },
        };

        return new ScrollViewer
        {
            Content = new StackPanel
            {
                Spacing = 16,
                Margin = new Thickness(28, 24, 28, 16),
                Children =
                {
                    heading,
                    Field(StartupIcons.Pencil, "Name", _nameBox),
                    Field(StartupIcons.Clock, "Frame rate", _rateBox),
                    MakeField(StartupIcons.Project, "Resolution", ResolutionRow(_widthBox, _heightBox)),
                    MakeField(StartupIcons.Disk, "Audio sample rate", _sampleBox),
                    Field(StartupIcons.Folder, "Location", folderRow),
                    new StackPanel
                    {
                        Spacing = 2,
                        Children = { new TextBlock { Text = "Will be saved as:", FontSize = 11, Foreground = ThemeColors.Neutral[10] }, _previewText, _noteText, _errorText },
                    },
                    buttons,
                },
            },
        };
    }

    // ---- resolution inputs (shared by the New and Edit pages) ----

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

    private static Control ResolutionRow(NumericUpDown width, NumericUpDown height) =>
        new StackPanel
        {
            Spacing = 4,
            Children =
            {
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 10,
                    Children =
                    {
                        width,
                        new TextBlock { Text = "x", FontSize = 12, Foreground = ThemeColors.Neutral[11], VerticalAlignment = VerticalAlignment.Center },
                        height,
                        new TextBlock { Text = "pixels (width x height)", FontSize = 11, Foreground = ThemeColors.Neutral[10], VerticalAlignment = VerticalAlignment.Center },
                    },
                },
                new TextBlock
                {
                    Text = $"From {ProjectResolution.Min} x {ProjectResolution.Min} up to {ProjectResolution.Max} x {ProjectResolution.Max}.",
                    FontSize = 11,
                    Foreground = ThemeColors.Neutral[10],
                },
            },
        };

    /// <summary>The chosen size, or null while a box is empty / unreadable / out of range.</summary>
    private static (int Width, int Height)? ReadResolution(NumericUpDown width, NumericUpDown height)
    {
        if (width.Value is not decimal w || height.Value is not decimal h)
            return null;

        int wi = (int)Math.Round(w), hi = (int)Math.Round(h);
        return ProjectResolution.IsValid(wi, hi) ? (wi, hi) : null;
    }

    private static Control MakeField(IconDrawAction icon, string label, Control control) =>
        new StackPanel
        {
            Spacing = 4,
            Children =
            {
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 7,
                    Children =
                    {
                        StartupIcons.Make(icon, ThemeColors.Neutral[11], 13),
                        new TextBlock { Text = label, FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = ThemeColors.Neutral[14], VerticalAlignment = VerticalAlignment.Center },
                    },
                },
                control,
            },
        };

    private static string FrameRateLabel(FrameRate rate) => rate.ToString()[3..].Replace('_', '.') + " fps";

    private FrameRate SelectedFrameRate => _rateBox.SelectedIndex >= 0 && _rateBox.SelectedIndex < FrameRates.Length ? FrameRates[_rateBox.SelectedIndex] : FrameRate.Fps30;

    private NewProjectCheck CurrentCheck() => NewProjectValidator.Check(_nameBox.Text, _folderBox.Text);

    private void UpdateNewPage()
    {
        if (_previewText == null)
            return;

        NewProjectCheck check = CurrentCheck();
        _errorText.Text = string.Empty;
        _noteText.Text = string.Empty;
        bool sizeOk = ReadResolution(_widthBox, _heightBox) != null;
        _createButton.IsEnabled = check.Problem == NewProjectProblem.None && sizeOk && !_busy;

        if (check.Problem == NewProjectProblem.None)
        {
            _previewText.Text = check.FinalPath;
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

    private void ShowPage(StartupPage page)
    {
        _page = page;
        _host.Content = page switch
        {
            StartupPage.New => _newPage,
            StartupPage.Edit => _editPage,
            _ => _homePage,
        };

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
        _editNameBox = new TextBox { FontSize = 12 };
        _editSampleBox = MakeSampleRateBox(ProjectAudio.DefaultSampleRate);
        _editRateBox = new ComboBox { ItemsSource = FrameRates.Select(FrameRateLabel).ToList(), MinWidth = 160, FontSize = 12 };
        _editWidthBox = MakeResolutionBox(ProjectResolution.DefaultWidth);
        _editHeightBox = MakeResolutionBox(ProjectResolution.DefaultHeight);

        _editTitle = new TextBlock { FontSize = 11, Foreground = ThemeColors.Neutral[10], TextWrapping = TextWrapping.Wrap };
        _editPath = new TextBlock { FontSize = 11, Foreground = ThemeColors.Neutral[13], TextWrapping = TextWrapping.Wrap };
        _editNote = new TextBlock { FontSize = 11, Foreground = ThemeColors.Warning[8], TextWrapping = TextWrapping.Wrap };
        _editError = new TextBlock { FontSize = 11, Foreground = ThemeColors.Danger[10], TextWrapping = TextWrapping.Wrap };

        var back = new Button { Content = StartupIcons.Labeled(StartupIcons.Back, "Back"), Padding = new Thickness(16, 7) };
        back.Click += (_, _) => ShowPage(StartupPage.Home);
        _editSaveButton = new Button
        {
            Content = StartupIcons.Labeled(StartupIcons.Check, "Save changes", ThemeColors.Neutral[15]),
            Padding = new Thickness(16, 7),
            Background = ThemeColors.Primary[8],
            Foreground = ThemeColors.Neutral[15],
        };
        _editSaveButton.Click += (_, _) => SaveEdit();

        _editNameBox.TextChanged += (_, _) => UpdateEditPage();
        _editRateBox.SelectionChanged += (_, _) => UpdateEditPage();
        _editSampleBox.SelectionChanged += (_, _) => UpdateEditPage();
        _editWidthBox.ValueChanged += (_, _) => UpdateEditPage();
        _editHeightBox.ValueChanged += (_, _) => UpdateEditPage();

        var heading = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Children =
            {
                StartupIcons.Make(StartupIcons.Pencil, ThemeColors.Primary[9], 20),
                new TextBlock { Text = "Edit project", FontSize = 16, FontWeight = FontWeight.SemiBold, Foreground = ThemeColors.Neutral[15], VerticalAlignment = VerticalAlignment.Center },
            },
        };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0),
            Children = { back, _editSaveButton },
        };

        return new ScrollViewer
        {
            Content = new StackPanel
            {
                Spacing = 16,
                Margin = new Thickness(28, 24, 28, 16),
                Children =
                {
                    heading,
                    MakeField(StartupIcons.Pencil, "Name", _editNameBox),
                    MakeField(StartupIcons.Clock, "Frame rate", _editRateBox),
                    MakeField(StartupIcons.Project, "Resolution", ResolutionRow(_editWidthBox, _editHeightBox)),
                    MakeField(StartupIcons.Disk, "Audio sample rate", _editSampleBox),
                    new StackPanel
                    {
                        Spacing = 2,
                        Children = { new TextBlock { Text = "Project file:", FontSize = 11, Foreground = ThemeColors.Neutral[10] }, _editPath, _editTitle, _editNote },
                    },
                    new TextBlock
                    {
                        Text = "The changes are written to the project file. The previous version is kept next to it as a .bak file.",
                        FontSize = 11,
                        Foreground = ThemeColors.Neutral[10],
                        TextWrapping = TextWrapping.Wrap,
                    },
                    _editError,
                    buttons,
                },
            },
        };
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
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            else if (Path.GetDirectoryName(path) is { } dir && Directory.Exists(dir))
                Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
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
            if (_page is StartupPage.New or StartupPage.Edit)
            {
                ShowPage(StartupPage.Home);
                e.Handled = true;
            }
            else if (!string.IsNullOrEmpty(_searchBox.Text))
            {
                _searchBox.Text = string.Empty;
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
            else if (_selectedPath != null)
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
