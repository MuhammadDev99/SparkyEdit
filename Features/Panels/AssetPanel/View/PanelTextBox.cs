namespace SparkyEdit.AssetPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using SparkyEdit.Themes;

/// <summary>Dark, compact text box shared by the search bar and the inline rename.</summary>
internal static class PanelTextBox
{
    public static TextBox Create(string? placeholder, double height = 24)
    {
        var box = new TextBox
        {
            PlaceholderText = placeholder,
            MinHeight = 0,
            Height = height,
            FontSize = 11,
            Padding = new Thickness(7, 0),
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(4),
            Background = ThemeColors.Neutral[3],
            Foreground = ThemeColors.Neutral[14],
            BorderBrush = ThemeColors.Neutral[5],
            BorderThickness = new Thickness(1),
        };

        // The Fluent template swaps these in on hover / focus; keep them dark
        box.Resources["TextControlBackgroundPointerOver"] = ThemeColors.Neutral[3];
        box.Resources["TextControlBackgroundFocused"] = ThemeColors.Neutral[3];
        box.Resources["TextControlBorderBrushPointerOver"] = ThemeColors.Neutral[7];
        box.Resources["TextControlBorderBrushFocused"] = ThemeColors.Primary[8];
        return box;
    }
}
