namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using System;
using System.Numerics;

/// <summary>
/// Stage 09: the FRONT of a picture, the line that sweeps over it. The C# twin of the SpFront* functions of Native/SceneRenderer/Shaders/SparkyStd.hlsl (region @front-begin .. @front-end), which the
/// dissolvefront effect (hides the picture behind the front) and the picture emitter's vertex shader (particles are born ON the front) both compile. Same formulas, same hash, same constants: keep the two in step
/// (tests/test_pixel_particles.py compares the two texts; <c>SparkyEdit.exe --fx-front-test</c> checks the maths of this file). Mode 1 = sweep, 2 = organic sweep, 3 = radial. Angle in radians over a picture with y DOWN.
/// </summary>
public static class PictureFront
{
    private static float Hash(int x, int y)
    {
        uint h = (unchecked((uint)x) * 73856093u) ^ (unchecked((uint)y) * 19349663u) ^ 0x9E3779B9u;
        h ^= h >> 16;
        h *= 0x7feb352du;
        h ^= h >> 15;
        h *= 0x846ca68bu;
        h ^= h >> 16;
        return (h >> 8) * (1.0f / 16777216.0f);
    }

    private static float ValueNoise(float px, float py)
    {
        float flx = MathF.Floor(px), fly = MathF.Floor(py);
        float fx = px - flx, fy = py - fly;
        fx = fx * fx * (3f - 2f * fx);
        fy = fy * fy * (3f - 2f * fy);
        int ix = (int)flx, iy = (int)fly;
        float a = Hash(ix, iy), b = Hash(ix + 1, iy), c = Hash(ix, iy + 1), d = Hash(ix + 1, iy + 1);
        float top = a + (b - a) * fx, bottom = c + (d - c) * fx;
        return top + (bottom - top) * fy;
    }

    /// <summary>SpFrontNoise: the ragged-edge noise of a front, 0..1.</summary>
    public static float Noise(float u, float v, float aspect, float scale, float seed)
    {
        float px = u * aspect * scale, py = v * scale;
        float ox = seed * 17.31f, oy = seed * 29.77f;
        return ValueNoise(px + ox, py + oy) * 0.65f + ValueNoise(px * 2.37f + ox * 1.7f + 11.3f, py * 2.37f + oy * 1.7f + 11.3f) * 0.35f;
    }

    private static float Saturate(float x) => Math.Clamp(x, 0f, 1f);

    private static float Base(float u, float v, float aspect, int mode, float angle)
    {
        float px = (u - 0.5f) * aspect, py = v - 0.5f;
        if (mode == 3)
        {
            float rmax = 0.5f * MathF.Sqrt(aspect * aspect + 1f);
            float r = Saturate(MathF.Sqrt(px * px + py * py) / rmax);
            return MathF.Cos(angle) >= 0f ? r : 1f - r;
        }
        float dx = MathF.Cos(angle), dy = MathF.Sin(angle);
        float h = 0.5f * (MathF.Abs(dx) * aspect + MathF.Abs(dy));
        return Saturate((px * dx + py * dy + h) / (2f * h));
    }

    /// <summary>SpFrontTime: the progress (0..1) at which the front reaches this uv.</summary>
    public static float Time(float u, float v, float aspect, int mode, float angle, float rough, float scale, float seed)
        => Saturate(Base(u, v, aspect, mode, angle) * (1f - rough) + Noise(u, v, aspect, scale, seed) * rough);

    /// <summary>SpFrontThreshold: where the front's centre is on the 0..1 time axis for this progress.</summary>
    public static float Threshold(float progress, float soft) => Saturate(progress) * (1f + 2f * soft) - soft;

    private static float Smoothstep(float a, float b, float x)
    {
        float t = Saturate((x - a) / (b - a));
        return t * t * (3f - 2f * t);
    }

    /// <summary>SpFrontMask: 0 = the picture is still here, 1 = the front has passed.</summary>
    public static float Mask(float u, float v, float aspect, int mode, float angle, float rough, float scale, float seed, float progress, float soft)
    {
        float s = MathF.Max(soft, 0.001f);
        return Smoothstep(-s, s, Threshold(progress, s) - Time(u, v, aspect, mode, angle, rough, scale, seed));
    }

    /// <summary>SpFrontPoint: a point ON the front where Time = <paramref name="t"/>; <paramref name="q"/> 0..1 picks where along the line. False = that point is outside the picture.</summary>
    public static bool Point(float t, float q, float aspect, int mode, float angle, float rough, float scale, float seed, out float u, out float v)
    {
        float keep = MathF.Max(1f - rough, 0.05f);
        float bse = Saturate((t - 0.5f * rough) / keep);
        u = v = 0.5f;
        if (mode == 3)
        {
            float rmax = 0.5f * MathF.Sqrt(aspect * aspect + 1f);
            float ang = q * 6.28318530717959f;
            float cx = MathF.Cos(ang), cy = MathF.Sin(ang);
            bool inward = MathF.Cos(angle) < 0f;
            for (int i = 0; i < 4; i++)
            {
                float rr = inward ? 1f - bse : bse;
                u = 0.5f + cx * (rr * rmax) / aspect;
                v = 0.5f + cy * (rr * rmax);
                bse = Saturate((t - Noise(u, v, aspect, scale, seed) * rough) / keep);
            }
            float rf = inward ? 1f - bse : bse;
            u = 0.5f + cx * (rf * rmax) / aspect;
            v = 0.5f + cy * (rf * rmax);
        }
        else
        {
            float dx = MathF.Cos(angle), dy = MathF.Sin(angle);
            float nx = -dy, ny = dx;
            float h = 0.5f * (MathF.Abs(dx) * aspect + MathF.Abs(dy));
            float hn = 0.5f * (MathF.Abs(nx) * aspect + MathF.Abs(ny));
            float perp = (q * 2f - 1f) * hn;
            for (int i = 0; i < 4; i++)
            {
                float along = bse * 2f * h - h;
                u = (dx * along + nx * perp) / aspect + 0.5f;
                v = dy * along + ny * perp + 0.5f;
                bse = Saturate((t - Noise(u, v, aspect, scale, seed) * rough) / keep);
            }
            float a2 = bse * 2f * h - h;
            u = (dx * a2 + nx * perp) / aspect + 0.5f;
            v = dy * a2 + ny * perp + 0.5f;
        }
        return u >= 0f && u <= 1f && v >= 0f && v <= 1f;
    }
}
