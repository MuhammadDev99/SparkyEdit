namespace SparkyEdit.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using SparkyEdit.Themes;
using System;
using System.Collections.Generic;

/// <summary>How a button of the shortcuts window is coloured.</summary>
internal enum ShortcutButtonTone
{
    /// <summary>Quiet grey button (most actions).</summary>
    Neutral,

    /// <summary>The main answer of a question (Replace).</summary>
    Accent,

    /// <summary>Throws away changes (Reset all).</summary>
    Danger,
}

/// <summary>Stroke icons (24 x 24 grid, like the top bar's) and the icon + text buttons of the shortcuts window.</summary>
internal static class ShortcutIcons
{
    public const string Reset = "M3 12a9 9 0 1 0 3-6.7 M3 4v5h5";
    public const string ResetAll = "M3 12a9 9 0 1 0 3-6.7 M3 4v5h5 M12 8v4l3 2";
    public const string Search = "M4 11a7 7 0 1 0 14 0a7 7 0 1 0-14 0 M21 21l-5-5";
    public const string Check = "M5 12.5l4.5 4.5L19 7.5";
    public const string Close = "M6 6l12 12 M18 6L6 18";
    public const string Warning = "M12 3l10 18H2z M12 10v5 M12 18h.01";
    public const string Info = "M3 12a9 9 0 1 0 18 0a9 9 0 1 0-18 0 M12 11v5 M12 8h.01";
    public const string Keyboard = "M4 6h16a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2z M6 10h.01 M10 10h.01 M14 10h.01 M18 10h.01 M7 14h10";

    private const string TabTimeline = "M3 6h10v4H3z M9 14h12v4H9z";
    private const string TabEffects = "M4 7h9 M17 7h3 M4 12h3 M11 12h9 M4 17h5 M13 17h7 M13 7a2 2 0 1 0 4 0a2 2 0 1 0-4 0 M7 12a2 2 0 1 0 4 0a2 2 0 1 0-4 0 M9 17a2 2 0 1 0 4 0a2 2 0 1 0-4 0";
    private const string TabViewer = "M3 5h18v11H3z M8 20h8 M12 16v4";

    // First match wins, so the more specific names come first
    private static readonly (string Keyword, string Icon)[] CategoryIcons =
    [
        ("History", "M9 14L4 9l5-5 M4 9h10a6 6 0 0 1 0 12h-3"),
        ("Clipboard", "M9 4h6v3H9z M7 5H5v16h14V5h-2"),
        ("Keyframe lanes", "M3 6h18 M3 12h18 M3 18h18 M10 4v4 M15 10v4"),
        ("Go to keyframe", "M19 5l-9 7 9 7z M6 5v14"),
        ("Keyframes", "M12 3l9 9-9 9-9-9z"),
        ("Reset", Reset),
        ("Playback", "M6 4l14 8-14 8z"),
        ("In / Out", "M6 4v16 M18 4v16 M6 12h12"),
        ("Editing", "M4 6a3 3 0 1 0 6 0a3 3 0 1 0-6 0 M4 18a3 3 0 1 0 6 0a3 3 0 1 0-6 0 M20 4L8.1 15.9 M14.5 14.5L20 20 M8.1 8.1L12 12"),
        ("Tools", "M5 3l14 7-6 2-2 6z"),
        ("Clips", "M3 5h18v14H3z M7 5v14 M17 5v14"),
        ("Markers", "M5 21V4 M5 4h12l-2 4 2 4H5"),
        ("Move with", "M5 9l-3 3 3 3 M19 9l3 3-3 3 M9 5l3-3 3 3 M9 19l3 3 3-3 M2 12h20 M12 2v20"),
        ("View", "M2 12s4-7 10-7 10 7 10 7-4 7-10 7S2 12 2 12z M9 12a3 3 0 1 0 6 0a3 3 0 1 0-6 0"),
        ("Selection", "M4 8V4h4 M16 4h4v4 M20 16v4h-4 M8 20H4v-4"),
    ];

    public static string ForCategory(string category)
    {
        foreach ((string keyword, string icon) in CategoryIcons)
        {
            if (category.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                return icon;
        }
        return Keyboard;
    }

    public static string ForScope(string scopeId) => scopeId switch
    {
        "timeline" => TabTimeline,
        "effects" => TabEffects,
        "viewer" => TabViewer,
        _ => Keyboard,
    };

    /// <summary>A stroke icon of the given size.</summary>
    public static Control Icon(string pathData, IBrush stroke, double size = 14, double thickness = 1.8)
    {
        var canvas = new Canvas { Width = 24, Height = 24 };
        canvas.Children.Add(
            new Path
            {
                Data = Geometry.Parse(pathData),
                Stroke = stroke,
                StrokeThickness = thickness,
                StrokeLineCap = PenLineCap.Round,
                StrokeJoin = PenLineJoin.Round,
            }
        );
        return new Viewbox
        {
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Child = canvas,
        };
    }

    /// <summary>An icon + text button with its own colours for rest, hover and press (the Fluent template would otherwise repaint it grey on hover).</summary>
    public static Button MakeButton(string pathData, string text, ShortcutButtonTone tone = ShortcutButtonTone.Neutral, double fontSize = 11, Thickness? padding = null)
    {
        (IBrush bg, IBrush bgHover, IBrush bgPressed, IBrush border, IBrush borderHover, IBrush fg) = tone switch
        {
            ShortcutButtonTone.Accent => (ThemeColors.Cyan[8], ThemeColors.Cyan[9], ThemeColors.Cyan[7], ThemeColors.Cyan[7], ThemeColors.Cyan[10], ThemeColors.OnAccent),
            ShortcutButtonTone.Danger => (ThemeColors.Danger[1], ThemeColors.Danger[3], ThemeColors.Danger[2], ThemeColors.Danger[4], ThemeColors.Danger[7], ThemeColors.Danger[10]),
            _ => (ThemeColors.Neutral[3], ThemeColors.Neutral[5], ThemeColors.Neutral[4], ThemeColors.Neutral[6], ThemeColors.Neutral[8], ThemeColors.Neutral[13]),
        };

        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, VerticalAlignment = VerticalAlignment.Center };
        content.Children.Add(Icon(pathData, fg, fontSize + 3));
        content.Children.Add(new TextBlock { Text = text, FontSize = fontSize, Foreground = fg, VerticalAlignment = VerticalAlignment.Center });

        var button = new Button
        {
            Content = content,
            Padding = padding ?? new Thickness(12, 6),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Background = bg,
            BorderBrush = border,
            VerticalAlignment = VerticalAlignment.Center,
        };

        button.Resources["ButtonBackground"] = bg;
        button.Resources["ButtonBackgroundPointerOver"] = bgHover;
        button.Resources["ButtonBackgroundPressed"] = bgPressed;
        button.Resources["ButtonBorderBrush"] = border;
        button.Resources["ButtonBorderBrushPointerOver"] = borderHover;
        button.Resources["ButtonBorderBrushPressed"] = borderHover;
        button.Resources["ButtonForeground"] = fg;
        button.Resources["ButtonForegroundPointerOver"] = fg;
        button.Resources["ButtonForegroundPressed"] = fg;
        return button;
    }
}
