namespace SparkyEdit.TimelinePanel.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using SparkyEdit.Features;
using SparkyEdit.Themes;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;

public enum AudioGainMode
{
    NormalizeEach,
    NormalizeGroup,
    SetFixed,
}

public sealed record AudioGainResult(AudioGainMode Mode, double TargetDb);

/// <summary>
/// Modal dialog for setting a target peak loudness (normalize) or fixed gain (dB) on one or more selected audio clips.
/// </summary>
public sealed class AudioGainWindow : ISingleton<AudioGainWindow>
{
    public static AudioGainWindow Instance { get; } = new();

    private Window? _window;
    private AudioGainMode _lastMode = AudioGainMode.NormalizeEach;
    private double _lastTargetDb = -3.0;

    private AudioGainWindow() { }

    public Task<AudioGainResult?> Prompt(int clipCount, double? maxCurrentPeakDb, int measuredCount)
    {
        Close();

        var tcs = new TaskCompletionSource<AudioGainResult?>();
        AudioGainResult? result = null;

        bool canNormEach = measuredCount > 0;
        bool canNormGroup = clipCount > 1 && measuredCount > 0;

        AudioGainMode selectedMode = _lastMode;
        if (selectedMode == AudioGainMode.NormalizeGroup && !canNormGroup)
            selectedMode = canNormEach ? AudioGainMode.NormalizeEach : AudioGainMode.SetFixed;
        else if (selectedMode == AudioGainMode.NormalizeEach && !canNormEach)
            selectedMode = AudioGainMode.SetFixed;

        string badgeText = measuredCount > 0 && maxCurrentPeakDb.HasValue
            ? $"{(clipCount == 1 ? "1 clip" : $"{clipCount} clips")} · Peak {maxCurrentPeakDb.Value:F1} dBFS"
            : (clipCount == 1 ? "1 clip" : $"{clipCount} clips");

        // ---- Header ----
        var header = new DockPanel { LastChildFill = false };
        var titleBlock = new TextBlock
        {
            Text = "Audio Gain & Normalize",
            FontSize = 15,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeColors.Neutral[15],
            VerticalAlignment = VerticalAlignment.Center,
        };
        var badge = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = ThemeColors.Neutral[3],
            BorderBrush = ThemeColors.Neutral[5],
            BorderThickness = new Thickness(1),
            Padding = new Thickness(9, 3),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = badgeText,
                FontSize = 11,
                FontWeight = FontWeight.Medium,
                Foreground = ThemeColors.Neutral[12],
            },
        };
        DockPanel.SetDock(titleBlock, Dock.Left);
        DockPanel.SetDock(badge, Dock.Right);
        header.Children.Add(titleBlock);
        header.Children.Add(badge);

        // ---- Mode cards ----
        var modeCards = new List<(AudioGainMode Mode, Border Card, Border OuterDot, Border InnerDot, bool Enabled)>();

        void RefreshModeCards()
        {
            foreach (var (mode, card, outerDot, innerDot, enabled) in modeCards)
            {
                bool active = mode == selectedMode;
                card.Opacity = enabled ? 1.0 : 0.45;
                card.Background = active ? ThemeColors.Neutral[3] : ThemeColors.Neutral[2];
                card.BorderBrush = active ? ThemeColors.Primary[8] : ThemeColors.Neutral[4];
                card.BorderThickness = new Thickness(active ? 1.5 : 1);
                outerDot.BorderBrush = active ? ThemeColors.Primary[8] : ThemeColors.Neutral[7];
                innerDot.IsVisible = active;
            }
        }

        Border BuildModeCard(AudioGainMode mode, string heading, string subtitle, bool enabled)
        {
            var innerDot = new Border
            {
                Width = 6,
                Height = 6,
                CornerRadius = new CornerRadius(3),
                Background = ThemeColors.Primary[8],
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsVisible = false,
            };
            var outerDot = new Border
            {
                Width = 14,
                Height = 14,
                CornerRadius = new CornerRadius(7),
                BorderThickness = new Thickness(1.5),
                BorderBrush = ThemeColors.Neutral[7],
                Background = Brushes.Transparent,
                VerticalAlignment = VerticalAlignment.Center,
                Child = innerDot,
            };
            var textStack = new StackPanel
            {
                Spacing = 1,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new TextBlock
                    {
                        Text = heading,
                        FontSize = 12,
                        FontWeight = FontWeight.Medium,
                        Foreground = ThemeColors.Neutral[14],
                    },
                    new TextBlock
                    {
                        Text = subtitle,
                        FontSize = 10.5,
                        Foreground = ThemeColors.Neutral[10],
                    },
                },
            };
            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*"),
                ColumnSpacing = 10,
                Children = { outerDot, textStack },
            };
            Grid.SetColumn(outerDot, 0);
            Grid.SetColumn(textStack, 1);

            var card = new Border
            {
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(12, 8),
                Background = ThemeColors.Neutral[2],
                BorderBrush = ThemeColors.Neutral[4],
                BorderThickness = new Thickness(1),
                Cursor = enabled ? new Cursor(StandardCursorType.Hand) : new Cursor(StandardCursorType.Arrow),
                Child = row,
            };

            if (enabled)
            {
                card.PointerEntered += (_, _) =>
                {
                    if (selectedMode != mode)
                        card.Background = ThemeColors.Neutral[3];
                };
                card.PointerExited += (_, _) => RefreshModeCards();
                card.PointerPressed += (_, e) =>
                {
                    if (!e.GetCurrentPoint(card).Properties.IsLeftButtonPressed)
                        return;
                    selectedMode = mode;
                    RefreshModeCards();
                };
            }

            modeCards.Add((mode, card, outerDot, innerDot, enabled));
            return card;
        }

        var modesStack = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                BuildModeCard(AudioGainMode.NormalizeEach, "Normalize each clip", "Bring every clip's peak to the target level", canNormEach),
                BuildModeCard(AudioGainMode.NormalizeGroup, "Normalize selection together", "Keep relative balance; loudest clip hits target", canNormGroup),
                BuildModeCard(AudioGainMode.SetFixed, "Set fixed gain", "Set Volume directly to this dB on all selected clips", true),
            },
        };
        RefreshModeCards();

        // ---- Target & presets card ----
        var dbBox = new TextBox
        {
            Text = _lastTargetDb.ToString("F1", CultureInfo.InvariantCulture),
            Foreground = ThemeColors.Neutral[15],
            Background = ThemeColors.Neutral[1],
            BorderBrush = ThemeColors.Neutral[5],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            SelectionBrush = ThemeColors.Primary[8],
            SelectionForegroundBrush = Brushes.White,
            CaretBrush = ThemeColors.Neutral[15],
            Width = 88,
            Padding = new Thickness(8, 4),
            FontSize = 12.5,
            HorizontalContentAlignment = HorizontalAlignment.Right,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        var focusStyle = new Avalonia.Styling.Style(x => x.OfType<TextBox>().Class(":focus").Template().OfType<Border>().Name("PART_BorderElement"));
        focusStyle.Setters.Add(new Avalonia.Styling.Setter(Border.BorderBrushProperty, ThemeColors.Primary[8]));
        focusStyle.Setters.Add(new Avalonia.Styling.Setter(Border.BackgroundProperty, ThemeColors.Neutral[1]));
        dbBox.Styles.Add(focusStyle);
        var hoverStyle = new Avalonia.Styling.Style(x => x.OfType<TextBox>().Class(":pointerover").Template().OfType<Border>().Name("PART_BorderElement"));
        hoverStyle.Setters.Add(new Avalonia.Styling.Setter(Border.BorderBrushProperty, ThemeColors.Neutral[7]));
        hoverStyle.Setters.Add(new Avalonia.Styling.Setter(Border.BackgroundProperty, ThemeColors.Neutral[1]));
        dbBox.Styles.Add(hoverStyle);

        var targetRow = new DockPanel { LastChildFill = false };
        var targetLabel = new TextBlock
        {
            Text = "Target level",
            FontSize = 12,
            FontWeight = FontWeight.Medium,
            Foreground = ThemeColors.Neutral[13],
            VerticalAlignment = VerticalAlignment.Center,
        };
        var inputGroup = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                dbBox,
                new TextBlock
                {
                    Text = "dB",
                    FontSize = 12,
                    Foreground = ThemeColors.Neutral[10],
                    VerticalAlignment = VerticalAlignment.Center,
                },
            },
        };
        DockPanel.SetDock(targetLabel, Dock.Left);
        DockPanel.SetDock(inputGroup, Dock.Right);
        targetRow.Children.Add(targetLabel);
        targetRow.Children.Add(inputGroup);

        var presetButtons = new List<(double Db, Button Btn)>();
        var hintText = new TextBlock
        {
            Text = "Enter to apply · Esc to cancel",
            FontSize = 11,
            Foreground = ThemeColors.Neutral[9],
            VerticalAlignment = VerticalAlignment.Center,
        };
        var errorText = new TextBlock
        {
            FontSize = 11,
            Foreground = ThemeColors.Danger[9],
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false,
        };

        void RefreshPresets()
        {
            string raw = (dbBox.Text ?? string.Empty).Trim().Replace(',', '.');
            bool valid = double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double cur) && double.IsFinite(cur);
            foreach (var (db, btn) in presetButtons)
            {
                bool active = valid && Math.Abs(cur - db) < 0.05;
                btn.Background = active ? ThemeColors.Primary[8] : ThemeColors.Neutral[3];
                btn.BorderBrush = active ? ThemeColors.Primary[8] : ThemeColors.Neutral[5];
                btn.Foreground = active ? Brushes.White : ThemeColors.Neutral[13];
            }
        }

        Button BuildPreset(string label, double db, int col)
        {
            var btn = new Button
            {
                Content = label,
                FontSize = 11,
                FontWeight = FontWeight.Medium,
                Padding = new Thickness(6, 5),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Cursor = new Cursor(StandardCursorType.Hand),
            };
            btn.Click += (_, _) =>
            {
                dbBox.Text = db.ToString("F1", CultureInfo.InvariantCulture);
                errorText.IsVisible = false;
                hintText.IsVisible = true;
                RefreshPresets();
                dbBox.Focus();
                dbBox.SelectAll();
            };
            Grid.SetColumn(btn, col);
            presetButtons.Add((db, btn));
            return btn;
        }

        var presetsGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*,*,*"),
            ColumnSpacing = 6,
            Children =
            {
                BuildPreset("Vocals -3", -3.0, 0),
                BuildPreset("SFX -6", -6.0, 1),
                BuildPreset("Music -11", -11.0, 2),
                BuildPreset("0 dB", 0.0, 3),
            },
        };
        dbBox.TextChanged += (_, _) =>
        {
            errorText.IsVisible = false;
            hintText.IsVisible = true;
            RefreshPresets();
        };
        RefreshPresets();

        var targetCard = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = ThemeColors.Neutral[2],
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 10),
            Child = new StackPanel
            {
                Spacing = 10,
                Children = { targetRow, presetsGrid },
            },
        };

        // ---- Window ----
        var window = new Window
        {
            Title = "Audio Gain & Normalize",
            Width = 460,
            Height = 450,
            MinWidth = 440,
            MinHeight = 440,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = ThemeColors.Neutral[1],
            RequestedThemeVariant = ThemeService.CurrentVariant,
        };

        void Confirm()
        {
            string raw = (dbBox.Text ?? string.Empty).Trim().Replace(',', '.');
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double targetDb) || !double.IsFinite(targetDb))
            {
                errorText.Text = "Enter a valid number (e.g. -3 or -11.5).";
                errorText.IsVisible = true;
                hintText.IsVisible = false;
                dbBox.Focus();
                dbBox.SelectAll();
                return;
            }

            targetDb = Math.Clamp(targetDb, -96.0, 15.0);
            _lastMode = selectedMode;
            _lastTargetDb = targetDb;
            result = new AudioGainResult(selectedMode, targetDb);
            window.Close();
        }

        // ---- Footer ----
        var cancel = new Button
        {
            Content = "Cancel",
            FontSize = 12,
            MinWidth = 76,
            Padding = new Thickness(14, 6),
            CornerRadius = new CornerRadius(6),
            Background = ThemeColors.Neutral[3],
            BorderBrush = ThemeColors.Neutral[5],
            BorderThickness = new Thickness(1),
            Foreground = ThemeColors.Neutral[14],
            IsCancel = true,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        cancel.Click += (_, _) => window.Close();

        var apply = new Button
        {
            Content = "Apply",
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            MinWidth = 82,
            Padding = new Thickness(16, 6),
            CornerRadius = new CornerRadius(6),
            Background = ThemeColors.Primary[8],
            BorderBrush = ThemeColors.Primary[8],
            BorderThickness = new Thickness(1),
            Foreground = Brushes.White,
            IsDefault = true,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        apply.Click += (_, _) => Confirm();

        var statusStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { hintText, errorText },
        };
        var buttonStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { cancel, apply },
        };
        var footerRow = new DockPanel { LastChildFill = false };
        DockPanel.SetDock(statusStack, Dock.Left);
        DockPanel.SetDock(buttonStack, Dock.Right);
        footerRow.Children.Add(statusStack);
        footerRow.Children.Add(buttonStack);

        var footer = new Border
        {
            BorderBrush = ThemeColors.Neutral[3],
            BorderThickness = new Thickness(0, 1, 0, 0),
            Background = ThemeColors.Neutral[1],
            Padding = new Thickness(18, 12),
            Child = footerRow,
        };

        var body = new StackPanel
        {
            Margin = new Thickness(18, 16, 18, 12),
            Spacing = 12,
            Children = { header, modesStack, targetCard },
        };

        var root = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        root.Children.Add(body);

        window.Content = UiScale.Wrap(window, root);

        window.Opened += (_, _) =>
        {
            dbBox.Focus();
            dbBox.SelectAll();
        };
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_window, window))
                _window = null;
            tcs.TrySetResult(result);
        };

        _window = window;

        Window? owner = (InputDispatcher.Instance.ActiveTopLevel as Window)
            ?? (TimelineContext.Instance.ActiveCanvas is Visual v ? TopLevel.GetTopLevel(v) as Window : null);
        if (owner != null)
            _ = window.ShowDialog(owner);
        else
            window.Show();

        return tcs.Task;
    }

    public void Close()
    {
        Window? window = _window;
        _window = null;
        window?.Close();
    }
}
