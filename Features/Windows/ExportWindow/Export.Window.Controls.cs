namespace SparkyEdit.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Styling;
using SparkyEdit.Themes;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

/// <summary>The small building blocks of the export window (labels, sections, the segmented and card choosers) and the parsing / formatting helpers.</summary>
public sealed partial class ExportWindow
{
    private static TextBlock Label(string text) =>
        new() { Text = text, FontSize = 14, Foreground = ThemeColors.Neutral[13], VerticalAlignment = VerticalAlignment.Center };

    private static TextBlock Muted(string text) =>
        new() { Text = text, FontSize = 13, Foreground = ThemeColors.Neutral[10], VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };

    private static TextBlock PageTitle(string text) =>
        new() { Text = text, FontSize = 21, FontWeight = FontWeight.SemiBold, Foreground = ThemeColors.Neutral[15] };

    private static StackPanel Setting(string title, string description, Control control) => Setting(title, description, control, out _);

    /// <summary>One row, laid out like the settings window: title, a short explanation (may be empty), then the control.</summary>
    private static StackPanel Setting(string title, string description, Control control, out TextBlock titleBlock)
    {
        var panel = new StackPanel { Spacing = 4 };
        titleBlock = new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeight.SemiBold, Foreground = ThemeColors.Neutral[14] };
        panel.Children.Add(titleBlock);
        if (description.Length > 0)
            panel.Children.Add(new TextBlock { Text = description, FontSize = 14, Foreground = ThemeColors.Neutral[10], TextWrapping = TextWrapping.Wrap });
        control.Margin = new Thickness(0, 6, 0, 0);
        panel.Children.Add(control);
        return panel;
    }

    private static void AddCell(Grid grid, Control control, int column, int row)
    {
        Grid.SetColumn(control, column);
        Grid.SetRow(control, row);
        grid.Children.Add(control);
    }

    /// <summary>A roomy rounded text field, the same radius and outline as the buttons and the fields in the settings window.</summary>
    private static TextBox Field(TextBox box)
    {
        box.FontSize = 14;
        box.Height = 42;
        box.MinHeight = 42;
        box.Padding = new Thickness(12, 0);
        box.CornerRadius = new CornerRadius(UiLook.ControlRadius);
        box.BorderThickness = new Thickness(UiLook.BorderWidth);
        box.Background = ThemeColors.Neutral[2];
        box.Foreground = ThemeColors.Neutral[14];
        box.BorderBrush = ThemeColors.Neutral[6];
        box.VerticalContentAlignment = VerticalAlignment.Center;
        return box;
    }

    /// <summary>
    /// A "pick one" pill, drawn exactly like the choices of the settings window (rounded track, accent-coloured selected segment,
    /// soft hover). <paramref name="set"/> is called when another segment is clicked.
    /// </summary>
    private static Control Pill<T>((T Value, string Label)[] options, Func<T> get, Action<T> set, double minWidth = 96)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var segments = new List<(Border Border, TextBlock Text, T Value)>();
        var hovered = new HashSet<Border>();

        void Refresh()
        {
            T current = get();
            foreach (var (border, text, value) in segments)
            {
                bool on = EqualityComparer<T>.Default.Equals(value, current);
                border.Background = on ? ThemeColors.Primary[6] : hovered.Contains(border) ? ThemeColors.Neutral[5] : Brushes.Transparent;
                text.Foreground = on ? ThemeColors.OnStrong : ThemeColors.Neutral[13];
            }
        }

        foreach (var (value, label) in options)
        {
            var text = new TextBlock
            {
                Text = label,
                FontSize = 14,
                FontWeight = FontWeight.Medium,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var border = new Border
            {
                MinWidth = minWidth,
                Padding = new Thickness(16, 9),
                CornerRadius = new CornerRadius(9),
                Background = Brushes.Transparent,
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = text,
                Transitions = new Avalonia.Animation.Transitions
                {
                    new Avalonia.Animation.BrushTransition { Property = Border.BackgroundProperty, Duration = TimeSpan.FromMilliseconds(140) },
                },
            };
            T captured = value;
            border.PointerEntered += (_, _) => { hovered.Add(border); Refresh(); };
            border.PointerExited += (_, _) => { hovered.Remove(border); Refresh(); };
            border.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(border).Properties.IsLeftButtonPressed || !border.IsEffectivelyEnabled)
                    return;
                set(captured);
                Refresh();
                e.Handled = true;
            };
            segments.Add((border, text, value));
            row.Children.Add(border);
        }

        Refresh();

        var pill = new Border
        {
            Background = ThemeColors.Neutral[2],
            BorderBrush = ThemeColors.Neutral[5],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(4),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = row,
        };
        pill.Tag = (Action)Refresh; // RefreshPill: lets the window repaint the selection when the value changed from somewhere else
        pill.PropertyChanged += (_, e) =>
        {
            if (e.Property == InputElement.IsEnabledProperty)
                pill.Opacity = pill.IsEnabled ? 1.0 : 0.45;
        };
        return pill;
    }

    /// <summary>Selectable cards (title + one line of detail), for the choices that deserve an explanation, like the format. They wrap when the window is narrow.</summary>
    private static Control CardChoice<T>((T Value, string Title, string Detail)[] options, Func<T> get, Action<T> set)
    {
        var wrap = new WrapPanel { Orientation = Orientation.Horizontal };
        var cards = new List<(Border Border, TextBlock Title, T Value)>();
        var hovered = new HashSet<Border>();

        void Refresh()
        {
            T current = get();
            foreach (var (border, title, value) in cards)
            {
                bool on = EqualityComparer<T>.Default.Equals(value, current);
                border.BorderBrush = on ? ThemeColors.Primary[6] : hovered.Contains(border) ? ThemeColors.Neutral[8] : ThemeColors.Neutral[6];
                border.Background = on ? ThemeColors.Primary[1] : hovered.Contains(border) ? ThemeColors.Neutral[4] : ThemeColors.Neutral[2];
                title.Foreground = on ? ThemeColors.Primary[10] : ThemeColors.Neutral[15];
            }
        }

        foreach (var (value, titleText, detail) in options)
        {
            var title = new TextBlock { Text = titleText, FontSize = 15, FontWeight = FontWeight.SemiBold };
            var border = new Border
            {
                Width = 176,
                Margin = new Thickness(0, 0, 10, 10),
                Padding = new Thickness(14, 12),
                CornerRadius = new CornerRadius(UiLook.ControlRadius),
                BorderThickness = new Thickness(UiLook.BorderWidth),
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = new StackPanel
                {
                    Spacing = 3,
                    Children =
                    {
                        title,
                        new TextBlock { Text = detail, FontSize = 13, Foreground = ThemeColors.Neutral[10], TextWrapping = TextWrapping.Wrap },
                    },
                },
                Transitions = new Avalonia.Animation.Transitions
                {
                    new Avalonia.Animation.BrushTransition { Property = Border.BackgroundProperty, Duration = TimeSpan.FromMilliseconds(140) },
                    new Avalonia.Animation.BrushTransition { Property = Border.BorderBrushProperty, Duration = TimeSpan.FromMilliseconds(140) },
                },
            };
            T captured = value;
            border.PointerEntered += (_, _) => { hovered.Add(border); Refresh(); };
            border.PointerExited += (_, _) => { hovered.Remove(border); Refresh(); };
            border.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(border).Properties.IsLeftButtonPressed || !border.IsEffectivelyEnabled)
                    return;
                set(captured);
                Refresh();
                e.Handled = true;
            };
            wrap.Children.Add(border);
            cards.Add((border, title, value));
        }

        Refresh();
        wrap.PropertyChanged += (_, e) =>
        {
            if (e.Property == InputElement.IsEnabledProperty)
                wrap.Opacity = wrap.IsEnabled ? 1.0 : 0.45;
        };
        return wrap;
    }

    /// <summary>One "name   value" line of the summary; the value is returned so it can be updated.</summary>
    private static TextBlock SummaryRow(Grid grid, string name, int row) => SummaryRow(grid, name, row, out _);

    /// <summary>One "name   value" line of the summary; returns the value and outputs the key label so both can be toggled together.</summary>
    private static TextBlock SummaryRow(Grid grid, string name, int row, out TextBlock keyBlock)
    {
        grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        keyBlock = new TextBlock { Text = name, FontSize = 13, Foreground = ThemeColors.Neutral[10], VerticalAlignment = VerticalAlignment.Top };
        var value = new TextBlock { FontSize = 14, Foreground = ThemeColors.Neutral[14], TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Top };
        AddCell(grid, keyBlock, 0, row);
        AddCell(grid, value, 1, row);
        return value;
    }

    /// <summary>
    /// The settings window's buttons (<see cref="SettingsWindow.ApplyButtonLook"/>) plus an "accent" class for the one main action:
    /// a filled accent button that gets lighter on hover and greys out when disabled.
    /// </summary>
    private static void ApplyExportLook(Window window)
    {
        SettingsWindow.ApplyButtonLook(window);

        Style State(string? pseudo, IBrush bg, IBrush border, IBrush fg)
        {
            var selector = pseudo == null
                ? new Func<Avalonia.Styling.Selector?, Avalonia.Styling.Selector?>(x => x.OfType<Button>().Class("accent").Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>().Name("PART_ContentPresenter"))
                : x => x.OfType<Button>().Class("accent").Class(pseudo).Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>().Name("PART_ContentPresenter");
            return new Style(selector)
            {
                Setters =
                {
                    new Setter(Avalonia.Controls.Presenters.ContentPresenter.BackgroundProperty, bg),
                    new Setter(Avalonia.Controls.Presenters.ContentPresenter.BorderBrushProperty, border),
                    new Setter(Avalonia.Controls.Presenters.ContentPresenter.ForegroundProperty, fg),
                },
            };
        }

        window.Styles.Add(State(null, ThemeColors.Primary[6], ThemeColors.Primary[6], ThemeColors.OnStrong));
        window.Styles.Add(State(":pointerover", ThemeColors.Primary[7], ThemeColors.Primary[7], ThemeColors.OnStrong));
        window.Styles.Add(State(":pressed", ThemeColors.Primary[5], ThemeColors.Primary[5], ThemeColors.OnStrong));
        window.Styles.Add(State(":disabled", ThemeColors.Neutral[3], ThemeColors.Neutral[5], ThemeColors.Neutral[9]));
    }

    /// <summary>
    /// Default size, like the settings window: the same content scale, but never more than 90 % of the screen the window opened on,
    /// then centred on that screen's working area.
    /// </summary>
    private static void FitToScreen(Window window, double baseWidth, double baseHeight)
    {
        Avalonia.Platform.Screen? screen = window.Screens.ScreenFromWindow(window) ?? window.Screens.Primary;
        if (screen == null)
            return;

        double scale = screen.Scaling > 0 ? screen.Scaling : 1.0;
        PixelRect area = screen.WorkingArea;
        double height = Math.Min(Math.Round(baseHeight * UiLook.StartWindowScale * UiScale.Factor), Math.Round(area.Height / scale * 0.9));
        double width = Math.Min(Math.Round(baseWidth * UiLook.StartWindowScale * UiScale.Factor), Math.Round(area.Width / scale * 0.9));

        window.MinHeight = Math.Min(window.MinHeight, height);
        window.MinWidth = Math.Min(window.MinWidth, width);
        window.Width = width;
        window.Height = height;
        window.Position = new PixelPoint(
            area.X + (area.Width - (int)(width * scale)) / 2,
            area.Y + (area.Height - (int)(height * scale)) / 2);
    }

    // =====================================================================
    // Files and formatting
    // =====================================================================

    private static readonly string[] KnownExtensions = [".mp4", ".mov", ".webm", ".mkv", ".png"];
    private static readonly string[] KnownAudioExtensions = [".wav", ".mp3", ".flac", ".m4a", ".ogg", ".opus"];

    /// <summary>The path without a video extension ("a/b.mp4" -> "a/b", "a/My.Project" stays).</summary>
    private static string StripKnownExtension(string path) =>
        KnownExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase) ? Path.ChangeExtension(path, null) : path;

    /// <summary>The path without an audio extension ("a/b.wav" -> "a/b", "a/My.Project" stays).</summary>
    private static string StripKnownAudioExtension(string path) =>
        KnownAudioExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase) ? Path.ChangeExtension(path, null) : path;

    /// <summary>The path with the extension of the format ("" for a folder of pictures).</summary>
    private static string WithFormat(string path, ExportCodec codec) =>
        codec == ExportCodec.PngSequence ? StripKnownExtension(path) : StripKnownExtension(path) + ExportFormats.Extension(codec);

    /// <summary>The path with the extension of the audio format.</summary>
    private static string WithAudioFormat(string path, ExportAudioFormat format) =>
        StripKnownAudioExtension(path) + ExportAudioFormats.Extension(format);

    /// <summary>The path itself, or "name (2)" when that exists already, so the suggested name never overwrites anything.</summary>
    private static string FreeName(string path, ExportCodec codec)
    {
        bool Taken(string p) => codec == ExportCodec.PngSequence ? Directory.Exists(p) : File.Exists(p);

        if (!Taken(path))
            return path;
        string bare = StripKnownExtension(path);
        for (int i = 2; i < 100; i++)
        {
            string candidate = WithFormat($"{bare} ({i})", codec);
            if (!Taken(candidate))
                return candidate;
        }
        return path;
    }

    /// <summary>The audio path itself, or "name (2)" when that exists already, so the suggested name never overwrites anything.</summary>
    private static string FreeAudioName(string path, ExportAudioFormat format)
    {
        if (!File.Exists(path))
            return path;
        string bare = StripKnownAudioExtension(path);
        for (int i = 2; i < 100; i++)
        {
            string candidate = WithAudioFormat($"{bare} ({i})", format);
            if (!File.Exists(candidate))
                return candidate;
        }
        return path;
    }

    /// <summary>The free bytes on the drive that holds <paramref name="path"/>, or null when that cannot be told.</summary>
    private static long? FreeSpace(string path)
    {
        try
        {
            string full = Path.GetFullPath(path);
            DriveInfo? best = null;
            foreach (DriveInfo d in DriveInfo.GetDrives())
            {
                if (!d.IsReady || !full.StartsWith(d.Name, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    continue;
                if (best == null || d.Name.Length > best.Name.Length)
                    best = d;
            }
            return best?.AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static void OpenFile(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
            else
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("xdg-open", path) { UseShellExecute = false });
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // no player / file manager registered: nothing to open
        }
    }

    /// <summary>"1:37.9" or "1:02:03.0".</summary>
    private static string Clock(double seconds)
    {
        seconds = Math.Max(0, seconds);
        int whole = (int)seconds;
        int h = whole / 3600;
        int m = whole / 60 % 60;
        double s = seconds - (h * 3600 + m * 60);
        string sec = s.ToString("00.0", CultureInfo.InvariantCulture);
        return h > 0 ? $"{h}:{m:00}:{sec}" : $"{m}:{sec}";
    }

    private static string Describe(int frame, double fps) => Clock(frame / fps);

    /// <summary>A frame number ("120"), seconds ("12.5s") or a time ("1:05", "0:01:05.5").</summary>
    internal static bool TryParseTime(string text, double fps, out int frame)
    {
        frame = 0;
        text = text.Trim();
        if (text.Length == 0)
            return false;

        if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out frame))
            return true;

        double seconds;
        if (text.EndsWith('s') || text.EndsWith('S'))
        {
            if (!double.TryParse(text[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out seconds) || seconds < 0)
                return false;
        }
        else
        {
            string[] parts = text.Split(':');
            if (parts.Length is < 2 or > 3)
                return false;
            seconds = 0;
            for (int i = 0; i < parts.Length; i++)
            {
                if (i == parts.Length - 1)
                {
                    if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out double sec) || sec < 0)
                        return false;
                    seconds = seconds * 60 + sec;
                }
                else
                {
                    if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out int unit))
                        return false;
                    seconds = seconds * 60 + unit;
                }
            }
        }

        double result = Math.Round(seconds * fps);
        if (result > int.MaxValue)
            return false;
        frame = (int)result;
        return true;
    }

    private static string SafeFileName(string name)
    {
        foreach (char c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        name = name.Trim().TrimEnd('.');
        return name.Length == 0 ? "Export" : name;
    }
}
