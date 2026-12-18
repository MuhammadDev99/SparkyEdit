namespace SparkyEdit.TimelinePanel.Features;

using Avalonia.Input;
using SparkyEdit.Features.Cursors;
using Vec2 = System.Numerics.Vector2;

/// <summary>
/// The artwork of every <see cref="TimelineCursor"/>: SVG-style path data on a 32 x 32 grid (1 unit = 1 pixel at
/// 100% scaling), a hotspot and a color. The renderer scales them to the screen and adds the black outline.
///
/// To change a cursor, edit its path data here. To add one: add a value to <see cref="TimelineCursor"/>, define its
/// shape below and add it to <see cref="For"/>.
/// </summary>
internal static class TimelineCursorShapes
{
    private const uint Accent = 0xFF38BDF8; // cyan: trim / edit tools
    private const uint White = 0xFFFFFFFF;  // neutral: move / resize
    private const uint Red = 0xFFEF4444;    // not allowed
    private const uint Violet = 0xFFA78BFA; // transitions
    private const uint Amber = 0xFFFBBF24;  // ripple / rolling / rate: edits that change more than the pressed edge

    private static readonly CursorShape ClipTrimHead = CreateTrim(tail: false);
    private static readonly CursorShape ClipTrimTail = CreateTrim(tail: true);

    private static readonly CursorShape ClipMove = new(
        nameof(TimelineCursor.ClipMove),
        [
            new(CursorPath.Parse(
                "M16 5 L20 10 H17 V15 H22 V12 L27 16 L22 20 V17 H17 V22 H20 L16 27 L12 22 H15 V17 H10 V20 L5 16 L10 12 V15 H15 V10 H12 Z"),
                White),
        ],
        new Vec2(16f, 16f),
        StandardCursorType.SizeAll);

    // Horizontal bar with an arrow above and below (drag up / down)
    private static readonly CursorShape VerticalResize = new(
        nameof(TimelineCursor.TrackResize),
        [
            new(CursorPath.Parse(
                "M5 15 H27 V17 H5 Z " +
                "M16 4 L21 10 H17 V15 H15 V10 H11 Z " +
                "M16 28 L21 22 H17 V17 H15 V22 H11 Z"),
                White),
        ],
        new Vec2(16f, 16f),
        StandardCursorType.SizeNorthSouth);

    // Cut line with a marker above and below pointing at it
    private static readonly CursorShape Razor = new(
        nameof(TimelineCursor.Razor),
        [
            new(CursorPath.Parse("M15 8 H17 V24 H15 Z"), White),
            new(CursorPath.Parse("M11 2 H21 L16 8 Z M11 30 H21 L16 24 Z"), Accent),
        ],
        new Vec2(16f, 16f),
        StandardCursorType.Cross);

    // Bar (the transition's edge) with an arrow pointing both ways through it (longer / shorter)
    private static readonly CursorShape TransitionResize = new(
        nameof(TimelineCursor.TransitionResize),
        [
            new(CursorPath.Parse("M15 7 H17 V25 H15 Z"), Violet),
            new(CursorPath.Parse("M4 16 L10 11 V14.5 H22 V11 L28 16 L22 21 V17.5 H10 V21 Z"), Violet),
        ],
        new Vec2(16f, 16f),
        StandardCursorType.SizeWestEast);

    // Two bars (the clip's fixed bounds) with a double arrow between them (the source slides inside)
    private static readonly CursorShape Slip = new(
        nameof(TimelineCursor.Slip),
        [
            new(CursorPath.Parse("M5 8 H7 V24 H5 Z M25 8 H27 V24 H25 Z"), White),
            new(CursorPath.Parse("M9 16 L14 11.5 V14.5 H18 V11.5 L23 16 L18 20.5 V17.5 H14 V20.5 Z"), Accent),
        ],
        new Vec2(16f, 16f),
        StandardCursorType.Cross);

    // A clip block with a double arrow through it (the whole clip moves)
    private static readonly CursorShape Slide = new(
        nameof(TimelineCursor.Slide),
        [
            new(CursorPath.Parse("M11 9 H21 V23 H11 Z"), White),
            new(CursorPath.Parse("M3 16 L8 11 V14.5 H24 V11 L29 16 L24 21 V17.5 H8 V21 Z"), Accent),
        ],
        new Vec2(16f, 16f),
        StandardCursorType.Cross);

    // Trim bracket with a "push" triangle behind it (everything after the edge moves along).
    // The tail cursor is the head cursor mirrored, like the trim cursors.
    // Idle ripple tool (not over an edge): a centered edge bar with an arrow to each side, so it favors neither side
    private static readonly CursorShape RippleEdit = new(
        nameof(TimelineCursor.RippleEdit),
        [
            new(CursorPath.Parse("M15 7 H17 V25 H15 Z"), Amber),
            new(CursorPath.Parse("M5 16 L10 11.5 V14.5 H13 V17.5 H10 V20.5 Z"), Amber),
            new(CursorPath.Parse("M5 16 L10 11.5 V14.5 H13 V17.5 H10 V20.5 Z").MirrorX(16f), Amber),
            new(CursorPath.Parse("M24 12 L29 16 L24 20 Z"), White),
            new(CursorPath.Parse("M24 12 L29 16 L24 20 Z").MirrorX(16f), White),
        ],
        new Vec2(16f, 16f),
        StandardCursorType.Cross);

    private static readonly CursorShape RippleEditHead = CreateRippleEdit(tail: false);
    private static readonly CursorShape RippleEditTail = CreateRippleEdit(tail: true);

    // Two bars (the cut) with an arrow to each side
    private static readonly CursorShape RollingEdit = new(
        nameof(TimelineCursor.RollingEdit),
        [
            new(CursorPath.Parse("M14 8 H16 V24 H14 Z M18 8 H20 V24 H18 Z"), White),
            new(CursorPath.Parse("M3 16 L9 11 V14.5 H12 V17.5 H9 V21 Z"), Amber),
            new(CursorPath.Parse("M3 16 L9 11 V14.5 H12 V17.5 H9 V21 Z").MirrorX(17f), Amber),
        ],
        new Vec2(17f, 16f),
        StandardCursorType.SizeWestEast);

    // Stopwatch ring with a stretch arrow on each side
    private static readonly CursorShape RateStretch = new(
        nameof(TimelineCursor.RateStretch),
        [
            new(CursorPath.Circle(16f, 16f, 6.5f).Add(CursorPath.Circle(16f, 16f, 4.5f)), White),
            new(CursorPath.Parse("M15 12 H17 V17 H15 Z"), White),
            new(CursorPath.Parse("M3 16 L8 11.5 V20.5 Z M29 16 L24 11.5 V20.5 Z"), Amber),
        ],
        new Vec2(16f, 16f),
        StandardCursorType.Cross);

    // Bar with two chevrons pointing to the end of the track (every track). The backward cursor is the forward one
    // mirrored. With Shift (the clicked track only) one chevron is dropped.
    private static readonly CursorShape TrackSelectForward = CreateTrackSelect(backward: false, singleTrack: false);
    private static readonly CursorShape TrackSelectBackward = CreateTrackSelect(backward: true, singleTrack: false);
    private static readonly CursorShape TrackSelectForwardSingle = CreateTrackSelect(backward: false, singleTrack: true);
    private static readonly CursorShape TrackSelectBackwardSingle = CreateTrackSelect(backward: true, singleTrack: true);

    // Ring with a slash
    private static readonly CursorShape NotAllowed = new(
        nameof(TimelineCursor.NotAllowed),
        [
            new(CursorPath.Circle(16f, 16f, 10f).Add(CursorPath.Circle(16f, 16f, 7.5f)), Red),
            new(CursorPath.Parse("M7 14.75 H25 V17.25 H7 Z").Rotate(45f, 16f, 16f), Red),
        ],
        new Vec2(16f, 16f),
        StandardCursorType.No);

    /// <summary>The shape that draws a timeline cursor.</summary>
    public static CursorShape For(TimelineCursor cursor) => cursor switch
    {
        TimelineCursor.ClipTrimHead => ClipTrimHead,
        TimelineCursor.ClipTrimTail => ClipTrimTail,
        TimelineCursor.ClipMove => ClipMove,
        TimelineCursor.TrackResize => VerticalResize,
        TimelineCursor.PanelResize => VerticalResize,
        TimelineCursor.TransitionResize => TransitionResize,
        TimelineCursor.Razor => Razor,
        TimelineCursor.Slip => Slip,
        TimelineCursor.Slide => Slide,
        TimelineCursor.RippleEdit => RippleEdit,
        TimelineCursor.RippleEditHead => RippleEditHead,
        TimelineCursor.RippleEditTail => RippleEditTail,
        TimelineCursor.RollingEdit => RollingEdit,
        TimelineCursor.RateStretch => RateStretch,
        TimelineCursor.TrackSelectForward => TrackSelectForward,
        TimelineCursor.TrackSelectBackward => TrackSelectBackward,
        TimelineCursor.TrackSelectForwardSingle => TrackSelectForwardSingle,
        TimelineCursor.TrackSelectBackwardSingle => TrackSelectBackwardSingle,
        TimelineCursor.NotAllowed => NotAllowed,
        _ => throw new System.ArgumentOutOfRangeException(nameof(cursor), cursor, "No shape defined for this timeline cursor."),
    };

    /// <summary>
    /// Bar with chevrons. Two chevrons = every track, one chevron (<paramref name="singleTrack"/>, Shift held) = the
    /// track under the pointer only. The single-track artwork is shifted so it stays centered on the hotspot.
    /// </summary>
    private static CursorShape CreateTrackSelect(bool backward, bool singleTrack)
    {
        var bar = CursorPath.Parse("M6 7 H8 V25 H6 Z");
        var chevrons = singleTrack
            ? CursorPath.Parse("M11 10 L18 16 L11 22 Z")
            : CursorPath.Parse("M11 10 L18 16 L11 22 Z M19 10 L26 16 L19 22 Z");

        if (singleTrack)
        {
            bar = bar.Translate(4f, 0f);
            chevrons = chevrons.Translate(4f, 0f);
        }

        if (backward)
        {
            bar = bar.MirrorX(16f);
            chevrons = chevrons.MirrorX(16f);
        }

        string name = (backward, singleTrack) switch
        {
            (false, false) => nameof(TimelineCursor.TrackSelectForward),
            (true, false) => nameof(TimelineCursor.TrackSelectBackward),
            (false, true) => nameof(TimelineCursor.TrackSelectForwardSingle),
            (true, true) => nameof(TimelineCursor.TrackSelectBackwardSingle),
        };

        return new CursorShape(
            name,
            [new(bar, White), new(chevrons, Accent)],
            new Vec2(16f, 16f),
            StandardCursorType.Cross);
    }

    /// <summary>Trim bracket + arrow + push triangle. The tail cursor is the head cursor mirrored.</summary>
    private static CursorShape CreateRippleEdit(bool tail)
    {
        var bracket = CursorPath.Parse("M13 7 H22 V25 H13 V23 H20 V9 H13 Z");
        var arrow = CursorPath.Parse("M9 16 L14 11.5 V14.5 H20.5 V17.5 H14 V20.5 Z");
        var push = CursorPath.Parse("M24 12 L29 16 L24 20 Z");
        float hotX = 21f; // the bracket's bar: the edge being rippled

        if (tail)
        {
            bracket = bracket.MirrorX(16.5f);
            arrow = arrow.MirrorX(16.5f);
            push = push.MirrorX(16.5f);
            hotX = 12f;
        }

        return new CursorShape(
            tail ? nameof(TimelineCursor.RippleEditTail) : nameof(TimelineCursor.RippleEditHead),
            [new(bracket, Amber), new(arrow, Amber), new(push, White)],
            new Vec2(hotX, 16f),
            StandardCursorType.Cross);
    }

    /// <summary>Bracket with an arrow inside. The tail cursor is the head cursor mirrored.</summary>
    private static CursorShape CreateTrim(bool tail)
    {
        var bracket = CursorPath.Parse("M13 7 H22 V25 H13 V23 H20 V9 H13 Z");
        var arrow = CursorPath.Parse("M9 16 L14 11.5 V14.5 H20.5 V17.5 H14 V20.5 Z");
        float hotX = 21f; // the bracket's bar: the edge being trimmed

        if (tail)
        {
            bracket = bracket.MirrorX(16.5f);
            arrow = arrow.MirrorX(16.5f);
            hotX = 12f;
        }

        return new CursorShape(
            tail ? nameof(TimelineCursor.ClipTrimTail) : nameof(TimelineCursor.ClipTrimHead),
            [new(bracket, Accent), new(arrow, Accent)],
            new Vec2(hotX, 16f),
            tail ? StandardCursorType.RightSide : StandardCursorType.LeftSide);
    }
}
