namespace SparkyEdit.FontsPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using SkiaSharp;
using SparkyEdit.Features;
using SparkyEdit.Themes;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// The Fonts panel (a tab of <c>ToolPanels</c>): a search box, a category filter, an "installed only" switch and a wrapping grid of cards. Each card draws the family
/// name in the family's own letters (from a small preview file, loaded only for the cards that are made) and has an Install / Remove button.
/// Cards are added 36 at a time as the list is scrolled, so the 1,500+ families never all load at once.
/// </summary>
public sealed class FontsPanelControl : Grid
{
    private const int PageSize = 36;
    private const int MaxPreviews = 300;
    private const int PreviewWidth = 320;
    private const int PreviewHeight = 64;

    private static readonly string[] Categories = ["All categories", "sans-serif", "serif", "display", "handwriting", "monospace"];
    private static readonly ConcurrentDictionary<string, Task<Bitmap?>> Previews = new();
    private static readonly SemaphoreSlim PreviewSlots = new(4);

    private readonly TextBox _query;
    private readonly ComboBox _category;
    private readonly CheckBox _installedOnly;
    private readonly TextBlock _status;
    private readonly ScrollViewer _scroll;
    private readonly FillWrapPanel _grid;
    private readonly Border _restartBanner;
    private readonly Button _retry;

    private readonly Dictionary<string, FontCard> _cards = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _debounce;

    private IReadOnlyList<FontEntry> _catalog = Array.Empty<FontEntry>();
    private List<FontEntry> _filtered = new();
    private HashSet<string> _installed = new(StringComparer.OrdinalIgnoreCase);
    private int _shown;
    private CancellationTokenSource _cardsCts = new();

    /// <summary>The one panel of the editor (set when it is made); the MCP server uses it to show a search.</summary>
    public static FontsPanelControl? Current { get; private set; }

    private bool _started;

    public FontsPanelControl()
    {
        Current = this;
        Background = ThemeColors.Neutral[0];

        _query = SparkyEdit.AssetPanel.PanelTextBox.Create("Search fonts…", 30);
        _query.FontSize = 12;
        _query.Padding = new Thickness(10, 0);

        _category = StyleComboBox(new ComboBox { ItemsSource = Categories, SelectedIndex = 0, FontSize = 11, MinWidth = 140, Height = 30, VerticalAlignment = VerticalAlignment.Center });
        _installedOnly = new CheckBox { Content = "Installed only", FontSize = 11, VerticalAlignment = VerticalAlignment.Center };

        _status = new TextBlock
        {
            FontSize = 11,
            Foreground = ThemeColors.Neutral[10],
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 12, 0),
        };

        _retry = MakeButton("Try again", () => _ = LoadCatalogAsync(), accent: true);
        _retry.IsVisible = false;

        _category.HorizontalAlignment = HorizontalAlignment.Stretch;
        var filterRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10 };
        filterRow.Children.Add(_category);
        Grid.SetColumn(_installedOnly, 1);
        filterRow.Children.Add(_installedOnly);

        var statusRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { _status, _retry } };
        var header = new StackPanel { Spacing = 8, Margin = new Thickness(12, 10, 12, 6), Children = { _query, filterRow, statusRow } };

        _grid = new FillWrapPanel { MinItemWidth = 300, Spacing = 8 };
        _scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = new Border { Padding = new Thickness(12, 4, 12, 12), Child = _grid },
        };
        _scroll.ScrollChanged += (_, _) => ShowMoreIfNeeded();

        _restartBanner = new Border
        {
            Background = ThemeColors.Neutral[2],
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(16, 8),
            IsVisible = false,
            Child = new TextBlock
            {
                Text = "Installed fonts show up in the Text tool after SparkyEdit is restarted.",
                FontSize = 11,
                Foreground = ThemeColors.Neutral[14],
                TextWrapping = TextWrapping.Wrap,
            },
        };

        var footer = new Border
        {
            Background = ThemeColors.Neutral[1],
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(16, 6),
            Child = new TextBlock
            {
                Text = "Google Fonts (open licenses). Installed for this Windows user only.",
                FontSize = 10,
                Foreground = ThemeColors.Neutral[9],
                TextTrimming = TextTrimming.CharacterEllipsis,
            },
        };

        RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto");
        Children.Add(header);
        SetRow(_scroll, 1);
        Children.Add(_scroll);
        SetRow(_restartBanner, 2);
        Children.Add(_restartBanner);
        SetRow(footer, 3);
        Children.Add(footer);

        // Typing waits a moment so the list is not rebuilt on every key
        _debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _debounce.Tick += (_, _) =>
        {
            _debounce.Stop();
            ApplyFilter();
        };
        _query.TextChanged += (_, _) =>
        {
            _debounce.Stop();
            _debounce.Start();
        };
        _category.SelectionChanged += (_, _) => ApplyFilter();
        _installedOnly.IsCheckedChanged += (_, _) => ApplyFilter();

        // The tab host keeps every panel alive and only switches visibility: the list is fetched the first time the tab is shown, not at startup
        FontsDownloads.Instance.Changed += OnJobChanged;
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty && IsVisible && !_started)
            {
                _started = true;
                _ = LoadCatalogAsync();
            }
        };

        if (!FontsInstaller.IsSupported)
        {
            _status.Text = "Installing fonts is only available on Windows.";
        }
    }

    // =========================================================================
    // SHOWN BY OTHERS (the MCP server)
    // =========================================================================

    /// <summary>Fills the search box and the category filter (a category that is not in the list is ignored). The panel loads its list by itself once it is visible.</summary>
    public void ShowSearch(string? query, string? category)
    {
        _query.Text = query ?? string.Empty;

        int index = category == null ? 0 : Array.FindIndex(Categories, c => c.Equals(category, StringComparison.OrdinalIgnoreCase));
        _category.SelectedIndex = Math.Max(0, index);
        _debounce.Stop(); // the changes above each asked for a refresh; one is enough
        ApplyFilter();
    }

    // =========================================================================
    // LIST
    // =========================================================================

    private async Task LoadCatalogAsync()
    {
        _retry.IsVisible = false;
        _status.Text = "Loading the font list…";
        try
        {
            _installed = await Task.Run(FontsInstaller.InstalledIds);
            _catalog = await FontsClient.Instance.GetCatalogAsync(CancellationToken.None);
            ApplyFilter();
        }
        catch (Exception ex)
        {
            _status.Text = ex is FontsException ? ex.Message : "Could not load the font list: " + ex.Message;
            _retry.IsVisible = true;
        }
    }

    private void ApplyFilter()
    {
        string text = (_query.Text ?? string.Empty).Trim();
        int category = _category.SelectedIndex;
        string? categoryName = category > 0 ? Categories[category] : null;
        bool installedOnly = _installedOnly.IsChecked == true;

        _filtered = _catalog
            .Where(f => text.Length == 0 || f.Family.Contains(text, StringComparison.OrdinalIgnoreCase))
            .Where(f => categoryName == null || f.Category.Equals(categoryName, StringComparison.OrdinalIgnoreCase))
            .Where(f => !installedOnly || _installed.Contains(f.Id))
            .ToList();

        // Start over: the cards of the old list are dropped together with their pending preview loads
        _cardsCts.Cancel();
        _cardsCts = new CancellationTokenSource();
        _cards.Clear();
        _grid.Children.Clear();
        _shown = 0;
        _scroll.Offset = default;

        _status.Text = _filtered.Count == 0
            ? (_catalog.Count == 0 ? "No fonts." : "No font matches.")
            : $"{_filtered.Count:N0} font{(_filtered.Count == 1 ? string.Empty : "s")}" + (_installed.Count > 0 ? $"  ·  {_installed.Count} installed" : string.Empty);

        AddCards();
        Dispatcher.UIThread.Post(ShowMoreIfNeeded, DispatcherPriority.Background);
    }

    private void AddCards()
    {
        int end = Math.Min(_filtered.Count, _shown + PageSize);
        for (int i = _shown; i < end; i++)
        {
            FontEntry entry = _filtered[i];
            var card = new FontCard(entry, Install, Remove);
            _cards[entry.Id] = card;
            _grid.Children.Add(card);
            card.Refresh(_installed.Contains(entry.Id), FontsDownloads.Instance.Find(entry.Id));
            _ = LoadPreviewAsync(card, _cardsCts.Token);
        }

        _shown = end;
    }

    private void ShowMoreIfNeeded()
    {
        if (_shown >= _filtered.Count)
            return;

        // Near the bottom (or the list does not even fill the window yet): add the next page
        if (_scroll.Extent.Height - (_scroll.Offset.Y + _scroll.Viewport.Height) < 400)
            AddCards();
    }

    // =========================================================================
    // ACTIONS
    // =========================================================================

    private void Install(FontEntry entry)
    {
        if (!FontsInstaller.IsSupported)
        {
            FontsDownloads.Notify(NotificationType.Warning, entry.Family, "Installing fonts is only available on Windows.");
            return;
        }

        FontsDownloads.Instance.Start(entry);
    }

    private void Remove(FontEntry entry) => _ = FontsDownloads.Instance.UninstallAsync(entry);

    private async void OnJobChanged(FontJob? job)
    {
        if (job != null && job.State is DownloadState.Queued or DownloadState.Downloading)
        {
            if (_cards.TryGetValue(job.Entry.Id, out FontCard? busy))
                busy.Refresh(_installed.Contains(job.Entry.Id), job);
            return;
        }

        // Finished, failed, cancelled or removed: read what is really installed
        HashSet<string> installed = await Task.Run(FontsInstaller.InstalledIds);
        _installed = installed;
        if (job is { State: DownloadState.Done })
        {
            _restartBanner.IsVisible = true;
        }

        foreach ((string id, FontCard card) in _cards)
            card.Refresh(_installed.Contains(id), FontsDownloads.Instance.Find(id));

        if (_installedOnly.IsChecked == true && job == null)
            ApplyFilter();
    }

    // =========================================================================
    // PREVIEWS
    // =========================================================================

    private static async Task LoadPreviewAsync(FontCard card, CancellationToken ct)
    {
        try
        {
            if (Previews.Count > MaxPreviews)
                Previews.Clear();

            Task<Bitmap?> task = Previews.GetOrAdd(card.Entry.Id, _ => MakePreviewAsync(card.Entry));
            Bitmap? bitmap = await task;
            if (!ct.IsCancellationRequested)
                card.SetPreview(bitmap);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Previews.TryRemove(card.Entry.Id, out _);
        }
    }

    private static async Task<Bitmap?> MakePreviewAsync(FontEntry entry)
    {
        await PreviewSlots.WaitAsync();
        try
        {
            byte[]? ttf = await FontsClient.Instance.TryGetPreviewAsync(entry.Id, CancellationToken.None);
            if (ttf == null)
                return null;

            SKColor color = new(ThemeColors.Neutral[15].Color.R, ThemeColors.Neutral[15].Color.G, ThemeColors.Neutral[15].Color.B);
            return await Task.Run(() => RenderPreview(ttf, entry.Family, color));
        }
        finally
        {
            PreviewSlots.Release();
        }
    }

    /// <summary>Draws the family name, in the family's own letters, as large as fits on one line.</summary>
    private static WriteableBitmap? RenderPreview(byte[] ttf, string text, SKColor color)
    {
        using SKData data = SKData.CreateCopy(ttf);
        using SKTypeface? typeface = SKTypeface.FromData(data);
        if (typeface == null)
            return null;

        using var font = new SKFont(typeface, 32f) { Edging = SKFontEdging.Antialias, Subpixel = true };
        float width = font.MeasureText(text);
        float available = PreviewWidth - 8f;
        if (width > available && width > 0)
            font.Size = Math.Max(10f, 32f * available / width);

        SKFontMetrics metrics = font.Metrics;
        float baseline = (PreviewHeight - (metrics.Descent - metrics.Ascent)) / 2f - metrics.Ascent;

        var bitmap = new WriteableBitmap(new PixelSize(PreviewWidth, PreviewHeight), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using ILockedFramebuffer fb = bitmap.Lock();
        using SKSurface? surface = SKSurface.Create(new SKImageInfo(PreviewWidth, PreviewHeight, SKColorType.Bgra8888, SKAlphaType.Premul), fb.Address, fb.RowBytes);
        if (surface == null)
            return null;

        SKCanvas canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        using var paint = new SKPaint { IsAntialias = true, Color = color };
        using SKTextBlob? blob = SKTextBlob.Create(text, font);
        if (blob != null)
            canvas.DrawText(blob, 4f, baseline, paint);
        return bitmap;
    }

    // =========================================================================
    // SMALL HELPERS
    // =========================================================================

    private static ComboBox StyleComboBox(ComboBox box)
    {
        box.Background = ThemeColors.Neutral[3];
        box.Foreground = ThemeColors.Neutral[14];
        box.BorderBrush = ThemeColors.Neutral[5];
        box.BorderThickness = new Thickness(1);
        box.CornerRadius = new CornerRadius(4);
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

    internal static Button MakeButton(string text, Action click, bool accent = false)
    {
        var button = new Button
        {
            Content = text,
            FontSize = 11,
            Padding = new Thickness(12, 5),
            VerticalAlignment = VerticalAlignment.Center,
            Background = accent ? ThemeColors.Primary[8] : ThemeColors.Neutral[5],
            Foreground = accent ? ThemeColors.OnStrong : ThemeColors.Neutral[15],
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        button.Click += (_, _) => click();
        return button;
    }

    // =========================================================================
    // CARD
    // =========================================================================

    private sealed class FontCard : Border
    {
        private readonly Image _preview;
        private readonly TextBlock _fallbackName;
        private readonly TextBlock _meta;
        private readonly Button _action;
        private readonly Button _remove;
        private readonly Action<FontEntry> _install;
        private readonly Action<FontEntry> _uninstall;
        private bool _isInstalled;
        private FontJob? _job;

        public FontEntry Entry { get; }

        public FontCard(FontEntry entry, Action<FontEntry> install, Action<FontEntry> uninstall)
        {
            Entry = entry;
            _install = install;
            _uninstall = uninstall;

            Background = ThemeColors.Neutral[2];
            BorderBrush = ThemeColors.Neutral[4];
            BorderThickness = new Thickness(1);
            CornerRadius = new CornerRadius(6);
            Padding = new Thickness(12, 10);

            _preview = new Image { Height = PreviewHeight, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left, IsVisible = false };
            _fallbackName = new TextBlock { Text = entry.Family, FontSize = 20, Foreground = ThemeColors.Neutral[15], Height = PreviewHeight, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            var previewHost = new Grid { Height = PreviewHeight, Children = { _fallbackName, _preview } };

            _meta = new TextBlock
            {
                Text = entry.Family + "  ·  " + entry.Category + (entry.IsVariable ? "  ·  variable" : string.Empty),
                FontSize = 10,
                Foreground = ThemeColors.Neutral[10],
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };

            _action = MakeButton("Install", OnActionClick, accent: true);
            _remove = MakeButton("Remove", () => _uninstall(Entry));
            _remove.IsVisible = false;

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { _remove, _action } };
            var bottom = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8, Margin = new Thickness(0, 8, 0, 0) };
            bottom.Children.Add(_meta);
            Grid.SetColumn(buttons, 1);
            bottom.Children.Add(buttons);

            Child = new StackPanel { Children = { previewHost, bottom } };
            ToolTip.SetTip(this, entry.Family + (entry.License.Length > 0 ? "  (" + entry.License + ")" : string.Empty));
        }

        public void SetPreview(Bitmap? bitmap)
        {
            if (bitmap == null)
                return;

            _preview.Source = bitmap;
            _preview.IsVisible = true;
            _fallbackName.IsVisible = false;
        }

        public void Refresh(bool installed, FontJob? job)
        {
            _isInstalled = installed;
            _job = job;

            bool busy = job is { IsActive: true };
            _remove.IsVisible = installed && !busy;
            _action.IsEnabled = !busy && !installed;
            ToolTip.SetTip(_action, job is { State: DownloadState.Failed } ? job.Error : null);

            _action.Content = busy
                ? (job!.State == DownloadState.Queued ? "Waiting…" : $"Installing {(int)(job.Progress * 100)}%")
                : installed ? "Installed ✓"
                : job is { State: DownloadState.Failed } ? "Try again"
                : "Install";
        }

        private void OnActionClick()
        {
            if (!_isInstalled && _job is not { IsActive: true })
                _install(Entry);
        }
    }
}
