namespace SparkyEdit.EffectControlsPanel;

using Avalonia;
using Avalonia.Input;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;

// SPEED GRAPH TRACKS
//   A parameter whose graph toggle is on has a strip under its row (LaneRow.GraphY / GraphHeight). The canvas draws the speed of the
//   parameter's segments in it, on the lanes' own time axis (zoom, scroll, ruler, playhead), so graph and lanes always line up:
//     top strip      on every segment its duration in seconds ("2.5s"). A segment between two keys with exactly the same value
//                    shows only that: no progress curve, no speed, no handles (nothing moves there)
//     upper area     the segment's progress curve: x = time inside the segment, y = how much of the change has happened (0..100%).
//                    Steep = fast, flat = slow. Its handles sit right on it.
//     lower area     the speed itself, as a filled profile
//                    (each segment is scaled to its own fastest point).
//   Segments are shaded: selected (orange) / under the pointer (blue) / zebra for the rest. Nothing relies on colour alone: the
//   numbers in the top strip name the keys.
//     Click a segment        selects the key it starts at (Ctrl / Shift add), the same selection the lanes use.
//     Drag a curve handle    shapes the curve; it keeps its order and the curve never runs backwards. Shift snaps to a 5% grid.
//                            ONE undo step when released.
//     Double-click a segment adds a curve handle where you clicked; double-click (or right-click) a handle removes it.
//     Drag a key marker      moves THAT key in time (the magnet works, Ctrl turns it off). Double-click it opens the speed curve card.
//     Drag on empty = marquee, like the lanes. (No double-click adds a key anywhere.)
internal sealed partial class KeyframeLaneCanvas
{
    private const double CurveHitRadius = KeyframeViewState.CurveHitRadius;
    private const double MarkerY = KeyframeViewState.MarkerY;
    private const double LabelBand = KeyframeViewState.LabelBand;
    private const double MinHandleWidth = KeyframeViewState.MinHandleWidth;

    /// <summary>A key marker was dragged in a speed graph: the key (old frame), the new value (unused: mask None = value untouched), the components to set (always None here) and how many frames it moved.</summary>
    public event Action<KeyRef, ParamValue, Components, int>? EditKeyRequested;

    // ---- geometry (the numbers live in the view state, which the scene builder draws from too) ----

    private static double ProgTop(LaneRow row) => KeyframeViewState.ProgTop(row);

    private static double ProgBottom(LaneRow row) => KeyframeViewState.ProgBottom(row);

    private static double ProgY(LaneRow row, double progress) => KeyframeViewState.ProgY(row, progress);

    private static bool CanShape(LaneRow row) => KeyframeViewState.CanShape(row);

    private LaneRow? FindRow(EffectRef fx, string key) => _s.FindRow(fx, key);

    private static KeyRef SegKey(LaneRow row, int seg) => KeyframeViewState.SegKey(row, seg);

    private static int SegIndex(LaneRow row, int frame) => KeyframeViewState.SegIndex(row, frame);

    private bool IsSegSelected(LaneRow row, int startFrame, int endFrame) => _s.IsSegSelected(row, startFrame);

    private bool IsCurveDragSeg(LaneRow row, int frame) => _s.IsCurveDragSeg(row, frame);

    private static List<CurveHandle> CopyHandles(SpeedCurve? curve)
    {
        var list = new List<CurveHandle>();
        if (curve != null)
            list.AddRange(curve.Handles);
        return list;
    }

    // ---- hit testing ----

    private int GraphRowAt(Point p)
    {
        for (int r = 0; r < _rows.Count; r++)
        {
            LaneRow row = _rows[r];
            if (row.GraphHeight > 0 && p.Y >= row.GraphY && p.Y <= row.GraphY + row.GraphHeight)
                return r;
        }
        return -1;
    }

    private const bool GraphMarkersGrabbable = false;

    /// <summary>The key marker under the point: (row, key index). Only editable rows.</summary>
    private (int Row, int Key)? GraphKeyAt(Point p)
    {
        // The graph shows no markers of its own any more (the key is the one in the lane, with a line down through the graph),
        // so there is nothing to grab here: keys are pressed / dragged in the lane.
        if (!GraphMarkersGrabbable)
            return null;

        int r = GraphRowAt(p);
        if (r < 0)
            return null;

        LaneRow row = _rows[r];
        if (!row.Editable)
            return null;

        double cy = row.GraphY + MarkerY;
        int best = -1;
        double bestDist = HitRadius + 0.001;
        for (int i = 0; i < row.Keys.Count; i++)
        {
            double d = Math.Max(Math.Abs(X(row.Keys[i].Frame) - p.X), Math.Abs(cy - p.Y));
            if (d < bestDist)
            {
                bestDist = d;
                best = i;
            }
        }
        return best >= 0 ? (r, best) : null;
    }

    /// <summary>The curve handle under the point: (row, segment index, handle index). Only handles that are drawn can be hit.</summary>
    private (int Row, int Seg, int Handle)? GraphHandleAt(Point p)
    {
        int r = GraphRowAt(p);
        if (r < 0)
            return null;

        LaneRow row = _rows[r];
        if (!CanShape(row))
            return null;

        (int Row, int Seg, int Handle)? best = null;
        double bestDist = CurveHitRadius;
        for (int i = 0; i + 1 < row.Keys.Count; i++)
        {
            if (row.Keys[i].Out == Interpolation.Hold || row.Keys[i].Curve is not { } curve || KeyframeViewState.IsFlat(row.Keys[i], row.Keys[i + 1]))
                continue;

            double xa = X(row.Keys[i].Frame);
            double width = X(row.Keys[i + 1].Frame) - xa;
            if (width < MinHandleWidth && !IsSegSelected(row, row.Keys[i].Frame, row.Keys[i + 1].Frame))
                continue;

            for (int k = 0; k < curve.Handles.Count; k++)
            {
                double d = double.Hypot(xa + (width * curve.Handles[k].T) - p.X, ProgY(row, curve.Handles[k].P) - p.Y);
                if (d <= bestDist)
                {
                    bestDist = d;
                    best = (r, i, k);
                }
            }
        }
        return best;
    }

    /// <summary>The segment under the point (below the top strip, between two keys of an editable row): (row, segment index).</summary>
    private (int Row, int Seg)? GraphSegmentAt(Point p)
    {
        int r = GraphRowAt(p);
        if (r < 0)
            return null;

        LaneRow row = _rows[r];
        if (!row.Editable || row.Dormant || p.Y < row.GraphY + LabelBand)
            return null;

        for (int i = 0; i + 1 < row.Keys.Count; i++)
        {
            if (p.X >= X(row.Keys[i].Frame) && p.X <= X(row.Keys[i + 1].Frame))
                return (r, i);
        }
        return null;
    }

    // ---- hover ----

    /// <summary>Works out what the pointer is over in the graph tracks (null = nowhere). true = something changed and the canvas must redraw.</summary>
    private bool UpdateGraphHover(Point? p)
    {
        (int Row, int Key)? marker = null;
        (int Row, int Seg, int Handle)? handle = null;
        (int Row, int Seg)? seg = null;
        if (p is { } pt)
        {
            marker = GraphKeyAt(pt);
            handle = GraphHandleAt(pt);
            seg = GraphSegmentAt(pt);
        }

        bool changed = marker != _graphHover || handle != _graphHandleHover || seg != _graphSegHover;
        _graphHover = marker;
        _graphHandleHover = handle;
        _graphSegHover = seg;
        return changed;
    }

    /// <summary>The pointer is over something in a graph track that can be grabbed (a key marker or a curve handle).</summary>
    private bool GraphHoverInteractive => _graphHover != null || _graphHandleHover != null;

    /// <summary>Forgets what the pointer was over. true = there was something.</summary>
    private bool ClearGraphHover()
    {
        bool any = _graphHover != null || _graphHandleHover != null || _graphSegHover != null;
        _graphHover = null;
        _graphHandleHover = null;
        _graphSegHover = null;
        return any;
    }

    // ---- curve editing ----

    private void CommitCurve(KeyRef segment, List<CurveHandle> handles) => CommitCurve([segment], handles);

    private void CommitCurve(IReadOnlyList<KeyRef> segments, List<CurveHandle> handles) =>
        SpeedCurveRequested?.Invoke(segments, SpeedCurve.Create(handles)); // null = the straight line

    private void RemoveCurveHandle(LaneRow row, int seg, int handle)
    {
        List<CurveHandle> list = CopyHandles(row.Keys[seg].Curve);
        if (handle < 0 || handle >= list.Count)
            return;
        list.RemoveAt(handle);
        CommitCurve(SegKey(row, seg), list);
    }

    /// <summary>Adds a handle where the pointer is (not on the curve: a handle on the straight line would change nothing and could not be grabbed).</summary>
    private void AddCurveHandle(LaneRow row, int seg, Point p)
    {
        double xa = X(row.Keys[seg].Frame);
        double width = X(row.Keys[seg + 1].Frame) - xa;
        if (width < 1)
            return;

        double u = (p.X - xa) / width;
        double v = (ProgBottom(row) - p.Y) / (ProgBottom(row) - ProgTop(row));
        List<CurveHandle> list = CopyHandles(row.Keys[seg].Curve);
        if (u <= SpeedCurve.MinGap || u >= 1.0 - SpeedCurve.MinGap || list.Count >= SpeedCurve.MaxHandles)
            return;
        foreach (CurveHandle h in list)
        {
            if (Math.Abs(h.T - u) < SpeedCurve.MinGap)
                return;
        }

        // keep the curve from running backwards: between the progress of the handles on either side
        double lo = 0.0;
        double hi = 1.0;
        foreach (CurveHandle h in list)
        {
            if (h.T < u)
                lo = Math.Max(lo, h.P);
            else
                hi = Math.Min(hi, h.P);
        }
        v = Math.Clamp(v, lo, Math.Max(lo, hi));

        list.Add(new CurveHandle(u, v));
        list.Sort(static (x, y) => x.T.CompareTo(y.T));
        if (SpeedCurve.Create(list) == null)
            list[list.FindIndex(h => h.T == u)] = new CurveHandle(u, Math.Min(1.0, u + 0.04)); // clicked exactly on the straight line: lift it so the handle exists
        CommitCurve(SegKey(row, seg), list);
    }

    private void ResetCurveDrag()
    {
        _curveHandle = -1;
        _curveHandles = null;
        _curveMoved = false;
        _s.CurveLinked = false;
    }

    // ---- pointer ----

    /// <summary>A press in a graph track: on a curve handle, a key marker or a segment. false = on none of them.</summary>
    private bool BeginGraphPress(Point p, int clickCount, bool additive)
    {
        if (GraphHandleAt(p) is { } handleHit)
            return BeginCurveHandlePress(clickCount, handleHit, additive);
        if (GraphKeyAt(p) is { } markerHit)
            return BeginMarkerPress(clickCount, p, markerHit, additive);
        if (GraphSegmentAt(p) is { } segHit)
            return PressSegment(clickCount, p, segHit, additive);
        return false;
    }

    private bool BeginCurveHandlePress(int clickCount, (int Row, int Seg, int Handle) hit, bool additive)
    {
        LaneRow row = _rows[hit.Row];
        if (clickCount >= 2)
        {
            RemoveCurveHandle(row, hit.Seg, hit.Handle);
            return true;
        }

        KeyRef seg = SegKey(row, hit.Seg);
        if (!additive && !_selected.Contains(seg))
        {
            _selected.Clear();
            _selected.Add(seg);
        }

        _curveSeg = seg;
        _curveHandle = hit.Handle;
        _curveHandles = CopyHandles(row.Keys[hit.Seg].Curve);
        _curveMoved = false;
        _drag = KeyframeDrag.CurveHandle;
        Invalidate();
        return true;
    }

    private bool PressSegment(int clickCount, Point p, (int Row, int Seg) hit, bool additive)
    {
        LaneRow row = _rows[hit.Row];
        KeyRef seg = SegKey(row, hit.Seg);
        bool hold = row.Keys[hit.Seg].Out == Interpolation.Hold;
        bool flat = KeyframeViewState.IsFlat(row.Keys[hit.Seg], row.Keys[hit.Seg + 1]);

        if (clickCount >= 2 && !additive && !hold && !flat)
        {
            AddCurveHandle(row, hit.Seg, p);
            return true;
        }

        if (additive)
        {
            if (!_selected.Remove(seg))
                _selected.Add(seg);
        }
        else
        {
            _selected.Clear();
            _selected.Add(seg);
        }
        Invalidate();
        return true;
    }

    private bool BeginMarkerPress(int clickCount, Point p, (int Row, int Key) hit, bool additive)
    {
        LaneRow row = _rows[hit.Row];
        Keyframe k = row.Keys[hit.Key];
        var key = new KeyRef(row.Fx, row.Key, k.Frame);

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
            SpeedCurveEditorRequested?.Invoke([key], p);
            Invalidate();
            return true;
        }

        _graphKey = key;
        _drag = KeyframeDrag.GraphKey;
        _dragStartX = p.X;
        _dragDelta = 0;
        _dragMoved = false;
        _dragCopy = false;
        Invalidate();
        return true;
    }

    private void GraphDragMoved(KeyModifiers mods, Point p)
    {
        double dx = p.X - _dragStartX;
        if (!_dragMoved && Math.Abs(dx) < 3)
            return;
        _dragMoved = true;

        int frame = _graphKey.Frame;
        int delta = (int)Math.Round(dx / _ppf, MidpointRounding.AwayFromZero);

        _snapFrame = null;
        if (MagnetActive(mods))
        {
            if (NearestSnap(frame + delta, SnapTargets(includeSelectedKeys: false, includePlayhead: true), _ppf) is { } hit)
            {
                _snapFrame = hit;
                delta = hit - frame;
            }
        }

        int clamped = Math.Clamp(delta, -frame, Math.Max(-frame, (_duration - 1) - frame));
        if (clamped != delta)
            _snapFrame = null; // the clip's edge stopped it, not the target
        _dragDelta = clamped;
        Invalidate();
    }

    private void FinishGraphDrag(KeyModifiers mods)
    {
        bool moved = _dragMoved && _dragDelta != 0;
        int delta = _dragDelta;
        _dragMoved = false;
        _dragDelta = 0;

        if (moved)
        {
            KeyRef key = _graphKey;
            _selected.Clear();
            _selected.Add(key with { Frame = key.Frame + delta });
            EditKeyRequested?.Invoke(key, default, Components.None, delta);
        }
        else if (_pressedKey is { } pressed && _pressedWasSelected && !mods.HasFlag(KeyModifiers.Control) && !mods.HasFlag(KeyModifiers.Shift))
        {
            // A plain click on a key of a multi-selection: narrow it to that key (the lanes do the same)
            _selected.Clear();
            _selected.Add(pressed);
        }
        _pressedKey = null;
    }

    private void CurveDragMoved(KeyModifiers mods, Point p)
    {
        if (_curveHandles is not { } list || _curveHandle < 0 || FindRow(_curveSeg.Fx, _curveSeg.Key) is not { } row)
            return;
        int seg = SegIndex(row, _curveSeg.Frame);
        if (seg < 0)
            return;

        double xa = X(row.Keys[seg].Frame);
        double width = Math.Max(1, X(row.Keys[seg + 1].Frame) - xa);
        double u = (p.X - xa) / width;
        double v = (ProgBottom(row) - p.Y) / (ProgBottom(row) - ProgTop(row));
        // Shift with several segments selected = share this curve with all of them (no grid snap then); with one, Shift snaps to the grid
        bool shift = mods.HasFlag(KeyModifiers.Shift);
        _s.CurveLinked = shift && _s.SharedCurveSegs().Count > 1;
        if (shift && !_s.CurveLinked)
        {
            u = Math.Round(u * 20) / 20;
            v = Math.Round(v * 20) / 20;
        }

        // A handle stays between its neighbours: in time (at least MinGap away) and in progress (the curve never runs backwards)
        int k = _curveHandle;
        double loT = (k > 0 ? list[k - 1].T : 0.0) + SpeedCurve.MinGap;
        double hiT = Math.Max(loT, (k < list.Count - 1 ? list[k + 1].T : 1.0) - SpeedCurve.MinGap);
        double loP = k > 0 ? list[k - 1].P : 0.0;
        double hiP = Math.Max(loP, k < list.Count - 1 ? list[k + 1].P : 1.0);
        list[k] = new CurveHandle(Math.Clamp(u, loT, hiT), Math.Clamp(v, loP, hiP));
        _curveMoved = true;
        Invalidate();
    }

    private void FinishCurveDrag()
    {
        List<CurveHandle>? list = _curveHandles;
        List<KeyRef> targets = _s.CurveTargets(); // what the last move showed: the dragged segment, plus the selected ones when Shift linked them
        bool moved = _curveMoved;
        ResetCurveDrag();
        if (moved && list != null)
            CommitCurve(targets, list);
    }
}
