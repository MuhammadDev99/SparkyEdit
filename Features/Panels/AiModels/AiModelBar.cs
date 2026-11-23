namespace SparkyEdit.AiModels;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SparkyEdit.Features;
using SparkyEdit.RecordPanel;
using SparkyEdit.Themes;
using System;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// The status &amp; action card at the top of every AI panel: shows GPU residency ("Load model" / "Eject model")
/// when installed, "Not available" + inline "Download" button when missing, and live progress + Pause/Resume/Cancel while downloading.
/// </summary>
internal sealed class AiModelBar : Border
{
    private readonly IAiModel _model;

    private readonly Border _dot = new() { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _state = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
    private readonly TextBlock _detailText = new() { FontSize = 11, Foreground = ThemeColors.Neutral[10], TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly ProgressBar _progress = new() { IsIndeterminate = true, Height = 4, IsVisible = false };

    private readonly Border _dlBarTrack;
    private readonly Border _dlFillBar;
    private readonly ColumnDefinition _dlFillCol;
    private readonly ColumnDefinition _dlRestCol;

    private readonly Grid _buttons;
    private readonly ActionButton _loadBtn;
    private readonly ActionButton _ejectBtn;
    private readonly ActionButton _downloadBtn;
    private readonly Grid _downloadingRow;
    private readonly ActionButton _pauseBtn;
    private readonly ActionButton _resumeBtn;
    private readonly ActionButton _cancelDlBtn;
    private readonly ActionButton _manageBtn;
    private readonly TextBlock _error = new() { FontSize = 11, Foreground = ThemeColors.Danger[8], TextWrapping = TextWrapping.Wrap, IsVisible = false };

    private int _refreshQueued;

    /// <summary>A click of Load / Eject is being carried out (both buttons stay off until it is done).</summary>
    private bool _working;

    public AiModelBar(IAiModel model, string displayName)
    {
        _model = model;

        Background = ThemeColors.Neutral[2];
        BorderBrush = ThemeColors.Neutral[4];
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(8);
        Padding = new Thickness(12);

        _loadBtn = new ActionButton(
            RecordIcons.Load,
            "Load model",
            ButtonKind.Normal,
            $"Load {displayName} onto the GPU now. Any other AI model that is loaded is ejected first, so only one model sits in VRAM at a time.");
        _ejectBtn = new ActionButton(
            RecordIcons.Eject,
            "Eject model",
            ButtonKind.Normal,
            $"Unload {displayName} from the GPU to free its VRAM. It loads again the next time it is used.");
        _downloadBtn = new ActionButton(
            StartupIcons.Download,
            "Download",
            ButtonKind.Accent,
            $"Download and install {displayName} into its isolated Python environment.")
        {
            IsVisible = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        _pauseBtn = new ActionButton(
            StartupIcons.Pause,
            "Pause",
            ButtonKind.Normal,
            $"Pause downloading {displayName} and keep progress on disk.")
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(8, 0),
        };
        _resumeBtn = new ActionButton(
            StartupIcons.Play,
            "Resume",
            ButtonKind.Accent,
            $"Resume downloading {displayName} from where it paused.")
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(8, 0),
            IsVisible = false,
        };
        _cancelDlBtn = new ActionButton(
            StartupIcons.Close,
            "Cancel",
            ButtonKind.Normal,
            $"Cancel downloading {displayName} and remove incomplete files.")
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(8, 0),
        };
        _manageBtn = new ActionButton(
            StartupIcons.Sparkles,
            null,
            ButtonKind.Normal,
            "Open the AI Models manager window.")
        {
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        _loadBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        _ejectBtn.HorizontalAlignment = HorizontalAlignment.Stretch;

        _dlFillCol = new ColumnDefinition(0, GridUnitType.Star);
        _dlRestCol = new ColumnDefinition(1, GridUnitType.Star);
        _dlFillBar = new Border
        {
            Height = 6,
            CornerRadius = new CornerRadius(3),
            Background = ThemeColors.Primary[8],
            IsVisible = false,
        };
        var dlBarGrid = new Grid();
        dlBarGrid.ColumnDefinitions.Add(_dlFillCol);
        dlBarGrid.ColumnDefinitions.Add(_dlRestCol);
        Grid.SetColumn(_dlFillBar, 0);
        dlBarGrid.Children.Add(_dlFillBar);
        _dlBarTrack = new Border
        {
            Height = 6,
            CornerRadius = new CornerRadius(3),
            Background = ThemeColors.Neutral[4],
            ClipToBounds = true,
            IsVisible = false,
            Child = dlBarGrid,
        };

        var title = new TextBlock
        {
            Text = displayName,
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeColors.Neutral[10],
            VerticalAlignment = VerticalAlignment.Center,
        };

        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 7 };
        Grid.SetColumn(_dot, 0);
        Grid.SetColumn(title, 1);
        Grid.SetColumn(_state, 2);
        head.Children.Add(_dot);
        head.Children.Add(title);
        head.Children.Add(_state);

        _buttons = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 8 };
        Grid.SetColumn(_loadBtn, 0);
        Grid.SetColumn(_ejectBtn, 1);
        _buttons.Children.Add(_loadBtn);
        _buttons.Children.Add(_ejectBtn);

        _downloadingRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,Auto"), ColumnSpacing = 6, IsVisible = false };
        Grid.SetColumn(_pauseBtn, 0);
        Grid.SetColumn(_resumeBtn, 0);
        Grid.SetColumn(_cancelDlBtn, 1);
        Grid.SetColumn(_manageBtn, 2);
        _downloadingRow.Children.Add(_pauseBtn);
        _downloadingRow.Children.Add(_resumeBtn);
        _downloadingRow.Children.Add(_cancelDlBtn);
        _downloadingRow.Children.Add(_manageBtn);

        Child = new StackPanel
        {
            Spacing = 8,
            Children = { head, _detailText, _progress, _dlBarTrack, _buttons, _downloadBtn, _downloadingRow, _error },
        };

        _loadBtn.Click += () => _ = LoadAsync();
        _ejectBtn.Click += () => _ = EjectAsync();
        _downloadBtn.Click += StartDownload;
        _pauseBtn.Click += PauseDownload;
        _resumeBtn.Click += ResumeDownload;
        _manageBtn.Click += () => AiModelsWindow.Instance.Show();
        _cancelDlBtn.Click += CancelDownload;

        Refresh();
    }

    /// <summary>Brings the bar up to date. Safe to call from any thread, and cheap to call often (calls that pile up are merged).</summary>
    public void RequestRefresh()
    {
        if (Interlocked.Exchange(ref _refreshQueued, 1) == 1)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            Volatile.Write(ref _refreshQueued, 0);
            Refresh();
        }, DispatcherPriority.Normal);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AiModelManager.Changed += RequestRefresh;
        AiInstallService.Instance.Changed += OnInstallChanged;
        _ = AiInstallService.Instance.EnsureHardwareProbedAsync();
        Refresh();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        AiModelManager.Changed -= RequestRefresh;
        AiInstallService.Instance.Changed -= OnInstallChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnInstallChanged(string? packageId)
    {
        if (packageId == null || string.Equals(packageId, _model.PackageId, StringComparison.OrdinalIgnoreCase))
            RequestRefresh();
    }

    private void StartDownload()
    {
        if (string.IsNullOrWhiteSpace(_model.PackageId))
            return;
        _error.IsVisible = false;
        AiInstallService.Instance.StartInstall(_model.PackageId, isRepair: false);
    }

    private void PauseDownload()
    {
        if (!string.IsNullOrWhiteSpace(_model.PackageId))
            AiInstallService.Instance.Pause(_model.PackageId);
    }

    private void ResumeDownload()
    {
        if (!string.IsNullOrWhiteSpace(_model.PackageId))
            AiInstallService.Instance.Resume(_model.PackageId);
    }

    private void CancelDownload()
    {
        if (!string.IsNullOrWhiteSpace(_model.PackageId))
            _ = AiDownloadCancelDialog.ConfirmAndCancelAsync(_model.PackageId, TopLevel.GetTopLevel(this) as Window);
    }

    private async Task LoadAsync()
    {
        if (_working)
            return;
        _working = true;
        _error.IsVisible = false;
        Refresh();
        try
        {
            (bool ok, string? error) = await AiModelManager.LoadAsync(_model);
            if (!ok)
                ShowError(error ?? "The model could not be loaded.");
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
        finally
        {
            _working = false;
            Refresh();
        }
    }

    private async Task EjectAsync()
    {
        if (_working)
            return;
        _working = true;
        _error.IsVisible = false;
        Refresh();
        try
        {
            await AiModelManager.EjectAsync(_model);
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
        finally
        {
            _working = false;
            Refresh();
        }
    }

    private void ShowError(string text)
    {
        _error.Text = text;
        _error.IsVisible = true;
    }

    private void Refresh()
    {
        AiPackageSnapshot? installSnap = _model.PackageId != null
            ? AiInstallService.Instance.GetSnapshot(_model.PackageId)
            : null;

        if (installSnap is { State: AiPackageState.Installing or AiPackageState.Repairing or AiPackageState.Queued or AiPackageState.Paused })
        {
            RefreshDownloading(installSnap);
            return;
        }

        if (!_model.IsInstalled && !_model.IsLoaded && _model.PackageId != null)
        {
            RefreshNotAvailable(installSnap);
            return;
        }

        _detailText.IsVisible = false;
        _downloadBtn.IsVisible = false;
        _downloadingRow.IsVisible = false;
        _dlBarTrack.IsVisible = false;
        _buttons.IsVisible = true;
        _progress.IsIndeterminate = true;

        AiModelState state = AiModelManager.StateOf(_model);
        bool busy = _model.IsBusy;

        switch (state)
        {
            case AiModelState.Loading:
                _dot.Background = ThemeColors.Warning[8];
                _state.Text = "Loading onto GPU...";
                break;
            case AiModelState.Ejecting:
                _dot.Background = ThemeColors.Warning[8];
                _state.Text = "Ejecting...";
                break;
            case AiModelState.Loaded:
                _dot.Background = ThemeColors.Success[8];
                _state.Text = busy ? "Loaded - working..." : "Loaded in VRAM";
                break;
            default:
                _dot.Background = ThemeColors.Neutral[8];
                _state.Text = "Not loaded";
                break;
        }

        _state.Foreground = state == AiModelState.Loaded ? ThemeColors.Success[9] : ThemeColors.Neutral[10];
        _progress.IsVisible = state is AiModelState.Loading or AiModelState.Ejecting;
        _loadBtn.IsEnabled = !_working && state == AiModelState.Unloaded;
        _ejectBtn.IsEnabled = !_working && state == AiModelState.Loaded && !busy;

        if (state == AiModelState.Loaded)
            _error.IsVisible = false;
    }

    private void RefreshDownloading(AiPackageSnapshot snap)
    {
        _buttons.IsVisible = false;
        _downloadBtn.IsVisible = false;
        _downloadingRow.IsVisible = true;
        _error.IsVisible = false;

        bool paused = snap.State == AiPackageState.Paused;
        _pauseBtn.IsVisible = !paused;
        _resumeBtn.IsVisible = paused;

        double clamped = Math.Clamp(snap.Progress, 0.0, 1.0);
        int pct = (int)Math.Round(clamped * 100);

        if (paused)
        {
            _dot.Background = ThemeColors.Warning[8];
            _state.Text = clamped > 0.005 ? $"Paused • {pct}%" : "Paused";
            _state.Foreground = ThemeColors.Warning[10];
        }
        else
        {
            _dot.Background = ThemeColors.Primary[8];
            _state.Text = snap.State == AiPackageState.Queued
                ? "Queued..."
                : $"{(snap.State == AiPackageState.Repairing ? "Repairing" : "Downloading")}... {pct}%";
            _state.Foreground = ThemeColors.Primary[10];
        }

        bool showBar = paused ? clamped > 0.005 : snap.State != AiPackageState.Queued && clamped > 0.01;
        _progress.IsIndeterminate = !paused;
        _progress.IsVisible = !paused && !showBar;
        _dlBarTrack.IsVisible = showBar;
        _dlFillBar.Background = paused ? ThemeColors.Warning[8] : ThemeColors.Primary[8];
        if (showBar)
        {
            _dlFillCol.Width = new GridLength(clamped, GridUnitType.Star);
            _dlRestCol.Width = new GridLength(Math.Max(0.0, 1.0 - clamped), GridUnitType.Star);
            _dlFillBar.IsVisible = true;
        }

        _detailText.Text = snap.StageText;
        _detailText.Foreground = ThemeColors.Neutral[10];
        _detailText.IsVisible = !string.IsNullOrWhiteSpace(snap.StageText);
    }

    private void RefreshNotAvailable(AiPackageSnapshot? snap)
    {
        _buttons.IsVisible = false;
        _downloadingRow.IsVisible = false;
        _dlBarTrack.IsVisible = false;
        _progress.IsVisible = false;
        _progress.IsIndeterminate = true;
        _downloadBtn.IsVisible = true;
        _detailText.IsVisible = true;

        AiPackageSpec? spec = AiPackageCatalog.TryGet(_model.PackageId);
        AiCompatInfo compat = spec != null
            ? AiHardwareProbe.Evaluate(spec, AiInstallService.Instance.Hardware)
            : new AiCompatInfo(AiCompatLevel.Ready, string.Empty, string.Empty, CanInstall: true);

        if (snap is { State: AiPackageState.Failed })
        {
            _dot.Background = ThemeColors.Danger[8];
            _state.Text = "Download failed";
            _state.Foreground = ThemeColors.Danger[10];
            _detailText.Text = snap.ErrorText ?? "Download failed. Open AI Models to view the log.";
            _detailText.Foreground = ThemeColors.Danger[10];
            _downloadBtn.Text = "Retry download";
            _downloadBtn.IsEnabled = compat.CanInstall;
            ToolTip.SetTip(_downloadBtn, compat.CanInstall ? "Retry downloading this model." : compat.Tooltip);
            return;
        }

        if (!compat.CanInstall)
        {
            _dot.Background = ThemeColors.Danger[8];
            _state.Text = "Not available";
            _state.Foreground = ThemeColors.Danger[10];
            _detailText.Text = compat.Tooltip;
            _detailText.Foreground = ThemeColors.Neutral[10];
            _downloadBtn.Text = "Download";
            _downloadBtn.IsEnabled = false;
            ToolTip.SetTip(_downloadBtn, compat.Tooltip);
            return;
        }

        _dot.Background = ThemeColors.Warning[8];
        _state.Text = "Not available";
        _state.Foreground = ThemeColors.Neutral[10];
        _detailText.Text = spec != null
            ? $"Model is not downloaded (~{spec.EstimatedSizeGb:0.0} GB)."
            : "Model is not downloaded.";
        _detailText.Foreground = ThemeColors.Neutral[10];
        _downloadBtn.Text = spec != null ? $"Download (~{spec.EstimatedSizeGb:0.0} GB)" : "Download";
        _downloadBtn.IsEnabled = true;
        ToolTip.SetTip(_downloadBtn, spec != null
            ? $"Download and install {spec.ModelName} into {SparkyPaths.AiModelsRoot}."
            : "Download and install this model.");
    }
}
