namespace SparkyEdit.Paths;

using SparkyEdit.PlaybackPipeline.GpuRendering;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Numerics;

/// <summary>What the mouse grabbed in the path edit mode: a key's point, or one of its two bezier handles. <see cref="Knot"/> is where the point is, <see cref="Grip"/> where the grabbed thing was when the button went down (position units).</summary>
public enum PathGrabKind { Knot, HandleOut, HandleIn }

public readonly record struct PathGrab(Clip Clip, int KeyFrame, PathGrabKind Kind, Vector3 Knot, Vector3 Grip = default, Vector3 Other = default);

/// <summary>What is being dragged in the path edit mode right now. It is only SHOWN (nothing is written until the mouse is released); null parts mean "unchanged".</summary>
/// <summary><paramref name="Mask"/>: which components of <paramref name="Position"/> are written (the camera viewer is flat: X and Y; the Scene Viewer's 3D paths also write Z).</summary>
public readonly record struct PathEditPreview(Clip Clip, int KeyFrame, ParamValue? Position, ParamValue? Handle, ParamValue? HandleIn = null, IReadOnlyList<PathKnotMove>? Group = null, Components Mask = Components.X | Components.Y);

/// <summary>One more point that travels with the dragged one when several points are selected: the new position of the Position key at <paramref name="KeyFrame"/> (clip-local) of <paramref name="Clip"/>.</summary>
public readonly record struct PathKnotMove(Clip Clip, int KeyFrame, ParamValue Position);

/// <summary>The point that was clicked last (clip id + clip-local key frame): its two bezier handles are shown, and only its.</summary>
public readonly record struct PathSelection(int ClipId, int KeyFrame);

/// <summary>The point or handle the mouse is over (it lights up).</summary>
public readonly record struct PathHover(int ClipId, int KeyFrame, PathGrabKind Kind);

/// <summary>
/// Everything the overlay needs besides the clips. <paramref name="Live"/> is the scrub that is running (a picture being dragged in the viewer, or a field being
/// dragged in the Effect Controls): the path follows it while it runs. <paramref name="StartFrame"/> is the timeline frame where the recording began.
/// </summary>
public readonly record struct PathView(int Playhead, int StartFrame, double Fps, bool Round, bool EditMode, EffectScrubSession? Live, PathEditPreview? Edit, HashSet<PathSelection>? Selected = null, PathHover? Hover = null);

/// <summary>
/// Shows how the selected clips travel: the curve their Position keys make (straight or rounded, read with the same evaluation the renderer uses), an arrow on every
/// leg, a mark at every key (green first, red last, blue where the playhead is) and a line
/// out of it that points the way the clip faces there, longer for a bigger Scale. While a picture is being dragged the key at the playhead follows it, so the path
/// bends with the picture BEFORE anything is written. In the edit mode every point and every bezier handle can be grabbed (<see cref="HitTest"/>): the keys stay the
/// only truth and no point is ever added here (a point is made by placing the picture at another time, see <see cref="PathPose"/>).
/// Pure maths on window pixels (no Avalonia, no GPU): the viewer feeds it the clips and draws <see cref="AppendQuads"/>. Flat clips only.
/// </summary>
public sealed class PathOverlay
{
    /// <summary>
    /// How many overlay quads the viewer hands to the renderer at most. The renderer draws the whole overlay as ONE vertex buffer in ONE draw, so this is only a sanity bound
    /// (it must stay below kMaxQuads in Native/SceneRenderer/Api/ViewApi.cpp, which silently drops the rest). The controls of the pictures take theirs first, so the path is
    /// drawn with what is left (see <see cref="AppendQuads"/>).
    /// </summary>
    public const int NativeQuadLimit = 8192;

    private const int MaxPiecesPerLeg = 64;

    /// <summary>A handle is never shown (or grabbed) closer to its point than this many window pixels, so it cannot disappear under the point; the viewer keeps dragged handles at least this long.</summary>
    public const float MinGripPixels = 20f;

    // Opaque on purpose: translucent quads that overlap at the joints of a line show as stripes
    private static readonly Vector4 EdgeColor = new(0.04f, 0.03f, 0.0f, 1.0f);
    private static readonly Vector4 CurveColor = new(1.0f, 0.72f, 0.12f, 1.0f);
    private static readonly Vector4 ArrowColor = new(1.0f, 1.0f, 1.0f, 1.0f);
    private static readonly Vector4 HeadingColor = new(0.45f, 0.90f, 1.0f, 1.0f);
    private static readonly Vector4 HandleColor = new(0.30f, 0.85f, 1.0f, 1.0f);
    private static readonly Vector4 HoverColor = new(1f, 1f, 1f, 1f);
    private static readonly Vector4 KnotColor = new(1f, 1f, 1f, 1f);
    private static readonly Vector4 StartColor = new(0.30f, 0.95f, 0.45f, 1f);
    private static readonly Vector4 EndColor = new(1.0f, 0.35f, 0.35f, 1f);
    private static readonly Vector4 PassedColor = new(1.0f, 1.0f, 1.0f, 1.0f);
    private static readonly Vector4 NowDotColor = new(1.0f, 0.12f, 0.12f, 1f);
    private static readonly Vector4 NowColor = new(0.30f, 0.65f, 1.0f, 1f);

    private sealed record Trail(
        Clip Clip,
        Vector3[] Curve,
        int[] KeyAt,
        Vector3[] ArrowFrom,
        Vector3[] ArrowTo,
        int[] KeyFrames,
        Vector3[] Knots,
        Vector3[] Handles,
        Vector3[] HandlesIn,
        bool[] Editable,
        bool[] Selected,
        float[] HeadingDegrees,
        float[] Reach,
        bool[] AtPlayhead,
        bool[] Corner,
        bool[] Round,
        int HoverIndex,
        PathGrabKind HoverKind,
        Vector3 NowPoint,
        int PassedSamples);

    private readonly List<Trail> _trails = [];
    private int _signature = int.MinValue;
    private bool _edit;

    /// <summary>Where the canvas sits inside the window (the viewer keeps it up to date).</summary>
    public PathCanvas Canvas { get; set; }

    /// <summary>Changes whenever what is drawn changes (the viewer redraws its overlay when it does).</summary>
    public int Version => _signature;

    public bool HasPath => _trails.Count > 0;

    /// <summary>Reads the clips again when their keys, the playhead, a drag that is running or the canvas changed. True when the drawing changed.</summary>
    public bool Update(IReadOnlyList<Clip> clips, PathView view)
    {
        EffectRef transform = EffectRegistry.Transform.Ref;

        HashCode hash = new();
        hash.Add(Canvas);
        hash.Add(view.Playhead);
        hash.Add(view.StartFrame);
        hash.Add(view.Round);
        hash.Add(view.EditMode);
        hash.Add(view.Edit);
        hash.Add(view.Edit?.Group?.Count ?? 0);
        if (view.Edit?.Group is { } groupMoves)
        {
            foreach (PathKnotMove move in groupMoves)
                hash.Add(move);
        }
        int pickedHash = 0;
        if (view.Selected != null)
        {
            foreach (PathSelection picked in view.Selected)
                pickedHash += picked.GetHashCode();
        }
        hash.Add(pickedHash);
        hash.Add(view.Selected?.Count ?? 0);
        hash.Add(view.Hover);
        foreach (Clip clip in clips)
        {
            hash.Add(clip.Id);
            hash.Add(clip.Start);
            int now = PathPose.LocalFrame(clip, view.Playhead);
            hash.Add(RenderMode.IsThreeD(clip, now)); // the 3D switch decides which viewer draws this path: switching it must rebuild the trails
            foreach (string key in new[] { PathPose.PositionKey, PathPose.RotationKey, PathPose.ScaleKey })
            {
                IReadOnlyList<Keyframe> keys = ClipEffects.KeysOf(PathPose.LiveEffects(clip), transform, key); // (the live edit's keys while one is shown)
                ParamValue current = ClipEffects.Get(clip.Effects, transform, key, now);
                hash.Add(keys.Count);
                hash.Add(ClipEffects.IsAnimated(clip.Effects, transform, key));
                hash.Add(PathPose.LiveValue(view.Live, clip, key, current));
                foreach (Keyframe keyframe in keys)
                {
                    hash.Add(keyframe.Frame);
                    hash.Add(keyframe.Value);
                    hash.Add(keyframe.Out);
                    hash.Add(keyframe.Handle);
                    hash.Add(keyframe.HandleIn);
                    // An all-zero ParamValue hashes to 0, exactly like null: a point turned sharp by W (handle (0,0)) or smooth again (null) would not change the hash,
                    // the trails would not be rebuilt and the old shape would stay until something else (the hover) changed it.
                    hash.Add(keyframe.Handle.HasValue);
                    hash.Add(keyframe.HandleIn.HasValue);
                    hash.Add(keyframe.Curve != null);
                }
            }
        }
        int signature = hash.ToHashCode();
        if (signature == _signature)
            return false;
        _signature = signature;
        _edit = view.EditMode;

        _trails.Clear();
        foreach (Clip clip in clips)
        {
            if (BuildTrail(clip, view) is { } trail)
                _trails.Add(trail);
        }
        return true;
    }

    private static Trail? BuildTrail(Clip clip, PathView view)
    {
        EffectRef transform = EffectRegistry.Transform.Ref;
        if (clip.Track == null || clip.Type == ClipType.Audio || !EffectRegistry.Transform.AppliesToClip(clip))
            return null;
        int now = PathPose.LocalFrame(clip, view.Playhead);
        if (RenderMode.IsThreeD(clip, now))
            return null;

        ParamValue currentPosition = ClipEffects.Get(clip.Effects, transform, PathPose.PositionKey, now);
        ParamValue? livePosition = PathPose.LiveValue(view.Live, clip, PathPose.PositionKey, currentPosition);
        ParamValue? liveRotation = PathPose.LiveValue(view.Live, clip, PathPose.RotationKey, ClipEffects.Get(clip.Effects, transform, PathPose.RotationKey, now));
        ParamValue? liveScale = PathPose.LiveValue(view.Live, clip, PathPose.ScaleKey, ClipEffects.Get(clip.Effects, transform, PathPose.ScaleKey, now));

        // The keys as they are, plus what the drag in progress will make of them
        bool animated = ClipEffects.IsAnimated(clip.Effects, transform, PathPose.PositionKey);
        List<Keyframe> keys = animated ? [.. ClipEffects.KeysOf(PathPose.LiveEffects(clip), transform, PathPose.PositionKey)] : [];
        if (livePosition is { } placed)
        {
            if (!animated)
            {
                int start = PathPose.LocalFrame(clip, view.StartFrame);
                if (start < now)
                    keys.Add(new Keyframe(start, currentPosition, Interpolation.Linear)); // the pose it had before the first move
            }
            int at = keys.FindIndex(candidate => candidate.Frame == now);
            if (at >= 0)
                keys[at] = keys[at] with { Value = placed };
            else
                keys.Add(new Keyframe(now, placed, Interpolation.Linear));
            keys.Sort((left, right) => left.Frame.CompareTo(right.Frame));
            if (view.Round)
            {
                for (int i = 0; i < keys.Count; i++)
                {
                    if (keys[i].Out == Interpolation.Linear)
                        keys[i] = keys[i] with { Out = Interpolation.Smooth }; // what the release will make of them
                }
            }
        }
        // A drag moves / bends EVERY key of a pause (keys holding the same position are ONE point, see PathRuns), so the preview never pulls it apart
        if (view.Edit is { } edit && edit.Clip.Id == clip.Id)
        {
            int at = keys.FindIndex(candidate => candidate.Frame == edit.KeyFrame);
            if (at >= 0)
            {
                PathRuns.Run pause = PathRuns.Around(keys, at);
                for (int p = pause.First; p <= pause.Last; p++)
                {
                    Keyframe edited = keys[p];
                    if (edit.Position is { } movedTo)
                        edited = edited with { Value = edited.Value.With(movedTo, Components.X | Components.Y) };
                    if (edit.Handle is { } bent)
                    {
                        // A handle only bends a rounded (Smooth) curve: a straight key turns rounded the moment its handle is dragged,
                        // and so does the leg that arrives at it (the same rule the release writes, see PathPose.CommitEdit)
                        edited = edited with { Handle = bent, HandleIn = edit.HandleIn, Out = edited.Out == Interpolation.Hold ? Interpolation.Hold : Interpolation.Smooth };
                        if (p > 0 && keys[p - 1].Out == Interpolation.Linear)
                            keys[p - 1] = keys[p - 1] with { Out = Interpolation.Smooth };
                    }
                    keys[p] = edited;
                }
            }
        }
        if (view.Edit?.Group is { } group)
        {
            foreach (PathKnotMove move in group)
            {
                if (move.Clip.Id != clip.Id)
                    continue;
                int at = keys.FindIndex(candidate => candidate.Frame == move.KeyFrame);
                if (at < 0)
                    continue;
                PathRuns.Run pause = PathRuns.Around(keys, at);
                for (int p = pause.First; p <= pause.Last; p++)
                    keys[p] = keys[p] with { Value = keys[p].Value.With(move.Position, Components.X | Components.Y) };
            }
        }
        if (keys.Count == 0)
            return null;

        var track = new KeyframeTrack(keys);
        int first = keys[0].Frame;

        // Keys that hold the same position (a pause) are ONE point: they are drawn, picked and numbered once. The path LEAVES a point by its last key and ARRIVES at the next by its first.
        List<PathRuns.Run> runs = PathRuns.Of(keys);
        int count = runs.Count;

        // The curve: the real evaluation; every point is a sample, and every leg between two points gets up to MaxPiecesPerLeg pieces (a pause has no leg: it has no length)
        var curve = new List<Vector3>();
        var curveFrames = new List<double>(); // the frame of every sample: the part of the curve already travelled (up to the playhead) is picked out by it
        var keyAt = new int[count];
        for (int r = 0; r < count; r++)
        {
            keyAt[r] = curve.Count;
            curve.Add(ToPoint(keys[runs[r].First].Value));
            curveFrames.Add(keys[runs[r].First].Frame);
            if (r + 1 >= count)
                continue;
            int leaving = runs[r].Last;
            int arriving = runs[r + 1].First;
            int from = keys[leaving].Frame;
            int to = keys[arriving].Frame;
            // as many pieces as frames, and enough for the length of the leg: a short leg that bends a lot would be a polygon otherwise (the viewer thins them out again where the curve is straight)
            double length = Vector3.Distance(ToPoint(keys[leaving].Value), ToPoint(keys[arriving].Value)) + HandleLength(track.HandleAt(leaving)) + HandleLength(track.HandleInAt(arriving));
            int pieces = Math.Clamp(Math.Max(to - from, (int)Math.Ceiling(length / 8.0)), 1, MaxPiecesPerLeg);
            for (int piece = 1; piece < pieces; piece++)
            {
                double at = from + ((to - from) * (double)piece / pieces);
                curve.Add(ToPoint(track.Evaluate(at)));
                curveFrames.Add(at);
            }
        }

        // An arrow in the middle of every leg, pointing the way the clip goes
        var arrowFrom = new List<Vector3>();
        var arrowTo = new List<Vector3>();
        for (int r = 0; r + 1 < count; r++)
        {
            double mid = (keys[runs[r].Last].Frame + keys[runs[r + 1].First].Frame) / 2.0;
            arrowFrom.Add(ToPoint(track.Evaluate(mid - 0.5)));
            arrowTo.Add(ToPoint(track.Evaluate(mid + 0.5)));
        }

        var frames = new int[count];
        var knots = new Vector3[count];
        var handles = new Vector3[count];
        var handlesIn = new Vector3[count];
        var editable = new bool[count];
        var selected = new bool[count];
        var heading = new float[count];
        var reach = new float[count];
        var atPlayhead = new bool[count];
        var corner = new bool[count];
        var round = new bool[count];
        for (int i = 0; i < count; i++)
        {
            PathRuns.Run run = runs[i];
            int f = keys[run.First].Frame; // the point is known by the frame of its first key (the edits find the rest of a pause from it)
            frames[i] = f;
            knots[i] = ToPoint(keys[run.First].Value);
            ParamValue handle = track.HandleAt(run.Last); // the way the path LEAVES the point
            handles[i] = knots[i] + new Vector3((float)handle.X, (float)handle.Y, 0f);
            ParamValue handleIn = track.HandleInAt(run.First); // the way it ARRIVES: the mirror of the other side, unless it was bent on its own (Shift)
            handlesIn[i] = knots[i] - new Vector3((float)handleIn.X, (float)handleIn.Y, 0f);
            bool picked = false;
            if (view.Selected != null)
            {
                for (int k = run.First; k <= run.Last && !picked; k++)
                    picked = view.Selected.Contains(new PathSelection(clip.Id, keys[k].Frame));
            }
            selected[i] = picked;
            editable[i] = picked && keys[run.Last].Out != Interpolation.Hold; // only the clicked point shows handles (a straight one gets automatic ones to start from)
            bool here = now >= f && now <= keys[run.Last].Frame; // the playhead is on the point (or inside its pause)
            ParamValue rotation = here && liveRotation is { } lr ? lr : ClipEffects.Get(clip.Effects, transform, PathPose.RotationKey, f);
            ParamValue scale = here && liveScale is { } ls ? ls : ClipEffects.Get(clip.Effects, transform, PathPose.ScaleKey, f);
            heading[i] = (float)rotation.Z * (ScenePolicy.RotationZClockwise ? 1f : -1f);
            reach[i] = (float)Math.Clamp(scale.X / 100.0, 0.4, 3.0);
            atPlayhead[i] = here;
            corner[i] = PathRuns.IsSharp(keys, run); // a sharp point (W): no handles, no curve
            round[i] = !corner[i] && PathRuns.Bends(keys, run); // the path bends at this point: drawn as a circle, a point without a curve is a square
        }
        int hoverIndex = -1;
        PathGrabKind hoverKind = PathGrabKind.Knot;
        if (view.Hover is { } over && over.ClipId == clip.Id)
        {
            hoverIndex = Array.IndexOf(frames, over.KeyFrame);
            hoverKind = over.Kind;
        }
        Vector3 nowPoint = ToPoint(track.Evaluate(now));
        // The part of the curve the picture has already travelled (first key .. playhead): drawn as a light line inside the curve, so the path shows the time at a glance
        // (the samples up to the playhead plus the point the picture is at now; the line is cut from the SAME thinned curve that is drawn, so it costs few quads and always lies on it)
        int passedSamples = 0;
        while (passedSamples < curve.Count && curveFrames[passedSamples] <= now)
            passedSamples++;
        if (now <= first)
            passedSamples = 0; // the picture has not left the first key yet
        return new Trail(clip, [.. curve], keyAt, [.. arrowFrom], [.. arrowTo], frames, knots, handles, handlesIn, editable, selected, heading, reach, atPlayhead, corner, round, hoverIndex, hoverKind, nowPoint, passedSamples);
    }

    private static double HandleLength(ParamValue h) => Math.Sqrt((h.X * h.X) + (h.Y * h.Y));

    private static Vector3 ToPoint(ParamValue p) => new((float)p.X, (float)p.Y, 0f);

    // ---------------------------------------------------------------- picking ----------------------------------------------------------------

    /// <summary>
    /// The point or handle under the mouse (window pixels), or null. The handles are those of the SELECTED point only (a click on a point selects it).
    /// Every point can be grabbed, also the one at the playhead that sits under the picture (dragging it moves that key, and so the picture, the same way).
    /// A handle wins over a point where they overlap (a fresh handle lies on its point).
    /// </summary>
    public PathGrab? HitTest(Vector2 window, float scale)
    {
        if (scale <= 0f)
            scale = 1f;
        float reach = 13f * scale;
        float best = reach * reach;
        PathGrab? hit = null;

        // 1. the handles of the selected point (where they are SHOWN: never closer to the point than MinGripPixels, so they can always be seen and grabbed)
        foreach (Trail trail in _trails)
        {
            for (int i = 0; i < trail.Knots.Length; i++)
            {
                if (!trail.Editable[i] || trail.Corner[i])
                    continue;
                Vector2 outAt = GripWindow(trail, i, true, scale);
                Vector2 inAt = GripWindow(trail, i, false, scale);
                float d = Vector2.DistanceSquared(window, outAt);
                if (d <= best)
                {
                    best = d;
                    hit = new PathGrab(trail.Clip, trail.KeyFrames[i], PathGrabKind.HandleOut, trail.Knots[i], Canvas.FromWindow(outAt), trail.HandlesIn[i]);
                }
                d = Vector2.DistanceSquared(window, inAt);
                if (d < best)
                {
                    best = d;
                    hit = new PathGrab(trail.Clip, trail.KeyFrames[i], PathGrabKind.HandleIn, trail.Knots[i], Canvas.FromWindow(inAt), trail.Handles[i]);
                }
            }
        }
        if (hit != null)
            return hit;

        // 2. a point
        best = reach * reach;
        foreach (Trail trail in _trails)
        {
            for (int i = 0; i < trail.Knots.Length; i++)
            {
                float d = Vector2.DistanceSquared(window, Canvas.ToWindow(trail.Knots[i]));
                if (d <= best)
                {
                    best = d;
                    hit = new PathGrab(trail.Clip, trail.KeyFrames[i], PathGrabKind.Knot, trail.Knots[i], trail.Knots[i]);
                }
            }
        }
        return hit;
    }

    /// <summary>
    /// The lines a dragged point snaps to (window pixels): the canvas edges and middle, and the X / Y of every OTHER point of the paths shown
    /// (the one being dragged is left out, it would snap to itself).
    /// </summary>
    public void SnapLines(PathGrab dragged, List<float> xs, List<float> ys, HashSet<PathSelection>? alsoMoving = null)
    {
        xs.Add((float)Canvas.Left);
        xs.Add((float)(Canvas.Left + (Canvas.Width * 0.5)));
        xs.Add((float)(Canvas.Left + Canvas.Width));
        ys.Add((float)Canvas.Top);
        ys.Add((float)(Canvas.Top + (Canvas.Height * 0.5)));
        ys.Add((float)(Canvas.Top + Canvas.Height));
        foreach (Trail trail in _trails)
        {
            for (int i = 0; i < trail.Knots.Length; i++)
            {
                if (trail.Clip.Id == dragged.Clip.Id && trail.KeyFrames[i] == dragged.KeyFrame)
                    continue;
                if (alsoMoving != null && alsoMoving.Contains(new PathSelection(trail.Clip.Id, trail.KeyFrames[i])))
                    continue; // it travels with the dragged one, snapping to it would only fight the drag
                Vector2 p = Canvas.ToWindow(trail.Knots[i]);
                xs.Add(p.X);
                ys.Add(p.Y);
            }
        }
    }

    /// <summary>The selected points as they are drawn now (clip, clip-local key frame, point in position units), for dragging them together.</summary>
    public List<(Clip Clip, int KeyFrame, Vector3 Knot)> KnotsOf(HashSet<PathSelection> selected)
    {
        var found = new List<(Clip Clip, int KeyFrame, Vector3 Knot)>();
        foreach (Trail trail in _trails)
        {
            for (int i = 0; i < trail.Knots.Length; i++)
            {
                if (selected.Contains(new PathSelection(trail.Clip.Id, trail.KeyFrames[i])))
                    found.Add((trail.Clip, trail.KeyFrames[i], trail.Knots[i]));
            }
        }
        return found;
    }

    /// <summary>Every point of the paths shown that can be picked right now (the same ones the marquee can reach), for Ctrl+A.</summary>
    public List<PathSelection> AllKnots()
    {
        var found = new List<PathSelection>();
        foreach (Trail trail in _trails)
        {
            for (int i = 0; i < trail.Knots.Length; i++)
            {
                found.Add(new PathSelection(trail.Clip.Id, trail.KeyFrames[i]));
            }
        }
        return found;
    }

    /// <summary>The points inside the rectangle (window pixels), for the marquee.</summary>
    public List<PathSelection> KnotsInRect(Vector2 min, Vector2 max)
    {
        var found = new List<PathSelection>();
        foreach (Trail trail in _trails)
        {
            for (int i = 0; i < trail.Knots.Length; i++)
            {
                Vector2 p = Canvas.ToWindow(trail.Knots[i]);
                if (p.X >= min.X && p.X <= max.X && p.Y >= min.Y && p.Y <= max.Y)
                    found.Add(new PathSelection(trail.Clip.Id, trail.KeyFrames[i]));
            }
        }
        return found;
    }

    // ---------------------------------------------------------------- drawing ----------------------------------------------------------------

    /// <summary>
    /// The path as overlay quads (window pixels), at most <paramref name="budget"/> of them: the renderer drops everything past <see cref="NativeQuadLimit"/>, so what does
    /// not fit is left out HERE, in this order: the facing lines, the outlines of the points, the dark edge of the curve; and the curve gets fewer pieces. The curve, the travelled line, the arrows, the
    /// points and (in the edit mode) the handles are always drawn.
    /// </summary>
    public void AppendQuads(List<OverlayQuad> into, float scale, int budget)
    {
        if (scale <= 0f)
            scale = 1f;
        if (budget <= 0 || _trails.Count == 0)
            return;
        int start = into.Count;

        int keyTotal = 0, arrowTotal = 0, handleKeys = 0, fillTotal = 0, ringTotal = 0; // fill / ring: quads of the point shapes (a circle costs 3, a square 1)
        foreach (Trail trail in _trails)
        {
            keyTotal += trail.Knots.Length;
            arrowTotal += trail.ArrowFrom.Length;
            for (int i = 0; i < trail.Knots.Length; i++)
            {
                int shape = trail.Round[i] ? 3 : 1;
                fillTotal += shape;
                if (trail.Selected[i])
                    ringTotal += shape;
            }
            foreach (bool editable in trail.Editable)
                handleKeys += editable ? 1 : 0;
        }

        // What is ALWAYS drawn (never dropped, so the picture of the path never changes with how busy the screen is): the curve, the line of the way already
        // travelled, an arrow on every leg, the points and the red dot. What is dropped when the quads run out, in this order: the facing lines, the dark outlines
        // of the points, the dark edge under the curve. Before that the curve gets fewer pieces (a gentle bend is thinned first).
        bool heads = true, outlines = true;
        int hoverReserve = 12 + (_trails.Count * 6); // the halo of a hovered point, the outline of a hovered grip, and the red dot of every picture (outline + fill, 3 quads each)
        int Fixed() => fillTotal + (arrowTotal * 2) + (handleKeys * 8) + ringTotal + hoverReserve;
        int Optional() => (outlines ? fillTotal : 0) + (heads ? keyTotal : 0);

        var lines = new List<Vector2>[_trails.Count];
        var passedLines = new List<Vector2>[_trails.Count];
        int passes = 2; // a dark edge under the line itself
        float tolerance = 0.3f * scale;
        int linePieces = 0, passedPieces = 0; // the curve is drawn once per pass, the light line of the travelled part once
        void Measure(float tol)
        {
            linePieces = 0;
            passedPieces = 0;
            for (int t = 0; t < _trails.Count; t++)
            {
                Thin(_trails[t], tol, out lines[t], out passedLines[t]);
                linePieces += Math.Max(0, lines[t].Count - 1);
                passedPieces += Math.Max(0, passedLines[t].Count - 1);
            }
        }
        Measure(tolerance);
        bool Over() => Fixed() + Optional() + (linePieces * passes) + passedPieces > budget;
        while (Over() && tolerance < 2.5f * scale)
        {
            tolerance *= 1.5f;
            Measure(tolerance);
        }
        if (Over())
            heads = false;
        if (Over())
            outlines = false;
        if (Over())
            passes = 1;
        while (Over() && tolerance < 10f * scale)
        {
            tolerance *= 1.5f;
            Measure(tolerance);
        }

        for (int t = 0; t < _trails.Count; t++)
        {
            Trail trail = _trails[t];
            for (int pass = 0; pass < passes; pass++)
            {
                float width = (passes == 2 ? (pass == 0 ? 9f : 5f) : 5f) * scale;
                Vector4 color = passes == 2 && pass == 0 ? EdgeColor : CurveColor;
                AppendRibbon(into, lines[t], width, color);
            }

            if (passedLines[t].Count > 1)
                AppendRibbon(into, passedLines[t], 3.2f * scale, PassedColor); // the way already travelled: a light line inside the curve

            for (int i = 0; i < trail.ArrowFrom.Length; i++)
            {
                Vector2 from = Canvas.ToWindow(trail.ArrowFrom[i]), to = Canvas.ToWindow(trail.ArrowTo[i]);
                AppendArrow(into, from, to, 7.5f * scale, EdgeColor); // a subtle dark outline under the arrow
                AppendArrow(into, from, to, 5.5f * scale, ArrowColor);
            }

            // the way the clip faces at each key (an angle clockwise on the screen: Y points down, so +angle is (cos, sin))
            if (heads)
            {
                for (int i = 0; i < trail.Knots.Length; i++)
                {
                    Vector2 c = Canvas.ToWindow(trail.Knots[i]);
                    double a = trail.HeadingDegrees[i] * Math.PI / 180.0;
                    Vector2 end = c + new Vector2((float)Math.Cos(a), (float)Math.Sin(a)) * (24f * trail.Reach[i] * scale);
                    AppendLine(into, c, end, 3f * scale, HeadingColor);
                }
            }

            // the handles of the clicked point: a line from the point to a grip on each side (drag a grip to bend the curve on that side). A side with no length
            // is a corner: it shows nothing, so it never sits on top of the point and the point can always be grabbed
            for (int i = 0; i < trail.Knots.Length; i++)
            {
                if (!trail.Editable[i] || trail.Corner[i])
                    continue; // a sharp point has no handles
                Vector2 knotPoint = Canvas.ToWindow(trail.Knots[i]);
                Vector2 inPoint = GripWindow(trail, i, false, scale);
                Vector2 outPoint = GripWindow(trail, i, true, scale);
                AppendLine(into, inPoint, knotPoint, 2f * scale, HandleColor);
                AppendLine(into, knotPoint, outPoint, 2f * scale, HandleColor);
                AppendGrip(into, inPoint, scale, trail.HoverIndex == i && trail.HoverKind == PathGrabKind.HandleIn);
                AppendGrip(into, outPoint, scale, trail.HoverIndex == i && trail.HoverKind == PathGrabKind.HandleOut);
            }

            for (int i = 0; i < trail.Knots.Length; i++)
            {
                Vector4 color = trail.AtPlayhead[i] ? NowColor : i == 0 ? StartColor : i == trail.Knots.Length - 1 ? EndColor : KnotColor;
                bool hot = trail.HoverIndex == i && trail.HoverKind == PathGrabKind.Knot;
                float half = ((trail.AtPlayhead[i] ? 9f : 8f) + (hot ? 2f : 0f)) * scale;
                Vector2 c = Canvas.ToWindow(trail.Knots[i]);
                if (hot)
                    AppendKnot(into, c, half + (8f * scale), HoverColor, trail.Round[i]); // under the pointer: a bright halo around it
                if (trail.Selected[i])
                    AppendKnot(into, c, half + (5f * scale), HandleColor, trail.Round[i]); // the clicked point: a ring in the handle colour
                if (outlines)
                    AppendKnot(into, c, half + (2.5f * scale), EdgeColor, trail.Round[i]);
                AppendKnot(into, c, half, color, trail.Round[i]);
            }
        }

        // a small red dot where each picture is on its path right now (the playhead), over everything else
        foreach (Trail trail in _trails)
        {
            Vector2 c = Canvas.ToWindow(trail.NowPoint);
            AppendKnot(into, c, 6.5f * scale, EdgeColor, true);
            AppendKnot(into, c, 4.5f * scale, NowDotColor, true);
        }

        if (into.Count - start > budget)
            into.RemoveRange(start + budget, into.Count - start - budget); // cannot happen: the plan above counts every quad
    }

    /// <summary>
    /// The curve of a trail in window pixels, thinned to the points that matter: every key stays, and between two keys a sample stays only when the line without it
    /// would be more than <paramref name="tolerance"/> pixels off. <paramref name="passed"/> is the part of THAT line the picture has already travelled (the kept samples
    /// up to the playhead, then the point the picture is at now), so both lines are one drawing and the travelled one costs no extra thinning.
    /// </summary>
    private void Thin(Trail trail, float tolerance, out List<Vector2> line, out List<Vector2> passed)
    {
        line = new List<Vector2>();
        passed = new List<Vector2>();
        Vector3[] curve = trail.Curve;
        int n = curve.Length;
        if (n == 0)
            return;
        var w = new Vector2[n];
        for (int i = 0; i < n; i++)
            w[i] = Canvas.ToWindow(curve[i]);
        var keep = new bool[n];
        keep[0] = true;
        keep[n - 1] = true;
        foreach (int k in trail.KeyAt)
            keep[k] = true;
        for (int leg = 0; leg + 1 < trail.KeyAt.Length; leg++)
            Reduce(w, keep, trail.KeyAt[leg], trail.KeyAt[leg + 1], tolerance);
        int travelled = Math.Min(trail.PassedSamples, n);
        if (travelled > 0)
            keep[travelled - 1] = true; // the travelled line ends exactly where the curve was last sampled before the playhead
        for (int i = 0; i < n; i++)
        {
            if (!keep[i])
                continue;
            line.Add(w[i]);
            if (i < travelled)
                passed.Add(w[i]);
        }
        if (travelled > 0)
            passed.Add(Canvas.ToWindow(trail.NowPoint));
    }

    /// <summary>Douglas-Peucker between <paramref name="lo"/> and <paramref name="hi"/>: keeps the sample farthest from the chord while it is farther than the tolerance, then does the same on both halves.</summary>
    private static void Reduce(Vector2[] w, bool[] keep, int lo, int hi, float tolerance)
    {
        if (hi - lo < 2)
            return;
        Vector2 a = w[lo];
        Vector2 d = w[hi] - a;
        float length = d.Length();
        float worst = 0f;
        int at = -1;
        for (int i = lo + 1; i < hi; i++)
        {
            float distance = length < 0.001f ? Vector2.Distance(w[i], a) : MathF.Abs((d.X * (w[i].Y - a.Y)) - (d.Y * (w[i].X - a.X))) / length;
            if (distance > worst)
            {
                worst = distance;
                at = i;
            }
        }
        if (at < 0 || worst <= tolerance)
            return;
        keep[at] = true;
        Reduce(w, keep, lo, at, tolerance);
        Reduce(w, keep, at, hi, tolerance);
    }

    /// <summary>A line through <paramref name="points"/> as a ribbon of this thickness: ONE quad per piece, and neighbouring pieces share their corner on the bisector of the joint (a miter, limited on sharp turns), so no gaps and no bumps.</summary>
    private static void AppendRibbon(List<OverlayQuad> into, List<Vector2> points, float thickness, Vector4 color)
    {
        var p = new List<Vector2>(points.Count);
        foreach (Vector2 v in points)
        {
            if (p.Count == 0 || Vector2.DistanceSquared(p[p.Count - 1], v) > 0.01f)
                p.Add(v);
        }
        if (p.Count < 2)
            return;
        float half = thickness * 0.5f;
        var off = new Vector2[p.Count];
        for (int i = 0; i < p.Count; i++)
        {
            Vector2 before = Vector2.Normalize(i > 0 ? p[i] - p[i - 1] : p[1] - p[0]);
            Vector2 after = i + 1 < p.Count ? Vector2.Normalize(p[i + 1] - p[i]) : before;
            Vector2 nBefore = new(-before.Y, before.X);
            Vector2 nAfter = new(-after.Y, after.X);
            Vector2 m = nBefore + nAfter;
            float ml = m.Length();
            if (ml < 0.001f)
            {
                off[i] = nAfter * half; // a U-turn
                continue;
            }
            m /= ml;
            float k = MathF.Max(Vector2.Dot(m, nAfter), 0.35f);
            off[i] = m * (half / k);
        }
        for (int i = 0; i + 1 < p.Count; i++)
            into.Add(new OverlayQuad(p[i] + off[i], p[i + 1] + off[i + 1], p[i + 1] - off[i + 1], p[i] - off[i], color.X, color.Y, color.Z, color.W));
    }

    /// <summary>The grip at the end of a handle; bigger and white, with a dark outline, while the mouse is over it.</summary>
    private static void AppendGrip(List<OverlayQuad> into, Vector2 at, float scale, bool hot)
    {
        if (!hot)
        {
            AppendKnot(into, at, 6f * scale, HandleColor, true);
            return;
        }
        AppendKnot(into, at, 9f * scale, EdgeColor, true);
        AppendKnot(into, at, 7.5f * scale, HoverColor, true);
    }

    /// <summary>
    /// Where the grip of one side of a point is SHOWN, in window pixels: where the handle is, but at least <see cref="MinGripPixels"/> from the point (same direction).
    /// A side with no length (a corner) points toward its neighbouring point.
    /// </summary>
    private Vector2 GripWindow(Trail trail, int i, bool outSide, float scale)
    {
        Vector3 real = outSide ? trail.Handles[i] : trail.HandlesIn[i];
        Vector2 knot = Canvas.ToWindow(trail.Knots[i]);
        Vector2 d = Canvas.ToWindow(real) - knot;
        float min = MinGripPixels * scale;
        float length = d.Length();
        if (length >= min)
            return knot + d;
        if (length > 0.5f)
            return knot + (d / length * min);
        int count = trail.Knots.Length;
        int neighbour = outSide ? i + 1 : i - 1;
        float sign = 1f;
        if (neighbour < 0 || neighbour >= count)
        {
            neighbour = outSide ? i - 1 : i + 1;
            sign = -1f;
        }
        Vector2 dir = neighbour >= 0 && neighbour < count ? (Canvas.ToWindow(trail.Knots[neighbour]) - knot) * sign : Vector2.Zero;
        float dl = dir.Length();
        dir = dl > 0.001f ? dir / dl : (outSide ? new Vector2(1f, 0f) : new Vector2(-1f, 0f));
        return knot + (dir * min);
    }

    /// <summary>A dart in the middle of <paramref name="from"/> and <paramref name="to"/> pointing from the first to the second (window pixels); nothing when they are the same point. ONE quad.</summary>
    private static void AppendArrow(List<OverlayQuad> into, Vector2 from, Vector2 to, float size, Vector4 color)
    {
        Vector2 d = to - from;
        float length = d.Length();
        if (length < 0.01f)
            return;
        d /= length;
        Vector2 c = (from + to) * 0.5f;
        Vector2 n = new(-d.Y, d.X);
        Vector2 tip = c + (d * size);
        Vector2 left = c - (d * size * 0.7f) + (n * size * 0.85f);
        Vector2 notch = c - (d * size * 0.2f);
        Vector2 right = c - (d * size * 0.7f) - (n * size * 0.85f);
        into.Add(new OverlayQuad(tip, right, notch, left, color.X, color.Y, color.Z, color.W));
    }

    /// <summary>A point of the path: a circle (an octagon: THREE quads) where the path bends, a square (ONE quad) where it has no curve.</summary>
    private static void AppendKnot(List<OverlayQuad> into, Vector2 c, float half, Vector4 color, bool round)
    {
        if (!round)
        {
            AppendSquare(into, c, half, color, false);
            return;
        }
        float r = half * 1.12f;
        var v = new Vector2[8];
        for (int k = 0; k < 8; k++)
        {
            double a = (Math.PI / 8.0) + (k * Math.PI / 4.0);
            v[k] = c + new Vector2((float)Math.Cos(a), (float)Math.Sin(a)) * r;
        }
        into.Add(new OverlayQuad(v[0], v[1], v[2], v[3], color.X, color.Y, color.Z, color.W));
        into.Add(new OverlayQuad(v[0], v[3], v[4], v[5], color.X, color.Y, color.Z, color.W));
        into.Add(new OverlayQuad(v[0], v[5], v[6], v[7], color.X, color.Y, color.Z, color.W));
    }

    private static void AppendSquare(List<OverlayQuad> into, Vector2 c, float half, Vector4 color, bool diamond)
    {
        if (diamond)
        {
            half *= 1.3f;
            into.Add(new OverlayQuad(c + new Vector2(0, -half), c + new Vector2(half, 0), c + new Vector2(0, half), c + new Vector2(-half, 0), color.X, color.Y, color.Z, color.W));
            return;
        }
        into.Add(new OverlayQuad(c + new Vector2(-half, -half), c + new Vector2(half, -half), c + new Vector2(half, half), c + new Vector2(-half, half), color.X, color.Y, color.Z, color.W));
    }

    /// <summary>A line of this thickness (window pixels). ONE quad, a little longer at both ends so that the joints of a curve have no gaps.</summary>
    private static void AppendLine(List<OverlayQuad> into, Vector2 a, Vector2 b, float thickness, Vector4 color)
    {
        Vector2 d = b - a;
        float length = d.Length();
        if (length < 0.001f)
            return;
        d /= length;
        Vector2 n = new Vector2(-d.Y, d.X) * (thickness * 0.5f);
        Vector2 ext = d * (thickness * 0.5f);
        Vector2 a2 = a - ext, b2 = b + ext;
        into.Add(new OverlayQuad(a2 + n, b2 + n, b2 - n, a2 - n, color.X, color.Y, color.Z, color.W));
    }
}
