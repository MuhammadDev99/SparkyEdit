namespace SparkyEdit.ViewerPanel;

using SparkyEdit.AssetPanel;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.PlaybackPipeline.GpuRendering;

/// <summary>One layer's picture box in window pixels: the clip, its clip-local frame and the four corners (top left, top right, bottom right, bottom left).</summary>
public sealed record GizmoMember(Clip Clip, int LocalFrame, Vector2 TopLeft, Vector2 TopRight, Vector2 BottomRight, Vector2 BottomLeft, Vector2[]? Frame = null, MemberSpace? Info = null)
{
    private Vector2[]? _hull;

    /// <summary>
    /// The silhouette of a real 3D object (the convex hull of its 3D box on screen): what a click or a marquee hits instead of the layer's flat square.
    /// Null for a flat element (its picture box is the shape).
    /// </summary>
    public Vector2[]? Hull => Info?.Box == null ? null : (_hull ??= ViewerMath.ConvexHull(Info.Box));

    /// <summary>
    /// The four corners (top left, top right, bottom right, bottom left, window pixels) of the layer's own rectangle WITHOUT its corner pin: the 0..1 box the
    /// pin points are relative to. Equals the box above when the layer is not pinned.
    /// </summary>
    public Vector2[] FrameCorners => Frame ?? new[] { TopLeft, TopRight, BottomRight, BottomLeft };

    /// <summary>
    /// A window pixel as a point of the layer's box (0..1 across and down, the unit of the Pin parameters), seen through the same camera as the picture.
    /// Null when the rectangle is degenerate (edge-on).
    /// </summary>
    public Vector2? ToBoxUnits(float x, float y)
    {
        Vector2[] f = FrameCorners;
        Homography? toScreen = Homography.SquareToQuad(f[0], f[1], f[2], f[3]);
        return toScreen?.Inverse()?.Apply(x, y);
    }

    /// <summary>True when the window pixel is inside the box (convex, so a rotated or mirrored box works).</summary>
    public bool Contains(float x, float y)
    {
        Vector2 p = new(x, y);
        if (Hull is { } hull)
            return ViewerMath.PointInConvex(hull, p);

        float s0 = Side(TopLeft, TopRight, p);
        float s1 = Side(TopRight, BottomRight, p);
        float s2 = Side(BottomRight, BottomLeft, p);
        float s3 = Side(BottomLeft, TopLeft, p);
        bool anyNegative = s0 < 0f || s1 < 0f || s2 < 0f || s3 < 0f;
        bool anyPositive = s0 > 0f || s1 > 0f || s2 > 0f || s3 > 0f;
        return !(anyNegative && anyPositive);
    }

    private static float Side(Vector2 a, Vector2 b, Vector2 p) => (b.X - a.X) * (p.Y - a.Y) - (b.Y - a.Y) * (p.X - a.X);

    /// <summary>True when the (rotated) box and the axis-aligned rectangle overlap at all (separating axis test: the rectangle's two axes and the box's two edge directions).</summary>
    public bool IntersectsRect(float minX, float minY, float maxX, float maxY)
    {
        if (Hull is { } hull)
            return ViewerMath.ConvexOverlapsRect(hull, minX, minY, maxX, maxY);

        Vector2[] quad = [TopLeft, TopRight, BottomRight, BottomLeft];
        Vector2[] rect = [new(minX, minY), new(maxX, minY), new(maxX, maxY), new(minX, maxY)];
        Vector2 e0 = TopRight - TopLeft, e1 = BottomRight - TopRight;
        Vector2[] axes = [new(1f, 0f), new(0f, 1f), new(-e0.Y, e0.X), new(-e1.Y, e1.X)];

        foreach (Vector2 axis in axes)
        {
            if (axis.LengthSquared() < 1e-9f)
                continue;
            Project(quad, axis, out float q0, out float q1);
            Project(rect, axis, out float r0, out float r1);
            if (q1 < r0 || r1 < q0)
                return false;
        }
        return true;
    }

    private static void Project(Vector2[] points, Vector2 axis, out float min, out float max)
    {
        min = float.MaxValue;
        max = float.MinValue;
        foreach (Vector2 p in points)
        {
            float d = Vector2.Dot(p, axis);
            if (d < min) min = d;
            if (d > max) max = d;
        }
    }
}

/// <summary>
/// The on-screen controls of one layer (or of a group of selected layers) in the viewer: where its picture is in window pixels (so the box follows move / scale / rotation),
/// whether a window pixel is inside it, and the overlay quads that draw it. Pure maths, no GPU and no UI: the same chain of conventions as
/// <see cref="SceneBuilder"/> (world: Y up, canvas centred, <see cref="ScenePolicy.CanvasWorldHeight"/> tall) and the letterbox of the
/// renderer's blit pass, so what is drawn is exactly where the picture is.
/// UI thread only (reads clips).
/// </summary>
public sealed class ViewerGizmo
{
    /// <summary>The clip the controls are measured on: the only one, or the TOPMOST of a group.</summary>
    public Clip Clip => Members[0].Clip;

    /// <summary>Clip-local frame the box was measured at (frame - clip.Start) for <see cref="Clip"/>.</summary>
    public int LocalFrame => Members[0].LocalFrame;

    /// <summary>Every clip the controls edit, topmost first: one entry for a single clip, several when a group of clips is selected.</summary>
    public IReadOnlyList<GizmoMember> Members { get; }

    /// <summary>True when several clips are selected: the box is then one box around all of them (2D and 3D clips never share a box) and every edit applies to each clip.</summary>
    public bool IsGroup => Members.Count > 1;

    /// <summary>True when the box was made from the minimum-area rotation (Median Point), so it can be turned: its sides are not the screen's.</summary>
    public bool IsOrientedBox { get; }

    /// <summary>Global / Local: decides which way the axis arrows (3D Move) point and what the yaw / pitch handles turn about.</summary>
    public TransformSpace Space { get; }

    /// <summary>Corners of the box in window pixels: top left, top right, bottom right, bottom left. One clip: its PICTURE (a rotated clip's corners rotate with it). A group: one box around all pictures (axis-aligned, or the rotated minimum box).</summary>
    public Vector2 TopLeft { get; }
    public Vector2 TopRight { get; }
    public Vector2 BottomRight { get; }
    public Vector2 BottomLeft { get; }

    /// <summary>The middle of the box: for a real 3D object the middle of its 3D box, otherwise the middle of the picture box.</summary>
    public Vector2 Center => SingleInfo is { Box: not null } info ? info.BoxCenter : (TopLeft + BottomRight) * 0.5f;

    /// <summary>The layer info (pivot, 3D box) of the one clip of a single-clip gizmo; null for a group.</summary>
    public MemberSpace? SingleInfo => IsGroup ? null : Members[0].Info;

    /// <summary>True for ONE real 3D object (cube / sphere): its selection box is a 3D box with eight corners, not a flat rectangle.</summary>
    public bool IsVolume => SingleInfo?.Box != null;

    /// <summary>The eight corners of the 3D box on screen (front face top left, top right, bottom right, bottom left, then the back face); null when <see cref="IsVolume"/> is false.</summary>
    public Vector2[]? Box => SingleInfo?.Box;

    /// <summary>A single element has its pivot; a group of elements has each member's own pivot (<see cref="ElementPivots"/>), all edited together; a shared transform's pivot is <see cref="GroupPivotScreen"/>.</summary>
    public bool CanPivot => PivotScreen != null || (IsGroup && ElementPivots.Count > 0);

    private List<Vector2>? _elementPivots;

    /// <summary>Several clips selected: where each one's own pivot (Anchor Point) is on screen. Empty for a single clip.</summary>
    public IReadOnlyList<Vector2> ElementPivots
    {
        get
        {
            if (_elementPivots == null)
            {
                _elementPivots = [];
                if (IsGroup)
                {
                    foreach (GizmoMember m in Members)
                    {
                        if (m.Info?.Pivot is { } p)
                            _elementPivots.Add(p);
                    }
                }
            }
            return _elementPivots;
        }
    }

    /// <summary>Where the pivot (the Anchor Point) is on screen, or null.</summary>
    public Vector2? PivotScreen => GroupPivotScreen ?? SingleInfo?.Pivot;

    /// <summary>Edit group mode: where the shared transform's pivot is on screen (set by the viewer after the box is built). Null otherwise.</summary>
    public Vector2? GroupPivotScreen { get; set; }

    /// <summary>The point a Rotate drag measures its angle around: the pivot of a single element (Rotation turns around the Anchor Point), otherwise the middle of the box.</summary>
    public Vector2 RotationCenter => PivotScreen ?? Center;

    /// <summary>
    /// True when the 3D on-screen controls (Z axis arrow, yaw / pitch handles) make sense: every clip of the gizmo is part of the 3D scene.
    /// A 2D element only ever has the 2D controls. There is no switch for it: the element's own kind (2D / 3D) decides.
    /// </summary>
    public bool HasDepthControls
    {
        get
        {
            foreach (GizmoMember m in Members)
            {
                if (!RenderMode.IsThreeD(m.Clip))
                    return false;
            }
            return true;
        }
    }

    /// <summary>True when the elements of this gizmo are flat 2D layers (what snapping works on). A gizmo never mixes 2D and 3D clips.</summary>
    public bool IsFlat => !HasDepthControls;

    /// <summary>Size of the project canvas on screen in window pixels (the letterboxed area): what a Position of 100 means in pixels.</summary>
    public double CanvasPixelWidth { get; }
    public double CanvasPixelHeight { get; }

    /// <summary>Top left corner of that canvas area in window pixels (the letterbox offset): with the size above it gives the canvas centre, where Position (0, 0) is.</summary>
    public double CanvasPixelLeft { get; }
    public double CanvasPixelTop { get; }

    /// <summary>Centre of the project canvas in window pixels: the screen point of Position (0, 0).</summary>
    public Vector2 CanvasCenter => new((float)(CanvasPixelLeft + CanvasPixelWidth * 0.5), (float)(CanvasPixelTop + CanvasPixelHeight * 0.5));

    // The Rotation of the one clip of a 3D gizmo (live, including a drag in progress): its own axes in Local space. Null for a group / a 2D clip.
    private readonly ParamValue? _localRotation;

    private ViewerGizmo(IReadOnlyList<GizmoMember> members, Vector2 tl, Vector2 tr, Vector2 br, Vector2 bl, double canvasPxW, double canvasPxH, double canvasLeft, double canvasTop,
        bool oriented, TransformSpace space, ParamValue? localRotation)
    {
        Members = members;
        TopLeft = tl;
        TopRight = tr;
        BottomRight = br;
        BottomLeft = bl;
        CanvasPixelWidth = canvasPxW;
        CanvasPixelHeight = canvasPxH;
        CanvasPixelLeft = canvasLeft;
        CanvasPixelTop = canvasTop;
        IsOrientedBox = oriented;
        Space = space;
        _localRotation = localRotation;
    }

    /// <summary>
    /// Finds the controls to show for the frame in <paramref name="scene"/>: every visible layer whose clip is selected (or - while a drag runs -
    /// exactly the clips in <paramref name="onlyClipIds"/>, the ones being dragged). 2D and 3D clips NEVER share a box: the 2D ones get one box (one clip: its own box,
    /// several: one box around all of them) and the 3D ones get another. The 2D gizmo comes first (2D layers are drawn over the 3D scene).
    /// With several clips the box is axis-aligned (<see cref="TransformPivotPoint.IndividualOrigins"/>) or the smallest rotated box around them (<see cref="TransformPivotPoint.BoundingBoxCenter"/>).
    /// <paramref name="scrub"/> is the parameter drag that is running (the live values: the Local axes of the 3D arrows, the pivot and the 3D box follow it).
    /// Empty when there is none. Layers inside a nested sequence are skipped: their position lives inside the sequence's own canvas, which these
    /// controls do not map yet. A clip whose Transform effect is switched off has no controls, because its Position would not change the picture.
    /// </summary>
    public static List<ViewerGizmo> FindAll(RenderScene scene, int pixelWidth, int pixelHeight, IReadOnlySet<int>? onlyClipIds, TransformPivotPoint pivot, TransformSpace space,
        GroupBoxMemory memory, EffectScrubSession? scrub = null)
    {
        List<ViewerGizmo> result = [];
        if (pixelWidth <= 0 || pixelHeight <= 0 || scene.CanvasWidth <= 0 || scene.CanvasHeight <= 0)
            return result;

        (double left, double top, double width, double height) = Letterbox(pixelWidth, pixelHeight, scene.CanvasWidth, scene.CanvasHeight);
        double halfH = ScenePolicy.CanvasWorldHeight / 2.0;
        double halfW = halfH * scene.CanvasWidth / scene.CanvasHeight;

        List<GizmoMember> flat = [];
        List<GizmoMember> deep = [];

        // Scene layers are in draw order (first = bottom): walk from the top
        HashSet<int> seenIds = [];
        for (int i = scene.Layers.Count - 1; i >= 0; i--)
        {
            RenderLayer layer = scene.Layers[i];
            Clip clip = layer.Source.Clip;

            if (layer.Source.Parents is { Count: > 0 })
                continue;

            seenIds.Add(clip.Id);

            if (clip.IsViewLocked)
                continue; // locked in the viewers: no controls, even when it is selected in the timeline

            if (layer.Source.Asset is AdjustmentAsset)
                continue; // an adjustment layer has no size or position of its own: it covers the whole picture

            if (RenderMode.IsThreeD(clip))
                continue; // 3D objects are edited in the Scene Viewer; this viewer only has the 2D controls

            if (onlyClipIds != null)
            {
                if (!onlyClipIds.Contains(clip.Id))
                    continue;
            }
            else if (clip.SelectType == ClipSelectType.None)
            {
                continue;
            }

            if (!ClipEffects.IsEnabled(ClipTemplates.EffectiveEffects(clip), EffectRegistry.Transform.Ref))
                continue;

            if (TryBox(layer, scene, left, top, width, height, halfW, halfH, scrub, true) is { } member)
                (RenderMode.IsThreeD(clip) ? deep : flat).Add(member);
        }

        // Selected 2D clips not currently in scene.Layers (off-playhead clips and Template clips) still get a guide box
        // so the user can move, scale, or rotate them directly in the viewer.
        if (TimelineContext.Instance.ActiveTimeline is { } activeTl)
        {
            for (int t = activeTl.Tracks.Count - 1; t >= 0; t--)
            {
                var clips = activeTl.Tracks[t].Clips;
                for (int i = 0; i < clips.Count; i++)
                {
                    Clip clip = clips[i];
                    if (seenIds.Contains(clip.Id) || clip.IsViewLocked || clip.Asset == null)
                        continue;
                    if (clip.Type == ClipType.Audio || clip.Asset is AdjustmentAsset || clip.Type == ClipType.ThreeD || RenderMode.IsThreeD(clip))
                        continue;
                    if (onlyClipIds != null ? !onlyClipIds.Contains(clip.Id) : clip.SelectType == ClipSelectType.None)
                        continue;
                    if (!ClipEffects.IsEnabled(ClipTemplates.EffectiveEffects(clip), EffectRegistry.Transform.Ref))
                        continue;
                    RenderLayer guide = clip.Type == ClipType.Template
                        ? SceneBuilder.TemplateGuideLayer(clip, scene, scrub)
                        : SceneBuilder.GuideLayer(clip, scene, scrub);
                    if (TryBox(guide, scene, left, top, width, height, halfW, halfH, scrub, true) is { } member)
                    {
                        flat.Add(member);
                        seenIds.Add(clip.Id);
                    }
                }
            }
        }

        if (flat.Count > 0)
            result.Add(Build(flat, 0, pivot, space, memory, scrub, width, height, left, top));
        if (deep.Count > 0)
            result.Add(Build(deep, 1, pivot, space, memory, scrub, width, height, left, top));
        return result;
    }

    /// <summary>One box for one kind of clips (slot 0 = 2D, 1 = 3D).</summary>
    private static ViewerGizmo Build(List<GizmoMember> members, int slot, TransformPivotPoint pivot, TransformSpace space, GroupBoxMemory memory,
        EffectScrubSession? scrub, double width, double height, double left, double top)
    {
        if (members.Count == 1)
        {
            GizmoMember m = members[0];
            ParamValue? rotation = slot == 1 ? SceneBuilder.Param(m.Clip, EffectRegistry.Transform.Ref, "rotation", m.LocalFrame, scrub) : null;
            memory.Set(slot, 0.0);
            return new ViewerGizmo(members, m.TopLeft, m.TopRight, m.BottomRight, m.BottomLeft, width, height, left, top, false, space, rotation);
        }

        List<Vector2> corners = new(members.Count * 4);
        int signature = 17;
        foreach (GizmoMember m in members)
        {
            corners.Add(m.TopLeft);
            corners.Add(m.TopRight);
            corners.Add(m.BottomRight);
            corners.Add(m.BottomLeft);
            signature += m.Clip.Id * 31 + 7;
        }

        if (pivot == TransformPivotPoint.BoundingBoxCenter)
        {
            // The smallest box around all of them, turned to fit: it rotates with the group (its orientation is remembered so it never flips)
            var box = ViewerMath.MinAreaBox(corners, memory.Get(slot, signature));
            memory.Set(slot, box.Angle);
            return new ViewerGizmo(members, box.TopLeft, box.TopRight, box.BottomRight, box.BottomLeft, width, height, left, top, true, space, null);
        }

        memory.Set(slot, 0.0);
        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
        foreach (Vector2 c in corners)
        {
            minX = MathF.Min(minX, c.X);
            minY = MathF.Min(minY, c.Y);
            maxX = MathF.Max(maxX, c.X);
            maxY = MathF.Max(maxY, c.Y);
        }
        return new ViewerGizmo(members, new Vector2(minX, minY), new Vector2(maxX, minY), new Vector2(maxX, maxY), new Vector2(minX, maxY), width, height, left, top, false, space, null);
    }

    /// <summary>
    /// The box of EVERY visible layer on the timeline (topmost first), selected or not: what a click or a marquee in the viewer can pick.
    /// Nested layers are skipped like in <see cref="FindAll"/>, but a clip whose Transform is off can still be picked.
    /// </summary>
    public static List<GizmoMember> FindBoxes(RenderScene scene, int pixelWidth, int pixelHeight)
    {
        List<GizmoMember> boxes = [];
        if (pixelWidth <= 0 || pixelHeight <= 0 || scene.CanvasWidth <= 0 || scene.CanvasHeight <= 0)
            return boxes;

        (double left, double top, double width, double height) = Letterbox(pixelWidth, pixelHeight, scene.CanvasWidth, scene.CanvasHeight);
        double halfH = ScenePolicy.CanvasWorldHeight / 2.0;
        double halfW = halfH * scene.CanvasWidth / scene.CanvasHeight;

        // Selected Template clips sit on top for hit-testing so dragging inside the cyan quad moves the Template instead of clicking through to layers below.
        // Unselected Template clips are omitted so they never block clicking normal clips.
        if (TimelineContext.Instance.ActiveTimeline is { } activeTl)
        {
            IReadOnlyList<Clip> templates = ClipTemplates.AllIn(activeTl);
            for (int i = 0; i < templates.Count; i++)
            {
                Clip clip = templates[i];
                if (clip.IsViewLocked || clip.Asset == null || clip.SelectType == ClipSelectType.None)
                    continue;
                RenderLayer guide = SceneBuilder.TemplateGuideLayer(clip, scene, null);
                if (TryBox(guide, scene, left, top, width, height, halfW, halfH, null, false) is { } member)
                    boxes.Add(member);
            }
        }

        for (int i = scene.Layers.Count - 1; i >= 0; i--)
        {
            RenderLayer layer = scene.Layers[i];
            if (layer.Source.Parents is { Count: > 0 } || RenderMode.IsThreeD(layer.Source.Clip) || layer.Source.Asset is AdjustmentAsset)
                continue; // (an adjustment layer covers the whole picture: it would swallow every click)
            if (layer.Source.Clip.IsViewLocked)
                continue; // locked in the viewers: a click or a marquee goes through it
            if (TryBox(layer, scene, left, top, width, height, halfW, halfH, null, false) is { } member)
                boxes.Add(member);
        }
        return boxes;
    }

    /// <summary>
    /// The unit quad of the renderer is +-0.5 with the picture's top at +Y. The model already holds the camera clip's view and projection, so what
    /// the renderer does is: transform, then divide by W (1 for orthographic, 1 - z / distance for perspective). Same here. Null: behind the camera.
    /// </summary>
    private static GizmoMember? TryBox(RenderLayer layer, RenderScene scene, double left, double top, double width, double height, double halfW, double halfH,
        EffectScrubSession? scrub, bool detail)
    {
        int frame = scene.Frame;
        bool visible = true;
        Vector2 ToWindow(Matrix4x4 model, float x, float y)
        {
            Vector4 clipPos = Vector4.Transform(new Vector4(x, y, 0f, 1f), model);
            if (clipPos.W <= 0.0001f)
            {
                visible = false; // behind the camera
                return default;
            }
            double u = clipPos.X / clipPos.W / halfW * 0.5 + 0.5;  // 0..1 across the canvas, left to right
            double v = 0.5 - clipPos.Y / clipPos.W / halfH * 0.5;  // 0..1 down the canvas (world Y is up)
            return new Vector2((float)(left + u * width), (float)(top + v * height));
        }

        Vector2 tl = ToWindow(layer.Model, -0.5f, 0.5f), tr = ToWindow(layer.Model, 0.5f, 0.5f), br = ToWindow(layer.Model, 0.5f, -0.5f), bl = ToWindow(layer.Model, -0.5f, -0.5f);
        if (!visible)
            return null;

        // A pinned layer also needs its unpinned rectangle: the pin handles measure the mouse against it
        Vector2[]? framed = null;
        if (layer.FrameModel is { } frameModel)
        {
            Vector2 ftl = ToWindow(frameModel, -0.5f, 0.5f), ftr = ToWindow(frameModel, 0.5f, 0.5f), fbr = ToWindow(frameModel, 0.5f, -0.5f), fbl = ToWindow(frameModel, -0.5f, -0.5f);
            if (visible)
                framed = [ftl, ftr, fbr, fbl];
            visible = true; // the pinned picture itself is what decides whether there is a box
        }

        Clip clip = layer.Source.Clip;
        int local = Math.Clamp(frame - clip.Start, 0, Math.Max(0, clip.Duration - 1));
        MemberSpace? info = BuildInfo(layer, scene, clip, local, left, top, width, height, halfW, halfH, scrub, detail);
        if (info?.Box is { } box)
        {
            // A real 3D object: the box around it is the 3D box, not the layer's flat square. The rectangle corners become its screen bounds
            // (the rotate / tilt handles sit around them).
            float minX = box.Min(c => c.X), maxX = box.Max(c => c.X), minY = box.Min(c => c.Y), maxY = box.Max(c => c.Y);
            tl = new Vector2(minX, minY);
            tr = new Vector2(maxX, minY);
            br = new Vector2(maxX, maxY);
            bl = new Vector2(minX, maxY);
            framed = null;
        }
        return new GizmoMember(clip, local, tl, tr, br, bl, framed, info);
    }

    private static readonly float[] SnapSteps = [-0.5f, 0f, 0.5f];

    /// <summary>
    /// The pivot, the pivot snap points and (for a cube / sphere) the 3D box of one layer. <paramref name="detail"/> false = only what picking needs (the 3D box).
    /// </summary>
    private static MemberSpace? BuildInfo(RenderLayer layer, RenderScene scene, Clip clip, int local, double left, double top, double width, double height,
        double halfW, double halfH, EffectScrubSession? scrub, bool detail)
    {
        bool flat = !RenderMode.IsThreeD(clip);
        PrimitiveAsset? primitive = layer.Source.Asset as PrimitiveAsset;
        Matrix4x4? meshWorld = primitive != null ? layer.MeshWorld : null;
        if (!detail && meshWorld == null)
            return null;

        double canvasW = halfW * 2.0, canvasH = halfH * 2.0;
        ViewMap map = new(left, top, width, height, halfW, halfH, layer.PerspectiveCamera ? (layer.PerspectiveDistance > 0.0 ? layer.PerspectiveDistance : SceneProjection.CameraDistance) : 0.0);
        (double layerW, double layerH) = SceneBuilder.LayerWorldSizeOf(layer.Source.Asset, layer.SourceWidth, layer.SourceHeight, scene.CanvasWidth, scene.CanvasHeight, canvasW, canvasH);

        Vector2[]? box = null;
        Vector2 boxCenter = default;
        double boxSize = 0.0;
        if (meshWorld is { } mw && primitive != null)
        {
            box = new Vector2[8];
            for (int i = 0; i < 8; i++)
            {
                Vector2? p = map.ToWindow(Vector3.Transform(BoxCorner(i), mw));
                if (p == null)
                    return null; // behind the camera
                box[i] = p.Value;
            }
            boxCenter = map.ToWindow(Vector3.Transform(Vector3.Zero, mw)) ?? box[0];
            double fill = primitive.Shape == PrimitiveShape.Sphere ? ScenePolicy.PrimitiveSphereFill : ScenePolicy.PrimitiveCubeFill;
            boxSize = Math.Min(layerW, layerH) * fill;
        }

        if (!detail)
            return new MemberSpace { Map = map, Box = box, BoxCenter = boxCenter, LayerW = layerW, LayerH = layerH, CanvasW = canvasW, CanvasH = canvasH, Flat = flat };

        EffectRef transform = EffectRegistry.Transform.Ref;
        ParamValue position = SceneBuilder.Param(clip, transform, "position", local, scrub);
        ParamValue anchor = SceneBuilder.Param(clip, transform, "anchor", local, scrub);
        Vector3 pivotWorld = ViewerMath.PositionToWorld(position, canvasW, canvasH, flat);
        // A member of a shared transform is drawn with the group's movement on top of its own: its pivot is where that puts the clip's origin
        if (SharedTransformMatrix.At(clip, scene.Frame, canvasW, canvasH, flat, Matrix4x4.CreateTranslation(pivotWorld)) is { } groupMatrix)
            pivotWorld = Vector3.Transform(pivotWorld, groupMatrix);
        Vector2? pivotScreen = map.ToWindow(pivotWorld);

        List<PivotSnap> snaps = [];
        Vector2[]? pins = null;
        bool pinsMoved = false;
        if (box != null && meshWorld is { } world)
        {
            foreach (float bz in SnapSteps)
                foreach (float by in SnapSteps)
                    foreach (float bx in SnapSteps)
                    {
                        Vector3 b = new(bx, by, bz);
                        Vector2? screen = map.ToWindow(Vector3.Transform(b, world));
                        if (screen != null)
                            snaps.Add(new PivotSnap(screen.Value, ViewerMath.LayerToAnchor(b * (float)boxSize, anchor, layerW, layerH, false)));
                    }

            pins = new Vector2[8];
            IReadOnlyList<string> keys = CornerPin.KeysFor(clip.Type);
            for (int i = 0; i < 8; i++)
            {
                ParamValue v = i < keys.Count ? SceneBuilder.Param(clip, transform, keys[i], local, scrub) : default;
                Vector3 unit = i < keys.Count ? new Vector3((float)(v.X - 0.5), (float)(0.5 - v.Y), (float)(v.Z - 0.5)) : BoxCorner(i);
                Vector2 corner = map.ToWindow(Vector3.Transform(unit, world)) ?? box[i];
                pins[i] = corner;
                if (Vector2.DistanceSquared(corner, box[i]) > 0.25f)
                    pinsMoved = true;
            }
        }
        else
        {
            // The element's bounding box in its own space (unit square = the layer): the pinned corners' extent, or the whole rectangle
            double uMin = -0.5, uMax = 0.5, vMin = -0.5, vMax = 0.5;
            IReadOnlyList<string> keys = CornerPin.KeysFor(clip.Type);
            if (keys.Count >= 4)
            {
                uMin = vMin = double.MaxValue;
                uMax = vMax = double.MinValue;
                for (int i = 0; i < 4; i++)
                {
                    ParamValue v = SceneBuilder.Param(clip, transform, keys[i], local, scrub);
                    double u = v.X - 0.5, w = 0.5 - v.Y;
                    uMin = Math.Min(uMin, u);
                    uMax = Math.Max(uMax, u);
                    vMin = Math.Min(vMin, w);
                    vMax = Math.Max(vMax, w);
                }
            }

            Matrix4x4 picture = layer.FrameOrModel;
            foreach (double fy in new[] { 0.0, 0.5, 1.0 })
                foreach (double fx in new[] { 0.0, 0.5, 1.0 })
                {
                    double ux = uMin + fx * (uMax - uMin), uy = vMin + fy * (vMax - vMin);
                    Vector4 c = Vector4.Transform(new Vector4((float)ux, (float)uy, 0f, 1f), picture);
                    Vector2? screen = map.ClipToWindow(c.X, c.Y, c.W);
                    if (screen == null)
                        continue;
                    ParamValue a = ViewerMath.LayerToAnchor(new Vector3((float)(ux * layerW), (float)(uy * layerH), 0f), anchor, layerW, layerH, flat);
                    snaps.Add(new PivotSnap(screen.Value, a));
                }
        }

        return new MemberSpace
        {
            Map = map,
            LayerW = layerW,
            LayerH = layerH,
            CanvasW = canvasW,
            CanvasH = canvasH,
            Flat = flat,
            Pivot = pivotScreen,
            PivotWorld = pivotWorld,
            Snaps = snaps,
            Box = box,
            Pins = pins,
            PinsMoved = pinsMoved,
            BoxCenter = boxCenter,
            BoxToWorld = meshWorld ?? Matrix4x4.Identity,
            BoxSize = boxSize,
        };
    }

    /// <summary>
    /// Where the renderer puts the canvas inside the window (SR blit pass): as big as fits, centred. Must stay in step with SRRenderer::Blit.
    /// </summary>
    public static (double Left, double Top, double Width, double Height) Letterbox(int windowW, int windowH, int canvasW, int canvasH)
    {
        (double left, double top, double w, double h) = Fit(windowW, windowH, canvasW, canvasH);
        if (IgnoreView || (ViewZoom == 1.0 && ViewPanX == 0.0 && ViewPanY == 0.0))
            return (left, top, w, h);
        // The viewer's zoom (about the centre of the fitted canvas) and pan: the same maths as SRRenderer::Blit (Present.cpp)
        double cx = left + (w * 0.5) + ViewPanX;
        double cy = top + (h * 0.5) + ViewPanY;
        double zw = Math.Max(1.0, Math.Round(w * ViewZoom, MidpointRounding.AwayFromZero));
        double zh = Math.Max(1.0, Math.Round(h * ViewZoom, MidpointRounding.AwayFromZero));
        return (Math.Round(cx - (zw * 0.5), MidpointRounding.AwayFromZero), Math.Round(cy - (zh * 0.5), MidpointRounding.AwayFromZero), zw, zh);
    }

    /// <summary>
    /// Set on a thread (see <see cref="Unzoomed"/>) while it works with the canvas as it is rendered OFF screen (Smart Brush and Track captures): that picture is never zoomed or panned,
    /// so the mapping between it and the clip must not include the viewer's view either.
    /// </summary>
    [ThreadStatic]
    private static bool _ignoreView;

    public static bool IgnoreView => _ignoreView;

    /// <summary>Within the scope, <see cref="Letterbox"/> ignores the viewer's zoom and pan on this thread.</summary>
    public static IDisposable Unzoomed() => new UnzoomedScope();

    private sealed class UnzoomedScope : IDisposable
    {
        private readonly bool _before = _ignoreView;
        public UnzoomedScope() => _ignoreView = true;
        public void Dispose() => _ignoreView = _before;
    }

    /// <summary>The viewer's zoom (1 = the canvas fits the window) and pan (window pixels), set by the camera viewer and read by <see cref="Letterbox"/>.</summary>
    public static double ViewZoom { get; set; } = 1.0;

    public static double ViewPanX { get; set; }

    public static double ViewPanY { get; set; }

    /// <summary>The canvas as big as fits the window, centred (zoom 1, no pan).</summary>
    public static (double Left, double Top, double Width, double Height) Fit(int windowW, int windowH, int canvasW, int canvasH)
    {
        float windowAspect = (float)windowW / windowH;
        float canvasAspect = (float)canvasW / canvasH;
        float fx = 1f, fy = 1f;
        if (windowAspect > canvasAspect)
            fx = canvasAspect / windowAspect;
        else
            fy = windowAspect / canvasAspect;

        double left = Math.Round((1f - fx) / 2f * windowW, MidpointRounding.AwayFromZero);
        double top = Math.Round((1f - fy) / 2f * windowH, MidpointRounding.AwayFromZero);
        double w = Math.Max(1.0, Math.Round(fx * windowW, MidpointRounding.AwayFromZero));
        double h = Math.Max(1.0, Math.Round(fy * windowH, MidpointRounding.AwayFromZero));
        return (left, top, w, h);
    }

    /// <summary>True when the window pixel is inside the picture's box (works for a rotated or mirrored box: the box is convex).</summary>
    public bool Contains(float x, float y)
    {
        Vector2 p = new(x, y);
        float s0 = Side(TopLeft, TopRight, p);
        float s1 = Side(TopRight, BottomRight, p);
        float s2 = Side(BottomRight, BottomLeft, p);
        float s3 = Side(BottomLeft, TopLeft, p);

        bool anyNegative = s0 < 0f || s1 < 0f || s2 < 0f || s3 < 0f;
        bool anyPositive = s0 > 0f || s1 > 0f || s2 > 0f || s3 > 0f;
        return !(anyNegative && anyPositive);
    }

    /// <summary>
    /// What a press on the picture grabs. One clip: its box. A group: only the pictures themselves (not the empty space inside the bounds),
    /// so a marquee can still start between two clips.
    /// </summary>
    public bool ContainsBody(float x, float y)
    {
        if (!IsGroup)
            return Contains(x, y);
        foreach (GizmoMember m in Members)
        {
            if (m.Contains(x, y))
                return true;
        }
        return false;
    }

    /// <summary>Handle codes 0..3 are the corners (0 = top left, 1 = top right, 2 = bottom right, 3 = bottom left), 4..7 the middles of the sides (4 = top, 5 = right, 6 = bottom, 7 = left).</summary>
    public const int HandleCount = 8;

    /// <summary>Where a resize handle (0..7) sits, window pixels.</summary>
    public Vector2 HandlePoint(int index) => index switch
    {
        0 => TopLeft,
        1 => TopRight,
        2 => BottomRight,
        3 => BottomLeft,
        4 => (TopLeft + TopRight) * 0.5f,
        5 => (TopRight + BottomRight) * 0.5f,
        6 => (BottomRight + BottomLeft) * 0.5f,
        _ => (BottomLeft + TopLeft) * 0.5f,
    };

    /// <summary>The handle on the other side of the box: the one a resize from <paramref name="index"/> is anchored to (corner 0 &lt;-&gt; 2, 1 &lt;-&gt; 3, top &lt;-&gt; bottom, left &lt;-&gt; right).</summary>
    public static int OppositeHandle(int index) => index < 4 ? (index + 2) % 4 : 4 + (index - 4 + 2) % 4;

    /// <summary>True for the four corner handles (a resize from them scales both ways), false for the side middles (one way).</summary>
    public static bool IsCornerHandle(int index) => index is >= 0 and < 4;

    /// <summary>The box's own horizontal direction on screen (top left -> top right), a unit vector. A box turned by a rotation has turned sides.</summary>
    public Vector2 AxisU => SafeNormalize(TopRight - TopLeft, new Vector2(1f, 0f));

    /// <summary>The box's own vertical direction on screen (top left -> bottom left), a unit vector.</summary>
    public Vector2 AxisV => SafeNormalize(BottomLeft - TopLeft, new Vector2(0f, 1f));

    private static Vector2 SafeNormalize(Vector2 v, Vector2 fallback)
    {
        float length = v.Length();
        return length < 0.001f ? fallback : v / length;
    }

    /// <summary>True when the box's sides run along the screen's X and Y (a quarter turn is fine): only then do snap lines make sense for its edges.</summary>
    public bool IsAxisAligned
    {
        get
        {
            Vector2 u = AxisU;
            return Math.Min(Math.Abs(u.X), Math.Abs(u.Y)) < 0.02f;
        }
    }

    /// <summary>Smallest / largest X and Y of the four corners (the axis-aligned bounds of the box), window pixels.</summary>
    public (Vector2 Min, Vector2 Max) Bounds
    {
        get
        {
            Vector2 min = Vector2.Min(Vector2.Min(TopLeft, TopRight), Vector2.Min(BottomRight, BottomLeft));
            Vector2 max = Vector2.Max(Vector2.Max(TopLeft, TopRight), Vector2.Max(BottomRight, BottomLeft));
            return (min, max);
        }
    }

    /// <summary>
    /// The resize handle under the window pixel, or -1. Corners win over side middles (a small box has them close together).
    /// <paramref name="count"/> = how many handles count: 8 for Resize, 4 (corners only) for the corner pin. <paramref name="scale"/> = the window's DPI scale.
    /// </summary>
    public int HitHandle(float x, float y, float scale, int count = HandleCount)
    {
        if (scale <= 0f)
            scale = 1f;
        float reach = HandleHitRadius * scale;
        Vector2 p = new(x, y);
        int best = -1;
        float bestDistance = float.MaxValue;
        for (int i = 0; i < count; i++)
        {
            float d = Vector2.Distance(HandlePoint(i), p);
            // Side middles only win when clearly closer, so the corner next to them stays easy to grab
            if (i >= 4)
                d += 2f * scale;
            if (d <= reach && d < bestDistance)
            {
                best = i;
                bestDistance = d;
            }
        }
        return best;
    }

    /// <summary>The cursor for a resize handle: the double arrow along the direction the handle sits from the box's centre (turns with a rotated box).</summary>
    public ViewerCursor CursorForHandle(int index)
    {
        Vector2 d = (IsVolume ? BoxHandlePoint(index) : HandlePoint(index)) - Center;
        if (d.LengthSquared() < 1e-6f)
            return ViewerCursor.SizeNwSe;
        double degrees = Math.Atan2(d.Y, d.X) * 180.0 / Math.PI;     // 0 = right, 90 = down (window Y points down)
        int sector = ((int)Math.Round(degrees / 45.0) % 4 + 4) % 4;   // 0 = horizontal, 1 = "\", 2 = vertical, 3 = "/"
        return sector switch
        {
            0 => ViewerCursor.SizeWe,
            1 => ViewerCursor.SizeNwSe,
            2 => ViewerCursor.SizeNs,
            _ => ViewerCursor.SizeNeSw,
        };
    }

    // ---- the 3D box of a real 3D object (cube / sphere) ----

    /// <summary>3D resize handles: 0..7 = the box corners (same order as <see cref="Box"/>), 8..13 = the face centres (front, back, right, left, top, bottom).</summary>
    public const int BoxHandleCount = 14;

    /// <summary>The faces of the 3D box as corner indices, ordered so a face that looks at the viewer has a positive screen area: front (+Z), back (-Z), right (+X), left (-X), top (+Y), bottom (-Y).</summary>
    private static readonly int[][] BoxFaces = [[0, 1, 2, 3], [5, 4, 7, 6], [1, 5, 6, 2], [4, 0, 3, 7], [4, 5, 1, 0], [3, 2, 6, 7]];

    private static readonly Vector3[] FaceNormals = [Vector3.UnitZ, -Vector3.UnitZ, Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY];

    private readonly record struct BoxEdge(int A, int B, int FaceA, int FaceB);

    private static readonly BoxEdge[] BoxEdges = BuildBoxEdges();

    private static BoxEdge[] BuildBoxEdges()
    {
        Dictionary<(int, int), int> firstFace = [];
        List<BoxEdge> edges = [];
        for (int f = 0; f < BoxFaces.Length; f++)
        {
            int[] face = BoxFaces[f];
            for (int k = 0; k < 4; k++)
            {
                int a = face[k], b = face[(k + 1) % 4];
                (int, int) key = a < b ? (a, b) : (b, a);
                if (firstFace.TryGetValue(key, out int other))
                    edges.Add(new BoxEdge(key.Item1, key.Item2, other, f));
                else
                    firstFace[key] = f;
            }
        }
        return edges.ToArray();
    }

    /// <summary>A corner of the unit box (edge 1, centred): 0..3 = front face top left, top right, bottom right, bottom left; 4..7 = the back face the same way.</summary>
    public static Vector3 BoxCorner(int index)
    {
        int c = index & 3;
        float x = c is 1 or 2 ? 0.5f : -0.5f;
        float y = c is 0 or 1 ? 0.5f : -0.5f;
        float z = index < 4 ? 0.5f : -0.5f;
        return new Vector3(x, y, z);
    }

    /// <summary>A 3D resize handle's place on the unit box.</summary>
    public static Vector3 BoxHandleLocal(int handle) => handle < 8 ? BoxCorner(handle) : FaceNormals[handle - 8] * 0.5f;

    /// <summary>The face (0..5) a face-centre handle belongs to, or -1 for a corner handle.</summary>
    public static int BoxHandleFace(int handle) => handle >= 8 ? handle - 8 : -1;

    /// <summary>Which axis (0 = X, 1 = Y, 2 = Z) a face-centre handle scales.</summary>
    public static int BoxHandleAxis(int handle) => FaceAxes[handle - 8];

    // The faces are ordered front (+Z), back (-Z), right (+X), left (-X), top (+Y), bottom (-Y): so the axis is NOT simply (face / 2)
    private static readonly int[] FaceAxes = [2, 2, 0, 0, 1, 1];

    private bool[]? _faceVisible;

    /// <summary>Which faces of the 3D box look at the viewer (a face turned away is hidden behind the others).</summary>
    public bool[] FaceVisible => _faceVisible ??= FaceVisibility(Box!);

    public static bool[] FaceVisibility(Vector2[] box)
    {
        bool[] visible = new bool[BoxFaces.Length];
        for (int f = 0; f < BoxFaces.Length; f++)
        {
            int[] face = BoxFaces[f];
            float area = 0f;
            for (int k = 0; k < 4; k++)
            {
                Vector2 a = box[face[k]], b = box[face[(k + 1) % 4]];
                area += a.X * b.Y - b.X * a.Y;
            }
            visible[f] = area > 0f;
        }
        return visible;
    }

    private bool CornerVisible(int corner)
    {
        bool[] faces = FaceVisible;
        for (int f = 0; f < BoxFaces.Length; f++)
        {
            if (faces[f] && Array.IndexOf(BoxFaces[f], corner) >= 0)
                return true;
        }
        return false;
    }

    private bool BoxHandleVisible(int handle) => handle < 8 ? CornerVisible(handle) : FaceVisible[handle - 8];

    private Vector2[]? _boxHandles;

    /// <summary>Where a 3D resize handle is on screen.</summary>
    public Vector2 BoxHandlePoint(int handle)
    {
        if (handle < 8)
            return Box![handle];
        _boxHandles ??= new Vector2[6];
        int face = handle - 8;
        if (_boxHandles[face] == default)
            _boxHandles[face] = SingleInfo!.ProjectBox(FaceNormals[face] * 0.5f) ?? Center;
        return _boxHandles[face];
    }

    /// <summary>The 3D resize handle under the window pixel (0..13), or -1. Handles on faces turned away are not offered. Corners win over face centres.</summary>
    public int HitBoxHandle(float x, float y, float scale)
    {
        if (!IsVolume)
            return -1;
        if (scale <= 0f)
            scale = 1f;
        float reach = HandleHitRadius * scale;
        Vector2 p = new(x, y);
        int best = -1;
        float bestDistance = float.MaxValue;
        for (int i = 0; i < BoxHandleCount; i++)
        {
            if (!BoxHandleVisible(i))
                continue;
            float d = Vector2.Distance(BoxHandlePoint(i), p);
            if (i >= 8)
                d += 2f * scale;
            if (d <= reach && d < bestDistance)
            {
                best = i;
                bestDistance = d;
            }
        }
        return best;
    }

    // ---- corner pin points: 4 on a flat element, 8 on a 3D one ----

    /// <summary>How many corner pin points the element has on screen: 8 for a 3D object, 4 otherwise.</summary>
    public int PinCount => IsVolume ? 8 : 4;

    /// <summary>Where a corner pin point is on screen (a 3D object's points follow the pin parameters).</summary>
    public Vector2 PinPoint(int index) => IsVolume ? SingleInfo!.Pins![index] : Corner(index);

    /// <summary>The corner pin point under the window pixel, or -1. On a 3D object a point behind the object only wins when clearly closer than a visible one.</summary>
    public int HitPin(float x, float y, float scale)
    {
        if (scale <= 0f)
            scale = 1f;
        float reach = HandleHitRadius * scale;
        Vector2 p = new(x, y);
        int best = -1;
        float bestDistance = float.MaxValue;
        for (int i = 0; i < PinCount; i++)
        {
            float d = Vector2.Distance(PinPoint(i), p);
            if (IsVolume && !CornerVisible(i))
                d += 3f * scale;
            if (d <= reach && d < bestDistance)
            {
                best = i;
                bestDistance = d;
            }
        }
        return best;
    }

    // ---- the pivot ----

    /// <summary>Hot-part code of the pivot marker.</summary>
    public const int PivotHandle = -8;

    /// <summary>True when the window pixel is on the pivot marker.</summary>
    public bool HitPivot(float x, float y, float scale)
    {
        if (scale <= 0f)
            scale = 1f;
        float reach = (HandleHitRadius + 2f) * scale;
        Vector2 at = new(x, y);
        if (PivotScreen is { } pivot)
            return Vector2.Distance(pivot, at) <= reach;
        foreach (Vector2 each in ElementPivots)
        {
            if (Vector2.Distance(each, at) <= reach)
                return true;
        }
        return false;
    }

    /// <summary>The index of the pivot snap point nearest to a window pixel, or -1.</summary>
    public int NearestSnap(Vector2 p)
    {
        if (SingleInfo is not { } info)
            return -1;
        int best = -1;
        float bestDistance = float.MaxValue;
        for (int i = 0; i < info.Snaps.Count; i++)
        {
            float d = Vector2.DistanceSquared(info.Snaps[i].Screen, p);
            if (d < bestDistance)
            {
                best = i;
                bestDistance = d;
            }
        }
        return best;
    }

    /// <summary>Hot-part code of the rotate handle (corner handles are 0..3, -1 = nothing / the picture itself).</summary>
    public const int RotateHandle = -2;

    // 3D controls (shown on every element that is part of the 3D scene): yaw / pitch tilt handles (Rotate) and axis arrows (Move)
    public const int YawHandle = -3;     // drag sideways: Rotation Y
    public const int PitchHandle = -4;   // drag up / down: Rotation X
    public const int AxisX = -5;         // drag along the arrow: Position X only
    public const int AxisY = -6;         // Position Y only
    public const int AxisZ = -7;         // Position Z (depth): the arrow points up-right, toward the viewer

    private const float AxisLength = 50f;   // device pixels from the centre to the tip of an axis arrow

    /// <summary>
    /// The direction of an axis arrow in WORLD space (unit vector, Y up): the world's axis in Global space, the object's own rotated axis in Local space
    /// (only for a single 3D clip: a group keeps the world's axes).
    /// </summary>
    public Vector3 AxisWorldDirection(int code)
    {
        int index = -5 - code; // AxisX = -5, AxisY = -6, AxisZ = -7
        if (Space == TransformSpace.Local && _localRotation is { } rotation)
            return ViewerMath.LocalAxes(rotation)[index];
        return index switch { 0 => Vector3.UnitX, 1 => Vector3.UnitY, _ => Vector3.UnitZ };
    }

    /// <summary>
    /// How the mouse maps onto an axis arrow: <c>Direction</c> = the arrow on screen (unit vector, Z points up-right like the depth arrow always did),
    /// <c>Gain</c> = how many world units one window pixel of mouse travel along it is worth (in units of "one pixel of canvas"): 1 normally, more when the axis points mostly into the screen.
    /// </summary>
    public (Vector2 Direction, float Gain) AxisMotion(int code)
    {
        Vector3 d = AxisWorldDirection(code);
        Vector2 a = new Vector2(d.X, -d.Y) + new Vector2(0.7071f, -0.7071f) * d.Z;
        float length = a.Length();
        if (length < 0.001f)
            return (new Vector2(0.7071f, -0.7071f), 1f);
        return (a / length, 1f / MathF.Max(length, 0.25f));
    }

    /// <summary>Where a 3D handle (<see cref="YawHandle"/>, <see cref="PitchHandle"/>, <see cref="AxisX"/> / Y / Z) sits, window pixels.</summary>
    public Vector2 ExtraHandlePosition(int code, float scale)
    {
        if (scale <= 0f)
            scale = 1f;
        Vector2 c = Center;
        if (code is AxisX or AxisY or AxisZ)
        {
            Vector2 direction = AxisMotion(code).Direction;
            return c + direction * AxisReach(direction, scale);
        }

        // Yaw: out from the middle of the left edge. Pitch: out from the middle of the bottom edge. Both turn with the picture.
        // (Not the right edge: in Global space the red X arrow runs along the horizontal through the centre and landed on a right-edge handle.)
        Vector2 middle = YawFrom(code);
        Vector2 outward = middle - c;
        float length = outward.Length();
        outward = length < 0.001f ? new Vector2(code == YawHandle ? 1f : 0f, code == YawHandle ? 0f : 1f) : outward / length;
        return middle + outward * (RotateStem * scale);
    }

    private Vector2 YawFrom(int code) => code == YawHandle ? (TopLeft + BottomLeft) * 0.5f : (BottomLeft + BottomRight) * 0.5f;

    /// <summary>
    /// How far an axis arrow reaches from the centre: the full length, but never past 3/4 of the way to the box's edge, so on a small element the tip stays
    /// inside the box and cannot land on the rotate / tilt handles that sit just outside it.
    /// </summary>
    private float AxisReach(Vector2 direction, float scale)
    {
        float full = AxisLength * scale;
        float exit = ExitDistance(direction);
        if (exit <= 0f)
            return full;
        return MathF.Min(full, MathF.Max(18f * scale, exit * 0.75f));
    }

    /// <summary>How far a ray from the centre in a direction travels before it leaves the box (its silhouette for a 3D object); 0 when it does not.</summary>
    private float ExitDistance(Vector2 direction)
    {
        Vector2 c = Center;
        Vector2[] poly = IsVolume ? Members[0].Hull! : new[] { TopLeft, TopRight, BottomRight, BottomLeft };
        float best = 0f;
        for (int i = 0; i < poly.Length; i++)
        {
            Vector2 a = poly[i], e = poly[(i + 1) % poly.Length] - a;
            float denominator = direction.X * e.Y - direction.Y * e.X;
            if (MathF.Abs(denominator) < 1e-6f)
                continue;
            Vector2 ca = a - c;
            float t = (ca.X * e.Y - ca.Y * e.X) / denominator;
            float u = (ca.X * direction.Y - ca.Y * direction.X) / denominator;
            if (t > 0f && u >= 0f && u <= 1f && t > best)
                best = t;
        }
        return best;
    }

    /// <summary>The 3D handle under the window pixel, or -1. Only the handles of the switched-on controls are tested.</summary>
    public int HitExtra(float x, float y, float scale, ScreenElementControlType controls)
    {
        if (scale <= 0f)
            scale = 1f;
        Vector2 p = new(x, y);
        float reach = HandleHitRadius * scale;
        // The move arrows are tested first: where an arrow and a tilt handle overlap, the arrow wins
        int[] codes = [];
        if ((controls & ScreenElementControlType.Move) != 0)
            codes = [AxisZ, AxisX, AxisY];
        if ((controls & ScreenElementControlType.Rotate) != 0)
            codes = [.. codes, YawHandle, PitchHandle];

        foreach (int code in codes)
        {
            if (Vector2.Distance(ExtraHandlePosition(code, scale), p) <= reach)
                return code;
        }
        return -1;
    }

    /// <summary>Where the round rotate handle sits: out from the middle of the top edge, away from the centre, so it turns with the picture.</summary>
    public Vector2 RotateHandlePosition(float scale)
    {
        if (scale <= 0f)
            scale = 1f;
        Vector2 topMiddle = (TopLeft + TopRight) * 0.5f;
        Vector2 outward = topMiddle - Center;
        float length = outward.Length();
        outward = length < 0.001f ? new Vector2(0f, -1f) : outward / length;
        return topMiddle + outward * (RotateStem * scale);
    }

    /// <summary>True when the window pixel is on the rotate handle.</summary>
    public bool HitRotate(float x, float y, float scale)
    {
        if (scale <= 0f)
            scale = 1f;
        return Vector2.Distance(RotateHandlePosition(scale), new Vector2(x, y)) <= HandleHitRadius * scale;
    }

    private const float RotateStem = 26f;   // device pixels between the top edge and the rotate handle

    /// <summary>A corner of the picture's box (0 = top left, 1 = top right, 2 = bottom right, 3 = bottom left).</summary>
    public Vector2 Corner(int index) => index switch
    {
        0 => TopLeft,
        1 => TopRight,
        2 => BottomRight,
        _ => BottomLeft,
    };

    private const float HandleHitRadius = 9f;   // device pixels around a corner that grab the handle
    private const float HandleHalfSize = 4.5f;  // half the side of the drawn square handle, device pixels

    private static float Side(Vector2 a, Vector2 b, Vector2 p) => (b.X - a.X) * (p.Y - a.Y) - (b.Y - a.Y) * (p.X - a.X);

    /// <summary>Changes whenever the box moves by a pixel or the highlight changes: lets the viewer skip re-sending an unchanged overlay.</summary>
    public int Fingerprint(bool highlighted, ScreenElementControlType controls, int hotHandle, int snapDots = NoSnapDots)
    {
        HashCode h = new();
        h.Add(snapDots);
        h.Add(IsOrientedBox);
        h.Add(Space);
        h.Add(Clip.Id);
        h.Add(highlighted);
        h.Add((int)controls);
        h.Add(hotHandle);
        AddCorner(ref h, TopLeft);
        AddCorner(ref h, TopRight);
        AddCorner(ref h, BottomRight);
        AddCorner(ref h, BottomLeft);
        if (PivotScreen is { } pivot)
            AddCorner(ref h, pivot);
        if (Box is { } box)
        {
            foreach (Vector2 corner in box)
                AddCorner(ref h, corner);
            if (SingleInfo!.Pins is { } pins)
            {
                foreach (Vector2 corner in pins)
                    AddCorner(ref h, corner);
            }
        }
        if (IsGroup)
        {
            h.Add(Members.Count);
            foreach (GizmoMember m in Members)
            {
                h.Add(m.Clip.Id);
                AddCorner(ref h, m.TopLeft);
                AddCorner(ref h, m.TopRight);
                AddCorner(ref h, m.BottomRight);
                AddCorner(ref h, m.BottomLeft);
                if (m.Info?.Pivot is { } memberPivot)
                    AddCorner(ref h, memberPivot);
                if (m.Info?.Box is { } memberBox)
                {
                    foreach (Vector2 corner in memberBox)
                        AddCorner(ref h, corner);
                }
            }
        }
        return h.ToHashCode();
    }

    private static void AddCorner(ref HashCode h, Vector2 c)
    {
        h.Add((int)MathF.Round(c.X * 4f)); // quarter pixels
        h.Add((int)MathF.Round(c.Y * 4f));
    }

    // ---- drawing ----

    private static readonly Vector4 Accent = new(0.27f, 0.62f, 1.0f, 1.0f);
    private static readonly Vector4 TemplateAccent = new(0.20f, 0.85f, 0.96f, 1.0f);
    private static readonly Vector4 TemplateFill = new(0.14f, 0.78f, 0.90f, 0.16f);
    private static readonly Vector4 TemplateFillHot = new(0.14f, 0.78f, 0.90f, 0.26f);
    private static readonly Vector4 Shadow = new(0f, 0f, 0f, 0.6f);
    private static readonly Vector4 Fill = new(1f, 1f, 1f, 0.10f);
    private static readonly Vector4 PinColor = new(1.0f, 0.72f, 0.20f, 1.0f);

    /// <summary>The corner pin works on one picture at a time: a single clip, and one that has pin points (4 on a flat picture, 8 on a 3D object).</summary>
    public bool CanPin => !IsGroup && CornerPin.KeysFor(Clip.Type).Count > 0;

    /// <summary>Pass as <c>snapDots</c> when the pivot snap points should not be drawn.</summary>
    public const int NoSnapDots = -2;

    private static readonly Vector4 PivotColor = new(0.20f, 0.88f, 0.80f, 1.0f);

    /// <summary>
    /// Appends the quads that draw the controls: a soft fill while the picture is hovered / dragged (Move), the outline of the picture (dark underlay +
    /// bright line, so it reads on any picture), a cross at the centre (Move), square handles (Resize), diamonds on the corners (Corner Pin),
    /// the roll / tilt handles (Rotate) and the pivot marker (Pivot). A real 3D object gets a real 3D box: its edges, a handle on each of its 8 corners
    /// and 6 faces, 8 corner pin diamonds.
    /// <paramref name="highlighted"/> = the body is hot, <paramref name="hotHandle"/> = the handle that is hovered / dragged (-1: none) of control type <paramref name="hotType"/>.
    /// <paramref name="snapDots"/> = <see cref="NoSnapDots"/> for none, otherwise draw the pivot snap points and highlight that one (-1: none highlighted).
    /// <paramref name="scale"/> = the window's DPI scale (line widths are in device pixels).
    /// </summary>
    public void AppendQuads(List<OverlayQuad> into, bool highlighted, float scale, ScreenElementControlType controls, int hotHandle,
        ScreenElementControlType hotType = ScreenElementControlType.None, int snapDots = NoSnapDots)
    {
        if (scale <= 0f)
            scale = 1f;

        bool move = (controls & ScreenElementControlType.Move) != 0;
        bool resize = (controls & ScreenElementControlType.Resize) != 0;
        bool rotate = (controls & ScreenElementControlType.Rotate) != 0;
        bool pin = (controls & ScreenElementControlType.CornerPin) != 0 && CanPin; // the corner pin handles belong to ONE picture, not to a group's bounds
        bool pivot = (controls & ScreenElementControlType.Pivot) != 0 && CanPivot;
        if (!move && !resize && !rotate && !pin && !pivot)
            return;

        // The hot handle belongs to one control type: a resize square, a pin diamond or the pivot
        int resizeHot = hotType == ScreenElementControlType.Resize ? hotHandle : -1;
        int pinHot = hotType == ScreenElementControlType.CornerPin ? hotHandle : -1;
        bool pivotHot = hotType == ScreenElementControlType.Pivot;
        bool volume = IsVolume;

        bool isTemplate = !IsGroup && Clip.Type == ClipType.Template;
        Vector4 outlineColor = isTemplate ? TemplateAccent : Accent;

        if (isTemplate)
        {
            Vector4 tf = highlighted ? TemplateFillHot : TemplateFill;
            into.Add(new OverlayQuad(TopLeft, TopRight, BottomRight, BottomLeft, tf.X, tf.Y, tf.Z, tf.W));
        }
        else if (move && highlighted)
        {
            if (volume)
            {
                // Only the faces that look at the viewer get the soft fill
                bool[] faces = FaceVisible;
                for (int f = 0; f < BoxFaces.Length; f++)
                {
                    if (!faces[f])
                        continue;
                    int[] face = BoxFaces[f];
                    into.Add(new OverlayQuad(Box![face[0]], Box[face[1]], Box[face[2]], Box[face[3]], Fill.X, Fill.Y, Fill.Z, Fill.W));
                }
            }
            else
            {
                into.Add(new OverlayQuad(TopLeft, TopRight, BottomRight, BottomLeft, Fill.X, Fill.Y, Fill.Z, Fill.W));
            }
        }

        // A group: a thin outline around each picture; the bounds below are what the handles belong to
        if (IsGroup)
        {
            foreach (GizmoMember member in Members)
            {
                if (member.Clip.Type == ClipType.Template)
                    into.Add(new OverlayQuad(member.TopLeft, member.TopRight, member.BottomRight, member.BottomLeft, TemplateFill.X, TemplateFill.Y, TemplateFill.Z, TemplateFill.W));
                AppendBoxOutline(into, member, scale, false);
            }
        }

        Vector2 c = Center;
        float arm = 9f * scale;

        // Dark underlay first, bright line on top
        AppendBodyOutline(into, 4f * scale, Shadow);
        if (move)
        {
            AppendLine(into, new Vector2(c.X - arm, c.Y), new Vector2(c.X + arm, c.Y), 4f * scale, Shadow);
            AppendLine(into, new Vector2(c.X, c.Y - arm), new Vector2(c.X, c.Y + arm), 4f * scale, Shadow);
        }

        AppendBodyOutline(into, 2f * scale, outlineColor);
        if (move)
        {
            AppendLine(into, new Vector2(c.X - arm, c.Y), new Vector2(c.X + arm, c.Y), 2f * scale, outlineColor);
            AppendLine(into, new Vector2(c.X, c.Y - arm), new Vector2(c.X, c.Y + arm), 2f * scale, outlineColor);
        }

        if (resize)
        {
            if (volume)
            {
                // 8 corners (scale all three axes) and 6 face centres (scale that one axis); handles on faces turned away are left out
                for (int i = 0; i < BoxHandleCount; i++)
                {
                    if (BoxHandleVisible(i))
                        AppendHandle(into, BoxHandlePoint(i), HandleHalfSize * scale, i == resizeHot);
                }
            }
            else
            {
                // Four corners and the four side middles
                for (int i = 0; i < HandleCount; i++)
                    AppendHandle(into, HandlePoint(i), HandleHalfSize * scale, i == resizeHot);
            }
        }

        if (pin)
        {
            // Once a 3D object's points are moved, the box they make is drawn thin in the pin colour
            if (volume && SingleInfo!.PinsMoved)
                AppendWire(into, SingleInfo.Pins!, FaceVisible, 1.5f * scale, PinColor, true);

            // A diamond (not a square like Resize) in its own colour: 4 on a flat picture, 8 on a 3D object (the ones behind it dimmed)
            for (int i = 0; i < PinCount; i++)
            {
                bool hidden = volume && !CornerVisible(i);
                float r = (HandleHalfSize + 2f + (i == pinHot ? 1.5f : 0f)) * scale;
                Vector4 color = i == pinHot ? Accent : hidden ? new Vector4(PinColor.X, PinColor.Y, PinColor.Z, 0.6f) : PinColor;
                Vector4 shade = hidden ? new Vector4(0f, 0f, 0f, 0.3f) : Shadow;
                AppendDiamond(into, PinPoint(i), r + 1.5f * scale, shade);
                AppendDiamond(into, PinPoint(i), r, color);
            }
        }

        if (rotate)
        {
            // A stem from the middle of the top edge to a round handle (drawn as an octagon-ish diamond pair so it reads as round)
            Vector2 topMiddle = (TopLeft + TopRight) * 0.5f;
            Vector2 knob = RotateHandlePosition(scale);
            AppendLine(into, topMiddle, knob, 4f * scale, Shadow);
            AppendLine(into, topMiddle, knob, 2f * scale, Accent);
            bool hot = hotHandle == RotateHandle;
            float r = (HandleHalfSize + 1f) * scale;
            AppendDiamond(into, knob, r + 1.5f * scale, Shadow);
            AppendDiamond(into, knob, r, hot ? Accent : new Vector4(1f, 1f, 1f, 1f));
            AppendSquare(into, knob, r * 0.72f + 1.5f * scale, Shadow);
            AppendSquare(into, knob, r * 0.72f, hot ? Accent : new Vector4(1f, 1f, 1f, 1f));

            if (HasDepthControls)
            {
                // Yaw (green: turns around the vertical axis) and pitch (red: around the horizontal axis), same look as the roll handle
                AppendTiltHandle(into, YawHandle, scale, hotHandle == YawHandle);
                AppendTiltHandle(into, PitchHandle, scale, hotHandle == PitchHandle);
            }
        }

        if (move && HasDepthControls)
        {
            AppendAxis(into, AxisX, new Vector4(1.0f, 0.32f, 0.32f, 1f), scale, hotHandle == AxisX);
            AppendAxis(into, AxisY, new Vector4(0.35f, 0.85f, 0.35f, 1f), scale, hotHandle == AxisY);
            AppendAxis(into, AxisZ, new Vector4(0.30f, 0.55f, 1.0f, 1f), scale, hotHandle == AxisZ);
        }

        if (pivot && PivotScreen is { } pivotPoint)
        {
            // While Shift is held the places the pivot snaps to show up as dots
            if (snapDots != NoSnapDots)
            {
                IReadOnlyList<PivotSnap> snaps = SingleInfo!.Snaps;
                for (int i = 0; i < snaps.Count; i++)
                {
                    bool target = i == snapDots;
                    float half = (target ? 4.5f : 3f) * scale;
                    AppendSquare(into, snaps[i].Screen, half + 1.2f * scale, Shadow);
                    AppendSquare(into, snaps[i].Screen, half, target ? Accent : new Vector4(1f, 1f, 1f, 0.95f));
                }
            }

            AppendPivotMarker(into, pivotPoint, scale, pivotHot);
        }
        else if (pivot)
        {
            // Several clips: each one's own pivot, all dragged together
            foreach (Vector2 each in ElementPivots)
                AppendPivotMarker(into, each, scale, pivotHot);
        }
    }

    /// <summary>The pivot marker: a crosshair with a diamond target, in its own teal so it is not mistaken for the Move cross.</summary>
    private static void AppendPivotMarker(List<OverlayQuad> into, Vector2 p, float scale, bool hot)
    {
        Vector4 color = hot ? Accent : PivotColor;
        float arm = 14f * scale;
        AppendLine(into, new Vector2(p.X - arm, p.Y), new Vector2(p.X + arm, p.Y), 4f * scale, Shadow);
        AppendLine(into, new Vector2(p.X, p.Y - arm), new Vector2(p.X, p.Y + arm), 4f * scale, Shadow);
        AppendLine(into, new Vector2(p.X - arm, p.Y), new Vector2(p.X + arm, p.Y), 2f * scale, color);
        AppendLine(into, new Vector2(p.X, p.Y - arm), new Vector2(p.X, p.Y + arm), 2f * scale, color);
        float r = (HandleHalfSize + 2f) * scale;
        AppendDiamond(into, p, r + 1.5f * scale, Shadow);
        AppendDiamond(into, p, r, color);
        AppendDiamond(into, p, r * 0.5f, Shadow);
    }

    /// <summary>The edges of the 3D box (edges between two faces turned away are drawn dim and thin, so the box reads as solid).</summary>
    private static void AppendWire(List<OverlayQuad> into, Vector2[] box, bool[] faceVisible, float thickness, Vector4 color, bool includeHidden)
    {
        foreach (BoxEdge e in BoxEdges)
        {
            bool visible = faceVisible[e.FaceA] || faceVisible[e.FaceB];
            if (visible)
                AppendLine(into, box[e.A], box[e.B], thickness, color);
            else if (includeHidden)
                AppendLine(into, box[e.A], box[e.B], thickness * 0.6f, new Vector4(color.X, color.Y, color.Z, color.W * 0.45f));
        }
    }

    /// <summary>The outline of this gizmo's own box: the 3D box of a 3D object, otherwise the (possibly rotated) rectangle.</summary>
    private void AppendBodyOutline(List<OverlayQuad> into, float thickness, Vector4 color)
    {
        if (IsVolume)
            AppendWire(into, Box!, FaceVisible, thickness, color, color != Shadow);
        else
            AppendOutline(into, thickness, color);
    }

    private void AppendTiltHandle(List<OverlayQuad> into, int code, float scale, bool hot)
    {
        Vector2 from = YawFrom(code);
        Vector2 knob = ExtraHandlePosition(code, scale);
        Vector4 tint = code == YawHandle ? new Vector4(0.35f, 0.85f, 0.35f, 1f) : new Vector4(1.0f, 0.32f, 0.32f, 1f);
        AppendLine(into, from, knob, 4f * scale, Shadow);
        AppendLine(into, from, knob, 2f * scale, tint);
        float r = (HandleHalfSize + 1f) * scale;
        AppendDiamond(into, knob, r + 1.5f * scale, Shadow);
        AppendDiamond(into, knob, r, hot ? Accent : tint);
    }

    /// <summary>One axis arrow of the 3D Move control: a line from the centre to a coloured square tip.</summary>
    private void AppendAxis(List<OverlayQuad> into, int code, Vector4 color, float scale, bool hot)
    {
        Vector2 tip = ExtraHandlePosition(code, scale);
        AppendLine(into, Center, tip, 4f * scale, Shadow);
        AppendLine(into, Center, tip, 2f * scale, color);
        float half = (HandleHalfSize + (hot ? 1.5f : 0f)) * scale;
        AppendSquare(into, tip, half + 1.5f * scale, Shadow);
        AppendSquare(into, tip, half, hot ? new Vector4(1f, 1f, 1f, 1f) : color);
    }

    private static void AppendDiamond(List<OverlayQuad> into, Vector2 c, float r, Vector4 color)
    {
        into.Add(new OverlayQuad(
            new Vector2(c.X, c.Y - r), new Vector2(c.X + r, c.Y),
            new Vector2(c.X, c.Y + r), new Vector2(c.X - r, c.Y),
            color.X, color.Y, color.Z, color.W));
    }

    /// <summary>A small axis-aligned square on a corner: dark frame, then white (accent while hot) inside.</summary>
    private static void AppendHandle(List<OverlayQuad> into, Vector2 p, float half, bool hot)
    {
        AppendSquare(into, p, half + 1.5f * (half / HandleHalfSize), Shadow);
        AppendSquare(into, p, half, hot ? Accent : new Vector4(1f, 1f, 1f, 1f));
    }

    private static void AppendSquare(List<OverlayQuad> into, Vector2 c, float half, Vector4 color)
    {
        into.Add(new OverlayQuad(
            new Vector2(c.X - half, c.Y - half), new Vector2(c.X + half, c.Y - half),
            new Vector2(c.X + half, c.Y + half), new Vector2(c.X - half, c.Y + half),
            color.X, color.Y, color.Z, color.W));
    }

    private static readonly Vector4 MemberColor = new(0.27f, 0.62f, 1.0f, 0.55f);
    private static readonly Vector4 MarqueeFill = new(0.27f, 0.62f, 1.0f, 0.14f);

    /// <summary>The outline of one picture's box: thin and dim for a member of a group, thicker and bright for a clip a marquee is about to pick.</summary>
    public static void AppendBoxOutline(List<OverlayQuad> into, GizmoMember box, float scale, bool bright)
    {
        if (scale <= 0f)
            scale = 1f;
        float thickness = (bright ? 2.5f : 1.5f) * scale;
        Vector4 color = bright ? Accent : MemberColor;
        if (box.Info?.Box is { } wire)
        {
            AppendWire(into, wire, FaceVisibility(wire), thickness, color, true);
            return;
        }
        AppendLine(into, box.TopLeft, box.TopRight, thickness, color);
        AppendLine(into, box.TopRight, box.BottomRight, thickness, color);
        AppendLine(into, box.BottomRight, box.BottomLeft, thickness, color);
        AppendLine(into, box.BottomLeft, box.TopLeft, thickness, color);
    }

    /// <summary>The rubber band of a marquee drag between two window pixels: a soft fill and a thin outline.</summary>
    public static void AppendMarquee(List<OverlayQuad> into, Vector2 a, Vector2 b, float scale)
    {
        if (scale <= 0f)
            scale = 1f;
        Vector2 min = Vector2.Min(a, b), max = Vector2.Max(a, b);
        Vector2 tr = new(max.X, min.Y), bl = new(min.X, max.Y);
        into.Add(new OverlayQuad(min, tr, max, bl, MarqueeFill.X, MarqueeFill.Y, MarqueeFill.Z, MarqueeFill.W));
        AppendLine(into, min, tr, 1.5f * scale, Accent);
        AppendLine(into, tr, max, 1.5f * scale, Accent);
        AppendLine(into, max, bl, 1.5f * scale, Accent);
        AppendLine(into, bl, min, 1.5f * scale, Accent);
    }

    private static readonly Vector4 GuideColor = new(1.0f, 0.25f, 0.85f, 0.95f);

    /// <summary>The snap guides: a thin line along every edge / centre line the dragged element is currently snapped to.</summary>
    public static void AppendGuides(List<OverlayQuad> into, IReadOnlyList<SnapGuide> guides, float scale)
    {
        if (scale <= 0f)
            scale = 1f;
        foreach (SnapGuide g in guides)
        {
            Vector2 a = g.Vertical ? new Vector2(g.Position, g.From) : new Vector2(g.From, g.Position);
            Vector2 b = g.Vertical ? new Vector2(g.Position, g.To) : new Vector2(g.To, g.Position);
            AppendLine(into, a, b, 1.5f * scale, GuideColor);
        }
    }

    private static readonly Vector4 ActionSafeColor = new(1.0f, 1.0f, 1.0f, 0.55f);
    private static readonly Vector4 TitleSafeColor = new(1.0f, 1.0f, 1.0f, 0.40f);
    private static readonly Vector4 CrosshairColor = new(1.0f, 1.0f, 1.0f, 0.65f);

    /// <summary>Viewport safe margins: Action Safe (90% = 5% inset), Title Safe (80% = 10% inset), and a small centre crosshair.</summary>
    public static void AppendSafeGuides(List<OverlayQuad> into, float left, float top, float width, float height, float scale)
    {
        if (width <= 1f || height <= 1f)
            return;
        if (scale <= 0f)
            scale = 1f;

        float t = 1.0f * scale;
        AppendRect(into, left + width * 0.05f, top + height * 0.05f, width * 0.90f, height * 0.90f, t, ActionSafeColor);
        AppendRect(into, left + width * 0.10f, top + height * 0.10f, width * 0.80f, height * 0.80f, t, TitleSafeColor);

        float cx = left + width * 0.5f;
        float cy = top + height * 0.5f;
        float arm = MathF.Max(6f * scale, MathF.Min(width, height) * 0.02f);
        AppendLine(into, new Vector2(cx - arm, cy), new Vector2(cx + arm, cy), t, CrosshairColor);
        AppendLine(into, new Vector2(cx, cy - arm), new Vector2(cx, cy + arm), t, CrosshairColor);
    }

    private static void AppendRect(List<OverlayQuad> into, float x, float y, float w, float h, float thickness, Vector4 color)
    {
        Vector2 tl = new(x, y), tr = new(x + w, y), br = new(x + w, y + h), bl = new(x, y + h);
        AppendLine(into, tl, tr, thickness, color);
        AppendLine(into, tr, br, thickness, color);
        AppendLine(into, br, bl, thickness, color);
        AppendLine(into, bl, tl, thickness, color);
    }

    private void AppendOutline(List<OverlayQuad> into, float thickness, Vector4 color)
    {
        AppendLine(into, TopLeft, TopRight, thickness, color);
        AppendLine(into, TopRight, BottomRight, thickness, color);
        AppendLine(into, BottomRight, BottomLeft, thickness, color);
        AppendLine(into, BottomLeft, TopLeft, thickness, color);
    }

    /// <summary>A straight line as a thin quad. The ends overshoot by half the thickness so the corners of an outline join up.</summary>
    private static void AppendLine(List<OverlayQuad> into, Vector2 a, Vector2 b, float thickness, Vector4 color)
    {
        Vector2 d = b - a;
        float length = d.Length();
        if (length < 0.001f)
            return;

        d /= length;
        Vector2 n = new Vector2(-d.Y, d.X) * (thickness * 0.5f);
        Vector2 ext = d * (thickness * 0.5f);
        Vector2 a2 = a - ext;
        Vector2 b2 = b + ext;
        into.Add(new OverlayQuad(a2 + n, b2 + n, b2 - n, a2 - n, color.X, color.Y, color.Z, color.W));
    }
}
