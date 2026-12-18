namespace SparkyEdit.SceneViewerPanel;

using SparkyEdit.PlaybackPipeline.GpuRendering;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using System;
using System.Buffers;
using System.Numerics;

/// <summary>One HUD picture's change since the last frame that reached the renderer (see <see cref="HudImage"/>).</summary>
internal struct HudOp
{
    public const int None = 0, Upload = 1, Move = 2, Remove = 3;

    public int Kind;
    public byte[]? Pixels;   // Upload only: never written again after it was built, so the render thread may read it
    public int Width, Height, X, Y;

    /// <summary>What <paramref name="image"/> asks of the renderer now; the image's change flags are consumed.</summary>
    public static HudOp Take(HudImage image)
    {
        HudOp op = default;
        if (!image.Present)
        {
            if (image.Remove)
            {
                op.Kind = Remove;
                image.Remove = false;
            }
            return op;
        }
        if (image.Upload)
            op = new HudOp { Kind = Upload, Pixels = image.Pixels, Width = image.Width, Height = image.Height, X = image.X, Y = image.Y };
        else if (image.Moved)
            op = new HudOp { Kind = Move, Width = image.Width, Height = image.Height, X = image.X, Y = image.Y };
        image.Upload = false;
        image.Moved = false;
        return op;
    }

    /// <summary>The change that results from <paramref name="older"/> followed by <paramref name="newer"/> (the older one never reached the renderer).</summary>
    public static HudOp Merge(HudOp older, HudOp newer)
    {
        if (newer.Kind == None)
            return older;
        if (newer.Kind == Move && older.Kind == Upload)
            return new HudOp { Kind = Upload, Pixels = older.Pixels, Width = newer.Width, Height = newer.Height, X = newer.X, Y = newer.Y };
        return newer;
    }

    public void Apply(DiligentRenderer r, int id)
    {
        switch (Kind)
        {
            case Remove:
                r.SetHud(id, null, 0, 0, 0, 0); // width 0: the renderer drops the picture
                break;
            case Upload:
                r.SetHud(id, Pixels, Width, Height, X, Y);
                break;
            case Move:
                r.SetHud(id, null, Width, Height, X, Y);
                break;
        }
    }
}

/// <summary>
/// Everything the render thread needs to draw one frame of the Scene Viewer. The UI thread fills it from its own state (copies, never references to buffers it reuses),
/// so after it was posted the UI thread is free to go on: it never waits for the GPU. When a newer packet arrives before the render thread took the older one, the two are
/// merged (<see cref="MergeFrom"/>): the newest camera wins, and nothing the older one carried (new geometry, new pictures, a HUD change) is lost.
/// </summary>
internal sealed class SceneFramePacket
{
    public Matrix4x4 ViewProj;
    public Vector3 Eye;
    public Vector3 ClearColor;
    public float CullDistance;
    public bool Uncapped;

    /// <summary>true: the pictures changed, draw the whole world again (<see cref="Items"/> / <see cref="Environment"/>); false: draw the renderer's queue again with the new camera and lines.</summary>
    public bool Full;
    public RenderItem[]? Items;
    public SceneEnvironment? Environment;

    /// <summary>true: <see cref="Geo0"/> / <see cref="Geo1"/> are new (rented from the shared pool; whoever takes them over returns them).</summary>
    public bool UploadGeo;
    public float[]? Geo0, Geo1;
    public int Geo0Count, Geo1Count;

    public HudOp Toolbar, More, Snap, Stats, Tip;

    /// <summary>Count this frame in the viewer's fps counter (something besides the counters themselves changed).</summary>
    public bool CountForStats;

    public static float[] CopyGeometry(ViewGeometry geometry)
    {
        float[] copy = ArrayPool<float>.Shared.Rent(Math.Max(1, geometry.Count * 8));
        Array.Copy(geometry.Data, copy, geometry.Count * 8);
        return copy;
    }

    public void ReturnGeometry()
    {
        if (Geo0 != null)
            ArrayPool<float>.Shared.Return(Geo0);
        if (Geo1 != null)
            ArrayPool<float>.Shared.Return(Geo1);
        Geo0 = Geo1 = null;
        UploadGeo = false;
    }

    /// <summary>Takes over what <paramref name="older"/> carried and this packet does not. Camera, lines of this packet win.</summary>
    public void MergeFrom(SceneFramePacket older)
    {
        if (older.Full && !Full)
        {
            Full = true;
            Items = older.Items;
            Environment = older.Environment;
        }
        if (older.UploadGeo)
        {
            if (UploadGeo)
                older.ReturnGeometry(); // replaced by this packet's
            else
            {
                UploadGeo = true;
                Geo0 = older.Geo0;
                Geo1 = older.Geo1;
                Geo0Count = older.Geo0Count;
                Geo1Count = older.Geo1Count;
                older.Geo0 = older.Geo1 = null;
            }
        }
        Toolbar = HudOp.Merge(older.Toolbar, Toolbar);
        More = HudOp.Merge(older.More, More);
        Snap = HudOp.Merge(older.Snap, Snap);
        Stats = HudOp.Merge(older.Stats, Stats);
        Tip = HudOp.Merge(older.Tip, Tip);
        CountForStats |= older.CountForStats;
    }
}

/// <summary>What the render thread measured for the last frame it drew (the UI thread reads it at the start of its next frame).</summary>
internal struct SceneFrameResult
{
    public long Serial;              // grows with every drawn frame: 0 = nothing yet
    public double DrawSeconds;       // the draw calls and the Present, on the render thread
    public double DrawnAt;           // clock time right after the draw
    public DiligentRenderer.FrameStats Native;
    public bool HasNative;
    public bool CountForStats;
}
