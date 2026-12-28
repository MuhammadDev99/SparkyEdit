namespace SparkyEdit.EffectControlsPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using SparkyEdit.Features;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;

/// <summary>Where one card (effect section) sits in the lane canvas, in the canvas' own coordinates.</summary>
internal sealed record LaneSection(double Top, double Height, double HeaderHeight, EffectRef Fx, string Name);

/// <summary>One keyframe lane: lines up with the first line of a parameter row. Keys are CLIP-LOCAL and belong to the first selected clip.</summary>
internal sealed record LaneRow(
    EffectRef Fx,
    string Key,
    double Y,
    double Height,
    IReadOnlyList<Keyframe> Keys,
    bool Animated,
    bool Interpolable,
    bool Editable,
    bool Dormant, // keyframing is off for this parameter: keys are drawn dimmed and are not editable
    string Label, // parameter name (menu)
    string EffectName, // effect name (menu)
    // Speed graph track (GraphHeight 0 = closed). Everything below is only used to draw / edit the graph.
    double GraphY = 0, // top of the track, in the canvas' coordinates
    double GraphHeight = 0,
    ParamKind Kind = ParamKind.Number,
    ParamValue Value = default, // the value shown now (what a parameter without keys is, for the whole clip)
    double SoftLow = 0, // the parameter's usual range: a flat graph gets a scale of a tenth of it
    double SoftHigh = 1,
    double Min = double.NegativeInfinity, // hard limits: a dragged dot cannot leave them
    double Max = double.PositiveInfinity,
    int Decimals = 1,
    string Unit = ""
);

/// <summary>
/// The keyframe lanes, drawn by Veldrid in ONE native control (a window of the panel's scrolling content: the rows scroll, the panel hands
/// this control their positions relative to it, see <see cref="SetLayout"/>).
///   Wheel            scrolls the rows up / down; Shift+wheel pans the lanes sideways; Ctrl (or Alt)+wheel zooms (the timeline's convention).
///   Ruler (top)      click / drag = move the playhead; double-click = fit the clip.
///   Diamond / square a key (diamond = Linear to the next key, square = Hold). Click selects, Ctrl / Shift adds, drag moves,
///                    Alt+drag duplicates (the originals stay), Delete removes, right-click = Linear / Hold / Delete, Ctrl+A selects all,
///                    Esc cancels a drag. The line that runs on from a key to the next one is part of that key: hovering / clicking /
///                    dragging it is the same as doing it on the key itself. Double-click a key or its line (or right-click it, "Speed curve...")
///                    opens the speed curve of the segment that starts there; segments with a curve show their speed as a profile above the line.
///   Empty lane       drag = marquee select. (There is no double-click to add a key.)
/// The canvas keeps no edit state: it reports what the user wants, the panel turns it into one command (one undo step) and the
/// new keys come back through the model. Only a drag in progress is drawn from local state.
///
/// Split in three: this file (data in, events out, input logic, menu), .Graph (speed graph hit tests and edits), .Host (native window,
/// Win32 input, frame loop). Nothing here draws: <see cref="KeyframeSceneBuilder"/> turns <see cref="KeyframeViewState"/> into a scene and
/// <see cref="VeldridKeyframeRenderer"/> draws the scene.
/// </summary>
internal sealed partial class KeyframeLaneCanvas : NativeControlHost
{
    public const double RulerHeight = KeyframeViewState.RulerHeight;

    private const double HitRadius = KeyframeViewState.HitRadius;
    private const double LineHitHalfHeight = 6; // how far above / below the line between two keys still counts as on it (the line belongs to its key)
    private const double SnapPx = 8; // how close (screen px) a dragged key / the playhead must come to a target to be pulled onto it

    private readonly KeyframeViewState _s = new();

    // ---- state aliases (the logic below reads like it always did; the data lives in the view state the scene is built from) ----
    private IReadOnlyList<LaneSection> _sections => _s.Sections;
    private IReadOnlyList<LaneRow> _rows => _s.Rows;
    private int _duration => _s.Duration;
    private int _playhead { get => _s.Playhead; set => _s.Playhead = value; }
    private bool _readOnly => _s.ReadOnly;
    private double _ppf { get => _s.Ppf; set => _s.Ppf = value; }
    private double _scroll { get => _s.Scroll; set => _s.Scroll = value; }
    private bool _userZoomed { get => _s.UserZoomed; set => _s.UserZoomed = value; }
    private HashSet<KeyRef> _selected => _s.Selected;
    private HashSet<KeyRef> _editedSegments => _s.EditedSegments;
    private (int Row, int Key)? _hover { get => _s.Hover; set => _s.Hover = value; }
    private (int Row, int Key)? _graphHover { get => _s.GraphHover; set => _s.GraphHover = value; }
    private (int Row, int Seg, int Handle)? _graphHandleHover { get => _s.GraphHandleHover; set => _s.GraphHandleHover = value; }
    private (int Row, int Seg)? _graphSegHover { get => _s.GraphSegHover; set => _s.GraphSegHover = value; }
    private (EffectRef Fx, string Key)? _activeRow { get => _s.ActiveRow; set => _s.ActiveRow = value; }
    private KeyframeDrag _drag { get => _s.Drag; set => _s.Drag = value; }
    private bool _dragMoved { get => _s.DragMoved; set => _s.DragMoved = value; }
    private bool _dragCopy { get => _s.DragCopy; set => _s.DragCopy = value; }
    private int _dragDelta { get => _s.DragDelta; set => _s.DragDelta = value; }
    private int? _snapFrame { get => _s.SnapFrame; set => _s.SnapFrame = value; }
        private Point _marqueeEnd { get => _s.MarqueeEnd; set => _s.MarqueeEnd = value; }
    private KeyRef _graphKey { get => _s.GraphKey; set => _s.GraphKey = value; }
    private KeyRef _curveSeg { get => _s.CurveSeg; set => _s.CurveSeg = value; }
    private int _curveHandle { get => _s.CurveHandle; set => _s.CurveHandle = value; }
    private List<CurveHandle>? _curveHandles { get => _s.CurveHandles; set => _s.CurveHandles = value; }

    private double X(double frame) => _s.X(frame);

    private double FrameAt(double x) => _s.FrameAt(x);

    private int ClampFrame(double frame) => _s.ClampFrame(frame);

    // ---- interaction bookkeeping that is not drawn ----
    private double _dragStartX;
    private KeyRef? _pressedKey;
    private bool _pressedWasSelected;
    private bool _marqueeAdditive;
    private int _snapOffset;
    private bool _curveMoved;

    // ---- events out ----
    public event Action<int>? PlayheadRequested; // clip-local time (shared by all selected clips)
    public event Action<IReadOnlyList<KeyRef>, int>? MoveRequested;
    public event Action<IReadOnlyList<KeyRef>, int>? DuplicateRequested; // alt-drag: copies, delta frames later
    public event Action<double>? VerticalScrollRequested; // wheel notches (positive = up) for the panel's scroll viewer
    public event Action<double>? ZoomRequested; // zoom factor (> 1 = in): the zoom belongs to the clips timeline, the lanes follow it (see SetTimelineView)
    public event Action? ZoomToFitRequested;
    public event Action<IReadOnlyList<KeyRef>>? DeleteRequested;
    public event Action<IReadOnlyList<KeyRef>, Interpolation>? InterpolationRequested;
    public event Action<EffectRef, string>? RowPressed; // a press on a parameter's lane: that parameter becomes the active one
    public event Action<EffectRef?, string?>? ClearKeysRequested; // (fx, key) = one lane; (fx, null) = one effect; (null, null) = everything
    public event Action<IReadOnlyList<KeyRef>, Point>? SpeedCurveEditorRequested; // the keys whose following segments to shape; pointer position in THIS canvas
    public event Action<IReadOnlyList<KeyRef>, SpeedCurve?>? SpeedCurveRequested; // a ready-made curve (null = constant speed) for the segments after these keys

    public KeyframeLaneCanvas()
    {
        Focusable = true;
        ClipToBounds = true;
        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch;
        InitHost();
    }

    // ---- data in ----

    /// <summary>The parameter the keyboard shortcuts act on: its lane gets a faint band, like its row on the left.</summary>
    public void SetActiveRow(EffectRef fx, string key)
    {
        if (_activeRow is { } a && a.Fx == fx && a.Key == key)
            return;
        _activeRow = (fx, key);
        Invalidate();
    }

    /// <summary>Marks the segments the speed curve editor is open on (null / empty = none).</summary>
    public void SetEditedSegments(IEnumerable<KeyRef>? keys)
    {
        _editedSegments.Clear();
        if (keys != null)
        {
            foreach (KeyRef k in keys)
                _editedSegments.Add(k);
        }
        Invalidate();
    }

    /// <summary>
    /// Live preview while a handle of the speed curve panel is dragged: the edited segments are drawn with this curve (null = straight line)
    /// before anything is committed. <paramref name="active"/> false ends the preview (the model's curves are drawn again).
    /// </summary>
    public void SetCurvePreview(bool active, SpeedCurve? curve)
    {
        _s.HasCurvePreview = active;
        _s.CurvePreview = active ? curve : null;
        Invalidate();
    }

    /// <summary>The x position (in this canvas) of a clip-local frame.</summary>
    public double FrameToX(double frame) => X(frame);

    /// <summary>
    /// Frame rate of the timeline, where the clip starts on it, and whether the ruler shows timeline ("global") time or time inside
    /// the clip ("local"). Only the labels change: every frame number the canvas reports stays CLIP-LOCAL.
    /// </summary>
    public void SetTime(int fps, int clipStart, bool globalTime)
    {
        fps = fps > 0 ? fps : 30;
        if (_s.Fps == fps && _s.ClipStart == clipStart && _s.GlobalTime == globalTime)
            return;
        _s.Fps = fps;
        _s.ClipStart = clipStart;
        _s.GlobalTime = globalTime;
        Invalidate();
    }

    /// <param name="rulerTop">Where the ruler strip starts in this canvas (the rows scroll under the fixed window, the ruler goes with them: 0 or negative).</param>
    public void SetLayout(IReadOnlyList<LaneSection> sections, IReadOnlyList<LaneRow> rows, int duration, int playheadLocal, bool readOnly, double rulerTop = 0)
    {
        _s.Sections = sections;
        _s.Rows = rows;
        _s.Playhead = playheadLocal;
        _s.ReadOnly = readOnly;
        _s.RulerTop = rulerTop;
        duration = Math.Max(1, duration);
        SyncSize();

        if (duration != _s.FittedDuration)
        {
            _s.Duration = duration;
            _s.FittedDuration = duration;
            _s.UserZoomed = false;
            _s.Scroll = 0; // another clip: start at its first frame
            _selected.Clear();
        }
        else
        {
            _s.Duration = duration;
        }

        ApplyView();
        Invalidate();
    }

    /// <summary>Lightweight playhead-only update (e.g. while scrubbing the main timeline): moves the playhead line without rebuilding rows.</summary>
    public void SetPlayhead(int playheadLocal)
    {
        if (_s.Playhead == playheadLocal)
            return;
        _s.Playhead = playheadLocal;
        Invalidate();
    }

    /// <summary>
    /// The lanes use the clips timeline's zoom (pixels per frame, exactly). They scroll only when the user does; the playhead is not kept in the middle.
    /// <paramref name="rangeMin"/> / <paramref name="rangeMax"/> = the first / last clip-local frame the timeline can show.
    /// </summary>
    public void SetTimelineView(double ppf, double rangeMin, double rangeMax)
    {
        ppf = Math.Max(0.001, ppf);
        if (_s.LinkedToTimeline && Math.Abs(_s.TimelinePpf - ppf) < 1e-9 && _s.RangeMin == rangeMin && _s.RangeMax == rangeMax)
            return;

        bool first = !_s.LinkedToTimeline;
        _s.LinkedToTimeline = true;
        _s.TimelinePpf = ppf;
        _s.RangeMin = rangeMin;
        _s.RangeMax = rangeMax;
        if (first)
        {
            _s.Ppf = ppf;
            _s.Scroll = 0; // the clip starts at the left edge
        }
        ApplyView();
        Invalidate();
    }

    /// <summary>
    /// Brings the view in line with the timeline: the same zoom (pixels per frame). The scroll stays where the user left it, like the timeline's, and only follows a zoom:
    /// the playhead (or, when it is off screen, the middle of the view) stays at the same place on screen while the scale changes.
    /// </summary>
    private void ApplyView()
    {
        if (!_s.LinkedToTimeline)
        {
            if (!_s.UserZoomed)
                _s.Fit();
            _s.ClampScroll();
            return;
        }

        if (Math.Abs(_s.Ppf - _s.TimelinePpf) > 1e-9)
        {
            double oldVisibleFrames = _s.Visible / _s.Ppf;
            double anchorFrame = _s.Playhead >= _s.Scroll && _s.Playhead <= _s.Scroll + oldVisibleFrames ? _s.Playhead : _s.Scroll + (oldVisibleFrames / 2.0);
            double anchorX = _s.X(anchorFrame);
            _s.Ppf = _s.TimelinePpf;
            _s.Scroll = anchorFrame - ((anchorX - KeyframeViewState.Pad) / _s.Ppf);
        }
        _s.ClampScroll();
    }

    /// <summary>Only the position of the content changed (the rows scrolled): cheaper than a full <see cref="SetLayout"/>.</summary>
    public void SetScrollPosition(IReadOnlyList<LaneSection> sections, IReadOnlyList<LaneRow> rows, double rulerTop)
    {
        _s.Sections = sections;
        _s.Rows = rows;
        _s.RulerTop = rulerTop;
        Invalidate();
    }

    /// <summary>Keeps the view state's size in step with the control (logical pixels) and refits when the zoom is still "fit".</summary>
    private void SyncSize()
    {
        if (Bounds.Width <= 0 || Bounds.Height <= 0)
            return;
        if (Math.Abs(_s.Width - Bounds.Width) < 0.01 && Math.Abs(_s.Height - Bounds.Height) < 0.01)
            return;
        _s.Width = Bounds.Width;
        _s.Height = Bounds.Height;
        ApplyView();
    }

    // ---- magnet ----

    /// <summary>Magnet: dragged keys snap to the playhead, other keys and the clip's first / last frame. Holding Ctrl ignores it. (The scrubbed playhead is separate: it snaps only while Ctrl is held.)</summary>
    public bool MagnetEnabled { get; set; } = true;

    private bool MagnetActive(KeyModifiers mods) => MagnetEnabled && !mods.HasFlag(KeyModifiers.Control);

    /// <summary>Frames a drag can snap to. Keys that move with the drag are no targets (unless the drag copies them: then the originals stay).</summary>
    private List<int> SnapTargets(bool includeSelectedKeys, bool includePlayhead)
    {
        var targets = new List<int> { 0, _duration - 1 };
        if (includePlayhead && _playhead >= 0 && _playhead <= _duration - 1)
            targets.Add(_playhead);
        foreach (LaneRow row in _rows)
        {
            foreach (Keyframe k in row.Keys)
            {
                if (includeSelectedKeys || !_selected.Contains(new KeyRef(row.Fx, row.Key, k.Frame)))
                    targets.Add(k.Frame);
            }
        }
        return targets;
    }

    /// <summary>The offset (in frames) that brings <paramref name="frame"/> onto the nearest target within reach; null = nothing close enough.</summary>
    private static int? NearestSnap(double frame, List<int> targets, double ppf)
    {
        int? best = null;
        double bestDist = SnapPx / ppf;
        foreach (int t in targets)
        {
            double d = Math.Abs(t - frame);
            if (d <= bestDist)
            {
                bestDist = d;
                best = t;
            }
        }
        return best;
    }


    // ---- hit testing ----

    /// <summary>
    /// The key under the point: (row, key index). The line that runs on from a key to the next one counts as part of that key
    /// (it returns the key the line starts at), so hovering, pressing and dragging the line is the same as doing it on the key.
    /// A key's own marker wins where the two overlap.
    /// </summary>
    private (int Row, int Key)? KeyAt(Point p)
    {
        for (int r = 0; r < _rows.Count; r++)
        {
            LaneRow row = _rows[r];
            if (!row.Editable || p.Y < row.Y || p.Y > row.Y + row.Height)
                continue;

            double cy = row.Y + (row.Height / 2);
            int best = -1;
            double bestDist = HitRadius;
            for (int i = 0; i < row.Keys.Count; i++)
            {
                double dx = Math.Abs(X(row.Keys[i].Frame) - p.X);
                double dy = Math.Abs(cy - p.Y);
                double d = Math.Max(dx, dy);
                if (d <= bestDist)
                {
                    bestDist = d;
                    best = i;
                }
            }
            if (best >= 0)
                return (r, best);

            // Not on a marker: on the line in front of one? (only where a line is drawn: not for a dormant lane, not between two equal values)
            if (row.Dormant || Math.Abs(cy - p.Y) > LineHitHalfHeight)
                continue;
            for (int i = 0; i + 1 < row.Keys.Count; i++)
            {
                if (p.X >= X(row.Keys[i].Frame) && p.X <= X(row.Keys[i + 1].Frame))
                    return KeyframeViewState.IsFlat(row.Keys[i], row.Keys[i + 1]) ? null : (r, i);
            }
        }
        return null;
    }

    /// <summary>The segment under the pointer, named by its first key: between two keys of an editable, interpolable lane. null = not over one.</summary>
    private KeyRef? SegmentAt(Point p)
    {
        if (p.Y < _s.RulerBottom)
            return null;
        int r = RowAt(p);
        if (r < 0)
            return null;

        LaneRow row = _rows[r];
        if (!row.Editable || !row.Interpolable || row.Dormant)
            return null;
        for (int i = 0; i + 1 < row.Keys.Count; i++)
        {
            if (p.X >= X(row.Keys[i].Frame) && p.X <= X(row.Keys[i + 1].Frame))
                return new KeyRef(row.Fx, row.Key, row.Keys[i].Frame);
        }
        return null;
    }

    /// <summary>True when the key starts a segment (it is not its lane's last key) of a parameter that can be interpolated and edited.</summary>
    private bool StartsSegment(KeyRef key)
    {
        foreach (LaneRow row in _rows)
        {
            if (row.Fx != key.Fx || row.Key != key.Key)
                continue;
            if (!row.Editable || !row.Interpolable || row.Dormant)
                return false;
            for (int i = 0; i + 1 < row.Keys.Count; i++)
            {
                if (row.Keys[i].Frame == key.Frame)
                    return true;
            }
            return false;
        }
        return false;
    }

    private int RowAt(Point p)
    {
        for (int r = 0; r < _rows.Count; r++)
        {
            if (p.Y >= _rows[r].Y && p.Y <= _rows[r].Y + _rows[r].Height)
                return r;
        }
        return -1;
    }

    private KeyRef RefOf((int Row, int Key) hit)
    {
        LaneRow row = _rows[hit.Row];
        return new KeyRef(row.Fx, row.Key, row.Keys[hit.Key].Frame);
    }

    private List<KeyRef> SelectedRefs()
    {
        var list = new List<KeyRef>();
        foreach (LaneRow row in _rows)
        {
            foreach (Keyframe k in row.Keys)
            {
                var r = new KeyRef(row.Fx, row.Key, k.Frame);
                if (_selected.Contains(r))
                    list.Add(r);
            }
        }
        return list;
    }

    // ---- pointer (the host forwards Win32 messages as plain values) ----

    /// <summary>A mouse button went down. <paramref name="clickCount"/> counts repeated clicks (2 = double-click).</summary>
    private void HandlePress(Point p, MouseButton button, KeyModifiers mods, int clickCount)
    {
        if (ContextMenuPortal.Instance.IsOpen)
            ContextMenuPortal.Instance.Close();
        SparkyContext.FocusedPanel = AppPanel.Effects;
        bool additive = mods.HasFlag(KeyModifiers.Control) || mods.HasFlag(KeyModifiers.Shift);

        if (p.Y >= _s.RulerBottom)
        {
            int pressedRow = RowAt(p);
            if (pressedRow < 0)
                pressedRow = GraphRowAt(p); // a press in a speed graph also makes its parameter the active one
            if (pressedRow >= 0)
                RowPressed?.Invoke(_rows[pressedRow].Fx, _rows[pressedRow].Key);
        }

        if (button == MouseButton.Right)
        {
            // The menu opens anywhere on the canvas; what does not apply under the pointer is disabled
            LaneRow? under = null;
            KeyRef? segment = null; // right-click between two keys: the speed curve items act on THAT segment (the selection is left alone)
            if (!_readOnly && GraphHandleAt(p) is { } handleHit)
            {
                // Right-click on a curve handle removes it (no menu), like in the speed curve card
                RemoveCurveHandle(_rows[handleHit.Row], handleHit.Seg, handleHit.Handle);
                return;
            }

            if (!_readOnly && GraphKeyAt(p) is { } graphHit)
            {
                LaneRow graphRow = _rows[graphHit.Row];
                var graphKey = new KeyRef(graphRow.Fx, graphRow.Key, graphRow.Keys[graphHit.Key].Frame);
                if (!_selected.Contains(graphKey))
                {
                    _selected.Clear();
                    _selected.Add(graphKey);
                    Invalidate();
                }
                under = graphRow;
                segment = null;
            }
            else if (!_readOnly && KeyAt(p) is { } hit)
            {
                KeyRef key = RefOf(hit);
                if (!_selected.Contains(key))
                {
                    _selected.Clear();
                    _selected.Add(key);
                    Invalidate();
                }
                under = _rows[hit.Row];
            }
            else if (p.Y >= _s.RulerBottom && RowAt(p) is >= 0 and var r)
            {
                under = _rows[r];
                if (!_readOnly)
                    segment = SegmentAt(p);
            }
            else if (p.Y >= _s.RulerBottom && GraphRowAt(p) is >= 0 and var gr)
            {
                under = _rows[gr]; // empty space in a speed graph: the menu acts on that parameter ...
                if (!_readOnly && GraphSegmentAt(p) is { } graphSeg)
                    segment = KeyframeViewState.SegKey(_rows[graphSeg.Row], graphSeg.Seg); // ... and the speed curve items on the segment under the pointer
            }
            ShowKeyMenu(under, SectionAt(p), segment, p);
            return;
        }

        if (button != MouseButton.Left)
            return;

        // Ruler: playhead
        if (p.Y < _s.RulerBottom)
        {
            if (clickCount == 2)
            {
                if (_s.LinkedToTimeline)
                {
                    ZoomToFitRequested?.Invoke(); // the zoom is the timeline's
                    return;
                }
                _userZoomed = false;
                _s.Fit();
                Invalidate();
                return;
            }
            _drag = KeyframeDrag.Playhead;
            RequestPlayhead(ScrubFrame(FrameAt(p.X), mods));
            return;
        }

        if (_readOnly)
            return;

        if (BeginGraphPress(p, clickCount, additive))
            return;

        if (KeyAt(p) is { } clicked)
        {
            KeyRef key = RefOf(clicked);
            _pressedKey = key;
            _pressedWasSelected = _selected.Contains(key);
            if (additive)
            {
                if (!_selected.Remove(key))
                    _selected.Add(key);
            }
            else if (!_pressedWasSelected)
            {
                _selected.Clear();
                _selected.Add(key);
            }

            if (clickCount == 2 && !additive && StartsSegment(key))
            {
                // Double-click on a key: the speed curve of the segment that starts there
                SpeedCurveEditorRequested?.Invoke([key], p);
                Invalidate();
                return;
            }

            _drag = KeyframeDrag.Keys;
            _dragStartX = p.X;
            _dragDelta = 0;
            _dragMoved = false;
            _dragCopy = false;
            Invalidate();
            return;
        }

        // Empty space: marquee
        _marqueeAdditive = additive;
        if (!additive)
            _selected.Clear();
        _drag = KeyframeDrag.Marquee;
        _s.BeginMarquee(p);
        Invalidate();
    }

    /// <summary>
    /// Playhead scrubbing: a mouse reports far more moves than there are frames, so only a CHANGED frame goes to the model (each one is a
    /// state change that refreshes the whole panel), and the red line is drawn from here at once instead of waiting for that round trip.
    /// </summary>
    private void RequestPlayhead(int frame)
    {
        if (frame == _playhead)
            return;
        _playhead = frame;
        PlayheadRequested?.Invoke(frame);
        Invalidate();
    }

    /// <summary>
    /// The frame the playhead goes to while scrubbing at <paramref name="at"/>. Holding Ctrl snaps it to the keys and the clip's first / last frame
    /// (the amber guide shows where it landed); without Ctrl the scrub is free.
    /// </summary>
    private int ScrubFrame(double at, KeyModifiers mods)
    {
        _snapFrame = mods.HasFlag(KeyModifiers.Control)
            ? NearestSnap(at, SnapTargets(includeSelectedKeys: true, includePlayhead: false), _ppf)
            : null;
        return ClampFrame(_snapFrame ?? at);
    }

    private void HandleMove(Point p, KeyModifiers mods)
    {
        switch (_drag)
        {
            case KeyframeDrag.Playhead:
            {
                RequestPlayhead(ScrubFrame(FrameAt(p.X), mods));
                return;
            }

            case KeyframeDrag.Keys:
            {
                _dragCopy = mods.HasFlag(KeyModifiers.Alt);
                if (!_dragMoved && Math.Abs(p.X - _dragStartX) < 3)
                    return;
                _dragMoved = true;

                int min = int.MaxValue;
                int max = int.MinValue;
                foreach (KeyRef k in _selected)
                {
                    min = Math.Min(min, k.Frame);
                    max = Math.Max(max, k.Frame);
                }
                int delta = (int)Math.Round((p.X - _dragStartX) / _ppf, MidpointRounding.AwayFromZero);

                // Magnet: the moving key that comes closest to a target decides the offset
                _snapFrame = null;
                if (MagnetActive(mods))
                {
                    List<int> targets = SnapTargets(includeSelectedKeys: _dragCopy, includePlayhead: true);
                    double bestDist = SnapPx / _ppf;
                    foreach (KeyRef k in _selected)
                    {
                        if (NearestSnap(k.Frame + delta, targets, _ppf) is { } hit && Math.Abs(hit - (k.Frame + delta)) <= bestDist)
                        {
                            bestDist = Math.Abs(hit - (k.Frame + delta));
                            _snapFrame = hit;
                            _snapOffset = hit - k.Frame;
                        }
                    }
                    if (_snapFrame != null)
                        delta = _snapOffset;
                }

                if (min != int.MaxValue)
                {
                    int clamped = Math.Clamp(delta, -min, Math.Max(-min, (_duration - 1) - max));
                    if (clamped != delta)
                        _snapFrame = null; // the edge stopped it, not the target
                    delta = clamped;
                }
                _dragDelta = delta;
                Invalidate();
                return;
            }

            case KeyframeDrag.Marquee:
                _marqueeEnd = p;
                Invalidate();
                return;

            case KeyframeDrag.GraphKey:
                GraphDragMoved(mods, p);
                return;

            case KeyframeDrag.CurveHandle:
                CurveDragMoved(mods, p);
                return;
        }

        (int Row, int Key)? hover = _readOnly ? null : KeyAt(p);
        bool graphChanged = UpdateGraphHover(_readOnly ? null : p);
        if (hover != _hover || graphChanged)
        {
            _hover = hover;
            _wantHandCursor = hover != null || GraphHoverInteractive;
            Invalidate();
        }
    }

    private void HandlePointerLeft()
    {
        if (_drag != KeyframeDrag.None)
            return;
        bool graphHad = ClearGraphHover();
        if (_hover != null || graphHad)
        {
            _hover = null;
            _wantHandCursor = false;
            Invalidate();
        }
    }

    private void HandleRelease(KeyModifiers mods)
    {
        KeyframeDrag drag = _drag;
        _drag = KeyframeDrag.None;
        _snapFrame = null;

        switch (drag)
        {
            case KeyframeDrag.Keys:
                FinishKeyDrag(mods);
                break;

            case KeyframeDrag.Marquee:
                FinishMarquee();
                break;

            case KeyframeDrag.GraphKey:
                FinishGraphDrag(mods);
                break;

            case KeyframeDrag.CurveHandle:
                FinishCurveDrag();
                break;
        }
        ApplyView(); // the scroll was frozen during the drag: the playhead goes back to the middle
        Invalidate();
    }

    /// <summary>The mouse capture was taken away mid-drag (another window came up): drop the drag without committing anything.</summary>
    private void HandleCaptureLost()
    {
        if (_drag == KeyframeDrag.None)
            return;
        _drag = KeyframeDrag.None;
        _snapFrame = null;
        _dragMoved = false;
        _dragCopy = false;
        _dragDelta = 0;
        ResetCurveDrag();
        ApplyView();
        Invalidate();
    }

    private void FinishKeyDrag(KeyModifiers mods)
    {
        bool moved = _dragMoved && _dragDelta != 0;
        bool copy = mods.HasFlag(KeyModifiers.Alt); // Alt at the moment of release decides: move or duplicate
        int delta = _dragDelta;
        _dragMoved = false;
        _dragCopy = false;
        _dragDelta = 0;

        if (moved)
        {
            List<KeyRef> keys = SelectedRefs();
            // The moved (or copied) keys stay selected at their new frames; after a duplicate the originals are left behind, deselected
            var next = new List<KeyRef>(keys.Count);
            foreach (KeyRef k in keys)
                next.Add(k with { Frame = k.Frame + delta });
            _selected.Clear();
            foreach (KeyRef k in next)
                _selected.Add(k);
            if (copy)
                DuplicateRequested?.Invoke(keys, delta);
            else
                MoveRequested?.Invoke(keys, delta);
        }
        else if (_pressedKey is { } pressed && _pressedWasSelected && !mods.HasFlag(KeyModifiers.Control) && !mods.HasFlag(KeyModifiers.Shift))
        {
            // A plain click on a key of a multi-selection: narrow it to that key
            _selected.Clear();
            _selected.Add(pressed);
        }
        _pressedKey = null;
    }

    private void FinishMarquee()
    {
        Rect rect = _s.MarqueeRect();
        if (rect.Width < 2 && rect.Height < 2)
            return;

        if (!_marqueeAdditive)
            _selected.Clear();

        foreach (LaneRow row in _rows)
        {
            if (!row.Editable)
                continue;
            double cy = row.Y + (row.Height / 2);
            foreach (Keyframe k in row.Keys)
            {
                if (rect.Contains(new Point(X(k.Frame), cy)) || _s.KeyInGraphRect(row, k, rect))
                    _selected.Add(new KeyRef(row.Fx, row.Key, k.Frame));
            }
        }
    }

    private void HandleWheel(Point pos, double deltaX, double deltaY, KeyModifiers mods)
    {
        // Wheel = up / down (the rows scroll), Shift+wheel = sideways (the lanes pan), Ctrl (or Alt)+wheel = zoom.
        // A sideways wheel / trackpad swipe reports X and always pans sideways.
        bool zoom = mods.HasFlag(KeyModifiers.Control) || mods.HasFlag(KeyModifiers.Alt);
        double delta = Math.Abs(deltaX) > Math.Abs(deltaY) ? deltaX : deltaY;
        if (delta == 0)
            return;

        if (zoom && _s.LinkedToTimeline)
        {
            ZoomRequested?.Invoke(delta > 0 ? 1.25 : 0.8); // the clips timeline zooms, these lanes follow (SetTimelineView)
        }
        else if (zoom)
        {
            double x = pos.X;
            double anchor = FrameAt(x);
            double factor = delta > 0 ? 1.2 : 1.0 / 1.2;
            _ppf = Math.Clamp(_ppf * factor, _s.FitPpf, 80);
            _userZoomed = _ppf > _s.FitPpf * 1.001;
            _scroll = anchor - ((x - KeyframeViewState.Pad) / _ppf);
            _s.ClampScroll();
            Invalidate();
        }
        else if (mods.HasFlag(KeyModifiers.Shift) || Math.Abs(deltaX) > Math.Abs(deltaY))
        {
            _scroll -= delta * 40 / _ppf;
            _s.ClampScroll();
            Invalidate();
        }
        else
        {
            VerticalScrollRequested?.Invoke(delta);
        }
    }

    // ---- actions the panel's shortcuts call ----

    /// <summary>Zoom in (factor &gt; 1) or out around the playhead (or the middle of the view when the playhead is off screen).</summary>
    public void ZoomBy(double factor)
    {
        if (_s.LinkedToTimeline)
        {
            ZoomRequested?.Invoke(factor);
            return;
        }

        double anchorFrame = _playhead >= _scroll && _playhead <= _scroll + (_s.Visible / _ppf) ? _playhead : _scroll + (_s.Visible / _ppf / 2);
        double x = X(anchorFrame);
        _ppf = Math.Clamp(_ppf * factor, _s.FitPpf, 80);
        _userZoomed = _ppf > _s.FitPpf * 1.001;
        _scroll = anchorFrame - ((x - KeyframeViewState.Pad) / _ppf);
        _s.ClampScroll();
        Invalidate();
    }

    public void ZoomToFit()
    {
        if (_s.LinkedToTimeline)
        {
            ZoomToFitRequested?.Invoke();
            return;
        }

        _userZoomed = false;
        _s.Fit();
        Invalidate();
    }

    /// <summary>The selected keys that exist now (clip-local frames).</summary>
    public IReadOnlyList<KeyRef> GetSelectedKeys() => SelectedRefs();

    /// <summary>Replaces the selection (an empty list clears it). Used after a paste, whose new keys come back through the model a moment later.</summary>
    public void SelectKeys(IEnumerable<KeyRef> keys)
    {
        _selected.Clear();
        foreach (KeyRef k in keys)
            _selected.Add(k);
        Invalidate();
    }

    /// <summary>Deletes the selected keys. false = nothing was selected.</summary>
    public bool DeleteSelected()
    {
        if (_readOnly)
            return false;
        List<KeyRef> keys = SelectedRefs();
        if (keys.Count == 0)
            return false;
        _selected.Clear();
        DeleteRequested?.Invoke(keys);
        Invalidate();
        return true;
    }

    // ---- keyboard ----

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        switch (e.Key)
        {
            case Key.Delete:
            case Key.Back:
                if (!_readOnly)
                {
                    List<KeyRef> keys = SelectedRefs();
                    if (keys.Count > 0)
                    {
                        _selected.Clear();
                        DeleteRequested?.Invoke(keys);
                    }
                }
                e.Handled = true;
                break;

            case Key.A when e.KeyModifiers.HasFlag(KeyModifiers.Control):
                _selected.Clear();
                foreach (LaneRow row in _rows)
                {
                    if (!row.Editable)
                        continue;
                    foreach (Keyframe k in row.Keys)
                        _selected.Add(new KeyRef(row.Fx, row.Key, k.Frame));
                }
                Invalidate();
                e.Handled = true;
                break;

            case Key.Escape:
                if (_drag != KeyframeDrag.None)
                {
                    _drag = KeyframeDrag.None;
                    _dragMoved = false;
                    _dragCopy = false;
                    _dragDelta = 0;
                    _snapFrame = null;
                    ResetCurveDrag();
                    ReleaseMouse();
                }
                else
                {
                    _selected.Clear();
                }
                Invalidate();
                e.Handled = true;
                break;
        }
    }

    // ---- menu ----

    private LaneSection? SectionAt(Point p)
    {
        foreach (LaneSection s in _sections)
        {
            if (p.Y >= s.Top && p.Y <= s.Top + s.Height)
                return s;
        }
        return null;
    }

    /// <summary>
    /// The right-click menu, shown anywhere on the canvas. Linear / Hold / Delete keyframe act on the selected keys; the speed curve items act on the segment under the pointer, or after the selected keys; the delete scopes
    /// (track = the lane under the pointer, effect = the card under the pointer, everything) are disabled when nothing applies there.
    /// </summary>
    private void ShowKeyMenu(LaneRow? row, LaneSection? section, KeyRef? segment, Point laneAt)
    {
        TopLevel? top = TopLevel.GetTopLevel(this);
        if (top == null)
            return;

        bool canEdit = !_readOnly;
        List<KeyRef> keys = canEdit ? SelectedRefs() : [];
        if (row is { Editable: false })
            keys = [];

        bool interpolable = keys.Count > 0;
        foreach (KeyRef k in keys)
        {
            foreach (LaneRow other in _rows)
            {
                if (other.Fx == k.Fx && other.Key == k.Key && !other.Interpolable)
                    interpolable = false;
            }
        }

        // Speed curve: the segment under the pointer, else the segments that start at the selected keys
        var curveKeys = new List<KeyRef>();
        if (canEdit)
        {
            if (segment is { } seg)
            {
                curveKeys.Add(seg);
            }
            else
            {
                foreach (KeyRef k in keys)
                {
                    if (StartsSegment(k))
                        curveKeys.Add(k);
                }
            }
        }
        bool canCurve = curveKeys.Count > 0;

        EffectRef? fx = row?.Fx ?? section?.Fx;
        string effectName = row?.EffectName ?? section?.Name ?? "effect";
        bool laneHasKeys = canEdit && row is { Keys.Count: > 0 };
        bool effectHasKeys = false;
        bool anyKeys = false;
        foreach (LaneRow other in _rows)
        {
            if (other.Keys.Count == 0)
                continue;
            anyKeys = true;
            effectHasKeys |= fx is { } f && other.Fx == f;
        }
        effectHasKeys &= canEdit;
        anyKeys &= canEdit;

        var items = new List<ContextMenuOption>
        {
            new() { Text = "Linear (diamond)", Icon = MenuIcon.Diamond, IsEnabled = interpolable, OnSelected = () => InterpolationRequested?.Invoke(keys, Interpolation.Linear) },
            new() { Text = "Hold (square)", Icon = MenuIcon.Square, IsEnabled = keys.Count > 0, OnSelected = () => InterpolationRequested?.Invoke(keys, Interpolation.Hold) },
            ContextMenuOption.Separator,
            new() { Text = "Speed curve...", Icon = MenuIcon.Curve, IsEnabled = canCurve, OnSelected = () => SpeedCurveEditorRequested?.Invoke(curveKeys, laneAt) },
            new() { Text = "Speed: Ease in", IsEnabled = canCurve, OnSelected = () => SpeedCurveRequested?.Invoke(curveKeys, SpeedCurvePresets.Find("Ease in")) },
            new() { Text = "Speed: Ease out", IsEnabled = canCurve, OnSelected = () => SpeedCurveRequested?.Invoke(curveKeys, SpeedCurvePresets.Find("Ease out")) },
            new() { Text = "Speed: Ease in-out", IsEnabled = canCurve, OnSelected = () => SpeedCurveRequested?.Invoke(curveKeys, SpeedCurvePresets.Find("Ease in-out")) },
            ContextMenuOption.Separator,
            new()
            {
                Text = keys.Count > 1 ? "Delete keyframes" : "Delete keyframe",
                Icon = MenuIcon.Trash,
                IsDestructive = true,
                IsEnabled = keys.Count > 0,
                Shortcut = global::SparkyEdit.Features.ShortcutRegistry.Effects.HintFor(EffectShortcutAction.DeleteKeyframes),
                OnSelected = () =>
                {
                    _selected.Clear();
                    DeleteRequested?.Invoke(keys);
                },
            },
            ContextMenuOption.Separator,
            new()
            {
                Text = "Delete track keyframes",
                Icon = MenuIcon.Track,
                IsDestructive = true,
                IsEnabled = laneHasKeys,
                OnSelected = () =>
                {
                    _selected.Clear();
                    if (row != null)
                        ClearKeysRequested?.Invoke(row.Fx, row.Key);
                },
            },
            new()
            {
                Text = fx == null ? "Delete effect keyframes" : "Delete " + effectName + " keyframes",
                Icon = MenuIcon.Lanes,
                IsDestructive = true,
                IsEnabled = effectHasKeys,
                OnSelected = () =>
                {
                    _selected.Clear();
                    ClearKeysRequested?.Invoke(fx, null);
                },
            },
            new()
            {
                Text = "Delete all keyframes",
                Icon = MenuIcon.Trash,
                IsDestructive = true,
                IsEnabled = anyKeys,
                OnSelected = () =>
                {
                    _selected.Clear();
                    ClearKeysRequested?.Invoke(null, null);
                },
            },
        };

        // The menu lives in window coordinates: translate from this canvas
        Point at = this.TranslatePoint(laneAt, top) ?? laneAt;
        ContextMenuPortal.Instance.Show(new UIPoint(at.X, at.Y), items);
    }
}
