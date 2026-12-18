namespace SparkyEdit.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using SparkyEdit.AssetPanel;
using SparkyEdit.Themes;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AssetCore = global::SparkyEdit.AssetPanel.Core;

/// <summary>
/// Modal thumbnail grid window for selecting one or more <see cref="MaterialAsset"/>s from the project
/// (mirrors <see cref="AssetImagePickerWindow"/>).
/// </summary>
public sealed class MaterialPickerWindow : Window
{
    private readonly bool _allowMultiple;
    private readonly Action<int>? _onCreated;
    private readonly TextBox _searchBox = new() { Watermark = "Search materials…", FontSize = 12 };
    private readonly WrapPanel _grid = new() { Orientation = Orientation.Horizontal };
    private readonly Button _selectBtn = new() { Content = "Select", FontSize = 12, Padding = new Thickness(14, 5), IsEnabled = false };
    private readonly HashSet<int> _selectedIds;
    private bool _confirmed;

    private MaterialPickerWindow(IReadOnlyList<int> currentIds, bool allowMultiple, Action<int>? onCreated)
    {
        _allowMultiple = allowMultiple;
        _onCreated = onCreated;
        _selectedIds = [.. currentIds];

        Title = allowMultiple ? "Select PBR Materials" : "Select PBR Material";
        Width = 580;
        Height = 460;
        MinWidth = 440;
        MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = ThemeColors.Neutral[1];

        _searchBox.TextChanged += (_, _) => RebuildGrid();

        var newBtn = new Button { Content = "+ New Material", FontSize = 12, Padding = new Thickness(10, 5) };
        newBtn.Click += (_, _) => CreateNewMaterial();

        var topBar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 8,
            Margin = new Thickness(0, 0, 0, 10),
        };
        topBar.Children.Add(_searchBox);
        Grid.SetColumn(newBtn, 1);
        topBar.Children.Add(newBtn);

        var gridHost = new Border
        {
            Background = ThemeColors.Neutral[2],
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8),
            Child = new ScrollViewer { Content = _grid },
        };

        var leftActionBtn = new Button
        {
            Content = allowMultiple ? "Select All" : "Clear",
            FontSize = 12,
            Padding = new Thickness(10, 5),
        };
        leftActionBtn.Click += (_, _) =>
        {
            if (allowMultiple)
            {
                foreach (MaterialAsset m in AssetCore.Instance.GetProjectItems().Materials)
                    _selectedIds.Add(m.Id);
                RebuildGrid();
            }
            else
            {
                _selectedIds.Clear();
                _confirmed = true;
                Close();
            }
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
        bottomBar.Children.Add(leftActionBtn);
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

    public static async Task<(bool Confirmed, IReadOnlyList<MaterialAsset> Selected)> PickAsync(
        Window? owner,
        IReadOnlyList<int> currentIds,
        bool allowMultiple = true,
        Action<int>? onCreated = null)
    {
        var win = new MaterialPickerWindow(currentIds, allowMultiple, onCreated);
        if (owner != null)
            await win.ShowDialog(owner);
        else
            win.Show();

        if (!win._confirmed)
            return (false, []);

        var chosen = AssetCore.Instance.GetProjectItems().Materials
            .Where(m => win._selectedIds.Contains(m.Id))
            .ToList();
        return (true, chosen);
    }

    private void RebuildGrid()
    {
        _grid.Children.Clear();
        string query = (_searchBox.Text ?? string.Empty).Trim();

        IReadOnlyList<MaterialAsset> mats = AssetCore.Instance.GetProjectItems().Materials;
        var filtered = mats
            .Where(m => query.Length == 0 || m.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (filtered.Count == 0)
        {
            _grid.Children.Add(new TextBlock
            {
                Text = mats.Count == 0
                    ? "No PBR materials in this project yet.\nClick \"+ New Material\" above to create one."
                    : "No matching materials.",
                FontSize = 12,
                Foreground = ThemeColors.Neutral[10],
                Margin = new Thickness(16),
            });
            UpdateSelectButton();
            return;
        }

        foreach (MaterialAsset mat in filtered)
        {
            MaterialAsset m = mat;
            bool isSel = _selectedIds.Contains(m.Id);

            var thumb = new Image
            {
                Width = 84,
                Height = 84,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                Source = PbrSphereThumbnail.Render(m, 160),
            };

            string info = $"M {m.Metallic:0.##} · R {m.Roughness:0.##}" + (m.Opacity < 0.995 ? $" · O {m.Opacity:0.##}" : string.Empty);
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
                        thumb,
                        new TextBlock
                        {
                            Text = m.Name,
                            FontSize = 11,
                            FontWeight = isSel ? FontWeight.SemiBold : FontWeight.Normal,
                            TextTrimming = TextTrimming.CharacterEllipsis,
                            HorizontalAlignment = HorizontalAlignment.Center,
                            Foreground = ThemeColors.Neutral[14],
                        },
                        new TextBlock
                        {
                            Text = info,
                            FontSize = 10,
                            HorizontalAlignment = HorizontalAlignment.Center,
                            Foreground = ThemeColors.Neutral[9],
                        },
                    },
                },
            };
            ToolTip.SetTip(card, $"{m.Name}\n{info}\nCtrl+Click to multi-select");
            card.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(card).Properties.IsLeftButtonPressed)
                    return;

                bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
                if (_allowMultiple && ctrl)
                {
                    if (!_selectedIds.Remove(m.Id))
                        _selectedIds.Add(m.Id);
                }
                else
                {
                    _selectedIds.Clear();
                    _selectedIds.Add(m.Id);
                }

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

        UpdateSelectButton();
    }

    private void UpdateSelectButton()
    {
        int n = _selectedIds.Count;
        _selectBtn.IsEnabled = n > 0;
        _selectBtn.Content = _allowMultiple && n > 1 ? $"Select ({n})" : "Select";
    }

    private void CreateNewMaterial()
    {
        var used = new HashSet<string>(AssetCore.Instance.GetProjectItems().Materials.Select(m => m.Name), StringComparer.OrdinalIgnoreCase);
        string name = "PBR Material";
        for (int i = 2; used.Contains(name); i++)
            name = $"PBR Material {i}";
        var mat = PbrMaterialPresets.Create(PbrMaterialPresets.All[0], name);
        AssetCore.Instance.Add(mat);
        _onCreated?.Invoke(mat.Id);
        if (!_allowMultiple)
            _selectedIds.Clear();
        _selectedIds.Add(mat.Id);
        RebuildGrid();
    }
}
