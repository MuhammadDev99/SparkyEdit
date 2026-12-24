namespace SparkyEdit.AssetPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SparkyEdit.Features;
using SparkyEdit.Themes;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

/// <summary>
/// The LIBRARY side of the Assets panel. A button next to the item count switches the panel between the open project's assets and the library (assets and folders that
/// belong to no project and show in every one). Right click an asset or a folder of the project and choose Save to Library to copy it in (the library keeps each thing once);
/// right click in the library and choose Add to Project to copy it into the open project. The library has its own folders; search, type filters, sort and grid / list work in both.
/// </summary>
public sealed partial class AssetPanelControl
{
    private bool _libraryMode;
    private readonly Dictionary<int, AssetCard> _libCards = [];
    private readonly HashSet<int> _libSelected = [];
    private readonly HashSet<string> _libSelectedFolders = new(StringComparer.OrdinalIgnoreCase);
    private string _libFolder = string.Empty;
    private AssetCard? _libAnchor;
    private double _libTileWidth;

    private Grid? _libHost;
    private ScrollViewer? _libScroll;
    private StackPanel? _libBar;
    private StackPanel? _libCrumbs;
    private WrapPanel? _libTiles;
    private WrapPanel? _libWrap;
    private TextBlock? _libEmpty;

    // =========================================================================
    // BUILDING
    // =========================================================================

    private Control BuildLibraryView()
    {
        _libCrumbs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var newFolder = new PanelButton("+ Folder");
        ToolTip.SetTip(newFolder, "New library folder here");
        newFolder.Click += () => _ = NewLibraryFolderAsync();

        var linkFolder = new PanelButton("+ Link Folder");
        ToolTip.SetTip(linkFolder, "Link a folder on disk (e.g. SFX or meme folder) across every project without importing everything up front");
        linkFolder.Click += () => _ = LinkDiskFolderAsync();

        var libActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(8, 0, 0, 0), Children = { newFolder, linkFolder } };

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Height = 26 };
        row.Children.Add(_libCrumbs);
        Grid.SetColumn(libActions, 1);
        row.Children.Add(libActions);

        _libTiles = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        _libBar = new StackPanel { Margin = new Thickness(8, 6, 8, 0), Children = { row, _libTiles } };
        _libWrap = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 8, 0, 0) };
        _linkedWrap = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 8, 0, 0), IsVisible = false };
        _linkedMoreBtn = new Button
        {
            Content = "Show more",
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 12),
            Padding = new Thickness(14, 5),
            Background = ThemeColors.Neutral[3],
            Foreground = ThemeColors.Neutral[15],
            BorderBrush = ThemeColors.Neutral[5],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            IsVisible = false,
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        _linkedMoreBtn.Click += (_, _) =>
        {
            _linkedShownLimit += LinkedPageSize;
            RefreshLibraryView();
        };

        _libScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            Content = new StackPanel { Children = { _libBar, _libWrap, _linkedWrap, _linkedMoreBtn } },
        };
        _libScroll.PropertyChanged += (_, e) =>
        {
            if (e.Property == BoundsProperty && _libraryMode)
                UpdateRowWidths();
        };

        _libEmpty = new TextBlock
        {
            FontSize = 12,
            Foreground = ThemeColors.Neutral[8],
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };

        // Opaque, so it hides the project's cards under it and so empty space can be pressed (marquee-less: a press there clears the selection)
        _libHost = new Grid { Background = ThemeColors.Neutral[1], IsVisible = false };
        _libHost.Children.Add(_libScroll);
        _libHost.Children.Add(_libEmpty);

        AssetLibrary.Changed += () => Dispatcher.UIThread.Post(OnLibraryChanged);
        LinkedFoldersStore.Changed += () => Dispatcher.UIThread.Post(OnLibraryChanged);
        return _libHost;
    }

    // =========================================================================
    // PROJECT <-> LIBRARY
    // =========================================================================

    private void SetLibraryMode(bool on)
    {
        if (_libraryMode == on || _libHost == null)
            return;

        if (on)
            ClearSelection(); // the project's selection (and its highlight on the timeline) ends here
        else
        {
            LibraryClearSelection();
            StopLinkedFolderWatch();
            LinkedAudioPreview.Stop();
        }

        _libraryMode = on;
        _libHost.IsVisible = on;
        _importGroup.IsVisible = !on;      // Import / Add work on the project
        _highlightBtn.IsVisible = !on;     // the timeline only knows project assets
        if (on)
            _empty.IsVisible = false;      // the project's "no media yet" text (RefreshView brings it back)

        // The button shows where a click goes, and is lit while the library is open
        _scopeBtn.Icon = on ? AssetIcons.ProjectBox : AssetIcons.Library;
        _scopeBtn.IsActive = on;
        ToolTip.SetTip(_scopeBtn, on ? "Back to this project's assets" : "Show the library (assets shared by every project)");

        if (on)
        {
            SyncLibraryCards();
            UpdateRowWidths();
        }
        RefreshView();
    }

    private void OnLibraryChanged()
    {
        if (!_libraryMode)
            return; // the cards are made again when the library is opened
        SyncLibraryCards();
        UpdateRowWidths();
        RefreshLibraryView();
    }

    /// <summary>Makes the library's cards match the library (a card for every asset, none for one that is gone).</summary>
    private void SyncLibraryCards()
    {
        if (_libWrap == null)
            return;

        IReadOnlyList<Asset> assets = AssetLibrary.Assets;
        HashSet<int> ids = [.. assets.Select(a => a.Id)];

        foreach (int gone in _libCards.Keys.Where(k => !ids.Contains(k)).ToList())
        {
            _libWrap.Children.Remove(_libCards[gone]);
            _libCards.Remove(gone);
            _libSelected.Remove(gone);
        }

        foreach (Asset asset in assets)
        {
            string? why = AssetLibrary.FailureOf(asset.Id);
            if (_libCards.TryGetValue(asset.Id, out AssetCard? old))
            {
                // The library makes its asset objects again after every change: a card of an unchanged asset stays, a changed one is made again
                if (old.Asset.Name == asset.Name && old.Asset.GetType() == asset.GetType() && old.IsFailed == (why != null) && !LibraryAssetChanged(old.Asset, asset))
                    continue;
                _libWrap.Children.Remove(old);
                _libCards.Remove(asset.Id);
            }

            var card = new AssetCard(asset, why == null ? AssetStatus.Ready : AssetStatus.Failed);
            if (why != null)
                card.ApplyProgress(new AssetProgressUpdate(asset, AssetStatus.Failed, ProcessingStage.Failed, 0.0, ErrorMessage: why));
            card.SetViewMode(_viewMode);
            card.Pressed += OnLibraryCardPressed;
            card.DragStarted += OnLibraryCardDragStarted;
            card.Clicked += OnLibraryCardClicked;
            card.IsSelected = _libSelected.Contains(asset.Id);
            _libCards[asset.Id] = card;
            _libWrap.Children.Add(card);
        }

        ApplyLibrarySort();
    }

    /// <summary>True when the two objects of one library asset differ in something the card shows (text wording, sequence length, model settings).</summary>
    private static bool LibraryAssetChanged(Asset before, Asset after) => (before, after) switch
    {
        (TextAsset a, TextAsset b) => a.RenderKey != b.RenderKey,
        (SequenceAsset a, SequenceAsset b) => a.DurationFrames != b.DurationFrames,
        (ModelAsset a, ModelAsset b) => a.TextureFilter != b.TextureFilter || a.SizeMultiplier != b.SizeMultiplier,
        _ => false,
    };

    /// <summary>The same order the project's cards have (the sort button and the list header decide).</summary>
    private void ApplyLibrarySort()
    {
        if (_libWrap == null)
            return;

        IEnumerable<AssetCard> cards = _libCards.Values;
        IOrderedEnumerable<AssetCard> primary = _sortKey switch
        {
            SortKey.Name => OrderBy(cards, c => c.Asset.Name, StringComparer.OrdinalIgnoreCase),
            SortKey.Type => OrderBy(cards, c => (int)c.Asset.Type),
            SortKey.Duration => OrderBy(cards, c => c.Duration),
            SortKey.Size => OrderBy(cards, c => c.FileSizeBytes),
            _ => OrderBy(cards, c => c.Asset.Id),
        };

        List<AssetCard> ordered = [.. primary.ThenBy(c => c.Asset.Name, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.Asset.Id)];
        if (ordered.SequenceEqual(_libWrap.Children.OfType<AssetCard>()))
            return;

        _libWrap.Children.Clear();
        _libWrap.Children.AddRange(ordered);
    }

    /// <summary>Gives the library's cards and folder cards the width the project's have (called from <c>UpdateRowWidths</c>).</summary>
    private void ApplyLibraryLayout(double listWidth, double gridWidth)
    {
        if (listWidth > 0)
        {
            foreach (AssetCard card in _libCards.Values)
                card.SetListWidth(listWidth);
            _libTileWidth = listWidth;
        }
        else if (gridWidth > 0)
        {
            foreach (AssetCard card in _libCards.Values)
                card.SetGridWidth(gridWidth);
            _libTileWidth = gridWidth;
        }

        if (_libTiles == null)
            return;
        foreach (FolderCard tile in _libTiles.Children.OfType<FolderCard>())
        {
            tile.SetViewMode(_viewMode);
            if (_libTileWidth > 0)
            {
                tile.SetGridWidth(_libTileWidth);
                tile.SetListWidth(_libTileWidth);
            }
        }
    }

    // =========================================================================
    // SHOWING
    // =========================================================================

    private bool LibraryMatches(AssetCard card)
    {
        if (_filter != TypeFilter.All && (_filter & FilterOf(card.Asset)) == 0)
            return false;

        string? query = _search.Text?.Trim();
        if (string.IsNullOrEmpty(query))
            return string.Equals(AssetLibrary.FolderOf(card.Asset.Id), _libFolder, StringComparison.OrdinalIgnoreCase); // only what is in the open folder
        return card.Asset.Name.Contains(query, StringComparison.OrdinalIgnoreCase); // a search looks in every folder
    }

    private void RefreshLibraryView()
    {
        if (_libWrap == null || _libEmpty == null)
            return;

        if (_linkedRoot != null)
        {
            RefreshLinkedFolderView();
            return;
        }

        _libWrap.IsVisible = true;
        if (_linkedWrap != null)
            _linkedWrap.IsVisible = false;
        if (_linkedMoreBtn != null)
            _linkedMoreBtn.IsVisible = false;

        if (_libFolder.Length > 0 && !AssetLibrary.FolderExists(_libFolder))
            _libFolder = string.Empty; // the open folder was deleted

        int visible = 0;
        foreach (AssetCard card in _libCards.Values)
        {
            bool show = LibraryMatches(card);
            card.IsVisible = show;
            if (show)
                visible++;
        }

        bool searching = !string.IsNullOrWhiteSpace(_search.Text);
        RefreshLibraryFolders();
        if (!searching && _libFolder.Length == 0)
            AppendLinkedRootTiles();
        if (_libBar != null)
            _libBar.IsVisible = !searching; // a search spans every folder: no breadcrumb, no folder cards

        if (searching && LinkedFoldersStore.Folders.Count > 0)
            RefreshLinkedSearchAtRoot(_search.Text!.Trim());

        bool hasFolders = !searching && (AssetLibrary.Children(_libFolder).Count > 0 || (_libFolder.Length == 0 && LinkedFoldersStore.Folders.Count > 0));
        bool hasLinkedSearchHits = searching && _linkedWrap is { IsVisible: true, Children.Count: > 0 };
        if (_libCards.Count == 0 && AssetLibrary.AllFolders().Count == 0 && LinkedFoldersStore.Folders.Count == 0)
            _libEmpty.Text = "The library is empty\nClick + Link Folder to attach a folder on disk,\nor right click an asset in a project and choose Save to Library";
        else if (visible == 0 && !hasLinkedSearchHits)
            _libEmpty.Text = searching || _libFolder.Length == 0 ? "No assets match" : "This folder is empty\nMove assets in with right click";
        _libEmpty.IsVisible = visible == 0 && !hasFolders && !hasLinkedSearchHits;

        UpdateLibraryStatus();
    }

    private void UpdateLibraryStatus()
    {
        int total = _libCards.Count;
        int visible = _libCards.Values.Count(c => c.IsVisible);
        int selected = _libSelected.Count + _libSelectedFolders.Count;

        _status.Foreground = ThemeColors.Neutral[9];
        string count = total == 0 ? "Library"
            : visible == total ? "Library  ·  " + (total == 1 ? "1 item" : $"{total} items")
            : $"Library  ·  {visible} of {total}";
        _status.Text = selected > 0 ? $"{selected} selected  ·  {count}" : count;
    }

    // ---- folders ----

    private void RefreshLibraryFolders()
    {
        if (_libTiles == null || _libCrumbs == null)
            return;

        _libCrumbs.Children.Clear();
        _libCrumbs.Children.Add(LibraryCrumb("Library", string.Empty));
        string walk = string.Empty;
        if (_libFolder.Length > 0)
        {
            foreach (string part in _libFolder.Split('/'))
            {
                walk = AssetFolders.Join(walk, part);
                _libCrumbs.Children.Add(new TextBlock { Text = "›", FontSize = 11, Foreground = ThemeColors.Neutral[8], VerticalAlignment = VerticalAlignment.Center });
                _libCrumbs.Children.Add(LibraryCrumb(part, walk));
            }
        }

        IReadOnlyList<string> children = AssetLibrary.Children(_libFolder);
        _libSelectedFolders.RemoveWhere(p => !children.Contains(p, StringComparer.OrdinalIgnoreCase)); // gone, renamed or another level

        _libTiles.Children.Clear();
        foreach (string child in children)
            _libTiles.Children.Add(LibraryFolderTile(child));
        _libTiles.IsVisible = _libTiles.Children.Count > 0;
    }

    private Control LibraryCrumb(string text, string path)
    {
        bool here = string.Equals(path, _libFolder, StringComparison.OrdinalIgnoreCase);
        var label = new TextBlock
        {
            Text = text,
            FontSize = 11,
            FontWeight = here ? FontWeight.SemiBold : FontWeight.Normal,
            Foreground = here ? ThemeColors.Neutral[14] : ThemeColors.Neutral[10],
            VerticalAlignment = VerticalAlignment.Center,
        };
        var host = new Border { Padding = new Thickness(4, 2), CornerRadius = new CornerRadius(3), Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.Hand), Child = label };
        host.PointerEntered += (_, _) => host.Background = ThemeColors.Neutral[3];
        host.PointerExited += (_, _) => host.Background = Brushes.Transparent;
        host.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            if (e.GetCurrentPoint(host).Properties.IsLeftButtonPressed)
                OpenLibraryFolder(path);
        };
        return host;
    }

    private Control LibraryFolderTile(string path)
    {
        int count = AssetLibrary.CountIn(path);
        int folders = AssetLibrary.Children(path).Count;

        // The pictures on the folder card: things that have a picture first, audio last
        string prefix = path + "/";
        static int Rank(AssetCard c) => c.Asset.Type switch
        {
            AssetType.Video or AssetType.Image or AssetType.ThreeD or AssetType.Text => 0,
            AssetType.Audio or AssetType.Caption or AssetType.Depth => 2,
            _ => 1,
        };
        List<AssetCard> previews = [.. (_libWrap?.Children.OfType<AssetCard>() ?? [])
            .Where(c =>
            {
                string f = AssetLibrary.FolderOf(c.Asset.Id);
                return f.Length > 0 && (string.Equals(f, path, StringComparison.OrdinalIgnoreCase) || f.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            })
            .OrderBy(Rank)
            .Take(FolderCard.PreviewCount)];

        var tile = new FolderCard(path, previews, count, folders);
        tile.SetViewMode(_viewMode);
        if (_libTileWidth > 0)
        {
            tile.SetGridWidth(_libTileWidth);
            tile.SetListWidth(_libTileWidth);
        }

        string what = count == 0 && folders == 0 ? "empty" : $"{count} item{(count == 1 ? string.Empty : "s")}" + (folders > 0 ? $", {folders} folder{(folders == 1 ? string.Empty : "s")}" : string.Empty);
        tile.SetToolTipText($"{path}\n{what}");
        tile.IsSelected = _libSelectedFolders.Contains(path);
        tile.Pressed += OnLibraryFolderPressed;
        tile.DragStarted += OnLibraryFolderDragStarted;
        return tile;
    }

    private IEnumerable<FolderCard> LibraryFolderCards() => _libTiles?.Children.OfType<FolderCard>() ?? [];

    /// <summary>Re-reads the folder cards (a view mode change or a resize made them stale).</summary>
    private void RefreshLibraryFolders(bool onlyIfOpen)
    {
        if (!onlyIfOpen || _libraryMode)
            RefreshLibraryFolders();
    }

    private void OpenLibraryFolder(string path)
    {
        string target = AssetFolders.Normalize(path);
        if (string.Equals(target, _libFolder, StringComparison.OrdinalIgnoreCase))
            return;
        _libFolder = target;
        LibraryClearSelection();
        RefreshLibraryView();
    }

    // =========================================================================
    // SELECTING
    // =========================================================================

    private List<AssetCard> SelectedLibraryCards() =>
        [.. (_libWrap?.Children.OfType<AssetCard>() ?? []).Where(c => _libSelected.Contains(c.Asset.Id))];

    private void SetLibrarySelected(AssetCard card, bool selected)
    {
        if (selected)
            _libSelected.Add(card.Asset.Id);
        else
            _libSelected.Remove(card.Asset.Id);
        card.IsSelected = selected;
    }

    private void SetLibraryFolderSelected(string path, bool selected)
    {
        if (selected)
            _libSelectedFolders.Add(path);
        else
            _libSelectedFolders.Remove(path);
        foreach (FolderCard tile in LibraryFolderCards().Where(t => string.Equals(t.Path, path, StringComparison.OrdinalIgnoreCase)))
            tile.IsSelected = selected;
    }

    private void LibraryClearSelection()
    {
        foreach (AssetCard card in _libCards.Values)
            card.IsSelected = false;
        _libSelected.Clear();
        _libSelectedFolders.Clear();
        foreach (FolderCard tile in LibraryFolderCards())
            tile.IsSelected = false;
        UpdateLibraryStatus();
    }

    private void LibrarySelectOnly(AssetCard card)
    {
        LibraryClearSelection();
        SetLibrarySelected(card, true);
        _libAnchor = card;
        UpdateLibraryStatus();
    }

    private void LibrarySelectAll()
    {
        foreach (FolderCard tile in LibraryFolderCards())
            SetLibraryFolderSelected(tile.Path, true);
        foreach (AssetCard card in _libCards.Values.Where(c => c.IsVisible))
            SetLibrarySelected(card, true);
        UpdateLibraryStatus();
    }

    private void OnLibraryCardPressed(AssetCard card, PointerPressedEventArgs e)
    {
        _libPendingSelectOnly = null;
        Focus();
        var props = e.GetCurrentPoint(this).Properties;

        if (props.IsRightButtonPressed)
        {
            if (!card.IsSelected)
                LibrarySelectOnly(card);
            ShowLibraryMenu(e, onItem: true);
            e.Handled = true;
            return;
        }

        if (!props.IsLeftButtonPressed)
            return;
        e.Handled = true;

        if (e.ClickCount == 2)
        {
            LibrarySelectOnly(card);
            AddLibrarySelectionToProject(place: false); // a double click copies it into the project
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) && _libAnchor != null)
        {
            List<AssetCard> visible = [.. (_libWrap?.Children.OfType<AssetCard>() ?? []).Where(c => c.IsVisible)];
            int from = visible.IndexOf(_libAnchor);
            int to = visible.IndexOf(card);
            if (from >= 0 && to >= 0)
            {
                foreach (AssetCard c in _libCards.Values)
                    SetLibrarySelected(c, false);
                for (int i = Math.Min(from, to); i <= Math.Max(from, to); i++)
                    SetLibrarySelected(visible[i], true);
                UpdateLibraryStatus();
                return;
            }
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            SetLibrarySelected(card, !card.IsSelected);
            _libAnchor = card;
            UpdateLibraryStatus();
            return;
        }

        if (card.IsSelected && _libSelected.Count + _libSelectedFolders.Count > 1)
            _libPendingSelectOnly = card; // keep the whole selection: it may be about to be dragged
        else
            LibrarySelectOnly(card);
    }

    private void OnLibraryFolderPressed(FolderCard tile, PointerPressedEventArgs e)
    {
        e.Handled = true; // the body would clear the selection
        Focus();
        var props = e.GetCurrentPoint(tile).Properties;

        if (props.IsRightButtonPressed)
        {
            if (!tile.IsSelected)
            {
                LibraryClearSelection();
                SetLibraryFolderSelected(tile.Path, true);
                UpdateLibraryStatus();
            }
            ShowLibraryFolderMenu(e, tile.Path);
            return;
        }

        if (!props.IsLeftButtonPressed)
            return;

        if (e.ClickCount == 2)
        {
            OpenLibraryFolder(tile.Path); // a double click enters the folder
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            SetLibraryFolderSelected(tile.Path, !tile.IsSelected);
        }
        else
        {
            LibraryClearSelection();
            SetLibraryFolderSelected(tile.Path, true);
        }
        UpdateLibraryStatus();
    }

    private void OnLibraryBodyPressed(PointerPressedEventArgs e)
    {
        Focus();
        var props = e.GetCurrentPoint(this).Properties;

        if (props.IsRightButtonPressed)
        {
            ShowLibraryMenu(e, onItem: false);
            e.Handled = true;
            return;
        }

        if (!props.IsLeftButtonPressed)
            return;

        bool additive = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        bool onScrollBar = e.Source is Visual src && src.GetSelfAndVisualAncestors().OfType<Avalonia.Controls.Primitives.ScrollBar>().Any();
        if (!additive && !onScrollBar)
            LibraryClearSelection();
    }

    private void OnLibraryKeyDown(KeyEventArgs e)
    {
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        switch (e.Key)
        {
            case Key.Delete:
                RemoveLibrarySelection();
                e.Handled = true;
                break;
            case Key.Enter:
                if (_libSelected.Count == 0 && _libSelectedFolders.Count == 1)
                    OpenLibraryFolder(_libSelectedFolders.First());
                else
                    AddLibrarySelectionToProject(place: false);
                e.Handled = true;
                break;
            case Key.A when ctrl:
                LibrarySelectAll();
                e.Handled = true;
                break;
            case Key.Escape:
                LibraryClearSelection();
                e.Handled = true;
                break;
        }
    }

    // =========================================================================
    // MENUS
    // =========================================================================

    private void ShowLibraryMenu(PointerPressedEventArgs e, bool onItem)
    {
        if (TopLevel.GetTopLevel(this) is not { } top)
            return;

        Point p = e.GetPosition(top);
        List<AssetCard> cards = SelectedLibraryCards();
        bool any = cards.Count > 0 || _libSelectedFolders.Count > 0;
        bool single = cards.Count == 1 && _libSelectedFolders.Count == 0;
        bool anyUsable = cards.Any(c => c.IsReady) || _libSelectedFolders.Count > 0;
        IReadOnlyList<int> ids = [.. cards.Select(c => c.Asset.Id)];

        List<ContextMenuOption> options = onItem
            ?
            [
                new() { Text = "Add to Project", Shortcut = "Enter", IsEnabled = anyUsable, OnSelected = () => AddLibrarySelectionToProject(place: false) },
                new() { Text = "Add to Project and Timeline", IsEnabled = anyUsable, OnSelected = () => AddLibrarySelectionToProject(place: true) },
                ContextMenuOption.Separator,
                new() { Text = "Move to Folder…", IsEnabled = ids.Count > 0, OnSelected = () => ShowLibraryMoveMenu(p, ids) },
                new() { Text = "Reveal in Explorer", IsEnabled = single && !string.IsNullOrEmpty(cards[0].Asset.SourcePath), OnSelected = () => RevealLibraryAsset(cards[0].Asset) },
                ContextMenuOption.Separator,
                new() { Text = "Remove from Library", Shortcut = "Del", IsEnabled = any, OnSelected = RemoveLibrarySelection },
                ContextMenuOption.Separator,
                new() { Text = "Select All", Shortcut = "Ctrl+A", OnSelected = LibrarySelectAll },
            ]
            :
            [
                new() { Text = "New Folder…", OnSelected = () => _ = NewLibraryFolderAsync() },
                ContextMenuOption.Separator,
                new() { Text = "Select All", Shortcut = "Ctrl+A", IsEnabled = _libCards.Count > 0, OnSelected = LibrarySelectAll },
            ];

        ContextMenuPortal.Instance.Show(new UIPoint(p.X, p.Y), options);
    }

    private void ShowLibraryFolderMenu(PointerPressedEventArgs e, string path)
    {
        if (TopLevel.GetTopLevel(this) is not { } top)
            return;

        Point at = e.GetPosition(top);
        ContextMenuPortal.Instance.Show(new UIPoint(at.X, at.Y),
        [
            new() { Text = "Open", OnSelected = () => OpenLibraryFolder(path) },
            new() { Text = "Add Folder to Project", Shortcut = "Enter", OnSelected = () => AddLibrarySelectionToProject(place: false) },
            new() { Text = "Rename…", OnSelected = () => _ = RenameLibraryFolderAsync(path) },
            ContextMenuOption.Separator,
            new() { Text = "Remove Folder and its Assets from Library", OnSelected = RemoveLibrarySelection },
            new() { Text = "Delete Folder (its assets move up)", OnSelected = () => AssetLibrary.DeleteFolder(path) },
        ]);
    }

    private void ShowLibraryMoveMenu(Point at, IReadOnlyList<int> ids)
    {
        var options = new List<ContextMenuOption>
        {
            new() { Text = "Library (top)", OnSelected = () => AssetLibrary.Place(ids, string.Empty) },
        };
        foreach (string folder in AssetLibrary.AllFolders())
        {
            string target = folder;
            int depth = target.Count(c => c == '/');
            options.Add(new() { Text = new string(' ', depth * 3) + AssetFolders.NameOf(target), OnSelected = () => AssetLibrary.Place(ids, target) });
        }
        options.Add(ContextMenuOption.Separator);
        options.Add(new() { Text = "New Folder…", OnSelected = () => _ = MoveToNewLibraryFolderAsync(ids) });

        // the first menu closes when an entry is chosen: open this one afterwards
        Dispatcher.UIThread.Post(() => ContextMenuPortal.Instance.Show(new UIPoint(at.X, at.Y), options), DispatcherPriority.Background);
    }

    private async Task NewLibraryFolderAsync()
    {
        string? name = await AskNameAsync(TopLevel.GetTopLevel(this) as Window, "New library folder", "New folder");
        if (string.IsNullOrWhiteSpace(name))
            return;
        AssetLibrary.CreateFolder(AssetFolders.Join(_libFolder, name.Replace('/', ' ').Replace('\\', ' ')));
    }

    private async Task MoveToNewLibraryFolderAsync(IReadOnlyList<int> ids)
    {
        string? name = await AskNameAsync(TopLevel.GetTopLevel(this) as Window, "New library folder", "New folder");
        if (string.IsNullOrWhiteSpace(name))
            return;
        AssetLibrary.Place(ids, AssetFolders.Join(_libFolder, name.Replace('/', ' ').Replace('\\', ' ')));
    }

    private async Task RenameLibraryFolderAsync(string path)
    {
        string? name = await AskNameAsync(TopLevel.GetTopLevel(this) as Window, "Rename library folder", AssetFolders.NameOf(path));
        if (string.IsNullOrWhiteSpace(name))
            return;

        string before = _libFolder;
        bool wasInside = before.Equals(path, StringComparison.OrdinalIgnoreCase) || before.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase);
        if (!AssetLibrary.RenameFolder(path, name))
        {
            Notify(NotificationType.Warning, "Library", "That name is empty or a folder with it is already there.");
            return;
        }
        if (wasInside)
        {
            string renamedRoot = AssetFolders.Join(AssetFolders.ParentOf(path), name.Replace('/', ' ').Replace('\\', ' '));
            _libFolder = renamedRoot + before[path.Length..];
            RefreshLibraryView();
        }
    }

    private static void RevealLibraryAsset(Asset asset)
    {
        try
        {
            if (!File.Exists(asset.SourcePath))
            {
                Notify(NotificationType.Warning, "Reveal in Explorer", "The source file no longer exists.");
                return;
            }
            SparkyPaths.RevealInFileManager(asset.SourcePath);
        }
        catch (Exception ex)
        {
            Notify(NotificationType.Error, "Reveal in Explorer", ex.Message);
        }
    }

    // =========================================================================
    // LIBRARY -> PROJECT
    // =========================================================================

    /// <summary>The library ids of the selected cards and of everything inside the selected folders, once each.</summary>
    private List<int> LibrarySelectionIds()
    {
        var ids = new List<int>();
        foreach (AssetCard card in SelectedLibraryCards())
        {
            if (card.IsReady)
                ids.Add(card.Asset.Id);
        }
        foreach (string folder in _libSelectedFolders)
            ids.AddRange(AssetLibrary.IdsIn(folder));
        return [.. ids.Distinct()];
    }

    /// <summary>Copies the selected library assets (and the folders, with their folders) into the open project; <paramref name="place"/> also puts them on the timeline at the playhead.</summary>
    private void AddLibrarySelectionToProject(bool place)
    {
        LibraryImport? result = CopyLibrarySelectionIntoProject(out List<int> ids);
        if (result == null || !place)
            return;

        List<Asset> assets = [.. ids.Select(id => result.ByLibraryId.TryGetValue(id, out Asset? a) ? a : null).OfType<Asset>()];
        if (assets.Count > 0)
            PlaceRequested?.Invoke(assets);
    }

    /// <summary>
    /// The copying half of "Add to Project": puts the selected library assets into the open project (folders as folders), makes their cache and tells the user what happened.
    /// Returns null when nothing could be added. <paramref name="ids"/> are the library ids that were asked for.
    /// </summary>
    private LibraryImport? CopyLibrarySelectionIntoProject(out List<int> ids)
    {
        ids = LibrarySelectionIds();
        if (ids.Count == 0)
        {
            if (SelectedLibraryCards().Count > 0)
                Notify(NotificationType.Information, "Library", "That asset cannot be used: its media was not found.");
            return null;
        }

        LibraryImport result;
        try
        {
            result = AssetLibrary.AddToProject(ids);
        }
        catch (Exception ex)
        {
            Notify(NotificationType.Error, "Library", $"Could not add to the project: {ex.Message}");
            return null;
        }

        // Assets that came out of a selected folder go into folders of the same names in the project
        foreach (string folder in _libSelectedFolders)
        {
            foreach (int id in AssetLibrary.IdsIn(folder))
            {
                if (!result.ByLibraryId.TryGetValue(id, out Asset? made) || !result.Added.Contains(made))
                    continue;
                string rest = AssetLibrary.FolderOf(id)[folder.Length..];
                AssetFolders.Place([made.Id], AssetFolders.Join(string.Empty, AssetFolders.NameOf(folder) + rest));
            }
        }

        if (result.CacheMissing.Count > 0)
            _ = RebuildCacheAsync(result.CacheMissing);

        var parts = new List<string>();
        if (result.Added.Count > 0)
            parts.Add($"{result.Added.Count} added to the project");
        if (result.AlreadyThere.Count > 0)
            parts.Add($"{result.AlreadyThere.Count} already in the project");
        if (result.Offline.Count > 0)
            parts.Add($"{result.Offline.Count} skipped (media not found)");
        if (parts.Count > 0)
            Notify(result.Offline.Count > 0 ? NotificationType.Warning : NotificationType.Information, "Library", string.Join(", ", parts) + ".");

        return result.ByLibraryId.Count > 0 ? result : null;
    }

    // ---- dragging to the timeline ----

    private AssetCard? _libPendingSelectOnly; // pressed a card of a multi-selection: it becomes the only one if released without dragging

    private void OnLibraryCardClicked(AssetCard card)
    {
        if (ReferenceEquals(_libPendingSelectOnly, card))
            LibrarySelectOnly(card);
        _libPendingSelectOnly = null;
    }

    /// <summary>
    /// A library card dragged onto the timeline: the selection is copied into the project first (a clip needs an asset of the project), then the copies are dragged
    /// exactly like the project's own cards. What the project already had for the same file is used instead of a second copy.
    /// </summary>
    private async void OnLibraryCardDragStarted(AssetCard card, PointerPressedEventArgs e)
    {
        _libPendingSelectOnly = null; // dragging keeps the whole selection
        if (!card.IsReady)
        {
            Notify(NotificationType.Information, "Library", "That asset cannot be used: its media was not found.");
            return;
        }
        if (!card.IsSelected)
            LibrarySelectOnly(card);

        await DragLibrarySelectionAsync(e, () => card.ClearHover());
    }

    private async void OnLibraryFolderDragStarted(FolderCard tile, PointerPressedEventArgs e)
    {
        if (!tile.IsSelected)
        {
            LibraryClearSelection();
            SetLibraryFolderSelected(tile.Path, true);
            UpdateLibraryStatus();
        }

        await DragLibrarySelectionAsync(e, () => tile.ClearHover());
    }

    private async System.Threading.Tasks.Task DragLibrarySelectionAsync(PointerPressedEventArgs e, Action cleanup)
    {
        LibraryImport? result = CopyLibrarySelectionIntoProject(out List<int> ids);
        if (result == null)
            return;

        // In the order of the selection; only what can be placed (not a track, roto effect or SRT)
        List<Asset> assets = [.. ids.Select(id => result.ByLibraryId.TryGetValue(id, out Asset? a) ? a : null).OfType<Asset>().Distinct()];
        if (assets.Count == 0)
            return;

        _folderDragActive = true; // (the project's folder cards must not take these assets)
        AssetDrag.Begin(assets);
        try
        {
            await DragDrop.DoDragDropAsync(e, AssetDrag.CreateTransfer(), DragDropEffects.Copy);
        }
        catch (Exception ex)
        {
            Notify(NotificationType.Error, "Drag to timeline", ex.Message);
        }
        finally
        {
            AssetDrag.End();
            _folderDragActive = false;
            cleanup();
            InputDispatcher.Instance.EndExternalDrag();
        }
    }

    private static async Task RebuildCacheAsync(IReadOnlyList<Asset> assets)
    {
        try
        {
            await Core.Instance.RegenerateAsync(assets);
        }
        catch (Exception ex)
        {
            Notify(NotificationType.Warning, "Library", $"Could not prepare the added media: {ex.Message}");
        }
    }

    private void RemoveLibrarySelection()
    {
        List<int> ids = LibrarySelectionIds();
        // (a failed card has no id in LibrarySelectionIds: it can be removed too)
        foreach (AssetCard card in SelectedLibraryCards())
        {
            if (!ids.Contains(card.Asset.Id))
                ids.Add(card.Asset.Id);
        }
        string[] folders = [.. _libSelectedFolders];
        if (ids.Count == 0 && folders.Length == 0)
            return;

        AssetLibrary.Remove(ids);
        foreach (string folder in folders)
            AssetLibrary.DeleteFolder(folder);

        LibraryClearSelection();
        Notify(NotificationType.Information, "Library", $"Removed from the library. Projects keep the copies they already have.");
    }

    // =========================================================================
    // PROJECT -> LIBRARY
    // =========================================================================

    /// <summary>The "Save to Library" row of the asset menu (or "Already in Library" when everything selected is saved).</summary>
    private List<ContextMenuOption> LibrarySaveOptions(List<AssetCard> selected)
    {
        List<AssetCard> saveable = [.. selected.Where(c => c.IsUsable && SparkyMapper.CanSaveToLibrary(c.Asset))];
        bool folders = _selectedFolders.Count > 0;
        bool allSaved = !folders && saveable.Count > 0 && saveable.Count <= 50 && saveable.All(c => AssetLibrary.IsSaved(c.Asset));
        return
        [
            new()
            {
                Text = allSaved ? "Already in Library" : "Save to Library",
                IsEnabled = !allSaved && (saveable.Count > 0 || folders),
                OnSelected = SaveSelectionToLibrary,
            },
        ];
    }

    private static bool InsideFolder(string path, string folder)
        => string.Equals(path, folder, StringComparison.OrdinalIgnoreCase) || path.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Copies the selected assets and folders into the library. A selected folder keeps its name, its folders and what is in them; assets that are selected by themselves go to the top of
    /// the library. Whatever the library already has is left alone (it never holds the same thing twice).
    /// </summary>
    private void SaveSelectionToLibrary()
    {
        var assets = new List<Asset>();
        var folderOf = new Dictionary<int, string>();

        foreach (AssetCard card in _cards.Values.OrderBy(c => c.Asset.Id))
        {
            if (!card.IsUsable || !SparkyMapper.CanSaveToLibrary(card.Asset))
                continue;

            string? target = null;
            string at = AssetFolders.FolderOf(card.Asset.Id);
            foreach (string selectedFolder in _selectedFolders)
            {
                if (at.Length > 0 && InsideFolder(at, selectedFolder))
                {
                    target = AssetFolders.Join(AssetFolders.NameOf(selectedFolder), at[selectedFolder.Length..]);
                    break;
                }
            }
            if (target == null && _selected.Contains(card.Asset.Id))
                target = string.Empty;
            if (target == null)
                continue;

            assets.Add(card.Asset);
            folderOf[card.Asset.Id] = target;
        }

        // Folders are kept even when they hold nothing
        var folders = new List<string>();
        foreach (string selectedFolder in _selectedFolders)
        {
            folders.Add(AssetFolders.NameOf(selectedFolder));
            foreach (string f in AssetFolders.All())
            {
                if (f.StartsWith(selectedFolder + "/", StringComparison.OrdinalIgnoreCase))
                    folders.Add(AssetFolders.Join(AssetFolders.NameOf(selectedFolder), f[selectedFolder.Length..]));
            }
        }

        if (assets.Count == 0 && folders.Count == 0)
        {
            Notify(NotificationType.Information, "Library", "Select assets that are ready, then save them to the library.");
            return;
        }

        try
        {
            AssetLibrary.SaveResult result = AssetLibrary.Save(assets, folderOf, folders);
            if (result.Added > 0 && result.AlreadySaved > 0)
                Notify(NotificationType.Information, "Library", $"{result.Added} saved to the library. {result.AlreadySaved} {(result.AlreadySaved == 1 ? "was" : "were")} already there.");
            else if (result.Added > 0)
                Notify(NotificationType.Information, "Library", assets.Count == 1 && result.Added == 1
                    ? $"Saved \"{assets[0].Name}\" to the library."
                    : $"{result.Added} saved to the library.");
            else if (result.AlreadySaved > 0)
                Notify(NotificationType.Information, "Library", result.AlreadySaved == 1 ? "That is already in the library." : "All of that is already in the library.");
            else
                Notify(NotificationType.Information, "Library", "The folder was saved to the library.");
        }
        catch (Exception ex)
        {
            Notify(NotificationType.Error, "Library", $"Could not save to the library: {ex.Message}");
        }
    }
}
