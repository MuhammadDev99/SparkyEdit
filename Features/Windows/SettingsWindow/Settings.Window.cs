namespace SparkyEdit.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using SparkyEdit.Themes;
using System;
using System.Collections.Generic;
using System.IO;

/// <summary>
/// The settings window. Non-modal, no OK / Cancel: every control writes straight to <see cref="SettingsStore"/>
/// and the timeline behind the window updates at once. Pages are listed on the left (see <see cref="SettingsPage"/>).
/// </summary>
public sealed class SettingsWindow : ISettingsWindowOperations, ISingleton<SettingsWindow>
{
    public static SettingsWindow Instance { get; } = new();

    private Window? _window;
    private Action<SettingsPage>? _selectPage;
    private SettingsOrigin _origin;
    private SettingsPage _currentPage = SettingsPage.General;

    private SettingsWindow() { }

    public bool IsOpen => _window != null;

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

        window.Closed += (_, _) =>
        {
            detach();
            if (ReferenceEquals(_window, window))
            {
                _window = null;
                _selectPage = null;
            }
        };

        Window? owner = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (owner != null)
            window.Show(owner);
        else
            window.Show();
    }

    public void Close()
    {
        Window? window = _window;
        _window = null;
        _selectPage = null;
        window?.Close();
    }

    // =====================================================================
    // View
    // =====================================================================

    private static Window Build(SettingsOrigin origin, out Action<SettingsPage> selectPage, out Action detach)
    {
        ISettingsOperations store = SettingsStore.Instance;
        var refreshers = new List<Action>(); // each control re-reads the store when it changes (e.g. after Reset)

        // ---- General page ----
        var generalPage = new StackPanel { Spacing = 22 };
        generalPage.Children.Add(PageTitle("General"));

        generalPage.Children.Add(
            Setting(
                "Theme",
                "Dark or light colours for the whole editor. The change applies at once and is remembered the next time SparkyEdit starts.",
                MakeChoice<AppThemeMode>(
                    refreshers,
                    [
                        (AppThemeMode.Dark, "Dark"),
                        (AppThemeMode.Light, "Light"),
                    ],
                    () => store.Current.Theme,
                    v => store.Update(s => s with { Theme = v })
                )
            )
        );

        generalPage.Children.Add(
            Setting(
                "Startup window",
                "When SparkyEdit starts, first show a window to create a new project or continue a recent one. Turn it off to start in an empty editor.",
                MakeStartupSwitch(refreshers, store)
            )
        );

        var openShortcuts = new Button { Content = "Keyboard shortcuts...", FontSize = 11, Padding = new Thickness(10, 4), HorizontalAlignment = HorizontalAlignment.Left };
        openShortcuts.Click += (_, _) => ShortcutsWindow.Instance.Show();
        generalPage.Children.Add(
            Setting(
                "Keyboard shortcuts",
                "See every key of the Timeline, Effect Controls and Viewer, and change them. Your changes are saved in their own file (shortcuts.json), not in these settings, so \"Reset to defaults\" below does not touch them.",
                openShortcuts
            )
        );

        // ---- Timeline page ----
        var timelinePage = new StackPanel { Spacing = 22 };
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

        // ---- Viewer page ----
        var viewerPage = new StackPanel { Spacing = 22 };
        viewerPage.Children.Add(PageTitle("Viewer"));

        viewerPage.Children.Add(
            Setting(
                "Performance overlay",
                "Show a small text overlay in the top right corner of the viewport with the frames per second, decode and present time, GPU and whether the proxy or the original file is used.",
                MakeViewportPerformanceSwitch(refreshers, store)
            )
        );

        // ---- Storage page ----
        var storagePage = new StackPanel { Spacing = 22 };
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
        var sketchfabPage = new StackPanel { Spacing = 22 };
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
            [SettingsPage.Timeline] = (timelinePage, "Timeline"),
            [SettingsPage.Viewer] = (viewerPage, "Viewer"),
            [SettingsPage.Storage] = (storagePage, "Storage"),
            [SettingsPage.Sketchfab] = (sketchfabPage, "Sketchfab"),
        };

        var contentHost = new ContentControl { Margin = new Thickness(28, 24, 28, 16) };
        var tabs = new Dictionary<SettingsPage, Border>();
        var tabList = new StackPanel { Spacing = 2, Margin = new Thickness(8, 12, 8, 8) };

        void Select(SettingsPage page)
        {
            contentHost.Content = pages[page].Content;
            foreach (var (key, tab) in tabs)
                tab.Background = key == page ? ThemeColors.Neutral[4] : Brushes.Transparent;
        }

        foreach (var (page, entry) in pages)
        {
            SettingsPage target = page;
            var tab = new Border
            {
                Padding = new Thickness(12, 7),
                CornerRadius = new CornerRadius(4),
                Background = Brushes.Transparent,
                Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
                Child = new TextBlock { Text = entry.Title, FontSize = 12, Foreground = ThemeColors.Neutral[14] },
            };
            tab.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(tab).Properties.IsLeftButtonPressed)
                    return;
                Select(target);
                e.Handled = true;
            };
            tabs[page] = tab;
            tabList.Children.Add(tab);
        }

        // ---- Footer: reset ----
        var resetButton = new Button
        {
            Content = "Reset to defaults",
            FontSize = 11,
            Padding = new Thickness(10, 4),
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 0, 16, 12),
        };
        resetButton.Click += (_, _) => store.ResetToDefaults();

        var sidebar = new Border
        {
            Width = 150,
            Background = ThemeColors.Neutral[1],
            BorderBrush = ThemeColors.Neutral[3],
            BorderThickness = new Thickness(0, 0, 1, 0),
            Child = tabList,
        };

        var right = new DockPanel();
        DockPanel.SetDock(resetButton, Dock.Bottom);
        right.Children.Add(resetButton);
        right.Children.Add(new ScrollViewer { Content = contentHost });

        var root = new DockPanel();
        DockPanel.SetDock(sidebar, Dock.Left);
        root.Children.Add(sidebar);
        root.Children.Add(right);

        var window = new Window
        {
            Title = "Settings",
            Width = 640,
            Height = 580,
            MinWidth = 480,
            MinHeight = 280,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = ThemeColors.Neutral[0],
            Content = root,
        };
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
        detach = () => store.Changed -= OnChanged;
        return window;
    }

    private static TextBlock PageTitle(string text) =>
        new() { Text = text, FontSize = 16, FontWeight = FontWeight.SemiBold, Foreground = ThemeColors.Neutral[15] };

    /// <summary>One settings row: title, a short explanation, then the control.</summary>
    private static Control Setting(string title, string description, Control control)
    {
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(new TextBlock { Text = title, FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = ThemeColors.Neutral[14] });
        panel.Children.Add(new TextBlock { Text = description, FontSize = 11, Foreground = ThemeColors.Neutral[10], TextWrapping = TextWrapping.Wrap });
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
        var pathText = new TextBlock { FontSize = 11, Foreground = ThemeColors.Neutral[13], TextWrapping = TextWrapping.Wrap };
        var change = new Button { Content = "Change...", FontSize = 11, Padding = new Thickness(10, 4) };
        var useDefault = new Button { Content = "Use default", FontSize = 11, Padding = new Thickness(10, 4) };

        void Refresh()
        {
            bool isDefault = string.IsNullOrWhiteSpace(get());
            pathText.Text = isDefault ? getDefault() + "  (default)" : get();
            useDefault.IsEnabled = !isDefault;
        }

        change.Click += async (_, _) =>
        {
            TopLevel? top = TopLevel.GetTopLevel(change);
            if (top == null)
                return;

            string start = string.IsNullOrWhiteSpace(get()) ? getDefault() : get();
            IStorageFolder? startFolder = Directory.Exists(start) ? await top.StorageProvider.TryGetFolderFromPathAsync(start) : null;

            var folders = await top.StorageProvider.OpenFolderPickerAsync(
                new FolderPickerOpenOptions { Title = pickerTitle, AllowMultiple = false, SuggestedStartLocation = startFolder }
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
        var state = new TextBlock { FontSize = 11, Foreground = ThemeColors.Neutral[13] };

        TextBox box = SparkyEdit.AssetPanel.PanelTextBox.Create("Paste your API token", 28);
        box.FontSize = 12;
        box.Padding = new Thickness(8, 0);
        box.PasswordChar = '•';
        box.Width = 320;
        box.HorizontalAlignment = HorizontalAlignment.Left;

        var save = new Button { Content = "Save token", FontSize = 11, Padding = new Thickness(10, 4) };
        var remove = new Button { Content = "Remove token", FontSize = 11, Padding = new Thickness(10, 4) };
        var openSite = new Button { Content = "Open Sketchfab", FontSize = 11, Padding = new Thickness(10, 4) };

        void Save()
        {
            string token = (box.Text ?? string.Empty).Trim();
            if (token.Length == 0)
                return;
            store.Update(s => s with { SketchfabApiToken = token });
            box.Text = string.Empty;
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
            bool has = !string.IsNullOrWhiteSpace(store.Current.SketchfabApiToken);
            state.Text = has ? "A token is saved." : "No token saved: you can search, but not download.";
            remove.IsEnabled = has;
        }

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { save, remove, openSite } };
        var panel = new StackPanel { Spacing = 8, Children = { state, box, buttons } };

        refreshers.Add(Refresh);
        Refresh();
        return panel;
    }

    /// <summary>"Add to the asset panel when the download finishes" checkbox.</summary>
    private static Control MakeSketchfabAutoAdd(List<Action> refreshers, ISettingsOperations store)
    {
        var enabled = new CheckBox { Content = "Add to the asset panel when the download finishes", FontSize = 11 };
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

    /// <summary>"Show the startup window" checkbox. Writes straight to the store, like every setting.</summary>
    private static Control MakeStartupSwitch(List<Action> refreshers, ISettingsOperations store)
    {
        var enabled = new CheckBox { Content = "Show the startup window", FontSize = 11 };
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

    /// <summary>"Show performance overlay" checkbox. Writes straight to the store, like every setting.</summary>
    private static Control MakeViewportPerformanceSwitch(List<Action> refreshers, ISettingsOperations store)
    {
        var enabled = new CheckBox { Content = "Show performance in the viewport", FontSize = 11 };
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

    /// <summary>Auto save: an on / off checkbox and a slider for the interval (30 s to 5 min). Writes straight to the store.</summary>
    private static Control MakeAutoSave(List<Action> refreshers, ISettingsOperations store)
    {
        var enabled = new CheckBox { Content = "Save automatically", FontSize = 11 };
        var slider = new Slider
        {
            Minimum = AutoSaveLimits.Min,
            Maximum = AutoSaveLimits.Max,
            TickFrequency = AutoSaveLimits.Step,
            IsSnapToTickEnabled = true,
            Width = 260,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        var label = new TextBlock { FontSize = 11, Foreground = ThemeColors.Neutral[13] };
        bool refreshing = false; // setting a control from the store must not write back to the store

        void Refresh()
        {
            refreshing = true;
            AppSettings s = store.Current;
            int seconds = AutoSaveLimits.Clamp(s.AutoSaveIntervalSeconds);
            enabled.IsChecked = s.AutoSaveEnabled;
            slider.Value = seconds;
            slider.IsEnabled = s.AutoSaveEnabled;
            label.Text = s.AutoSaveEnabled ? "Every " + AutoSaveLimits.Describe(seconds) : "Off";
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
        return new StackPanel { Spacing = 6, Children = { enabled, slider, label } };
    }

    /// <summary>
    /// The cache folder setting. Unlike the other settings it is not stored in <see cref="SettingsStore"/>: CacheConfig owns it,
    /// so a change goes through CacheConfig.SetPath and only takes effect after SparkyEdit restarts.
    /// </summary>
    private static Control MakeCacheChoice()
    {
        var pathText = new TextBlock { FontSize = 11, Foreground = ThemeColors.Neutral[13], TextWrapping = TextWrapping.Wrap };
        var warning = new TextBlock { FontSize = 11, Foreground = ThemeColors.Neutral[10], TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var status = new TextBlock { FontSize = 11, Foreground = ThemeColors.Neutral[10], TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var change = new Button { Content = "Change...", FontSize = 11, Padding = new Thickness(10, 4) };
        var useDefault = new Button { Content = "Use default", FontSize = 11, Padding = new Thickness(10, 4) };

        void Refresh()
        {
            string root = CacheLocation.EffectiveRoot;
            bool isDefault = string.Equals(
                Path.TrimEndingDirectorySeparator(root),
                Path.TrimEndingDirectorySeparator(CacheLocation.DefaultRoot),
                StringComparison.OrdinalIgnoreCase);
            pathText.Text = isDefault ? root + "  (default)" : root;
            useDefault.IsEnabled = !isDefault;

            bool onSystemDrive = CacheLocation.IsOnSystemDrive(root);
            warning.IsVisible = onSystemDrive;
            warning.Text = onSystemDrive ? "This is on your system drive. The cache can grow to hundreds of GB; consider another drive." : string.Empty;
        }

        async System.Threading.Tasks.Task Apply(string folder)
        {
            change.IsEnabled = false;
            useDefault.IsEnabled = false;
            status.IsVisible = true;
            status.Text = "Saving...";
            CacheLocation.Result result = await CacheLocation.SetAsync(folder);
            change.IsEnabled = true;
            status.Text = result.Ok
                ? "Saved. Restart SparkyEdit to use the new location. Existing cache files are not moved: copy the contents of the old .SparkyEditCache folder into the new one to keep them."
                : "Could not change the cache folder: " + result.Message;
            Refresh();
        }

        change.Click += async (_, _) =>
        {
            TopLevel? top = TopLevel.GetTopLevel(change);
            if (top == null)
                return;

            string start = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(CacheLocation.EffectiveRoot)) ?? string.Empty;
            IStorageFolder? startFolder = Directory.Exists(start) ? await top.StorageProvider.TryGetFolderFromPathAsync(start) : null;

            var folders = await top.StorageProvider.OpenFolderPickerAsync(
                new FolderPickerOpenOptions { Title = "Choose where to keep the media cache", AllowMultiple = false, SuggestedStartLocation = startFolder }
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
        var sizeText = new TextBlock { FontSize = 11, Foreground = ThemeColors.Neutral[13], TextWrapping = TextWrapping.Wrap };
        var spinner = new Spinner(13, ThemeColors.Neutral[11]) { IsVisible = false, VerticalAlignment = VerticalAlignment.Center };
        var statusText = new TextBlock { FontSize = 11, Foreground = ThemeColors.Neutral[10], TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        var status = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, IsVisible = false, Children = { spinner, statusText } };
        var delete = new Button
        {
            Content = StartupIcons.Labeled(StartupIcons.Trash, "Delete cache...", ThemeColors.Danger[9], 14, 7, 11),
            Padding = new Thickness(10, 4),
            HorizontalAlignment = HorizontalAlignment.Left,
        };

        // The button is only enabled when no project is open (it would be using the cache) and the cache holds something.
        var reasonText = new TextBlock { FontSize = 11, Foreground = ThemeColors.Neutral[13], TextWrapping = TextWrapping.Wrap, IsVisible = false };

        void UpdateState()
        {
            bool project = CacheService.HasActiveProject;
            bool busy = CacheService.IsBusy;
            delete.IsEnabled = CacheService.CanDelete;
            reasonText.IsVisible = project || busy;
            reasonText.Text = project
                ? "The open project is using the cache. It can only be deleted when no project is open (from the startup window)."
                : busy
                    ? "The cache is being worked on right now. Try again when that is done."
                    : string.Empty;
        }

        async System.Threading.Tasks.Task RefreshSize()
        {
            sizeText.Text = "Calculating the size of " + CacheMaintenance.Root + " ...";
            (long bytes, int files) = await CacheMaintenance.MeasureAsync(CacheMaintenance.Root);
            sizeText.Text = files == 0
                ? "The cache is empty."
                : $"The cache in use holds {files:N0} files, {SizeText.Format(bytes)}.";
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
                    "Delete the media cache?",
                    $"This deletes everything in:\n{root}\n({files:N0} files, {SizeText.Format(bytes)})\n\n"
                    + "Proxies, thumbnails and waveforms are shared by ALL projects. They are made again when a project is opened, "
                    + "which can take a while for large files. Your projects and your original media files are not deleted.",
                    "Delete cache",
                    owner: owner);
                // A project may have been opened while the question was open: check again.
                if (!confirmed || !CacheService.CanDelete)
                    return;

                busyScope = CacheService.BeginBusy();
                delete.IsEnabled = false;
                status.IsVisible = true;
                spinner.IsVisible = true;
                statusText.Text = "Deleting the cache...";

                CacheMaintenance.Result result = await CacheMaintenance.ClearAsync(root);

                spinner.IsVisible = false;
                statusText.Text = result.Message;
                await RefreshSize();
            }
            catch (Exception ex)
            {
                spinner.IsVisible = false;
                status.IsVisible = true;
                statusText.Text = "Could not delete the cache: " + ex.Message;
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
            var text = new TextBlock
            {
                Text = label,
                FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var border = new Border
            {
                MinWidth = 96,
                Padding = new Thickness(14, 6),
                CornerRadius = new CornerRadius(i == 0 ? 4 : 0, i == options.Length - 1 ? 4 : 0, i == options.Length - 1 ? 4 : 0, i == 0 ? 4 : 0),
                BorderBrush = ThemeColors.Neutral[5],
                BorderThickness = new Thickness(1, 1, i == options.Length - 1 ? 1 : 0, 1),
                Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
                Child = text,
            };
            T captured = value;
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
        return row;
    }
}
