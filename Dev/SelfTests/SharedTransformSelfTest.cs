namespace SparkyEdit.Dev.SelfTests;

using SparkyEdit.AssetPanel;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.Features;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using SparkyEdit.ViewerPanel;
using AssetCore = SparkyEdit.AssetPanel.Core;

/// <summary>
/// <c>SparkyEdit --shared-transform-test</c> checks shared transforms (SharedTransformAsset) without a window, a GPU or media files:
/// an untouched group changes nothing, members move together while a clip outside it stays put, a rotation turns every member about ONE pivot,
/// the movement follows the TIMELINE's clock (a member that starts later joins it in progress), undo / redo, and the project file round trip.
/// </summary>
public static class SharedTransformSelfTest
{
    public const string Flag = "--shared-transform-test";

    private const double Tolerance = 1e-3;

    public static int Run(string[] args)
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "sparky-shared-transform-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            Fixture f = Setup();
            TestUntouchedGroupChangesNothing(f);
            TestMembersMoveTogether(f);
            TestRotationAboutOnePivot(f);
            TestIndividualOriginsAndPower(f);
            TestTimelineClock(f);
            TestOneGroupPerClipAndRemove(f);
            TestUndoRedo(f);
            TestDragPreview(f);
            TestRowOperations(f);
            TestViewerOverlayFollowsGroup(f);
            TestGroupDragMath();
            TestSetParamsIsOneStep(f);
            TestScriptApi(f);
            TestSaveRoundTrip(f, tempRoot);
            TestClipLookCoversEveryClipProperty();
            TestCopyPasteKeepsGroup();
            TestDuplicateKeepsGroup();
            TestPasteAttributesAndGroup();
            TestRemoveAttributes();
            // TestHybridGroupPivotRules(); (added with the 3D work)
            Console.WriteLine("SharedTransformSelfTest: all passed");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"SharedTransformSelfTest FAILED: {ex.Message}\n{ex}");
            return 1;
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private sealed record Fixture(Timeline Timeline, Clip A, Clip B, Clip Control);

    private static void Check(string name, bool ok)
    {
        if (!ok)
            throw new InvalidOperationException($"Check failed: {name}");
    }

    private static bool Near(double a, double b, double tolerance = Tolerance) => Math.Abs(a - b) <= tolerance;

    private static double CanvasWorldW => ScenePolicy.CanvasWorldHeight * ScenePolicy.DefaultCanvasWidth / ScenePolicy.DefaultCanvasHeight;

    /// <summary>Three picture clips on three tracks at different places: A (frames 0-120), B (starts later, frame 30-120) and a control that never joins a group.</summary>
    private static Fixture Setup()
    {
        var tl = new Timeline { Name = "Shared", FrameRate = FrameRate.Fps30 };
        TimelineEditor.Timeline.ReplaceAll([tl], tl);
        TimelineEditor.History.ClearAll();

        Clip Make(int track, int start, int duration, string name, double x, double y)
        {
            var asset = new ImageAsset { Name = name, Metadata = new ImageMetadata { Width = 1920, Height = 1080 } };
            Track t = tl.EnsureTrackExists(track);
            var clip = new Clip { Type = ClipType.Image, Asset = asset, Track = t, Start = start, Duration = duration };
            t.Clips.Add(clip);
            TimelineEditor.Effects.SetParam([clip], EffectRegistry.Transform.Ref, "position", new ParamValue(x, y), Components.X | Components.Y, 0);
            return clip;
        }

        Clip a = Make(0, 0, 120, "A", -20, 0);
        Clip b = Make(1, 30, 90, "B", 20, 10);
        Clip control = Make(2, 0, 120, "Control", 0, -10);
        TimelineEditor.History.ClearAll();
        return new Fixture(tl, a, b, control);
    }

    private static Vector3 Center(Fixture f, int frame, Clip clip)
    {
        RenderScene scene = SceneBuilder.Build(f.Timeline, frame);
        RenderLayer? layer = scene.Layers.FirstOrDefault(l => ReferenceEquals(l.Source.Clip, clip));
        Check($"clip {clip.Asset?.Name} is drawn at frame {frame}", layer != null);
        return Vector3.Transform(Vector3.Zero, layer!.Model);
    }

    private static SharedTransformAsset NewGroup(Fixture f, params Clip[] members)
    {
        SharedTransformAsset group = SharedTransforms.Create();
        SharedTransforms.Apply(members, group);
        return group;
    }

    private static void TestUntouchedGroupChangesNothing(Fixture f)
    {
        Vector3 beforeA = Center(f, 45, f.A), beforeB = Center(f, 45, f.B);
        SharedTransformAsset group = NewGroup(f, f.A, f.B);
        Check("A and B joined the group", ReferenceEquals(f.A.SharedTransform, group) && ReferenceEquals(f.B.SharedTransform, group));
        Check("a group nobody has edited moves nothing (A)", Vector3.Distance(beforeA, Center(f, 45, f.A)) < Tolerance);
        Check("a group nobody has edited moves nothing (B)", Vector3.Distance(beforeB, Center(f, 45, f.B)) < Tolerance);
        SharedTransforms.Remove([f.A, f.B]);
    }

    private static void TestMembersMoveTogether(Fixture f)
    {
        Vector3 a0 = Center(f, 45, f.A), b0 = Center(f, 45, f.B), c0 = Center(f, 45, f.Control);
        SharedTransformAsset group = NewGroup(f, f.A, f.B);

        SharedTransforms.SetParam(group, "position", new ParamValue(10, 0), Components.X | Components.Y, 0);

        double expected = 0.10 * CanvasWorldW;
        Vector3 a1 = Center(f, 45, f.A), b1 = Center(f, 45, f.B), c1 = Center(f, 45, f.Control);
        Check("A moved by the group's position", Near(a1.X - a0.X, expected) && Near(a1.Y, a0.Y));
        Check("B moved by exactly the same amount", Near(b1.X - b0.X, expected) && Near(b1.Y, b0.Y));
        Check("a clip outside the group did not move", Vector3.Distance(c0, c1) < Tolerance);

        SharedTransforms.Remove([f.A, f.B]);
        SharedTransforms.SetParam(group, "position", new ParamValue(0, 0), Components.X | Components.Y, 0);
        Check("clips taken out go back to their own place", Vector3.Distance(a0, Center(f, 45, f.A)) < Tolerance);
    }

    private static void TestRotationAboutOnePivot(Fixture f)
    {
        Vector3 a0 = Center(f, 45, f.A), b0 = Center(f, 45, f.B);
        SharedTransformAsset group = NewGroup(f, f.A, f.B);
        // The pivot stays at the canvas centre (the default anchor); both members turn a quarter turn about it
        SharedTransforms.SetParam(group, "rotation", new ParamValue(0, 0, 90), Components.Z, 0);

        Vector3 a1 = Center(f, 45, f.A), b1 = Center(f, 45, f.B);
        Check("A kept its distance from the pivot", Near(a1.Length(), a0.Length()));
        Check("B kept its distance from the pivot", Near(b1.Length(), b0.Length()));
        Check("A turned a quarter about the pivot", Near(Vector2.Dot(new Vector2(a0.X, a0.Y), new Vector2(a1.X, a1.Y)), 0.0, 1e-2));
        Check("B turned a quarter about the pivot", Near(Vector2.Dot(new Vector2(b0.X, b0.Y), new Vector2(b1.X, b1.Y)), 0.0, 1e-2));
        // Same turning direction for both (the cross product of before x after has the same sign)
        double crossA = a0.X * a1.Y - a0.Y * a1.X, crossB = b0.X * b1.Y - b0.Y * b1.X;
        Check("both members turn the same way", Math.Sign(crossA) == Math.Sign(crossB) && crossA != 0.0);

        // A pivot away from the centre: the group turns about THAT point, so the members' distances to it are kept
        SharedTransforms.SetParam(group, "anchor", new ParamValue(30, 0), Components.X | Components.Y, 0);
        Vector3 pivot = new((float)(0.30 * CanvasWorldW), 0f, 0f);
        Vector3 a2 = Center(f, 45, f.A);
        Check("with a moved pivot a member keeps its distance to that pivot", Near(Vector3.Distance(a2, pivot), Vector3.Distance(a0, pivot), 1e-2));

        SharedTransforms.Remove([f.A, f.B]);
    }

    private static void TestIndividualOriginsAndPower(Fixture f)
    {
        Vector3 a0 = Center(f, 45, f.A), b0 = Center(f, 45, f.B);
        SharedTransformAsset group = NewGroup(f, f.A, f.B);
        Check("a new group turns about one shared pivot (Median Point)", group.PivotMode == SharedPivotMode.Median);

        // Individual origins: a quarter turn spins every member in place, so each centre stays where it was
        SharedTransforms.SetParam(group, "rotation", new ParamValue(0, 0, 90), Components.Z, 0);
        Check("median point: a turn moves the members round the pivot", Vector3.Distance(a0, Center(f, 45, f.A)) > 1.0);
        SharedTransforms.SetPivotMode(group, SharedPivotMode.Individual);
        Check("individual origins: A turns about its own centre", Vector3.Distance(a0, Center(f, 45, f.A)) < Tolerance);
        Check("individual origins: B turns about its own centre", Vector3.Distance(b0, Center(f, 45, f.B)) < Tolerance);

        // The position still moves every member by the same amount
        SharedTransforms.SetParam(group, "position", new ParamValue(10, 0), Components.X | Components.Y, 0);
        double expected = 0.10 * CanvasWorldW;
        Check("individual origins: the shared position still moves A", Near(Center(f, 45, f.A).X - a0.X, expected));
        Check("individual origins: the shared position still moves B", Near(Center(f, 45, f.B).X - b0.X, expected));
        SharedTransforms.SetParam(group, "position", new ParamValue(0, 0), Components.X | Components.Y, 0);

        // The mode is one undo step each way
        TimelineEditor.History.ClearAll();
        SharedTransforms.SetPivotMode(group, SharedPivotMode.Median);
        TimelineEditor.History.ClearAll();
        SharedTransforms.SetPivotMode(group, SharedPivotMode.Individual);
        TimelineEditor.History.Undo();
        Check("undoing the mode change restores Median Point", group.PivotMode == SharedPivotMode.Median);
        TimelineEditor.History.Redo();
        Check("redo brings Individual Origins back", group.PivotMode == SharedPivotMode.Individual);

        // The power switch: off = members drawn with their own movement only, values and mode are kept
        SharedTransforms.SetEnabled(group, false);
        Check("switched off the group reports off", !SharedTransforms.IsEnabled(group));
        Check("switched off, A is drawn as if it had no group", Vector3.Distance(a0, Center(f, 45, f.A)) < Tolerance);
        SharedTransforms.SetPivotMode(group, SharedPivotMode.Median);
        Check("switched off, the group does not move B either", Vector3.Distance(b0, Center(f, 45, f.B)) < Tolerance);
        SharedTransforms.SetEnabled(group, true);
        Check("switched on again the quarter turn is back", Near(SharedTransforms.GetParam(group, "rotation", 0).Z, 90.0));
        Check("switched on again the members move round the pivot", Vector3.Distance(a0, Center(f, 45, f.A)) > 1.0);

        SharedTransforms.Remove([f.A, f.B]);
    }

    private static void TestTimelineClock(Fixture f)
    {
        SharedTransformAsset group = NewGroup(f, f.A, f.B);
        // Position goes from 0 at timeline frame 0 to 20 at timeline frame 60 (keys on the TIMELINE's clock)
        SharedTransforms.SetAnimated(group, "position", true, 0);
        SharedTransforms.SetParam(group, "position", new ParamValue(0, 0), Components.X | Components.Y, 0);
        SharedTransforms.SetParam(group, "position", new ParamValue(20, 0), Components.X | Components.Y, 60);

        Vector3 a0 = Center(f, 45, f.A); // measured below against the same frame without the group
        SharedTransforms.Remove([f.A, f.B]);
        Vector3 aBase45 = Center(f, 45, f.A), bBase45 = Center(f, 45, f.B), aBase15 = Center(f, 15, f.A);
        SharedTransforms.Apply([f.A, f.B], group);

        double offsetA45 = Center(f, 45, f.A).X - aBase45.X;
        double offsetB45 = Center(f, 45, f.B).X - bBase45.X;
        double offsetA15 = Center(f, 15, f.A).X - aBase15.X;
        Check("halfway the group is 15% along", Near(offsetA45, 0.15 * CanvasWorldW));
        Check("B started at frame 30 and joins the movement in progress, at the same offset as A", Near(offsetA45, offsetB45));
        Check("earlier on the timeline it was a third as far", Near(offsetA15, 0.05 * CanvasWorldW));
        _ = a0;
        SharedTransforms.Remove([f.A, f.B]);
    }

    private static void TestOneGroupPerClipAndRemove(Fixture f)
    {
        SharedTransformAsset first = NewGroup(f, f.A);
        SharedTransformAsset second = NewGroup(f, f.A);
        Check("a second group replaces the first (a clip has at most one)", ReferenceEquals(f.A.SharedTransform, second) && !ReferenceEquals(f.A.SharedTransform, first));
        Check("a group knows its members", SharedTransforms.MembersOf(second).Count == 1 && SharedTransforms.MembersOf(first).Count == 0);
        Check("the two groups have different names", first.Name != second.Name);

        f.A.Track!.IsLocked = true;
        SharedTransforms.Remove([f.A]);
        Check("a clip on a locked track keeps its group", ReferenceEquals(f.A.SharedTransform, second));
        f.A.Track.IsLocked = false;
        SharedTransforms.Remove([f.A]);
        Check("taking a clip out leaves it without a group", f.A.SharedTransform == null);
    }

    /// <summary>The drag of a field in the Effect Controls card: the value shows live without an undo step, and releasing it records exactly one.</summary>
    private static void TestDragPreview(Fixture f)
    {
        TimelineEditor.History.ClearAll();
        SharedTransformAsset group = SharedTransforms.Create();
        SharedTransforms.Apply([f.A, f.B], group);
        SharedTransforms.SetParam(group, "rotation", new ParamValue(0, 0, 10), Components.Z, 0);
        TimelineEditor.History.ClearAll();

        ClipEffects? basis = group.Effects;
        Vector3 a0 = Center(f, 45, f.A);
        SharedTransforms.PreviewParam(group, basis, "rotation", new ParamValue(0, 0, 60), Components.Z, 0);
        SharedTransforms.PreviewParam(group, basis, "rotation", new ParamValue(0, 0, 80), Components.Z, 0);
        Check("a preview shows the dragged value at once", Near(SharedTransforms.GetParam(group, "rotation", 0).Z, 80.0));
        Check("a preview turns the members", Vector3.Distance(a0, Center(f, 45, f.A)) > Tolerance);

        ParamValue last = SharedTransforms.GetParam(group, "rotation", 0);
        SharedTransforms.EndPreview(group, basis);
        Check("ending the preview puts the value before the drag back", Near(SharedTransforms.GetParam(group, "rotation", 0).Z, 10.0));
        Check("a drag by itself made no undo step", !TimelineEditor.History.CanUndo());

        SharedTransforms.SetParam(group, "rotation", last, Components.Z, 0);
        Check("releasing records the dragged value", Near(SharedTransforms.GetParam(group, "rotation", 0).Z, 80.0));
        TimelineEditor.History.Undo();
        Check("ONE undo goes back to the value before the whole drag", Near(SharedTransforms.GetParam(group, "rotation", 0).Z, 10.0));
        Check("and nothing else is left to undo", !TimelineEditor.History.CanUndo());

        SharedTransforms.Remove([f.A, f.B]);
        TimelineEditor.History.ClearAll();
    }

    /// <summary>What the rows of the Shared transform section ask for: animate, key at the playhead, find neighbouring keys, move / delete keys, reset. Each is ONE undo step.</summary>
    private static void TestRowOperations(Fixture f)
    {
        TimelineEditor.History.ClearAll();
        SharedTransformAsset group = SharedTransforms.Create();
        SharedTransforms.Apply([f.A, f.B], group);
        TimelineEditor.History.ClearAll();

        // The stopwatch, then values at two frames: two keys, measured in timeline frames
        SharedTransforms.SetAnimated(group, "rotation", true, 0);
        Check("the stopwatch turns animation on", ClipEffects.IsAnimated(group.Effects, EffectRegistry.Transform.Ref, "rotation"));
        SharedTransforms.SetParam(group, "rotation", new ParamValue(0, 0, 10), Components.Z, 10);
        SharedTransforms.SetParam(group, "rotation", new ParamValue(0, 0, 50), Components.Z, 40);
        IReadOnlyList<Keyframe> keys = SharedTransforms.KeysOf(group, "rotation");
        Check("two keys, at the timeline frames they were set on", keys.Count == 2 && keys[0].Frame == 10 && keys[1].Frame == 40);
        Check("halfway between the keys the value is halfway", Near(SharedTransforms.GetParam(group, "rotation", 25).Z, 30.0));

        // Previous / next key
        Check("next key from frame 10 is 40", SharedTransforms.NeighbourKey(group, "rotation", 10, forward: true) == 40);
        Check("previous key from frame 40 is 10", SharedTransforms.NeighbourKey(group, "rotation", 40, forward: false) == 10);
        Check("no key after the last one", SharedTransforms.NeighbourKey(group, "rotation", 40, forward: true) == null);
        Check("no key before the first one", SharedTransforms.NeighbourKey(group, "rotation", 10, forward: false) == null);

        // The diamond adds a key, and removes it again
        SharedTransforms.ToggleKey(group, "rotation", 25);
        Check("the diamond adds a key at the playhead", SharedTransforms.KeysOf(group, "rotation").Count == 3);
        SharedTransforms.ToggleKey(group, "rotation", 25);
        Check("pressing it again removes that key", SharedTransforms.KeysOf(group, "rotation").Count == 2);

        // Move and delete keys
        SharedTransforms.MoveKeys(group, "rotation", [40], 5);
        Check("a key moves by the delta", SharedTransforms.KeysOf(group, "rotation").Any(k => k.Frame == 45) && SharedTransforms.KeysOf(group, "rotation").All(k => k.Frame != 40));
        TimelineEditor.History.Undo();
        Check("ONE undo puts the key back", SharedTransforms.KeysOf(group, "rotation").Any(k => k.Frame == 40));
        SharedTransforms.DeleteKeys(group, "rotation", [10]);
        Check("a key is deleted", SharedTransforms.KeysOf(group, "rotation").Count == 1);
        TimelineEditor.History.Undo();

        // Delete all keys: the value at the playhead stays, animation is off
        SharedTransforms.ClearKeys(group, "rotation", 40);
        Check("clearing the keys stops the animation", !ClipEffects.IsAnimated(group.Effects, EffectRegistry.Transform.Ref, "rotation"));
        Check("and the value at the playhead stays", Near(SharedTransforms.GetParam(group, "rotation", 40).Z, 50.0));
        TimelineEditor.History.Undo();

        // Reset: one parameter, then all
        SharedTransforms.SetParam(group, "scale", new ParamValue(150, 150, 100), Components.X | Components.Y, 0);
        SharedTransforms.ResetParam(group, "scale", 0);
        Check("reset puts a parameter back to its default", Near(SharedTransforms.GetParam(group, "scale", 0).X, EffectRegistry.Transform.FindParam("scale")!.Default.X));

        // On an animated parameter reset sets a key holding the default at the playhead and keeps the other keys (as an effect row does); Shift (delete keys) then reset leaves nothing
        SharedTransforms.ResetParam(group, "rotation", 25);
        Check("reset on an animated parameter keys the default at the playhead", Near(SharedTransforms.GetParam(group, "rotation", 25).Z, 0.0) && SharedTransforms.KeysOf(group, "rotation").Count == 3);
        SharedTransforms.ClearKeys(group, null, 0);
        SharedTransforms.ResetAll(group, 0);
        Check("delete all keys then reset all leaves a group that does nothing", !ClipEffects.IsEffectModified(group.Effects, EffectRegistry.Transform.Ref));

        SharedTransforms.Remove([f.A, f.B]);
        TimelineEditor.History.ClearAll();
    }

    private static void TestUndoRedo(Fixture f)
    {
        TimelineEditor.History.ClearAll();
        SharedTransformAsset group = SharedTransforms.Create();

        SharedTransforms.Apply([f.A], group);
        Check("joined", ReferenceEquals(f.A.SharedTransform, group));
        TimelineEditor.History.Undo();
        Check("undo takes the clip out of the group again", f.A.SharedTransform == null);
        TimelineEditor.History.Redo();
        Check("redo puts it back", ReferenceEquals(f.A.SharedTransform, group));

        SharedTransforms.SetParam(group, "rotation", new ParamValue(0, 0, 45), Components.Z, 0);
        Check("rotation set", Near(SharedTransforms.GetParam(group, "rotation", 0).Z, 45.0));
        TimelineEditor.History.Undo();
        Check("undo puts the group's movement back (one step)", Near(SharedTransforms.GetParam(group, "rotation", 0).Z, 0.0));
        TimelineEditor.History.Redo();
        Check("redo moves it again", Near(SharedTransforms.GetParam(group, "rotation", 0).Z, 45.0));

        bool threw = false;
        try { SharedTransforms.SetParam(group, "opacity", new ParamValue(50), Components.X, 0); }
        catch (ArgumentException) { threw = true; }
        Check("only movement can be set on a group", threw);

        SharedTransforms.Remove([f.A]);
        TimelineEditor.History.ClearAll();
    }

    /// <summary>The viewer's on-screen controls (box, pivot cross) of a member sit where the group draws it: they move with the group by the same pixels as the picture.</summary>
    private static void TestViewerOverlayFollowsGroup(Fixture f)
    {
        const int W = 1920, H = 1080; // the fixture's canvas, the window the same size: world X of the canvas maps 1:1 to window pixels
        ViewerGizmo Gizmo(Clip clip)
        {
            List<ViewerGizmo> found = ViewerGizmo.FindAll(SceneBuilder.Build(f.Timeline, 45), W, H, new HashSet<int> { clip.Id }, TransformPivotPoint.IndividualOrigins, TransformSpace.Global, new GroupBoxMemory());
            Check($"the viewer has controls for {clip.Asset?.Name}", found.Count == 1);
            return found[0];
        }

        ViewerGizmo before = Gizmo(f.A);
        Vector2 boxBefore = before.Center, pivotBefore = before.SingleInfo?.Pivot ?? throw new InvalidOperationException("no pivot measured");

        SharedTransformAsset group = NewGroup(f, f.A, f.B);
        SharedTransforms.SetParam(group, "position", new ParamValue(10, 0), Components.X | Components.Y, 0);

        ViewerGizmo moved = Gizmo(f.A);
        Vector2 boxMoved = moved.Center, pivotMoved = moved.SingleInfo!.Pivot!.Value;
        Check("the box moves 10% of the canvas width with the group", Near(boxMoved.X - boxBefore.X, 0.10 * W, 0.5) && Near(boxMoved.Y, boxBefore.Y, 0.5));
        Check("the pivot cross moves with the group by the same amount", Near(pivotMoved.X - pivotBefore.X, 0.10 * W, 0.5) && Near(pivotMoved.Y, pivotBefore.Y, 0.5));

        // The cross sits on the centre of the clip's box (default anchor), also when the group turns about a pivot of its own
        SharedTransforms.SetParam(group, "position", new ParamValue(0, 0), Components.X | Components.Y, 0);
        SharedTransforms.SetParam(group, "rotation", new ParamValue(0, 0, 90), Components.Z, 0);
        SharedTransforms.SetParam(group, "anchor", new ParamValue(30, 20), Components.X | Components.Y, 0);
        ViewerGizmo turned = Gizmo(f.A);
        Vector2 turnedCenter = (turned.TopLeft + turned.BottomRight) * 0.5f;
        Check("with the group turned about its own pivot the cross is still on the box", Vector2.Distance(turnedCenter, turned.SingleInfo!.Pivot!.Value) < 0.5f);

        SharedTransforms.Remove([f.A, f.B]);
        Check("taken out of the group the controls go back", Vector2.Distance(Gizmo(f.A).Center, boxBefore) < 0.5f);
    }

    private static Vector2 Apply(GroupPose pose, Vector2 point)
    {
        Matrix4x4 m = SharedTransformMatrix.From(pose.Position, pose.Rotation, pose.Scale, pose.Anchor, CanvasWorldW, ScenePolicy.CanvasWorldHeight, flat: true) ?? Matrix4x4.Identity;
        Vector3 r = Vector3.Transform(new Vector3(point, 0f), m);
        return new Vector2(r.X, r.Y);
    }

    /// <summary>A turn / stretch about a point keeps that point still and moves everything else as asked; moving the pivot changes no member. Several poses, including rotated and scaled ones.</summary>
    private static void TestGroupDragMath()
    {
        double cw = CanvasWorldW, ch = ScenePolicy.CanvasWorldHeight;
        var poses = new[]
        {
            new GroupPose(new ParamValue(0, 0), new ParamValue(0, 0, 0), new ParamValue(100, 100), new ParamValue(0, 0)),
            new GroupPose(new ParamValue(12, -7), new ParamValue(0, 0, 30), new ParamValue(130, 90), new ParamValue(-15, 20)),
            new GroupPose(new ParamValue(-5, 9), new ParamValue(0, 0, 90), new ParamValue(80, 140), new ParamValue(25, 10)),
            new GroupPose(new ParamValue(3, 3), new ParamValue(0, 0, -180), new ParamValue(100, 250), new ParamValue(0, -30)),
        };
        Vector2[] samples = [new(0f, 0f), new(1.5f, -0.5f), new(-2f, 3f), new((float)(0.3 * cw), (float)(-0.2 * ch))];
        Vector2 center = new((float)(0.12 * cw), (float)(-0.08 * ch));

        foreach (GroupPose s in poses)
        {
            // Turn about a point: the same as turning the picture the group draws about that point afterwards
            double turn = 37.0;
            double delta = turn * Math.PI / 180.0 * (ScenePolicy.RotationZClockwise ? -1.0 : 1.0);
            GroupPose rotated = GroupDragMath.RotateAbout(s, center, turn, cw, ch);
            // The point of the group's own space that is drawn at `center` before the turn is still drawn there after it
            Matrix4x4 m = SharedTransformMatrix.From(s.Position, s.Rotation, s.Scale, s.Anchor, cw, ch, flat: true) ?? Matrix4x4.Identity;
            Check("the pose has an inverse", Matrix4x4.Invert(m, out Matrix4x4 inverse));
            Vector3 under = Vector3.Transform(new Vector3(center, 0f), inverse);
            Check("a turn about a point leaves what is drawn there where it is", Vector2.Distance(Apply(rotated, new Vector2(under.X, under.Y)), center) < 1e-3);
            foreach (Vector2 x in samples)
            {
                Vector2 before = Apply(s, x) - center;
                Vector2 expected = new Vector2((float)(before.X * Math.Cos(delta) - before.Y * Math.Sin(delta)), (float)(before.X * Math.Sin(delta) + before.Y * Math.Cos(delta))) + center;
                Check("a turn about a point turns the picture the group draws", Vector2.Distance(Apply(rotated, x), expected) < 1e-3);
            }

            // Stretch about a point (the group's rotation here is not always a multiple of 90, so the uniform case and the aligned case are both met)
            GroupPose scaled = GroupDragMath.ScaleAbout(s, center, 1.4, 1.4, cw, ch);
            foreach (Vector2 x in samples)
            {
                Vector2 expected = (Apply(s, x) - center) * 1.4f + center;
                Check("a uniform stretch about a point scales the picture the group draws", Vector2.Distance(Apply(scaled, x), expected) < 1e-3);
            }
            bool aligned = Math.Abs(s.Rotation.Z / 90.0 - Math.Round(s.Rotation.Z / 90.0)) < 1e-6;
            if (aligned)
            {
                GroupPose stretched = GroupDragMath.ScaleAbout(s, center, 1.5, 0.5, cw, ch);
                foreach (Vector2 x in samples)
                {
                    Vector2 v = Apply(s, x) - center;
                    Vector2 expected = new Vector2(v.X * 1.5f, v.Y * 0.5f) + center;
                    Check("a stretch along one canvas axis stretches the picture the group draws", Vector2.Distance(Apply(stretched, x), expected) < 1e-3);
                }
            }

            // Moving the pivot: nothing the group draws changes, and the pivot ends up where it was dragged to
            Vector2 target = new((float)(-0.2 * cw), (float)(0.15 * ch));
            GroupPose pivoted = GroupDragMath.MovePivot(s, target, cw, ch);
            foreach (Vector2 x in samples)
                Check("moving the pivot moves no member", Vector2.Distance(Apply(pivoted, x), Apply(s, x)) < 1e-3);
            Vector2 anchorImage = GroupDragMath.ToWorld(pivoted.Anchor, cw, ch) + GroupDragMath.ToWorld(pivoted.Position, cw, ch);
            Check("the pivot is where it was dragged to", Vector2.Distance(anchorImage, target) < 1e-3);
        }

        // Move: a mouse movement of a tenth of the canvas width is 10 Position units
        ParamValue moved = GroupDragMath.Move(new ParamValue(5, 5), 0.10 * 1920, 0.0, 1920, 1080);
        Check("a drag of a tenth of the canvas moves the group 10 units", Near(moved.X, 15.0) && Near(moved.Y, 5.0));
    }

    /// <summary>A turn about a point changes Rotation and Position together: that is ONE undo step, and a preview adds none.</summary>
    private static void TestSetParamsIsOneStep(Fixture f)
    {
        TimelineEditor.History.ClearAll();
        SharedTransformAsset group = SharedTransforms.Create();
        SharedTransforms.Apply([f.A], group);
        TimelineEditor.History.ClearAll();

        var changes = new List<SharedTransforms.ParamChange>
        {
            new("rotation", new ParamValue(0, 0, 25), Components.Z),
            new("position", new ParamValue(4, -3), Components.X | Components.Y),
        };
        ClipEffects? basis = group.Effects;
        SharedTransforms.PreviewParams(group, basis, changes, 0);
        Check("the preview shows the values", Near(SharedTransforms.GetParam(group, "rotation", 0).Z, 25.0) && Near(SharedTransforms.GetParam(group, "position", 0).X, 4.0));
        SharedTransforms.EndPreview(group, basis);
        Check("ending the preview puts the group back", Near(SharedTransforms.GetParam(group, "rotation", 0).Z, 0.0));
        Check("a preview leaves no undo step", !TimelineEditor.History.CanUndo());

        SharedTransforms.SetParams(group, "Turn group", changes, 0);
        Check("both parameters were written", Near(SharedTransforms.GetParam(group, "rotation", 0).Z, 25.0) && Near(SharedTransforms.GetParam(group, "position", 0).Y, -3.0));
        TimelineEditor.History.Undo();
        Check("one undo puts both back", Near(SharedTransforms.GetParam(group, "rotation", 0).Z, 0.0) && Near(SharedTransforms.GetParam(group, "position", 0).X, 0.0));
        Check("... and that was the only step", !TimelineEditor.History.CanUndo());

        SharedTransforms.Remove([f.A]);
        TimelineEditor.History.ClearAll();
    }

    /// <summary>The script API (<c>Sparky.SharedTransforms</c>): the same behaviour as the operations, in seconds, with clear errors.</summary>
    private static void TestScriptApi(Fixture f)
    {
        var api = new SparkyEdit.ScriptPanel.Api.SharedTransformsApi();
        SparkyEdit.ScriptPanel.Api.SharedTransformHandle group = api.Create("Frame group");
        Check("Create names the group", group.Name == "Frame group" && api.All.Any(g => g.Id == group.Id));

        Vector3 a0 = Center(f, 45, f.A), c0 = Center(f, 45, f.Control);
        group.Add(new SparkyEdit.ScriptPanel.Api.ClipHandle(f.A), new SparkyEdit.ScriptPanel.Api.ClipHandle(f.B));
        Check("two clips are members", group.Members.Count == 2 && ReferenceEquals(f.A.SharedTransform, group.Asset));

        group.SetPosition(10, 0);
        Vector3 a1 = Center(f, 45, f.A), c1 = Center(f, 45, f.Control);
        Check("SetPosition moves the members", Near(a1.X - a0.X, 0.10 * CanvasWorldW) && Near(a1.Y, a0.Y));
        Check("... and not a clip outside", Vector3.Distance(c0, c1) < Tolerance);
        Check("GetPosition reads it back", Near(group.GetPosition().X, 10.0) && Near(group.GetPosition().Y, 0.0));

        // Animated on the TIMELINE's clock, in seconds (30 fps: 1 s = frame 30, 2 s = frame 60)
        group.Animate("position");
        group.SetPosition(10, 0, 0.0);
        group.SetPosition(30, 0, 2.0);
        Check("a key at 2 s holds 30", Near(group.GetPosition(2.0).X, 30.0));
        Check("halfway between the keys is halfway", Near(group.GetPosition(1.0).X, 20.0, 0.5));

        group.SetRotation(45).SetUniformScale(120).SetPivot(5, -5);
        Check("rotation, scale and pivot read back", Near(group.GetRotation(), 45.0) && Near(group.GetScale().X, 120.0) && Near(group.GetScale().Y, 120.0) && Near(group.GetPivot().X, 5.0) && Near(group.GetPivot().Y, -5.0));

        SparkyEdit.ScriptPanel.Api.SharedTransformHandle other = api.Create("Other group");
        Check("Find: an exact name wins", api.Find("frame group")?.Id == group.Id);
        Check("Find: a part of a name that only one has", api.Find("other")?.Id == other.Id);
        Check("Find: nothing matches gives null", api.Find("no such group") == null);
        bool ambiguous = false;
        try { _ = api.Find("group"); }
        catch (ArgumentException) { ambiguous = true; }
        Check("Find: several matches throw", ambiguous);

        bool badName = false;
        try { group.Animate("opacity"); }
        catch (ArgumentException) { badName = true; }
        Check("an unknown value throws", badName);

        f.Control.Track!.IsLocked = true;
        bool locked = false;
        try { group.Add(new SparkyEdit.ScriptPanel.Api.ClipHandle(f.Control)); }
        catch (InvalidOperationException) { locked = true; }
        f.Control.Track.IsLocked = false;
        Check("a clip on a locked track cannot join (and the error says so)", locked && f.Control.SharedTransform == null);

        group.Remove(new SparkyEdit.ScriptPanel.Api.ClipHandle(f.A), new SparkyEdit.ScriptPanel.Api.ClipHandle(f.B));
        Check("Remove empties the group", group.Members.Count == 0 && f.A.SharedTransform == null);
        TimelineEditor.History.ClearAll();
    }

    private static void TestSaveRoundTrip(Fixture f, string tempRoot)
    {
        SharedTransformAsset group = NewGroup(f, f.A, f.B);
        SharedTransforms.SetParam(group, "scale", new ParamValue(150, 150), Components.X | Components.Y, 0);
        SharedTransforms.SetParam(group, "anchor", new ParamValue(10, -5), Components.X | Components.Y, 0);
        Vector3 aBefore = Center(f, 45, f.A), bBefore = Center(f, 45, f.B);

        string path = Path.Combine(tempRoot, "shared.sparky");
        SparkyFile file = SparkyMapper.Snapshot("SharedTest", "SelfTest", path);
        Check("the group is saved as an asset", file.Assets.Any(a => a.Kind == AssetType.SharedTransform && a.Id == group.Id && a.SharedEffects is { Count: > 0 }));
        Check("the clips point at it", file.Timelines.SelectMany(t => t.Tracks).SelectMany(t => t.Clips).Count(c => c.SharedTransformId == group.Id) == 2);
        Check("the file is version 12 or newer", file.FormatVersion >= 12);

        SparkyIo.Write(path, file);
        SparkyFile read = SparkyIo.Read(path);
        var warnings = new List<LoadWarning>();
        LoadedProject loaded = SparkyMapper.Build(read, path, warnings);

        Check("loading raised no warning about the group", !warnings.Any(w => w.Message.Contains("shared transform", StringComparison.OrdinalIgnoreCase)));
        SharedTransformAsset? back = loaded.PoolAssets.OfType<SharedTransformAsset>().FirstOrDefault(a => a.Id == group.Id);
        Check("the group is back in the asset pool with its name", back != null && back.Name == group.Name);

        Timeline loadedTimeline = loaded.Timelines.First(t => t.Name == "Shared");
        Clip[] members = [.. loadedTimeline.Clips.Where(c => c.SharedTransform != null)];
        Check("two clips are members again", members.Length == 2);
        Check("both members share the SAME group object", members.All(m => ReferenceEquals(m.SharedTransform, back)));
        Check("a clip outside the group is still outside", loadedTimeline.Clips.Count(c => c.SharedTransform == null) == 1);

        // The same picture after loading as before saving
        Clip loadedA = loadedTimeline.Clips.First(c => c.Asset?.Name == "A");
        Clip loadedB = loadedTimeline.Clips.First(c => c.Asset?.Name == "B");
        RenderScene scene = SceneBuilder.Build(loadedTimeline, 45);
        Vector3 aAfter = Vector3.Transform(Vector3.Zero, scene.Layers.First(l => ReferenceEquals(l.Source.Clip, loadedA)).Model);
        Vector3 bAfter = Vector3.Transform(Vector3.Zero, scene.Layers.First(l => ReferenceEquals(l.Source.Clip, loadedB)).Model);
        Check("A is drawn the same after a save and load", Vector3.Distance(aBefore, aAfter) < Tolerance);
        Check("B is drawn the same after a save and load", Vector3.Distance(bBefore, bAfter) < Tolerance);

        SharedTransforms.Remove([f.A, f.B]);
    }

    // ---------------------------------------------------------------------------------------------------------------------------------------------------------------
    // The group must survive every way a clip is copied. These checks are the guard against the bug "a pasted clip has no shared transform".
    // ---------------------------------------------------------------------------------------------------------------------------------------------------------------

    /// <summary>Public properties of Clip that are NOT part of <see cref="ClipLook"/> (identity, timing, media, relations, derived values). Everything else MUST be in ClipLook.</summary>
    private static readonly HashSet<string> NotPartOfTheLook =
    [
        nameof(Clip.Id), nameof(Clip.Type), nameof(Clip.Track), nameof(Clip.TrackIndex), nameof(Clip.Start), nameof(Clip.Duration), nameof(Clip.Asset), nameof(Clip.Speed),
        nameof(Clip.IsReversed), nameof(Clip.SourceIn), nameof(Clip.SelectType), nameof(Clip.LinkId), nameof(Clip.GroupId), nameof(Clip.End), nameof(Clip.SourceDuration),
        nameof(Clip.SourceOut), nameof(Clip.Look),
    ];

    private static void SelectOnly(params Clip[] clips)
    {
        TimelineEditor.Clips.Deselect();
        TimelineEditor.Clips.Select([.. clips.Select(c => new SelectClip(c, ClipSelectType.Full))]);
    }

    /// <summary>A new public property on Clip must be put in ClipLook (copied with every copy) or on the explicit list above: it can no longer be forgotten by accident.</summary>
    private static void TestClipLookCoversEveryClipProperty()
    {
        var lookNames = typeof(ClipLook).GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance).Select(p => p.Name).ToHashSet();
        foreach (System.Reflection.PropertyInfo p in typeof(Clip).GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
        {
            Check($"Clip.{p.Name} is either in ClipLook (travels with every copy) or on the 'not part of the look' list", lookNames.Contains(p.Name) || NotPartOfTheLook.Contains(p.Name));
        }
        foreach (string name in lookNames)
        {
            System.Reflection.PropertyInfo? onClip = typeof(Clip).GetProperty(name);
            Check($"ClipLook.{name} is a settable property of Clip", onClip is { CanWrite: true });
        }

        // Every value of the look survives a split-style clone and a Look round trip
        Fixture f = Setup();
        SharedTransformAsset group = NewGroup(f, f.A);
        f.A.Color = LabelColor.Orange;
        f.A.IsEnabled = false;
        f.A.IsViewLocked = true;
        f.A.FxEnabled = false;
        ClipLook look = f.A.Look;
        Check("the look reads every value", look.SharedTransform == group && look.Color == f.A.Color && !look.IsEnabled && look.IsViewLocked && !look.FxEnabled && Equals(look.Effects, f.A.Effects));
        Clip clone = Clip.CloneWith(f.A, f.A.Start, 10, 0);
        Check("CloneWith (split, trim, ripple) keeps the whole look", clone.Look.Equals(look));
        SharedTransforms.Remove([f.A]);
    }

    private static void TestCopyPasteKeepsGroup()
    {
        Fixture f = Setup();
        SharedTransformAsset group = NewGroup(f, f.A, f.B);
        SharedTransforms.SetParam(group, "position", new ParamValue(10, 0), Components.X | Components.Y, 0);
        SharedTransforms.SetParam(group, "rotation", new ParamValue(0, 0, 30), Components.Z, 0);
        Vector3 a0 = Center(f, 45, f.A), b0 = Center(f, 45, f.B);

        SelectOnly(f.A, f.B);
        TimelineEditor.Timeline.Copy();
        f.Timeline.PlayheadPosition = 200; // past the end of everything, so nothing is in the way
        TimelineEditor.Timeline.Paste();

        Clip[] pasted = [.. f.Timeline.Clips.Where(c => !ReferenceEquals(c, f.A) && !ReferenceEquals(c, f.B) && !ReferenceEquals(c, f.Control))];
        Check("paste made two clips", pasted.Length == 2);
        Check("BOTH pasted clips are members of the SAME group (the bug: they were not)", pasted.All(c => ReferenceEquals(c.SharedTransform, group)));
        Check("the group has four members now", SharedTransforms.MembersOf(group).Count == 4);

        Clip pastedA = pasted.First(c => c.Asset?.Name == "A"), pastedB = pasted.First(c => c.Asset?.Name == "B");
        Check("a pasted clip is drawn moved by the group exactly like its original", Vector3.Distance(a0, Center(f, pastedA.Start + 15, pastedA)) < Tolerance);
        Check("... and so is the other one", Vector3.Distance(b0, Center(f, pastedB.Start + 15, pastedB)) < Tolerance);

        // One edit of the group moves the originals AND the copies
        Vector3 pastedBefore = Center(f, pastedA.Start + 15, pastedA);
        SharedTransforms.SetParam(group, "position", new ParamValue(20, 0), Components.X | Components.Y, 0);
        Check("editing the group moves the pasted clip too", Center(f, pastedA.Start + 15, pastedA).X - pastedBefore.X > 0.01);

        // Undo takes the copies away, redo brings them back with the group
        TimelineEditor.History.Undo(); // the group edit
        TimelineEditor.History.Undo(); // the paste
        Check("undo removed the pasted clips", f.Timeline.Clips.Count() == 3);
        TimelineEditor.History.Redo();
        TimelineEditor.History.Redo();
        Clip[] again = [.. f.Timeline.Clips.Where(c => !ReferenceEquals(c, f.A) && !ReferenceEquals(c, f.B) && !ReferenceEquals(c, f.Control))];
        Check("redo brought the pasted clips back, still in the group", again.Length == 2 && again.All(c => ReferenceEquals(c.SharedTransform, group)));
        TimelineEditor.History.ClearAll();
    }

    private static void TestDuplicateKeepsGroup()
    {
        Fixture f = Setup();
        SharedTransformAsset group = NewGroup(f, f.A);
        SharedTransforms.SetParam(group, "rotation", new ParamValue(0, 0, 45), Components.Z, 0);

        TimelineEditor.Timeline.DuplicateClips([f.A], 3, 0); // Alt-drag onto a new track
        Clip? copy = f.Timeline.Clips.FirstOrDefault(c => !ReferenceEquals(c, f.A) && !ReferenceEquals(c, f.B) && !ReferenceEquals(c, f.Control));
        Check("duplicate made a copy", copy != null);
        Check("the duplicate stays in the group", copy != null && ReferenceEquals(copy.SharedTransform, group));
        Check("the duplicate turns with the original", copy != null && Near(Vector3.Transform(Vector3.Zero, SceneBuilder.Build(f.Timeline, 10).Layers.First(l => ReferenceEquals(l.Source.Clip, copy)).Model).X, Center(f, 10, f.A).X));
        TimelineEditor.History.ClearAll();
    }

    private static void TestPasteAttributesAndGroup()
    {
        Fixture f = Setup();
        SharedTransformAsset group = NewGroup(f, f.A);

        SelectOnly(f.A);
        TimelineEditor.Timeline.Copy();
        SelectOnly(f.Control);
        TimelineEditor.Timeline.PasteAttributes();
        Check("Paste Attributes gives the target the copied clip's group", ReferenceEquals(f.Control.SharedTransform, group));

        // A copied clip without a group never pulls another clip out of its own
        SharedTransforms.Remove([f.Control]);
        SelectOnly(f.Control);
        TimelineEditor.Timeline.Copy();
        SelectOnly(f.A);
        TimelineEditor.Timeline.PasteAttributes();
        Check("pasting the attributes of a clip without a group keeps the target in its group", ReferenceEquals(f.A.SharedTransform, group));
        TimelineEditor.History.ClearAll();
    }

    private static void TestRemoveAttributes()
    {
        Fixture f = Setup();
        Clip c = f.Control;
        int origStart = c.Start;
        int origDuration = c.Duration;
        double origSpeed = c.Speed;

        SelectOnly(c);
        c.Effects = null;
        c.SharedTransform = null;
        c.TemplateClipId = null;
        c.Color = null;
        c.FxEnabled = true;
        c.IsEnabled = true;
        c.IsViewLocked = false;
        Check("CanRemoveAttributes is false on a default clip", !TimelineEditor.Timeline.CanRemoveAttributes());

        SharedTransformAsset group = NewGroup(f, c);
        c.Effects = ClipEffects.WithValue(
            ClipEffects.WithValue(null, EffectRegistry.Transform.Ref, "position", new ParamValue(10, 20, 0), Components.X | Components.Y | Components.Z, 0, Interpolation.Linear),
            EffectRegistry.Opacity.Ref, "opacity", new ParamValue(50.0), Components.X, 0, Interpolation.Linear);
        c.Color = LabelColor.Orange;
        c.FxEnabled = false;
        c.IsEnabled = false;
        c.IsViewLocked = true;
        c.TemplateClipId = f.A.Id;

        Check("CanRemoveAttributes is true after adding attributes", TimelineEditor.Timeline.CanRemoveAttributes());

        // Selective removal: only Transform
        TimelineEditor.Timeline.RemoveAttributes(new RemoveAttributesOptions(
            EffectDefIds: new HashSet<string> { EffectRegistry.Transform.Id },
            RemoveSharedTransform: false,
            RemoveTemplate: false,
            ResetColor: false,
            ResetFxEnabled: false,
            ResetEnabled: false,
            ResetViewLock: false
        ));
        Check("selective remove drops Transform", c.Effects?.Has(EffectRegistry.Transform.Ref) != true);
        Check("selective remove keeps Opacity", c.Effects?.Has(EffectRegistry.Opacity.Ref) == true);
        Check("selective remove keeps SharedTransform", ReferenceEquals(c.SharedTransform, group));
        Check("selective remove keeps Color", c.Color == LabelColor.Orange);
        Check("selective remove keeps ViewLock", c.IsViewLocked);

        // Full removal
        TimelineEditor.Timeline.RemoveAttributes();
        Check("full remove clears all effects", c.Effects == null);
        Check("full remove clears SharedTransform", c.SharedTransform == null);
        Check("full remove clears TemplateClipId", c.TemplateClipId == null);
        Check("full remove resets Color", c.Color == null);
        Check("full remove resets FxEnabled", c.FxEnabled);
        Check("full remove resets IsEnabled", c.IsEnabled);
        Check("full remove resets IsViewLocked", !c.IsViewLocked);
        Check("full remove preserves Start/Duration/Speed", c.Start == origStart && c.Duration == origDuration && Math.Abs(c.Speed - origSpeed) < 1e-9);
        Check("CanRemoveAttributes is false after full remove", !TimelineEditor.Timeline.CanRemoveAttributes());

        // Undo restores everything removed by the full remove in one step
        TimelineEditor.History.Undo();
        Check("undo restores Opacity", c.Effects?.Has(EffectRegistry.Opacity.Ref) == true);
        Check("undo restores SharedTransform", ReferenceEquals(c.SharedTransform, group));
        Check("undo restores TemplateClipId", c.TemplateClipId == f.A.Id);
        Check("undo restores Color", c.Color == LabelColor.Orange);
        Check("undo restores FxEnabled", !c.FxEnabled);
        Check("undo restores IsEnabled", !c.IsEnabled);
        Check("undo restores IsViewLocked", c.IsViewLocked);

        // Redo removes them again
        TimelineEditor.History.Redo();
        Check("redo clears effects again", c.Effects == null && c.SharedTransform == null && c.Color == null && !c.IsViewLocked);

        // Locked track clips are untouched
        TimelineEditor.History.Undo();
        c.Track.IsLocked = true;
        Check("CanRemoveAttributes ignores locked track clip", !TimelineEditor.Timeline.CanRemoveAttributes());
        TimelineEditor.Timeline.RemoveAttributes();
        Check("RemoveAttributes skips locked track clip", c.Effects?.Has(EffectRegistry.Opacity.Ref) == true && c.Color == LabelColor.Orange);
        c.Track.IsLocked = false;

        TimelineEditor.History.ClearAll();
    }
}
