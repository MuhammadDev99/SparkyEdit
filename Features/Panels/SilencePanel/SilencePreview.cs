namespace SparkyEdit.SilencePanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using SparkyEdit.Themes;
using System;
using System.Collections.Generic;

/// <summary>
/// A strip that shows the selected clips one after the other as a level graph: what stays is grey, what the current settings would remove is red,
/// and the threshold is the amber line. It follows the sliders live.
/// Mouse wheel zooms in / out around the pointer, Shift + wheel or a drag pans, a double click shows everything again.
/// </summary>
internal sealed class SilencePreview : Control
{
    private const double MinDb = -80.0;

    private float[] _db = [];
    private bool[] _cut = [];
    private double _thresholdDb = -40.0;
    private bool _showThreshold = true;

    /// <summary>Fewest 10 ms windows the view can be zoomed in to.</summary>
    private const double MinViewWindows = 20.0;

    // The visible part of the graph, in windows (a window is 10 ms). _viewLen <= 0 means "everything".
    private double _viewStart;
    private double _viewLen;

    private bool _panning;
    private double _panAnchorX;
    private double _panAnchorStart;

    public SilencePreview()
    {
        Height = 92;
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Arrow);
        ToolTip.SetTip(this, "Scroll to zoom, Shift + scroll or drag to pan, double click to show everything");
    }

    private double ViewLen => _viewLen <= 0 ? _db.Length : Math.Min(_viewLen, _db.Length);

    private bool Zoomed => _db.Length > 0 && ViewLen < _db.Length - 1e-9;

    private void ClampView()
    {
        double total = _db.Length;
        double len = Math.Clamp(ViewLen, Math.Min(MinViewWindows, total), Math.Max(total, 1.0));
        _viewLen = len;
        _viewStart = Math.Clamp(_viewStart, 0.0, Math.Max(0.0, total - len));
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (_db.Length == 0 || e.Delta.Y == 0)
            return;

        // Handled either way, so the panel's scroll viewer does not scroll while the pointer is over the graph.
        e.Handled = true;

        double len = ViewLen;
        if ((e.KeyModifiers & KeyModifiers.Shift) != 0)
        {
            _viewStart += len * 0.15 * -Math.Sign(e.Delta.Y);
        }
        else
        {
            double width = Math.Max(1.0, Bounds.Width);
            double anchorX = e.GetPosition(this).X;
            double anchorW = _viewStart + (anchorX / width * len); // the window under the pointer stays under it
            double factor = e.Delta.Y > 0 ? 1 / 1.3 : 1.3;
            double newLen = Math.Clamp(len * factor, Math.Min(MinViewWindows, _db.Length), _db.Length);
            _viewLen = newLen;
            _viewStart = anchorW - (anchorX / width * newLen);
        }

        ClampView();
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_db.Length == 0 || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        if (e.ClickCount == 2)
        {
            _viewStart = 0;
            _viewLen = 0;
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (!Zoomed)
            return;
        _panning = true;
        _panAnchorX = e.GetPosition(this).X;
        _panAnchorStart = _viewStart;
        Cursor = new Cursor(StandardCursorType.SizeWestEast);
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_panning)
            return;
        double dw = (_panAnchorX - e.GetPosition(this).X) / Math.Max(1.0, Bounds.Width) * ViewLen;
        _viewStart = _panAnchorStart + dw;
        ClampView();
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_panning)
            return;
        _panning = false;
        Cursor = new Cursor(StandardCursorType.Arrow);
        e.Pointer.Capture(null);
    }

    /// <summary>One selected clip: its levels and, for every window, whether the settings would cut it.</summary>
    public sealed record Segment(float[] Db, bool[] Cut);

    public void Set(IReadOnlyList<Segment> segments, double thresholdDb, bool showThreshold = true)
    {
        int total = 0;
        foreach (Segment s in segments)
            total += s.Db.Length;

        var db = new float[total];
        var cut = new bool[total];
        int at = 0;
        foreach (Segment s in segments)
        {
            Array.Copy(s.Db, 0, db, at, s.Db.Length);
            Array.Copy(s.Cut, 0, cut, at, s.Cut.Length);
            at += s.Db.Length;
        }

        bool sameLength = db.Length == _db.Length;
        _db = db;
        _cut = cut;
        _thresholdDb = thresholdDb;
        _showThreshold = showThreshold;
        if (!sameLength)
        {
            // Different clips selected: show everything again. (Dragging a slider keeps the length, so the zoom stays.)
            _viewStart = 0;
            _viewLen = 0;
        }
        else
        {
            ClampView();
        }
        InvalidateVisual();
    }

    public override void Render(DrawingContext ctx)
    {
        double width = Bounds.Width;
        double height = Bounds.Height;
        ctx.DrawRectangle(ThemeColors.Neutral[1], null, new Rect(0, 0, width, height));

        double mid = height / 2.0;
        double half = (height / 2.0) - 3.0;

        int n = _db.Length;
        int columns = (int)Math.Floor(width);
        if (n > 0 && columns > 0)
        {
            IBrush keep = ThemeColors.Neutral[9];
            IBrush gone = ThemeColors.Danger[8];
            var keepPen = new Pen(keep, 1);
            var gonePen = new Pen(gone, 1);

            double viewStart = _viewStart;
            double viewLen = ViewLen;
            for (int x = 0; x < columns; x++)
            {
                long i0 = (long)Math.Floor(viewStart + ((double)x * viewLen / columns));
                long i1 = Math.Max(i0 + 1, (long)Math.Floor(viewStart + ((double)(x + 1) * viewLen / columns)));
                if (i0 >= n)
                    break;
                if (i1 > n)
                    i1 = n;

                float peak = (float)SilenceDetector.FloorDb;
                bool removed = false;
                for (long i = i0; i < i1; i++)
                {
                    if (_db[i] > peak)
                        peak = _db[i];
                    removed |= _cut[i];
                }

                double level = (Math.Clamp(peak, MinDb, 0.0) - MinDb) / -MinDb; // 0..1
                double h = Math.Max(1.0, level * half);
                double px = x + 0.5;
                ctx.DrawLine(removed ? gonePen : keepPen, new Point(px, mid - h), new Point(px, mid + h));
            }
        }

        if (_showThreshold)
        {
            double thr = (Math.Clamp(_thresholdDb, MinDb, 0.0) - MinDb) / -MinDb * half;
            var thrPen = new Pen(ThemeColors.Warning[8], 1);
            ctx.DrawLine(thrPen, new Point(0, mid - thr), new Point(width, mid - thr));
            ctx.DrawLine(thrPen, new Point(0, mid + thr), new Point(width, mid + thr));
        }

        if (Zoomed)
        {
            double seconds = ViewLen * SilenceDetector.WindowSeconds;
            string label = $"{n / ViewLen:0.#}x  ·  {_viewStart * SilenceDetector.WindowSeconds:0.00}-{(_viewStart + ViewLen) * SilenceDetector.WindowSeconds:0.00} s  ({seconds:0.00} s shown)";
            var text = new FormattedText(label, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, 10, ThemeColors.Neutral[12]);
            ctx.DrawRectangle(new SolidColorBrush(Color.FromArgb(170, 0, 0, 0)), null, new Rect(3, 2, text.Width + 8, text.Height + 2), 3, 3);
            ctx.DrawText(text, new Point(7, 3));
        }
    }
}
