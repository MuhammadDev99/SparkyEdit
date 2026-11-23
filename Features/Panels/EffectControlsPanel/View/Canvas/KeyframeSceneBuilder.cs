namespace SparkyEdit.EffectControlsPanel;

using Avalonia;
using Avalonia.Media;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;

/// <summary>
/// All the drawing LOGIC of the keyframe lanes: it reads the view state (data, zoom, scroll, selection, hover, drags) and writes a
/// <see cref="KeyframeScene"/> of ready-made primitives. Positions, tick spacing, state colours, sampled curves and label texts are decided here
/// and nowhere else; the renderer only draws what it is given.
/// </summary>
internal sealed class KeyframeSceneBuilder
{
    private const double GraphLineWidth = 1.6;

    // Colours that are not theme colours (plain, non-premultiplied RGBA). The ones that are a white tint on the dark theme are a black tint on the light one.
    private static readonly Vector4 ProfileFill = Rgba(70, 76, 163, 255);
    private static readonly Vector4 EditedBand = Rgba(46, 255, 176, 32);
    private static Vector4 ActiveRowBand => ThemeColors.IsLight ? Rgba(16, 0, 0, 0) : Rgba(20, 255, 255, 255);
    private static readonly Vector4 AnimatedRowBand = Rgba(34, 76, 163, 255);
    private static readonly Vector4 PastEndShade = Rgba(90, 0, 0, 0);
    private static readonly Vector4 SnapGuide = Rgba(220, 255, 176, 32);
    private static readonly Vector4 MarqueeFill = Rgba(40, 76, 163, 255);
    private static Vector4 GraphBack => ThemeColors.IsLight ? Rgba(22, 0, 0, 0) : Rgba(60, 0, 0, 0);
    private static Vector4 GraphActiveBack => ThemeColors.IsLight ? Rgba(14, 0, 0, 0) : Rgba(14, 255, 255, 255);
    private static Vector4 AxisLine => ThemeColors.IsLight ? Rgba(46, 0, 0, 0) : Rgba(34, 255, 255, 255);
    private static Vector4 ZebraBand => ThemeColors.IsLight ? Rgba(10, 0, 0, 0) : Rgba(10, 255, 255, 255);

    private static readonly double[] AxisLevels = [0.0, 0.5, 1.0];

    /// <summary>Curve samples for a segment: about one per 1.5 px (so steep parts stay round, not faceted), at least <paramref name="min"/>, at most 400.</summary>
    private static int SampleCount(double widthPx, int min) => (int)Math.Clamp(widthPx / 1.5, min, 400);

    /// <summary>
    /// How far (px) past the canvas edge things are still emitted. Everything further out is culled or clipped, so the cost of a frame depends on the
    /// canvas size and never on the zoom: at 80 px per frame one segment can be hundreds of thousands of pixels wide, but only a screenful of it can be seen.
    /// </summary>
    private const double CullMargin = 16;

    private readonly List<Vector2> _points = new(128);

    /// <summary>
    /// The part of a segment (canvas x from <paramref name="xa"/> to <paramref name="xb"/>) that is on screen, as a range of the segment's own time
    /// (0..1). False when none of it is. Curves are sampled over this range only.
    /// </summary>
    private static bool VisibleRange(double xa, double xb, double viewW, out double u0, out double u1)
    {
        double width = xb - xa;
        if (width <= 0)
        {
            u0 = 0;
            u1 = 0;
            return false;
        }
        u0 = Math.Clamp((-CullMargin - xa) / width, 0, 1);
        u1 = Math.Clamp((viewW + CullMargin - xa) / width, 0, 1);
        return u1 > u0;
    }

    public void Build(KeyframeViewState s, KeyframeScene scene)
    {
        scene.Clear((float)s.Width, (float)s.Height, Col(ThemeColors.Neutral[1]));
        double w = s.Width;

        BuildRuler(s, scene.Ruler, w);
        BuildCards(s, scene.Back, w);

        for (int r = 0; r < s.Rows.Count; r++)
            BuildLane(s, scene.Back, scene.Content, r, w);

        for (int r = 0; r < s.Rows.Count; r++)
        {
            if (s.Rows[r].GraphHeight > 0)
                BuildGraph(s, scene.Content, r, w);
        }

        BuildOverlay(s, scene.Overlay);
    }

    // =============================== ruler / cards ===============================

    /// <summary>The ruler is pinned at the top of the canvas and drawn over the lanes (own layer), so rows that scroll under it are hidden by it.</summary>
    private static void BuildRuler(KeyframeViewState s, SceneLayer ruler, double w)
    {
        SceneLayer back = ruler;
        SceneLayer content = ruler;
        double top = 0;
        double h = KeyframeViewState.RulerHeight;

        back.Rect(0, (float)top, (float)w, (float)h, Col(ThemeColors.Neutral[2]));

        // Before the first frame and past the last frame of the clip: shaded
        double start = s.X(0);
        if (start > 0)
            back.Rect(0, (float)top, (float)Math.Min(w, start), (float)h, PastEndShade);
        double end = s.X(s.Duration - 1);
        if (end < w)
            back.Rect((float)Math.Max(0, end), (float)top, (float)(w - Math.Max(0, end)), (float)h, PastEndShade);

        content.Line(0, (float)(top + h - 0.5), (float)w, (float)(top + h - 0.5), Col(ThemeColors.Neutral[4]), 1);

        int step = s.TickStep();
        double first = s.FirstTick(step);
        Vector4 tick = Col(ThemeColors.Neutral[8]);
        Vector4 label = Col(ThemeColors.Neutral[10]);
        for (double f = first; s.X(f) <= w; f += step)
        {
            // Local time only has labels inside the clip; global time has them anywhere on the timeline (the view can reach past the clip)
            int shown = (int)Math.Round(f) + s.TimeOffset;
            if (shown < 0 || (!s.GlobalTime && (f < 0 || f > s.Duration - 1)))
                continue;
            double x = Math.Round(s.X(f)) + 0.5;
            content.Line((float)x, (float)(top + h - 7), (float)x, (float)(top + h - 1), tick, 1);
            string text = Timecode.FormatRuler(shown, s.Fps, step);
            content.Text(text, (float)x, (float)(top + 3), 10, label, SceneTextAlign.Center); // centered over its tick
        }
    }

    private static void BuildCards(KeyframeViewState s, SceneLayer back, double w)
    {
        Vector4 body = Col(ThemeColors.Neutral[2]);
        Vector4 header = Col(ThemeColors.Neutral[3]);
        Vector4 line = Col(ThemeColors.Neutral[4]);
        foreach (LaneSection sec in s.Sections)
        {
            if (sec.Top + sec.Height < 0 || sec.Top > s.Height)
                continue;
            back.Rect(0, (float)sec.Top, (float)w, (float)sec.Height, body);
            back.Rect(0, (float)sec.Top, (float)w, (float)sec.HeaderHeight, header);
            back.Line(0, (float)(sec.Top + sec.HeaderHeight - 0.5), (float)w, (float)(sec.Top + sec.HeaderHeight - 0.5), line, 1);
            back.Line(0, (float)(sec.Top + sec.Height - 0.5), (float)w, (float)(sec.Top + sec.Height - 0.5), line, 1);
        }
    }

    // =============================== lanes ===============================

    private void BuildLane(KeyframeViewState s, SceneLayer back, SceneLayer content, int rowIndex, double w)
    {
        LaneRow row = s.Rows[rowIndex];
        if (row.Y + row.Height < 0 || row.Y > s.Height)
            return;
        double cy = row.Y + (row.Height / 2);

        if (s.IsActive(row))
            back.Rect(0, (float)row.Y, (float)w, (float)row.Height, ActiveRowBand);
        if (row.Animated)
            back.Rect(0, (float)row.Y, (float)w, (float)row.Height, AnimatedRowBand);

        IReadOnlyList<Keyframe> keys = row.Keys;
        if (keys.Count == 0)
            return;

        if (row.Dormant)
        {
            // Keyframing is off: the keys are kept but ignored. Grey, thin and not selectable.
            Vector4 dim = Col(ThemeColors.Neutral[6]);
            for (int i = 0; i + 1 < keys.Count; i++)
            {
                if (!KeyframeViewState.IsFlat(keys[i], keys[i + 1]))
                    DashedH(content, s.X(keys[i].Frame), s.X(keys[i + 1].Frame), cy, w, dim, 1.2, 2, 3);
            }
            foreach (Keyframe k in keys)
                DormantKey(content, s.X(k.Frame), cy, k.Out == Interpolation.Hold);
            return;
        }

        // While keys are dragged (moved, or Alt-dragged as copies) the segments are drawn between the keys as they will be once the drag lands, like the graph track does:
        // a key dragged past its neighbour changes which keys are next to each other, and so which segments are flat (no line = a gap) - not only after the drop
        IReadOnlyList<Keyframe> segKeys = keys;
        IReadOnlyList<int>? origins = null;
        bool previewed = s.Drag == KeyframeDrag.Keys && s.DragMoved && s.DragDelta != 0;
        if (previewed)
            (segKeys, _, origins) = s.PreviewKeys(row);

        // Segments between neighbouring keys: solid blue = the value moves (Linear), dashed grey = it stays (Hold)
        IReadOnlyList<Keyframe> keysRow = keys;
        keys = segKeys;
        for (int i = 0; i + 1 < keys.Count; i++)
        {
            // (previewed keys already sit at their dragged frames: shifting them again would move them twice)
            double xa = s.X(previewed ? keys[i].Frame : s.DisplayFrame(row, keys[i]));
            double xb = s.X(previewed ? keys[i + 1].Frame : s.DisplayFrame(row, keys[i + 1]));
            if (xb < xa)
                (xa, xb) = (xb, xa);

            // A segment entirely off screen costs nothing; one that is partly on screen is clipped to the canvas (plus a margin)
            if (xb < -CullMargin || xa > w + CullMargin)
                continue;
            double cxa = Math.Max(xa, -CullMargin);
            double cxb = Math.Min(xb, w + CullMargin);

            float bandW = (float)Math.Max(2, cxb - cxa);
            float bandH = (float)Math.Max(2, row.Height - 4);
            if (s.EditedSegments.Contains(new KeyRef(row.Fx, row.Key, keys[i].Frame)))
                content.Rect((float)cxa, (float)(row.Y + 2), bandW, bandH, EditedBand, radius: 3);

            (bool segSelected, bool segHovered) = s.SegState(row, rowIndex, keys, i, origins?[i]);
            bool hold = keys[i].Out == Interpolation.Hold;
            if (!hold && s.CurveOf(row, keys, i) is { } curve && !KeyframeViewState.IsFlat(keys[i], keys[i + 1]))
                SpeedProfile(content, curve, xa, xb, row, w, segSelected, segHovered);
            if (segSelected)
                content.Rect((float)cxa, (float)(row.Y + 2), bandW, bandH, Col(ThemeColors.Warning[7], 0.14), radius: 3);

            // Both keys hold the same value: nothing moves between them, so nothing is drawn between them
            if (KeyframeViewState.IsFlat(keys[i], keys[i + 1]))
                continue;

            if (segSelected)
                StrokeSegment(content, xa, xb, cy, w, Col(ThemeColors.Warning[7]), hold, 3, 2);
            else if (segHovered)
                StrokeSegment(content, xa, xb, cy, w, Col(ThemeColors.Primary[9]), hold, 3, 2);
            else if (hold)
                DashedH(content, xa, xb, cy, w, Col(ThemeColors.Neutral[8]), 1.5, 3, 3);
            else
                content.Line((float)cxa, (float)cy, (float)cxb, (float)cy, Col(ThemeColors.Primary[6]), 2);
        }

        keys = keysRow;
        Rect? band = s.MarqueePreview;
        for (int i = 0; i < keys.Count; i++)
        {
            Keyframe k = keys[i];
            var key = new KeyRef(row.Fx, row.Key, k.Frame);
            bool hold = k.Out == Interpolation.Hold;
            bool isSelected = s.Selected.Contains(key);
            bool hovered = s.Hover is { } hv && hv.Row == rowIndex && hv.Key == i;

            // Marquee in progress: whatever the band covers lights up now, not only after release (same test as FinishMarquee)
            bool inBand = row.Editable && band is { } b && s.KeyInMarquee(row, k, b);
            bool selected = isSelected || inBand;

            if (s.Drag == KeyframeDrag.Keys && s.DragMoved && s.DragCopy && isSelected)
            {
                Key(content, s.X(k.Frame), cy, hold, false, hovered); // the original stays where it is
                Key(content, s.X(k.Frame + s.DragDelta), cy, hold, true, false); // and this is its copy
                continue;
            }
            Key(content, s.X(s.DisplayFrame(row, k)), cy, hold, selected, hovered);
        }
    }

    /// <summary>A segment line in a state colour: solid (Linear) or dashed (Hold), thicker than the plain one.</summary>
    private static void StrokeSegment(SceneLayer layer, double xa, double xb, double y, double viewW, Vector4 color, bool hold, double solidWidth, double holdWidth)
    {
        if (hold)
        {
            DashedH(layer, xa, xb, y, viewW, color, holdWidth, 3, 3);
            return;
        }

        double cxa = Math.Max(xa, -CullMargin);
        double cxb = Math.Min(xb, viewW + CullMargin);
        if (cxb > cxa)
            layer.Line((float)cxa, (float)y, (float)cxb, (float)y, color, (float)solidWidth);
    }

    /// <summary>
    /// A horizontal dashed line from xa to xb, clipped to the canvas. The dash pattern stays anchored at xa (the phase is advanced by the clipped-off
    /// part, modulo one period), so dashes do not crawl while scrolling and the shader never works with huge distances.
    /// </summary>
    private static void DashedH(SceneLayer layer, double xa, double xb, double y, double viewW, Vector4 color, double width, double dash, double gap)
    {
        double cxa = Math.Max(xa, -CullMargin);
        double cxb = Math.Min(xb, viewW + CullMargin);
        if (cxb <= cxa)
            return;
        float phase = (float)((cxa - xa) % ((dash + gap) * width));
        layer.Line((float)cxa, (float)y, (float)cxb, (float)y, color, (float)width, (float)(dash * width), (float)(gap * width), phase);
    }

    /// <summary>A dashed line. Dash and gap lengths are given in multiples of the line width (the unit Avalonia's dash styles use).</summary>
    private static void Dashed(SceneLayer layer, double x0, double y0, double x1, double y1, Vector4 color, double width, double dash, double gap) =>
        layer.Line((float)x0, (float)y0, (float)x1, (float)y1, color, (float)width, (float)(dash * width), (float)(gap * width));

    /// <summary>
    /// A segment with a speed curve shows how fast the value moves along it: a profile standing on the lane's line, tall where the value
    /// changes quickly and flat where it crawls (scaled to the segment's own fastest point, so only the shape matters).
    /// </summary>
    private void SpeedProfile(SceneLayer layer, SpeedCurve curve, double xa, double xb, LaneRow row, double viewW, bool selected, bool hovered)
    {
        double w = xb - xa;
        if (w < 8 || !VisibleRange(xa, xb, viewW, out double u0, out double u1))
            return;

        double cy = row.Y + (row.Height / 2);
        double tallest = Math.Max(4, (row.Height / 2) - 3);

        // Scaled to the fastest point of the WHOLE segment (not of the visible part), so the shape does not change while scrolling or zooming
        double peak = SegmentPeak(curve);
        int n = SampleCount((u1 - u0) * w, 8);

        _points.Clear();
        for (int k = 0; k <= n; k++)
        {
            double u = u0 + ((u1 - u0) * k / n);
            double sp = Math.Min(1.0, Math.Max(0, curve.Speed(u)) / peak);
            _points.Add(new Vector2((float)(xa + (w * u)), (float)(cy - (tallest * sp))));
        }

        Vector4 fill = selected ? Col(ThemeColors.Warning[7], 0.4) : hovered ? Col(ThemeColors.Primary[9], 0.4) : ProfileFill;
        Vector4 line = selected ? Col(ThemeColors.Warning[7]) : hovered ? Col(ThemeColors.Primary[9]) : Col(ThemeColors.Primary[7]);
        layer.FillUnderCurve(CollectionsMarshal.AsSpan(_points), (float)cy, fill);
        OutlineArea(layer, _points, (float)cy, line, selected || hovered ? 1.8 : 1.0, u0 <= 0, u1 >= 1);
    }

    /// <summary>
    /// The outline of an area under a curve: up the first edge, along the curve, down the last edge and back along the baseline. The two edges are
    /// only drawn when the curve really starts / ends there (not when the sampled part was cut off by the canvas edge).
    /// </summary>
    private static void OutlineArea(SceneLayer layer, List<Vector2> top, float baseline, Vector4 color, double width, bool startEdge, bool endEdge)
    {
        if (top.Count == 0)
            return;
        float lw = (float)width;
        Vector2 first = top[0];
        Vector2 last = top[^1];
        if (startEdge)
            layer.Line(first.X, baseline, first.X, first.Y, color, lw, roundCaps: true);
        for (int i = 1; i < top.Count; i++)
            layer.Line(top[i - 1].X, top[i - 1].Y, top[i].X, top[i].Y, color, lw, roundCaps: true);
        if (endEdge)
            layer.Line(last.X, last.Y, last.X, baseline, color, lw, roundCaps: true);
        layer.Line(last.X, baseline, first.X, baseline, color, lw, roundCaps: true);
    }

    private static void Key(SceneLayer layer, double x, double y, bool hold, bool selected, bool hovered)
    {
        Vector4 fill = selected ? Col(ThemeColors.Warning[7]) : hovered ? Col(ThemeColors.Primary[9]) : Col(ThemeColors.Primary[8]);
        Vector4 stroke = selected ? Col(ThemeColors.Warning[10]) : Col(ThemeColors.Primary[11]);
        layer.Marker(hold ? MarkerShape.Square : MarkerShape.Diamond, (float)x, (float)y, (float)KeyframeViewState.KeyRadius, fill, stroke, 1, hold ? 1.5f : 0);
    }

    private static void DormantKey(SceneLayer layer, double x, double y, bool hold) =>
        layer.Marker(hold ? MarkerShape.Square : MarkerShape.Diamond, (float)x, (float)y, (float)KeyframeViewState.KeyRadius, Col(ThemeColors.Neutral[4]), Col(ThemeColors.Neutral[7]), 1, hold ? 1.5f : 0);

    // =============================== speed graph tracks ===============================

    private void BuildGraph(KeyframeViewState s, SceneLayer layer, int rowIndex, double w)
    {
        LaneRow row = s.Rows[rowIndex];
        if (row.GraphY + row.GraphHeight < 0 || row.GraphY > s.Height)
            return;

        layer.Rect(0, (float)row.GraphY, (float)w, (float)row.GraphHeight, GraphBack);
        if (s.IsActive(row))
            layer.Rect(0, (float)row.GraphY, (float)w, (float)row.GraphHeight, GraphActiveBack);
        layer.Line(0, (float)(row.GraphY + 0.5), (float)w, (float)(row.GraphY + 0.5), Col(ThemeColors.Neutral[4]), 1);

        (IReadOnlyList<Keyframe> keys, int dragged, IReadOnlyList<int> origins) = s.PreviewKeys(row);

        BuildGraphAxes(layer, row, w);

        if (keys.Count < 2)
            layer.Text("Add two keyframes to shape the speed between them", 40, (float)(((KeyframeViewState.ProgTop(row) + KeyframeViewState.ProgBottom(row)) / 2) - 6), 10, Col(ThemeColors.Neutral[9]));

        for (int i = 0; i + 1 < keys.Count; i++)
            BuildSegment(s, layer, row, rowIndex, keys, origins, i, w);

        BuildGraphMarkers(s, layer, row, rowIndex, keys, origins, dragged);
    }

    private static void BuildGraphAxes(SceneLayer layer, LaneRow row, double w)
    {
        foreach (double p in AxisLevels)
        {
            double y = Math.Round(KeyframeViewState.ProgY(row, p)) + 0.5;
            layer.Line(0, (float)y, (float)w, (float)y, AxisLine, 1);
        }
        double by = Math.Round(KeyframeViewState.SpeedBottom(row)) + 0.5;
        layer.Line(0, (float)by, (float)w, (float)by, AxisLine, 1);

        Vector4 label = Col(ThemeColors.Neutral[9]);
        layer.Text("100%", 4, (float)(KeyframeViewState.ProgY(row, 1) - 11), 9, label);
        layer.Text("0%", 4, (float)(KeyframeViewState.ProgY(row, 0) - 11), 9, label);
        layer.Text("speed", 4, (float)(KeyframeViewState.ProgBottom(row) + 2), 9, label);
    }

    /// <summary>The fastest a segment moves, as a multiple of its average speed (1 for the straight line).</summary>
    private static double SegmentPeak(SpeedCurve? curve)
    {
        if (curve == null)
            return 1.0;

        double peak = 1e-6;
        const int samples = 64;
        for (int k = 0; k <= samples; k++)
            peak = Math.Max(peak, curve.Speed(k / (double)samples));
        return peak;
    }

    private void BuildSegment(KeyframeViewState s, SceneLayer layer, LaneRow row, int rowIndex, IReadOnlyList<Keyframe> keys, IReadOnlyList<int> origins, int i, double w)
    {
        Keyframe a = keys[i];
        Keyframe b = keys[i + 1];
        double xa = s.X(a.Frame);
        double xb = s.X(b.Frame);
        if (xb < -CullMargin || xa > w + CullMargin || xb <= xa)
            return;

        double width = xb - xa;
        double cxa = Math.Max(xa, -CullMargin);
        double cxb = Math.Min(xb, w + CullMargin);
        bool hold = a.Out == Interpolation.Hold;
        (bool selected, bool hovered) = s.SegState(row, rowIndex, keys, i, origins[i]);
        SpeedCurve? curve = hold ? null : s.CurveOf(row, keys, i);

        // band: selected / hovered / zebra
        Vector4? band = selected ? Col(ThemeColors.Warning[7], 0.16)
            : hovered ? Col(ThemeColors.Primary[8], 0.14)
            : i % 2 == 1 ? ZebraBand
            : null;
        if (band is { } bandColor)
            layer.Rect((float)cxa, (float)(row.GraphY + 1), (float)(cxb - cxa), (float)(row.GraphHeight - 1), bandColor);

        SolidColorBrush colorBrush = row.Dormant ? ThemeColors.Neutral[7] : selected ? ThemeColors.Warning[7] : hovered ? ThemeColors.Primary[8] : ThemeColors.Neutral[10];
        Vector4 color = Col(colorBrush);
        double lineWidth = selected ? 2.5 : GraphLineWidth;

        // Every segment is labelled with how long it lasts, in the top strip of the track
        BuildDurationLabel(s, layer, row, a, b, xa, xb, w, color);

        // Both keys hold the same value: nothing moves, so no line and no speed curve are drawn
        if (KeyframeViewState.IsFlat(a, b))
            return;

        if (hold)
        {
            // Hold: the value stays at 0%, then jumps at the next key
            double y0 = KeyframeViewState.ProgY(row, 0);
            DashedH(layer, xa, xb, y0, w, color, 1.5, 3, 3);
            if (xb <= w + CullMargin)
                Dashed(layer, xb, y0, xb, KeyframeViewState.ProgY(row, 1), color, 1.5, 3, 3);
        }
        else
        {
            SpeedFill(layer, row, curve, colorBrush, selected, xa, xb, w);

            // Only the visible part of the progress curve is sampled
            if (VisibleRange(xa, xb, w, out double v0, out double v1))
            {
                int n = SampleCount((v1 - v0) * width, 12);
                _points.Clear();
                for (int k = 0; k <= n; k++)
                {
                    double u = v0 + ((v1 - v0) * k / n);
                    _points.Add(new Vector2((float)(xa + (width * u)), (float)KeyframeViewState.ProgY(row, curve?.Ease(u) ?? u)));
                }
                float startPhase = (float)((v0 * width) % (5 * lineWidth)); // dash period of a dormant polyline: 2 + 3 line widths
                Polyline(layer, _points, color, lineWidth, dashed: row.Dormant, startPhase);
            }

            // where the playhead is inside this segment
            if (!row.Dormant && s.Playhead >= a.Frame && s.Playhead <= b.Frame && b.Frame > a.Frame)
            {
                double u = (s.Playhead - a.Frame) / (double)(b.Frame - a.Frame);
                layer.Marker(MarkerShape.Circle, (float)(xa + (width * u)), (float)KeyframeViewState.ProgY(row, curve?.Ease(u) ?? u), 3.5f, Col(ThemeColors.Danger[8]));
            }

            if (KeyframeViewState.CanShape(row) && (width >= KeyframeViewState.MinHandleWidth || selected))
                BuildCurveHandles(s, layer, row, rowIndex, keys, i, color, xa, width);
        }
    }

    /// <summary>The length of the segment between two keys in seconds ("2.5s"), centred on the part of the segment that is on screen. Left out when it does not fit.</summary>
    private static void BuildDurationLabel(KeyframeViewState s, SceneLayer layer, LaneRow row, Keyframe a, Keyframe b, double xa, double xb, double viewW, Vector4 color)
    {
        const float size = 10;
        double seconds = (b.Frame - a.Frame) / (double)Math.Max(1, s.Fps);
        string text = Math.Round(seconds, 2).ToString("0.##", CultureInfo.InvariantCulture) + "s";

        double vx0 = Math.Max(xa, 0);
        double vx1 = Math.Min(xb, viewW);
        double needed = (text.Length * 5.6) + 8; // rough width of the text plus some air
        if (vx1 - vx0 < needed)
            return;

        float y = (float)(row.GraphY + ((KeyframeViewState.LabelBand - size) / 2) - 1);
        layer.Text(text, (float)((vx0 + vx1) / 2), y, size, color, SceneTextAlign.Center);
    }

    private void SpeedFill(SceneLayer layer, LaneRow row, SpeedCurve? curve, SolidColorBrush colorBrush, bool selected, double xa, double xb, double viewW)
    {
        double width = xb - xa;
        if (!VisibleRange(xa, xb, viewW, out double u0, out double u1))
            return;

        // Only the SHAPE of the speed is drawn, scaled to the segment's own fastest point: one fast segment never flattens the others.
        // Only the visible part is sampled; the scale comes from the whole segment so the shape is the same wherever you scroll.
        double peak = SegmentPeak(curve);
        double bottom = KeyframeViewState.SpeedBottom(row);
        double tallest = bottom - KeyframeViewState.SpeedTop(row);
        int n = SampleCount((u1 - u0) * width, 8);

        _points.Clear();
        for (int k = 0; k <= n; k++)
        {
            double u = u0 + ((u1 - u0) * k / n);
            double speed = Math.Max(0, curve?.Speed(u) ?? 1.0);
            double h = peak > 0 ? Math.Min(1.0, speed / peak) * tallest : 0;
            _points.Add(new Vector2((float)(xa + (width * u)), (float)(bottom - h)));
        }

        Vector4 fill = Col(colorBrush, selected ? 0.35 : 0.2);
        layer.FillUnderCurve(CollectionsMarshal.AsSpan(_points), (float)bottom, fill);
        OutlineArea(layer, _points, (float)bottom, Col(colorBrush), selected ? 2 : 1.3, u0 <= 0, u1 >= 1);
    }

    /// <summary>A polyline as many short round-capped lines (dashed ones keep their dash phase from one piece to the next).</summary>
    private static void Polyline(SceneLayer layer, List<Vector2> points, Vector4 color, double width, bool dashed, float startPhase = 0)
    {
        float phase = startPhase;
        for (int i = 1; i < points.Count; i++)
        {
            Vector2 p = points[i - 1];
            Vector2 q = points[i];
            if (dashed)
                layer.Line(p.X, p.Y, q.X, q.Y, color, (float)width, (float)(2 * width), (float)(3 * width), phase);
            else
                layer.Line(p.X, p.Y, q.X, q.Y, color, (float)width, roundCaps: true);
            phase += Vector2.Distance(p, q);
        }
    }

    private static void BuildCurveHandles(KeyframeViewState s, SceneLayer layer, LaneRow row, int rowIndex, IReadOnlyList<Keyframe> keys, int seg, Vector4 color, double xa, double width)
    {
        IReadOnlyList<CurveHandle> handles = s.HandlesOf(row, keys, seg);
        for (int k = 0; k < handles.Count; k++)
        {
            bool hovered = s.GraphHandleHover is { } hh && hh.Row == rowIndex && hh.Seg == seg && hh.Handle == k && s.Drag == KeyframeDrag.None;
            bool dragging = s.CurveHandle == k && s.IsCurveDragSeg(row, keys[seg].Frame);
            double r = dragging || hovered ? KeyframeViewState.CurveHandleRadius + 1 : KeyframeViewState.CurveHandleRadius;
            layer.Marker(
                MarkerShape.Circle,
                (float)(xa + (width * handles[k].T)),
                (float)KeyframeViewState.ProgY(row, handles[k].P),
                (float)r,
                dragging ? Col(ThemeColors.Warning[7]) : Col(ThemeColors.Neutral[1]),
                dragging ? Col(ThemeColors.Warning[10]) : color,
                2);
        }

        // the two fixed ends
        layer.Marker(MarkerShape.Circle, (float)xa, (float)KeyframeViewState.ProgY(row, 0), 3.5f, color);
        layer.Marker(MarkerShape.Circle, (float)(xa + width), (float)KeyframeViewState.ProgY(row, 1), 3.5f, color);
    }

    /// <summary>
    /// A line from every real key (the diamond / square in the lane above) down through the whole graph track, so each key's place in the
    /// segments below can be followed. The graph has no markers of its own: the lane key is the key. The line lights up with its key
    /// (selected, under the pointer, or inside a marquee that is still being drawn).
    /// </summary>
    private static void BuildGraphMarkers(KeyframeViewState s, SceneLayer layer, LaneRow row, int rowIndex, IReadOnlyList<Keyframe> keys, IReadOnlyList<int> origins, int dragged)
    {
        Rect? band = s.MarqueePreview;
        double top = row.Y + (row.Height / 2) + KeyframeViewState.KeyRadius; // just under the lane's key marker
        double bottom = Math.Round(KeyframeViewState.SpeedBottom(row)) + 0.5; // ends on the speed curve's bottom line

        for (int i = 0; i < keys.Count; i++)
        {
            Keyframe k = keys[i];
            double x = s.X(k.Frame);
            if (x < -KeyframeViewState.KeyRadius || x > s.Width + KeyframeViewState.KeyRadius)
                continue;

            bool selected = !row.Dormant && (i == dragged || s.Selected.Contains(new KeyRef(row.Fx, row.Key, origins[i])));
            // The same test FinishMarquee uses, so what lights up now is what stays selected on release
            bool inBand = !row.Dormant && row.Editable && band is { } bd && s.KeyInMarquee(row, k, bd);
            bool hovered = !row.Dormant && s.Hover is { } h && h.Row == rowIndex && h.Key == i;
            bool lit = selected || inBand;

            Vector4 color = row.Dormant ? Col(ThemeColors.Neutral[5])
                : lit ? Col(ThemeColors.Warning[7], 0.85)
                : hovered ? Col(ThemeColors.Primary[9], 0.9)
                : Col(ThemeColors.Neutral[8]);

            double gx = Math.Round(x) + 0.5;
            Dashed(layer, gx, top, gx, bottom, color, lit || hovered ? 1.5 : 1, 3, 3);
        }
    }

    // =============================== overlay ===============================

    private static void BuildOverlay(KeyframeViewState s, SceneLayer overlay)
    {
        if (s.Drag == KeyframeDrag.Marquee)
        {
            Rect r = s.MarqueeRect();
            overlay.Rect((float)r.X, (float)r.Y, (float)r.Width, (float)r.Height, MarqueeFill, Col(ThemeColors.Primary[8]), 1);
        }

        if (s.SnapFrame is { } f)
        {
            double sx = Math.Round(s.X(f)) + 0.5;
            if (sx >= 0 && sx <= s.Width)
                overlay.Line((float)sx, 0, (float)sx, (float)s.Height, SnapGuide, 1);
        }

        // The playhead is drawn wherever it is in view (it may lie before or after the clip when the lanes are wider than the clip)
        if (s.Playhead >= 0 || s.LinkedToTimeline)
        {
            double x = Math.Round(s.X(s.Playhead)) + 0.5;
            if (x >= 0 && x <= s.Width)
            {
                Vector4 red = Col(ThemeColors.Danger[8]);
                double top = 0; // the ruler is pinned
                overlay.Line((float)x, (float)top, (float)x, (float)s.Height, red, 1);
                Span<Vector2> cap =
                [
                    new((float)(x - 5), (float)top),
                    new((float)(x + 5), (float)top),
                    new((float)(x + 5), (float)(top + 7)),
                    new((float)x, (float)(top + 12)),
                    new((float)(x - 5), (float)(top + 7)),
                ];
                overlay.FillConvex(cap, red);
            }
        }
    }

    // =============================== colours ===============================

    private static Vector4 Col(ISolidColorBrush brush, double opacity = 1.0)
    {
        Color c = brush.Color;
        return new Vector4(c.R / 255f, c.G / 255f, c.B / 255f, (float)(c.A / 255.0 * brush.Opacity * opacity));
    }

    private static Vector4 Rgba(byte a, byte r, byte g, byte b) => new(r / 255f, g / 255f, b / 255f, a / 255f);
}
