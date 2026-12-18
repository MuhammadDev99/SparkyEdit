namespace SparkyEdit.Themes;

using Avalonia.Markup.Xaml;
using Avalonia.Media;
using System;

public class ThemeExtension : MarkupExtension
{
    public string Ramp { get; set; } = "Neutral";
    public int Degree { get; set; } = 0;
    public double Opacity { get; set; } = 1.0;

    public ThemeExtension() { }

    public ThemeExtension(string ramp, int degree)
    {
        Ramp = ramp;
        Degree = degree;
    }

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        ColorRamp ramp = Ramp.Trim().ToLowerInvariant() switch
        {
            "neutral" => ThemeColors.Neutral,
            "primary" => ThemeColors.Primary,
            "cyan" => ThemeColors.Cyan,
            "warning" => ThemeColors.Warning,
            "danger" => ThemeColors.Danger,
            "success" => ThemeColors.Success,
            _ => ThemeColors.Neutral,
        };

        var baseBrush = ramp[Degree];

        if (Math.Abs(Opacity - 1.0) > 0.001)
        {
            return new SolidColorBrush(baseBrush.Color, Opacity);
        }

        return baseBrush;
    }
}