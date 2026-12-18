namespace SparkyEdit.EffectControlsPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using SparkyEdit.AssetPanel;
using SparkyEdit.Features;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using AssetCore = global::SparkyEdit.AssetPanel.Core;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;

/// <summary>
/// PBR Material picker + "+ New" / "Edit…" actions + inline Metallic/Roughness/Emissive quick sliders inside the Material effect card.
/// </summary>
internal sealed class MaterialRow : StackPanel
{
    private readonly EffectRef _fx;
    private readonly IParamEditor _editor;
    private readonly ComboBox _picker = new() { HorizontalAlignment = HorizontalAlignment.Stretch, FontSize = 12 };
    private readonly Button _newBtn = new() { Content = "+ New", FontSize = 11, Padding = new Thickness(8, 3) };
    private readonly Button _editBtn = new() { Content = "Edit…", FontSize = 11, Padding = new Thickness(8, 3) };
    private readonly StackPanel _quickSliders = new() { Spacing = 4, Margin = new Thickness(22, 4, 0, 2) };
    private readonly Slider _metallicSlider = new() { Minimum = 0, Maximum = 1, SmallChange = 0.01 };
    private readonly Slider _roughnessSlider = new() { Minimum = 0.04, Maximum = 1, SmallChange = 0.01 };
    private readonly Slider _emissiveSlider = new() { Minimum = 0, Maximum = 10, SmallChange = 0.1 };
    private readonly List<int> _optionIds = [];
    private bool _syncing;

    public MaterialRow(EffectRef fx, IParamEditor editor)
    {
        _fx = fx;
        _editor = editor;
        Spacing = 4;
        Margin = new Thickness(0, 2, 0, 4);

        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("118,*,Auto,Auto"), ColumnSpacing = 4 };
        top.Children.Add(new TextBlock
        {
            Text = "PBR Material",
            FontSize = 12,
            Foreground = ThemeColors.Neutral[13],
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(22, 0, 0, 0),
        });
        Grid.SetColumn(_picker, 1);
        Grid.SetColumn(_newBtn, 2);
        Grid.SetColumn(_editBtn, 3);
        top.Children.Add(_picker);
        top.Children.Add(_newBtn);
        top.Children.Add(_editBtn);
        Children.Add(top);

        _quickSliders.Children.Add(QuickSliderRow("Metallic", _metallicSlider, v => { if (SelectedMaterial() is { } m) { m.Metallic = v; NotifyMaterial(m); } }));
        _quickSliders.Children.Add(QuickSliderRow("Roughness", _roughnessSlider, v => { if (SelectedMaterial() is { } m) { m.Roughness = v; NotifyMaterial(m); } }));
        _quickSliders.Children.Add(QuickSliderRow("Emissive", _emissiveSlider, v => { if (SelectedMaterial() is { } m) { m.EmissiveStrength = v; NotifyMaterial(m); } }));
        Children.Add(_quickSliders);

        _picker.SelectionChanged += (_, _) =>
        {
            if (_syncing) return;
            int idx = _picker.SelectedIndex;
            int id = idx >= 0 && idx < _optionIds.Count ? _optionIds[idx] : 0;
            _editor.Commit(_fx, "materialAsset", new ParamValue(id), Components.X);
            Refresh();
        };

        _newBtn.Click += (_, _) => CreateAndAssignMaterial();
        _editBtn.Click += (_, _) =>
        {
            if (SelectedMaterial() is { } mat)
                MaterialEditorWindow.Show(TopLevel.GetTopLevel(this) as Window, mat, Refresh);
        };
    }

    private Control QuickSliderRow(string label, Slider slider, Action<double> apply)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("96,*,38"), ColumnSpacing = 6 };
        g.Children.Add(new TextBlock { Text = label, FontSize = 11, Foreground = ThemeColors.Neutral[11], VerticalAlignment = VerticalAlignment.Center });
        var txt = new TextBlock { FontSize = 11, Foreground = ThemeColors.Neutral[10], VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        slider.PropertyChanged += (_, e) =>
        {
            if (e.Property != RangeBase.ValueProperty) return;
            txt.Text = $"{slider.Value:0.00}";
            if (_syncing) return;
            apply(slider.Value);
        };
        Grid.SetColumn(slider, 1);
        Grid.SetColumn(txt, 2);
        g.Children.Add(slider);
        g.Children.Add(txt);
        return g;
    }

    private MaterialAsset? SelectedMaterial()
    {
        TlClip? clip = FirstMaterialClip();
        if (clip == null) return null;
        int id = (int)Math.Round(ClipEffects.Get(clip.Effects, _fx, "materialAsset", 0).X);
        return id > 0 ? AssetCore.Instance.FindById(id) as MaterialAsset : null;
    }

    private TlClip? FirstMaterialClip()
    {
        foreach (TlClip clip in TimelineEditor.Clips.GetSelected())
        {
            if (EffectRegistry.Material.AppliesToClip(clip))
                return clip;
        }
        return null;
    }

    private void CreateAndAssignMaterial()
    {
        var used = new HashSet<string>(System.Linq.Enumerable.Select(AssetCore.Instance.GetProjectItems().Materials, m => m.Name), StringComparer.OrdinalIgnoreCase);
        string name = "PBR Material";
        for (int i = 2; used.Contains(name); i++)
            name = $"PBR Material {i}";

        MaterialAsset mat = PbrMaterialPresets.Create(PbrMaterialPresets.All[0], name);
        AssetCore.Instance.Add(mat);
        _editor.Commit(_fx, "materialAsset", new ParamValue(mat.Id), Components.X);
        Refresh();
        MaterialEditorWindow.Show(TopLevel.GetTopLevel(this) as Window, mat, Refresh);
    }

    private static void NotifyMaterial(MaterialAsset mat)
    {
        AssetCore.Instance.NotifyMaterialChanged(mat);
    }

    public void Refresh()
    {
        _syncing = true;
        try
        {
            IReadOnlyList<MaterialAsset> mats = AssetCore.Instance.GetProjectItems().Materials;
            _optionIds.Clear();
            var labels = new List<string> { "None (Default)" };
            _optionIds.Add(0);
            foreach (MaterialAsset m in mats)
            {
                _optionIds.Add(m.Id);
                labels.Add(m.Name);
            }
            _picker.ItemsSource = labels;

            TlClip? clip = FirstMaterialClip();
            int currentId = clip != null ? (int)Math.Round(ClipEffects.Get(clip.Effects, _fx, "materialAsset", 0).X) : 0;
            int selIdx = _optionIds.IndexOf(currentId);
            _picker.SelectedIndex = selIdx >= 0 ? selIdx : 0;

            MaterialAsset? active = currentId > 0 ? AssetCore.Instance.FindById(currentId) as MaterialAsset : null;
            _editBtn.IsEnabled = active != null;
            _quickSliders.IsVisible = active != null;
            if (active != null)
            {
                _metallicSlider.Value = active.Metallic;
                _roughnessSlider.Value = active.Roughness;
                _emissiveSlider.Value = active.EmissiveStrength;
            }
        }
        finally
        {
            _syncing = false;
        }
    }
}
