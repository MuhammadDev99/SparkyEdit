namespace SparkyEdit.MaterialsPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using SparkyEdit.AssetPanel;
using SparkyEdit.Features;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AssetCore = global::SparkyEdit.AssetPanel.Core;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;

/// <summary>
/// Proper PBR Material Inspector panel: edits whichever <see cref="MaterialAsset"/>(s) are currently selected
/// in the Assets panel (single or multi-select, just like Effect Controls on clips), with 44×44 texture map
/// placeholders supporting click-to-browse, drag-and-drop from Assets/files, live preview, and clear.
/// </summary>
public sealed class MaterialsPanelControl : UserControl
{
    private readonly Action<int>? _onMaterialEdited;
    private readonly Action<int>? _onMaterialCreated;
    private readonly Func<string, System.Threading.Tasks.Task>? _importImageAsync;

    private readonly List<MaterialAsset> _targets = [];
    private readonly Grid _emptyState;
    private readonly ScrollViewer _inspectorScroll;
    private readonly Button _applyBtn;

    private readonly Image _preview = new() { Width = 64, Height = 64, Stretch = Stretch.Uniform };
    private readonly Border _multiBadge;
    private readonly TextBlock _multiBadgeText = new() { FontSize = 10, FontWeight = FontWeight.SemiBold, Foreground = ThemeColors.Neutral[14] };
    private readonly TextBox _nameBox = new() { FontSize = 12, FontWeight = FontWeight.SemiBold };

    private readonly Border _baseSwatch = new() { Width = 24, Height = 20, CornerRadius = new CornerRadius(4), BorderBrush = ThemeColors.Neutral[6], BorderThickness = new Thickness(1) };
    private readonly TextBox _baseHexBox = new() { Width = 84, FontSize = 11 };
    private readonly Border _emissiveSwatch = new() { Width = 24, Height = 20, CornerRadius = new CornerRadius(4), BorderBrush = ThemeColors.Neutral[6], BorderThickness = new Thickness(1) };
    private readonly TextBox _emissiveHexBox = new() { Width = 84, FontSize = 11 };

    private readonly Slider _metallicSlider = new() { Minimum = 0, Maximum = 1, SmallChange = 0.01, LargeChange = 0.1 };
    private readonly Slider _roughnessSlider = new() { Minimum = 0.04, Maximum = 1, SmallChange = 0.01, LargeChange = 0.1 };
    private readonly Slider _opacitySlider = new() { Minimum = 0, Maximum = 1, SmallChange = 0.01, LargeChange = 0.1 };
    private readonly Slider _normalSlider = new() { Minimum = 0, Maximum = 2, SmallChange = 0.02, LargeChange = 0.2 };
    private readonly Slider _aoSlider = new() { Minimum = 0, Maximum = 1, SmallChange = 0.02, LargeChange = 0.1 };
    private readonly Slider _emissiveStrSlider = new() { Minimum = 0, Maximum = 10, SmallChange = 0.1, LargeChange = 1.0 };
    private readonly Slider _tilingSlider = new() { Minimum = 0.1, Maximum = 20, SmallChange = 0.1, LargeChange = 1.0 };

    private readonly TextBlock _metallicVal = ValueText();
    private readonly TextBlock _roughnessVal = ValueText();
    private readonly TextBlock _opacityVal = ValueText();
    private readonly TextBlock _normalVal = ValueText();
    private readonly TextBlock _aoVal = ValueText();
    private readonly TextBlock _emissiveStrVal = ValueText();
    private readonly TextBlock _tilingVal = ValueText();

    private readonly TextureMapSlot _albedoSlot;
    private readonly TextureMapSlot _metallicSlot;
    private readonly TextureMapSlot _roughnessSlot;
    private readonly TextureMapSlot _opacitySlot;
    private readonly TextureMapSlot _normalSlot;
    private readonly TextureMapSlot _aoSlot;
    private readonly TextureMapSlot _emissiveSlot;

    private bool _syncing;

    public MaterialsPanelControl(
        Action<int>? onMaterialEdited = null,
        Action<int>? onMaterialCreated = null,
        Func<string, System.Threading.Tasks.Task>? importImageAsync = null)
    {
        _onMaterialEdited = onMaterialEdited;
        _onMaterialCreated = onMaterialCreated;
        _importImageAsync = importImageAsync;

        _albedoSlot = new TextureMapSlot("Albedo", path => ApplyMap(m =>
        {
            m.AlbedoMapPath = path;
            if (!string.IsNullOrEmpty(path))
                m.BaseColor = 0xFFFFFFFF;
        }), ImportAndAssignAsync);
        _metallicSlot = new TextureMapSlot("Metallic", path => ApplyMap(m => m.MetallicMapPath = path), ImportAndAssignAsync);
        _roughnessSlot = new TextureMapSlot("Roughness", path => ApplyMap(m => m.RoughnessMapPath = path), ImportAndAssignAsync);
        _opacitySlot = new TextureMapSlot("Opacity", path => ApplyMap(m => m.OpacityMapPath = path), ImportAndAssignAsync);
        _normalSlot = new TextureMapSlot("Normal", path => ApplyMap(m => m.NormalMapPath = path), ImportAndAssignAsync);
        _aoSlot = new TextureMapSlot("AO", path => ApplyMap(m => m.AoMapPath = path), ImportAndAssignAsync);
        _emissiveSlot = new TextureMapSlot("Emissive", path => ApplyMap(m => m.EmissiveMapPath = path), ImportAndAssignAsync);

        _multiBadge = new Border
        {
            Background = ThemeColors.Primary[6],
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(6, 2),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            IsVisible = false,
            Child = _multiBadgeText,
        };

        var topBar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto"),
            ColumnSpacing = 6,
            Margin = new Thickness(0, 0, 0, 8),
        };
        topBar.Children.Add(new TextBlock
        {
            Text = "Materials",
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeColors.Neutral[14],
            VerticalAlignment = VerticalAlignment.Center,
        });

        var selectBtn = new Button { Content = "Select…", FontSize = 11, Padding = new Thickness(8, 4) };
        selectBtn.Click += async (_, _) => await OpenMaterialPickerAsync();
        Grid.SetColumn(selectBtn, 1);
        topBar.Children.Add(selectBtn);

        var newBtn = new Button { Content = "+ New", FontSize = 11, Padding = new Thickness(8, 4) };
        newBtn.Click += (_, _) => CreateMaterial();
        Grid.SetColumn(newBtn, 2);
        topBar.Children.Add(newBtn);

        _applyBtn = new Button { Content = "Apply to Clip", FontSize = 11, Padding = new Thickness(8, 4), IsEnabled = false };
        _applyBtn.Click += (_, _) => ApplyPrimaryToTimeline();
        Grid.SetColumn(_applyBtn, 3);
        topBar.Children.Add(_applyBtn);

        _emptyState = BuildEmptyState();
        _inspectorScroll = new ScrollViewer { Content = BuildInspectorBody(), IsVisible = false };

        var root = new DockPanel { Margin = new Thickness(10) };
        DockPanel.SetDock(topBar, Dock.Top);
        root.Children.Add(topBar);
        root.Children.Add(new Grid { Children = { _emptyState, _inspectorScroll } });

        Content = root;

        AttachedToVisualTree += (_, _) => AssetCore.Instance.PoolChanged += OnPoolChanged;
        DetachedFromVisualTree += (_, _) => AssetCore.Instance.PoolChanged -= OnPoolChanged;
    }

    /// <summary>Called by MainWindow whenever selection in Assets changes.</summary>
    public void SetSelectedAssets(IReadOnlyList<Asset> selectedAssets)
    {
        _targets.Clear();
        foreach (Asset asset in selectedAssets)
        {
            if (asset is MaterialAsset mat)
                _targets.Add(mat);
        }
        RefreshView();
    }

    private void OnPoolChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            // Drop any deleted materials
            for (int i = _targets.Count - 1; i >= 0; i--)
            {
                if (AssetCore.Instance.FindById(_targets[i].Id) is not MaterialAsset)
                    _targets.RemoveAt(i);
            }
            RefreshView();
        });
    }

    private Grid BuildEmptyState()
    {
        var pickBtn = new Button
        {
            Content = "Select Materials…",
            FontSize = 12,
            Padding = new Thickness(12, 6),
        };
        pickBtn.Click += async (_, _) => await OpenMaterialPickerAsync();

        var newBtn = new Button
        {
            Content = "+ New Material",
            FontSize = 12,
            Padding = new Thickness(12, 6),
        };
        newBtn.Click += (_, _) => CreateMaterial();

        var btnRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 8, 0, 0),
            Children = { pickBtn, newBtn },
        };

        var stack = new StackPanel
        {
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Text = "No material selected",
                    FontSize = 13,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = ThemeColors.Neutral[12],
                    HorizontalAlignment = HorizontalAlignment.Center,
                },
                new TextBlock
                {
                    Text = "Select one or more PBR materials in Assets\nor click \"Select Materials…\" below.",
                    FontSize = 11.5,
                    Foreground = ThemeColors.Neutral[9],
                    TextAlignment = TextAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center,
                },
                btnRow,
            },
        };
        return new Grid { Children = { stack } };
    }

    private Control BuildInspectorBody()
    {
        _nameBox.TextChanged += (_, _) =>
        {
            if (_syncing || _targets.Count != 1) return;
            string n = (_nameBox.Text ?? string.Empty).Trim();
            if (n.Length > 0)
            {
                _targets[0].Name = n;
                NotifyTargetsChanged();
            }
        };

        _baseSwatch.Cursor = new Cursor(StandardCursorType.Hand);
        ToolTip.SetTip(_baseSwatch, "Click to pick Base Color");
        _baseSwatch.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(_baseSwatch).Properties.IsLeftButtonPressed || _targets.Count == 0) return;
            e.Handled = true;
            uint cur = _targets[0].BaseColor;
            SparkyEdit.EffectControlsPanel.ColorPickerWindow.Show(TopLevel.GetTopLevel(this) as Window, "Base Color", (byte)(cur >> 16), (byte)(cur >> 8), (byte)cur, (r, g, b, _) =>
            {
                uint argb = 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;
                _syncing = true;
                _baseSwatch.Background = new SolidColorBrush(Color.FromUInt32(argb));
                _baseHexBox.Text = $"#{argb & 0xFFFFFF:X6}";
                _syncing = false;
                foreach (MaterialAsset m in _targets) m.BaseColor = argb;
                NotifyTargetsChanged();
            });
        };

        _emissiveSwatch.Cursor = new Cursor(StandardCursorType.Hand);
        ToolTip.SetTip(_emissiveSwatch, "Click to pick Emissive Color");
        _emissiveSwatch.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(_emissiveSwatch).Properties.IsLeftButtonPressed || _targets.Count == 0) return;
            e.Handled = true;
            uint cur = _targets[0].EmissiveColor;
            SparkyEdit.EffectControlsPanel.ColorPickerWindow.Show(TopLevel.GetTopLevel(this) as Window, "Emissive Color", (byte)(cur >> 16), (byte)(cur >> 8), (byte)cur, (r, g, b, _) =>
            {
                uint argb = 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;
                _syncing = true;
                _emissiveSwatch.Background = new SolidColorBrush(Color.FromUInt32(argb));
                _emissiveHexBox.Text = $"#{argb & 0xFFFFFF:X6}";
                _syncing = false;
                foreach (MaterialAsset m in _targets) m.EmissiveColor = argb;
                NotifyTargetsChanged();
            });
        };

        _baseHexBox.TextChanged += (_, _) =>
        {
            if (_syncing || _targets.Count == 0) return;
            if (TryParseHex(_baseHexBox.Text, out uint c))
            {
                _baseSwatch.Background = new SolidColorBrush(Color.FromUInt32(c));
                foreach (MaterialAsset m in _targets) m.BaseColor = c;
                NotifyTargetsChanged();
            }
        };

        _emissiveHexBox.TextChanged += (_, _) =>
        {
            if (_syncing || _targets.Count == 0) return;
            if (TryParseHex(_emissiveHexBox.Text, out uint c))
            {
                _emissiveSwatch.Background = new SolidColorBrush(Color.FromUInt32(c));
                foreach (MaterialAsset m in _targets) m.EmissiveColor = c;
                NotifyTargetsChanged();
            }
        };

        HookSlider(_metallicSlider, _metallicVal, (m, v) => m.Metallic = v);
        HookSlider(_roughnessSlider, _roughnessVal, (m, v) => m.Roughness = v);
        HookSlider(_opacitySlider, _opacityVal, (m, v) => m.Opacity = v);
        HookSlider(_normalSlider, _normalVal, (m, v) => m.NormalStrength = v);
        HookSlider(_aoSlider, _aoVal, (m, v) => m.AoStrength = v);
        HookSlider(_emissiveStrSlider, _emissiveStrVal, (m, v) => m.EmissiveStrength = v);
        HookSlider(_tilingSlider, _tilingVal, (m, v) => m.UvTiling = v);

        // 1. Identity Card (no preset chips)
        var previewBox = new Border
        {
            Background = ThemeColors.Neutral[1],
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(4),
            Child = new Grid { Children = { _preview, _multiBadge } },
        };
        var nameCol = new StackPanel
        {
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = "Material", FontSize = 11, Foreground = ThemeColors.Neutral[10] },
                _nameBox,
            },
        };
        var headerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10 };
        headerGrid.Children.Add(previewBox);
        Grid.SetColumn(nameCol, 1);
        headerGrid.Children.Add(nameCol);

        var identityCard = SectionCard(null, headerGrid);

        // 2. Surface Card
        var surfaceCard = SectionCard("Surface", new StackPanel
        {
            Spacing = 8,
            Children =
            {
                ColorWithSlotRow("Base Color", _baseSwatch, _baseHexBox, _albedoSlot),
                SliderWithSlotRow("Metallic", _metallicSlider, _metallicVal, _metallicSlot),
                SliderWithSlotRow("Roughness", _roughnessSlider, _roughnessVal, _roughnessSlot),
                SliderWithSlotRow("Opacity", _opacitySlider, _opacityVal, _opacitySlot),
            },
        });

        // 3. Detail & Mapping Card
        var detailCard = SectionCard("Detail & Mapping", new StackPanel
        {
            Spacing = 8,
            Children =
            {
                SliderWithSlotRow("Normal", _normalSlider, _normalVal, _normalSlot),
                SliderWithSlotRow("Occlusion", _aoSlider, _aoVal, _aoSlot),
                SliderOnlyRow("UV Tiling", _tilingSlider, _tilingVal),
            },
        });

        // 4. Emission Card
        var emissionCard = SectionCard("Emission", new StackPanel
        {
            Spacing = 8,
            Children =
            {
                ColorWithSlotRow("Emissive Color", _emissiveSwatch, _emissiveHexBox, _emissiveSlot),
                SliderOnlyRow("Glow Strength", _emissiveStrSlider, _emissiveStrVal),
            },
        });

        return new StackPanel
        {
            Spacing = 8,
            Margin = new Thickness(0, 0, 4, 12),
            Children = { identityCard, surfaceCard, detailCard, emissionCard },
        };
    }

    private static Border SectionCard(string? title, Control body)
    {
        var stack = new StackPanel { Spacing = 6 };
        if (!string.IsNullOrEmpty(title))
        {
            stack.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 11.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = ThemeColors.Neutral[12],
            });
        }
        stack.Children.Add(body);
        return new Border
        {
            Background = ThemeColors.Neutral[2],
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10),
            Child = stack,
        };
    }

    private static Control ColorWithSlotRow(string label, Border swatch, TextBox hexBox, TextureMapSlot slot)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("84,Auto,*,Auto"), ColumnSpacing = 8 };
        g.Children.Add(new TextBlock { Text = label, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Foreground = ThemeColors.Neutral[13] });
        swatch.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(swatch, 1);
        g.Children.Add(swatch);
        hexBox.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(hexBox, 2);
        g.Children.Add(hexBox);
        Grid.SetColumn(slot, 3);
        g.Children.Add(slot);
        return g;
    }

    private static Control SliderWithSlotRow(string label, Slider slider, TextBlock valText, TextureMapSlot slot)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("84,*,38,Auto"), ColumnSpacing = 8 };
        g.Children.Add(new TextBlock { Text = label, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Foreground = ThemeColors.Neutral[13] });
        slider.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(slider, 1);
        g.Children.Add(slider);
        Grid.SetColumn(valText, 2);
        g.Children.Add(valText);
        Grid.SetColumn(slot, 3);
        g.Children.Add(slot);
        return g;
    }

    private static Control SliderOnlyRow(string label, Slider slider, TextBlock valText)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("84,*,38"), ColumnSpacing = 8 };
        g.Children.Add(new TextBlock { Text = label, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Foreground = ThemeColors.Neutral[13] });
        slider.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(slider, 1);
        g.Children.Add(slider);
        Grid.SetColumn(valText, 2);
        g.Children.Add(valText);
        return g;
    }

    private static TextBlock ValueText() => new()
    {
        FontSize = 11,
        VerticalAlignment = VerticalAlignment.Center,
        HorizontalAlignment = HorizontalAlignment.Right,
        Foreground = ThemeColors.Neutral[11],
    };

    private void HookSlider(Slider slider, TextBlock valText, Action<MaterialAsset, double> setter)
    {
        slider.PropertyChanged += (_, e) =>
        {
            if (e.Property != RangeBase.ValueProperty || _syncing || _targets.Count == 0)
                return;
            valText.Text = $"{slider.Value:0.00}";
            foreach (MaterialAsset m in _targets)
                setter(m, slider.Value);
            NotifyTargetsChanged();
        };
    }

    private void ApplyMap(Action<MaterialAsset> setter)
    {
        if (_targets.Count == 0) return;
        foreach (MaterialAsset m in _targets)
            setter(m);
        SyncControls();
        NotifyTargetsChanged();
    }

    private async System.Threading.Tasks.Task ImportAndAssignAsync(string path, Action<string?> assign)
    {
        if (_importImageAsync != null)
            await _importImageAsync(path);
        assign(path);
    }

    private void RefreshView()
    {
        bool hasAny = _targets.Count > 0;
        _emptyState.IsVisible = !hasAny;
        _inspectorScroll.IsVisible = hasAny;
        _applyBtn.IsEnabled = hasAny;
        if (hasAny)
            SyncControls();
    }

    private void SyncControls()
    {
        if (_targets.Count == 0) return;
        _syncing = true;
        try
        {
            MaterialAsset primary = _targets[0];
            bool multi = _targets.Count > 1;
            _multiBadge.IsVisible = multi;
            _multiBadgeText.Text = $"{_targets.Count}";
            _nameBox.IsEnabled = !multi;
            _nameBox.Text = multi ? $"{_targets.Count} materials selected" : primary.Name;

            SyncColor(_baseSwatch, _baseHexBox, m => m.BaseColor);
            SyncColor(_emissiveSwatch, _emissiveHexBox, m => m.EmissiveColor);
            SyncSlider(_metallicSlider, _metallicVal, m => m.Metallic);
            SyncSlider(_roughnessSlider, _roughnessVal, m => m.Roughness);
            SyncSlider(_opacitySlider, _opacityVal, m => m.Opacity);
            SyncSlider(_normalSlider, _normalVal, m => m.NormalStrength);
            SyncSlider(_aoSlider, _aoVal, m => m.AoStrength);
            SyncSlider(_emissiveStrSlider, _emissiveStrVal, m => m.EmissiveStrength);
            SyncSlider(_tilingSlider, _tilingVal, m => m.UvTiling);

            SyncMap(_albedoSlot, m => m.AlbedoMapPath);
            SyncMap(_metallicSlot, m => m.MetallicMapPath);
            SyncMap(_roughnessSlot, m => m.RoughnessMapPath);
            SyncMap(_opacitySlot, m => m.OpacityMapPath);
            SyncMap(_normalSlot, m => m.NormalMapPath);
            SyncMap(_aoSlot, m => m.AoMapPath);
            SyncMap(_emissiveSlot, m => m.EmissiveMapPath);

            _preview.Source = PbrSphereThumbnail.Render(primary, 160);
        }
        finally
        {
            _syncing = false;
        }
    }

    private void SyncColor(Border swatch, TextBox hexBox, Func<MaterialAsset, uint> getter)
    {
        uint first = getter(_targets[0]);
        bool same = _targets.All(m => getter(m) == first);
        if (same)
        {
            swatch.Background = new SolidColorBrush(Color.FromUInt32(first));
            hexBox.Text = $"#{first & 0xFFFFFF:X6}";
        }
        else
        {
            swatch.Background = ThemeColors.Neutral[5];
            hexBox.Text = "Mixed";
        }
    }

    private void SyncSlider(Slider slider, TextBlock valText, Func<MaterialAsset, double> getter)
    {
        double first = getter(_targets[0]);
        bool same = _targets.All(m => Math.Abs(getter(m) - first) < 1e-4);
        slider.Value = first;
        valText.Text = same ? $"{first:0.00}" : "—";
    }

    private void SyncMap(TextureMapSlot slot, Func<MaterialAsset, string?> getter)
    {
        string? first = getter(_targets[0]);
        bool mixed = _targets.Any(m => !string.Equals(getter(m), first, StringComparison.Ordinal));
        slot.SetState(first, mixed);
    }

    private void NotifyTargetsChanged()
    {
        if (_targets.Count == 0) return;
        foreach (MaterialAsset m in _targets)
        {
            AssetCore.Instance.NotifyMaterialChanged(m);
            _onMaterialEdited?.Invoke(m.Id);
        }
        _preview.Source = PbrSphereThumbnail.Render(_targets[0], 160);
    }

    private async System.Threading.Tasks.Task OpenMaterialPickerAsync()
    {
        Window? owner = TopLevel.GetTopLevel(this) as Window;
        int[] currentIds = _targets.Select(m => m.Id).ToArray();
        (bool confirmed, IReadOnlyList<MaterialAsset> selected) = await MaterialPickerWindow.PickAsync(
            owner,
            currentIds,
            allowMultiple: true,
            onCreated: _onMaterialCreated);
        if (!confirmed)
            return;

        _targets.Clear();
        _targets.AddRange(selected);
        RefreshView();
    }

    private void CreateMaterial()
    {
        var used = new HashSet<string>(AssetCore.Instance.GetProjectItems().Materials.Select(m => m.Name), StringComparer.OrdinalIgnoreCase);
        string name = "PBR Material";
        for (int i = 2; used.Contains(name); i++)
            name = $"PBR Material {i}";
        var mat = PbrMaterialPresets.Create(PbrMaterialPresets.All[0], name);
        AssetCore.Instance.Add(mat);
        _onMaterialCreated?.Invoke(mat.Id);
    }

    private void ApplyPrimaryToTimeline()
    {
        if (_targets.Count == 0) return;
        MaterialAsset primary = _targets[0];
        TlClip[] targets = TimelineEditor.Clips.GetSelected()
            .Where(c => !c.Track.IsLocked && EffectRegistry.Material.AppliesToClip(c))
            .ToArray();
        if (targets.Length == 0)
            return;

        using var scope = ChangeTracker.Track(label: "Assign PBR Material");
        TimelineEditor.Effects.SetEnabled(targets, EffectRegistry.Material.Ref, true);
        TimelineEditor.Effects.SetParam(targets, EffectRegistry.Material.Ref, "materialAsset", new ParamValue(primary.Id), Components.X, 0);
        TimelineEditor.Effects.SetParam(targets, EffectRegistry.Material.Ref, "unlit", ParamValue.Of(false), Components.X, 0);
    }

    private static bool TryParseHex(string? text, out uint argb)
    {
        argb = 0;
        if (string.IsNullOrWhiteSpace(text))
            return false;
        string s = text.Trim().TrimStart('#');
        if (s.Length == 6 && uint.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out uint rgb))
        {
            argb = 0xFF000000u | rgb;
            return true;
        }
        return false;
    }

    /// <summary>
    /// 44×44 texture map image placeholder with thumbnail preview, empty placeholder icon, mixed indicator,
    /// click-to-browse, drag-and-drop from Assets (<see cref="ImageAsset"/>) or files, and quick clear button.
    /// </summary>
    private sealed class TextureMapSlot : Border
    {
        private static readonly Dictionary<(string Path, DateTime Mtime), Bitmap> ThumbCache = [];
        private static readonly Geometry PlaceholderGeo = Geometry.Parse("M4 5a2 2 0 0 1 2-2h12a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H6a2 2 0 0 1-2-2V5z M8 14l2.5-3 2 2.5 3-4L18 14H8z M9.5 8.5a1 1 0 1 0 0-2 1 1 0 0 0 0 2z");

        private readonly string _mapName;
        private readonly Action<string?> _setPath;
        private readonly Func<string, Action<string?>, System.Threading.Tasks.Task> _importAndAssign;
        private readonly Image _thumb = new() { Width = 42, Height = 42, Stretch = Stretch.UniformToFill };
        private readonly Avalonia.Controls.Shapes.Path _placeholderIcon = new()
        {
            Data = PlaceholderGeo,
            Stroke = ThemeColors.Neutral[9],
            StrokeThickness = 1.4,
            Width = 18,
            Height = 18,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        private readonly TextBlock _mixedLabel = new()
        {
            Text = "Mixed",
            FontSize = 9.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeColors.Neutral[12],
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false,
        };
        private readonly Button _clearBtn = new()
        {
            Content = "×",
            FontSize = 10,
            Padding = new Thickness(3, 0),
            MinWidth = 15,
            MinHeight = 15,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 1, 1, 0),
            IsVisible = false,
        };
        private string? _currentPath;
        private bool _isMixed;

        public TextureMapSlot(string mapName, Action<string?> setPath, Func<string, Action<string?>, System.Threading.Tasks.Task> importAndAssign)
        {
            _mapName = mapName;
            _setPath = setPath;
            _importAndAssign = importAndAssign;

            Width = 44;
            Height = 44;
            CornerRadius = new CornerRadius(6);
            ClipToBounds = true;
            Background = ThemeColors.Neutral[1];
            BorderBrush = ThemeColors.Neutral[5];
            BorderThickness = new Thickness(1);
            Cursor = new Cursor(StandardCursorType.Hand);
            DragDrop.SetAllowDrop(this, true);

            _clearBtn.Click += (_, e) =>
            {
                e.Handled = true;
                _setPath(null);
            };

            Child = new Grid
            {
                Children = { _thumb, _placeholderIcon, _mixedLabel, _clearBtn },
            };

            PointerEntered += (_, _) =>
            {
                BorderBrush = ThemeColors.Primary[7];
                if (!string.IsNullOrEmpty(_currentPath) || _isMixed)
                    _clearBtn.IsVisible = true;
            };
            PointerExited += (_, _) =>
            {
                BorderBrush = ThemeColors.Neutral[5];
                _clearBtn.IsVisible = false;
            };
            PointerPressed += async (_, e) =>
            {
                if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                    return;
                e.Handled = true;
                await PickFromAssetsWindowAsync();
            };

            AddHandler(DragDrop.DragOverEvent, OnDragOver);
            AddHandler(DragDrop.DropEvent, OnDrop);
        }

        public void SetState(string? path, bool mixed)
        {
            _currentPath = path;
            _isMixed = mixed;

            if (mixed)
            {
                _thumb.Source = null;
                _thumb.IsVisible = false;
                _placeholderIcon.IsVisible = false;
                _mixedLabel.IsVisible = true;
                ToolTip.SetTip(this, $"{_mapName} Map: Mixed across selected materials (click or drop to set all)");
                return;
            }

            _mixedLabel.IsVisible = false;
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                _thumb.Source = LoadThumb(path);
                _thumb.IsVisible = _thumb.Source != null;
                _placeholderIcon.IsVisible = !_thumb.IsVisible;
                ToolTip.SetTip(this, $"{_mapName} Map: {Path.GetFileName(path)}\nClick to replace or drop an image");
            }
            else
            {
                _thumb.Source = null;
                _thumb.IsVisible = false;
                _placeholderIcon.IsVisible = true;
                ToolTip.SetTip(this, $"{_mapName} Map: None\nClick to pick or drop an image from Assets");
            }
        }

        private async System.Threading.Tasks.Task PickFromAssetsWindowAsync()
        {
            Window? owner = TopLevel.GetTopLevel(this) as Window;
            (bool confirmed, string? path) = await AssetImagePickerWindow.PickAsync(
                owner,
                _mapName,
                _isMixed ? null : _currentPath,
                async local => await _importAndAssign(local, _ => { }));
            if (confirmed)
                _setPath(path);
        }

        private void OnDragOver(object? sender, DragEventArgs e)
        {
            bool ok = ExtractImagePath(e) != null;
            e.DragEffects = ok ? DragDropEffects.Copy : DragDropEffects.None;
            BorderBrush = ok ? ThemeColors.Primary[8] : ThemeColors.Neutral[5];
            e.Handled = true;
        }

        private void OnDrop(object? sender, DragEventArgs e)
        {
            BorderBrush = ThemeColors.Neutral[5];
            if (ExtractImagePath(e) is { } path)
                _setPath(path);
            e.Handled = true;
        }

        private static string? ExtractImagePath(DragEventArgs e)
        {
            if (AssetDrag.Current is [ImageAsset img] && !string.IsNullOrEmpty(img.SourcePath) && File.Exists(img.SourcePath))
                return img.SourcePath;
            if (e.DataTransfer.TryGetFiles() is { } files)
            {
                foreach (IStorageItem item in files)
                {
                    if (item.TryGetLocalPath() is { } local && IsImageFile(local))
                        return local;
                }
            }
            return null;
        }

        private static bool IsImageFile(string path) => Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp";

        private static Bitmap? LoadThumb(string path)
        {
            try
            {
                DateTime mtime = File.GetLastWriteTimeUtc(path);
                var key = (path, mtime);
                if (ThumbCache.TryGetValue(key, out Bitmap? cached))
                    return cached;
                using FileStream fs = File.OpenRead(path);
                var bmp = Bitmap.DecodeToWidth(fs, 88);
                ThumbCache[key] = bmp;
                return bmp;
            }
            catch
            {
                return null;
            }
        }
    }
}
