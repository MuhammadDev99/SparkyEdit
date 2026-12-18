namespace SparkyEdit.SceneViewerPanel;

using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.ViewerPanel;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

public sealed partial class SceneViewerPanelControl
{
    private enum Tool { Move, Rotate, Scale, Pin, Origin }

    private Tool _tool = Tool.Move;
    private bool _median = true;   // Pivot: Median (default, like the reference) / Individual
    private bool _local;           // Space: World (default) / Local
    private bool _snap;
    private bool _ctrlHeld, _shiftHeld; // the modifier keys right now (from the mouse messages and the window's key events)
    private int _originSnap = -1;       // Origin tool, Shift held: the snap point (of OriginSnapPoints) the drag is on, or -1

    // The snap units (kept while the program runs, so a new Scene Viewer window starts with what was set last): Move = world units, Rotate = degrees, Scale = a step of the scale factor
    // (they live in SceneSettings, where the Scene Settings window edits them)
    private static float _snapMove { get => SceneSettings.SnapMove; set => SceneSettings.SnapMove = value; }
    private static float _snapRotate { get => SceneSettings.SnapRotate; set => SceneSettings.SnapRotate = value; }
    private static float _snapScale { get => SceneSettings.SnapScale; set => SceneSettings.SnapScale = value; }
    private static readonly float[] MoveLadder = [0.01f, 0.05f, 0.1f, 0.25f, 0.5f, 1f, 2f];
    private static readonly float[] RotateLadder = [1f, 5f, 10f, 15f, 22.5f, 30f, 45f, 90f];
    private static readonly float[] ScaleLadder = [0.01f, 0.05f, 0.1f, 0.25f, 0.5f];

    /// <summary>One step up (+1) or down (-1) the ladder of snap units, from the nearest rung.</summary>
    private static float Step(float[] ladder, float value, int direction)
    {
        int nearest = 0;
        for (int i = 1; i < ladder.Length; i++)
        {
            if (MathF.Abs(ladder[i] - value) < MathF.Abs(ladder[nearest] - value))
                nearest = i;
        }
        return ladder[Math.Clamp(nearest + direction, 0, ladder.Length - 1)];
    }
    private int _hoverHandle = -1; // gizmo handle under the mouse (Pin tool: 100 + n = pin n)
    private int _pinSel = 7;       // Pin tool: the pin last clicked (the one whose value the drag shows), like the reference
    private readonly HashSet<int> _pinSet = []; // Pin tool: every selected pin of the primary clip (click = one, Shift / Ctrl + click toggles, Shift + marquee boxes several)

    /// <summary>The selected pins of a clip, in order: the marquee / Shift selection, or just the pin that was clicked last.</summary>
    private List<int> SelectedPins(Item item)
    {
        int count = CornerPin.KeysFor(item.Clip.Type).Count;
        List<int> pins = [.. _pinSet.Where(i => i >= 0 && i < count).OrderBy(i => i)];
        if (pins.Count == 0)
            pins.Add(PinIndex(item));
        return pins;
    }

    /// <summary>The pin that carries the scrub session of a Pin drag (its value is the one shown): the last clicked one when it is selected.</summary>
    private int AnchorPin(Item item, List<int> pins) => pins.Contains(PinIndex(item)) ? PinIndex(item) : pins[0];
    private string _selKey = string.Empty;

    // The group box of a multi selection (Median pivot) is rigid: it keeps the orientation the group was rotated to. _groupRot = what earlier rotations
    // turned it by, _dragRot = the rotation of the drag in progress. The box is the tight box around the clips in that frame, so it turns with them and never wobbles.
    private Matrix4x4 _groupRot = Matrix4x4.Identity, _dragRot = Matrix4x4.Identity;

    private const int PinHandleBase = 100;

    private Matrix4x4 GroupFrame() => _groupRot * _dragRot;

    // The smallest volume box is fitted ONCE, when a selection starts (ResetGroupBox), on the clips' points in the group's own frame. After that its axes are kept:
    // moving, rotating and scaling the group never re-orient it, so an axis handle always means the same axis and stretching one never turns into another.
    // Only the extents along those axes follow the clips.
    private Vector3[]? _fitAxes;

    private void ResetGroupBox()
    {
        _groupRot = Matrix4x4.Identity;
        _fitAxes = null;
    }

    private (Vector3[] Axes, Vector3 Lo, Vector3 Hi) GroupBoxFit()
    {
        if (!Matrix4x4.Invert(GroupFrame(), out Matrix4x4 inverse))
            inverse = Matrix4x4.Identity;
        List<Vector3> local = [];
        foreach (Item item in _sel)
        {
            foreach (Vector3 corner in ShapeCorners(item))
                local.Add(Vector3.Transform(corner, inverse));
        }
        if (_fitAxes == null)
            _fitAxes = SceneMath.MinVolumeBox(local).Axes;
        Vector3[] axes = _fitAxes;
        Vector3 lo = new(float.MaxValue), hi = new(float.MinValue);
        foreach (Vector3 p in local)
        {
            Vector3 q = new(Vector3.Dot(p, axes[0]), Vector3.Dot(p, axes[1]), Vector3.Dot(p, axes[2]));
            lo = Vector3.Min(lo, q);
            hi = Vector3.Max(hi, q);
        }
        return (axes, lo, hi);
    }

    /// <summary>The axes of the group box in the world (what the gizmo uses in Local space with several clips and the Median pivot).</summary>
    private Vector3[] GroupBoxWorldAxes()
    {
        Matrix4x4 frame = GroupFrame();
        Vector3[] ax = GroupBoxFit().Axes;
        return [Vector3.Normalize(Vector3.TransformNormal(ax[0], frame)), Vector3.Normalize(Vector3.TransformNormal(ax[1], frame)), Vector3.Normalize(Vector3.TransformNormal(ax[2], frame))];
    }

    // The squares next to the arrows (Move / Origin): 10 = the plane with the X axis as its normal (Y and Z), 11 = normal Y (X and Z), 12 = normal Z (X and Y)
    private const int PlaneIdBase = 10;
    private static readonly int[][] PlaneAxes = [[1, 2], [0, 2], [0, 1]];

    /// <summary>The arrows Move and Origin share. Pin Deform also moves with arrows (of the selected pin), the Origin tool moves the origin with them.</summary>
    private Tool GizmoTool => _tool is Tool.Pin or Tool.Origin ? Tool.Move : _tool;

    /// <summary>The selected pin of an item (a picture has 4 pins, a 3D object 8).</summary>
    private int PinIndex(Item item) => Math.Clamp(_pinSel, 0, Math.Max(0, CornerPin.KeysFor(item.Clip.Type).Count - 1));

    private static Vector4 Col(string hex, float alpha = 1f)
    {
        uint v = Convert.ToUInt32(hex.TrimStart('#'), 16);
        return new Vector4(((v >> 16) & 255) / 255f, ((v >> 8) & 255) / 255f, (v & 255) / 255f, alpha);
    }

    private static readonly Vector4 AxisX = Col("#ef4444"), AxisY = Col("#22c55e"), AxisZ = Col("#3b82f6");
    private static readonly Vector4 HoverColor = Col("#facc15"), SelectColor = Col("#38bdf8"), PinColor = Col("#f97316"), OriginColor = Col("#a78bfa");
    private static readonly Vector4 CenterColorDark = Col("#e5e7eb"), CenterColorLight = Col("#1f2937");
    private static Vector4 CenterColor => global::SparkyEdit.Themes.ThemeColors.IsLight ? CenterColorLight : CenterColorDark;
    private static Vector4 AxisColor(int k) => k == 0 ? AxisX : k == 1 ? AxisY : AxisZ;

    /// <summary>Where the gizmo stands: the median of the selected pivots, its axes (world, or the single clip's own in Local space) and its size in world units (constant on screen).</summary>
    private readonly record struct GizmoFrame(Vector3 Origin, Vector3[] Axes, float Length, bool Any3D);

    /// <summary>The camera clip and a 3D speaker only move and turn: with one selected, the Scale, Pin and Origin tools have no gizmo (and no handles to grab).</summary>
    /// <summary>(Also true while Particle mode is on and a particle clip is selected: the emitter has its own handles, see SceneViewerPanelControl.Particle.cs.)</summary>
    private bool CameraToolBlocked => ((_tool is Tool.Scale or Tool.Pin or Tool.Origin) && _sel.Any(i => i.IsCamera || i.IsSpeaker)) || ParticleToolActive || PoseToolActive;

    private GizmoFrame? Gizmo()
    {
        if (_sel.Count == 0 || CameraToolBlocked)
            return null;
        List<Vector3> points = [];
        bool any3D = false;
        foreach (Item item in _sel)
        {
            points.Add(item.Pos);
            any3D |= item.ThreeD;
        }
        Vector3 origin = SceneMath.Median(points);
        // World: the world axes. Local: one clip = its own axes; several clips = the axes of the group (Median: the turn the group box was given, so far and in the
        // drag in progress; Individual: only the drag in progress, the reference resets it when the mouse is released)
        Vector3[] axes = !_local ? [Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ]
            : _sel.Count == 1 ? SceneMath.AxesOf(_sel[0].Rot)
            : _median ? GroupBoxWorldAxes()
            : SceneMath.AxesOf(_dragRot);
        return new GizmoFrame(origin, axes, 110f * SceneSettings.GizmoSize * _cam.WorldPerPixel(origin), any3D);
    }

    /// <summary>Move / Scale: X and Y always, Z only when a 3D clip is selected. Rotate: all three rings for 3D clips, only the Z ring (in the canvas plane) for flat ones.</summary>
    private static bool AxisVisible(Tool tool, int k, GizmoFrame g)
    {
        if (g.Any3D)
            return true;
        return tool == Tool.Rotate ? k == 2 : k < 2;
    }

    /// <summary>The 8 corners of a unit box: bit 0 = +X, bit 1 = +Y, bit 2 = +Z.</summary>
    private static Vector3[] BoxCorners(Matrix4x4 box)
    {
        Vector3[] p = new Vector3[8];
        for (int i = 0; i < 8; i++)
            p[i] = Vector3.Transform(new Vector3((i & 1) != 0 ? 0.5f : -0.5f, (i & 2) != 0 ? 0.5f : -0.5f, (i & 4) != 0 ? 0.5f : -0.5f), box);
        return p;
    }

    /// <summary>The 4 corners of a unit quad in perimeter order: top left, top right, bottom right, bottom left.</summary>
    private static Vector3[] QuadCorners(Matrix4x4 box) =>
    [
        Vector3.Transform(new Vector3(-0.5f, 0.5f, 0f), box),
        Vector3.Transform(new Vector3(0.5f, 0.5f, 0f), box),
        Vector3.Transform(new Vector3(0.5f, -0.5f, 0f), box),
        Vector3.Transform(new Vector3(-0.5f, -0.5f, 0f), box),
    ];

    /// <summary>True when the clip's Corner Pin bends it (the picture / mesh is then NOT the plain rectangle / box of <see cref="Item.Box"/>).</summary>
    private static bool IsPinned(Item item) => item.IsMesh ? item.Layer.MeshPin != null : item.Layer.FrameModel != null;

    /// <summary>The corners of the shape as it is drawn: the pinned corners of a deformed clip, otherwise the corners of its box / rectangle. (Order is not the same for a deformed box, only use it as a set of points.)</summary>
    private Vector3[] ShapeCorners(Item item)
        => IsPinned(item) ? PinCorners(item) : item.IsMesh ? BoxCorners(item.Box) : QuadCorners(item.Box);

    private static readonly int[][] PinBoxEdgeList = [.. Enumerable.Range(0, 4).SelectMany(i => new[] { new[] { i, (i + 1) % 4 }, new[] { 4 + i, 4 + (i + 1) % 4 }, new[] { i, i + 4 } })];
    private static readonly int[][] BitBoxFaces = [[0, 1, 3, 2], [4, 5, 7, 6], [0, 1, 5, 4], [2, 3, 7, 6], [0, 2, 6, 4], [1, 3, 7, 5]];
    private static readonly int[][] BitBoxEdgeList = [[0, 1], [1, 3], [3, 2], [2, 0], [4, 5], [5, 7], [7, 6], [6, 4], [0, 4], [1, 5], [2, 6], [3, 7]];

    /// <summary>The 12 edges of a box given by its 8 corner pin points (front face, back face, front to back), drawn with depth feedback (see <see cref="DepthBox"/>).</summary>
    private void PinBoxEdges(ViewGeometry geo, Vector3[] c, Vector4 col, float width)
        => DepthBox(geo, c, SceneMath.HexFaces, PinBoxEdgeList, col, width);

    /// <summary>
    /// A box (convex, 8 corners) with feedback for what is in front and what is behind: the faces that look at the camera get a faint tint and their edges are drawn solid
    /// with a soft glow, the edges that only belong to faces turned away (behind the object) are thin, dashed and dim.
    /// </summary>
    private void DepthBox(ViewGeometry geo, Vector3[] c, int[][] faces, int[][] edges, Vector4 col, float width)
    {
        Vector3 middle = Vector3.Zero;
        foreach (Vector3 corner in c)
            middle += corner;
        middle /= c.Length;

        bool[] front = new bool[faces.Length];
        for (int f = 0; f < faces.Length; f++)
        {
            int[] q = faces[f];
            Vector3 centre = (c[q[0]] + c[q[1]] + c[q[2]] + c[q[3]]) * 0.25f;
            Vector3 normal = Vector3.Cross(c[q[1]] - c[q[0]], c[q[2]] - c[q[0]]);
            if (Vector3.Dot(normal, centre - middle) < 0f)
                normal = -normal; // outward
            front[f] = Vector3.Dot(normal, _cam.Eye - centre) > 0f;
            if (front[f])
            {
                Vector4 tint = new(col.X, col.Y, col.Z, 0.07f * col.W);
                geo.Triangle(c[q[0]], c[q[1]], c[q[2]], tint);
                geo.Triangle(c[q[0]], c[q[2]], c[q[3]], tint);
            }
        }

        // the dim back edges first, so the solid front edges are drawn over them where they cross
        Vector4 dim = new(col.X, col.Y, col.Z, 0.38f * col.W);
        Vector4 glow = new(col.X, col.Y, col.Z, 0.16f * col.W);
        foreach (int[] e in edges)
        {
            if (EdgeInFront(faces, front, e))
                continue;
            DashedLine(geo, c[e[0]], c[e[1]], dim, width * 0.75f);
        }
        foreach (int[] e in edges)
        {
            if (!EdgeInFront(faces, front, e))
                continue;
            geo.Line(c[e[0]], c[e[1]], glow, width + 4f);
            geo.Line(c[e[0]], c[e[1]], col, width * 1.15f);
        }
    }

    /// <summary>An edge of a convex box is seen from the camera when one of the faces it belongs to looks at the camera.</summary>
    private static bool EdgeInFront(int[][] faces, bool[] front, int[] edge)
    {
        for (int f = 0; f < faces.Length; f++)
        {
            if (front[f] && faces[f].Contains(edge[0]) && faces[f].Contains(edge[1]))
                return true;
        }
        return false;
    }

    /// <summary>A line made of dashes of about 6 pixels with gaps of about 5 (measured on the screen).</summary>
    private void DashedLine(ViewGeometry geo, Vector3 a, Vector3 b, Vector4 col, float width)
    {
        if (_cam.Project(a) is not { } pa || _cam.Project(b) is not { } pb)
        {
            geo.Line(a, b, col, width);
            return;
        }
        float len = Vector2.Distance(pa, pb);
        int count = Math.Clamp((int)MathF.Round(len / 11f), 1, 200); // one dash + gap is about 11 pixels
        for (int i = 0; i < count; i++)
        {
            float t0 = (float)i / count, t1 = t0 + 6f / 11f / count; // the dash is the first 6/11 of its period
            geo.Line(Vector3.Lerp(a, b, t0), Vector3.Lerp(a, b, t1), col, width);
        }
    }

    private void BoxEdges(ViewGeometry geo, Vector3[] c, Vector4 col, float width)
        => DepthBox(geo, c, BitBoxFaces, BitBoxEdgeList, col, width);

    /// <summary>The points the Origin tool snaps to with Shift: the corners, the middles of the edges, the centres of the faces and the centre (of the deformed shape when it is pinned).</summary>
    private Vector3[] OriginSnapPoints(Item item)
    {
        Vector3[] c = PinCorners(item);
        List<Vector3> pts = [.. c];
        if (c.Length == 4)
        {
            for (int i = 0; i < 4; i++)
                pts.Add((c[i] + c[(i + 1) % 4]) * 0.5f);
            pts.Add((c[0] + c[1] + c[2] + c[3]) * 0.25f);
        }
        else if (c.Length == 8)
        {
            for (int i = 0; i < 4; i++)
            {
                pts.Add((c[i] + c[(i + 1) % 4]) * 0.5f);
                pts.Add((c[4 + i] + c[4 + (i + 1) % 4]) * 0.5f);
                pts.Add((c[i] + c[i + 4]) * 0.5f);
            }
            foreach (int[] f in SceneMath.HexFaces)
                pts.Add((c[f[0]] + c[f[1]] + c[f[2]] + c[f[3]]) * 0.25f);
            Vector3 sum = Vector3.Zero;
            foreach (Vector3 corner in c)
                sum += corner;
            pts.Add(sum / 8f);
        }
        return [.. pts];
    }

    /// <summary>
    /// Which of the <see cref="OriginSnapPoints"/> are on the far side of a box, as the camera sees it: a point is hidden when every face it lies on turns away from the camera.
    /// The centre is inside the box and never counts as hidden. A flat picture has no hidden points.
    /// </summary>
    private bool[] OriginSnapHidden(Item item, Vector3[] points)
    {
        bool[] hidden = new bool[points.Length];
        Vector3[] c = PinCorners(item);
        if (c.Length != 8 || points.Length != 27)
            return hidden;

        Vector3 middle = Vector3.Zero;
        foreach (Vector3 corner in c)
            middle += corner;
        middle /= 8f;

        bool[] faceFront = new bool[6];
        for (int f = 0; f < 6; f++)
        {
            int[] q = SceneMath.HexFaces[f];
            Vector3 centre = (c[q[0]] + c[q[1]] + c[q[2]] + c[q[3]]) * 0.25f;
            Vector3 normal = Vector3.Cross(c[q[1]] - c[q[0]], c[q[2]] - c[q[0]]);
            if (Vector3.Dot(normal, centre - middle) < 0f)
                normal = -normal; // outward
            faceFront[f] = Vector3.Dot(normal, _cam.Eye - centre) > 0f;
        }

        // a corner / edge middle is visible when at least one face that holds it (both of its ends) faces the camera
        bool Visible(params int[] ends)
        {
            for (int f = 0; f < 6; f++)
            {
                if (faceFront[f] && ends.All(e => SceneMath.HexFaces[f].Contains(e)))
                    return true;
            }
            return false;
        }

        for (int i = 0; i < 8; i++)
            hidden[i] = !Visible(i);
        for (int i = 0; i < 4; i++)
        {
            int j = (i + 1) % 4;
            hidden[8 + 3 * i] = !Visible(i, j);
            hidden[9 + 3 * i] = !Visible(4 + i, 4 + j);
            hidden[10 + 3 * i] = !Visible(i, i + 4);
        }
        for (int f = 0; f < 6; f++)
            hidden[20 + f] = !faceFront[f];
        return hidden;
    }

    /// <summary>The snap point nearest to a window pixel, or -1. Points on the far side of the box (<paramref name="hidden"/>) only win when they are much closer than any visible one.</summary>
    private int NearestPoint(Vector3[] points, Vector2 mouse, bool[]? hidden = null)
    {
        int best = -1;
        float bestDist = float.MaxValue;
        for (int i = 0; i < points.Length; i++)
        {
            if (_cam.Project(points[i]) is not { } s)
                continue;
            float d = Vector2.Distance(s, mouse) + (hidden != null && hidden[i] ? 30f : 0f);
            if (d < bestDist)
            {
                bestDist = d;
                best = i;
            }
        }
        return best;
    }

    /// <summary>The corner pin handles of an item in the world: 4 for a picture, 8 for a 3D object, where the Pin points of its Transform effect put them right now.</summary>
    private Vector3[] PinCorners(Item item)
    {
        EffectRef transform = EffectRegistry.Transform.Ref;
        EffectScrubSession? scrub = SessionManager.Instance.Current as EffectScrubSession;
        IReadOnlyList<string> keys = CornerPin.KeysFor(item.Clip.Type);
        Vector3[] corners = new Vector3[keys.Count];
        for (int i = 0; i < keys.Count; i++)
        {
            ParamValue p = SceneBuilder.Param(item.Clip, transform, keys[i], item.Local, scrub);
            corners[i] = keys.Count == 8
                ? Vector3.Transform(new Vector3((float)(p.X - 0.5), (float)(0.5 - p.Y), (float)(p.Z - 0.5)), item.Box)
                : Vector3.Transform(new Vector3((float)(p.X - 0.5), (float)(0.5 - p.Y), 0f), item.Box);
        }
        return corners;
    }

    private void BuildGeometry(int pw, int ph)
    {
        GeoMarkReset();
        Matrix4x4 vp = _cam.ViewProjection;
        _geo0.Begin(vp, pw, ph);
        _geo1.Begin(vp, pw, ph);

        // ---- floor grid (20 x 20, like the reference) and the frame of the project canvas ----
        bool light = global::SparkyEdit.Themes.ThemeColors.IsLight;
        Vector4 gridLine = light ? Col("#d4d4dc") : Col("#27272a"), gridCentre = light ? Col("#94a3b8") : Col("#475569");
        for (int i = -10; SceneSettings.ShowGrid && i <= 10; i++)
        {
            Vector4 c = i == 0 ? gridCentre : gridLine;
            _geo0.Line(new Vector3(-10f, GridY, i), new Vector3(10f, GridY, i), c, 1f);
            _geo0.Line(new Vector3(i, GridY, -10f), new Vector3(i, GridY, 10f), c, 1f);
        }
        float hw = (float)_canvasWorldW / 2f, hh = (float)_canvasWorldH / 2f;
        if (SceneSettings.ShowCanvasFrame)
        {
            Vector4 frameColor = light ? new Vector4(0.12f, 0.14f, 0.18f, 0.55f) : new Vector4(1f, 1f, 1f, 0.55f);
            _geo0.Loop([new Vector3(-hw, hh, 0f), new Vector3(hw, hh, 0f), new Vector3(hw, -hh, 0f), new Vector3(-hw, -hh, 0f)], frameColor, 1.5f);
        }

        GeoMark("grid + canvas frame");

        // ---- the solved scene of a selected video clip: point cloud, camera path, the real camera ----
        BuildCloudGeometry();
        GeoMark("point cloud");

        // ---- the Sun / Light icons (always shown) ----
        DrawPhysical(BuildLightIcons);
        GeoMark("light icons");

        // ---- the 3D speakers (audio clips with the Transform "3D" switch on) ----
        DrawPhysical(BuildSpeakerIcons);
        GeoMark("speaker icons");

        // ---- the camera clip: a camera and the pyramid of what it films ----
        BuildCameraGizmo();
        GeoMark("camera gizmo");

        // ---- selection outlines ----
        foreach (Item item in _sel)
        {
            if (IsEmitterItem(item))
            {
                if (!_particleMode)
                    BuildParticleBox(item); // a particle clip is selected as a BOX around its volume, not as the flat rectangle of a picture (Particle mode draws the emitter itself)
            }
            else if (!item.IsLight && !item.IsCamera && !item.IsSpeaker) // a light's selection is its icon turning blue (BuildLightIcons), the camera's the gizmo (BuildCameraGizmo), a speaker's its icon (BuildSpeakerIcons)
                BuildOutline(item);
        }
        GeoMark("selection outlines");

        // ---- the group box: with several clips selected and the Median pivot, one rigid box around all of them (like the reference) ----
        if (_median && _sel.Count > 1)
        {
            Matrix4x4 frame = GroupFrame();
            (Vector3[] ax, Vector3 lo, Vector3 hi) = GroupBoxFit();
            Vector3[] box = new Vector3[8];
            for (int i = 0; i < 8; i++) // same corner order as BoxCorners: bit 0 = +X, bit 1 = +Y, bit 2 = +Z
            {
                float a = (i & 1) != 0 ? hi.X : lo.X, b = (i & 2) != 0 ? hi.Y : lo.Y, c = (i & 4) != 0 ? hi.Z : lo.Z;
                box[i] = Vector3.Transform(ax[0] * a + ax[1] * b + ax[2] * c, frame);
            }
            BoxEdges(_geo1, box, SelectColor, 1.6f);
        }
        GeoMark("group box");

        // ---- the tool ----
        if (_sel.Count > 0 && !CameraToolBlocked)
        {
            if (_tool == Tool.Pin)
            {
                BuildPinCage();
                if (PinGizmo() is { } pinFrame)
                    BuildGizmo(pinFrame); // the move arrows of the selected pin
            }
            else if (Gizmo() is { } g)
            {
                BuildGizmo(g);
            }

            // Drawn after the gizmo so the arrows, squares and centre cube never cover it: where the origin (the Anchor Point) of every selected clip is;
            // with Shift held, the points the origin snaps to
            if (_tool == Tool.Origin)
            {
                int centre = _drag != null ? (_drag.Tool == _tool ? _drag.Handle : -1) : _hoverHandle;
                foreach (Item item in _sel)
                    _geo1.Handle(item.Pos, 15f, centre == 3 ? HoverColor : OriginColor);
                if (_shiftHeld)
                {
                    Vector3[] points = OriginSnapPoints(_sel[0]);
                    bool[] hidden = OriginSnapHidden(_sel[0], points);
                    int lit = _drag != null ? _originSnap : -1;
                    for (int i = 0; i < points.Length; i++)
                    {
                        if (i == lit)
                            _geo1.Handle(points[i], 13f, HoverColor);
                        else if (hidden[i])
                            _geo1.Handle(points[i], 6f, new Vector4(SelectColor.X, SelectColor.Y, SelectColor.Z, 0.3f), 0.25f); // behind the shape: smaller and dim
                        else
                            _geo1.Handle(points[i], 8f, SelectColor);
                    }
                }
            }
        }

        GeoMark("tool gizmo");

        // ---- Particle mode: the emitter of the selected particle clips (its shape, direction and spread), instead of the rectangle of their picture ----
        BuildParticleGeometry();
        GeoMark("particle emitters");

        // ---- Pose mode: the skeleton of the selected rigged models and the rings of the selected bone ----
        BuildPoseGeometry();
        GeoMark("pose bones");

        // ---- the Motion Path tool: the paths of the selected clips, drawn in the scene; the axis line of a G / S / R ----
        BuildPathGeometry();
        BuildModalGuides();
        GeoMark("motion paths");

        // ---- marquee ----
        if (_mode == Mode.Marquee)
        {
            float x0 = MathF.Min(_marqueeStart.X, _marqueeEnd.X), x1 = MathF.Max(_marqueeStart.X, _marqueeEnd.X);
            float y0 = MathF.Min(_marqueeStart.Y, _marqueeEnd.Y), y1 = MathF.Max(_marqueeStart.Y, _marqueeEnd.Y);
            _geo1.ScreenRect(x0, y0, x1, y1, new Vector4(SelectColor.X, SelectColor.Y, SelectColor.Z, 0.15f));
            _geo1.ScreenRectOutline(x0, y0, x1, y1, new Vector4(SelectColor.X, SelectColor.Y, SelectColor.Z, 0.95f), 1.5f);
        }
        GeoMarkEnd();
    }

    private static readonly Vector4 CameraGizmoColor = Col("#f472b6");

    /// <summary>Camera space (the camera at the origin looking down -Z, +Y up, +X right) -> world, for the camera clip at the playhead: View carries the world to the renderer's fixed camera on +Z at Distance. Null without a camera clip.</summary>
    private Matrix4x4? CameraToWorld()
    {
        if (_cameraClip is not { } camera || !Matrix4x4.Invert(camera.View, out Matrix4x4 viewInverse))
            return null;
        return Matrix4x4.CreateTranslation(0f, 0f, (float)camera.Distance) * viewInverse;
    }

    /// <summary>
    /// The camera clip as a gizmo, so it is obvious what the final picture shows: a camera body with a lens at the camera clip's place, the pyramid of its field of view
    /// (solid up to the frame, faint beyond it) and the FRAME itself, the rectangle of the canvas's size at the distance the canvas is from the default camera, with a
    /// little triangle on the top edge for "up". Everything inside the pyramid is in the picture. Selected = blue like any other clip. Drawn only when the timeline
    /// has a camera clip at the playhead (otherwise the plain canvas frame is the picture).
    /// </summary>
    private void BuildCameraGizmo()
    {
        if (!SceneSettings.ShowCameraGizmo || _cameraClip is not { } camera || CameraToWorld() is not { } toWorld)
            return;
        Vector3 W(float x, float y, float z) => Vector3.Transform(new Vector3(x, y, z), toWorld);

        bool selected = _cameraClipSelected;
        Vector4 col = selected ? SelectColor : CameraGizmoColor;
        float hw = (float)_canvasWorldW / 2f, hh = (float)_canvasWorldH / 2f, d = (float)camera.Distance;

        Vector3 apex = W(0f, 0f, 0f);
        Vector3[] frame = [W(-hw, hh, -d), W(hw, hh, -d), W(hw, -hh, -d), W(-hw, -hh, -d)]; // top left, top right, bottom right, bottom left

        // the pyramid: from the lens to the corners of the frame, then fainter beyond it (the camera also films what is behind the canvas)
        const float Beyond = 3f;
        Vector4 solid = col with { W = 0.75f }, faint = col with { W = 0.22f }, glow = col with { W = 0.14f };
        for (int i = 0; i < 4; i++)
        {
            float cx = i is 0 or 3 ? -hw : hw, cy = i < 2 ? hh : -hh;
            if (camera.Perspective)
            {
                _geo1.Line(apex, frame[i], solid, 1.3f);
                _geo1.Line(frame[i], W(cx * Beyond, cy * Beyond, -d * Beyond), faint, 1.1f);
            }
            else
            {
                // orthographic: the rays are parallel, what is filmed is a box the size of the frame
                _geo1.Line(W(cx, cy, 0f), frame[i], solid, 1.3f);
                _geo1.Line(frame[i], W(cx, cy, -d * Beyond), faint, 1.1f);
            }
        }

        // the frame: the edge of the final picture
        float farHw = camera.Perspective ? hw * Beyond : hw, farHh = camera.Perspective ? hh * Beyond : hh;
        Vector3[] far = [W(-farHw, farHh, -d * Beyond), W(farHw, farHh, -d * Beyond), W(farHw, -farHh, -d * Beyond), W(-farHw, -farHh, -d * Beyond)];
        _geo1.Loop(far, faint, 1f);
        if (!camera.Perspective)
            _geo1.Loop([W(-hw, hh, 0f), W(hw, hh, 0f), W(hw, -hh, 0f), W(-hw, -hh, 0f)], solid, 1.3f); // the near end of the box, at the camera
        for (int i = 0; i < 4; i++)
            _geo1.Line(frame[i], frame[(i + 1) % 4], glow, 6f);
        _geo1.Loop(frame, col with { W = 1f }, 2.4f);

        // "up": a triangle standing on the middle of the top edge
        float tri = hh * 0.22f;
        _geo1.Loop([W(-tri, hh, -d), W(tri, hh, -d), W(0f, hh + tri * 1.3f, -d)], col with { W = 1f }, 2f);

        // the camera itself: a constant size on the screen. Lens (a short box) at the apex, body behind it, two film reels on top
        // (a local function so the physical body can be drawn twice: see DrawPhysical)
        void Body(ViewGeometry g)
        {
            float s = 20f * IconPixel(apex, 0.15f / 20f); // the camera body: 0.15 world units a step (about 30 cm long) at actual size
            if (!float.IsFinite(s) || s <= 0f)
                return;
            Vector3[] Box(float x, float y, float z0, float z1)
            {
                Vector3[] c = new Vector3[8];
                for (int i = 0; i < 8; i++)
                    c[i] = W((i & 1) != 0 ? x : -x, (i & 2) != 0 ? y : -y, (i & 4) != 0 ? z1 : z0); // bit 2 = +Z, like BoxCorners (here: towards the back of the camera)
                return c;
            }
            BoxEdges(g, Box(0.38f * s, 0.38f * s, 0f, 0.55f * s), col, 1.6f);          // the lens
            BoxEdges(g, Box(0.8f * s, 0.55f * s, 0.55f * s, 2.0f * s), col, 1.8f);     // the body

            Vector3 ax = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitX, toWorld));
            Vector3 az = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitZ, toWorld));
            float reel = 0.42f * s;
            Circle(g, W(0f, 0.55f * s + reel * 0.1f, 0.95f * s), ax, az, reel, col, 1.5f, 20);
            Circle(g, W(0f, 0.55f * s + reel * 0.1f, 1.7f * s), ax, az, reel, col, 1.5f, 20);
        }
        DrawPhysical(Body);
    }

    /// <summary>How visible a physical icon still is where an object is in front of it (the solid copy is hidden there, this faint copy is not).</summary>
    private const float HiddenGizmoAlpha = 0.3f;

    /// <summary>
    /// Draws a PHYSICAL gizmo (a speaker, a Sun / Light icon, the camera body: things that stand in the scene) twice. Pass 1 is drawn on top of everything, so a faint copy of it
    /// (<see cref="HiddenGizmoAlpha"/>) is always visible, even behind a model; pass 0 is depth tested, so the solid copy is only there where nothing is in front of it.
    /// What is visible looks like before; what is behind something is left as the faint ghost.
    /// </summary>
    private void DrawPhysical(Action<ViewGeometry> build)
    {
        _geo1.AlphaScale = HiddenGizmoAlpha;
        build(_geo1);
        _geo1.AlphaScale = 1f;
        build(_geo0);
    }

    private static readonly Vector4 SunIconColorDark = Col("#fbbf24"), BulbIconColorDark = Col("#fde047");
    private static readonly Vector4 SunIconColorLight = Col("#d97706"), BulbIconColorLight = Col("#ca8a04");
    private static Vector4 SunIconColor => global::SparkyEdit.Themes.ThemeColors.IsLight ? SunIconColorLight : SunIconColorDark;
    private static Vector4 BulbIconColor => global::SparkyEdit.Themes.ThemeColors.IsLight ? BulbIconColorLight : BulbIconColorDark;

    private static void Circle(ViewGeometry geo, Vector3 centre, Vector3 u, Vector3 v, float radius, Vector4 col, float width, int segments = 28)
    {
        Vector3[] ring = new Vector3[segments];
        for (int i = 0; i < segments; i++)
        {
            float a = i * MathF.Tau / segments;
            ring[i] = centre + (u * MathF.Cos(a) + v * MathF.Sin(a)) * radius;
        }
        geo.Loop(ring, col, width);
    }

    /// <summary>
    /// The icon of every Sun / Light clip, a constant size on the screen: a sun is a disc with rays plus arrows showing the way the light travels (turn it with the Rotate
    /// gizmo); a light is a bulb with, when selected, rings showing how far it reaches (its Scale X). Selected = blue, like the outline of any other clip.
    /// </summary>
    private void BuildLightIcons(ViewGeometry g)
    {
        if (!SceneSettings.ShowLightIcons || !_items.Any(i => i.IsLight))
            return;

        Vector3 forward = _cam.Forward;
        Vector3 right = Vector3.Cross(forward, Vector3.UnitY);
        right = right.LengthSquared() < 1e-6f ? Vector3.UnitX : Vector3.Normalize(right);
        Vector3 up = Vector3.Normalize(Vector3.Cross(right, forward));
        EffectScrubSession? scrub = SessionManager.Instance.Current as EffectScrubSession;

        foreach (Item item in _items)
        {
            if (!item.IsLight)
                continue;

            bool selected = _sel.Contains(item);
            Vector4 col = selected ? SelectColor : item.Light == LightKind.Sun ? SunIconColor : BulbIconColor;
            float px = IconPixel(item.Pos, 0.25f / 12f); // a light icon: 0.25 world units across at actual size
            float r = 12f * px;
            Vector3 c = item.Pos;

            Circle(g, c, right, up, r, col, 2f);
            Circle(g, c, right, up, r * 0.45f, col, 1.4f, 16);

            if (item.Light == LightKind.Sun)
            {
                for (int k = 0; k < 8; k++)
                {
                    float a = k * MathF.Tau / 8f;
                    Vector3 d = right * MathF.Cos(a) + up * MathF.Sin(a);
                    g.Line(c + d * (r * 1.4f), c + d * (r * 1.95f), col, 1.6f);
                }

                // the way the light travels: three parallel arrows, from the sun towards what it shines on
                Vector3 travel = -Vector3.Normalize(Vector3.TransformNormal(SceneEnvironment.DefaultKeyLight.Vector, item.Rot));
                Vector3 side = Vector3.Cross(travel, forward);
                side = side.LengthSquared() < 1e-6f ? up : Vector3.Normalize(side);
                float length = 130f * px;
                for (int k = -1; k <= 1; k++)
                {
                    Vector3 from = c + side * (k * r * 0.8f);
                    Vector3 tip = from + travel * length;
                    g.Line(from, tip, col with { W = k == 0 ? 0.95f : 0.55f }, k == 0 ? 1.6f : 1.1f);
                    if (k == 0)
                    {
                        g.Line(tip, tip - travel * (length * 0.14f) + side * (length * 0.07f), col, 1.6f);
                        g.Line(tip, tip - travel * (length * 0.14f) - side * (length * 0.07f), col, 1.6f);
                    }
                }
            }
            else
            {
                for (int k = 0; k < 6; k++)
                {
                    float a = k * MathF.Tau / 6f + 0.3f;
                    Vector3 d = right * MathF.Cos(a) + up * MathF.Sin(a);
                    g.Line(c + d * (r * 1.4f), c + d * (r * 1.8f), col, 1.6f);
                }

                if (selected)
                {
                    // how far the bulb reaches: three rings round it
                    float range = SceneBuilder.BulbRange(item.Clip, item.Local, scrub);
                    Vector4 faint = col with { W = 0.35f };
                    Circle(g, c, Vector3.UnitX, Vector3.UnitY, range, faint, 1.1f, 48);
                    Circle(g, c, Vector3.UnitX, Vector3.UnitZ, range, faint, 1.1f, 48);
                    Circle(g, c, Vector3.UnitY, Vector3.UnitZ, range, faint, 1.1f, 48);
                }
            }
        }
    }

    private static readonly Vector4 SpeakerIconColor = Col("#34d399");

    /// <summary>
    /// World units per "icon pixel" for an icon at <paramref name="at"/>: the size it has on the screen when the icons keep their screen size, or the fixed real size
    /// (<paramref name="actualWorldPerPixel"/>) when Settings > Viewport > "Gizmos at actual size" is on. An icon is drawn in its own pixel sizes times this.
    /// </summary>
    private float IconPixel(Vector3 at, float actualWorldPerPixel) => SceneSettings.ActualSizeIcons ? actualWorldPerPixel : _cam.WorldPerPixel(at);

    /// <summary>A speaker's cabinet is 1.9 of these tall (see BuildSpeakerIcons): this many world units each makes it exactly one metre.</summary>
    private const float SpeakerUnit = (float)ScenePolicy.ModelUnitWorld / 1.9f;

    /// <summary>
    /// The icon of every 3D speaker (an audio clip whose Transform "3D" switch is on), a constant size on the screen: a speaker cabinet with a woofer and a tweeter on its FRONT, which
    /// faces the way the sound is sent (turn it with the Rotate gizmo), and an arrow out of the front. Selected = blue and the cone the sound spreads in is drawn too.
    /// The icon stands where the ray tracer puts the speaker, so moving it moves the sound.
    /// </summary>
    private void BuildSpeakerIcons(ViewGeometry g)
    {
        foreach (Item item in _items)
        {
            if (!item.IsSpeaker)
                continue;

            bool selected = _sel.Contains(item);
            Vector4 col = selected ? SelectColor : SpeakerIconColor;
            float s = 32f * IconPixel(item.Pos, SpeakerUnit / 32f); // actual size: the cabinet is 1 metre tall (1.9 s); otherwise a constant size on the screen, about 40 x 60 pixels
            if (!float.IsFinite(s) || s <= 0f)
                continue;

            Vector3 c = item.Pos;
            Vector3 P(float x, float y, float z) => c + Vector3.TransformNormal(new Vector3(x, y, z), item.Rot);

            // the cabinet (its front is +Z, the way the speaker faces)
            Vector3[] cabinet = new Vector3[8];
            for (int i = 0; i < 8; i++)
                cabinet[i] = P((i & 1) != 0 ? 0.62f * s : -0.62f * s, (i & 2) != 0 ? 0.95f * s : -0.95f * s, (i & 4) != 0 ? 0.5f * s : -0.5f * s);
            BoxEdges(g, cabinet, col, 2.4f);

            // woofer and tweeter on the front face
            Vector3 u = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitX, item.Rot));
            Vector3 v = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitY, item.Rot));
            Circle(g, P(0f, -0.3f * s, 0.5f * s), u, v, 0.4f * s, col, 2f, 24);
            Circle(g, P(0f, -0.3f * s, 0.5f * s), u, v, 0.12f * s, col, 1.2f, 12);
            Circle(g, P(0f, 0.55f * s, 0.5f * s), u, v, 0.2f * s, col, 1.8f, 16);

            // the way it faces: an arrow out of the front
            Vector3 front = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitZ, item.Rot));
            Vector3 from = P(0f, 0f, 0.5f * s);
            float length = 3f * s;
            Vector3 tip = from + front * length;
            g.Line(from, tip, col with { W = 0.9f }, 2.2f);
            g.Line(tip, tip - front * (length * 0.16f) + u * (length * 0.07f), col, 1.6f);
            g.Line(tip, tip - front * (length * 0.16f) - u * (length * 0.07f), col, 1.6f);

            if (selected)
            {
                // the cone the sound spreads in (wider the less directional the speaker is: drawn at a fixed, friendly angle)
                Vector4 faint = col with { W = 0.35f };
                float reach = length * 1.6f, spread = reach * 0.55f;
                Vector3 mid = from + front * reach;
                for (int k = 0; k < 4; k++)
                {
                    float a = k * MathF.Tau / 4f + MathF.PI / 4f;
                    g.Line(from, mid + (u * MathF.Cos(a) + v * MathF.Sin(a)) * spread, faint, 1.1f);
                }
                Circle(g, mid, u, v, spread, faint, 1.1f, 32);
            }
        }
    }

    /// <summary>The selection outline of one clip: the silhouette of a cube / sphere as the free camera sees it, the frame of a picture.</summary>
    private void BuildOutline(Item item)
    {
        if (IsPinned(item))
            BuildOriginalBounds(item); // the undeformed bounds stay visible next to the corner pin bounds (blue outline / orange pin cage)
        if (!item.IsMesh)
        {
            // a corner pinned picture is outlined where it is drawn (the pinned quad), not by its undeformed frame
            _geo1.Loop(IsPinned(item) ? PinCorners(item) : QuadCorners(item.Box), SelectColor, 1.6f);
            return;
        }
        if (item.Layer.MeshPin != null)
        {
            PinBoxEdges(_geo1, PinCorners(item), SelectColor, 1.6f);
            return;
        }
        if (!Matrix4x4.Invert(item.Box, out Matrix4x4 inverse))
        {
            BoxEdges(_geo1, BoxCorners(item.Box), SelectColor, 1.6f);
            return;
        }
        Vector3 eye = Vector3.Transform(_cam.Eye, inverse); // the camera in the object's own space (the unit box / unit sphere)
        if (item.Sphere)
            BuildSphereSilhouette(item, eye);
        else
            BuildCubeSilhouette(item, eye);
    }

    private static readonly Vector4 OriginalBoundsColorDark = Col("#e5e7eb", 0.7f), OriginalBoundsColorLight = Col("#334155", 0.7f);
    private static Vector4 OriginalBoundsColor => global::SparkyEdit.Themes.ThemeColors.IsLight ? OriginalBoundsColorLight : OriginalBoundsColorDark;

    /// <summary>
    /// The bounds of a corner pinned clip as they were before the Corner Pin bent it (its plain frame / box), dashed and light grey, so both the original
    /// bounds and the corner pin bounds can be seen at once.
    /// </summary>
    private void BuildOriginalBounds(Item item)
    {
        if (!item.IsMesh)
        {
            Vector3[] quad = QuadCorners(item.Box);
            for (int i = 0; i < quad.Length; i++)
                DashedLine(_geo1, quad[i], quad[(i + 1) % quad.Length], OriginalBoundsColor, 1.3f);
            return;
        }
        Vector3[] box = BoxCorners(item.Box);
        foreach (int[] e in BitBoxEdgeList)
            DashedLine(_geo1, box[e[0]], box[e[1]], OriginalBoundsColor, 1.3f);
    }

    // The circle where the cone of sight from the eye touches the sphere (exact for a scaled / turned sphere too: it is worked out on the unit sphere, then moved)
    private void BuildSphereSilhouette(Item item, Vector3 eye)
    {
        const float r = 0.5f;
        float d2 = eye.LengthSquared();
        if (d2 <= r * r * 1.0001f)
            return; // the camera is inside the sphere
        float d = MathF.Sqrt(d2);
        Vector3 n = eye / d;
        Vector3 centre = n * (r * r / d);
        float radius = r * MathF.Sqrt(1f - r * r / d2);
        Vector3 u = Vector3.Normalize(Vector3.Cross(n, MathF.Abs(n.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX));
        Vector3 v = Vector3.Cross(n, u);
        Vector3[] ring = new Vector3[RingSegments];
        for (int i = 0; i < RingSegments; i++)
        {
            float a = i * MathF.PI * 2f / RingSegments;
            ring[i] = Vector3.Transform(centre + (u * MathF.Cos(a) + v * MathF.Sin(a)) * radius, item.Box);
        }
        _geo1.Loop(ring, SelectColor, 1.6f);
    }

    // The edges of the cube between a face that looks at the camera and one that looks away
    private void BuildCubeSilhouette(Item item, Vector3 eye)
    {
        Vector3[] c = BoxCorners(item.Box);
        float[] e = [eye.X, eye.Y, eye.Z];
        bool Front(int axis, bool plus) => (plus ? e[axis] : -e[axis]) > 0.5f;
        for (int a = 0; a < 3; a++)
        {
            int b = (a + 1) % 3, k = (a + 2) % 3;
            for (int sb = 0; sb < 2; sb++)
            {
                for (int sk = 0; sk < 2; sk++)
                {
                    int i0 = (sb << b) | (sk << k), i1 = i0 | (1 << a);
                    if (Front(b, sb == 1) != Front(k, sk == 1))
                        _geo1.Line(c[i0], c[i1], SelectColor, 1.6f);
                }
            }
        }
    }

    /// <summary>Where the move arrows of the selected pins stand: on the pin (the middle of several), constant size on screen. World axes, or in Local space the clip's own axes.</summary>
    private GizmoFrame? PinGizmo()
    {
        if (_sel.Count == 0 || _sel[0].IsCamera || _sel[0].IsSpeaker)
            return null;
        Item primary = _sel[0];
        Vector3[] corners = PinCorners(primary);
        if (corners.Length == 0)
            return null;
        List<Vector3> picked = [];
        foreach (int i in SelectedPins(primary))
            picked.Add(corners[Math.Clamp(i, 0, corners.Length - 1)]);
        Vector3 origin = SceneMath.Median(picked);
        Vector3[] axes = _local ? SceneMath.AxesOf(primary.Rot) : [Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ];
        // A picture has 4 flat pin points: they only slide inside the picture's own plane, so the arrow through that plane (blue in Local space) would do nothing and is not shown.
        // Only a 3D object (8 pin points) can have a pin pulled in all three directions.
        return new GizmoFrame(origin, axes, 110f * SceneSettings.GizmoSize * _cam.WorldPerPixel(origin), CornerPin.HasDepth(primary.Clip.Type));
    }

    private void BuildPinCage()
    {
        Item primary = _sel[0];
        Vector3[] corners = PinCorners(primary);
        Vector4 line = new(PinColor.X, PinColor.Y, PinColor.Z, 0.85f);
        if (corners.Length == 8)
        {
            PinBoxEdges(_geo1, corners, line, 1.6f);
        }
        else
        {
            _geo1.Loop(corners, line, 1.6f);
        }

        List<int> selected = SelectedPins(primary);
        int hover = _hoverHandle >= PinHandleBase ? _hoverHandle - PinHandleBase : -1;
        for (int i = 0; i < corners.Length; i++)
            _geo1.Handle(corners[i], 10f, selected.Contains(i) ? SelectColor : i == hover ? HoverColor : PinColor);
    }

    /// <summary>The square of plane handle <paramref name="k"/> (its normal is axis k): between 0.25 and 0.5 of the arrow length along both of its axes.</summary>
    private static Vector3[] PlaneQuad(GizmoFrame g, int k)
    {
        Vector3 a = g.Axes[PlaneAxes[k][0]], b = g.Axes[PlaneAxes[k][1]];
        float lo = 0.25f * g.Length, hi = 0.5f * g.Length;
        return
        [
            g.Origin + a * lo + b * lo,
            g.Origin + a * hi + b * lo,
            g.Origin + a * hi + b * hi,
            g.Origin + a * lo + b * hi,
        ];
    }

    /// <summary>A flat clip has only the square in its own plane (X and Y); a 3D clip has all three.</summary>
    private static bool PlaneVisible(GizmoFrame g, int k) => AxisVisible(Tool.Move, PlaneAxes[k][0], g) && AxisVisible(Tool.Move, PlaneAxes[k][1], g);

    // Handle ids: 0 / 1 / 2 = the X / Y / Z axis (arrow, ring), 3 = the centre (Move: free in the screen plane, Scale: uniform), 10 / 11 / 12 = the squares between the arrows (Move, Origin)
    private void BuildGizmo(GizmoFrame g)
    {
        // a drag that moves the clips by their body (not by a handle of the current tool) lights no handle
        int active = _drag != null ? (_drag.Tool == _tool ? _drag.Handle : -1) : _hoverHandle;
        Vector3 o = g.Origin;
        float L = g.Length;

        switch (GizmoTool)
        {
            case Tool.Move:
                for (int k = 0; k < 3; k++)
                {
                    if (!AxisVisible(Tool.Move, k, g))
                        continue;
                    Vector4 c = active == k ? HoverColor : AxisColor(k);
                    Vector3 neck = o + g.Axes[k] * (L * 0.80f), tip = o + g.Axes[k] * L;
                    _geo1.Line(o, neck, c, 2.6f);
                    _geo1.Cone(neck, tip, L * 0.075f, c);
                }
                if (_tool is Tool.Move or Tool.Origin)
                {
                    // the squares between the arrows: drag one to move in that plane
                    for (int k = 0; k < 3; k++)
                    {
                        if (!PlaneVisible(g, k))
                            continue;
                        Vector4 c = active == PlaneIdBase + k ? HoverColor : AxisColor(k);
                        Vector3[] q = PlaneQuad(g, k);
                        Vector4 fill = new(c.X, c.Y, c.Z, active == PlaneIdBase + k ? 0.55f : 0.32f);
                        _geo1.Triangle(q[0], q[1], q[2], fill);
                        _geo1.Triangle(q[0], q[2], q[3], fill);
                        _geo1.Loop(q, new Vector4(c.X, c.Y, c.Z, 0.95f), 1.5f);
                    }
                }
                if (_tool != Tool.Origin) // in Origin mode the origin marker is the centre handle
                    _geo1.Cube(o, g.Axes[0], g.Axes[1], g.Axes[2], L * 0.06f, active == 3 ? HoverColor : CenterColor);
                break;

            case Tool.Scale:
                for (int k = 0; k < 3; k++)
                {
                    if (!AxisVisible(Tool.Scale, k, g))
                        continue;
                    Vector4 c = active == k ? HoverColor : AxisColor(k);
                    Vector3 tip = o + g.Axes[k] * L;
                    _geo1.Line(o, tip, c, 2.6f);
                    _geo1.Cube(tip, g.Axes[0], g.Axes[1], g.Axes[2], L * 0.055f, c);
                }
                _geo1.Cube(o, g.Axes[0], g.Axes[1], g.Axes[2], L * 0.08f, active == 3 ? HoverColor : CenterColor);
                break;

            case Tool.Rotate:
                foreach (RotateRing ring in RotateRings(g))
                {
                    // like the reference: the hovered / dragged part turns yellow, everything else fades to a quarter (hovering the free rotation highlights all of it)
                    Vector4 c = ring.Color;
                    if (active >= 0)
                    {
                        if (active == ring.Id || active == 3)
                            c = new Vector4(1f, 1f, 0f, 1f);
                        else
                            c.W *= 0.25f;
                    }
                    Vector3[] pts = ring.Points;
                    for (int i = 0; i + 1 < pts.Length; i++)
                        _geo1.Line(pts[i], pts[i + 1], c, 2.6f);
                }
                break;
        }
    }

    // ---------------------------------------------------------------- rotate gizmo (the reference's: three.js TransformControls, size 0.85) ----------------------------------------------------------------

    /// <summary>One line of the rotate gizmo. Id: 0 / 1 / 2 = the X / Y / Z half ring, 3 = the grey free-rotation circle, 4 = the yellow ring around the view axis.</summary>
    private readonly record struct RotateRing(int Id, Vector3[] Points, Vector4 Color);

    /// <summary>The gizmo's unit in world units, as three.js scales it: distance * 1.9 * tan(fov / 2) * size / 4 (so it keeps its size on the screen and follows the window height).</summary>
    private float RotateUnit(GizmoFrame g)
    {
        float dist = Vector3.Distance(_cam.Eye, g.Origin);
        return dist * MathF.Min(1.9f * MathF.Tan(_cam.FovDegrees * SceneMath.Deg2Rad * 0.5f), 7f) * 0.85f / 4f;
    }

    /// <summary>
    /// The rotate gizmo as three.js builds it: a half ring (radius 0.5) per axis that turns around its axis so the half in front of the camera is the one
    /// drawn, a full grey circle (0.5) and a full yellow circle (0.75), both facing the camera.
    /// </summary>
    private List<RotateRing> RotateRings(GizmoFrame g)
    {
        List<RotateRing> rings = [];
        Vector3 toEye = _cam.Eye - g.Origin;
        float dist = toEye.Length();
        if (dist < 1e-6f)
            return rings;
        Vector3 e = toEye / dist;
        float s = RotateUnit(g);
        // Which half of each ring is drawn is worked out from the frame the drag started in, so the halves cannot swap while the clips (and the gizmo with them) turn
        Vector3[] basis = _drag is { Tool: Tool.Rotate } rotating ? rotating.G.Axes : g.Axes;
        float ax = Vector3.Dot(e, basis[0]), ay = Vector3.Dot(e, basis[1]), az = Vector3.Dot(e, basis[2]);

        Vector3 P(float x, float y, float z) => g.Origin + g.Axes[0] * x + g.Axes[1] * y + g.Axes[2] * z;

        // the camera facing frame (Matrix4.lookAt(eye, 0, up))
        Vector3 zc = e;
        Vector3 xc = Vector3.Cross(Vector3.UnitY, zc);
        if (xc.LengthSquared() == 0f)
        {
            zc.Z += 0.0001f;
            zc = Vector3.Normalize(zc);
            xc = Vector3.Cross(Vector3.UnitY, zc);
        }
        xc = Vector3.Normalize(xc);
        Vector3 yc = Vector3.Cross(zc, xc);

        Vector3[] Circle(float radius)
        {
            Vector3[] pts = new Vector3[65];
            for (int i = 0; i <= 64; i++)
            {
                float t = i / 32f * MathF.PI;
                pts[i] = g.Origin + (xc * MathF.Sin(t) + yc * MathF.Cos(t)) * radius;
            }
            return pts;
        }

        if (g.Any3D)
            rings.Add(new RotateRing(3, Circle(0.5f * s), Col("#787878")));

        for (int k = 0; k < 3; k++)
        {
            if (!AxisVisible(Tool.Rotate, k, g))
                continue;
            float r = 0.5f * s;
            float theta = k == 0 ? MathF.Atan2(-ay, az) : k == 1 ? MathF.Atan2(ax, az) : MathF.Atan2(ay, ax);
            Vector3[] pts = new Vector3[33];
            for (int i = 0; i <= 32; i++)
            {
                float t = i / 32f * MathF.PI;
                pts[i] = k switch
                {
                    0 => P(0f, r * MathF.Cos(t + theta), r * MathF.Sin(t + theta)),
                    1 => P(r * MathF.Cos(t - theta), 0f, r * MathF.Sin(t - theta)),
                    _ => P(r * MathF.Sin(t - theta), r * MathF.Cos(t - theta), 0f),
                };
            }
            rings.Add(new RotateRing(k, pts, k == 0 ? new Vector4(1f, 0f, 0f, 1f) : k == 1 ? new Vector4(0f, 1f, 0f, 1f) : new Vector4(0f, 0f, 1f, 1f)));
        }

        if (g.Any3D)
            rings.Add(new RotateRing(4, Circle(0.75f * s), new Vector4(1f, 1f, 0f, 1f)));
        return rings;
    }

    private const int RingSegments = 56;

    /// <summary>The gizmo handle under a window pixel (see <see cref="BuildGizmo"/> for what an id means), or -1. Pin tool: 0..3 = the arrows of the selected pin, 100 + n = pin n.</summary>
    private int HitGizmo(float x, float y)
    {
        if (_sel.Count == 0 || CameraToolBlocked)
            return -1;
        Vector2 m = new(x, y);
        int best = -1;
        float bestDist = float.MaxValue;
        void Consider(int id, float dist, float reach)
        {
            if (dist <= reach && dist < bestDist)
            {
                best = id;
                bestDist = dist;
            }
        }

        bool pinTool = _tool == Tool.Pin;
        Tool tool = GizmoTool;
        GizmoFrame? frame = pinTool ? PinGizmo() : Gizmo();
        if (frame is { } g && _cam.Project(g.Origin) is { } origin)
        {
            switch (tool)
            {
                case Tool.Move:
                case Tool.Scale:
                    // The centre handle (free move / uniform scale) wins inside its reach: the arrows all start at the centre, so by distance alone they would
                    // steal the click whenever the mouse is not dead on the centre. Scale's centre is the one people miss, so it gets the bigger reach.
                    if (Vector2.Distance(m, origin) <= (tool == Tool.Scale ? 18f : 12f))
                    {
                        best = 3;
                        break;
                    }
                    for (int k = 0; k < 3; k++)
                    {
                        if (!AxisVisible(tool, k, g) || _cam.Project(g.Origin + g.Axes[k] * g.Length) is not { } tip)
                            continue;
                        Consider(k, SceneMath.DistToSegment(m, origin, tip), 8f);
                    }
                    if (_tool is Tool.Move or Tool.Origin)
                    {
                        // a square counts when the mouse is inside it (arrows and the centre win when both are under the mouse)
                        for (int k = 0; k < 3; k++)
                        {
                            if (!PlaneVisible(g, k))
                                continue;
                            Vector3[] q = PlaneQuad(g, k);
                            List<Vector2> screen = new(4);
                            foreach (Vector3 corner in q)
                            {
                                if (_cam.Project(corner) is { } sp)
                                    screen.Add(sp);
                            }
                            if (screen.Count == 4 && ViewerMath.PointInConvex(screen, m))
                                Consider(PlaneIdBase + k, 9f, 10f);
                        }
                    }
                    break;

                case Tool.Rotate:
                {
                    // the half rings and the yellow ring are picked within a tube of 0.1 units (like the reference); inside the sphere of 0.7 units everything else is the free rotation
                    float wpp = _cam.WorldPerPixel(g.Origin);
                    float unit = RotateUnit(g);
                    float tube = MathF.Max(8f, 0.1f * unit / wpp);
                    foreach (RotateRing ring in RotateRings(g))
                    {
                        if (ring.Id == 3)
                            continue;
                        for (int i = 0; i + 1 < ring.Points.Length; i++)
                        {
                            if (_cam.Project(ring.Points[i]) is { } a && _cam.Project(ring.Points[i + 1]) is { } b)
                                Consider(ring.Id, SceneMath.DistToSegment(m, a, b), tube);
                        }
                    }
                    if (best < 0 && g.Any3D && Vector2.Distance(m, origin) <= 0.7f * unit / wpp)
                        best = 3;
                    break;
                }
            }
        }
        if (best >= 0 || !pinTool)
            return best;

        // no arrow under the mouse: another pin (a click on it selects it)
        Vector3[] corners = PinCorners(_sel[0]);
        for (int i = 0; i < corners.Length; i++)
        {
            if (_cam.Project(corners[i]) is { } s)
                Consider(PinHandleBase + i, Vector2.Distance(m, s), 11f);
        }
        return best;
    }
}
