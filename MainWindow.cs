using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using SparkyEdit.Features;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace SparkyEdit;

public class MainWindow : Window
{
    private bool _closeConfirmed;
    private bool _downloadCloseHandled;
    private bool _exitingFromTray;
    private bool _promptingDownloadClose;
    private bool _thumbnailDone;
    private DockWorkspaceManager? _workspace;

    /// <summary>Puts the editor window where it was when it closed last time (the screen included), if that place is still on a screen.</summary>
    private void RestoreWindowPlace()
    {
        string[] parts = SettingsStore.Instance.Current.MainWindowPlace.Split(',');
        if (parts.Length != 5
            || !int.TryParse(parts[0], out int x) || !int.TryParse(parts[1], out int y)
            || !int.TryParse(parts[2], out int w) || !int.TryParse(parts[3], out int h) || w < 400 || h < 300)
            return;

        bool maximized = parts[4] == "1";
        WindowStartupLocation = WindowStartupLocation.Manual;
        Position = new PixelPoint(x, y);
        Width = w;
        Height = h;

        Opened += (_, _) =>
        {
            // The screen may be gone since (a monitor unplugged): then the system places the window
            var strip = new PixelRect(Position.X, Position.Y, Math.Max(1, w), 40);
            bool onScreen = Screens.All.Any(sc => sc.WorkingArea.Intersect(strip) is { Width: >= 100, Height: >= 20 });
            if (!onScreen)
            {
                WindowStartupLocation = WindowStartupLocation.CenterScreen;
                if (Screens.Primary is { } primary)
                    Position = new PixelPoint(primary.WorkingArea.X + 60, primary.WorkingArea.Y + 60);
                return;
            }
            if (Position.X != x || Position.Y != y)
                Position = new PixelPoint(x, y); // asked again: the window manager may have placed it by itself
            if (maximized)
                WindowState = WindowState.Maximized;
        };
    }

    private void SaveWindowPlace()
    {
        if (WindowState == WindowState.Minimized || ClientSize.Width < 400 || ClientSize.Height < 300)
            return;
        string place = $"{Position.X},{Position.Y},{(int)ClientSize.Width},{(int)ClientSize.Height},{(WindowState == WindowState.Maximized ? 1 : 0)}";
        SettingsStore.Instance.Update(s => s with { MainWindowPlace = place });
    }

    private void OpenSceneViewer()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
            return;
        if (_workspace != null)
            // Toggle, the same as the TopBar button (the Scene Viewer renders by itself, so closing it is the way to see what the Viewer alone costs)
            _workspace.TogglePanel(DockPresets.SceneViewerId);
        else
            SparkyEdit.SceneViewerPanel.SceneViewerWindow.Instance.Show();
    }

    private static void OpenExport()
    {
        global::SparkyEdit.AssetPanel.TextStyleTarget.Clear(); // a marked word is a helper of the Text Style tab, never part of an export
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
            SparkyEdit.Features.ExportWindow.Instance.Show();
    }

    public MainWindow()
    {
        /*RendererDiagnostics.DebugOverlays = RendererDebugOverlays.Fps | RendererDebugOverlays.RenderTimeGraph;*/
        Title = "SparkyEdit";
        Width = 1280;
        Height = 720;
        Background = ThemeColors.Neutral[0];
        RestoreWindowPlace();

        // Settings are already loaded by AppLauncher (the startup window needs them first); they are saved on exit
        AutoSaver.Instance.Start();

        // Log window next to the editor (debug builds). Opened, not the constructor: the log window is owned by this window, which must be on screen first
#if DEBUG
        Opened += (_, _) => SparkyLogger.ShowWindow();
#endif

        // Dev harness (SPARKYEDIT_DEV=1 only): runs a benchmark by itself when SPARKYEDIT_DEV_AUTORUN is set
        if (SparkyEdit.Dev.DevPanel.IsEnabled)
            Opened += (_, _) => SparkyEdit.Dev.DevPanel.AutoRunIfRequested(this);

        // Scene Viewer: opened on demand (Ctrl+Shift+V or TopBar), or automatically when included in the active workspace preset

        // Closing: unsaved project changes and active AI downloads are checked first, then the thumbnail and settings are flushed
        Closing += (_, e) =>
        {
            if (_exitingFromTray)
            {
                AiModels.AiModelsWindow.Instance.Close();
                SettingsWindow.Instance.Close();
                SaveWindowPlace();
                _workspace?.SaveLayout();
                _workspace?.Shutdown();
                SaveService.Instance.OnCleanShutdown();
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
            SaveWindowPlace();
            _workspace?.SaveLayout();
            _workspace?.Shutdown();
            SaveService.Instance.OnCleanShutdown();
            FlushAllSettings();
        };

        Closed += (_, _) =>
        {
            if (Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
                desktop.Shutdown();
        };

        // Title: "name* - SparkyEdit" (the star = unsaved changes)
        SaveService.Instance.StateChanged += UpdateTitle;
        UpdateTitle();

        var mainLayout = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto, *")
        };

        // The viewer is a native (GPU) window that always covers Avalonia controls drawn over it, so the icon bar (TopBar) gets its own strip above the whole top area
        var previewMonitor = new SparkyEdit.ViewerPanel.CameraViewerWindow();
        var previewArea = new Grid { Children = { previewMonitor } };

        // Asset panel <-> timeline: the panel only raises events / asks questions, the timeline side does the editing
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

        // Effect controls: a dock panel of its own (docked, so nothing overlaps the native viewer)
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
        // Custom Elements: ready-made animated elements (time counter, procedural tree, fireworks), each one a custom clip imported through the asset panel
        var customElementsPanel = new global::SparkyEdit.CustomElementsPanel.CustomElementsPanelControl(paths => assetPanel.ImportAsync(paths));
        var materialsPanel = new global::SparkyEdit.MaterialsPanel.MaterialsPanelControl(
            onMaterialEdited: id => assetPanel.RefreshCardThumbnail(id),
            onMaterialCreated: id => assetPanel.SelectAsset(id),
            importImageAsync: path => assetPanel.ImportAsync([path]));
        assetPanel.SelectionChanged += assets => materialsPanel.SetSelectedAssets(assets);
        var scriptPanel = new global::SparkyEdit.ScriptPanel.ScriptPanelControl();
        // Record: record a microphone, keep the channel you want, add it to the assets
        var recordPanel = (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) ? (Control)new global::SparkyEdit.RecordPanel.RecordPanelControl() : new Border();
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
        // Web Images: search Bing and DuckDuckGo images and drag straight onto the timeline
        var webImagesPanel = new global::SparkyEdit.WebImagesPanel.WebImagesPanelControl();
        // Silence: select audio clips, set the sliders, trim the silences out of them
        var silencePanel = new global::SparkyEdit.SilencePanel.SilencePanelControl();
        // Depth Generation: Depth Anything 3 per-clip / In-Out / whole-source depth maps with incremental segment cache
        var depthPanel = new global::SparkyEdit.DepthPanel.DepthPanelControl();
        // Vocal Isolator: Inworld Voice Isolator splits audio clips into Vocals and Noise stems
        var vocalIsolatorPanel = new global::SparkyEdit.VocalIsolatorPanel.VocalIsolatorPanelControl();
        // AI Slow-Mo: RIFE v4.6 frame interpolation for Speed Ramp clips
        var slowMoPanel = new global::SparkyEdit.SlowMoPanel.SlowMoPanelControl();
        // One long-lived control per tool panel; each is registered below as a dock panel of its own
        var toolControls = new System.Collections.Generic.Dictionary<global::SparkyEdit.EffectControlsPanel.LeftPanelTab, Control>
        {
            [global::SparkyEdit.EffectControlsPanel.LeftPanelTab.Assets] = assetPanel,
            [global::SparkyEdit.EffectControlsPanel.LeftPanelTab.EffectsLibrary] = effectsPanel,
            [global::SparkyEdit.EffectControlsPanel.LeftPanelTab.Effects] = effectControls,
            [global::SparkyEdit.EffectControlsPanel.LeftPanelTab.Transitions] = transitionsPanel,
            [global::SparkyEdit.EffectControlsPanel.LeftPanelTab.TransitionControls] = transitionControls,
            [global::SparkyEdit.EffectControlsPanel.LeftPanelTab.TextStyle] = textStyle,
            [global::SparkyEdit.EffectControlsPanel.LeftPanelTab.Particles] = particlePanel,
            [global::SparkyEdit.EffectControlsPanel.LeftPanelTab.CustomElements] = customElementsPanel,
            [global::SparkyEdit.EffectControlsPanel.LeftPanelTab.Materials] = materialsPanel,
            [global::SparkyEdit.EffectControlsPanel.LeftPanelTab.Script] = scriptPanel,
            [global::SparkyEdit.EffectControlsPanel.LeftPanelTab.Record] = recordPanel,
            [global::SparkyEdit.EffectControlsPanel.LeftPanelTab.Track] = trackPanel,
            [global::SparkyEdit.EffectControlsPanel.LeftPanelTab.Roto] = rotoPanel,
            [global::SparkyEdit.EffectControlsPanel.LeftPanelTab.Tts] = ttsPanel,
            [global::SparkyEdit.EffectControlsPanel.LeftPanelTab.Transcribe] = transcribePanel,
            [global::SparkyEdit.EffectControlsPanel.LeftPanelTab.ImageGen] = imageGenPanel,
            [global::SparkyEdit.EffectControlsPanel.LeftPanelTab.Fonts] = fontsPanel,
            [global::SparkyEdit.EffectControlsPanel.LeftPanelTab.WebImages] = webImagesPanel,
            [global::SparkyEdit.EffectControlsPanel.LeftPanelTab.Silence] = silencePanel,
            [global::SparkyEdit.EffectControlsPanel.LeftPanelTab.DepthGen] = depthPanel,
            [global::SparkyEdit.EffectControlsPanel.LeftPanelTab.VocalIsolator] = vocalIsolatorPanel,
            [global::SparkyEdit.EffectControlsPanel.LeftPanelTab.SlowMo] = slowMoPanel,
        };

        // An SRT card of the Assets panel (double click) opens its captions in the editor of the Transcribe tab
        assetPanel.OpenCaptionsRequested += jsonPath =>
        {
            _workspace?.FocusOrOpenPanel(global::SparkyEdit.EffectControlsPanel.ToolPanels.IdOf(global::SparkyEdit.EffectControlsPanel.LeftPanelTab.Transcribe));
            transcribePanel.OpenEditor(jsonPath);
        };

        // The workspace owns the panels; it is made before the top bar, whose icons toggle them
        var workspace = new DockWorkspaceManager(this);
        _workspace = workspace;

        // Icon bar above the workspace: one toggle per panel and window, plus Export (layouts live in Settings > General)
        var topBar = new global::SparkyEdit.Features.TopBar(workspace, OpenExport, SparkyEdit.Dev.DevPanel.IsEnabled ? () => SparkyEdit.Dev.DevPanel.Toggle(this) : null);
        effectControls.HasEffectsChanged += has => topBar.SetDot(global::SparkyEdit.EffectControlsPanel.LeftPanelTab.Effects, has);
        Grid.SetRow(topBar, 0);

        // Ctrl+, toggles the settings from anywhere in the window (tunnel: before the timeline sees the key)
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.OemComma && e.KeyModifiers == KeyModifiers.Control)
            {
                SettingsWindow.Instance.Toggle();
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
                global::SparkyEdit.Features.ShortcutsWindow.Instance.Toggle();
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
                SketchfabWindow.Instance.Toggle();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.F && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift))
            {
                _workspace?.TogglePanel(global::SparkyEdit.EffectControlsPanel.ToolPanels.IdOf(global::SparkyEdit.EffectControlsPanel.LeftPanelTab.Fonts));
                e.Handled = true;
                return;
            }

            // Ctrl+Shift+0: reset layout to the default Editing workspace
            if (e.Key == Key.D0 && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift))
            {
                ResetLayout();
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

        var timelinePanel = new TimelinePanelControl();

        foreach (var info in global::SparkyEdit.EffectControlsPanel.ToolPanels.All)
        {
            Control control = toolControls[info.Tab];
            workspace.Register(new DockPanelDescriptor(info.Id, info.Title, () => control, Required: false, KeepAlive: true, Group: DockPresets.ToolsGroup));
        }
        workspace.Register(new DockPanelDescriptor(DockPresets.ViewerId, "Viewer", () => previewArea, Required: false, KeepAlive: true));
        workspace.Register(new DockPanelDescriptor(DockPresets.TimelineId, "Timeline", () => timelinePanel, Required: false, KeepAlive: true));
        workspace.Register(new DockPanelDescriptor(DockPresets.SceneViewerId, "Scene Viewer", () => new SparkyEdit.SceneViewerPanel.SceneViewerPanelControl(), Required: false));
        workspace.Register(new DockPanelDescriptor(DockPresets.ExportQueueId, "Export Queue", () => new ExportQueuePanelControl(), Required: false));
        // A selected word stays marked only while the Text Style panel is on screen
        string textStyleId = global::SparkyEdit.EffectControlsPanel.ToolPanels.IdOf(global::SparkyEdit.EffectControlsPanel.LeftPanelTab.TextStyle);
        workspace.LayoutChanged += () => global::SparkyEdit.AssetPanel.TextStyleTarget.Enabled = workspace.IsPanelVisible(textStyleId);
        workspace.LoadFromSettings();
        Grid.SetRow(workspace.MainHost, 1);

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

        mainLayout.Children.Add(topBar);
        mainLayout.Children.Add(workspace.MainHost);
        mainLayout.Children.Add(notificationOverlay);
        mainLayout.Children.Add(contextMenuOverlay); // Must be LAST to render on top
        Content = UiScale.Wrap(this, mainLayout); // follows the interface scale of the settings

        // Highest priority: while a menu is open it gets first pick of every press, drag and wheel
        InputDispatcher.Instance.Register(ContextMenuInput.Instance, priority: 200);

        /*Test();*/
    }

    private void ResetLayout() => _workspace?.ApplyPreset("Editing");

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