namespace SparkyEdit.WebImagesPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using SparkyEdit.AssetPanel;
using SparkyEdit.Features;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Features;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetCore = SparkyEdit.AssetPanel.Core;

/// <summary>
/// Dockable Web Images panel with two tabs (Bing and DuckDuckGo), transparent PNG / type filters,
/// lazy-loaded thumbnails, pagination, and direct drag-and-drop onto the timeline.
/// </summary>
public sealed class WebImagesPanelControl : Grid
{
    private const double DragThresholdPx = 6.0;

    private static readonly WebImageFilter[] FilterValues =
    [
        WebImageFilter.All,
        WebImageFilter.TransparentPng,
        WebImageFilter.Photo,
        WebImageFilter.Clipart,
    ];

    private static readonly string[] FilterLabels =
    [
        "All",
        "Transparent PNG",
        "Photo",
        "Clipart",
    ];

    private sealed class TabState
    {
        public readonly List<WebImageResult> Items = new();
        public readonly HashSet<string> SeenUrls = new(StringComparer.OrdinalIgnoreCase);
        public string? NextToken;
        public bool HasMore;
        public string LastQuery = string.Empty;
        public WebImageFilter LastFilter = WebImageFilter.All;
        public double ScrollOffset;
        public string StatusText = "Search Bing, DuckDuckGo, or GIFs and drag onto the timeline.";
        public bool HasError;
    }

    private readonly Dictionary<WebImageProvider, TabState> _tabs = new()
    {
        [WebImageProvider.Bing] = new TabState(),
        [WebImageProvider.DuckDuckGo] = new TabState(),
        [WebImageProvider.Gifs] = new TabState(),
    };

    private WebImageProvider _activeProvider = WebImageProvider.Bing;
    private readonly Button _bingTabBtn;
    private readonly Button _ddgTabBtn;
    private readonly Button _gifsTabBtn;
    private readonly Border _bingUnderline;
    private readonly Border _ddgUnderline;
    private readonly Border _gifsUnderline;

    private readonly TextBox _query;
    private readonly Button _searchBtn;
    private readonly ComboBox _filterBox;
    private readonly TextBlock _status;
    private readonly Button _retryBtn;
    private readonly ScrollViewer _scroll;
    private readonly FillWrapPanel _grid;
    private readonly Button _loadMoreBtn;

    private readonly DispatcherTimer _debounce;
    private readonly DispatcherTimer _animTimer;
    private CancellationTokenSource _searchCts = new();
    private CancellationTokenSource _cardsCts = new();
    private bool _loading;
    private bool _downloading;

    public WebImagesPanelControl()
    {
        Background = ThemeColors.Neutral[0];

        // ---- Provider tab strip (Bing | DuckDuckGo | GIFs) ----
        (_bingTabBtn, _bingUnderline) = MakeTabButton("Bing", () => SwitchProvider(WebImageProvider.Bing));
        (_ddgTabBtn, _ddgUnderline) = MakeTabButton("DuckDuckGo", () => SwitchProvider(WebImageProvider.DuckDuckGo));
        (_gifsTabBtn, _gifsUnderline) = MakeTabButton("GIFs", () => SwitchProvider(WebImageProvider.Gifs));

        var tabStrip = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*,*"),
            Background = ThemeColors.Neutral[1],
            Height = 34,
        };
        tabStrip.Children.Add(WrapTab(_bingTabBtn, _bingUnderline, 0));
        tabStrip.Children.Add(WrapTab(_ddgTabBtn, _ddgUnderline, 1));
        tabStrip.Children.Add(WrapTab(_gifsTabBtn, _gifsUnderline, 2));

        var tabDivider = new Border
        {
            Height = 1,
            Background = ThemeColors.Neutral[4],
        };

        // ---- Search & filter controls ----
        _query = PanelTextBox.Create("Search images (e.g. spongebob)…", 30);
        _query.FontSize = 12;
        _query.Padding = new Thickness(10, 0);
        _query.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                _debounce.Stop();
                _ = StartSearchAsync(reset: true);
                e.Handled = true;
            }
        };

        _searchBtn = MakeActionButton("Search", () =>
        {
            _debounce.Stop();
            _ = StartSearchAsync(reset: true);
        }, accent: true);
        _searchBtn.Height = 30;
        _searchBtn.Padding = new Thickness(12, 0);

        var searchRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 6,
        };
        searchRow.Children.Add(_query);
        SetColumn(_searchBtn, 1);
        searchRow.Children.Add(_searchBtn);

        _filterBox = new ComboBox
        {
            ItemsSource = FilterLabels,
            SelectedIndex = 0,
            FontSize = 11,
            Height = 28,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Background = ThemeColors.Neutral[2],
            Foreground = ThemeColors.Neutral[16],
            BorderBrush = ThemeColors.Neutral[5],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
        };
        _filterBox.SelectionChanged += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(_query.Text))
                _ = StartSearchAsync(reset: true);
        };

        _status = new TextBlock
        {
            FontSize = 11,
            Foreground = ThemeColors.Neutral[10],
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        _retryBtn = MakeActionButton("Retry", () => _ = StartSearchAsync(reset: true), accent: false);
        _retryBtn.IsVisible = false;
        _retryBtn.Height = 22;
        _retryBtn.Padding = new Thickness(8, 0);
        _retryBtn.FontSize = 10;

        var statusRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 8,
        };
        statusRow.Children.Add(_status);
        SetColumn(_retryBtn, 1);
        statusRow.Children.Add(_retryBtn);

        var header = new StackPanel
        {
            Spacing = 7,
            Margin = new Thickness(10, 8, 10, 6),
            Children = { searchRow, _filterBox, statusRow },
        };

        // ---- Results grid ----
        _grid = new FillWrapPanel { MinItemWidth = 148, Spacing = 8 };

        _loadMoreBtn = MakeActionButton("Load more", () => _ = StartSearchAsync(reset: false), accent: false);
        _loadMoreBtn.HorizontalAlignment = HorizontalAlignment.Center;
        _loadMoreBtn.Margin = new Thickness(0, 10, 0, 6);
        _loadMoreBtn.Padding = new Thickness(18, 6);
        _loadMoreBtn.IsVisible = false;

        var scrollContent = new StackPanel
        {
            Margin = new Thickness(10, 4, 10, 10),
            Spacing = 4,
            Children = { _grid, _loadMoreBtn },
        };

        _scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = scrollContent,
        };
        _scroll.ScrollChanged += (_, _) =>
        {
            TabState state = _tabs[_activeProvider];
            state.ScrollOffset = _scroll.Offset.Y;
            if (!_loading && state.HasMore && _scroll.Extent.Height > 0 &&
                _scroll.Offset.Y + _scroll.Viewport.Height >= _scroll.Extent.Height - 260)
            {
                _ = StartSearchAsync(reset: false);
            }
        };

        RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*");
        Children.Add(tabStrip);
        SetRow(tabDivider, 1);
        Children.Add(tabDivider);
        SetRow(header, 2);
        Children.Add(header);
        SetRow(_scroll, 3);
        Children.Add(_scroll);

        _debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _debounce.Tick += (_, _) =>
        {
            _debounce.Stop();
            if (!string.IsNullOrWhiteSpace(_query.Text))
                _ = StartSearchAsync(reset: true);
        };
        _query.TextChanged += (_, _) =>
        {
            _debounce.Stop();
            if (!string.IsNullOrWhiteSpace(_query.Text))
                _debounce.Start();
        };

        _animTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _animTimer.Tick += (_, _) =>
        {
            if (!IsVisible || TopLevel.GetTopLevel(this) == null)
                return;
            long nowMs = Environment.TickCount64;
            bool anyAnimated = false;
            foreach (Control child in _grid.Children)
            {
                if (child is WebImageCard card && card.TickAnimation(nowMs))
                    anyAnimated = true;
            }
            if (!anyAnimated)
                _animTimer.Stop();
        };
        AttachedToVisualTree += (_, _) => EnsureAnimTimer();
        DetachedFromVisualTree += (_, _) => _animTimer.Stop();

        UpdateTabVisuals();
        RenderActiveTab();
    }

    private void EnsureAnimTimer()
    {
        if (_animTimer.IsEnabled)
            return;
        foreach (Control child in _grid.Children)
        {
            if (child is WebImageCard { HasAnimation: true })
            {
                _animTimer.Start();
                return;
            }
        }
    }

    private WebImageFilter SelectedFilter
    {
        get
        {
            int idx = _filterBox.SelectedIndex;
            return idx >= 0 && idx < FilterValues.Length ? FilterValues[idx] : WebImageFilter.All;
        }
    }

    private void SwitchProvider(WebImageProvider provider)
    {
        if (_activeProvider == provider)
            return;

        _tabs[_activeProvider].ScrollOffset = _scroll.Offset.Y;
        _activeProvider = provider;
        UpdateTabVisuals();
        RenderActiveTab();

        string q = (_query.Text ?? string.Empty).Trim();
        TabState state = _tabs[_activeProvider];
        if (q.Length > 0 && (!string.Equals(state.LastQuery, q, StringComparison.OrdinalIgnoreCase) || state.LastFilter != SelectedFilter))
        {
            _debounce.Stop();
            _ = StartSearchAsync(reset: true);
        }
    }

    private void UpdateTabVisuals()
    {
        bool bingActive = _activeProvider == WebImageProvider.Bing;
        _bingTabBtn.Foreground = bingActive ? ThemeColors.Neutral[18] : ThemeColors.Neutral[10];
        _bingTabBtn.FontWeight = bingActive ? FontWeight.SemiBold : FontWeight.Normal;
        _bingUnderline.IsVisible = bingActive;

        bool ddgActive = _activeProvider == WebImageProvider.DuckDuckGo;
        _ddgTabBtn.Foreground = ddgActive ? ThemeColors.Neutral[18] : ThemeColors.Neutral[10];
        _ddgTabBtn.FontWeight = ddgActive ? FontWeight.SemiBold : FontWeight.Normal;
        _ddgUnderline.IsVisible = ddgActive;

        bool gifsActive = _activeProvider == WebImageProvider.Gifs;
        _gifsTabBtn.Foreground = gifsActive ? ThemeColors.Neutral[18] : ThemeColors.Neutral[10];
        _gifsTabBtn.FontWeight = gifsActive ? FontWeight.SemiBold : FontWeight.Normal;
        _gifsUnderline.IsVisible = gifsActive;
    }

    private void RenderActiveTab()
    {
        _cardsCts.Cancel();
        _cardsCts.Dispose();
        _cardsCts = new CancellationTokenSource();
        CancellationToken ct = _cardsCts.Token;

        TabState state = _tabs[_activeProvider];
        _animTimer.Stop();
        _grid.Children.Clear();
        foreach (WebImageResult item in state.Items)
            _grid.Children.Add(CreateCard(item, ct));
        EnsureAnimTimer();

        _loadMoreBtn.IsVisible = state.HasMore && !_loading;
        SetStatus(state.StatusText, state.HasError);

        Dispatcher.UIThread.Post(() =>
        {
            _scroll.Offset = new Vector(0, state.ScrollOffset);
        }, DispatcherPriority.Background);
    }

    private async Task StartSearchAsync(bool reset)
    {
        WebImageProvider provider = _activeProvider;
        TabState state = _tabs[provider];
        string query = (_query.Text ?? string.Empty).Trim();
        WebImageFilter filter = SelectedFilter;

        if (query.Length == 0)
        {
            state.StatusText = "Enter a search term to find images.";
            state.HasError = false;
            SetStatus(state.StatusText, false);
            return;
        }

        if (!reset && (_loading || !state.HasMore))
            return;

        _searchCts.Cancel();
        _searchCts.Dispose();
        _searchCts = new CancellationTokenSource();
        CancellationToken ct = _searchCts.Token;

        if (reset)
        {
            state.Items.Clear();
            state.SeenUrls.Clear();
            state.NextToken = null;
            state.HasMore = false;
            state.ScrollOffset = 0;
            state.LastQuery = query;
            state.LastFilter = filter;
            if (_activeProvider == provider)
            {
                _cardsCts.Cancel();
                _cardsCts.Dispose();
                _cardsCts = new CancellationTokenSource();
                _grid.Children.Clear();
                _scroll.Offset = Vector.Zero;
            }
        }

        _loading = true;
        _loadMoreBtn.IsVisible = false;
        string providerName = provider switch
        {
            WebImageProvider.Bing => "Bing",
            WebImageProvider.DuckDuckGo => "DuckDuckGo",
            WebImageProvider.Gifs => "GIFs",
            _ => "Web",
        };
        SetStatus(reset ? $"Searching {providerName} for \"{query}\"…" : $"Loading more from {providerName}…", false);

        try
        {
            WebImagePage page = await WebImagesClient.SearchAsync(provider, query, filter, reset ? null : state.NextToken, ct);
            if (ct.IsCancellationRequested)
                return;

            CancellationToken cardCt = _cardsCts.Token;
            int added = 0;
            foreach (WebImageResult item in page.Items)
            {
                if (!state.SeenUrls.Add(item.ImageUrl))
                    continue;
                state.Items.Add(item);
                added++;
                if (_activeProvider == provider)
                    _grid.Children.Add(CreateCard(item, cardCt));
            }

            state.NextToken = page.NextToken;
            state.HasMore = page.HasMore;
            state.HasError = false;
            state.StatusText = state.Items.Count == 0
                ? $"No images found on {providerName} for \"{query}\"."
                : $"{state.Items.Count} images from {providerName} — drag onto timeline or double-click.";

            if (_activeProvider == provider)
            {
                SetStatus(state.StatusText, false);
                _loadMoreBtn.IsVisible = state.HasMore;
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer search or tab switch.
        }
        catch (Exception ex)
        {
            state.HasError = true;
            state.StatusText = $"{providerName} search failed: {ex.Message}";
            if (_activeProvider == provider)
                SetStatus(state.StatusText, true);
        }
        finally
        {
            _loading = false;
            if (_activeProvider == provider)
                _loadMoreBtn.IsVisible = state.HasMore;
        }
    }

    private Control CreateCard(WebImageResult item, CancellationToken ct)
    {
        var card = new WebImageCard(
            item,
            ct,
            onPlace: () => _ = PlaceAsync(item, null, null),
            onImportOnly: () => _ = ImportOnlyAsync(item),
            onDragStart: e => BeginCardDrag(item, e),
            onAnimationReady: EnsureAnimTimer);
        return card;
    }

    private async void BeginCardDrag(WebImageResult item, PointerPressedEventArgs e)
    {
        WebImageDrag.Begin(item, PlaceAsync);
        try
        {
            await DragDrop.DoDragDropAsync(e, WebImageDrag.CreateTransfer(), DragDropEffects.Copy);
        }
        finally
        {
            WebImageDrag.End();
        }
    }

    private async Task PlaceAsync(WebImageResult item, int? frame, int? track)
    {
        if (_downloading)
            return;
        _downloading = true;
        try
        {
            SetStatus($"Downloading \"{item.Title}\"…", false);
            string localPath = await WebImagesClient.DownloadToProjectAsync(item, CancellationToken.None);
            Asset? asset = await ImportOrFindAssetAsync(localPath);
            if (asset == null)
            {
                SetStatus($"Downloaded, but failed to import \"{item.Title}\".", true);
                return;
            }

            if (frame.HasValue && track.HasValue)
                AssetPlacement.PlaceAt([asset], frame.Value, track.Value);
            else
                AssetPlacement.PlaceAtPlayhead([asset]);

            SetStatus($"Added \"{asset.Name}\" to timeline.", false);
        }
        catch (Exception ex)
        {
            SetStatus($"Could not add image: {ex.Message}", true);
        }
        finally
        {
            _downloading = false;
        }
    }

    private async Task ImportOnlyAsync(WebImageResult item)
    {
        if (_downloading)
            return;
        _downloading = true;
        try
        {
            SetStatus($"Downloading \"{item.Title}\" to Assets…", false);
            string localPath = await WebImagesClient.DownloadToProjectAsync(item, CancellationToken.None);
            Asset? asset = await ImportOrFindAssetAsync(localPath);
            if (asset == null)
            {
                SetStatus($"Downloaded, but failed to import \"{item.Title}\".", true);
                return;
            }

            SetStatus($"Saved \"{asset.Name}\" to project Assets.", false);
        }
        catch (Exception ex)
        {
            SetStatus($"Download failed: {ex.Message}", true);
        }
        finally
        {
            _downloading = false;
        }
    }

    private static async Task<Asset?> ImportOrFindAssetAsync(string localPath)
    {
        string full = Path.GetFullPath(localPath);
        Asset? FindExisting()
        {
            var items = AssetCore.Instance.GetProjectItems();
            return (Asset?)items.Videos.FirstOrDefault(a => string.Equals(a.SourcePath, full, StringComparison.OrdinalIgnoreCase))
                ?? items.Images.FirstOrDefault(a => string.Equals(a.SourcePath, full, StringComparison.OrdinalIgnoreCase));
        }

        Asset? existing = FindExisting();
        if (existing != null)
            return existing;

        AssetsResult result = await AssetCore.Instance.LoadMediaAsync([full]);
        return (Asset?)result.Videos.FirstOrDefault()
            ?? result.Images.FirstOrDefault()
            ?? FindExisting();
    }

    private void SetStatus(string text, bool isError)
    {
        _status.Text = text;
        _status.Foreground = isError ? new SolidColorBrush(Color.FromRgb(235, 95, 95)) : ThemeColors.Neutral[10];
        _retryBtn.IsVisible = isError && !string.IsNullOrWhiteSpace(_query.Text);
    }

    private static (Button Button, Border Underline) MakeTabButton(string label, Action onClick)
    {
        var btn = new Button
        {
            Content = label,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            FontSize = 12,
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        btn.Click += (_, _) => onClick();

        var underline = new Border
        {
            Height = 2,
            Background = ThemeColors.Primary[8],
            VerticalAlignment = VerticalAlignment.Bottom,
            IsVisible = false,
        };
        return (btn, underline);
    }

    private static Grid WrapTab(Button btn, Border underline, int col)
    {
        var g = new Grid();
        g.Children.Add(btn);
        g.Children.Add(underline);
        SetColumn(g, col);
        return g;
    }

    private static Button MakeActionButton(string label, Action onClick, bool accent)
    {
        var btn = new Button
        {
            Content = label,
            FontSize = 11,
            Background = accent ? ThemeColors.Primary[8] : ThemeColors.Neutral[3],
            Foreground = accent ? ThemeColors.OnStrong : ThemeColors.Neutral[16],
            BorderBrush = accent ? ThemeColors.Primary[8] : ThemeColors.Neutral[5],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private sealed class WebImageCard : Border
    {
        private readonly Image _preview;
        private readonly StackPanel _overlayActions;
        private readonly Action _onAnimationReady;
        private AnimatedGifData? _animation;
        private int _frameIndex;
        private long _lastFrameMs;
        private Point? _pressPos;
        private PointerPressedEventArgs? _pressArgs;
        private bool _dragStarted;

        public bool HasAnimation => _animation != null && _animation.Frames.Count > 1;

        public bool TickAnimation(long nowMs)
        {
            AnimatedGifData? anim = _animation;
            if (anim == null || anim.Frames.Count <= 1)
                return false;

            int delay = anim.DelaysMs[_frameIndex];
            if (nowMs - _lastFrameMs >= delay)
            {
                _frameIndex = (_frameIndex + 1) % anim.Frames.Count;
                _lastFrameMs = nowMs;
                _preview.Source = anim.Frames[_frameIndex];
            }
            return true;
        }

        public WebImageCard(
            WebImageResult item,
            CancellationToken ct,
            Action onPlace,
            Action onImportOnly,
            Action<PointerPressedEventArgs> onDragStart,
            Action onAnimationReady)
        {
            _onAnimationReady = onAnimationReady;
            Background = ThemeColors.Neutral[2];
            BorderBrush = ThemeColors.Neutral[4];
            BorderThickness = new Thickness(1);
            CornerRadius = new CornerRadius(6);
            ClipToBounds = true;
            Cursor = new Cursor(StandardCursorType.Hand);

            string dims = item.Width > 0 && item.Height > 0 ? $"{item.Width}×{item.Height}" : string.Empty;
            string providerLabel = item.Provider switch
            {
                WebImageProvider.Bing => "Bing",
                WebImageProvider.DuckDuckGo => "DuckDuckGo",
                WebImageProvider.Gifs => "GIFs (GIPHY)",
                _ => "Web",
            };
            string tip = string.IsNullOrEmpty(dims)
                ? $"{item.Title}\n{providerLabel}\nDrag onto the timeline or double-click to add at playhead."
                : $"{item.Title}\n{dims} • {providerLabel}\nDrag onto the timeline or double-click to add at playhead.";
            ToolTip.SetTip(this, tip);

            _preview = new Image
            {
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var previewBox = new Border
            {
                Height = 112,
                Background = CreateCheckerBrush(),
                Child = _preview,
            };

            var addBtn = MakeMiniOverlayButton("+", "Place at playhead", onPlace);
            var saveBtn = MakeMiniOverlayButton("↓", "Import to Assets only", onImportOnly);
            _overlayActions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 4, 4, 0),
                IsVisible = false,
                Children = { saveBtn, addBtn },
            };

            var imageLayer = new Grid();
            imageLayer.Children.Add(previewBox);
            if (item.IsAnimated)
            {
                var gifBadge = new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(205, 18, 20, 24)),
                    CornerRadius = new CornerRadius(3),
                    Padding = new Thickness(4, 1),
                    Margin = new Thickness(4, 4, 0, 0),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Top,
                    Child = new TextBlock
                    {
                        Text = "GIF",
                        FontSize = 9,
                        FontWeight = FontWeight.Bold,
                        Foreground = Brushes.White,
                    },
                };
                imageLayer.Children.Add(gifBadge);
            }
            imageLayer.Children.Add(_overlayActions);

            var titleText = new TextBlock
            {
                Text = item.Title,
                FontSize = 10,
                Foreground = ThemeColors.Neutral[15],
                TextTrimming = TextTrimming.CharacterEllipsis,
            };

            var captionRow = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                ColumnSpacing = 4,
                Margin = new Thickness(6, 4, 6, 5),
            };
            captionRow.Children.Add(titleText);

            if (!string.IsNullOrEmpty(dims))
            {
                var dimBadge = new TextBlock
                {
                    Text = dims,
                    FontSize = 9,
                    Foreground = ThemeColors.Neutral[10],
                    VerticalAlignment = VerticalAlignment.Center,
                };
                SetColumn(dimBadge, 1);
                captionRow.Children.Add(dimBadge);
            }

            var root = new StackPanel();
            root.Children.Add(imageLayer);
            root.Children.Add(captionRow);
            Child = root;

            PointerEntered += (_, _) =>
            {
                BorderBrush = ThemeColors.Primary[8];
                _overlayActions.IsVisible = true;
            };
            PointerExited += (_, _) =>
            {
                BorderBrush = ThemeColors.Neutral[4];
                _overlayActions.IsVisible = false;
            };
            DoubleTapped += (_, e) =>
            {
                if (e.Source is Button)
                    return;
                onPlace();
                e.Handled = true;
            };
            PointerPressed += (_, e) =>
            {
                if (e.Source is Button)
                    return;
                if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                {
                    _pressPos = e.GetPosition(this);
                    _pressArgs = e;
                    _dragStarted = false;
                }
            };
            PointerMoved += (_, e) =>
            {
                if (_pressPos is not Point start || _pressArgs == null || _dragStarted)
                    return;
                if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                {
                    _pressPos = null;
                    _pressArgs = null;
                    return;
                }
                Point cur = e.GetPosition(this);
                if (Math.Abs(cur.X - start.X) >= DragThresholdPx || Math.Abs(cur.Y - start.Y) >= DragThresholdPx)
                {
                    _dragStarted = true;
                    PointerPressedEventArgs startArgs = _pressArgs;
                    _pressPos = null;
                    _pressArgs = null;
                    onDragStart(startArgs);
                }
            };
            PointerReleased += (_, _) =>
            {
                _pressPos = null;
                _pressArgs = null;
                _dragStarted = false;
            };

            _ = LoadPreviewAsync(item, ct);
        }

        private async Task LoadPreviewAsync(WebImageResult item, CancellationToken ct)
        {
            Bitmap? bmp = await WebImagesClient.LoadThumbnailAsync(item.ThumbnailUrl, ct);
            if (bmp != null && !ct.IsCancellationRequested && _animation == null)
                _preview.Source = bmp;

            if (item.IsAnimated && !string.IsNullOrWhiteSpace(item.AnimatedPreviewUrl) && !ct.IsCancellationRequested)
            {
                AnimatedGifData? anim = await WebImagesClient.LoadAnimatedPreviewAsync(item.AnimatedPreviewUrl, ct);
                if (anim != null && anim.Frames.Count > 1 && !ct.IsCancellationRequested)
                {
                    _animation = anim;
                    _frameIndex = 0;
                    _lastFrameMs = Environment.TickCount64;
                    _preview.Source = anim.Frames[0];
                    _onAnimationReady();
                }
            }
        }

        private static Button MakeMiniOverlayButton(string glyph, string tip, Action onClick)
        {
            var btn = new Button
            {
                Content = glyph,
                Width = 22,
                Height = 22,
                Padding = new Thickness(0),
                FontSize = 12,
                FontWeight = FontWeight.Bold,
                Background = new SolidColorBrush(Color.FromArgb(205, 22, 24, 28)),
                Foreground = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromArgb(120, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Cursor = new Cursor(StandardCursorType.Hand),
            };
            ToolTip.SetTip(btn, tip);
            btn.Click += (_, e) =>
            {
                onClick();
                e.Handled = true;
            };
            return btn;
        }

        private static IBrush CreateCheckerBrush()
        {
            var group = new DrawingGroup();
            group.Children.Add(new GeometryDrawing
            {
                Brush = new SolidColorBrush(Color.FromRgb(28, 30, 34)),
                Geometry = new RectangleGeometry(new Rect(0, 0, 16, 16)),
            });
            var light = new SolidColorBrush(Color.FromRgb(38, 41, 46));
            group.Children.Add(new GeometryDrawing
            {
                Brush = light,
                Geometry = new RectangleGeometry(new Rect(0, 0, 8, 8)),
            });
            group.Children.Add(new GeometryDrawing
            {
                Brush = light,
                Geometry = new RectangleGeometry(new Rect(8, 8, 8, 8)),
            });
            return new DrawingBrush(group)
            {
                TileMode = TileMode.Tile,
                SourceRect = new RelativeRect(0, 0, 16, 16, RelativeUnit.Absolute),
                DestinationRect = new RelativeRect(0, 0, 16, 16, RelativeUnit.Absolute),
            };
        }
    }
}
