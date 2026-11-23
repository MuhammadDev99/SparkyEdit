namespace SparkyEdit.EffectControlsPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using SparkyEdit.Themes;
using System;

/// <summary>Small flat icon button drawn with vector primitives (no font glyphs). Subclasses draw the icon.</summary>
internal abstract class IconButtonBase : Control
{
    private bool _hovered;
    private bool _pressed;
    private bool _active = true;

    public event Action? Click;

    protected IconButtonBase(string tooltip, double size = 20)
    {
        Width = size;
        Height = size;
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;
        Cursor = new Cursor(StandardCursorType.Hand);
        ToolTip.SetTip(this, tooltip);
    }

    /// <summary>false: drawn dim, no hover, ignores clicks.</summary>
    public bool IsActive
    {
        get => _active;
        set
        {
            if (_active == value)
                return;
            _active = value;
            _hovered = false;
            _pressed = false;
            Cursor = new Cursor(value ? StandardCursorType.Hand : StandardCursorType.Arrow);
            InvalidateVisual();
        }
    }

    protected bool Hovered => _active && _hovered;
    protected bool Pressed => _active && _pressed;

    public override void Render(DrawingContext context)
    {
        var rect = new Rect(0, 0, Bounds.Width, Bounds.Height);
        IBrush back = Pressed ? ThemeColors.Neutral[6] : Hovered ? ThemeColors.Neutral[5] : Brushes.Transparent;
        context.DrawRectangle(back, null, rect, 3, 3);
        DrawIcon(context, rect);
    }

    protected abstract void DrawIcon(DrawingContext context, Rect bounds);

    protected static StreamGeometry Polygon(params Point[] points)
    {
        var geometry = new StreamGeometry();
        using (StreamGeometryContext g = geometry.Open())
        {
            g.BeginFigure(points[0], true);
            for (int i = 1; i < points.Length; i++)
                g.LineTo(points[i]);
            g.EndFigure(true);
        }
        return geometry;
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
        if (!_active || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        _pressed = true;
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
            Click?.Invoke();
        e.Handled = true;
    }
}

/// <summary>Opens / closes the speed track under a parameter: a small axes-and-curve icon, blue while the track is open.</summary>
internal sealed class GraphToggleButton : IconButtonBase
{
    private readonly string _label;
    private bool _expanded;

    public GraphToggleButton(string label)
        : base("Show the speed graph of " + label)
    {
        _label = label;
    }

    public bool IsExpanded
    {
        get => _expanded;
        set
        {
            if (_expanded == value)
                return;
            _expanded = value;
            ToolTip.SetTip(this, (value ? "Hide" : "Show") + " the value graph of " + _label);
            InvalidateVisual();
        }
    }

    protected override void DrawIcon(DrawingContext context, Rect b)
    {
        IBrush brush = !IsActive ? ThemeColors.Neutral[6] : _expanded ? ThemeColors.Primary[8] : Hovered ? ThemeColors.Neutral[13] : ThemeColors.Neutral[9];
        var pen = new Pen(brush, 1.3, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);

        double cx = b.Width / 2;
        double cy = b.Height / 2;

        // axes
        context.DrawLine(pen, new Point(cx - 6, cy - 6), new Point(cx - 6, cy + 5.5));
        context.DrawLine(pen, new Point(cx - 6, cy + 5.5), new Point(cx + 6.5, cy + 5.5));

        // curve
        var curve = new StreamGeometry();
        using (StreamGeometryContext g = curve.Open())
        {
            g.BeginFigure(new Point(cx - 3.5, cy + 3), false);
            g.CubicBezierTo(new Point(cx + 0.5, cy + 3), new Point(cx - 0.5, cy - 4), new Point(cx + 4.5, cy - 3.5));
            g.EndFigure(false);
        }
        context.DrawGeometry(null, pen, curve);
    }
}

/// <summary>The animate switch of a parameter: a stopwatch. Lit = keyframing is on (the parameter may not have a key yet: turning it on sets none).</summary>
internal sealed class StopwatchButton : IconButtonBase
{
    private bool _animated;

    public StopwatchButton(string label)
        : base("Animate " + label + " (turn on to set keyframes)") { }

    public bool IsAnimated
    {
        get => _animated;
        set
        {
            if (_animated == value)
                return;
            _animated = value;
            InvalidateVisual();
        }
    }

    private bool _dormant;

    /// <summary>Keyframing is off but keys are still stored: the stopwatch shows a dim blue ring as a reminder.</summary>
    public bool HasDormantKeys
    {
        get => _dormant;
        set
        {
            if (_dormant == value)
                return;
            _dormant = value;
            InvalidateVisual();
        }
    }

    protected override void DrawIcon(DrawingContext context, Rect b)
    {
        IBrush brush = !IsActive ? ThemeColors.Neutral[6] : _animated ? ThemeColors.Primary[8] : Hovered ? ThemeColors.Neutral[13] : _dormant ? ThemeColors.Primary[5] : ThemeColors.Neutral[9];
        var pen = new Pen(brush, 1.4, lineCap: PenLineCap.Round);

        double cx = b.Width / 2;
        double cy = (b.Height / 2) + 1;
        double r = 5.2;

        context.DrawEllipse(_animated && IsActive ? new SolidColorBrush(Color.FromArgb(60, 0x4c, 0xa3, 0xff)) : null, pen, new Point(cx, cy), r, r);
        context.DrawLine(pen, new Point(cx - 1.6, cy - r - 1.8), new Point(cx + 1.6, cy - r - 1.8)); // crown
        context.DrawLine(pen, new Point(cx, cy), new Point(cx + 2.2, cy - 2.6)); // hand
    }
}

/// <summary>The keyframe diamond: filled = a key sits at the playhead, hollow = there is none (a click adds one).</summary>
internal sealed class KeyframeDiamondButton : IconButtonBase
{
    private bool _animated;
    private bool _keyHere;

    public KeyframeDiamondButton(string label)
        : base("Add / remove a keyframe for " + label + " at the playhead") { }

    public void SetState(bool animated, bool keyHere)
    {
        if (_animated == animated && _keyHere == keyHere)
            return;
        _animated = animated;
        _keyHere = keyHere;
        InvalidateVisual();
    }

    protected override void DrawIcon(DrawingContext context, Rect b)
    {
        double cx = b.Width / 2;
        double cy = b.Height / 2;
        double r = 5.2;
        StreamGeometry diamond = Polygon(new Point(cx, cy - r), new Point(cx + r, cy), new Point(cx, cy + r), new Point(cx - r, cy));

        if (!IsActive)
        {
            context.DrawGeometry(null, new Pen(ThemeColors.Neutral[6], 1.2), diamond);
            return;
        }

        if (_keyHere)
        {
            context.DrawGeometry(Hovered ? ThemeColors.Primary[9] : ThemeColors.Primary[8], new Pen(ThemeColors.Primary[10], 1.0), diamond);
            return;
        }

        IBrush edge = _animated ? ThemeColors.Primary[8] : Hovered ? ThemeColors.Neutral[12] : ThemeColors.Neutral[8];
        context.DrawGeometry(null, new Pen(edge, 1.3), diamond);
    }
}

/// <summary>Jump to the previous / next keyframe of the parameter.</summary>
internal sealed class KeyNavButton : IconButtonBase
{
    private readonly bool _forward;

    public KeyNavButton(bool forward)
        : base(forward ? "Next keyframe" : "Previous keyframe") => _forward = forward;

    protected override void DrawIcon(DrawingContext context, Rect b)
    {
        IBrush brush = !IsActive ? ThemeColors.Neutral[5] : Hovered ? ThemeColors.Neutral[15] : ThemeColors.Neutral[11];
        double cx = b.Width / 2;
        double cy = b.Height / 2;
        double h = 4.2;
        double w = 3.2;
        StreamGeometry tri = _forward
            ? Polygon(new Point(cx - w, cy - h), new Point(cx + w, cy), new Point(cx - w, cy + h))
            : Polygon(new Point(cx + w, cy - h), new Point(cx - w, cy), new Point(cx + w, cy + h));
        context.DrawGeometry(brush, null, tri);
    }
}

/// <summary>Removes an effect of the Effects panel from the clip: a trash bin that turns red under the pointer. Hidden / not created for built-in effects (they are on every clip and cannot be removed).</summary>
internal sealed class MoveIconButton : IconButtonBase
{
    private readonly bool _up;

    public MoveIconButton(string tooltip, bool up)
        : base(tooltip, 18)
    {
        _up = up;
    }

    protected override void DrawIcon(DrawingContext context, Rect b)
    {
        IBrush brush = !IsActive ? ThemeColors.Neutral[5] : Hovered ? ThemeColors.Neutral[14] : ThemeColors.Neutral[10];
        double cx = b.Width / 2, cy = b.Height / 2, w = 4.5, h = 2.8;
        double dir = _up ? -1 : 1;
        var pen = new Pen(brush, 1.6, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        context.DrawLine(pen, new Point(cx - w, cy - (dir * h * 0.5)), new Point(cx, cy + (dir * h * 0.5)));
        context.DrawLine(pen, new Point(cx, cy + (dir * h * 0.5)), new Point(cx + w, cy - (dir * h * 0.5)));
    }
}

internal sealed class RemoveIconButton : IconButtonBase
{
    public RemoveIconButton(string tooltip)
        : base(tooltip)
    {
    }

    protected override void DrawIcon(DrawingContext context, Rect b)
    {
        IBrush brush = !IsActive ? ThemeColors.Neutral[5] : Hovered ? ThemeColors.Danger[10] : ThemeColors.Neutral[10];
        global::SparkyEdit.Helpers.VectorIcons.DrawTrash(context, new Point(b.Width / 2, b.Height / 2), brush);
    }
}

/// <summary>
/// Reset to default: a circular arrow. While Shift is held over it, it turns into a red trash bin and a click deletes the keyframes
/// instead (<see cref="DeleteMode"/>). Reset and delete can each be unavailable on their own (<see cref="CanReset"/>, <see cref="CanDelete"/>).
/// </summary>
internal sealed class ResetIconButton : IconButtonBase
{
    private readonly string _resetTip;
    private readonly string _deleteTip;
    private bool _shift;
    private bool _canReset = true;
    private bool _canDelete;
    private TopLevel? _top;

    public ResetIconButton(string resetTip, string deleteTip)
        : base(resetTip)
    {
        _resetTip = resetTip;
        _deleteTip = deleteTip;
    }

    /// <summary>Shift is held (while the pointer is over the button, or at the moment of the press): the button deletes keyframes.</summary>
    public bool DeleteMode => _shift;

    public bool CanReset
    {
        get => _canReset;
        set
        {
            _canReset = value;
            Refresh();
        }
    }

    public bool CanDelete
    {
        get => _canDelete;
        set
        {
            _canDelete = value;
            Refresh();
        }
    }

    private void SetShift(bool shift)
    {
        if (_shift == shift)
            return;
        _shift = shift;
        ToolTip.SetTip(this, shift ? _deleteTip : _resetTip);
        Refresh();
    }

    private void Refresh()
    {
        IsActive = _shift ? _canDelete : _canReset;
        InvalidateVisual();
    }

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        SetShift(e.KeyModifiers.HasFlag(KeyModifiers.Shift));
        base.OnPointerEntered(e);
        Listen(true);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        Listen(false);
        base.OnPointerExited(e);
        SetShift(false);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        SetShift(e.KeyModifiers.HasFlag(KeyModifiers.Shift));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        SetShift(e.KeyModifiers.HasFlag(KeyModifiers.Shift)); // the click acts on what the button looked like when it was pressed
        base.OnPointerPressed(e);
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        Listen(false);
        base.OnDetachedFromVisualTree(e);
    }

    // Pressing / releasing Shift while the pointer rests on the button sends no pointer event, so the keys are watched while it is hovered
    private void Listen(bool on)
    {
        if (on && _top == null)
        {
            _top = TopLevel.GetTopLevel(this);
            _top?.AddHandler(KeyDownEvent, OnKey, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
            _top?.AddHandler(KeyUpEvent, OnKey, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        }
        else if (!on && _top != null)
        {
            _top.RemoveHandler(KeyDownEvent, OnKey);
            _top.RemoveHandler(KeyUpEvent, OnKey);
            _top = null;
        }
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.LeftShift or Key.RightShift)
            SetShift(e.RoutedEvent == KeyDownEvent);
    }

    protected override void DrawIcon(DrawingContext context, Rect b)
    {
        double cx = b.Width / 2;
        double cy = b.Height / 2;

        if (_shift)
        {
            IBrush red = !IsActive ? ThemeColors.Danger[3] : Hovered ? ThemeColors.Danger[10] : ThemeColors.Danger[8];
            global::SparkyEdit.Helpers.VectorIcons.DrawTrash(context, new Point(cx, cy), red);
            return;
        }

        IBrush brush = !IsActive ? ThemeColors.Neutral[5] : Hovered ? ThemeColors.Neutral[15] : ThemeColors.Neutral[10];
        var pen = new Pen(brush, 1.3, lineCap: PenLineCap.Round);
        double r = 4.6;

        // Three quarters of a circle, opening at the top right, plus an arrow head
        var arc = new StreamGeometry();
        using (StreamGeometryContext g = arc.Open())
        {
            g.BeginFigure(new Point(cx + (r * 0.71), cy - (r * 0.71)), false);
            g.ArcTo(new Point(cx + (r * 0.71), cy + (r * 0.71)), new Size(r, r), 0, true, SweepDirection.CounterClockwise);
            g.EndFigure(false);
        }
        context.DrawGeometry(null, pen, arc);
        // Arrow head on the open end, pointing clockwise into the gap (tangent (0.71, 0.71), normal (0.71, -0.71))
        var p = new Point(cx + (r * 0.71), cy - (r * 0.71));
        context.DrawGeometry(
            brush,
            null,
            Polygon(
                new Point(p.X + (0.71 * 2.9), p.Y + (0.71 * 2.9)),
                new Point(p.X + (0.71 * 2.4), p.Y - (0.71 * 2.4)),
                new Point(p.X - (0.71 * 2.4), p.Y + (0.71 * 2.4))
            )
        );
    }
}
