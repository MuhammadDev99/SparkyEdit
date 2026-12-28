namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using SparkyEdit.AssetPanel;
using SparkyEdit.EffectsPanel;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using SparkyEdit.PlaybackPipeline.FrameScheduling;
using SparkyEdit.TransitionsPanel;

/// <summary>
/// Turns "this timeline at this frame" into a <see cref="RenderScene"/>: every visible layer, its keyframes evaluated at its own local frame,
/// converted to a world matrix and an opacity. Pure maths (no GPU, no decoder, no UI). Same thread rule as ClipResolver.
///
/// Draw order (see <see cref="RenderMode"/>): first the 3D scene (built-in 3D objects and video / image clips switched to 3D), sorted by their distance from
/// the camera, farthest first, WITHOUT looking at the track; then the 2D layers (video / image clips in 2D mode, sequences, ...), flat over everything,
/// in track order (a higher track is on top).
/// </summary>
public static class SceneBuilder
{
    public static RenderScene Build(Timeline timeline, int frame, int canvasWidth = ScenePolicy.DefaultCanvasWidth, int canvasHeight = ScenePolicy.DefaultCanvasHeight, EffectScrubSession? scrub = null, bool useCameraClip = true)
    {
        return Build(ClipResolver.Resolve(timeline, frame), frame, canvasWidth, canvasHeight, scrub, useCameraClip);
    }

    /// <summary>
    /// Same, for a resolve result the caller already has (the preview needs it for decoding too).
    /// <paramref name="scrub"/>: the Effect Controls field being dragged right now. Nothing is written to the clips while it runs, so the scene
    /// substitutes the dragged value (live preview): the viewport follows the mouse, and the model only changes on release.
    /// <paramref name="useCameraClip"/>: the 3D scene is captured by the camera clip on the timeline (see <see cref="ResolveResult.ActiveCamera"/>): the picture is perspective or orthographic as the clip says
    /// (its own field of view) and every 3D layer and light clip is moved by the camera's view. There is NO default camera: without a camera clip nothing captures the scene, so the 3D layers, the sky and
    /// the light's effect are not part of the picture (only 2D layers are, they lie flat over the scene and never see the camera). false = ignore the clip
    /// and build the plain world (the Scene Viewer shows the world with its own free editing camera, and its gizmos edit the world positions).
    /// </summary>
    public static RenderScene Build(ResolveResult resolved, int frame, int canvasWidth = ScenePolicy.DefaultCanvasWidth, int canvasHeight = ScenePolicy.DefaultCanvasHeight, EffectScrubSession? scrub = null, bool useCameraClip = true)
    {
        if (canvasWidth <= 0 || canvasHeight <= 0)
        {
            canvasWidth = ScenePolicy.DefaultCanvasWidth;
            canvasHeight = ScenePolicy.DefaultCanvasHeight;
        }

        // The camera clip on the highest track is THE camera: there is no other. Its picture is perspective unless its Perspective switch is off (then orthographic: still moved and aimed, but depth never changes a size),
        // at the distance its field of view asks for; the layers below are moved by its view instead of the renderer learning a second camera.
        SceneCamera? camera = useCameraClip ? CameraOf(resolved, frame, canvasWidth, canvasHeight, scrub) : null;
        ViewportProjection projection = camera is { Perspective: true } ? ViewportProjection.Perspective : ViewportProjection.Orthographic;

        // No camera clip (and the plain world was not asked for): nothing captures the 3D scene. 3D layers and the sky are left out; 2D layers still lie flat over the (empty) scene.
        bool noCamera = useCameraClip && camera == null;
        double cameraDistance = camera?.Distance ?? SceneProjection.CameraDistance;
        Matrix4x4 view = camera?.View ?? Matrix4x4.Identity;

        var scene = new RenderScene { Frame = frame, CanvasWidth = canvasWidth, CanvasHeight = canvasHeight, Environment = BuildEnvironment(resolved, frame, canvasWidth, canvasHeight, scrub, projection, camera, withSky: !noCamera) };

        // (layer, is it part of the 3D scene, how far from the camera: bigger = farther). Built in timeline order (bottom track first).
        var built = new List<(RenderLayer Layer, bool ThreeD, double Far, bool Ordered)>(resolved.Layers.Count);

        // Resolver order is topmost first; the renderer wants bottom first
        for (int i = resolved.Layers.Count - 1; i >= 0; i--)
        {
            ResolvedLayer layer = resolved.Layers[i];
            IReadOnlyList<ParentClip>? parents = layer.Parents;

            // The canvas this layer sits in: the project's for a clip directly on the timeline, otherwise the resolution of the sequence it is nested in
            (int cw, int ch) = parents is { Count: > 0 } ? SequenceSize(parents[^1].Clip, canvasWidth, canvasHeight) : (canvasWidth, canvasHeight);
            double cWorldW = ScenePolicy.CanvasWorldHeight * cw / ch;
            double cWorldH = ScenePolicy.CanvasWorldHeight;

            // 3D: part of the 3D scene (Z counts, the camera sees it). 2D: a flat layer over the scene: no camera, every Z value ignored (but kept in the clip)
            // (the switch can be keyframed, so it is read at this frame; the viewer's handles read it at the clip's first frame)
            int modeFrame = parents is { Count: > 0 }
                ? Math.Max(0, (int)Math.Floor(ClipResolver.SourceFrameBeyond(parents[^1].Clip, parents[^1].Frame) + 1e-6)) - layer.Clip.Start
                : frame - layer.Clip.Start;
            // A custom world that was handed the application camera already contains the camera's view: it is one flat full-frame picture, never moved by the camera a second time
            // (its Transform placed the world inside the picture, see WorldCameraOf, so it must not move the picture too)
            bool worldView = layer.Custom?.Camera != null;
            bool threeD = !worldView && RenderMode.IsThreeD(layer.Clip, modeFrame);
            if (threeD && noCamera)
                continue;   // a 3D layer needs a camera clip to be captured: without one it is not in the picture
            bool flat = !threeD;
            ViewportProjection layerProjection = threeD ? projection : ViewportProjection.Orthographic;
            bool viewed = threeD && camera != null; // only the 3D scene is seen through the camera clip

            (int sw, int sh) = SourceSize(layer.Asset);
            if (sw <= 0 || sh <= 0)
            {
                sw = cw;
                sh = ch;
            }

            // The clip's own size in world units (inside its own canvas). Text keeps its pixel size (Font Size is in canvas pixels), a picture is fitted into the canvas.
            (double lw, double lh) = layer.Asset is TextAsset
                ? NativePixelWorldSize(sw, sh, ch, cWorldH)
                : LayerWorldSize(sw, sh, cw, ch, cWorldW, cWorldH);

            // A clip inside a nested sequence is positioned by the frame of THAT sequence (its keyframes live there), not by the outer playhead
            int ownFrame = parents is { Count: > 0 }
                ? Math.Max(0, (int)Math.Floor(ClipResolver.SourceFrameBeyond(parents[^1].Clip, parents[^1].Frame) + 1e-6))
                : frame;

            // A built-in 3D object or an imported model is drawn already turned (PrimitiveRasterizer / ModelRasterizer), so its rotation must not turn the flat picture again
            bool baked = layer.Asset is PrimitiveAsset or ModelAsset;
            Vector3 bakedRotation = baked ? BakedRotationOf(layer.Clip, ownFrame - layer.Clip.Start, scrub) : default;

            Matrix4x4 model = worldView
                ? Matrix4x4.CreateScale((float)lw, (float)lh, 1f)
                : ClipMatrix(layer.Clip, ownFrame - layer.Clip.Start, lw, lh, cWorldW, cWorldH, scrub, bakeRotation: baked, flat: flat);

            // The shared transform the clip has (SharedTransformAsset): the group's movement on top of the clip's own, measured in frames of the timeline the clip sits in (ownFrame),
            // so every member moves exactly the same at the same moment. Null (nothing drawn differently) for a clip without one or a group nobody has edited.
            Matrix4x4? shared = worldView ? null : SharedTransformMatrix.At(layer.Clip, ownFrame, cWorldW, cWorldH, flat, model);
            if (shared.HasValue)
                model *= shared.Value;

            // The same object as real geometry (when the renderer has meshes): full rotation, no perspective (the camera is the renderer's)
            // An imported model is stored centred and fitted to a sphere of diameter 1; the matrix scales it back to its original size (its diameter in file units x ScenePolicy.ModelUnitWorld).
            Matrix4x4? meshWorld = layer.Asset is PrimitiveAsset primitive
                ? MeshMatrix(primitive.Shape, layer.Clip, ownFrame - layer.Clip.Start, lw, lh, cWorldW, cWorldH, scrub)
                : layer.Asset is ModelAsset importedModel
                    ? MeshMatrix(PrimitiveShape.Cube, layer.Clip, ownFrame - layer.Clip.Start, lw, lh, cWorldW, cWorldH, scrub, extraScale: SparkyEdit.AssetPanel.ModelImporter.DiameterOf(importedModel) * Math.Max(1e-6, importedModel.SizeMultiplier))
                    : null;

            // A particle clip in the 3D scene: its emitter space (frame heights) -> world, for the GPU cloud
            // (an emitter that draws its particles with a sprite picture is drawn as the flat CPU picture instead, see ParticleSettings.NeedsFlatPicture: it has no particle world)
            Matrix4x4? particleWorld = threeD && layer.Asset is ImageAsset { ParticleJson: { } particleJson } && !ParticleSettings.FromJson(particleJson).NeedsFlatPicture
                ? ParticleMatrix(layer.Clip, ownFrame - layer.Clip.Start, lh, lw, cWorldW, cWorldH, scrub)
                : null;

            // A custom world clip (contract output "geometry") in the 3D scene: its own space (canvas heights, centred, +Y up) -> world. Same placement as a particle emitter: the clip's Transform moves, turns and scales the whole world.
            Matrix4x4? customWorld = threeD && layer.Asset is SparkyEdit.AssetPanel.CustomAsset { Manifest: { ProvidesWorld: true } }
                ? ParticleMatrix(layer.Clip, ownFrame - layer.Clip.Start, lh, lw, cWorldW, cWorldH, scrub)
                : null;

            // The group moves the real geometry of a 3D object, a particle cloud and a custom world the same way it moves the flat picture
            if (shared.HasValue)
            {
                if (meshWorld.HasValue)
                    meshWorld = meshWorld.Value * shared.Value;
                if (particleWorld.HasValue)
                    particleWorld = particleWorld.Value * shared.Value;
                if (customWorld.HasValue)
                    customWorld = customWorld.Value * shared.Value;
            }

            // The same layer without its corner pin: what the viewer's pin handles measure the mouse against (only layers placed directly on the timeline have handles)
            Matrix4x4? frameModel = null;
            if (parents is not { Count: > 0 } && PinHomography(layer.Clip, ownFrame - layer.Clip.Start, lw, lh, scrub) != null)
            {
                Matrix4x4 unpinned = ClipMatrix(layer.Clip, ownFrame - layer.Clip.Start, lw, lh, cWorldW, cWorldH, scrub, applyPin: false, bakeRotation: baked, flat: flat);
                if (shared.HasValue)
                    unpinned *= shared.Value;   // the picture is moved by the group, so the rectangle the pin handles measure against is too
                frameModel = SceneProjection.Apply(viewed ? unpinned * view : unpinned, layerProjection, cameraDistance);
            }

            // The corner pin of a 3D object: its box corners, bent by the renderer (a flat clip's pin is part of its model matrix instead)
            Vector3[]? meshPin = baked ? MeshPinCorners(layer.Clip, ownFrame - layer.Clip.Start, scrub) : null;

            double opacity = ClipOpacity(layer.Clip, ownFrame - layer.Clip.Start, scrub);

            // Inside a transition (see ClipResolver): the picture slides / zooms / fades on top of what its own effects say. Only flat 2D layers play transitions.
            // The viewer's handles (frameModel) stay on the clip's own place: a transition is a passing look, not an edit of the clip.
            if (flat && layer.Phase is { } ownPhase)
                ApplyTransition(ref model, ref opacity, ownPhase, Vector3.Transform(Vector3.Zero, model), cWorldW, shaderOnGpu: true);

            // Material > Unlit: a 3D object (or model) that ignores the lights (a skybox)
            bool unlit = baked && IsUnlit(layer.Clip, ownFrame - layer.Clip.Start, scrub);
            RenderPbrMaterial? pbrMaterial = !unlit && baked ? PbrMaterialOf(layer.Clip) : null;

            // Pose: the bones of a rigged imported model, turned by the Pose effect (keyframes and live drags)
            ModelPose? modelPose = layer.Asset is ModelAsset ? PoseOf(layer.Clip, ownFrame - layer.Clip.Start, scrub) : null;

            // Sequence clips this layer sits in, innermost first. The layer is already in the world units of the sequence's own canvas, so what is
            // left to do is what the sequence clip does as a LAYER of the outer timeline: the sequence canvas is fitted into the outer canvas
            // (a no-op when both have the same resolution), then the clip's own Transform (scale / rotation / position around its anchor) applies.
            // A Mask effect on a sequence clip cuts in the SEQUENCE's frame: it needs where this layer sits in each sequence's canvas (the model just before that sequence's step).
            // Only flat 2D layers, and only when some sequence around the layer carries a Mask (nothing is allocated otherwise).
            (Matrix4x4 LayerToSeq, double SeqWorldW)[]? seqSpace = flat && parents is { Count: > 0 } && AnyClipMask(parents) ? new (Matrix4x4, double)[parents.Count] : null;
            if (parents != null)
            {
                for (int p = parents.Count - 1; p >= 0; p--)
                {
                    ParentClip parent = parents[p];
                    (int iw, int ih) = SequenceSize(parent.Clip, canvasWidth, canvasHeight);   // the sequence's own canvas
                    (int ow, int oh) = p == 0 ? (canvasWidth, canvasHeight) : SequenceSize(parents[p - 1].Clip, canvasWidth, canvasHeight); // the canvas it sits in
                    double outerWorldW = ScenePolicy.CanvasWorldHeight * ow / oh;
                    double outerWorldH = ScenePolicy.CanvasWorldHeight;
                    double innerWorldW = ScenePolicy.CanvasWorldHeight * iw / ih;

                    (double slw, double slh) = LayerWorldSize(iw, ih, ow, oh, outerWorldW, outerWorldH);
                    int local = parent.Frame - parent.Clip.Start;
                    Matrix4x4 step = Matrix4x4.CreateScale((float)(slw / innerWorldW), (float)(slh / ScenePolicy.CanvasWorldHeight), 1f)
                        * ClipTransform(parent.Clip, local, slw, slh, outerWorldW, outerWorldH, scrub, flat: false);   // a sequence clip is always 3D (RenderMode): its Z / X / Y values count even over a 2D clip
                    if (seqSpace != null)
                        seqSpace[p] = (model, innerWorldW);
                    model *= step;
                    if (meshWorld.HasValue)
                        meshWorld = meshWorld.Value * step;
                    if (particleWorld.HasValue)
                        particleWorld = particleWorld.Value * step;
                    if (customWorld.HasValue)
                        customWorld = customWorld.Value * step;
                    opacity *= ClipOpacity(parent.Clip, local, scrub);

                    // The sequence clip is in a transition itself: everything inside it moves and fades together, about the sequence clip's own centre
                    if (flat && parent.Phase is { } parentPhase)
                        ApplyTransition(ref model, ref opacity, parentPhase, Vector3.Transform(Vector3.Zero, step), outerWorldW);
                }
            }

            // The camera clip: the layer is moved into what the renderer's (fixed) camera sees. Done last, so everything above (its own Transform, the sequences it sits in)
            // stays in plain world space. The renderer then divides by W as before.
            if (viewed)
            {
                model *= view;
                if (meshWorld.HasValue)
                    meshWorld = meshWorld.Value * view;
                if (particleWorld.HasValue)
                    particleWorld = particleWorld.Value * view;
                if (customWorld.HasValue)
                    customWorld = customWorld.Value * view;
            }

            // Where the layer's centre is (in the renderer's camera frame): the 3D scene is ordered by its distance from the camera
            Vector3 centre = Vector3.Transform(Vector3.Zero, meshWorld ?? model);
            double far = projection == ViewportProjection.Perspective
                ? Vector3.Distance(centre, new Vector3(0f, 0f, (float)cameraDistance))   // the camera sits on +Z
                : -centre.Z;                                                              // orthographic: a smaller Z (away from the viewer) is farther

            // A 3D text can carry a solid (3D Depth): its pixels -> the layer's unit quad -> world, with the same Z unit as X / Y (one canvas pixel everywhere)
            Matrix4x4? textWorld = threeD && layer.Asset is TextAsset
                ? Matrix4x4.CreateScale(1f / sw, 1f / sh, (float)(lw / sw)) * model
                : null;

            model = SceneProjection.Apply(model, layerProjection, cameraDistance);

            IReadOnlyList<LayerEffect>? shaderEffects = flat
                ? ShaderEffectsOf(layer.Clip, ownFrame - layer.Clip.Start, scrub, layer.Asset as TextAsset, layer.Phase?.Shader != null, layer.SourceSeconds, includeBoundsScale: true)
                : (layer.Asset is ImageAsset or VideoAsset or SequenceAsset or TextAsset ? ShaderEffectsOf(layer.Clip, ownFrame - layer.Clip.Start, scrub, sourceSeconds: layer.SourceSeconds, includeBoundsScale: true)
                    : IsObjectAsset(layer.Asset) ? ObjectEffectsOf(layer.Clip, ownFrame - layer.Clip.Start, scrub) : null); // a quad of the 3D scene (picture, video, text) keeps its effects (a patterned quad stays patterned in 3D); objects and models take only the effects that work on them (Motion Blur: the renderer draws the object alone and runs them on that, see ObjectEffectsOf)

            // Adjustment layers above this layer inside a nested sequence run after the layer's own effects (lowest adjustment track first), before any effects on the sequence clip itself
            if (layer.Adjustments is { Count: > 0 } && (flat || layer.Asset is ImageAsset or VideoAsset or SequenceAsset or TextAsset || IsObjectAsset(layer.Asset)))
                shaderEffects = WithAdjustmentEffects(shaderEffects, layer.Adjustments, IsObjectAsset(layer.Asset), scrub);

            // The effects dropped on a sequence clip run on every layer inside it, after the layer's own (innermost sequence first)
            if (parents is { Count: > 0 } && (flat || layer.Asset is ImageAsset or VideoAsset or SequenceAsset or TextAsset || IsObjectAsset(layer.Asset)))
                shaderEffects = WithSequenceEffects(shaderEffects, parents, IsObjectAsset(layer.Asset), scrub, seqSpace);

            // Motion Blur (and any effect that carries the sparky:motion marker): measure how this layer moves on screen and hand it to the effect, see MotionBlurMotion.
            // Auto Motion Blur (marker sparky:automotion) is the same plus the movement found in the footage's own pictures, see AutoMotionBlur.
            // Only layers that carry such an effect pay for it (and the work sits in its own method, so the usual layer allocates nothing here).
            // The smear may spill out of the picture: its quad is then drawn bigger (PadModel; Model, what the viewer measures, stays the picture's own). Only pictures: not text, not an adjustment layer (it
            // covers the canvas anyway), not a layer inside a shader transition (the transition works in the quad's own uv).
            Matrix4x4? padModel = null;
            if (shaderEffects != null && (MotionBlurMotion.Wants(shaderEffects) || AutoMotionBlur.Wants(shaderEffects) || EffectReach.Wants(shaderEffects)))
            {
                bool canPad = (layer.Asset is ImageAsset or VideoAsset or SequenceAsset or TextAsset) && layer.Phase?.Shader == null; // (a text is drawn through its effect target, see DiligentRenderer.DrawTextLayer)
                (float padX, float padY) = FillMotionBlur(shaderEffects, resolved, layer, parents, ownFrame, lw, lh, cWorldW, cWorldH, canvasWidth, canvasHeight, scrub, baked, flat, viewed, layerProjection, cameraDistance, useCameraClip, (double)sw / sh, canPad);
                if (padX > 0f || padY > 0f)
                    padModel = Matrix4x4.CreateScale(1f + 2f * padX, 1f + 2f * padY, 1f) * model;
            }

            // A 3D object / 3D particles: effects that work relative to the picture's rectangle (Round Corners, Vignette, Crop ...) get the object's on-screen bounding rectangle as their picture
            float objectAspect = 0f;
            float[]? objectCrop = null;
            if (shaderEffects != null && IsObjectAsset(layer.Asset) && meshWorld.HasValue)
                (shaderEffects, objectCrop) = TakeObjectCrop(shaderEffects);   // Crop on a cube / sphere / model cuts its geometry in 3D (see TakeObjectCrop), not its picture
            if (shaderEffects != null && (IsObjectAsset(layer.Asset) || (particleWorld.HasValue && layer.Asset is ImageAsset { ParticleJson: not null }))
                && (meshWorld ?? particleWorld) is { } frameWorld)
                (shaderEffects, objectAspect) = FrameObjectEffects(shaderEffects, SceneProjection.Apply(frameWorld, layerProjection, cameraDistance), canvasWidth, canvasHeight);

            // Stage 10: a video / image clip of the 3D scene with Transform > Depth Mesh on is drawn on a grid pushed out by the footage's depth (DepthMeshSource). Everything else stays the flat quad.
            DepthMeshSettings? depthMesh = threeD && layer.Asset is VideoAsset or ImageAsset { ParticleJson: null } && lw > 0.0 && lh > 0.0
                ? DepthMeshOf(layer.Clip, ownFrame - layer.Clip.Start, lw, lh, scrub)
                : null;

            built.Add((new RenderLayer(layer, model, (float)Math.Clamp(opacity, 0.0, 1.0), 0, sw, sh, frameModel, bakedRotation, layerProjection == ViewportProjection.Perspective, meshWorld, meshPin, Unlit: unlit, PerspectiveDistance: layerProjection == ViewportProjection.Perspective ? cameraDistance : 0.0,
                ShaderEffects: shaderEffects,
                ShaderSeconds: Math.Max(0, ownFrame - layer.Clip.Start) * layer.Clip.Speed / Math.Max(1.0, resolved.Fps), ParticleWorld: particleWorld, PadModel: padModel, BlendMode: layer.Asset is AdjustmentAsset ? 0 : BlendModes.Of(layer.Clip, ownFrame - layer.Clip.Start), TextWorld: textWorld, Pose: modelPose, ObjectAspect: objectAspect, ObjectCrop: objectCrop, DepthMesh: depthMesh, CustomWorld: customWorld, PbrMaterial: pbrMaterial), threeD, Math.Round(far, 5), RenderMode.IsTrackOrdered(layer.Clip, modeFrame)));
        }

        // Clips with the Track Order switch first, in timeline order (a higher track is drawn later): the footage a solved scene's 3D objects are put into. A 3D clip among them keeps its depth test.
        foreach (var item in built.Where(static b => b.Ordered))
            scene.Layers.Add(item.ThreeD ? item.Layer with { Order = scene.Layers.Count, InScene3D = true } : item.Layer with { Order = scene.Layers.Count });

        // 3D scene next, farthest to nearest (OrderBy is stable: two layers at the same distance keep the timeline order). The track plays no part in it.
        foreach (var item in built.Where(static b => b.ThreeD && !b.Ordered).OrderByDescending(static b => b.Far))
            scene.Layers.Add(item.Layer with { Order = scene.Layers.Count, InScene3D = true });

        // Then the 2D layers over it, in timeline order: a higher track is drawn later, so it is on top.
        // Layers with Opacity > Track Matte pull their matte source layer (captured with MatteRole = 1) immediately before themselves.
        var flat2D = built.Where(static b => !b.ThreeD && !b.Ordered).Select(static b => b.Layer).ToList();
        var consumedAsMatte = new HashSet<int>();
        var matteOf = new Dictionary<int, (RenderLayer Matte, int Mode)>(flat2D.Count);
        for (int i = 0; i < flat2D.Count; i++)
        {
            RenderLayer rl = flat2D[i];
            if (rl.Source.Asset is AdjustmentAsset)
                continue;
            Clip clip = rl.Source.Clip;
            int localF = Math.Max(0, (int)Math.Floor(rl.Source.SourceSeconds * Math.Max(1.0, resolved.Fps)));
            int matteMode = (int)Math.Round(Param(clip, new EffectRef(EffectRegistry.Opacity.Id), "trackMatte", localF, scrub).X);
            if (matteMode <= 0 || matteMode > 4)
                continue;
            int matteClipId = (int)Math.Round(Param(clip, new EffectRef(EffectRegistry.Opacity.Id), "matteClip", localF, scrub).X);
            if (matteClipId <= 0)
                continue;
            RenderLayer? matteLayer = null;
            for (int j = 0; j < flat2D.Count; j++)
            {
                if (j == i) continue;
                if (flat2D[j].Source.Clip.Id == matteClipId)
                {
                    matteLayer = flat2D[j];
                    consumedAsMatte.Add(j);
                    break;
                }
            }
            if (matteLayer != null)
                matteOf[i] = (matteLayer, matteMode);
            else
                matteOf[i] = (rl, matteMode); // no matte clip at this frame: composite against empty matte
        }
        for (int i = 0; i < flat2D.Count; i++)
        {
            if (consumedAsMatte.Contains(i))
                continue;
            RenderLayer rl = flat2D[i];
            if (matteOf.TryGetValue(i, out var m))
            {
                if (!ReferenceEquals(m.Matte, rl))
                    scene.Layers.Add(m.Matte with { Order = scene.Layers.Count, MatteRole = 1, MatteMode = 0 });
                scene.Layers.Add(rl with { Order = scene.Layers.Count, MatteRole = -1, MatteMode = m.Mode });
            }
            else
            {
                scene.Layers.Add(rl with { Order = scene.Layers.Count });
            }
        }

        return scene;
    }

    /// <summary>
    /// Crop on a built-in 3D object or imported model is a cut of the OBJECT, not of its picture: the part of its box (the object's own width and height, +Y up, turning with the object) that the percentages name
    /// is clipped away by the renderer (SR_SetLastDrawCrop), so it has no pixels and writes no depth: what is behind the cut shows through, with a correct depth of field, and the cut sits at the same place of the
    /// body however the camera moves. Takes every Crop that is switched on, has no mask and does not Zoom (Zoom stretches the picture, which only a picture effect can do) out of the chain and returns what it cuts
    /// (the largest cut of each side when there are several). The feather has no meaning for a cut geometry: the edge is hard. An empty chain comes back as null.
    /// </summary>
    private static (IReadOnlyList<LayerEffect>? Effects, float[]? Crop) TakeObjectCrop(IReadOnlyList<LayerEffect> effects)
    {
        List<LayerEffect>? rest = null;
        float[]? crop = null;
        for (int i = 0; i < effects.Count; i++)
        {
            LayerEffect fx = effects[i];
            bool isCrop = string.Equals(fx.Def.Id, "crop", StringComparison.Ordinal) && fx.Mask == null && fx.Values.Length >= 6 && !(fx.Values[5] > 0.5f);
            if (!isCrop)
            {
                rest?.Add(fx);
                continue;
            }
            if (rest == null)
            {
                rest = new List<LayerEffect>(effects.Count);
                for (int k = 0; k < i; k++)
                    rest.Add(effects[k]);
            }
            crop ??= new float[4];
            for (int k = 0; k < 4; k++)
            {
                float v = fx.Values[k] / 100f;
                if (float.IsFinite(v))
                    crop[k] = Math.Max(crop[k], Math.Clamp(v, 0f, 1f));
            }
        }
        if (rest == null)
            return (effects, null);
        return (rest.Count > 0 ? rest : null, crop);
    }

    /// <summary>
    /// Puts every run of consecutive frame-marked effects (<see cref="ShaderEffectDefinition.FrameMarker"/>) between an ObjectFrame and an ObjectUnframe pass, so the run sees the object's on-screen bounding
    /// rectangle (the projected box of its mesh; an imported model's box is its fitted cube) as its picture. The rectangle is TURNED with the object: its sides run along the screen direction of the object's own axes
    /// (so a rolled object gets rounded corners that roll with it), not along the canvas' axes. <paramref name="projected"/> = unit mesh -> world with the camera view and the perspective fold applied.
    /// Returns the new chain and, when EVERY effect of it works in that rectangle, the rectangle's aspect (so circles stay round); otherwise 0 (the canvas' aspect). Unchanged when no effect carries the marker,
    /// the box cannot be projected at all. The rectangle is the object's own width and height (the box's centre plane), whatever part of it is on the canvas; with a corner behind the camera the plane is cut at the camera's near plane.
    /// </summary>
    private static (IReadOnlyList<LayerEffect> Effects, float Aspect) FrameObjectEffects(IReadOnlyList<LayerEffect> effects, Matrix4x4 projected, int canvasWidth, int canvasHeight)
    {
        bool any = false, all = effects.Count > 0;
        for (int i = 0; i < effects.Count; i++)
        {
            if (effects[i].Def.UsesObjectFrame)
                any = true;
            else
                all = false;
        }
        if (!any || canvasWidth <= 0 || canvasHeight <= 0)
            return (effects, 0f);

        // The corners of the object's box on the canvas (the box's CENTRE PLANE, z = 0: the object's own width and height, not the depth of the box, which in perspective would move the rectangle's edges relative to the body), in picture heights from the canvas' middle (x right, y DOWN: the picture's own direction)
        double halfH = ScenePolicy.CanvasWorldHeight / 2.0, halfW = halfH * canvasWidth / canvasHeight;
        double canvasAspect = (double)canvasWidth / canvasHeight;
        var boxClip = new Vector4[8];
        bool allFront = true;
        for (int c = 0; c < 8; c++)
        {
            Vector4 p = Vector4.Transform(new Vector4((c & 1) == 0 ? -0.5f : 0.5f, (c & 2) == 0 ? -0.5f : 0.5f, 0f, 1f), projected);
            if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.W))
                return (effects, 0f);
            if (!(p.W > 1e-6f))
                allFront = false;
            boxClip[c] = p;
        }
        (double X, double Y) ToPicture(Vector4 p)
        {
            double u = p.X / p.W / (2.0 * halfW) + 0.5, v = 0.5 - p.Y / p.W / (2.0 * halfH);
            return ((u - 0.5) * canvasAspect, v - 0.5);
        }

        var points = new List<(double X, double Y)>(24); // what the rectangle has to hold
        double theta = 0.0;                              // the rectangle's turn
        if (allFront)
        {
            var corner = new (double X, double Y)[8];
            for (int c = 0; c < 8; c++)
            {
                corner[c] = ToPicture(boxClip[c]);
                points.Add(corner[c]);
            }

            // The object's direction on the screen: where its own X and Y axes point. A rectangle looks the same turned by 90 degrees, so the angle is taken modulo 90 (4 x the angle as a vector,
            // weighted by the edge's length: an axis pointing at the camera has no say, and the two axes agree smoothly instead of jumping between them).
            double sumC = 0.0, sumS = 0.0;
            for (int axis = 0; axis < 2; axis++)
            {
                double ex = 0.0, ey = 0.0;
                int bit = axis == 0 ? 1 : 2;
                for (int c = 0; c < 8; c++)
                {
                    if ((c & bit) != 0)
                        continue;
                    ex += corner[c | bit].X - corner[c].X;
                    ey += corner[c | bit].Y - corner[c].Y;
                }
                double len = Math.Sqrt(ex * ex + ey * ey);
                double a4 = 4.0 * Math.Atan2(ey, ex);
                sumC += len * Math.Cos(a4);
                sumS += len * Math.Sin(a4);
            }
            theta = sumC * sumC + sumS * sumS > 1e-12 ? Math.Atan2(sumS, sumC) / 4.0 : 0.0;
        }
        else
        {
            // A corner is behind the camera (the camera is passing the object): the box is cut at the camera's near plane and the rectangle holds what is left, so the rectangle changes
            // smoothly as the object comes close instead of the effect suddenly working on the whole canvas. Not turned: the object's axes have no clear direction on the screen any more.
            const float nearW = 1e-3f;
            for (int c = 0; c < 8; c++)
            {
                if (boxClip[c].W > nearW)
                    points.Add(ToPicture(boxClip[c]));
                for (int bit = 1; bit <= 4; bit <<= 1)
                {
                    if ((c & bit) != 0)
                        continue;
                    Vector4 a = boxClip[c], b = boxClip[c | bit];
                    if ((a.W > nearW) == (b.W > nearW))
                        continue;
                    float t = (nearW - a.W) / (b.W - a.W);
                    Vector4 m = Vector4.Lerp(a, b, t);
                    if (float.IsFinite(m.X) && float.IsFinite(m.Y))
                        points.Add(ToPicture(m));
                }
            }
            if (points.Count == 0)
                return (effects, 0f);
        }
        double ux = Math.Cos(theta), uy = Math.Sin(theta);   // the rectangle's own axes on the canvas
        double vx = -uy, vy = ux;

        double s0 = double.MaxValue, s1 = double.MinValue, t0 = double.MaxValue, t1 = double.MinValue;
        foreach (var q in points)
        {
            double s = q.X * ux + q.Y * uy, t = q.X * vx + q.Y * vy;
            s0 = Math.Min(s0, s); s1 = Math.Max(s1, s); t0 = Math.Min(t0, t); t1 = Math.Max(t1, t);
        }
        // The rectangle belongs to the OBJECT, not to the canvas: it is the same part of the body whatever is on screen, so a Crop at 30% from the top cuts at the same place of the body however close
        // the camera is or however much of the object has left the canvas. Only an absurd size (the camera inside the object) is kept to a limit.
        const double maxHalf = 64.0;
        s0 = Math.Max(s0, -maxHalf); s1 = Math.Min(s1, maxHalf); t0 = Math.Max(t0, -maxHalf); t1 = Math.Min(t1, maxHalf);
        double halfU = (s1 - s0) / 2.0, halfV = (t1 - t0) / 2.0;
        if (!(halfU >= 0.001) || !(halfV >= 0.001))
            return (effects, 0f);
        double midU = (s0 + s1) / 2.0, midV = (t0 + t1) / 2.0;
        double centreX = ux * midU + vx * midV, centreY = uy * midU + vy * midV;

        // floats: 0, 1 = the rectangle's centre, 2, 3 = its half width / height (picture heights), 4 = its turn (radians), 5 = the canvas' aspect (the passes cannot read it from e.aspect: that is the rectangle's)
        float[] Rect(ShaderEffectDefinition def)
        {
            float[] v = new float[ShaderEffectDefinition.MaxFloats];
            v[0] = (float)centreX; v[1] = (float)centreY; v[2] = (float)halfU; v[3] = (float)halfV; v[4] = (float)theta; v[5] = (float)canvasAspect;
            return v;
        }

        var list = new List<LayerEffect>(effects.Count + 4);
        bool inRun = false;
        for (int i = 0; i < effects.Count; i++)
        {
            bool framed = effects[i].Def.UsesObjectFrame;
            if (framed && !inRun)
                list.Add(new LayerEffect(EffectLibrary.ObjectFrame, Rect(EffectLibrary.ObjectFrame)));
            else if (!framed && inRun)
                list.Add(new LayerEffect(EffectLibrary.ObjectUnframe, Rect(EffectLibrary.ObjectUnframe)));
            inRun = framed;
            // Round Corners in a frame run rounds the object's own outline, not the rectangle (float 7 = 1, see roundcorners.hlsl)
            if (framed && string.Equals(effects[i].Def.Id, "roundcorners", StringComparison.Ordinal))
            {
                float[] outline = (float[])effects[i].Values.Clone();
                outline[7] = 1f;
                outline[8] = (float)(1.0 / (2.0 * halfV * canvasHeight));   // one canvas pixel in the framed picture's heights
                list.Add(effects[i] with { Values = outline });
            }
            else
                list.Add(effects[i]);
        }
        if (inRun)
            list.Add(new LayerEffect(EffectLibrary.ObjectUnframe, Rect(EffectLibrary.ObjectUnframe)));
        if (list.Count > ShaderEffectDefinition.MaxChain)
            return (effects, 0f);
        return (list, all ? (float)(halfU / halfV) : 0f);
    }

    /// <summary>
    /// Gives the effects of a layer that want its movement (Motion Blur) what MotionBlurMotion measures: the layer's FINAL model matrix (the one the renderer gets) at the frame before and after this one.
    /// The matrix is rebuilt the way Build does it: the clip's own Transform (keys, tracking, physics ...), the sequences it sits in, the camera clip's view
    /// for a layer of the 3D scene, then the perspective fold. A sequence the layer sits in is held at its current frame (its own movement is not part of the blur).
    /// Returns the room the smear needs around the picture (see MotionBlurMotion.PadOf): the caller draws the quad that much bigger.
    /// An ADJUSTMENT layer has no picture of its own: its "movement" is that of the canvas plane seen by the camera clip, so a camera move blurs everything below it (a layer without a camera clip does not move: no blur).
    /// </summary>
    private static (float X, float Y) FillMotionBlur(IReadOnlyList<LayerEffect> effects, ResolveResult resolved, ResolvedLayer layer, IReadOnlyList<ParentClip>? parents, int ownFrame,
        double lw, double lh, double cWorldW, double cWorldH, int canvasWidth, int canvasHeight, EffectScrubSession? scrub, bool baked, bool flat, bool viewed,
        ViewportProjection layerProjection, double cameraDistance, bool useCameraClip, double aspect, bool canPad)
    {
        bool mbAdjustment = layer.Asset is AdjustmentAsset;
        bool mbObject = IsObjectAsset(layer.Asset);   // a cube / sphere / model: its movement is measured ON THE CANVAS (the effect runs on a canvas sized picture of the object alone)
        bool mbParticle = !flat && layer.Asset is ImageAsset { ParticleJson: { } mbParticleJson } && !ParticleSettings.FromJson(mbParticleJson).NeedsFlatPicture; // a 3D particle cloud is isolated the same way (DiligentRenderer), so it is measured on the canvas too

        Matrix4x4 MbModelAt(int mbFrame)
        {
            SceneCamera? mbCamera = (viewed || mbAdjustment) && useCameraClip ? CameraOf(resolved, mbFrame, canvasWidth, canvasHeight, scrub) : null;
            Matrix4x4 mbView = mbCamera?.View ?? Matrix4x4.Identity;
            double mbDistance = mbCamera?.Distance ?? cameraDistance;

            if (mbAdjustment)
            {
                ViewportProjection mbProjection = (mbCamera is { } mbSeen && mbSeen.Perspective) ? ViewportProjection.Perspective : ViewportProjection.Orthographic;
                return SceneProjection.Apply(Matrix4x4.CreateScale((float)cWorldW, (float)cWorldH, 1f) * mbView, mbProjection, mbDistance);
            }

            Matrix4x4 mbModel = mbObject
                ? ObjectMeshAt(layer, mbFrame - layer.Clip.Start, lw, lh, cWorldW, cWorldH, scrub)
                : mbParticle
                    ? ParticleMatrix(layer.Clip, mbFrame - layer.Clip.Start, lh, lw, cWorldW, cWorldH, scrub)
                    : ClipMatrix(layer.Clip, mbFrame - layer.Clip.Start, lw, lh, cWorldW, cWorldH, scrub, bakeRotation: baked, flat: flat);
            if (SharedTransformMatrix.At(layer.Clip, mbFrame, cWorldW, cWorldH, flat, mbModel) is { } mbShared)
                mbModel *= mbShared;   // the group's movement blurs the member too
            if (parents != null)
            {
                for (int mbP = parents.Count - 1; mbP >= 0; mbP--)
                {
                    ParentClip mbParent = parents[mbP];
                    (int mbIw, int mbIh) = SequenceSize(mbParent.Clip, canvasWidth, canvasHeight);
                    (int mbOw, int mbOh) = mbP == 0 ? (canvasWidth, canvasHeight) : SequenceSize(parents[mbP - 1].Clip, canvasWidth, canvasHeight);
                    double mbOuterW = ScenePolicy.CanvasWorldHeight * mbOw / mbOh;
                    double mbOuterH = ScenePolicy.CanvasWorldHeight;
                    double mbInnerW = ScenePolicy.CanvasWorldHeight * mbIw / mbIh;

                    (double mbSlw, double mbSlh) = LayerWorldSize(mbIw, mbIh, mbOw, mbOh, mbOuterW, mbOuterH);
                    int mbLocal = mbParent.Frame - mbParent.Clip.Start;
                    mbModel *= Matrix4x4.CreateScale((float)(mbSlw / mbInnerW), (float)(mbSlh / ScenePolicy.CanvasWorldHeight), 1f)
                        * ClipTransform(mbParent.Clip, mbLocal, mbSlw, mbSlh, mbOuterW, mbOuterH, scrub, flat: false);   // same rule as the layer's own build above
                }
            }
            if (viewed)
                mbModel *= mbView;
            return SceneProjection.Apply(mbModel, layerProjection, mbDistance);
        }

        // A 3D object has no picture of its own: its "picture" is the canvas, so the aspect is the canvas' and there is no room to add (the whole canvas is room)
        MotionBlurMotion.MotionMeasure? measure = null;
        if (mbObject || mbParticle)
        {
            aspect = (double)canvasWidth / canvasHeight;
            canPad = false;
            double canvasAspect = aspect;
            measure = (prev, now, next, result) => MotionBlurMotion.MeasureObject(MbModelAt, prev, now, next, canvasAspect, result);
        }

        (float X, float Y) room = MotionBlurMotion.Wants(effects)
            ? MotionBlurMotion.Fill(effects, ownFrame, layer.Clip.Start, layer.Clip.End - 1, MbModelAt, aspect, canPad, measure)
            : (0f, 0f);
        if (AutoMotionBlur.Wants(effects))
            room = AutoMotionBlur.Fill(effects, mbAdjustment ? null : FootageOf(layer, resolved.Fps), ownFrame, layer.Clip.Start, layer.Clip.End - 1, MbModelAt, aspect, canPad, room, measure);
        if (EffectReach.Wants(effects) || room != (0f, 0f))
            room = EffectReach.Fill(effects, aspect, canPad, room); // Glow and friends: room from their own reach; everything that uses room gets the merged one
        return room;
    }

    /// <summary>
    /// The video file behind a layer, for Auto Motion Blur's footage lookup: which source frame is shown now and how fast the clip runs through the file (speed, frame rates, direction).
    /// Null for anything that is not a video (a picture has no movement of its own).
    /// </summary>
    private static AutoMotionBlur.Footage? FootageOf(ResolvedLayer layer, double timelineFps)
    {
        if (layer.Asset is not VideoAsset video)
            return null;
        string path = LayerSource.OriginalPathOf(video, layer.Clip, layer.Phase?.Shader != null);
        double fileFps = video.Metadata?.FrameRate ?? 0.0;
        if (!(fileFps > 0.0))
            fileFps = video.VideoProxyMetadata?.FrameRate ?? 0.0;
        if (string.IsNullOrEmpty(path) || !(fileFps > 0.0) || !double.IsFinite(fileFps))
            return null;
        if (!(timelineFps > 0.0))
            timelineFps = 30.0;

        Clip clip = layer.Clip;
        double speed = clip.Speed > 0.0 ? clip.Speed : 1.0;
        double perFrame = speed * fileFps / timelineFps * (clip.IsReversed ? -1.0 : 1.0);
        int frame = (int)Math.Floor(layer.SourceSeconds * fileFps + 1e-6);

        // The frames of the file this clip plays (measured in the background around the playhead); a GIF loops, so its range is not known
        int lo = -1, hi = -1;
        if (!GifMedia.IsGif(video))
        {
            double a = clip.SourceIn / timelineFps * fileFps;
            double b = (clip.SourceIn + Math.Max(0, clip.Duration - 1) * speed) / timelineFps * fileFps;
            lo = Math.Max(0, (int)Math.Floor(Math.Min(a, b)));
            hi = Math.Max(lo, (int)Math.Floor(Math.Max(a, b)) + 1);
        }
        return new AutoMotionBlur.Footage(path, LayerSource.ProxyPathOf(video), fileFps, frame, perFrame, lo, hi);
    }

    /// <summary>
    /// The camera and the lights of the frame. Without a light clip it is the default environment (one key light + ambient); with Sun / Light clips on the
    /// timeline their lights REPLACE the default key light (see <see cref="ScenePolicy.SunIntensity"/>). Lights are not layers: nothing is drawn for them.
    /// </summary>
    private static SceneEnvironment BuildEnvironment(ResolveResult resolved, int frame, int canvasWidth, int canvasHeight, EffectScrubSession? scrub, ViewportProjection projection, SceneCamera? camera, bool withSky = true)
    {
        // The Sky clip (backdrop, weather and, unless it is told not to, the light of the sun / moon and the ambient level). It is part of the 3D scene: no camera, no sky.
        SceneSky? sky = withSky ? SkyOf(resolved, frame, canvasWidth, canvasHeight, scrub, projection, camera) : null;
        SceneSky? skyLight = sky is { Settings.LightScene: true } ? sky : null;

        // No light clip: the sky's light, or the default key light. The default stays where it is relative to the SCREEN (a headlight), so a moving camera does not swing the default lighting around
        if (resolved.Lights.Count == 0)
        {
            if (skyLight == null)
                return SceneEnvironment.Default(projection) with { Camera = camera, Sky = sky };
            return new SceneEnvironment(projection, skyLight.Ambient, SkyLights(skyLight, camera), camera, sky);
        }

        var lights = new List<SceneLight>(Math.Min(resolved.Lights.Count, ScenePolicy.MaxLights));

        // Resolver order is topmost first: the bottom track's light comes first, so the lights the renderer can keep (8) are stable
        for (int i = resolved.Lights.Count - 1; i >= 0 && lights.Count < ScenePolicy.MaxLights; i--)
        {
            ResolvedLayer source = resolved.Lights[i];
            Clip clip = source.Clip;
            IReadOnlyList<ParentClip>? parents = source.Parents;

            // The canvas and the frame this clip is evaluated in (a clip inside a nested sequence: that sequence's own)
            (int cw, int ch) = parents is { Count: > 0 } ? SequenceSize(parents[^1].Clip, canvasWidth, canvasHeight) : (canvasWidth, canvasHeight);
            double cWorldW = ScenePolicy.CanvasWorldHeight * cw / Math.Max(1, ch);
            double cWorldH = ScenePolicy.CanvasWorldHeight;
            int ownFrame = parents is { Count: > 0 }
                ? Math.Max(0, (int)Math.Floor(ClipResolver.SourceFrameBeyond(parents[^1].Clip, parents[^1].Frame) + 1e-6))
                : frame;
            int local = ownFrame - clip.Start;

            float strength = (float)ClipOpacity(clip, local, scrub);
            bool sun = clip.Asset is PrimitiveAsset { Shape: PrimitiveShape.Sun };

            // The Light effect: colour, intensity (times the Opacity above) and whether this light may cast shadows. Switched off = the defaults.
            LightLook look = LightLookOf(clip, local, scrub);
            strength *= look.Intensity;

            // A light clip lives in the world: like every 3D layer it is moved into what the camera clip sees (a Sun is only turned, a bulb is moved too). Range stays as it is.
            Vector3 vector = sun ? SunDirection(clip, local, scrub) : BulbPosition(clip, local, cWorldW, cWorldH, scrub);
            if (camera is { } seen)
                vector = sun ? Vector3.Normalize(seen.DirectionToView(vector)) : seen.ToView(vector);

            if (sun)
                lights.Add(new SceneLight(SceneLightType.Directional, vector, look.Color, strength * (float)ScenePolicy.SunIntensity, 0f, look.CastShadow));
            else
                lights.Add(new SceneLight(SceneLightType.Point, vector, look.Color, strength * (float)ScenePolicy.PointLightIntensity, BulbRange(clip, local, scrub), look.CastShadow));
        }

        // The sky's own light goes first, unless the user put a Sun on the timeline: a Sun clip always wins. Bulbs (Light clips) add to the sky.
        bool anySun = false;
        foreach (ResolvedLayer l in resolved.Lights)
            anySun |= l.Clip.Asset is PrimitiveAsset { Shape: PrimitiveShape.Sun };
        if (skyLight != null && !anySun)
            lights.InsertRange(0, SkyLights(skyLight, camera).Take(Math.Max(0, ScenePolicy.MaxLights - lights.Count)));

        return new SceneEnvironment(projection, skyLight?.Ambient ?? new Vector3(SceneSettings.Ambient), lights, camera, sky);
    }

    /// <summary>The sky's directional light (sun or moon) as the renderer wants it: turned into what the camera clip sees, like a Sun clip's. Empty when the sky is too dark to light anything.</summary>
    private static List<SceneLight> SkyLights(SceneSky sky, SceneCamera? camera)
    {
        var result = new List<SceneLight>(1);
        if (sky.Light is { } l)
        {
            Vector3 v = camera is { } seen ? Vector3.Normalize(seen.DirectionToView(l.Vector)) : l.Vector;
            result.Add(l with { Vector = v });
        }
        return result;
    }

    /// <summary>
    /// The sky of the Sky clip on the highest track at <paramref name="frame"/> (null without one, or with its Sky effect switched off): the effect's values baked into colours, sun / moon and weather,
    /// and the world rays of this camera's picture so the renderer can paint every pixel's sky. The clip's Rotation Y turns the compass.
    /// </summary>
    public static SceneSky? SkyOf(ResolveResult resolved, int frame, int canvasWidth, int canvasHeight, EffectScrubSession? scrub, ViewportProjection projection, SceneCamera? camera)
    {
        if (resolved.ActiveSky is not { } source)
            return null;

        Clip clip = source.Clip;
        EffectRef fx = EffectRegistry.Sky.Ref;
        if (!ClipEffects.IsEnabled(ClipTemplates.EffectiveEffects(clip), fx))
            return null;

        int local = Math.Max(0, frame - clip.Start);
        double P(string key) => Param(clip, fx, key, local, scrub).X;
        ParamValue fogLinear = Param(clip, fx, "fogColor", local, scrub);

        static float Display(double linear)
        {
            double c = Math.Clamp(linear, 0.0, 1.0);
            return (float)(c <= 0.0031308 ? c * 12.92 : (1.055 * Math.Pow(c, 1.0 / 2.4)) - 0.055);
        }

        var settings = new SkySettings(
            TimeOfDay: P("timeOfDay"), Latitude: P("latitude"), SunTilt: P("sunTilt"), Haze: P("haze"),
            CloudCoverage: P("cloudCoverage"), CloudDensity: P("cloudDensity"), CloudSpeed: P("cloudSpeed"),
            Stars: P("stars"), Moon: P("moon") != 0.0, MoonPhase: P("moonPhase"),
            FogDensity: P("fogDensity"), FogAuto: P("fogAuto") != 0.0, FogColor: new Vector3(Display(fogLinear.X), Display(fogLinear.Y), Display(fogLinear.Z)),
            Rain: P("rain"), Snow: P("snow"), Wind: P("wind"), Lightning: P("lightning"),
            LightScene: P("lightScene") != 0.0, LightIntensity: P("lightIntensity"), Exposure: P("exposure"));

        double seconds = local / Math.Max(1.0, resolved.Fps);
        SceneSky sky = SceneSky.Bake(settings, seconds);

        // The compass: the clip's Rotation Y turns where the sun rises
        EffectRef transform = EffectRegistry.Transform.Ref;
        if (ClipEffects.IsEnabled(ClipTemplates.EffectiveEffects(clip), transform))
            sky = sky.Turned((float)Param(clip, transform, "rotation", local, scrub).Y);

        // The rays of the picture: the pinhole of the camera through every pixel of the canvas (orthographic: the default distance, so the sky is still a sky)
        double aspect = (double)Math.Max(1, canvasWidth) / Math.Max(1, canvasHeight);
        double halfH = ScenePolicy.CanvasWorldHeight / 2.0, halfW = halfH * aspect;
        double distance = camera?.Distance ?? SceneProjection.CameraDistance;
        double cameraDistance = projection == ViewportProjection.Perspective ? distance : 0.0;
        Matrix4x4? viewToWorld = null;
        if (camera is { } seen && Matrix4x4.Invert(seen.View, out Matrix4x4 inverse))
            viewToWorld = inverse;
        return sky.WithView(viewToWorld, halfW, halfH, distance, cameraDistance);
    }

    /// <summary>
    /// The camera clip that frames the scene at <paramref name="frame"/> (the one on the HIGHEST track, see <see cref="ResolveResult.ActiveCamera"/>) with its keyframes
    /// evaluated at that frame, or null when the timeline has none. <paramref name="scrub"/> substitutes a value being dragged in the Effect Controls like everywhere else.
    /// </summary>
    public static SceneCamera? CameraOf(ResolveResult resolved, int frame, int canvasWidth, int canvasHeight, EffectScrubSession? scrub = null)
    {
        if (resolved.ActiveCamera is not { } source)
            return SparkyEdit.Tracking.CameraLinks.CameraOf(resolved, frame, canvasWidth, canvasHeight, scrub);   // no camera clip: a solved camera track dropped on a 3D object frames the scene

        double cWorldW = ScenePolicy.CanvasWorldHeight * canvasWidth / Math.Max(1, canvasHeight);
        return CameraPose(source.Clip, frame - source.Clip.Start, cWorldW, ScenePolicy.CanvasWorldHeight, scrub);
    }

    /// <summary>
    /// The application camera as a custom world (contract input "camera") has to see it: the camera of <see cref="CameraOf"/> with the world clip's own Transform undone, so the
    /// clip's Position / Rotation / Scale place the world in the scene and the Camera clip is the only camera. Null when there is no camera or the Transform cannot be undone
    /// (a Scale of 0): the world then keeps its own view. Unit: canvas heights. The picture the world renders is <paramref name="pictureW"/> x <paramref name="pictureH"/>.
    /// </summary>
    public static CustomCameraPose? WorldCameraOf(ResolveResult resolved, Clip worldClip, Asset asset, int frame, int canvasWidth, int canvasHeight, int pictureW, int pictureH)
    {
        if (canvasWidth <= 0 || canvasHeight <= 0 || pictureW <= 0 || pictureH <= 0)
            return null;
        if (CameraOf(resolved, frame, canvasWidth, canvasHeight) is not { } camera || !Matrix4x4.Invert(camera.View, out Matrix4x4 viewToScene))
            return null;

        // The camera as the renderer has it (on +Z at its distance, looking down -Z), carried back into the scene by the inverse of the view
        Vector3 position = Vector3.Transform(new Vector3(0f, 0f, (float)camera.Distance), viewToScene);
        Vector3 forward = Vector3.TransformNormal(new Vector3(0f, 0f, -1f), viewToScene);
        Vector3 up = Vector3.TransformNormal(new Vector3(0f, 1f, 0f), viewToScene);

        return WorldCameraAt(worldClip, asset, frame, canvasWidth, canvasHeight, position, forward, up, camera.FovDegrees, camera.Perspective, (double)pictureW / pictureH);
    }

    /// <summary>
    /// A camera that stands at <paramref name="position"/> looking along <paramref name="forward"/> (scene units, as the renderer's world has them), as the world clip sees it:
    /// the clip's own Transform undone, in canvas heights. <see cref="WorldCameraOf"/> uses it for the Camera clip; the Scene Viewer uses it for its own free camera.
    /// </summary>
    public static CustomCameraPose? WorldCameraAt(Clip worldClip, Asset asset, int frame, int canvasWidth, int canvasHeight, Vector3 position, Vector3 forward, Vector3 up, double fovDegrees, bool perspective, double aspect)
    {
        // Into the clip's own space: undo the clip's Transform (its place in the scene). Z counts here even for a 2D clip, the world is a place, not a picture.
        double cWorldW = ScenePolicy.CanvasWorldHeight * canvasWidth / canvasHeight, cWorldH = ScenePolicy.CanvasWorldHeight;
        (int sw, int sh) = SourceSize(asset);
        if (sw <= 0 || sh <= 0) { sw = canvasWidth; sh = canvasHeight; }
        (double lw, double lh) = LayerWorldSize(sw, sh, canvasWidth, canvasHeight, cWorldW, cWorldH);
        Matrix4x4 place = ClipTransform(worldClip, Math.Max(0, frame - worldClip.Start), lw, lh, cWorldW, cWorldH, null, applyPin: false, bakeRotation: false, flat: false);
        if (!Matrix4x4.Invert(place, out Matrix4x4 sceneToClip))
            return null;

        position = Vector3.Transform(position, sceneToClip) / (float)ScenePolicy.CanvasWorldHeight;
        forward = Vector3.TransformNormal(forward, sceneToClip);
        up = Vector3.TransformNormal(up, sceneToClip);
        if (forward.LengthSquared() < 1e-12f || up.LengthSquared() < 1e-12f)
            return null;
        forward = Vector3.Normalize(forward);
        up = Vector3.Normalize(up);

        return new CustomCameraPose(
            [Math.Round(position.X, 6), Math.Round(position.Y, 6), Math.Round(position.Z, 6)],
            [Math.Round(forward.X, 6), Math.Round(forward.Y, 6), Math.Round(forward.Z, 6)],
            [Math.Round(up.X, 6), Math.Round(up.Y, 6), Math.Round(up.Z, 6)],
            Math.Round(fovDegrees, 4), perspective, aspect);
    }

    /// <summary>
    /// The camera of one camera clip at <paramref name="localFrame"/> (frame - clip.Start). The camera object sits at the default camera's place (on +Z at the distance of its field
    /// of view, so the canvas exactly fills the picture) moved by the clip's Position, turned by its Rotation (see <see cref="ScenePolicy.CameraYawPansRight"/>). The
    /// returned View is the inverse of that: the world as the renderer's fixed camera has to see it. Position 0, Rotation 0 gives the identity (nothing moves).
    /// </summary>
    public static SceneCamera CameraPose(Clip clip, int localFrame, double canvasWorldW, double canvasWorldH, EffectScrubSession? scrub = null)
    {
        EffectRef transform = EffectRegistry.Transform.Ref;
        EffectRef lens = EffectRegistry.Camera.Ref;

        ParamValue position = default, rotation = default;
        if (ClipEffects.IsEnabled(ClipTemplates.EffectiveEffects(clip), transform))
        {
            position = Param(clip, transform, "position", localFrame, scrub);
            rotation = Param(clip, transform, "rotation", localFrame, scrub);
        }

        double fov = ClipEffects.IsEnabled(ClipTemplates.EffectiveEffects(clip), lens)
            ? Param(clip, lens, "fov", localFrame, scrub).X
            : EffectRegistry.Camera.FindParam("fov")!.Default.X;
        fov = double.IsFinite(fov) ? Math.Clamp(fov, SceneProjection.MinFieldOfViewDegrees, SceneProjection.MaxFieldOfViewDegrees) : SceneProjection.DefaultFieldOfViewDegrees;
        bool perspective = !ClipEffects.IsEnabled(ClipTemplates.EffectiveEffects(clip), lens) || Math.Round(Param(clip, lens, "projection", localFrame, scrub).X) < 1.0; // 0 = Perspective, 1 = Orthographic

        // Depth of field: Focus Distance is in metres, the renderer wants world units
        SceneDepthOfField dof = default;
        if (ClipEffects.IsEnabled(ClipTemplates.EffectiveEffects(clip), lens) && Param(clip, lens, "dof", localFrame, scrub).AsBool)
        {
            double focus = Param(clip, lens, "focusDistance", localFrame, scrub).X;
            double amount = Param(clip, lens, "blurAmount", localFrame, scrub).X;
            dof = new SceneDepthOfField(true, double.IsFinite(focus) ? Math.Max(focus, 0.0) * ScenePolicy.ModelUnitWorld : 0.0, double.IsFinite(amount) ? Math.Clamp(amount, 0.0, 100.0) : 0.0);
        }

        return CameraPoseFrom(position, rotation, fov, perspective, canvasWorldW, canvasWorldH, dof);
    }

    /// <summary>
    /// The camera of the Position / Rotation / field of view values of a camera (the second half of <see cref="CameraPose"/>, also used for a solved camera that is not a clip: see <c>SparkyEdit.Tracking.CameraLinks</c>).
    /// <paramref name="fov"/> is clamped to what the Camera clip allows.
    /// </summary>
    public static SceneCamera CameraPoseFrom(ParamValue position, ParamValue rotation, double fov, bool perspective, double canvasWorldW, double canvasWorldH, SceneDepthOfField dof = default)
    {
        fov = double.IsFinite(fov) ? Math.Clamp(fov, SceneProjection.MinFieldOfViewDegrees, SceneProjection.MaxFieldOfViewDegrees) : SceneProjection.DefaultFieldOfViewDegrees;
        double distance = SceneProjection.DistanceFor(fov);

        // Where the camera is: Position like any layer's (X / Y percent of the canvas, Y down), Z in units; an offset from the default camera on +Z
        double px = position.X * ScenePolicy.PositionPercentOfCanvas / 100.0 * canvasWorldW;
        double py = position.Y * ScenePolicy.PositionPercentOfCanvas / 100.0 * canvasWorldH * (ScenePolicy.PositionYPointsDown ? -1.0 : 1.0);
        double pz = position.Z * ScenePolicy.PositionZWorldPerUnit;

        // How it is aimed. The camera looks down -Z; a camera object turned by +angle about an axis looks the opposite way of a layer turned by it, hence the signs
        double rz = ToRad(rotation.Z) * (ScenePolicy.RotationZClockwise ? -1.0 : 1.0);
        double rx = ToRad(rotation.X) * (ScenePolicy.CameraPitchTiltsDown ? -1.0 : 1.0);
        double ry = ToRad(rotation.Y) * (ScenePolicy.CameraYawPansRight ? -1.0 : 1.0);

        // Camera -> world (row vectors, "ZXY": roll first, then tilt, then pan; turn about the camera's own centre, then move it)
        Matrix4x4 cameraToWorld = Matrix4x4.CreateRotationZ((float)rz)
            * Matrix4x4.CreateRotationX((float)rx)
            * Matrix4x4.CreateRotationY((float)ry)
            * Matrix4x4.CreateTranslation((float)px, (float)py, (float)(distance + pz));

        // World -> camera, then the camera is put back on the renderer's own spot (+Z at the same distance, looking down -Z). A turn and a move always invert.
        if (!Matrix4x4.Invert(cameraToWorld, out Matrix4x4 worldToCamera))
            worldToCamera = Matrix4x4.CreateTranslation(0f, 0f, (float)-distance);

        return new SceneCamera(worldToCamera * Matrix4x4.CreateTranslation(0f, 0f, (float)distance), distance, fov, perspective, dof);
    }

    /// <summary>The Material effect's "Unlit" switch of a clip (false when the effect is switched off or the clip has none).</summary>
    public static bool IsUnlit(Clip clip, int localFrame, EffectScrubSession? scrub = null)
    {
        EffectRef material = EffectRegistry.Material.Ref;
        if (!EffectRegistry.Material.AppliesToClip(clip) || !ClipEffects.IsEnabled(clip.Effects, material))
            return false;
        return Param(clip, material, "unlit", localFrame, scrub).AsBool;
    }

    /// <summary>Hash of the clip's assigned PBR material (id + version) so viewers redraw live whenever a material property or map changes.</summary>
    public static int PbrMaterialSignature(Clip clip)
    {
        EffectRef material = EffectRegistry.Material.Ref;
        if (!EffectRegistry.Material.AppliesToClip(clip) || !ClipEffects.IsEnabled(clip.Effects, material))
            return 0;
        int id = (int)Math.Round(ClipEffects.Get(clip.Effects, material, "materialAsset", 0).X);
        if (id <= 0 || global::SparkyEdit.AssetPanel.Core.Instance.FindById(id) is not MaterialAsset mat)
            return 0;
        return HashCode.Combine(mat.Id, mat.Version);
    }

    /// <summary>Resolves the assigned PBR <see cref="MaterialAsset"/> for a 3D clip, or null if none is assigned or the Material effect is disabled.</summary>
    public static RenderPbrMaterial? PbrMaterialOf(Clip clip)
    {
        EffectRef material = EffectRegistry.Material.Ref;
        if (!EffectRegistry.Material.AppliesToClip(clip) || !ClipEffects.IsEnabled(clip.Effects, material))
            return null;
        int id = (int)Math.Round(ClipEffects.Get(clip.Effects, material, "materialAsset", 0).X);
        if (id <= 0 || global::SparkyEdit.AssetPanel.Core.Instance.FindById(id) is not MaterialAsset mat)
            return null;
        (float br, float bg, float bb) = SrgbToLinear(mat.BaseColor);
        (float er, float eg, float eb) = SrgbToLinear(mat.EmissiveColor);
        float eStr = (float)Math.Max(0.0, mat.EmissiveStrength);
        return new RenderPbrMaterial(
            br, bg, bb,
            (float)Math.Clamp(mat.Metallic, 0.0, 1.0),
            (float)Math.Clamp(mat.Roughness, 0.04, 1.0),
            (float)Math.Clamp(mat.Opacity, 0.0, 1.0),
            (float)Math.Clamp(mat.NormalStrength, 0.0, 2.0),
            (float)Math.Clamp(mat.AoStrength, 0.0, 1.0),
            er * eStr, eg * eStr, eb * eStr,
            (float)Math.Clamp(mat.UvTiling, 0.05, 100.0),
            mat.AlbedoMapPath,
            mat.MetallicMapPath,
            mat.RoughnessMapPath,
            mat.OpacityMapPath,
            mat.NormalMapPath,
            mat.AoMapPath,
            mat.EmissiveMapPath,
            mat.Version);
    }

    private static (float r, float g, float b) SrgbToLinear(uint argb)
    {
        static float Chan(byte c)
        {
            float s = c / 255f;
            return s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);
        }
        return (Chan((byte)((argb >> 16) & 0xFF)), Chan((byte)((argb >> 8) & 0xFF)), Chan((byte)(argb & 0xFF)));
    }

    /// <summary>
    /// The pose of an imported rigged model clip at <paramref name="localFrame"/>: the Rotation of every bone of the Pose effect (a drag in progress included, see <paramref name="scrub"/>).
    /// Null when the clip is not a rigged model, the effect is switched off, or no bone is turned (the rest pose: the renderer then draws the model as uploaded).
    /// </summary>
    public static ModelPose? PoseOf(Clip clip, int localFrame, EffectScrubSession? scrub = null)
    {
        EffectRef pose = EffectRegistry.Pose.Ref;
        ModelSkeleton? skeleton = EffectRegistry.SkeletonOf(clip);
        if (skeleton == null || !EffectRegistry.Pose.AppliesToClip(clip) || !ClipEffects.IsEnabled(clip.Effects, pose))
            return null;

        int count = skeleton.PosableCount;
        Vector3[] euler = new Vector3[count];
        bool any = false;
        for (int i = 0; i < count; i++)
        {
            ParamValue v = Param(clip, pose, EffectRegistry.PoseKey(i), localFrame, scrub);
            euler[i] = new Vector3((float)v.X, (float)v.Y, (float)v.Z);
            any |= euler[i] != Vector3.Zero;
        }
        return any ? new ModelPose(euler) : null;
    }

    /// <summary>What the Light effect says about a Sun / Light clip at one frame.</summary>
    public readonly record struct LightLook(Vector3 Color, float Intensity, bool CastShadow);

    /// <summary>
    /// The colour (as the renderer wants it: what is seen on screen, 0..1), the intensity factor (1 = 100%) and the shadow switch of a Sun / Light clip at <paramref name="localFrame"/>.
    /// The effect stores linear light, the renderer lights in display space, so a picked colour looks like the colour that was picked.
    /// </summary>
    public static LightLook LightLookOf(Clip clip, int localFrame, EffectScrubSession? scrub = null)
    {
        EffectRef light = EffectRegistry.Light.Ref;
        ParamValue color = Param(clip, light, "color", localFrame, scrub);
        ParamValue hue = Param(clip, light, "hue", localFrame, scrub);
        ParamValue intensity = Param(clip, light, "intensity", localFrame, scrub);
        ParamValue shadows = Param(clip, light, "castShadows", localFrame, scrub);
        if (!ClipEffects.IsEnabled(clip.Effects, light))
        {
            color = EffectRegistry.Light.FindParam("color")!.Default;
            hue = default;
            intensity = EffectRegistry.Light.FindParam("intensity")!.Default;
            shadows = EffectRegistry.Light.FindParam("castShadows")!.Default;
        }

        static float Display(double linear)
        {
            double c = Math.Clamp(linear, 0.0, 1.0);
            return (float)(c <= 0.0031308 ? c * 12.92 : (1.055 * Math.Pow(c, 1.0 / 2.4)) - 0.055);
        }

        Vector3 shown = ShiftHue(new Vector3(Display(color.X), Display(color.Y), Display(color.Z)), hue.X);
        return new LightLook(shown, (float)Math.Max(0.0, intensity.X / 100.0), shadows.AsBool);
    }

    /// <summary>Turns the hue of an RGB colour (0..1) by <paramref name="degrees"/> round the colour wheel, keeping its saturation and brightness. Grey has no hue and stays as it is.</summary>
    private static Vector3 ShiftHue(Vector3 c, double degrees)
    {
        if (Math.Abs(degrees) < 1e-9)
            return c;

        float max = Math.Max(c.X, Math.Max(c.Y, c.Z));
        float min = Math.Min(c.X, Math.Min(c.Y, c.Z));
        float delta = max - min;
        if (delta < 1e-6f)
            return c;

        float h;
        if (max == c.X)
            h = ((c.Y - c.Z) / delta) % 6f;
        else if (max == c.Y)
            h = ((c.Z - c.X) / delta) + 2f;
        else
            h = ((c.X - c.Y) / delta) + 4f;
        h *= 60f;
        h = (float)((((h + degrees) % 360.0) + 360.0) % 360.0);

        float chroma = delta; // value * saturation
        float hp = h / 60f;
        float x = chroma * (1f - Math.Abs((hp % 2f) - 1f));
        float m = max - chroma;
        (float r, float g, float b) = hp switch
        {
            < 1f => (chroma, x, 0f),
            < 2f => (x, chroma, 0f),
            < 3f => (0f, chroma, x),
            < 4f => (0f, x, chroma),
            < 5f => (x, 0f, chroma),
            _ => (chroma, 0f, x),
        };
        return new Vector3(r + m, g + m, b + m);
    }

    /// <summary>
    /// The direction TOWARD the light of a Sun clip: the default key light's direction turned by the clip's Rotation (same Euler order as every other clip).
    /// The Position of a Sun does not matter for the light (parallel rays); the Scene Viewer only uses it to place the Sun's icon.
    /// </summary>
    public static Vector3 SunDirection(Clip clip, int localFrame, EffectScrubSession? scrub = null)
    {
        EffectRef transform = EffectRegistry.Transform.Ref;
        Vector3 toLight = SceneEnvironment.DefaultKeyLight.Vector;
        if (!ClipEffects.IsEnabled(ClipTemplates.EffectiveEffects(clip), transform))
            return toLight;

        ParamValue rotation = Param(clip, transform, "rotation", localFrame, scrub);
        double rz = ToRad(rotation.Z) * (ScenePolicy.RotationZClockwise ? -1.0 : 1.0);
        Matrix4x4 turn = Matrix4x4.CreateRotationZ((float)rz)
            * Matrix4x4.CreateRotationX((float)ToRad(rotation.X))
            * Matrix4x4.CreateRotationY((float)ToRad(rotation.Y));
        Vector3 turned = Vector3.TransformNormal(toLight, turn);
        return turned.LengthSquared() > 1e-8f ? Vector3.Normalize(turned) : toLight;
    }

    /// <summary>
    /// Where a Light clip's bulb is: its Position (X / Y in percent of the canvas, Z in units), moved <see cref="ScenePolicy.PointLightOffsetZ"/> toward the viewer so a
    /// Light at Position 0 shines on the canvas. Anchor, Scale and Rotation do not move it, so the Scene Viewer's gizmo stands exactly on the bulb.
    /// </summary>
    public static Vector3 BulbPosition(Clip clip, int localFrame, double canvasWorldW, double canvasWorldH, EffectScrubSession? scrub = null)
    {
        EffectRef transform = EffectRegistry.Transform.Ref;
        ParamValue p = ClipEffects.IsEnabled(clip.Effects, transform) ? Param(clip, transform, "position", localFrame, scrub) : default;
        return new Vector3(
            (float)(p.X * ScenePolicy.PositionPercentOfCanvas / 100.0 * canvasWorldW),
            (float)(p.Y * ScenePolicy.PositionPercentOfCanvas / 100.0 * canvasWorldH * (ScenePolicy.PositionYPointsDown ? -1.0 : 1.0)),
            (float)(p.Z * ScenePolicy.PositionZWorldPerUnit + ScenePolicy.PointLightOffsetZ));
    }

    /// <summary>How far a Light clip's bulb reaches (world units): the Light effect's Range (default <see cref="ScenePolicy.PointLightRange"/>) times the clip's Scale X.</summary>
    public static float BulbRange(Clip clip, int localFrame, EffectScrubSession? scrub = null)
    {
        EffectRef transform = EffectRegistry.Transform.Ref;
        EffectRef light = EffectRegistry.Light.Ref;
        double reach = ClipEffects.IsEnabled(clip.Effects, light) ? Param(clip, light, "range", localFrame, scrub).X : ScenePolicy.PointLightRange;
        if (ClipEffects.IsEnabled(ClipTemplates.EffectiveEffects(clip), transform))
            reach *= Param(clip, transform, "scale", localFrame, scrub).X / 100.0;
        return (float)Math.Max(0.05, reach);
    }

    /// <summary>
    /// The matrix for a clip at <paramref name="localFrame"/> (frame - clip.Start). Layer size is in world units. Order, row-vector convention:
    /// unit quad -> layer size -> move anchor to origin -> scale -> rotate -> move to position. Scale and rotation therefore pivot around the anchor,
    /// and Position is where the anchor lands.
    /// </summary>
    public static Matrix4x4 ClipMatrix(Clip clip, int localFrame, double layerWorldW, double layerWorldH, double canvasWorldW, double canvasWorldH, EffectScrubSession? scrub = null, bool applyPin = true, bool bakeRotation = false, bool flat = false)
    {
        return Matrix4x4.CreateScale((float)layerWorldW, (float)layerWorldH, 1f)
            * ClipTransform(clip, localFrame, layerWorldW, layerWorldH, canvasWorldW, canvasWorldH, scrub, applyPin, bakeRotation, flat);
    }

    /// <summary>
    /// The world matrix of a built-in 3D object: the unit mesh (cube edge 1 / sphere diameter 1) sized to <see cref="ScenePolicy.PrimitiveCubeFill"/> /
    /// <see cref="ScenePolicy.PrimitiveSphereFill"/> of its layer, then the clip's whole Transform (anchor, scale incl. Z, rotation X / Y / Z, position incl. Z).
    /// No corner pin (a 3D clip has depth pins) and no perspective: that is the camera's job.
    /// </summary>
    public static Matrix4x4 MeshMatrix(PrimitiveShape shape, Clip clip, int localFrame, double layerWorldW, double layerWorldH, double canvasWorldW, double canvasWorldH, EffectScrubSession? scrub = null, double extraScale = 1.0)
    {
        double fill = shape == PrimitiveShape.Sphere ? ScenePolicy.PrimitiveSphereFill : ScenePolicy.PrimitiveCubeFill;
        float size = (float)(Math.Min(layerWorldW, layerWorldH) * fill * extraScale);
        return Matrix4x4.CreateScale(size)
            * ClipTransform(clip, localFrame, layerWorldW, layerWorldH, canvasWorldW, canvasWorldH, scrub, applyPin: false, bakeRotation: false);
    }

    /// <summary>
    /// The world matrix of a 3D particle emitter: its local space (1 unit = one frame height, centred, +Y up) scaled to the layer's height, then the clip's whole Transform
    /// (anchor, scale incl. Z, rotation X / Y / Z, position incl. Z). No corner pin and no perspective (the camera's job), like <see cref="MeshMatrix"/>.
    /// </summary>
    public static Matrix4x4 ParticleMatrix(Clip clip, int localFrame, double layerWorldH, double layerWorldW, double canvasWorldW, double canvasWorldH, EffectScrubSession? scrub = null)
        => Matrix4x4.CreateScale((float)layerWorldH)
            * ClipTransform(clip, localFrame, layerWorldW, layerWorldH, canvasWorldW, canvasWorldH, scrub, applyPin: false, bakeRotation: false);

    /// <summary>
    /// Only the clip's own Transform (anchor -> scale -> rotate -> position), WITHOUT the step that sizes a unit quad to the layer. That is the part
    /// a sequence clip applies to the layers inside it: they already have a world size, so the sequence must not size them again.
    /// <paramref name="layerWorldW"/> / H are the sequence clip's layer size, needed because the anchor is a percentage of it.
    /// <paramref name="flat"/>: a 2D layer. The Z of position, anchor and scale and the X / Y rotation are ignored (they stay stored in the clip), so the layer is a flat picture in the canvas plane.
    /// </summary>
    /// <summary>
    /// Builds a guide-only <see cref="RenderLayer"/> for a <see cref="ClipType.Template"/> clip so the viewer can show its
    /// transform quad and interactive gizmo when selected, even though templates never render pixels.
    /// </summary>
    public static RenderLayer TemplateGuideLayer(Clip clip, RenderScene scene, EffectScrubSession? scrub = null)
    {
        int cw = Math.Max(1, scene.CanvasWidth);
        int ch = Math.Max(1, scene.CanvasHeight);
        double cWorldH = ScenePolicy.CanvasWorldHeight;
        double cWorldW = cWorldH * cw / ch;
        int localFrame = Math.Clamp(scene.Frame - clip.Start, 0, Math.Max(0, clip.Duration - 1));
        (double lw, double lh) = LayerWorldSize(cw, ch, cw, ch, cWorldW, cWorldH);

        Matrix4x4 scale = Matrix4x4.CreateScale((float)lw, (float)lh, 1f);
        Matrix4x4 model = scale * ClipTransform(clip, localFrame, lw, lh, cWorldW, cWorldH, scrub, applyPin: true, bakeRotation: false, flat: true);
        Matrix4x4 frameModel = scale * ClipTransform(clip, localFrame, lw, lh, cWorldW, cWorldH, scrub, applyPin: false, bakeRotation: false, flat: true);
        return new RenderLayer(new ResolvedLayer(clip, clip.Asset!, 0.0, null, null), model, 1f, 0, cw, ch, FrameModel: frameModel);
    }

    /// <summary>
    /// Builds a guide-only <see cref="RenderLayer"/> for a selected 2D clip that is not under the playhead,
    /// so the viewer can still show its bounding box and interactive gizmo for moving, scaling, or rotating.
    /// </summary>
    public static RenderLayer GuideLayer(Clip clip, RenderScene scene, EffectScrubSession? scrub = null)
    {
        int cw = Math.Max(1, scene.CanvasWidth);
        int ch = Math.Max(1, scene.CanvasHeight);
        double cWorldH = ScenePolicy.CanvasWorldHeight;
        double cWorldW = cWorldH * cw / ch;
        int localFrame = Math.Clamp(scene.Frame - clip.Start, 0, Math.Max(0, clip.Duration - 1));
        (int sw, int sh) = SourceSize(clip.Asset);
        if (sw <= 0 || sh <= 0)
        {
            sw = cw;
            sh = ch;
        }
        (double lw, double lh) = clip.Asset is TextAsset
            ? NativePixelWorldSize(sw, sh, ch, cWorldH)
            : LayerWorldSize(sw, sh, cw, ch, cWorldW, cWorldH);

        Matrix4x4 model = ClipMatrix(clip, localFrame, lw, lh, cWorldW, cWorldH, scrub, applyPin: true, bakeRotation: false, flat: true);
        Matrix4x4? shared = SharedTransformMatrix.At(clip, scene.Frame, cWorldW, cWorldH, flat: true, model);
        if (shared.HasValue)
            model *= shared.Value;

        Matrix4x4 frameModel = ClipMatrix(clip, localFrame, lw, lh, cWorldW, cWorldH, scrub, applyPin: false, bakeRotation: false, flat: true);
        if (shared.HasValue)
            frameModel *= shared.Value;

        return new RenderLayer(new ResolvedLayer(clip, clip.Asset!, 0.0, null, null), model, 1f, 0, sw, sh, FrameModel: frameModel);
    }

    public static Matrix4x4 ClipTransform(Clip clip, int localFrame, double layerWorldW, double layerWorldH, double canvasWorldW, double canvasWorldH, EffectScrubSession? scrub = null, bool applyPin = true, bool bakeRotation = false, bool flat = false)
    {
        ClipEffects? fx = ClipTemplates.EffectiveEffects(clip, clip.Start + localFrame);
        EffectRef transform = EffectRegistry.Transform.Ref;

        if (!ClipEffects.IsEnabled(fx, transform))
            return Matrix4x4.Identity;

        ParamValue position = Param(clip, transform, "position", localFrame, scrub);
        ParamValue rotation = Param(clip, transform, "rotation", localFrame, scrub);
        ParamValue scale = Param(clip, transform, "scale", localFrame, scrub);
        ParamValue anchor = Param(clip, transform, "anchor", localFrame, scrub);

        double sx = scale.X / 100.0, sy = scale.Y / 100.0, sz = flat ? 1.0 : scale.Z / 100.0;
        // Anchor: percent of the layer, Y follows the same up / down rule as position
        double ax = anchor.X * ScenePolicy.AnchorPercentOfLayer / 100.0 * layerWorldW;
        double ay = anchor.Y * ScenePolicy.AnchorPercentOfLayer / 100.0 * layerWorldH * (ScenePolicy.PositionYPointsDown ? -1.0 : 1.0);
        double az = flat ? 0.0 : anchor.Z * ScenePolicy.PositionZWorldPerUnit;

        // Rotation (degrees). Positive Z = clockwise on screen when the convention says so; in a Y-up world clockwise is a NEGATIVE angle about +Z
        double rz = bakeRotation ? 0.0 : ToRad(rotation.Z) * (ScenePolicy.RotationZClockwise ? -1.0 : 1.0);
        double rx = bakeRotation || flat ? 0.0 : ToRad(rotation.X);
        double ry = bakeRotation || flat ? 0.0 : ToRad(rotation.Y);

        double px = position.X * ScenePolicy.PositionPercentOfCanvas / 100.0 * canvasWorldW;
        double py = position.Y * ScenePolicy.PositionPercentOfCanvas / 100.0 * canvasWorldH * (ScenePolicy.PositionYPointsDown ? -1.0 : 1.0);
        double pz = flat ? 0.0 : position.Z * ScenePolicy.PositionZWorldPerUnit;

        // The corner pin warps the layer's rectangle first (in the layer's own space); anchor, scale, rotation and position then move the pinned picture
        Matrix4x4 pin = applyPin ? PinMatrix(clip, localFrame, layerWorldW, layerWorldH, scrub) : Matrix4x4.Identity;

        // "ZXY": Z first, then X, then Y (row vectors apply left to right)
        return pin
            * Matrix4x4.CreateTranslation((float)-ax, (float)-ay, (float)-az)
            * Matrix4x4.CreateScale((float)sx, (float)sy, (float)sz)
            * Matrix4x4.CreateRotationZ((float)rz)
            * Matrix4x4.CreateRotationX((float)rx)
            * Matrix4x4.CreateRotationY((float)ry)
            * Matrix4x4.CreateTranslation((float)px, (float)py, (float)pz);
    }

    /// <summary>
    /// The corner pin of a FLAT clip as a homography of its layer rectangle (layer space: centred, <paramref name="layerWorldW"/> x <paramref name="layerWorldH"/>, Y up),
    /// or null when nothing is pinned (every point at its default), the clip has depth (no mesh renderer draws those yet), the Transform is off or the
    /// four points do not make a quad that can be drawn (folded over / collapsed: the picture is then drawn unpinned instead of vanishing).
    /// The 4 points are relative to the layer's box: 0..1 across (X) and down (Y), in the order top left, top right, bottom right, bottom left.
    /// </summary>
    public static Homography? PinHomography(Clip clip, int localFrame, double layerWorldW, double layerWorldH, EffectScrubSession? scrub = null)
    {
        if (CornerPin.HasDepth(clip.Type) || layerWorldW <= 0.0 || layerWorldH <= 0.0)
            return null;

        EffectRef transform = EffectRegistry.Transform.Ref;
        if (!ClipEffects.IsEnabled(ClipTemplates.EffectiveEffects(clip), transform))
            return null;

        IReadOnlyList<string> keys = CornerPin.FlatKeys;
        var points = new ParamValue[4];
        for (int i = 0; i < 4; i++)
            points[i] = Param(clip, transform, keys[i], localFrame, scrub);
        if (CornerPin.IsDefault(false, points))
            return null;

        // Box (0..1, Y down) -> layer space (centred, Y up)
        Vector2 P(ParamValue v) => new((float)((v.X - 0.5) * layerWorldW), (float)((0.5 - v.Y) * layerWorldH));
        Homography? squareToPin = Homography.SquareToQuad(P(points[0]), P(points[1]), P(points[2]), P(points[3]));
        if (squareToPin == null)
            return null;

        // Layer space -> the box's unit square, then the unit square -> the pinned quad
        var layerToSquare = new Homography(1.0 / layerWorldW, 0, 0.5, 0, -1.0 / layerWorldH, 0.5, 0, 0, 1);
        return squareToPin.Value.Then(layerToSquare);
    }

    /// <summary>
    /// The corner pin of an element WITH depth (a built-in 3D object): the 8 corners of its box where the 8 pin points put them, in the mesh's own space
    /// (the unit box, -0.5..0.5 on every axis, Y up, +Z toward the viewer). The pin points are relative to the box: X 0..1 left to right, Y 0..1 top to bottom,
    /// Z 0..1 back to front. Null when nothing is pinned (every point at its default) or the Transform is off.
    /// Order: front face top left, top right, bottom right, bottom left, then the back face the same way (see <see cref="CornerPin"/>).
    /// </summary>
    public static Vector3[]? MeshPinCorners(Clip clip, int localFrame, EffectScrubSession? scrub = null)
    {
        if (!CornerPin.HasDepth(clip.Type))
            return null;

        EffectRef transform = EffectRegistry.Transform.Ref;
        if (!ClipEffects.IsEnabled(ClipTemplates.EffectiveEffects(clip), transform))
            return null;

        IReadOnlyList<string> keys = CornerPin.DepthKeys;
        var points = new ParamValue[keys.Count];
        for (int i = 0; i < points.Length; i++)
            points[i] = Param(clip, transform, keys[i], localFrame, scrub);
        if (CornerPin.IsDefault(true, points))
            return null;

        var corners = new Vector3[points.Length];
        for (int i = 0; i < points.Length; i++)
            corners[i] = new Vector3((float)(points[i].X - 0.5), (float)(0.5 - points[i].Y), (float)(points[i].Z - 0.5));
        return corners;
    }

    /// <summary>The Rotation (degrees) of a clip whose rotation is drawn into its picture. Zero when the Transform is off.</summary>
    private static Vector3 BakedRotationOf(Clip clip, int localFrame, EffectScrubSession? scrub)
    {
        EffectRef transform = EffectRegistry.Transform.Ref;
        if (!ClipEffects.IsEnabled(ClipTemplates.EffectiveEffects(clip), transform))
            return default;

        ParamValue r = Param(clip, transform, "rotation", localFrame, scrub);
        return new Vector3((float)r.X, (float)r.Y, (float)r.Z);
    }

    /// <summary>
    /// Stage 10: the Depth Mesh numbers of a clip at this frame (the Transform's <c>depthMesh</c> parameters), or null when the switch is off (the default), the Transform is off, or SPARKYEDIT_FX_DEPTHMESH is off.
    /// <paramref name="scrub"/> (an Effect Controls value being dragged) asks for the half resolution grid. Strength is a part of the picture's height: z = Strength x layer height x (depth - Focus).
    /// </summary>
    public static DepthMeshSettings? DepthMeshOf(Clip clip, int localFrame, double layerWorldW, double layerWorldH, EffectScrubSession? scrub)
    {
        if (!DepthMeshSettings.Enabled)
            return null;
        EffectRef transform = EffectRegistry.Transform.Ref;
        if (!ClipEffects.IsEnabled(ClipTemplates.EffectiveEffects(clip), transform) || !Param(clip, transform, "depthMesh", localFrame, scrub).AsBool)
            return null;
        double strength = Math.Clamp(Param(clip, transform, "depthStrength", localFrame, scrub).X / 100.0, 0.0, 2.0);
        double focus = Math.Clamp(Param(clip, transform, "depthFocus", localFrame, scrub).X / 100.0, 0.0, 1.0);
        int resolution = (int)Math.Clamp(Math.Round(Param(clip, transform, "meshResolution", localFrame, scrub).X), DepthMeshSettings.MinResolution, DepthMeshSettings.MaxResolution);
        bool cut = Math.Round(Param(clip, transform, "edgeFill", localFrame, scrub).X) < 1.0; // 0 = Cut, 1 = Stretch
        double edgeCut = Math.Clamp(Param(clip, transform, "edgeCut", localFrame, scrub).X / 100.0, 0.0, 1.0);
        int smooth = (int)Math.Clamp(Math.Round(Param(clip, transform, "depthSmoothing", localFrame, scrub).X), 0, DepthMeshSettings.MaxSmooth);
        return new DepthMeshSettings(strength, focus, resolution, edgeCut, smooth, cut, Half: scrub != null, LayerW: layerWorldW, LayerH: layerWorldH);
    }

    private static Matrix4x4 PinMatrix(Clip clip, int localFrame, double layerWorldW, double layerWorldH, EffectScrubSession? scrub)
        => PinHomography(clip, localFrame, layerWorldW, layerWorldH, scrub)?.ToMatrix4x4() ?? Matrix4x4.Identity;

    /// <summary>The resolution of the sequence a sequence clip plays (its own canvas). The given size when it is unknown.</summary>
    private static (int W, int H) SequenceSize(Clip sequenceClip, int fallbackW, int fallbackH)
    {
        if (sequenceClip.Asset is SequenceAsset { Timeline: { Width: > 0, Height: > 0 } timeline })
            return (timeline.Width, timeline.Height);
        return (fallbackW, fallbackH);
    }

    /// <summary>
    /// Puts a transition on a flat layer. Every transition is a shader (a .sptrans file in the Transitions folder) and is the renderer's job, per pixel
    /// (SR_SetLastDrawTransition / SR_SetLastDrawPairTransition / SR_SetLastDrawSceneRole): the layer keeps its own matrix and opacity. GPU transitions
    /// (Layer, Pair, and Scene) on a sequence clip also run on the GPU by forwarding the parent phase to the sequence's flat layers; fallback transitions
    /// without a shader use a plain opacity cross fade.
    /// </summary>
    private static void ApplyTransition(ref Matrix4x4 model, ref double opacity, TransitionPhase phase, Vector3 centre, double canvasWorldW, bool shaderOnGpu = false)
    {
        if (shaderOnGpu && phase.Shader != null)
            return;

        double p = Math.Clamp(double.IsFinite(phase.Progress) ? phase.Progress : 0.0, 0.0, 1.0);
        opacity *= phase.Incoming ? p : phase.HasPartner ? 1.0 : 1.0 - p;
    }

    /// <summary>Opacity 0..1 at <paramref name="localFrame"/>.</summary>
    public static double ClipOpacity(Clip clip, int localFrame, EffectScrubSession? scrub = null)
    {
        EffectRef opacity = EffectRegistry.Opacity.Ref;
        if (!ClipEffects.IsEnabled(ClipTemplates.EffectiveEffects(clip), opacity))
            return 1.0;

        return Math.Clamp(Param(clip, opacity, "opacity", localFrame, scrub).X / 100.0, 0.0, 1.0);
    }

    private static ScrubCompanion? FindCompanion(EffectScrubSession scrub, string key)
    {
        if (scrub.Companion is { } main && main.Key == key)
            return main;
        if (scrub.Extras != null)
        {
            foreach (ScrubCompanion extra in scrub.Extras)
            {
                if (extra.Key == key)
                    return extra;
            }
        }
        return null;
    }

    /// <summary>
    /// The picture effects of the sequence clips a layer sits in, added after the layer's own effects (innermost sequence first, the outermost last), at most
    /// <see cref="ShaderEffectDefinition.MaxChain"/> in all. A sequence is flattened into the outer picture (it has no picture of its own), so its effects run on each
    /// layer inside it. On a 3D object only the effects that work on objects are kept.
    /// </summary>
    private static IReadOnlyList<LayerEffect>? WithAdjustmentEffects(IReadOnlyList<LayerEffect>? own, IReadOnlyList<NestedAdjustment> adjustments, bool objectLayer, EffectScrubSession? scrub)
    {
        List<LayerEffect>? merged = null;
        for (int a = adjustments.Count - 1; a >= 0; a--)
        {
            NestedAdjustment adj = adjustments[a];
            int localFrame = adj.Frame - adj.Clip.Start;
            if (ClipOpacity(adj.Clip, localFrame, scrub) <= 0.0001)
                continue;
            IReadOnlyList<LayerEffect>? fx = ShaderEffectsOf(adj.Clip, localFrame, scrub);
            if (fx == null)
                continue;
            for (int i = 0; i < fx.Count; i++)
            {
                if (objectLayer && !fx[i].Def.WorksOnObjects)
                    continue;
                merged ??= own != null ? new List<LayerEffect>(own) : new List<LayerEffect>(fx.Count);
                if (merged.Count >= ShaderEffectDefinition.MaxChain)
                    return merged;
                merged.Add(fx[i]);
            }
        }
        return merged ?? own;
    }

    /// <param name="seqSpace">Per sequence (same index as <paramref name="parents"/>): the layer's unit quad into that sequence's canvas world, and the canvas's world width. Given only for a
    /// flat layer under a sequence that carries a Mask effect: that Mask is then mapped from the sequence's frame into this layer's picture (ClipMask.ToLayer), so every layer is cut by the same shape.</param>
    private static IReadOnlyList<LayerEffect>? WithSequenceEffects(IReadOnlyList<LayerEffect>? own, IReadOnlyList<ParentClip> parents, bool objectLayer, EffectScrubSession? scrub,
        (Matrix4x4 LayerToSeq, double SeqWorldW)[]? seqSpace = null)
    {
        List<LayerEffect>? merged = null;
        for (int p = parents.Count - 1; p >= 0; p--)
        {
            ParentClip parent = parents[p];
            IReadOnlyList<LayerEffect>? fx = ShaderEffectsOf(parent.Clip, parent.Frame - parent.Clip.Start, scrub);
            if (fx == null)
                continue;
            for (int i = 0; i < fx.Count; i++)
            {
                if (objectLayer && !fx[i].Def.WorksOnObjects)
                    continue;
                LayerEffect effect = fx[i];
                if (seqSpace != null && effect.Mask != null && ClipMask.Is(effect.Def))
                {
                    if (ClipMask.ToLayer(effect.Mask, effect.MaskPoints, seqSpace[p].LayerToSeq, seqSpace[p].SeqWorldW, ScenePolicy.CanvasWorldHeight) is not { } mapped)
                        continue; // the layer is edge-on in the sequence: nothing to cut
                    effect = effect with { Mask = mapped.Header, MaskPoints = mapped.Points };
                }
                merged ??= own != null ? new List<LayerEffect>(own) : new List<LayerEffect>(fx.Count);
                if (merged.Count >= ShaderEffectDefinition.MaxChain)
                    return merged;
                merged.Add(effect);
            }
        }
        return merged ?? own;
    }

    /// <summary>True when any sequence clip around a layer carries a switched-on Mask effect (<see cref="ClipMask"/>).</summary>
    private static bool AnyClipMask(IReadOnlyList<ParentClip> parents)
    {
        for (int p = 0; p < parents.Count; p++)
        {
            if (parents[p].Clip.Effects is not { } effects)
                continue;
            foreach (EffectInstance inst in effects.Items)
            {
                if (ClipMask.IsDefId(inst.Ref.DefId))
                    return true;
            }
        }
        return false;
    }

    /// <summary>A built-in cube / sphere or an imported model: real geometry, drawn by the renderer itself.</summary>
    private static bool IsObjectAsset(Asset asset) => asset is ModelAsset || asset is PrimitiveAsset { Shape: PrimitiveShape.Cube or PrimitiveShape.Sphere };

    /// <summary>
    /// The effects of a cube / sphere / imported model: every picture effect (<see cref="ShaderEffectDefinition.WorksOnObjects"/>). The renderer draws the object alone into a
    /// transparent canvas sized picture and runs them on that (SR_BeginIsolate). Null when none is left.
    /// </summary>
    private static IReadOnlyList<LayerEffect>? ObjectEffectsOf(Clip clip, int localFrame, EffectScrubSession? scrub)
    {
        IReadOnlyList<LayerEffect>? all = ShaderEffectsOf(clip, localFrame, scrub);
        if (all == null)
            return null;
        List<LayerEffect>? kept = null;
        for (int i = 0; i < all.Count; i++)
        {
            // Handheld on a 3D object is a real move of the object (HandheldOffset, added in Param), never a picture pass: the picture pass would leave the depth and the shadow where the object was
            if (all[i].Def.WorksOnObjects && !(HandheldOffset.CanCarry(clip) && HandheldOffset.IsHandheld(all[i].Def)))
                (kept ??= new List<LayerEffect>(all.Count)).Add(all[i]);
        }
        return kept;
    }

    /// <summary>The unit mesh -> world matrix of a cube / sphere / imported model at a clip-local frame (what the renderer draws it with, before the camera clip's view and the perspective fold).</summary>
    private static Matrix4x4 ObjectMeshAt(ResolvedLayer layer, int localFrame, double lw, double lh, double cWorldW, double cWorldH, EffectScrubSession? scrub)
        => layer.Asset is PrimitiveAsset primitive
            ? MeshMatrix(primitive.Shape, layer.Clip, localFrame, lw, lh, cWorldW, cWorldH, scrub)
            : MeshMatrix(PrimitiveShape.Cube, layer.Clip, localFrame, lw, lh, cWorldW, cWorldH, scrub, extraScale: SparkyEdit.AssetPanel.ModelImporter.DiameterOf((ModelAsset)layer.Asset) * Math.Max(1e-6, ((ModelAsset)layer.Asset).SizeMultiplier));

    /// <summary>
    /// Set (on this thread, around one <see cref="Build(Timeline, int, int, int, EffectScrubSession?, ViewportProjection, bool)"/>) to build a scene WITHOUT the shader effects of the Effects panel: the colour eyedropper
    /// reads the original footage with it, not the keyed / graded result. Never left on: the caller resets it in a finally.
    /// </summary>
    [ThreadStatic]
    public static bool SkipShaderEffects;

    /// <summary>
    /// The effects of the Effects panel a flat layer's clip carries (switched on, running order, at most 4) with their values at this local frame (a value being dragged in the Effect Controls
    /// panel included). Null for the usual clip without any: nothing is allocated then.
    /// </summary>
    private static LayerEffect? BoundsScaleEffectOf(Clip clip, int localFrame, EffectScrubSession? scrub)
    {
        EffectRef transform = EffectRegistry.Transform.Ref;
        ClipEffects? fx = ClipTemplates.EffectiveEffects(clip, clip.Start + localFrame);
        if (!ClipEffects.IsEnabled(fx, transform) || !Param(clip, transform, "scaleWithinBounds", localFrame, scrub).AsBool)
            return null;

        double zoom = Param(clip, transform, "scaleZoom", localFrame, scrub).X;
        ParamValue offset = Param(clip, transform, "scaleOffset", localFrame, scrub);
        ParamValue edgeFill = Param(clip, transform, "scaleEdgeFill", localFrame, scrub);
        if (Math.Abs(zoom - 100.0) < 1e-4 && Math.Abs(offset.X) < 1e-4 && Math.Abs(offset.Y) < 1e-4)
            return null;

        float[] values = EffectLibrary.BoundsScale.NewValues();
        values[0] = (float)(zoom / 100.0);
        values[1] = (float)(zoom / 100.0);
        values[2] = (float)(offset.X / 100.0);
        values[3] = (float)(offset.Y / 100.0);
        values[4] = (float)Math.Round(edgeFill.X);
        return new LayerEffect(EffectLibrary.BoundsScale, values);
    }

    private static IReadOnlyList<LayerEffect>? ShaderEffectsOf(Clip clip, int localFrame, EffectScrubSession? scrub, TextAsset? text = null, bool inShaderTransition = false, double sourceSeconds = -1.0, bool includeBoundsScale = false)
    {
        if (SkipShaderEffects)
            return null;
        LayerEffect? boundsScale = includeBoundsScale ? BoundsScaleEffectOf(clip, localFrame, scrub) : null;
        List<(ShaderEffectDefinition Def, EffectRef Ref)>? chain = EffectLibrary.ChainOf(clip, clip.Start + localFrame);
        if (chain == null && boundsScale == null)
            return null;

        int room = ShaderEffectDefinition.MaxChain;
        var list = new List<LayerEffect>((boundsScale != null ? 1 : 0) + (chain?.Count ?? 0));
        if (boundsScale is { } bs)
            list.Add(bs);
        if (chain != null)
        foreach ((ShaderEffectDefinition def, EffectRef fx) in chain)
        {
            if (list.Count >= room)
                break;
            float[] values = def.NewValues(); // 16 floats, or 128 for an effect with extended parameters
            def.Pack(key => Param(clip, fx, key, localFrame, scrub), values, 0);
            if (string.Equals(def.Id, "audiospectrum", StringComparison.Ordinal))
            {
                double fps = clip.Track?.Timeline is { } tl ? Math.Max(1.0, tl.FrameRate.ToFps()) : 30.0;
                LinkResolver.SampleAudioSpectrum(clip, clip.Start + localFrame, fps, values, 4, 8);
            }

            // The effect's mask (off unless the clip switched it on): where in the picture the effect shows
            float[]? mask = null;
            float[]? maskPoints = null;
            if (def.Id == SparkyEdit.RotoPanel.RotoMask.EffectId)
            {
                if (SparkyEdit.RotoPanel.RotoMask.BypassClipId == clip.Id || SparkyEdit.RotoPanel.RotoSession.Instance.HidesMask(clip.Id, fx))
                    continue;
                string? sourcePath = SparkyEdit.DepthPanel.DepthRanges.SourcePathOf(clip.Asset);
                if (sourceSeconds >= 0.0 && SparkyEdit.RotoPanel.RotoMatteStore.HasMatte(sourcePath, sourceSeconds))
                {
                    float rotoOpacity = (float)(Math.Clamp(Param(clip, fx, EffectMask.Prefix + "opacity", localFrame, scrub).X, 0.0, 100.0) / 100.0);
                    if (rotoOpacity <= 0f)
                        continue;
                    values[0] = (SparkyEdit.RotoPanel.RotoSession.Instance.IsOpen && SparkyEdit.RotoPanel.RotoSession.Instance.DimBackgroundWhileEditing && SparkyEdit.RotoPanel.RotoSession.Instance.ActiveClipId == clip.Id) ? 0.35f : 0f;
                    values[1] = Param(clip, fx, EffectMask.Prefix + "invert", localFrame, scrub).X != 0.0 ? 1f : 0f;
                    values[2] = (float)(Math.Clamp(Param(clip, fx, EffectMask.Prefix + "expand", localFrame, scrub).X, -100.0, 100.0) / 100.0);
                    values[3] = rotoOpacity;
                    values[ShaderEffectDefinition.StrengthSlot] = 1.0f;
                }
                else
                {
                    mask = SparkyEdit.RotoPanel.RotoMask.Pack(SparkyEdit.RotoPanel.RotoSession.Instance.WithPreview(clip, fx, localFrame, RotoReader(clip, fx, localFrame, scrub)), out maskPoints, out float rotoOpacity);
                    if (mask == null || rotoOpacity <= 0f)
                        continue;
                    values[0] = (SparkyEdit.RotoPanel.RotoSession.Instance.IsOpen && SparkyEdit.RotoPanel.RotoSession.Instance.DimBackgroundWhileEditing && SparkyEdit.RotoPanel.RotoSession.Instance.ActiveClipId == clip.Id) ? 0.35f : 0f;
                    values[ShaderEffectDefinition.StrengthSlot] = rotoOpacity;
                }
            }
            else if (def.HasMask)
            {
                mask = EffectMask.Pack(key => Param(clip, fx, key, localFrame, scrub), out maskPoints);
                // The Mask effect cuts the clip to its shape: off, it would cut everything, so it does not run; on, its Invert is flipped (see ClipMask)
                if (ClipMask.Is(def))
                {
                    mask = ClipMask.ForShader(mask);
                    if (mask == null)
                        continue;
                }
            }
            float[]? data = def.Controls.Count > 0 ? EffectData.Pack(def.Controls, ClipTemplates.EffectiveEffects(clip, clip.Start + localFrame), fx, localFrame, key => Param(clip, fx, key, localFrame, scrub), scrub) : null;
            list.Add(new LayerEffect(def, values, mask, maskPoints, data));
        }
        return list;
    }

    /// <summary>
    /// Reads the values of a roto mask at one frame. A tracked outline has up to 128 points, each with a key per frame: reading them one by one through <see cref="Param"/> searches the effect's entries
    /// (and its definition) again for every point, on every frame the viewer draws and on every tick of a dragged value. The points are read straight from the effect's entries, indexed once instead.
    /// Everything else (feather, expansion, opacity, invert ...) still goes through <see cref="Param"/>, so a value being dragged shows live. The outline is drawn by the GPU (SparkyMaskCoverage), never on the CPU.
    /// </summary>
    private static Func<string, ParamValue> RotoReader(Clip clip, EffectRef fx, int localFrame, EffectScrubSession? scrub)
    {
        EffectInstance? inst = null;
        if (SparkyEdit.Paths.PathPose.LiveEffects(clip) is { } live)
        {
            for (int i = 0; i < live.Items.Count; i++)
            {
                if (live.Items[i].Ref.Instance == fx.Instance && string.Equals(live.Items[i].Ref.DefId, fx.DefId, StringComparison.Ordinal))
                {
                    inst = live.Items[i];
                    break;
                }
            }
        }
        bool pointDragged = scrub != null && scrub.Mask != Components.None && scrub.Effect == fx && scrub.ParamKey.StartsWith(EffectMask.Prefix + "p", StringComparison.Ordinal);
        if (inst == null || pointDragged)
            return key => Param(clip, fx, key, localFrame, scrub);

        var points = new Dictionary<string, ParamEntry>(inst.Entries.Count, StringComparer.Ordinal);
        string pointPrefix = EffectMask.Prefix + "p";
        foreach (ParamEntry entry in inst.Entries)
        {
            if (entry.Key.StartsWith(pointPrefix, StringComparison.Ordinal))
                points[entry.Key] = entry;
        }

        return key =>
        {
            if (points.TryGetValue(key, out ParamEntry? e))
                return e.Track != null && e.KeysOn ? e.Track.EvaluateOr(localFrame, e.Static) : e.Static;
            return Param(clip, fx, key, localFrame, scrub);
        };
    }

    /// <summary>The value of a parameter at a local frame, with the value being dragged in the Effect Controls panel substituted when it targets this clip.</summary>
    public static ParamValue Param(Clip clip, EffectRef fx, string key, int localFrame, EffectScrubSession? scrub)
    {
        ParamValue value = ParamCore(clip, fx, key, localFrame, scrub);

        // A Link effect on the clip rewrites the parameter it targets (from another parameter or a wobble, live). Before the offsets below: they go on top of the linked value.
        if (ClipTemplates.EffectiveEffects(clip, clip.Start + localFrame) is { HasLinks: true })
            value = LinkResolver.Apply(clip, fx, key, localFrame, value, scrub);

        // A track on the clip (the Tracking effect) moves it ON TOP of its own Position: the keys the user made stay theirs.
        // A two point track also turns and scales it on top of its own Rotation and Scale
        if (fx.DefId == EffectRegistry.Transform.Id)
        {
            if (key == "position")
            {
                value = SparkyEdit.Tracking.TrackOffset.Apply(clip, localFrame, value, scrub);
                value = SparkyEdit.PlaybackPipeline.Physics.PhysicsOffset.ApplyPosition(clip, localFrame, value, scrub); // the Physics effect: where it fell to, on top of the keys
                value = HandheldOffset.ApplyPosition(clip, localFrame, value, scrub); // Handheld on a 3D object: the drift and tremor move the object itself (depth, shadow and depth of field follow)
            }
            else if (key == "rotation")
            {
                value = SparkyEdit.Tracking.TrackOffset.ApplyRotation(clip, localFrame, value, scrub);
                value = SparkyEdit.PlaybackPipeline.Physics.PhysicsOffset.ApplyRotation(clip, localFrame, value, scrub);
                value = HandheldOffset.ApplyRotation(clip, localFrame, value, scrub); // Handheld's roll
            }
            else if (key == "scale")
            {
                value = SparkyEdit.Tracking.TrackOffset.ApplyScale(clip, localFrame, value, scrub);
                value = HandheldOffset.ApplyScale(clip, localFrame, value, scrub); // Handheld's breathing zoom
            }
            else if (key == "scaleZoom")
            {
                value = SparkyEdit.Tracking.TrackOffset.ApplyBoundsZoom(clip, localFrame, value, scrub);
            }
            else if (key == "scaleOffset")
            {
                value = SparkyEdit.Tracking.TrackOffset.ApplyBoundsOffset(clip, localFrame, value, scrub);
            }
        }
        return value;
    }

    /// <summary>The value of a parameter as the clip says it (and the value being dragged), without what a track adds. <see cref="Param"/> is what everything that draws reads.</summary>
    internal static ParamValue ParamCore(Clip clip, EffectRef fx, string key, int localFrame, EffectScrubSession? scrub)
    {
        // Live Template inheritance: Template is the base, child's Transform/Opacity/Volume layer additively/multiplicatively on top.
        if (clip.Type != ClipType.Template && clip.TemplateClipId != null && ClipTemplates.Resolve(clip, clip.Start + localFrame) is { } tpl)
        {
            int tplLocalFrame = Math.Clamp(clip.Start + localFrame - tpl.Start, 0, Math.Max(0, tpl.Duration - 1));
            bool isTransformAdditive = fx.DefId == EffectRegistry.Transform.Id && key is "position" or "rotation" or "anchor" or "scale";
            bool isOpacityMult = fx.DefId == EffectRegistry.Opacity.Id && key == "opacity";
            bool isVolumeAdd = fx.DefId == EffectRegistry.Volume.Id && key == "level";
            if (isTransformAdditive || isOpacityMult || isVolumeAdd)
            {
                ParamDef? def = EffectRegistry.FindParam(fx.DefId, key);
                ParamValue defVal = def?.Default ?? default;

                bool tplOn = tpl.FxEnabled && ClipEffects.IsEnabled(tpl.Effects, fx);
                ParamValue tplVal = tplOn ? ClipEffects.Get(tpl.Effects, fx, key, tplLocalFrame) : defVal;
                if (tplOn)
                    tplVal = ApplyScrub(tpl, fx, key, tplVal, scrub);

                bool childOn = ClipEffects.IsEnabled(clip.Effects, fx);
                ClipEffects? childLive = SparkyEdit.Paths.PathPose.LiveEffects(clip);
                ParamValue childVal = childOn ? ClipEffects.Get(childLive, fx, key, localFrame) : defVal;
                childVal = TextTransitions.Overlay(clip, fx, key, localFrame, childVal);
                if (childOn)
                    childVal = ApplyScrub(clip, fx, key, childVal, scrub);

                ParamValue combined = key switch
                {
                    "position" or "rotation" or "anchor" => new ParamValue(tplVal.X + childVal.X, tplVal.Y + childVal.Y, tplVal.Z + childVal.Z, tplVal.W + childVal.W),
                    "scale" => new ParamValue(tplVal.X * childVal.X / 100.0, tplVal.Y * childVal.Y / 100.0, tplVal.Z * childVal.Z / 100.0, tplVal.W),
                    "opacity" => new ParamValue(Math.Clamp(tplVal.X * childVal.X / 100.0, 0.0, 100.0)),
                    "level" => new ParamValue(Math.Clamp(tplVal.X + childVal.X, -96.0, 15.0)),
                    _ => childVal,
                };
                return def != null ? def.Clamp(combined) : combined;
            }

            if (tpl.FxEnabled && tpl.Effects != null && tpl.Effects.Has(fx) && !ClipEffects.IsOverridden(clip.Effects, fx, key))
            {
                ParamValue tplOtherVal = TextTransitions.Overlay(clip, fx, key, localFrame, ClipEffects.Get(tpl.Effects, fx, key, tplLocalFrame));
                return ApplyScrub(tpl, fx, key, tplOtherVal, scrub);
            }

            ClipEffects? tplMergedLive = SparkyEdit.Paths.PathPose.LiveEffects(clip);
            if (ReferenceEquals(tplMergedLive, clip.Effects))
                tplMergedLive = ClipTemplates.EffectiveEffects(clip, clip.Start + localFrame);
            ParamValue mergedVal = TextTransitions.Overlay(clip, fx, key, localFrame, ClipEffects.Get(tplMergedLive, fx, key, localFrame));
            mergedVal = ApplyScrub(clip, fx, key, mergedVal, scrub);
            return ApplyScrub(tpl, fx, key, mergedVal, scrub);
        }

        // A text transition of the clip (Head / Tail) plays on top of what the clip's own effects say
        ParamValue value = TextTransitions.Overlay(clip, fx, key, localFrame, ClipEffects.Get(SparkyEdit.Paths.PathPose.LiveEffects(clip), fx, key, localFrame)); // LiveEffects: a path point being dragged moves the picture before it is written
        return ApplyScrub(clip, fx, key, value, scrub);
    }

    private static ParamValue ApplyScrub(Clip targetClip, EffectRef fx, string key, ParamValue value, EffectScrubSession? scrub)
    {
        if (scrub == null || scrub.Mask == Components.None || scrub.Effect != fx)
            return value;

        // The viewer's Group mode edits a second parameter (Position) next to the dragged one (Rotation / Scale); a Median Point resize of rotated
        // clips edits their Corner Pin points as well
        ScrubCompanion? companionOfKey = FindCompanion(scrub, key);
        bool isCompanion = companionOfKey != null && scrub.ParamKey != key;
        if (scrub.ParamKey != key && !isCompanion)
            return value;

        bool targeted = false;
        foreach (Clip c in scrub.Clips)
        {
            if (c.Id == targetClip.Id)
            {
                targeted = true;
                break;
            }
        }
        if (!targeted)
            return value;

        ParamValue preview = scrub.Preview;
        Components mask = scrub.Mask;
        if (isCompanion)
        {
            ScrubCompanion companion = companionOfKey!;
            if (!companion.Values.TryGetValue(targetClip.Id, out preview))
                return value;
            mask = companion.Mask;
        }
        else if (scrub.PerClip != null && !scrub.PerClip.TryGetValue(targetClip.Id, out preview))
        {
            return value;
        }

        value = value.With(preview, mask);
        ParamDef? def = EffectRegistry.FindParam(fx.DefId, key);
        return def != null ? def.Clamp(value) : value;
    }

    /// <summary>Width / height of a layer in world units: fitted inside the canvas (letterbox) or at native pixel scale, per <see cref="ScenePolicy"/>.</summary>
    public static (double W, double H) LayerWorldSize(int srcW, int srcH, int canvasW, int canvasH, double canvasWorldW, double canvasWorldH)
    {
        if (!ScenePolicy.ScaleHundredIsFitToCanvas)
        {
            double perPixel = canvasWorldH / canvasH;
            return (srcW * perPixel, srcH * perPixel);
        }

        double fit = Math.Min((double)canvasW / srcW, (double)canvasH / srcH);
        return (srcW * fit / canvasW * canvasWorldW, srcH * fit / canvasH * canvasWorldH);
    }

    /// <summary>
    /// Width / height in world units of a layer of the canvas: text keeps its own pixel size (Font Size is in canvas pixels), everything else is fitted
    /// into the canvas. The same rule the layer's model matrix is built with, for the viewers' boxes and handles.
    /// </summary>
    public static (double W, double H) LayerWorldSizeOf(Asset asset, int srcW, int srcH, int canvasW, int canvasH, double canvasWorldW, double canvasWorldH)
        => asset is TextAsset
            ? NativePixelWorldSize(srcW, srcH, canvasH, canvasWorldH)
            : LayerWorldSize(srcW, srcH, canvasW, canvasH, canvasWorldW, canvasWorldH);

    /// <summary>Width / height in world units of a layer drawn at its own pixel size: one pixel of the source is one pixel of the canvas (Scale 100%).</summary>
    public static (double W, double H) NativePixelWorldSize(int srcW, int srcH, int canvasH, double canvasWorldH)
    {
        double perPixel = canvasWorldH / Math.Max(1, canvasH);
        return (srcW * perPixel, srcH * perPixel);
    }

    internal static (int W, int H) SourceSize(Asset asset)
    {
        switch (asset)
        {
            case TextAsset t:
                return TextRasterizer.SizeOf(t);
            case VideoAsset v when v.Metadata != null:
            {
                bool swap = ScenePolicy.SourceSizeIsAfterRotation && v.Metadata.Rotation is VideoRotation.Rotate90 or VideoRotation.Rotate270;
                double par = v.Metadata.PixelAspectRatio > 0.0 ? v.Metadata.PixelAspectRatio : 1.0;
                int w = (int)Math.Round(v.Metadata.Width * par);
                int h = v.Metadata.Height;
                return swap ? (h, w) : (w, h);
            }
            case ImageAsset i:
            {
                // The import never fills ImageMetadata.Width / Height, which used to leave every image at the canvas size (stretched to 16:9)
                if (i.Metadata is { Width: > 0, Height: > 0 })
                    return (i.Metadata.Width, i.Metadata.Height);

                return ImageSize(i.Metadata?.FilePath ?? i.SourcePath);
            }
            case SequenceAsset { Timeline: { Width: > 0, Height: > 0 } seqTimeline }:
                // A sequence or project in 2D mode is a picture of its own size (its timeline's resolution), fitted into the canvas like a video
                return (seqTimeline.Width, seqTimeline.Height);
            case PrimitiveAsset or ModelAsset:
                return (PrimitiveRasterizer.Size, PrimitiveRasterizer.Size);
            default:
                return (0, 0);
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (int W, int H)> s_imageSizes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Displayed size of an image file (EXIF orientation applied), read from the header only and cached. (0, 0) when unreadable (not cached, so it is retried).</summary>
    private static (int W, int H) ImageSize(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return (0, 0);

        if (s_imageSizes.TryGetValue(path, out var known))
            return known;

        try
        {
            using SkiaSharp.SKCodec? codec = SkiaSharp.SKCodec.Create(path);
            if (codec == null || codec.Info.Width <= 0 || codec.Info.Height <= 0)
                return (0, 0);

            int origin = (int)codec.EncodedOrigin; // EXIF 5..8 are the transposed / rotated-by-90 cases
            var size = origin >= 5 && origin <= 8 ? (codec.Info.Height, codec.Info.Width) : (codec.Info.Width, codec.Info.Height);
            s_imageSizes[path] = size;
            return size;
        }
        catch
        {
            return (0, 0);
        }
    }

    private static double ToRad(double degrees) => degrees * Math.PI / 180.0;
}
