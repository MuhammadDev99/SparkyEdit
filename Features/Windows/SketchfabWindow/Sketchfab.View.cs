namespace SparkyEdit.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Helpers;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// What is inside the Sketchfab window. Two pages: "Browse" (search + cards) and "Downloaded" (what is in the downloads folder), both shown in one of
/// three view styles (large cards, compact grid, list) that stretch to fill the width. A footer shows the downloads folder; a banner appears when a
/// download needs the API token.
/// </summary>
internal sealed class SketchfabView : UserControl
{
    private static readonly string[] SortNames = ["Relevance", "Most liked", "Most viewed", "Newest"];

    // Thumbnails are small but there can be hundreds after a long browse: forget them all past this many (the cards on screen keep their own reference)
    private const int MaxThumbnails = 300;
    private static readonly HttpClient ThumbnailHttp = new() { Timeout = TimeSpan.FromSeconds(20) };
    private static readonly ConcurrentDictionary<string, Task<Bitmap?>> Thumbnails = new();

    // The chosen view style is kept while the app runs (a reopened window comes back the way it was left)
    private static SketchfabViewStyle s_lastStyle = SketchfabViewStyle.Large;

    private readonly TextBox _query;
    private readonly ComboBox _sort;
    private readonly CheckBox _downloadableOnly;
    private readonly Button _searchButton;
    private readonly TextBlock _status;

    private readonly Border _tokenBanner;

    private readonly Button _browseTab;
    private readonly Button _downloadedTab;
    private readonly Control _browsePage;
    private readonly Control _downloadedPage;

    private readonly Dictionary<SketchfabViewStyle, Button> _styleButtons = new();
    private readonly FillWrapPanel _results;
    private readonly TextBlock _moreHint;
    private readonly ScrollViewer _browseScroll;
    private readonly FillWrapPanel _libraryPanel;
    private readonly TextBlock _libraryEmpty;

    private readonly TextBlock _folderText;

    private readonly List<SketchfabModel> _models = new();

    // Full paths of the files that are in the asset panel right now (the source of each 3D asset). Kept up to date from the asset pool's change event.
    private HashSet<string> _inAssets = new(StringComparer.OrdinalIgnoreCase);
    private event Action? InAssetsChanged;
    private SketchfabViewStyle _style = s_lastStyle;
    private CancellationTokenSource? _searchCts;
    private string? _nextUrl;
    private bool _isLoading;

    public SketchfabView()
    {
        Background = ThemeColors.Neutral[0];

        // ---- Search row ----
        _query = SparkyEdit.AssetPanel.PanelTextBox.Create("Search Sketchfab models…", 30);
        _query.FontSize = 12;
        _query.Padding = new Thickness(10, 0);
        _query.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                ShowTab(library: false);
                _ = SearchAsync(append: false);
                e.Handled = true;
            }
        };

        _sort = UsePointer(StyleComboBox(new ComboBox { ItemsSource = SortNames, SelectedIndex = 0, FontSize = 11, MinWidth = 120, Height = 30, VerticalAlignment = VerticalAlignment.Center }));
        _downloadableOnly = UsePointer(new CheckBox { Content = "Downloadable only", IsChecked = true, FontSize = 11, VerticalAlignment = VerticalAlignment.Center });
        _searchButton = MakeButton("Search", () =>
        {
            ShowTab(library: false);
            _ = SearchAsync(append: false);
        }, accent: true, icon: SketchfabIcons.Search);

        var searchRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto"), ColumnSpacing = 10 };
        searchRow.Children.Add(_query);
        Grid.SetColumn(_sort, 1);
        searchRow.Children.Add(_sort);
        Grid.SetColumn(_downloadableOnly, 2);
        searchRow.Children.Add(_downloadableOnly);
        Grid.SetColumn(_searchButton, 3);
        searchRow.Children.Add(_searchButton);

        // ---- Tabs + view styles ----
        _browseTab = MakeTab("Browse", SketchfabIcons.Globe, () => ShowTab(library: false));
        _downloadedTab = MakeTab("Downloaded", SketchfabIcons.Folder, () => ShowTab(library: true));
        _status = new TextBlock
        {
            FontSize = 11,
            Foreground = ThemeColors.Neutral[10],
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 12, 0),
        };
        var tabRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto"), ColumnSpacing = 6 };
        tabRow.Children.Add(_browseTab);
        Grid.SetColumn(_downloadedTab, 1);
        tabRow.Children.Add(_downloadedTab);
        Grid.SetColumn(_status, 2);
        tabRow.Children.Add(_status);
        Control styleSwitch = BuildStyleSwitch();
        Grid.SetColumn(styleSwitch, 3);
        tabRow.Children.Add(styleSwitch);

        var header = new StackPanel { Spacing = 10, Margin = new Thickness(16, 14, 16, 8), Children = { searchRow, tabRow } };

        // ---- Token banner (the token itself is entered in Settings -> Sketchfab) ----
        var openSettings = MakeButton("Open Sketchfab settings", OpenSketchfabSettings, accent: true, icon: SketchfabIcons.Gear);
        _tokenBanner = new Border
        {
            Background = ThemeColors.Neutral[2],
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(0, 1),
            Padding = new Thickness(16, 10),
            IsVisible = string.IsNullOrWhiteSpace(SettingsStore.Instance.Current.SketchfabApiToken),
            Child = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
                ColumnSpacing = 10,
                Children =
                {
                    new IconView(SketchfabIcons.Key, 16) { IconColor = ThemeColors.Neutral[11], VerticalAlignment = VerticalAlignment.Center },
                    new TextBlock
                    {
                        Text = "Searching is free, but downloading needs your Sketchfab API token. Add it in Settings → Sketchfab.",
                        FontSize = 11,
                        Foreground = ThemeColors.Neutral[12],
                        TextWrapping = TextWrapping.Wrap,
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                    openSettings,
                },
            },
        };
        Grid keyIconHost = (Grid)_tokenBanner.Child;
        Grid.SetColumn(keyIconHost.Children[1], 1);
        Grid.SetColumn(openSettings, 2);

        // ---- Pages ----
        _results = new FillWrapPanel();
        // No "Load more" button: the next page loads by itself when the scrolling gets near the bottom (see MaybeLoadMore)
        _moreHint = new TextBlock
        {
            FontSize = 11,
            Foreground = ThemeColors.Neutral[9],
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 14, 0, 6),
            IsVisible = false,
        };

        _browseScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = new StackPanel { Margin = new Thickness(16, 4, 16, 12), Children = { _results, _moreHint } },
        };
        _browseScroll.ScrollChanged += (_, _) => MaybeLoadMore(); // also fires when the content grows or the window is resized
        _browsePage = _browseScroll;

        _libraryPanel = new FillWrapPanel();
        _libraryEmpty = new TextBlock
        {
            Text = "Models you download are saved in the folder shown below. They show up here so you can add them to a project later.",
            FontSize = 12,
            Foreground = ThemeColors.Neutral[10],
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 12, 0, 0),
            IsVisible = false,
        };
        _downloadedPage = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = new StackPanel { Margin = new Thickness(16, 4, 16, 12), Children = { _libraryPanel, _libraryEmpty } },
            IsVisible = false,
        };

        var pages = new Grid { Children = { _browsePage, _downloadedPage } };

        // ---- Footer: where the files go (changed in Settings -> Sketchfab) ----
        _folderText = new TextBlock
        {
            FontSize = 11,
            Foreground = ThemeColors.Neutral[13],
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var open = MakeButton("Open folder", OpenFolder, icon: SketchfabIcons.Folder);
        var settings = MakeButton("Sketchfab settings…", OpenSketchfabSettings, icon: SketchfabIcons.Gear);

        var folderRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto,Auto"), ColumnSpacing = 8 };
        folderRow.Children.Add(new IconView(SketchfabIcons.Folder, 14) { IconColor = ThemeColors.Neutral[10], VerticalAlignment = VerticalAlignment.Center });
        var savesTo = new TextBlock { Text = "Saves to", FontSize = 11, Foreground = ThemeColors.Neutral[10], VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(savesTo, 1);
        folderRow.Children.Add(savesTo);
        Grid.SetColumn(_folderText, 2);
        folderRow.Children.Add(_folderText);
        Grid.SetColumn(open, 3);
        folderRow.Children.Add(open);
        Grid.SetColumn(settings, 4);
        folderRow.Children.Add(settings);

        var footer = new Border
        {
            Background = ThemeColors.Neutral[1],
            BorderBrush = ThemeColors.Neutral[3],
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(16, 10),
            Child = folderRow,
        };

        // ---- Whole window ----
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto") };
        root.Children.Add(header);
        Grid.SetRow(_tokenBanner, 1);
        root.Children.Add(_tokenBanner);
        Grid.SetRow(pages, 2);
        root.Children.Add(pages);
        Grid.SetRow(footer, 3);
        root.Children.Add(footer);
        Content = root;

        RebuildInAssets();
        ApplyStyleLayout();
        RefreshSettingsControls();
        ShowTab(library: false);

        SettingsStore.Instance.Changed += OnSettingsChanged;
        SketchfabDownloads.Instance.JobFinished += OnJobFinished;
        SparkyEdit.AssetPanel.Core.Instance.PoolChanged += OnPoolChanged;

        AttachedToVisualTree += (_, _) => _ = SearchAsync(append: false);
        DetachedFromVisualTree += (_, _) =>
        {
            SettingsStore.Instance.Changed -= OnSettingsChanged;
            SketchfabDownloads.Instance.JobFinished -= OnJobFinished;
            SparkyEdit.AssetPanel.Core.Instance.PoolChanged -= OnPoolChanged;
            _searchCts?.Cancel();
        };
    }

    // =========================================================================
    // SETTINGS + DOWNLOADS EVENTS
    // =========================================================================

    private void OnSettingsChanged(AppSettings _) => Dispatcher.UIThread.Post(() =>
    {
        RefreshSettingsControls();
        if (_downloadedPage.IsVisible)
            RefreshLibrary();
    });

    private void OnJobFinished(DownloadJob _)
    {
        if (_downloadedPage.IsVisible)
            RefreshLibrary();
    }

    /// <summary>A model was added to or deleted from the asset panel: every card and row follows (the pool event can come from any thread).</summary>
    private void OnPoolChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (!RebuildInAssets())
            return;

        InAssetsChanged?.Invoke();
        if (_downloadedPage.IsVisible)
            RefreshLibrary();
    });

    /// <summary>Reads the 3D assets of the project. True when the set of files in the asset panel is different from before.</summary>
    private bool RebuildInAssets()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (SparkyEdit.AssetPanel.ModelAsset model in SparkyEdit.AssetPanel.Core.Instance.GetProjectItems().Models)
        {
            if (FullPath(model.SourcePath) is { } full)
                set.Add(full);
        }

        if (_inAssets.SetEquals(set))
            return false;

        _inAssets = set;
        return true;
    }

    private bool IsInAssets(string file) => FullPath(file) is { } full && _inAssets.Contains(full);

    private static string? FullPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private void RefreshSettingsControls()
    {
        AppSettings s = SettingsStore.Instance.Current;
        _folderText.Text = SketchfabLibrary.Root + (string.IsNullOrWhiteSpace(s.SketchfabDownloadsFolder) ? "  (default)" : string.Empty);
        _tokenBanner.IsVisible = string.IsNullOrWhiteSpace(s.SketchfabApiToken);
    }

    private static void OpenSketchfabSettings() => SettingsWindow.Instance.Show(SettingsPage.Sketchfab);

    // =========================================================================
    // TABS + VIEW STYLES
    // =========================================================================

    private void ShowTab(bool library)
    {
        _browsePage.IsVisible = !library;
        _downloadedPage.IsVisible = library;
        _browseTab.Background = library ? Brushes.Transparent : ThemeColors.Neutral[4];
        _downloadedTab.Background = library ? ThemeColors.Neutral[4] : Brushes.Transparent;

        if (library)
            RefreshLibrary();
    }

    /// <summary>Three small icon buttons (large cards / compact grid / list); the chosen one is highlighted.</summary>
    private Control BuildStyleSwitch()
    {
        var host = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        var options = new (SketchfabViewStyle Style, IconDrawAction Icon, string Tip)[]
        {
            (SketchfabViewStyle.Large, SketchfabIcons.ViewLarge, "Large cards"),
            (SketchfabViewStyle.Compact, SketchfabIcons.ViewCompact, "Compact grid"),
            (SketchfabViewStyle.List, SketchfabIcons.ViewList, "List"),
        };

        foreach (var (style, icon, tip) in options)
        {
            var button = new Button
            {
                Width = 32,
                Height = 26,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(4),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Content = new IconView(icon, 15) { IconColor = ThemeColors.Neutral[14] },
            };
            ToolTip.SetTip(button, tip);
            SketchfabViewStyle chosen = style;
            button.Click += (_, _) => SetStyle(chosen);
            UsePointer(button);
            _styleButtons[style] = button;
            host.Children.Add(button);
        }

        return new Border
        {
            Background = ThemeColors.Neutral[2],
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = host,
        };
    }

    private void SetStyle(SketchfabViewStyle style)
    {
        if (_style == style)
            return;

        _style = style;
        s_lastStyle = style;
        ApplyStyleLayout();

        _results.Children.Clear();
        foreach (SketchfabModel model in _models)
            _results.Children.Add(BuildCard(model, _style));

        if (_downloadedPage.IsVisible)
            RefreshLibrary();
    }

    /// <summary>Column width + gap of both grids for the chosen style, and the highlight on the style buttons.</summary>
    private void ApplyStyleLayout()
    {
        double min = _style switch
        {
            SketchfabViewStyle.Large => 232,
            SketchfabViewStyle.Compact => 160,
            _ => 100_000, // one column
        };
        double gap = _style == SketchfabViewStyle.Compact ? 8 : 10;

        foreach (FillWrapPanel panel in new[] { _results, _libraryPanel })
        {
            panel.MinItemWidth = min;
            panel.Spacing = gap;
        }

        foreach ((SketchfabViewStyle style, Button button) in _styleButtons)
            button.Background = style == _style ? ThemeColors.Neutral[6] : Brushes.Transparent;
    }

    // =========================================================================
    // SEARCH
    // =========================================================================

    private async Task SearchAsync(bool append)
    {
        if (append && _nextUrl == null)
            return;

        _searchCts?.Cancel();
        var cts = new CancellationTokenSource();
        _searchCts = cts;

        var options = new SketchfabSearchOptions(
            _query.Text ?? string.Empty,
            (SketchfabSort)Math.Clamp(_sort.SelectedIndex, 0, SortNames.Length - 1),
            _downloadableOnly.IsChecked == true);

        _searchButton.IsEnabled = false;
        _isLoading = true;
        bool succeeded = false;
        SetStatus(append ? "Loading more…" : "Searching…");
        UpdateMoreHint(loadingMore: append);

        try
        {
            SketchfabPage page = append
                ? await SketchfabClient.Instance.NextPageAsync(_nextUrl!, cts.Token)
                : await SketchfabClient.Instance.SearchAsync(options, cts.Token);

            if (!append)
            {
                _results.Children.Clear();
                _models.Clear();
            }

            foreach (SketchfabModel model in page.Models)
            {
                _models.Add(model);
                _results.Children.Add(BuildCard(model, _style));
            }

            _nextUrl = page.NextUrl;

            SetStatus(_models.Count == 0 ? "No models found." : $"{_models.Count} models");
            succeeded = true;
        }
        catch (OperationCanceledException)
        {
            return; // a newer search took over (it manages the status and the buttons)
        }
        catch (SketchfabException ex)
        {
            SetStatus(ex.Message, error: true);
        }
        catch (Exception ex)
        {
            SetStatus("Search failed: " + ex.Message, error: true);
        }

        if (ReferenceEquals(_searchCts, cts))
        {
            _searchButton.IsEnabled = true;
            _isLoading = false;
            UpdateMoreHint();

            // A tall window can show every card and still have room: ask for the next page without waiting for a scroll that cannot happen.
            // Only after a success, so a failing request is not repeated in a loop.
            if (succeeded)
                Dispatcher.UIThread.Post(MaybeLoadMore, DispatcherPriority.Background);
        }
    }

    /// <summary>Loads the next page when the view is scrolled to within a few hundred pixels of the end of the cards.</summary>
    private void MaybeLoadMore()
    {
        if (_isLoading || _nextUrl == null || !_browsePage.IsVisible || _browseScroll.Viewport.Height <= 0)
            return;

        double remaining = _browseScroll.Extent.Height - _browseScroll.Viewport.Height - _browseScroll.Offset.Y;
        if (remaining < 400)
            _ = SearchAsync(append: true);
    }

    private void UpdateMoreHint(bool loadingMore = false)
    {
        if (_isLoading && loadingMore)
            _moreHint.Text = "Loading more…";
        else if (!_isLoading && _models.Count > 0 && _nextUrl == null)
            _moreHint.Text = "End of results";
        else
        {
            _moreHint.IsVisible = false;
            return;
        }

        _moreHint.IsVisible = true;
    }

    private void SetStatus(string text, bool error = false)
    {
        _status.Text = text;
        _status.Foreground = error ? ThemeColors.Danger[8] : ThemeColors.Neutral[10];
    }

    // =========================================================================
    // BROWSE CARDS
    // =========================================================================

    private Control BuildCard(SketchfabModel model, SketchfabViewStyle style)
    {
        bool list = style == SketchfabViewStyle.List;
        bool compact = style == SketchfabViewStyle.Compact;

        // ---- picture (a click opens the model page in the browser: read the license, look at it in 3D) ----
        var image = new Image { Stretch = Stretch.UniformToFill };
        var thumbContent = new Grid { Children = { image } };
        var thumb = new Border { Background = ThemeColors.Neutral[2], ClipToBounds = true, Child = thumbContent };
        switch (style)
        {
            case SketchfabViewStyle.Large: thumb.Height = 160; break;
            case SketchfabViewStyle.Compact: thumb.Height = 104; break;
            default:
                thumb.Width = 96;
                thumb.Height = 64;
                thumb.CornerRadius = new CornerRadius(4);
                break;
        }

        if (!list)
            thumbContent.Children.Add(LinkBadge());

        // Green "In assets" mark: this model is already in the asset panel
        Control inAssetsBadge = InAssetsBadge(iconOnly: list);
        thumbContent.Children.Add(inAssetsBadge);
        Border? cardRef = null;

        _ = ShowThumbnailAsync(model.ThumbnailUrl, image);
        thumb.Cursor = new Avalonia.Input.Cursor(StandardCursorType.Hand);
        ToolTip.SetTip(thumb, "Open on sketchfab.com");
        thumb.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(thumb).Properties.IsLeftButtonPressed)
                OpenUrl(model.ViewerUrl);
        };

        // ---- texts ----
        var title = new TextBlock { Text = model.Name, FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = ThemeColors.Neutral[14], TextTrimming = TextTrimming.CharacterEllipsis };
        ToolTip.SetTip(title, model.Name);
        var author = new TextBlock
        {
            Text = string.IsNullOrEmpty(model.Author) ? string.Empty : "by " + model.Author,
            FontSize = 11,
            Foreground = ThemeColors.Neutral[10],
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Control stats = BuildStats(model, compact);
        var bar = new ProgressBar { Minimum = 0, Maximum = 1, Height = 4, IsVisible = false };
        var status = new TextBlock { FontSize = 10, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var action = new Button
        {
            FontSize = 11,
            Padding = new Thickness(8, 6),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Foreground = ThemeColors.Neutral[15],
        };
        UsePointer(action);

        // ---- download state ----
        DownloadJob? subscribed = null;

        void Apply()
        {
            DownloadJob? job = SketchfabDownloads.Instance.Find(model.Uid);
            string? savedFile = SketchfabLibrary.FindFile(model.Uid);
            bool inAssets = savedFile != null && IsInAssets(savedFile);
            inAssetsBadge.IsVisible = inAssets;
            if (cardRef != null)
                cardRef.BorderBrush = inAssets ? ThemeColors.Success[8] : ThemeColors.Neutral[4];

            action.IsEnabled = true;
            action.Background = ThemeColors.Neutral[5];

            if (job is { IsActive: true })
            {
                bar.IsVisible = true;
                bar.Value = job.Progress;
                status.IsVisible = true;
                status.Foreground = ThemeColors.Neutral[10];
                status.Text = job.State == DownloadState.Queued ? "Waiting…" : $"Downloading… {(int)(job.Progress * 100)}%";
                SetContent(action, SketchfabIcons.Cancel, "Cancel");
                return;
            }

            bar.IsVisible = false;
            status.IsVisible = false;

            if (job is { State: DownloadState.Failed })
            {
                status.IsVisible = true;
                status.Foreground = ThemeColors.Danger[8];
                status.Text = job.Error ?? "The download failed.";
                SetContent(action, SketchfabIcons.Retry, "Try again");
                return;
            }

            if (inAssets)
            {
                status.IsVisible = true;
                status.Foreground = ThemeColors.Success[8];
                status.Text = "In the asset panel";
                SetContent(action, SketchfabIcons.Check, "In assets");
                action.IsEnabled = false;
                return;
            }

            if (savedFile != null)
            {
                status.IsVisible = true;
                status.Foreground = ThemeColors.Success[8];
                status.Text = "Downloaded, not in assets yet";
                SetContent(action, SketchfabIcons.Plus, "Add to assets");
                action.Background = ThemeColors.Primary[8];
                return;
            }

            if (!model.IsDownloadable)
            {
                SetContent(action, null, "Not downloadable");
                action.IsEnabled = false;
                return;
            }

            SetContent(action, SketchfabIcons.Download, "Download");
            action.Background = ThemeColors.Primary[8];
        }

        void Attach(DownloadJob job)
        {
            if (ReferenceEquals(subscribed, job))
                return;
            if (subscribed != null)
                subscribed.Changed -= OnChanged;
            subscribed = job;
            job.Changed += OnChanged;
        }

        void OnChanged(DownloadJob _) => Apply();

        action.Click += (_, _) =>
        {
            DownloadJob? job = SketchfabDownloads.Instance.Find(model.Uid);
            if (job is { IsActive: true })
            {
                job.Cancel();
                return;
            }

            string? file = SketchfabLibrary.FindFile(model.Uid);
            if (file != null)
            {
                _ = SketchfabWindow.Instance.ImportAsync(file);
                return;
            }

            if (string.IsNullOrWhiteSpace(SettingsStore.Instance.Current.SketchfabApiToken))
            {
                SetStatus("Add your Sketchfab API token in Settings → Sketchfab to download.", error: true);
                OpenSketchfabSettings();
                return;
            }

            DownloadJob started = SketchfabDownloads.Instance.Start(model, SettingsStore.Instance.Current.SketchfabAddAfterDownload);
            Attach(started);
            Apply();
        };

        // ---- layout ----
        Control body;
        if (list)
        {
            var texts = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center, Children = { title, author, stats, bar, status } };
            action.Width = 150;
            action.VerticalAlignment = VerticalAlignment.Center;

            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 12 };
            row.Children.Add(thumb);
            Grid.SetColumn(texts, 1);
            row.Children.Add(texts);
            Grid.SetColumn(action, 2);
            row.Children.Add(action);
            body = new Border { Padding = new Thickness(10, 8, 12, 8), Child = row };
        }
        else
        {
            // the button sits at the bottom, so the cards of a row line up even when one has a status line and its neighbour has none
            DockPanel.SetDock(action, Dock.Bottom);
            action.Margin = new Thickness(0, 6, 0, 0);
            var info = new DockPanel
            {
                Margin = new Thickness(10, 8, 10, 10),
                Children = { action, new StackPanel { Spacing = 3, Children = { title, author, stats, bar, status } } },
            };

            var rows = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
            rows.Children.Add(thumb);
            Grid.SetRow(info, 1);
            rows.Children.Add(info);
            body = rows;
        }

        var card = new Border
        {
            Background = ThemeColors.Neutral[2],
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            ClipToBounds = true,
            Child = body,
        };

        cardRef = card;

        // A job from earlier (the window was closed while it ran) is picked up again
        if (SketchfabDownloads.Instance.Find(model.Uid) is { } existing)
            Attach(existing);
        Apply();

        InAssetsChanged += Apply;
        card.DetachedFromVisualTree += (_, _) =>
        {
            InAssetsChanged -= Apply;
            if (subscribed != null)
                subscribed.Changed -= OnChanged;
            subscribed = null;
        };

        return card;
    }

    /// <summary>faces / likes / views, each with its icon (the compact cards skip the views to stay on one line).</summary>
    private static Control BuildStats(SketchfabModel model, bool compact)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        row.Children.Add(Stat(SketchfabIcons.Cube, FormatCount(model.FaceCount), "Faces"));
        row.Children.Add(Stat(SketchfabIcons.Heart, FormatCount(model.LikeCount), "Likes"));
        if (!compact)
            row.Children.Add(Stat(SketchfabIcons.Eye, FormatCount(model.ViewCount), "Views"));
        return row;
    }

    private static Control Stat(IconDrawAction icon, string text, string tip)
    {
        var stat = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 3,
            Children =
            {
                new IconView(icon, 11) { IconColor = ThemeColors.Neutral[9], VerticalAlignment = VerticalAlignment.Center },
                new TextBlock { Text = text, FontSize = 10, Foreground = ThemeColors.Neutral[9], VerticalAlignment = VerticalAlignment.Center },
            },
        };
        ToolTip.SetTip(stat, tip);
        return stat;
    }

    /// <summary>The green mark in the top left corner of a picture: this model is in the asset panel. Hidden until it is (the list view only has room for the check).</summary>
    private static Control InAssetsBadge(bool iconOnly)
    {
        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            Children = { new IconView(SketchfabIcons.Check, 11) { IconColor = Brushes.White, VerticalAlignment = VerticalAlignment.Center } },
        };
        if (!iconOnly)
            content.Children.Add(new TextBlock { Text = "In assets", FontSize = 10, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center });

        var badge = new Border
        {
            Background = ThemeColors.Success[8],
            CornerRadius = new CornerRadius(iconOnly ? 9 : 10),
            Padding = iconOnly ? new Thickness(3) : new Thickness(7, 3),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(6),
            IsHitTestVisible = false,
            IsVisible = false,
            Child = content,
        };
        ToolTip.SetTip(badge, "Already in the asset panel");
        return badge;
    }

    /// <summary>The small round "opens on sketchfab.com" mark in the corner of a picture (the whole picture is the click target).</summary>
    private static Control LinkBadge() => new Border
    {
        Width = 22,
        Height = 22,
        CornerRadius = new CornerRadius(11),
        Background = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0)),
        HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Top,
        Margin = new Thickness(6),
        IsHitTestVisible = false,
        Child = new IconView(SketchfabIcons.ExternalLink, 12) { IconColor = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
    };

    private static async Task ShowThumbnailAsync(string url, Image target)
    {
        if (string.IsNullOrEmpty(url))
            return;

        if (Thumbnails.Count > MaxThumbnails)
            Thumbnails.Clear();

        Bitmap? bitmap = await Thumbnails.GetOrAdd(url, LoadThumbnailAsync);
        if (bitmap != null)
            target.Source = bitmap;
    }

    private static async Task<Bitmap?> LoadThumbnailAsync(string url)
    {
        try
        {
            byte[] bytes = await ThumbnailHttp.GetByteArrayAsync(url);
            using var stream = new MemoryStream(bytes);
            return Bitmap.DecodeToWidth(stream, 320);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or ArgumentException or InvalidOperationException)
        {
            Thumbnails.TryRemove(url, out _); // try again next time it is asked for
            return null;
        }
    }

    // =========================================================================
    // DOWNLOADED LIST
    // =========================================================================

    /// <summary>
    /// The preview of a downloaded file: the picture saved next to it. A file downloaded before pictures were saved (or whose picture was deleted)
    /// asks Sketchfab for it once, using the model id kept in the license file, and saves it for next time. No id or no network = the "3D" placeholder stays.
    /// </summary>
    private static async Task ShowLibraryThumbnailAsync(string file, Image target, int decodeWidth)
    {
        string path = SketchfabLibrary.ThumbPath(file);
        try
        {
            if (!File.Exists(path))
            {
                SketchfabSidecar? side = SketchfabLibrary.ReadSidecar(file);
                if (side == null || string.IsNullOrEmpty(side.Uid))
                    return;

                SketchfabDetails? details = await SketchfabClient.Instance.TryGetDetailsAsync(side.Uid, CancellationToken.None);
                byte[]? bytes = details == null ? null : await SketchfabClient.Instance.TryGetBytesAsync(details.ThumbnailUrl, CancellationToken.None);
                if (bytes == null)
                    return;

                await File.WriteAllBytesAsync(path, bytes);
            }

            byte[] data = await File.ReadAllBytesAsync(path);
            using var stream = new MemoryStream(data);
            target.Source = Bitmap.DecodeToWidth(stream, decodeWidth);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            Debug.WriteLine($"[Sketchfab] No preview for '{file}': {ex.Message}");
        }
    }

    private void RefreshLibrary()
    {
        _libraryPanel.Children.Clear();

        List<SketchfabFile> files = SketchfabLibrary.List();
        SetStatus(files.Count == 0 ? "Nothing downloaded yet." : $"{files.Count} downloaded");
        _libraryEmpty.IsVisible = files.Count == 0;

        foreach (SketchfabFile file in files)
            _libraryPanel.Children.Add(BuildLibraryItem(file, _style));
    }

    private Control BuildLibraryItem(SketchfabFile file, SketchfabViewStyle style)
    {
        bool list = style == SketchfabViewStyle.List;
        bool compact = style == SketchfabViewStyle.Compact;

        string details = string.Join("  ·  ", new[] { file.License, FormatBytes(file.SizeBytes) }.Where(p => !string.IsNullOrWhiteSpace(p)));
        string subtitle = string.IsNullOrWhiteSpace(file.Author) ? details : (list ? file.Author + (details.Length > 0 ? "  ·  " + details : string.Empty) : "by " + file.Author);

        var name = new TextBlock { Text = file.DisplayName, FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = ThemeColors.Neutral[14], TextTrimming = TextTrimming.CharacterEllipsis };
        var sub = new TextBlock { Text = subtitle, FontSize = 11, Foreground = ThemeColors.Neutral[10], TextTrimming = TextTrimming.CharacterEllipsis };
        var texts = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center, Children = { name, sub } };
        if (!list && !compact && details.Length > 0 && !string.IsNullOrWhiteSpace(file.Author))
            texts.Children.Add(new TextBlock { Text = details, FontSize = 10, Foreground = ThemeColors.Neutral[9], TextTrimming = TextTrimming.CharacterEllipsis });
        ToolTip.SetTip(texts, file.Path);

        // The two cards styles keep the buttons small (icons only, the tooltip says what they do); the list has room for words
        bool iconOnly = !list;
        bool inAssets = IsInAssets(file.Path);
        Button add;
        if (inAssets)
        {
            add = MakeButton("In assets", () => { }, icon: SketchfabIcons.Check);
            add.IsEnabled = false;
        }
        else
        {
            add = MakeButton("Add to assets", () => _ = SketchfabWindow.Instance.ImportAsync(file.Path), accent: true, icon: SketchfabIcons.Plus);
        }

        var show = MakeButton("Show in folder", () => RevealInExplorer(file.Path), icon: SketchfabIcons.Folder, iconOnly: iconOnly);
        Button delete = MakeDeleteButton(file, iconOnly);

        // ---- picture ----
        var picture = new Image { Stretch = Stretch.UniformToFill };
        Control badge = InAssetsBadge(iconOnly: list);
        badge.IsVisible = inAssets;
        var thumb = new Border
        {
            ClipToBounds = true,
            Background = ThemeColors.Neutral[3],
            Child = new Grid
            {
                Children =
                {
                    new TextBlock { Text = "3D", FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = ThemeColors.Neutral[8], HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
                    picture,
                    badge,
                },
            },
        };

        Control body;
        if (list)
        {
            thumb.Width = 96;
            thumb.Height = 64;
            thumb.CornerRadius = new CornerRadius(4);
            _ = ShowLibraryThumbnailAsync(file.Path, picture, 192);

            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto,Auto"), ColumnSpacing = 8 };
            row.Children.Add(thumb);
            Grid.SetColumn(texts, 1);
            row.Children.Add(texts);
            Grid.SetColumn(add, 2);
            row.Children.Add(add);
            Grid.SetColumn(show, 3);
            row.Children.Add(show);
            Grid.SetColumn(delete, 4);
            row.Children.Add(delete);
            texts.Margin = new Thickness(4, 0, 0, 0);
            body = new Border { Padding = new Thickness(10, 8, 12, 8), Child = row };
        }
        else
        {
            thumb.Height = compact ? 104 : 160;
            _ = ShowLibraryThumbnailAsync(file.Path, picture, compact ? 240 : 360);

            add.HorizontalAlignment = HorizontalAlignment.Stretch;
            add.HorizontalContentAlignment = HorizontalAlignment.Center;
            var buttons = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 6, Margin = new Thickness(0, 6, 0, 0) };
            buttons.Children.Add(add);
            Grid.SetColumn(show, 1);
            buttons.Children.Add(show);
            Grid.SetColumn(delete, 2);
            buttons.Children.Add(delete);
            DockPanel.SetDock(buttons, Dock.Bottom);

            var info = new DockPanel { Margin = new Thickness(10, 8, 10, 10), Children = { buttons, texts } };
            var rows = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
            rows.Children.Add(thumb);
            Grid.SetRow(info, 1);
            rows.Children.Add(info);
            body = rows;
        }

        return new Border
        {
            Background = ThemeColors.Neutral[2],
            BorderBrush = inAssets ? ThemeColors.Success[8] : ThemeColors.Neutral[4],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            ClipToBounds = true,
            Child = body,
        };
    }

    private Button MakeDeleteButton(SketchfabFile file, bool iconOnly) =>
        MakeButton("Delete", () => _ = ConfirmDeleteAsync(file), icon: SketchfabIcons.Trash, iconOnly: iconOnly);

    /// <summary>
    /// Asks before deleting a downloaded file. A model that was added to the asset panel goes with it: the asset is removed and so are the clips that
    /// use it, in every timeline (the same cascade as deleting the asset in the asset panel), and the question spells that out.
    /// </summary>
    private async Task ConfirmDeleteAsync(SketchfabFile file)
    {
        List<SparkyEdit.AssetPanel.ModelAsset> assets = FindAssets(file.Path);
        SparkyEdit.AssetPanel.AssetUsageInfo? usage = assets.Count == 0 ? null : global::SparkyEdit.TimelinePanel.Features.AssetUsage.Describe(assets);
        bool used = usage is { ClipCount: > 0 };

        string title;
        string message;
        string confirmText;
        if (used)
        {
            string clips = usage!.ClipCount == 1 ? "1 clip" : $"{usage.ClipCount} clips";
            string shown = string.Join(", ", usage.TimelineNames.Take(5).Select(n => $"\"{n}\""));
            if (usage.TimelineNames.Count > 5)
                shown += $" and {usage.TimelineNames.Count - 5} more";

            title = "Delete model, asset and clips?";
            message = $"\"{file.DisplayName}\" is in the asset panel and used by {clips} in {shown}. Deleting it removes the downloaded file, removes the asset from the asset panel and deletes those clips from the timeline, including the ones inside nested sequences. This cannot be undone.";
            confirmText = "Delete model and clips";
        }
        else if (assets.Count > 0)
        {
            title = "Delete model and its asset?";
            message = $"\"{file.DisplayName}\" is in the asset panel but not used on any timeline. Deleting it removes the downloaded file and the asset from the asset panel. This cannot be undone.";
            confirmText = "Delete model and asset";
        }
        else
        {
            title = "Delete downloaded model?";
            message = $"\"{file.DisplayName}\" will be deleted from the downloads folder. This cannot be undone.";
            confirmText = "Delete";
        }

        if (!await SparkyDialogs.ConfirmAsync(title, message, confirmText, danger: true, owner: TopLevel.GetTopLevel(this) as Window))
            return;

        try
        {
            // The file first: if it cannot be deleted (in use by another program), nothing else has been touched
            SketchfabLibrary.Delete(file.Path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus("Could not delete the file: " + ex.Message, error: true);
            return;
        }

        // The project may have changed while the dialog was open: look again
        assets = FindAssets(file.Path);
        if (assets.Count > 0)
        {
            global::SparkyEdit.TimelinePanel.Features.AssetUsage.RemoveClips(assets);
            SparkyEdit.AssetPanel.Core.Instance.Delete(assets); // the asset panel removes the cards, the badges here follow
        }

        RefreshLibrary();
    }

    /// <summary>The 3D assets of the project that were imported from this downloaded file.</summary>
    private static List<SparkyEdit.AssetPanel.ModelAsset> FindAssets(string file)
    {
        List<SparkyEdit.AssetPanel.ModelAsset> found = [];
        string? full = FullPath(file);
        if (full == null)
            return found;

        foreach (SparkyEdit.AssetPanel.ModelAsset model in SparkyEdit.AssetPanel.Core.Instance.GetProjectItems().Models)
        {
            if (string.Equals(FullPath(model.SourcePath), full, StringComparison.OrdinalIgnoreCase))
                found.Add(model);
        }

        return found;
    }

    // =========================================================================
    // FOLDER + TOKEN
    // =========================================================================

    private void OpenFolder()
    {
        try
        {
            string root = SketchfabLibrary.Root;
            Directory.CreateDirectory(root);
            Process.Start(new ProcessStartInfo { FileName = root, UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            SetStatus("Could not open the folder: " + ex.Message, error: true);
        }
    }

    private void RevealInExplorer(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"/select,\"{path}\"", UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            SetStatus("Could not open Explorer: " + ex.Message, error: true);
        }
    }

    private static void OpenUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps)
            return;

        try
        {
            Process.Start(new ProcessStartInfo { FileName = uri.AbsoluteUri, UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Debug.WriteLine($"[Sketchfab] Could not open '{url}': {ex.Message}");
        }
    }

    // =========================================================================
    // SMALL HELPERS
    // =========================================================================

    /// <summary>Keeps the Fluent combo box (and its drop-down list) on the editor's dark palette instead of the default light-grey one.</summary>
    private static ComboBox StyleComboBox(ComboBox box)
    {
        box.Background = ThemeColors.Neutral[3];
        box.Foreground = ThemeColors.Neutral[14];
        box.BorderBrush = ThemeColors.Neutral[5];
        box.BorderThickness = new Thickness(1);
        box.CornerRadius = new CornerRadius(4);

        // The Fluent template swaps these in on hover / press / focus and for the drop-down
        foreach (string key in new[] { "ComboBoxBackground", "ComboBoxBackgroundPointerOver", "ComboBoxBackgroundPressed", "ComboBoxBackgroundFocused", "ComboBoxBackgroundUnfocused" })
            box.Resources[key] = ThemeColors.Neutral[3];
        box.Resources["ComboBoxBorderBrush"] = ThemeColors.Neutral[5];
        box.Resources["ComboBoxBorderBrushPointerOver"] = ThemeColors.Neutral[7];
        box.Resources["ComboBoxBorderBrushPressed"] = ThemeColors.Neutral[7];
        box.Resources["ComboBoxBorderBrushFocused"] = ThemeColors.Primary[8];
        box.Resources["ComboBoxDropDownBackground"] = ThemeColors.Neutral[2];
        box.Resources["ComboBoxDropDownBorderBrush"] = ThemeColors.Neutral[5];
        box.Resources["ComboBoxItemBackgroundPointerOver"] = ThemeColors.Neutral[5];
        box.Resources["ComboBoxItemBackgroundPressed"] = ThemeColors.Neutral[5];
        box.Resources["ComboBoxItemBackgroundSelected"] = ThemeColors.Neutral[4];
        box.Resources["ComboBoxItemBackgroundSelectedPointerOver"] = ThemeColors.Neutral[5];
        box.Resources["ComboBoxItemBackgroundSelectedPressed"] = ThemeColors.Neutral[5];
        return box;
    }

    /// <summary>Hand cursor over a control that can be clicked (an arrow again while it is disabled).</summary>
    private static T UsePointer<T>(T control) where T : InputElement
    {
        void Update() => control.Cursor = control.IsEnabled ? new Avalonia.Input.Cursor(StandardCursorType.Hand) : null;
        Update();
        control.PropertyChanged += (_, e) =>
        {
            if (e.Property == InputElement.IsEnabledProperty)
                Update();
        };
        return control;
    }

    private static Button MakeButton(string text, Action click, bool accent = false, IconDrawAction? icon = null, bool iconOnly = false)
    {
        var button = new Button
        {
            FontSize = 11,
            Padding = iconOnly ? new Thickness(8, 6) : new Thickness(12, 6),
            VerticalAlignment = VerticalAlignment.Center,
            Background = accent ? ThemeColors.Primary[8] : ThemeColors.Neutral[5],
            Foreground = ThemeColors.Neutral[15],
        };
        SetContent(button, icon, text, iconOnly);
        button.Click += (_, _) => click();
        return UsePointer(button);
    }

    /// <summary>Puts an icon (optional) and a label on a button. Icon-only buttons keep the label as their tooltip.</summary>
    private static void SetContent(Button button, IconDrawAction? icon, string text, bool iconOnly = false)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        if (icon != null)
            panel.Children.Add(new IconView(icon, 14) { IconColor = ThemeColors.Neutral[15], VerticalAlignment = VerticalAlignment.Center });
        if (!iconOnly || icon == null)
            panel.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });

        button.Content = panel;
        ToolTip.SetTip(button, iconOnly ? text : null);
    }

    private static Button MakeTab(string text, IconDrawAction icon, Action click)
    {
        var button = new Button
        {
            FontSize = 12,
            Padding = new Thickness(14, 6),
            Background = Brushes.Transparent,
            Foreground = ThemeColors.Neutral[14],
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 7,
                Children =
                {
                    new IconView(icon, 14) { IconColor = ThemeColors.Neutral[13], VerticalAlignment = VerticalAlignment.Center },
                    new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center },
                },
            },
        };
        button.Click += (_, _) => click();
        return UsePointer(button);
    }

    private static string FormatCount(int n) => n switch
    {
        >= 1_000_000 => (n / 1_000_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "M",
        >= 1_000 => (n / 1_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "k",
        _ => n.ToString(CultureInfo.InvariantCulture),
    };

    private static string FormatBytes(long bytes) => bytes switch
    {
        >= 1L << 30 => (bytes / (double)(1L << 30)).ToString("0.0", CultureInfo.InvariantCulture) + " GB",
        >= 1L << 20 => (bytes / (double)(1L << 20)).ToString("0.0", CultureInfo.InvariantCulture) + " MB",
        >= 1L << 10 => (bytes / (double)(1L << 10)).ToString("0", CultureInfo.InvariantCulture) + " KB",
        _ => bytes + " B",
    };
}
