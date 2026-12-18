namespace SparkyEdit.TransitionControlsPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using SparkyEdit.Themes;
using System;

/// <summary>
/// A horizontal slider: track, filled part, a tick at the default value, a round thumb. Press or drag anywhere on it; nothing is written while it is dragged:
/// it reports ScrubStarted / Scrubbed / ScrubEnded (commit = true on release, false on Esc), the same contract as the number fields, so the panel treats both alike
/// (live preview while dragging, one undo step on release). With a step the value snaps to it.
/// </summary>
internal sealed class TransitionSliderField : Control
{
    private const double Pad = 8;

    private readonly double _min;
    private readonly double _max;
    private readonly double _step;
    private readonly double _default;

    private double _value;
    private bool _mixed;
    private bool _hovered;
    private bool _dragging;
    private double _valueAtPress;
    private IPointer? _pointer;

    public event Action? ScrubStarted;
    public event Action<double>? Scrubbed;

    /// <summary>true = commit the last value, false = Esc (the value goes back).</summary>
    public event Action<bool>? ScrubEnded;

    public TransitionSliderField(double min, double max, double step, double defaultValue)
    {
        _min = Math.Min(min, max);
        _max = Math.Max(min, max);
        _step = step;
        _default = defaultValue;
        _value = defaultValue;

        Height = 22;
        MinWidth = 60;
        Focusable = true;
        FocusAdorner = null;
        Cursor = new Cursor(StandardCursorType.Hand);
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Center;
    }

    public bool IsDragging => _dragging;

    /// <summary>Shows a value from the model. Ignored while the thumb is being dragged.</summary>
    public void SetValue(double value, bool mixed)
    {
        if (_dragging)
            return;
        if (_value == value && _mixed == mixed)
            return;
        _value = value;
        _mixed = mixed;
        InvalidateVisual();
    }

    private double Ratio(double v) => _max > _min ? Math.Clamp((v - _min) / (_max - _min), 0.0, 1.0) : 0.0;

    public override void Render(DrawingContext context)
    {
        double w = Bounds.Width;
        double h = Bounds.Height;
        context.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h)); // the whole control takes the pointer

        double left = Pad;
        double right = Math.Max(Pad, w - Pad);
        double span = right - left;
        double cy = h / 2;
        const double trackH = 4;

        var track = new Rect(left, cy - (trackH / 2), span, trackH);
        context.DrawRectangle(ThemeColors.Neutral[5], null, track, 2, 2);

        double x = left + (Ratio(_value) * span);
        if (!_mixed && x > left)
            context.DrawRectangle(ThemeColors.Primary[7], null, new Rect(left, cy - (trackH / 2), x - left, trackH), 2, 2);

        // The look's default value: a small tick under the track
        double dx = left + (Ratio(_default) * span);
        context.DrawLine(new Pen(ThemeColors.Neutral[9], 1), new Point(dx, cy + 5), new Point(dx, cy + 8));

        IBrush thumb = _mixed ? ThemeColors.Neutral[8] : _dragging ? ThemeColors.Primary[9] : _hovered ? ThemeColors.Primary[8] : ThemeColors.Neutral[14];
        context.DrawEllipse(thumb, new Pen(ThemeColors.Neutral[2], 1.5), new Point(x, cy), 6.5, 6.5);
    }

    private void SetFromX(double px)
    {
        double span = Math.Max(1.0, Bounds.Width - (2 * Pad));
        double v = _min + (Math.Clamp((px - Pad) / span, 0.0, 1.0) * (_max - _min));
        if (_step > 0)
            v = Math.Clamp(_min + (Math.Round((v - _min) / _step) * _step), _min, _max);
        if (v == _value && !_mixed)
            return;
        _value = v;
        _mixed = false;
        InvalidateVisual();
        Scrubbed?.Invoke(v);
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
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!IsEffectivelyEnabled || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        _pointer = e.Pointer;
        e.Pointer.Capture(this);
        Focus();
        _dragging = true;
        _valueAtPress = _value;
        ScrubStarted?.Invoke();
        SetFromX(e.GetPosition(this).X);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_dragging)
            SetFromX(e.GetPosition(this).X);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_dragging)
            return;
        _dragging = false;
        _pointer?.Capture(null);
        _pointer = null;
        InvalidateVisual();
        ScrubEnded?.Invoke(true);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (!_dragging)
            return;
        _dragging = false; // the window lost the pointer mid-drag: what is shown is what was dragged
        _pointer = null;
        InvalidateVisual();
        ScrubEnded?.Invoke(true);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape && _dragging)
        {
            _dragging = false;
            _value = _valueAtPress;
            _pointer?.Capture(null);
            _pointer = null;
            InvalidateVisual();
            ScrubEnded?.Invoke(false);
            e.Handled = true;
        }
    }
}
