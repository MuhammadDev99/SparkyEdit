using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using SparkyEdit.Features;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel;
using System;
using System.Threading.Tasks;

namespace SparkyEdit;

public class MainWindow : Window
{
    private bool _closeConfirmed;

    private static void OpenSceneViewer()
    {
        if (OperatingSystem.IsWindows())
            SparkyEdit.SceneViewerPanel.SceneViewerWindow.Instance.Show();
    }

    public MainWindow()
    {
        /*RendererDiagnostics.DebugOverlays = RendererDebugOverlays.Fps | RendererDebugOverlays.RenderTimeGraph;*/
        Title = "SparkyEdit";
        Width = 1280;
        Height = 720;
        Background = ThemeColors.Neutral[0];

        // Settings are already loaded by AppLauncher (the startup window needs them first); they are saved on exit
        AutoSaver.Instance.Start();

        // Log window next to the editor (debug builds). Opened, not the constructor: the log window is owned by this window, which must be on screen first
#if DEBUG
        Opened += (_, _) => SparkyLogger.ShowWindow();
#endif

        // Scene Viewer: its own window (the editor has no room for it); opened with the editor, reopened with the button / Ctrl+Shift+V
        Opened += (_, _) => OpenSceneViewer();

        // Closing: unsaved project changes get a Save / Don't save / Cancel prompt first, then the settings are flushed
        Closing += (_, e) =>
        {
            if (!_closeConfirmed && SaveService.Instance.IsDirty)
            {
                e.Cancel = true;
                Fire(ConfirmCloseAsync);
                return;
            }
            SettingsStore.Instance.Flush();
            global::SparkyEdit.PlaybackPipeline.SceneComposition.SceneSettings.Flush();
            RecentProjectsStore.Instance.Flush();
        };

        // Title: "name* - SparkyEdit" (the star = unsaved changes)
        SaveService.Instance.StateChanged += UpdateTitle;
        UpdateTitle();

        var mainLayout = new Grid
        {
            RowDefinitions = new RowDefinitions("6*, 4*")
        };

        // Top 60%: Viewer / Bins Placeholder
        var topArea = new Border
        {
            Background = ThemeColors.Neutral[1],
            BorderBrush = ThemeColors.Neutral[3],
            BorderThickness = new Avalonia.Thickness(0, 0, 0, 1),
        };

        // Settings button: top-right corner of the main window, outside the timeline (Ctrl+, does the same)
        var settingsButton = new Button
        {
            Content = "⚙",
            FontSize = 16,
            Width = 32,
            Height = 32,
            Padding = new Avalonia.Thickness(0),
            Background = Brushes.Transparent,
            Foreground = ThemeColors.Neutral[10],
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Margin = new Avalonia.Thickness(0, 4, 8, 4),
        };
        ToolTip.SetTip(settingsButton, "Settings (Ctrl+,)");
        var sceneButton = new Button
        {
            Content = "Scene",
            Height = 32,
            Padding = new Avalonia.Thickness(10, 0),
            Background = Brushes.Transparent,
            Foreground = ThemeColors.Neutral[10],
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
            VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Margin = new Avalonia.Thickness(0, 4, 48, 4),
        };
        ToolTip.SetTip(sceneButton, "Scene Viewer (Ctrl+Shift+V)");
        sceneButton.Click += (_, _) => OpenSceneViewer();
        var sketchfabButton = new Button
        {
            Content = "Sketchfab",
            Height = 32,
            Padding = new Avalonia.Thickness(10, 0),
            Background = Brushes.Transparent,
            Foreground = ThemeColors.Neutral[10],
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
            VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Margin = new Avalonia.Thickness(0, 4, 112, 4),
        };
        ToolTip.SetTip(sketchfabButton, "Download 3D models from Sketchfab (Ctrl+Shift+M)");
        sketchfabButton.Click += (_, _) => SketchfabWindow.Instance.Show();
        settingsButton.Click += (_, _) => SettingsWindow.Instance.Show();

        // The viewer is a native (GPU) window that always covers Avalonia controls drawn over it, so the button gets its own strip above it
        var previewMonitor = new SparkyEdit.ViewerPanel.CameraViewerWindow();
        Grid.SetRow(settingsButton, 0);
        Grid.SetRow(sceneButton, 0);
        Grid.SetRow(sketchfabButton, 0);
        Grid.SetRow(previewMonitor, 1);
        var previewArea = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*"),
            Children =
            {
                settingsButton,
                sceneButton,
                sketchfabButton,
                previewMonitor,
            }
        };

        // Left: asset panel (drag the splitter to resize). Right: preview monitor.
        var assetPanel = new AssetPanel.AssetPanelControl();

        // Asset panel <-> timeline: the panel only raises events / asks questions, the timeline side does the editing
        assetPanel.PlaceRequested += global::SparkyEdit.TimelinePanel.Features.AssetPlacement.PlaceAtPlayhead;
        assetPanel.OpenSequenceRequested += sequence => global::SparkyEdit.TimelinePanel.TimelineContext.Instance.OpenTimelineTab?.Invoke(sequence.Timeline);
        assetPanel.GetAssetUsage = global::SparkyEdit.TimelinePanel.Features.AssetUsage.Describe;
        assetPanel.RemoveAssetUsages = global::SparkyEdit.TimelinePanel.Features.AssetUsage.RemoveClips;
        global::SparkyEdit.TimelinePanel.Features.AssetPlacement.SelectedAssets = () => assetPanel.SelectedAssets;

        // Sketchfab window -> asset panel: a finished download goes through the normal import (zip unpacking, duplicate check, progress card)
        SketchfabWindow.Instance.ImportHandler = assetPanel.ImportAsync;
        var splitter = new GridSplitter
        {
            Width = 4,
            ResizeDirection = GridResizeDirection.Columns,
            Background = ThemeColors.Neutral[3],
        };
        var topGrid = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(430, GridUnitType.Pixel) { MinWidth = 280 },
                new ColumnDefinition(4, GridUnitType.Pixel),
                new ColumnDefinition(1, GridUnitType.Star) { MinWidth = 200 },
            },
        };

        // Effect controls: a tab beside the asset panel (same column, so nothing overlaps the native viewer)
        var effectControls = new global::SparkyEdit.EffectControlsPanel.EffectControlsPanelControl(
            global::SparkyEdit.TimelinePanel.Features.EffectCommands.Instance
        );
        var leftHost = new global::SparkyEdit.EffectControlsPanel.LeftPanelHost(assetPanel, effectControls);

        Grid.SetColumn(leftHost, 0);
        Grid.SetColumn(splitter, 1);
        Grid.SetColumn(previewArea, 2);
        topGrid.Children.Add(leftHost);
        topGrid.Children.Add(splitter);
        topGrid.Children.Add(previewArea);
        topArea.Child = topGrid;

        // Ctrl+, opens the settings from anywhere in the window (tunnel: before the timeline sees the key)
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.OemComma && e.KeyModifiers == KeyModifiers.Control)
            {
                SettingsWindow.Instance.Show();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.V && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift))
            {
                OpenSceneViewer();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.M && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift))
            {
                SketchfabWindow.Instance.Show();
                e.Handled = true;
                return;
            }

            // Project: Ctrl+N new, Ctrl+O open, Ctrl+S save, Ctrl+Shift+S save as
            bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control) && !e.KeyModifiers.HasFlag(KeyModifiers.Alt);
            bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            if (!ctrl)
                return;

            switch (e.Key)
            {
                case Key.S:
                    Fire(() => shift ? SaveService.Instance.SaveAsAsync() : SaveService.Instance.SaveAsync());
                    e.Handled = true;
                    break;
                case Key.O when !shift:
                    Fire(() => SaveService.Instance.OpenAsync());
                    e.Handled = true;
                    break;
                case Key.N when !shift:
                    Fire(() => SaveService.Instance.NewProjectAsync());
                    e.Handled = true;
                    break;
            }
        }, RoutingStrategies.Tunnel);
        Grid.SetRow(topArea, 0);

        // Bottom 40%: Timeline Panel
        var timelinePanel = new TimelinePanelControl();
        Grid.SetRow(timelinePanel, 1);

        // Notification overlay: spans all rows, renders on top, transparent to hits below
        var notificationOverlay = new NotificationView
        {
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch,
        };
        Grid.SetRow(notificationOverlay, 0);
        Grid.SetRowSpan(notificationOverlay, 2);

        // Context menu overlay: same trick as the notifications, and above them
        var contextMenuOverlay = new ContextMenuView
        {
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch,
        };
        Grid.SetRow(contextMenuOverlay, 0);
        Grid.SetRowSpan(contextMenuOverlay, 2);

        mainLayout.Children.Add(topArea);
        mainLayout.Children.Add(timelinePanel);
        mainLayout.Children.Add(notificationOverlay);
        mainLayout.Children.Add(contextMenuOverlay); // Must be LAST to render on top
        Content = mainLayout;

        // Highest priority: while a menu is open it gets first pick of every press, drag and wheel
        InputDispatcher.Instance.Register(ContextMenuInput.Instance, priority: 200);

        /*Test();*/
    }

    private void UpdateTitle() =>
        Title = $"{ProjectContext.Instance.Name}{(SaveService.Instance.IsDirty ? "*" : string.Empty)} - SparkyEdit";

    private async Task ConfirmCloseAsync()
    {
        if (await SaveService.Instance.ConfirmCanDiscardAsync())
        {
            _closeConfirmed = true;
            Close();
        }
    }

    /// <summary>Runs a project command from an event handler: nothing is awaited by the caller, and a failure is shown instead of lost.</summary>
    private static async void Fire(Func<Task> command)
    {
        try
        {
            await command();
        }
        catch (Exception ex)
        {
            NotificationPortal.Instance.Show(
                new Notification
                {
                    Type = NotificationType.Error,
                    Title = "Project command failed",
                    Content = ex.Message,
                    DurationMs = 6000,
                }
            );
        }
    }

    void Test()
    {
        NotificationPortal.Instance.Show(new Notification
        {
            Type = NotificationType.Information,
            Title = "Welcome",
            Content = "SparkyEdit is ready.",
            DurationMs = 40000,
        });
        NotificationPortal.Instance.Show(new Notification
        {
            Type = NotificationType.Warning,
            Title = "Welcome",
            Content = "SparkyEdit is ready.",
            DurationMs = 40000,
        });
        NotificationPortal.Instance.Show(new Notification
        {
            Type = NotificationType.Error,
            Title = "Welcome",
            Content = "SparkyEdit is ready.",
            DurationMs = 40000,
        });
    }
}