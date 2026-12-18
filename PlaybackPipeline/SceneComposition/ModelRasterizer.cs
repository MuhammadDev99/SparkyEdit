namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;

/// <summary>
/// Draws an imported 3D model (<see cref="ModelData"/>) into a square picture on the CPU, exactly like <see cref="PrimitiveRasterizer"/> does for the cube and
/// the sphere: same picture format (BGRA8, STRAIGHT alpha, tightly packed), same rotation rules (the clip's Rotation in degrees, same Z / X / Y order and sign),
/// same two lights, 2x2 supersampling. The model is centred and scaled so that it fits a sphere of <see cref="FitRadius"/> whatever way it is turned, so it never
/// leaves the picture. Triangles are drawn with a z-buffer, two-sided, with the material's base colour (factor x vertex colour x texture).
/// Pure maths: no GPU, no UI, safe on any thread. Work is split into horizontal bands that run in parallel.
/// </summary>
public static class ModelRasterizer
{
    /// <summary>Radius of the sphere the model is fitted into (the picture spans -1..+1): the same size as the built-in sphere.</summary>
    public const float FitRadius = 0.72f;

    private const int Samples = 2;

    private static readonly Vector3 Light1 = Vector3.Normalize(new Vector3(-0.45f, 0.65f, 0.62f));
    private static readonly Vector3 Light2 = Vector3.Normalize(new Vector3(0.7f, -0.2f, 0.4f));
    private static readonly Vector3 Half1 = Vector3.Normalize(Light1 + new Vector3(0f, 0f, 1f));

    private readonly record struct BandTriangle(int Part, int Triangle);

    /// <param name="windowU">With <paramref name="windowV"/> and <paramref name="windowSize"/>: draws only a part of the picture, magnified to fill the whole output. The window is a square of the full picture
    /// (0, 0 = its top left, 1 = its whole side), so a model far bigger than the picture can be drawn sharply where it is looked at. The default is the whole picture.</param>
    /// <param name="filter">How textures are sampled. The software picture has no mips, so Pixelated and Nearest are both "nearest texel" here (the GPU keeps mips for Pixelated).</param>
    public static byte[] Render(ModelData model, Vector3 rotationDegrees, int size = PrimitiveRasterizer.Size, bool perspective = false, ModelTextureFilter filter = ModelTextureFilter.Smooth,
        float windowU = 0f, float windowV = 0f, float windowSize = 1f)
    {
        float inverseWindow = windowSize > 1e-9f ? 1f / windowSize : 1f;
        float rz = ToRad(rotationDegrees.Z) * (ScenePolicy.RotationZClockwise ? -1f : 1f);
        Matrix4x4 rotation = Matrix4x4.CreateRotationZ(rz)
            * Matrix4x4.CreateRotationX(ToRad(rotationDegrees.X))
            * Matrix4x4.CreateRotationY(ToRad(rotationDegrees.Y));

        float scale = model.Radius > 1e-9f ? FitRadius / model.Radius : 1f;
        Vector3 center = model.Center;
        float camera = (float)SceneProjection.CameraDistance;

        int n = size * Samples;
        float[] depth = new float[n * n];
        Array.Fill(depth, float.NegativeInfinity);
        uint[] color = new uint[n * n];   // 0x00RRGGBB, only meaningful where depth is not -infinity

        // ---- 1. every vertex into view space (+Z toward the viewer) and onto the sample grid ----
        int partCount = model.Parts.Count;
        Vector3[][] view = new Vector3[partCount][];
        Vector3[]?[] viewNormals = new Vector3[partCount][];
        float[][] screenX = new float[partCount][];
        float[][] screenY = new float[partCount][];
        float[][] invW = new float[partCount][];

        for (int p = 0; p < partCount; p++)
        {
            ModelPart part = model.Parts[p];
            int count = part.Positions.Length;
            Vector3[] v = new Vector3[count];
            float[] sx = new float[count], sy = new float[count], iw = new float[count];

            Parallel.For(0, count, i =>
            {
                Vector3 q = Vector3.Transform((part.Positions[i] - center) * scale, rotation);
                v[i] = q;

                float w = perspective ? 1f - q.Z / camera : 1f;   // same pinhole as PrimitiveRasterizer / SceneProjection
                if (w < 0.05f)
                    w = 0.05f;   // never happens for a model inside the fit sphere; keeps the maths finite
                iw[i] = 1f / w;
                sx[i] = ((q.X * iw[i] * 0.5f + 0.5f) - windowU) * inverseWindow * n;
                sy[i] = ((0.5f - q.Y * iw[i] * 0.5f) - windowV) * inverseWindow * n;
            });

            view[p] = v;
            screenX[p] = sx;
            screenY[p] = sy;
            invW[p] = iw;

            if (part.Normals is { } partNormals)
            {
                Vector3[] vn = new Vector3[count];
                Parallel.For(0, count, i => vn[i] = Vector3.TransformNormal(partNormals[i], rotation));
                viewNormals[p] = vn;
            }
        }

        // ---- 2. every triangle into the bands of rows it touches ----
        int bandCount = Math.Clamp(Environment.ProcessorCount * 2, 1, 32);
        int rowsPerBand = (n + bandCount - 1) / bandCount;
        List<BandTriangle>[] bands = new List<BandTriangle>[bandCount];
        for (int b = 0; b < bandCount; b++)
            bands[b] = [];

        for (int p = 0; p < partCount; p++)
        {
            int[] indices = model.Parts[p].Indices;
            float[] sy = screenY[p];
            for (int t = 0; t < indices.Length / 3; t++)
            {
                float y0 = sy[indices[t * 3]], y1 = sy[indices[t * 3 + 1]], y2 = sy[indices[t * 3 + 2]];
                float top = MathF.Min(y0, MathF.Min(y1, y2));
                float bottom = MathF.Max(y0, MathF.Max(y1, y2));
                if (!float.IsFinite(top) || !float.IsFinite(bottom) || bottom < 0f || top >= n)
                    continue;

                int first = Math.Clamp((int)MathF.Floor(MathF.Max(top, 0f)) / rowsPerBand, 0, bandCount - 1);
                int last = Math.Clamp((int)MathF.Floor(MathF.Min(bottom, n - 1f)) / rowsPerBand, 0, bandCount - 1);
                for (int b = first; b <= last; b++)
                    bands[b].Add(new BandTriangle(p, t));
            }
        }

        // ---- 3. each band draws its own rows: no two threads ever write the same sample ----
        Parallel.For(0, bandCount, b =>
        {
            int rowStart = b * rowsPerBand;
            int rowEnd = Math.Min(n, rowStart + rowsPerBand);
            foreach (BandTriangle bt in bands[b])
            {
                DrawTriangle(model.Parts[bt.Part], bt.Triangle, view[bt.Part], viewNormals[bt.Part], screenX[bt.Part], screenY[bt.Part], invW[bt.Part],
                    n, rowStart, rowEnd, depth, color, filter);
            }
        });

        // ---- 4. 2x2 samples -> one pixel ----
        byte[] data = new byte[size * size * 4];
        Parallel.For(0, size, py =>
        {
            for (int px = 0; px < size; px++)
            {
                int r = 0, g = 0, bl = 0, hits = 0;
                for (int sy2 = 0; sy2 < Samples; sy2++)
                {
                    for (int sx2 = 0; sx2 < Samples; sx2++)
                    {
                        int at = (py * Samples + sy2) * n + px * Samples + sx2;
                        if (float.IsNegativeInfinity(depth[at]))
                            continue;
                        uint c = color[at];
                        r += (int)((c >> 16) & 0xFF);
                        g += (int)((c >> 8) & 0xFF);
                        bl += (int)(c & 0xFF);
                        hits++;
                    }
                }

                if (hits == 0)
                    continue;   // transparent black
                int o = (py * size + px) * 4;
                data[o + 0] = (byte)(bl / hits);
                data[o + 1] = (byte)(g / hits);
                data[o + 2] = (byte)(r / hits);
                data[o + 3] = (byte)(hits * 255 / (Samples * Samples));
            }
        });

        return data;
    }

    private static void DrawTriangle(ModelPart part, int triangle, Vector3[] view, Vector3[]? normals, float[] sx, float[] sy, float[] iw,
        int n, int rowStart, int rowEnd, float[] depth, uint[] color, ModelTextureFilter filter)
    {
        int i0 = part.Indices[triangle * 3], i1 = part.Indices[triangle * 3 + 1], i2 = part.Indices[triangle * 3 + 2];
        float x0 = sx[i0], y0 = sy[i0], x1 = sx[i1], y1 = sy[i1], x2 = sx[i2], y2 = sy[i2];

        float area = (x1 - x0) * (y2 - y0) - (x2 - x0) * (y1 - y0);
        if (!float.IsFinite(area) || MathF.Abs(area) < 1e-9f)
            return;
        float inverseArea = 1f / area;

        int minX = Math.Max(0, (int)MathF.Floor(MathF.Min(x0, MathF.Min(x1, x2))));
        int maxX = Math.Min(n - 1, (int)MathF.Ceiling(MathF.Max(x0, MathF.Max(x1, x2))));
        int minY = Math.Max(rowStart, (int)MathF.Floor(MathF.Min(y0, MathF.Min(y1, y2))));
        int maxY = Math.Min(rowEnd - 1, (int)MathF.Ceiling(MathF.Max(y0, MathF.Max(y1, y2))));
        if (minX > maxX || minY > maxY)
            return;

        Vector3 a = view[i0], b = view[i1], c = view[i2];
        float z0 = a.Z, z1 = b.Z, z2 = c.Z;
        float w0i = iw[i0], w1i = iw[i1], w2i = iw[i2];

        // The face normal is only needed when the model has no normals of its own
        Vector3 faceNormal = default;
        if (normals == null)
        {
            Vector3 cross = Vector3.Cross(b - a, c - a);
            faceNormal = cross.LengthSquared() > 1e-20f ? Vector3.Normalize(cross) : Vector3.UnitZ;
        }

        ModelMaterial material = part.Material;
        ModelTexture? texture = material.Texture;
        Vector2[]? uvs = texture != null ? part.Uvs : null;
        Vector4[]? colors = part.Colors;

        for (int y = minY; y <= maxY; y++)
        {
            float py = y + 0.5f;
            for (int x = minX; x <= maxX; x++)
            {
                float px = x + 0.5f;

                // Screen space barycentric coordinates (they sum to 1; negative = outside). The small tolerance closes the cracks between neighbours.
                float l0 = ((x1 - px) * (y2 - py) - (x2 - px) * (y1 - py)) * inverseArea;
                float l1 = ((x2 - px) * (y0 - py) - (x0 - px) * (y2 - py)) * inverseArea;
                float l2 = 1f - l0 - l1;
                if (l0 < -1e-5f || l1 < -1e-5f || l2 < -1e-5f)
                    continue;

                // Perspective correct weights (all 1 / w are equal for an orthographic picture, so they cancel out)
                float p0 = l0 * w0i, p1 = l1 * w1i, p2 = l2 * w2i;
                float sum = p0 + p1 + p2;
                if (sum <= 0f)
                    continue;
                float k = 1f / sum;
                float u0 = p0 * k, u1 = p1 * k, u2 = p2 * k;

                float z = u0 * z0 + u1 * z1 + u2 * z2;
                int at = y * n + x;
                if (z <= depth[at])
                    continue;

                // ---- base colour ----
                Vector4 albedo = material.BaseColor;
                if (colors != null)
                    albedo *= colors[i0] * u0 + colors[i1] * u1 + colors[i2] * u2;
                if (texture != null && uvs != null)
                {
                    Vector2 uv = uvs[i0] * u0 + uvs[i1] * u1 + uvs[i2] * u2;
                    albedo *= Sample(texture, uv.X, uv.Y, filter != ModelTextureFilter.Smooth);
                }
                if (material.AlphaTested && albedo.W < material.AlphaCutoff)
                    continue;

                // ---- light ----
                Vector3 normal = normals != null ? normals[i0] * u0 + normals[i1] * u1 + normals[i2] * u2 : faceNormal;
                float length = normal.Length();
                normal = length > 1e-6f ? normal / length : Vector3.UnitZ;
                if (normal.Z < 0f)
                    normal = -normal;   // two-sided: the side that faces the viewer is lit

                float d1 = Math.Clamp(Vector3.Dot(normal, Light1), 0f, 1f);
                float d2 = Math.Clamp(Vector3.Dot(normal, Light2), 0f, 1f);
                float specular = material.Unlit ? 0f : 0.12f * MathF.Pow(Math.Clamp(Vector3.Dot(normal, Half1), 0f, 1f), 48f);
                float lit = material.Unlit ? 1f : 0.30f + 0.80f * d1 + 0.22f * d2;

                float red = Math.Clamp(albedo.X * lit + specular, 0f, 1f);
                float green = Math.Clamp(albedo.Y * lit + specular, 0f, 1f);
                float blue = Math.Clamp(albedo.Z * lit + specular, 0f, 1f);

                depth[at] = z;
                color[at] = ((uint)(red * 255f + 0.5f) << 16) | ((uint)(green * 255f + 0.5f) << 8) | (uint)(blue * 255f + 0.5f);
            }
        }
    }

    /// <summary>Bilinear (or, with <paramref name="nearest"/>, nearest texel) sample of a texture; u / v in glTF convention (0, 0 = top left), wrapped as the sampler says.</summary>
    private static Vector4 Sample(ModelTexture t, float u, float v, bool nearest = false)
    {
        if (!float.IsFinite(u) || !float.IsFinite(v))
            return Vector4.One;

        if (nearest)
        {
            int nx = Wrap((int)MathF.Floor(u * t.Width), t.Width, t.WrapS);
            int ny = Wrap((int)MathF.Floor(v * t.Height), t.Height, t.WrapT);
            return Texel(t, nx, ny);
        }

        float x = u * t.Width - 0.5f, y = v * t.Height - 0.5f;
        int x0 = (int)MathF.Floor(x), y0 = (int)MathF.Floor(y);
        float fx = x - x0, fy = y - y0;

        int xa = Wrap(x0, t.Width, t.WrapS), xb = Wrap(x0 + 1, t.Width, t.WrapS);
        int ya = Wrap(y0, t.Height, t.WrapT), yb = Wrap(y0 + 1, t.Height, t.WrapT);

        Vector4 c00 = Texel(t, xa, ya), c10 = Texel(t, xb, ya), c01 = Texel(t, xa, yb), c11 = Texel(t, xb, yb);
        return Vector4.Lerp(Vector4.Lerp(c00, c10, fx), Vector4.Lerp(c01, c11, fx), fy);
    }

    private static Vector4 Texel(ModelTexture t, int x, int y)
    {
        int o = (y * t.Width + x) * 4;
        return new Vector4(t.Rgba[o], t.Rgba[o + 1], t.Rgba[o + 2], t.Rgba[o + 3]) * (1f / 255f);
    }

    private static int Wrap(int i, int size, int mode)
    {
        if (mode == ModelTexture.WrapClamp)
            return Math.Clamp(i, 0, size - 1);

        if (mode == ModelTexture.WrapMirror)
        {
            int period = size * 2;
            int m = ((i % period) + period) % period;
            return m < size ? m : period - 1 - m;
        }

        return ((i % size) + size) % size;
    }

    private static float ToRad(float degrees) => degrees * MathF.PI / 180f;
}
