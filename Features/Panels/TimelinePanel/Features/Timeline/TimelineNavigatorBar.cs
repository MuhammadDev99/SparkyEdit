namespace SparkyEdit.TimelinePanel.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Core;
using System;

/// <summary>
/// Premiere-style horizontal navigator: a pill showing the visible part of the timeline with a round handle at each end.
/// Drag the pill to scroll, drag a handle to zoom (the opposite edge stays put), double-click it to fit the whole
/// timeline, click the empty track to jump there. Redraw it with <see cref="Control.InvalidateVisual"/> whenever the view changes.
/// </summary>
public sealed class TimelineNavigatorBar : Control
{
    private enum DragMode { None, Body, LeftHandle, RightHandle }

    private const double Pad = 1.0;

    private readonly TimelineViewState _state;
    private DragMode _drag = DragMode.None;
    private DragMode _hover = DragMode.None;
    private double _grabOffset;

    public TimelineNavigatorBar(TimelineViewState state)
    {
        _state = state;
        ClipToBounds = true;
    }

    // ---- geometry ----

    private readonly record struct Geo(double LeftCenter, double RightCenter, double Radius, double TrackWidth, double TotalFrames);

    private Geo GetGeo()
    {
        double d = Math.Max(2, Bounds.Height - 2 * Pad);
        double r = d / 2;
        double trackW = Math.Max(1, Bounds.Width - d);

        double vw = Math.Max(1, _state.ViewportWidth);
        double zoom = Math.Max(0.0001, _state.Zoom);
        double totalFrames = Math.Max(TimelineCommands.GetTotalFrames(_state), vw / zoom);
        double widthPx = totalFrames * zoom;

        double f0 = Math.Clamp(_state.ScrollOffsetX / widthPx, 0, 1);
        double f1 = Math.Clamp((_state.ScrollOffsetX + vw) / widthPx, 0, 1);
        return new Geo(r + f0 * trackW, r + f1 * trackW, r, trackW, totalFrames);
    }

    private DragMode HitTest(double x, Geo g)
    {
        double dl = Math.Abs(x - g.LeftCenter), dr = Math.Abs(x - g.RightCenter);
        double reach = g.Radius + 2;

        if (dl <= reach || dr <= reach)
        {
            if (dl <= reach && dr <= reach)
                return x >= (g.LeftCenter + g.RightCenter) / 2 ? DragMode.RightHandle : DragMode.LeftHandle;
            return dr <= reach ? DragMode.RightHandle : DragMode.LeftHandle;
        }

        return x > g.LeftCenter && x < g.RightCenter ? DragMode.Body : DragMode.None;
    }

    // ---- drawing ----

    public override void Render(DrawingContext context)
    {
        var g = GetGeo();
        double h = Bounds.Height;
        double d = g.Radius * 2;

        // Track (also makes the whole bar hit-testable)
        context.DrawRectangle(ThemeColors.Neutral[2], null, new RoundedRect(new Rect(0, Pad, Bounds.Width, d), g.Radius));

        // Body between the handles
        double bodyH = d * 0.55;
        var body = new Rect(g.LeftCenter, (h - bodyH) / 2, Math.Max(0, g.RightCenter - g.LeftCenter), bodyH);
        IBrush bodyBrush = _drag == DragMode.Body || (_drag == DragMode.None && _hover == DragMode.Body)
            ? ThemeColors.Neutral[8]
            : ThemeColors.Neutral[6];
        context.DrawRectangle(bodyBrush, null, body);

        // Round handles
        DrawHandle(context, g.LeftCenter, h / 2, g.Radius, DragMode.LeftHandle);
        DrawHandle(context, g.RightCenter, h / 2, g.Radius, DragMode.RightHandle);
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
        var props = e.GetCurrentPoint(this).Properties;
        if (!props.IsLeftButtonPressed)
            return;

        double x = e.GetPosition(this).X;
        var g = GetGeo();
        var hit = HitTest(x, g);

        if (e.ClickCount == 2 && hit != DragMode.None)
        {
            TimelineCommands.Instance.ZoomToFit();
            e.Handled = true;
            return;
        }

        if (hit == DragMode.None)
        {
            // Click on the empty track: centre the visible range on the click, then keep dragging it
            double half = (g.RightCenter - g.LeftCenter) / 2;
            ScrollThumbLeftTo(x - half, g);
            hit = DragMode.Body;
            g = GetGeo();
        }

        _drag = hit;
        _grabOffset = x - g.LeftCenter;
        e.Pointer.Capture(this);
        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        double x = e.GetPosition(this).X;

        if (_drag == DragMode.None)
        {
            var hover = HitTest(x, GetGeo());
            if (hover != _hover)
            {
                _hover = hover;
                Cursor = hover is DragMode.LeftHandle or DragMode.RightHandle
                    ? new Cursor(StandardCursorType.SizeWestEast)
                    : null;
                InvalidateVisual();
            }
            return;
        }

        var g = GetGeo();
        double vw = Math.Max(1, _state.ViewportWidth);
        double zoom = Math.Max(0.0001, _state.Zoom);
        double frameAtX = Math.Clamp((x - g.Radius) / g.TrackWidth, 0, 1) * g.TotalFrames;

        switch (_drag)
        {
            case DragMode.Body:
                ScrollThumbLeftTo(x - _grabOffset, g);
                break;

            case DragMode.RightHandle:
            {
                // Left edge stays: the new right edge decides how many frames fit the viewport
                double f0 = _state.ScrollOffsetX / zoom;
                double frames = Math.Max(1, frameAtX - f0);
                TimelineCommands.Instance.SetZoom((float)(vw / frames), 0f);
                break;
            }

            case DragMode.LeftHandle:
            {
                // Right edge stays
                double f1 = (_state.ScrollOffsetX + vw) / zoom;
                double frames = Math.Max(1, f1 - frameAtX);
                TimelineCommands.Instance.SetZoom((float)(vw / frames), (float)vw);
                break;
            }
        }

        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_drag == DragMode.None)
            return;

        _drag = DragMode.None;
        e.Pointer.Capture(null);
        _hover = HitTest(e.GetPosition(this).X, GetGeo());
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

    /// <summary>Scrolls so the left handle's centre ends up at <paramref name="leftCenterX"/>.</summary>
    private void ScrollThumbLeftTo(double leftCenterX, Geo g)
    {
        double zoom = Math.Max(0.0001, _state.Zoom);
        double widthPx = g.TotalFrames * zoom;
        double target = Math.Clamp((leftCenterX - g.Radius) / g.TrackWidth, 0, 1) * widthPx;
        TimelineCommands.Instance.ScrollHorizontal((float)(target - _state.ScrollOffsetX));
    }

    public void FitRange(double startFrame, double endFrame)
    {
        if (_state.ViewportWidth <= 0)
            return;
        double span = Math.Max(1.0, endFrame - startFrame);
        (float minZoom, float maxZoom) = TimelineCommands.GetZoomLimits(_state);
        _state.Zoom = Math.Clamp((float)(_state.ViewportWidth * 0.92 / span), minZoom, maxZoom);
        _state.ScrollOffsetX = Math.Clamp((float)(startFrame * _state.Zoom), 0f, TimelineCommands.GetMaxHorizontalScroll(_state));
        InvalidateVisual();
        TimelineContext.Instance.ActiveCanvas?.Invalidate();
    }

    public void ScrollToFrame(double frame)
    {
        _state.ScrollOffsetX = Math.Clamp((float)(frame * Math.Max(0.0001f, _state.Zoom)), 0f, TimelineCommands.GetMaxHorizontalScroll(_state));
        InvalidateVisual();
        TimelineContext.Instance.ActiveCanvas?.Invalidate();
    }
}
