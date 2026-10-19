namespace SparkyEdit.EffectControlsPanel;

using Avalonia.Media;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Core;

/// <summary>Colors and names of the curves in a value-graph track: one curve per component (X / Y / Z, or R / G / B / A).</summary>
internal static class GraphPalette
{
    private static readonly IBrush Red = new SolidColorBrush(Color.FromRgb(235, 100, 100));
    private static readonly IBrush Green = new SolidColorBrush(Color.FromRgb(110, 205, 125));
    private static readonly IBrush Blue = new SolidColorBrush(Color.FromRgb(95, 165, 255));

    public static IBrush Brush(ParamKind kind, int component) =>
        kind == ParamKind.Number
            ? ThemeColors.Primary[8]
            : component switch
            {
                0 => Red,
                1 => Green,
                2 => Blue,
                _ => ThemeColors.Neutral[11],
            };

    public static string[] Names(ParamKind kind) =>
        kind switch
        {
            ParamKind.Vector2 => ["X", "Y"],
            ParamKind.Vector3 => ["X", "Y", "Z"],
            ParamKind.Color => ["R", "G", "B", "A"],
            _ => ["Value"],
        };
}
