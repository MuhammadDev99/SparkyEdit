namespace SparkyEdit.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using SparkyEdit.Themes;
using System;
using System.Collections.Generic;
using System.IO;

/// <summary>
/// The settings window. Non-modal, no OK / Cancel: every control writes straight to <see cref="SettingsStore"/>
/// and the timeline behind the window updates at once. Pages are listed on the left (see <see cref="SettingsPage"/>).
/// </summary>
public sealed partial class SettingsWindow : ISettingsWindowOperations, ISingleton<SettingsWindow>
{
    public static SettingsWindow Instance { get; } = new();

    private Window? _window;
    private Action<SettingsPage>? _selectPage;
    private SettingsOrigin _origin;
    private SettingsPage _currentPage = SettingsPage.General;

    private SettingsWindow() { }

    public bool IsOpen => _window != null;

    /// <summary>Raised when the window opens or closes (the top bar button follows it to show whether the window is on).</summary>
    public event Action? OpenChanged;

    public void Show(SettingsPage? page = null, SettingsOrigin origin = SettingsOrigin.Editor)
    {
        if (_window != null)
        {
            if (_origin == origin)
            {
                if (page is { } p)
                    _selectPage?.Invoke(p);
                _window.Activate();
                return;
            }

            // Opened from somewhere else: rebuild so it offers the right settings (keeps the current page unless one is asked for).
            page ??= _currentPage;
            Close();
        }

        _origin = origin;
        Window window = Build(origin, out Action<SettingsPage> buildSelect, out Action detach);
        void selectPage(SettingsPage target)
        {
            _currentPage = target;
            buildSelect(target);
        }

        _window = window;
        _selectPage = selectPage;
        selectPage(page ?? SettingsPage.General);

        // A language change rebuilds the window: every text and the layout direction are fixed when it is built.
        Action onLanguageChanged = () => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_window, window))
                return;
            SettingsPage keepPage = _currentPage;
            SettingsOrigin keepOrigin = _origin;
            Close();
            Show(keepPage, keepOrigin);
        });
        Loc.LanguageChanged += onLanguageChanged;

        window.Closed += (_, _) =>
        {
            Loc.LanguageChanged -= onLanguageChanged;
            detach();
            if (ReferenceEquals(_window, window))
            {
                _window = null;
                _selectPage = null;
                OpenChanged?.Invoke();
            }
        };

        Window? owner = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (owner != null)
            window.Show(owner);
        else
            window.Show();
        OpenChanged?.Invoke();
    }

    public void Close()
    {
        Window? window = _window;
        _window = null;
        _selectPage = null;
        window?.Close();
        if (window != null)
            OpenChanged?.Invoke(); // Closed finds _window already cleared, so it does not raise it
    }

    /// <summary>Opens the window, or closes it when it is open (the top bar button and Ctrl+,).</summary>
    public void Toggle()
    {
        if (_window != null)
            Close();
        else
            Show();
    }

    // =====================================================================
    // View
    // =====================================================================

    private static Window Build(SettingsOrigin origin, out Action<SettingsPage> selectPage, out Action detach)
    {
        ISettingsOperations store = SettingsStore.Instance;
        var refreshers = new List<Action>(); // each control re-reads the store when it changes (e.g. after Reset)
        var stoppers = new List<Action>(); // stops what a page started (the audio tests) when the window closes or the page is left

        // ---- General page ----
        var generalPage = new StackPanel { Spacing = 30 };
        generalPage.Children.Add(PageTitle("General"));

        generalPage.Children.Add(
            Setting(
                "Language",
                "The language of the SparkyEdit interface. The change applies at once and is remembered the next time SparkyEdit starts. Parts of the editor that are not translated yet, such as the timeline and the effect panels, stay in English.",
                MakeLanguageChoice(refreshers, store)
            )
        );

        generalPage.Children.Add(
            Setting(
                "Theme",
                "Dark, light, or match your system's colour theme for the whole editor. The change applies at once and is remembered the next time SparkyEdit starts.",
                MakeChoice<AppThemeMode>(
                    refreshers,
                    [
                        (AppThemeMode.Dark, "Dark"),
                        (AppThemeMode.Light, "Light"),
                        (AppThemeMode.System, "System"),
                    ],
                    () => store.Current.Theme,
                    v => store.Update(s => s with { Theme = v })
                )
            )
        );

        generalPage.Children.Add(
            Setting(
                "Interface scale",
                "Makes the editor bigger or smaller: text, icons, buttons and spacing together. It applies to the whole application, windows, menus and tool tips included.",
                MakeUiScaleSlider(refreshers, store)
            )
        );

        generalPage.Children.Add(
            Setting(
                "Startup window",
                "When SparkyEdit starts, first show a window to create a new project or continue a recent one. Turn it off to start in an empty editor.",
                MakeStartupSwitch(refreshers, store)
            )
        );

        generalPage.Children.Add(
            Setting(
                "Crash and error reports",
                "Automatically send anonymous crash reports and error diagnostics to sparkyedit.com to help improve SparkyEdit. No project files or personal media are included.",
                MakeCrashReportsSwitch(refreshers, store)
            )
        );

        generalPage.Children.Add(
            Setting(
                "Updates",
                "Check sparkyedit.com for new SparkyEdit releases. No personal data is sent.",
                MakeUpdatesSection(refreshers, store)
            )
        );

        var openShortcuts = new Button { Content = Loc.T("Keyboard shortcuts..."), FontSize = 14, Padding = new Thickness(16, 8), HorizontalAlignment = HorizontalAlignment.Left };
        openShortcuts.Click += (_, _) => ShortcutsWindow.Instance.Show();
        generalPage.Children.Add(
            Setting(
                "Keyboard shortcuts",
                "See every key of the Timeline, Effect Controls and Viewer, and change them. Your changes are saved in their own file (shortcuts.json), not in these settings, so \"Reset to defaults\" below does not touch them.",
                openShortcuts
            )
        );

        // ---- Layout page ----
        var layoutPage = new StackPanel { Spacing = 30 };
        layoutPage.Children.Add(PageTitle("Layout"));

        // While a layout is being put on screen the options are greyed out and a bar says so, until every window has settled
        var layoutBusyRow = new StackPanel { Spacing = 8, IsVisible = false };
        layoutBusyRow.Children.Add(new TextBlock { Text = Loc.T("Loading layout..."), FontSize = 14, Foreground = ThemeColors.Neutral[12] });
        layoutBusyRow.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 4 });
        var layoutContent = new StackPanel { Spacing = 30 };
        layoutPage.Children.Add(layoutBusyRow);
        layoutPage.Children.Add(layoutContent);

        bool layoutBusy = false;
        void RunLayoutChange(Action change)
        {
            if (layoutBusy)
                return;
            layoutBusy = true;
            layoutContent.IsEnabled = false;
            layoutBusyRow.IsVisible = true;

            // Let the greyed-out page draw first, then change the layout (it blocks the UI for a moment)
            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    change();
                }
                finally
                {
                    // Floating windows open a moment after the layout is applied: stay greyed out until they are up, then bring Settings forward again
                    var settle = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                    settle.Tick += (_, _) =>
                    {
                        settle.Stop();
                        layoutContent.IsEnabled = true;
                        layoutBusyRow.IsVisible = false;
                        layoutBusy = false;
                        if (TopLevel.GetTopLevel(layoutPage) is Window w && w.IsVisible)
                            w.Activate();
                    };
                    settle.Start();
                }
            }, DispatcherPriority.Background);
        }

        var resetLayoutBtn = new Button { Content = Loc.T("Reset layout"), FontSize = 14, Padding = new Thickness(16, 8), HorizontalAlignment = HorizontalAlignment.Left };
        resetLayoutBtn.Click += (_, _) => RunLayoutChange(() =>
        {
            if (DockWorkspaceManager.Current != null)
                DockWorkspaceManager.Current.ApplyPreset("Editing");
            else
                store.Update(s => s with { ActiveWorkspace = "Editing", WorkspaceLayoutJson = string.Empty });
        });
        void ApplyPreset(string preset) => RunLayoutChange(() =>
        {
            if (DockWorkspaceManager.Current != null)
                DockWorkspaceManager.Current.ApplyPreset(preset);
            else
                store.Update(s => s with { ActiveWorkspace = preset, WorkspaceLayoutJson = string.Empty });
        });

        resetLayoutBtn.Margin = new Thickness(0, 0, 0, 0);
        var layoutControls = new StackPanel { Spacing = 0 };
        layoutControls.Children.Add(MakePresetButtons(ApplyPreset));
        layoutControls.Children.Add(resetLayoutBtn);

        layoutContent.Children.Add(
            Setting(
                "Saved layouts",
                "Save the panels you have open now, where they sit and any floating windows, under a name. Double-click a layout to bring it back. \"Reset to defaults\" does not delete them.",
                MakeSavedLayouts(refreshers, store, RunLayoutChange)
            )
        );

        layoutContent.Children.Add(
            Setting(
                "Workspace layout",
                "Switch to a ready-made panel layout, or restore the default Editing layout and dock any floating workspace panels back into the main window (Ctrl+Shift+0).",
                layoutControls
            )
        );

        // ---- Timeline page ----
        var timelinePage = new StackPanel { Spacing = 30 };
        timelinePage.Children.Add(PageTitle("Timeline"));

        timelinePage.Children.Add(
            Setting(
                "Audio waveform",
                "How stereo audio clips draw their waveform. Mono clips always show one lane.",
                MakeChoice<ClipAudioWaveformLookPrefrence>(
                    refreshers,
                    [
                        (ClipAudioWaveformLookPrefrence.DoubleLanes, "Left / Right"),
                        (ClipAudioWaveformLookPrefrence.SingleLane, "Combined"),
                    ],
                    () => store.Current.ClipAudioWaveformLook,
                    v => store.Update(s => s with { ClipAudioWaveformLook = v })
                )
            )
        );

        timelinePage.Children.Add(
            Setting(
                "Audio loudness",
                "Reflect clip volume in waveform height and brightness, with a draggable volume line.",
                MakeChoice<AudioLoudnessLookPreference>(
                    refreshers,
                    [
                        (AudioLoudnessLookPreference.Classic, "Classic"),
                        (AudioLoudnessLookPreference.Loudness, "Loudness"),
                    ],
                    () => store.Current.AudioLoudnessLook,
                    v => store.Update(s => s with { AudioLoudnessLook = v })
                )
            )
        );

        timelinePage.Children.Add(
            Setting(
                "Video clips",
                "Show one frame at the start of the clip, or frames repeated along the whole clip.",
                MakeChoice<ClipVideoFilmstripLookPrefrence>(
                    refreshers,
                    [
                        (ClipVideoFilmstripLookPrefrence.Poster, "Poster"),
                        (ClipVideoFilmstripLookPrefrence.Filmstrip, "Filmstrip"),
                    ],
                    () => store.Current.ClipVideoFilmstripLook,
                    v => store.Update(s => s with { ClipVideoFilmstripLook = v })
                )
            )
        );

        timelinePage.Children.Add(
            Setting(
                "Selection follows playhead",
                "Automatically select the clip under the playhead as you move, scrub, or pause playback. You can also toggle it from the timeline toolbar or with Shift+F.",
                MakeSelectionFollowsPlayheadSwitch(refreshers, store)
            )
        );

        // ---- Viewer page ----
        var viewerPage = new StackPanel { Spacing = 30 };
        viewerPage.Children.Add(PageTitle("Viewer"));

        viewerPage.Children.Add(
            Setting(
                "Performance overlay",
                "Show a small text overlay in the top right corner of the viewport with the frames per second, decode and present time, GPU and whether the proxy or the original file is used.",
                MakeViewportPerformanceSwitch(refreshers, store)
            )
        );

        viewerPage.Children.Add(
            Setting(
                "Viewer toolbars",
                "The tool buttons in the top left corner of the Viewer and the Scene Viewer while the mouse is not over them: always visible, slightly transparent, or hidden. They show in full again when the mouse moves over them.",
                MakeChoice<ViewerToolbarVisibility>(
                    refreshers,
                    [
                        (ViewerToolbarVisibility.Normal, "Normal"),
                        (ViewerToolbarVisibility.Faded, "Transparent"),
                        (ViewerToolbarVisibility.Hidden, "Hidden"),
                    ],
                    () => store.Current.ViewerToolbar,
                    v => store.Update(s => s with { ViewerToolbar = v })
                )
            )
        );

        // ---- Audio page ----
        var audioPage = new StackPanel { Spacing = 30 };
        audioPage.Children.Add(PageTitle("Audio"));

        audioPage.Children.Add(
            Setting(
                "Audio output",
                "Speakers or headphones used for timeline playback and take preview. Changes apply right away.",
                WithAudioTest(
                    MakeAudioDeviceChoice(refreshers, store, isOutput: true),
                    MakeAudioTest(refreshers, stoppers, store, isOutput: true)
                )
            )
        );

        audioPage.Children.Add(
            Setting(
                "Audio input",
                "Default microphone used by the Record panel when set to Default microphone.",
                WithAudioTest(
                    MakeAudioDeviceChoice(refreshers, store, isOutput: false),
                    MakeAudioTest(refreshers, stoppers, store, isOutput: false)
                )
            )
        );

        // ---- Graphics page ----
        var graphicsPage = new StackPanel { Spacing = 30 };
        graphicsPage.Children.Add(PageTitle("Graphics"));

        graphicsPage.Children.Add(
            Setting(
                "Graphics card",
                OperatingSystem.IsLinux()
                    ? "The GPU SparkyEdit decodes video on (NVIDIA cards with NVDEC, other cards with VAAPI). The viewer is still drawn by the card that drives your display. Automatic uses the system default card. Takes effect the next time SparkyEdit starts."
                    : "The GPU SparkyEdit uses to decode video and draw the viewer, the timeline previews and the exports. Automatic uses the first GPU Windows lists. Takes effect the next time SparkyEdit starts.",
                MakeGpuChoice(refreshers, store, isAi: false)
            )
        );

        graphicsPage.Children.Add(
            Setting(
                "AI graphics card",
                "The NVIDIA GPU the local AI tools (voice, depth, rotoscoping, image generation, transcription) run on. Choose a different card from the one used for rendering to keep the editor smooth while a model works.",
                MakeGpuChoice(refreshers, store, isAi: true)
            )
        );

        // ---- Storage page ----
        var storagePage = new StackPanel { Spacing = 30 };
        storagePage.Children.Add(PageTitle("Storage"));

        storagePage.Children.Add(
            Setting(
                "Auto save",
                "Saves the open project to its own file while you work, but only when it has unsaved changes. A new project that was never saved is not auto saved.",
                MakeAutoSave(refreshers, store)
            )
        );

        storagePage.Children.Add(
            Setting(
                "Projects folder",
                "Each new project is saved in its own folder here: <projects folder>/<project name>/<project name>.sparky.",
                MakeFolderChoice(
                    refreshers,
                    "Choose the projects folder",
                    () => store.Current.ProjectsFolder,
                    () => SparkyPaths.DefaultProjectsRoot,
                    v => store.Update(s => s with { ProjectsFolder = v })
                )
            )
        );

        storagePage.Children.Add(
            Setting(
                "AI models folder",
                "Where optional local AI models and their isolated Python runtimes live. Picking a drive or folder creates a \"SparkyEditAI\" subfolder inside it.",
                MakeFolderChoice(
                    refreshers,
                    "Choose the AI models folder",
                    () => string.IsNullOrWhiteSpace(store.Current.AiModelsFolder) ? string.Empty : SparkyPaths.AiModelsRoot,
                    () => SparkyPaths.DefaultAiModelsRoot,
                    v => store.Update(s => s with { AiModelsFolder = SparkyPaths.PrepareAiModelsFolder(v) })
                )
            )
        );

        storagePage.Children.Add(
            Setting(
                "Media cache",
                "Proxies, thumbnails and waveforms for ALL projects live in one shared folder, so media used by several projects is only processed once. "
                    + "It can get very large, so pick a drive with plenty of space. The cache is created in a \".SparkyEditCache\" folder inside the folder you choose.",
                MakeCacheChoice()
            )
        );

        // Deleting the cache could pull files away from an open project, so it is only offered from the startup window.
        if (origin == SettingsOrigin.Startup)
        {
            storagePage.Children.Add(
                Setting(
                    "Delete cache",
                    "Deletes everything in the media cache folder: proxies, thumbnails and waveforms of ALL projects. They are made again when a project is opened. "
                        + "Your projects and your original media files are not touched.",
                    MakeCacheDelete()
                )
            );
        }

        // ---- Sketchfab page ----
        var sketchfabPage = new StackPanel { Spacing = 30 };
        sketchfabPage.Children.Add(PageTitle("Sketchfab"));

        sketchfabPage.Children.Add(
            Setting(
                "API token",
                "Downloading models from Sketchfab needs the API token of your Sketchfab account (sketchfab.com → Settings → Password & API). Searching works without it. "
                    + "The token is saved in the settings file on this computer and is only sent to Sketchfab.",
                MakeSketchfabToken(refreshers, store)
            )
        );

        sketchfabPage.Children.Add(
            Setting(
                "Downloads folder",
                "Downloaded models are saved here. A project remembers a model by its file, so keep the files where they are once they are in a project.",
                MakeFolderChoice(
                    refreshers,
                    "Choose where Sketchfab models are saved",
                    () => store.Current.SketchfabDownloadsFolder,
                    () => SparkyPaths.DefaultSketchfabRoot,
                    v => store.Update(s => s with { SketchfabDownloadsFolder = v })
                )
            )
        );

        sketchfabPage.Children.Add(
            Setting(
                "After a download",
                "Add the model to the asset panel as soon as its download is finished. Turn it off to collect models first and add them later from the Downloaded tab.",
                MakeSketchfabAutoAdd(refreshers, store)
            )
        );

        // ---- Pages (tabs on the left) ----
        var pages = new Dictionary<SettingsPage, (Control Content, string Title)>
        {
            [SettingsPage.General] = (generalPage, "General"),
            [SettingsPage.Layout] = (layoutPage, "Layout"),
            [SettingsPage.Timeline] = (timelinePage, "Timeline"),
            [SettingsPage.Viewer] = (viewerPage, "Viewer"),
            [SettingsPage.Audio] = (audioPage, "Audio"),
            [SettingsPage.Graphics] = (graphicsPage, "Graphics"),
            [SettingsPage.Storage] = (storagePage, "Storage"),
            [SettingsPage.Sketchfab] = (sketchfabPage, "Sketchfab"),
        };

        var contentHost = new ContentControl { Margin = new Thickness(36, 30, 36, 20) };
        var tabs = new Dictionary<SettingsPage, SettingsSidebarItem>();
        var tabList = new StackPanel { Spacing = 4, Margin = new Thickness(12, 16, 12, 12) };

        void Select(SettingsPage page)
        {
            if (page != SettingsPage.Audio)
            {
                foreach (Action stop in stoppers)
                    stop();
            }
            contentHost.Content = pages[page].Content;
            foreach (var (key, tab) in tabs)
                tab.SetSelected(key == page);
        }

        foreach (var (page, entry) in pages)
        {
            SettingsPage target = page;
            var tab = new SettingsSidebarItem(Loc.T(entry.Title), SettingsIcons.For(page));
            tab.Root.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(tab.Root).Properties.IsLeftButtonPressed)
                    return;
                Select(target);
                e.Handled = true;
            };
            tabs[page] = tab;
            tabList.Children.Add(tab.Root);
        }

        // ---- Footer: reset ----
        var resetButton = new Button
        {
            Content = Loc.T("Reset to defaults"),
            FontSize = 14,
            Padding = new Thickness(16, 8),
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(24, 12, 24, 12),
        };
        resetButton.Classes.Add("danger");
        resetButton.Click += (_, _) => store.ResetToDefaults();

        var sidebar = new Border
        {
            Width = 232,
            Background = ThemeColors.Neutral[1],
            BorderBrush = ThemeColors.Neutral[3],
            BorderThickness = new Thickness(0, 0, 1, 0),
            Child = tabList,
        };

        var footer = new Border
        {
            BorderBrush = ThemeColors.Neutral[3],
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = resetButton,
        };

        var right = new DockPanel();
        DockPanel.SetDock(footer, Dock.Bottom);
        right.Children.Add(footer);
        right.Children.Add(new ScrollViewer { Content = contentHost });

        var root = new DockPanel();
        DockPanel.SetDock(sidebar, Dock.Left);
        root.Children.Add(sidebar);
        root.Children.Add(right);

        var window = new Window
        {
            Title = Loc.T("Settings"),
            FlowDirection = Loc.FlowDirection,
            // Same size and same content scale as the startup window, so the two read as one application
            Width = Math.Round(900 * UiLook.StartWindowScale),
            Height = Math.Round(560 * UiLook.StartWindowScale),
            MinWidth = Math.Round(640 * UiLook.StartWindowScale),
            MinHeight = Math.Round(420 * UiLook.StartWindowScale),
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = ThemeColors.Neutral[0],
            Content = new LayoutTransformControl
            {
                LayoutTransform = new ScaleTransform(UiLook.StartWindowScale, UiLook.StartWindowScale),
                Child = root,
            },
        };
        ApplyButtonLook(window);
        window.Opened += (_, _) => FitToScreen(window);
        window.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                window.Close();
                e.Handled = true;
            }
        };

        void OnChanged(AppSettings _)
        {
            foreach (Action refresh in refreshers)
                refresh();
        }
        store.Changed += OnChanged;

        selectPage = Select;
        detach = () =>
        {
            store.Changed -= OnChanged;
            foreach (Action stop in stoppers)
                stop();
        };
        return window;
    }

    /// <summary>
    /// Default size: 80 % of the height of the screen the window opened on (and at most 90 % of its width), so on a small or
    /// low-resolution display it never goes off the screen. Then centred on that screen's working area (no taskbar).
    /// </summary>
    private static void FitToScreen(Window window)
    {
        Avalonia.Platform.Screen? screen = window.Screens.ScreenFromWindow(window) ?? window.Screens.Primary;
        if (screen == null)
            return;

        double scale = screen.Scaling > 0 ? screen.Scaling : 1.0;
        PixelRect area = screen.WorkingArea;
        // The same size as the startup window (900 x 560 at its content scale, times the interface scale), but never off the screen
        double height = Math.Min(Math.Round(560 * UiLook.StartWindowScale * UiScale.Factor), Math.Round(area.Height / scale * 0.9));
        double width = Math.Min(Math.Round(900 * UiLook.StartWindowScale * UiScale.Factor), Math.Round(area.Width / scale * 0.9));

        window.MinHeight = Math.Min(window.MinHeight, height);
        window.MinWidth = Math.Min(window.MinWidth, width);
        window.Width = width;
        window.Height = height;
        window.Position = new PixelPoint(
            area.X + (area.Width - (int)(width * scale)) / 2,
            area.Y + (area.Height - (int)(height * scale)) / 2);
    }

    private static TextBlock PageTitle(string text) =>
        new() { Text = Loc.T(text), FontSize = 21, FontWeight = FontWeight.SemiBold, Foreground = ThemeColors.Neutral[15] };

    /// <summary>One settings row: title, a short explanation, then the control.</summary>
    private static Control Setting(string title, string description, Control control)
    {
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(new TextBlock { Text = Loc.T(title), FontSize = 15, FontWeight = FontWeight.SemiBold, Foreground = ThemeColors.Neutral[14] });
        panel.Children.Add(new TextBlock { Text = Loc.T(description), FontSize = 14, Foreground = ThemeColors.Neutral[10], TextWrapping = TextWrapping.Wrap });
        control.Margin = new Thickness(0, 6, 0, 0);
        panel.Children.Add(control);
        return panel;
    }

    /// <summary>
    /// A folder setting: shows the folder in use (or the default, marked as such), "Change..." opens a folder picker,
    /// "Use default" clears the setting (empty string = default). <paramref name="refreshers"/> keeps it in sync.
    /// </summary>
    private static Control MakeFolderChoice(List<Action> refreshers, string pickerTitle, Func<string> get, Func<string> getDefault, Action<string> set)
    {
        var pathText = new TextBlock { FontSize = 14, Foreground = ThemeColors.Neutral[13], TextWrapping = TextWrapping.Wrap };
        var change = new Button { Content = Loc.T("Change..."), FontSize = 14, Padding = new Thickness(16, 8) };
        var useDefault = new Button { Content = Loc.T("Use default"), FontSize = 14, Padding = new Thickness(16, 8) };

        void Refresh()
        {
            bool isDefault = string.IsNullOrWhiteSpace(get());
            pathText.Text = isDefault ? getDefault() + "  " + Loc.T("(default)") : get();
            useDefault.IsEnabled = !isDefault;
        }

        change.Click += async (_, _) =>
        {
            TopLevel? top = TopLevel.GetTopLevel(change);
            if (top == null)
                return;

            string start = string.IsNullOrWhiteSpace(get()) ? getDefault() : get();
            IStorageFolder? startFolder = Directory.Exists(start) ? await top.StorageProvider.TryGetFolderFromPathAsync(start) : null;

            var folders = await top.StorageProvider.OpenFolderPickerSafeAsync(
                new FolderPickerOpenOptions { Title = Loc.T(pickerTitle), AllowMultiple = false, SuggestedStartLocation = startFolder }
            );

            string? picked = folders.Count == 0 ? null : folders[0].TryGetLocalPath();
            if (!string.IsNullOrEmpty(picked))
                set(picked);
        };
        useDefault.Click += (_, _) => set(string.Empty);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { change, useDefault } };
        var panel = new StackPanel { Spacing = 8, Children = { pathText, buttons } };

        refreshers.Add(Refresh);
        Refresh();
        return panel;
    }

    /// <summary>Sketchfab API token: says whether one is saved, a box to paste a new one (masked), save / remove, and a link to where Sketchfab shows it.</summary>
    private static Control MakeSketchfabToken(List<Action> refreshers, ISettingsOperations store)
    {
        var state = new TextBlock { FontSize = 14, Foreground = ThemeColors.Neutral[13] };

        // The eye shows / hides the token (it is masked by default)
        var eyeIcon = new SparkyEdit.TimelinePanel.Helpers.IconView(SketchfabIcons.Eye, 18) { IconColor = ThemeColors.Neutral[10] };
        var eye = new Button
        {
            Content = eyeIcon,
            Width = 34,
            Height = 34,
            MinHeight = 0,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 6, 0),
            CornerRadius = new CornerRadius(UiLook.SmallRadius),
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
        };
        eye.Resources["ButtonBackground"] = Brushes.Transparent;
        eye.Resources["ButtonBackgroundPointerOver"] = ThemeColors.Neutral[4];
        eye.Resources["ButtonBackgroundPressed"] = ThemeColors.Neutral[5];
        eye.Resources["ButtonBorderBrush"] = Brushes.Transparent;
        eye.Resources["ButtonBorderBrushPointerOver"] = Brushes.Transparent;
        eye.Resources["ButtonBorderBrushPressed"] = Brushes.Transparent;

        // A roomy rounded field (same radius / outline as the buttons), key icon inside, accent outline while typing
        var box = new TextBox
        {
            PlaceholderText = Loc.T("Paste your API token"),
            FontSize = 15,
            Height = 46,
            MinHeight = 46,
            Width = 560,
            Padding = new Thickness(4, 0, 4, 0),
            CornerRadius = new CornerRadius(UiLook.ControlRadius),
            BorderThickness = new Thickness(UiLook.BorderWidth),
            Background = ThemeColors.Neutral[2],
            Foreground = ThemeColors.Neutral[14],
            BorderBrush = ThemeColors.Neutral[6],
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            FlowDirection = FlowDirection.LeftToRight, // a token is Latin text
            PasswordChar = '•',
            InnerLeftContent = new Border
            {
                Margin = new Thickness(14, 0, 8, 0),
                Child = new SparkyEdit.TimelinePanel.Helpers.IconView(SketchfabIcons.Key, 18) { IconColor = ThemeColors.Neutral[10] },
            },
            InnerRightContent = eye,
        };
        box.Resources["TextControlBackground"] = ThemeColors.Neutral[2];
        box.Resources["TextControlBackgroundPointerOver"] = ThemeColors.Neutral[3];
        box.Resources["TextControlBackgroundFocused"] = ThemeColors.Neutral[1];
        box.Resources["TextControlBorderBrush"] = ThemeColors.Neutral[6];
        box.Resources["TextControlBorderBrushPointerOver"] = ThemeColors.Neutral[8];
        box.Resources["TextControlBorderBrushFocused"] = ThemeColors.Primary[8];
        box.Resources["TextControlPlaceholderForeground"] = ThemeColors.Neutral[9];
        box.Resources["TextControlPlaceholderForegroundPointerOver"] = ThemeColors.Neutral[10];
        box.Resources["TextControlPlaceholderForegroundFocused"] = ThemeColors.Neutral[9];

        bool revealed = false;
        eye.Click += (_, _) =>
        {
            revealed = !revealed;
            box.PasswordChar = revealed ? '\0' : '•';
            eyeIcon.IconColor = revealed ? ThemeColors.Primary[8] : ThemeColors.Neutral[10];
        };

        // A saved token stays in the box (masked), so the box does not look empty after saving
        string saved = store.Current.SketchfabApiToken ?? string.Empty;
        box.Text = saved;

        var save = new Button { Content = Loc.T("Save token"), FontSize = 14, Padding = new Thickness(16, 8) };
        var remove = new Button { Content = Loc.T("Remove token"), FontSize = 14, Padding = new Thickness(16, 8) };
        var openSite = new Button { Content = Loc.T("Open Sketchfab"), FontSize = 14, Padding = new Thickness(16, 8) };

        void UpdateSave()
        {
            string typed = (box.Text ?? string.Empty).Trim();
            save.IsEnabled = typed.Length > 0 && typed != saved.Trim();
        }
        box.TextChanged += (_, _) => UpdateSave();

        void Save()
        {
            string token = (box.Text ?? string.Empty).Trim();
            if (token.Length == 0 || token == saved.Trim())
                return;
            store.Update(s => s with { SketchfabApiToken = token });
        }

        save.Click += (_, _) => Save();
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                Save();
                e.Handled = true;
            }
        };
        remove.Click += (_, _) => store.Update(s => s with { SketchfabApiToken = string.Empty });
        openSite.Click += (_, _) =>
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = "https://sketchfab.com/settings/password", UseShellExecute = true }); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        };

        void Refresh()
        {
            string now = store.Current.SketchfabApiToken ?? string.Empty;
            bool has = !string.IsNullOrWhiteSpace(now);
            if (now != saved)
            {
                saved = now;
                box.Text = now; // saved or removed: the box follows (dots for a saved token, empty after Remove)
            }
            state.Text = has ? Loc.T("A token is saved.") : Loc.T("No token saved: you can search, but not download.");
            remove.IsEnabled = has;
            UpdateSave();
        }

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { save, remove, openSite } };
        var panel = new StackPanel { Spacing = 10, Children = { state, box, buttons } };

        refreshers.Add(Refresh);
        Refresh();
        return panel;
    }

    /// <summary>"Add to the asset panel when the download finishes" checkbox.</summary>
    private static Control MakeSketchfabAutoAdd(List<Action> refreshers, ISettingsOperations store)
    {
        var enabled = new ToggleRow(Loc.T("Add to the asset panel when the download finishes"));
        bool refreshing = false;

        void Refresh()
        {
            refreshing = true;
            enabled.IsChecked = store.Current.SketchfabAddAfterDownload;
            refreshing = false;
        }

        enabled.IsCheckedChanged += (_, _) =>
        {
            if (refreshing)
                return;
            bool on = enabled.IsChecked == true;
            store.Update(s => s with { SketchfabAddAfterDownload = on });
        };

        refreshers.Add(Refresh);
        Refresh();
        return enabled;
    }

    /// <summary>Audio output or input device selector (saved by name; unplugged devices show "(not connected)").</summary>
    private static Control MakeAudioDeviceChoice(List<Action> refreshers, ISettingsOperations store, bool isOutput)
    {
        var items = new List<(string Value, string Label)>();
        var combo = new ComboBox { MinWidth = 340, FontSize = 14 };
        var refreshBtn = new Button { Content = Loc.T("Refresh"), FontSize = 14, Padding = new Thickness(16, 8) };
        bool updating = false;

        void Populate()
        {
            updating = true;
            try
            {
                string saved = (isOutput ? store.Current.AudioOutputDevice : store.Current.AudioInputDevice) ?? string.Empty;
                items.Clear();
                items.Add((string.Empty, Loc.T("System default")));

                var seen = new HashSet<string>(StringComparer.Ordinal);
                var devices = isOutput
                    ? SparkyEdit.PlaybackPipeline.AudioOutput.AudioDeviceCatalog.ListOutputDevices()
                    : SparkyEdit.PlaybackPipeline.AudioOutput.AudioDeviceCatalog.ListInputDevices();

                foreach ((string _, string name) in devices)
                {
                    if (!string.IsNullOrWhiteSpace(name) && seen.Add(name))
                        items.Add((name, name));
                }

                if (!string.IsNullOrEmpty(saved) && !seen.Contains(saved))
                    items.Add((saved, Loc.F("{0} (not connected)", saved)));

                combo.ItemsSource = items.ConvertAll(i => i.Label);
                int idx = items.FindIndex(i => string.Equals(i.Value, saved, StringComparison.Ordinal));
                combo.SelectedIndex = idx >= 0 ? idx : 0;
            }
            finally
            {
                updating = false;
            }
        }

        combo.SelectionChanged += (_, _) =>
        {
            if (updating || combo.SelectedIndex < 0 || combo.SelectedIndex >= items.Count)
                return;
            string picked = items[combo.SelectedIndex].Value;
            store.Update(s => isOutput ? s with { AudioOutputDevice = picked } : s with { AudioInputDevice = picked });
        };

        refreshBtn.Click += (_, _) => Populate();

        refreshers.Add(Populate);
        Populate();

        return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { combo, refreshBtn },
        };
    }

    /// <summary>"Show the startup window" checkbox. Writes straight to the store, like every setting.</summary>
    private static Control MakeStartupSwitch(List<Action> refreshers, ISettingsOperations store)
    {
        var enabled = new ToggleRow(Loc.T("Show the startup window"));
        bool refreshing = false; // setting a control from the store must not write back to the store

        void Refresh()
        {
            refreshing = true;
            enabled.IsChecked = store.Current.ShowStartupWindow;
            refreshing = false;
        }

        enabled.IsCheckedChanged += (_, _) =>
        {
            if (refreshing)
                return;
            bool on = enabled.IsChecked == true;
            store.Update(s => s with { ShowStartupWindow = on });
        };

        refreshers.Add(Refresh);
        Refresh();
        return enabled;
    }

    /// <summary>"Allow sending crash and debug reports" checkbox. Writes straight to the store, like every setting.</summary>
    private static Control MakeCrashReportsSwitch(List<Action> refreshers, ISettingsOperations store)
    {
        var enabled = new ToggleRow(Loc.T("Allow sending crash and debug reports"));
        bool refreshing = false;

        void Refresh()
        {
            refreshing = true;
            enabled.IsChecked = store.Current.SendCrashReports;
            refreshing = false;
        }

        enabled.IsCheckedChanged += (_, _) =>
        {
            if (refreshing)
                return;
            bool on = enabled.IsChecked == true;
            store.Update(s => s with { SendCrashReports = on });
            if (on)
                _ = System.Threading.Tasks.Task.Run(() => CrashReportService.Instance.FlushPendingAsync());
        };

        refreshers.Add(Refresh);
        Refresh();
        return enabled;
    }

    /// <summary>Automatic update check toggle, current/latest status, and manual check/download actions.</summary>
    private static Control MakeUpdatesSection(List<Action> refreshers, ISettingsOperations store)
    {
        var panel = new StackPanel { Spacing = 10 };

        var autoCheck = new ToggleRow(Loc.T("Check for updates automatically"));
        bool refreshing = false;

        var statusText = new TextBlock
        {
            Text = $"Current version: v{UpdateService.CurrentVersion}",
            FontSize = 13,
            Foreground = ThemeColors.Neutral[12],
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
        };

        var changelogText = new TextBlock
        {
            FontSize = 12,
            Foreground = ThemeColors.Neutral[10],
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            IsVisible = false,
        };

        var checkBtn = new Button
        {
            Content = Loc.T("Check for updates"),
            FontSize = 13,
            Padding = new Thickness(14, 7),
        };

        var downloadBtn = new Button
        {
            Content = Loc.T("Download update"),
            FontSize = 13,
            Padding = new Thickness(14, 7),
            IsVisible = false,
        };

        var notesBtn = new Button
        {
            Content = Loc.T("Release notes"),
            FontSize = 13,
            Padding = new Thickness(14, 7),
            IsVisible = false,
        };

        UpdateInfo? latestInfo = null;

        void ApplyResult(UpdateCheckResult? res)
        {
            if (res == null)
            {
                statusText.Text = $"Current version: v{UpdateService.CurrentVersion}";
                changelogText.IsVisible = false;
                downloadBtn.IsVisible = false;
                notesBtn.IsVisible = false;
                latestInfo = null;
                return;
            }

            if (res.Status == UpdateCheckStatus.UpdateAvailable && res.Latest != null)
            {
                latestInfo = res.Latest;
                statusText.Text = $"Update available: v{res.Latest.Version} (current: v{res.CurrentVersion})";
                if (!string.IsNullOrWhiteSpace(res.Latest.Changelog))
                {
                    changelogText.Text = res.Latest.Changelog;
                    changelogText.IsVisible = true;
                }
                else
                {
                    changelogText.IsVisible = false;
                }
                downloadBtn.IsVisible = true;
                notesBtn.IsVisible = true;
            }
            else if (res.Status == UpdateCheckStatus.UpToDate)
            {
                latestInfo = res.Latest;
                statusText.Text = $"You are up to date (v{res.CurrentVersion}).";
                changelogText.IsVisible = false;
                downloadBtn.IsVisible = false;
                notesBtn.IsVisible = res.Latest != null;
            }
            else
            {
                latestInfo = null;
                statusText.Text = $"Current version: v{res.CurrentVersion} — Check failed: {res.Error ?? "Unknown error"}";
                changelogText.IsVisible = false;
                downloadBtn.IsVisible = false;
                notesBtn.IsVisible = false;
            }
        }

        void Refresh()
        {
            refreshing = true;
            autoCheck.IsChecked = store.Current.CheckForUpdates;
            refreshing = false;
            ApplyResult(UpdateService.Instance.LastResult);
        }

        autoCheck.IsCheckedChanged += (_, _) =>
        {
            if (refreshing)
                return;
            bool on = autoCheck.IsChecked == true;
            store.Update(s => s with { CheckForUpdates = on });
        };

        checkBtn.Click += async (_, _) =>
        {
            checkBtn.IsEnabled = false;
            statusText.Text = $"Checking for updates (current: v{UpdateService.CurrentVersion})...";
            var res = await UpdateService.Instance.CheckAsync(manual: true);
            ApplyResult(res);
            checkBtn.IsEnabled = true;
        };

        downloadBtn.Click += (_, _) =>
        {
            if (latestInfo != null)
                UpdateService.OpenUrl(latestInfo.DownloadUrl);
        };

        notesBtn.Click += (_, _) =>
        {
            UpdateService.OpenUrl(latestInfo?.PageUrl ?? UpdateService.DownloadPageUrl);
        };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { checkBtn, downloadBtn, notesBtn },
        };

        panel.Children.Add(autoCheck);
        panel.Children.Add(statusText);
        panel.Children.Add(changelogText);
        panel.Children.Add(buttons);

        refreshers.Add(Refresh);
        Refresh();
        return panel;
    }

    /// <summary>"Show performance overlay" checkbox. Writes straight to the store, like every setting.</summary>
    private static Control MakeViewportPerformanceSwitch(List<Action> refreshers, ISettingsOperations store)
    {
        var enabled = new ToggleRow(Loc.T("Show performance in the viewport"));
        bool refreshing = false; // setting a control from the store must not write back to the store

        void Refresh()
        {
            refreshing = true;
            enabled.IsChecked = store.Current.ShowViewportPerformance;
            refreshing = false;
        }

        enabled.IsCheckedChanged += (_, _) =>
        {
            if (refreshing)
                return;
            bool on = enabled.IsChecked == true;
            store.Update(s => s with { ShowViewportPerformance = on });
        };

        refreshers.Add(Refresh);
        Refresh();
        return enabled;
    }

    /// <summary>"Selection follows playhead" switch on the Timeline page. Writes straight to the store.</summary>
    private static Control MakeSelectionFollowsPlayheadSwitch(List<Action> refreshers, ISettingsOperations store)
    {
        var enabled = new ToggleRow(Loc.T("Automatically select the clip under the playhead"));
        bool refreshing = false; // setting a control from the store must not write back to the store

        void Refresh()
        {
            refreshing = true;
            enabled.IsChecked = store.Current.SelectionFollowsPlayhead;
            refreshing = false;
        }

        enabled.IsCheckedChanged += (_, _) =>
        {
            if (refreshing)
                return;
            bool on = enabled.IsChecked == true;
            store.Update(s => s with { SelectionFollowsPlayhead = on });
        };

        refreshers.Add(Refresh);
        Refresh();
        return enabled;
    }

    /// <summary>A thicker rounded track, a bigger thumb, and the same blue as the switches (Fluent resource keys on this slider only).</summary>
    internal static void ApplySliderLook(Slider slider)
    {
        var sr = slider.Resources;
        sr["SliderTrackThemeHeight"] = 6.0;
        sr["SliderHorizontalThumbWidth"] = 22.0;
        sr["SliderHorizontalThumbHeight"] = 22.0;
        sr["SliderThumbCornerRadius"] = new CornerRadius(11);
        sr["SliderTrackCornerRadius"] = new CornerRadius(3);
        sr["SliderTrackFill"] = ThemeColors.Neutral[5];
        sr["SliderTrackFillPointerOver"] = ThemeColors.Neutral[6];
        sr["SliderTrackFillPressed"] = ThemeColors.Neutral[6];
        sr["SliderTrackFillDisabled"] = ThemeColors.Neutral[4];
        sr["SliderTrackValueFill"] = ThemeColors.Primary[6];
        sr["SliderTrackValueFillPointerOver"] = ThemeColors.Primary[7];
        sr["SliderTrackValueFillPressed"] = ThemeColors.Primary[5];
        sr["SliderTrackValueFillDisabled"] = ThemeColors.Neutral[7];
        sr["SliderThumbBackground"] = ThemeColors.Primary[6];
        sr["SliderThumbBackgroundPointerOver"] = ThemeColors.Primary[7];
        sr["SliderThumbBackgroundPressed"] = ThemeColors.Primary[5];
        sr["SliderThumbBackgroundDisabled"] = ThemeColors.Neutral[7];
    }

    /// <summary>
    /// Interface scale: a slider (75 % to 200 %) with the value in a pill next to it. The scale covers this window too, so while the thumb is held only the pill
    /// follows and the scale is applied when it is let go (otherwise the slider would resize under the pointer and jitter). Keys and clicks apply at once.
    /// </summary>
    private static Control MakeUiScaleSlider(List<Action> refreshers, ISettingsOperations store)
    {
        var slider = new Slider
        {
            Minimum = UiScaleLimits.Min,
            Maximum = UiScaleLimits.Max,
            TickFrequency = UiScaleLimits.Step,
            IsSnapToTickEnabled = true,
            Width = 380,
            MinHeight = 32,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            FlowDirection = FlowDirection.LeftToRight, // min to max stays left to right, like every number axis
        };
        UseHandCursor(slider);
        ApplySliderLook(slider);

        var label = new TextBlock
        {
            FontSize = 14,
            FontWeight = FontWeight.Medium,
            Foreground = ThemeColors.Neutral[14],
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var valuePill = new Border
        {
            MinWidth = 90,
            Padding = new Thickness(14, 7),
            CornerRadius = new CornerRadius(UiLook.SmallRadius),
            Background = ThemeColors.Neutral[3],
            BorderBrush = ThemeColors.Neutral[5],
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = label,
        };
        bool refreshing = false; // setting a control from the store must not write back to the store
        bool held = false;       // the pointer is down on the slider

        int Chosen() => UiScaleLimits.Clamp((int)Math.Round(slider.Value / UiScaleLimits.Step) * UiScaleLimits.Step);

        void Commit()
        {
            int percent = Chosen();
            store.Update(s => s with { UiScalePercent = percent });
        }

        void Refresh()
        {
            refreshing = true;
            int percent = UiScaleLimits.Clamp(store.Current.UiScalePercent);
            slider.Value = percent;
            label.Text = percent + " %";
            refreshing = false;
        }

        slider.ValueChanged += (_, _) =>
        {
            if (refreshing)
                return;
            label.Text = Chosen() + " %";
            if (!held)
                Commit();
        };
        slider.AddHandler(InputElement.PointerPressedEvent, (_, _) => held = true, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        void Release()
        {
            if (!held)
                return;
            held = false;
            Commit();
        }
        slider.AddHandler(InputElement.PointerReleasedEvent, (_, _) => Release(), Avalonia.Interactivity.RoutingStrategies.Bubble | Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        slider.AddHandler(InputElement.PointerCaptureLostEvent, (_, _) => Release(), Avalonia.Interactivity.RoutingStrategies.Bubble | Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);

        refreshers.Add(Refresh);
        Refresh();
        return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 18,
            FlowDirection = FlowDirection.LeftToRight,
            Children = { slider, valuePill },
        };
    }

    /// <summary>Auto save: an on / off checkbox and a slider for the interval (30 s to 5 min). Writes straight to the store.</summary>
    private static Control MakeAutoSave(List<Action> refreshers, ISettingsOperations store)
    {
        var enabled = new ToggleRow(Loc.T("Save automatically"));
        var slider = new Slider
        {
            Minimum = AutoSaveLimits.Min,
            Maximum = AutoSaveLimits.Max,
            TickFrequency = AutoSaveLimits.Step,
            IsSnapToTickEnabled = true,
            Width = 380,
            MinHeight = 32,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            FlowDirection = FlowDirection.LeftToRight, // min to max stays left to right, like every number axis
        };

        UseHandCursor(slider);

        ApplySliderLook(slider);

        // The value sits in a pill next to the slider (fixed width, so it does not jump while dragging)
        var label = new TextBlock
        {
            FontSize = 14,
            FontWeight = FontWeight.Medium,
            Foreground = ThemeColors.Neutral[14],
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var valuePill = new Border
        {
            MinWidth = 150,
            Padding = new Thickness(14, 7),
            CornerRadius = new CornerRadius(UiLook.SmallRadius),
            Background = ThemeColors.Neutral[3],
            BorderBrush = ThemeColors.Neutral[5],
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = label,
        };
        bool refreshing = false; // setting a control from the store must not write back to the store

        void Refresh()
        {
            refreshing = true;
            AppSettings s = store.Current;
            int seconds = AutoSaveLimits.Clamp(s.AutoSaveIntervalSeconds);
            enabled.IsChecked = s.AutoSaveEnabled;
            slider.Value = seconds;
            slider.IsEnabled = s.AutoSaveEnabled;
            label.Text = s.AutoSaveEnabled ? Loc.F("Every {0}", AutoSaveLimits.Describe(seconds)) : Loc.T("Off");
            label.Foreground = s.AutoSaveEnabled ? ThemeColors.Neutral[14] : ThemeColors.Neutral[9];
            refreshing = false;
        }

        enabled.IsCheckedChanged += (_, _) =>
        {
            if (refreshing)
                return;
            bool on = enabled.IsChecked == true;
            store.Update(s => s with { AutoSaveEnabled = on });
        };
        slider.ValueChanged += (_, e) =>
        {
            if (refreshing)
                return;
            int seconds = AutoSaveLimits.Clamp((int)Math.Round(e.NewValue));
            store.Update(s => s with { AutoSaveIntervalSeconds = seconds });
        };

        refreshers.Add(Refresh);
        Refresh();
        var sliderRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 18,
            FlowDirection = FlowDirection.LeftToRight,
            Children = { slider, valuePill },
        };
        return new StackPanel { Spacing = 10, Children = { enabled, sliderRow } };
    }

    /// <summary>
    /// The cache folder setting. Unlike the other settings it is not stored in <see cref="SettingsStore"/>: CacheConfig owns it,
    /// so a change goes through CacheConfig.SetPath and only takes effect after SparkyEdit restarts.
    /// </summary>
    private static Control MakeCacheChoice()
    {
        var pathText = new TextBlock { FontSize = 14, Foreground = ThemeColors.Neutral[13], TextWrapping = TextWrapping.Wrap };
        var warning = new TextBlock { FontSize = 14, Foreground = ThemeColors.Neutral[10], TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var status = new TextBlock { FontSize = 14, Foreground = ThemeColors.Neutral[10], TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var change = new Button { Content = Loc.T("Change..."), FontSize = 14, Padding = new Thickness(16, 8) };
        var useDefault = new Button { Content = Loc.T("Use default"), FontSize = 14, Padding = new Thickness(16, 8) };

        void Refresh()
        {
            string root = CacheLocation.EffectiveRoot;
            bool isDefault = string.Equals(
                Path.TrimEndingDirectorySeparator(root),
                Path.TrimEndingDirectorySeparator(CacheLocation.DefaultRoot),
                StringComparison.OrdinalIgnoreCase);
            pathText.Text = isDefault ? root + "  " + Loc.T("(default)") : root;
            useDefault.IsEnabled = !isDefault;

            bool onSystemDrive = CacheLocation.IsOnSystemDrive(root);
            warning.IsVisible = onSystemDrive;
            warning.Text = onSystemDrive ? Loc.T("This is on your system drive. The cache can grow to hundreds of GB; consider another drive.") : string.Empty;
        }

        async System.Threading.Tasks.Task Apply(string folder)
        {
            change.IsEnabled = false;
            useDefault.IsEnabled = false;
            status.IsVisible = true;
            status.Text = Loc.T("Saving...");
            CacheLocation.Result result = await CacheLocation.SetAsync(folder);
            change.IsEnabled = true;
            status.Text = result.Ok
                ? Loc.T("Saved. Restart SparkyEdit to use the new location. Existing cache files are not moved: copy the contents of the old .SparkyEditCache folder into the new one to keep them.")
                : Loc.T("Could not change the cache folder: ") + result.Message;
            Refresh();
        }

        change.Click += async (_, _) =>
        {
            TopLevel? top = TopLevel.GetTopLevel(change);
            if (top == null)
                return;

            string start = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(CacheLocation.EffectiveRoot)) ?? string.Empty;
            IStorageFolder? startFolder = Directory.Exists(start) ? await top.StorageProvider.TryGetFolderFromPathAsync(start) : null;

            var folders = await top.StorageProvider.OpenFolderPickerSafeAsync(
                new FolderPickerOpenOptions { Title = Loc.T("Choose where to keep the media cache"), AllowMultiple = false, SuggestedStartLocation = startFolder }
            );

            string? picked = folders.Count == 0 ? null : folders[0].TryGetLocalPath();
            if (!string.IsNullOrEmpty(picked))
                await Apply(picked);
        };
        useDefault.Click += async (_, _) => await Apply(CacheLocation.DefaultRoot);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { change, useDefault } };
        var panel = new StackPanel { Spacing = 8, Children = { pathText, warning, buttons, status } };
        Refresh();
        return panel;
    }

    /// <summary>
    /// "Delete cache..." button: shows how big the cache is, asks first, then empties the cache folder the editor is using
    /// (the folder itself stays). Files that are in use are skipped and reported.
    /// </summary>
    private static Control MakeCacheDelete()
    {
        var sizeText = new TextBlock { FontSize = 14, Foreground = ThemeColors.Neutral[13], TextWrapping = TextWrapping.Wrap };
        var spinner = new Spinner(13, ThemeColors.Neutral[11]) { IsVisible = false, VerticalAlignment = VerticalAlignment.Center };
        var statusText = new TextBlock { FontSize = 14, Foreground = ThemeColors.Neutral[10], TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        var status = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, IsVisible = false, Children = { spinner, statusText } };
        var delete = new Button
        {
            Content = StartupIcons.Labeled(StartupIcons.Trash, Loc.T("Delete cache..."), ThemeColors.Danger[10], 17, 9, 14),
            Padding = new Thickness(18, 8),
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = ThemeColors.Danger[1],
            BorderBrush = ThemeColors.Danger[3],
        };
        // A destructive action: soft red at rest, stronger red on hover / press (same family as Reset to defaults and the project Delete button)
        delete.Resources["ButtonBackground"] = ThemeColors.Danger[1];
        delete.Resources["ButtonBackgroundPointerOver"] = ThemeColors.Danger[2];
        delete.Resources["ButtonBackgroundPressed"] = ThemeColors.Danger[3];
        delete.Resources["ButtonBackgroundDisabled"] = ThemeColors.Neutral[2];
        delete.Resources["ButtonBorderBrush"] = ThemeColors.Danger[3];
        delete.Resources["ButtonBorderBrushPointerOver"] = ThemeColors.Danger[7];
        delete.Resources["ButtonBorderBrushPressed"] = ThemeColors.Danger[6];
        delete.Resources["ButtonBorderBrushDisabled"] = ThemeColors.Neutral[4];
        // the icon and text carry their own colours, so a disabled button is dimmed as a whole
        delete.PropertyChanged += (_, e) =>
        {
            if (e.Property == InputElement.IsEnabledProperty)
                delete.Opacity = delete.IsEnabled ? 1.0 : 0.45;
        };

        // The button is only enabled when no project is open (it would be using the cache) and the cache holds something.
        var reasonText = new TextBlock { FontSize = 14, Foreground = ThemeColors.Neutral[13], TextWrapping = TextWrapping.Wrap, IsVisible = false };

        void UpdateState()
        {
            bool project = CacheService.HasActiveProject;
            bool busy = CacheService.IsBusy;
            delete.IsEnabled = CacheService.CanDelete;
            reasonText.IsVisible = project || busy;
            reasonText.Text = project
                ? Loc.T("The open project is using the cache. It can only be deleted when no project is open (from the startup window).")
                : busy
                    ? Loc.T("The cache is being worked on right now. Try again when that is done.")
                    : string.Empty;
        }

        async System.Threading.Tasks.Task RefreshSize()
        {
            sizeText.Text = Loc.F("Calculating the size of {0} ...", CacheMaintenance.Root);
            (long bytes, int files) = await CacheMaintenance.MeasureAsync(CacheMaintenance.Root);
            sizeText.Text = files == 0
                ? Loc.T("The cache is empty.")
                : Loc.F("The cache in use holds {0:N0} files, {1}.", files, SizeText.Format(bytes));
            UpdateState();
        }

        // A project may be opened while this window is open: the button follows. Subscribed while the page is on screen (tabs swap pages in and out).
        void OnStateChanged() => Avalonia.Threading.Dispatcher.UIThread.Post(UpdateState); // BusyChanged can come from any thread
        delete.AttachedToVisualTree += (_, _) =>
        {
            SparkyContext.ActiveProjectChanged += OnStateChanged;
            CacheService.BusyChanged += OnStateChanged;
            UpdateState();
        };
        delete.DetachedFromVisualTree += (_, _) =>
        {
            SparkyContext.ActiveProjectChanged -= OnStateChanged;
            CacheService.BusyChanged -= OnStateChanged;
        };
        delete.IsEnabled = false; // until the size is known

        delete.Click += async (_, _) =>
        {
            IDisposable? busyScope = null;
            try
            {
                if (!CacheService.CanDelete)
                {
                    UpdateState();
                    return;
                }

                Window? owner = TopLevel.GetTopLevel(delete) as Window;
                string root = CacheMaintenance.Root;
                (long bytes, int files) = await CacheMaintenance.MeasureAsync(root);

                bool confirmed = await SparkyDialogs.ConfirmAsync(
                    Loc.T("Delete the media cache?"),
                    Loc.F("This deletes everything in:\n{0}\n({1:N0} files, {2})\n\n", root, files, SizeText.Format(bytes))
                    + Loc.T(
                        "Proxies, thumbnails and waveforms are shared by ALL projects. They are made again when a project is opened, "
                            + "which can take a while for large files. Your projects and your original media files are not deleted."
                    ),
                    Loc.T("Delete cache"),
                    owner: owner,
                    cancelText: Loc.T("Cancel"));
                // A project may have been opened while the question was open: check again.
                if (!confirmed || !CacheService.CanDelete)
                    return;

                busyScope = CacheService.BeginBusy();
                delete.IsEnabled = false;
                status.IsVisible = true;
                spinner.IsVisible = true;
                statusText.Text = Loc.T("Deleting the cache...");

                CacheMaintenance.Result result = await CacheMaintenance.ClearAsync(root);

                spinner.IsVisible = false;
                statusText.Text = result.Message;
                await RefreshSize();
            }
            catch (Exception ex)
            {
                spinner.IsVisible = false;
                status.IsVisible = true;
                statusText.Text = Loc.T("Could not delete the cache: ") + ex.Message;
            }
            finally
            {
                busyScope?.Dispose();
                UpdateState();
            }
        };

        _ = RefreshSize();
        return new StackPanel { Spacing = 8, Children = { sizeText, delete, reasonText, status } };
    }

    /// <summary>A segmented "pick one" control bound to one setting. Clicking a segment writes it; <paramref name="refreshers"/> keeps it in sync.</summary>
    private static Control MakeChoice<T>(List<Action> refreshers, (T Value, string Label)[] options, Func<T> get, Action<T> set)
        where T : struct, Enum
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var segments = new List<(Border Border, TextBlock Text, T Value)>();
        var hovered = new HashSet<Border>();

        void Refresh()
        {
            T current = get();
            foreach (var (border, text, value) in segments)
            {
                bool on = EqualityComparer<T>.Default.Equals(value, current);
                border.Background = on ? ThemeColors.Primary[6] : hovered.Contains(border) ? ThemeColors.Neutral[5] : Brushes.Transparent;
                text.Foreground = on ? ThemeColors.OnStrong : ThemeColors.Neutral[13];
            }
        }

        foreach (var (value, label) in options)
        {
            var text = new TextBlock
            {
                Text = Loc.T(label),
                FontSize = 14,
                FontWeight = FontWeight.Medium,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var border = new Border
            {
                MinWidth = 110,
                Padding = new Thickness(18, 9),
                CornerRadius = new CornerRadius(9),
                Background = Brushes.Transparent,
                Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
                Child = text,
                Transitions = new Avalonia.Animation.Transitions
                {
                    new Avalonia.Animation.BrushTransition { Property = Border.BackgroundProperty, Duration = TimeSpan.FromMilliseconds(140) },
                },
            };
            T captured = value;
            border.PointerEntered += (_, _) => { hovered.Add(border); Refresh(); };
            border.PointerExited += (_, _) => { hovered.Remove(border); Refresh(); };
            border.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(border).Properties.IsLeftButtonPressed)
                    return;
                set(captured);
                e.Handled = true;
            };
            segments.Add((border, text, value));
            row.Children.Add(border);
        }

        refreshers.Add(Refresh);
        Refresh();

        // the pill the segments sit in
        return new Border
        {
            Background = ThemeColors.Neutral[2],
            BorderBrush = ThemeColors.Neutral[5],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(4),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = row,
        };
    }
}
