namespace SparkyEdit.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using SparkyEdit.Themes;
using System;

/// <summary>
/// The range bar of the export window: a track for the whole timeline, the exported part filled in, and two round knobs (In and Out) that can be
/// dragged, nudged with Left / Right (Shift = about one second) or jumped by clicking the track. Only reports what the user changed
/// (<see cref="RangeChanged"/>); the window feeds it back with <see cref="Set"/> whenever the In / Out boxes change.
/// </summary>
internal sealed class RangeBar : Panel
{
    private const double Knob = 24;

    private readonly Grid _fillGrid = new() { ColumnDefinitions = new ColumnDefinitions("*,*,*") };
    private readonly Border _fill;
    private readonly Border _inKnob;
    private readonly Border _outKnob;
    private readonly TranslateTransform _inMove = new();
    private readonly TranslateTransform _outMove = new();
    private readonly int _bigStep;
    private readonly Func<int, string> _describe;

    private double _total = 1;
    private int _start;
    private int _end = 1;
    private Border? _dragging;

    /// <summary>The user moved a knob: the new In and Out frames.</summary>
    public event Action<int, int>? RangeChanged;

    public RangeBar(int bigStep, Func<int, string> describe)
    {
        _bigStep = Math.Max(1, bigStep);
        _describe = describe;
        Height = 36;
        Background = Brushes.Transparent; // the whole bar takes the click

        _fill = new Border { Background = ThemeColors.Primary[6] };
        Grid.SetColumn(_fill, 1);
        _fillGrid.Children.Add(_fill);
        var track = new Border
        {
            Height = 10,
            Margin = new Thickness(Knob / 2, 0),
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(5),
            Background = ThemeColors.Neutral[4],
            ClipToBounds = true,
            Child = _fillGrid,
            IsHitTestVisible = false,
        };

        _inKnob = MakeKnob(_inMove, isIn: true);
        _outKnob = MakeKnob(_outMove, isIn: false);
        Children.Add(track);
        Children.Add(_inKnob);
        Children.Add(_outKnob);

        PointerPressed += (_, e) =>
        {
            if (e.Handled || !IsEffectivelyEnabled || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                return;
            // a click on the track: the nearer knob jumps there and carries on as a drag
            int frame = FrameAt(e.GetPosition(this).X);
            bool isIn = Math.Abs(frame - _start) <= Math.Abs(frame - _end) && !(frame > _end);
            Border knob = isIn ? _inKnob : _outKnob;
            Move(isIn, frame);
            Begin(knob, e);
        };
        PropertyChanged += (_, e) =>
        {
            if (e.Property == InputElement.IsEnabledProperty)
                Opacity = IsEnabled ? 1.0 : 0.45;
        };
    }

    /// <summary>Shows a range (the window calls this whenever the In / Out boxes change). An invalid range keeps the knobs where they were, dimmed.</summary>
    public void Set(double total, int start, int end, bool valid)
    {
        _total = Math.Max(1, total);
        if (valid)
        {
            _start = Math.Clamp(start, 0, (int)_total);
            _end = Math.Clamp(end, _start + 1, Math.Max((int)_total, _start + 1));
        }
        _fill.IsVisible = valid;
        _inKnob.Opacity = _outKnob.Opacity = valid ? 1.0 : 0.4;
        Place();
    }

    private Border MakeKnob(TranslateTransform move, bool isIn)
    {
        var knob = new Border
        {
            Width = Knob,
            Height = Knob,
            CornerRadius = new CornerRadius(Knob / 2),
            Background = ThemeColors.OnStrong,
            BorderBrush = ThemeColors.Primary[6],
            BorderThickness = new Thickness(3.5),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.SizeWestEast),
            Focusable = true,
            RenderTransform = move,
            ZIndex = isIn ? 1 : 2,
            BoxShadow = new BoxShadows(new BoxShadow { OffsetX = 0, OffsetY = 1, Blur = 4, Color = Color.FromArgb(110, 0, 0, 0) }),
        };
        knob.PointerPressed += (_, e) =>
        {
            if (!IsEffectivelyEnabled || !e.GetCurrentPoint(knob).Properties.IsLeftButtonPressed)
                return;
            Begin(knob, e);
        };
        knob.PointerMoved += (_, e) =>
        {
            if (_dragging == knob)
                Move(isIn, FrameAt(e.GetPosition(this).X));
        };
        knob.PointerReleased += (_, e) =>
        {
            if (_dragging == knob)
            {
                _dragging = null;
                e.Pointer.Capture(null);
            }
        };
        knob.PointerCaptureLost += (_, _) => _dragging = null;
        knob.KeyDown += (_, e) =>
        {
            int dir = e.Key == Key.Left ? -1 : e.Key == Key.Right ? 1 : 0;
            if (dir == 0 || !IsEffectivelyEnabled)
                return;
            Move(isIn, (isIn ? _start : _end) + dir * (e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? _bigStep : 1));
            e.Handled = true;
        };
        return knob;
    }

    private void Begin(Border knob, PointerPressedEventArgs e)
    {
        knob.Focus();
        _dragging = knob;
        e.Pointer.Capture(knob);
        e.Handled = true;
    }

    private double TrackWidth => Math.Max(1, Bounds.Width - Knob);

    private int FrameAt(double x) => (int)Math.Round(Math.Clamp((x - Knob / 2) / TrackWidth, 0, 1) * _total);

    private void Move(bool isIn, int frame)
    {
        int start = _start, end = _end;
        if (isIn)
            start = Math.Clamp(frame, 0, end - 1);
        else
            end = Math.Clamp(frame, start + 1, Math.Max((int)_total, start + 1));
        if (start == _start && end == _end)
            return;
        _start = start;
        _end = end;
        Place();
        RangeChanged?.Invoke(_start, _end);
    }

    private void Place()
    {
        _fillGrid.ColumnDefinitions[0].Width = new GridLength(Math.Min(_start, _total), GridUnitType.Star);
        _fillGrid.ColumnDefinitions[1].Width = new GridLength(Math.Max(1, _end - _start), GridUnitType.Star);
        _fillGrid.ColumnDefinitions[2].Width = new GridLength(Math.Max(0, _total - _end), GridUnitType.Star);
        _inMove.X = _start / _total * TrackWidth;
        _outMove.X = _end / _total * TrackWidth;
        ToolTip.SetTip(_inKnob, "In  " + _describe(_start));
        ToolTip.SetTip(_outKnob, "Out  " + _describe(_end));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Size size = base.ArrangeOverride(finalSize);
        _inMove.X = _start / _total * Math.Max(1, size.Width - Knob);
        _outMove.X = _end / _total * Math.Max(1, size.Width - Knob);
        return size;
    }
}
