namespace SparkyEdit.Dev.SelfTests;

using SparkyEdit.AssetPanel;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Linq;
using System.Numerics;
using SparkyEdit.PlaybackPipeline.AudioOutput;
using SparkyEdit.PlaybackPipeline.FrameScheduling;
using SparkyEdit.PlaybackPipeline.GpuRendering;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TransitionsPanel;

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

        // 11. Corner pin moves with the clip: Scale 50% + pin of the bottom right corner to (0.75, 0.75) halves everything around the layer centre
        {
            Timeline tl = new();
            Clip c = AddClip(tl, image, 0, 0, 100);
            c.Effects = ClipEffects.WithValue(c.Effects, transform, "scale", new ParamValue(50, 50, 100), Components.All, 0, Interpolation.Hold);
            c.Effects = ClipEffects.WithValue(c.Effects, transform, "pinBR", new ParamValue(0.75, 0.75), Components.All, 0, Interpolation.Hold);
            Vector2 brc = Projected(Single(tl, 5).Model, 0.5f, -0.5f);
            Check("pin + scale br x", brc.X, 0.125 * AspectW);
            Check("pin + scale br y", brc.Y, -0.125 * H);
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

            NewCamera(tl.EnsureTrackExists(1), 0, 100);   // a 3D object is only captured by a camera clip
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

        // 13c. A Camera asset is not a layer either: it frames the scene. The camera clip on the HIGHEST track wins; its Position / Rotation / Field of View move the 3D scene
        //      (and the light clips), 2D layers never see it. Position is an offset from the default camera, so a fresh camera clip changes nothing.
        {
            PrimitiveAsset cube = new() { Name = "Cube", Shape = PrimitiveShape.Cube };
            Timeline tl = new();
            Track t0 = tl.EnsureTrackExists(0);
            Clip obj = new() { Type = ClipType.ThreeD, Track = t0, Asset = cube, Start = 0, Duration = 100, SourceIn = 0, Speed = 1.0 };
            t0.Clips.Add(obj);

            Check("without a camera clip the environment has no camera", SceneBuilder.Build(tl, 5).Environment.Camera == null ? 1 : 0, 1.0);
            Check("without a camera clip there is no default camera: the 3D object is not captured", SceneBuilder.Build(tl, 5).Layers.Count, 0.0);
            Check("the plain world (Scene Viewer) still has the 3D object", SceneBuilder.Build(ClipResolver.Resolve(tl, 5), 5, useCameraClip: false).Layers.Count, 1.0);

            Clip camA = NewCamera(tl.EnsureTrackExists(1), 0, 100);
            RenderScene fresh = SceneBuilder.Build(tl, 5);
            Check("a camera is not a layer", fresh.Layers.Count, 1.0);
            Check("a camera clip is not unsupported", ClipResolver.Resolve(tl, 5).Unsupported.Count, 0.0);
            Check("a camera clip makes the scene perspective", fresh.Environment.Projection == ViewportProjection.Perspective ? 1 : 0, 1.0);
            Check("the default camera sits at the distance of its field of view", fresh.Environment.CameraDistance, SceneProjection.DistanceFor(50));
            Check("a camera at its default place leaves the scene alone", Vector3.Distance(MeshCentre(fresh.Layers[0]), Vector3.Zero) < 1e-4f ? 1 : 0, 1.0);

            // Position: a camera moved right shows the scene moving left; moved into the scene (Z -50 = -1 world unit) it brings the scene toward the camera
            SetPosition(camA, 50, 0, 0);
            Check("a camera moved right: the scene moves left", MeshCentre(SceneBuilder.Build(tl, 5).Layers[0]).X, -0.5 * AspectW);
            SetPosition(camA, 0, 0, -50);
            Check("a camera moved into the scene: the scene comes closer", MeshCentre(SceneBuilder.Build(tl, 5).Layers[0]).Z, 1.0);

            // Rotation: panned right (Rotation Y +90) the scene is on the camera's left, one camera distance away
            camA.Effects = ClipEffects.WithValue(camA.Effects, transform, "position", new ParamValue(0, 0, 0), Components.All, 0, Interpolation.Hold);
            camA.Effects = ClipEffects.WithValue(camA.Effects, transform, "rotation", new ParamValue(0, 90, 0), Components.All, 0, Interpolation.Hold);
            Check("a camera panned right: the scene is on its left", MeshCentre(SceneBuilder.Build(tl, 5).Layers[0]).X, -SceneProjection.DistanceFor(50));
            camA.Effects = ClipEffects.WithValue(camA.Effects, transform, "rotation", new ParamValue(0, 0, 0), Components.All, 0, Interpolation.Hold);

            // Field of View decides the distance of the renderer's camera
            camA.Effects = ClipEffects.WithValue(camA.Effects, EffectRegistry.Camera.Ref, "fov", new ParamValue(90), Components.X, 0, Interpolation.Hold);
            Check("the camera's field of view sets the perspective distance", SceneBuilder.Build(tl, 5).Environment.CameraDistance, SceneProjection.DistanceFor(90));
            camA.Effects = ClipEffects.WithValue(camA.Effects, EffectRegistry.Camera.Ref, "fov", new ParamValue(50), Components.X, 0, Interpolation.Hold);

            // Depth of Field: off by default; the switch, Focus Distance (metres -> world units) and Blur Amount reach the renderer's environment
            Check("a camera has no depth of field by default", SceneBuilder.Build(tl, 5).Environment.DepthOfField.IsActive ? 1 : 0, 0.0);
            camA.Effects = ClipEffects.WithValue(camA.Effects, EffectRegistry.Camera.Ref, "dof", ParamValue.Of(true), Components.X, 0, Interpolation.Hold);
            camA.Effects = ClipEffects.WithValue(camA.Effects, EffectRegistry.Camera.Ref, "focusDistance", new ParamValue(10), Components.X, 0, Interpolation.Hold);
            camA.Effects = ClipEffects.WithValue(camA.Effects, EffectRegistry.Camera.Ref, "blurAmount", new ParamValue(60), Components.X, 0, Interpolation.Hold);
            SceneDepthOfField dofOn = SceneBuilder.Build(tl, 5).Environment.DepthOfField;
            Check("depth of field switched on is active", dofOn.IsActive ? 1 : 0, 1.0);
            Check("the focus distance is in metres", dofOn.FocusDistance, 10.0 * ScenePolicy.ModelUnitWorld);
            Check("the blur amount reaches the renderer", dofOn.Amount, 60.0);
            camA.Effects = ClipEffects.WithValue(camA.Effects, EffectRegistry.Camera.Ref, "projection", new ParamValue(1), Components.X, 0, Interpolation.Hold);
            Check("an orthographic camera has no depth of field", SceneBuilder.Build(tl, 5).Environment.DepthOfField.IsActive ? 1 : 0, 0.0);
            camA.Effects = ClipEffects.WithValue(camA.Effects, EffectRegistry.Camera.Ref, "projection", new ParamValue(0), Components.X, 0, Interpolation.Hold);
            camA.Effects = ClipEffects.WithValue(camA.Effects, EffectRegistry.Camera.Ref, "dof", ParamValue.Of(false), Components.X, 0, Interpolation.Hold);

            // The HIGHEST track wins. B sits above A from frame 10 to 30; before that A is the camera
            SetPosition(camA, 50, 0, 0);
            Clip camB = NewCamera(tl.EnsureTrackExists(2), 10, 20);
            SetPosition(camB, -50, 0, 0);
            Check("before the upper camera starts the lower one frames the scene", MeshCentre(SceneBuilder.Build(tl, 5).Layers[0]).X, -0.5 * AspectW);
            Check("the camera on the highest track wins", MeshCentre(SceneBuilder.Build(tl, 15).Layers[0]).X, 0.5 * AspectW);
            Check("two cameras are both resolved", ClipResolver.Resolve(tl, 15).Cameras.Count, 2.0);
            Check("after the upper camera ends the lower one takes over again", MeshCentre(SceneBuilder.Build(tl, 40).Layers[0]).X, -0.5 * AspectW);
            tl.Tracks[2].IsEnabled = false;
            Check("a camera on a disabled track does not count", MeshCentre(SceneBuilder.Build(tl, 15).Layers[0]).X, -0.5 * AspectW);
            tl.Tracks[2].IsEnabled = true;

            // useCameraClip: false builds the plain world (what the Scene Viewer shows)
            RenderScene world = SceneBuilder.Build(ClipResolver.Resolve(tl, 15), 15, useCameraClip: false);
            Check("the plain world ignores the camera clip", Vector3.Distance(MeshCentre(world.Layers[0]), Vector3.Zero) < 1e-4f ? 1 : 0, 1.0);
            Check("the plain world has no camera", world.Environment.Camera == null ? 1 : 0, 1.0);

            // A light clip is seen through the camera too: a bulb at Position X 50 and a camera at X 50 puts the bulb straight in front of the camera
            Clip bulb = new() { Type = ClipType.ThreeD, Track = tl.EnsureTrackExists(3), Asset = new PrimitiveAsset { Name = "Light", Shape = PrimitiveShape.Light }, Start = 0, Duration = 100, SourceIn = 0, Speed = 1.0 };
            tl.Tracks[3].Clips.Add(bulb);
            SetPosition(bulb, 50, 0, 0);
            Check("a light is moved with the scene by the camera", SceneBuilder.Build(tl, 5).Environment.Lights[0].Vector.X, 0.0);

            // 2D layers lie flat over the scene: the camera never moves them
            Timeline flatTl = new();
            AddClip(flatTl, image, 0, 0, 100);
            NewCamera(flatTl.EnsureTrackExists(1), 0, 100).Effects = ClipEffects.WithValue(null, transform, "position", new ParamValue(50, 0, 0), Components.All, 0, Interpolation.Hold);
            RenderLayer flatLayer = SceneBuilder.Build(flatTl, 5).Layers[0];
            Check("a 2D layer does not see the camera", Centre(flatLayer).X, 0.0);

            // Which clips / parameters a camera has
            Check("the Camera effect applies to a camera clip", EffectRegistry.Camera.AppliesToClip(camA) ? 1 : 0, 1.0);
            Check("the Camera effect does not apply to a cube", EffectRegistry.Camera.AppliesToClip(obj) ? 1 : 0, 0.0);
            Check("Opacity does not apply to a camera", EffectRegistry.Opacity.AppliesToClip(camA) ? 1 : 0, 0.0);
            Check("Material does not apply to a camera", EffectRegistry.Material.AppliesToClip(camA) ? 1 : 0, 0.0);
            Check("a camera has a position", EffectRegistry.Transform.FindParam("position")!.AppliesToClip(camA) ? 1 : 0, 1.0);
            Check("a camera has no scale", EffectRegistry.Transform.FindParam("scale")!.AppliesToClip(camA) ? 1 : 0, 0.0);
            Check("a camera has no corner pin", EffectRegistry.Transform.FindParam("pinFTL")!.AppliesToClip(camA) ? 1 : 0, 0.0);
            Check("a cube still has a corner pin", EffectRegistry.Transform.FindParam("pinFTL")!.AppliesToClip(obj) ? 1 : 0, 1.0);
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

            Clip cam14 = NewCamera(tl.EnsureTrackExists(2), 0, 100);   // the camera that captures the scene (a fresh camera clip: perspective, nothing moved)
            RenderScene scene = SceneBuilder.Build(tl, 5);
            RenderLayer cubeLayer = scene.Layers[0];   // bottom first: track 0 (the cube) is drawn before track 1
            RenderLayer sphereLayer = scene.Layers[1];

            Check("a 3D object is lit by default", cubeLayer.Unlit ? 1 : 0, 0.0);
            Check("Material applies to a cube", EffectRegistry.Material.AppliesToClip(c) ? 1 : 0, 1.0);
            Check("Material does not apply to a Sun", EffectRegistry.Material.AppliesToClip(new Clip { Type = ClipType.ThreeD, Asset = new PrimitiveAsset { Name = "Sun", Shape = PrimitiveShape.Sun } }) ? 1 : 0, 0.0);
            {
                c.Effects = ClipEffects.WithValue(c.Effects, EffectRegistry.Material.Ref, "unlit", ParamValue.Of(true), Components.All, 0, Interpolation.Hold);
                Check("Unlit reaches the render layer", SceneBuilder.Build(tl, 5).Layers[0].Unlit ? 1 : 0, 1.0);
                c.Effects = ClipEffects.WithEnabled(c.Effects, EffectRegistry.Material.Ref, false);
                Check("a switched off Material effect is lit again", SceneBuilder.Build(tl, 5).Layers[0].Unlit ? 1 : 0, 0.0);
                c.Effects = null;
            }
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
            cam14.Effects = ClipEffects.WithValue(cam14.Effects, EffectRegistry.Camera.Ref, "projection", new ParamValue(1), Components.X, 0, Interpolation.Hold);
            Check("orthographic camera distance", SceneBuilder.Build(tl, 5).Environment.CameraDistance, 0.0);

            Timeline flat = new();
            AddClip(flat, image, 0, 0, 100);
            Check("a flat layer has no mesh world", Single(flat, 5).MeshWorld.HasValue ? 1 : 0, 0.0);
        }

        // 14b. Particles in 3D: a particle clip switched to 3D carries ParticleWorld (emitter space -> world) for the GPU cloud, a flat one does not; the 3D simulation is deterministic,
        //      a Box emitter has depth, and a Point emitter with no spread, wind or swirl rises in a straight line
        {
            ImageAsset smoke = new() { Name = "Smoke", ParticleJson = new ParticleSettings().ToJson() };
            Timeline tl = new();
            Track t = tl.EnsureTrackExists(0);
            Clip c = new() { Type = ClipType.Particles, Track = t, Asset = smoke, Start = 0, Duration = 100, SourceIn = 0, Speed = 1.0 };
            t.Clips.Add(c);
            Check("a flat particle clip has no particle world", SceneBuilder.Build(tl, 5).Layers[0].ParticleWorld.HasValue ? 1 : 0, 0.0);
            Set3D(c, true);
            NewCamera(tl.EnsureTrackExists(1), 0, 100);   // a 3D clip is only captured by a camera clip
            RenderLayer cloudLayer = SceneBuilder.Build(tl, 5).Layers[0];
            Check("a 3D particle clip has a particle world", cloudLayer.ParticleWorld.HasValue ? 1 : 0, 1.0);
            Check("a 3D particle clip keeps its flat model too", cloudLayer.Model.M44 != 0f ? 1 : 0, 1.0);
            Check("emitter space is Y up", Vector3.Transform(new Vector3(0f, 1f, 0f), cloudLayer.ParticleWorld!.Value).Y > 0f ? 1 : 0, 1.0);
            Check("emitter space has no perspective", cloudLayer.ParticleWorld!.Value.M34, 0.0);

            ParticleSettings still = new() { Shape = ParticleEmitterShape.Point, Spread = 0, Direction = 0, Wind = 0, Turbulence = 0, SpeedVariation = 0, SizeVariation = 0, Rate = 20, Prewarm = 3 };
            ParticleCloud straight = ParticleSimulation3D.Build(still, 1.0);
            Check("a 3D emitter has particles", straight.Count > 0 ? 1 : 0, 1.0);
            double maxOff = 0;
            for (int i = 0; i < straight.Count; i++)
                maxOff = Math.Max(maxOff, Math.Max(Math.Abs(straight.Particles[i].Position.X - straight.Particles[0].Position.X), Math.Abs(straight.Particles[i].Position.Z)));
            Check("no spread, wind or swirl: a straight column", maxOff, 0.0);
            Check("buoyant smoke rises (+Y is up)", straight.Particles[0].Position.Y > straight.Particles[straight.Count - 1].Position.Y ? 1 : 0, 1.0);

            ParticleSettings deep = new() { Shape = ParticleEmitterShape.Box, EmitWidth = 1, EmitHeight = 0.2, EmitDepth = 1.5, Speed = 0, Turbulence = 0, Rate = 100, Prewarm = 2 };
            ParticleCloud boxed = ParticleSimulation3D.Build(deep, 0.5);
            float minZ = float.MaxValue, maxZ = float.MinValue;
            for (int i = 0; i < boxed.Count; i++)
            {
                minZ = MathF.Min(minZ, boxed.Particles[i].Position.Z);
                maxZ = MathF.Max(maxZ, boxed.Particles[i].Position.Z);
            }
            Check("a Box emitter fills its depth", maxZ - minZ > 1.0f ? 1 : 0, 1.0);

            ParticleCloud again = ParticleSimulation3D.Build(deep, 0.5);
            Check("the same moment gives the same particles", again.Count == boxed.Count && again.Particles[again.Count / 2] == boxed.Particles[boxed.Count / 2] ? 1 : 0, 1.0);
            Check("Emitter Depth is a Particles effect parameter", EffectRegistry.FindParam("particles", "emitDepth") != null ? 1 : 0, 1.0);

            // Keep Inside Box: rain that falls for seconds never leaves the box, in every axis
            ParticleSettings rain = new()
            {
                Shape = ParticleEmitterShape.Box, ConfineToBox = true, EmitX = 0.5, EmitY = 0.5, EmitWidth = 1.0, EmitHeight = 0.6, EmitDepth = 0.8,
                Direction = 180, Speed = 1.1, Buoyancy = -1.6, Wind = 0.4, Drag = 1.0, Turbulence = 0.1, Rate = 400, Lifetime = 2, Prewarm = 3, MaxParticles = 5000,
            };
            ParticleCloud inBox = ParticleSimulation3D.Build(rain, 1.0);
            double outside = 0;
            for (int i = 0; i < inBox.Count; i++)
            {
                Vector3 q = inBox.Particles[i].Position;
                if (MathF.Abs(q.X) > 0.5f + 1e-3f || MathF.Abs(q.Y) > 0.3f + 1e-3f || MathF.Abs(q.Z) > 0.4f + 1e-3f)
                    outside++;
            }
            Check("a confined Box emitter has particles", inBox.Count > 0 ? 1 : 0, 1.0);
            Check("a confined Box emitter keeps every particle inside its box", outside, 0.0);
            ParticleCloud loose = ParticleSimulation3D.Build(rain with { ConfineToBox = false }, 1.0);
            bool anyOut = false;
            for (int i = 0; i < loose.Count; i++)
                anyOut |= MathF.Abs(loose.Particles[i].Position.Y) > 0.3f + 1e-3f;
            Check("without Keep Inside Box the rain falls out of the box", anyOut ? 1 : 0, 1.0);
            Check("Keep Inside Box and Particle Scale are Particles effect parameters", EffectRegistry.FindParam("particles", "confineToBox") != null && EffectRegistry.FindParam("particles", "scale") != null ? 1 : 0, 1.0);

            // Density: the same number of particles per volume at any box size
            ParticleSettings dense = rain with { Density = 200, Turbulence = 0, MaxParticles = 100000, Rate = 5 };
            ParticleSettings bigBox = dense with { EmitWidth = 2.0, EmitDepth = 1.6 };
            double perSmall = ParticleSimulation3D.Build(dense, 1.0).Count / (1.0 * 0.6 * 0.8), perBig = ParticleSimulation3D.Build(bigBox, 1.0).Count / (2.0 * 0.6 * 1.6);
            Check("Density does not depend on the box size", perBig / perSmall > 0.97 && perBig / perSmall < 1.03 ? 1 : 0, 1.0);

            // ... and Max Particles does not thin a growing box out (dust keeps its limit of 600, which a big box would otherwise hit)
            ParticleSettings? dust = ParticleLibrary.Find("dust")?.Settings;
            if (dust != null)
            {
                ParticleSettings dustSmall = dust with { Turbulence = 0 }, dustBig = dustSmall with { EmitWidth = dust.EmitWidth * 4, EmitDepth = dust.EmitDepth * 4 };
                double dSmall = ParticleSimulation3D.Build(dustSmall, 1.0).Count / (dustSmall.EmitWidth * dustSmall.EmitHeight * dustSmall.EmitDepth);
                double dBig = ParticleSimulation3D.Build(dustBig, 1.0).Count / (dustBig.EmitWidth * dustBig.EmitHeight * dustBig.EmitDepth);
                Check("Dust keeps its density in a much bigger box (the limit follows the box)", dBig / dSmall > 0.9 && dBig / dSmall < 1.1 ? 1 : 0, 1.0);
            }

            // Particle Scale: twice as big and fast, the box untouched
            ParticleSettings twice = rain with { ConfineToBox = false, Turbulence = 0, Scale = 2, Stretch = 6, SizeStart = 0.01, SizeEnd = 0.01, SizeVariation = 0 };
            ParticleSettings once = twice with { Scale = 1 };
            ParticleCloud big = ParticleSimulation3D.Build(twice, 1.0), small = ParticleSimulation3D.Build(once, 1.0);
            Check("Particle Scale 2 doubles the particles' size", big.Count > 0 && small.Count > 0 ? big.Particles[0].Radius / small.Particles[0].Radius : 0.0, 2.0);
            Check("Particle Scale 2 makes a streak twice as long", big.Count > 0 && small.Count > 0 ? (big.Particles[0].Radius * big.Particles[0].StreakLength) / (small.Particles[0].Radius * small.Particles[0].StreakLength) : 0.0, 2.0);
        }

        // 14c. Particle presets are files (Particles\<category>\name.spparticle): found, merged with the preset they extend, and read with names / #RRGGBB colours
        {
            Check("the particle library found the preset files", ParticleLibrary.All.Count >= 12 ? 1 : 0, 1.0);
            Check("Base is the first preset", ParticleLibrary.All.Count > 0 && ParticleLibrary.All[0].Id == "base" ? 1 : 0, 1.0);
            Check("Fire glows (additive)", ParticleLibrary.Find("fire")?.Settings.Additive == true ? 1 : 0, 1.0);
            ParticlePreset? dark = ParticleLibrary.Find("Dark Smoke");
            Check("a preset is found by name too", dark != null ? 1 : 0, 1.0);
            Check("a preset that extends another keeps what it does not say", dark?.Settings.Spread == 20 ? 1 : 0, 1.0);
            Check("and overrides what it does say", dark?.Settings.Rate == 30 ? 1 : 0, 1.0);
            Check("colours are read from #RRGGBB", dark?.Settings.ColorStart == 0x121214 ? 1 : 0, 1.0);
            Check("a shape is read by name", ParticleLibrary.Find("cloud")?.Settings.Shape == ParticleEmitterShape.Box ? 1 : 0, 1.0);
            Check("an unknown preset gives the defaults", ParticleSettings.Preset("no such preset") == new ParticleSettings() ? 1 : 0, 1.0);
        }

        // 14c2. Template sections: a clip shows the friendly sliders of ITS family (Fire Controls, Cloud Controls ...); a slider left at its default changes nothing
        {
            Check("Fire shows the Fire Controls", ParticleLibrary.SectionOfTemplate(ParticleQuick.TemplateId("fire")) == "fire" ? 1 : 0, 1.0);
            Check("a Torch Cone inherits the Fire Controls", ParticleLibrary.SectionOfTemplate(ParticleQuick.TemplateId("torch")) == "fire" ? 1 : 0, 1.0);
            Check("Cumulus inherits the Cloud Controls", ParticleLibrary.SectionOfTemplate(ParticleQuick.TemplateId("cumulus")) == "clouds" ? 1 : 0, 1.0);
            Check("Storm Clouds have a section of their own", ParticleLibrary.SectionOfTemplate(ParticleQuick.TemplateId("storm-clouds")) == "storm" ? 1 : 0, 1.0);
            Check("an unknown template shows the general section", ParticleLibrary.SectionOfTemplate(0) == "general" ? 1 : 0, 1.0);

            ParticleSettings fireLook = ParticleLibrary.Find("fire")!.Settings;
            TemplateSection fireControls = ParticleTemplateSections.Resolve("fire");
            Check("sliders at their defaults change nothing", fireControls.Apply(fireLook, key => SliderDefault(fireControls, key)) == fireLook ? 1 : 0, 1.0);
            ParticleSettings taller = fireControls.Apply(fireLook, key => key == "life" ? 2.0 : SliderDefault(fireControls, key));
            Check("Flame Height doubles how long the flames live", taller.Lifetime, fireLook.Lifetime * 2.0);
            Check("and changes nothing else", (taller with { Lifetime = fireLook.Lifetime }) == fireLook ? 1 : 0, 1.0);

            ImageAsset fireEmitter = new() { Name = "Fire", ParticleJson = fireLook.ToJson() };
            Timeline sectionTimeline = new();
            Track sectionTrack = sectionTimeline.EnsureTrackExists(0);
            Clip fireClip = new() { Type = ClipType.Particles, Track = sectionTrack, Asset = fireEmitter, Start = 0, Duration = 100, SourceIn = 0, Speed = 1.0 };
            sectionTrack.Clips.Add(fireClip);
            fireClip.Effects = ParticleStyling.SeedNew(fireEmitter);
            Check("a fire clip has the Fire Controls", EffectRegistry.Find("tpl_fire")!.AppliesToClip(fireClip) ? 1 : 0, 1.0);
            Check("and no other section", EffectRegistry.Find("tpl_clouds")!.AppliesToClip(fireClip) || EffectRegistry.Find("tpl_general")!.AppliesToClip(fireClip) ? 1 : 0, 0.0);
            fireClip.Effects = ClipEffects.WithValue(fireClip.Effects, new EffectRef("tpl_fire"), "life", new ParamValue(2.0), Components.All, 0, Interpolation.Hold);
            Check("Flame Height reaches the drawn look", ParticleStyling.RenderedLookOf(fireClip, 0).Lifetime, fireLook.Lifetime * 2.0);
            Check("the detailed settings stay as the template made them", ParticleStyling.LookOf(fireClip, 0).Lifetime, fireLook.Lifetime);
        }

        // 14d. Emitter shapes: ONE sampler (EmitterShapes) decides where a particle is born and which way "away" is, for 2D and 3D alike
        {
            const int N = 4000;
            // old looks unchanged: the same random numbers, the same places
            ParticleSettings disc = new() { Shape = ParticleEmitterShape.Disc, EmitWidth = 0.4, Seed = 7 };
            ParticleSettings ring = disc with { Shape = ParticleEmitterShape.Ring };
            ParticleSettings box = new() { Shape = ParticleEmitterShape.Box, EmitWidth = 0.6, EmitHeight = 0.2, EmitDepth = 0.5, Seed = 7 };
            double legacyOff = 0;
            for (int i = 0; i < 200; i++)
            {
                float ra = ParticleRenderer.Rand(7, i, 1), rb = ParticleRenderer.Rand(7, i, 2);
                EmitterShapes.Sample(disc, i, flat: false, out Vector3 d3, out _);
                float rd = MathF.Sqrt(ra) * 0.2f, ad = rb * MathF.Tau;
                legacyOff = Math.Max(legacyOff, Vector3.Distance(d3, new Vector3(MathF.Cos(ad) * rd, 0f, MathF.Sin(ad) * rd)));
                EmitterShapes.Sample(ring, i, flat: true, out Vector3 r2, out _);
                float ar = ra * MathF.Tau;
                legacyOff = Math.Max(legacyOff, Vector3.Distance(r2, new Vector3(MathF.Cos(ar) * 0.2f, -MathF.Sin(ar) * 0.2f, 0f)));
                EmitterShapes.Sample(box, i, flat: false, out Vector3 b3, out _);
                float rz = ParticleRenderer.Rand(7, i, 14);
                legacyOff = Math.Max(legacyOff, Vector3.Distance(b3, new Vector3((ra - 0.5f) * 0.6f, (rb - 0.5f) * 0.2f, (rz - 0.5f) * 0.5f)));
            }
            Check("Disc, Ring and Box are born exactly where they always were", legacyOff, 0.0);

            // a Sphere: inside it stays in the ball, on its skin it is on the radius; "outward" is a unit vector pointing away from the centre
            ParticleSettings ball = new() { Shape = ParticleEmitterShape.Sphere, EmitWidth = 0.5, Seed = 3 };
            ParticleSettings skin = ball with { Fill = ParticleFill.Surface };
            double maxIn = 0, skinErr = 0, unitErr = 0, aligned = 1, inner = 0;
            for (int i = 0; i < N; i++)
            {
                EmitterShapes.Sample(ball, i, flat: false, out Vector3 o, out Vector3 w);
                maxIn = Math.Max(maxIn, o.Length());
                inner += o.Length() < 0.125f ? 1 : 0;               // inside half the radius: one eighth of the volume
                EmitterShapes.Sample(skin, i, flat: false, out Vector3 so, out Vector3 sw);
                skinErr = Math.Max(skinErr, Math.Abs(so.Length() - 0.25f));
                unitErr = Math.Max(unitErr, Math.Abs(sw.Length() - 1f));
                aligned = Math.Min(aligned, Vector3.Dot(Vector3.Normalize(so), sw));
            }
            Check("a Sphere keeps its particles inside the ball", maxIn <= 0.25 + 1e-5 ? 1 : 0, 1.0);
            Check("a Sphere is evenly filled (an eighth of the particles in the inner half radius)", Math.Abs((inner / N) - 0.125) < 0.02 ? 1 : 0, 1.0);
            Check("a Sphere skin is on the radius", skinErr, 0.0);
            Check("Outward is a unit vector", unitErr, 0.0);
            Check("Outward on a skin points away from the centre", aligned, 1.0);

            // a Cone: a frustum along the Direction (0 = up): near circle on the centre, far circle Length away
            ParticleSettings cone = new() { Shape = ParticleEmitterShape.Cone, EmitWidth = 0.2, EmitTopWidth = 0.6, EmitHeight = 0.5, Direction = 0, Seed = 5 };
            double outsideCone = 0, nearHalf = 0, coneUnit = 0, wallAligned = 1;
            for (int i = 0; i < N; i++)
            {
                EmitterShapes.Sample(cone, i, flat: false, out Vector3 o, out Vector3 w);
                float t = o.Y / 0.5f;                                           // along the axis, 0..1
                float radius = 0.1f + (0.2f * t), across = MathF.Sqrt((o.X * o.X) + (o.Z * o.Z));
                if (o.Y < -1e-5f || o.Y > 0.5f + 1e-5f || across > radius + 1e-5f)
                    outsideCone++;
                // the share of particles up to the middle of the cone must be the share of the volume (r^3 grows with the length)
                if (t < 0.5f)
                    nearHalf++;
                coneUnit = Math.Max(coneUnit, Math.Abs(w.Length() - 1f));
            }
            double r0c = 0.1, r1c = 0.3, rMid = 0.2, expectNear = ((rMid * rMid * rMid) - (r0c * r0c * r0c)) / ((r1c * r1c * r1c) - (r0c * r0c * r0c));
            Check("a Cone keeps its particles inside the frustum", outsideCone, 0.0);
            Check("a Cone is evenly filled (the near half of the length holds its share of the volume)", Math.Abs((nearHalf / N) - expectNear) < 0.03 ? 1 : 0, 1.0);
            Check("a Cone's Outward is a unit vector", coneUnit, 0.0);
            ParticleSettings coneSkin = cone with { Fill = ParticleFill.Surface };
            double wallErr = 0;
            for (int i = 0; i < N; i++)
            {
                EmitterShapes.Sample(coneSkin, i, flat: false, out Vector3 o, out Vector3 w);
                float t = o.Y / 0.5f, across = MathF.Sqrt((o.X * o.X) + (o.Z * o.Z));
                wallErr = Math.Max(wallErr, Math.Abs(across - (0.1f + (0.2f * t))));
                wallAligned = Math.Min(wallAligned, w.Y);                      // the cone opens up: the walls fan out and still go up
            }
            Check("a Cone skin is on the wall", wallErr, 0.0);
            Check("a Cone that opens up sends its skin up and out", wallAligned > 0f ? 1 : 0, 1.0);
            // a pointed cone: its far end has no width
            ParticleSettings pointed = cone with { EmitTopWidth = 0 };
            double tipSpread = 0;
            for (int i = 0; i < N; i++)
            {
                EmitterShapes.Sample(pointed with { Fill = ParticleFill.Surface }, i, flat: false, out Vector3 o, out _);
                if (o.Y > 0.49f)
                    tipSpread = Math.Max(tipSpread, MathF.Sqrt((o.X * o.X) + (o.Z * o.Z)));
            }
            Check("a pointed Cone is a point at its far end", tipSpread < 0.01 ? 1 : 0, 1.0);

            // a Box skin stays on the six faces
            ParticleSettings boxSkin = box with { Fill = ParticleFill.Surface };
            double offFace = 0;
            for (int i = 0; i < N; i++)
            {
                EmitterShapes.Sample(boxSkin, i, flat: false, out Vector3 o, out Vector3 w);
                bool onFace = MathF.Abs(MathF.Abs(o.X) - 0.3f) < 1e-5f || MathF.Abs(MathF.Abs(o.Y) - 0.1f) < 1e-5f || MathF.Abs(MathF.Abs(o.Z) - 0.25f) < 1e-5f;
                if (!onFace || MathF.Abs(w.Length() - 1f) > 1e-5f)
                    offFace++;
            }
            Check("a Box skin stays on its faces", offFace, 0.0);

            // the launch axis: Outward / Inward flip, a Point and a Line ignore them, a flat picture drops the depth
            ParticleSettings shock = ring with { Launch = ParticleLaunch.Outward };
            EmitterShapes.Sample(shock, 3, flat: true, out Vector3 sOff, out Vector3 sOut);
            Check("a Ring launched Outward goes along the ray from its centre", EmitterShapes.TryLaunchAxis(shock, sOut, true, out Vector3 axis) && Vector3.Dot(axis, Vector3.Normalize(sOff)) > 0.9999f ? 1 : 0, 1.0);
            Check("Inward is the opposite", EmitterShapes.TryLaunchAxis(shock with { Launch = ParticleLaunch.Inward }, sOut, true, out Vector3 inAxis) && Vector3.Dot(inAxis, axis) < -0.9999f ? 1 : 0, 1.0);
            Check("a Point has no 'away': it keeps the Direction", EmitterShapes.TryLaunchAxis(new ParticleSettings { Shape = ParticleEmitterShape.Point, Launch = ParticleLaunch.Outward }, Vector3.UnitX, true, out _) ? 1 : 0, 0.0);
            Check("a flat picture has no depth to launch along", EmitterShapes.TryLaunchAxis(ball with { Launch = ParticleLaunch.Outward }, Vector3.UnitZ, true, out _) ? 1 : 0, 0.0);

            // fill rules (one decision point) and the route to the host simulation
            Check("a Ring is always the rim", ring.EffectiveFill == ParticleFill.Surface ? 1 : 0, 1.0);
            Check("a Point is always 'inside'", (new ParticleSettings { Shape = ParticleEmitterShape.Point, Fill = ParticleFill.Surface }).EffectiveFill == ParticleFill.Inside ? 1 : 0, 1.0);
            Check("a confined Box is always 'inside'", (box with { ConfineToBox = true, Fill = ParticleFill.Surface }).EffectiveFill == ParticleFill.Inside ? 1 : 0, 1.0);
            ParticleSettings? dustGpu = ParticleLibrary.Find("dust")?.Settings;
            if (dustGpu != null)
            {
                Check("a confined box (dust) runs on the GPU emitter, not on the CPU", dustGpu.NeedsHostSimulation ? 1 : 0, 0.0);
                Check("the GPU emitter tells the shader it is a confined box", ParticleEmitterGpu.Build(dustGpu, 1.0)?.Shape == ParticleEmitterGpu.ConfinedBoxShape ? 1 : 0, 1.0);
            }
            Check("an old Disc still runs on the GPU emitter", new ParticleSettings { Shape = ParticleEmitterShape.Disc }.NeedsHostSimulation ? 1 : 0, 0.0);
            Check("a Sphere, a Cone, a skin and an Outward launch need the host simulation", ball.NeedsHostSimulation && cone.NeedsHostSimulation && (disc with { Fill = ParticleFill.Surface }).NeedsHostSimulation && (disc with { Launch = ParticleLaunch.Outward }).NeedsHostSimulation ? 1 : 0, 1.0);

            // files: the new keys survive a round trip, the old files (without them) read as before
            ParticleSettings round = ParticleSettings.FromJson((cone with { Fill = ParticleFill.Surface, Launch = ParticleLaunch.Outward }).ToJson());
            Check("shape, far width, fill and launch survive a round trip", round.Shape == ParticleEmitterShape.Cone && Math.Abs(round.EmitTopWidth - 0.6) < 1e-9 && round.Fill == ParticleFill.Surface && round.Launch == ParticleLaunch.Outward ? 1 : 0, 1.0);
            Check("the particle effect has the new parameters", EffectRegistry.FindParam("particles", "emitTopWidth") != null && EffectRegistry.FindParam("particles", "fill") != null && EffectRegistry.FindParam("particles", "launch") != null ? 1 : 0, 1.0);
            Check("the example presets read", ParticleLibrary.Find("ring-blast")?.Settings is { Shape: ParticleEmitterShape.Disc, Fill: ParticleFill.Surface, Launch: ParticleLaunch.Outward }
                && ParticleLibrary.Find("torch")?.Settings.Shape == ParticleEmitterShape.Cone && ParticleLibrary.Find("sphere-burst")?.Settings.Shape == ParticleEmitterShape.Sphere ? 1 : 0, 1.0);

            // the 2D picture and the 3D scene use the same sampler: a Ring launched Outward is a circle in both
            ParticleCloud blast = ParticleSimulation3D.Build(shock with { Seed = 7, Continuous = false, BurstCount = 60, BurstTime = 0, Speed = 0.5, SpeedVariation = 0, Spread = 0, Buoyancy = 0, Wind = 0, Turbulence = 0, Drag = 0, Prewarm = 0, Lifetime = 2, EmitX = 0.5, EmitY = 0.5 }, 0.5);
            double ringOff = 0;
            for (int i = 0; i < blast.Count; i++)
            {
                Vector3 q = blast.Particles[i].Position;
                ringOff = Math.Max(ringOff, Math.Abs(q.Y));                      // the 3D Ring lies on the ground: nothing leaves its plane
            }
            Check("a 3D Ring launched Outward stays in its plane", blast.Count > 0 ? ringOff : -1.0, 0.0);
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

            Clip cam15 = NewCamera(tl.EnsureTrackExists(2), 0, 100);
            foreach (ViewportProjection projection in new[] { ViewportProjection.Orthographic, ViewportProjection.Perspective })
            {
                cam15.Effects = ClipEffects.WithValue(cam15.Effects, EffectRegistry.Camera.Ref, "projection", new ParamValue(projection == ViewportProjection.Orthographic ? 1 : 0), Components.X, 0, Interpolation.Hold);
                RenderScene scene = SceneBuilder.Build(tl, 5);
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

            NewCamera(tl.EnsureTrackExists(2), 0, 100);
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

            NewCamera(tl.EnsureTrackExists(3), 0, 100);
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

            NewCamera(tl.EnsureTrackExists(1), 0, 100);   // a perspective camera clip
            RenderLayer flat = SceneBuilder.Build(tl, 5).Layers[0];
            CheckBox("2D ignores z / rotation / camera", flat, -AspectW / 2, AspectW / 2, -H / 2, H / 2);
            Check("2D has no perspective", flat.Model.M34, 0.0);
            Check("2D z stays in the clip", ClipEffects.Get(c.Effects, transform, "position", 0).Z, 50.0);

            Set3D(c, true);
            RenderLayer solid = SceneBuilder.Build(tl, 5).Layers[0];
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

            // a sequence clip is 2D by default and has the 3D switch
            Clip seqMode = new() { Type = ClipType.Sequence, Track = c.Track, Asset = new SequenceAsset { Name = "Seq", Timeline = new Timeline() }, Start = 0, Duration = 10, SourceIn = 0, Speed = 1.0 };
            Check("sequence is 2D by default", RenderMode.IsThreeD(seqMode) ? 1 : 0, 0.0);
            Check("sequence has the switch", EffectRegistry.Transform.FindParam(RenderMode.ParamKey)!.AppliesToType(ClipType.Sequence) ? 1 : 0, 1.0);
            Set3D(seqMode, true);
            Check("sequence switched to 3D", RenderMode.IsThreeD(seqMode) ? 1 : 0, 1.0);

            // 19b. Sound has the switch too: off by default; on, the clip is a speaker in the room (never part of the picture) placed by Position / Rotation
            Clip sound = new() { Type = ClipType.Audio, Track = c.Track, Start = 0, Duration = 10, SourceIn = 0, Speed = 1.0 };
            Check("audio has the switch", EffectRegistry.Transform.FindParam(RenderMode.ParamKey)!.AppliesToClip(sound) ? 1 : 0, 1.0);
            Check("audio has Position", EffectRegistry.Transform.FindParam("position")!.AppliesToClip(sound) ? 1 : 0, 1.0);
            Check("audio has Rotation", EffectRegistry.Transform.FindParam("rotation")!.AppliesToClip(sound) ? 1 : 0, 1.0);
            Check("audio has no Scale", EffectRegistry.Transform.FindParam("scale")!.AppliesToClip(sound) ? 1 : 0, 0.0);
            Check("audio has no Anchor", EffectRegistry.Transform.FindParam("anchor")!.AppliesToClip(sound) ? 1 : 0, 0.0);
            Check("sound is 2D by default", RenderMode.IsThreeDSound(sound, 0) ? 1 : 0, 0.0);
            Check("a plain 2D sound has no speaker stage", SpeakerStage(sound) == null ? 1 : 0, 1.0);

            Set3D(sound, true);
            Check("sound switched to a 3D speaker", RenderMode.IsThreeDSound(sound, 0) ? 1 : 0, 1.0);
            Check("a speaker is never part of the picture", RenderMode.IsThreeD(sound) ? 1 : 0, 0.0);
            Check("a picture clip is no speaker", RenderMode.IsThreeDSound(c, 0) ? 1 : 0, 0.0);
            Check("a speaker needs a scene (nested sequence: stays 2D)", AudioFxChain.StagesOf(sound, 0, 1, 30, 0.0) == null ? 1 : 0, 1.0);

            // Position X / Y are percent of the canvas (Y down), Z is in units: the speaker stands where a visible object with that Position would, in metres
            sound.Effects = ClipEffects.WithValue(sound.Effects, transform, "position", new ParamValue(50, 25, 50), Components.All, 0, Interpolation.Linear);
            sound.Effects = ClipEffects.WithValue(sound.Effects, transform, "rotation", new ParamValue(30, 90, 0), Components.All, 0, Interpolation.Linear);
            AudioFxStage? speaker = SpeakerStage(sound);
            Check("a 3D sound has a speaker stage", speaker != null ? 1 : 0, 1.0);
            if (speaker != null)
            {
                float[] p = new float[AudioFxStage.MaxParams];
                speaker.Fill(p, 0);
                double perMetre = ScenePolicy.ModelUnitWorld;
                Check("speaker 3D on", p[0], 1.0);
                Check("speaker x (m)", p[1], 0.50 * AspectW / perMetre);
                Check("speaker y (m): Y points down", p[2], -0.25 * H / perMetre);
                Check("speaker z (m)", p[3], 50 * ScenePolicy.PositionZWorldPerUnit / perMetre);
                Check("speaker yaw = Rotation Y", p[4], 90.0);
                Check("speaker pitch = -Rotation X", p[5], -30.0);
                Check("acoustics default: directional", p[6], 40.0);
                Check("acoustics default: reflections on", p[8], 1.0);
                Check("acoustics default: quality Good", p[10], 1.0);
            }
        }

        // 20. Transitions (2D clips only). A (frames 0..99) and B (100..199) touch; a Between transition spans 90..109 (10 frames on each side of the cut).
        //     B is the incoming clip and is drawn OVER A, so the layers come out [A, B] (bottom first).
        {
            // 20a. Who may have a transition: flat clips that are not switched to 3D
            Clip flat = AddClip(new Timeline(), image, 0, 0, 10);
            Check("a 2D image clip can have a transition", TransitionOperations.CanVideoTransition(flat) ? 1 : 0, 1.0);
            Clip switched = AddClip(new Timeline(), image, 0, 0, 10);
            Set3D(switched, true);
            Check("an image switched to 3D cannot", TransitionOperations.CanVideoTransition(switched) ? 1 : 0, 0.0);
            Clip cubeClip = new() { Type = ClipType.ThreeD, Track = flat.Track, Asset = new PrimitiveAsset { Name = "Cube", Shape = PrimitiveShape.Cube }, Start = 0, Duration = 10, SourceIn = 0, Speed = 1.0 };
            Check("a 3D object cannot", TransitionOperations.CanVideoTransition(cubeClip) ? 1 : 0, 0.0);
            Clip soundClip = new() { Type = ClipType.Audio, Track = flat.Track, Start = 0, Duration = 10, SourceIn = 0, Speed = 1.0 };
            Check("audio cannot have a picture transition", TransitionOperations.CanVideoTransition(soundClip) ? 1 : 0, 0.0);
            Check("audio can have an audio transition", TransitionOperations.CanAudioTransition(soundClip) ? 1 : 0, 1.0);

            // A text switched to 3D keeps its own Head / Tail text transitions; only a transition between two clips refuses 3D
            Clip textClip = new() { Type = ClipType.Text, Track = flat.Track, Asset = new TextAsset(), Start = 0, Duration = 10, SourceIn = 0, Speed = 1.0 };
            Check("a text clip can have a text transition", TransitionOperations.CanTextTransition(textClip) ? 1 : 0, 1.0);
            Check("an image clip has no text transition", TransitionOperations.CanTextTransition(switched) ? 1 : 0, 0.0);

            // 20b. Every transition is a file of the Transitions folder (Basic\\crossdissolve, slide, zoom). The scene builder leaves the layers alone and hands the
            //      renderer the phase + the shader: the look itself is HLSL on the GPU.
            foreach (string id in new[] { "crossdissolve", "slide", "zoom" })
                Check($"the '{id}' transition is loaded from its file", TransitionLibrary.Find(id)?.IsShader == true ? 1 : 0, 1.0);

            (Timeline dissolve, Clip a, Clip b) = CutWithTransition(image, "crossdissolve");
            Check("outside the transition there is one layer", SceneBuilder.Build(dissolve, 50).Layers.Count, 1.0);
            Check("outside the transition there is no phase", ClipResolver.Resolve(dissolve, 50).Layers[0].Phase == null ? 1 : 0, 1.0);

            RenderScene early = SceneBuilder.Build(dissolve, 95); // progress 5 / 20
            Check("before the cut both clips are drawn", early.Layers.Count, 2.0);
            Check("before the cut the outgoing clip is at the bottom", ReferenceEquals(early.Layers[0].Source.Clip, a) ? 1 : 0, 1.0);
            Check("before the cut the outgoing clip stays opaque", early.Layers[0].Opacity, 1.0);
            Check("before the cut the incoming clip (from media beyond its start) is on top", ReferenceEquals(early.Layers[1].Source.Clip, b) ? 1 : 0, 1.0);
            Check("before the cut the incoming clip is at 25% of the transition", early.Layers[1].Source.Phase?.Progress ?? -1, 0.25);
            Check("the incoming clip carries the shader", early.Layers[1].Source.Phase?.Shader?.Id == "crossdissolve" ? 1 : 0, 1.0);
            Check("the incoming clip is flagged incoming", early.Layers[1].Source.Phase?.Incoming == true ? 1 : 0, 1.0);
            Check("the outgoing clip is flagged outgoing", early.Layers[0].Source.Phase?.Incoming == false ? 1 : 0, 1.0);

            RenderScene late = SceneBuilder.Build(dissolve, 105); // progress 15 / 20
            Check("after the cut both clips are drawn", late.Layers.Count, 2.0);
            Check("after the cut the outgoing clip (from media beyond its end) is at the bottom", ReferenceEquals(late.Layers[0].Source.Clip, a) ? 1 : 0, 1.0);
            Check("after the cut the incoming clip is at 75% of the transition", late.Layers[1].Source.Phase?.Progress ?? -1, 0.75);
            Check("the partner shows media past its own edge", ClipResolver.SourceFrameBeyond(a, 105), 105.0);
            Check("the normal source frame stays inside the clip", ClipResolver.SourceFrameAt(a, 105), 99.0);
            Check("the transition is over from its end", SceneBuilder.Build(dissolve, 110).Layers.Count, 1.0);

            // 20c. A neighbour that is not 2D does not take part: the 2D clip then plays the transition on its own (the shader sees t.partner = 0)
            Set3D(b, true);
            NewCamera(dissolve.EnsureTrackExists(5), 0, 400);   // the 3D clip is only in the picture with a camera clip
            RenderScene alone = SceneBuilder.Build(dissolve, 95);
            Check("a transition towards a 3D clip draws the 2D clip alone", alone.Layers.Count, 1.0);
            Check("... without a partner", alone.Layers[0].Source.Phase?.HasPartner == false ? 1 : 0, 1.0);
            Check("a 3D clip plays no transition of its own", SceneBuilder.Build(dissolve, 105).Layers[0].Source.Phase == null ? 1 : 0, 1.0);

            // 20d. Slide and Zoom move the PICTURE inside the layer (in the shader): the layers keep their own place and size
            foreach (string id in new[] { "slide", "zoom" })
            {
                (Timeline tl, _, _) = CutWithTransition(image, id);
                RenderScene mid = SceneBuilder.Build(tl, 100);
                Check($"{id}: both clips are drawn", mid.Layers.Count, 2.0);
                Check($"{id}: the incoming clip carries the {id} shader", mid.Layers[1].Source.Phase?.Shader?.Id == id ? 1 : 0, 1.0);
                CheckBox($"{id}: the layer itself stays on the canvas", mid.Layers[1], -AspectW / 2, AspectW / 2, -H / 2, H / 2);
            }

            // 20e. A transition on the head or tail of a clip (no partner)
            Timeline ends = new();
            Clip only = AddClip(ends, image, 0, 0, 100);
            only.Track.Transitions.Add(new Transition { Asset = new TransitionAsset { Name = "Cross Dissolve", DefinitionId = "crossdissolve" }, Type = TransitionType.Head, ClipRight = only, RightDuration = 10 });
            only.Track.Transitions.Add(new Transition { Asset = new TransitionAsset { Name = "Cross Dissolve", DefinitionId = "crossdissolve" }, Type = TransitionType.Tail, ClipLeft = only, LeftDuration = 10 });
            Check("a head transition plays on the clip", Single(ends, 5).Source.Phase?.Progress ?? -1, 0.5);
            Check("... alone", Single(ends, 5).Source.Phase?.HasPartner == false ? 1 : 0, 1.0);
            Check("a clip between its head and tail is untouched", Single(ends, 50).Source.Phase == null ? 1 : 0, 1.0);
            Check("a tail transition plays on the clip", Single(ends, 95).Source.Phase?.Progress ?? -1, 0.5);

            // 20f. A project from before transition files (no saved id, only the legacy kind) finds the same file
            TransitionAsset legacy = new() { Name = "Slide", Kind = TransitionKind.Slide };
            Check("a legacy slide asset resolves to the slide file", TransitionLibrary.ShaderFor(legacy)?.Id == "slide" ? 1 : 0, 1.0);

            // 20g. Cross-type Between transitions (e.g. Image + 2D multi-layer Sequence) render the Sequence as one unified piece,
            //      while a Sequence switched to 3D refuses transitions.
            Timeline mixedTl = new();
            Clip leftImg = AddClip(mixedTl, image, 0, 0, 100);
            Timeline innerSeq = new();
            AddClip(innerSeq, image, 0, 0, 100);
            AddClip(innerSeq, NewImage(1080, 1080), 1, 0, 100);
            Clip rightSeq = new()
            {
                Type = ClipType.Sequence,
                Track = leftImg.Track,
                Asset = new SequenceAsset { Name = "Seq2", Timeline = innerSeq },
                Start = 100,
                Duration = 100,
                SourceIn = 0,
                Speed = 1.0,
            };
            leftImg.Track.Clips.Add(rightSeq);

            Check("a 2D sequence can have a transition", TransitionOperations.CanVideoTransition(rightSeq) ? 1 : 0, 1.0);
            Set3D(rightSeq, true);
            Check("a 3D sequence cannot have a transition", TransitionOperations.CanVideoTransition(rightSeq) ? 1 : 0, 0.0);
            Set3D(rightSeq, false);

            TransitionAsset burnAsset = new() { Name = "Film Burn", DefinitionId = "filmburn" };
            Transition crossTypeTr = new()
            {
                Id = 42,
                Asset = burnAsset,
                Type = TransitionType.Between,
                ClipLeft = leftImg,
                ClipRight = rightSeq,
                LeftDuration = 10,
                RightDuration = 10,
            };
            Timeline? prevTimeline = TimelineContext.Instance.ActiveTimeline;
            TimelineContext.Instance.ActiveTimeline = mixedTl;
            try
            {
                new TransitionOperations().Add([crossTypeTr]);
                Check("a Between transition can bridge Image and Sequence", leftImg.Track.Transitions.Contains(crossTypeTr) ? 1 : 0, 1.0);

                bool audioMixRejected = false;
                try
                {
                    new TransitionOperations().Add([
                        new Transition { Asset = burnAsset, Type = TransitionType.Between, ClipLeft = soundClip, ClipRight = leftImg, LeftDuration = 5, RightDuration = 5 }
                    ]);
                }
                catch (ArgumentException)
                {
                    audioMixRejected = true;
                }
                Check("a Between transition still rejects Audio + Image", audioMixRejected ? 1 : 0, 1.0);
            }
            finally
            {
                TimelineContext.Instance.ActiveTimeline = prevTimeline;
            }

            foreach ((string trName, string trId) in new[] { ("Slide", "slide"), ("Film Burn", "filmburn"), ("3D Cube", "cube3d") })
            {
                leftImg.Track.Transitions.Clear();
                leftImg.Track.Transitions.Add(new Transition
                {
                    Id = 43,
                    Asset = new TransitionAsset { Name = trName, DefinitionId = trId },
                    Type = TransitionType.Between,
                    ClipLeft = leftImg,
                    ClipRight = rightSeq,
                    LeftDuration = 10,
                    RightDuration = 10,
                });
                RenderScene unifiedScene = SceneBuilder.Build(mixedTl, 100);
                Check($"{trId}: Image + 2D Sequence emits 2 unified layers", unifiedScene.Layers.Count, 2.0);
                bool bothCarry = unifiedScene.Layers.Count == 2 && unifiedScene.Layers.All(l => l.Source.Phase?.Shader?.Id == trId && Math.Abs(l.Opacity - 1.0f) < 1e-4f);
                Check($"{trId}: both layers carry the shader at full opacity", bothCarry ? 1 : 0, 1.0);
            }

            Set3D(rightSeq, true);
            RenderScene threeDSeqScene = SceneBuilder.Build(mixedTl, 100);
            Check("3D sequence emits its own inner layers without transition phase", threeDSeqScene.Layers.All(l => !ReferenceEquals(l.Source.Clip, rightSeq) && l.Source.Phase == null) ? 1 : 0, 1.0);
        }

        // 20g. Picture effects work on 2D clips AND on 3D objects (cube / sphere / model): the renderer isolates the object and runs the chain on it
        {
            PrimitiveAsset cubeAsset = new() { Name = "Cube", Shape = PrimitiveShape.Cube };
            Timeline tl = new();
            Clip cubeClip = new() { Type = ClipType.ThreeD, Track = tl.EnsureTrackExists(0), Asset = cubeAsset, Start = 0, Duration = 100, SourceIn = 0, Speed = 1.0 };
            cubeClip.Track.Clips.Add(cubeClip);
            NewCamera(tl.EnsureTrackExists(1), 0, 100);
            int picture = 0, onObject = 0;
            foreach (SparkyEdit.EffectsPanel.ShaderEffectDefinition fx in SparkyEdit.EffectsPanel.EffectLibrary.All)
            {
                if (fx.IsInternal || fx.IsLogic)
                    continue;
                picture++;
                if (fx.WorksOnObjects && EffectOperations.CanApply(cubeClip, fx))
                    onObject++;
            }
            Check("every picture effect can go on a cube", onObject, picture);
            Check("a cube can take effects", EffectOperations.CanApply(cubeClip) ? 1 : 0, 1.0);
            if (SparkyEdit.EffectsPanel.EffectLibrary.AudioAll.Count > 0)
                Check("an audio effect still cannot go on a cube", EffectOperations.CanApply(cubeClip, SparkyEdit.EffectsPanel.EffectLibrary.AudioAll[0]) ? 1 : 0, 0.0);
            if (SparkyEdit.EffectsPanel.EffectLibrary.All.FirstOrDefault(static d => d.Id == "invert") is { } invert)
            {
                cubeClip.Effects = ClipEffects.WithEffect(cubeClip.Effects, new EffectRef(invert.DefId));
                Check("a cube layer keeps a non marked effect (Invert)", SceneBuilder.Build(tl, 5).Layers.Any(static l => l.ShaderEffects is { Count: > 0 }) ? 1 : 0, 1.0);
            }
            if (SparkyEdit.EffectsPanel.EffectLibrary.All.FirstOrDefault(static d => d.Id == "roundcorners") is { } round)
            {
                Check("Round Corners carries the frame marker", round.UsesObjectFrame ? 1 : 0, 1.0);
                cubeClip.Effects = ClipEffects.WithEffect(cubeClip.Effects, new EffectRef(round.DefId));
                RenderLayer framed = SceneBuilder.Build(tl, 5).Layers.First(static l => l.ShaderEffects is { Count: > 0 });
                bool wrapped = framed.ShaderEffects!.Any(static e => e.Def.Id == "builtin.objectframe") && framed.ShaderEffects!.Any(static e => e.Def.Id == "builtin.objectunframe");
                Check("Round Corners on a cube is wrapped in the object's frame", wrapped ? 1 : 0, 1.0);
            }

            // Handheld on a 3D object is a real move of the object: it is not a picture pass, and the mesh matrix carries the offset
            if (SparkyEdit.EffectsPanel.EffectLibrary.All.FirstOrDefault(static d => d.Id == "handheld") is { } handheld)
            {
                Timeline htl = new();
                Clip hClip = new() { Type = ClipType.ThreeD, Track = htl.EnsureTrackExists(0), Asset = new PrimitiveAsset { Name = "Cube", Shape = PrimitiveShape.Cube }, Start = 0, Duration = 100, SourceIn = 0, Speed = 1.0 };
                hClip.Track.Clips.Add(hClip);
                NewCamera(htl.EnsureTrackExists(1), 0, 100);
                RenderLayer before = SceneBuilder.Build(htl, 37).Layers.First(static l => l.MeshWorld.HasValue);
                hClip.Effects = ClipEffects.WithEffect(hClip.Effects, new EffectRef(handheld.DefId));
                RenderLayer after = SceneBuilder.Build(htl, 37).Layers.First(static l => l.MeshWorld.HasValue);
                Check("Handheld on a cube is not a picture pass", after.ShaderEffects is { Count: > 0 } ? 1 : 0, 0.0);
                Check("Handheld on a cube moves its mesh matrix", before.MeshWorld!.Value != after.MeshWorld!.Value ? 1 : 0, 1.0);
                Check("Handheld offset is found on a cube clip", HandheldOffset.At(hClip, 37, null).HasValue ? 1 : 0, 1.0);
            }
        }

        // 21. Paths (Features/Paths): a baked path puts a layer where the path is and turns it the way it travels
        PathChecks(image);
        PathEditorChecks();
        SmoothKeyChecks();

        // 22. DecoderOwner: sequential jump cuts on the same track reuse one decoder lane; separate tracks, overlapping transitions, and nested instances stay isolated
        DecoderOwnerChecks();

        Console.WriteLine(_failures == 0 ? "scene-test: all passed" : $"scene-test: {_failures} FAILED");
        return _failures == 0 ? 0 : 1;
    }

    /// <summary>Two image clips on track 0 that touch at frame 100 (A 0..99, B 100..199) with a Between transition of 10 frames on each side of the cut.</summary>
    private static (Timeline Timeline, Clip A, Clip B) CutWithTransition(ImageAsset image, string transitionId)
    {
        Timeline tl = new();
        Clip a = AddClip(tl, image, 0, 0, 100);
        Clip b = AddClip(tl, image, 0, 100, 100);
        a.Track.Transitions.Add(new Transition
        {
            Asset = new TransitionAsset { Name = transitionId, DefinitionId = transitionId },
            Type = TransitionType.Between,
            ClipLeft = a,
            ClipRight = b,
            LeftDuration = 10,
            RightDuration = 10,
        });
        return (tl, a, b);
    }


    /// <summary>Path system: baked keys land where the exact curve is, the heading follows the ScenePolicy conventions (checked through the real SceneBuilder), the key count stays small.</summary>
    private static void PathChecks(ImageAsset image)
    {
        EffectRef transform = EffectRegistry.Transform.Ref;
        const int Frames = 31; // clip frames 0..30

        static ClipEffects? Apply(ClipEffects? fx, SparkyEdit.Paths.BakedPath baked)
        {
            EffectRef t = EffectRegistry.Transform.Ref;
            fx = ClipEffects.WithKeysInserted(fx, t, "position", baked.Position);
            if (baked.Rotation != null)
                fx = ClipEffects.WithKeysInserted(fx, t, "rotation", baked.Rotation);
            return fx;
        }

        SparkyEdit.Paths.BakedPath Bake(SparkyEdit.Paths.MotionPath path, SparkyEdit.Paths.PathAttachOptions options, bool flat, ParamValue basePos = default, ParamValue baseRot = default)
            => SparkyEdit.Paths.PathBaker.Bake(path, options, Frames, AspectW, H, 1080, flat, basePos, baseRot);

        // a. A straight line is two keys, and the layer is on the line half way through
        {
            var line = SparkyEdit.Paths.MotionPath.Through("line", false, false, [new Vector3(0, 0, 0), new Vector3(50, 25, 0)], SparkyEdit.Paths.PathKnotKind.Corner);
            var baked = Bake(line, new SparkyEdit.Paths.PathAttachOptions(), true);
            Check("path: a straight line is 2 keys", baked.Position.Count, 2.0);

            Timeline tl = new();
            Clip c = AddClip(tl, image, 0, 0, Frames);
            c.Effects = Apply(c.Effects, baked);
            Vector2 centre = Centre(Single(tl, 15));
            Check("path: halfway x", centre.X, 0.25 * AspectW);
            Check("path: halfway y (down)", centre.Y, -0.125 * H);
            Vector2 end = Centre(Single(tl, 30));
            Check("path: end x", end.X, 0.5 * AspectW);
            Check("path: end y", end.Y, -0.25 * H);
        }

        // b. A curve: the baked keys stay within the tolerance of the exact curve at EVERY frame
        {
            var arc = SparkyEdit.Paths.MotionPath.Through("arc", false, false, [new Vector3(-40, 0, 0), new Vector3(0, -30, 0), new Vector3(40, 0, 0)]);
            var baked = Bake(arc, new SparkyEdit.Paths.PathAttachOptions(), true);
            Check("path: a curve has more than 2 keys", baked.Position.Count > 2 ? 1 : 0, 1.0);
            Check("path: ... but far fewer than frames", baked.Position.Count < Frames ? 1 : 0, 1.0);

            var sampler = new SparkyEdit.Paths.PathSampler(arc, AspectW, H);
            var track = new KeyframeTrack([.. baked.Position]);
            double worst = 0;
            for (int f = 0; f < Frames; f++)
            {
                Vector3 exact = sampler.PositionAtFraction(f / (double)(Frames - 1));
                ParamValue got = track.Evaluate(f);
                Vector3 off = sampler.ToWorldDelta(new Vector3((float)got.X - exact.X, (float)got.Y - exact.Y, 0f));
                worst = Math.Max(worst, off.Length());
            }
            Check("path: baked curve within a quarter pixel (world units)", worst <= 0.25 * H / 1080.0 + 1e-6 ? 1 : 0, 1.0);
        }

        // c. Constant speed along the path: an L shaped path with a long and a short leg spends time in proportion to the length
        {
            var ell = SparkyEdit.Paths.MotionPath.Through("L", false, false, [new Vector3(0, 0, 0), new Vector3(60, 0, 0), new Vector3(60, 60, 0)], SparkyEdit.Paths.PathKnotKind.Corner);
            var sampler = new SparkyEdit.Paths.PathSampler(ell, AspectW, H);
            double legX = 60 * AspectW / 100.0, legY = 60 * H / 100.0;
            Check("path: length in world units", sampler.Length, legX + legY);
            Vector3 atCorner = sampler.PositionAt(legX);
            Check("path: the corner is where the first leg ends", atCorner.X, 60.0);
            Check("path: ... and not yet down", atCorner.Y, 0.0);
        }

        // d. Relative: the object starts where it is and moves by what the path moves
        {
            var line = SparkyEdit.Paths.MotionPath.Through("rel", false, false, [new Vector3(5, 5, 0), new Vector3(25, 5, 0)], SparkyEdit.Paths.PathKnotKind.Corner);
            var baked = Bake(line, new SparkyEdit.Paths.PathAttachOptions { Relative = true }, true, new ParamValue(10, 10, 0));
            Check("path: relative first key x", baked.Position[0].Value.X, 10.0);
            Check("path: relative last key x", baked.Position[^1].Value.X, 30.0);
            Check("path: relative last key y", baked.Position[^1].Value.Y, 10.0);
        }

        // e. Loops and pace: a pass ends at the END of the path, ping-pong comes back
        {
            Check("path: 2 loops, a quarter of the time = half the path", SparkyEdit.Paths.PathBaker.Fraction(0.25, 2, false, false, out _), 0.5);
            Check("path: 2 loops, half the time = the END of the first pass", SparkyEdit.Paths.PathBaker.Fraction(0.5, 2, false, false, out _), 1.0);
            Check("path: 2 loops, all the time = the END of the last pass", SparkyEdit.Paths.PathBaker.Fraction(1.0, 2, false, false, out _), 1.0);
            double back = SparkyEdit.Paths.PathBaker.Fraction(0.75, 2, true, false, out bool forward);
            Check("path: ping-pong comes back (position)", back, 0.5);
            Check("path: ... going backwards", forward ? 1 : 0, 0.0);
        }

        // f. Orient, 2D: going RIGHT needs no turn, going DOWN turns the layer clockwise 90 so its right edge (the front) points down
        {
            var right = SparkyEdit.Paths.MotionPath.Through("right", false, false, [new Vector3(0, 0, 0), new Vector3(40, 0, 0)], SparkyEdit.Paths.PathKnotKind.Corner);
            Check("path: heading right = Rotation Z 0", Bake(right, new SparkyEdit.Paths.PathAttachOptions { OrientToPath = true }, true).Rotation![0].Value.Z, 0.0);

            var down = SparkyEdit.Paths.MotionPath.Through("down", false, false, [new Vector3(0, 0, 0), new Vector3(0, 40, 0)], SparkyEdit.Paths.PathKnotKind.Corner);
            var baked = Bake(down, new SparkyEdit.Paths.PathAttachOptions { OrientToPath = true }, true);
            Check("path: heading down = Rotation Z +90 (clockwise)", baked.Rotation![0].Value.Z, 90.0);

            Timeline tl = new();
            Clip c = AddClip(tl, image, 0, 0, Frames);
            c.Effects = Apply(c.Effects, baked);
            RenderLayer layer = Single(tl, 15);
            Check("path: the front of the layer points down on screen", Math.Sign(Corner(layer, 0.5f, 0f).Y - Centre(layer).Y), -1.0);
        }

        // g. Orient, 3D: moving AWAY from the viewer (-Z) turns the front (+X side) into the screen; moving up tips it up
        {
            Timeline tl = new();
            Clip c = AddClip(tl, image, 0, 0, Frames);
            Set3D(c, true);
            NewCamera(tl.EnsureTrackExists(1), 0, Frames);
            var away = SparkyEdit.Paths.MotionPath.Through("away", true, false, [new Vector3(0, 0, 0), new Vector3(0, 0, -40)], SparkyEdit.Paths.PathKnotKind.Corner);
            var baked = Bake(away, new SparkyEdit.Paths.PathAttachOptions { OrientToPath = true }, false);
            c.Effects = Apply(c.Effects, baked);
            RenderLayer layer = Single(tl, 15);
            Check("path 3D: the front moves away from the viewer", Math.Sign(Corner(layer, 0.5f, 0f).Z - Corner(layer, 0f, 0f).Z), -1.0);
            Check("path 3D: position z follows the path", Corner(layer, 0f, 0f).Z, -20.0 * ScenePolicy.PositionZWorldPerUnit);

            Timeline tl2 = new();
            Clip c2 = AddClip(tl2, image, 0, 0, Frames);
            Set3D(c2, true);
            NewCamera(tl2.EnsureTrackExists(1), 0, Frames);
            var up = SparkyEdit.Paths.MotionPath.Through("up", true, false, [new Vector3(0, 0, 0), new Vector3(30, -30, 0)], SparkyEdit.Paths.PathKnotKind.Corner);
            c2.Effects = Apply(c2.Effects, Bake(up, new SparkyEdit.Paths.PathAttachOptions { OrientToPath = true }, false));
            RenderLayer layer2 = Single(tl2, 15);
            Check("path 3D: moving up tips the front up", Math.Sign(Corner(layer2, 0.5f, 0f).Y - Corner(layer2, 0f, 0f).Y), 1.0);
        }
    }

    /// <summary>The Motion Path tool's editor: pixels become Position values, clicks add / insert / move / close, the overlay has something to draw.</summary>
    /// <summary>Interpolation.Smooth (a rounded motion path): straight with two keys, through every key, still when held, no kink, a Linear key is a corner.</summary>
    private static void SmoothKeyChecks()
    {
        static Keyframe K(int frame, double x, Interpolation o = Interpolation.Smooth) => new(frame, new ParamValue(x, x * 2.0), o);

        var two = new KeyframeTrack([K(0, 0), K(30, 100)]);
        Check("smooth: two keys are a straight line", two.Evaluate(15).X, 50.0);

        var three = new KeyframeTrack([K(0, 0), K(30, 100), K(60, 150), K(100, 400)]);
        Check("smooth: passes through a key", three.Evaluate(30).X, 100.0);
        Check("smooth: second axis follows", three.Evaluate(60).Y, 300.0);
        double e = 0.001;
        double left = (three.Evaluate(30.0).X - three.Evaluate(30.0 - e).X) / e;
        double right = (three.Evaluate(30.0 + e).X - three.Evaluate(30.0).X) / e;
        Check("smooth: no kink at a key", Math.Abs(left - right) < 0.01 ? 1.0 : 0.0, 1.0);

        var held = new KeyframeTrack([K(0, 0), K(30, 100), K(60, 100), K(90, 200)]);
        double drift = 0.0;
        for (int f = 30; f <= 60; f++)
            drift = Math.Max(drift, Math.Abs(held.Evaluate(f).X - 100.0));
        Check("smooth: a held pose does not drift", drift, 0.0);

        // A pause (two keys with the same value) stays still even when its keys carry handles set by hand: they used to swing the value out and back,
        // so the path drew a loop there and the object really circled while it was meant to wait
        static Keyframe Bent(int frame, double x) => new(frame, new ParamValue(x, x * 2.0), Interpolation.Smooth, null, new ParamValue(12, 6));
        var heldBent = new KeyframeTrack([K(0, 0), Bent(30, 100), Bent(60, 100), K(90, 200)]);
        double bentDrift = 0.0;
        for (int f = 30; f <= 60; f++)
            bentDrift = Math.Max(bentDrift, Math.Abs(heldBent.Evaluate(f).X - 100.0) + Math.Abs(heldBent.Evaluate(f).Y - 200.0));
        Check("smooth: a held pose with handles does not drift", bentDrift, 0.0);
        Check("smooth: a pause with handles still arrives at its key", heldBent.Evaluate(30).X, 100.0);
        Check("smooth: a pause with handles still leaves for the next key", heldBent.Evaluate(90).X, 200.0);
        Check("smooth: values that differ are not a pause", KeyframeTrack.SameValue(new ParamValue(1, 2), new ParamValue(1, 2.5)) ? 1.0 : 0.0, 0.0);

        // PathRuns: keys that hold the same position are ONE point of the path (the overlays draw it once, the edits move all its keys)
        Keyframe[] pauseKeys = [K(0, 0), K(30, 100), K(60, 100), K(90, 100), K(120, 200)];
        var runs = SparkyEdit.Paths.PathRuns.Of(pauseKeys);
        Check("path runs: a pause of three keys is one point", runs.Count, 3.0);
        Check("path runs: the pause spans its first and its last key", (runs[1].First * 10.0) + runs[1].Last, 13.0);
        Check("path runs: Around finds the same point from its middle key", (SparkyEdit.Paths.PathRuns.Around(pauseKeys, 2).First * 10.0) + SparkyEdit.Paths.PathRuns.Around(pauseKeys, 2).Last, 13.0);
        Check("path runs: every key of a pause is found from one of its frames", SparkyEdit.Paths.PathRuns.FramesAt(pauseKeys, 60).Count, 3.0);
        Check("path runs: a single key is its own point", SparkyEdit.Paths.PathRuns.FramesAt(pauseKeys, 0).Count, 1.0);
        Check("path runs: a frame without a key is itself", SparkyEdit.Paths.PathRuns.FramesAt(pauseKeys, 45)[0], 45.0);
        Check("path runs: no keys, no points", SparkyEdit.Paths.PathRuns.Of([]).Count, 0.0);

        var corner = new KeyframeTrack([K(0, 0), K(30, 100, Interpolation.Linear), K(60, 50), K(100, 200)]);
        double inSpeed = (corner.Evaluate(30.0).X - corner.Evaluate(30.0 - e).X) / e;
        double outSpeed = (corner.Evaluate(30.0 + e).X - corner.Evaluate(30.0).X) / e;
        Check("smooth: a Linear key is a corner", Math.Abs(inSpeed - outSpeed) > 0.5 ? 1.0 : 0.0, 1.0);

        // Bezier handles (the path edit mode): automatic = a third of the way along the chord; a handle set by hand bends the curve and keeps the key where it is
        Check("smooth: automatic handle is a third of the chord", two.HandleAt(0).X, 100.0 / 3.0);
        var bent = new KeyframeTrack([new Keyframe(0, new ParamValue(0, 0), Interpolation.Smooth, null, new ParamValue(0, 60)), K(30, 100)]);
        Check("smooth: a handle bends the curve", bent.Evaluate(15).Y > 10.0 ? 1.0 : 0.0, 1.0);
        Check("smooth: a handle leaves the key where it is", bent.Evaluate(30).X, 100.0);
        var handled = ClipEffects.WithKeyHandle(null, EffectRegistry.Transform.Ref, "position", 0, new ParamValue(1, 2));
        Check("smooth: a handle cannot be set where there is no key", handled == null ? 1.0 : 0.0, 1.0);
    }

    private static void PathEditorChecks()
    {
        static bool Near(Vector3 a, Vector3 b, float tolerance) => Vector3.Distance(a, b) <= tolerance;
        static SparkyEdit.Paths.PathEditor NewEditor() => new() { Canvas = new SparkyEdit.Paths.PathCanvas(0, 0, 1000, 500) };
        static void Click(SparkyEdit.Paths.PathEditor e, float x, float y, bool alt = false)
        {
            e.Press(new Vector2(x, y), 1f, alt);
            e.Release();
        }

        // a. the canvas mapping: the window centre is Position (0, 0), the corners are +-50 percent, and it round trips
        {
            var canvas = new SparkyEdit.Paths.PathCanvas(0, 0, 1000, 500);
            Check("path editor: window centre = Position 0", Near(canvas.FromWindow(new Vector2(500, 250)), Vector3.Zero, 1e-3f) ? 1.0 : 0.0, 1.0);
            Check("path editor: bottom right corner = Position 50 / 50 (Y down)", Near(canvas.FromWindow(new Vector2(1000, 500)), new Vector3(50, 50, 0), 1e-3f) ? 1.0 : 0.0, 1.0);
            var p = new Vector3(-12.5f, 7.25f, 0f);
            Check("path editor: Position -> window -> Position", Near(canvas.FromWindow(canvas.ToWindow(p)), p, 1e-3f) ? 1.0 : 0.0, 1.0);
        }

        // b. clicking on empty space adds knots at the end; the last one is selected
        {
            var e = NewEditor();
            Click(e, 100, 250);
            Click(e, 500, 100);
            Click(e, 900, 250);
            Check("path editor: three clicks = three knots", e.Path.Knots.Count, 3.0);
            Check("path editor: the last knot is selected", e.Selected, 2.0);
            Check("path editor: the first knot is where it was clicked", Near(e.Path.Knots[0].Position, new Vector3(-40, 0, 0), 1e-2f) ? 1.0 : 0.0, 1.0);

            // c. clicking the first knot of an open path closes the loop
            Click(e, 100, 250);
            Check("path editor: click on the first knot closes the loop", e.Path.Closed ? 1.0 : 0.0, 1.0);
            Check("path editor: closing adds no knot", e.Path.Knots.Count, 3.0);

            // d. Alt+click switches a knot to a corner
            Click(e, 500, 100, alt: true);
            Check("path editor: Alt+click makes a corner", e.Path.Knots[1].Kind == SparkyEdit.Paths.PathKnotKind.Corner ? 1.0 : 0.0, 1.0);

            // e. dragging a knot moves it
            e.Press(new Vector2(900, 250), 1f, false);
            e.Drag(new Vector2(800, 300), 1f);
            e.Release();
            Check("path editor: a dragged knot lands under the mouse", Near(e.Path.Knots[2].Position, e.Canvas.FromWindow(new Vector2(800, 300)), 1e-2f) ? 1.0 : 0.0, 1.0);

            // f. Delete removes the selected knot, and a loop of two knots opens again
            e.RemoveSelected();
            Check("path editor: Delete removes the selected knot", e.Path.Knots.Count, 2.0);
            Check("path editor: two knots cannot stay a loop", e.Path.Closed ? 1.0 : 0.0, 0.0);

            // g. the overlay draws something
            var quads = new System.Collections.Generic.List<SparkyEdit.PlaybackPipeline.GpuRendering.OverlayQuad>();
            e.AppendQuads(quads, 1f);
            Check("path editor: the overlay has quads", quads.Count > 0 ? 1.0 : 0.0, 1.0);
        }

        // g2. one key per path point: a key for every knot, first at the first frame, last at the last, strictly increasing, values = the knots
        {
            var corners = new[] { new Vector3(-30, 0, 0), new Vector3(0, -20, 0), new Vector3(30, 0, 0), new Vector3(30, 25, 0) };
            var open = SparkyEdit.Paths.MotionPath.Through("keys", false, false, corners, SparkyEdit.Paths.PathKnotKind.Corner);
            var baked = SparkyEdit.Paths.PathBaker.BakeKnots(open, new SparkyEdit.Paths.PathAttachOptions { KeyPerKnot = true }, 31, AspectW, H, true, default, default);
            Check("path keys: one Position key per knot", baked.Position.Count, 4.0);
            Check("path keys: the first key is on the first frame", baked.Position[0].Frame, 0.0);
            Check("path keys: the last key is on the last frame", baked.Position[3].Frame, 30.0);
            bool increasing = true;
            for (int i = 1; i < baked.Position.Count; i++)
                increasing &= baked.Position[i].Frame > baked.Position[i - 1].Frame;
            Check("path keys: frames strictly increase", increasing ? 1.0 : 0.0, 1.0);
            Check("path keys: key 2 holds knot 2", Near(new Vector3((float)baked.Position[1].Value.X, (float)baked.Position[1].Value.Y, 0f), corners[1], 1e-3f) ? 1.0 : 0.0, 1.0);

            var loop = SparkyEdit.Paths.MotionPath.Through("loop", false, true, corners, SparkyEdit.Paths.PathKnotKind.Corner);
            var bakedLoop = SparkyEdit.Paths.PathBaker.BakeKnots(loop, new SparkyEdit.Paths.PathAttachOptions { KeyPerKnot = true }, 31, AspectW, H, true, default, default);
            Check("path keys: a closed path ends back on its first knot (one more key)", bakedLoop.Position.Count, 5.0);
            Check("path keys: the loop's last key = its first", Near(new Vector3((float)bakedLoop.Position[4].Value.X, (float)bakedLoop.Position[4].Value.Y, 0f), corners[0], 1e-3f) ? 1.0 : 0.0, 1.0);

            var oriented = SparkyEdit.Paths.PathBaker.BakeKnots(open, new SparkyEdit.Paths.PathAttachOptions { KeyPerKnot = true, OrientToPath = true }, 31, AspectW, H, true, default, default);
            Check("path keys: one Rotation key per knot with orient", oriented.Rotation?.Count ?? 0, 4.0);
        }

        // h. clicking on the curve inserts a knot there (between the two, not at the end)
        {
            var e = NewEditor();
            Click(e, 100, 250);
            Click(e, 900, 250);
            Click(e, 500, 251);
            Check("path editor: a click on the curve inserts a knot", e.Path.Knots.Count, 3.0);
            Check("path editor: the inserted knot sits between the two", e.Selected, 1.0);
            Check("path editor: the inserted knot is on the line", Math.Abs(e.Path.Knots[1].Position.X) < 2f ? 1.0 : 0.0, 1.0);
        }

        // i. a handle drag bends the curve and makes the knot a corner with mirrored handles
        {
            var e = NewEditor();
            Click(e, 100, 250);
            Click(e, 500, 250);
            Click(e, 900, 250);
            Click(e, 500, 250); // select the middle knot again
            Vector2 handle = e.Canvas.ToWindow(e.Path.Knots[1].Position + e.Path.Knots[1].HandleOut);
            e.Press(handle, 1f, false);
            e.Drag(handle + new Vector2(0, -80), 1f);
            e.Release();
            Check("path editor: dragging a handle makes the knot a corner", e.Path.Knots[1].Kind == SparkyEdit.Paths.PathKnotKind.Corner ? 1.0 : 0.0, 1.0);
            Check("path editor: the handles are mirrored", Near(e.Path.Knots[1].HandleIn, -e.Path.Knots[1].HandleOut, 1e-3f) ? 1.0 : 0.0, 1.0);
            Check("path editor: the knot itself did not move", Math.Abs(e.Path.Knots[1].Position.X) < 1e-3f ? 1.0 : 0.0, 1.0);
        }
    }

    private static void DecoderOwnerChecks()
    {
        VideoAsset video = new()
        {
            Name = "clip.mp4",
            SourcePath = "clip.mp4",
            Metadata = new VideoMetadata { FilePath = "clip.mp4", FileName = "clip.mp4", Width = 1920, Height = 1080, Duration = TimeSpan.FromSeconds(120) },
        };

        // 1. Two sequential jump cuts of the same video on the same track: different Owner (Clip.Id), same DecoderOwner
        {
            Timeline tl = new();
            Track t = tl.EnsureTrackExists(0);
            Clip a = new() { Type = ClipType.Video, Track = t, Asset = video, Start = 0, Duration = 50, SourceIn = 0, Speed = 1.0 };
            Clip b = new() { Type = ClipType.Video, Track = t, Asset = video, Start = 50, Duration = 50, SourceIn = 200, Speed = 1.0 };
            t.Clips.Add(a);
            t.Clips.Add(b);
            LayerSource sa = LayerSource.From(ClipResolver.Resolve(tl, 10).Layers[0], preferProxy: false);
            LayerSource sb = LayerSource.From(ClipResolver.Resolve(tl, 60).Layers[0], preferProxy: false);
            Check("decoder owner: jump cuts have different clip owners", sa.Owner != sb.Owner ? 1 : 0, 1.0);
            Check("decoder owner: jump cuts on same track share DecoderOwner", sa.DecoderOwner == sb.DecoderOwner ? 1 : 0, 1.0);
        }

        // 2. Two clips of the same video on different tracks: different DecoderOwner
        {
            Timeline tl = new();
            Track t0 = tl.EnsureTrackExists(0);
            Track t1 = tl.EnsureTrackExists(1);
            t0.Clips.Add(new Clip { Type = ClipType.Video, Track = t0, Asset = video, Start = 0, Duration = 100, SourceIn = 0, Speed = 1.0 });
            t1.Clips.Add(new Clip { Type = ClipType.Video, Track = t1, Asset = video, Start = 0, Duration = 100, SourceIn = 0, Speed = 1.0 });
            ResolveResult res = ClipResolver.Resolve(tl, 10);
            LayerSource s0 = LayerSource.From(res.Layers[0], preferProxy: false);
            LayerSource s1 = LayerSource.From(res.Layers[1], preferProxy: false);
            Check("decoder owner: two tracks have different DecoderOwner", s0.DecoderOwner != s1.DecoderOwner ? 1 : 0, 1.0);
        }

        // 3. Between transition overlap on the same track: outgoing and incoming partner get different DecoderOwner
        {
            Timeline tl = new();
            Track t = tl.EnsureTrackExists(0);
            Clip a = new() { Type = ClipType.Video, Track = t, Asset = video, Start = 0, Duration = 100, SourceIn = 0, Speed = 1.0 };
            Clip b = new() { Type = ClipType.Video, Track = t, Asset = video, Start = 100, Duration = 100, SourceIn = 200, Speed = 1.0 };
            t.Clips.Add(a);
            t.Clips.Add(b);
            t.Transitions.Add(new Transition
            {
                Asset = new TransitionAsset { Name = "cross-dissolve", Kind = TransitionKind.CrossDissolve },
                Type = TransitionType.Between,
                ClipLeft = a,
                ClipRight = b,
                LeftDuration = 10,
                RightDuration = 10,
            });
            ResolveResult res = ClipResolver.Resolve(tl, 95);
            LayerSource outSrc = LayerSource.From(res.Layers.First(l => ReferenceEquals(l.Clip, a)), preferProxy: false);
            LayerSource inSrc = LayerSource.From(res.Layers.First(l => ReferenceEquals(l.Clip, b)), preferProxy: false);
            Check("decoder owner: between transition gives distinct DecoderOwner", outSrc.DecoderOwner != inSrc.DecoderOwner ? 1 : 0, 1.0);
        }

        // 4. Two instances of a nested SequenceAsset on different tracks: inner video layers get different DecoderOwner
        {
            Timeline inner = new();
            Track innerTrack = inner.EnsureTrackExists(0);
            innerTrack.Clips.Add(new Clip { Type = ClipType.Video, Track = innerTrack, Asset = video, Start = 0, Duration = 100, SourceIn = 0, Speed = 1.0 });
            SequenceAsset seq = new() { Name = "Seq", Timeline = inner };

            Timeline outer = new();
            Track ot0 = outer.EnsureTrackExists(0);
            Track ot1 = outer.EnsureTrackExists(1);
            ot0.Clips.Add(new Clip { Type = ClipType.Sequence, Track = ot0, Asset = seq, Start = 0, Duration = 100, SourceIn = 0, Speed = 1.0 });
            ot1.Clips.Add(new Clip { Type = ClipType.Sequence, Track = ot1, Asset = seq, Start = 0, Duration = 100, SourceIn = 0, Speed = 1.0 });

            ResolveResult res = ClipResolver.Resolve(outer, 10);
            Check("decoder owner: nested sequence resolves two inner layers", res.Layers.Count, 2.0);
            LayerSource n0 = LayerSource.From(res.Layers[0], preferProxy: false);
            LayerSource n1 = LayerSource.From(res.Layers[1], preferProxy: false);
            Check("decoder owner: two nested instances have different DecoderOwner", n0.DecoderOwner != n1.DecoderOwner ? 1 : 0, 1.0);
        }
    }

    // ---- helpers ----

    private static ImageAsset NewImage(int w, int h) => new()
    {
        Name = "test.png",
        SourcePath = "test.png",
        Metadata = new ImageMetadata { FilePath = "test.png", FileName = "test.png", Width = w, Height = h },
    };

    private static Clip NewCamera(Track track, int start, int duration)
    {
        Clip clip = new() { Type = ClipType.ThreeD, Track = track, Asset = new PrimitiveAsset { Name = "Camera", Shape = PrimitiveShape.Camera }, Start = start, Duration = duration, SourceIn = 0, Speed = 1.0 };
        track.Clips.Add(clip);
        return clip;
    }

    private static void SetPosition(Clip clip, double x, double y, double z)
        => clip.Effects = ClipEffects.WithValue(clip.Effects, EffectRegistry.Transform.Ref, "position", new ParamValue(x, y, z), Components.All, 0, Interpolation.Hold);

    /// <summary>Where a built-in 3D object's centre is (its world matrix, as the renderer gets it).</summary>
    private static Vector3 MeshCentre(RenderLayer layer) => Vector3.Transform(Vector3.Zero, layer.MeshWorld ?? layer.Model);

    private static void Set3D(Clip clip, bool on)
        => clip.Effects = ClipEffects.WithValue(clip.Effects, EffectRegistry.Transform.Ref, RenderMode.ParamKey, ParamValue.Of(on), Components.X, 0, Interpolation.Hold);

    /// <summary>The "spatial" stage the audio plan would make for this sound on a 16:9 root timeline (null = plain 2D sound).</summary>
    private static AudioFxStage? SpeakerStage(Clip sound)
        => AudioFxChain.StagesOf(sound, 0, 1, 30, 16.0 / 9.0)?.Find(static s => s.Mode == AudioFxModes.Spatial);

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

    private static double SliderDefault(TemplateSection section, string key)
    {
        foreach (TemplateControl control in section.Controls)
        {
            if (control.Key == key)
                return control.Default;
        }
        return double.NaN;
    }

    private static void Check(string name, double actual, double expected)
    {
        bool ok = Math.Abs(actual - expected) < 1e-4;
        if (!ok)
            _failures++;
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {name}: {actual:F4}" + (ok ? "" : $" (expected {expected:F4})"));
    }
}
