namespace SparkyEdit.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SparkyEdit.Themes;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

public enum AiCloseDownloadChoice
{
    KeepOpen,
    MinimizeToTray,
    CancelAndExit,
}

/// <summary>
/// Shown when the user closes SparkyEdit (either the startup window or the editor) while an AI model is still downloading.
/// </summary>
public static class AiDownloadCloseDialog
{
    public static async Task<AiCloseDownloadChoice> AskAsync(Window owner)
    {
        AiCloseDownloadChoice choice = AiCloseDownloadChoice.KeepOpen;

        var dialog = new Window
        {
            Title = "SparkyEdit",
            Width = 490,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = ThemeColors.Neutral[1],
        };

        string activeDesc = AiInstallService.Instance.DescribeActiveDownloads();
        string bodyText = string.IsNullOrWhiteSpace(activeDesc)
            ? "An AI model download is currently running.\n\nYou can minimize SparkyEdit to the system tray until it finishes (SparkyEdit will exit automatically when done), or cancel the download and exit now."
            : $"Currently downloading: {activeDesc}.\n\nYou can minimize SparkyEdit to the system tray until the download finishes (SparkyEdit will exit automatically when done), or cancel the download and exit now.";

        var minimizeBtn = MakeChoiceButton(
            "Minimize to tray",
            fill: ThemeColors.Primary[8],
            fillHover: ThemeColors.Primary[9],
            fillPressed: ThemeColors.Primary[7],
            border: Brushes.Transparent,
            foreground: ThemeColors.Neutral[15],
            bold: true);
        minimizeBtn.Click += (_, _) =>
        {
            choice = AiCloseDownloadChoice.MinimizeToTray;
            dialog.Close();
        };

        var cancelExitBtn = MakeChoiceButton(
            "Cancel & Exit",
            fill: ThemeColors.Danger[6],
            fillHover: ThemeColors.Danger[7],
            fillPressed: ThemeColors.Danger[5],
            border: Brushes.Transparent,
            foreground: ThemeColors.OnStrong,
            bold: true);
        cancelExitBtn.Click += (_, _) =>
        {
            choice = AiCloseDownloadChoice.CancelAndExit;
            dialog.Close();
        };

        var keepOpenBtn = MakeChoiceButton(
            "Keep open",
            fill: ThemeColors.Neutral[3],
            fillHover: ThemeColors.Neutral[4],
            fillPressed: ThemeColors.Neutral[5],
            border: ThemeColors.Neutral[5],
            foreground: ThemeColors.Neutral[13],
            bold: false);
        keepOpenBtn.Click += (_, _) =>
        {
            choice = AiCloseDownloadChoice.KeepOpen;
            dialog.Close();
        };

        var icon = StartupIcons.Make(StartupIcons.Download, ThemeColors.Primary[9], 22);
        icon.VerticalAlignment = VerticalAlignment.Top;
        icon.Margin = new Thickness(0, 2, 12, 0);

        var text = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new TextBlock
                {
                    Text = "AI download in progress",
                    FontSize = 14,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = ThemeColors.Neutral[14],
                },
                new TextBlock
                {
                    Text = bodyText,
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = ThemeColors.Neutral[10],
                },
            },
        };

        var header = new DockPanel();
        DockPanel.SetDock(icon, Dock.Left);
        header.Children.Add(icon);
        header.Children.Add(text);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Children = { minimizeBtn, cancelExitBtn, keepOpenBtn },
        };

        dialog.Content = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 18,
            Children = { header, buttons },
        };

        dialog.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                dialog.Close();
                e.Handled = true;
            }
        };
        dialog.Opened += (_, _) => minimizeBtn.Focus();

        await dialog.ShowDialog(owner);
        return choice;
    }

    private static Button MakeChoiceButton(
        string text,
        IBrush fill,
        IBrush fillHover,
        IBrush fillPressed,
        IBrush border,
        IBrush foreground,
        bool bold)
    {
        var btn = new Button
        {
            Content = new TextBlock
            {
                Text = text,
                FontSize = 12,
                FontWeight = bold ? FontWeight.SemiBold : FontWeight.Medium,
                Foreground = foreground,
                VerticalAlignment = VerticalAlignment.Center,
            },
            Padding = new Thickness(14, 0),
            Height = 32,
            MinHeight = 32,
            CornerRadius = new CornerRadius(7),
            Background = fill,
            Foreground = foreground,
            BorderBrush = border,
            BorderThickness = new Thickness(1),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        btn.Resources["ButtonBackground"] = fill;
        btn.Resources["ButtonBackgroundPointerOver"] = fillHover;
        btn.Resources["ButtonBackgroundPressed"] = fillPressed;
        btn.Resources["ButtonBorderBrush"] = border;
        btn.Resources["ButtonBorderBrushPointerOver"] = border;
        btn.Resources["ButtonBorderBrushPressed"] = border;
        btn.Resources["ButtonForeground"] = foreground;
        btn.Resources["ButtonForegroundPointerOver"] = foreground;
        btn.Resources["ButtonForegroundPressed"] = foreground;
        return btn;
    }
}

/// <summary>
/// Confirmation dialog shown when the user clicks Cancel on an active, queued, or paused AI model download/repair.
/// </summary>
public static class AiDownloadCancelDialog
{
    private static readonly HashSet<string> _inFlight = new(StringComparer.OrdinalIgnoreCase);

    public static async Task<bool> ConfirmAndCancelAsync(string packageId, Window? owner)
    {
        if (string.IsNullOrWhiteSpace(packageId) || !IsCancellable(AiInstallService.Instance.GetSnapshot(packageId).State))
            return false;

        if (!_inFlight.Add(packageId))
            return false;

        try
        {
            AiPackageSnapshot snap = AiInstallService.Instance.GetSnapshot(packageId);
            if (!IsCancellable(snap.State))
                return false;

            string name = AiPackageCatalog.TryGet(packageId)?.Title ?? "this AI model";
            bool isRepairing = snap.State == AiPackageState.Repairing || AiInstallService.Instance.IsInstalled(packageId);

            string title;
            string message;
            string confirmText;
            string cancelText;

            if (isRepairing)
            {
                title = $"Cancel repairing {name}?";
                message = "This will stop the repair. Your existing installed files will stay in place.";
                confirmText = "Cancel repair";
                cancelText = snap.State == AiPackageState.Paused ? "Keep paused" : "Keep going";
            }
            else if (snap.State == AiPackageState.Paused)
            {
                title = $"Cancel downloading {name}?";
                message = "This will discard the paused download and remove incomplete files for this model.";
                confirmText = "Cancel download";
                cancelText = "Keep paused";
            }
            else
            {
                title = $"Cancel downloading {name}?";
                message = "This will stop the download and remove incomplete files for this model. Use Pause instead if you want to resume later.";
                confirmText = "Cancel download";
                cancelText = "Keep downloading";
            }

            bool confirmed = await SparkyDialogs.ConfirmAsync(
                title,
                message,
                confirmText,
                danger: true,
                owner: owner,
                cancelText: cancelText);

            if (!confirmed)
                return false;

            if (IsCancellable(AiInstallService.Instance.GetSnapshot(packageId).State))
                AiInstallService.Instance.Cancel(packageId);
            return true;
        }
        finally
        {
            _inFlight.Remove(packageId);
        }
    }

    private static bool IsCancellable(AiPackageState state) =>
        state is AiPackageState.Queued or AiPackageState.Installing or AiPackageState.Repairing or AiPackageState.Paused;
}

/// <summary>
/// Hides SparkyEdit's open windows into a Windows system tray icon while AI downloads finish,
/// then automatically exits the application once no active downloads remain (or restores on click).
/// </summary>
public sealed class AiDownloadTrayController
{
    public static AiDownloadTrayController Instance { get; } = new();

    private TrayIcon? _tray;
    private List<Window> _hiddenWindows = [];
    private Window? _primaryWindow;
    private Action? _onRestored;
    private Action? _onExitRequested;
    private bool _subscribed;

    private AiDownloadTrayController()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => CleanupTray();
    }

    public bool IsMinimizedToTray => _tray != null;

    public void MinimizeForDownloads(Window primaryWindow, Action onRestored, Action onExitRequested)
    {
        if (_tray != null)
            return;

        if (!AiInstallService.Instance.HasActiveInstalls)
        {
            onExitRequested();
            return;
        }

        _primaryWindow = primaryWindow;
        _onRestored = onRestored;
        _onExitRequested = onExitRequested;

        var lifetime = Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
        _hiddenWindows = lifetime != null
            ? lifetime.Windows.Where(w => w.IsVisible).ToList()
            : [primaryWindow];
        if (!_hiddenWindows.Contains(primaryWindow))
            _hiddenWindows.Insert(0, primaryWindow);

        var openItem = new NativeMenuItem("Open SparkyEdit");
        openItem.Click += (_, _) => Restore();

        var exitItem = new NativeMenuItem("Cancel downloads and Exit");
        exitItem.Click += (_, _) => CancelAndExit();

        var menu = new NativeMenu();
        menu.Items.Add(openItem);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(exitItem);

        _tray = new TrayIcon
        {
            Icon = global::SparkyEdit.AppIcon.Load(),
            ToolTipText = BuildTooltip(),
            Menu = menu,
            IsVisible = true,
        };
        _tray.Clicked += (_, _) => Restore();

        if (Application.Current is { } app)
        {
            TrayIcons icons = TrayIcon.GetIcons(app) ?? new TrayIcons();
            if (!icons.Contains(_tray))
                icons.Add(_tray);
            TrayIcon.SetIcons(app, icons);
        }

        if (!_subscribed)
        {
            _subscribed = true;
            AiInstallService.Instance.Changed += OnInstallChanged;
        }

        foreach (Window w in _hiddenWindows)
        {
            try { w.Hide(); }
            catch { }
        }
    }

    public void Restore()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_tray == null)
                return;

            List<Window> toShow = _hiddenWindows;
            Window? primary = _primaryWindow;
            Action? onRestored = _onRestored;
            TeardownState();

            foreach (Window w in toShow)
            {
                try
                {
                    if (w.PlatformImpl != null)
                        w.Show();
                }
                catch { }
            }

            if (primary != null)
            {
                try
                {
                    if (primary.WindowState == WindowState.Minimized)
                        primary.WindowState = WindowState.Normal;
                    primary.Activate();
                }
                catch { }
            }

            onRestored?.Invoke();
        });
    }

    public void CancelAndExit()
    {
        AiInstallService.Instance.CancelAll();
        Dispatcher.UIThread.Post(() =>
        {
            Action? onExit = _onExitRequested;
            TeardownState();
            onExit?.Invoke();
        });
    }

    private void OnInstallChanged(string? _)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_tray == null)
                return;

            if (!AiInstallService.Instance.HasActiveInstalls)
            {
                Action? onExit = _onExitRequested;
                TeardownState();
                onExit?.Invoke();
                return;
            }

            try
            {
                _tray.ToolTipText = BuildTooltip();
            }
            catch { }
        });
    }

    private static string BuildTooltip()
    {
        string desc = AiInstallService.Instance.DescribeActiveDownloads();
        string full = string.IsNullOrWhiteSpace(desc)
            ? "SparkyEdit — Finishing AI install..."
            : $"SparkyEdit — {desc}";
        return full.Length <= 63 ? full : full[..60] + "...";
    }

    private void TeardownState()
    {
        if (_subscribed)
        {
            _subscribed = false;
            AiInstallService.Instance.Changed -= OnInstallChanged;
        }

        _hiddenWindows = [];
        _primaryWindow = null;
        _onRestored = null;
        _onExitRequested = null;
        CleanupTray();
    }

    private void CleanupTray()
    {
        TrayIcon? tray = _tray;
        _tray = null;
        if (tray == null)
            return;

        try
        {
            if (Dispatcher.UIThread.CheckAccess() && Application.Current is { } app)
                TrayIcon.GetIcons(app)?.Remove(tray);
        }
        catch { }
        try { tray.IsVisible = false; } catch { }
        try { tray.Dispose(); } catch { }
    }
}
