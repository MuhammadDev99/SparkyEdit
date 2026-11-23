namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using SparkyEdit.AssetPanel;
using System;
using System.Numerics;
using System.Threading.Tasks;

/// <summary>
/// Draws a built-in 3D object (cube / sphere) into a square picture on the CPU: orthographic camera, two lights, anti-aliased by 2x2 supersampling.
/// The clip's Rotation (degrees, same Z / X / Y order and sign rules as <see cref="SceneBuilder"/>) is baked into the picture, so the object really
/// turns in 3D; position / scale / anchor stay a normal layer transform. A fixed viewing tilt is applied after the clip's rotation so a cube at
/// rotation (0, 0, 0) shows three faces instead of a flat square.
/// The result is BGRA8, STRAIGHT (not premultiplied) alpha, tightly packed. Pure maths: no GPU, no UI, safe on any thread.
/// </summary>
public static class PrimitiveRasterizer
{
    /// <summary>Side of the picture in pixels. The object lies inside -1..+1 of it.</summary>
    public const int Size = 512;

    private const int Samples = 2;
    private const float CubeHalf = (float)ScenePolicy.PrimitiveCubeFill;   // the picture spans -1..+1, so half the edge = the fill fraction (same size as the real mesh)
    private const float SphereRadius = (float)ScenePolicy.PrimitiveSphereFill;   // bigger than the cube's half size so the two look about equally large
    private const float CameraPitch = 24f * MathF.PI / 180f;
    private const float CameraYaw = -32f * MathF.PI / 180f;

    private static readonly Vector3 Albedo = new(0.80f, 0.82f, 0.86f);
    private static readonly Vector3 L1 = Vector3.Normalize(new Vector3(-0.45f, 0.65f, 0.62f));
    private static readonly Vector3 L2 = Vector3.Normalize(new Vector3(0.7f, -0.2f, 0.4f));
    private static readonly Vector3 H1 = Vector3.Normalize(L1 + new Vector3(0f, 0f, 1f));
    private static readonly Vector3[] FaceTint = [new(1f, 0.92f, 0.92f), new(0.92f, 1f, 0.94f), new(0.92f, 0.94f, 1f)];

    public static byte[] Render(PrimitiveShape shape, Vector3 rotationDegrees, int size = Size, bool perspective = false)
    {
        float rz = ToRad(rotationDegrees.Z) * (ScenePolicy.RotationZClockwise ? -1f : 1f);
        Matrix4x4 m = Matrix4x4.CreateRotationZ(rz)
            * Matrix4x4.CreateRotationX(ToRad(rotationDegrees.X))
            * Matrix4x4.CreateRotationY(ToRad(rotationDegrees.Y))
            * Matrix4x4.CreateRotationX(CameraPitch)
            * Matrix4x4.CreateRotationY(CameraYaw);
        Matrix4x4 inv = Matrix4x4.Transpose(m);   // a pure rotation: the transpose is the inverse

        // View ray: from z = +3 straight down -Z (orthographic). In object space: origin = (x, y, 3) * inv, direction = (0, 0, -1) * inv
        Vector3 rowX = Vector3.TransformNormal(Vector3.UnitX, inv);
        Vector3 rowY = Vector3.TransformNormal(Vector3.UnitY, inv);
        Vector3 rowZ = Vector3.TransformNormal(Vector3.UnitZ, inv);
        Vector3 dir = -rowZ;
        Vector3 originBase = 3f * rowZ;

        // Perspective: the same pinhole camera as SceneProjection (distance in units of the picture's half size). A point of the z = 0 plane
        // stays where it is, a point nearer the camera grows, so the object shows real depth when it is turned.
        float camera = (float)SceneProjection.CameraDistance;
        Vector3 cameraOrigin = camera * rowZ;

        byte[] data = new byte[size * size * 4];
        int n = size * Samples;
        bool sphere = shape == PrimitiveShape.Sphere;

        Parallel.For(0, size, py =>
        {
            for (int px = 0; px < size; px++)
            {
                float r = 0f, g = 0f, b = 0f;
                int hits = 0;
                for (int sy = 0; sy < Samples; sy++)
                {
                    for (int sx = 0; sx < Samples; sx++)
                    {
                        float x = ((px * Samples + sx) + 0.5f) / n * 2f - 1f;
                        float y = 1f - ((py * Samples + sy) + 0.5f) / n * 2f;
                        Vector3 origin = perspective ? cameraOrigin : originBase + x * rowX + y * rowY;
                        Vector3 ray = perspective ? Vector3.Normalize(x * rowX + y * rowY - camera * rowZ) : dir;
                        Vector3 color;
                        bool hit = sphere ? ShadeSphere(origin, ray, m, out color) : ShadeCube(origin, ray, m, out color);
                        if (!hit)
                            continue;
                        r += color.X; g += color.Y; b += color.Z;
                        hits++;
                    }
                }

                int o = (py * size + px) * 4;
                if (hits == 0)
                    continue;   // transparent black
                float inverse = 1f / hits;
                data[o + 0] = ToByte(b * inverse);
                data[o + 1] = ToByte(g * inverse);
                data[o + 2] = ToByte(r * inverse);
                data[o + 3] = ToByte(hits / (float)(Samples * Samples));
            }
        });

        return data;
    }

    private static bool ShadeSphere(Vector3 p, Vector3 d, Matrix4x4 m, out Vector3 color)
    {
        color = default;
        float b = Vector3.Dot(p, d);
        float c = Vector3.Dot(p, p) - SphereRadius * SphereRadius;
        float disc = b * b - c;
        if (disc < 0f)
            return false;
        float t = -b - MathF.Sqrt(disc);
        if (t <= 0f)
            return false;

        Vector3 h = p + t * d;
        Vector3 normal = h / SphereRadius;
        float u = MathF.Atan2(h.Z, h.X) / (2f * MathF.PI) + 0.5f;
        float v = MathF.Acos(Math.Clamp(h.Y / SphereRadius, -1f, 1f)) / MathF.PI;
        bool dark = (((int)MathF.Floor(u * 12f)) + ((int)MathF.Floor(v * 6f)) & 1) == 1;   // checker: shows the rotation
        color = Light(Albedo * (dark ? 0.84f : 1f), normal, m, 0.35f);
        return true;
    }

    private static bool ShadeCube(Vector3 p, Vector3 d, Matrix4x4 m, out Vector3 color)
    {
        color = default;
        float tMin = float.NegativeInfinity, tMax = float.PositiveInfinity;
        int axis = 0;
        for (int a = 0; a < 3; a++)
        {
            float pa = Get(p, a), da = Get(d, a);
            if (MathF.Abs(da) < 1e-6f)
            {
                if (MathF.Abs(pa) > CubeHalf)
                    return false;
                continue;
            }
            float t1 = (-CubeHalf - pa) / da, t2 = (CubeHalf - pa) / da;
            float lo = MathF.Min(t1, t2), hi = MathF.Max(t1, t2);
            if (lo > tMin) { tMin = lo; axis = a; }
            tMax = MathF.Min(tMax, hi);
        }
        if (tMin > tMax || tMax <= 0f)
            return false;

        Vector3 h = p + tMin * d;
        Vector3 normal = axis switch
        {
            0 => new Vector3(-MathF.Sign(d.X), 0f, 0f),
            1 => new Vector3(0f, -MathF.Sign(d.Y), 0f),
            _ => new Vector3(0f, 0f, -MathF.Sign(d.Z)),
        };

        Vector3 albedo = Albedo * FaceTint[axis];
        for (int other = 0; other < 3; other++)
        {
            if (other != axis && MathF.Abs(Get(h, other)) > CubeHalf * 0.96f)
            {
                albedo *= 0.55f;   // dark edge line along the face border
                break;
            }
        }

        color = Light(albedo, normal, m, 0.06f);
        return true;
    }

    private static Vector3 Light(Vector3 albedo, Vector3 objectNormal, Matrix4x4 m, float specular)
    {
        Vector3 n = Vector3.TransformNormal(objectNormal, m);   // object -> view space
        float d1 = Math.Clamp(Vector3.Dot(n, L1), 0f, 1f);
        float d2 = Math.Clamp(Vector3.Dot(n, L2), 0f, 1f);
        float spec = specular * MathF.Pow(Math.Clamp(Vector3.Dot(n, H1), 0f, 1f), 48f);
        Vector3 c = albedo * (0.30f + 0.80f * d1 + 0.22f * d2) + new Vector3(spec);
        return Vector3.Clamp(c, Vector3.Zero, Vector3.One);
    }

    private static float Get(Vector3 v, int axis) => axis == 0 ? v.X : axis == 1 ? v.Y : v.Z;

    private static float ToRad(float degrees) => degrees * MathF.PI / 180f;

    private static byte ToByte(float v) => (byte)Math.Clamp((int)(v * 255f + 0.5f), 0, 255);
}
