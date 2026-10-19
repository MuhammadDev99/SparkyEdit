namespace SparkyEdit.Dev.SelfTests;

using SparkyEdit.AssetPanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Numerics;
using SparkyEdit.PlaybackPipeline.SceneComposition;

/// <summary>
/// <c>SparkyEdit.exe --scene-test</c> builds timelines in code (no media files needed) and checks that keyframed Transform / Opacity values turn into
/// the expected world positions and opacities. Exit code 0 = all passed. The expected numbers follow <see cref="ScenePolicy"/>.
/// </summary>
public static class SceneSelfTest
{
    public const string Flag = "--scene-test";

    private static int _failures;

    private static readonly double AspectW = ScenePolicy.CanvasWorldHeight * 16.0 / 9.0; // canvas width in world units (1920x1080)
    private const double H = ScenePolicy.CanvasWorldHeight;

    public static int Run(string[] args)
    {
        ImageAsset image = NewImage(1920, 1080);
        EffectRef transform = EffectRegistry.Transform.Ref;
        EffectRef opacity = EffectRegistry.Opacity.Ref;

        // 1. Defaults: the layer fills the canvas exactly
        {
            Timeline tl = new();
            Clip c = AddClip(tl, image, 0, 0, 100);
            RenderLayer l = Single(tl, 5);
            CheckBox("default fills canvas", l, -AspectW / 2, AspectW / 2, -H / 2, H / 2);
            Check("default opacity", l.Opacity, 1.0);
        }

        // 2. Static position: +50 X = half a canvas right; +25 Y = a quarter canvas DOWN
        {
            Timeline tl = new();
            Clip c = AddClip(tl, image, 0, 0, 100);
            c.Effects = ClipEffects.WithValue(c.Effects, transform, "position", new ParamValue(50, 25, 0), Components.All, 0, Interpolation.Hold);
            Vector2 centre = Centre(Single(tl, 5));
            Check("position x", centre.X, 0.5 * AspectW);
            Check("position y (down)", centre.Y, -0.25 * H);
        }

        // 3. Scale 50% halves the layer around its centre
        {
            Timeline tl = new();
            Clip c = AddClip(tl, image, 0, 0, 100);
            c.Effects = ClipEffects.WithValue(c.Effects, transform, "scale", new ParamValue(50, 50, 100), Components.All, 0, Interpolation.Hold);
            CheckBox("scale 50", Single(tl, 5), -AspectW / 4, AspectW / 4, -H / 4, H / 4);
        }

        // 4. Rotation Z +90 is clockwise: the right edge ends up at the bottom
        {
            Timeline tl = new();
            Clip c = AddClip(tl, image, 0, 0, 100);
            c.Effects = ClipEffects.WithValue(c.Effects, transform, "rotation", new ParamValue(0, 0, 90), Components.All, 0, Interpolation.Hold);
            Vector3 rightMiddle = Corner(Single(tl, 5), 0.5f, 0f);
            Check("rotation z: right edge x", rightMiddle.X, 0.0);
            Check("rotation z: right edge y", rightMiddle.Y, -AspectW / 2);
        }

        // 5. Anchor: anchor x = +50 puts the layer's right edge at the origin
        {
            Timeline tl = new();
            Clip c = AddClip(tl, image, 0, 0, 100);
            c.Effects = ClipEffects.WithValue(c.Effects, transform, "anchor", new ParamValue(50, 0, 0), Components.All, 0, Interpolation.Hold);
            Check("anchor x", Centre(Single(tl, 5)).X, -AspectW / 2);
        }

        // 6. Keyframes use the CLIP-LOCAL frame: clip starts at timeline frame 100, keys at local 0 and 10
        {
            Timeline tl = new();
            Clip c = AddClip(tl, image, 0, 100, 50);
            ClipEffects? fx = ClipEffects.WithAnimated(c.Effects, transform, "position", true, 0);
            fx = ClipEffects.WithValue(fx, transform, "position", new ParamValue(0, 0, 0), Components.All, 0, Interpolation.Linear);
            fx = ClipEffects.WithValue(fx, transform, "position", new ParamValue(100, 0, 0), Components.All, 10, Interpolation.Linear);
            fx = ClipEffects.WithAnimated(fx, opacity, "opacity", true, 0);
            fx = ClipEffects.WithValue(fx, opacity, "opacity", new ParamValue(100), Components.All, 0, Interpolation.Linear);
            fx = ClipEffects.WithValue(fx, opacity, "opacity", new ParamValue(0), Components.All, 10, Interpolation.Linear);
            c.Effects = fx;

            RenderLayer start = Single(tl, 100);
            RenderLayer mid = Single(tl, 105);
            RenderLayer end = Single(tl, 110);
            Check("key start x", Centre(start).X, 0.0);
            Check("key mid x", Centre(mid).X, 0.5 * AspectW);
            Check("key end x", Centre(end).X, AspectW);
            Check("key start opacity", start.Opacity, 1.0);
            Check("key mid opacity", mid.Opacity, 0.5);
            Check("key end opacity", end.Opacity, 0.0);
        }

        // 7. Draw order: higher track is drawn LAST (on top)
        {
            Timeline tl = new();
            Clip low = AddClip(tl, image, 0, 0, 100);
            Clip high = AddClip(tl, image, 1, 0, 100);
            RenderScene scene = SceneBuilder.Build(tl, 5);
            Check("two layers", scene.Layers.Count, 2.0);
            Check("bottom first", ReferenceEquals(scene.Layers[0].Source.Clip, low) ? 1 : 0, 1.0);
            Check("top last", ReferenceEquals(scene.Layers[1].Source.Clip, high) ? 1 : 0, 1.0);
        }

        // 8. Nested sequence: the sequence clip's own scale + opacity apply to what is inside it
        {
            Timeline inner = new();
            AddClip(inner, image, 0, 0, 100);

            SequenceAsset seq = new() { Name = "Seq", Timeline = inner };
            Timeline outer = new();
            Track t = outer.EnsureTrackExists(0);
            Clip seqClip = new() { Type = ClipType.Sequence, Track = t, Asset = seq, Start = 0, Duration = 100, SourceIn = 0, Speed = 1.0 };
            seqClip.Effects = ClipEffects.WithValue(seqClip.Effects, transform, "scale", new ParamValue(50, 50, 100), Components.All, 0, Interpolation.Hold);
            seqClip.Effects = ClipEffects.WithValue(seqClip.Effects, opacity, "opacity", new ParamValue(40), Components.All, 0, Interpolation.Hold);
            t.Clips.Add(seqClip);

            RenderLayer l = Single(outer, 5);
            CheckBox("nested scale", l, -AspectW / 4, AspectW / 4, -H / 4, H / 4);
            Check("nested opacity", l.Opacity, 0.4);
        }

        // 9. Nested sequence with its OWN resolution (square) inside a 16:9 project: the square canvas is fitted into the project canvas (height-fit,
        //    pillarboxed), the picture inside keeps its proportions
        {
            Timeline inner = new() { Width = 1080, Height = 1080 };
            AddClip(inner, NewImage(1080, 1080), 0, 0, 100);

            SequenceAsset seq = new() { Name = "Square", Timeline = inner };
            Timeline outer = new();
            Track t = outer.EnsureTrackExists(0);
            t.Clips.Add(new Clip { Type = ClipType.Sequence, Track = t, Asset = seq, Start = 0, Duration = 100, SourceIn = 0, Speed = 1.0 });

            CheckBox("nested square", Single(outer, 5), -H / 2, H / 2, -H / 2, H / 2);
        }

        // 10. Corner pin: the points are relative to the picture's box (0..1 across and down). Moving the top left point to (0.25, 0.1) pulls just that corner
        {
            Timeline tl = new();
            Clip c = AddClip(tl, image, 0, 0, 100);
            c.Effects = ClipEffects.WithValue(c.Effects, transform, "pinTL", new ParamValue(0.25, 0.1), Components.All, 0, Interpolation.Hold);
            RenderLayer l = Single(tl, 5);
            Vector2 tlc = Projected(l.Model, -0.5f, 0.5f), trc = Projected(l.Model, 0.5f, 0.5f), brc = Projected(l.Model, 0.5f, -0.5f), blc = Projected(l.Model, -0.5f, -0.5f);
            Check("pin tl x", tlc.X, (0.25 - 0.5) * AspectW);
            Check("pin tl y", tlc.Y, (0.5 - 0.1) * H);
            Check("pin tr x (unmoved)", trc.X, AspectW / 2);
            Check("pin tr y (unmoved)", trc.Y, H / 2);
            Check("pin br x (unmoved)", brc.X, AspectW / 2);
            Check("pin br y (unmoved)", brc.Y, -H / 2);
            Check("pin bl x (unmoved)", blc.X, -AspectW / 2);
            Check("pin bl y (unmoved)", blc.Y, -H / 2);

            // The layer keeps the rectangle it would have without the pin (what the viewer's pin handles measure the mouse against)
            Check("pin keeps the unpinned frame", l.FrameModel.HasValue ? 1 : 0, 1.0);
            Vector2 frameTl = Projected(l.FrameOrModel, -0.5f, 0.5f);
            Check("unpinned frame tl x", frameTl.X, -AspectW / 2);
            Check("unpinned frame tl y", frameTl.Y, H / 2);
        }

        // 11. Corner pin moves with the clip: Scale 50% + pin of the bottom right corner to the box centre halves everything around the layer centre
        {
            Timeline tl = new();
            Clip c = AddClip(tl, image, 0, 0, 100);
            c.Effects = ClipEffects.WithValue(c.Effects, transform, "scale", new ParamValue(50, 50, 100), Components.All, 0, Interpolation.Hold);
            c.Effects = ClipEffects.WithValue(c.Effects, transform, "pinBR", new ParamValue(0.5, 0.5), Components.All, 0, Interpolation.Hold);
            Vector2 brc = Projected(Single(tl, 5).Model, 0.5f, -0.5f);
            Check("pin + scale br x", brc.X, 0.0);
            Check("pin + scale br y", brc.Y, 0.0);
        }

        // 12. Which pin points a clip type has: 4 for a flat picture, 8 for an element with depth, and no mix
        {
            Check("flat pin points", CountPinParams(ClipType.Image), 4.0);
            Check("video pin points", CountPinParams(ClipType.Video), 4.0);
            Check("3D pin points", CountPinParams(ClipType.ThreeD), 8.0);
            Check("front face depth is 1", CornerPin.DefaultOf(true, 0).Z, 1.0);
            Check("back face depth is 0", CornerPin.DefaultOf(true, 4).Z, 0.0);
        }

        // 13. Built-in 3D objects: the clip's rotation is drawn INTO the picture, so the flat layer must not turn; the picture has real alpha
        {
            PrimitiveAsset cube = new() { Name = "Cube", Shape = PrimitiveShape.Cube };
            Timeline tl = new();
            Track t = tl.EnsureTrackExists(0);
            Clip c = new() { Type = ClipType.ThreeD, Track = t, Asset = cube, Start = 0, Duration = 100, SourceIn = 0, Speed = 1.0 };
            t.Clips.Add(c);
            c.Effects = ClipEffects.WithValue(c.Effects, transform, "rotation", new ParamValue(10, 40, 90), Components.All, 0, Interpolation.Hold);

            RenderLayer l = Single(tl, 5);
            CheckBox("3D object layer is not turned", l, -H / 2, H / 2, -H / 2, H / 2);   // square layer, height-limited: H x H
            Check("3D baked rotation x", l.BakedRotation.X, 10.0);
            Check("3D baked rotation y", l.BakedRotation.Y, 40.0);
            Check("3D baked rotation z", l.BakedRotation.Z, 90.0);

            foreach (PrimitiveShape shape in Enum.GetValues<PrimitiveShape>())
            {
                if (shape.IsLight())
                    continue; // a light is not drawn (see test 13b)

                byte[] a = PrimitiveRasterizer.Render(shape, Vector3.Zero, 64);
                byte[] b = PrimitiveRasterizer.Render(shape, new Vector3(0, 60, 0), 64);
                Check(shape + " centre is opaque", a[(32 * 64 + 32) * 4 + 3], 255.0);
                Check(shape + " corner is transparent", a[3], 0.0);
                Check(shape + " rotation changes the picture", a.AsSpan().SequenceEqual(b) ? 0.0 : 1.0, 1.0);
                byte[] persp = PrimitiveRasterizer.Render(shape, new Vector3(0, 60, 0), 64, perspective: true);
                Check(shape + " perspective differs from orthographic", b.AsSpan().SequenceEqual(persp) ? 0.0 : 1.0, 1.0);
                Check(shape + " is deterministic", a.AsSpan().SequenceEqual(PrimitiveRasterizer.Render(shape, Vector3.Zero, 64)) ? 1.0 : 0.0, 1.0);
            }
        }

        // 13b. Sun / Light assets are lights, not layers: nothing is drawn for them, they replace the default key light
        {
            Timeline tl = new();
            Track t = tl.EnsureTrackExists(0);
            Clip sun = new() { Type = ClipType.ThreeD, Track = t, Asset = new PrimitiveAsset { Name = "Sun", Shape = PrimitiveShape.Sun }, Start = 0, Duration = 100, SourceIn = 0, Speed = 1.0 };
            t.Clips.Add(sun);

            RenderScene none = SceneBuilder.Build(tl, 5);
            Check("a sun is not a layer", none.Layers.Count, 0.0);
            Check("a sun is one light", none.Environment.Lights.Count, 1.0);
            Check("a sun is directional", (int)none.Environment.Lights[0].Type, (double)(int)SceneLightType.Directional);
            Check("an unturned sun shines like the default key light", Vector3.Distance(none.Environment.Lights[0].Vector, SceneEnvironment.DefaultKeyLight.Vector) < 1e-4f ? 1 : 0, 1.0);

            sun.Effects = ClipEffects.WithValue(sun.Effects, transform, "rotation", new ParamValue(0, 90, 0), Components.All, 0, Interpolation.Hold);
            Check("rotating the sun turns its light", Vector3.Distance(SceneBuilder.Build(tl, 5).Environment.Lights[0].Vector, SceneEnvironment.DefaultKeyLight.Vector) > 0.1f ? 1 : 0, 1.0);

            Clip bulb = new() { Type = ClipType.ThreeD, Track = tl.EnsureTrackExists(1), Asset = new PrimitiveAsset { Name = "Light", Shape = PrimitiveShape.Light }, Start = 0, Duration = 100, SourceIn = 0, Speed = 1.0 };
            tl.Tracks[1].Clips.Add(bulb);
            bulb.Effects = ClipEffects.WithValue(bulb.Effects, transform, "position", new ParamValue(50, 0, 0), Components.All, 0, Interpolation.Hold);
            RenderScene both = SceneBuilder.Build(tl, 5);
            Check("a sun and a light are two lights", both.Environment.Lights.Count, 2.0);
            SceneLight point = both.Environment.Lights[0].Type == SceneLightType.Point ? both.Environment.Lights[0] : both.Environment.Lights[1];
            Check("the light is a point light", (int)point.Type, (double)(int)SceneLightType.Point);
            Check("the light follows Position X (half a canvas to the right)", point.Vector.X, (double)(ScenePolicy.CanvasWorldHeight * 16.0 / 9.0 * 0.5));
            Check("the light sits in front of the canvas at Position Z 0", point.Vector.Z, ScenePolicy.PointLightOffsetZ);
        }

        // 14. Built-in 3D objects as REAL geometry: MeshWorld is the object's world matrix with the clip's full rotation and Z, and WITHOUT the perspective
        //     (the renderer's camera is applied natively); flat layers have none; the scene carries the camera and the lights
        {
            PrimitiveAsset cube = new() { Name = "Cube", Shape = PrimitiveShape.Cube };
            PrimitiveAsset sphere = new() { Name = "Sphere", Shape = PrimitiveShape.Sphere };
            Timeline tl = new();
            Track t = tl.EnsureTrackExists(0);
            Clip c = new() { Type = ClipType.ThreeD, Track = t, Asset = cube, Start = 0, Duration = 100, SourceIn = 0, Speed = 1.0 };
            t.Clips.Add(c);
            Track t1 = tl.EnsureTrackExists(1);
            Clip s2 = new() { Type = ClipType.ThreeD, Track = t1, Asset = sphere, Start = 0, Duration = 100, SourceIn = 0, Speed = 1.0 };
            t1.Clips.Add(s2);
            s2.Effects = ClipEffects.WithValue(s2.Effects, transform, "position", new ParamValue(0, 0, 50), Components.All, 0, Interpolation.Hold);
            s2.Effects = ClipEffects.WithValue(s2.Effects, transform, "rotation", new ParamValue(0, 90, 0), Components.All, 0, Interpolation.Hold);

            RenderScene scene = SceneBuilder.Build(tl, 5, projection: ViewportProjection.Perspective);
            RenderLayer cubeLayer = scene.Layers[0];   // bottom first: track 0 (the cube) is drawn before track 1
            RenderLayer sphereLayer = scene.Layers[1];

            Check("cube has a mesh world", cubeLayer.MeshWorld.HasValue ? 1 : 0, 1.0);
            Matrix4x4 cw = cubeLayer.MeshWorld!.Value;
            Check("cube edge = fill * canvas height", Vector3.Transform(new Vector3(0.5f, 0f, 0f), cw).X, ScenePolicy.PrimitiveCubeFill * H / 2);
            Check("cube at the origin", Vector3.Transform(Vector3.Zero, cw).Z, 0.0);
            Check("mesh world has no perspective", cw.M34, 0.0);
            Check("flat model of the same layer has the perspective", Math.Abs(cubeLayer.Model.M34) > 1e-4f ? 1 : 0, 1.0);

            Matrix4x4 sw = sphereLayer.MeshWorld!.Value;
            Check("sphere z position (50 units) in world units", Vector3.Transform(Vector3.Zero, sw).Z, 50 * ScenePolicy.PositionZWorldPerUnit);
            Vector3 turned = Vector3.Transform(new Vector3(0f, 0f, 0.5f), sw);   // a point on the sphere's local +Z, turned 90 degrees about Y
            Check("sphere rotation y turns +Z into the X axis", Math.Abs(turned.X), ScenePolicy.PrimitiveSphereFill * H / 2);
            Check("sphere rotation y leaves no z offset", turned.Z - Vector3.Transform(Vector3.Zero, sw).Z, 0.0);

            Check("scene is perspective", scene.Environment.Projection == ViewportProjection.Perspective ? 1 : 0, 1.0);
            Check("camera distance", scene.Environment.CameraDistance, SceneProjection.CameraDistance);
            Check("one default light", scene.Environment.Lights.Count, 1.0);
            Check("default light points toward the viewer", scene.Environment.Lights[0].Vector.Z > 0 ? 1 : 0, 1.0);
            Check("default light direction is normalized", scene.Environment.Lights[0].Vector.Length(), 1.0);
            Check("orthographic camera distance", SceneBuilder.Build(tl, 5).Environment.CameraDistance, 0.0);

            Timeline flat = new();
            AddClip(flat, image, 0, 0, 100);
            Check("a flat layer has no mesh world", Single(flat, 5).MeshWorld.HasValue ? 1 : 0, 0.0);
        }

        // 15. 3D clips are drawn by DISTANCE from the camera (farthest first), whatever track they are on
        {
            Timeline tl = new();
            Clip nearOnLow = AddClip(tl, image, 0, 0, 100);     // low track, near the viewer
            Clip farOnHigh = AddClip(tl, image, 1, 0, 100);     // high track, far from the viewer
            Set3D(nearOnLow, true);
            Set3D(farOnHigh, true);
            nearOnLow.Effects = ClipEffects.WithValue(nearOnLow.Effects, transform, "position", new ParamValue(0, 0, 50), Components.All, 0, Interpolation.Hold);
            farOnHigh.Effects = ClipEffects.WithValue(farOnHigh.Effects, transform, "position", new ParamValue(0, 0, -50), Components.All, 0, Interpolation.Hold);

            foreach (ViewportProjection projection in new[] { ViewportProjection.Orthographic, ViewportProjection.Perspective })
            {
                RenderScene scene = SceneBuilder.Build(tl, 5, projection: projection);
                Check($"3D far layer first ({projection})", ReferenceEquals(scene.Layers[0].Source.Clip, farOnHigh) ? 1 : 0, 1.0);
                Check($"3D near layer last ({projection})", ReferenceEquals(scene.Layers[1].Source.Clip, nearOnLow) ? 1 : 0, 1.0);
                Check($"order matches position ({projection})", scene.Layers[1].Order, 1.0);
            }

            // Same distance: the timeline order is only the tie-break
            Set3D(nearOnLow, true);
            nearOnLow.Effects = ClipEffects.WithValue(nearOnLow.Effects, transform, "position", new ParamValue(0, 0, -50), Components.All, 0, Interpolation.Hold);
            RenderScene tie = SceneBuilder.Build(tl, 5);
            Check("equal distance keeps timeline order", ReferenceEquals(tie.Layers[0].Source.Clip, nearOnLow) ? 1 : 0, 1.0);
        }

        // 16. A built-in 3D object and a 3D picture are ordered by distance too (object on a LOWER track but nearer = drawn after the picture)
        {
            PrimitiveAsset cube = new() { Name = "Cube", Shape = PrimitiveShape.Cube };
            Timeline tl = new();
            Track t0 = tl.EnsureTrackExists(0);
            Clip c = new() { Type = ClipType.ThreeD, Track = t0, Asset = cube, Start = 0, Duration = 100, SourceIn = 0, Speed = 1.0 };
            t0.Clips.Add(c);
            Clip picture = AddClip(tl, image, 1, 0, 100);
            Set3D(picture, true);
            picture.Effects = ClipEffects.WithValue(picture.Effects, transform, "position", new ParamValue(0, 0, -30), Components.All, 0, Interpolation.Hold);

            RenderScene scene = SceneBuilder.Build(tl, 5);
            Check("picture behind the cube is drawn first", ReferenceEquals(scene.Layers[0].Source.Clip, picture) ? 1 : 0, 1.0);
            Check("cube in front is drawn last", ReferenceEquals(scene.Layers[1].Source.Clip, c) ? 1 : 0, 1.0);
        }

        // 17. 2D clips are drawn over the whole 3D scene, in track order, whatever their track is relative to the 3D clips
        {
            Timeline tl = new();
            Clip flatLow = AddClip(tl, image, 0, 0, 100);       // 2D, lowest track
            Clip threeDHigh = AddClip(tl, image, 1, 0, 100);    // 3D, higher track, very near the viewer
            Clip flatHigh = AddClip(tl, image, 2, 0, 100);      // 2D, highest track
            Set3D(threeDHigh, true);
            threeDHigh.Effects = ClipEffects.WithValue(threeDHigh.Effects, transform, "position", new ParamValue(0, 0, 100), Components.All, 0, Interpolation.Hold);

            RenderScene scene = SceneBuilder.Build(tl, 5);
            Check("three layers", scene.Layers.Count, 3.0);
            Check("3D scene first", ReferenceEquals(scene.Layers[0].Source.Clip, threeDHigh) ? 1 : 0, 1.0);
            Check("2D low track over the scene", ReferenceEquals(scene.Layers[1].Source.Clip, flatLow) ? 1 : 0, 1.0);
            Check("2D high track on top", ReferenceEquals(scene.Layers[2].Source.Clip, flatHigh) ? 1 : 0, 1.0);
        }

        // 18. A 2D clip has nothing to do with the 3D scene: Z position, X / Y rotation and the perspective camera are ignored (the values stay stored);
        //     the same clip switched to 3D sees them
        {
            Timeline tl = new();
            Clip c = AddClip(tl, image, 0, 0, 100);
            c.Effects = ClipEffects.WithValue(c.Effects, transform, "position", new ParamValue(0, 0, 50), Components.All, 0, Interpolation.Hold);
            c.Effects = ClipEffects.WithValue(c.Effects, transform, "rotation", new ParamValue(0, 60, 0), Components.All, 0, Interpolation.Hold);

            RenderLayer flat = SceneBuilder.Build(tl, 5, projection: ViewportProjection.Perspective).Layers[0];
            CheckBox("2D ignores z / rotation / camera", flat, -AspectW / 2, AspectW / 2, -H / 2, H / 2);
            Check("2D has no perspective", flat.Model.M34, 0.0);
            Check("2D z stays in the clip", ClipEffects.Get(c.Effects, transform, "position", 0).Z, 50.0);

            Set3D(c, true);
            RenderLayer solid = SceneBuilder.Build(tl, 5, projection: ViewportProjection.Perspective).Layers[0];
            Check("3D sees the camera", Math.Abs(solid.Model.M34) > 1e-4f ? 1 : 0, 1.0);
        }

        // 19. The switch: only video and images have it, it is off by default, and a built-in 3D object is always 3D
        {
            Check("image is 2D by default", RenderMode.IsThreeD(AddClip(new Timeline(), image, 0, 0, 10)) ? 1 : 0, 0.0);
            Clip c = AddClip(new Timeline(), image, 0, 0, 10);
            Set3D(c, true);
            Check("image switched to 3D", RenderMode.IsThreeD(c) ? 1 : 0, 1.0);
            Check("image has the switch", EffectRegistry.Transform.FindParam(RenderMode.ParamKey)!.AppliesToType(ClipType.Image) ? 1 : 0, 1.0);
            Check("video has the switch", EffectRegistry.Transform.FindParam(RenderMode.ParamKey)!.AppliesToType(ClipType.Video) ? 1 : 0, 1.0);
            Check("3D object has no switch", EffectRegistry.Transform.FindParam(RenderMode.ParamKey)!.AppliesToType(ClipType.ThreeD) ? 1 : 0, 0.0);

            Clip obj = new() { Type = ClipType.ThreeD, Track = c.Track, Asset = new PrimitiveAsset { Name = "Cube", Shape = PrimitiveShape.Cube }, Start = 0, Duration = 10, SourceIn = 0, Speed = 1.0 };
            Check("3D object is always 3D", RenderMode.IsThreeD(obj) ? 1 : 0, 1.0);
        }

        Console.WriteLine(_failures == 0 ? "scene-test: all passed" : $"scene-test: {_failures} FAILED");
        return _failures == 0 ? 0 : 1;
    }

    // ---- helpers ----

    private static ImageAsset NewImage(int w, int h) => new()
    {
        Name = "test.png",
        SourcePath = "test.png",
        Metadata = new ImageMetadata { FilePath = "test.png", FileName = "test.png", Width = w, Height = h },
    };

    private static void Set3D(Clip clip, bool on)
        => clip.Effects = ClipEffects.WithValue(clip.Effects, EffectRegistry.Transform.Ref, RenderMode.ParamKey, ParamValue.Of(on), Components.X, 0, Interpolation.Hold);

    private static Clip AddClip(Timeline timeline, ImageAsset asset, int track, int start, int duration)
    {
        Track t = timeline.EnsureTrackExists(track);
        Clip clip = new() { Type = ClipType.Image, Track = t, Asset = asset, Start = start, Duration = duration, SourceIn = 0, Speed = 1.0 };
        t.Clips.Add(clip);
        return clip;
    }

    private static RenderLayer Single(Timeline timeline, int frame)
    {
        RenderScene scene = SceneBuilder.Build(timeline, frame);
        if (scene.Layers.Count != 1)
            throw new InvalidOperationException($"expected 1 layer at frame {frame}, got {scene.Layers.Count}");
        return scene.Layers[0];
    }

    private static Vector3 Corner(RenderLayer layer, float qx, float qy)
    {
        Vector4 p = Vector4.Transform(new Vector4(qx, qy, 0f, 1f), layer.Model);
        return new Vector3(p.X, p.Y, p.Z);
    }

    /// <summary>A corner of the unit quad after the model AND the renderer's divide by W (the corner pin is a projective map, so W is not 1).</summary>
    private static Vector2 Projected(Matrix4x4 model, float qx, float qy)
    {
        Vector4 p = Vector4.Transform(new Vector4(qx, qy, 0f, 1f), model);
        return new Vector2(p.X / p.W, p.Y / p.W);
    }

    private static int CountPinParams(ClipType type)
    {
        int count = 0;
        foreach (ParamDef param in EffectRegistry.Transform.Params)
        {
            if (param.Key.StartsWith("pin", StringComparison.Ordinal) && param.AppliesToType(type))
                count++;
        }
        return count;
    }

    private static Vector2 Centre(RenderLayer layer)
    {
        Vector3 c = Corner(layer, 0f, 0f);
        return new Vector2(c.X, c.Y);
    }

    private static void CheckBox(string name, RenderLayer layer, double left, double right, double bottom, double top)
    {
        Vector3 bl = Corner(layer, -0.5f, -0.5f);
        Vector3 tr = Corner(layer, 0.5f, 0.5f);
        Check(name + " left", bl.X, left);
        Check(name + " bottom", bl.Y, bottom);
        Check(name + " right", tr.X, right);
        Check(name + " top", tr.Y, top);
    }

    private static void Check(string name, double actual, double expected)
    {
        bool ok = Math.Abs(actual - expected) < 1e-4;
        if (!ok)
            _failures++;
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {name}: {actual:F4}" + (ok ? "" : $" (expected {expected:F4})"));
    }
}
