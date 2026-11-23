namespace SparkyEdit.EffectControlsPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using SparkyEdit.Helpers;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Globalization;

/// <summary>
/// The speed curve panel: docked on the right of the keyframe canvas and shown with a toggle. Presets are icons; the graph shapes the curve.
///   Handles   drag to move (Shift snaps to 5%); double-click empty graph = add one; double-click or right-click a handle = remove it.
/// Holds no edit state beyond the drag in progress: every finished edit goes out through <see cref="Committed"/> (one undo step).
/// </summary>
internal sealed class SpeedCurveEditor : Border
{
    public const double CardWidth = 188;
    private readonly SpeedCurveGraph _graph;
    private readonly Grid _content;
    private readonly List<(Border Chip, CurveIcon Icon, SpeedCurvePreset Preset)> _chips = [];
    private SpeedCurve? _shown;
    private bool _mixed; // the selected segments have different curves (or none is selected): no preset is highlighted

    /// <summary>The curve after a finished edit (null = constant speed).</summary>
    public event Action<SpeedCurve?>? Committed;

    /// <summary>The working curve while a handle is being dragged (null = straight line); <see cref="PreviewEnded"/> follows when the drag is over.</summary>
    public event Action<SpeedCurve?>? Previewing;

    public event Action? PreviewEnded;

    public event Action? CloseRequested;

    public SpeedCurveEditor()
    {
        Width = CardWidth;
        Focusable = true;
        IsVisible = false;
        Background = ThemeColors.Neutral[2];
        BorderBrush = ThemeColors.Neutral[4];
        BorderThickness = new Thickness(1, 0, 0, 0);
        Padding = new Thickness(8);
        VerticalAlignment = VerticalAlignment.Stretch;

        var presets = new UniformGrid { Columns = 3 };
        foreach (SpeedCurvePreset preset in SpeedCurvePresets.All)
            presets.Children.Add(BuildChip(preset));

        _graph = new SpeedCurveGraph { MinHeight = 90, VerticalAlignment = VerticalAlignment.Stretch };
        _graph.Previewing += curve => Previewing?.Invoke(curve);
        _graph.PreviewEnded += () => PreviewEnded?.Invoke();
        _graph.Committed += curve =>
        {
            _shown = curve;
            _mixed = false;
            UpdateChips();
            Committed?.Invoke(curve);
        };

        var title = new TextBlock
        {
            Text = "Speed curve",
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeColors.Neutral[14],
        };
        var heading = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        heading.Children.Add(title);

        // The graph takes all the height that is left
        _content = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        Grid.SetRow(presets, 0);
        Grid.SetRow(_graph, 1);
        presets.Margin = new Thickness(0, 0, 0, 8);
        _content.Children.Add(presets);
        _content.Children.Add(_graph);

        // The title stays readable when nothing is selected; only the controls are dimmed
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        Grid.SetRow(heading, 0);
        Grid.SetRow(_content, 1);
        root.Children.Add(heading);
        root.Children.Add(_content);
        Child = root;
        ShowEmpty();
    }

    private Border BuildChip(SpeedCurvePreset preset)
    {
        var icon = new CurveIcon(preset.Curve) { IsHitTestVisible = false };
        var chip = new Border
        {
            Height = 30,
            Margin = new Thickness(2),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = icon,
        };
        ToolTip.SetTip(chip, preset.Name);
        chip.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(chip).Properties.IsLeftButtonPressed)
                return;
            _graph.SetCurve(preset.Curve, force: true);
            _shown = preset.Curve;
            _mixed = false;
            UpdateChips();
            Committed?.Invoke(preset.Curve);
            e.Handled = true;
        };
        _chips.Add((chip, icon, preset));
        return chip;
    }

    private void UpdateChips()
    {
        foreach ((Border chip, CurveIcon icon, SpeedCurvePreset preset) in _chips)
        {
            bool on = !_mixed && Equals(preset.Curve, _shown);
            chip.Background = on ? new SolidColorBrush(ThemeColors.Primary[8].Color, 0.2) : ThemeColors.Neutral[3];
            chip.BorderBrush = on ? ThemeColors.Primary[8] : ThemeColors.Neutral[5];
            icon.Brush = on ? ThemeColors.Primary[8] : ThemeColors.Neutral[11];
            icon.InvalidateVisual();
        }
    }

    /// <summary>Shows the curve of the selected segment(s) (null = constant speed) and where the playhead is inside it (0..1, null = outside).</summary>
    public void Present(SpeedCurve? curve, double? playheadU, bool mixed)
    {
        _graph.CancelDrag();
        _content.Opacity = 1;
        _content.IsHitTestVisible = true;
        Update(curve, playheadU, mixed, force: true);
    }

    /// <summary>Nothing to edit: the controls are dimmed.</summary>
    public void ShowEmpty()
    {
        _graph.CancelDrag();
        _graph.SetCurve(null, force: true);
        _graph.SetPlayhead(null);
        _shown = null;
        _mixed = true;
        UpdateChips();
        _content.Opacity = 0.35;
        _content.IsHitTestVisible = false;
    }

    /// <summary>The model changed (an edit came back, undo / redo, the playhead moved). Ignored for the curve while a handle is being dragged.</summary>
    public void Update(SpeedCurve? curve, double? playheadU, bool mixed = false, bool force = false)
    {
        _graph.SetPlayhead(playheadU);
        if (!_graph.IsDragging)
        {
            _graph.SetCurve(curve, force);
            _shown = curve;
            _mixed = mixed;
            UpdateChips();
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape)
        {
            if (!_graph.CancelDrag())
                CloseRequested?.Invoke();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            CloseRequested?.Invoke();
            e.Handled = true;
        }
    }
}

/// <summary>A preset drawn as its progress curve (time to the right, change up).</summary>
internal sealed class CurveIcon : Control
{
    private readonly SpeedCurve? _curve;

    public IBrush Brush { get; set; } = ThemeColors.Neutral[11];

    public CurveIcon(SpeedCurve? curve) => _curve = curve;

    public override void Render(DrawingContext context)
    {
        const double pad = 7;
        double w = Bounds.Width - (2 * pad);
        double h = Bounds.Height - (2 * pad);
        if (w <= 0 || h <= 0)
            return;

        var geometry = new StreamGeometry();
        using (StreamGeometryContext g = geometry.Open())
        {
            const int n = 24;
            for (int i = 0; i <= n; i++)
            {
                double u = i / (double)n;
                double p = _curve?.Ease(u) ?? u;
                var pt = new Point(pad + (u * w), pad + h - (p * h));
                if (i == 0)
                    g.BeginFigure(pt, false);
                else
                    g.LineTo(pt);
            }
            g.EndFigure(false);
        }
        context.DrawGeometry(null, new Pen(Brush, 1.6, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), geometry);
    }
}

/// <summary>The toggle's icon: the speed curve symbol.</summary>
internal sealed class CurveToggleIcon : Control
{
    public IBrush Brush { get; set; } = ThemeColors.Neutral[11];

    public override void Render(DrawingContext context) =>
        VectorIcons.DrawSpeedCurve(context, new Point(Bounds.Width / 2, Bounds.Height / 2), Brush, 1.5);
}

/// <summary>The graph of <see cref="SpeedCurveEditor"/>. Keeps a working copy of the handles; reports a finished edit through <see cref="Committed"/>.</summary>
internal sealed class SpeedCurveGraph : Control
{
    private const double PadLeft = 10;
    private const double PadRight = 10;
    private const double PadTop = 10;
    private const double PadBottom = 10;
    private const double HandleRadius = 6.5;
    private const double HitRadius = 11;

    private readonly List<CurveHandle> _handles = [];
    private SpeedCurve _curve = SpeedCurve.Linear;
    private double? _playheadU;

    private int _hover = -1;
    private bool _handCursor;
    private int _drag = -1;
    private List<CurveHandle>? _dragStart;
    private bool _dragMoved;
    private Point _pointer;
    private bool _pointerInside;
    private string? _lastReadout;
    private SpeedCurve? _committed;
    private bool _hasCommitted;

    public event Action<SpeedCurve?>? Committed;

    /// <summary>The working curve after every move of a dragged handle (null = straight line).</summary>
    public event Action<SpeedCurve?>? Previewing;

    /// <summary>A drag is over (committed or abandoned): whoever showed the working curve goes back to the model's.</summary>
    public event Action? PreviewEnded;

    /// <summary>The text under the graph; null = show the hint again.</summary>
    public event Action<string?>? ReadoutChanged;

    public bool IsDragging => _drag >= 0;

    public SpeedCurveGraph()
    {
        ClipToBounds = true;
        Focusable = false;
        HorizontalAlignment = HorizontalAlignment.Stretch;
    }

    // ---- data in ----

    /// <summary>
    /// Shows this curve (null = the straight line). Ignored while a handle is being dragged. Also ignored when it is exactly what this
    /// graph last committed (unless <paramref name="force"/>): handles that lie on the diagonal do not change the curve, so the model
    /// cannot give them back, but the user who just double-clicked one in must keep seeing it.
    /// </summary>
    public void SetCurve(SpeedCurve? curve, bool force = false)
    {
        if (_drag >= 0)
            return;
        if (!force && _hasCommitted && Equals(curve, _committed))
            return;
        _hasCommitted = false;
        _handles.Clear();
        if (curve != null)
            _handles.AddRange(curve.Handles);
        Rebuild();
        InvalidateVisual();
    }

    public void SetPlayhead(double? u)
    {
        double? next = u is { } v && v >= 0 && v <= 1 ? v : null;
        if (_playheadU == next)
            return;
        _playheadU = next;
        InvalidateVisual();
    }

    private void Rebuild() => _curve = SpeedCurve.Build(_handles);

    /// <summary>Abandons a drag in progress and puts the handles back. false = there was none.</summary>
    public bool CancelDrag()
    {
        if (_drag < 0)
            return false;
        if (_dragStart != null)
        {
            _handles.Clear();
            _handles.AddRange(_dragStart);
            Rebuild();
        }
        _drag = -1;
        _dragStart = null;
        _dragMoved = false;
        PreviewEnded?.Invoke();
        InvalidateVisual();
        return true;
    }

    // ---- geometry ----

    private Rect Plot => new(PadLeft, PadTop, Math.Max(10, Bounds.Width - PadLeft - PadRight), Math.Max(10, Bounds.Height - PadTop - PadBottom));

    private double X(double u) => Plot.X + (u * Plot.Width);

    private double Y(double p) => Plot.Bottom - (p * Plot.Height);

    private double UAt(double x) => (x - Plot.X) / Plot.Width;

    private double PAt(double y) => (Plot.Bottom - y) / Plot.Height;

    private int HandleAt(Point p)
    {
        int best = -1;
        double bestDist = HitRadius;
        for (int i = 0; i < _handles.Count; i++)
        {
            double d = double.Hypot(X(_handles[i].T) - p.X, Y(_handles[i].P) - p.Y);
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
        Rebuild();
        if (!_curve.IsLinear)
        {
            _handles.Clear();
            _handles.AddRange(_curve.Handles); // the normalised handles are the truth from here on
        }
        _hover = -1;
        _committed = SpeedCurve.Create(_handles);
        _hasCommitted = true;
        Committed?.Invoke(_committed);
        InvalidateVisual();
    }

    private void RemoveHandle(int index)
    {
        if (index < 0 || index >= _handles.Count)
            return;
        _handles.RemoveAt(index);
        Commit();
    }

    private void AddHandleAt(Point p)
    {
        Rect plot = Plot;
        if (!plot.Contains(p))
            return;

        double u = UAt(p.X);
        if (u <= SpeedCurve.MinGap || u >= 1.0 - SpeedCurve.MinGap || _handles.Count >= SpeedCurve.MaxHandles)
            return;
        foreach (CurveHandle h in _handles)
        {
            if (Math.Abs(h.T - u) < SpeedCurve.MinGap)
                return;
        }

        _handles.Add(new CurveHandle(u, _curve.Ease(u))); // on the curve: adding a handle does not change the shape (much)
        _handles.Sort(static (a, b) => a.T.CompareTo(b.T));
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
            _dragMoved = false;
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
            double u = UAt(p.X);
            double v = PAt(p.Y);
            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                u = Math.Round(u * 20) / 20;
                v = Math.Round(v * 20) / 20;
            }

            // A handle stays between its neighbours: in time (at least MinGap away) and in progress (the curve never runs backwards)
            double loT = (_drag > 0 ? _handles[_drag - 1].T : 0.0) + SpeedCurve.MinGap;
            double hiT = Math.Max(loT, (_drag < _handles.Count - 1 ? _handles[_drag + 1].T : 1.0) - SpeedCurve.MinGap);
            double loP = _drag > 0 ? _handles[_drag - 1].P : 0.0;
            double hiP = Math.Max(loP, _drag < _handles.Count - 1 ? _handles[_drag + 1].P : 1.0);
            _handles[_drag] = new CurveHandle(Math.Clamp(u, loT, hiT), Math.Clamp(v, loP, hiP));
            _dragMoved = true;
            Rebuild();
            Previewing?.Invoke(_curve.IsLinear ? null : _curve);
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

        bool moved = _dragMoved;
        _drag = -1;
        _dragStart = null;
        _dragMoved = false;
        e.Pointer.Capture(null);
        if (moved)
            Commit();
        PreviewEnded?.Invoke();
        InvalidateVisual();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        CancelDrag(); // lost without a release (window deactivated ...): nothing was committed, so put it back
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

    private static string Pct(double v) => (v * 100).ToString("0", CultureInfo.InvariantCulture) + "%";

    private void RaiseReadout()
    {
        string? text = null;
        if (_drag >= 0)
        {
            CurveHandle h = _handles[_drag];
            text = $"Handle at {Pct(h.T)} of the time: {Pct(h.P)} of the change is done.";
        }
        else if (_pointerInside && Plot.Contains(_pointer))
        {
            double u = Math.Clamp(UAt(_pointer.X), 0, 1);
            text = $"At {Pct(u)} of the time: {Pct(_curve.Ease(u))} of the change is done, moving at {_curve.Speed(u).ToString("0.0", CultureInfo.InvariantCulture)}x the average speed.";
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

        // the straight line, for reference
        context.DrawLine(new Pen(ThemeColors.Neutral[7], 1, new DashStyle([2, 4], 0)), new Point(X(0), Y(0)), new Point(X(1), Y(1)));

        // the speed, as a shape (dashed): its tallest point reaches the top of the graph
        const int N = 120;
        var speed = new double[N + 1];
        double max = 1.0;
        for (int i = 0; i <= N; i++)
        {
            speed[i] = Math.Max(0, _curve.Speed(i / (double)N));
            max = Math.Max(max, speed[i]);
        }
        var speedGeometry = new StreamGeometry();
        using (StreamGeometryContext g = speedGeometry.Open())
        {
            for (int i = 0; i <= N; i++)
            {
                var pt = new Point(X(i / (double)N), Y(speed[i] / max));
                if (i == 0)
                    g.BeginFigure(pt, false);
                else
                    g.LineTo(pt);
            }
            g.EndFigure(false);
        }
        context.DrawGeometry(null, new Pen(ThemeColors.Cyan[8], 1.5, new DashStyle([5, 4], 0)), speedGeometry);

        // the progress curve
        var curveGeometry = new StreamGeometry();
        using (StreamGeometryContext g = curveGeometry.Open())
        {
            for (int i = 0; i <= N; i++)
            {
                double u = i / (double)N;
                var pt = new Point(X(u), Y(_curve.Ease(u)));
                if (i == 0)
                    g.BeginFigure(pt, false);
                else
                    g.LineTo(pt);
            }
            g.EndFigure(false);
        }
        context.DrawGeometry(null, new Pen(_drag >= 0 ? ThemeColors.Warning[7] : ThemeColors.Primary[8], 2.5, lineJoin: PenLineJoin.Round), curveGeometry);

        // where the playhead is inside this segment
        if (_playheadU is { } head)
        {
            double hx = Math.Round(X(head)) + 0.5;
            context.DrawLine(new Pen(new SolidColorBrush(ThemeColors.Danger[8].Color, 0.55), 1), new Point(hx, plot.Y), new Point(hx, plot.Bottom));
            context.DrawEllipse(ThemeColors.Danger[8], null, new Point(X(head), Y(_curve.Ease(head))), 3.5, 3.5);
        }

        // the two fixed ends, then the handles
        foreach (double e in new[] { 0.0, 1.0 })
            context.DrawRectangle(ThemeColors.Neutral[8], null, new Rect(X(e) - 4, Y(e) - 4, 8, 8), 1.5, 1.5);

        for (int i = 0; i < _handles.Count; i++)
        {
            bool dragging = i == _drag;
            bool hover = i == _hover && _drag < 0;
            IBrush fill = dragging ? ThemeColors.Warning[7] : hover ? ThemeColors.Primary[9] : ThemeColors.Neutral[1];
            IBrush stroke = dragging ? ThemeColors.Warning[10] : ThemeColors.Primary[8];
            double r = dragging || hover ? HandleRadius + 1 : HandleRadius;
            context.DrawEllipse(fill, new Pen(stroke, 2), new Point(X(_handles[i].T), Y(_handles[i].P)), r, r);
        }
    }
}
