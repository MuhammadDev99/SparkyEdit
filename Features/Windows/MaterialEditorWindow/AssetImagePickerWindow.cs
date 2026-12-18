namespace SparkyEdit.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using SparkyEdit.AssetPanel;
using SparkyEdit.Themes;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AssetCore = global::SparkyEdit.AssetPanel.Core;

/// <summary>
/// Modal thumbnail grid window for picking an <see cref="ImageAsset"/> from the Assets panel
/// (with search, clear, and Import Image to Assets).
/// </summary>
public sealed class AssetImagePickerWindow : Window
{
    private static readonly Dictionary<(string Path, DateTime Mtime), Bitmap> ThumbCache = [];

    private readonly string _mapName;
    private readonly Func<string, Task>? _importImageAsync;
    private readonly TextBox _searchBox = new() { Watermark = "Search images in Assets…", FontSize = 12 };
    private readonly WrapPanel _grid = new() { Orientation = Orientation.Horizontal };
    private readonly Button _selectBtn = new() { Content = "Select", FontSize = 12, Padding = new Thickness(14, 5), IsEnabled = false };

    private string? _selectedPath;
    private bool _confirmed;

    private AssetImagePickerWindow(string mapName, string? currentPath, Func<string, Task>? importImageAsync)
    {
        _mapName = mapName;
        _selectedPath = currentPath;
        _importImageAsync = importImageAsync;

        Title = $"Select {mapName} Texture";
        Width = 580;
        Height = 460;
        MinWidth = 440;
        MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = ThemeColors.Neutral[1];

        _searchBox.TextChanged += (_, _) => RebuildGrid();

        var importBtn = new Button { Content = "Import Image…", FontSize = 12, Padding = new Thickness(10, 5) };
        importBtn.Click += async (_, _) => await ImportAsync();

        var topBar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 8,
            Margin = new Thickness(0, 0, 0, 10),
        };
        topBar.Children.Add(_searchBox);
        Grid.SetColumn(importBtn, 1);
        topBar.Children.Add(importBtn);

        var gridHost = new Border
        {
            Background = ThemeColors.Neutral[2],
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8),
            Child = new ScrollViewer { Content = _grid },
        };

        var clearBtn = new Button { Content = "Clear Map", FontSize = 12, Padding = new Thickness(10, 5) };
        clearBtn.Click += (_, _) =>
        {
            _selectedPath = null;
            _confirmed = true;
            Close();
        };

        var cancelBtn = new Button { Content = "Cancel", FontSize = 12, Padding = new Thickness(12, 5) };
        cancelBtn.Click += (_, _) => Close();

        _selectBtn.Click += (_, _) =>
        {
            _confirmed = true;
            Close();
        };

        var bottomBar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"),
            ColumnSpacing = 8,
            Margin = new Thickness(0, 10, 0, 0),
        };
        bottomBar.Children.Add(clearBtn);
        Grid.SetColumn(cancelBtn, 2);
        Grid.SetColumn(_selectBtn, 3);
        bottomBar.Children.Add(cancelBtn);
        bottomBar.Children.Add(_selectBtn);

        var root = new DockPanel { Margin = new Thickness(14) };
        DockPanel.SetDock(topBar, Dock.Top);
        DockPanel.SetDock(bottomBar, Dock.Bottom);
        root.Children.Add(topBar);
        root.Children.Add(bottomBar);
        root.Children.Add(gridHost);
        Content = root;

        RebuildGrid();
    }

    public static async Task<(bool Confirmed, string? Path)> PickAsync(
        Window? owner,
        string mapName,
        string? currentPath,
        Func<string, Task>? importImageAsync)
    {
        var win = new AssetImagePickerWindow(mapName, currentPath, importImageAsync);
        if (owner != null)
            await win.ShowDialog(owner);
        else
            win.Show();
        return (win._confirmed, win._selectedPath);
    }

    private void RebuildGrid()
    {
        _grid.Children.Clear();
        string query = (_searchBox.Text ?? string.Empty).Trim();

        IReadOnlyList<ImageAsset> images = AssetCore.Instance.GetProjectItems().Images;
        var filtered = images
            .Where(img => img.ParticleJson == null && !string.IsNullOrEmpty(img.SourcePath))
            .Where(img => query.Length == 0 || img.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (filtered.Count == 0)
        {
            _grid.Children.Add(new TextBlock
            {
                Text = images.Count == 0
                    ? "No images in Assets yet.\nClick \"Import Image…\" above to add one."
                    : "No matching images in Assets.",
                FontSize = 12,
                Foreground = ThemeColors.Neutral[10],
                Margin = new Thickness(16),
            });
            _selectBtn.IsEnabled = !string.IsNullOrEmpty(_selectedPath);
            return;
        }

        foreach (ImageAsset img in filtered)
        {
            string srcPath = img.SourcePath!;
            bool isSel = string.Equals(_selectedPath, srcPath, StringComparison.Ordinal);

            var thumb = new Image
            {
                Width = 104,
                Height = 74,
                Stretch = Stretch.UniformToFill,
                Source = LoadThumb(srcPath),
            };
            var thumbFrame = new Border
            {
                Width = 104,
                Height = 74,
                CornerRadius = new CornerRadius(4),
                ClipToBounds = true,
                Background = ThemeColors.Neutral[1],
                Child = thumb,
            };

            string dims = img.Metadata is { Width: > 0, Height: > 0 } m ? $"{m.Width}×{m.Height}" : string.Empty;
            var card = new Border
            {
                Width = 120,
                Padding = new Thickness(7),
                Margin = new Thickness(0, 0, 8, 8),
                CornerRadius = new CornerRadius(6),
                Background = isSel ? ThemeColors.Primary[3] : ThemeColors.Neutral[3],
                BorderBrush = isSel ? ThemeColors.Primary[7] : ThemeColors.Neutral[5],
                BorderThickness = new Thickness(isSel ? 1.5 : 1),
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = new StackPanel
                {
                    Spacing = 4,
                    Children =
                    {
                        thumbFrame,
                        new TextBlock
                        {
                            Text = img.Name,
                            FontSize = 11,
                            FontWeight = isSel ? FontWeight.SemiBold : FontWeight.Normal,
                            TextTrimming = TextTrimming.CharacterEllipsis,
                            Foreground = ThemeColors.Neutral[14],
                        },
                        new TextBlock
                        {
                            Text = dims,
                            FontSize = 10,
                            Foreground = ThemeColors.Neutral[9],
                        },
                    },
                },
            };
            ToolTip.SetTip(card, $"{img.Name}\n{dims}");
            card.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(card).Properties.IsLeftButtonPressed)
                    return;
                _selectedPath = srcPath;
                if (e.ClickCount >= 2)
                {
                    _confirmed = true;
                    Close();
                    return;
                }
                RebuildGrid();
            };
            _grid.Children.Add(card);
        }

        _selectBtn.IsEnabled = !string.IsNullOrEmpty(_selectedPath);
    }

    private async Task ImportAsync()
    {
        IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = $"Import {_mapName} Texture to Assets",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Images") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp"] }],
        });
        if (files.Count == 0 || files[0].TryGetLocalPath() is not { } local)
            return;

        if (_importImageAsync != null)
            await _importImageAsync(local);
        _selectedPath = local;
        RebuildGrid();
    }

    private static Bitmap? LoadThumb(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;
            DateTime mtime = File.GetLastWriteTimeUtc(path);
            var key = (path, mtime);
            if (ThumbCache.TryGetValue(key, out Bitmap? cached))
                return cached;
            using FileStream fs = File.OpenRead(path);
            var bmp = Bitmap.DecodeToWidth(fs, 208);
            ThumbCache[key] = bmp;
            return bmp;
        }
        catch
        {
            return null;
        }
    }
}
