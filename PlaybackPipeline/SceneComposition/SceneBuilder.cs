namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using SparkyEdit.AssetPanel;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using SparkyEdit.PlaybackPipeline.FrameScheduling;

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
    public static RenderScene Build(Timeline timeline, int frame, int canvasWidth = ScenePolicy.DefaultCanvasWidth, int canvasHeight = ScenePolicy.DefaultCanvasHeight, EffectScrubSession? scrub = null, ViewportProjection projection = ViewportProjection.Orthographic)
    {
        return Build(ClipResolver.Resolve(timeline, frame), frame, canvasWidth, canvasHeight, scrub, projection);
    }

    /// <summary>
    /// Same, for a resolve result the caller already has (the preview needs it for decoding too).
    /// <paramref name="scrub"/>: the Effect Controls field being dragged right now. Nothing is written to the clips while it runs, so the scene
    /// substitutes the dragged value (live preview): the viewport follows the mouse, and the model only changes on release.
    /// <paramref name="projection"/>: the camera of the viewer (see <see cref="SceneProjection"/>); it is part of every layer's model matrix.
    /// </summary>
    public static RenderScene Build(ResolveResult resolved, int frame, int canvasWidth = ScenePolicy.DefaultCanvasWidth, int canvasHeight = ScenePolicy.DefaultCanvasHeight, EffectScrubSession? scrub = null, ViewportProjection projection = ViewportProjection.Orthographic)
    {
        if (canvasWidth <= 0 || canvasHeight <= 0)
        {
            canvasWidth = ScenePolicy.DefaultCanvasWidth;
            canvasHeight = ScenePolicy.DefaultCanvasHeight;
        }

        var scene = new RenderScene { Frame = frame, CanvasWidth = canvasWidth, CanvasHeight = canvasHeight, Environment = BuildEnvironment(resolved, frame, canvasWidth, canvasHeight, scrub, projection) };

        // (layer, is it part of the 3D scene, how far from the camera: bigger = farther). Built in timeline order (bottom track first).
        var built = new List<(RenderLayer Layer, bool ThreeD, double Far)>(resolved.Layers.Count);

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
            bool threeD = RenderMode.IsThreeD(layer.Clip);
            bool flat = !threeD;
            ViewportProjection layerProjection = threeD ? projection : ViewportProjection.Orthographic;

            (int sw, int sh) = SourceSize(layer.Asset);
            if (sw <= 0 || sh <= 0)
            {
                sw = cw;
                sh = ch;
            }

            // The clip's own size in world units (inside its own canvas)
            (double lw, double lh) = LayerWorldSize(sw, sh, cw, ch, cWorldW, cWorldH);

            // A clip inside a nested sequence is positioned by the frame of THAT sequence (its keyframes live there), not by the outer playhead
            int ownFrame = parents is { Count: > 0 }
                ? Math.Max(0, (int)Math.Floor(ClipResolver.SourceFrameAt(parents[^1].Clip, parents[^1].Frame) + 1e-6))
                : frame;

            // A built-in 3D object or an imported model is drawn already turned (PrimitiveRasterizer / ModelRasterizer), so its rotation must not turn the flat picture again
            bool baked = layer.Asset is PrimitiveAsset or ModelAsset;
            Vector3 bakedRotation = baked ? BakedRotationOf(layer.Clip, ownFrame - layer.Clip.Start, scrub) : default;

            Matrix4x4 model = ClipMatrix(layer.Clip, ownFrame - layer.Clip.Start, lw, lh, cWorldW, cWorldH, scrub, bakeRotation: baked, flat: flat);

            // The same object as real geometry (when the renderer has meshes): full rotation, no perspective (the camera is the renderer's)
            // An imported model is stored centred and fitted to a sphere of diameter 1; the matrix scales it back to its original size (its diameter in file units x ScenePolicy.ModelUnitWorld).
            Matrix4x4? meshWorld = layer.Asset is PrimitiveAsset primitive
                ? MeshMatrix(primitive.Shape, layer.Clip, ownFrame - layer.Clip.Start, lw, lh, cWorldW, cWorldH, scrub)
                : layer.Asset is ModelAsset importedModel
                    ? MeshMatrix(PrimitiveShape.Cube, layer.Clip, ownFrame - layer.Clip.Start, lw, lh, cWorldW, cWorldH, scrub, extraScale: SparkyEdit.AssetPanel.ModelImporter.DiameterOf(importedModel) * Math.Max(1e-6, importedModel.SizeMultiplier))
                    : null;

            // The same layer without its corner pin: what the viewer's pin handles measure the mouse against (only layers placed directly on the timeline have handles)
            Matrix4x4? frameModel = null;
            if (parents is not { Count: > 0 } && PinHomography(layer.Clip, ownFrame - layer.Clip.Start, lw, lh, scrub) != null)
                frameModel = SceneProjection.Apply(ClipMatrix(layer.Clip, ownFrame - layer.Clip.Start, lw, lh, cWorldW, cWorldH, scrub, applyPin: false, bakeRotation: baked, flat: flat), layerProjection);

            // The corner pin of a 3D object: its box corners, bent by the renderer (a flat clip's pin is part of its model matrix instead)
            Vector3[]? meshPin = baked ? MeshPinCorners(layer.Clip, ownFrame - layer.Clip.Start, scrub) : null;

            double opacity = ClipOpacity(layer.Clip, ownFrame - layer.Clip.Start, scrub);

            // Sequence clips this layer sits in, innermost first. The layer is already in the world units of the sequence's own canvas, so what is
            // left to do is what the sequence clip does as a LAYER of the outer timeline: the sequence canvas is fitted into the outer canvas
            // (a no-op when both have the same resolution), then the clip's own Transform (scale / rotation / position around its anchor) applies.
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
                        * ClipTransform(parent.Clip, local, slw, slh, outerWorldW, outerWorldH, scrub, flat: flat);
                    model *= step;
                    if (meshWorld.HasValue)
                        meshWorld = meshWorld.Value * step;
                    opacity *= ClipOpacity(parent.Clip, local, scrub);
                }
            }

            // Where the layer's centre is in the world (before the camera): the 3D scene is ordered by its distance from the camera
            Vector3 centre = Vector3.Transform(Vector3.Zero, meshWorld ?? model);
            double far = projection == ViewportProjection.Perspective
                ? Vector3.Distance(centre, new Vector3(0f, 0f, (float)SceneProjection.CameraDistance))   // the camera sits on +Z
                : -centre.Z;                                                                               // orthographic: a smaller Z (away from the viewer) is farther

            model = SceneProjection.Apply(model, layerProjection);
            built.Add((new RenderLayer(layer, model, (float)Math.Clamp(opacity, 0.0, 1.0), 0, sw, sh, frameModel, bakedRotation, layerProjection == ViewportProjection.Perspective, meshWorld, meshPin), threeD, Math.Round(far, 5)));
        }

        // 3D scene first, farthest to nearest (OrderBy is stable: two layers at the same distance keep the timeline order). The track plays no part in it.
        foreach (var item in built.Where(static b => b.ThreeD).OrderByDescending(static b => b.Far))
            scene.Layers.Add(item.Layer with { Order = scene.Layers.Count, InScene3D = true });

        // Then the 2D layers over it, in timeline order: a higher track is drawn later, so it is on top
        foreach (var item in built.Where(static b => !b.ThreeD))
            scene.Layers.Add(item.Layer with { Order = scene.Layers.Count });

        return scene;
    }

    /// <summary>
    /// The camera and the lights of the frame. Without a light clip it is the default environment (one key light + ambient); with Sun / Light clips on the
    /// timeline their lights REPLACE the default key light (see <see cref="ScenePolicy.SunIntensity"/>). Lights are not layers: nothing is drawn for them.
    /// </summary>
    private static SceneEnvironment BuildEnvironment(ResolveResult resolved, int frame, int canvasWidth, int canvasHeight, EffectScrubSession? scrub, ViewportProjection projection)
    {
        if (resolved.Lights.Count == 0)
            return SceneEnvironment.Default(projection);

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
                ? Math.Max(0, (int)Math.Floor(ClipResolver.SourceFrameAt(parents[^1].Clip, parents[^1].Frame) + 1e-6))
                : frame;
            int local = ownFrame - clip.Start;

            float strength = (float)ClipOpacity(clip, local, scrub);
            bool sun = clip.Asset is PrimitiveAsset { Shape: PrimitiveShape.Sun };

            // The Light effect: colour, intensity (times the Opacity above) and whether this light may cast shadows. Switched off = the defaults.
            LightLook look = LightLookOf(clip, local, scrub);
            strength *= look.Intensity;

            if (sun)
                lights.Add(new SceneLight(SceneLightType.Directional, SunDirection(clip, local, scrub), look.Color, strength * (float)ScenePolicy.SunIntensity, 0f, look.CastShadow));
            else
                lights.Add(new SceneLight(SceneLightType.Point, BulbPosition(clip, local, cWorldW, cWorldH, scrub), look.Color, strength * (float)ScenePolicy.PointLightIntensity, BulbRange(clip, local, scrub), look.CastShadow));
        }

        return new SceneEnvironment(projection, new Vector3(SceneSettings.Ambient), lights);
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
        if (!ClipEffects.IsEnabled(clip.Effects, transform))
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
        if (ClipEffects.IsEnabled(clip.Effects, transform))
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
    /// Only the clip's own Transform (anchor -> scale -> rotate -> position), WITHOUT the step that sizes a unit quad to the layer. That is the part
    /// a sequence clip applies to the layers inside it: they already have a world size, so the sequence must not size them again.
    /// <paramref name="layerWorldW"/> / H are the sequence clip's layer size, needed because the anchor is a percentage of it.
    /// <paramref name="flat"/>: a 2D layer. The Z of position, anchor and scale and the X / Y rotation are ignored (they stay stored in the clip), so the layer is a flat picture in the canvas plane.
    /// </summary>
    public static Matrix4x4 ClipTransform(Clip clip, int localFrame, double layerWorldW, double layerWorldH, double canvasWorldW, double canvasWorldH, EffectScrubSession? scrub = null, bool applyPin = true, bool bakeRotation = false, bool flat = false)
    {
        ClipEffects? fx = clip.Effects;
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
        if (!ClipEffects.IsEnabled(clip.Effects, transform))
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
        if (!ClipEffects.IsEnabled(clip.Effects, transform))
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
        if (!ClipEffects.IsEnabled(clip.Effects, transform))
            return default;

        ParamValue r = Param(clip, transform, "rotation", localFrame, scrub);
        return new Vector3((float)r.X, (float)r.Y, (float)r.Z);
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

    /// <summary>Opacity 0..1 at <paramref name="localFrame"/>.</summary>
    public static double ClipOpacity(Clip clip, int localFrame, EffectScrubSession? scrub = null)
    {
        EffectRef opacity = EffectRegistry.Opacity.Ref;
        if (!ClipEffects.IsEnabled(clip.Effects, opacity))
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

    /// <summary>The value of a parameter at a local frame, with the value being dragged in the Effect Controls panel substituted when it targets this clip.</summary>
    public static ParamValue Param(Clip clip, EffectRef fx, string key, int localFrame, EffectScrubSession? scrub)
    {
        ParamValue value = ClipEffects.Get(clip.Effects, fx, key, localFrame);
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
            if (c.Id == clip.Id)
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
            if (!companion.Values.TryGetValue(clip.Id, out preview))
                return value;
            mask = companion.Mask;
        }
        else if (scrub.PerClip != null && !scrub.PerClip.TryGetValue(clip.Id, out preview))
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

    private static (int W, int H) SourceSize(Asset asset)
    {
        switch (asset)
        {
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
