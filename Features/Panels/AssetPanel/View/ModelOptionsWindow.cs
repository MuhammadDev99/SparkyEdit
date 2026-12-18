namespace SparkyEdit.AssetPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using SparkyEdit.Themes;
using System;
using System.Collections.Generic;
using System.Linq;
using TextureFilter = SparkyEdit.PlaybackPipeline.SceneComposition.ModelTextureFilter;

/// <summary>
/// The "3D Options" window of imported 3D models (asset card -> right click -> 3D Options...). Changes apply at once, so the viewer behind the window shows the
/// result while the choice is made; there is nothing to confirm. With several models selected the options apply to all of them.
/// One window at a time: opening it again replaces the open one.
/// </summary>
public static class ModelOptionsWindow
{
    private static Window? s_window;

    public static void Show(Window? owner, IReadOnlyList<ModelAsset> models)
    {
        if (models.Count == 0)
            return;

        s_window?.Close();

        var window = new Window
        {
            Title = models.Count == 1 ? $"3D Options - {models[0].Name}" : $"3D Options ({models.Count} models)",
            Width = 440,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = ThemeColors.Neutral[2],
            RequestedThemeVariant = global::SparkyEdit.Features.ThemeService.CurrentVariant,
        };

        var content = new StackPanel { Margin = new Thickness(16), Spacing = 6 };

        AddSizeSection(content, models);

        content.Children.Add(new TextBlock { Text = "Texture filtering", FontSize = 14, FontWeight = FontWeight.SemiBold, Foreground = ThemeColors.Neutral[13] });
        content.Children.Add(new TextBlock
        {
            Text = "How the model's textures are sampled when they are drawn bigger than their pixels. Pixel art (a 16x16 Minecraft texture) wants Pixelated.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11,
            Foreground = ThemeColors.Neutral[9],
            Margin = new Thickness(0, 0, 0, 6),
        });

        // Nothing is ticked while the selected models disagree (mixed)
        var shared = models.Select(m => m.TextureFilter).Distinct().ToList();
        TextureFilter? current = shared.Count == 1 ? shared[0] : null;

        void Add(TextureFilter filter, string title, string description)
        {
            var radio = new RadioButton
            {
                GroupName = "ModelTextureFilter",
                IsChecked = current == filter,
                Foreground = ThemeColors.Neutral[14],
                Content = new StackPanel
                {
                    Spacing = 1,
                    Children =
                    {
                        new TextBlock { Text = title, Foreground = ThemeColors.Neutral[14] },
                        new TextBlock { Text = description, FontSize = 11, TextWrapping = TextWrapping.Wrap, Foreground = ThemeColors.Neutral[9] },
                    },
                },
            };
            radio.IsCheckedChanged += (_, _) =>
            {
                if (radio.IsChecked != true)
                    return;
                foreach (ModelAsset model in models)
                {
                    if (model.TextureFilter == filter)
                        continue;
                    model.TextureFilter = filter;
                    Core.Instance.NotifyModelChanged(model); // unsaved + the viewers and thumbnails redraw
                }
            };
            content.Children.Add(radio);
        }

        Add(TextureFilter.Smooth, "Smooth", "Blends neighbouring pixels. Right for photo textures; blurs pixel art.");
        Add(TextureFilter.Pixelated, "Pixelated", "Sharp square pixels up close, still smoothed at a distance so it does not shimmer. The Minecraft look.");
        Add(TextureFilter.Nearest, "Nearest", "Hard pixels at every distance (shimmers on small or far away faces).");

        var done = new Button { Content = "Done", Foreground = ThemeColors.Neutral[14], MinWidth = 80, IsDefault = true, IsCancel = true, HorizontalContentAlignment = HorizontalAlignment.Center };
        done.Click += (_, _) => window.Close();
        content.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0),
            Children = { done },
        });

        window.Content = content;
        window.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                window.Close();
                e.Handled = true;
            }
        };
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(s_window, window))
                s_window = null;
        };

        s_window = window;

        // Not modal: the viewer stays usable, so the change can be judged while the window is open
        if (owner != null)
            window.Show(owner);
        else
            window.Show();
    }

    /// <summary>
    /// The size multiplier: files often claim a wrong size (centimetres instead of metres), so each model gets a number that is multiplied onto the size the file gives.
    /// One file unit is as long as the edge of the built-in cube, so "Fit to 1 cube" makes the model's longest reach as long as that edge.
    /// </summary>
    private static void AddSizeSection(StackPanel content, IReadOnlyList<ModelAsset> models)
    {
        content.Children.Add(new TextBlock { Text = "Size", FontSize = 14, FontWeight = FontWeight.SemiBold, Foreground = ThemeColors.Neutral[13] });
        content.Children.Add(new TextBlock
        {
            Text = "Multiplies the size the file asks for. One unit of the file is as long as the edge of the built-in cube. Many models are made in centimetres: 0.01 shrinks those to metres.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11,
            Foreground = ThemeColors.Neutral[9],
            Margin = new Thickness(0, 0, 0, 6),
        });

        var info = new TextBlock { FontSize = 11, Foreground = ThemeColors.Neutral[9] };
        var box = new TextBox { Width = 110, Foreground = ThemeColors.Neutral[14] };

        void Refresh()
        {
            var multipliers = models.Select(m => m.SizeMultiplier).Distinct().ToList();
            box.Text = multipliers.Count == 1 ? multipliers[0].ToString("0.######", System.Globalization.CultureInfo.InvariantCulture) : string.Empty;

            if (models.Count == 1)
            {
                float diameter = ModelImporter.DiameterOf(models[0]);
                info.Text = $"Size in the file: {diameter:0.###} units across. In the scene: {diameter * models[0].SizeMultiplier:0.###} cubes across at Scale 100%.";
            }
            else
            {
                info.Text = string.Empty;
            }
        }

        void Apply(double value)
        {
            if (!double.IsFinite(value) || value <= 0.0)
                return;
            foreach (ModelAsset model in models)
            {
                if (model.SizeMultiplier == value)
                    continue;
                model.SizeMultiplier = value;
                Core.Instance.NotifyModelSizeChanged(model); // unsaved + the viewers redraw
            }
            Refresh();
        }

        void ApplyText()
        {
            if (double.TryParse(box.Text?.Trim().Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double value))
                Apply(Math.Clamp(value, 1e-6, 1e6));
            else
                Refresh();
        }

        box.LostFocus += (_, _) => ApplyText();
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                ApplyText();
                e.Handled = true;
            }
        };

        Button Preset(string text, string tip, Action action)
        {
            var button = new Button { Content = text, Foreground = ThemeColors.Neutral[14], Padding = new Thickness(8, 3) };
            ToolTip.SetTip(button, tip);
            button.Click += (_, _) => action();
            return button;
        }

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        row.Children.Add(new TextBlock { Text = "Multiplier", VerticalAlignment = VerticalAlignment.Center, Foreground = ThemeColors.Neutral[14] });
        row.Children.Add(box);
        row.Children.Add(Preset("1", "The size the file gives", () => Apply(1.0)));
        row.Children.Add(Preset("0.01", "The file is in centimetres", () => Apply(0.01)));
        row.Children.Add(Preset("0.001", "The file is in millimetres", () => Apply(0.001)));
        content.Children.Add(row);

        var fit = Preset("Fit to 1 cube", "Makes the model as long as the edge of the built-in cube", () =>
        {
            foreach (ModelAsset model in models)
            {
                float diameter = ModelImporter.DiameterOf(model);
                if (diameter > 1e-9f && model.SizeMultiplier != 1.0 / diameter)
                {
                    model.SizeMultiplier = 1.0 / diameter;
                    Core.Instance.NotifyModelSizeChanged(model);
                }
            }
            Refresh();
        });
        content.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0), Children = { fit } });
        content.Children.Add(info);
        content.Children.Add(new Border { Height = 1, Background = ThemeColors.Neutral[5], Margin = new Thickness(0, 8, 0, 8) });
        Refresh();
    }
}
