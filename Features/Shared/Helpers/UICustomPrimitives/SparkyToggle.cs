namespace SparkyEdit.Helpers;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using SparkyEdit.Themes;
using System;

/// <summary>The three positions of a <see cref="SparkyToggle"/>. Mixed = the things it controls disagree (knob in the middle).</summary>
public enum ToggleState
{
    Off,
    On,
    Mixed,
}

/// <summary>
/// A small switch: a pill with a sliding knob. Three states: Off (knob left), On (knob right, accent colour) and Mixed
/// (knob in the middle, for a selection whose items disagree). A click or Space / Enter flips it: Off -> On, On -> Off and
/// Mixed -> On. Mixed can only be set from code (<see cref="State"/>); the user never lands on it.
/// <see cref="StateChanged"/> fires after every change, whoever caused it. Keyboard focus draws a ring.
/// Disabled (<c>IsEnabled = false</c>): drawn in flat greys, still showing its position, with no hover / press feedback, no
/// hand cursor and no response to clicks or keys.
/// </summary>
public sealed class SparkyToggle : Control
{
    private const double TrackWidth = 34;
    private const double TrackHeight = 18;
    private const double KnobInset = 2;
    private const double TravelSeconds = 0.13; // time for the knob to go from one end to the other

    private ToggleState _state;
    private double _position; // 0 = off, 0.5 = mixed, 1 = on (what is drawn; chases the target)
    private bool _hovered;
    private bool _pressed;
    private bool _keyboardFocus;
    private bool _focusedByPointer;
    private bool _animating;
    private TimeSpan? _lastFrame;

    public event Action<ToggleState>? StateChanged;

    public SparkyToggle(ToggleState state = ToggleState.Off)
    {
        _state = state;
        _position = Target(state);
        Width = TrackWidth;
        Height = TrackHeight;
        Focusable = true;
        FocusAdorner = null; // the toggle draws its own focus ring
        Cursor = new Cursor(StandardCursorType.Hand);
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;

        // Focus ring only when focus did not come from a click (event handlers, so no focus event types are needed)
        GotFocus += (_, _) =>
        {
            _keyboardFocus = !_focusedByPointer;
            _focusedByPointer = false;
            InvalidateVisual();
        };
        LostFocus += (_, _) =>
        {
            _keyboardFocus = false;
            InvalidateVisual();
        };
    }

    public ToggleState State
    {
        get => _state;
        set
        {
            if (_state == value)
                return;
            _state = value;
            AnimateToTarget();
            StateChanged?.Invoke(_state);
        }
    }

    /// <summary>True only for On (Mixed and Off are both false).</summary>
    public bool IsOn
    {
        get => _state == ToggleState.On;
        set => State = value ? ToggleState.On : ToggleState.Off;
    }

    /// <summary>What a user click does: Off -> On, On -> Off, Mixed -> On.</summary>
    public void Flip()
    {
        if (IsEnabled)
            State = _state == ToggleState.On ? ToggleState.Off : ToggleState.On;
    }

    private static double Target(ToggleState state) =>
        state switch
        {
            ToggleState.On => 1.0,
            ToggleState.Mixed => 0.5,
            _ => 0.0,
        };

    // =====================================================================
    // Animation
    // =====================================================================

    /// <summary>Frame-synced (TopLevel.RequestAnimationFrame) and time-based, so it runs at the display's refresh rate.</summary>
    private void AnimateToTarget()
    {
        if (_animating)
            return;

        TopLevel? top = TopLevel.GetTopLevel(this);
        if (top == null)
        {
            _position = Target(_state);
            InvalidateVisual();
            return;
        }

        _animating = true;
        _lastFrame = null;
        top.RequestAnimationFrame(OnFrame);
    }

    private void OnFrame(TimeSpan now)
    {
        double dt = _lastFrame is { } last ? (now - last).TotalSeconds : 0.0;
        _lastFrame = now;

        double target = Target(_state);
        double step = Math.Clamp(dt, 0.0, 0.05) / TravelSeconds;
        double delta = target - _position;
        bool done = Math.Abs(delta) <= step;
        _position = done ? target : _position + (Math.Sign(delta) * step);
        InvalidateVisual();

        TopLevel? top = TopLevel.GetTopLevel(this);
        if (done || top == null)
        {
            _animating = false;
            return;
        }

        top.RequestAnimationFrame(OnFrame);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _animating = false;
        _position = Target(_state);
    }

    // =====================================================================
    // Drawing
    // =====================================================================

    protected override Size MeasureOverride(Size availableSize) => new(TrackWidth, TrackHeight);

    private static Color ColorOf(IBrush brush) => ((ISolidColorBrush)brush).Color;

    private static Color Lerp(Color a, Color b, double t) =>
        Color.FromArgb(
            (byte)(a.A + ((b.A - a.A) * t)),
            (byte)(a.R + ((b.R - a.R) * t)),
            (byte)(a.G + ((b.G - a.G) * t)),
            (byte)(a.B + ((b.B - a.B) * t))
        );

    public override void Render(DrawingContext context)
    {
        double w = TrackWidth;
        double h = TrackHeight;

        // A transparent hit area so the whole switch is clickable
        context.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));

        double linear = Math.Clamp(_position, 0.0, 1.0);
        double t = linear * linear * (3.0 - (2.0 * linear)); // smoothstep: eases in and out, keeps Mixed at the middle

        bool enabled = IsEnabled;
        bool hovered = enabled && _hovered;

        // Disabled: the same two-colour blend, but between greys, so the position is still readable
        Color off = ColorOf(!enabled ? ThemeColors.Neutral[4] : hovered ? ThemeColors.Neutral[7] : ThemeColors.Neutral[6]);
        Color on = ColorOf(!enabled ? ThemeColors.Neutral[6] : hovered ? ThemeColors.Primary[8] : ThemeColors.Primary[7]);
        Color trackColor = Lerp(off, on, t);
        Color edgeColor = Lerp(ColorOf(!enabled ? ThemeColors.Neutral[5] : ThemeColors.Neutral[8]), ColorOf(!enabled ? ThemeColors.Neutral[7] : ThemeColors.Primary[9]), t);
        IBrush knobBrush = !enabled ? ThemeColors.Neutral[9] : _pressed ? ThemeColors.Neutral[13] : ThemeColors.Neutral[15];

        {
            var edge = new Pen(_keyboardFocus && IsFocused ? ThemeColors.Primary[10] : new SolidColorBrush(edgeColor), _keyboardFocus && IsFocused ? 2 : 1);
            context.DrawRectangle(new SolidColorBrush(trackColor), edge, new Rect(0.5, 0.5, w - 1, h - 1), (h - 1) / 2, (h - 1) / 2);

            double knob = h - (KnobInset * 2);
            double travel = w - (KnobInset * 2) - knob;
            double knobX = KnobInset + (travel * t);
            context.DrawEllipse(knobBrush, null, new Point(knobX + (knob / 2), KnobInset + (knob / 2)), knob / 2, knob / 2);
        }
    }

    // =====================================================================
    // Input
    // =====================================================================

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsEnabledProperty)
        {
            _hovered = false;
            _pressed = false;
            Cursor = IsEnabled ? new Cursor(StandardCursorType.Hand) : new Cursor(StandardCursorType.Arrow);
            InvalidateVisual();
        }
    }

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        _hovered = true;
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hovered = false;
        _pressed = false;
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!IsEnabled || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        _pressed = true;
        _focusedByPointer = true;
        _keyboardFocus = false;
        Focus();
        _focusedByPointer = false;
        e.Pointer.Capture(this);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_pressed)
            return;

        _pressed = false;
        e.Pointer.Capture(null);
        InvalidateVisual();

        if (new Rect(Bounds.Size).Contains(e.GetPosition(this)))
            Flip();
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (IsEnabled && (e.Key == Key.Space || e.Key == Key.Enter))
        {
            _keyboardFocus = true;
            Flip();
            e.Handled = true;
        }
    }
}
