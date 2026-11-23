namespace SparkyEdit.EffectControlsPanel;

using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;

/// <summary>
/// A colour parameter: a swatch and four number fields R / G / B / A (0..255). It is ONE parameter: one row, one reset, one keyframe track.
/// R / G / B are the colour as it looks on screen and are stored as linear light (see <see cref="ParamKind.Color"/>), so every edit of them is converted on the way in and out.
/// A (alpha / opacity, 255 = opaque) is not a light value: it is stored as is (0..1), without that conversion. Edits are reported per component, like <see cref="VectorField"/>.
/// </summary>
public sealed class ColorField : Grid
{
    private static readonly string[] Channels = ["R", "G", "B", "A"];
    private const int AlphaIndex = 3;
    private static readonly ParamDef ChannelDef = new("channel", "Channel", ParamKind.Number, new ParamValue(0), 0, 255, 0, 255, Step: 1, Decimals: 0);

    private readonly ScrubNumberField[] _fields = new ScrubNumberField[4];
    private readonly Border _swatch;
    private bool _readOnly;

    public event Action? ScrubStarted;
    public event Action<int, double>? Scrubbed;
    public event Action<bool>? ScrubEnded;
    public event Action<int, double>? Committed;

    /// <summary>The swatch was clicked: the row opens the colour selector window.</summary>
    public event Action? SwatchClicked;

    public IReadOnlyList<ScrubNumberField> Fields => _fields;

    public ColorField()
    {
        ColumnDefinitions = new ColumnDefinitions("Auto,*,*,*,*");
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
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
        };
        Avalonia.Controls.ToolTip.SetTip(_swatch, "Open the colour selector");
        _swatch.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(_swatch).Properties.IsLeftButtonPressed || IsReadOnly)
                return;
            SwatchClicked?.Invoke();
            e.Handled = true;
        };
        SetColumn(_swatch, 0);
        Children.Add(_swatch);

        IBrush[] tints = [ThemeColors.Danger[6], ThemeColors.Success[6], ThemeColors.Primary[6], ThemeColors.Neutral[7]];
        for (int i = 0; i < 4; i++)
        {
            int index = i;
            var field = new ScrubNumberField(ChannelDef, Channels[i], tints[i]);
            field.Margin = new Avalonia.Thickness(i == 0 ? 0 : 2, 0, 0, 0);
            field.ScrubStarted += () => ScrubStarted?.Invoke();
            field.Scrubbed += v => Scrubbed?.Invoke(index, FromField(index, v));
            field.ScrubEnded += commit => ScrubEnded?.Invoke(commit);
            field.Committed += v => Committed?.Invoke(index, FromField(index, v));
            SetColumn(field, i + 1);
            Children.Add(field);
            _fields[i] = field;
        }
    }

    /// <summary>Shows a value from the model (linear light RGBA).</summary>
    public void SetValue(ParamValue linear, Components mixed)
    {
        for (int i = 0; i < 4; i++)
            _fields[i].SetValue(ToField(i, linear[i]), (mixed & ComponentsInfo.FromIndex(i)) != 0);

        // The swatch shows the alpha too (a transparent colour lets the panel show through)
        _swatch.Background = new SolidColorBrush(Color.FromArgb(AlphaByte(linear.W), Byte(linear.X), Byte(linear.Y), Byte(linear.Z)));
    }

    public bool IsReadOnly
    {
        get => _readOnly;
        set
        {
            _readOnly = value;
            foreach (ScrubNumberField f in _fields)
                f.IsReadOnly = value;
        }
    }

    public void AbortScrub()
    {
        foreach (ScrubNumberField field in _fields)
            field.AbortScrub();
    }

    /// <summary>A number field value of component <paramref name="index"/> to the stored value: R / G / B (0..255 on screen) to linear light, A (0..255) to 0..1 as is.</summary>
    private static double FromField(int index, double field) => index == AlphaIndex ? Math.Clamp(field / 255.0, 0.0, 1.0) : ToLinear(field);

    /// <summary>The stored value of component <paramref name="index"/> to what its number field shows (0..255).</summary>
    private static double ToField(int index, double stored) =>
        index == AlphaIndex ? Math.Round(Math.Clamp(stored, 0.0, 1.0) * 255.0) : Math.Round(ToSrgb(stored) * 255.0);

    /// <summary>A number field value (0..255 as seen on screen) to the stored linear 0..1.</summary>
    internal static double ToLinear(double screen)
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

    private static byte AlphaByte(double alpha) => (byte)Math.Round(Math.Clamp(alpha, 0.0, 1.0) * 255.0);

    private static byte Byte(double linear) => (byte)Math.Round(Math.Clamp(ToSrgb(linear), 0.0, 1.0) * 255.0);
}
