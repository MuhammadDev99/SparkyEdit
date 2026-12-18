namespace SparkyEdit.Features;

using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using SparkyEdit.Themes;
using System;

/// <summary>The look of the buttons inside the settings window (only here: the rest of the editor keeps its own buttons).</summary>
public sealed partial class SettingsWindow
{
    /// <summary>
    /// Hand cursor over the whole slider. The thumb's template sets its own cursor, which beats the one inherited from the slider,
    /// so the thumb gets a style of its own (otherwise the pointer turns back into the plain arrow over the circle).
    /// </summary>
    internal static void UseHandCursor(Slider slider)
    {
        var hand = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand);
        slider.Cursor = hand;
        slider.Styles.Add(new Style(x => x.OfType<Slider>().Template().OfType<Thumb>())
        {
            Setters = { new Setter(Avalonia.Input.InputElement.CursorProperty, hand) },
        });
    }

    /// <summary>
    /// Soft rounded buttons: a quiet fill and edge that turn accent blue on hover, and a red tint for a "danger" button
    /// (class "danger", used by Reset to defaults). Colours are <see cref="ThemeColors"/> brushes, so light / dark follows by itself.
    /// </summary>
    internal static void ApplyButtonLook(Window window)
    {
        var neutral = ThemeColors.Neutral;
        var primary = ThemeColors.Primary;

        // The Fluent button reads these keys; window resources are only seen by the controls of this window
        window.Resources["ButtonBackground"] = neutral[3];
        window.Resources["ButtonBackgroundPointerOver"] = primary[1];
        window.Resources["ButtonBackgroundPressed"] = primary[2];
        window.Resources["ButtonBorderBrush"] = neutral[6];
        window.Resources["ButtonBorderBrushPointerOver"] = primary[7];
        window.Resources["ButtonBorderBrushPressed"] = primary[6];
        window.Resources["ButtonForeground"] = neutral[14];
        window.Resources["ButtonForegroundPointerOver"] = primary[10];
        window.Resources["ButtonForegroundPressed"] = primary[10];

        window.Styles.Add(new Style(x => x.OfType<Button>())
        {
            Setters =
            {
                new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(UiLook.ControlRadius)),
                new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(UiLook.BorderWidth)),
                new Setter(TemplatedControl.FontWeightProperty, FontWeight.Medium),
                new Setter(Layoutable.MinHeightProperty, UiLook.ButtonHeight),
                new Setter(ContentControl.VerticalContentAlignmentProperty, VerticalAlignment.Center),
            },
        });

        // Colour changes fade instead of snapping
        UiLook.FadeButtons(window);

        // "danger": a destructive action (reset) warns in red on hover
        window.Styles.Add(new Style(x => x.OfType<Button>().Class("danger").Class(":pointerover").Template().OfType<ContentPresenter>().Name("PART_ContentPresenter"))
        {
            Setters =
            {
                new Setter(ContentPresenter.BackgroundProperty, ThemeColors.Danger[1]),
                new Setter(ContentPresenter.BorderBrushProperty, ThemeColors.Danger[7]),
                new Setter(ContentPresenter.ForegroundProperty, ThemeColors.Danger[10]),
            },
        });
        window.Styles.Add(new Style(x => x.OfType<Button>().Class("danger").Class(":pressed").Template().OfType<ContentPresenter>().Name("PART_ContentPresenter"))
        {
            Setters =
            {
                new Setter(ContentPresenter.BackgroundProperty, ThemeColors.Danger[2]),
                new Setter(ContentPresenter.BorderBrushProperty, ThemeColors.Danger[6]),
                new Setter(ContentPresenter.ForegroundProperty, ThemeColors.Danger[10]),
            },
        });
    }
}
