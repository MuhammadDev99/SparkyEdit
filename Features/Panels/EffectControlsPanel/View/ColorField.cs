namespace SparkyEdit.EffectControlsPanel;

using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;

/// <summary>
/// A colour parameter: a swatch and three number fields R / G / B (0..255, the colour as it looks on screen). It is ONE parameter: one row, one reset, one keyframe track.
/// The stored value is linear light (see <see cref="ParamKind.Color"/>), so every edit is converted on the way in and out. Edits are reported per component, like <see cref="VectorField"/>;
/// the alpha component is not edited here.
/// </summary>
public sealed class ColorField : Grid
{
    private static readonly string[] Channels = ["R", "G", "B"];
    private static readonly ParamDef ChannelDef = new("channel", "Channel", ParamKind.Number, new ParamValue(0), 0, 255, 0, 255, Step: 1, Decimals: 0);

    private readonly ScrubNumberField[] _fields = new ScrubNumberField[3];
    private readonly Border _swatch;

    public event Action? ScrubStarted;
    public event Action<int, double>? Scrubbed;
    public event Action<bool>? ScrubEnded;
    public event Action<int, double>? Committed;

    public IReadOnlyList<ScrubNumberField> Fields => _fields;

    public ColorField()
    {
        ColumnDefinitions = new ColumnDefinitions("Auto,*,*,*");
        HorizontalAlignment = HorizontalAlignment.Stretch;

        _swatch = new Border
        {
            Width = 22,
            Height = 22,
            CornerRadius = new Avalonia.CornerRadius(3),
            BorderBrush = ThemeColors.Neutral[7],
            BorderThickness = new Avalonia.Thickness(1),
            Margin = new Avalonia.Thickness(0, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        SetColumn(_swatch, 0);
        Children.Add(_swatch);

        IBrush[] tints = [ThemeColors.Danger[6], ThemeColors.Success[6], ThemeColors.Primary[6]];
        for (int i = 0; i < 3; i++)
        {
            int index = i;
            var field = new ScrubNumberField(ChannelDef, Channels[i], tints[i]);
            field.Margin = new Avalonia.Thickness(i == 0 ? 0 : 2, 0, 0, 0);
            field.ScrubStarted += () => ScrubStarted?.Invoke();
            field.Scrubbed += v => Scrubbed?.Invoke(index, ToLinear(v));
            field.ScrubEnded += commit => ScrubEnded?.Invoke(commit);
            field.Committed += v => Committed?.Invoke(index, ToLinear(v));
            SetColumn(field, i + 1);
            Children.Add(field);
            _fields[i] = field;
        }
    }

    /// <summary>Shows a value from the model (linear light RGBA).</summary>
    public void SetValue(ParamValue linear, Components mixed)
    {
        for (int i = 0; i < 3; i++)
            _fields[i].SetValue(Math.Round(ToSrgb(linear[i]) * 255.0), (mixed & ComponentsInfo.FromIndex(i)) != 0);

        _swatch.Background = new SolidColorBrush(Color.FromRgb(Byte(linear.X), Byte(linear.Y), Byte(linear.Z)));
    }

    public bool IsReadOnly
    {
        set
        {
            foreach (ScrubNumberField f in _fields)
                f.IsReadOnly = value;
        }
    }

    public void AbortScrub()
    {
        foreach (ScrubNumberField field in _fields)
            field.AbortScrub();
    }

    /// <summary>A number field value (0..255 as seen on screen) to the stored linear 0..1.</summary>
    private static double ToLinear(double screen)
    {
        double s = Math.Clamp(screen / 255.0, 0.0, 1.0);
        return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
    }

    /// <summary>Stored linear 0..1 to what is seen on screen (0..1).</summary>
    public static double ToSrgb(double linear)
    {
        double c = Math.Clamp(linear, 0.0, 1.0);
        return c <= 0.0031308 ? c * 12.92 : (1.055 * Math.Pow(c, 1.0 / 2.4)) - 0.055;
    }

    private static byte Byte(double linear) => (byte)Math.Round(Math.Clamp(ToSrgb(linear), 0.0, 1.0) * 255.0);
}
