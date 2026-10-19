namespace SparkyEdit.PlaybackPipeline.GpuRendering;

using System.Numerics;
using System.Runtime.InteropServices;

/// <summary>
/// One solid quad of the viewer overlay, in WINDOW PIXELS (origin top left): four corners in perimeter order, then a straight-alpha colour.
/// The layout (12 floats) is what SR_SetOverlay in SceneRenderer.dll reads; do not reorder the fields.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public readonly struct OverlayQuad
{
    public readonly float X0, Y0, X1, Y1, X2, Y2, X3, Y3;
    public readonly float R, G, B, A;

    public OverlayQuad(Vector2 p0, Vector2 p1, Vector2 p2, Vector2 p3, float r, float g, float b, float a)
    {
        X0 = p0.X; Y0 = p0.Y;
        X1 = p1.X; Y1 = p1.Y;
        X2 = p2.X; Y2 = p2.Y;
        X3 = p3.X; Y3 = p3.Y;
        R = r; G = g; B = b; A = a;
    }
}
