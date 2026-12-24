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
    /// <summary>The type toggles. Any mix can be on; All (0) means none is on, so everything shows. Names match <see cref="AssetPanelFilterPrefrence"/> (they are saved by name).</summary>
    [Flags]
    private enum TypeFilter { All = 0, Video = 1, Audio = 2, Image = 4, Text = 8, ThreeD = 16, Track = 32, Matte = 64, Effects = 128, Sequence = 256 }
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
    private readonly PanelButton _viewBtn;
    private readonly PanelButton _sortBtn;
    private readonly PanelButton _searchBtn;
    private readonly Grid _chipsGrid;
    private bool _searchOpen;
    private readonly PanelButton _shapeBtn;
    private readonly PanelButton _scopeBtn;      // toggles between this project's assets and the library
    private readonly StackPanel _importGroup;    // Import + Add (they work on the project: hidden while the library shows)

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
    private HashSet<string> _marqueeFolderBase = new(StringComparer.OrdinalIgnoreCase); // folders that were selected before an additive marquee
    private IPointer? _marqueePointer;
    private DispatcherTimer? _marqueeTimer;

    /// <summary>Raised when the user wants the selected, ready assets on the timeline (the host decides how).</summary>
    public event Action<IReadOnlyList<Asset>>? PlaceRequested;

    /// <summary>Ctrl+C: the assets to put on the timeline with Ctrl+V once the timeline has the focus (nothing is copied inside the panel).</summary>
    public event Action<IReadOnlyList<Asset>>? CopyRequested;

    /// <summary>Raised when the user wants a sequence opened in its own timeline tab (double-click, menu).</summary>
    public event Action<SequenceAsset>? OpenSequenceRequested;

    /// <summary>An SRT card was opened (double click / Enter / menu): the path of its transcript file, to edit the captions.</summary>
    public event Action<string>? OpenCaptionsRequested;

    /// <summary>Fires whenever the selection or visible pool changes so inspector panels (e.g. Materials) stay in sync.</summary>
    public event Action<IReadOnlyList<Asset>>? SelectionChanged;

    public void RefreshCardThumbnail(int assetId)
    {
        if (_cards.TryGetValue(assetId, out AssetCard? card))
            card.RefreshThumbnail();
    }

    public void SelectAsset(int assetId)
    {
        if (_cards.TryGetValue(assetId, out AssetCard? card))
            SelectOnly(card);
    }

    /// <summary>Asked before deleting: true = the asset is used by the timeline and must be kept.</summary>
    /// <summary>Asked before deleting: where (which clips, in which timelines / nested sequences) the assets are used.</summary>
    public Func<IReadOnlyList<Asset>, AssetUsageInfo>? GetAssetUsage { get; set; }

    /// <summary>Called after the user confirmed: deletes the clips that use the assets, in every timeline.</summary>
    public Action<IReadOnlyList<Asset>>? RemoveAssetUsages { get; set; }

    /// <summary>Selected assets that can be placed (finished processing, or already read: they play from the original until their cache is made), in the order they appear in the panel.</summary>
    public IReadOnlyList<Asset> SelectedAssets =>
        [.. _wrap.Children.OfType<AssetCard>()
            .Where(c => (c.IsVisible && _selected.Contains(c.Asset.Id)) || IsInSelectedFolder(c)) // the selected cards, and everything inside the selected folders
            .Where(c => c.IsUsable && c.Asset is not TrackItemAsset and not RotoItemAsset and not CaptionItemAsset and not DepthItemAsset)
            .Select(c => c.Asset)]; // a track, roto effect or SRT is never placed as a clip (see PlaceSelected)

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
        var import = new PanelButton(AssetIcons.Upload, "Import", "Import video, audio or images", accent: true);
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

        // One button toggles grid <-> list; it shows the view a click switches to (see SetViewMode)
        _viewBtn = new PanelButton(AssetIcons.List, "List view");
        _viewBtn.Click += () => SetViewMode(_viewMode == AssetViewMode.Grid ? AssetViewMode.List : AssetViewMode.Grid);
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

        // Shows the search bar (full width) in place of the type toggles; off = the toggles take the full width
        _searchBtn = new PanelButton(AssetIcons.Search, "Search assets") { Margin = new Thickness(4, 0, 0, 0) };
        _searchBtn.Click += () => SetSearchOpen(!_searchOpen, focus: true);

        var options = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto,Auto,Auto,Auto"), Margin = new Thickness(6, 0) };

        // Right after the count: Project <-> Library. The library holds assets for every project; the project is only what the open project has.
        _scopeBtn = new PanelButton(AssetIcons.Library, "Show the library (assets shared by every project)") { Margin = new Thickness(0, 0, 4, 0) };
        _scopeBtn.Click += () => SetLibraryMode(!_libraryMode);

        // Next to Import: the built-in 3D objects (cube, sphere), which need no import
        _shapeBtn = new PanelButton(AssetIcons.Plus, "Add", "Add a 3D object, text, camera, light and more") { Margin = new Thickness(4, 0, 0, 0) };
        _shapeBtn.Click += ShowShapeMenu;
        _importGroup = new StackPanel { Orientation = Orientation.Horizontal };
        _importGroup.Children.Add(import);
        _importGroup.Children.Add(_shapeBtn);
        options.Children.Add(_importGroup);
        Grid.SetColumn(_status, 1);
        options.Children.Add(_status);
        Grid.SetColumn(_scopeBtn, 2);
        options.Children.Add(_scopeBtn);
        Grid.SetColumn(_highlightBtn, 3);
        options.Children.Add(_highlightBtn);
        Grid.SetColumn(_viewBtn, 4);
        options.Children.Add(_viewBtn);
        Grid.SetColumn(_sortBtn, 5);
        options.Children.Add(_sortBtn);
        Grid.SetColumn(_searchBtn, 6);
        options.Children.Add(_searchBtn);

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
            if (string.IsNullOrEmpty(_search.Text))
                SetSearchOpen(false, focus: false); // second Escape closes the bar
            _search.Text = string.Empty;
            Focus(); // keyboard goes back to the panel
            e.Handled = true;
        };

        // The type toggles share the row equally, so they fill the whole width while the search bar is hidden
        _chipsGrid = new Grid { Margin = new Thickness(6, 0) };
        int col = 0;
        foreach (var f in Enum.GetValues<TypeFilter>())
        {
            var chip = new PanelButton(FilterIcon(f), FilterTooltip(f)) { IsActive = IsFilterOn(f), Width = double.NaN, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(col == 0 ? 0 : 2, 0, 0, 0) };
            var captured = f;
            chip.Click += () => ToggleFilter(captured);
            _chips[f] = chip;
            _chipsGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            Grid.SetColumn(chip, col++);
            _chipsGrid.Children.Add(chip);
        }

        // Search bar and toggles occupy the same cell; exactly one is visible (see SetSearchOpen)
        _search.Margin = new Thickness(6, 0);
        var searchGrid = new Grid();
        searchGrid.Children.Add(_chipsGrid);
        searchGrid.Children.Add(_search);
        SetSearchOpen(false, focus: false, save: false);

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
            Content = new StackPanel { Children = { BuildFolderBar(), _wrap } }, // the folders on top of the cards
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

        // The library's own view sits over the project's (same cell): exactly one of them shows (see SetLibraryMode)
        var libraryView = BuildLibraryView();
        Grid.SetRow(libraryView, 1); // under the list header: it stays, its column titles sort the library too
        body.Children.Add(libraryView);

        _scroll.PropertyChanged += (_, e) =>
        {
            if (e.Property == BoundsProperty)
                UpdateRowWidths();
        };
        UpdateSortUi();

        Content = _blueprint;

        KeyDown += OnPanelKeyDown;

        // A press anywhere in this panel makes it the focused panel (like the other panels do), so Ctrl+X / Ctrl+V reach it and are not taken for the timeline's
        AddHandler(PointerPressedEvent, (_, _) => SparkyContext.FocusedPanel = AppPanel.Assets, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        SetupFileDrop();

        // Typing in the search box must not keep the keyboard once the timeline is clicked
        SparkyContext.FocusedPanelChanged += OnFocusedPanelChanged;

        // Follow every import (ours and anyone else's, e.g. the startup samples) and every removal ...
        Core.Instance.Progress += OnCoreProgress;
        Core.Instance.Removed += OnCoreRemoved;
        Core.Instance.Renamed += OnCoreRenamed;
        Core.Instance.ModelChanged += OnCoreModelChanged;
        SparkyEdit.Tracking.TrackLibrary.Changed += OnTrackLibraryChanged;
        SparkyEdit.RotoPanel.RotoLibrary.Changed += OnRotoLibraryChanged;
        SparkyEdit.TranscribePanel.TranscriptStore.Changed += OnCaptionStoreChanged;
        SparkyContext.ActiveProjectChanged += OnCaptionStoreChanged; // another project: another Transcripts folder
        SparkyEdit.DepthPanel.DepthStore.Changed += OnDepthStoreChanged;
        SparkyContext.ActiveProjectChanged += OnDepthStoreChanged;   // another project: another Depth folder
        AssetPanelContext.Instance.Changed += RefreshToolTips;

        // ... and show what the core already knows about
        var known = Core.Instance.GetProjectItems();
        foreach (var asset in known.Videos.Cast<Asset>().Concat(known.Audios).Concat(known.Images.Where(i => !QuadCarrier.IsEmitter(i))).Concat(known.Sequences).Concat(known.Primitives).Concat(known.Texts).Concat(known.Adjustments).Concat(known.Templates).Concat(known.Models).Concat(known.Customs).OrderBy(a => a.Id))
            AddCard(asset, GuessStatus(asset));
        SyncTrackCards();
        SyncRotoCards();
        SyncCaptionCards();
        SyncDepthCards();

        // Restore what the user chose last time, and follow the settings store (e.g. "Reset to defaults")
        ApplySavedPreferences();
        SettingsStore.Instance.Changed += _ => ApplySavedPreferences();

        ApplySort();
        RefreshView();
        _folderTracking = true; // cards made from now on are new assets: they go into the open folder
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
            if (s.AssetPanelSearchOpen != _searchOpen)
                SetSearchOpen(s.AssetPanelSearchOpen, focus: false, save: false);
        }
        finally
        {
            _applyingPreferences = false;
        }
    }

    /// <summary>Swaps the search bar and the type toggles in the second row. Closing the bar clears the text, so no hidden filter stays on.</summary>
    private void SetSearchOpen(bool open, bool focus, bool save = true)
    {
        _searchOpen = open;
        _search.IsVisible = open;
        _chipsGrid.IsVisible = !open;
        _searchBtn.IsActive = open;
        if (!open && !string.IsNullOrEmpty(_search.Text))
            _search.Text = string.Empty;
        if (open && focus)
            _search.Focus();
        if (save)
            SavePreferences();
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
            AssetPanelSearchOpen = _searchOpen,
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
        TextAsset => AssetStatus.Ready,
        AdjustmentAsset => AssetStatus.Ready,
        TemplateAsset => AssetStatus.Ready,
        SharedTransformAsset => AssetStatus.Ready,
        MaterialAsset => AssetStatus.Ready,
        ModelAsset { TriangleCount: > 0 } => AssetStatus.Ready,
        TrackItemAsset => AssetStatus.Ready,
        RotoItemAsset => AssetStatus.Ready,
        CaptionItemAsset => AssetStatus.Ready,
        DepthItemAsset => AssetStatus.Ready,
        CustomAsset => AssetStatus.Ready,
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
        card.IsCut = _cut.Contains(asset.Id);
        PlaceNewAsset(asset);

        // Keep import order (ids only grow)
        int index = 0;
        while (index < _wrap.Children.Count && _wrap.Children[index] is AssetCard c && OrderId(c.Asset) < OrderId(asset))
            index++;
        _wrap.Children.Insert(index, card);
        ScheduleFolderRefresh(); // the folder cards show counts and pictures of what is inside
        return card;
    }

    /// <summary>The context says tooltips may (not) show: every card follows.</summary>
    private void RefreshToolTips()
    {
        foreach (var card in _cards.Values)
            card.ApplyToolTip();
        foreach (var tile in FolderCards())
            tile.ApplyToolTip();
    }

    // =========================================================================
    // TRACKS
    // =========================================================================

    /// <summary>Import order, with the tracks after all the media (a track's own id is negative, see <see cref="TrackItemAsset"/>).</summary>
    private static long OrderId(Asset asset) => asset is TrackItemAsset track ? 1_000_000_000L + track.Track.Id : asset is RotoItemAsset roto ? 2_000_000_000L + roto.Roto.Id : asset is CaptionItemAsset caption ? 3_000_000_000L + caption.Number : asset is DepthItemAsset depth ? 4_000_000_000L + depth.Number : asset.Id;

    private void OnTrackLibraryChanged()
    {
        if (Dispatcher.UIThread.CheckAccess())
            SyncTrackCards();
        else
            Dispatcher.UIThread.Post(SyncTrackCards);
    }

    /// <summary>
    /// Makes the track cards match the project's track library: a card for every saved track, none for a track that is gone (deleted, or the project was replaced by another one),
    /// and the name of a renamed track. The tracks live in <see cref="SparkyEdit.Tracking.TrackLibrary"/>; the cards are only a view of them.
    /// </summary>
    private void SyncTrackCards()
    {
        bool changed = false;
        var tracks = SparkyEdit.Tracking.TrackLibrary.Items;

        // gone first: a project that was opened may reuse the numbers of the old tracks
        foreach (var card in _cards.Values.Where(c => c.Asset is TrackItemAsset item && !tracks.Contains(item.Track)).ToList())
        {
            _cards.Remove(card.Asset.Id);
            _wrap.Children.Remove(card);
            ScheduleFolderRefresh();
            _selected.Remove(card.Asset.Id);
            if (ReferenceEquals(_anchor, card))
                _anchor = null;
            changed = true;
        }

        foreach (var track in tracks)
        {
            if (_cards.TryGetValue(-track.Id, out var existing) && existing.Asset is TrackItemAsset current && ReferenceEquals(current.Track, track))
            {
                if (!string.Equals(current.Name, track.Name, StringComparison.Ordinal))
                {
                    current.Name = track.Name;
                    existing.RefreshName();
                    changed = true;
                }
                continue;
            }

            AddCard(new TrackItemAsset(track), AssetStatus.Ready);
            changed = true;
        }

        if (!changed)
            return;

        ApplySort();
        UpdateRowWidths();
        RefreshView();
    }

    // ROTO EFFECTS (saved rotoscopes; cards like the tracks, see RotoItemAsset)

    private void OnRotoLibraryChanged()
    {
        if (Dispatcher.UIThread.CheckAccess())
            SyncRotoCards();
        else
            Dispatcher.UIThread.Post(SyncRotoCards);
    }

    /// <summary>Makes the roto cards match the project's roto library (a card for every saved effect, none for one that is gone, renamed ones). The cards are only a view of <see cref="SparkyEdit.RotoPanel.RotoLibrary"/>.</summary>
    private void SyncRotoCards()
    {
        bool changed = false;
        var items = SparkyEdit.RotoPanel.RotoLibrary.Items;

        foreach (var card in _cards.Values.Where(c => c.Asset is RotoItemAsset item && !items.Contains(item.Roto)).ToList())
        {
            _cards.Remove(card.Asset.Id);
            _wrap.Children.Remove(card);
            ScheduleFolderRefresh();
            _selected.Remove(card.Asset.Id);
            if (ReferenceEquals(_anchor, card))
                _anchor = null;
            changed = true;
        }

        foreach (var roto in items)
        {
            if (_cards.TryGetValue(RotoItemAsset.CardId(roto.Id), out var existing) && existing.Asset is RotoItemAsset current && ReferenceEquals(current.Roto, roto))
            {
                if (!string.Equals(current.Name, roto.Name, StringComparison.Ordinal))
                {
                    current.Name = roto.Name;
                    existing.RefreshName();
                    changed = true;
                }
                continue;
            }

            AddCard(new RotoItemAsset(roto), AssetStatus.Ready);
            changed = true;
        }

        if (!changed)
            return;

        ApplySort();
        UpdateRowWidths();
        RefreshView();
    }

    // CAPTIONS (the saved SRT of every transcribed clip; cards like the tracks, see CaptionItemAsset)

    /// <summary>Running number per transcript file (makes the card id). Never reused, so a card id is never shared by two files.</summary>
    private readonly Dictionary<string, int> _captionNumbers = new(StringComparer.OrdinalIgnoreCase);

    private void OnCaptionStoreChanged()
    {
        if (Dispatcher.UIThread.CheckAccess())
            SyncCaptionCards();
        else
            Dispatcher.UIThread.Post(SyncCaptionCards);
    }

    /// <summary>Makes the SRT cards match the transcripts saved for the project (a card for every one, none for one that is gone, a fresh card when the captions or the clip name changed).</summary>
    private void SyncCaptionCards()
    {
        bool changed = false;
        var wanted = new Dictionary<int, CaptionItemAsset>();

        foreach (var transcript in SparkyEdit.TranscribePanel.TranscriptStore.List())
        {
            string key = transcript.JsonPath ?? transcript.SrtFile;
            if (!_captionNumbers.TryGetValue(key, out int number))
                _captionNumbers[key] = number = _captionNumbers.Count + 1;
            var item = new CaptionItemAsset(transcript, number);
            wanted[item.Id] = item;
        }

        foreach (var card in _cards.Values.Where(c => c.Asset is CaptionItemAsset && !wanted.ContainsKey(c.Asset.Id)).ToList())
        {
            RemoveCaptionCard(card);
            changed = true;
        }

        foreach (var item in wanted.Values)
        {
            if (_cards.TryGetValue(item.Id, out var existing))
            {
                if (existing.Asset is CaptionItemAsset current && current.Signature == item.Signature)
                    continue;
                RemoveCaptionCard(existing);
            }

            AddCard(item, AssetStatus.Ready);
            changed = true;
        }

        if (!changed)
            return;

        ApplySort();
        UpdateRowWidths();
        RefreshView();
    }

    // DEPTH (one card per video / image source that has depth; a view of the Depth folder, see DepthItemAsset)

    /// <summary>Running number per source (makes the card id). Never reused, so a card id is never shared by two sources.</summary>
    private readonly Dictionary<string, int> _depthNumbers = new(StringComparer.OrdinalIgnoreCase);

    private void OnDepthStoreChanged()
    {
        if (Dispatcher.UIThread.CheckAccess())
            SyncDepthCards();
        else
            Dispatcher.UIThread.Post(SyncDepthCards);
    }

    /// <summary>Makes the depth cards match the depth saved for the project: ONE card per source, updated (not duplicated) when more depth is generated for it, gone when its depth was deleted.</summary>
    private void SyncDepthCards()
    {
        bool changed = false;
        var wanted = new Dictionary<int, DepthItemAsset>();

        foreach (var meta in SparkyEdit.DepthPanel.DepthStore.ListSources())
        {
            if (!SparkyEdit.DepthPanel.DepthStore.TryGetSourceMedia(meta, out var record) || record == null)
                continue;
            if (!_depthNumbers.TryGetValue(meta.SourcePath, out int number))
                _depthNumbers[meta.SourcePath] = number = _depthNumbers.Count + 1;
            var item = new DepthItemAsset(meta, record, number);
            wanted[item.Id] = item;
        }

        foreach (var card in _cards.Values.Where(c => c.Asset is DepthItemAsset && !wanted.ContainsKey(c.Asset.Id)).ToList())
        {
            RemoveCaptionCard(card); // (removes any card that is not in the media pool)
            changed = true;
        }

        foreach (var item in wanted.Values)
        {
            if (_cards.TryGetValue(item.Id, out var existing))
            {
                if (existing.Asset is DepthItemAsset current && current.Signature == item.Signature)
                    continue;
                RemoveCaptionCard(existing);
            }

            AddCard(item, AssetStatus.Ready);
            changed = true;
        }

        if (!changed)
            return;

        ApplySort();
        UpdateRowWidths();
        RefreshView();
    }

    private void RemoveCaptionCard(AssetCard card)
    {
        _cards.Remove(card.Asset.Id);
        _wrap.Children.Remove(card);
        ScheduleFolderRefresh();
        _selected.Remove(card.Asset.Id);
        if (ReferenceEquals(_anchor, card))
            _anchor = null;
    }

    /// <summary>Opens the captions of the selected SRT card in the caption editor.</summary>
    private void OpenSelectedCaptions()
    {
        var selected = SelectedCards();
        if (selected.Count == 1 && selected[0].Asset is CaptionItemAsset caption)
            OpenCaptionsRequested?.Invoke(caption.JsonPath);
    }

    /// <summary>The track and roto cards look for the video behind them again (a video finished importing, or was deleted).</summary>
    private void RefreshTrackFootage()
    {
        foreach (var card in _cards.Values)
        {
            if (card.Asset is TrackItemAsset or RotoItemAsset)
                card.RefreshThumbnail();
        }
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
            // a particle emitter is part of its clips, not an item of the pool: no card (otherwise every click on a template would add a white tile)
            if (QuadCarrier.IsEmitter(snapshot.Asset))
                continue;

            if (!_cards.TryGetValue(snapshot.Asset.Id, out var card))
            {
                card = AddCard(snapshot.Asset, snapshot.Status);
                resort = true;
            }

            bool wasReady = card.IsReady;
            bool wasUsable = card.IsUsable;
            card.ApplyProgress(snapshot);
            resort |= (!wasReady && card.IsReady) || (!wasUsable && card.IsUsable); // duration / size are known now
            if (!wasReady && card.IsReady && snapshot.Asset is VideoAsset)
                RefreshTrackFootage(); // the video behind a track may be this one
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

            ScheduleFolderRefresh();
            _selected.Remove(asset.Id);
            if (ReferenceEquals(_anchor, card))
                _anchor = null;
        }

        RefreshTrackFootage(); // a track whose video was deleted keeps its path but loses the picture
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
        foreach (var tile in FolderCards())
            SetFolderSelected(tile.Path, true);
        foreach (var card in VisibleCards())
            SetSelected(card, true);
        UpdateStatus();
    }

    private void ClearSelection()
    {
        foreach (var card in _cards.Values)
            card.IsSelected = false;
        _selected.Clear();
        _selectedFolders.Clear();
        foreach (var tile in FolderCards())
            tile.IsSelected = false;
        UpdateStatus();
    }

    // =========================================================================
    // INPUT
    // =========================================================================

    private void OnBodyPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_libraryMode)
        {
            OnLibraryBodyPressed(e);
            return;
        }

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
        _marqueeFolderBase = additive ? new HashSet<string>(_selectedFolders, StringComparer.OrdinalIgnoreCase) : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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

    /// <summary>Redraws the rectangle and selects the folder and asset cards it touches (plus the ones selected before, when Ctrl / Shift was held).</summary>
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

        // Folder cards live in the folder bar above the asset cards, so their bounds are translated into the same card space
        foreach (var tile in FolderCards())
        {
            bool hit = false;
            if (tile.IsVisible && tile.TranslatePoint(default, _wrap) is { } origin)
                hit = rect.Intersects(new Rect(origin, tile.Bounds.Size));

            bool selected = hit || _marqueeFolderBase.Contains(tile.Path);
            if (tile.IsSelected != selected)
                SetFolderSelected(tile.Path, selected);
        }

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
            if (card.Asset is MaterialAsset mat)
                EditMaterial(mat);
            // A sequence opens in a timeline tab; everything else (an edited clip too: it is a clip, not a sequence) goes onto the timeline
            else if (card.Asset is SequenceAsset sequence and not EditedClipAsset && card.IsReady)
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

        if (_libraryMode)
        {
            OnLibraryKeyDown(e);
            return;
        }

        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        if (ctrl && e.Key is Key.X or Key.V)
            SparkyLogger.Log($"{e.Key} reached the asset panel (focusedPanel={SparkyContext.FocusedPanel}, cut={_cut.Count + _cutFolders.Count}, selected={SelectedCards().Count()})", "Cut", "Assets");

        switch (e.Key)
        {
            case Key.Delete:
                DeleteSelected();
                break;
            case Key.A when ctrl:
                SelectAll();
                break;
            case Key.X when ctrl:
                CutSelected();
                break;
            case Key.V when ctrl:
                PasteCut();
                break;
            case Key.C when ctrl:
                CopySelected();
                break;
            case Key.D when ctrl:
                DuplicateSelected();
                break;
            case Key.Escape:
                ClearCut();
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
        if (panel != AppPanel.Assets)
            ClearCut(); // the user went elsewhere: a pending cut is forgotten (opening another folder in this panel keeps it, that is how it gets pasted)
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
        bool anyPlaceable = selected.Any(c => c.IsUsable && c.Asset is not TrackItemAsset and not RotoItemAsset and not CaptionItemAsset and not DepthItemAsset);
        bool oneCaption = single && selected[0].Asset is CaptionItemAsset;
        bool oneDepth = single && selected[0].Asset is DepthItemAsset;
        bool oneTrack = single && selected[0].Asset is TrackItemAsset;
        bool oneRoto = single && selected[0].Asset is RotoItemAsset;
        List<Asset> offlineSelected = selected
            .Where(c => c.IsFailed && SparkyEdit.Features.MediaRelinker.IsFileBacked(c.Asset))
            .Select(c => c.Asset)
            .ToList();

        List<ContextMenuOption> options = onCard
            ?
            [
                new() { Text = "Add to Timeline at Playhead", Shortcut = "Enter", IsEnabled = anyPlaceable, OnSelected = PlaceSelected },
                new() { Text = "Relink Media…", IsEnabled = offlineSelected.Count > 0, OnSelected = () => _ = RelinkSelectedAsync(offlineSelected) },
                new() { Text = "Apply Track to Selected Clips", Shortcut = "Enter", IsEnabled = oneTrack, OnSelected = PlaceSelected },
                new() { Text = "Apply Roto Effect to Selected Clips", Shortcut = "Enter", IsEnabled = oneRoto, OnSelected = PlaceSelected },
                new() { Text = "Fix Roto Effect in Rotoscoping", IsEnabled = oneRoto, OnSelected = FixRotoSelected },
                new() { Text = "Edit Captions", Shortcut = "Enter", IsEnabled = oneCaption, OnSelected = OpenSelectedCaptions },
                new() { Text = single && selected[0].Asset is ProjectAsset ? "Open Project" : single && selected[0].Asset is EditedClipAsset ? "Open Edited Clip" : "Open Sequence", IsEnabled = single && selected[0].IsReady && selected[0].Asset is SequenceAsset, OnSelected = OpenSelectedSequence },
                new() { Text = "Reload Linked Project", IsEnabled = single && selected[0].IsReady && selected[0].Asset is ProjectAsset { LinkedFile: not null }, OnSelected = ReloadSelectedProject },
                ContextMenuOption.Separator,
                new() { Text = "Rename", Shortcut = "F2", IsEnabled = !oneCaption && !oneDepth && (single && selected[0].IsReady || single && selected[0].IsFailed), OnSelected = RenameSelected },
                new() { Text = "Reveal in Explorer", IsEnabled = single && !oneTrack && !oneRoto, OnSelected = RevealSelected },
                new() { Text = "Move to Folder…", IsEnabled = SelectedAssetIdsForMove().Count > 0, OnSelected = () => ShowMoveMenu(p, SelectedAssetIdsForMove()) },
                new() { Text = "Copy to Timeline", Shortcut = "Ctrl+C", IsEnabled = anyPlaceable, OnSelected = CopySelected },
                new() { Text = "Cut", Shortcut = "Ctrl+X", IsEnabled = SelectedAssetIdsForMove().Count > 0 || _selectedFolders.Count > 0, OnSelected = CutSelected },
                new() { Text = "Paste Here", Shortcut = "Ctrl+V", IsEnabled = HasCut, OnSelected = PasteCut },
                new() { Text = "Duplicate", Shortcut = "Ctrl+D", IsEnabled = selected.Any(IsDuplicable), OnSelected = DuplicateSelected },
                .. LibrarySaveOptions(selected),
                .. TextOptions(selected),
                .. MaterialOptions(selected),
                .. ModelOptions(selected),
                ContextMenuOption.Separator,
                new() { Text = $"Delete {plural}", Shortcut = "Del", IsEnabled = any, OnSelected = DeleteSelected },
                ContextMenuOption.Separator,
                new() { Text = "Select All", Shortcut = "Ctrl+A", OnSelected = SelectAll },
            ]
            :
            [
                new() { Text = "Import Media…", OnSelected = () => _ = PickAndImportAsync() },
                new() { Text = "New Folder…", OnSelected = () => _ = NewFolderAsync() },
                new() { Text = "Paste Here", Shortcut = "Ctrl+V", IsEnabled = HasCut, OnSelected = PasteCut },
                new() { Text = "Sort Captions into Folders by Audio", OnSelected = SortCaptionsIntoFolders },
                new() { Text = "Add Quad", OnSelected = () => _ = AddQuadAsync() },
                new() { Text = "Add Cube", OnSelected = () => AddPrimitive(PrimitiveShape.Cube) },
                new() { Text = "Add Sphere", OnSelected = () => AddPrimitive(PrimitiveShape.Sphere) },
                new() { Text = "Add Sun", OnSelected = () => AddPrimitive(PrimitiveShape.Sun) },
                new() { Text = "Add Light", OnSelected = () => AddPrimitive(PrimitiveShape.Light) },
                new() { Text = "Add Camera", OnSelected = () => AddPrimitive(PrimitiveShape.Camera) },
                new() { Text = "Add Sky", OnSelected = () => AddPrimitive(PrimitiveShape.Sky) },
                new() { Text = "Add Text", OnSelected = AddText },
                new() { Text = "Add Adjustment Layer", OnSelected = AddAdjustment },
                new() { Text = "Add Template", OnSelected = AddTemplate },
                new() { Text = "Add Shared Transform", OnSelected = AddSharedTransform },
                new() { Text = "Add PBR Material", OnSelected = () => AddPbrMaterial() },
                ContextMenuOption.Separator,
                new() { Text = "New Project", OnSelected = NewProject },
                new() { Text = "Import Project…", OnSelected = () => _ = ImportProjectAsync() },
                new() { Text = "Collect & Package Project…", OnSelected = () => _ = SparkyEdit.Features.ProjectCollector.CollectCurrentProjectAsync() },
                ContextMenuOption.Separator,
                new() { Text = "Select All", Shortcut = "Ctrl+A", IsEnabled = _cards.Count > 0, OnSelected = SelectAll },
            ];

        ContextMenuPortal.Instance.Show(new UIPoint(p.X, p.Y), options);
    }

    private static async Task RelinkSelectedAsync(IReadOnlyList<Asset> offlineAssets)
    {
        string? folder = await SparkyEdit.Features.SparkyDialogs.PickFolderAsync("Locate missing media folder");
        if (folder == null)
            return;

        int count = await SparkyEdit.Features.MediaRelinker.RelinkFromFolderAsync(offlineAssets, folder);
        SparkyEdit.Features.NotificationPortal.Instance.Show(new SparkyEdit.Features.Notification
        {
            Type = count > 0 ? SparkyEdit.Features.NotificationType.Information : SparkyEdit.Features.NotificationType.Warning,
            Title = count > 0 ? "Media relinked" : "No matching files found",
            Content = count > 0
                ? $"Relinked {count} of {offlineAssets.Count} offline asset(s)."
                : $"Could not find matching filenames in '{folder}'.",
            DurationMs = 5000,
        });
    }

    /// <summary>"Edit Text..." for a single selected text. Nothing when the selection is not exactly one text.</summary>
    private List<ContextMenuOption> TextOptions(List<AssetCard> selected)
    {
        if (selected.Count != 1 || selected[0].Asset is not TextAsset text)
            return [];
        return [new() { Text = "Edit Text…", OnSelected = () => EditText(text) }];
    }

    private List<ContextMenuOption> MaterialOptions(List<AssetCard> selected)
    {
        if (selected.Count != 1 || selected[0].Asset is not MaterialAsset mat)
            return [];
        return [new() { Text = "Edit Material…", OnSelected = () => EditMaterial(mat) }];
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

    /// <summary>Opens the selected roto effect for fixing: its outlines become the Rotoscoping panel's result and it is put on the selected clips, so Track can redo a stretch and Update writes it back.</summary>
    private void FixRotoSelected()
    {
        var rotos = SelectedCards().Where(c => c.Asset is RotoItemAsset).Select(c => ((RotoItemAsset)c.Asset).Roto).ToList();
        if (rotos.Count != 1)
            return;
        SparkyEdit.RotoPanel.RotoSession.Instance.LoadAsset(rotos[0]);
        SparkyEdit.RotoPanel.RotoLinkCommands.ApplyToSelection(rotos[0]);
        Notify(NotificationType.Information, "Fix roto effect", "Open the Rotoscoping panel: set In / Out points around the bad frames, paint the correction, Track, then Update roto effect.");
    }

    private void PlaceSelected()
    {
        // Enter on a lone folder goes into it (like Explorer); dragging or a mixed selection places what is inside
        if (_selectedFolders.Count == 1 && _selected.Count == 0)
        {
            OpenFolder(_selectedFolders.First());
            return;
        }

        var assets = SelectedAssets;

        // A track is not a clip: Enter / double click puts it on the selected clips of the timeline, like dropping it on them
        var tracks = SelectedCards().Where(c => c.Asset is TrackItemAsset).Select(c => ((TrackItemAsset)c.Asset).Track).ToList();
        if (tracks.Count > 0 && assets.Count == 0)
        {
            if (tracks.Count == 1)
                SparkyEdit.Tracking.TrackLinkCommands.ApplyToSelection(tracks[0]);
            else
                Notify(NotificationType.Information, "Apply track", "Select one track to put it on the selected clips.");
            return;
        }

        // A roto effect is not a clip either: Enter / double click puts its cutout on the selected clips of the same video
        var rotos = SelectedCards().Where(c => c.Asset is RotoItemAsset).Select(c => ((RotoItemAsset)c.Asset).Roto).ToList();
        if (rotos.Count > 0 && assets.Count == 0)
        {
            if (rotos.Count == 1)
                SparkyEdit.RotoPanel.RotoLinkCommands.ApplyToSelection(rotos[0]);
            else
                Notify(NotificationType.Information, "Apply roto effect", "Select one roto effect to put it on the selected clips.");
            return;
        }

        // An SRT is not a clip: Enter / double click opens its captions in the editor
        var captions = SelectedCards().Where(c => c.Asset is CaptionItemAsset).Select(c => (CaptionItemAsset)c.Asset).ToList();
        if (captions.Count > 0 && assets.Count == 0)
        {
            if (captions.Count == 1)
                OpenCaptionsRequested?.Invoke(captions[0].JsonPath);
            else
                Notify(NotificationType.Information, "Edit captions", "Select one SRT to edit its captions.");
            return;
        }

        // A depth card is not a clip either: Enter / double click turns the viewer's depth view on or off
        if (SelectedCards().Any(c => c.Asset is DepthItemAsset) && assets.Count == 0)
        {
            SparkyEdit.DepthPanel.DepthView.Enabled = !SparkyEdit.DepthPanel.DepthView.Enabled;
            Notify(NotificationType.Information, "Depth view", SparkyEdit.DepthPanel.DepthView.Enabled ? "The viewer shows depth for the frames that have it." : "The viewer shows the video again.");
            return;
        }

        if (assets.Count == 0)
        {
            if (SelectedCards().Count > 0)
                Notify(NotificationType.Information, "Add to timeline", "Wait until the asset has finished processing.");
            return;
        }

        PlaceRequested?.Invoke(assets);
    }

    /// <summary>Ctrl+C: remembers the selected assets for the timeline. Ctrl+V there places them at the playhead; inside this panel nothing is copied (Ctrl+X / Ctrl+V moves, Ctrl+D duplicates).</summary>
    private void CopySelected()
    {
        var assets = SelectedAssets;
        if (assets.Count == 0)
        {
            Notify(NotificationType.Information, "Copy", "Select media to copy, then click the timeline and press Ctrl+V to add it at the playhead.");
            return;
        }

        CopyRequested?.Invoke(assets);
        Notify(NotificationType.Information, "Copy", assets.Count == 1
            ? "Copied 1 asset. Click the timeline and press Ctrl+V to add it at the playhead."
            : $"Copied {assets.Count} assets. Click the timeline and press Ctrl+V to add them at the playhead.");
    }

    /// <summary>"New Project": an empty project (its own timeline, camera and world) that is dragged onto a timeline like a video.</summary>
    private void NewProject()
    {
        try
        {
            ProjectAsset project = global::SparkyEdit.TimelinePanel.Core.ClipOperations.CreateProjectAsset();
            if (_cards.TryGetValue(project.Id, out var card))
                SelectOnly(card);
            Focus();
            OpenSequenceRequested?.Invoke(project);   // open it right away: the next thing to do is building its scene
        }
        catch (Exception ex)
        {
            Notify(NotificationType.Error, "New project", $"Could not create the project: {ex.Message}");
        }
    }

    /// <summary>"Import Project…": another project file, played here as a project (linked: only its path is saved in this file).</summary>
    private async Task ImportProjectAsync()
    {
        var top = TopLevel.GetTopLevel(this);
        if (top == null)
            return;

        IReadOnlyList<IStorageFile> files;
        try
        {
            files = await top.StorageProvider.OpenFilePickerSafeAsync(new FilePickerOpenOptions
            {
                Title = "Import a project to play as a video",
                AllowMultiple = true,
                FileTypeFilter = [new FilePickerFileType("SparkyEdit projects") { Patterns = ["*" + SparkyFormat.Extension] }],
            });
        }
        catch (Exception ex)
        {
            Notify(NotificationType.Error, "Import project", $"Could not open the file picker: {ex.Message}");
            return;
        }

        foreach (IStorageFile file in files)
        {
            string? path = file.TryGetLocalPath();
            if (string.IsNullOrEmpty(path))
                continue;

            try
            {
                ProjectAsset? project = global::SparkyEdit.TimelinePanel.Core.ClipOperations.ImportLinkedProject(path, out string? error);
                if (project == null)
                    Notify(NotificationType.Error, "Import project", error ?? "The project could not be imported.");
                else if (_cards.TryGetValue(project.Id, out var card))
                    SelectOnly(card);
            }
            catch (Exception ex)
            {
                Notify(NotificationType.Error, "Import project", $"Could not import '{Path.GetFileName(path)}': {ex.Message}");
            }
        }
    }

    /// <summary>"Reload Linked Project": reads the other project file again after it was changed.</summary>
    private void ReloadSelectedProject()
    {
        var selected = SelectedCards();
        if (selected.Count != 1 || selected[0].Asset is not ProjectAsset project)
            return;

        if (global::SparkyEdit.TimelinePanel.Core.ClipOperations.ReloadLinkedProject(project, out string? error))
            Notify(NotificationType.Information, "Reload project", $"'{project.Name}' was read again from its file.");
        else
            Notify(NotificationType.Error, "Reload project", error ?? "The project could not be read again.");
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
        if (selected.Count == 0 && _selectedFolders.Count == 1) // a single selected folder: same dialog as the context menu's "Rename…"
        {
            _ = RenameFolderAsync(_selectedFolders.First());
            return;
        }
        if (selected.Count == 1 && _selectedFolders.Count == 0 && selected[0].Asset is not CaptionItemAsset and not DepthItemAsset) // an SRT is named after its clip, a depth item after its source
            selected[0].BeginRename();
    }

    private void OnRenameCommitted(AssetCard card, string newName)
    {
        if (card.Asset is CaptionItemAsset or DepthItemAsset)
        {
            card.RefreshName(); // the name of an SRT card comes from its clip, a depth card from its source: nothing to rename
            return;
        }

        if (card.Asset is TrackItemAsset trackItem)
        {
            // the name belongs to the track of the library (the Track panel shows it too)
            SparkyEdit.Tracking.TrackLibrary.Rename(trackItem.Track.Id, newName);
            trackItem.Name = trackItem.Track.Name;
            card.RefreshName();
            ApplySort();
            RefreshView();
            return;
        }

        if (card.Asset is RotoItemAsset rotoItem)
        {
            SparkyEdit.RotoPanel.RotoLibrary.Rename(rotoItem.Roto.Id, newName);
            rotoItem.Name = rotoItem.Roto.Name;
            card.RefreshName();
            ApplySort();
            RefreshView();
            return;
        }

        card.Asset.Name = newName;
        SparkyEdit.TimelinePanel.Features.ClipSync.Instance.RefreshTitles();
        SparkyEdit.TimelinePanel.TimelineContext.Instance.ActiveCanvas?.Invalidate();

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
            SparkyPaths.RevealInFileManager(path);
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

        // Tracks are not in the media pool and have no clips to take along (the clips that follow one keep their keyframes): only the track goes
        var trackItems = selected.Where(c => c.Asset is TrackItemAsset).Select(c => (TrackItemAsset)c.Asset).ToList();
        if (trackItems.Count > 0)
        {
            selected = [.. selected.Where(c => c.Asset is not TrackItemAsset)];
            string trackSubject = trackItems.Count == 1 ? $"\"{trackItems[0].Name}\"" : $"These {trackItems.Count} tracks";
            if (await SparkyDialogs.ConfirmAsync(
                    trackItems.Count == 1 ? "Delete track?" : $"Delete {trackItems.Count} tracks?",
                    $"{trackSubject} will be removed from the project. Clips that follow it keep their keyframes. This cannot be undone.",
                    trackItems.Count == 1 ? "Delete track" : "Delete tracks"))
            {
                foreach (var item in trackItems)
                    SparkyEdit.Tracking.TrackLibrary.Remove(item.Track.Id);
            }

            if (selected.Count == 0)
                return;
        }

        // Roto effects are not in the media pool either: only the effect goes (clips that carry its cutout keep it)
        var rotoItems = selected.Where(c => c.Asset is RotoItemAsset).Select(c => (RotoItemAsset)c.Asset).ToList();
        if (rotoItems.Count > 0)
        {
            selected = [.. selected.Where(c => c.Asset is not RotoItemAsset)];
            string rotoSubject = rotoItems.Count == 1 ? $"\"{rotoItems[0].Name}\"" : $"These {rotoItems.Count} roto effects";
            if (await SparkyDialogs.ConfirmAsync(
                    rotoItems.Count == 1 ? "Delete roto effect?" : $"Delete {rotoItems.Count} roto effects?",
                    $"{rotoSubject} will be removed from the project. Clips that carry it keep their cutout. This cannot be undone.",
                    rotoItems.Count == 1 ? "Delete roto effect" : "Delete roto effects"))
            {
                foreach (var item in rotoItems)
                    SparkyEdit.RotoPanel.RotoLibrary.Remove(item.Roto.Id);
            }

            if (selected.Count == 0)
                return;
        }

        // SRT cards are not in the media pool: deleting one removes the saved transcript (SRT + metadata); Text clips already made stay
        var captionItems = selected.Where(c => c.Asset is CaptionItemAsset).Select(c => (CaptionItemAsset)c.Asset).ToList();
        if (captionItems.Count > 0)
        {
            selected = [.. selected.Where(c => c.Asset is not CaptionItemAsset)];
            string captionSubject = captionItems.Count == 1 ? $"\"{captionItems[0].Name}\"" : $"These {captionItems.Count} caption files";
            if (await SparkyDialogs.ConfirmAsync(
                    captionItems.Count == 1 ? "Delete captions?" : $"Delete {captionItems.Count} caption files?",
                    $"{captionSubject} will be deleted from the Transcripts folder together with the saved transcript. Text clips already on the timeline stay. This cannot be undone.",
                    captionItems.Count == 1 ? "Delete captions" : "Delete caption files"))
            {
                foreach (var item in captionItems)
                    SparkyEdit.TranscribePanel.TranscriptStore.DeleteFiles(item.JsonPath);
            }

            if (selected.Count == 0)
                return;
        }

        // Depth cards are not in the media pool: deleting one removes the depth made for that source (its depth video and cached frames); the source itself is untouched
        var depthItems = selected.Where(c => c.Asset is DepthItemAsset).Select(c => (DepthItemAsset)c.Asset).ToList();
        if (depthItems.Count > 0)
        {
            selected = [.. selected.Where(c => c.Asset is not DepthItemAsset)];
            string depthSubject = depthItems.Count == 1 ? $"\"{depthItems[0].Name}\"" : $"These {depthItems.Count} depth items";
            if (await SparkyDialogs.ConfirmAsync(
                    depthItems.Count == 1 ? "Delete depth?" : $"Delete {depthItems.Count} depth items?",
                    $"{depthSubject} will be deleted together with the cached depth frames, so the depth has to be generated again. The videos and images stay. This cannot be undone.",
                    depthItems.Count == 1 ? "Delete depth" : "Delete depth items"))
            {
                foreach (var item in depthItems)
                    SparkyEdit.DepthPanel.DepthStore.Clear(item.OriginalSourcePath, item.ModelId, item.ProcessRes);
            }

            if (selected.Count == 0)
                return;
        }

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
        bool grid = mode == AssetViewMode.Grid;
        _viewBtn.Icon = grid ? AssetIcons.List : AssetIcons.Grid; // shows where a click goes
        ToolTip.SetTip(_viewBtn, grid ? "List view" : "Grid view");
        _headerHost.IsVisible = mode == AssetViewMode.List;

        foreach (var card in _cards.Values)
            card.SetViewMode(mode);
        foreach (var card in _libCards.Values)
            card.SetViewMode(mode);

        UpdateRowWidths();
        RefreshLibraryFolders(onlyIfOpen: true); // (does not even read the library file while it is closed)
        SavePreferences();
    }

    /// <summary>
    /// List rows take the full width of the scroll area (minus the margins and the scroll bar). Grid cards keep their minimum
    /// width to decide how many fit on a row, then share what is left over equally, so every row is filled edge to edge.
    /// </summary>
    private void UpdateRowWidths()
    {
        if (_viewMode == AssetViewMode.List)
        {
            double width = Math.Max(260, _scroll.Bounds.Width - 28);
            foreach (var card in _cards.Values)
                card.SetListWidth(width);
            ApplyLibraryLayout(listWidth: width, gridWidth: 0);
            _tileWidth = width;
            ApplyFolderTileLayout();
            return;
        }

        // Same reserve as the list: 8 px left margin of the wrap + 20 px for the scroll bar. Each card also owns an 8 px right margin.
        const double CardGap = 8;
        double usable = _scroll.Bounds.Width - 28;
        if (usable <= 0)
            return; // not laid out yet; the Bounds change will call us again

        int columns = Math.Max(1, (int)Math.Floor(usable / (AssetCard.CardWidth + CardGap)));
        double cardWidth = Math.Max(AssetCard.CardWidth, Math.Floor(usable / columns - CardGap));
        foreach (var card in _cards.Values)
            card.SetGridWidth(cardWidth);
        ApplyLibraryLayout(listWidth: 0, gridWidth: cardWidth);
        _tileWidth = cardWidth;
        ApplyFolderTileLayout();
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
        TypeFilter.Text => AssetIcons.Text,
        TypeFilter.ThreeD => AssetIcons.Cube,
        TypeFilter.Track => SparkyEdit.TrackPanel.TrackIcons.Path,
        TypeFilter.Matte => SparkyEdit.RotoPanel.RotoIcons.Cutout,
        TypeFilter.Effects => AssetIcons.Adjustment,
        TypeFilter.Sequence => AssetIcons.Sequence,
        _ => AssetIcons.All,
    };

    private static string FilterTooltip(TypeFilter f) => f switch
    {
        TypeFilter.Video => "Video (click to add or remove)",
        TypeFilter.Audio => "Audio (click to add or remove)",
        TypeFilter.Image => "Images (click to add or remove)",
        TypeFilter.Text => "Text and subtitles (click to add or remove)",
        TypeFilter.ThreeD => "3D objects and models (click to add or remove)",
        TypeFilter.Track => "Tracks (click to add or remove)",
        TypeFilter.Matte => "Mattes / roto (click to add or remove)",
        TypeFilter.Effects => "Adjustment layers and shared transforms (click to add or remove)",
        TypeFilter.Sequence => "Sequences and projects (click to add or remove)",
        _ => "All media (clears the filter)",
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
        ApplyLibrarySort(); // the library's cards follow the same sort
        var cards = _cards.Values;
        var primary = _sortKey switch
        {
            SortKey.Name => OrderBy(cards, c => c.Asset.Name, StringComparer.OrdinalIgnoreCase),
            SortKey.Type => OrderBy(cards, c => (int)c.Asset.Type),
            SortKey.Duration => OrderBy(cards, c => c.Duration),
            SortKey.Size => OrderBy(cards, c => c.FileSizeBytes),
            _ => OrderBy(cards, c => OrderId(c.Asset)),
        };

        var ordered = primary
            .ThenBy(c => c.Asset.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => OrderId(c.Asset))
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
            new() { Text = "Add Quad", IconDraw = AssetIcons.Image, OnSelected = () => _ = AddQuadAsync() },
            new() { Text = "Add Cube", IconDraw = AssetIcons.Cube, OnSelected = () => AddPrimitive(PrimitiveShape.Cube) },
            new() { Text = "Add Sphere", IconDraw = AssetIcons.Sphere, OnSelected = () => AddPrimitive(PrimitiveShape.Sphere) },
            new() { Text = "Add Sun", IconDraw = AssetIcons.Sun, OnSelected = () => AddPrimitive(PrimitiveShape.Sun) },
            new() { Text = "Add Light", IconDraw = AssetIcons.Light, OnSelected = () => AddPrimitive(PrimitiveShape.Light) },
            new() { Text = "Add Camera", IconDraw = AssetIcons.Camera, OnSelected = () => AddPrimitive(PrimitiveShape.Camera) },
            new() { Text = "Add Sky", IconDraw = AssetIcons.Sky, OnSelected = () => AddPrimitive(PrimitiveShape.Sky) },
            ContextMenuOption.Separator,
            new() { Text = "Add Text", IconDraw = AssetIcons.Text, OnSelected = AddText },
            new() { Text = "Add Adjustment Layer", IconDraw = AssetIcons.Adjustment, OnSelected = AddAdjustment },
            new() { Text = "Add Template", IconDraw = AssetIcons.Template, OnSelected = AddTemplate },
            new() { Text = "Add Shared Transform", IconDraw = AssetIcons.SharedTransform, OnSelected = AddSharedTransform },
            new() { Text = "Add PBR Material", IconDraw = AssetIcons.Sphere, OnSelected = () => AddPbrMaterial() },
        ]);
    }

    /// <summary>Adds a new text to the pool (ready at once, like a primitive), selects it and opens the text editor so it can be typed.</summary>
    private void AddText()
    {
        var used = new HashSet<string>(
            Core.Instance.GetProjectItems().Texts.Select(t => t.Name), StringComparer.OrdinalIgnoreCase);
        string name = "Text";
        for (int i = 2; used.Contains(name); i++)
            name = $"Text {i}";

        var asset = new TextAsset { Name = name };
        Core.Instance.Add(asset);

        if (_cards.TryGetValue(asset.Id, out var card))
            SelectOnly(card);

        // On the timeline at the playhead straight away, so the text is on screen while it is typed
        global::SparkyEdit.TimelinePanel.Features.AssetPlacement.PlaceAtPlayhead([asset]);

        EditText(asset);
    }

    /// <summary>
    /// Adds an adjustment layer to the pool (ready at once, nothing to import) and selects it. Drag it onto the timeline like any asset, then drop effects of the Effects panel on its clip:
    /// they apply to everything under it (the whole 3D scene, and the 2D layers on lower tracks).
    /// </summary>
    private void AddAdjustment()
    {
        var used = new HashSet<string>(
            Core.Instance.GetProjectItems().Adjustments.Select(a => a.Name), StringComparer.OrdinalIgnoreCase);
        string name = "Adjustment Layer";
        for (int i = 2; used.Contains(name); i++)
            name = $"Adjustment Layer {i}";

        var asset = new AdjustmentAsset { Name = name };
        Core.Instance.Add(asset);

        if (_cards.TryGetValue(asset.Id, out var card))
            SelectOnly(card);
        Focus();
    }

    /// <summary>
    /// Adds a template clip to the pool (ready at once, nothing to import) and selects it. Drag it onto the timeline and edit its effects; other clips can inherit from it live.
    /// </summary>
    private void AddTemplate()
    {
        var used = new HashSet<string>(
            Core.Instance.GetProjectItems().Templates.Select(a => a.Name), StringComparer.OrdinalIgnoreCase);
        string name = "Template";
        for (int i = 2; used.Contains(name); i++)
            name = $"Template {i}";

        var asset = new TemplateAsset { Name = name };
        Core.Instance.Add(asset);

        if (_cards.TryGetValue(asset.Id, out var card))
            SelectOnly(card);
        Focus();
    }

    /// <summary>
    /// Adds a shared transform to the pool (ready at once, nothing to import) and selects it. Drag it onto clips of the timeline: the clips that have it move, rotate and scale together,
    /// and its controls (shown in Effect Controls on any member) change it for all of them. A second group is a second asset.
    /// </summary>
    private void AddSharedTransform()
    {
        var asset = global::SparkyEdit.TimelinePanel.Core.SharedTransforms.Create();

        if (_cards.TryGetValue(asset.Id, out var card))
            SelectOnly(card);
        Focus();
    }

    private void AddPbrMaterial(PbrMaterialPreset? preset = null)
    {
        var used = new HashSet<string>(
            Core.Instance.GetProjectItems().Materials.Select(m => m.Name), StringComparer.OrdinalIgnoreCase);
        PbrMaterialPreset chosen = preset ?? PbrMaterialPresets.All[0];
        string baseName = chosen.Name;
        string name = baseName;
        for (int i = 2; used.Contains(name); i++)
            name = $"{baseName} {i}";

        var asset = PbrMaterialPresets.Create(chosen, name);
        Core.Instance.Add(asset);

        if (_cards.TryGetValue(asset.Id, out var card))
            SelectOnly(card);
        EditMaterial(asset);
    }

    private void EditMaterial(MaterialAsset asset)
    {
        MaterialEditorWindow.Show(TopLevel.GetTopLevel(this) as Window, asset, () =>
        {
            if (_cards.TryGetValue(asset.Id, out var card))
                card.RefreshThumbnail();
        });
    }

    /// <summary>Opens the text editor window on a text asset; the card's picture is drawn again when the text changes.</summary>
    private void EditText(TextAsset asset)
    {
        TextEditWindow.Show(TopLevel.GetTopLevel(this) as Window, asset, () =>
        {
            if (_cards.TryGetValue(asset.Id, out var card))
                card.RefreshThumbnail();
        });
    }

    /// <summary>
    /// Adds a Quad: a plain white picture (see <see cref="QuadCarrier"/>) that takes a generator effect of the Effects panel (category "Generate": stripes, squares ...). It is an ordinary image asset,
    /// so it goes through the normal import (metadata, thumbnail, save / load) and its clip has the same 2D / 3D switch as any picture. Every Quad gets a carrier file of its own
    /// (Quad.png, Quad 2.png ...) because the asset panel does not take one file twice.
    /// </summary>
    private async Task AddQuadAsync()
    {
        string path;
        try
        {
            int n = 1;
            while (true)
            {
                string fileName = n == 1 ? "Quad.png" : $"Quad {n}.png";
                string candidate = Path.Combine(QuadCarrier.Folder, fileName);
                bool used = _cards.Values.Any(c => string.Equals(c.Asset.SourcePath, candidate, StringComparison.OrdinalIgnoreCase));
                if (!used)
                {
                    path = QuadCarrier.Ensure(fileName);
                    break;
                }
                n++;
            }
        }
        catch (Exception ex)
        {
            Notify(NotificationType.Error, "Add Quad", $"Could not create the quad's picture: {ex.Message}");
            return;
        }

        await ImportAsync([path]);

        AssetCard? card = _cards.Values.FirstOrDefault(c => string.Equals(c.Asset.SourcePath, path, StringComparison.OrdinalIgnoreCase));
        if (card != null)
            SelectOnly(card);
        Focus();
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
            chip.IsActive = IsFilterOn(f);
        RefreshView();
        SavePreferences();
    }

    /// <summary>All lights up while no other toggle is on; any other toggle lights up while it is part of the filter.</summary>
    private bool IsFilterOn(TypeFilter f) => f == TypeFilter.All ? _filter == TypeFilter.All : (_filter & f) != 0;

    /// <summary>A toggle adds its type to the filter or takes it out again; switching the last one off is the same as All. All itself clears the filter.</summary>
    private void ToggleFilter(TypeFilter f) => SetFilter(f == TypeFilter.All ? TypeFilter.All : _filter ^ f);

    /// <summary>The toggle that stands for an asset type (0 = none: the asset only shows while no toggle is on).</summary>
    private static TypeFilter FilterOf(AssetType t) => t switch
    {
        AssetType.Video => TypeFilter.Video,
        AssetType.Audio => TypeFilter.Audio,
        AssetType.Image => TypeFilter.Image,
        AssetType.Text => TypeFilter.Text,
        AssetType.ThreeD => TypeFilter.ThreeD,
        AssetType.Material => TypeFilter.ThreeD,
        AssetType.Track => TypeFilter.Track,
        AssetType.Roto => TypeFilter.Matte,
        AssetType.Caption => TypeFilter.Text, // SRT files show with the text and subtitles
        AssetType.Depth => TypeFilter.Video,  // a depth video shows with the videos
        AssetType.AdjustmentLayer => TypeFilter.Effects,
        AssetType.Template => TypeFilter.Effects,
        AssetType.SharedTransform => TypeFilter.Effects,
        AssetType.Transition => TypeFilter.Effects,
        AssetType.Sequence => TypeFilter.Sequence,
        AssetType.Project => TypeFilter.Sequence,   // sequences and projects share the toggle
        AssetType.EditedClip => TypeFilter.Video,   // an edited clip is clips of a video / audio / picture: it shows with the video (the "all" filter shows everything)
        _ => TypeFilter.All,
    };

    /// <summary>The toggle of an asset: its type's, except an edited clip that is only sound (it shows with the audio).</summary>
    private static TypeFilter FilterOf(Asset asset) => asset is EditedClipAsset { NeedsVideoLane: false } ? TypeFilter.Audio : FilterOf(asset.Type);

    private bool Matches(AssetCard card)
    {
        if (_filter != TypeFilter.All && (_filter & FilterOf(card.Asset)) == 0)
            return false;

        var query = _search.Text?.Trim();
        if (string.IsNullOrEmpty(query))
            return string.Equals(AssetFolders.FolderOf(card.Asset.Id), _folder, StringComparison.OrdinalIgnoreCase); // only what is in the open folder
        return card.Asset.Name.Contains(query, StringComparison.OrdinalIgnoreCase); // a search looks in every folder
    }

    private void RefreshView()
    {
        if (_libraryMode)
        {
            RefreshLibraryView();
            return;
        }

        int visible = 0;
        foreach (var card in _cards.Values)
        {
            bool show = Matches(card);
            card.IsVisible = show;
            if (show) visible++;
        }

        bool searching = !string.IsNullOrWhiteSpace(_search.Text);
        if (_folderBar != null)
            _folderBar.IsVisible = !searching; // a search spans every folder: no breadcrumb, no folder tiles
        bool hasFolders = !searching && AssetFolders.Children(_folder).Count > 0;
        if (_cards.Count == 0 && _folder.Length == 0)
        {
            _empty.Text = "No media yet\nClick + or drop files here";
            _empty.IsVisible = !hasFolders;
        }
        else if (visible == 0)
        {
            _empty.Text = searching || _folder.Length == 0 ? "No assets match" : "This folder is empty\nDrop files or folders here, or move assets in with right click";
            _empty.IsVisible = !hasFolders;
        }
        else
        {
            _empty.IsVisible = false;
        }

        UpdateStatus(visible);
    }

    private void UpdateStatus(int? visibleCount = null)
    {
        if (_libraryMode)
        {
            UpdateLibraryStatus();
            return;
        }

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
        SelectionChanged?.Invoke(SelectedAssets);

        int processing = _cards.Values.Count(c => c.IsBusy);
        if (processing > 0)
        {
            _status.Foreground = ThemeColors.Cyan[9];
            _status.Text = $"Importing {processing}…";
            return;
        }

        int total = _cards.Count;
        int visible = visibleCount ?? _cards.Values.Count(c => c.IsVisible);
        int selected = SelectedCards().Count + _selectedFolders.Count;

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
            files = await top.StorageProvider.OpenFilePickerSafeAsync(new FilePickerOpenOptions
            {
                Title = "Import media",
                AllowMultiple = true,
                FileTypeFilter =
                [
                    new FilePickerFileType("All media") { Patterns = [.. Patterns(Core.VideoExtensions, Core.AudioExtensions, Core.ImageExtensions, ModelImporter.SourceExtensions), "*.spcustom"] },
                    new FilePickerFileType("Video") { Patterns = Patterns(Core.VideoExtensions) },
                    new FilePickerFileType("Audio") { Patterns = Patterns(Core.AudioExtensions) },
                    new FilePickerFileType("Images") { Patterns = Patterns(Core.ImageExtensions) },
                    new FilePickerFileType("3D models (glTF zip, .gltf, .glb)") { Patterns = Patterns(ModelImporter.SourceExtensions) },
                    new FilePickerFileType("Custom clips (.spcustom)") { Patterns = ["*.spcustom"] },
                ],
            });
        }
        catch (Exception ex)
        {
            // The desktop portal can refuse (e.g. Linux: the app's primary group differs from the login group, so the
            // portal may not read /proc/<pid>/root). Don't leave the user stuck: import the project's own custom clips.
            var fallback = FindNewProjectCustomClips();
            if (fallback.Count > 0)
            {
                Notify(NotificationType.Warning, "Import",
                    $"The file picker is unavailable ({ex.Message.Split('\n')[0]}). Importing {fallback.Count} custom clip(s) found in the project's custom folder instead.");
                await ImportAsync(fallback);
                return;
            }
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

    /// <summary>.spcustom manifests under "&lt;project folder&gt;/custom" that are not part of the project yet.</summary>
    private static List<string> FindNewProjectCustomClips()
    {
        var result = new List<string>();
        try
        {
            string? projectFile = SparkyEdit.Features.SaveService.Instance.CurrentPath;
            string? projectDir = string.IsNullOrEmpty(projectFile) ? null : Path.GetDirectoryName(projectFile);
            if (projectDir == null)
                return result;
            string customDir = Path.Combine(projectDir, "custom");
            if (!Directory.Exists(customDir))
                return result;

            var known = new HashSet<string>(
                Core.Instance.GetProjectItems().Customs.Select(c => c.SourcePath ?? ""),
                StringComparer.OrdinalIgnoreCase);
            foreach (string f in Directory.EnumerateFiles(customDir, "*.spcustom", SearchOption.AllDirectories))
            {
                string full = Path.GetFullPath(f);
                if (!known.Contains(full))
                    result.Add(full);
            }
        }
        catch
        {
            // best effort only
        }
        return result;
    }

    private static string[] Patterns(params HashSet<string>[] sets) =>
        [.. sets.SelectMany(s => s).Select(ext => "*" + ext)];

    /// <summary>Imports files through the core. Cards appear immediately and follow the core's progress events.</summary>
    public Task ImportAsync(IReadOnlyList<string> paths) => ImportAsync(paths, null);

    /// <summary>Same, and every file in <paramref name="folderOf"/> (full path -> panel folder) is put in its folder once it is imported (null = no folders).</summary>
    public async Task ImportAsync(IReadOnlyList<string> paths, IReadOnlyDictionary<string, string>? folderOf)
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
            if (folderOf != null)
                PlaceImported(folderOf); // the folders of a dropped folder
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
            string reason = a.ErrorMessage ?? "Processing failed.";

            // It was read before it failed, so it may sit on the timeline already: it still plays from the original file, without proxy, thumbnails or waveform
            if (a.Usable)
                reason += " The file may already be on the timeline: it plays from the original, without proxy, thumbnails or waveform.";

            Notify(NotificationType.Error, title, reason);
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
