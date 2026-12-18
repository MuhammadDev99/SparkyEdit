namespace SparkyEdit.EffectsPanel;

using System;
using System.Numerics;

/// <summary>
/// The MASK effect (Effects/Utility/clipmask.speffect): cuts the clip itself to a shape. It reuses the mask every picture effect has (<see cref="EffectMask"/>); its shader turns the picture
/// transparent and the mask's Invert is flipped here, so the clip stays inside the shape and goes transparent outside it.
/// <para>
/// On a SEQUENCE clip the effects run on every layer inside it, each in its own picture (SceneBuilder.WithSequenceEffects). A shape measured in each layer's picture would give every layer
/// its own oval. <see cref="ToLayer"/> keeps the shape in the sequence's frame instead: it turns it into an outline (picture units of the sequence), maps every point through the layer's
/// transform into that layer's picture and hands the shader a Custom polygon. Cutting every layer by the same region and stacking them equals cutting the stacked group once (normal blending),
/// so no extra render pass is needed.
/// </para>
/// </summary>
public static class ClipMask
{
    public const string Id = "clipmask";

    public static string DefId => ShaderEffectDefinition.IdPrefix + Id;

    public static bool Is(ShaderEffectDefinition def) => string.Equals(def.Id, Id, StringComparison.Ordinal);

    public static bool IsDefId(string defId) => string.Equals(defId, DefId, StringComparison.Ordinal);

    private const int EllipseSteps = 96;
    private const int CornerSteps = 8;

    /// <summary>
    /// The header of a Mask effect as the shader needs it, or null when its mask is off (then it must not run at all: with no mask it would cut the whole clip).
    /// The effect's Invert is flipped: the shader cuts where the mask covers, and the user's shape is where the clip should STAY.
    /// </summary>
    public static float[]? ForShader(float[]? header)
    {
        if (header == null)
            return null;
        header[1] = header[1] > 0.5f ? 0f : 1f;
        return header;
    }

    /// <summary>
    /// A Mask effect's header (already through <see cref="ForShader"/>) and points, measured in a SEQUENCE's frame, mapped into one layer inside it.
    /// <paramref name="layerToSeq"/>: the layer's unit quad (x, y in -0.5..0.5, +y up) into the sequence's canvas world (centred, +y up, <paramref name="seqWorldW"/> by <paramref name="seqWorldH"/>).
    /// Null when the layer is edge-on (nothing to cut).
    /// </summary>
    public static (float[] Header, float[] Points)? ToLayer(float[] header, float[]? points, Matrix4x4 layerToSeq, double seqWorldW, double seqWorldH)
    {
        float seqAspect = (float)(seqWorldW / seqWorldH);
        Vector2[]? outline = OutlineInSequence(header, points, seqAspect);
        if (outline == null || outline.Length < 3)
            return null;

        // The flat layer's own 2D part of the matrix (row vectors): world = qx * (M11, M12) + qy * (M21, M22) + (M41, M42)
        double a = layerToSeq.M11, b = layerToSeq.M12, c = layerToSeq.M21, d = layerToSeq.M22;
        double tx = layerToSeq.M41, ty = layerToSeq.M42;
        double det = (a * d) - (b * c);
        if (Math.Abs(det) < 1e-12)
            return null;

        int n = Math.Min(outline.Length, EffectMask.PoolPoints);
        var result = new float[n * 2];
        for (int i = 0; i < n; i++)
        {
            Vector2 su = outline[i];
            double wx = (su.X - 0.5) * seqWorldW;
            double wy = (0.5 - su.Y) * seqWorldH;
            double rx = wx - tx, ry = wy - ty;
            double qx = ((rx * d) - (ry * c)) / det;
            double qy = ((ry * a) - (rx * b)) / det;
            result[i * 2] = (float)(qx + 0.5);
            result[(i * 2) + 1] = (float)(0.5 - qy);
        }

        // Feather and expansion are distances in the picture's height: the layer's height is not the sequence's, so they are scaled to stay the same on screen
        double layerHeightInSeq = Math.Sqrt((c * c) + (d * d)) / seqWorldH;
        float k = layerHeightInSeq > 1e-9 ? (float)(1.0 / layerHeightInSeq) : 1f;

        var h = (float[])header.Clone();
        h[0] = EffectMask.ModeCustom;
        h[2] *= k;
        h[3] *= k;
        h[12] = n;
        h[13] = 0f;
        return (h, result);
    }

    /// <summary>The mask's outline in the sequence's picture units (0..1, y down): the Custom points as they are, a rectangle or an ellipse traced as a polygon.</summary>
    private static Vector2[]? OutlineInSequence(float[] h, float[]? points, float aspect)
    {
        int mode = (int)Math.Round(h[0]);
        if (mode == EffectMask.ModeCustom)
        {
            if (points == null || points.Length < 6)
                return null;
            var outline = new Vector2[points.Length / 2];
            for (int i = 0; i < outline.Length; i++)
                outline[i] = new Vector2(points[i * 2], points[(i * 2) + 1]);
            return outline;
        }

        if (mode != EffectMask.ModeRectangle && mode != EffectMask.ModeEllipse)
            return null;

        aspect = aspect > 0.0001f ? aspect : 1f;
        var centre = new Vector2(h[4], h[5]);
        float hx = Math.Max(h[6] * aspect, 0.0001f), hy = Math.Max(h[7], 0.0001f); // half size in picture heights
        float cs = MathF.Cos(h[8]), sn = MathF.Sin(h[8]);
        Vector2 ToUv(float lx, float ly) => new(centre.X + (((lx * cs) - (ly * sn)) / aspect), centre.Y + (lx * sn) + (ly * cs));

        if (mode == EffectMask.ModeEllipse)
        {
            var e = new Vector2[EllipseSteps];
            for (int i = 0; i < EllipseSteps; i++)
            {
                float t = i * MathF.Tau / EllipseSteps;
                e[i] = ToUv(hx * MathF.Cos(t), hy * MathF.Sin(t));
            }
            return e;
        }

        float r = Math.Clamp(h[9], 0f, 1f) * Math.Min(hx, hy);
        if (r <= 1e-6f)
            return [ToUv(-hx, -hy), ToUv(hx, -hy), ToUv(hx, hy), ToUv(-hx, hy)];

        // corners in order: top left, top right, bottom right, bottom left (y down), each an arc of a quarter circle
        (float Sx, float Sy, float From)[] corners = [(-1, -1, MathF.PI), (1, -1, MathF.PI * 1.5f), (1, 1, 0f), (-1, 1, MathF.PI * 0.5f)];
        var rr = new Vector2[corners.Length * (CornerSteps + 1)];
        int at = 0;
        foreach ((float sx, float sy, float from) in corners)
        {
            float ox = sx * (hx - r), oy = sy * (hy - r);
            for (int i = 0; i <= CornerSteps; i++)
            {
                float a = from + (MathF.PI * 0.5f * i / CornerSteps);
                rr[at++] = ToUv(ox + (r * MathF.Cos(a)), oy + (r * MathF.Sin(a)));
            }
        }
        return rr;
    }
}
