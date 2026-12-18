using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using SparkyEdit.Themes;
using System;

namespace SparkyEdit.Features;

/// <summary>
/// The look of the app's CheckBox and ComboBox (dropdown): rounded, calm, with the Primary accent for hover / focus / checked.
/// It only re-colours the Fluent theme through its own resource keys, so the controls keep every behaviour (keyboard, a11y, popup).
/// Every colour is a <see cref="ThemeColors"/> brush, and those brushes change colour in place when the light / dark theme is switched,
/// so both theme variants simply point at the same brush objects and everything repaints by itself.
/// </summary>
public static class ModernControlStyles
{
    /// <summary>Call once from App.Initialize, after the FluentTheme was added.</summary>
    public static void Apply(Application app)
    {
        var colors = new ResourceDictionary();
        FillColors(colors);

        // Application resources win over the ones inside the FluentTheme styles
        var dark = new ResourceDictionary();
        var light = new ResourceDictionary();
        foreach (var kv in colors)
        {
            dark[kv.Key] = kv.Value;
            light[kv.Key] = kv.Value;
        }
        app.Resources.ThemeDictionaries[ThemeVariant.Dark] = dark;
        app.Resources.ThemeDictionaries[ThemeVariant.Light] = light;

        AddCheckBoxStyles(app.Styles);
        AddComboBoxStyles(app.Styles);
    }

    private static void FillColors(ResourceDictionary r)
    {
        var neutral = ThemeColors.Neutral;
        var primary = ThemeColors.Primary;
        IBrush none = Brushes.Transparent;

        // ---------------- CheckBox ----------------
        // Unchecked: an empty rounded box with a visible edge that lights up on hover
        r["CheckBoxCheckBackgroundFillUnchecked"] = none;
        r["CheckBoxCheckBackgroundFillUncheckedPointerOver"] = neutral[3];
        r["CheckBoxCheckBackgroundFillUncheckedPressed"] = neutral[4];
        r["CheckBoxCheckBackgroundStrokeUnchecked"] = neutral[8];
        r["CheckBoxCheckBackgroundStrokeUncheckedPointerOver"] = primary[7];
        r["CheckBoxCheckBackgroundStrokeUncheckedPressed"] = primary[6];

        // Checked: solid accent with a white tick
        r["CheckBoxCheckBackgroundFillChecked"] = primary[6];
        r["CheckBoxCheckBackgroundFillCheckedPointerOver"] = primary[7];
        r["CheckBoxCheckBackgroundFillCheckedPressed"] = primary[5];
        r["CheckBoxCheckBackgroundStrokeCheckedPointerOver"] = primary[7];
        r["CheckBoxCheckBackgroundStrokeCheckedPressed"] = primary[5];
        r["CheckBoxCheckGlyphForegroundChecked"] = ThemeColors.OnStrong;
        r["CheckBoxCheckGlyphForegroundCheckedPointerOver"] = ThemeColors.OnStrong;
        r["CheckBoxCheckGlyphForegroundCheckedPressed"] = ThemeColors.OnStrong;

        // Indeterminate looks like checked
        r["CheckBoxCheckBackgroundFillIndeterminate"] = primary[6];
        r["CheckBoxCheckBackgroundFillIndeterminatePointerOver"] = primary[7];
        r["CheckBoxCheckBackgroundFillIndeterminatePressed"] = primary[5];
        r["CheckBoxCheckBackgroundStrokeIndeterminate"] = primary[6];
        r["CheckBoxCheckBackgroundStrokeIndeterminatePointerOver"] = primary[7];
        r["CheckBoxCheckBackgroundStrokeIndeterminatePressed"] = primary[5];
        r["CheckBoxCheckGlyphForegroundIndeterminate"] = ThemeColors.OnStrong;
        r["CheckBoxCheckGlyphForegroundIndeterminatePointerOver"] = ThemeColors.OnStrong;
        r["CheckBoxCheckGlyphForegroundIndeterminatePressed"] = ThemeColors.OnStrong;

        // ---------------- ToggleSwitch ----------------
        // Off: an empty track with a visible edge and a grey knob. On: solid accent track with a white knob.
        r["ToggleSwitchFillOff"] = neutral[3];
        r["ToggleSwitchFillOffPointerOver"] = neutral[4];
        r["ToggleSwitchFillOffPressed"] = neutral[5];
        r["ToggleSwitchStrokeOff"] = neutral[8];
        r["ToggleSwitchStrokeOffPointerOver"] = neutral[9];
        r["ToggleSwitchStrokeOffPressed"] = neutral[9];
        r["ToggleSwitchKnobFillOff"] = neutral[10];
        r["ToggleSwitchKnobFillOffPointerOver"] = neutral[11];
        r["ToggleSwitchKnobFillOffPressed"] = neutral[11];

        r["ToggleSwitchFillOn"] = primary[6];
        r["ToggleSwitchFillOnPointerOver"] = primary[7];
        r["ToggleSwitchFillOnPressed"] = primary[5];
        r["ToggleSwitchStrokeOn"] = primary[6];
        r["ToggleSwitchStrokeOnPointerOver"] = primary[7];
        r["ToggleSwitchStrokeOnPressed"] = primary[5];
        r["ToggleSwitchKnobFillOn"] = ThemeColors.OnStrong;
        r["ToggleSwitchKnobFillOnPointerOver"] = ThemeColors.OnStrong;
        r["ToggleSwitchKnobFillOnPressed"] = ThemeColors.OnStrong;

        // ---------------- ComboBox (the closed box) ----------------
        r["ComboBoxBackground"] = neutral[2];
        r["ComboBoxBackgroundPointerOver"] = neutral[3];
        r["ComboBoxBackgroundPressed"] = neutral[3];
        r["ComboBoxBackgroundUnfocused"] = neutral[2];
        r["ComboBoxBorderBrush"] = neutral[7];
        r["ComboBoxBorderBrushPointerOver"] = primary[7];
        r["ComboBoxBorderBrushPressed"] = primary[7];
        r["ComboBoxBackgroundBorderBrushFocused"] = primary[7];
        r["ComboBoxBackgroundBorderBrushUnfocused"] = neutral[7];
        r["ComboBoxDropDownGlyphForeground"] = neutral[10];
        r["ComboBoxDropDownGlyphForegroundFocused"] = primary[8];

        // ---------------- ComboBox (the open list) ----------------
        r["ComboBoxDropDownBackground"] = neutral[2];
        r["ComboBoxDropDownBorderBrush"] = neutral[6];

        r["ComboBoxItemBackground"] = none;
        r["ComboBoxItemBackgroundPointerOver"] = neutral[4];
        r["ComboBoxItemBackgroundPressed"] = neutral[5];
        r["ComboBoxItemBackgroundSelected"] = primary[1];
        r["ComboBoxItemBackgroundSelectedPointerOver"] = primary[2];
        r["ComboBoxItemBackgroundSelectedPressed"] = primary[2];
        r["ComboBoxItemForegroundSelected"] = primary[10];
        r["ComboBoxItemForegroundSelectedPointerOver"] = primary[10];
        r["ComboBoxItemForegroundSelectedPressed"] = primary[10];
        // no outline around the selected row, the tinted fill is enough
        r["ComboBoxItemBorderBrushSelected"] = none;
        r["ComboBoxItemBorderBrushSelectedPointerOver"] = none;
        r["ComboBoxItemBorderBrushSelectedPressed"] = none;
        r["ComboBoxItemBorderBrushPointerOver"] = none;
        r["ComboBoxItemBorderBrushPressed"] = none;
    }

    private static Transitions ColorFade() => new()
    {
        new BrushTransition { Property = Border.BackgroundProperty, Duration = TimeSpan.FromMilliseconds(120) },
        new BrushTransition { Property = Border.BorderBrushProperty, Duration = TimeSpan.FromMilliseconds(120) },
    };

    private static void AddCheckBoxStyles(Styles styles)
    {
        // Shape and space: rounder box, a little more air between the box and its text
        styles.Add(new Style(x => x.OfType<CheckBox>())
        {
            Setters =
            {
                new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(6)),
                new Setter(InputElement.CursorProperty, new Cursor(StandardCursorType.Hand)),
                new Setter(Layoutable.MinHeightProperty, 32.0),
            },
        });
        styles.Add(new Style(x => x.OfType<CheckBox>().Template().OfType<Border>().Name("NormalRectangle"))
        {
            Setters =
            {
                new Setter(Border.CornerRadiusProperty, new CornerRadius(6)),
                new Setter(Border.BorderThicknessProperty, new Thickness(1.5)),
                new Setter(Border.TransitionsProperty, ColorFade()),
            },
        });
        styles.Add(new Style(x => x.OfType<CheckBox>().Class(":disabled"))
        {
            Setters = { new Setter(InputElement.CursorProperty, new Cursor(StandardCursorType.Arrow)) },
        });
    }

    private static void AddComboBoxStyles(Styles styles)
    {
        styles.Add(new Style(x => x.OfType<ComboBox>())
        {
            Setters =
            {
                new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(8)),
                new Setter(TemplatedControl.PaddingProperty, new Thickness(12, 7, 8, 7)),
                new Setter(Layoutable.MinHeightProperty, 36.0),
                new Setter(InputElement.CursorProperty, new Cursor(StandardCursorType.Hand)),
            },
        });
        styles.Add(new Style(x => x.OfType<ComboBox>().Class(":disabled"))
        {
            Setters = { new Setter(InputElement.CursorProperty, new Cursor(StandardCursorType.Arrow)) },
        });

        // The closed box fades between its states
        styles.Add(new Style(x => x.OfType<ComboBox>().Template().OfType<Border>().Name("Background"))
        {
            Setters = { new Setter(Border.TransitionsProperty, ColorFade()) },
        });

        // The open list: rounded panel with a little breathing room around the rows
        styles.Add(new Style(x => x.OfType<ComboBox>().Template().OfType<Border>().Name("PopupBorder"))
        {
            Setters =
            {
                new Setter(Border.CornerRadiusProperty, new CornerRadius(10)),
                new Setter(Border.PaddingProperty, new Thickness(4)),
            },
        });

        // Rows: rounded "pills" with a gap between them
        styles.Add(new Style(x => x.OfType<ComboBoxItem>())
        {
            Setters =
            {
                new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(6)),
                new Setter(Layoutable.MarginProperty, new Thickness(0, 1)),
                new Setter(Layoutable.MinHeightProperty, 32.0),
                new Setter(InputElement.CursorProperty, new Cursor(StandardCursorType.Hand)),
            },
        });
    }
}
