using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using SparkyEdit.Themes;
using System;

namespace SparkyEdit.Features;

/// <summary>
/// An on / off switch with its label on the right. Drop-in for a CheckBox in the settings pages: same <see cref="IsChecked"/> and
/// <see cref="IsCheckedChanged"/>, so the code that reads and writes the store does not change.
/// Drawn by hand (a pill track and a round knob that slides) instead of the stock ToggleSwitch, which is small and has a wide gap.
/// Clicking anywhere on the row flips it; Space / Enter flip it from the keyboard.
/// </summary>
public sealed class ToggleRow : Border
{
    private const double TrackWidth = 48, TrackHeight = 28, KnobSize = 20, Pad = 4;
    private const double Travel = TrackWidth - KnobSize - 2 * Pad; // how far the knob slides

    private readonly Border _track;
    private readonly Border _knob;
    private readonly TextBlock _label;
    private bool _checked;
    private bool _hover;
    private bool _pressed;

    public ToggleRow(string text, double fontSize = 15)
    {
        Background = Brushes.Transparent; // so the whole row (label included) takes the click
        Cursor = new Cursor(StandardCursorType.Hand);
        Focusable = true;
        MinHeight = 40;
        HorizontalAlignment = HorizontalAlignment.Left;
        CornerRadius = new CornerRadius(8);

        _knob = new Border
        {
            Width = KnobSize,
            Height = KnobSize,
            CornerRadius = new CornerRadius(KnobSize / 2),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(Pad, 0, 0, 0),
            BoxShadow = new BoxShadows(new BoxShadow { OffsetX = 0, OffsetY = 1, Blur = 3, Color = Color.FromArgb(70, 0, 0, 0) }),
            RenderTransform = TransformOperations.Parse("translateX(0px)"),
            Transitions = new Transitions
            {
                new TransformOperationsTransition { Property = Visual.RenderTransformProperty, Duration = TimeSpan.FromMilliseconds(170), Easing = new CubicEaseOut() },
                new BrushTransition { Property = Border.BackgroundProperty, Duration = TimeSpan.FromMilliseconds(170) },
            },
        };

        _track = new Border
        {
            Width = TrackWidth,
            Height = TrackHeight,
            CornerRadius = new CornerRadius(TrackHeight / 2),
            BorderThickness = new Thickness(1.5),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _knob,
            Transitions = new Transitions
            {
                new BrushTransition { Property = Border.BackgroundProperty, Duration = TimeSpan.FromMilliseconds(170) },
                new BrushTransition { Property = Border.BorderBrushProperty, Duration = TimeSpan.FromMilliseconds(170) },
            },
        };

        _label = new TextBlock
        {
            Text = text,
            FontSize = fontSize,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeColors.Neutral[14],
        };

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
        row.Children.Add(_track);
        row.Children.Add(_label);
        Child = row;

        PointerEntered += (_, _) => { _hover = true; Paint(); };
        PointerExited += (_, _) => { _hover = false; _pressed = false; Paint(); };
        PointerPressed += (_, e) =>
        {
            if (IsEnabled && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                _pressed = true;
                Focus();
                Paint();
            }
        };
        PointerReleased += (_, e) =>
        {
            bool click = _pressed && _hover && IsEnabled;
            _pressed = false;
            if (click)
                Flip();
            else
                Paint();
        };
        KeyDown += (_, e) =>
        {
            if (e.Key is Key.Space or Key.Enter)
            {
                Flip();
                e.Handled = true;
            }
        };
        GotFocus += (_, _) => Paint();
        LostFocus += (_, _) => Paint();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsEnabledProperty)
                Opacity = IsEnabled ? 1.0 : 0.45;
        };

        // the brush chosen per state is picked in Paint, so repaint when the light / dark theme switches
        AttachedToVisualTree += (_, _) => { ThemeColors.Changed -= Paint; ThemeColors.Changed += Paint; Paint(); };
        DetachedFromVisualTree += (_, _) => ThemeColors.Changed -= Paint;

        Paint();
    }

    /// <summary>The label on the right of the switch (can change while the row is on screen).</summary>
    public string Text
    {
        get => _label.Text ?? string.Empty;
        set => _label.Text = value;
    }

    public bool? IsChecked
    {
        get => _checked;
        set
        {
            bool on = value == true;
            if (on == _checked)
                return;
            _checked = on;
            Paint();
            IsCheckedChanged?.Invoke(this, new RoutedEventArgs());
        }
    }

    public event EventHandler<RoutedEventArgs>? IsCheckedChanged;

    private void Flip() => IsChecked = !_checked;

    private void Paint()
    {
        var neutral = ThemeColors.Neutral;
        var primary = ThemeColors.Primary;

        if (_checked)
        {
            IBrush fill = _pressed ? primary[5] : _hover ? primary[7] : primary[6];
            _track.Background = fill;
            _track.BorderBrush = fill;
            _knob.Background = ThemeColors.OnStrong;
        }
        else
        {
            _track.Background = _pressed ? neutral[5] : _hover ? neutral[4] : neutral[3];
            _track.BorderBrush = _hover ? neutral[9] : neutral[8];
            _knob.Background = _hover ? neutral[11] : neutral[10];
        }

        _knob.RenderTransform = TransformOperations.Parse(_checked ? $"translateX({Travel}px)" : "translateX(0px)");

        // no focus ring: the row still takes keyboard focus (Space / Enter), it just does not draw an outline
        BorderBrush = Brushes.Transparent;
        BorderThickness = new Thickness(0);
    }
}
