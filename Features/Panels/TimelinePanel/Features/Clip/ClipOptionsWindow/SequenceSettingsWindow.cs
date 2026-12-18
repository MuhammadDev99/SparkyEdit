namespace SparkyEdit.TimelinePanel.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using SparkyEdit.Helpers;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

/// <summary>Result of the Sequence Settings dialog.</summary>
public sealed record SequenceSettingsResult(int Width, int Height, FrameRate FrameRate);

/// <summary>
/// Modal dialog for editing the resolution (width x height) and frame rate of one or more sequences or the active timeline.
/// </summary>
public sealed class SequenceSettingsWindow : ISingleton<SequenceSettingsWindow>
{
    public static SequenceSettingsWindow Instance { get; } = new();

    private sealed record ResPreset(string Label, int Width, int Height);
    private sealed record FpsOption(string Label, FrameRate Rate);

    private static readonly ResPreset[] Presets =
    [
        new("Custom", 0, 0),
        new("1920 × 1080 (1080p 16:9)", 1920, 1080),
        new("1080 × 1920 (1080p Vertical 9:16)", 1080, 1920),
        new("3840 × 2160 (4K UHD)", 3840, 2160),
        new("2160 × 3840 (4K Vertical)", 2160, 3840),
        new("2560 × 1440 (1440p)", 2560, 1440),
        new("1280 × 720 (720p)", 1280, 720),
        new("1080 × 1080 (Square 1:1)", 1080, 1080),
    ];

    private static readonly FpsOption[] StandardRates =
    [
        new("23.976 fps", FrameRate.Fps23_976),
        new("24 fps", FrameRate.Fps24),
        new("25 fps", FrameRate.Fps25),
        new("29.97 fps", FrameRate.Fps29_97),
        new("30 fps", FrameRate.Fps30),
        new("50 fps", FrameRate.Fps50),
        new("59.94 fps", FrameRate.Fps59_94),
        new("60 fps", FrameRate.Fps60),
        new("90 fps", FrameRate.Fps90),
        new("120 fps", FrameRate.Fps120),
    ];

    private Window? _window;

    private SequenceSettingsWindow() { }

    public Task<SequenceSettingsResult?> Prompt(
        int count,
        string targetName,
        int currentWidth,
        int currentHeight,
        FrameRate currentFrameRate)
    {
        Close();

        var tcs = new TaskCompletionSource<SequenceSettingsResult?>();
        SequenceSettingsResult? result = null;
        bool syncing = false;

        var presetBox = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Foreground = ThemeColors.Neutral[14],
            ItemsSource = Presets.Select(p => p.Label).ToArray(),
        };

        var widthBox = new TextBox
        {
            Text = currentWidth.ToString(CultureInfo.InvariantCulture),
            Foreground = ThemeColors.Neutral[14],
            Watermark = "Width",
        };
        var heightBox = new TextBox
        {
            Text = currentHeight.ToString(CultureInfo.InvariantCulture),
            Foreground = ThemeColors.Neutral[14],
            Watermark = "Height",
        };
        var swapBtn = new Button
        {
            Content = "⇄",
            Foreground = ThemeColors.Neutral[14],
            Padding = new Thickness(10, 4),
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        ToolTip.SetTip(swapBtn, "Swap width and height");

        List<FpsOption> fpsList = [.. StandardRates];
        if (!fpsList.Any(f => f.Rate == currentFrameRate))
            fpsList.Insert(0, new($"{currentFrameRate.ToFps():0.###} fps", currentFrameRate));

        var fpsBox = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Foreground = ThemeColors.Neutral[14],
            ItemsSource = fpsList.Select(f => f.Label).ToArray(),
            SelectedIndex = Math.Max(0, fpsList.FindIndex(f => f.Rate == currentFrameRate)),
        };

        var errorText = new TextBlock
        {
            FontSize = 11,
            Foreground = ThemeColors.Danger[9],
            IsVisible = false,
            TextWrapping = TextWrapping.Wrap,
        };

        void SyncPresetFromInputs()
        {
            if (syncing)
                return;
            syncing = true;
            if (int.TryParse(widthBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int w)
                && int.TryParse(heightBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int h))
            {
                int idx = Array.FindIndex(Presets, p => p.Width == w && p.Height == h);
                presetBox.SelectedIndex = idx >= 0 ? idx : 0;
            }
            else
            {
                presetBox.SelectedIndex = 0;
            }
            syncing = false;
        }

        presetBox.SelectionChanged += (_, _) =>
        {
            if (syncing)
                return;
            int idx = presetBox.SelectedIndex;
            if (idx > 0 && idx < Presets.Length)
            {
                syncing = true;
                widthBox.Text = Presets[idx].Width.ToString(CultureInfo.InvariantCulture);
                heightBox.Text = Presets[idx].Height.ToString(CultureInfo.InvariantCulture);
                errorText.IsVisible = false;
                syncing = false;
            }
        };

        widthBox.TextChanged += (_, _) => { errorText.IsVisible = false; SyncPresetFromInputs(); };
        heightBox.TextChanged += (_, _) => { errorText.IsVisible = false; SyncPresetFromInputs(); };
        swapBtn.Click += (_, _) =>
        {
            (widthBox.Text, heightBox.Text) = (heightBox.Text, widthBox.Text);
        };

        SyncPresetFromInputs();

        var window = new Window
        {
            Title = count <= 1 ? $"Sequence Settings — {targetName}" : $"Sequence Settings ({count} sequences)",
            Width = 420,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = ThemeColors.Neutral[2],
            RequestedThemeVariant = global::SparkyEdit.Features.ThemeService.CurrentVariant,
        };

        void Confirm()
        {
            if (!int.TryParse((widthBox.Text ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int w)
                || !int.TryParse((heightBox.Text ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int h)
                || w < 16 || w > 8192 || h < 16 || h > 8192)
            {
                errorText.Text = "Width and height must be whole numbers between 16 and 8192.";
                errorText.IsVisible = true;
                return;
            }

            w = (w + 1) / 2 * 2;
            h = (h + 1) / 2 * 2;
            int fpsIdx = Math.Clamp(fpsBox.SelectedIndex, 0, fpsList.Count - 1);
            result = new SequenceSettingsResult(w, h, fpsList[fpsIdx].Rate);
            window.Close();
        }

        var ok = new Button { Content = "OK", Foreground = ThemeColors.Neutral[14], MinWidth = 80, IsDefault = true, HorizontalContentAlignment = HorizontalAlignment.Center };
        ok.Click += (_, _) => Confirm();

        var cancel = new Button { Content = "Cancel", Foreground = ThemeColors.Neutral[14], MinWidth = 80, IsCancel = true, HorizontalContentAlignment = HorizontalAlignment.Center };
        cancel.Click += (_, _) => window.Close();

        var sizeGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,*,Auto"),
            ColumnSpacing = 8,
        };
        Grid.SetColumn(widthBox, 0);
        var xLabel = new TextBlock { Text = "×", Foreground = ThemeColors.Neutral[10], VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(xLabel, 1);
        Grid.SetColumn(heightBox, 2);
        Grid.SetColumn(swapBtn, 3);
        sizeGrid.Children.Add(widthBox);
        sizeGrid.Children.Add(xLabel);
        sizeGrid.Children.Add(heightBox);
        sizeGrid.Children.Add(swapBtn);

        var content = new StackPanel { Margin = new Thickness(16), Spacing = 8 };
        content.Children.Add(new TextBlock { Text = "Preset", FontSize = 11, Foreground = ThemeColors.Neutral[10] });
        content.Children.Add(presetBox);
        content.Children.Add(new TextBlock { Text = "Resolution (Width × Height)", FontSize = 11, Foreground = ThemeColors.Neutral[10], Margin = new Thickness(0, 4, 0, 0) });
        content.Children.Add(sizeGrid);
        content.Children.Add(new TextBlock { Text = "Frame Rate", FontSize = 11, Foreground = ThemeColors.Neutral[10], Margin = new Thickness(0, 4, 0, 0) });
        content.Children.Add(fpsBox);
        content.Children.Add(errorText);
        content.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 8, 0, 0),
            Children = { ok, cancel },
        });
        window.Content = content;

        window.Opened += (_, _) =>
        {
            widthBox.Focus();
            widthBox.SelectAll();
        };

        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_window, window))
                _window = null;
            tcs.TrySetResult(result);
        };

        _window = window;

        Window? owner = (global::SparkyEdit.InputDispatcher.Instance.ActiveTopLevel as Window)
            ?? (TimelineContext.Instance.ActiveCanvas is Avalonia.Visual v ? TopLevel.GetTopLevel(v) as Window : null);
        if (owner != null)
            _ = window.ShowDialog(owner);
        else
            window.Show();

        return tcs.Task;
    }

    public void Close()
    {
        try { _window?.Close(); } catch { }
        _window = null;
    }
}
