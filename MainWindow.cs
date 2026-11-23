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
    private bool _downloadCloseHandled;
    private bool _exitingFromTray;
    private bool _promptingDownloadClose;
    private bool _thumbnailDone;

    private static void OpenSceneViewer()
    {
        if (OperatingSystem.IsWindows())
            SparkyEdit.SceneViewerPanel.SceneViewerWindow.Instance.Show();
    }

    private static void OpenExport()
    {
        global::SparkyEdit.AssetPanel.TextStyleTarget.Clear(); // a marked word is a helper of the Text Style tab, never part of an export
        if (OperatingSystem.IsWindows())
            SparkyEdit.Features.ExportWindow.Instance.Show();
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

        // Closing: unsaved project changes and active AI downloads are checked first, then the thumbnail and settings are flushed
        Closing += (_, e) =>
        {
            if (_exitingFromTray)
            {
                AiModels.AiModelsWindow.Instance.Close();
                SettingsWindow.Instance.Close();
                FlushAllSettings();
                return;
            }

            if (!_closeConfirmed && SaveService.Instance.IsDirty)
            {
                e.Cancel = true;
                Fire(ConfirmCloseAsync);
                return;
            }

            if (!_downloadCloseHandled && AiInstallService.Instance.HasActiveInstalls)
            {
                e.Cancel = true;
                if (!_promptingDownloadClose)
                    Fire(ConfirmDownloadCloseAsync);
                return;
            }

            // Last look at the project: the thumbnail gets the playhead frame as it is now. The window stays open for the moment it takes.
            if (!_thumbnailDone && SaveService.Instance.CurrentPath != null)
            {
                e.Cancel = true;
                Fire(CloseAfterThumbnailAsync);
                return;
            }
            AiModels.AiModelsWindow.Instance.Close();
            SettingsWindow.Instance.Close();
            FlushAllSettings();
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

        // The viewer is a native (GPU) window that always covers Avalonia controls drawn over it, so the icon bar (TopBar) gets its own strip above the whole top area
        var previewMonitor = new SparkyEdit.ViewerPanel.CameraViewerWindow();
        var previewArea = new Grid { Children = { previewMonitor } };

        // Left: asset panel (drag the splitter to resize). Right: preview monitor.
        var assetPanel = new AssetPanel.AssetPanelControl();

        // Asset panel <-> timeline: the panel only raises events / asks questions, the timeline side does the editing
        assetPanel.PlaceRequested += global::SparkyEdit.TimelinePanel.Features.AssetPlacement.PlaceAtPlayhead;
        assetPanel.CopyRequested += global::SparkyEdit.TimelinePanel.Features.AssetPlacement.SetCopied; // Ctrl+C here, Ctrl+V on the timeline
        assetPanel.OpenSequenceRequested += sequence => global::SparkyEdit.TimelinePanel.TimelineContext.Instance.OpenTimelineTab?.Invoke(sequence.Timeline);
        assetPanel.GetAssetUsage = global::SparkyEdit.TimelinePanel.Features.AssetUsage.Describe;
        assetPanel.RemoveAssetUsages = global::SparkyEdit.TimelinePanel.Features.AssetUsage.RemoveClips;
        global::SparkyEdit.TimelinePanel.Features.AssetPlacement.SelectedAssets = () => assetPanel.SelectedAssets;

        // Sketchfab window -> asset panel: a finished download goes through the normal import (zip unpacking, duplicate check, progress card)
        SketchfabWindow.Instance.ImportHandler = assetPanel.ImportAsync;
        var topGrid = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(430, GridUnitType.Pixel) { MinWidth = 280 },
                new ColumnDefinition(4, GridUnitType.Pixel),
                new ColumnDefinition(1, GridUnitType.Star) { MinWidth = 200 },
            },
        };
        // The bar between the left panels and the viewer (sets the column width from the pointer's place: no jitter next to the native viewer window)
        var splitter = new ColumnSplitter(topGrid, sizedColumn: 0, otherColumn: 2) { Width = 4, Background = ThemeColors.Neutral[3] };

        // Effect controls: a tab beside the asset panel (same column, so nothing overlaps the native viewer)
        var effectControls = new global::SparkyEdit.EffectControlsPanel.EffectControlsPanelControl(
            global::SparkyEdit.TimelinePanel.Features.EffectCommands.Instance
        );
        // Effects: the library of effects (its Visual / Text / Audio switch: shader effects for pictures, the text effects presets, audio). Drag a card onto a clip, or select clips and press Apply. Their parameters show up in Effect Controls
        var effectsPanel = new global::SparkyEdit.EffectsPanel.EffectsPanelControl();
        // Transitions: another tab of the same cell (its Visual / Text / Audio switch also holds the text animations: presets for text clips). It only asks the timeline side to apply a look to the selected clips (2D clips only)
        var transitionsPanel = new global::SparkyEdit.TransitionsPanel.TransitionsPanelControl();
        // Transition controls: the parameters and speed curve of the selected timeline transitions (the fourth tab)
        var transitionControls = new global::SparkyEdit.TransitionControlsPanel.TransitionControlsPanelControl(
            global::SparkyEdit.TimelinePanel.Features.TransitionCommands.Instance
        );
        // Text style: the look of the selected letters (or of the whole text), a tab of the same cell
        var textStyle = new global::SparkyEdit.AssetPanel.TextStylePanelControl();
        // Particles: smoke, clouds, gas, steam. A new emitter goes through the asset panel's own import, so it is a normal asset
        var particlePanel = new global::SparkyEdit.ParticlePanel.ParticlePanelControl(paths => assetPanel.ImportAsync(paths));
        var scriptPanel = new global::SparkyEdit.ScriptPanel.ScriptPanelControl();
        // Record: record a microphone, keep the channel you want, add it to the assets
        var recordPanel = OperatingSystem.IsWindows() ? (Control)new global::SparkyEdit.RecordPanel.RecordPanelControl() : new Border();
        // Track: follow a point of a video clip (a logo ...) and pin another clip to it
        var trackPanel = new global::SparkyEdit.TrackPanel.TrackPanelControl();
        // Rotoscoping: keyframed vector/spline alpha cutout masks on the selected clip
        var rotoPanel = new global::SparkyEdit.RotoPanel.RotoPanelControl();
        // Text to Speech: IndexTTS-2.5 voice cloning and expressive speech synthesis
        var ttsPanel = new global::SparkyEdit.TtsPanel.TtsPanelControl();
        // Transcribe: Qwen3-ASR + ForcedAligner + MossFormer2 overlapping speech transcription into Text clips
        var transcribePanel = new global::SparkyEdit.TranscribePanel.TranscribePanelControl();
        // Image Gen: Krea-2-Turbo W4A4 Nunchaku local image generation
        var imageGenPanel = new global::SparkyEdit.ImageGenPanel.ImageGenPanelControl();
        // Fonts: browse the Google Fonts families and install them for the current Windows user
        var fontsPanel = new global::SparkyEdit.FontsPanel.FontsPanelControl();
        // Silence: select audio clips, set the sliders, trim the silences out of them
        var silencePanel = new global::SparkyEdit.SilencePanel.SilencePanelControl();
        // Depth Generation: Depth Anything 3 per-clip / In-Out / whole-source depth maps with incremental segment cache
        var depthPanel = new global::SparkyEdit.DepthPanel.DepthPanelControl();
        // Vocal Isolator: Inworld Voice Isolator splits audio clips into Vocals and Noise stems
        var vocalIsolatorPanel = new global::SparkyEdit.VocalIsolatorPanel.VocalIsolatorPanelControl();
        var leftHost = new global::SparkyEdit.EffectControlsPanel.LeftPanelHost(assetPanel, effectsPanel, effectControls, transitionsPanel, transitionControls, textStyle, particlePanel, scriptPanel, recordPanel, trackPanel, rotoPanel, ttsPanel, transcribePanel, imageGenPanel, fontsPanel, silencePanel, depthPanel, vocalIsolatorPanel);

        // An SRT card of the Assets panel (double click) opens its captions in the editor of the Transcribe tab
        assetPanel.OpenCaptionsRequested += jsonPath =>
        {
            leftHost.ShowTranscribe();
            transcribePanel.OpenEditor(jsonPath);
        };

        Grid.SetColumn(leftHost, 0);
        Grid.SetColumn(splitter, 1);
        Grid.SetColumn(previewArea, 2);
        topGrid.Children.Add(leftHost);
        topGrid.Children.Add(splitter);
        topGrid.Children.Add(previewArea);
        // Icon bar above both columns: the panel icons of the left cell, then Export / Sketchfab / Scene / Settings
        var topBar = new global::SparkyEdit.Features.TopBar(leftHost, OpenExport, () => SketchfabWindow.Instance.Show(), OpenSceneViewer, () => SettingsWindow.Instance.Show(), () => global::SparkyEdit.Features.ShortcutsWindow.Instance.Show());
        effectControls.HasEffectsChanged += has => topBar.SetDot(global::SparkyEdit.EffectControlsPanel.LeftPanelTab.Effects, has);
        Grid.SetRow(topBar, 0);
        Grid.SetRow(topGrid, 1);
        topArea.Child = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*"),
            Children = { topBar, topGrid },
        };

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

            // Ctrl+Shift+K: the Keyboard Shortcuts window (fixed, so a bad remapping can never lock the user out of it)
            if (e.Key == Key.K && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift))
            {
                global::SparkyEdit.Features.ShortcutsWindow.Instance.Show();
                e.Handled = true;
                return;
            }

            // Ctrl+Shift+L: the log window (SparkyLogger). Works in Release builds too: only Debug builds open it by themselves, so a Release run has no logger overhead until you ask for it
            if (e.Key == Key.L && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift))
            {
                SparkyLogger.ToggleWindow();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.M && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift))
            {
                SketchfabWindow.Instance.Show();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.F && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift))
            {
                leftHost.ShowFonts();
                e.Handled = true;
                return;
            }

            // Ctrl+E: export the timeline to a video file
            if (e.Key == Key.E && e.KeyModifiers == KeyModifiers.Control)
            {
                OpenExport();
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

    private async Task CloseAfterThumbnailAsync()
    {
        try
        {
            await global::SparkyEdit.Features.ProjectThumbnail.CaptureOnLeaveAsync(SaveService.Instance.CurrentPath);
        }
        finally
        {
            _thumbnailDone = true;
            Close();
        }
    }

    private static void FlushAllSettings()
    {
        SettingsStore.Instance.Flush();
        global::SparkyEdit.Features.ShortcutStore.Flush();
        global::SparkyEdit.PlaybackPipeline.SceneComposition.SceneSettings.Flush();
        RecentProjectsStore.Instance.Flush();
    }

    private async Task ConfirmCloseAsync()
    {
        if (await SaveService.Instance.ConfirmCanDiscardAsync())
        {
            _closeConfirmed = true;
            Close();
        }
    }

    private async Task ConfirmDownloadCloseAsync()
    {
        _promptingDownloadClose = true;
        try
        {
            AiCloseDownloadChoice choice = await AiDownloadCloseDialog.AskAsync(this);
            if (choice == AiCloseDownloadChoice.KeepOpen)
            {
                _closeConfirmed = false;
                return;
            }

            if (choice == AiCloseDownloadChoice.CancelAndExit)
            {
                AiInstallService.Instance.CancelAll();
                _downloadCloseHandled = true;
                Close();
                return;
            }

            FlushAllSettings();
            AiDownloadTrayController.Instance.MinimizeForDownloads(
                this,
                onRestored: () =>
                {
                    _closeConfirmed = false;
                    _downloadCloseHandled = false;
                },
                onExitRequested: () =>
                {
                    _exitingFromTray = true;
                    _closeConfirmed = true;
                    _downloadCloseHandled = true;
                    _thumbnailDone = true;
                    Close();
                });
        }
        finally
        {
            _promptingDownloadClose = false;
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