namespace SparkyEdit.SceneViewerPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.Themes;
using System;
using System.Collections.Generic;
using System.Globalization;

/// <summary>
/// The shadow resolution graph, the same graph as the speed curve of the keyframes (<c>SpeedCurveGraph</c>): time there, distance from the camera here; progress there, shadow resolution here.
/// The two square ends are fixed: the top left is the Max resolution (at the camera), the bottom right the Min resolution (at the max distance).
///   Handles   drag to move (Shift snaps to 5%); double-click empty graph = add one; double-click or right-click a handle = remove it.
/// A handle stays between its neighbours in distance (2% apart) and in height (the curve never runs back up), exactly like the speed curve's handles. Losing the pointer mid-drag puts the handles back.
/// Every change goes out at once through <see cref="Changed"/>, so the scene follows while a handle is dragged. The text under the graph comes through <see cref="ReadoutChanged"/>.
/// </summary>
public sealed class ShadowCurveGraph : Control
{
    private const double PadLeft = 10;
    private const double PadRight = 10;
    private const double PadTop = 10;
    private const double PadBottom = 10;
    private const double HandleRadius = 6.5;
    private const double HitRadius = 11;

    private readonly List<ShadowCurveHandle> _handles = [];
    private ShadowCurve _curve = ShadowCurve.Create(null);
    private float _maxDistance = 100f;
    private float _minRes = 2f, _maxRes = 40f;

    private int _hover = -1;
    private bool _handCursor;
    private int _drag = -1;
    private List<ShadowCurveHandle>? _dragStart;
    private Point _pointer;
    private bool _pointerInside;
    private string? _lastReadout;

    public ShadowCurveGraph(IReadOnlyList<ShadowCurveHandle> handles)
    {
        ClipToBounds = true;
        Focusable = false;
        Height = 150;
        MinHeight = 90;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        SetHandles(handles);
    }

    /// <summary>Raised after every change of the handles (also while one is dragged): the new handles.</summary>
    public event Action<IReadOnlyList<ShadowCurveHandle>>? Changed;

    /// <summary>The text under the graph; null = show the hint again.</summary>
    public event Action<string?>? ReadoutChanged;

    /// <summary>The max distance the readout is computed from (world units).</summary>
    public float MaxDistance
    {
        get => _maxDistance;
        set
        {
            if (Math.Abs(value - _maxDistance) < 1e-4f)
                return;
            _maxDistance = value;
            RaiseReadout();
        }
    }

    /// <summary>The limits of the vertical axis (shadow texels per world unit; the readout shows them as pixels over the max distance): the top is the max, the bottom the min.</summary>
    public void SetResolutionRange(float min, float max)
    {
        _minRes = min;
        _maxRes = Math.Max(max, min);
        RaiseReadout();
        InvalidateVisual();
    }

    private float _forced = -1f;

    /// <summary>Debug: the forced distance 0..1 to mark on the graph with a vertical line; null = nothing forced, no marker.</summary>
    public void SetForcedDistance(float? distance)
    {
        float next = distance ?? -1f;
        if (Math.Abs(next - _forced) < 1e-5f)
            return;
        _forced = next;
        InvalidateVisual();
    }

    /// <summary>Shows these handles (does not raise <see cref="Changed"/>). Ignored while one is being dragged.</summary>
    public void SetHandles(IReadOnlyList<ShadowCurveHandle> handles)
    {
        if (_drag >= 0)
            return;
        _handles.Clear();
        _handles.AddRange(ShadowCurve.Sanitize(handles));
        _hover = -1;
        _curve = ShadowCurve.Create(_handles);
        InvalidateVisual();
    }

    // ---- geometry ----

    private Rect Plot => new(PadLeft, PadTop, Math.Max(10, Bounds.Width - PadLeft - PadRight), Math.Max(10, Bounds.Height - PadTop - PadBottom));

    private double X(double distance) => Plot.X + (distance * Plot.Width);

    private double Y(double height) => Plot.Bottom - (height * Plot.Height);

    private double DistanceAt(double x) => (x - Plot.X) / Plot.Width;

    private double HeightAt(double y) => (Plot.Bottom - y) / Plot.Height;

    /// <summary>Texels per world unit at a height of the graph 0..1.</summary>
    private float ResAt(float height) => _minRes + (height * (_maxRes - _minRes));

    /// <summary>The handle under the point. The two ends are fixed: they are never picked.</summary>
    private int HandleAt(Point p)
    {
        int best = -1;
        double bestDist = HitRadius;
        for (int i = 1; i < _handles.Count - 1; i++)
        {
            double d = double.Hypot(X(_handles[i].Distance) - p.X, Y(_handles[i].Quality) - p.Y);
            if (d <= bestDist)
            {
                bestDist = d;
                best = i;
            }
        }
        return best;
    }

    // ---- editing ----

    private void Commit()
    {
        _curve = ShadowCurve.Create(_handles);
        if (_drag < 0)
        {
            // The normalised handles are the truth (as in the keyframe graph): a handle is never drawn that the curve does not pass through
            _handles.Clear();
            _handles.AddRange(_curve.Handles);
            _hover = -1;
        }
        Changed?.Invoke(_handles.ToArray());
        InvalidateVisual();
    }

    private void RemoveHandle(int index)
    {
        if (index <= 0 || index >= _handles.Count - 1)
            return;
        _handles.RemoveAt(index);
        _hover = -1;
        Commit();
    }

    private void AddHandleAt(Point p)
    {
        if (!Plot.Contains(p) || _handles.Count >= ShadowCurve.MaxHandles)
            return;

        float distance = (float)DistanceAt(p.X);
        if (distance <= ShadowCurve.MinGap || distance >= 1f - ShadowCurve.MinGap)
            return;
        foreach (ShadowCurveHandle h in _handles)
        {
            if (Math.Abs(h.Distance - distance) < ShadowCurve.MinGap)
                return;
        }

        _handles.Add(new ShadowCurveHandle(distance, _curve.Eval(distance))); // on the curve: adding a handle does not change the shape
        _handles.Sort(static (a, b) => a.Distance.CompareTo(b.Distance));
        Commit();
    }

    // ---- pointer ----

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        PointerPoint pp = e.GetCurrentPoint(this);
        Point p = pp.Position;
        int hit = HandleAt(p);

        if (pp.Properties.IsRightButtonPressed)
        {
            if (hit >= 0)
                RemoveHandle(hit);
            e.Handled = true;
            return;
        }
        if (!pp.Properties.IsLeftButtonPressed)
            return;

        if (e.ClickCount >= 2)
        {
            if (hit >= 0)
                RemoveHandle(hit);
            else
                AddHandleAt(p);
            e.Handled = true;
            return;
        }

        if (hit >= 0)
        {
            _drag = hit;
            _dragStart = [.. _handles];
            e.Pointer.Capture(this);
            e.Handled = true;
            InvalidateVisual();
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        Point p = e.GetPosition(this);
        _pointer = p;
        _pointerInside = true;

        if (_drag >= 0)
        {
            double distance = DistanceAt(p.X);
            double height = HeightAt(p.Y);
            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                distance = Math.Round(distance * 20) / 20;
                height = Math.Round(height * 20) / 20;
            }

            // A handle stays between its neighbours: in distance (at least MinGap away) and in height (the curve never runs back up, as the keyframe speed curve never runs backwards)
            float lo = _handles[_drag - 1].Distance + ShadowCurve.MinGap;
            float hi = Math.Max(lo, _handles[_drag + 1].Distance - ShadowCurve.MinGap);
            float loQ = _handles[_drag + 1].Quality;
            float hiQ = Math.Max(loQ, _handles[_drag - 1].Quality);
            var next = new ShadowCurveHandle(Math.Clamp((float)distance, lo, hi), Math.Clamp((float)height, loQ, hiQ));
            if (_handles[_drag] != next)
            {
                _handles[_drag] = next;
                Commit();
            }
        }
        else
        {
            _hover = HandleAt(p);
            if ((_hover >= 0) != _handCursor)
            {
                _handCursor = _hover >= 0;
                Cursor = new Cursor(_handCursor ? StandardCursorType.Hand : StandardCursorType.Arrow);
            }
        }

        RaiseReadout();
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_drag < 0)
            return;
        _drag = -1;
        _dragStart = null; // before releasing the capture: the capture-lost handler must see a finished drag, not a cancelled one
        e.Pointer.Capture(null);
        Commit(); // drag finished: settle the handles on the normalised ones (no change goes out if nothing differs)
        InvalidateVisual();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        CancelDrag(); // lost without a release (window deactivated ...): put the handles back
    }

    /// <summary>Abandons a drag in progress and puts the handles back (the scene follows). false = there was none.</summary>
    public bool CancelDrag()
    {
        if (_drag < 0)
            return false;
        _drag = -1;
        if (_dragStart != null)
        {
            _handles.Clear();
            _handles.AddRange(_dragStart);
            _dragStart = null;
            Commit();
        }
        InvalidateVisual();
        return true;
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _pointerInside = false;
        if (_drag < 0)
        {
            _hover = -1;
            RaiseReadout();
            InvalidateVisual();
        }
    }

    private static string Num(float v) => v >= 10 ? v.ToString("0", CultureInfo.InvariantCulture) : v.ToString("0.##", CultureInfo.InvariantCulture);

    private void RaiseReadout()
    {
        string? text = null;
        if (_drag >= 0)
        {
            ShadowCurveHandle h = _handles[_drag];
            text = $"Handle at {Num(h.Distance * _maxDistance)} u from the camera: {Num(ResAt(h.Quality) * _maxDistance)} px.";
        }
        else if (_pointerInside && Plot.Contains(_pointer))
        {
            float u = (float)Math.Clamp(DistanceAt(_pointer.X), 0, 1);
            text = $"At {Num(u * _maxDistance)} u from the camera: {Num(ResAt(_curve.Eval(u)) * _maxDistance)} px.";
        }

        if (text == _lastReadout)
            return;
        _lastReadout = text;
        ReadoutChanged?.Invoke(text);
    }

    // ---- drawing ----

    public override void Render(DrawingContext context)
    {
        Rect plot = Plot;
        context.DrawRectangle(ThemeColors.Neutral[1], null, new Rect(0, 0, Bounds.Width, Bounds.Height), 4, 4);

        // grid
        var gridPen = new Pen(ThemeColors.Neutral[4], 1);
        for (int i = 0; i <= 4; i++)
        {
            double x = Math.Round(plot.X + (plot.Width * i / 4)) + 0.5;
            double y = Math.Round(plot.Y + (plot.Height * i / 4)) + 0.5;
            context.DrawLine(gridPen, new Point(x, plot.Y), new Point(x, plot.Bottom));
            context.DrawLine(gridPen, new Point(plot.X, y), new Point(plot.Right, y));
        }

        // the straight line, for reference (what the graph is with no handles)
        context.DrawLine(new Pen(ThemeColors.Neutral[7], 1, new DashStyle([2, 4], 0)), new Point(X(0), Y(1)), new Point(X(1), Y(0)));

        // the curve
        const int N = 120;
        var curveGeometry = new StreamGeometry();
        using (StreamGeometryContext g = curveGeometry.Open())
        {
            for (int i = 0; i <= N; i++)
            {
                float u = i / (float)N;
                var pt = new Point(X(u), Y(_curve.Eval(u)));
                if (i == 0)
                    g.BeginFigure(pt, false);
                else
                    g.LineTo(pt);
            }
            g.EndFigure(false);
        }
        context.DrawGeometry(null, new Pen(_drag >= 0 ? ThemeColors.Warning[7] : ThemeColors.Primary[8], 2.5, lineJoin: PenLineJoin.Round), curveGeometry);

        // debug: the forced distance - a vertical line and a dot on the curve at that distance
        if (_forced >= 0f)
        {
            IBrush debugBrush = ThemeColors.Warning[7];
            double fx = X(_forced);
            context.DrawLine(new Pen(debugBrush, 1.5, new DashStyle([4, 3], 0)), new Point(fx, plot.Y), new Point(fx, plot.Bottom));
            context.DrawEllipse(debugBrush, null, new Point(fx, Y(_curve.Eval(_forced))), 4, 4);
        }

        // the two fixed ends, then the handles
        foreach ((double d, double h) in new[] { (0.0, 1.0), (1.0, 0.0) })
            context.DrawRectangle(ThemeColors.Neutral[8], null, new Rect(X(d) - 4, Y(h) - 4, 8, 8), 1.5, 1.5);

        for (int i = 1; i < _handles.Count - 1; i++)
        {
            bool dragging = i == _drag;
            bool hover = i == _hover && _drag < 0;
            IBrush fill = dragging ? ThemeColors.Warning[7] : hover ? ThemeColors.Primary[9] : ThemeColors.Neutral[1];
            IBrush stroke = dragging ? ThemeColors.Warning[10] : ThemeColors.Primary[8];
            double r = dragging || hover ? HandleRadius + 1 : HandleRadius;
            context.DrawEllipse(fill, new Pen(stroke, 2), new Point(X(_handles[i].Distance), Y(_handles[i].Quality)), r, r);
        }
    }
}
