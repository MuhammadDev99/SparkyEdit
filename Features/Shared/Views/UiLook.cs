namespace SparkyEdit.Features;

using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Styling;
using System;

/// <summary>
/// The shared look of the editor's own windows (Settings, the start window): the same corner radii, outline width and fading hover,
/// so the windows feel like one app. Colours are not here: they come from <see cref="SparkyEdit.Themes.ThemeColors"/>.
/// </summary>
internal static class UiLook
{
    /// <summary>Corner radius of buttons, text fields, drop-downs and list rows.</summary>
    public const double ControlRadius = 10;

    /// <summary>Corner radius of small controls (row actions, sidebar items, tiny buttons).</summary>
    public const double SmallRadius = 8;

    /// <summary>Outline width of buttons and fields.</summary>
    public const double BorderWidth = 1.25;

    /// <summary>Height of a normal button and of the search / sort bar.</summary>
    public const double ButtonHeight = 38;

    /// <summary>
    /// How much larger the start window is laid out than its pages were drawn (the pages use 10-13 px text, the settings window 14-15 px).
    /// Applied to the whole page, and to the window size, so it all grows together.
    /// </summary>
    public const double StartWindowScale = 1.15;

    /// <summary>Button / toolbar height inside the start window: <see cref="ButtonHeight"/> once the page is scaled, so it comes out the same as in settings.</summary>
    public const double StartButtonHeight = ButtonHeight / StartWindowScale;

    /// <summary>Makes the fill and outline of every button in <paramref name="window"/> fade (130 ms) instead of snapping when the state changes.</summary>
    public static void FadeButtons(Window window)
    {
        window.Styles.Add(new Style(x => x.OfType<Button>().Template().OfType<ContentPresenter>().Name("PART_ContentPresenter"))
        {
            Setters =
            {
                new Setter(ContentPresenter.TransitionsProperty, new Transitions
                {
                    new BrushTransition { Property = ContentPresenter.BackgroundProperty, Duration = TimeSpan.FromMilliseconds(130) },
                    new BrushTransition { Property = ContentPresenter.BorderBrushProperty, Duration = TimeSpan.FromMilliseconds(130) },
                }),
            },
        });
    }
}
