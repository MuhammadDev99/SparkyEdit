namespace SparkyEdit.TimelinePanel.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using SparkyEdit.Themes;
using System;

/// <summary>
/// Vertical twin of <see cref="TimelineNavigatorBar"/>: a pill showing the visible part of the track stack with a round
/// handle at each end. Drag the pill to scroll, drag a handle to change the height of ALL tracks (the opposite edge
/// stays put; heights stay within Config.Min/MaxTrackHeight, relative sizes are kept), double-click to fit every
/// track into the view, click the empty track to jump there.
/// </summary>
public sealed class TimelineVerticalNavigatorBar : Control
{
    private enum DragMode { None, Body, TopHandle, BottomHandle }

    private const double Pad = 1.0;

    private readonly TimelineViewState _state;
    private readonly Action _heightsChanged;

    private DragMode _drag = DragMode.None;
    private DragMode _hover = DragMode.None;
    private double _grabOffset;

    // Snapshot taken when a handle drag starts: heights are always rescaled from these, never compounded.
    private double[]? _startHeights;
    private double _startTotal;

    /// <param name="heightsChanged">Called after track heights changed (headers re-read their height, canvas redraws).</param>
    public TimelineVerticalNavigatorBar(TimelineViewState state, Action heightsChanged)
    {
        _state = state;
        _heightsChanged = heightsChanged;
        ClipToBounds = true;
    }

    // ---- geometry ----

    private readonly record struct Geo(double TopCenter, double BottomCenter, double Radius, double TrackHeight, double TotalUnits);

    private double CurrentTotal()
    {
        double t = 0;
        for (int i = 0; i < _state.Tracks.Count; i++)
            t += _state.Tracks[i].Height;
        return t;
    }

    private double VisibleHeight => Math.Max(1, _state.ViewportHeight - TimelineLayout.RulerHeightLogical);

    /// <summary>Scale of the current heights relative to the drag snapshot (1 when not resizing).</summary>
    private double Scale => _startHeights != null && _startTotal > 0 ? CurrentTotal() / _startTotal : 1.0;

    private Geo GetGeo()
    {
        double d = Math.Max(2, Bounds.Width - 2 * Pad);
        double r = d / 2;
        double trackH = Math.Max(1, Bounds.Height - d);

        double v = VisibleHeight;
        double k = Math.Max(0.0001, Scale);
        double units = Math.Max((_startHeights != null ? _startTotal : CurrentTotal()) + TimelineLayout.TopPaddingLogical, v);

        double f0 = Math.Clamp(_state.ScrollOffsetY / k / units, 0, 1);
        double f1 = Math.Clamp((_state.ScrollOffsetY + v) / k / units, 0, 1);
        return new Geo(r + f0 * trackH, r + f1 * trackH, r, trackH, units);
    }

    private DragMode HitTest(double y, Geo g)
    {
        double dt = Math.Abs(y - g.TopCenter), db = Math.Abs(y - g.BottomCenter);
        double reach = g.Radius + 2;

        if (dt <= reach || db <= reach)
        {
            if (dt <= reach && db <= reach)
                return y >= (g.TopCenter + g.BottomCenter) / 2 ? DragMode.BottomHandle : DragMode.TopHandle;
            return db <= reach ? DragMode.BottomHandle : DragMode.TopHandle;
        }

        return y > g.TopCenter && y < g.BottomCenter ? DragMode.Body : DragMode.None;
    }

    // ---- drawing ----

    public override void Render(DrawingContext context)
    {
        var g = GetGeo();
        double w = Bounds.Width;
        double d = g.Radius * 2;

        context.DrawRectangle(ThemeColors.Neutral[2], null, new RoundedRect(new Rect(Pad, 0, d, Bounds.Height), g.Radius));

        double bodyW = d * 0.55;
        var body = new Rect((w - bodyW) / 2, g.TopCenter, bodyW, Math.Max(0, g.BottomCenter - g.TopCenter));
        IBrush bodyBrush = _drag == DragMode.Body || (_drag == DragMode.None && _hover == DragMode.Body)
            ? ThemeColors.Neutral[8]
            : ThemeColors.Neutral[6];
        context.DrawRectangle(bodyBrush, null, body);

        DrawHandle(context, w / 2, g.TopCenter, g.Radius, DragMode.TopHandle);
        DrawHandle(context, w / 2, g.BottomCenter, g.Radius, DragMode.BottomHandle);
    }

    private void DrawHandle(DrawingContext context, double cx, double cy, double r, DragMode which)
    {
        bool lit = _drag == which || (_drag == DragMode.None && _hover == which);
        context.DrawEllipse(lit ? ThemeColors.Neutral[13] : ThemeColors.Neutral[9], null, new Point(cx, cy), r - 0.5, r - 0.5);
    }

    // ---- input ----

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        double y = e.GetPosition(this).Y;
        var g = GetGeo();
        var hit = HitTest(y, g);

        if (e.ClickCount == 2 && hit != DragMode.None)
        {
            FitAllTracks();
            e.Handled = true;
            return;
        }

        if (hit == DragMode.None)
        {
            // Click on the empty track: centre the visible range on the click, then keep dragging it
            ScrollThumbTopTo(y - (g.BottomCenter - g.TopCenter) / 2, g);
            hit = DragMode.Body;
            g = GetGeo();
        }

        _drag = hit;
        _grabOffset = y - g.TopCenter;

        if (hit is DragMode.TopHandle or DragMode.BottomHandle)
        {
            _startHeights = new double[_state.Tracks.Count];
            for (int i = 0; i < _startHeights.Length; i++)
                _startHeights[i] = _state.Tracks[i].Height;
            _startTotal = Math.Max(1, CurrentTotal());
        }

        e.Pointer.Capture(this);
        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        double y = e.GetPosition(this).Y;

        if (_drag == DragMode.None)
        {
            var hover = HitTest(y, GetGeo());
            if (hover != _hover)
            {
                _hover = hover;
                Cursor = hover is DragMode.TopHandle or DragMode.BottomHandle
                    ? new Cursor(StandardCursorType.SizeNorthSouth)
                    : null;
                InvalidateVisual();
            }
            return;
        }

        var g = GetGeo();

        switch (_drag)
        {
            case DragMode.Body:
                ScrollThumbTopTo(y - _grabOffset, g);
                break;

            case DragMode.BottomHandle:
            case DragMode.TopHandle:
                ResizeFromHandle(y, g, bottom: _drag == DragMode.BottomHandle);
                break;
        }

        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_drag == DragMode.None)
            return;

        _drag = DragMode.None;
        _startHeights = null;
        e.Pointer.Capture(null);
        _hover = HitTest(e.GetPosition(this).Y, GetGeo());
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_drag != DragMode.None || _hover == DragMode.None)
            return;

        _hover = DragMode.None;
        Cursor = null;
        InvalidateVisual();
    }

    // ---- actions ----

    private void ScrollThumbTopTo(double topCenterY, Geo g)
    {
        double target = Math.Clamp((topCenterY - g.Radius) / g.TrackHeight, 0, 1) * g.TotalUnits;
        TimelineCommands.Instance.ScrollVertical((float)(target - _state.ScrollOffsetY));
    }

    /// <summary>
    /// Rescales every track from the drag snapshot so the visible range matches the handle position.
    /// The edge opposite to the dragged handle stays at the same place on screen.
    /// </summary>
    private void ResizeFromHandle(double y, Geo g, bool bottom)
    {
        if (_startHeights == null)
            return;

        double v = VisibleHeight;
        double k = Math.Max(0.0001, Scale);
        double yu = Math.Clamp((y - g.Radius) / g.TrackHeight, 0, 1) * g.TotalUnits; // handle position in snapshot units

        double y0u = _state.ScrollOffsetY / k;      // visible range in snapshot units
        double y1u = (_state.ScrollOffsetY + v) / k;

        double span = bottom ? yu - y0u : y1u - yu;
        double newScale = v / Math.Max(1, span);

        ApplyScale(newScale);

        double k2 = Scale;
        double scroll = bottom ? y0u * k2 : y1u * k2 - v;
        SetScroll(scroll);
        _heightsChanged();
    }

    /// <summary>Double-click: scale all tracks so that they all fit the view (within the height limits).</summary>
    public void FitAllTracks()
    {
        double total = Math.Max(1, CurrentTotal());
        double[] snapshot = new double[_state.Tracks.Count];
        for (int i = 0; i < snapshot.Length; i++)
            snapshot[i] = _state.Tracks[i].Height;

        double scale = Math.Max(1, VisibleHeight - TimelineLayout.TopPaddingLogical) / total;
        for (int i = 0; i < snapshot.Length; i++)
            _state.Tracks[i].Height = Math.Clamp(snapshot[i] * scale, Config.MinTrackHeight, Config.MaxTrackHeight);

        SetScroll(0);
        _heightsChanged();
        InvalidateVisual();
    }

    public void ScrollTo(double scroll)
    {
        SetScroll(scroll);
        InvalidateVisual();
    }

    private void ApplyScale(double scale)
    {
        for (int i = 0; i < _startHeights!.Length && i < _state.Tracks.Count; i++)
            _state.Tracks[i].Height = Math.Clamp(_startHeights[i] * scale, Config.MinTrackHeight, Config.MaxTrackHeight);
    }

    private void SetScroll(double scroll)
    {
        double max = Math.Max(0, CurrentTotal() + TimelineLayout.TopPaddingLogical - VisibleHeight);
        _state.ScrollOffsetY = (float)Math.Clamp(scroll, 0, max);
        TimelineCommands.OnVerticalScrollChanged?.Invoke(_state.ScrollOffsetY);
        TimelineContext.Instance.ActiveCanvas?.Invalidate();
    }
}
