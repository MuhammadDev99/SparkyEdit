namespace SparkyEdit.AssetPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SparkyEdit.Features;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Helpers;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

/// <summary>
/// The asset panel. Layout comes from <c>AssetPanelViewBlueprint</c> (Asset.Panel.View.Blueprint.axaml): we instantiate it,
/// strip the mockup colours and mount the real controls into its named slots (same approach as the timeline panel).
///
/// Phase 1: import through a file picker, grid of cards with live processing progress, search, type filter.
/// Phase 2: selection (click / Ctrl / Shift / Ctrl+A), rename (F2), delete (Del), context menu, drop files from
/// Explorer, "add to timeline" (double-click / Enter / "." / menu) and Reveal in Explorer.
/// </summary>
public sealed partial class AssetPanelControl : UserControl
{
    private enum TypeFilter { All, Video, Audio, Image }
    private enum SortKey { Imported, Name, Type, Duration, Size }

    private readonly AssetPanelViewBlueprint _blueprint;
    private readonly Dictionary<int, AssetCard> _cards = [];
    private readonly HashSet<int> _selected = [];
    private readonly WrapPanel _wrap;
    private readonly TextBlock _empty;
    private readonly TextBox _search;
    private readonly TextBlock _status;
    private readonly Dictionary<TypeFilter, PanelButton> _chips = [];

    private readonly ScrollViewer _scroll;
    private readonly Border _headerHost;
    private readonly Dictionary<SortKey, SortHeader> _headers = [];
    private readonly PanelButton _highlightBtn;
    private readonly PanelButton _gridBtn;
    private readonly PanelButton _listBtn;
    private readonly PanelButton _sortBtn;
    private readonly PanelButton _shapeBtn;

    private TypeFilter _filter = TypeFilter.All;
    private AssetViewMode _viewMode = AssetViewMode.Grid;
    private SortKey _sortKey = SortKey.Imported;
    private bool _sortAscending = true;
    private AssetCard? _anchor;
    private AssetCard? _pendingSelectOnly; // pressed a card of a multi-selection: it becomes the only one if released without dragging

    // Marquee (rubber-band) selection on the empty space of the body
    private readonly Grid _body;
    private readonly Canvas _marqueeLayer;
    private readonly Border _marqueeBox;
    private const double MarqueeThreshold = 4;
    private bool _marqueePending;
    private bool _marqueeActive;
    private Point _marqueeStartContent;   // where it started, in the cards' coordinate space (scrolls with the content)
    private Point _marqueePressScroll;    // where it started, in the viewport's coordinate space (for the drag threshold)
    private Point _marqueeRawPoint;       // pointer in viewport coordinates, not clamped
    private HashSet<int> _marqueeBase = [];
    private IPointer? _marqueePointer;
    private DispatcherTimer? _marqueeTimer;

    /// <summary>Raised when the user wants the selected, ready assets on the timeline (the host decides how).</summary>
    public event Action<IReadOnlyList<Asset>>? PlaceRequested;

    /// <summary>Raised when the user wants a sequence opened in its own timeline tab (double-click, menu).</summary>
    public event Action<SequenceAsset>? OpenSequenceRequested;

    /// <summary>Asked before deleting: true = the asset is used by the timeline and must be kept.</summary>
    /// <summary>Asked before deleting: where (which clips, in which timelines / nested sequences) the assets are used.</summary>
    public Func<IReadOnlyList<Asset>, AssetUsageInfo>? GetAssetUsage { get; set; }

    /// <summary>Called after the user confirmed: deletes the clips that use the assets, in every timeline.</summary>
    public Action<IReadOnlyList<Asset>>? RemoveAssetUsages { get; set; }

    /// <summary>Selected assets that finished processing, in the order they appear in the panel.</summary>
    public IReadOnlyList<Asset> SelectedAssets =>
        [.. SelectedCards().Where(c => c.IsReady).Select(c => c.Asset)];

    public AssetPanelControl()
    {
        Focusable = true;

        _blueprint = new AssetPanelViewBlueprint
        {
            Background = ThemeColors.Neutral[1],
            Padding = new Thickness(0),
            Width = double.NaN,
            Height = double.NaN,
        };

        // ---- Options slot: import + status ----
        var import = new PanelButton(AssetIcons.Plus, "Import video, audio or images", accent: true);
        import.Click += () => _ = PickAndImportAsync();

        _status = new TextBlock
        {
            FontSize = 11,
            Foreground = ThemeColors.Neutral[9],
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(8, 0, 8, 0),
        };

        _gridBtn = new PanelButton(AssetIcons.Grid, "Grid view") { IsActive = true };
        _gridBtn.Click += () => SetViewMode(AssetViewMode.Grid);
        _listBtn = new PanelButton(AssetIcons.List, "List view");
        _listBtn.Click += () => SetViewMode(AssetViewMode.List);
        _sortBtn = new PanelButton(AssetIcons.SortAscending, "Sort assets") { Margin = new Thickness(4, 0, 0, 0) };
        _sortBtn.Click += ShowSortMenu;

        // Show / hide the yellow outline the timeline draws around clips that use the selected assets
        _highlightBtn = new PanelButton(AssetIcons.Highlight, "Highlight timeline clips that use the selected assets")
        {
            IsActive = AssetPanelContext.Instance.ShowClipHighlight,
            Margin = new Thickness(0, 0, 4, 0),
        };
        _highlightBtn.Click += () =>
        {
            bool on = !AssetPanelContext.Instance.ShowClipHighlight;
            AssetPanelContext.Instance.ShowClipHighlight = on;
            _highlightBtn.IsActive = on;
            SavePreferences();
        };

        var options = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto,Auto,Auto"), Margin = new Thickness(6, 0) };

        // Next to Import: the built-in 3D objects (cube, sphere), which need no import
        _shapeBtn = new PanelButton(AssetIcons.Cube, "Add a 3D object (cube, sphere)") { Margin = new Thickness(4, 0, 0, 0) };
        _shapeBtn.Click += ShowShapeMenu;
        var importGroup = new StackPanel { Orientation = Orientation.Horizontal };
        importGroup.Children.Add(import);
        importGroup.Children.Add(_shapeBtn);
        options.Children.Add(importGroup);
        Grid.SetColumn(_status, 1);
        options.Children.Add(_status);
        Grid.SetColumn(_highlightBtn, 2);
        options.Children.Add(_highlightBtn);
        Grid.SetColumn(_gridBtn, 3);
        options.Children.Add(_gridBtn);
        Grid.SetColumn(_listBtn, 4);
        options.Children.Add(_listBtn);
        Grid.SetColumn(_sortBtn, 5);
        options.Children.Add(_sortBtn);

        var optionsSlot = Slot<Border>("OptionsPlace");
        optionsSlot.Background = ThemeColors.Neutral[2];
        optionsSlot.BorderBrush = ThemeColors.Neutral[4];
        optionsSlot.BorderThickness = new Thickness(0, 0, 0, 1);
        optionsSlot.Child = options;

        // ---- Search slot: text box + type chips ----
        _search = PanelTextBox.Create("Search assets");
        _search.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty)
                RefreshView();
        };
        _search.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            _search.Text = string.Empty;
            Focus(); // keyboard goes back to the panel
            e.Handled = true;
        };

        var chips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Margin = new Thickness(6, 0, 0, 0) };
        foreach (var f in Enum.GetValues<TypeFilter>())
        {
            var chip = new PanelButton(FilterIcon(f), FilterTooltip(f)) { IsActive = f == _filter };
            var captured = f;
            chip.Click += () => SetFilter(captured);
            _chips[f] = chip;
            chips.Children.Add(chip);
        }

        var searchGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(6, 0) };
        searchGrid.Children.Add(_search);
        Grid.SetColumn(chips, 1);
        searchGrid.Children.Add(chips);

        var searchSlot = Slot<Border>("SearchbarPlace");
        searchSlot.Background = ThemeColors.Neutral[2];
        searchSlot.BorderBrush = ThemeColors.Neutral[4];
        searchSlot.BorderThickness = new Thickness(0, 0, 0, 1);
        searchSlot.Child = searchGrid;

        // ---- Body slot: scrolling grid of cards + empty-state text ----
        _wrap = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 8, 0, 0) };
        _scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            Content = _wrap,
        };

        _empty = new TextBlock
        {
            FontSize = 12,
            Foreground = ThemeColors.Neutral[8],
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };

        // List header (column titles = sort buttons); only shown in list view
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions(AssetCard.ListColumns), Height = 22 };
        AddHeader(header, "Name", 1, SortKey.Name);
        AddHeader(header, "Type", 2, SortKey.Type);
        AddHeader(header, "Duration", 3, SortKey.Duration);
        AddHeader(header, "Details", 4, null);
        AddHeader(header, "Size", 5, SortKey.Size);
        _headerHost = new Border
        {
            Child = header,
            Padding = new Thickness(13, 0),
            Background = ThemeColors.Neutral[2],
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(0, 0, 0, 1),
            IsVisible = false,
        };

        var body = Slot<Grid>("BodyPlace");
        body.Background = ThemeColors.Neutral[1]; // also makes empty areas hit-testable
        body.PointerPressed += OnBodyPressed;
        body.PointerMoved += OnBodyMoved;
        body.PointerReleased += OnBodyReleased;
        body.PointerCaptureLost += OnBodyCaptureLost;
        _body = body;
        body.RowDefinitions = new RowDefinitions("Auto,*");
        Grid.SetRow(_scroll, 1);
        Grid.SetRowSpan(_empty, 2);
        body.Children.Add(_headerHost);
        body.Children.Add(_scroll);
        body.Children.Add(_empty);

        // The rubber-band rectangle floats over the scroll area (same grid cell, never takes input)
        _marqueeBox = new Border
        {
            BorderBrush = ThemeColors.Primary[8],
            BorderThickness = new Thickness(1),
            IsVisible = false,
            IsHitTestVisible = false,
        };
        _marqueeLayer = new Canvas { IsHitTestVisible = false, ClipToBounds = true };
        _marqueeLayer.Children.Add(_marqueeBox);
        Grid.SetRow(_marqueeLayer, 1);
        body.Children.Add(_marqueeLayer);

        _scroll.PropertyChanged += (_, e) =>
        {
            if (e.Property == BoundsProperty)
                UpdateRowWidths();
        };
        UpdateSortUi();

        Content = _blueprint;

        KeyDown += OnPanelKeyDown;
        SetupFileDrop();

        // Typing in the search box must not keep the keyboard once the timeline is clicked
        SparkyContext.FocusedPanelChanged += OnFocusedPanelChanged;

        // Follow every import (ours and anyone else's, e.g. the startup samples) and every removal ...
        Core.Instance.Progress += OnCoreProgress;
        Core.Instance.Removed += OnCoreRemoved;
        Core.Instance.Renamed += OnCoreRenamed;
        Core.Instance.ModelChanged += OnCoreModelChanged;
        AssetPanelContext.Instance.Changed += RefreshToolTips;

        // ... and show what the core already knows about
        var known = Core.Instance.GetProjectItems();
        foreach (var asset in known.Videos.Cast<Asset>().Concat(known.Audios).Concat(known.Images).Concat(known.Sequences).Concat(known.Primitives).Concat(known.Models).OrderBy(a => a.Id))
            AddCard(asset, GuessStatus(asset));

        // Restore what the user chose last time, and follow the settings store (e.g. "Reset to defaults")
        ApplySavedPreferences();
        SettingsStore.Instance.Changed += _ => ApplySavedPreferences();

        ApplySort();
        RefreshView();
    }

    // =========================================================================
    // REMEMBERED PREFERENCES (view mode, sort, type filter, clip highlight)
    // =========================================================================

    private bool _applyingPreferences;

    /// <summary>Puts the panel into the state the settings describe. Does not write anything back.</summary>
    private void ApplySavedPreferences()
    {
        var s = SettingsStore.Instance.Current;
        _applyingPreferences = true;
        try
        {
            var sortKey = Enum.Parse<SortKey>(s.AssetPanelSort.ToString());
            var filter = Enum.Parse<TypeFilter>(s.AssetPanelFilter.ToString());

            SetViewMode(Enum.Parse<AssetViewMode>(s.AssetPanelView.ToString())); // no-op when unchanged
            if (sortKey != _sortKey || s.AssetPanelSortAscending != _sortAscending)
                SetSort(sortKey, s.AssetPanelSortAscending);
            if (filter != _filter)
                SetFilter(filter);

            AssetPanelContext.Instance.ShowClipHighlight = s.AssetPanelClipHighlight;
            _highlightBtn.IsActive = s.AssetPanelClipHighlight;
        }
        finally
        {
            _applyingPreferences = false;
        }
    }

    /// <summary>Stores the panel's current choices in the settings (saved to settings.json a moment later).</summary>
    private void SavePreferences()
    {
        if (_applyingPreferences)
            return;

        var view = Enum.Parse<AssetPanelViewPrefrence>(_viewMode.ToString());
        var sort = Enum.Parse<AssetPanelSortPrefrence>(_sortKey.ToString());
        var filter = Enum.Parse<AssetPanelFilterPrefrence>(_filter.ToString());
        bool highlight = AssetPanelContext.Instance.ShowClipHighlight;

        SettingsStore.Instance.Update(s => s with
        {
            AssetPanelView = view,
            AssetPanelSort = sort,
            AssetPanelSortAscending = _sortAscending,
            AssetPanelFilter = filter,
            AssetPanelClipHighlight = highlight,
        });
    }

    // =========================================================================
    // BLUEPRINT HELPERS
    // =========================================================================

    /// <summary>Finds a named blueprint element. Throws if missing so a rename in the AXAML fails loudly.</summary>
    private T Slot<T>(string name) where T : Control =>
        _blueprint.FindControl<T>(name)
        ?? throw new InvalidOperationException($"AssetPanelViewBlueprint has no {typeof(T).Name} named '{name}'.");

    // =========================================================================
    // CARDS
    // =========================================================================

    private static AssetStatus GuessStatus(Asset asset) => asset switch
    {
        VideoAsset v when v.Metadata is { Width: > 0 } => AssetStatus.Ready,
        AudioAsset a when a.Metadata is { SampleRateHz: > 0 } => AssetStatus.Ready,
        ImageAsset i when i.Metadata is { Width: > 0 } => AssetStatus.Ready,
        SequenceAsset => AssetStatus.Ready,
        PrimitiveAsset => AssetStatus.Ready,
        ModelAsset { TriangleCount: > 0 } => AssetStatus.Ready,
        _ => AssetStatus.Processing,
    };

    private AssetCard AddCard(Asset asset, AssetStatus status)
    {
        var card = new AssetCard(asset, status);
        card.SetViewMode(_viewMode);
        card.Pressed += OnCardPressed;
        card.DragStarted += OnCardDragStarted;
        card.Clicked += OnCardClicked;
        card.RenameCommitted += OnRenameCommitted;
        _cards[asset.Id] = card;

        // Keep import order (ids only grow)
        int index = 0;
        while (index < _wrap.Children.Count && _wrap.Children[index] is AssetCard c && c.Asset.Id < asset.Id)
            index++;
        _wrap.Children.Insert(index, card);
        return card;
    }

    /// <summary>The context says tooltips may (not) show: every card follows.</summary>
    private void RefreshToolTips()
    {
        foreach (var card in _cards.Values)
            card.ApplyToolTip();
    }

    private void OnCoreProgress(AssetsProgressUpdate update)
    {
        if (Dispatcher.UIThread.CheckAccess())
            ApplyProgress(update);
        else
            Dispatcher.UIThread.Post(() => ApplyProgress(update));
    }

    private void ApplyProgress(AssetsProgressUpdate update)
    {
        bool resort = false;

        foreach (var snapshot in update.AssetProgressUpdates.OrderBy(a => a.Asset.Id))
        {
            if (!_cards.TryGetValue(snapshot.Asset.Id, out var card))
            {
                card = AddCard(snapshot.Asset, snapshot.Status);
                resort = true;
            }

            bool wasReady = card.IsReady;
            card.ApplyProgress(snapshot);
            resort |= !wasReady && card.IsReady; // duration / size are known now
        }

        if (resort)
        {
            ApplySort();
            UpdateRowWidths();
        }

        RefreshView();
    }

    private void OnCoreRenamed(Asset asset)
    {
        void Apply()
        {
            if (!_cards.TryGetValue(asset.Id, out var card))
                return;
            card.RefreshName();
            ApplySort();
            RefreshView();
        }

        if (Dispatcher.UIThread.CheckAccess())
            Apply();
        else
            Dispatcher.UIThread.Post(Apply);
    }

    private void OnCoreModelChanged(ModelAsset model)
    {
        void Apply()
        {
            if (_cards.TryGetValue(model.Id, out var card))
                card.RefreshThumbnail(); // the thumbnail shows the texture filtering too
        }

        if (Dispatcher.UIThread.CheckAccess())
            Apply();
        else
            Dispatcher.UIThread.Post(Apply);
    }

    private void OnCoreRemoved(IReadOnlyList<Asset> removed)
    {
        if (Dispatcher.UIThread.CheckAccess())
            RemoveCards(removed);
        else
            Dispatcher.UIThread.Post(() => RemoveCards(removed));
    }

    private void RemoveCards(IReadOnlyList<Asset> removed)
    {
        foreach (var asset in removed)
        {
            if (!_cards.Remove(asset.Id, out var card))
                continue;

            _wrap.Children.Remove(card);
            _selected.Remove(asset.Id);
            if (ReferenceEquals(_anchor, card))
                _anchor = null;
        }

        RefreshView();
    }

    // =========================================================================
    // SELECTION
    // =========================================================================

    /// <summary>Selected cards that are currently shown, in panel order.</summary>
    private List<AssetCard> SelectedCards() =>
        [.. _wrap.Children.OfType<AssetCard>().Where(c => c.IsVisible && _selected.Contains(c.Asset.Id))];

    private List<AssetCard> VisibleCards() =>
        [.. _wrap.Children.OfType<AssetCard>().Where(c => c.IsVisible)];

    private void SetSelected(AssetCard card, bool selected)
    {
        if (selected) _selected.Add(card.Asset.Id);
        else _selected.Remove(card.Asset.Id);
        card.IsSelected = selected;
    }

    private void SelectOnly(AssetCard card)
    {
        ClearSelection();
        SetSelected(card, true);
        _anchor = card;
        UpdateStatus();
    }

    private void ToggleSelection(AssetCard card)
    {
        SetSelected(card, !card.IsSelected);
        _anchor = card;
        UpdateStatus();
    }

    private void SelectRange(AssetCard from, AssetCard to)
    {
        var visible = VisibleCards();
        int a = visible.IndexOf(from);
        int b = visible.IndexOf(to);
        if (a < 0 || b < 0)
        {
            SelectOnly(to);
            return;
        }

        ClearSelection();
        for (int i = Math.Min(a, b); i <= Math.Max(a, b); i++)
            SetSelected(visible[i], true);
        UpdateStatus();
    }

    private void SelectAll()
    {
        foreach (var card in VisibleCards())
            SetSelected(card, true);
        UpdateStatus();
    }

    private void ClearSelection()
    {
        foreach (var card in _cards.Values)
            card.IsSelected = false;
        _selected.Clear();
        UpdateStatus();
    }

    // =========================================================================
    // INPUT
    // =========================================================================

    private void OnBodyPressed(object? sender, PointerPressedEventArgs e)
    {
        // Only presses nobody else handled arrive here: empty space (cards handle their own)
        Focus();
        var props = e.GetCurrentPoint(this).Properties;

        if (props.IsRightButtonPressed)
        {
            ShowMenu(e, onCard: false);
            e.Handled = true;
            return;
        }

        if (!props.IsLeftButtonPressed)
            return;

        bool additive = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var inScroll = e.GetPosition(_scroll);
        bool inViewport = new Rect(_scroll.Bounds.Size).Contains(inScroll);
        bool onScrollBar = e.Source is Visual src
            && src.GetSelfAndVisualAncestors().OfType<Avalonia.Controls.Primitives.ScrollBar>().Any();

        if (!additive && !onScrollBar)
            ClearSelection();

        // The list header and the scroll bars are not part of the marquee area
        if (!inViewport || onScrollBar)
            return;

        // A click on empty space just clears (above); once the pointer moves a little it becomes a marquee
        _marqueePending = true;
        _marqueeActive = false;
        _marqueeBase = additive ? [.. _selected] : [];
        _marqueePressScroll = inScroll;
        _marqueeRawPoint = inScroll;
        _marqueeStartContent = e.GetPosition(_wrap);
        _marqueePointer = e.Pointer;
        e.Pointer.Capture(_body);
    }

    private void OnBodyMoved(object? sender, PointerEventArgs e)
    {
        if (!_marqueePending)
            return;

        if (!e.GetCurrentPoint(_body).Properties.IsLeftButtonPressed)
        {
            EndMarquee();
            return;
        }

        var p = e.GetPosition(_scroll);
        _marqueeRawPoint = p;

        if (!_marqueeActive)
        {
            if (Math.Abs(p.X - _marqueePressScroll.X) < MarqueeThreshold && Math.Abs(p.Y - _marqueePressScroll.Y) < MarqueeThreshold)
                return;

            _marqueeActive = true;
            _marqueeBox.Background = new SolidColorBrush(ThemeColors.Primary[8].Color, 0.18);
            _marqueeBox.IsVisible = true;

            // Scrolls while the pointer is held at / beyond the top or bottom edge
            _marqueeTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
            _marqueeTimer.Tick -= OnMarqueeTick;
            _marqueeTimer.Tick += OnMarqueeTick;
            _marqueeTimer.Start();
        }

        UpdateMarquee();
    }

    private void OnBodyReleased(object? sender, PointerReleasedEventArgs e) => EndMarquee();

    private void OnBodyCaptureLost(object? sender, PointerCaptureLostEventArgs e) => EndMarquee();

    private void EndMarquee()
    {
        if (!_marqueePending)
            return;

        _marqueePending = false;
        _marqueeActive = false;
        _marqueeBox.IsVisible = false;
        _marqueeTimer?.Stop();

        var pointer = _marqueePointer;
        _marqueePointer = null;
        pointer?.Capture(null);
    }

    private void OnMarqueeTick(object? sender, EventArgs e)
    {
        if (!_marqueeActive)
            return;

        const double Edge = 28;
        double h = _scroll.Bounds.Height;
        double y = _marqueeRawPoint.Y;
        double speed = y < Edge ? -(Edge - y) : y > h - Edge ? y - (h - Edge) : 0;
        if (speed == 0)
            return;

        speed = Math.Clamp(speed * 0.6, -24, 24);
        double max = Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height);
        double target = Math.Clamp(_scroll.Offset.Y + speed, 0, max);
        if (Math.Abs(target - _scroll.Offset.Y) < 0.01)
            return;

        _scroll.Offset = new Vector(_scroll.Offset.X, target);
        UpdateMarquee(); // the content moved under the stationary pointer
    }

    /// <summary>Redraws the rectangle and selects the cards it touches (plus the ones selected before, when Ctrl / Shift was held).</summary>
    private void UpdateMarquee()
    {
        var viewport = new Rect(_scroll.Bounds.Size);
        var cur = new Point(
            Math.Clamp(_marqueeRawPoint.X, viewport.Left, viewport.Right),
            Math.Clamp(_marqueeRawPoint.Y, viewport.Top, viewport.Bottom));

        // Rectangle in card space (what the hit test needs) ...
        var curContent = _scroll.TranslatePoint(cur, _wrap) ?? _marqueeStartContent;
        var rect = new Rect(
            new Point(Math.Min(_marqueeStartContent.X, curContent.X), Math.Min(_marqueeStartContent.Y, curContent.Y)),
            new Point(Math.Max(_marqueeStartContent.X, curContent.X), Math.Max(_marqueeStartContent.Y, curContent.Y)));

        // ... and in viewport space (what is drawn; the layer shares the scroll area's cell)
        var startView = _wrap.TranslatePoint(_marqueeStartContent, _marqueeLayer) ?? cur;
        double left = Math.Min(startView.X, cur.X);
        double top = Math.Min(startView.Y, cur.Y);
        Canvas.SetLeft(_marqueeBox, left);
        Canvas.SetTop(_marqueeBox, top);
        _marqueeBox.Width = Math.Max(1, Math.Abs(startView.X - cur.X));
        _marqueeBox.Height = Math.Max(1, Math.Abs(startView.Y - cur.Y));

        AssetCard? lastHit = null;
        foreach (var card in _wrap.Children.OfType<AssetCard>())
        {
            bool hit = card.IsVisible && rect.Intersects(card.Bounds);
            if (hit)
                lastHit = card;

            bool selected = hit || _marqueeBase.Contains(card.Asset.Id);
            if (card.IsSelected != selected)
                SetSelected(card, selected);
        }

        if (lastHit != null)
            _anchor = lastHit;
        UpdateStatus();
    }

    private void OnCardPressed(AssetCard card, PointerPressedEventArgs e)
    {
        _pendingSelectOnly = null;
        Focus(); // also takes the keyboard from the search box
        var props = e.GetCurrentPoint(this).Properties;

        if (props.IsRightButtonPressed)
        {
            if (!card.IsSelected)
                SelectOnly(card);
            ShowMenu(e, onCard: true);
            e.Handled = true;
            return;
        }

        if (!props.IsLeftButtonPressed)
            return;

        e.Handled = true;

        if (e.ClickCount == 2)
        {
            // A sequence opens in a timeline tab; everything else goes onto the timeline
            if (card.Asset is SequenceAsset sequence && card.IsReady)
                OpenSequenceRequested?.Invoke(sequence);
            else
                PlaceSelected();
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) && _anchor != null)
            SelectRange(_anchor, card);
        else if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
            ToggleSelection(card);
        else if (card.IsSelected && _selected.Count > 1)
            _pendingSelectOnly = card; // keep the whole selection: it may be about to be dragged to the timeline
        else
            SelectOnly(card);
    }

    private void OnCardClicked(AssetCard card)
    {
        // Released without dragging: now the click means "just this one"
        if (ReferenceEquals(_pendingSelectOnly, card))
            SelectOnly(card);
        _pendingSelectOnly = null;
    }

    private void OnPanelKeyDown(object? sender, KeyEventArgs e)
    {
        // Typing in the search box / rename box is theirs
        if (e.Source is TextBox)
            return;

        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);

        switch (e.Key)
        {
            case Key.Delete:
                DeleteSelected();
                break;
            case Key.A when ctrl:
                SelectAll();
                break;
            case Key.Escape:
                ClearSelection();
                break;
            case Key.F2:
                RenameSelected();
                break;
            case Key.Enter:
            case Key.OemPeriod: // overwrite edit
                PlaceSelected();
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private void OnFocusedPanelChanged(AppPanel panel)
    {
        if (panel != AppPanel.Assets && _search.IsFocused)
            TopLevel.GetTopLevel(this)?.Focus(); // takes the keyboard from the search box
    }

    // =========================================================================
    // CONTEXT MENU
    // =========================================================================

    private void ShowMenu(PointerPressedEventArgs e, bool onCard)
    {
        var top = TopLevel.GetTopLevel(this);
        if (top == null)
            return;

        var p = e.GetPosition(top);
        var selected = SelectedCards();
        bool any = selected.Count > 0;
        bool single = selected.Count == 1;
        bool anyReady = selected.Any(c => c.IsReady);
        string plural = selected.Count > 1 ? $"{selected.Count} Assets" : "Asset";

        List<ContextMenuOption> options = onCard
            ?
            [
                new() { Text = "Add to Timeline at Playhead", Shortcut = "Enter", IsEnabled = anyReady, OnSelected = PlaceSelected },
                new() { Text = "Open Sequence", IsEnabled = single && selected[0].IsReady && selected[0].Asset is SequenceAsset, OnSelected = OpenSelectedSequence },
                ContextMenuOption.Separator,
                new() { Text = "Rename", Shortcut = "F2", IsEnabled = single && selected[0].IsReady || single && selected[0].IsFailed, OnSelected = RenameSelected },
                new() { Text = "Reveal in Explorer", IsEnabled = single, OnSelected = RevealSelected },
                .. ModelOptions(selected),
                ContextMenuOption.Separator,
                new() { Text = $"Delete {plural}", Shortcut = "Del", IsEnabled = any, OnSelected = DeleteSelected },
                ContextMenuOption.Separator,
                new() { Text = "Select All", Shortcut = "Ctrl+A", OnSelected = SelectAll },
            ]
            :
            [
                new() { Text = "Import Media…", OnSelected = () => _ = PickAndImportAsync() },
                new() { Text = "Add Cube", OnSelected = () => AddPrimitive(PrimitiveShape.Cube) },
                new() { Text = "Add Sphere", OnSelected = () => AddPrimitive(PrimitiveShape.Sphere) },
                new() { Text = "Add Sun", OnSelected = () => AddPrimitive(PrimitiveShape.Sun) },
                new() { Text = "Add Light", OnSelected = () => AddPrimitive(PrimitiveShape.Light) },
                ContextMenuOption.Separator,
                new() { Text = "Select All", Shortcut = "Ctrl+A", IsEnabled = _cards.Count > 0, OnSelected = SelectAll },
            ];

        ContextMenuPortal.Instance.Show(new UIPoint(p.X, p.Y), options);
    }

    /// <summary>"3D Options..." for the selected imported models (opens <see cref="ModelOptionsWindow"/>). Nothing, not even a separator, when no model is selected.</summary>
    private List<ContextMenuOption> ModelOptions(List<AssetCard> selected)
    {
        var models = selected.Select(c => c.Asset).OfType<ModelAsset>().ToList();
        if (models.Count == 0)
            return [];

        return
        [
            ContextMenuOption.Separator,
            new() { Text = "Model Size…", IsEnabled = models.Count == 1, OnSelected = () => ModelSizeWindow.Show(TopLevel.GetTopLevel(this) as Window, models[0]) },
            new() { Text = "3D Options…", OnSelected = () => ModelOptionsWindow.Show(TopLevel.GetTopLevel(this) as Window, models) },
        ];
    }

    // =========================================================================
    // ACTIONS
    // =========================================================================

    private void PlaceSelected()
    {
        var assets = SelectedAssets;
        if (assets.Count == 0)
        {
            if (SelectedCards().Count > 0)
                Notify(NotificationType.Information, "Add to timeline", "Wait until the asset has finished processing.");
            return;
        }

        PlaceRequested?.Invoke(assets);
    }

    private void OpenSelectedSequence()
    {
        var selected = SelectedCards();
        if (selected.Count == 1 && selected[0].IsReady && selected[0].Asset is SequenceAsset sequence)
            OpenSequenceRequested?.Invoke(sequence);
    }

    private void RenameSelected()
    {
        var selected = SelectedCards();
        if (selected.Count == 1)
            selected[0].BeginRename();
    }

    private void OnRenameCommitted(AssetCard card, string newName)
    {
        card.Asset.Name = newName;

        // A sequence and its timeline share one name (the timeline tab shows it)
        if (card.Asset is SequenceAsset renamed)
        {
            renamed.Timeline.Name = newName;
            SparkyEdit.TimelinePanel.TimelineContext.Instance.RefreshTabs?.Invoke();
        }

        card.RefreshName();
        ApplySort();
        RefreshView(); // the search may now match / not match
    }

    private void RevealSelected()
    {
        var selected = SelectedCards();
        if (selected.Count != 1)
            return;

        var path = selected[0].Asset.SourcePath;
        if (!File.Exists(path))
        {
            Notify(NotificationType.Warning, "Reveal in Explorer", "The source file no longer exists.");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Notify(NotificationType.Error, "Reveal in Explorer", ex.Message);
        }
    }

    /// <summary>Removes the selected assets from the project after a confirmation; the clips that use them go too. Assets still processing are kept.</summary>
    private void DeleteSelected() => _ = DeleteSelectedAsync();

    private async Task DeleteSelectedAsync()
    {
        var selected = SelectedCards();
        if (selected.Count == 0)
            return;

        var deletable = new List<Asset>();
        int busy = 0;

        foreach (var card in selected)
        {
            if (card.IsBusy) busy++;
            else deletable.Add(card.Asset);
        }

        if (deletable.Count > 0)
        {
            // Every delete asks first. An asset that is used anywhere (any timeline, nested sequences included) also loses its clips, and the question says so.
            AssetUsageInfo? usage = GetAssetUsage?.Invoke(deletable);
            bool used = usage is { ClipCount: > 0 };

            string title;
            string message;
            string confirmText;
            if (used)
            {
                string what = deletable.Count == 1 ? "This asset is" : "These assets are";
                string clips = usage!.ClipCount == 1 ? "1 clip" : $"{usage.ClipCount} clips";
                string shown = string.Join(", ", usage.TimelineNames.Take(5).Select(n => $"\"{n}\""));
                if (usage.TimelineNames.Count > 5)
                    shown += $" and {usage.TimelineNames.Count - 5} more";

                title = "Delete asset and its clips?";
                message = $"{what} used by {clips} in {shown}. Deleting also removes those clips, including the ones inside nested sequences. This cannot be undone.";
                confirmText = "Delete asset and clips";
            }
            else
            {
                string subject = deletable.Count == 1
                    ? (string.IsNullOrWhiteSpace(deletable[0].Name) ? "This asset" : $"\"{deletable[0].Name}\"")
                    : $"These {deletable.Count} assets";
                title = deletable.Count == 1 ? "Delete asset?" : $"Delete {deletable.Count} assets?";
                message = $"{subject} will be removed from the project. It is not used on any timeline, and the original file on your computer is not touched. This cannot be undone.";
                confirmText = deletable.Count == 1 ? "Delete asset" : "Delete assets";
            }

            if (!await SparkyDialogs.ConfirmAsync(title, message, confirmText))
                return;

            if (used)
                RemoveAssetUsages?.Invoke(deletable);
        }

        if (busy > 0)
            Notify(NotificationType.Information, "Delete", busy == 1
                ? "1 asset is still processing and was kept."
                : $"{busy} assets are still processing and were kept.");

        if (deletable.Count > 0)
            Core.Instance.Delete(deletable); // raises Removed -> RemoveCards
    }

    // =========================================================================
    // VIEW MODE + SORT
    // =========================================================================

    private void SetViewMode(AssetViewMode mode)
    {
        if (_viewMode == mode)
            return;

        _viewMode = mode;
        _gridBtn.IsActive = mode == AssetViewMode.Grid;
        _listBtn.IsActive = mode == AssetViewMode.List;
        _headerHost.IsVisible = mode == AssetViewMode.List;

        foreach (var card in _cards.Values)
            card.SetViewMode(mode);

        UpdateRowWidths();
        SavePreferences();
    }

    /// <summary>List rows take the full width of the scroll area (minus the margins and the scroll bar).</summary>
    private void UpdateRowWidths()
    {
        if (_viewMode != AssetViewMode.List)
            return;

        double width = Math.Max(260, _scroll.Bounds.Width - 28);
        foreach (var card in _cards.Values)
            card.SetListWidth(width);
    }

    private static string SortLabel(SortKey key) => key switch
    {
        SortKey.Name => "Name",
        SortKey.Type => "Type",
        SortKey.Duration => "Duration",
        SortKey.Size => "Size",
        _ => "Date imported",
    };

    private static IconDrawAction FilterIcon(TypeFilter f) => f switch
    {
        TypeFilter.Video => AssetIcons.Video,
        TypeFilter.Audio => AssetIcons.Audio,
        TypeFilter.Image => AssetIcons.Image,
        _ => AssetIcons.All,
    };

    private static string FilterTooltip(TypeFilter f) => f switch
    {
        TypeFilter.Video => "Video only",
        TypeFilter.Audio => "Audio only",
        TypeFilter.Image => "Images only",
        _ => "All media",
    };

    private void SetSort(SortKey key, bool ascending)
    {
        _sortKey = key;
        _sortAscending = ascending;
        UpdateSortUi();
        ApplySort();
        SavePreferences();
    }

    private void UpdateSortUi()
    {
        _sortBtn.Icon = _sortAscending ? AssetIcons.SortAscending : AssetIcons.SortDescending;
        ToolTip.SetTip(_sortBtn, $"Sort by {SortLabel(_sortKey).ToLowerInvariant()} ({(_sortAscending ? "ascending" : "descending")})");
        foreach (var (key, cell) in _headers)
            cell.SetState(key == _sortKey, _sortAscending);
    }

    private IOrderedEnumerable<AssetCard> OrderBy<TKey>(IEnumerable<AssetCard> source, Func<AssetCard, TKey> key, IComparer<TKey>? comparer = null) =>
        _sortAscending ? source.OrderBy(key, comparer) : source.OrderByDescending(key, comparer);

    /// <summary>Reorders the cards in the panel (grid and list share the order). Ties fall back to name, then import order.</summary>
    private void ApplySort()
    {
        var cards = _cards.Values;
        var primary = _sortKey switch
        {
            SortKey.Name => OrderBy(cards, c => c.Asset.Name, StringComparer.OrdinalIgnoreCase),
            SortKey.Type => OrderBy(cards, c => (int)c.Asset.Type),
            SortKey.Duration => OrderBy(cards, c => c.Duration),
            SortKey.Size => OrderBy(cards, c => c.FileSizeBytes),
            _ => OrderBy(cards, c => c.Asset.Id),
        };

        var ordered = primary
            .ThenBy(c => c.Asset.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.Asset.Id)
            .ToList();

        if (ordered.SequenceEqual(_wrap.Children.OfType<AssetCard>()))
            return;

        _wrap.Children.Clear();
        _wrap.Children.AddRange(ordered);
    }

    private void ShowShapeMenu()
    {
        var top = TopLevel.GetTopLevel(this);
        if (top == null)
            return;

        var at = _shapeBtn.TranslatePoint(new Point(0, _shapeBtn.Bounds.Height + 2), top) ?? default;
        ContextMenuPortal.Instance.Show(new UIPoint(at.X, at.Y),
        [
            new() { Text = "Add Cube", OnSelected = () => AddPrimitive(PrimitiveShape.Cube) },
            new() { Text = "Add Sphere", OnSelected = () => AddPrimitive(PrimitiveShape.Sphere) },
            new() { Text = "Add Sun", OnSelected = () => AddPrimitive(PrimitiveShape.Sun) },
            new() { Text = "Add Light", OnSelected = () => AddPrimitive(PrimitiveShape.Light) },
        ]);
    }

    /// <summary>Adds a built-in 3D object to the pool (no import step: the card is ready at once) and selects it.</summary>
    private void AddPrimitive(PrimitiveShape shape)
    {
        string baseName = shape.ToString();
        var used = new HashSet<string>(
            Core.Instance.GetProjectItems().Primitives.Select(p => p.Name), StringComparer.OrdinalIgnoreCase);
        string name = baseName;
        for (int i = 2; used.Contains(name); i++)
            name = $"{baseName} {i}";

        var asset = new PrimitiveAsset { Name = name, Shape = shape };
        Core.Instance.Add(asset);   // raises Progress: the card is built through OnCoreProgress

        if (_cards.TryGetValue(asset.Id, out var card))
            SelectOnly(card);
        Focus();
    }

    private void ShowSortMenu()
    {
        var top = TopLevel.GetTopLevel(this);
        if (top == null)
            return;

        var at = _sortBtn.TranslatePoint(new Point(0, _sortBtn.Bounds.Height + 2), top) ?? default;

        ContextMenuOption SortItem(string text, SortKey key) => new()
        {
            Text = (_sortKey == key ? "✓  " : "     ") + text,
            OnSelected = () => SetSort(key, _sortAscending),
        };
        ContextMenuOption Direction(string text, bool ascending) => new()
        {
            Text = (_sortAscending == ascending ? "✓  " : "     ") + text,
            OnSelected = () => SetSort(_sortKey, ascending),
        };

        ContextMenuPortal.Instance.Show(new UIPoint(at.X, at.Y),
        [
            SortItem("Date imported", SortKey.Imported),
            SortItem("Name", SortKey.Name),
            SortItem("Type", SortKey.Type),
            SortItem("Duration", SortKey.Duration),
            SortItem("File size", SortKey.Size),
            ContextMenuOption.Separator,
            Direction("Ascending", true),
            Direction("Descending", false),
        ]);
    }

    private void AddHeader(Grid header, string text, int column, SortKey? key)
    {
        var cell = new SortHeader(text, sortable: key != null);
        if (key is { } k)
        {
            _headers[k] = cell;
            cell.Click += () => SetSort(k, k == _sortKey ? !_sortAscending : true);
        }

        Grid.SetColumn(cell, column);
        header.Children.Add(cell);
    }

    /// <summary>A column title in the list header. Pressing it sorts by that column (again = reverse).</summary>
    private sealed class SortHeader : Border
    {
        private readonly TextBlock _label;
        private readonly string _text;
        private readonly bool _sortable;

        public event Action? Click;

        public SortHeader(string text, bool sortable)
        {
            _text = text;
            _sortable = sortable;
            Background = Brushes.Transparent; // hit-testable
            if (sortable)
                Cursor = new Cursor(StandardCursorType.Hand);

            _label = new TextBlock
            {
                Text = text,
                FontSize = 10,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = ThemeColors.Neutral[9],
            };
            Child = _label;
        }

        public void SetState(bool active, bool ascending)
        {
            _label.Text = active ? $"{_text} {(ascending ? "▲" : "▼")}" : _text;
            _label.Foreground = active ? ThemeColors.Neutral[14] : ThemeColors.Neutral[9];
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            if (!_sortable || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                return;

            e.Handled = true;
            Click?.Invoke();
        }
    }

    // =========================================================================
    // FILTER / SEARCH
    // =========================================================================

    private void SetFilter(TypeFilter filter)
    {
        _filter = filter;
        foreach (var (f, chip) in _chips)
            chip.IsActive = f == filter;
        RefreshView();
        SavePreferences();
    }

    private bool Matches(AssetCard card)
    {
        bool typeOk = _filter switch
        {
            TypeFilter.Video => card.Asset.Type == AssetType.Video,
            TypeFilter.Audio => card.Asset.Type == AssetType.Audio,
            TypeFilter.Image => card.Asset.Type == AssetType.Image,
            _ => true,
        };
        if (!typeOk)
            return false;

        var query = _search.Text?.Trim();
        return string.IsNullOrEmpty(query)
            || card.Asset.Name.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private void RefreshView()
    {
        int visible = 0;
        foreach (var card in _cards.Values)
        {
            bool show = Matches(card);
            card.IsVisible = show;
            if (show) visible++;
        }

        if (_cards.Count == 0)
        {
            _empty.Text = "No media yet\nClick + or drop files here";
            _empty.IsVisible = true;
        }
        else if (visible == 0)
        {
            _empty.Text = "No assets match";
            _empty.IsVisible = true;
        }
        else
        {
            _empty.IsVisible = false;
        }

        UpdateStatus(visible);
    }

    private void UpdateStatus(int? visibleCount = null)
    {
        // The timeline outlines the clips that use the selected assets. A video's audio tracks are assets of their own
        // (VideoAsset.AudioProjectItems), so selecting the video highlights its audio clips too.
        var highlighted = new HashSet<int>(_selected);
        foreach (int id in _selected)
        {
            if (_cards.TryGetValue(id, out var selectedCard) && selectedCard.Asset is VideoAsset video)
            {
                foreach (var audio in video.AudioProjectItems)
                    highlighted.Add(audio.Id);
            }
        }
        AssetPanelContext.Instance.SetSelectedAssets(highlighted);

        int processing = _cards.Values.Count(c => c.IsBusy);
        if (processing > 0)
        {
            _status.Foreground = ThemeColors.Cyan[9];
            _status.Text = $"Importing {processing}…";
            return;
        }

        int total = _cards.Count;
        int visible = visibleCount ?? _cards.Values.Count(c => c.IsVisible);
        int selected = SelectedCards().Count;

        _status.Foreground = ThemeColors.Neutral[9];
        string count = total == 0 ? string.Empty
            : visible == total ? (total == 1 ? "1 item" : $"{total} items")
            : $"{visible} of {total}";
        _status.Text = selected > 0 ? $"{selected} selected  ·  {count}" : count;
    }

    // =========================================================================
    // IMPORT
    // =========================================================================

    private async Task PickAndImportAsync()
    {
        var top = TopLevel.GetTopLevel(this);
        if (top == null)
            return;

        IReadOnlyList<IStorageFile> files;
        try
        {
            files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Import media",
                AllowMultiple = true,
                FileTypeFilter =
                [
                    new FilePickerFileType("All media") { Patterns = Patterns(Core.VideoExtensions, Core.AudioExtensions, Core.ImageExtensions, ModelImporter.SourceExtensions) },
                    new FilePickerFileType("Video") { Patterns = Patterns(Core.VideoExtensions) },
                    new FilePickerFileType("Audio") { Patterns = Patterns(Core.AudioExtensions) },
                    new FilePickerFileType("Images") { Patterns = Patterns(Core.ImageExtensions) },
                    new FilePickerFileType("3D models (glTF zip, .gltf, .glb)") { Patterns = Patterns(ModelImporter.SourceExtensions) },
                ],
            });
        }
        catch (Exception ex)
        {
            Notify(NotificationType.Error, "Import", $"Could not open the file picker: {ex.Message}");
            return;
        }

        var paths = files
            .Select(f => f.TryGetLocalPath())
            .Where(p => !string.IsNullOrEmpty(p))
            .Select(p => p!)
            .ToList();

        if (paths.Count > 0)
            await ImportAsync(paths);
    }

    private static string[] Patterns(params HashSet<string>[] sets) =>
        [.. sets.SelectMany(s => s).Select(ext => "*" + ext)];

    /// <summary>Imports files through the core. Cards appear immediately and follow the core's progress events.</summary>
    public async Task ImportAsync(IReadOnlyList<string> paths)
    {
        var fresh = new List<string>();
        int unsupported = 0;
        int duplicates = 0;

        foreach (var raw in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string full = Path.GetFullPath(raw);

            if (!Core.IsSupported(full))
            {
                unsupported++;
                continue;
            }

            bool already = _cards.Values.Any(c =>
                !c.IsFailed && string.Equals(c.Asset.SourcePath, full, StringComparison.OrdinalIgnoreCase));
            if (already)
            {
                duplicates++;
                continue;
            }

            fresh.Add(full);
        }

        if (unsupported > 0)
            Notify(NotificationType.Warning, "Import", unsupported == 1 ? "1 file isn't a supported media type." : $"{unsupported} files aren't supported media types.");
        if (duplicates > 0)
            Notify(NotificationType.Information, "Import", duplicates == 1 ? "1 file is already in the project." : $"{duplicates} files are already in the project.");
        if (fresh.Count == 0)
            return;

        try
        {
            await Core.Instance.LoadMediaAsync(fresh, ReportFailures);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Notify(NotificationType.Error, "Media load failed", ex.Message);
        }
        finally
        {
            RefreshView();
        }
    }

    private static void ReportFailures(AssetsProgressUpdate update)
    {
        if (!update.Finished)
            return;

        foreach (var a in update.AssetProgressUpdates)
        {
            if (a.Status != AssetStatus.Failed)
                continue;

            // A 3D model that cannot be used (too many triangles, damaged file ...) says so by name, so it is clear which card failed
            string title = a.Asset is ModelAsset ? $"Could not add 3D model \"{a.Asset.Name}\"" : a.Asset.Name;
            Notify(NotificationType.Error, title, a.ErrorMessage ?? "Processing failed.");
        }
    }

    private static void Notify(NotificationType type, string title, string content)
    {
        void Show() => NotificationPortal.Instance.Show(new Notification
        {
            Type = type,
            Title = title,
            Content = content,
            DurationMs = 8000,
        });

        // The import reports from a background task: notifications are UI
        if (Dispatcher.UIThread.CheckAccess())
            Show();
        else
            Dispatcher.UIThread.Post(Show);
    }
}
