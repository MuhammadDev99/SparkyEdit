namespace SparkyEdit.EffectControlsPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using SparkyEdit.EffectsPanel;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;

/// <summary>
/// The widget of a <c>"curve"</c> custom control (see <see cref="EffectControl"/>): channel tabs, a square graph and a Reset button. Click empty space to add a point (and keep dragging it), drag a point to move it,
/// double click or right click a point to delete it (two always stay). The points are the hidden parameters of <see cref="EffectData"/>: a drag is ONE scrub of the point's parameter (live in the viewer, one undo step),
/// adding or deleting rewrites the channel's points sorted, as ONE undo step through the panel's editor. The curve is drawn with <see cref="CurveMath"/>, the same maths as the shader.
/// </summary>
internal sealed class CurveRow : StackPanel, IKeyframableControlRow
{
    private readonly EffectRef _fx;
    private readonly IParamEditor _editor;
    private readonly EffectControl _control;
    private readonly CurveCanvas _canvas;
    private readonly List<Border> _tabs = [];
    private readonly StopwatchButton _stopwatch;
    private readonly TextBlock _label;
    private readonly KeyNavButton _prev;
    private readonly KeyframeDiamondButton _diamond;
    private readonly KeyNavButton _next;
    private readonly ResetIconButton _reset;
    private readonly Border _hover;
    private readonly Border _accent;
    private int _channel;
    private int _localFrame;
    private bool _readOnly;
    private bool _allAnimated;
    private bool _isActive;
    private bool _isHovered;
    private RowModel? _rowModel;

    public CurveRow(EffectRef fx, IParamEditor editor, EffectControl control)
    {
        _fx = fx;
        _editor = editor;
        _control = control;
        Spacing = 4;
        Margin = new Thickness(0, 1, 0, 6);
        Background = Brushes.Transparent;

        AddHandler(PointerPressedEvent, (_, _) => _editor.SetActive(_fx, AnchorKey), Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);

        // Line 0: [stopwatch] [label] ...... [prev] [key] [next] [reset] — aligned with the keyframe lane
        var header = new Grid
        {
            MinHeight = ParamRowView.LineHeight,
            Background = Brushes.Transparent,
            ColumnDefinitions = new ColumnDefinitions("22,*,Auto,Auto,Auto,Auto"),
        };

        _hover = new Border { CornerRadius = new CornerRadius(4), Background = Brushes.Transparent, IsHitTestVisible = false };
        Grid.SetColumnSpan(_hover, 6);
        header.Children.Add(_hover);

        _accent = new Border
        {
            Width = 3,
            CornerRadius = new CornerRadius(1.5),
            Background = Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(-5, 2, 0, 2),
            IsHitTestVisible = false,
        };
        Grid.SetColumnSpan(_accent, 6);
        header.Children.Add(_accent);

        _stopwatch = new StopwatchButton(control.Label);
        _stopwatch.Click += () => _editor.SetAnimated(_fx, AnchorKey, !_allAnimated);
        Grid.SetColumn(_stopwatch, 0);
        header.Children.Add(_stopwatch);

        _label = new TextBlock
        {
            Text = control.Label,
            FontSize = 11,
            Foreground = ThemeColors.Neutral[12],
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(4, 0, 6, 0),
        };
        Grid.SetColumn(_label, 1);
        header.Children.Add(_label);

        _prev = new KeyNavButton(forward: false);
        _prev.Click += () => _editor.GoToKeyframe(_fx, AnchorKey, forward: false);
        Grid.SetColumn(_prev, 2);
        header.Children.Add(_prev);

        _diamond = new KeyframeDiamondButton(control.Label);
        _diamond.Click += () => _editor.ToggleKeyframe(_fx, AnchorKey);
        Grid.SetColumn(_diamond, 3);
        header.Children.Add(_diamond);

        _next = new KeyNavButton(forward: true);
        _next.Click += () => _editor.GoToKeyframe(_fx, AnchorKey, forward: true);
        Grid.SetColumn(_next, 4);
        header.Children.Add(_next);

        _reset = new ResetIconButton(
            "Reset " + control.Label + " to its default (hold Shift to delete its keyframes)",
            "Delete the keyframes of " + control.Label + " (the current curve stays)"
        );
        _reset.Click += () =>
        {
            if (_reset.DeleteMode)
                _editor.ClearKeyframes(_fx, AnchorKey);
            else
                _editor.ResetParam(_fx, AnchorKey);
        };
        Grid.SetColumn(_reset, 5);
        header.Children.Add(_reset);
        Children.Add(header);

        var strip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(22, 0, 0, 0) };
        if (control.Channels.Count > 1)
        {
            for (int i = 0; i < control.Channels.Count; i++)
            {
                int index = i;
                var label = new TextBlock { Text = control.Channels[i].Name, FontSize = 11, Foreground = ThemeColors.Neutral[13], HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                var tab = new Border
                {
                    MinWidth = 30,
                    Height = 20,
                    CornerRadius = new CornerRadius(3),
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(6, 0),
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Child = label,
                };
                tab.PointerPressed += (_, e) =>
                {
                    if (!e.GetCurrentPoint(tab).Properties.IsLeftButtonPressed)
                        return;
                    _channel = index;
                    Refresh();
                };
                _tabs.Add(tab);
                strip.Children.Add(tab);
            }
        }

        var reset = new Border
        {
            Height = 20,
            CornerRadius = new CornerRadius(3),
            Background = ThemeColors.Neutral[3],
            BorderBrush = ThemeColors.Neutral[5],
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 0),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = new TextBlock { Text = "Reset", FontSize = 11, Foreground = ThemeColors.Neutral[13], VerticalAlignment = VerticalAlignment.Center },
        };
        ToolTip.SetTip(reset, "Put this channel's curve back to the straight line");
        reset.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(reset).Properties.IsLeftButtonPressed)
                ResetChannel();
        };
        strip.Children.Add(reset);
        Children.Add(strip);

        _canvas = new CurveCanvas(this) { Width = 220, Height = 220, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(22, 0, 0, 0) };
        Children.Add(_canvas);
        Children.Add(new TextBlock
        {
            Text = control.Hint.Length > 0 ? control.Hint : "Click to add a point, drag to move it, double click a point to delete it.",
            FontSize = 10,
            Foreground = ThemeColors.Neutral[10],
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(22, 0, 0, 0),
        });
    }

    public EffectRef Fx => _fx;

    public string AnchorKey => EffectData.ControlKey(_control);

    public RowModel? RowModel => _rowModel;

    public bool IsInterpolable => true;

    public bool IsReadOnly => _readOnly;

    public bool IsActiveParam
    {
        get => _isActive;
        set
        {
            if (_isActive == value)
                return;
            _isActive = value;
            UpdatePlate();
        }
    }

    public bool IsHovered
    {
        get => _isHovered;
        set
        {
            if (_isHovered == value)
                return;
            _isHovered = value;
            UpdatePlate();
        }
    }

    private void UpdatePlate()
    {
        _accent.Background = _isActive ? ThemeColors.Primary[8] : Brushes.Transparent;
        _hover.Background = _isActive
            ? new SolidColorBrush(ThemeColors.Primary[8].Color, _isHovered ? 0.22 : 0.14)
            : _isHovered ? ThemeColors.Neutral[3] : Brushes.Transparent;
    }

    internal EffectControl Control => _control;

    internal EffectControlChannel Channel => _control.Channels[Math.Clamp(_channel, 0, _control.Channels.Count - 1)];

    /// <summary>The selected clip that carries this effect (the first one when several do), or null.</summary>
    private TlClip? ClipOf()
    {
        foreach (TlClip clip in TimelineEditor.Clips.GetSelected())
        {
            if (ClipEffects.HasEffect(clip.Effects, _fx.DefId))
                return clip;
        }
        return null;
    }

    /// <summary>The points of the shown channel at the current local frame, as evaluated.</summary>
    internal List<Vector2> ReadPoints()
    {
        TlClip? clip = ClipOf();
        if (clip == null)
            return [];
        int frame = Math.Clamp(_localFrame, 0, Math.Max(0, SpeedRamp.KeyDurationOf(clip) - 1));
        return [.. EffectData.ChannelPoints(_control, Channel, clip.Effects, _fx, frame, key => ClipEffects.Get(clip.Effects, _fx, key, frame))];
    }

    public void Update(SectionModel section, int localFrame, bool readOnly)
    {
        _localFrame = localFrame;
        RowModel? row = null;
        if (section.ControlRows != null)
        {
            foreach (RowModel r in section.ControlRows)
            {
                if (string.Equals(r.Def.Key, AnchorKey, StringComparison.Ordinal))
                {
                    row = r;
                    break;
                }
            }
        }
        _rowModel = row;

        bool ro = readOnly || !(row?.IsEnabled ?? true);
        _readOnly = ro;
        bool animated = row?.Animated ?? false;
        bool dormant = (row?.HasDormantKeys ?? false) && !animated;
        bool canKey = !ro;

        _label.Foreground = ro ? ThemeColors.Neutral[8] : animated ? ThemeColors.Primary[10] : ThemeColors.Neutral[12];
        _reset.CanReset = (row?.IsOverridden ?? false) && !ro;
        _reset.CanDelete = (animated || (row?.HasDormantKeys ?? false)) && !ro;

        _stopwatch.IsActive = canKey;
        _allAnimated = row?.AllAnimated ?? false;
        _stopwatch.IsAnimated = animated;
        _stopwatch.HasDormantKeys = dormant;
        _diamond.IsActive = canKey && !dormant;
        _diamond.SetState(animated, row?.KeyHere ?? false);
        _prev.IsActive = canKey && (row?.HasPrev ?? false);
        _next.IsActive = canKey && (row?.HasNext ?? false);

        Refresh();
    }

    public void SetActiveParam(EffectRef fx, string key) =>
        IsActiveParam = _fx == fx && string.Equals(key, AnchorKey, StringComparison.Ordinal);

    public void AbortScrub() => _canvas.AbortScrub();

    /// <summary>Called whenever the panel updates (an edit, undo, the playhead moving): redraws from the stored values and restyles the tabs.</summary>
    public void Refresh()
    {
        for (int i = 0; i < _tabs.Count; i++)
        {
            bool on = i == Math.Clamp(_channel, 0, _control.Channels.Count - 1);
            IBrush accent = BrushOf(_control.Channels[i]);
            _tabs[i].Background = on ? ThemeColors.Neutral[6] : ThemeColors.Neutral[3];
            _tabs[i].BorderBrush = on ? accent : ThemeColors.Neutral[5];
            ((TextBlock)_tabs[i].Child!).Foreground = on ? accent : ThemeColors.Neutral[11];
        }
        _canvas.SetPoints(ReadPoints(), BrushOf(Channel));
    }

    internal static IBrush BrushOf(EffectControlChannel channel) =>
        channel.Color.Length > 0 && Color.TryParse(channel.Color, out Color c) ? new SolidColorBrush(c) : ThemeColors.Neutral[14];

    private void WriteChannel(IReadOnlyList<Vector2> sorted, string label)
    {
        if (_readOnly)
            return;
        var values = new List<(string Key, ParamValue Value, Components Mask)>(1 + _control.MaxPoints)
        {
            (EffectData.CountKey(Channel.Key), new ParamValue(sorted.Count), Components.X),
        };
        for (int i = 0; i < _control.MaxPoints; i++)
        {
            Vector2 v = i < sorted.Count ? sorted[i] : EffectData.DefaultPoint(i);
            values.Add((EffectData.PointKey(Channel.Key, i), new ParamValue(v.X, v.Y), Components.X | Components.Y));
        }
        _editor.CommitMany(_fx, values, label);
    }

    private void ResetChannel() => WriteChannel([EffectData.DefaultPoint(0), EffectData.DefaultPoint(1)], "Reset curve");

    /// <summary>Adds a point (the channel is rewritten sorted, one undo step). Returns its parameter slot, or -1 when it did not fit.</summary>
    internal int AddPoint(Vector2 p)
    {
        List<Vector2> pts = ReadPoints();
        if (pts.Count >= _control.MaxPoints)
            return -1;
        foreach (Vector2 q in pts)
        {
            if (Math.Abs(q.X - p.X) < EffectData.MinGap * 4f)
                return -1; // on top of a point: that one would be grabbed instead
        }
        pts.Add(p);
        Vector2[] sorted = pts.OrderBy(v => v.X).ToArray();
        WriteChannel(sorted, "Add curve point");
        return Array.IndexOf(sorted, p);
    }

    internal void RemovePoint(int slot)
    {
        List<Vector2> pts = ReadPoints();
        if (pts.Count <= 2 || slot < 0 || slot >= pts.Count)
            return;
        pts.RemoveAt(slot);
        WriteChannel(pts.OrderBy(v => v.X).ToArray(), "Delete curve point");
    }

    internal void BeginDrag(int slot) => _editor.BeginScrub(_fx, EffectData.PointKey(Channel.Key, slot));

    internal void DragTo(Vector2 p) => _editor.Scrub(new ParamValue(p.X, p.Y), Components.X | Components.Y);

    internal void EndDrag() => _editor.EndScrub(true);

    /// <summary>The graph: the line, the points and the mouse work.</summary>
    private sealed class CurveCanvas : Control
    {
        private const double Pad = 10.0;
        private const double GrabRadius = 9.0;
        private readonly CurveRow _row;
        private List<Vector2> _points = [];
        private IBrush _accent = Brushes.White;
        private int _drag = -1;
        private int _hover = -1;

        public CurveCanvas(CurveRow row)
        {
            _row = row;
            ClipToBounds = true;
        }

        public void AbortScrub()
        {
            if (_drag < 0)
                return;
            _drag = -1;
            InvalidateVisual();
        }

        public void SetPoints(List<Vector2> points, IBrush accent)
        {
            _accent = accent;
            if (_drag < 0)
                _points = points; // a drag in progress shows its own value
            InvalidateVisual();
        }

        private Rect Plot => new(Pad, Pad, Math.Max(1, Bounds.Width - (2 * Pad)), Math.Max(1, Bounds.Height - (2 * Pad)));

        private Point ToScreen(Vector2 v)
        {
            Rect r = Plot;
            return new Point(r.X + (v.X * r.Width), r.Bottom - (v.Y * r.Height));
        }

        private Vector2 ToValue(Point p)
        {
            Rect r = Plot;
            return new Vector2((float)Math.Clamp((p.X - r.X) / r.Width, 0.0, 1.0), (float)Math.Clamp((r.Bottom - p.Y) / r.Height, 0.0, 1.0));
        }

        private int HitTest(Point p)
        {
            int best = -1;
            double bestD = GrabRadius * GrabRadius;
            for (int i = 0; i < _points.Count; i++)
            {
                Point s = ToScreen(_points[i]);
                double d = ((s.X - p.X) * (s.X - p.X)) + ((s.Y - p.Y) * (s.Y - p.Y));
                if (d <= bestD)
                {
                    best = i;
                    bestD = d;
                }
            }
            return best;
        }

        public override void Render(DrawingContext ctx)
        {
            ctx.DrawRectangle(ThemeColors.Neutral[2], new Pen(ThemeColors.Neutral[5], 1), new Rect(0.5, 0.5, Bounds.Width - 1, Bounds.Height - 1), 3, 3);
            Rect r = Plot;
            var grid = new Pen(ThemeColors.Neutral[4], 1);
            for (int i = 0; i <= 4; i++)
            {
                double x = r.X + (r.Width * i / 4.0), y = r.Y + (r.Height * i / 4.0);
                ctx.DrawLine(grid, new Point(x, r.Y), new Point(x, r.Bottom));
                ctx.DrawLine(grid, new Point(r.X, y), new Point(r.Right, y));
            }
            ctx.DrawLine(new Pen(ThemeColors.Neutral[7], 1, new DashStyle([3, 3], 0)), new Point(r.X, r.Bottom), new Point(r.Right, r.Y));

            Vector2[] sorted = EffectData.Normalize(_points.ToArray());
            var line = new StreamGeometry();
            using (StreamGeometryContext g = line.Open())
            {
                const int steps = 128;
                for (int i = 0; i <= steps; i++)
                {
                    float x = i / (float)steps;
                    Point p = ToScreen(new Vector2(x, Math.Clamp(CurveMath.Eval(sorted, x), 0f, 1f)));
                    if (i == 0)
                        g.BeginFigure(p, false);
                    else
                        g.LineTo(p);
                }
                g.EndFigure(false);
            }
            ctx.DrawGeometry(null, new Pen(_accent, 2), line);

            for (int i = 0; i < _points.Count; i++)
            {
                bool hot = i == _hover || i == _drag;
                ctx.DrawEllipse(hot ? _accent : ThemeColors.Neutral[2], new Pen(_accent, 2), ToScreen(_points[i]), hot ? 5.5 : 4.5, hot ? 5.5 : 4.5);
            }
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            if (_row.IsReadOnly)
                return;
            PointerPoint pp = e.GetCurrentPoint(this);
            int hit = HitTest(pp.Position);
            if (pp.Properties.IsRightButtonPressed || (pp.Properties.IsLeftButtonPressed && e.ClickCount >= 2))
            {
                if (hit >= 0)
                    _row.RemovePoint(hit);
                e.Handled = true;
                return;
            }
            if (!pp.Properties.IsLeftButtonPressed)
                return;

            if (hit < 0)
            {
                hit = _row.AddPoint(ToValue(pp.Position));
                if (hit < 0)
                    return;
                _points = _row.ReadPoints(); // the rewritten channel, sorted
            }

            _drag = hit;
            _row.BeginDrag(hit);
            e.Pointer.Capture(this);
            e.Handled = true;
            InvalidateVisual();
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            Point pos = e.GetPosition(this);
            if (_drag < 0)
            {
                int h = HitTest(pos);
                if (h != _hover)
                {
                    _hover = h;
                    Cursor = h >= 0 ? new Cursor(StandardCursorType.Hand) : new Cursor(StandardCursorType.Cross);
                    InvalidateVisual();
                }
                return;
            }

            // between its neighbours (in x order), so a point never jumps past another and the slots stay sorted
            Vector2 v = ToValue(pos);
            float lo = 0f, hi = 1f;
            for (int i = 0; i < _points.Count; i++)
            {
                if (i == _drag)
                    continue;
                if (_points[i].X <= _points[_drag].X)
                    lo = Math.Max(lo, _points[i].X + EffectData.MinGap * 2f);
                else
                    hi = Math.Min(hi, _points[i].X - EffectData.MinGap * 2f);
            }
            v.X = Math.Clamp(v.X, lo, Math.Max(lo, hi));
            _points[_drag] = v;
            _row.DragTo(v);
            InvalidateVisual();
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            if (_drag < 0)
                return;
            _drag = -1;
            e.Pointer.Capture(null);
            _row.EndDrag();
            InvalidateVisual();
        }

        protected override void OnPointerExited(PointerEventArgs e)
        {
            base.OnPointerExited(e);
            if (_drag < 0 && _hover >= 0)
            {
                _hover = -1;
                InvalidateVisual();
            }
        }
    }
}
