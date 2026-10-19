namespace SparkyEdit.EffectControlsPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using SparkyEdit.Helpers;
using SparkyEdit.Themes;
using System;
using System.Globalization;

/// <summary>
/// An on / off / mixed control of the Effect Controls panel, drawn with vector primitives like the other icon buttons. Same behaviour as
/// <see cref="SparkyToggle"/>: a click or Space / Enter flips it (Off -> On, On -> Off, Mixed -> On), Mixed can only be set from code,
/// <see cref="StateChanged"/> fires after every change, keyboard focus draws a ring, disabled = flat greys and no response.
/// Subclasses only draw: each kind of switch in the panel has its own look (see <see cref="FxStateButton"/>,
/// <see cref="PowerStateButton"/>, <see cref="CheckStateButton"/>).
/// </summary>
internal abstract class StateButtonBase : Control
{
    private ToggleState _state;
    private bool _hovered;
    private bool _pressed;
    private bool _keyboardFocus;
    private bool _focusedByPointer;

    public event Action<ToggleState>? StateChanged;

    protected StateButtonBase(double width, double height, ToggleState state)
    {
        _state = state;
        Width = width;
        Height = height;
        Focusable = true;
        FocusAdorner = null; // drawn by the button itself
        Cursor = new Cursor(StandardCursorType.Hand);
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;

        // Focus ring only when focus did not come from a click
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
            InvalidateVisual();
            StateChanged?.Invoke(_state);
        }
    }

    public void Flip()
    {
        if (IsEnabled)
            State = _state == ToggleState.On ? ToggleState.Off : ToggleState.On;
    }

    protected bool Hovered => IsEnabled && _hovered;
    protected bool Pressed => IsEnabled && _pressed;
    protected bool FocusRing => IsEnabled && _keyboardFocus && IsFocused;

    public sealed override void Render(DrawingContext context)
    {
        var rect = new Rect(0, 0, Bounds.Width, Bounds.Height);
        context.DrawRectangle(Brushes.Transparent, null, rect); // the whole button is clickable
        DrawState(context, rect, _state);
        if (FocusRing)
            context.DrawRectangle(null, new Pen(ThemeColors.Primary[10], 1.5), rect.Deflate(0.75), 4, 4);
    }

    protected abstract void DrawState(DrawingContext context, Rect bounds, ToggleState state);

    // ---- input ----

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsEnabledProperty)
        {
            _hovered = false;
            _pressed = false;
            Cursor = new Cursor(IsEnabled ? StandardCursorType.Hand : StandardCursorType.Arrow);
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

/// <summary>
/// The master switch in the panel header: an italic "fx" badge. On = filled accent badge; Off = outlined, grey, struck through;
/// Mixed (the selected clips disagree) = dashed accent outline.
/// </summary>
internal sealed class FxStateButton : StateButtonBase
{
    public FxStateButton(ToggleState state = ToggleState.On)
        : base(28, 20, state) { }

    protected override void DrawState(DrawingContext context, Rect b, ToggleState state)
    {
        bool enabled = IsEnabled;
        var badge = new Rect(0.5, 1.5, b.Width - 1, b.Height - 3);

        IBrush? fill = null;
        IBrush text;
        Pen? edge = null;
        switch (state)
        {
            case ToggleState.On:
                fill = !enabled ? ThemeColors.Neutral[6] : Pressed ? ThemeColors.Primary[9] : Hovered ? ThemeColors.Primary[8] : ThemeColors.Primary[7];
                text = !enabled ? ThemeColors.Neutral[10] : ThemeColors.Neutral[15];
                break;

            case ToggleState.Mixed:
                edge = new Pen(!enabled ? ThemeColors.Neutral[6] : ThemeColors.Primary[9], 1.2, new DashStyle([2, 2], 0));
                fill = Hovered ? ThemeColors.Neutral[4] : null;
                text = !enabled ? ThemeColors.Neutral[7] : ThemeColors.Primary[10];
                break;

            default:
                edge = new Pen(!enabled ? ThemeColors.Neutral[4] : Hovered ? ThemeColors.Neutral[9] : ThemeColors.Neutral[6], 1);
                fill = Hovered ? ThemeColors.Neutral[4] : null;
                text = !enabled ? ThemeColors.Neutral[6] : ThemeColors.Neutral[9];
                break;
        }

        context.DrawRectangle(fill, edge, badge, 4, 4);

        var label = new FormattedText(
            "fx",
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface(FontFamily.Default, FontStyle.Italic, FontWeight.SemiBold),
            11.5,
            text
        );
        var at = new Point((b.Width - label.Width) / 2, ((b.Height - label.Height) / 2) - 0.5);
        context.DrawText(label, at);

        // Off: a slash through the badge, so "off" does not rely on colour alone
        if (state == ToggleState.Off)
            context.DrawLine(new Pen(text, 1.2, lineCap: PenLineCap.Round), new Point(b.Width - 6, 4.5), new Point(6, b.Height - 4.5));
    }
}

/// <summary>
/// The switch of one effect (section header): a power icon. On = accent; Off = grey; Mixed = accent with a dashed ring.
/// A soft square shows on hover, like the other icon buttons.
/// </summary>
internal sealed class PowerStateButton : StateButtonBase
{
    public PowerStateButton(ToggleState state = ToggleState.On)
        : base(22, 22, state) { }

    protected override void DrawState(DrawingContext context, Rect b, ToggleState state)
    {
        bool enabled = IsEnabled;
        IBrush back = Pressed ? ThemeColors.Neutral[6] : Hovered ? ThemeColors.Neutral[5] : Brushes.Transparent;
        context.DrawRectangle(back, null, b, 3, 3);

        IBrush brush = state switch
        {
            ToggleState.Off => !enabled ? ThemeColors.Neutral[5] : Hovered ? ThemeColors.Neutral[12] : ThemeColors.Neutral[8],
            _ => !enabled ? ThemeColors.Neutral[7] : Hovered ? ThemeColors.Primary[10] : ThemeColors.Primary[9],
        };
        IDashStyle? dash = state == ToggleState.Mixed ? new DashStyle([1.6, 1.6], 0) : null;
        var ring = new Pen(brush, 1.5, dash, PenLineCap.Round);
        var stem = new Pen(brush, 1.7, lineCap: PenLineCap.Round);

        double cx = b.Width / 2;
        double cy = (b.Height / 2) + 0.5;
        double r = 5.4;

        // Almost a full circle, open at the top
        var arc = new StreamGeometry();
        using (StreamGeometryContext g = arc.Open())
        {
            g.BeginFigure(new Point(cx + (r * 0.643), cy - (r * 0.766)), false);
            g.ArcTo(new Point(cx - (r * 0.643), cy - (r * 0.766)), new Size(r, r), 0, true, SweepDirection.Clockwise);
            g.EndFigure(false);
        }
        context.DrawGeometry(null, ring, arc);
        context.DrawLine(stem, new Point(cx, cy - r - 1.2), new Point(cx, cy - 1));
    }
}

/// <summary>A Bool parameter: a checkbox. On = accent box with a tick; Off = empty box; Mixed = accent box with a dash.</summary>
internal sealed class CheckStateButton : StateButtonBase
{
    private const double Box = 14;

    public CheckStateButton(ToggleState state = ToggleState.Off)
        : base(18, 18, state) { }

    protected override void DrawState(DrawingContext context, Rect b, ToggleState state)
    {
        bool enabled = IsEnabled;
        var box = new Rect((b.Width - Box) / 2, (b.Height - Box) / 2, Box, Box).Deflate(0.5);

        IBrush fill;
        IBrush edge;
        if (state == ToggleState.Off)
        {
            fill = !enabled ? ThemeColors.Neutral[2] : Pressed ? ThemeColors.Neutral[5] : Hovered ? ThemeColors.Neutral[4] : ThemeColors.Neutral[3];
            edge = !enabled ? ThemeColors.Neutral[5] : Hovered ? ThemeColors.Neutral[10] : ThemeColors.Neutral[8];
        }
        else
        {
            fill = !enabled ? ThemeColors.Neutral[6] : Pressed ? ThemeColors.Primary[9] : Hovered ? ThemeColors.Primary[8] : ThemeColors.Primary[7];
            edge = !enabled ? ThemeColors.Neutral[7] : ThemeColors.Primary[9];
        }
        context.DrawRectangle(fill, new Pen(edge, 1), box, 3, 3);

        IBrush mark = !enabled ? ThemeColors.Neutral[10] : ThemeColors.Neutral[15];
        double x = box.X;
        double y = box.Y;
        if (state == ToggleState.On)
        {
            var tick = new StreamGeometry();
            using (StreamGeometryContext g = tick.Open())
            {
                g.BeginFigure(new Point(x + 3.2, y + 6.6), false);
                g.LineTo(new Point(x + 5.6, y + 9.0));
                g.LineTo(new Point(x + 10.2, y + 4.2));
                g.EndFigure(false);
            }
            context.DrawGeometry(null, new Pen(mark, 1.8, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), tick);
        }
        else if (state == ToggleState.Mixed)
        {
            context.DrawLine(new Pen(mark, 1.8, lineCap: PenLineCap.Round), new Point(x + 3.4, y + 6.5), new Point(x + 9.6, y + 6.5));
        }
    }
}
