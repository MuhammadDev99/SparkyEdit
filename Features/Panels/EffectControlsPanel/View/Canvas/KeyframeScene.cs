namespace SparkyEdit.EffectControlsPanel;

using System;
using System.Numerics;
using System.Runtime.InteropServices;

// =============================================================================================================
// PROPOSAL: the only thing the Veldrid keyframe renderer ever receives.
//
//   KeyframeSceneBuilder (logic: zoom, scroll, ticks, selection / hover / drag state, curve sampling, theme colours)
//        |  fills
//        v
//   KeyframeScene  (this file: flat lists of pre-resolved primitives)
//        |  read by
//        v
//   VeldridKeyframeRenderer  (no logic: upload lists, draw them in order, present)
//
// Rules the data obeys, so the renderer has nothing left to decide:
//   * Logical pixels, canvas-local, ALREADY scrolled and zoomed. The renderer multiplies by DPI and nothing else.
//   * Colours are final RGBA (0..1). No theme lookup, no "selected / hovered" flags: those are baked into the colour / width.
//   * Curves arrive as sampled points (lines / triangles). The renderer does not know what a SpeedCurve is.
//   * Text arrives formatted ("0 to 1  2.5s"). The renderer only shapes and draws it.
//   * Draw order is fixed: Back layer, Content layer, Ruler layer, Overlay layer; inside a layer: rects, meshes, lines, markers, text.
// =============================================================================================================

// ---------- 1. primitives: blittable structs, uploaded to the GPU as instance data as they are ----------

/// <summary>Filled and / or outlined rectangle: backgrounds, cards, bands, tints, marquee box.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct RectPrim
{
    public Vector4 Bounds; // x, y, width, height
    public Vector4 Fill; // RGBA (A = 0: no fill)
    public Vector4 Border; // RGBA (A = 0: no border)
    public Vector4 Style; // x: border width, y: corner radius, zw: reserved
}

/// <summary>One straight line segment. A polyline (progress curve, speed outline) is simply many of these with round caps.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct LinePrim
{
    public Vector4 Points; // x0, y0, x1, y1
    public Vector4 Color;
    public Vector4 Style; // x: width, y: dash length, z: gap length (0 = solid), w: dash phase in px (so a dashed polyline stays continuous)
    public float Cap; // 0 = butt, 1 = round
}

public enum MarkerShape : byte
{
    Diamond = 0, // key, Linear
    Square = 1, // key, Hold
    Circle = 2, // curve handle, playhead dot
}

/// <summary>A small symbol centred on a point: keyframe diamond / square, curve handle circle.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct MarkerPrim
{
    public Vector4 Shape; // x, y: centre, z: radius (half size), w: (float)MarkerShape
    public Vector4 Fill;
    public Vector4 Stroke;
    public Vector4 Style; // x: stroke width, y: corner radius (squares), zw: reserved
}

/// <summary>One corner of a filled triangle. The speed profile fills and the playhead cap are triangle lists made of these.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct MeshVertex(float x, float y, Vector4 color)
{
    public Vector2 Position = new(x, y);
    public Vector4 Color = color;
}

public enum SceneTextAlign : byte
{
    Left,
    Center,
    Right,
}

/// <summary>A ready-made label. (X, Y) is its top-left corner for Left, top-centre for Center, top-right for Right. Not GPU data: the renderer's glyph atlas turns it into quads.</summary>
public readonly record struct TextPrim(string Text, float X, float Y, float Size, Vector4 Color, SceneTextAlign Align = SceneTextAlign.Left);

// ---------- 2. the containers: classes, reused every frame ----------

/// <summary>A growable array with a public span: no per-frame allocation, and the span goes straight into <c>GraphicsDevice.UpdateBuffer</c>.</summary>
public sealed class PrimList<T>
    where T : struct
{
    private T[] _items = new T[64];

    public int Count { get; private set; }

    public ReadOnlySpan<T> Span => _items.AsSpan(0, Count);

    public void Add(in T item)
    {
        if (Count == _items.Length)
            Array.Resize(ref _items, Count * 2);
        _items[Count++] = item;
    }

    public void Clear() => Count = 0;
}

/// <summary>One z-layer. Everything in it is already in final pixel positions.</summary>
public sealed class SceneLayer
{
    public readonly PrimList<RectPrim> Rects = new();
    public readonly PrimList<MeshVertex> MeshVertices = new(); // triangle list, 3 vertices per triangle
    public readonly PrimList<LinePrim> Lines = new();
    public readonly PrimList<MarkerPrim> Markers = new();
    public readonly PrimList<TextPrim> Texts = new();

    public void Clear()
    {
        Rects.Clear();
        MeshVertices.Clear();
        Lines.Clear();
        Markers.Clear();
        Texts.Clear();
    }

    // --- authoring helpers (used by the builder; they only fill struct fields, no drawing decisions) ---

    public void Rect(float x, float y, float w, float h, Vector4 fill, Vector4 border = default, float borderWidth = 0, float radius = 0) =>
        Rects.Add(new RectPrim { Bounds = new(x, y, w, h), Fill = fill, Border = border, Style = new(borderWidth, radius, 0, 0) });

    public void Line(float x0, float y0, float x1, float y1, Vector4 color, float width = 1, float dash = 0, float gap = 0, float phase = 0, bool roundCaps = false) =>
        Lines.Add(new LinePrim { Points = new(x0, y0, x1, y1), Color = color, Style = new(width, dash, gap, phase), Cap = roundCaps ? 1 : 0 });

    public void Marker(MarkerShape shape, float x, float y, float radius, Vector4 fill, Vector4 stroke = default, float strokeWidth = 0, float cornerRadius = 0) =>
        Markers.Add(new MarkerPrim { Shape = new(x, y, radius, (float)shape), Fill = fill, Stroke = stroke, Style = new(strokeWidth, cornerRadius, 0, 0) });

    public void Text(string text, float x, float y, float size, Vector4 color, SceneTextAlign align = SceneTextAlign.Left) =>
        Texts.Add(new TextPrim(text, x, y, size, color, align));

    /// <summary>Convex polygon (playhead cap), as a triangle fan.</summary>
    public void FillConvex(ReadOnlySpan<Vector2> points, Vector4 color)
    {
        for (int i = 1; i + 1 < points.Length; i++)
        {
            MeshVertices.Add(new MeshVertex(points[0].X, points[0].Y, color));
            MeshVertices.Add(new MeshVertex(points[i].X, points[i].Y, color));
            MeshVertices.Add(new MeshVertex(points[i + 1].X, points[i + 1].Y, color));
        }
    }

    /// <summary>The area between a curve (x ascending) and a horizontal baseline (speed profile), as a strip of triangles.</summary>
    public void FillUnderCurve(ReadOnlySpan<Vector2> top, float baselineY, Vector4 color)
    {
        for (int i = 0; i + 1 < top.Length; i++)
        {
            var a = top[i];
            var b = top[i + 1];
            MeshVertices.Add(new MeshVertex(a.X, baselineY, color));
            MeshVertices.Add(new MeshVertex(a.X, a.Y, color));
            MeshVertices.Add(new MeshVertex(b.X, b.Y, color));
            MeshVertices.Add(new MeshVertex(a.X, baselineY, color));
            MeshVertices.Add(new MeshVertex(b.X, b.Y, color));
            MeshVertices.Add(new MeshVertex(b.X, baselineY, color));
        }
    }
}

/// <summary>
/// The complete picture for one frame. ONE reference is passed from the builder to the renderer; the builder clears and refills it
/// (nothing is allocated per frame). The renderer must treat it as read-only.
/// </summary>
public sealed class KeyframeScene
{
    /// <summary>Canvas size in logical pixels.</summary>
    public float Width;
    public float Height;

    public Vector4 Background;

    /// <summary>Cards, lane bands, ruler background, graph backgrounds.</summary>
    public readonly SceneLayer Back = new();

    /// <summary>Grid, lanes, keys, graphs, ruler ticks and labels.</summary>
    public readonly SceneLayer Content = new();

    /// <summary>The pinned ruler strip (background, ticks, labels): over the lanes, which scroll under it.</summary>
    public readonly SceneLayer Ruler = new();

    /// <summary>Marquee, snap guide, playhead: always on top.</summary>
    public readonly SceneLayer Overlay = new();

    public void Clear(float width, float height, Vector4 background)
    {
        Width = width;
        Height = height;
        Background = background;
        Back.Clear();
        Content.Clear();
        Ruler.Clear();
        Overlay.Clear();
    }
}

// ---------- 3. what the renderer exposes (nothing else) ----------

public interface IKeyframeRenderer : IDisposable
{
    void Initialize(IntPtr hwnd, uint width, uint height, float dpi);
    void Resize(uint width, uint height);

    /// <summary>Draws the scene and presents it. Reads nothing but the scene and the DPI.</summary>
    void Render(KeyframeScene scene, float dpi);
}
