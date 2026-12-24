namespace SparkyEdit.AssetPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SparkyEdit.Features;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Features;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

/// <summary>
/// Linked disk folders inside the Assets panel's Library view: browse real OS folders (e.g. an SFX or meme
/// folder with 1,000+ files) across every project without importing everything up front. Only files you drop
/// onto the timeline (or import via right-click) are added to the active project.
/// </summary>
public sealed partial class AssetPanelControl
{
    private const int LinkedPageSize = 200;
    private const double LinkedDragThresholdPx = 6.0;

    private string? _linkedRoot;
    private string? _linkedDir;
    private int _linkedShownLimit = LinkedPageSize;

    private WrapPanel? _linkedWrap;
    private Button? _linkedMoreBtn;
    private FileSystemWatcher? _linkedWatcher;
    private string? _linkedWatchedDir;
    private DispatcherTimer? _linkedWatchTimer;
    private bool _linkedAudioSubscribed;

    private static readonly EnumerationOptions RecursiveSearchOpts = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
    };

    private static readonly EnumerationOptions SingleDirOpts = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
        AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
    };

    private async Task LinkDiskFolderAsync()
    {
        string? folder = await SparkyDialogs.PickFolderAsync("Link a folder to the Library");
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            return;

        string normalized = LinkedFoldersStore.Normalize(folder);
        if (normalized.Length == 0)
            return;

        LinkedFoldersStore.Add(normalized);
        OpenLinkedFolder(normalized, normalized);
    }

    private void OpenLinkedFolder(string rootPath, string dirPath)
    {
        _linkedRoot = rootPath;
        _linkedDir = dirPath;
        _linkedShownLimit = LinkedPageSize;
        LibraryClearSelection();
        EnsureLinkedAudioHook();
        RefreshLibraryView();
    }

    private void CloseLinkedFolder()
    {
        _linkedRoot = null;
        _linkedDir = null;
        _linkedShownLimit = LinkedPageSize;
        StopLinkedFolderWatch();
        LinkedAudioPreview.Stop();
    }

    private void EnsureLinkedAudioHook()
    {
        if (_linkedAudioSubscribed)
            return;
        _linkedAudioSubscribed = true;
        LinkedAudioPreview.StateChanged += () =>
        {
            if (_linkedWrap == null)
                return;
            foreach (LinkedFileCard card in _linkedWrap.Children.OfType<LinkedFileCard>())
                card.RefreshPlayState();
        };
    }

    private void StopLinkedFolderWatch()
    {
        if (_linkedWatcher != null)
        {
            try { _linkedWatcher.Dispose(); } catch { }
            _linkedWatcher = null;
        }
        _linkedWatchedDir = null;
        _linkedWatchTimer?.Stop();
    }

    private void EnsureLinkedFolderWatch(string dir)
    {
        if (string.Equals(_linkedWatchedDir, dir, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return;

        StopLinkedFolderWatch();
        if (!Directory.Exists(dir))
            return;

        _linkedWatchTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _linkedWatchTimer.Tick += (_, _) =>
        {
            _linkedWatchTimer.Stop();
            if (_libraryMode && _linkedRoot != null)
                RefreshLinkedFolderView();
        };

        try
        {
            var watcher = new FileSystemWatcher(dir)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName,
                EnableRaisingEvents = true,
            };
            void Schedule() => Dispatcher.UIThread.Post(() =>
            {
                if (_linkedWatchTimer == null)
                    return;
                _linkedWatchTimer.Stop();
                _linkedWatchTimer.Start();
            });
            watcher.Created += (_, _) => Schedule();
            watcher.Deleted += (_, _) => Schedule();
            watcher.Renamed += (_, _) => Schedule();
            _linkedWatcher = watcher;
            _linkedWatchedDir = dir;
        }
        catch
        {
            // FUSE/network mounts or inotify limits may reject watchers; manual refresh still works.
        }
    }

    private void AppendLinkedRootTiles()
    {
        if (_libTiles == null)
            return;

        foreach (string root in LinkedFoldersStore.Folders)
            _libTiles.Children.Add(BuildLinkedRootTile(root));
        _libTiles.IsVisible = _libTiles.Children.Count > 0;
    }

    private Control BuildLinkedRootTile(string rootPath)
    {
        bool exists = Directory.Exists(rootPath);
        string name = Path.GetFileName(rootPath);
        if (string.IsNullOrEmpty(name))
            name = rootPath;

        var tile = MakeDiskFolderTile(
            name,
            subtitle: exists ? "Linked folder" : "Folder missing",
            isLinkedRoot: true,
            isMissing: !exists,
            tooltip: $"{rootPath}\nLinked folder — browse across every project without importing everything up front.",
            onOpen: () =>
            {
                if (Directory.Exists(rootPath))
                    OpenLinkedFolder(rootPath, rootPath);
                else
                    Notify(NotificationType.Warning, "Linked folder missing", $"Could not find:\n{rootPath}");
            });

        var menu = new ContextMenu();
        var openItem = new MenuItem { Header = "Open" };
        openItem.Click += (_, _) =>
        {
            if (Directory.Exists(rootPath))
                OpenLinkedFolder(rootPath, rootPath);
        };
        var revealItem = new MenuItem { Header = "Reveal in File Manager" };
        revealItem.Click += (_, _) => RevealInFileManager(rootPath);
        var unlinkItem = new MenuItem { Header = "Unlink Folder" };
        unlinkItem.Click += (_, _) =>
        {
            if (string.Equals(_linkedRoot, rootPath, StringComparison.Ordinal))
                CloseLinkedFolder();
            LinkedFoldersStore.Remove(rootPath);
        };
        menu.Items.Add(openItem);
        menu.Items.Add(revealItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(unlinkItem);
        tile.ContextMenu = menu;
        return tile;
    }

    private void RefreshLinkedFolderView()
    {
        if (_libWrap == null || _libEmpty == null || _libTiles == null || _libCrumbs == null || _linkedWrap == null || _linkedMoreBtn == null)
            return;

        if (_linkedRoot == null || _linkedDir == null || !Directory.Exists(_linkedDir))
        {
            CloseLinkedFolder();
            RefreshLibraryView();
            return;
        }

        EnsureLinkedFolderWatch(_linkedDir);

        _libWrap.IsVisible = false;
        _linkedWrap.IsVisible = true;

        string query = (_search.Text ?? string.Empty).Trim();
        bool searching = query.Length > 0;

        // Breadcrumbs: Library › Root › Sub1 › Sub2
        _libCrumbs.Children.Clear();
        _libCrumbs.Children.Add(MakeLinkedCrumb("Library", active: false, onClick: () =>
        {
            CloseLinkedFolder();
            _libFolder = string.Empty;
            RefreshLibraryView();
        }));

        string rootName = Path.GetFileName(_linkedRoot);
        if (string.IsNullOrEmpty(rootName))
            rootName = _linkedRoot;

        string rel = Path.GetRelativePath(_linkedRoot, _linkedDir);
        bool atRoot = rel == "." || string.IsNullOrEmpty(rel);
        _libCrumbs.Children.Add(new TextBlock { Text = "›", FontSize = 11, Foreground = ThemeColors.Neutral[8], VerticalAlignment = VerticalAlignment.Center });
        _libCrumbs.Children.Add(MakeLinkedCrumb(rootName, active: atRoot, onClick: () => OpenLinkedFolder(_linkedRoot, _linkedRoot)));

        if (!atRoot)
        {
            string walk = _linkedRoot;
            string[] parts = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i];
                if (part.Length == 0)
                    continue;
                walk = Path.Combine(walk, part);
                string target = walk;
                bool isLast = i == parts.Length - 1;
                _libCrumbs.Children.Add(new TextBlock { Text = "›", FontSize = 11, Foreground = ThemeColors.Neutral[8], VerticalAlignment = VerticalAlignment.Center });
                _libCrumbs.Children.Add(MakeLinkedCrumb(part, active: isLast, onClick: () => OpenLinkedFolder(_linkedRoot, target)));
            }
        }

        // Subfolder tiles (only when not searching)
        _libTiles.Children.Clear();
        if (!searching)
        {
            List<string> subDirs = [];
            try
            {
                subDirs = Directory.EnumerateDirectories(_linkedDir, "*", SingleDirOpts)
                    .Where(d => !Path.GetFileName(d).StartsWith('.'))
                    .OrderBy(d => Path.GetFileName(d), StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch { }

            foreach (string sub in subDirs)
            {
                string subName = Path.GetFileName(sub);
                var tile = MakeDiskFolderTile(
                    subName,
                    subtitle: "Folder",
                    isLinkedRoot: false,
                    isMissing: false,
                    tooltip: sub,
                    onOpen: () => OpenLinkedFolder(_linkedRoot, sub));

                var menu = new ContextMenu();
                var openItem = new MenuItem { Header = "Open" };
                openItem.Click += (_, _) => OpenLinkedFolder(_linkedRoot, sub);
                var revealItem = new MenuItem { Header = "Reveal in File Manager" };
                revealItem.Click += (_, _) => RevealInFileManager(sub);
                menu.Items.Add(openItem);
                menu.Items.Add(revealItem);
                tile.ContextMenu = menu;

                _libTiles.Children.Add(tile);
            }
        }
        _libTiles.IsVisible = _libTiles.Children.Count > 0;
        if (_libBar != null)
            _libBar.IsVisible = true;

        // Matching media files
        List<string> files = EnumerateLinkedMedia(_linkedDir, query, _filter, recursive: searching);
        RenderLinkedFiles(files, _linkedRoot);

        string hereName = Path.GetFileName(_linkedDir);
        if (string.IsNullOrEmpty(hereName))
            hereName = _linkedDir;

        _libEmpty.Text = searching
            ? $"No matching media in {hereName}"
            : "No supported media files in this folder";
        _libEmpty.IsVisible = files.Count == 0 && _libTiles.Children.Count == 0;

        _status.Foreground = ThemeColors.Neutral[9];
        _status.Text = searching
            ? $"{hereName}  ·  {files.Count} match{(files.Count == 1 ? "" : "es")}"
            : $"{hereName}  ·  {files.Count} file{(files.Count == 1 ? "" : "s")}";
    }

    private void RefreshLinkedSearchAtRoot(string query)
    {
        if (_linkedWrap == null || _linkedMoreBtn == null)
            return;

        EnsureLinkedAudioHook();
        List<string> matches = [];
        foreach (string root in LinkedFoldersStore.Folders)
        {
            if (Directory.Exists(root))
                matches.AddRange(EnumerateLinkedMedia(root, query, _filter, recursive: true));
        }

        if (matches.Count == 0)
        {
            _linkedWrap.Children.Clear();
            _linkedWrap.IsVisible = false;
            _linkedMoreBtn.IsVisible = false;
            return;
        }

        _linkedWrap.IsVisible = true;
        RenderLinkedFiles(matches, baseRoot: null);
    }

    private void RenderLinkedFiles(List<string> files, string? baseRoot)
    {
        if (_linkedWrap == null || _linkedMoreBtn == null)
            return;

        _linkedWrap.Children.Clear();
        int take = Math.Min(files.Count, _linkedShownLimit);
        for (int i = 0; i < take; i++)
        {
            string path = files[i];
            string tip = baseRoot != null ? Path.GetRelativePath(baseRoot, path) : path;
            var card = new LinkedFileCard(
                path,
                tip,
                onPlace: () => _ = PlaceLinkedFileAsync(path, null, null),
                onImportOnly: () => _ = ImportLinkedFileOnlyAsync(path),
                onDragStart: e => BeginLinkedFileDrag(path, e));
            _linkedWrap.Children.Add(card);
        }

        int remaining = files.Count - take;
        _linkedMoreBtn.IsVisible = remaining > 0;
        if (remaining > 0)
            _linkedMoreBtn.Content = $"Show more ({remaining} remaining)";
    }

    private List<string> EnumerateLinkedMedia(string dir, string query, TypeFilter filter, bool recursive)
    {
        var results = new List<string>();
        try
        {
            EnumerationOptions opts = recursive ? RecursiveSearchOpts : SingleDirOpts;
            foreach (string path in Directory.EnumerateFiles(dir, "*", opts))
            {
                string ext = Path.GetExtension(path);
                if (!IsSupportedLinkedFile(ext))
                    continue;

                if (filter != TypeFilter.All && (filter & LinkedFilterOf(ext)) == 0)
                    continue;

                if (query.Length > 0 && !Path.GetFileName(path).Contains(query, StringComparison.OrdinalIgnoreCase))
                    continue;

                results.Add(path);
            }
        }
        catch { }

        results.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(Path.GetFileName(a), Path.GetFileName(b)));
        return results;
    }

    private static bool IsSupportedLinkedFile(string ext) =>
        Core.AudioExtensions.Contains(ext) ||
        Core.VideoExtensions.Contains(ext) ||
        Core.ImageExtensions.Contains(ext) ||
        string.Equals(ext, ".glb", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(ext, ".gltf", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(ext, ".obj", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(ext, ".spcustom", StringComparison.OrdinalIgnoreCase);

    private static TypeFilter LinkedFilterOf(string ext)
    {
        if (Core.AudioExtensions.Contains(ext))
            return TypeFilter.Audio;
        if (Core.VideoExtensions.Contains(ext))
            return TypeFilter.Video;
        if (Core.ImageExtensions.Contains(ext))
            return TypeFilter.Image;
        if (string.Equals(ext, ".glb", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(ext, ".gltf", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(ext, ".obj", StringComparison.OrdinalIgnoreCase))
            return TypeFilter.ThreeD;
        return TypeFilter.All;
    }

    private async void BeginLinkedFileDrag(string filePath, PointerPressedEventArgs e)
    {
        LinkedFileDrag.Begin(filePath, PlaceLinkedFileAsync);
        try
        {
            await DragDrop.DoDragDropAsync(e, LinkedFileDrag.CreateTransfer(), DragDropEffects.Copy);
        }
        finally
        {
            LinkedFileDrag.End();
        }
    }

    private async Task PlaceLinkedFileAsync(string filePath, int? frame, int? track)
    {
        try
        {
            Asset? asset = await ImportOrFindLinkedAssetAsync(filePath);
            if (asset == null)
            {
                Notify(NotificationType.Warning, "Import failed", $"Could not import \"{Path.GetFileName(filePath)}\".");
                return;
            }

            if (frame.HasValue && track.HasValue)
                AssetPlacement.PlaceAt([asset], frame.Value, track.Value);
            else
                AssetPlacement.PlaceAtPlayhead([asset]);
        }
        catch (Exception ex)
        {
            Notify(NotificationType.Error, "Add to timeline", ex.Message);
        }
    }

    private async Task ImportLinkedFileOnlyAsync(string filePath)
    {
        try
        {
            Asset? asset = await ImportOrFindLinkedAssetAsync(filePath);
            if (asset != null)
                Notify(NotificationType.Information, "Added to project", $"Imported \"{asset.Name}\" into Assets.");
            else
                Notify(NotificationType.Warning, "Import failed", $"Could not import \"{Path.GetFileName(filePath)}\".");
        }
        catch (Exception ex)
        {
            Notify(NotificationType.Error, "Import failed", ex.Message);
        }
    }

    private static async Task<Asset?> ImportOrFindLinkedAssetAsync(string filePath)
    {
        string full = Path.GetFullPath(filePath);
        StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        Asset? FindExisting()
        {
            AssetsResult items = Core.Instance.GetProjectItems();
            return (Asset?)items.Audios.FirstOrDefault(a => string.Equals(a.SourcePath, full, cmp))
                ?? (Asset?)items.Videos.FirstOrDefault(a => string.Equals(a.SourcePath, full, cmp))
                ?? (Asset?)items.Images.FirstOrDefault(a => string.Equals(a.SourcePath, full, cmp))
                ?? (Asset?)items.Models.FirstOrDefault(a => string.Equals(a.SourcePath, full, cmp))
                ?? items.Customs.FirstOrDefault(a => string.Equals(a.SourcePath, full, cmp));
        }

        Asset? existing = FindExisting();
        if (existing != null)
            return existing;

        AssetsResult loaded = await Core.Instance.LoadMediaAsync([full]);
        return (Asset?)loaded.Audios.FirstOrDefault()
            ?? (Asset?)loaded.Videos.FirstOrDefault()
            ?? (Asset?)loaded.Images.FirstOrDefault()
            ?? (Asset?)loaded.Models.FirstOrDefault()
            ?? (Asset?)loaded.Customs.FirstOrDefault()
            ?? FindExisting();
    }

    private Control MakeLinkedCrumb(string text, bool active, Action onClick)
    {
        var label = new TextBlock
        {
            Text = text,
            FontSize = 11,
            FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal,
            Foreground = active ? ThemeColors.Neutral[14] : ThemeColors.Neutral[10],
            VerticalAlignment = VerticalAlignment.Center,
        };
        var host = new Border
        {
            Padding = new Thickness(4, 2),
            CornerRadius = new CornerRadius(3),
            Background = Brushes.Transparent,
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = label,
        };
        host.PointerEntered += (_, _) => host.Background = ThemeColors.Neutral[3];
        host.PointerExited += (_, _) => host.Background = Brushes.Transparent;
        host.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            if (e.GetCurrentPoint(host).Properties.IsLeftButtonPressed)
                onClick();
        };
        return host;
    }

    private Border MakeDiskFolderTile(
        string name,
        string subtitle,
        bool isLinkedRoot,
        bool isMissing,
        string tooltip,
        Action onOpen)
    {
        var badge = new TextBlock
        {
            Text = isLinkedRoot ? "LINK" : "DIR",
            FontSize = 8,
            FontWeight = FontWeight.Bold,
            Foreground = isMissing ? new SolidColorBrush(Color.FromRgb(235, 95, 95))
                : isLinkedRoot ? ThemeColors.Primary[8] : ThemeColors.Neutral[10],
            VerticalAlignment = VerticalAlignment.Center,
        };

        var title = new TextBlock
        {
            Text = name,
            FontSize = 11,
            FontWeight = FontWeight.Medium,
            Foreground = isMissing ? ThemeColors.Neutral[9] : ThemeColors.Neutral[16],
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        var sub = new TextBlock
        {
            Text = subtitle,
            FontSize = 9,
            Foreground = isMissing ? new SolidColorBrush(Color.FromRgb(235, 95, 95)) : ThemeColors.Neutral[9],
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        var topRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Children = { badge, title } };
        var content = new StackPanel { Spacing = 2, Margin = new Thickness(10, 7), Children = { topRow, sub } };

        var tile = new Border
        {
            Width = 156,
            Margin = new Thickness(0, 0, 8, 8),
            Background = ThemeColors.Neutral[2],
            BorderBrush = isLinkedRoot ? ThemeColors.Primary[8] : ThemeColors.Neutral[4],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = content,
        };
        ToolTip.SetTip(tile, tooltip);

        tile.PointerEntered += (_, _) => tile.Background = ThemeColors.Neutral[3];
        tile.PointerExited += (_, _) => tile.Background = ThemeColors.Neutral[2];
        tile.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(tile).Properties.IsLeftButtonPressed)
            {
                onOpen();
                e.Handled = true;
            }
        };
        return tile;
    }

    private static void RevealInFileManager(string path)
    {
        try
        {
            string target = Directory.Exists(path) ? path : Path.GetDirectoryName(path) ?? path;
            if (OperatingSystem.IsWindows())
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{target}\"") { UseShellExecute = true });
            else
                Process.Start(new ProcessStartInfo("xdg-open", target) { UseShellExecute = true });
        }
        catch { }
    }

    private sealed class LinkedFileCard : Border
    {
        private readonly string _filePath;
        private readonly Button? _playBtn;
        private Point? _pressPos;
        private PointerPressedEventArgs? _pressArgs;
        private bool _dragStarted;

        public LinkedFileCard(
            string filePath,
            string tooltipPath,
            Action onPlace,
            Action onImportOnly,
            Action<PointerPressedEventArgs> onDragStart)
        {
            _filePath = filePath;
            string name = Path.GetFileName(filePath);
            string ext = Path.GetExtension(filePath);
            bool isAudio = Core.AudioExtensions.Contains(ext);
            bool isGif = string.Equals(ext, ".gif", StringComparison.OrdinalIgnoreCase);

            string tag = isAudio ? "AUDIO"
                : isGif ? "GIF"
                : Core.VideoExtensions.Contains(ext) ? "VIDEO"
                : Core.ImageExtensions.Contains(ext) ? "IMAGE"
                : "3D";

            Color tagColor = isAudio ? Color.FromRgb(48, 160, 110)
                : isGif ? Color.FromRgb(56, 132, 224)
                : Core.VideoExtensions.Contains(ext) ? Color.FromRgb(110, 125, 220)
                : Color.FromRgb(190, 130, 50);

            Width = 156;
            Margin = new Thickness(0, 0, 8, 8);
            Background = ThemeColors.Neutral[2];
            BorderBrush = ThemeColors.Neutral[4];
            BorderThickness = new Thickness(1);
            CornerRadius = new CornerRadius(6);
            Cursor = new Cursor(StandardCursorType.Hand);

            long sizeBytes = 0;
            try { sizeBytes = new FileInfo(filePath).Length; } catch { }
            string sizeLabel = sizeBytes >= 1_048_576 ? $"{sizeBytes / 1_048_576.0:0.0} MB"
                : sizeBytes >= 1024 ? $"{sizeBytes / 1024.0:0} KB"
                : $"{sizeBytes} B";

            ToolTip.SetTip(this, $"{tooltipPath}\n{sizeLabel}  ·  Drag onto the timeline or double-click to add at playhead.");

            var badge = new Border
            {
                Background = new SolidColorBrush(tagColor),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(4, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = tag, FontSize = 8, FontWeight = FontWeight.Bold, Foreground = Brushes.White },
            };

            var sizeText = new TextBlock
            {
                Text = sizeLabel,
                FontSize = 9,
                Foreground = ThemeColors.Neutral[9],
                VerticalAlignment = VerticalAlignment.Center,
            };

            var topRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 5 };
            topRow.Children.Add(badge);
            Grid.SetColumn(sizeText, 1);
            topRow.Children.Add(sizeText);

            if (isAudio)
            {
                _playBtn = new Button
                {
                    Content = LinkedAudioPreview.IsPlaying(filePath) ? "■" : "▶",
                    Width = 22,
                    Height = 20,
                    Padding = new Thickness(0),
                    FontSize = 10,
                    Background = ThemeColors.Neutral[4],
                    Foreground = ThemeColors.Neutral[16],
                    BorderThickness = new Thickness(0),
                    CornerRadius = new CornerRadius(4),
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    VerticalContentAlignment = VerticalAlignment.Center,
                    Cursor = new Cursor(StandardCursorType.Hand),
                };
                ToolTip.SetTip(_playBtn, "Preview audio");
                _playBtn.Click += (_, e) =>
                {
                    LinkedAudioPreview.Toggle(filePath);
                    e.Handled = true;
                };
                Grid.SetColumn(_playBtn, 2);
                topRow.Children.Add(_playBtn);
            }

            var nameText = new TextBlock
            {
                Text = name,
                FontSize = 11,
                Foreground = ThemeColors.Neutral[15],
                TextTrimming = TextTrimming.CharacterEllipsis,
            };

            Child = new StackPanel
            {
                Spacing = 5,
                Margin = new Thickness(8, 7),
                Children = { topRow, nameText },
            };

            var menu = new ContextMenu();
            var addItem = new MenuItem { Header = "Add to Timeline" };
            addItem.Click += (_, _) => onPlace();
            var importItem = new MenuItem { Header = "Import to Project Assets" };
            importItem.Click += (_, _) => onImportOnly();
            var revealItem = new MenuItem { Header = "Reveal in File Manager" };
            revealItem.Click += (_, _) => RevealInFileManager(filePath);
            menu.Items.Add(addItem);
            menu.Items.Add(importItem);
            menu.Items.Add(new Separator());
            menu.Items.Add(revealItem);
            ContextMenu = menu;

            PointerEntered += (_, _) => BorderBrush = ThemeColors.Primary[8];
            PointerExited += (_, _) => BorderBrush = ThemeColors.Neutral[4];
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
                if (Math.Abs(cur.X - start.X) >= LinkedDragThresholdPx || Math.Abs(cur.Y - start.Y) >= LinkedDragThresholdPx)
                {
                    _dragStarted = true;
                    PointerPressedEventArgs args = _pressArgs;
                    _pressPos = null;
                    _pressArgs = null;
                    onDragStart(args);
                }
            };
            PointerReleased += (_, _) =>
            {
                _pressPos = null;
                _pressArgs = null;
                _dragStarted = false;
            };
        }

        public void RefreshPlayState()
        {
            if (_playBtn != null)
                _playBtn.Content = LinkedAudioPreview.IsPlaying(_filePath) ? "■" : "▶";
        }
    }
}
