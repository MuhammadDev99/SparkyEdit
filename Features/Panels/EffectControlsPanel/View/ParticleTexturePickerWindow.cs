namespace SparkyEdit.EffectControlsPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using SparkyEdit.AssetPanel;
using SparkyEdit.Themes;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

/// <summary>
/// The window where the picture of a particle emitter is chosen: every image of the project as a thumbnail card in a scrolling grid (type in the box to filter by name). One click selects, a double click
/// (or Use) takes it. "Browse..." takes a file that is not in the project, "No texture" goes back to the round puffs. The result goes to one callback: a file path, or null for the round puffs.
/// </summary>
public static class ParticleTexturePickerWindow
{
    private const double CardWidth = 150, ImageHeight = 100;

    private sealed class Card
    {
        public required ImageAsset Asset;
        public required Border Frame;
    }

    public static void Show(Window? owner, string? currentPath, Action<string?> chosen)
    {
        ArgumentNullException.ThrowIfNull(chosen);
        owner ??= (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;

        List<ImageAsset> images = global::SparkyEdit.AssetPanel.Core.Instance.GetProjectItems().Images
            .Where(i => i.ParticleJson == null && !string.IsNullOrWhiteSpace(i.SourcePath))
            .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        string? selected = string.IsNullOrWhiteSpace(currentPath) ? null : currentPath;
        var cards = new List<Card>();
        var grid = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8) };
        var empty = new TextBlock
        {
            Text = "There are no images in the project yet. Import one in Assets, or use Browse...",
            Foreground = ThemeColors.Neutral[10],
            Margin = new Thickness(16),
            IsVisible = images.Count == 0,
            TextWrapping = TextWrapping.Wrap,
        };

        var window = new Window
        {
            Title = "Particle texture",
            Width = 760,
            Height = 560,
            MinWidth = 420,
            MinHeight = 320,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = ThemeColors.Neutral[2],
            RequestedThemeVariant = global::SparkyEdit.Features.ThemeService.CurrentVariant,
        };

        void Take(string? path)
        {
            chosen(path);
            window.Close();
        }

        void Highlight()
        {
            foreach (Card c in cards)
            {
                bool on = selected != null && string.Equals(c.Asset.SourcePath, selected, StringComparison.OrdinalIgnoreCase);
                c.Frame.BorderBrush = on ? ThemeColors.Primary[8] : ThemeColors.Neutral[4];
                c.Frame.BorderThickness = new Thickness(on ? 2 : 1);
            }
        }

        foreach (ImageAsset asset in images)
        {
            var picture = new Image { Stretch = Stretch.Uniform, Height = ImageHeight };
            var name = new TextBlock
            {
                Text = asset.Name,
                FontSize = 11,
                Foreground = ThemeColors.Neutral[13],
                TextTrimming = TextTrimming.CharacterEllipsis,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(4, 4, 4, 2),
            };
            var stack = new StackPanel();
            stack.Children.Add(new Border { Background = ThemeColors.Neutral[1], Height = ImageHeight, Child = picture });
            stack.Children.Add(name);
            var frame = new Border
            {
                Width = CardWidth,
                Margin = new Thickness(4),
                CornerRadius = new CornerRadius(4),
                Background = ThemeColors.Neutral[3],
                BorderBrush = ThemeColors.Neutral[4],
                BorderThickness = new Thickness(1),
                Cursor = new Cursor(StandardCursorType.Hand),
                ClipToBounds = true,
                Child = stack,
            };
            ToolTip.SetTip(frame, asset.SourcePath);
            string path = asset.SourcePath;
            frame.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(frame).Properties.IsLeftButtonPressed)
                    return;
                selected = path;
                Highlight();
                if (e.ClickCount >= 2)
                    Take(path);
            };
            cards.Add(new Card { Asset = asset, Frame = frame });
            grid.Children.Add(frame);
            _ = LoadThumbnailAsync(path, picture);
        }
        Highlight();

        var filter = new TextBox { Watermark = "Search images...", Margin = new Thickness(8, 8, 8, 0) };
        filter.TextChanged += (_, _) =>
        {
            string text = filter.Text?.Trim() ?? string.Empty;
            foreach (Card c in cards)
                c.Frame.IsVisible = text.Length == 0 || c.Asset.Name.Contains(text, StringComparison.OrdinalIgnoreCase);
        };

        var browse = new Button { Content = "Browse..." };
        browse.Click += async (_, _) =>
        {
            IReadOnlyList<IStorageFile> files = await window.StorageProvider.OpenFilePickerSafeAsync(new FilePickerOpenOptions
            {
                Title = "Particle texture",
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("Pictures") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.bmp", "*.gif"] }],
            });
            if (files.Count > 0 && files[0].TryGetLocalPath() is { } p)
                Take(p);
        };
        var none = new Button { Content = "No texture (round puffs)" };
        none.Click += (_, _) => Take(null);
        var cancel = new Button { Content = "Cancel" };
        cancel.Click += (_, _) => window.Close();
        var use = new Button { Content = "Use selected" };
        use.Click += (_, _) =>
        {
            if (selected != null)
                Take(selected);
        };

        var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        left.Children.Add(browse);
        left.Children.Add(none);
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        right.Children.Add(cancel);
        right.Children.Add(use);
        var bar = new Grid { Margin = new Thickness(8) };
        bar.Children.Add(left);
        bar.Children.Add(right);

        var hint = new TextBlock
        {
            Text = "A file name like smoke_4x4.png is read as a sprite sheet of 4 x 4 pictures.",
            FontSize = 11,
            Foreground = ThemeColors.Neutral[10],
            Margin = new Thickness(10, 4, 8, 0),
        };

        var list = new StackPanel();
        list.Children.Add(empty);
        list.Children.Add(grid);

        var top = new StackPanel();
        top.Children.Add(filter);
        top.Children.Add(hint);

        var dock = new DockPanel();
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(bar, Dock.Bottom);
        dock.Children.Add(top);
        dock.Children.Add(bar);
        dock.Children.Add(new ScrollViewer { HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, Content = list });
        window.Content = dock;

        window.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
                window.Close();
        };

        if (owner != null)
            _ = window.ShowDialog(owner);
        else
            window.Show();
    }

    /// <summary>Decodes the picture small (off the UI thread) and shows it; a file that cannot be read just stays empty.</summary>
    private static async Task LoadThumbnailAsync(string path, Image target)
    {
        Bitmap? bitmap = await Task.Run(() =>
        {
            try
            {
                using FileStream stream = File.OpenRead(path);
                return Bitmap.DecodeToWidth(stream, 300);
            }
            catch
            {
                return null;
            }
        }).ConfigureAwait(false);

        if (bitmap != null)
            await Dispatcher.UIThread.InvokeAsync(() => target.Source = bitmap);
    }
}
