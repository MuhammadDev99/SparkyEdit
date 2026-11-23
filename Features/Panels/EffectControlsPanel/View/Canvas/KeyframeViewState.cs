namespace SparkyEdit.EffectControlsPanel;

using Avalonia;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;

internal enum KeyframeDrag
{
    None,
    Playhead,
    Keys,
    Marquee,
    GraphKey,
    CurveHandle,
}

/// <summary>
/// Everything about the lanes that is needed to DRAW them or to HIT-TEST them: the data pushed in by the panel, the view (zoom / scroll),
/// the selection and the interaction in progress. The canvas control writes it, <see cref="KeyframeSceneBuilder"/> reads it to make the
/// scene, and the control's hit tests read it too, so what is drawn and what is clickable cannot disagree.
/// </summary>
internal sealed class KeyframeViewState
{
    public const double RulerHeight = 22;
    public const double Pad = 12;
    public const double KeyRadius = 5.5;
    public const double HitRadius = 8;
    public const double CurveHitRadius = 13;
    public const double CurveHandleRadius = 6;
    public const double MarkerY = 9; // centre of the key markers, below the top of a speed graph track
    public const double LabelBand = 16; // the top strip of a speed graph track: markers and segment labels
    public const double MinHandleWidth = 40; // narrower segments show their handles only while selected

    // ---- data pushed in ----
    public IReadOnlyList<LaneSection> Sections = [];
    public IReadOnlyList<LaneRow> Rows = [];
    public int Duration = 1;
    public int Playhead;
    public bool ReadOnly;

    /// <summary>Size of the canvas in logical pixels.</summary>
    public double Width;
    public double Height;

    /// <summary>
    /// Canvas y where the scrolling content starts (the first row's strip). The canvas is a fixed window onto the panel's scrolling content (a native
    /// window cannot scroll with it), so this goes up with the rows: 0 or negative. The ruler itself is PINNED at y = 0 and is not affected.
    /// </summary>
    public double RulerTop;

    public int Fps = 30;
    public int ClipStart;
    public bool GlobalTime;

    // ---- view ----
    public double Ppf = 4; // pixels per frame
    public double Scroll; // first visible frame
    public bool UserZoomed;
    public int FittedDuration = -1;

    // ---- view linked to the clips timeline ----
    // Once the panel hands over the timeline's zoom the lanes stop fitting the clip: Ppf IS the timeline's pixels-per-frame. Like the timeline, the view only
    // moves when the user scrolls or zooms (the playhead is never pulled to the middle), and it never shows more than the clip.
    public bool LinkedToTimeline;
    public double TimelinePpf = 4;
    public double RangeMin;
    public double RangeMax;


    // ---- selection / hover ----
    public readonly HashSet<KeyRef> Selected = [];
    public readonly HashSet<KeyRef> EditedSegments = [];
    public bool HasCurvePreview; // the speed curve panel is dragging a handle: its working curve is shown on the edited segments (not committed yet)
    public SpeedCurve? CurvePreview;
    public (int Row, int Key)? Hover;
    public (int Row, int Key)? GraphHover;
    public (int Row, int Seg, int Handle)? GraphHandleHover;
    public (int Row, int Seg)? GraphSegHover;
    public (EffectRef Fx, string Key)? ActiveRow;

    // ---- interaction in progress ----
    public KeyframeDrag Drag;
    public bool DragMoved;
    public bool DragCopy; // Alt held: the drag leaves the originals and adds copies
    public int DragDelta;
    public KeyRef GraphKey; // the key marker being dragged in a speed graph
    public KeyRef CurveSeg; // the segment whose curve handle is dragged
    public int CurveHandle = -1;
    public List<CurveHandle>? CurveHandles; // working copy of that segment's handles
    public bool CurveLinked; // Shift held with several segments selected: the dragged curve is shared by all of them
    /// <summary>
    /// The marquee's start is pinned to the CONTENT (a frame, and a y measured from the ruler's top), not to the screen: when the lanes are
    /// scrolled / zoomed during the drag the start point moves with them, only the end follows the pointer.
    /// </summary>
    public double MarqueeAnchorFrame;
    public double MarqueeAnchorY;
    public Point MarqueeEnd;

    public Point MarqueeStart => new(X(MarqueeAnchorFrame), RulerTop + MarqueeAnchorY);

    public void BeginMarquee(Point p)
    {
        MarqueeAnchorFrame = FrameAt(p.X);
        MarqueeAnchorY = p.Y - RulerTop;
        MarqueeEnd = p;
    }
    public int? SnapFrame;

    // ---- time <-> x ----

    /// <summary>The ruler is pinned to the top of the canvas: the rows scroll under it.</summary>
    public double RulerBottom => RulerHeight;

    public double Visible => Math.Max(1.0, Width - (2 * Pad));

    public double FitPpf => Math.Max(0.02, Visible / Math.Max(1, Duration - 1));

    public double X(double frame) => Pad + ((frame - Scroll) * Ppf);

    public double FrameAt(double x) => ((x - Pad) / Ppf) + Scroll;

    public int ClampFrame(double frame) => Math.Clamp((int)Math.Round(frame, MidpointRounding.AwayFromZero), 0, Duration - 1);

    public void Fit()
    {
        Ppf = FitPpf;
        Scroll = 0;
    }

    /// <summary>The lanes show the clip and nothing else: the first frame of the clip is at the left edge when scrolled all the way left (no empty stretch of the timeline before it), the last frame at the right edge when scrolled all the way right.</summary>
    public void ClampScroll()
    {
        double visibleFrames = Visible / Ppf;
        double max = Math.Max(0, (Duration - 1) - visibleFrames);
        Scroll = Math.Clamp(Scroll, 0, max);
    }

    // ---- ruler ----

    /// <summary>Added to a clip-local frame to get the frame the ruler shows.</summary>
    public int TimeOffset => GlobalTime ? ClipStart : 0;

    /// <summary>Tick spacing in frames: 1, 2, 5, 10, 15 frames, then whole seconds, minutes, hours (like the timeline's ruler).</summary>
    public int TickStep()
    {
        int fps = Fps;
        int[] steps =
        [
            1, 2, 5, 10, 15,
            fps, fps * 2, fps * 5, fps * 10, fps * 15, fps * 30,
            fps * 60, fps * 120, fps * 300, fps * 600, fps * 900, fps * 1800, fps * 3600,
        ];
        foreach (int s in steps)
        {
            if (s * Ppf >= 70) // room for the widest label ("1:05:12f")
                return s;
        }
        return steps[^1];
    }

    /// <summary>The first tick at or after the left edge. Ticks sit on multiples of the step in the TIME THE RULER SHOWS.</summary>
    public double FirstTick(int step) => (Math.Ceiling((Scroll + TimeOffset) / step) * step) - TimeOffset;

    // ---- lanes ----

    public bool IsActive(LaneRow row) => ActiveRow is { } a && a.Fx == row.Fx && a.Key == row.Key;

    /// <summary>The frame a key is drawn at: while a drag runs, selected keys are shown shifted.</summary>
    public double DisplayFrame(LaneRow row, Keyframe k) =>
        Drag == KeyframeDrag.Keys && DragMoved && !DragCopy && Selected.Contains(new KeyRef(row.Fx, row.Key, k.Frame)) ? k.Frame + DragDelta
        : Drag == KeyframeDrag.GraphKey && DragMoved && row.Fx == GraphKey.Fx && row.Key == GraphKey.Key && k.Frame == GraphKey.Frame ? k.Frame + DragDelta
        : k.Frame;

    public Rect MarqueeRect() =>
        new(
            new Point(Math.Min(MarqueeStart.X, MarqueeEnd.X), Math.Min(MarqueeStart.Y, MarqueeEnd.Y)),
            new Point(Math.Max(MarqueeStart.X, MarqueeEnd.X), Math.Max(MarqueeStart.Y, MarqueeEnd.Y))
        );

    /// <summary>The marquee band while one is being drawn and big enough to count (keys inside it show as selected before the mouse is released).</summary>
    public Rect? MarqueePreview
    {
        get
        {
            if (Drag != KeyframeDrag.Marquee)
                return null;
            Rect band = MarqueeRect();
            return band.Width >= 2 || band.Height >= 2 ? band : null;
        }
    }

    // ---- speed graph geometry ----

    public static double ProgTop(LaneRow row) => row.GraphY + LabelBand + 6;

    public static double ProgBottom(LaneRow row) => row.GraphY + (row.GraphHeight * 0.6);

    public static double SpeedTop(LaneRow row) => ProgBottom(row) + 14;

    public static double SpeedBottom(LaneRow row) => row.GraphY + row.GraphHeight - 6;

    public static double ProgY(LaneRow row, double progress) => ProgBottom(row) - (progress * (ProgBottom(row) - ProgTop(row)));

    /// <summary>
    /// Two neighbouring keys hold exactly the same value: nothing moves between them, so there is no progress curve and no speed to show
    /// (the speed track only labels the segment with its duration).
    /// </summary>
    public static bool IsFlat(Keyframe a, Keyframe b) => a.Value == b.Value;

    public static bool CanShape(LaneRow row) => row.Editable && row.Interpolable && !row.Dormant;

    public bool IsGraphDragRow(LaneRow row) => Drag == KeyframeDrag.GraphKey && row.Fx == GraphKey.Fx && row.Key == GraphKey.Key;

    public LaneRow? FindRow(EffectRef fx, string key)
    {
        foreach (LaneRow row in Rows)
        {
            if (row.Fx == fx && row.Key == key)
                return row;
        }
        return null;
    }

    public static KeyRef SegKey(LaneRow row, int seg) => new(row.Fx, row.Key, row.Keys[seg].Frame);

    public static int SegIndex(LaneRow row, int frame)
    {
        for (int i = 0; i + 1 < row.Keys.Count; i++)
        {
            if (row.Keys[i].Frame == frame)
                return i;
        }
        return -1;
    }

    /// <summary>A segment counts as selected when the key it STARTS at is (the line in front of that key), or the speed curve card is open on it.</summary>
    public bool IsSegSelected(LaneRow row, int startFrame) =>
        Selected.Contains(new KeyRef(row.Fx, row.Key, startFrame))
        || EditedSegments.Contains(new KeyRef(row.Fx, row.Key, startFrame));

    /// <summary>The rectangle touches the line that runs from the key down through the graph track (the graph has no markers of its own).</summary>
    public bool KeyInGraphRect(LaneRow row, Keyframe k, Rect rect)
    {
        if (row.GraphHeight <= 0)
            return false;
        double x = X(k.Frame);
        return x >= rect.Left && x <= rect.Right && rect.Top <= row.GraphY + row.GraphHeight && rect.Bottom >= row.GraphY;
    }

    public bool KeyInMarquee(LaneRow row, Keyframe k, Rect band) =>
        band.Contains(new Point(X(k.Frame), row.Y + (row.Height / 2))) || KeyInGraphRect(row, k, band);

    /// <summary>
    /// Selected / hovered state of segment i of a row, shared by the graph track and the lane above it, so a key lights up its
    /// segments in both. Hovered = the pointer is over the segment in the graph, or over the key it starts at (in the lane or in the graph).
    /// </summary>
    public (bool Selected, bool Hovered) SegState(LaneRow row, int rowIndex, IReadOnlyList<Keyframe> keys, int i, int? modelFrame = null)
    {
        if (row.Dormant)
            return (false, false);

        // modelFrame: the frame the key has in the model, when the keys shown are a drag preview (the selection is keyed by model frames)
        bool selected = IsSegSelected(row, modelFrame ?? keys[i].Frame)
            || (row.Editable && MarqueePreview is { } band && KeyInMarquee(row, keys[i], band));
        bool hovered = (GraphSegHover is { } sh && sh.Row == rowIndex && sh.Seg == i)
            || (Hover is { } lh && lh.Row == rowIndex && lh.Key == i)
            || (GraphHover is { } gh && gh.Row == rowIndex && gh.Key == i);
        return (selected, hovered);
    }

    public bool IsCurveDragSeg(LaneRow row, int frame) =>
        CurveHandle >= 0 && CurveHandles != null && row.Fx == CurveSeg.Fx && row.Key == CurveSeg.Key && frame == CurveSeg.Frame;

    /// <summary>The dragged segment plus every selected segment that can be shaped (Linear, editable): the ones Shift links together.</summary>
    public List<KeyRef> SharedCurveSegs()
    {
        var list = new List<KeyRef> { CurveSeg };
        foreach (KeyRef k in Selected)
        {
            if (k != CurveSeg && IsShapeableSeg(k))
                list.Add(k);
        }
        return list;
    }

    private bool IsShapeableSeg(KeyRef k)
    {
        if (FindRow(k.Fx, k.Key) is not { } row || !CanShape(row))
            return false;
        int i = SegIndex(row, k.Frame);
        return i >= 0 && row.Keys[i].Out != Interpolation.Hold;
    }

    /// <summary>The segments a curve drag changes: just the dragged one, or (Shift) all the selected ones too.</summary>
    public List<KeyRef> CurveTargets() => CurveLinked ? SharedCurveSegs() : [CurveSeg];

    /// <summary>The segment shows the working curve: it is the dragged one, or it is selected while the drag is linked.</summary>
    private bool ShowsWorkingCurve(LaneRow row, int frame) =>
        IsCurveDragSeg(row, frame)
        || (CurveLinked && CurveHandle >= 0 && CurveHandles != null && Selected.Contains(new KeyRef(row.Fx, row.Key, frame)) && IsShapeableSeg(new KeyRef(row.Fx, row.Key, frame)));

    /// <summary>The curve a segment is drawn with: the working copy while one of its handles is dragged, else the one the key stores (null = straight line).</summary>
    public SpeedCurve? CurveOf(LaneRow row, IReadOnlyList<Keyframe> keys, int seg)
    {
        if (HasCurvePreview && EditedSegments.Contains(new KeyRef(row.Fx, row.Key, keys[seg].Frame)))
            return CurvePreview;
        if (ShowsWorkingCurve(row, keys[seg].Frame))
            return SpeedCurve.Build(CurveHandles!);
        return keys[seg].Curve;
    }

    public IReadOnlyList<CurveHandle> HandlesOf(LaneRow row, IReadOnlyList<Keyframe> keys, int seg)
    {
        if (HasCurvePreview && EditedSegments.Contains(new KeyRef(row.Fx, row.Key, keys[seg].Frame)))
            return CurvePreview?.Handles ?? new List<CurveHandle>();
        if (ShowsWorkingCurve(row, keys[seg].Frame))
            return CurveHandles!;
        return keys[seg].Curve?.Handles ?? new List<CurveHandle>();
    }

    /// <summary>
    /// The keys of a row as the graph shows them: while one of its markers is dragged in the graph, or selected keys are dragged in a lane, those keys sit at their
    /// new frames (so the curves, the speed shapes and the labels follow the drag live). Dragged = the index of the marker dragged in the graph (or -1).
    /// Origins = for each shown key the frame it has in the model, which is what the selection is keyed by.
    /// </summary>
    public (IReadOnlyList<Keyframe> Keys, int Dragged, IReadOnlyList<int> Origins) PreviewKeys(LaneRow row)
    {
        if (Drag == KeyframeDrag.Keys && DragMoved && !DragCopy && DragDelta != 0)
        {
            var items = new List<(Keyframe Key, int Origin)>(row.Keys.Count);
            var landed = new HashSet<int>();
            foreach (Keyframe k in row.Keys)
            {
                if (!Selected.Contains(new KeyRef(row.Fx, row.Key, k.Frame)))
                    continue;
                Keyframe moved = k with { Frame = k.Frame + DragDelta };
                items.Add((moved, k.Frame));
                landed.Add(moved.Frame);
            }
            if (items.Count > 0)
            {
                foreach (Keyframe k in row.Keys)
                {
                    // a key the moved ones land on is replaced
                    if (!Selected.Contains(new KeyRef(row.Fx, row.Key, k.Frame)) && !landed.Contains(k.Frame))
                        items.Add((k, k.Frame));
                }
                items.Sort(static (a, b) => a.Key.Frame.CompareTo(b.Key.Frame));
                return (items.ConvertAll(static i => i.Key), -1, items.ConvertAll(static i => i.Origin));
            }
        }

        if (Drag == KeyframeDrag.Keys && DragMoved && DragCopy && DragDelta != 0)
        {
            // Alt-drag: the originals stay and the copies are added at the new frames (a copy replaces a key it lands on), so the graph can show the result live
            var copies = new List<(Keyframe Key, int Origin)>();
            var landed = new HashSet<int>();
            foreach (Keyframe k in row.Keys)
            {
                if (!Selected.Contains(new KeyRef(row.Fx, row.Key, k.Frame)))
                    continue;
                Keyframe copy = k with { Frame = k.Frame + DragDelta };
                copies.Add((copy, k.Frame));
                landed.Add(copy.Frame);
            }
            if (copies.Count > 0)
            {
                var items = new List<(Keyframe Key, int Origin)>(copies);
                foreach (Keyframe k in row.Keys)
                {
                    if (!landed.Contains(k.Frame))
                        items.Add((k, k.Frame));
                }
                items.Sort(static (a, b) => a.Key.Frame.CompareTo(b.Key.Frame));
                return (items.ConvertAll(static i => i.Key), -1, items.ConvertAll(static i => i.Origin));
            }
        }

        if (!IsGraphDragRow(row) || !DragMoved)
            return (row.Keys, -1, OriginsOf(row.Keys));

        var list = new List<Keyframe>(row.Keys.Count);
        Keyframe? movedKey = null;
        foreach (Keyframe k in row.Keys)
        {
            if (k.Frame == GraphKey.Frame)
                movedKey = k with { Frame = k.Frame + DragDelta };
            else
                list.Add(k);
        }
        if (movedKey is not { } m)
            return (row.Keys, -1, OriginsOf(row.Keys));

        list.RemoveAll(k => k.Frame == m.Frame); // a key it lands on is replaced
        int at = list.FindIndex(k => k.Frame > m.Frame);
        if (at < 0)
            at = list.Count;
        list.Insert(at, m);
        var origins = new List<int>(list.Count);
        for (int i = 0; i < list.Count; i++)
            origins.Add(i == at ? GraphKey.Frame : list[i].Frame);
        return (list, at, origins);
    }

    private static List<int> OriginsOf(IReadOnlyList<Keyframe> keys)
    {
        var origins = new List<int>(keys.Count);
        foreach (Keyframe k in keys)
            origins.Add(k.Frame);
        return origins;
    }
}
