namespace SparkyEdit.Paths;

using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// The Motion Path tool, as keyframes. There is no path object: a path is what the Position keys of a clip already draw, and the tool only makes
/// them the easy way. A POSE is the Position, Rotation and Scale of a clip at one frame; every time a picture is placed (moved, turned or resized
/// in the viewer) its whole pose is keyed at the playhead. Place it, play, place it again: that is a path with two keys.
/// Everything written here is an ordinary Transform keyframe (the Effect Controls panel, the graph and the timeline edit it like any other), and
/// ROUNDING is not a baked copy of the curve but the <see cref="Interpolation.Smooth"/> mode of the Position keys: move a key and the curve follows.
/// One call = ONE undo step. Locked tracks and clips without a Transform are skipped silently (the rule of every effect edit, see EffectOperations).
/// </summary>
public static class PathPose
{
    public const string PositionKey = "position";
    public const string RotationKey = "rotation";
    public const string ScaleKey = "scale";

    private static readonly string[] PoseParams = [PositionKey, RotationKey, ScaleKey];

    /// <summary>The clip-local frame of a timeline frame (the same one the effect edits use: clamped into the clip).</summary>
    public static int LocalFrame(Clip clip, int timelineFrame) => Math.Clamp(timelineFrame - clip.Start, 0, Math.Max(0, clip.Duration - 1));

    /// <summary>
    /// A placement in the viewer, as ONE undo step: <paramref name="writeDrag"/> writes the dragged value (the viewer passes "end the scrub"), and around it
    /// (1) a clip that has no motion yet gets the pose it had BEFORE the drag keyed at <paramref name="recordFrame"/> (where the recording began, a timeline
    /// frame) so that it travels from there, and (2) the whole pose is keyed at <paramref name="playhead"/>, with the Position keys rounded when
    /// <paramref name="round"/> is on.
    /// </summary>
    public static void Commit(IReadOnlyList<Clip> clips, int recordFrame, int playhead, bool round, Action writeDrag)
    {
        try
        {
            using var _ = ChangeTracker.Track(label: "Motion path key");
            KeyStarts(clips, recordFrame, playhead);
            writeDrag();
            KeyPoses(clips, playhead, round);
        }
        catch (Exception ex)
        {
            SparkyEdit.TimelinePanel.Features.CommandFailure.Report("Could not key the pose", ex);
        }
    }

    /// <summary>
    /// Rounds (Smooth) or straightens (Linear) the Position keys of these clips. Rounding leaves a key alone that has a speed curve (that pace is
    /// somebody's work); straightening takes every Smooth key. Returns how many clips changed. One undo step.
    /// </summary>
    public static int SetRound(IReadOnlyList<Clip> clips, bool round)
    {
        if (clips.Count == 0)
            return 0;

        EffectRef transform = EffectRegistry.Transform.Ref;
        var plan = new List<(Clip Clip, ClipEffects? Next)>();
        foreach (Clip clip in clips)
        {
            if (!CanEdit(clip) || !ClipEffects.IsAnimated(clip.Effects, transform, PositionKey))
                continue;
            ClipEffects? next = WithRounding(clip.Effects, round);
            if (!Equals(next, clip.Effects))
                plan.Add((clip, next));
        }
        if (plan.Count == 0)
            return 0;

        using var _ = ChangeTracker.Track(label: round ? "Round motion path" : "Straighten motion path");
        foreach ((Clip clip, ClipEffects? next) in plan)
            clip.Effects = next;
        return plan.Count;
    }

    /// <summary>
    /// The value a Transform parameter of <paramref name="clip"/> has right now WHILE a scrub is running (a picture dragged in the viewer, a field dragged in the
    /// Effect Controls): <paramref name="current"/> with the scrub's components put over it. Null when no scrub touches this clip's parameter.
    /// </summary>
    public static ParamValue? LiveValue(EffectScrubSession? scrub, Clip clip, string key, ParamValue current)
    {
        if (scrub == null || scrub.Effect.DefId != EffectRegistry.Transform.Ref.DefId)
            return null;
        bool mine = false;
        foreach (Clip c in scrub.Clips)
        {
            if (c.Id == clip.Id)
            {
                mine = true;
                break;
            }
        }
        if (!mine)
            return null;

        if (scrub.ParamKey == key)
        {
            ParamValue shown = scrub.PerClip != null && scrub.PerClip.TryGetValue(clip.Id, out ParamValue own) ? own : scrub.Preview;
            return current.With(shown, scrub.Mask);
        }
        if (scrub.Companion is { } companion && companion.Key == key && companion.Values.TryGetValue(clip.Id, out ParamValue companionValue))
            return current.With(companionValue, companion.Mask);
        return null;
    }

    /// <summary>
    /// The path edit mode, one release = ONE undo step: moves the point of the Position key at <paramref name="keyFrame"/> (clip-local) to
    /// <paramref name="position"/> (X and Y only) and/or sets its bezier handle (<paramref name="setHandle"/>; a null <paramref name="handle"/> = automatic again).
    /// <paramref name="handleIn"/> is the incoming side bent on its own (Shift held); null = it mirrors the handle.
    /// A handle set on a straight point rounds it (and the leg that arrives at it). It never adds or removes a key.
    /// </summary>
    public static void CommitEdit(Clip clip, int keyFrame, ParamValue? position, bool setHandle, ParamValue? handle, ParamValue? handleIn = null, Components mask = Components.X | Components.Y)
    {
        if (!CanEdit(clip))
            return;
        try
        {
            EffectRef transform = EffectRegistry.Transform.Ref;
            ClipEffects? fx = clip.Effects;
            if (position is { } moved)
                fx = WithPointValue(fx, transform, keyFrame, moved, mask);
            if (setHandle)
                fx = WithHandle(fx, transform, keyFrame, handle, handleIn);
            if (Equals(fx, clip.Effects))
                return;
            using var _ = ChangeTracker.Track(label: "Edit motion path");
            clip.Effects = fx;
        }
        catch (Exception ex)
        {
            SparkyEdit.TimelinePanel.Features.CommandFailure.Report("Could not edit the path", ex);
        }
    }

    // ---------------------------------------------------------------- live edit ----------------------------------------------------------------

    private static volatile Dictionary<int, ClipEffects?>? s_live;

    /// <summary>Counts every change of the live edit (the viewer redraws the picture when it moves).</summary>
    public static int LiveVersion { get; private set; }

    /// <summary>
    /// The path edit that is being dragged, SHOWN on the picture before anything is written: the clips it touches get the effects they will have after the release
    /// (see <see cref="LiveEffects"/>). Null ends it. Nothing is written to the clips.
    /// </summary>
    public static void SetLive(PathEditPreview? preview)
    {
        if (preview is not { } p)
        {
            if (s_live != null)
            {
                s_live = null;
                LiveVersion++;
            }
            return;
        }
        try
        {
            EffectRef transform = EffectRegistry.Transform.Ref;
            Dictionary<int, ClipEffects?> live = [];
            ClipEffects? Staged(Clip clip) => live.TryGetValue(clip.Id, out ClipEffects? staged) ? staged : clip.Effects;

            if (CanEdit(p.Clip))
            {
                ClipEffects? fx = Staged(p.Clip);
                if (p.Position is { } moved)
                    fx = WithPointValue(fx, transform, p.KeyFrame, moved, p.Mask);
                if (p.Handle != null)
                    fx = WithHandle(fx, transform, p.KeyFrame, p.Handle, p.HandleIn);
                live[p.Clip.Id] = fx;
            }
            if (p.Group != null)
            {
                foreach (PathKnotMove move in p.Group)
                {
                    if (CanEdit(move.Clip))
                        live[move.Clip.Id] = WithPointValue(Staged(move.Clip), transform, move.KeyFrame, move.Position, p.Mask);
                }
            }
            s_live = live;
            LiveVersion++;
        }
        catch
        {
            s_live = null; // a preview that cannot be built is simply not shown on the picture
        }
    }

    /// <summary>The effects of the clip as the scene should see them right now: the live path edit's, or the clip's own.</summary>
    public static ClipEffects? LiveEffects(Clip clip) => s_live is { } live && live.TryGetValue(clip.Id, out ClipEffects? fx) ? fx : clip.Effects;

    /// <summary>
    /// Several selected points dragged together, ONE undo step: each Position key (clip-local frame) moves to its own new position (X and Y only).
    /// Locked tracks and clips without a Transform are skipped, like everywhere else.
    /// </summary>
    public static void CommitMoves(IReadOnlyList<(Clip Clip, int KeyFrame, ParamValue Position)> moves, Components mask = Components.X | Components.Y)
    {
        try
        {
            EffectRef transform = EffectRegistry.Transform.Ref;
            Dictionary<int, ClipEffects?> working = [];
            Dictionary<int, Clip> clips = [];
            foreach ((Clip clip, int keyFrame, ParamValue position) in moves)
            {
                if (!CanEdit(clip))
                    continue;
                ClipEffects? before = working.TryGetValue(clip.Id, out ClipEffects? staged) ? staged : clip.Effects;
                working[clip.Id] = WithPointValue(before, transform, keyFrame, position, mask);
                clips[clip.Id] = clip;
            }
            var changes = new List<(Clip Clip, ClipEffects? Effects)>();
            foreach ((int id, ClipEffects? next) in working)
            {
                if (!Equals(next, clips[id].Effects))
                    changes.Add((clips[id], next));
            }
            if (changes.Count == 0)
                return;
            using var _ = ChangeTracker.Track(label: moves.Count > 1 ? "Edit motion path points" : "Edit motion path");
            foreach ((Clip clip, ClipEffects? effects) in changes)
                clip.Effects = effects;
        }
        catch (Exception ex)
        {
            SparkyEdit.TimelinePanel.Features.CommandFailure.Report("Could not edit the path", ex);
        }
    }

    /// <summary>The handle logic of <see cref="CommitEdit"/>: sets the handle(s) of the key at <paramref name="keyFrame"/> (null = automatic) and rounds a straight point that gets one.</summary>
    private static ClipEffects? WithHandle(ClipEffects? fx, EffectRef transform, int keyFrame, ParamValue? handle, ParamValue? handleIn)
    {
        // A handle only bends a rounded (Smooth) curve, so dragging one on a straight point rounds that point and the leg that arrives at it
        // (a key with a speed curve keeps its pace: it is somebody's work). Both legs next to the point then follow the handle.
        // A pause (keys holding the same position) is ONE point: all of its keys get the same handles, so the leg that arrives at it follows the handle of the first key
        // and the leg that leaves it the handle of the last one, and the pause itself stays still.
        foreach (int frame in PathRuns.FramesAt(ClipEffects.KeysOf(fx, transform, PositionKey), keyFrame))
        {
            if (handle != null)
                fx = WithRoundedAround(fx, transform, frame);
            fx = ClipEffects.WithKeyHandle(fx, transform, PositionKey, frame, handle, handle == null ? null : handleIn);
        }
        return fx;
    }

    /// <summary>Sets the masked components of the Position key at <paramref name="keyFrame"/> and of every other key of the same pause (keys holding the same position are ONE point and move together).</summary>
    private static ClipEffects? WithPointValue(ClipEffects? fx, EffectRef transform, int keyFrame, ParamValue value, Components mask)
    {
        foreach (int frame in PathRuns.FramesAt(ClipEffects.KeysOf(fx, transform, PositionKey), keyFrame))
            fx = ClipEffects.WithKeyValue(fx, transform, PositionKey, frame, value, mask);
        return fx;
    }

    /// <summary>
    /// The point at <paramref name="keyFrame"/> and the leg that arrives at it become Smooth (what makes the path BEND there: a circle instead of a square), unless they are
    /// already, or a Hold. A speed curve on the key is kept: it is the PACE, the route is none of its business.
    /// </summary>
    private static ClipEffects? WithRoundedAround(ClipEffects? fx, EffectRef transform, int keyFrame)
    {
        IReadOnlyList<Keyframe> keys = ClipEffects.KeysOf(fx, transform, PositionKey);
        HashSet<int> round = [];
        for (int i = 0; i < keys.Count; i++)
        {
            if (keys[i].Frame != keyFrame)
                continue;
            if (keys[i].Out == Interpolation.Linear)
                round.Add(keys[i].Frame);
            if (i > 0 && keys[i - 1].Out == Interpolation.Linear)
                round.Add(keys[i - 1].Frame);
        }
        return round.Count > 0 ? ClipEffects.WithKeyInterpolation(fx, transform, PositionKey, round, Interpolation.Smooth, keepSpeedCurve: true) : fx;
    }

    /// <summary>True when the point at <paramref name="keyFrame"/> is a sharp point: handles of length 0 on both sides (no curve at all).</summary>
    public static bool IsCorner(Clip clip, int keyFrame)
    {
        foreach (Keyframe k in ClipEffects.KeysOf(clip.Effects, EffectRegistry.Transform.Ref, PositionKey))
        {
            if (k.Frame == keyFrame)
                return k.Handle is { } h && KeyframeTrack.IsZeroHandle(h) && (k.HandleIn is not { } hi || KeyframeTrack.IsZeroHandle(hi));
        }
        return false;
    }

    /// <summary>True when the point is drawn as a circle: the path bends there (the key or the leg that arrives at it is Smooth) and it is not a sharp point.</summary>
    public static bool IsRound(Clip clip, int keyFrame)
    {
        IReadOnlyList<Keyframe> keys = ClipEffects.KeysOf(clip.Effects, EffectRegistry.Transform.Ref, PositionKey);
        for (int i = 0; i < keys.Count; i++)
        {
            if (keys[i].Frame != keyFrame)
                continue;
            return !IsCorner(clip, keyFrame) && PathRuns.Bends(keys, PathRuns.Around(keys, i));
        }
        return false;
    }

    /// <summary>
    /// W, ONE undo step: toggles what the points LOOK like. When every given point is round (a circle) they become sharp points (squares: no handles, no curve); otherwise
    /// (a square, whether it is sharp or just straight) they become round (circles: the path bends through them, automatic handles).
    /// </summary>
    public static void SetCorners(IReadOnlyList<(Clip Clip, int KeyFrame)> points)
    {
        bool allRound = true;
        bool any = false;
        foreach ((Clip clip, int frame) in points)
        {
            if (!CanEdit(clip))
                continue;
            any = true;
            allRound &= IsRound(clip, frame);
        }
        SparkyLogger.Log($"SetCorners: {points.Count} point(s), editable={any}, allRound={allRound}", "W", "ScenePath");
        if (!any)
            return;
        try
        {
            EffectRef transform = EffectRegistry.Transform.Ref;
            var changes = new List<(Clip Clip, ClipEffects? Effects)>();
            Dictionary<int, ClipEffects?> working = [];
            foreach ((Clip clip, int frame) in points)
            {
                if (!CanEdit(clip))
                    continue;
                ClipEffects? before = working.TryGetValue(clip.Id, out ClipEffects? staged) ? staged : clip.Effects;
                if (allRound)
                {
                    working[clip.Id] = WithHandle(before, transform, frame, new ParamValue(0, 0), null); // sharp: zero handles on both sides, no curve
                }
                else
                {
                    ClipEffects? rounded = WithRoundedAround(before, transform, frame); // W asked for a circle
                    // a sharp point loses its zero handles (automatic again); a point with a handle set by hand keeps it
                    bool sharp = ClipEffects.KeysOf(rounded, transform, PositionKey) is { } keys && keys.Any(k => k.Frame == frame && k.Handle is { } h && KeyframeTrack.IsZeroHandle(h));
                    working[clip.Id] = sharp ? WithHandle(rounded, transform, frame, null, null) : rounded;
                }
            }
            foreach ((Clip clip, int ignoredFrame) in points)
            {
                if (working.TryGetValue(clip.Id, out ClipEffects? next) && !Equals(next, clip.Effects) && !changes.Exists(c => c.Clip.Id == clip.Id))
                    changes.Add((clip, next));
            }
            SparkyLogger.Log($"SetCorners: {changes.Count} clip(s) changed -> {(allRound ? "sharp" : "round")}", "W", "ScenePath");
            if (changes.Count == 0 && points.Count > 0)
            {
                foreach (Keyframe k in ClipEffects.KeysOf(points[0].Clip.Effects, transform, PositionKey))
                    SparkyLogger.Log($"  key {k.Frame}: out={k.Out}, curve={(k.Curve != null)}, handle={k.Handle}, handleIn={k.HandleIn}", "W", "ScenePath");
            }
            if (changes.Count == 0)
                return;
            using var tracked = ChangeTracker.Track(label: allRound ? "Sharp points" : "Smooth points");
            foreach ((Clip clip, ClipEffects? effects) in changes)
                clip.Effects = effects;
        }
        catch (Exception ex)
        {
            SparkyEdit.TimelinePanel.Features.CommandFailure.Report("Could not edit the path", ex);
        }
    }

    /// <summary>The handle length of a rounded point, as a share of the distance to its nearer neighbour: what the mouse sets in the V modal (never 0: that would be a sharp point).</summary>
    public const double RoundShareMin = 0.05;
    public const double RoundShareMax = 0.9;

    /// <summary>
    /// The effects the given points' clips get when their corners are rounded (V): each point becomes a smooth point with a mirrored pair of handles along the bisector of the
    /// two legs that meet there (so the curve flows through it instead of pinching), as long as <paramref name="share"/> of the nearer leg. The first and the last point of a path have
    /// only one leg and are left alone. Nothing is written.
    /// </summary>
    private static Dictionary<int, (Clip Clip, ClipEffects? Effects)> BuildRounded(IReadOnlyList<(Clip Clip, int KeyFrame)> points, double share)
    {
        share = Math.Clamp(share, RoundShareMin, RoundShareMax);
        EffectRef transform = EffectRegistry.Transform.Ref;
        Dictionary<int, (Clip Clip, ClipEffects? Effects)> working = [];
        foreach ((Clip clip, int frame) in points)
        {
            if (!CanEdit(clip))
                continue;
            ClipEffects? before = working.TryGetValue(clip.Id, out var staged) ? staged.Effects : clip.Effects;
            IReadOnlyList<Keyframe> keys = ClipEffects.KeysOf(before, transform, PositionKey);
            int i = -1;
            for (int k = 0; k < keys.Count; k++)
            {
                if (keys[k].Frame == frame)
                {
                    i = k;
                    break;
                }
            }
            if (i < 0)
                continue; // no key here
            PathRuns.Run pause = PathRuns.Around(keys, i); // keys holding the same position are ONE point: the leg before it ends at its first key, the leg after it starts at its last
            if (pause.First <= 0 || pause.Last >= keys.Count - 1)
                continue; // an end of the path: one leg only, nothing to round

            ParamValue prev = keys[pause.First - 1].Value;
            ParamValue at = keys[i].Value;
            ParamValue next = keys[pause.Last + 1].Value;
            double inX = at.X - prev.X, inY = at.Y - prev.Y, inZ = at.Z - prev.Z;
            double outX = next.X - at.X, outY = next.Y - at.Y, outZ = next.Z - at.Z;
            double lengthIn = Math.Sqrt((inX * inX) + (inY * inY) + (inZ * inZ));
            double lengthOut = Math.Sqrt((outX * outX) + (outY * outY) + (outZ * outZ));
            double nearer = Math.Min(lengthIn, lengthOut);
            if (nearer < 1e-9)
                continue; // two keys on the same spot: no direction

            // the way the curve passes through: the bisector of the two legs (their unit vectors added)
            double dx = (inX / lengthIn) + (outX / lengthOut);
            double dy = (inY / lengthIn) + (outY / lengthOut);
            double dz = (inZ / lengthIn) + (outZ / lengthOut);
            double size = Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
            if (size < 1e-6)
            {
                // a complete turn back (the next key lies where the previous one was): the curve passes sideways
                dx = -inY;
                dy = inX;
                dz = 0.0;
                size = Math.Sqrt((dx * dx) + (dy * dy));
                if (size < 1e-9)
                    continue;
            }
            double length = nearer * share / size;
            working[clip.Id] = (clip, WithHandle(before, transform, frame, new ParamValue(dx * length, dy * length, dz * length), null));
        }
        return working;
    }

    /// <summary>
    /// The V modal's preview: the points' corners as they will be rounded with <paramref name="share"/> (see <see cref="BuildRounded"/>), SHOWN on the picture and on the path
    /// (<see cref="LiveEffects"/>) before anything is written. <see cref="SetLive"/> with null ends it.
    /// </summary>
    public static void SetLiveRound(IReadOnlyList<(Clip Clip, int KeyFrame)> points, double share)
    {
        try
        {
            Dictionary<int, ClipEffects?> live = [];
            foreach ((int id, var entry) in BuildRounded(points, share))
                live[id] = entry.Effects;
            s_live = live;
            LiveVersion++;
        }
        catch
        {
            s_live = null; // a preview that cannot be built is simply not shown
        }
    }

    /// <summary>V confirmed, ONE undo step: the given points' corners are rounded with <paramref name="share"/> (see <see cref="BuildRounded"/>). Returns how many clips changed.</summary>
    public static int CommitRound(IReadOnlyList<(Clip Clip, int KeyFrame)> points, double share)
    {
        try
        {
            var changes = new List<(Clip Clip, ClipEffects? Effects)>();
            foreach (var entry in BuildRounded(points, share).Values)
            {
                if (!Equals(entry.Effects, entry.Clip.Effects))
                    changes.Add((entry.Clip, entry.Effects));
            }
            if (changes.Count == 0)
                return 0;
            using var tracked = ChangeTracker.Track(label: "Round corners");
            foreach ((Clip clip, ClipEffects? effects) in changes)
                clip.Effects = effects;
            return changes.Count;
        }
        catch (Exception ex)
        {
            SparkyEdit.TimelinePanel.Features.CommandFailure.Report("Could not edit the path", ex);
            return 0;
        }
    }

    /// <summary>
    /// Delete on selected path points, ONE undo step: the pose keys (Position, Rotation, Scale) at each point's frame are removed. A parameter whose last key goes becomes a plain
    /// value (the one it had there), so deleting every point of a clip ends its motion. Locked tracks and clips without a Transform are skipped. Returns how many points were deleted.
    /// </summary>
    public static int DeletePoints(IReadOnlyList<(Clip Clip, int KeyFrame)> points)
    {
        try
        {
            EffectRef transform = EffectRegistry.Transform.Ref;
            Dictionary<int, ClipEffects?> working = [];
            Dictionary<int, Clip> clips = [];
            int count = 0;
            foreach ((Clip clip, int keyFrame) in points)
            {
                if (!CanEdit(clip))
                    continue;
                ClipEffects? fx = working.TryGetValue(clip.Id, out ClipEffects? staged) ? staged : clip.Effects;
                HashSet<int> frames = [.. PathRuns.FramesAt(ClipEffects.KeysOf(fx, transform, PositionKey), keyFrame)]; // a pause is ONE point: all of its keys go (found before the first key is deleted)
                foreach (string key in PoseParams)
                {
                    if (ParamApplies(clip, key) && ClipEffects.IsAnimated(fx, transform, key))
                        fx = ClipEffects.WithKeysDeleted(fx, transform, key, frames);
                }
                working[clip.Id] = fx;
                clips[clip.Id] = clip;
                count++;
            }
            var changes = new List<(Clip Clip, ClipEffects? Effects)>();
            foreach ((int id, ClipEffects? next) in working)
            {
                if (!Equals(next, clips[id].Effects))
                    changes.Add((clips[id], next));
            }
            if (changes.Count == 0)
                return 0;
            using var _ = ChangeTracker.Track(label: count > 1 ? "Delete motion path points" : "Delete motion path point");
            foreach ((Clip clip, ClipEffects? effects) in changes)
                clip.Effects = effects;
            return count;
        }
        catch (Exception ex)
        {
            SparkyEdit.TimelinePanel.Features.CommandFailure.Report("Could not delete the points", ex);
            return 0;
        }
    }

    /// <summary>True when the clip moves along a path (its Position has keys that count).</summary>
    public static bool HasMotion(Clip clip) => ClipEffects.IsAnimated(clip.Effects, EffectRegistry.Transform.Ref, PositionKey);

    // ------------------------------------------------------------------------------------------------------------------------------------------

    /// <summary>A parameter that is not keyed yet keeps the value it has now at the frame the recording began (so the clip starts there and travels to the new pose).</summary>
    private static void KeyStarts(IReadOnlyList<Clip> clips, int recordFrame, int playhead)
    {
        EffectRef transform = EffectRegistry.Transform.Ref;
        foreach (Clip clip in clips)
        {
            if (!CanEdit(clip))
                continue;
            int start = LocalFrame(clip, recordFrame);
            if (start >= LocalFrame(clip, playhead))
                continue; // the placement is the first pose: nothing before it to keep

            ClipEffects? fx = clip.Effects;
            foreach (string key in PoseParams)
            {
                if (!ParamApplies(clip, key) || ClipEffects.IsAnimated(fx, transform, key))
                    continue;
                fx = ClipEffects.WithKeyAdded(fx, transform, key, start);
            }
            if (!Equals(fx, clip.Effects))
                clip.Effects = fx;
        }
    }

    /// <summary>A key for Position, Rotation and Scale at the playhead: the one just dragged is already there, the others get the value they have at this frame.</summary>
    private static void KeyPoses(IReadOnlyList<Clip> clips, int playhead, bool round)
    {
        EffectRef transform = EffectRegistry.Transform.Ref;
        foreach (Clip clip in clips)
        {
            if (!CanEdit(clip))
                continue;
            int local = LocalFrame(clip, playhead);
            ClipEffects? fx = clip.Effects;
            foreach (string key in PoseParams)
            {
                if (ParamApplies(clip, key))
                    fx = ClipEffects.WithKeyAdded(fx, transform, key, local);
            }
            if (round)
                fx = WithRounding(fx, true);
            if (!Equals(fx, clip.Effects))
                clip.Effects = fx;
        }
    }

    private static ClipEffects? WithRounding(ClipEffects? fx, bool round)
    {
        EffectRef transform = EffectRegistry.Transform.Ref;
        HashSet<int> frames = [];
        foreach (Keyframe k in ClipEffects.KeysOf(fx, transform, PositionKey))
        {
            bool take = round ? k.Out == Interpolation.Linear : k.Out == Interpolation.Smooth;
            if (take)
                frames.Add(k.Frame);
        }
        return frames.Count == 0 ? fx : ClipEffects.WithKeyInterpolation(fx, transform, PositionKey, frames, round ? Interpolation.Smooth : Interpolation.Linear, keepSpeedCurve: true);
    }

    private static bool CanEdit(Clip clip)
        => clip.Track != null && !clip.Track.IsLocked && clip.Duration >= 1 && clip.Type != ClipType.Audio && EffectRegistry.Transform.AppliesToClip(clip);

    /// <summary>Scale, for one, does not exist on a camera or a sound.</summary>
    private static bool ParamApplies(Clip clip, string key) => EffectRegistry.FindParam(EffectRegistry.Transform.Ref.DefId, key)?.AppliesToClip(clip) ?? false;
}
