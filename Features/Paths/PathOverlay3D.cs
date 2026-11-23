namespace SparkyEdit.Paths;

using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Numerics;

/// <summary>
/// The path of ONE clip as the Scene Viewer shows it, in POSITION units (X / Y: percent of the canvas, Y down; Z: scene units), the units of the Transform
/// "Position" parameter. The viewer turns them into world points. Every array is indexed by POINT except <see cref="Curve"/>: a point is a Position key of the clip, or several keys that
/// hold the same position (a pause, see <see cref="PathRuns"/>), shown once and known by the frame of its first key.
/// </summary>
public sealed record Trail3D(
    Clip Clip,
    Vector3[] Curve,          // the real evaluation of the Position track, sampled: every key is a sample, every leg gets several pieces
    int[] KeyAt,              // index into Curve of every key
    Vector3[] ArrowFrom,      // one arrow per leg (from -> to), pointing the way the clip goes
    Vector3[] ArrowTo,
    int[] KeyFrames,          // clip-local frame of every key
    Vector3[] Knots,          // the keys' points
    Vector3[] HandlesOut,     // the bezier control point on the leaving side of every key (a point, not an offset)
    Vector3[] HandlesIn,      // ... and on the arriving side
    ParamValue[] Rotations,   // the Rotation the clip has at every key (the facing line is drawn from it)
    float[] Reach,            // how long the facing line is at every key (a bigger Scale reaches further), the same 0.4 .. 3 as the flat overlay
    bool[] Selected,
    bool[] Editable,          // the selected points that show bezier handles (a Hold key has none)
    bool[] AtPlayhead,
    bool[] Corner,            // a sharp point (W): no handles, no curve
    bool[] Round,             // the path bends at this key
    int HoverIndex,
    PathGrabKind HoverKind,
    Vector3 NowPoint,         // where the clip is at the playhead
    int PassedSamples);       // how many samples of Curve lie before the playhead (the part already travelled)

/// <summary>
/// The 3D twin of <see cref="PathOverlay"/>: reads how the given clips travel (the curve their Position keys make, with Z, evaluated exactly the way the renderer does)
/// into <see cref="Trail3D"/> lists the Scene Viewer draws and picks. The keys stay the only truth: nothing is stored here but what is shown, no point is added by
/// this class (a point is made by placing the object at another time, see <see cref="PathPose"/>). Pure maths: no clips are changed, no UI, no GPU.
/// The same <see cref="PathView"/> as the flat overlay is used (Edit.Mask says which components of a dragged point are shown: the Scene Viewer passes X | Y | Z).
/// </summary>
public sealed class PathOverlay3D
{
    private const int MaxPiecesPerLeg = 64;

    private readonly List<Trail3D> _trails = [];
    private int _signature = int.MinValue;

    public IReadOnlyList<Trail3D> Trails => _trails;

    /// <summary>Changes whenever what is drawn changes (the viewer redraws its lines when it does).</summary>
    public int Version => _signature;

    public bool HasPath => _trails.Count > 0;

    /// <summary>Reads the clips again when their keys, the playhead, a drag in progress or the selection changed. True when the drawing changed.</summary>
    public bool Update(IReadOnlyList<Clip> clips, PathView view)
    {
        EffectRef transform = EffectRegistry.Transform.Ref;

        HashCode hash = new();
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
                    // (an all-zero ParamValue hashes like null: a point turned sharp or smooth again must still change the signature)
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

        _trails.Clear();
        foreach (Clip clip in clips)
        {
            if (BuildTrail(clip, view) is { } trail)
                _trails.Add(trail);
        }
        return true;
    }

    private static Trail3D? BuildTrail(Clip clip, PathView view)
    {
        EffectRef transform = EffectRegistry.Transform.Ref;
        if (clip.Track == null || clip.Type == ClipType.Audio || !EffectRegistry.Transform.AppliesToClip(clip))
            return null;
        int now = PathPose.LocalFrame(clip, view.Playhead);
        if (!RenderMode.IsThreeD(clip, now))
            return null; // a flat (2D) element's path is only drawn in the flat viewer (PathOverlay), a 3D element's only here

        ParamValue currentPosition = ClipEffects.Get(clip.Effects, transform, PathPose.PositionKey, now);
        ParamValue? livePosition = PathPose.LiveValue(view.Live, clip, PathPose.PositionKey, currentPosition);
        ParamValue? liveRotation = PathPose.LiveValue(view.Live, clip, PathPose.RotationKey, ClipEffects.Get(clip.Effects, transform, PathPose.RotationKey, now));
        ParamValue? liveScale = PathPose.LiveValue(view.Live, clip, PathPose.ScaleKey, ClipEffects.Get(clip.Effects, transform, PathPose.ScaleKey, now));

        // The keys as they are, plus what the drag in progress will make of them (the same rules as the flat overlay)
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
        Components mask = view.Edit?.Mask ?? (Components.X | Components.Y | Components.Z);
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
                        edited = edited with { Value = edited.Value.With(movedTo, mask) };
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
                    keys[p] = keys[p] with { Value = keys[p].Value.With(move.Position, mask) };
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
        var curveFrames = new List<double>();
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
            // as many pieces as frames, and enough for the length of the leg (position units: a unit is a percent of the canvas, or a Z unit)
            double length = Vector3.Distance(ToPoint(keys[leaving].Value), ToPoint(keys[arriving].Value)) + HandleLength(track.HandleAt(leaving)) + HandleLength(track.HandleInAt(arriving));
            int pieces = Math.Clamp(Math.Max(to - from, (int)Math.Ceiling(length / 4.0)), 1, MaxPiecesPerLeg);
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
        var rotations = new ParamValue[count];
        var reach = new float[count];
        var selected = new bool[count];
        var editable = new bool[count];
        var atPlayhead = new bool[count];
        var corner = new bool[count];
        var round = new bool[count];
        for (int i = 0; i < count; i++)
        {
            PathRuns.Run run = runs[i];
            int f = keys[run.First].Frame; // the point is known by the frame of its first key (the edits find the rest of a pause from it)
            frames[i] = f;
            knots[i] = ToPoint(keys[run.First].Value);
            handles[i] = knots[i] + ToPoint(track.HandleAt(run.Last)); // the way the path LEAVES the point
            handlesIn[i] = knots[i] - ToPoint(track.HandleInAt(run.First)); // the way it ARRIVES: the mirror of the other side, unless it was bent on its own (Shift)
            bool picked = false;
            if (view.Selected != null)
            {
                for (int k = run.First; k <= run.Last && !picked; k++)
                    picked = view.Selected.Contains(new PathSelection(clip.Id, keys[k].Frame));
            }
            selected[i] = picked;
            editable[i] = picked && keys[run.Last].Out != Interpolation.Hold; // only the clicked point shows handles (a straight one gets automatic ones to start from)
            bool here = now >= f && now <= keys[run.Last].Frame; // the playhead is on the point (or inside its pause)
            rotations[i] = here && liveRotation is { } lr ? lr : ClipEffects.Get(clip.Effects, transform, PathPose.RotationKey, f);
            ParamValue scale = here && liveScale is { } ls ? ls : ClipEffects.Get(clip.Effects, transform, PathPose.ScaleKey, f);
            reach[i] = (float)Math.Clamp(scale.X / 100.0, 0.4, 3.0);
            atPlayhead[i] = here;
            corner[i] = PathRuns.IsSharp(keys, run);
            round[i] = !corner[i] && PathRuns.Bends(keys, run);
        }
        int hoverIndex = -1;
        PathGrabKind hoverKind = PathGrabKind.Knot;
        if (view.Hover is { } over && over.ClipId == clip.Id)
        {
            hoverIndex = Array.IndexOf(frames, over.KeyFrame);
            hoverKind = over.Kind;
        }
        Vector3 nowPoint = ToPoint(track.Evaluate(now));
        int passed = 0;
        while (passed < curve.Count && curveFrames[passed] <= now)
            passed++;
        if (now <= first)
            passed = 0; // the object has not left the first key yet
        return new Trail3D(clip, [.. curve], keyAt, [.. arrowFrom], [.. arrowTo], frames, knots, handles, handlesIn, rotations, reach, selected, editable, atPlayhead, corner, round, hoverIndex, hoverKind, nowPoint, passed);
    }

    private static double HandleLength(ParamValue h) => Math.Sqrt((h.X * h.X) + (h.Y * h.Y) + (h.Z * h.Z));

    private static Vector3 ToPoint(ParamValue p) => new((float)p.X, (float)p.Y, (float)p.Z);

    /// <summary>The selected points as they are drawn now (clip, clip-local key frame, point in position units), for dragging them together.</summary>
    public List<(Clip Clip, int KeyFrame, Vector3 Knot)> KnotsOf(HashSet<PathSelection> selected)
    {
        var found = new List<(Clip Clip, int KeyFrame, Vector3 Knot)>();
        foreach (Trail3D trail in _trails)
        {
            for (int i = 0; i < trail.Knots.Length; i++)
            {
                if (selected.Contains(new PathSelection(trail.Clip.Id, trail.KeyFrames[i])))
                    found.Add((trail.Clip, trail.KeyFrames[i], trail.Knots[i]));
            }
        }
        return found;
    }

    /// <summary>Every point of the paths shown (Ctrl+A).</summary>
    public List<PathSelection> AllKnots()
    {
        var found = new List<PathSelection>();
        foreach (Trail3D trail in _trails)
        {
            for (int i = 0; i < trail.Knots.Length; i++)
                found.Add(new PathSelection(trail.Clip.Id, trail.KeyFrames[i]));
        }
        return found;
    }
}
