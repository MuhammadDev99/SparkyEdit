namespace SparkyEdit.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Helpers;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

/// <summary>
/// AI Models management page shared by <see cref="StartupWindow"/> and the floating in-editor <c>AiModelsWindow</c>.
/// Driven directly by <see cref="AiInstallService"/> and <see cref="SettingsStore"/>.
/// Obeys StartupWindow Rule 1: never touches the editor engine or any AI worker client.
/// </summary>
internal sealed class StartupAiModelsPage : DockPanel, IDisposable
{
    private enum AiFilter
    {
        All,
        Installed,
        Available,
    }

    private sealed class CardViewRefs
    {
        public AiPackageState LastState { get; set; }
        public TextBlock? ProgressStageLabel { get; set; }
        public TextBlock? ProgressPercentLabel { get; set; }
        public ColumnDefinition? ProgressFillCol { get; set; }
        public ColumnDefinition? ProgressRestCol { get; set; }
        public Border? ProgressFillBar { get; set; }
    }

    private readonly Dictionary<string, CardViewRefs> _cardRefs = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _confirmUninstallIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _uninstallingIds = new(StringComparer.OrdinalIgnoreCase);

    private AiFilter _filter = AiFilter.All;
    private bool _disposed;

    private readonly TextBlock _summaryText;
    private readonly Button _hfAccountButton;
    private readonly TextBlock _hfAccountButtonText;
    private readonly TextBlock _gpuText;
    private readonly Border _gpuBadge;
    private readonly TextBlock _gpuBadgeText;
    private readonly TextBlock _folderText;
    private readonly TextBlock _diskFreeText;
    private readonly Button _changeFolderButton;
    private readonly StackPanel _filterRow;
    private readonly Panel _cardsHost;

    public StartupAiModelsPage(bool showBackButton = true)
    {
        Background = Brushes.Transparent;

        foreach (AiPackageSpec spec in AiPackageCatalog.All)
            _cardRefs[spec.Id] = new CardViewRefs();

        // ---- Header ----
        var headingStack = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Text = "AI Models",
                    FontSize = 18,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = ThemeColors.Neutral[15],
                },
                new TextBlock
                {
                    Text = "Optional local AI tools — each installs into its own isolated Python environment.",
                    FontSize = 12,
                    Foreground = ThemeColors.Neutral[10],
                },
            },
        };

        var headerLeft = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 14,
            VerticalAlignment = VerticalAlignment.Center,
        };

        if (showBackButton)
        {
            var backButton = CreateButton(
                StartupIcons.Labeled(StartupIcons.Back, "Back", ThemeColors.Neutral[13], 14, 7, 13),
                fill: Brushes.Transparent,
                fillHover: ThemeColors.Neutral[3],
                fillPressed: ThemeColors.Neutral[4],
                border: Brushes.Transparent,
                borderHover: ThemeColors.Neutral[5],
                foreground: ThemeColors.Neutral[14],
                height: 32,
                padding: new Thickness(10, 0),
                radius: 7);
            backButton.VerticalAlignment = VerticalAlignment.Center;
            backButton.Click += (_, _) => BackRequested?.Invoke();
            headerLeft.Children.Add(backButton);
        }
        headerLeft.Children.Add(headingStack);

        _summaryText = new TextBlock
        {
            FontSize = 12,
            Foreground = ThemeColors.Neutral[11],
            VerticalAlignment = VerticalAlignment.Center,
        };

        _hfAccountButtonText = new TextBlock
        {
            Text = "Hugging Face",
            FontSize = 11.5,
            FontWeight = FontWeight.Medium,
            Foreground = ThemeColors.Neutral[13],
            VerticalAlignment = VerticalAlignment.Center,
        };
        _hfAccountButton = CreateButton(
            _hfAccountButtonText,
            fill: ThemeColors.Neutral[3],
            fillHover: ThemeColors.Neutral[4],
            fillPressed: ThemeColors.Neutral[5],
            border: ThemeColors.Neutral[5],
            borderHover: ThemeColors.Neutral[7],
            foreground: ThemeColors.Neutral[13],
            height: 26,
            padding: new Thickness(10, 0),
            radius: 6);
        _hfAccountButton.VerticalAlignment = VerticalAlignment.Center;
        ToolTip.SetTip(_hfAccountButton, "Manage your Hugging Face token for gated AI models");
        _hfAccountButton.Click += async (_, _) =>
        {
            await AiHfAuthDialog.ShowAsync(TopLevel.GetTopLevel(this) as Window, null, "krea/Krea-2-Turbo");
            if (!_disposed)
                UpdateHfAccountButton();
        };

        var headerRight = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _summaryText, _hfAccountButton },
        };

        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 16,
            Margin = new Thickness(20, 16, 20, 10),
        };
        Grid.SetColumn(headerLeft, 0);
        Grid.SetColumn(headerRight, 1);
        header.Children.Add(headerLeft);
        header.Children.Add(headerRight);

        // ---- System & Storage Strip ----
        Control gpuIcon = StartupIcons.Make(StartupIcons.Chip, ThemeColors.Neutral[10], 16);
        _gpuText = new TextBlock
        {
            Text = "Detecting GPU...",
            FontSize = 12,
            Foreground = ThemeColors.Neutral[13],
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _gpuBadgeText = new TextBlock
        {
            Text = "Checking",
            FontSize = 11,
            FontWeight = FontWeight.Medium,
            Foreground = ThemeColors.Neutral[11],
            VerticalAlignment = VerticalAlignment.Center,
        };
        _gpuBadge = new Border
        {
            Background = ThemeColors.Neutral[2],
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _gpuBadgeText,
        };

        var gpuCell = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            ColumnSpacing = 9,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(gpuIcon, 0);
        Grid.SetColumn(_gpuText, 1);
        Grid.SetColumn(_gpuBadge, 2);
        gpuCell.Children.Add(gpuIcon);
        gpuCell.Children.Add(_gpuText);
        gpuCell.Children.Add(_gpuBadge);

        var stripDivider = new Border
        {
            Width = 1,
            Margin = new Thickness(14, 2),
            Background = ThemeColors.Neutral[4],
        };

        Control folderIcon = StartupIcons.Make(StartupIcons.Folder, ThemeColors.Neutral[10], 15);
        _folderText = new TextBlock
        {
            FontSize = 12,
            Foreground = ThemeColors.Neutral[13],
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _diskFreeText = new TextBlock
        {
            FontSize = 11,
            Foreground = ThemeColors.Neutral[10],
            VerticalAlignment = VerticalAlignment.Center,
        };
        _changeFolderButton = CreateButton(
            new TextBlock { Text = "Change...", FontSize = 12, Foreground = ThemeColors.Neutral[13], VerticalAlignment = VerticalAlignment.Center },
            fill: ThemeColors.Neutral[3],
            fillHover: ThemeColors.Neutral[4],
            fillPressed: ThemeColors.Neutral[5],
            border: ThemeColors.Neutral[5],
            borderHover: ThemeColors.Neutral[7],
            foreground: ThemeColors.Neutral[13],
            height: 26,
            padding: new Thickness(10, 0),
            radius: 6);
        _changeFolderButton.Click += async (_, _) => await PickInstallFolderAsync();

        var storageCell = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"),
            ColumnSpacing = 9,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(folderIcon, 0);
        Grid.SetColumn(_folderText, 1);
        Grid.SetColumn(_diskFreeText, 2);
        Grid.SetColumn(_changeFolderButton, 3);
        storageCell.Children.Add(folderIcon);
        storageCell.Children.Add(_folderText);
        storageCell.Children.Add(_diskFreeText);
        storageCell.Children.Add(_changeFolderButton);

        var systemGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,*"),
        };
        Grid.SetColumn(gpuCell, 0);
        Grid.SetColumn(stripDivider, 1);
        Grid.SetColumn(storageCell, 2);
        systemGrid.Children.Add(gpuCell);
        systemGrid.Children.Add(stripDivider);
        systemGrid.Children.Add(storageCell);

        var systemStrip = new Border
        {
            Margin = new Thickness(20, 0, 20, 10),
            Padding = new Thickness(12, 9),
            CornerRadius = new CornerRadius(8),
            Background = ThemeColors.Neutral[1],
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(1),
            Child = systemGrid,
        };

        // ---- Filter Bar ----
        _filterRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var filterNote = new TextBlock
        {
            Text = "Downloads resume automatically and share cached runtimes.",
            FontSize = 11,
            Foreground = ThemeColors.Neutral[9],
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
        };

        var filterBar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 12,
            Margin = new Thickness(20, 0, 20, 10),
        };
        Grid.SetColumn(_filterRow, 0);
        Grid.SetColumn(filterNote, 1);
        filterBar.Children.Add(_filterRow);
        filterBar.Children.Add(filterNote);

        // ---- Scrollable Card Grid ----
        _cardsHost = new StackPanel
        {
            Margin = new Thickness(20, 0, 20, 16),
        };
        var scrollViewer = new ScrollViewer
        {
            Content = _cardsHost,
        };

        SetDock(header, Dock.Top);
        SetDock(systemStrip, Dock.Top);
        SetDock(filterBar, Dock.Top);
        Children.Add(header);
        Children.Add(systemStrip);
        Children.Add(filterBar);
        Children.Add(scrollViewer);

        AiInstallService.Instance.Changed += OnServiceChanged;
        SettingsStore.Instance.Changed += OnSettingsChanged;

        UpdateStorageReadout();
        UpdateGpuStrip();
        UpdateHfAccountButton();
        RebuildAll();
    }

    public event Action? BackRequested;

    public event Action<int, int>? CountsChanged;

    public (int Installed, int Total) Counts
    {
        get
        {
            (int installed, int total, _) = AiInstallService.Instance.GetSummary();
            return (installed, total);
        }
    }

    public void OnShown()
    {
        AiInstallService.Instance.RefreshFromDisk();
        UpdateStorageReadout();
        UpdateHfAccountButton();
        _ = AiInstallService.Instance.EnsureHardwareProbedAsync();
        RebuildAll();
    }

    /// <summary>Unsubscribes UI listeners only; active background downloads continue across window hand-off.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        AiInstallService.Instance.Changed -= OnServiceChanged;
        SettingsStore.Instance.Changed -= OnSettingsChanged;
    }

    private void OnSettingsChanged(AppSettings _)
    {
        if (_disposed)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
                UpdateStorageReadout();
        });
    }

    private void OnServiceChanged(string? packageId)
    {
        if (_disposed)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed)
                return;

            if (packageId != null && _cardRefs.TryGetValue(packageId, out CardViewRefs? refs))
            {
                AiPackageSnapshot snap = AiInstallService.Instance.GetSnapshot(packageId);
                if (refs.LastState == snap.State && snap.State is AiPackageState.Installing or AiPackageState.Repairing)
                {
                    UpdateCardProgressInPlace(refs, snap);
                    return;
                }
            }

            UpdateStorageReadout();
            UpdateGpuStrip();
            RebuildAll();
        });
    }

    // =========================================================================
    // HARDWARE & STORAGE STRIP
    // =========================================================================

    private void UpdateGpuStrip()
    {
        AiHardwareInfo hw = AiInstallService.Instance.Hardware;

        switch (hw.Status)
        {
            case AiHardwareStatus.Detecting:
                _gpuText.Text = "Detecting GPU...";
                ToolTip.SetTip(_gpuText, null);
                ApplyPillStyle(_gpuBadge, _gpuBadgeText, "Checking", ThemeColors.Neutral);
                break;

            case AiHardwareStatus.NvidiaReady:
                string vramText = hw.VramGb > 0 ? $" • {hw.VramGb:0.#} GB VRAM" : string.Empty;
                string drvText = hw.DriverVersion > 0 ? $" (Driver {hw.DriverVersion:0.##})" : string.Empty;
                _gpuText.Text = hw.GpuName + vramText;
                ToolTip.SetTip(_gpuText, hw.GpuName + vramText + drvText);
                ApplyPillStyle(_gpuBadge, _gpuBadgeText, "CUDA Ready", ThemeColors.Success);
                break;

            case AiHardwareStatus.NvidiaPascal:
                string pascalVram = hw.VramGb > 0 ? $" • {hw.VramGb:0.#} GB VRAM" : string.Empty;
                _gpuText.Text = hw.GpuName + pascalVram;
                ToolTip.SetTip(_gpuText, $"{hw.GpuName} (CUDA 12.6 profile)");
                ApplyPillStyle(_gpuBadge, _gpuBadgeText, "CUDA 12.6", ThemeColors.Success);
                break;

            case AiHardwareStatus.NvidiaDriverOld:
                _gpuText.Text = $"{hw.GpuName} • Driver {hw.DriverVersion:0.##}";
                ToolTip.SetTip(_gpuText, "NVIDIA driver 550+ (570+ for RTX 50) is recommended for CUDA acceleration.");
                ApplyPillStyle(_gpuBadge, _gpuBadgeText, "Driver Update", ThemeColors.Warning);
                break;

            default:
                _gpuText.Text = "No NVIDIA GPU detected (CPU mode)";
                ToolTip.SetTip(_gpuText, "Tools without CUDA-only kernels can still run on CPU, though slower.");
                ApplyPillStyle(_gpuBadge, _gpuBadgeText, "CPU Mode", ThemeColors.Neutral);
                break;
        }
    }

    private async System.Threading.Tasks.Task PickInstallFolderAsync()
    {
        if (AiInstallService.Instance.HasActiveInstalls)
            return;

        string current = SparkyPaths.AiModelsRoot;
        string? start = Directory.Exists(current) ? current : Path.GetDirectoryName(current);
        string? picked = await SparkyDialogs.PickFolderAsync("Choose where AI models are stored", start);
        if (string.IsNullOrWhiteSpace(picked) || _disposed)
            return;

        string resolved = SparkyPaths.PrepareAiModelsFolder(picked);
        SettingsStore.Instance.Update(s => s with { AiModelsFolder = resolved });
    }

    private void UpdateStorageReadout()
    {
        string folder = SparkyPaths.AiModelsRoot;
        _folderText.Text = TrimMiddle(folder, 44);
        ToolTip.SetTip(_folderText, folder);

        bool busy = AiInstallService.Instance.HasActiveInstalls;
        _changeFolderButton.IsEnabled = !busy;
        _changeFolderButton.Opacity = busy ? 0.45 : 1.0;
        ToolTip.SetTip(_changeFolderButton, busy ? "Cannot change AI models folder while an install is running." : "Choose where AI models and Python runtimes are stored.");

        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(folder));
            if (!string.IsNullOrWhiteSpace(root))
            {
                var drive = new DriveInfo(root);
                if (drive.IsReady)
                {
                    double freeGb = drive.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
                    _diskFreeText.Text = $"{freeGb:0.#} GB free";
                    _diskFreeText.Foreground = freeGb < 12 ? ThemeColors.Warning[11] : ThemeColors.Neutral[10];
                    return;
                }
            }
        }
        catch { }

        _diskFreeText.Text = string.Empty;
    }

    // =========================================================================
    // REBUILD & SUMMARY
    // =========================================================================

    private void RebuildAll()
    {
        UpdateSummary();
        RebuildFilterBar();
        RebuildCards();
    }

    private void UpdateSummary()
    {
        (int installed, int total, long totalBytes) = AiInstallService.Instance.GetSummary();
        double usedGb = totalBytes / (1024.0 * 1024.0 * 1024.0);
        _summaryText.Text = $"{installed} of {total} installed • {usedGb:0.0} GB used";
        CountsChanged?.Invoke(installed, total);
    }

    private void RebuildFilterBar()
    {
        _filterRow.Children.Clear();
        int total = AiPackageCatalog.All.Count;
        int installed = AiPackageCatalog.All.Count(s => AiInstallService.Instance.GetSnapshot(s.Id).State == AiPackageState.Installed);
        int available = total - installed;

        _filterRow.Children.Add(MakeFilterChip(AiFilter.All, $"All ({total})"));
        _filterRow.Children.Add(MakeFilterChip(AiFilter.Installed, $"Installed ({installed})"));
        _filterRow.Children.Add(MakeFilterChip(AiFilter.Available, $"Available ({available})"));
    }

    private Button MakeFilterChip(AiFilter filter, string label)
    {
        bool active = _filter == filter;
        IBrush fill = active ? ThemeColors.Primary[2] : ThemeColors.Neutral[2];
        IBrush fillHover = active ? ThemeColors.Primary[3] : ThemeColors.Neutral[3];
        IBrush fillPressed = active ? ThemeColors.Primary[4] : ThemeColors.Neutral[4];
        IBrush border = active ? ThemeColors.Primary[4] : ThemeColors.Neutral[4];
        IBrush borderHover = active ? ThemeColors.Primary[5] : ThemeColors.Neutral[5];
        IBrush fg = active ? ThemeColors.Primary[11] : ThemeColors.Neutral[11];

        var text = new TextBlock
        {
            Text = label,
            FontSize = 12,
            FontWeight = active ? FontWeight.SemiBold : FontWeight.Medium,
            Foreground = fg,
            VerticalAlignment = VerticalAlignment.Center,
        };

        Button btn = CreateButton(
            text,
            fill: fill,
            fillHover: fillHover,
            fillPressed: fillPressed,
            border: border,
            borderHover: borderHover,
            foreground: fg,
            height: 28,
            padding: new Thickness(12, 0),
            radius: 14);
        btn.Click += (_, _) =>
        {
            if (_filter == filter)
                return;
            _filter = filter;
            RebuildFilterBar();
            RebuildCards();
        };
        return btn;
    }

    private void RebuildCards()
    {
        foreach (CardViewRefs refs in _cardRefs.Values)
        {
            refs.ProgressStageLabel = null;
            refs.ProgressPercentLabel = null;
            refs.ProgressFillCol = null;
            refs.ProgressRestCol = null;
            refs.ProgressFillBar = null;
        }

        _cardsHost.Children.Clear();

        List<AiPackageSpec> visible = _filter switch
        {
            AiFilter.Installed => AiPackageCatalog.All.Where(s => AiInstallService.Instance.GetSnapshot(s.Id).State == AiPackageState.Installed).ToList(),
            AiFilter.Available => AiPackageCatalog.All.Where(s => AiInstallService.Instance.GetSnapshot(s.Id).State != AiPackageState.Installed).ToList(),
            _ => AiPackageCatalog.All.ToList(),
        };

        if (visible.Count == 0)
        {
            _cardsHost.Children.Add(BuildEmptyState());
            return;
        }

        int rows = (visible.Count + 1) / 2;
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            ColumnSpacing = 12,
            RowSpacing = 12,
        };
        for (int r = 0; r < rows; r++)
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

        for (int i = 0; i < visible.Count; i++)
        {
            AiPackageSpec spec = visible[i];
            AiPackageSnapshot snap = AiInstallService.Instance.GetSnapshot(spec.Id);
            Control card = BuildCard(spec, snap, _cardRefs[spec.Id]);
            Grid.SetRow(card, i / 2);
            Grid.SetColumn(card, i % 2);
            grid.Children.Add(card);
        }

        _cardsHost.Children.Add(grid);
    }

    private Control BuildEmptyState()
    {
        string message = _filter == AiFilter.Installed
            ? "No AI models are installed yet."
            : "Every available AI model is already installed.";

        var showAll = CreateButton(
            new TextBlock { Text = "Show all models", FontSize = 12, FontWeight = FontWeight.Medium, Foreground = ThemeColors.Neutral[14], VerticalAlignment = VerticalAlignment.Center },
            fill: ThemeColors.Neutral[3],
            fillHover: ThemeColors.Neutral[4],
            fillPressed: ThemeColors.Neutral[5],
            border: ThemeColors.Neutral[5],
            borderHover: ThemeColors.Neutral[7],
            foreground: ThemeColors.Neutral[14],
            height: 32,
            padding: new Thickness(14, 0),
            radius: 7);
        showAll.HorizontalAlignment = HorizontalAlignment.Center;
        showAll.Click += (_, _) =>
        {
            _filter = AiFilter.All;
            RebuildFilterBar();
            RebuildCards();
        };

        return new Border
        {
            Margin = new Thickness(0, 12, 0, 0),
            Padding = new Thickness(24, 36),
            CornerRadius = new CornerRadius(10),
            Background = ThemeColors.Neutral[1],
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(1),
            Child = new StackPanel
            {
                Spacing = 12,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children =
                {
                    StartupIcons.Make(StartupIcons.Sparkles, ThemeColors.Neutral[9], 28),
                    new TextBlock
                    {
                        Text = message,
                        FontSize = 14,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = ThemeColors.Neutral[13],
                        HorizontalAlignment = HorizontalAlignment.Center,
                    },
                    showAll,
                },
            },
        };
    }

    // =========================================================================
    // CARD BUILDER
    // =========================================================================

    private Control BuildCard(AiPackageSpec spec, AiPackageSnapshot snap, CardViewRefs refs)
    {
        refs.LastState = snap.State;
        (IconDrawAction icon, ColorRamp accent) = VisualOf(spec.Id);

        var iconBox = new Border
        {
            Width = 38,
            Height = 38,
            CornerRadius = new CornerRadius(9),
            Background = accent[2],
            BorderBrush = accent[4],
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new IconView(icon, 19)
            {
                IconColor = accent[11],
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };

        var titleStack = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Text = spec.Title,
                    FontSize = 14,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = ThemeColors.Neutral[15],
                    TextTrimming = TextTrimming.CharacterEllipsis,
                },
                new TextBlock
                {
                    Text = spec.ModelName,
                    FontSize = 11,
                    Foreground = ThemeColors.Neutral[10],
                    TextTrimming = TextTrimming.CharacterEllipsis,
                },
            },
        };

        Control statusPill = BuildStatusPill(snap);
        statusPill.VerticalAlignment = VerticalAlignment.Top;

        var cardHeader = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            ColumnSpacing = 11,
        };
        Grid.SetColumn(iconBox, 0);
        Grid.SetColumn(titleStack, 1);
        Grid.SetColumn(statusPill, 2);
        cardHeader.Children.Add(iconBox);
        cardHeader.Children.Add(titleStack);
        cardHeader.Children.Add(statusPill);

        var description = new TextBlock
        {
            Text = spec.Description,
            FontSize = 12,
            Foreground = ThemeColors.Neutral[11],
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 34,
        };

        string sizeText = snap.State == AiPackageState.Installed && snap.Receipt is { DiskBytes: > 0 }
            ? $"{snap.Receipt.DiskBytes / (1024.0 * 1024.0 * 1024.0):0.0} GB"
            : $"~{spec.EstimatedSizeGb:0.0} GB";
        string runtimeText = snap.State == AiPackageState.Installed && snap.Receipt != null
            ? $"Python {spec.PythonVersion} • {AiHardwareProbe.ProfileLabel(snap.Receipt.Profile)}"
            : $"Python {spec.PythonVersion} • Isolated";

        AiCompatInfo compat = AiHardwareProbe.Evaluate(spec, AiInstallService.Instance.Hardware);
        Border compatPill = MakePill(compat.Badge, RampOf(compat.Level));
        ToolTip.SetTip(compatPill, compat.Tooltip);

        var badges = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            ItemSpacing = 6,
            LineSpacing = 6,
            Children =
            {
                MakeIconPill(StartupIcons.Disk, sizeText, ThemeColors.Neutral),
                MakePill(runtimeText, ThemeColors.Neutral),
                compatPill,
            },
        };

        var body = new StackPanel
        {
            Spacing = 12,
            Children = { cardHeader, description, badges },
        };

        if (snap.State is AiPackageState.Installing or AiPackageState.Repairing or AiPackageState.Queued or AiPackageState.Paused)
            body.Children.Add(BuildProgressStrip(snap, refs));

        if (!string.IsNullOrWhiteSpace(snap.ErrorText))
        {
            body.Children.Add(new Border
            {
                Background = ThemeColors.Danger[1],
                BorderBrush = ThemeColors.Danger[3],
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(9, 6),
                Child = new TextBlock
                {
                    Text = snap.ErrorText,
                    FontSize = 11,
                    Foreground = ThemeColors.Danger[11],
                    TextWrapping = TextWrapping.Wrap,
                    MaxLines = 3,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                },
            });
        }

        Control footer = BuildCardFooter(spec, snap, compat);
        footer.VerticalAlignment = VerticalAlignment.Bottom;

        var cardLayout = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto"),
            RowSpacing = 14,
        };
        Grid.SetRow(body, 0);
        Grid.SetRow(footer, 1);
        cardLayout.Children.Add(body);
        cardLayout.Children.Add(footer);

        var card = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = ThemeColors.Neutral[1],
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(1),
            Padding = new Thickness(16),
            Child = cardLayout,
        };
        card.PointerEntered += (_, _) => card.BorderBrush = ThemeColors.Neutral[6];
        card.PointerExited += (_, _) => card.BorderBrush = ThemeColors.Neutral[4];
        return card;
    }

    private static Control BuildStatusPill(AiPackageSnapshot snap) => snap.State switch
    {
        AiPackageState.Installed => MakeIconPill(StartupIcons.Check, "Installed", ThemeColors.Success, bold: true),
        AiPackageState.Queued => MakePill("Queued", ThemeColors.Neutral, bold: true),
        AiPackageState.Installing => MakePill("Installing...", ThemeColors.Primary, bold: true),
        AiPackageState.Repairing => MakePill("Repairing...", ThemeColors.Primary, bold: true),
        AiPackageState.Paused => MakeIconPill(StartupIcons.Pause, "Paused", ThemeColors.Warning, bold: true),
        AiPackageState.Failed => MakeIconPill(StartupIcons.Warning, "Failed", ThemeColors.Danger, bold: true),
        _ => MakePill("Not installed", ThemeColors.Neutral),
    };

    private static Control BuildProgressStrip(AiPackageSnapshot snap, CardViewRefs refs)
    {
        double clamped = Math.Clamp(snap.Progress, 0.0, 1.0);
        int pct = (int)Math.Round(clamped * 100);
        bool paused = snap.State == AiPackageState.Paused;

        var stageLabel = new TextBlock
        {
            Text = snap.StageText,
            FontSize = 11,
            Foreground = ThemeColors.Neutral[12],
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var pctLabel = new TextBlock
        {
            Text = snap.State == AiPackageState.Queued ? "Waiting" : (paused && clamped <= 0.005 ? "Paused" : $"{pct}%"),
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Foreground = paused ? ThemeColors.Warning[11] : ThemeColors.Primary[10],
            VerticalAlignment = VerticalAlignment.Center,
        };

        var labelRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        Grid.SetColumn(stageLabel, 0);
        Grid.SetColumn(pctLabel, 1);
        labelRow.Children.Add(stageLabel);
        labelRow.Children.Add(pctLabel);

        var fillCol = new ColumnDefinition(clamped, GridUnitType.Star);
        var restCol = new ColumnDefinition(Math.Max(0.0, 1.0 - clamped), GridUnitType.Star);

        var fillBar = new Border
        {
            Height = 6,
            CornerRadius = new CornerRadius(3),
            Background = paused ? ThemeColors.Warning[8] : ThemeColors.Primary[8],
            IsVisible = clamped > 0.002,
        };

        var barGrid = new Grid();
        barGrid.ColumnDefinitions.Add(fillCol);
        barGrid.ColumnDefinitions.Add(restCol);
        Grid.SetColumn(fillBar, 0);
        barGrid.Children.Add(fillBar);

        var track = new Border
        {
            Height = 6,
            CornerRadius = new CornerRadius(3),
            Background = ThemeColors.Neutral[3],
            ClipToBounds = true,
            Child = barGrid,
        };

        refs.ProgressStageLabel = stageLabel;
        refs.ProgressPercentLabel = pctLabel;
        refs.ProgressFillCol = fillCol;
        refs.ProgressRestCol = restCol;
        refs.ProgressFillBar = fillBar;

        return new StackPanel { Spacing = 6, Children = { labelRow, track } };
    }

    private Control BuildCardFooter(AiPackageSpec spec, AiPackageSnapshot snap, AiCompatInfo compat)
    {
        if (snap.State is AiPackageState.Queued or AiPackageState.Installing or AiPackageState.Repairing)
        {
            Button pauseBtn = CreateButton(
                StartupIcons.Labeled(StartupIcons.Pause, "Pause", ThemeColors.Neutral[13], 13, 7, 12.5),
                fill: ThemeColors.Neutral[3],
                fillHover: ThemeColors.Neutral[4],
                fillPressed: ThemeColors.Neutral[5],
                border: ThemeColors.Neutral[5],
                borderHover: ThemeColors.Neutral[7],
                foreground: ThemeColors.Neutral[13],
                height: 34,
                padding: new Thickness(12, 0),
                radius: 7);
            pauseBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
            pauseBtn.HorizontalContentAlignment = HorizontalAlignment.Center;
            ToolTip.SetTip(pauseBtn, "Pause download and keep progress on disk");
            pauseBtn.Click += (_, _) => AiInstallService.Instance.Pause(spec.Id);

            return MakeFooterPair(pauseBtn, MakeDangerCancelButton(spec.Id));
        }

        if (snap.State == AiPackageState.Paused)
        {
            Button resumeBtn = CreateButton(
                StartupIcons.Labeled(StartupIcons.Play, "Resume", ThemeColors.OnStrong, 13, 7, 12.5),
                fill: ThemeColors.Primary[8],
                fillHover: ThemeColors.Primary[9],
                fillPressed: ThemeColors.Primary[7],
                border: Brushes.Transparent,
                borderHover: Brushes.Transparent,
                foreground: ThemeColors.OnStrong,
                height: 34,
                padding: new Thickness(12, 0),
                radius: 7,
                semiBold: true);
            resumeBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
            resumeBtn.HorizontalContentAlignment = HorizontalAlignment.Center;
            ToolTip.SetTip(resumeBtn, "Resume download from where it paused");
            resumeBtn.Click += (_, _) => AiInstallService.Instance.Resume(spec.Id);

            return MakeFooterPair(resumeBtn, MakeDangerCancelButton(spec.Id));
        }

        if (snap.State == AiPackageState.Failed)
        {
            Button retryBtn = CreateButton(
                StartupIcons.Labeled(StartupIcons.Refresh, "Retry", ThemeColors.OnStrong, 13, 7, 12.5),
                fill: ThemeColors.Primary[8],
                fillHover: ThemeColors.Primary[9],
                fillPressed: ThemeColors.Primary[7],
                border: Brushes.Transparent,
                borderHover: Brushes.Transparent,
                foreground: ThemeColors.OnStrong,
                height: 34,
                padding: new Thickness(12, 0),
                radius: 7,
                semiBold: true);
            retryBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
            retryBtn.HorizontalContentAlignment = HorizontalAlignment.Center;
            retryBtn.Click += async (_, _) => await StartInstallWithAuthCheckAsync(spec, snap, isRepair: false);

            if (!string.IsNullOrWhiteSpace(snap.LogPath) && File.Exists(snap.LogPath))
            {
                Button logBtn = CreateButton(
                    new TextBlock { Text = "View log", FontSize = 12, Foreground = ThemeColors.Neutral[13], VerticalAlignment = VerticalAlignment.Center },
                    fill: ThemeColors.Neutral[3],
                    fillHover: ThemeColors.Neutral[4],
                    fillPressed: ThemeColors.Neutral[5],
                    border: ThemeColors.Neutral[5],
                    borderHover: ThemeColors.Neutral[7],
                    foreground: ThemeColors.Neutral[13],
                    height: 34,
                    padding: new Thickness(12, 0),
                    radius: 7);
                logBtn.Click += (_, _) => OpenLogFile(snap.LogPath);

                var failRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8 };
                Grid.SetColumn(logBtn, 0);
                Grid.SetColumn(retryBtn, 1);
                failRow.Children.Add(logBtn);
                failRow.Children.Add(retryBtn);
                return failRow;
            }
            return retryBtn;
        }

        if (snap.State == AiPackageState.NotInstalled)
        {
            Button installBtn = CreateButton(
                StartupIcons.Labeled(StartupIcons.Download, "Install", ThemeColors.OnStrong, 14, 8, 12.5),
                fill: ThemeColors.Primary[8],
                fillHover: ThemeColors.Primary[9],
                fillPressed: ThemeColors.Primary[7],
                border: Brushes.Transparent,
                borderHover: Brushes.Transparent,
                foreground: ThemeColors.OnStrong,
                height: 34,
                padding: new Thickness(14, 0),
                radius: 7,
                semiBold: true);
            installBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
            installBtn.HorizontalContentAlignment = HorizontalAlignment.Center;
            installBtn.IsEnabled = compat.CanInstall;
            installBtn.Opacity = compat.CanInstall ? 1.0 : 0.45;
            if (!compat.CanInstall)
                ToolTip.SetTip(installBtn, compat.Tooltip);
            installBtn.Click += async (_, _) => await StartInstallWithAuthCheckAsync(spec, snap, isRepair: false);
            return installBtn;
        }

        // Installed state
        if (_confirmUninstallIds.Contains(spec.Id))
        {
            double sizeGb = snap.Receipt is { DiskBytes: > 0 }
                ? snap.Receipt.DiskBytes / (1024.0 * 1024.0 * 1024.0)
                : spec.EstimatedSizeGb;
            bool removing = _uninstallingIds.Contains(spec.Id);

            var prompt = new TextBlock
            {
                Text = removing ? "Removing..." : $"Remove & free {sizeGb:0.0} GB?",
                FontSize = 12,
                FontWeight = FontWeight.Medium,
                Foreground = ThemeColors.Neutral[13],
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };

            Button cancelConfirm = CreateButton(
                new TextBlock { Text = "Cancel", FontSize = 12, Foreground = ThemeColors.Neutral[13], VerticalAlignment = VerticalAlignment.Center },
                fill: ThemeColors.Neutral[3],
                fillHover: ThemeColors.Neutral[4],
                fillPressed: ThemeColors.Neutral[5],
                border: ThemeColors.Neutral[5],
                borderHover: ThemeColors.Neutral[7],
                foreground: ThemeColors.Neutral[13],
                height: 34,
                padding: new Thickness(12, 0),
                radius: 7);
            cancelConfirm.IsEnabled = !removing;
            cancelConfirm.Click += (_, _) =>
            {
                _confirmUninstallIds.Remove(spec.Id);
                RebuildCards();
            };

            Button confirmRemove = CreateButton(
                StartupIcons.Labeled(StartupIcons.Trash, "Remove", ThemeColors.OnStrong, 13, 6, 12),
                fill: ThemeColors.Danger[6],
                fillHover: ThemeColors.Danger[7],
                fillPressed: ThemeColors.Danger[5],
                border: Brushes.Transparent,
                borderHover: Brushes.Transparent,
                foreground: ThemeColors.OnStrong,
                height: 34,
                padding: new Thickness(12, 0),
                radius: 7,
                semiBold: true);
            confirmRemove.IsEnabled = !removing;
            confirmRemove.Opacity = removing ? 0.5 : 1.0;
            confirmRemove.Click += async (_, _) =>
            {
                _uninstallingIds.Add(spec.Id);
                RebuildCards();
                try
                {
                    await AiInstallService.Instance.UninstallAsync(spec.Id);
                }
                finally
                {
                    _uninstallingIds.Remove(spec.Id);
                    _confirmUninstallIds.Remove(spec.Id);
                    if (!_disposed)
                        RebuildAll();
                }
            };

            var confirmGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
                ColumnSpacing = 8,
                Height = 34,
            };
            Grid.SetColumn(prompt, 0);
            Grid.SetColumn(cancelConfirm, 1);
            Grid.SetColumn(confirmRemove, 2);
            confirmGrid.Children.Add(prompt);
            confirmGrid.Children.Add(cancelConfirm);
            confirmGrid.Children.Add(confirmRemove);
            return confirmGrid;
        }

        Button repairBtn = CreateButton(
            StartupIcons.Labeled(StartupIcons.Refresh, "Repair", ThemeColors.Neutral[13], 13, 7, 12.5),
            fill: ThemeColors.Neutral[3],
            fillHover: ThemeColors.Neutral[4],
            fillPressed: ThemeColors.Neutral[5],
            border: ThemeColors.Neutral[5],
            borderHover: ThemeColors.Neutral[7],
            foreground: ThemeColors.Neutral[13],
            height: 34,
            padding: new Thickness(12, 0),
            radius: 7);
        repairBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        repairBtn.HorizontalContentAlignment = HorizontalAlignment.Center;
        ToolTip.SetTip(repairBtn, "Re-verify packages, model weights, and Python environment");
        repairBtn.Click += (_, _) => AiInstallService.Instance.StartInstall(spec.Id, isRepair: true);

        Button uninstallBtn = CreateButton(
            StartupIcons.Labeled(StartupIcons.Trash, "Uninstall", ThemeColors.Danger[10], 13, 7, 12.5),
            fill: ThemeColors.Danger[1],
            fillHover: ThemeColors.Danger[3],
            fillPressed: ThemeColors.Danger[2],
            border: ThemeColors.Danger[3],
            borderHover: ThemeColors.Danger[5],
            foreground: ThemeColors.Danger[10],
            height: 34,
            padding: new Thickness(12, 0),
            radius: 7);
        uninstallBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        uninstallBtn.HorizontalContentAlignment = HorizontalAlignment.Center;
        uninstallBtn.Click += (_, _) =>
        {
            _confirmUninstallIds.Add(spec.Id);
            RebuildCards();
        };

        var row = MakeFooterPair(repairBtn, uninstallBtn);
        return row;
    }

    private Button MakeDangerCancelButton(string packageId)
    {
        Button cancelBtn = CreateButton(
            StartupIcons.Labeled(StartupIcons.Close, "Cancel", ThemeColors.Danger[10], 13, 7, 12.5),
            fill: ThemeColors.Danger[1],
            fillHover: ThemeColors.Danger[3],
            fillPressed: ThemeColors.Danger[2],
            border: ThemeColors.Danger[3],
            borderHover: ThemeColors.Danger[5],
            foreground: ThemeColors.Danger[10],
            height: 34,
            padding: new Thickness(12, 0),
            radius: 7);
        cancelBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        cancelBtn.HorizontalContentAlignment = HorizontalAlignment.Center;
        ToolTip.SetTip(cancelBtn, "Cancel download and remove incomplete files");
        cancelBtn.Click += async (_, _) => await AiDownloadCancelDialog.ConfirmAndCancelAsync(packageId, TopLevel.GetTopLevel(this) as Window);
        return cancelBtn;
    }

    private static Grid MakeFooterPair(Control left, Control right)
    {
        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            ColumnSpacing = 8,
        };
        Grid.SetColumn(left, 0);
        Grid.SetColumn(right, 1);
        row.Children.Add(left);
        row.Children.Add(right);
        return row;
    }

    private static void UpdateCardProgressInPlace(CardViewRefs refs, AiPackageSnapshot snap)
    {
        if (refs.ProgressStageLabel != null)
            refs.ProgressStageLabel.Text = snap.StageText;

        double clamped = Math.Clamp(snap.Progress, 0.0, 1.0);
        if (refs.ProgressPercentLabel != null)
            refs.ProgressPercentLabel.Text = snap.State == AiPackageState.Queued ? "Waiting" : $"{(int)Math.Round(clamped * 100)}%";

        if (refs.ProgressFillCol != null && refs.ProgressRestCol != null)
        {
            refs.ProgressFillCol.Width = new GridLength(clamped, GridUnitType.Star);
            refs.ProgressRestCol.Width = new GridLength(Math.Max(0.0, 1.0 - clamped), GridUnitType.Star);
        }

        if (refs.ProgressFillBar != null)
            refs.ProgressFillBar.IsVisible = clamped > 0.002;
    }

    private static (IconDrawAction Icon, ColorRamp Accent) VisualOf(string id) => id switch
    {
        AiPackageId.Roto => (StartupIcons.Mask, ThemeColors.Primary),
        AiPackageId.VocalIsolator => (StartupIcons.Waveform, ThemeColors.Cyan),
        AiPackageId.Depth => (StartupIcons.Layers, ThemeColors.Success),
        AiPackageId.Tts => (StartupIcons.Mic, ThemeColors.Warning),
        AiPackageId.Transcribe => (StartupIcons.Captions, ThemeColors.Primary),
        AiPackageId.ImageGen => (StartupIcons.Sparkles, ThemeColors.Danger),
        AiPackageId.SlowMo => (StartupIcons.Sparkles, ThemeColors.Cyan),
        AiPackageId.Verbatim => (StartupIcons.Captions, ThemeColors.Warning),
        _ => (StartupIcons.Sparkles, ThemeColors.Primary),
    };

    private static ColorRamp RampOf(AiCompatLevel level) => level switch
    {
        AiCompatLevel.Ready => ThemeColors.Success,
        AiCompatLevel.SlowFallback => ThemeColors.Warning,
        AiCompatLevel.Warning => ThemeColors.Warning,
        AiCompatLevel.Unsupported => ThemeColors.Danger,
        _ => ThemeColors.Neutral,
    };

    private void UpdateHfAccountButton()
    {
        bool connected = AiHfAuth.HasToken();
        _hfAccountButtonText.Text = connected ? "Hugging Face: Connected" : "Hugging Face";
        IBrush fg = connected ? ThemeColors.Success[11] : ThemeColors.Neutral[13];
        IBrush fill = connected ? ThemeColors.Success[2] : ThemeColors.Neutral[3];
        IBrush fillHover = connected ? ThemeColors.Success[3] : ThemeColors.Neutral[4];
        IBrush fillPressed = connected ? ThemeColors.Success[4] : ThemeColors.Neutral[5];
        IBrush border = connected ? ThemeColors.Success[4] : ThemeColors.Neutral[5];
        IBrush borderHover = connected ? ThemeColors.Success[6] : ThemeColors.Neutral[7];

        _hfAccountButtonText.Foreground = fg;
        _hfAccountButton.Background = fill;
        _hfAccountButton.BorderBrush = border;
        _hfAccountButton.Foreground = fg;
        _hfAccountButton.Resources["ButtonBackground"] = fill;
        _hfAccountButton.Resources["ButtonBackgroundPointerOver"] = fillHover;
        _hfAccountButton.Resources["ButtonBackgroundPressed"] = fillPressed;
        _hfAccountButton.Resources["ButtonBorderBrush"] = border;
        _hfAccountButton.Resources["ButtonBorderBrushPointerOver"] = borderHover;
        _hfAccountButton.Resources["ButtonBorderBrushPressed"] = borderHover;
        _hfAccountButton.Resources["ButtonForeground"] = fg;
        _hfAccountButton.Resources["ButtonForegroundPointerOver"] = fg;
        _hfAccountButton.Resources["ButtonForegroundPressed"] = fg;
    }

    private async System.Threading.Tasks.Task StartInstallWithAuthCheckAsync(AiPackageSpec spec, AiPackageSnapshot snap, bool isRepair)
    {
        if (!string.IsNullOrWhiteSpace(spec.GatedRepoId))
        {
            bool looksLikeAuthFailure = snap.State == AiPackageState.Failed
                && (snap.ErrorText?.Contains("gated", StringComparison.OrdinalIgnoreCase) == true
                    || snap.ErrorText?.Contains("401", StringComparison.Ordinal) == true
                    || snap.ErrorText?.Contains("403", StringComparison.Ordinal) == true);

            if (!AiHfAuth.HasToken() || looksLikeAuthFailure)
            {
                bool ok = await AiHfAuthDialog.ShowAsync(
                    TopLevel.GetTopLevel(this) as Window,
                    spec.ModelName,
                    spec.GatedRepoId);
                if (!_disposed)
                    UpdateHfAccountButton();
                if (!ok)
                    return;
            }
        }

        AiInstallService.Instance.StartInstall(spec.Id, isRepair);
    }

    private static void OpenLogFile(string logPath)
    {
        try
        {
            Process.Start(new ProcessStartInfo(logPath) { UseShellExecute = true });
        }
        catch { }
    }

    // =========================================================================
    // SHARED UI HELPERS
    // =========================================================================

    private static Border MakePill(string text, ColorRamp ramp, bool bold = false)
    {
        var label = new TextBlock
        {
            Text = text,
            FontSize = 11,
            FontWeight = bold ? FontWeight.SemiBold : FontWeight.Medium,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var pill = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = label,
        };
        ApplyPillStyle(pill, label, text, ramp);
        return pill;
    }

    private static Border MakeIconPill(IconDrawAction icon, string text, ColorRamp ramp, bool bold = false)
    {
        IBrush fg = ramp == ThemeColors.Neutral ? ThemeColors.Neutral[11] : ramp[11];
        IBrush bg = ramp == ThemeColors.Neutral ? ThemeColors.Neutral[2] : ramp[2];
        IBrush border = ramp == ThemeColors.Neutral ? ThemeColors.Neutral[4] : ramp[4];

        return new Border
        {
            Background = bg,
            BorderBrush = border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                Children =
                {
                    StartupIcons.Make(icon, fg, 11),
                    new TextBlock
                    {
                        Text = text,
                        FontSize = 11,
                        FontWeight = bold ? FontWeight.SemiBold : FontWeight.Medium,
                        Foreground = fg,
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                },
            },
        };
    }

    private static void ApplyPillStyle(Border pill, TextBlock label, string text, ColorRamp ramp)
    {
        bool neutral = ramp == ThemeColors.Neutral;
        label.Text = text;
        label.Foreground = neutral ? ThemeColors.Neutral[11] : ramp[11];
        pill.Background = neutral ? ThemeColors.Neutral[2] : ramp[2];
        pill.BorderBrush = neutral ? ThemeColors.Neutral[4] : ramp[4];
    }

    private static Button CreateButton(
        Control content,
        IBrush fill,
        IBrush fillHover,
        IBrush fillPressed,
        IBrush border,
        IBrush borderHover,
        IBrush foreground,
        double height,
        Thickness padding,
        double radius,
        bool semiBold = false)
    {
        var button = new Button
        {
            Content = content,
            Padding = padding,
            Height = height,
            MinHeight = height,
            CornerRadius = new CornerRadius(radius),
            FontWeight = semiBold ? FontWeight.SemiBold : FontWeight.Medium,
            Background = fill,
            Foreground = foreground,
            BorderBrush = border,
            BorderThickness = new Thickness(1),
            HorizontalContentAlignment = HorizontalAlignment.Center,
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

    private static string TrimMiddle(string text, int max)
    {
        if (text.Length <= max)
            return text;
        int head = max / 3;
        int tail = max - head - 3;
        return text[..head] + "..." + text[^tail..];
    }
}
