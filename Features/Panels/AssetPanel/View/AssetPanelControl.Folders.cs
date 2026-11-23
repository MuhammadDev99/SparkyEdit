namespace SparkyEdit.AssetPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SparkyEdit.Features;
using SparkyEdit.Themes;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Folders in the Assets panel: a bar above the cards shows where you are (Project / Shots / Day 1) with a button for a new folder, and the folders inside the open one as cards with a preview of their content
/// (click = open it, right click = rename / delete). The cards show only what is in the open folder (while searching, every folder is searched). Right click on assets: Move to Folder.
/// Dropping a folder from Explorer first counts what is in it and asks (a drive or the Desktop can be dropped by accident), then imports it into folders of the same names.
/// </summary>
public sealed partial class AssetPanelControl
{
    private string _folder = string.Empty;           // the open folder, "" = the top
    private StackPanel? _folderBar;                  // the breadcrumb row and the tiles, above the cards
    private WrapPanel? _folderTiles;
    private StackPanel? _crumbs;
    private bool _folderTracking;                    // false while the panel is being built: cards that already exist are not placed
    private bool _folderScanning;                    // a dropped folder is being counted: another drop waits
    private double _tileWidth;                       // the width the asset cards have right now (the folder cards take the same)
    private bool _folderRefreshQueued;               // a rebuild of the folder cards is already waiting

    private Control BuildFolderBar()
    {
        _crumbs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var newFolder = new PanelButton("+ Folder") { Margin = new Thickness(8, 0, 0, 0) };
        ToolTip.SetTip(newFolder, "New folder here");
        newFolder.Click += () => _ = NewFolderAsync();

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Height = 26 };
        row.Children.Add(_crumbs);
        Grid.SetColumn(newFolder, 1);
        row.Children.Add(newFolder);

        _folderTiles = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        _folderBar = new StackPanel { Margin = new Thickness(8, 6, 8, 0), Children = { row, _folderTiles } };

        AssetFolders.Changed += () => Dispatcher.UIThread.Post(() => { RefreshFolderBar(); RefreshView(); });
        AssetFolders.Replaced += () => _folder = string.Empty; // another project: back to the top, before its cards come
        RefreshFolderBar();
        return _folderBar;
    }

    // ---- the bar ----

    private void RefreshFolderBar()
    {
        if (_crumbs == null || _folderTiles == null)
            return;

        if (_folder.Length > 0 && !AssetFolders.Exists(_folder))
            _folder = string.Empty; // the open folder was deleted

        _crumbs.Children.Clear();
        _crumbs.Children.Add(Crumb("Project", string.Empty));
        string walk = string.Empty;
        if (_folder.Length > 0)
        {
            foreach (string part in _folder.Split('/'))
            {
                walk = AssetFolders.Join(walk, part);
                _crumbs.Children.Add(new TextBlock { Text = "›", FontSize = 11, Foreground = ThemeColors.Neutral[8], VerticalAlignment = VerticalAlignment.Center });
                _crumbs.Children.Add(Crumb(part, walk));
            }
        }

        var childFolders = AssetFolders.Children(_folder);
        _selectedFolders.RemoveWhere(p => !childFolders.Contains(p, StringComparer.OrdinalIgnoreCase)); // gone, renamed or another level
        _cutFolders.RemoveWhere(p => !AssetFolders.Exists(p)); // a cut folder that was deleted or renamed is no longer waiting

        _folderTiles.Children.Clear();
        foreach (string child in childFolders)
            _folderTiles.Children.Add(FolderTile(child));
        _folderTiles.IsVisible = _folderTiles.Children.Count > 0;
    }

    private Control Crumb(string text, string path)
    {
        bool here = string.Equals(path, _folder, StringComparison.OrdinalIgnoreCase);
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
        if (!here) // dropping on the folder that is already open would change nothing
        {
            MakeFolderDropTarget(host, path, over =>
            {
                host.Background = over ? ThemeColors.Primary[3] : Brushes.Transparent;
                host.BoxShadow = over ? BoxShadows.Parse("0 0 6 0 #804ca3ff") : default;
                label.Foreground = over ? ThemeColors.Primary[11] : ThemeColors.Neutral[10];
            });
        }
        host.PointerPressed += (_, e) =>
        {
            e.Handled = true; // the body would start a marquee
            if (e.GetCurrentPoint(host).Properties.IsLeftButtonPressed)
                OpenFolder(path);
        };
        return host;
    }

    /// <summary>
    /// A folder as a normal card: same size as the asset cards (a row in list view), with a small mosaic of what is inside so the folder can be judged at a glance.
    /// </summary>
    private Control FolderTile(string path)
    {
        int count = AssetFolders.CountIn(path, id => _cards.ContainsKey(id));
        int folders = AssetFolders.Children(path).Count;
        var previews = FolderPreviews(path);

        var tile = new FolderCard(path, previews, count, folders);
        tile.SetViewMode(_viewMode);
        if (_tileWidth > 0)
        {
            tile.SetGridWidth(_tileWidth);
            tile.SetListWidth(_tileWidth);
        }

        string what = count == 0 && folders == 0 ? "empty" : $"{count} item{(count == 1 ? string.Empty : "s")}" + (folders > 0 ? $", {folders} folder{(folders == 1 ? string.Empty : "s")}" : string.Empty);
        tile.SetToolTipText($"{path}\n{what}"); // follows AssetPanelContext.TooltipsSuppressed, like the asset cards

        // Assets dragged over the card: it lights up and says what a drop does
        MakeFolderDropTarget(tile, path, tile.SetDropHover);
        tile.IsSelected = _selectedFolders.Contains(path);
        tile.IsCut = _cutFolders.Contains(path); // the tiles are rebuilt now and then: a pending cut must survive that
        tile.Pressed += OnFolderPressed;
        tile.Clicked += OnFolderClicked;
        tile.DragStarted += OnFolderDragStarted;
        return tile;
    }

    /// <summary>
    /// The assets a folder card shows pictures of: up to <see cref="FolderCard.PreviewCount"/> from the folder and the ones inside it. Things that have a picture
    /// (video, images, 3D, text) come first, audio and captions last; inside that the order of the cards in the panel (the current sort) decides.
    /// </summary>
    private List<AssetCard> FolderPreviews(string path)
    {
        string prefix = path + "/";
        static int Rank(AssetCard c) => c.Asset.Type switch
        {
            AssetType.Video or AssetType.Image or AssetType.ThreeD or AssetType.Text => 0,
            AssetType.Audio or AssetType.Caption or AssetType.Depth => 2,
            _ => 1,
        };

        return [.. _wrap.Children.OfType<AssetCard>()
            .Where(c =>
            {
                string f = AssetFolders.FolderOf(c.Asset.Id);
                return f.Length > 0 && (string.Equals(f, path, StringComparison.OrdinalIgnoreCase) || f.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            })
            .OrderBy(Rank) // stable: equal ranks keep the panel's order
            .Take(FolderCard.PreviewCount)];
    }

    /// <summary>Gives every folder card the view mode and width the asset cards have (the panel calls this when it works the widths out).</summary>
    private void ApplyFolderTileLayout()
    {
        if (_folderTiles == null)
            return;
        foreach (var tile in _folderTiles.Children.OfType<FolderCard>())
        {
            tile.SetViewMode(_viewMode);
            if (_tileWidth > 0)
            {
                tile.SetGridWidth(_tileWidth);
                tile.SetListWidth(_tileWidth);
            }
        }
    }

    /// <summary>Folder cards show counts and pictures of the assets: when assets come or go (or a project opens) they are made again, once per burst.</summary>
    private void ScheduleFolderRefresh()
    {
        if (_folderRefreshQueued || _folderTiles == null)
            return;
        _folderRefreshQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _folderRefreshQueued = false;
            RefreshFolderBar();
        }, DispatcherPriority.Background);
    }

    // ---- dragging assets onto a folder ----

    /// <summary>True while asset cards of this panel are being dragged (a file drag from Explorer is something else: it still imports).</summary>
    private static bool IsAssetDragActive => AssetDrag.Current is { Count: > 0 } && !_folderDragActive;

    /// <summary>
    /// Makes a folder tile / breadcrumb accept the asset cards being dragged: <paramref name="hover"/> is told when the drag
    /// enters (true) and leaves or drops (false) so the control can show its "drop here" look, and a drop moves the dragged
    /// assets into the folder. Anything that is not an asset drag bubbles up to the panel as before.
    /// </summary>
    private static void MakeFolderDropTarget(Border target, string path, Action<bool> hover)
    {
        DragDrop.SetAllowDrop(target, true);

        void Enter(object? _, DragEventArgs e)
        {
            if (!IsAssetDragActive)
                return;
            e.DragEffects = DragDropEffects.Copy;
            e.Handled = true;
            hover(true);
        }

        void Over(object? _, DragEventArgs e)
        {
            if (!IsAssetDragActive)
                return;
            e.DragEffects = DragDropEffects.Copy;
            e.Handled = true;
        }

        void Leave(object? _, DragEventArgs e) => hover(false);

        void Drop(object? _, DragEventArgs e)
        {
            hover(false);
            if (AssetDrag.Current is not { Count: > 0 } assets)
                return;
            e.Handled = true;
            AssetFolders.Place(assets.Select(a => a.Id).ToList(), path);
        }

        target.AddHandler(DragDrop.DragEnterEvent, Enter);
        target.AddHandler(DragDrop.DragOverEvent, Over);
        target.AddHandler(DragDrop.DragLeaveEvent, Leave);
        target.AddHandler(DragDrop.DropEvent, Drop);
    }

    // ---- selecting and dragging folder cards ----

    private readonly HashSet<string> _selectedFolders = new(StringComparer.OrdinalIgnoreCase);
    private string? _pendingFolderSelectOnly; // pressed a folder of a multi-selection: it becomes the only one if released without dragging
    private static bool _folderDragActive;    // a folder is being dragged: its assets must not be dropped on a folder card (that would empty it)

    private IEnumerable<FolderCard> FolderCards() => _folderTiles?.Children.OfType<FolderCard>() ?? [];

    private void SetFolderSelected(string path, bool selected)
    {
        if (selected) _selectedFolders.Add(path);
        else _selectedFolders.Remove(path);
        foreach (var tile in FolderCards().Where(t => string.Equals(t.Path, path, StringComparison.OrdinalIgnoreCase)))
            tile.IsSelected = selected;
    }

    private void SelectOnlyFolder(string path)
    {
        ClearSelection();
        SetFolderSelected(path, true);
        UpdateStatus();
    }

    private void OnFolderPressed(FolderCard tile, PointerPressedEventArgs e)
    {
        e.Handled = true; // the body would start a marquee
        _pendingSelectOnly = null;
        _pendingFolderSelectOnly = null;
        Focus();
        var props = e.GetCurrentPoint(tile).Properties;

        if (props.IsRightButtonPressed)
        {
            if (!tile.IsSelected)
                SelectOnlyFolder(tile.Path);
            ShowFolderMenu(e, tile.Path);
            return;
        }

        if (!props.IsLeftButtonPressed)
            return;

        if (e.ClickCount == 2)
        {
            OpenFolder(tile.Path); // a double click enters the folder
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            SetFolderSelected(tile.Path, !tile.IsSelected);
            UpdateStatus();
        }
        else if (tile.IsSelected && _selected.Count + _selectedFolders.Count > 1)
            _pendingFolderSelectOnly = tile.Path; // keep the whole selection: it may be about to be dragged to the timeline
        else
            SelectOnlyFolder(tile.Path);
    }

    private void OnFolderClicked(FolderCard tile)
    {
        // Released without dragging: now the click means "just this one"
        if (string.Equals(_pendingFolderSelectOnly, tile.Path, StringComparison.OrdinalIgnoreCase))
            SelectOnlyFolder(tile.Path);
        _pendingFolderSelectOnly = null;
    }

    /// <summary>True when the card is in a selected folder or in a folder below it (dragging or placing the folder takes these along).</summary>
    private bool IsInSelectedFolder(AssetCard c)
    {
        if (_selectedFolders.Count == 0)
            return false;
        string f = AssetFolders.FolderOf(c.Asset.Id);
        if (f.Length == 0)
            return false;
        foreach (string sel in _selectedFolders)
        {
            if (string.Equals(f, sel, StringComparison.OrdinalIgnoreCase) || f.StartsWith(sel + "/", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private void OpenFolder(string path)
    {
        string target = AssetFolders.Normalize(path);
        if (string.Equals(target, _folder, StringComparison.OrdinalIgnoreCase))
            return;
        _folder = target;
        ClearSelection();
        RefreshFolderBar();
        RefreshView();
    }

    // ---- menus ----

    private void ShowFolderMenu(PointerPressedEventArgs e, string path)
    {
        if (TopLevel.GetTopLevel(this) is not { } top)
            return;
        var at = e.GetPosition(top);
        ContextMenuPortal.Instance.Show(new UIPoint(at.X, at.Y),
        [
            new() { Text = "Open", OnSelected = () => OpenFolder(path) },
            new() { Text = "Rename…", Shortcut = "F2", OnSelected = () => _ = RenameFolderAsync(path) },
            new() { Text = "Cut", Shortcut = "Ctrl+X", OnSelected = CutSelected },
            new() { Text = "Paste Here", Shortcut = "Ctrl+V", IsEnabled = HasCut, OnSelected = PasteCut },
            new() { Text = "Save Folder to Library", OnSelected = SaveSelectionToLibrary },
            ContextMenuOption.Separator,
            new() { Text = "Delete Folder (its assets move up)", OnSelected = () => AssetFolders.Delete(path) },
        ]);
    }

    /// <summary>Puts the captions of earlier transcriptions into "Captions/&lt;audio name&gt;" folders, going by the audio each caption clip is linked to.</summary>
    private void SortCaptionsIntoFolders()
    {
        var tl = SparkyEdit.TimelinePanel.TimelineContext.Instance.ActiveTimeline;
        if (tl == null)
            return;
        int moved = CaptionFolders.SortExisting(tl.Clips);
        Notify(NotificationType.Information, "Captions", moved == 0
            ? "No loose captions linked to an audio clip were found."
            : $"{moved} caption(s) moved into folders under {CaptionFolders.Root}.");
    }

    private async Task NewFolderAsync()
    {
        string? name = await AskNameAsync(TopLevel.GetTopLevel(this) as Window, "New folder", "New folder");
        if (string.IsNullOrWhiteSpace(name))
            return;
        // The folder is only made: the panel stays where it is (double click or Enter on it to go in)
        AssetFolders.Create(AssetFolders.Join(_folder, name.Replace('/', ' ').Replace('\\', ' ')));
    }

    // ---- cut / paste (moves assets between folders) and duplicate (texts and sequences only) ----

    /// <summary>The assets waiting for Ctrl+V (Ctrl+X marks them; nothing moves until they are pasted).</summary>
    private readonly HashSet<int> _cut = [];

    /// <summary>The folders waiting for Ctrl+V (they move with everything inside them).</summary>
    private readonly HashSet<string> _cutFolders = new(StringComparer.OrdinalIgnoreCase);

    private bool HasCut => _cut.Count > 0 || _cutFolders.Count > 0;

    private void CutSelected()
    {
        IReadOnlyList<int> ids = SelectedAssetIdsForMove();
        string[] folders = [.. _selectedFolders];
        if (ids.Count == 0 && folders.Length == 0)
        {
            Notify(NotificationType.Information, "Cut", "Select assets or folders to cut. Open the folder they should go to and press Ctrl+V.");
            return;
        }

        ClearCut(); // an earlier cut is dropped: only the newest one waits
        SparkyLogger.Log($"cut {ids.Count} asset(s) ({ids.Count(id => _cards.ContainsKey(id))} with a card) and {folders.Length} folder(s)", "Cut", "Assets");
        foreach (int id in ids)
        {
            _cut.Add(id);
            if (_cards.TryGetValue(id, out var card))
                card.IsCut = true; // drawn see-through so it is clear what Ctrl+V will move
        }
        foreach (string path in folders)
            _cutFolders.Add(path);
        foreach (var tile in FolderCards())
            tile.IsCut = _cutFolders.Contains(tile.Path);
    }

    /// <summary>Drops the cut: nothing is moved and the cards look normal again.</summary>
    private void ClearCut()
    {
        if (!HasCut)
            return;
        foreach (int id in _cut)
            if (_cards.TryGetValue(id, out var card))
                card.IsCut = false;
        _cut.Clear();
        _cutFolders.Clear();
        foreach (var tile in FolderCards())
            tile.IsCut = false;
    }

    /// <summary>Ctrl+V: puts the cut assets and folders in the folder that is open (the top when none is).</summary>
    private void PasteCut()
    {
        if (!HasCut)
            return;
        int[] ids = [.. _cut];
        string[] folders = [.. _cutFolders];
        ClearCut();
        if (folders.Length > 0)
        {
            int moved = AssetFolders.Move(folders, _folder);
            if (moved < folders.Length)
                Notify(NotificationType.Information, "Paste", "Some folders were not moved: a folder cannot go inside itself, and the target must not have a folder of the same name.");
        }
        if (ids.Length > 0)
            AssetFolders.Place(ids, _folder);
    }

    private static bool IsDuplicable(AssetCard c) => c.IsReady && c.Asset is TextAsset or SequenceAsset;

    /// <summary>Ctrl+D: the only copying the panel allows. A text or a sequence gets a copy of its own (next to the original); any other asset is left as it is.</summary>
    private void DuplicateSelected()
    {
        var sources = SelectedCards().Where(IsDuplicable).Select(c => c.Asset).ToList();
        if (sources.Count == 0)
        {
            Notify(NotificationType.Information, "Duplicate", "Only texts and sequences can be duplicated.");
            return;
        }

        var made = new List<Asset>();
        foreach (Asset source in sources)
        {
            Asset? copy = null;
            if (source is TextAsset text)
            {
                var used = new HashSet<string>(Core.Instance.GetProjectItems().Texts.Select(t => t.Name), StringComparer.OrdinalIgnoreCase);
                string name = text.Name;
                for (int i = 2; used.Contains(name); i++)
                    name = $"{text.Name} {i}";
                TextAsset dup = text.Duplicate();
                dup.Name = name;
                Core.Instance.Add(dup);
                copy = dup;
            }
            else if (source is SequenceAsset sequence)
            {
                copy = global::SparkyEdit.TimelinePanel.Core.ClipOperations.DuplicateSequenceAsset(sequence);
            }

            if (copy == null)
                continue;
            string folder = AssetFolders.FolderOf(source.Id);
            if (folder.Length > 0)
                AssetFolders.Place([copy.Id], folder);
            made.Add(copy);
        }

        ClearSelection();
        foreach (Asset a in made)
        {
            if (_cards.TryGetValue(a.Id, out var card))
                SetSelected(card, true);
        }
        UpdateStatus();
    }

    private async Task RenameFolderAsync(string path)
    {
        string? name = await AskNameAsync(TopLevel.GetTopLevel(this) as Window, "Rename folder", AssetFolders.NameOf(path));
        if (string.IsNullOrWhiteSpace(name))
            return;
        bool wasInside = _folder.Equals(path, StringComparison.OrdinalIgnoreCase) || _folder.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase);
        string before = _folder;
        if (!AssetFolders.Rename(path, name))
        {
            Notify(NotificationType.Warning, "Folder", "That name is empty or a folder with it is already there.");
            return;
        }
        if (wasInside)
        {
            string renamedRoot = AssetFolders.Join(AssetFolders.ParentOf(path), name.Replace('/', ' ').Replace('\\', ' '));
            _folder = renamedRoot + before[path.Length..];
            RefreshFolderBar();
            RefreshView();
        }
    }

    /// <summary>The "Move to Folder" list for the selected assets (opened where the first menu was).</summary>
    private void ShowMoveMenu(Point at, IReadOnlyList<int> ids)
    {
        var options = new List<ContextMenuOption>
        {
            new() { Text = "Project (top)", OnSelected = () => AssetFolders.Place(ids, string.Empty) },
        };
        foreach (string folder in AssetFolders.All())
        {
            string target = folder;
            int depth = target.Count(c => c == '/');
            options.Add(new() { Text = new string(' ', depth * 3) + AssetFolders.NameOf(target), OnSelected = () => AssetFolders.Place(ids, target) });
        }
        options.Add(ContextMenuOption.Separator);
        options.Add(new() { Text = "New Folder…", OnSelected = () => _ = MoveToNewFolderAsync(ids) });

        // the first menu closes when an entry is chosen: open this one afterwards
        Dispatcher.UIThread.Post(() => ContextMenuPortal.Instance.Show(new UIPoint(at.X, at.Y), options), DispatcherPriority.Background);
    }

    private async Task MoveToNewFolderAsync(IReadOnlyList<int> ids)
    {
        string? name = await AskNameAsync(TopLevel.GetTopLevel(this) as Window, "New folder", "New folder");
        if (string.IsNullOrWhiteSpace(name))
            return;
        AssetFolders.Place(ids, AssetFolders.Join(_folder, name.Replace('/', ' ').Replace('\\', ' ')));
    }

    private static async Task<string?> AskNameAsync(Window? owner, string title, string initial)
    {
        if (owner == null)
            return null;

        string? result = null;
        var window = new Window
        {
            Title = title,
            Width = 340,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = ThemeColors.Neutral[1],
        };
        var box = new TextBox { Text = initial, MinWidth = 280 };
        var ok = new Button { Content = "OK", MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center };
        var cancel = new Button { Content = "Cancel", MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center };
        ok.Click += (_, _) => { result = box.Text; window.Close(); };
        cancel.Click += (_, _) => window.Close();
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                result = box.Text;
                window.Close();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                window.Close();
                e.Handled = true;
            }
        };
        window.Opened += (_, _) =>
        {
            box.Focus();
            box.SelectAll();
        };
        window.Content = new StackPanel
        {
            Margin = new Thickness(16),
            Spacing = 12,
            Children =
            {
                box,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { ok, cancel } },
            },
        };
        await window.ShowDialog(owner);
        return result;
    }

    // ---- placing assets ----

    /// <summary>A card was made for a new asset (something added or imported here, not one that was already there): it goes into the open folder.</summary>
    private void PlaceNewAsset(Asset asset)
    {
        if (!_folderTracking || _folder.Length == 0 || AssetFolders.FolderOf(asset.Id).Length > 0)
            return;
        if (asset is TrackItemAsset or RotoItemAsset or CaptionItemAsset or DepthItemAsset)
            return;
        AssetFolders.Place([asset.Id], _folder);
    }

    private void PlaceImported(IReadOnlyDictionary<string, string> folderOf)
    {
        var byFolder = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        foreach (var card in _cards.Values)
        {
            if (string.IsNullOrEmpty(card.Asset.SourcePath) || !folderOf.TryGetValue(card.Asset.SourcePath, out string? folder))
                continue;
            if (!byFolder.TryGetValue(folder, out var list))
                byFolder[folder] = list = [];
            list.Add(card.Asset.Id);
        }
        foreach ((string folder, List<int> ids) in byFolder)
            AssetFolders.Place(ids, folder);
    }

    private IReadOnlyList<int> SelectedAssetIdsForMove()
        => [.. SelectedCards().Where(c => c.Asset is not TrackItemAsset and not RotoItemAsset and not CaptionItemAsset and not DepthItemAsset).Select(c => c.Asset.Id)];

    // ---- dropped folders ----

    /// <summary>
    /// Folders dropped from Explorer: they are counted first (nothing is imported yet) and the user is asked, with the numbers. Imported into folders of the same names inside the open one.
    /// </summary>
    private async Task ImportDroppedAsync(IReadOnlyList<string> files, IReadOnlyList<string> roots)
    {
        if (_folderScanning)
        {
            Notify(NotificationType.Information, "Import", "A folder is still being counted.");
            return;
        }

        var all = new List<string>(files);
        Dictionary<string, string>? folderOf = null;

        if (roots.Count > 0)
        {
            _folderScanning = true;
            FolderScan scan;
            try
            {
                Notify(NotificationType.Information, "Import", roots.Count == 1 ? "Counting the files in the folder…" : "Counting the files in the folders…");
                using var cancel = new CancellationTokenSource(TimeSpan.FromMinutes(2)); // a drive that never ends
                try
                {
                    scan = await FolderScan.RunAsync(roots, cancel.Token);
                }
                catch (OperationCanceledException)
                {
                    Notify(NotificationType.Warning, "Import", "Counting took too long and was stopped. Nothing was imported: drop a smaller folder.");
                    return;
                }
            }
            finally
            {
                _folderScanning = false;
            }

            if (scan.Files.Count == 0)
            {
                Notify(NotificationType.Information, "Import", roots.Count == 1 ? "No supported media files in that folder." : "No supported media files in those folders.");
                if (files.Count == 0)
                    return;
            }
            else
            {
                if (!await ConfirmFolderImportAsync(roots, scan, files.Count))
                    return;

                folderOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach ((string file, string folder) in scan.Files)
                {
                    string target = AssetFolders.Create(AssetFolders.Join(_folder, folder));
                    folderOf[Path.GetFullPath(file)] = target;
                    all.Add(file);
                }
            }
        }

        if (all.Count > 0)
            await ImportAsync(all, folderOf);
    }

    private async Task<bool> ConfirmFolderImportAsync(IReadOnlyList<string> roots, FolderScan scan, int looseFiles)
    {
        string what = roots.Count == 1 ? $"the folder \"{new DirectoryInfo(roots[0]).Name}\"" : $"{roots.Count} folders";
        string count = scan.Stopped ? $"{scan.Files.Count:N0}" : scan.Files.Count.ToString("N0");

        var lines = new List<string>
        {
            scan.Stopped
                ? $"The counting stopped at {count} supported files because there is much more in {what}. Only these first {count} would be imported."
                : $"{count} supported {(scan.Files.Count == 1 ? "file" : "files")} in {scan.FolderCount:N0} {(scan.FolderCount == 1 ? "folder" : "folders")} ({FormatBytes(scan.Bytes)}) would be imported from {what}.",
        };
        if (scan.Skipped > 0)
            lines.Add($"{scan.Skipped:N0} other {(scan.Skipped == 1 ? "file is" : "files are")} not media and will be skipped.");
        if (looseFiles > 0)
            lines.Add($"{looseFiles:N0} {(looseFiles == 1 ? "file" : "files")} you dropped with it will be imported as well.");
        lines.Add("The folders are kept: they appear as folders of the Assets panel" + (_folder.Length > 0 ? $" inside \"{_folder}\"." : "."));
        if (scan.Broad)
            lines.Insert(0, "This looks like a whole drive or one of your main folders. Make sure this is what you want.");

        bool big = scan.Broad || scan.Stopped || scan.Files.Count >= 500;
        return await SparkyDialogs.ConfirmAsync(
            scan.Broad ? "Import a whole drive or main folder?" : "Import this folder?",
            string.Join("\n\n", lines),
            $"Import {count} {(scan.Files.Count == 1 ? "file" : "files")}",
            danger: big);
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double v = bytes;
        int u = 0;
        while (v >= 1024 && u < units.Length - 1)
        {
            v /= 1024;
            u++;
        }
        return u == 0 ? $"{bytes} B" : $"{v:0.#} {units[u]}";
    }
}
