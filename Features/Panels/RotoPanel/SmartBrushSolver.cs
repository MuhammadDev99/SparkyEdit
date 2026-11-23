namespace SparkyEdit.RotoPanel;

using SparkyEdit.PlaybackPipeline.SceneComposition;
using System;
using System.Collections.Generic;
using System.Numerics;

/// <summary>
/// One brush stroke painted in clip UV space (0..1, y down).
/// <see cref="RadiusUv"/> is the brush RADIUS as a fraction of the picture WIDTH.
/// </summary>
public readonly record struct BrushStroke(Vector2[] Uvs, float RadiusUv, bool IsForeground);

/// <summary>Downsampled RGB working grid of a clip's unmasked frame, used for segmentation and tracking.</summary>
public sealed class FrameRgb
{
    /// <summary>Longest side of the working grid. 512 keeps edges within ~2 px of a full-HD picture and a stroke solve around 75 ms.</summary>
    public const int MaxDim = 512;

    /// <summary>Longest side of the finer grid that small brush edits are solved on (the tracking itself stays on <see cref="MaxDim"/>).</summary>
    public const int FineMaxDim = 1280;

    public int Width { get; }
    public int Height { get; }
    public byte[] Rgb { get; } // Width * Height * 3 (R, G, B)

    public FrameRgb(int width, int height, byte[] rgb)
    {
        Width = width;
        Height = height;
        Rgb = rgb;
    }

    /// <summary>
    /// Samples the clip's unmasked picture into the working grid with 2x2 supersampling (area averaging), so thin edges and
    /// highlights are not aliased. <paramref name="uvToCanvas"/> maps clip UV (0..1) to canvas pixels; null = the canvas is the picture.
    /// </summary>
    public static FrameRgb FromCanvas(byte[] bgra, int canvasW, int canvasH, int srcW, int srcH, Homography? uvToCanvas, int maxDim = MaxDim)
    {
        if (maxDim > MaxDim)
            maxDim = Math.Max(MaxDim, Math.Min(maxDim, Math.Max(canvasW, canvasH))); // never finer than the picture that was rendered
        float aspect = srcH > 0 ? (float)srcW / srcH : (canvasH > 0 ? (float)canvasW / canvasH : 16f / 9f);
        int gw, gh;
        if (aspect >= 1f)
        {
            gw = maxDim;
            gh = Math.Max(32, (int)MathF.Round(maxDim / aspect));
        }
        else
        {
            gh = maxDim;
            gw = Math.Max(32, (int)MathF.Round(maxDim * aspect));
        }

        var rgb = new byte[gw * gh * 3];
        if (uvToCanvas is { } hm)
        {
            System.Threading.Tasks.Parallel.For(0, gh, y =>
            {
                float v0 = (y + 0.25f) / gh;
                float v1 = (y + 0.75f) / gh;
                for (int x = 0; x < gw; x++)
                {
                    float u0 = (x + 0.25f) / gw;
                    float u1 = (x + 0.75f) / gw;
                    float sr = 0f, sg = 0f, sb = 0f;

                    SampleUV(bgra, canvasW, canvasH, hm, u0, v0, ref sr, ref sg, ref sb);
                    SampleUV(bgra, canvasW, canvasH, hm, u1, v0, ref sr, ref sg, ref sb);
                    SampleUV(bgra, canvasW, canvasH, hm, u0, v1, ref sr, ref sg, ref sb);
                    SampleUV(bgra, canvasW, canvasH, hm, u1, v1, ref sr, ref sg, ref sb);

                    int o = ((y * gw) + x) * 3;
                    rgb[o] = (byte)Math.Clamp((int)(sr * 0.25f + 0.5f), 0, 255);
                    rgb[o + 1] = (byte)Math.Clamp((int)(sg * 0.25f + 0.5f), 0, 255);
                    rgb[o + 2] = (byte)Math.Clamp((int)(sb * 0.25f + 0.5f), 0, 255);
                }
            });
        }
        else
        {
            float scaleX = (float)canvasW / gw;
            float scaleY = (float)canvasH / gh;
            System.Threading.Tasks.Parallel.For(0, gh, y =>
            {
                float cy0 = (y + 0.25f) * scaleY - 0.5f;
                float cy1 = (y + 0.75f) * scaleY - 0.5f;
                for (int x = 0; x < gw; x++)
                {
                    float cx0 = (x + 0.25f) * scaleX - 0.5f;
                    float cx1 = (x + 0.75f) * scaleX - 0.5f;
                    float sr = 0f, sg = 0f, sb = 0f;

                    SampleBilinear(bgra, canvasW, canvasH, cx0, cy0, ref sr, ref sg, ref sb);
                    SampleBilinear(bgra, canvasW, canvasH, cx1, cy0, ref sr, ref sg, ref sb);
                    SampleBilinear(bgra, canvasW, canvasH, cx0, cy1, ref sr, ref sg, ref sb);
                    SampleBilinear(bgra, canvasW, canvasH, cx1, cy1, ref sr, ref sg, ref sb);

                    int o = ((y * gw) + x) * 3;
                    rgb[o] = (byte)Math.Clamp((int)(sr * 0.25f + 0.5f), 0, 255);
                    rgb[o + 1] = (byte)Math.Clamp((int)(sg * 0.25f + 0.5f), 0, 255);
                    rgb[o + 2] = (byte)Math.Clamp((int)(sb * 0.25f + 0.5f), 0, 255);
                }
            });
        }
        return new FrameRgb(gw, gh, rgb);
    }

    private static void SampleUV(byte[] bgra, int canvasW, int canvasH, Homography hm, float u, float v, ref float r, ref float g, ref float b)
    {
        float cx, cy;
        if (hm.Apply(u, v) is { } pt)
        {
            cx = pt.X;
            cy = pt.Y;
        }
        else
        {
            cx = u * canvasW;
            cy = v * canvasH;
        }
        SampleBilinear(bgra, canvasW, canvasH, cx - 0.5f, cy - 0.5f, ref r, ref g, ref b);
    }

    /// <summary>Adds the bilinear sample of a BGRA canvas at pixel-centre coordinates (x, y) to the R, G, B sums (edges are clamped).</summary>
    private static void SampleBilinear(byte[] bgra, int w, int h, float x, float y, ref float r, ref float g, ref float b)
    {
        int x0 = (int)MathF.Floor(x), y0 = (int)MathF.Floor(y);
        float fx = x - x0, fy = y - y0;
        int xa = Math.Clamp(x0, 0, w - 1), xb = Math.Clamp(x0 + 1, 0, w - 1);
        int ya = Math.Clamp(y0, 0, h - 1), yb = Math.Clamp(y0 + 1, 0, h - 1);
        int i00 = ((ya * w) + xa) * 4, i10 = ((ya * w) + xb) * 4, i01 = ((yb * w) + xa) * 4, i11 = ((yb * w) + xb) * 4;
        float w00 = (1 - fx) * (1 - fy), w10 = fx * (1 - fy), w01 = (1 - fx) * fy, w11 = fx * fy;
        r += w00 * bgra[i00 + 2] + w10 * bgra[i10 + 2] + w01 * bgra[i01 + 2] + w11 * bgra[i11 + 2];
        g += w00 * bgra[i00 + 1] + w10 * bgra[i10 + 1] + w01 * bgra[i01 + 1] + w11 * bgra[i11 + 1];
        b += w00 * bgra[i00] + w10 * bgra[i10] + w01 * bgra[i01] + w11 * bgra[i11];
    }
}

/// <summary>Result of a Smart Brush segmentation or propagation pass.</summary>
public sealed class SmartBrushResult
{
    /// <summary>Closed contour in clip UV space (0..1, y down), at most <see cref="RotoMask.MaxPoints"/> points.</summary>
    public required Vector2[] Contour { get; init; }

    /// <summary>Mask on the working grid (FrameRgb.Width * FrameRgb.Height), 1 = inside the cutout, 0 = outside.</summary>
    public required float[] AlphaMask { get; init; }

    /// <summary>Foreground colour model (32^3 histogram) of the key frame; handed to the propagation.</summary>
    public required float[] FgHist { get; init; }

    /// <summary>Background colour model (32^3 histogram) of the key frame; handed to the propagation.</summary>
    public required float[] BgHist { get; init; }

    internal static SmartBrushResult From(RotoSegmenter.Output o)
    {
        var alpha = new float[o.Mask.Length];
        for (int i = 0; i < alpha.Length; i++) alpha[i] = o.Mask[i] != 0 ? 1f : 0f;
        return new SmartBrushResult { Contour = o.Contour, AlphaMask = alpha, FgHist = o.FgHist, BgHist = o.BgHist };
    }
}

/// <summary>
/// Smart Brush solver facade. Prefers the SAM-MT GPU sidecar (<see cref="SamMtClient"/>) for segmentation and tracking,
/// falling back automatically to the CPU <see cref="RotoSegmenter"/> graph cut and <see cref="RotoFlow"/> tracker.
/// </summary>
public static class SmartBrushSolver
{
    /// <summary>
    /// Segments the picture from the painted strokes (or refines <paramref name="priorMask"/>).
    /// With no strokes and a <paramref name="priorMask"/> (for example a rasterised hand drawn polygon) the mask is simply turned
    /// into a contour plus colour models for the propagation.
    /// <paramref name="priorFgHist"/> and <paramref name="priorBgHist"/> are accepted for API compatibility and are not used.
    /// </summary>
    public static SmartBrushResult? Solve(
        FrameRgb frame,
        IReadOnlyList<BrushStroke> strokes,
        float[]? priorMask = null,
        float[]? priorFgHist = null,
        float[]? priorBgHist = null)
    {
        RotoSegmenter.Output? o = null;
        bool hasStrokes = false;
        foreach (BrushStroke s in strokes)
        {
            if (s.Uvs.Length > 0)
            {
                hasStrokes = true;
                break;
            }
        }

        if (hasStrokes)
        {
            o = SamMtClient.TrySolve(frame, strokes, priorMask, RotoMask.MaxPoints);
            o ??= RotoSegmenter.SolveStrokes(frame, strokes, RotoMask.MaxPoints);
        }
        if (o == null && priorMask != null)
            o = RotoSegmenter.FromMask(frame, priorMask, RotoMask.MaxPoints);
        return o == null ? null : SmartBrushResult.From(o);
    }

    /// <summary>
    /// A correction painted on a frame whose outline is already known (a paused Track): keeps <paramref name="priorMask"/> and changes it only near the strokes.
    /// The follower is told to start again from the corrected outline the next time it steps (it would otherwise go on from the outline it remembers).
    /// </summary>
    public static SmartBrushResult? Refine(FrameRgb frame, IReadOnlyList<BrushStroke> strokes, float[] priorMask)
    {
        RotoSegmenter.Output? o = RotoSegmenter.RefineWithPrior(frame, strokes, priorMask, RotoMask.MaxPoints);
        if (o == null)
            return null;
        SamMtClient.ForgetFollower();
        return SmartBrushResult.From(o);
    }

    /// <summary>
    /// <see cref="Refine"/> for a small edit, solved on a FINER picture (<paramref name="fine"/>, see <see cref="FrameRgb.FineMaxDim"/>) so thin gaps, fingers and hair can be followed.
    /// <paramref name="priorCoarse"/> and the returned <see cref="SmartBrushResult.AlphaMask"/> stay on the working grid of the tracking (<paramref name="coarseW"/> x <paramref name="coarseH"/>);
    /// only the contour is traced from the fine mask.
    /// </summary>
    public static SmartBrushResult? RefineFine(FrameRgb fine, IReadOnlyList<BrushStroke> strokes, float[] priorCoarse, int coarseW, int coarseH)
    {
        if (priorCoarse.Length != coarseW * coarseH || coarseW <= 0 || coarseH <= 0)
            return null;
        float[] prior = ResampleMask(priorCoarse, coarseW, coarseH, fine.Width, fine.Height);
        RotoSegmenter.Output? o = RotoSegmenter.RefineWithPrior(fine, strokes, prior, RotoMask.MaxPoints, fine: true);
        if (o == null)
            return null;
        SamMtClient.ForgetFollower();

        // the mask for the tracking: the fine mask averaged down to the working grid
        int fw = fine.Width, fh = fine.Height;
        var alpha = new float[coarseW * coarseH];
        for (int y = 0; y < coarseH; y++)
        {
            int y0 = (int)((long)y * fh / coarseH), y1 = Math.Max(y0 + 1, (int)((long)(y + 1) * fh / coarseH));
            for (int x = 0; x < coarseW; x++)
            {
                int x0 = (int)((long)x * fw / coarseW), x1 = Math.Max(x0 + 1, (int)((long)(x + 1) * fw / coarseW));
                int sum = 0, cnt = 0;
                for (int yy = y0; yy < Math.Min(y1, fh); yy++)
                {
                    for (int xx = x0; xx < Math.Min(x1, fw); xx++)
                    {
                        sum += o.Mask[(yy * fw) + xx] != 0 ? 1 : 0;
                        cnt++;
                    }
                }
                alpha[(y * coarseW) + x] = cnt > 0 && sum * 2 >= cnt ? 1f : 0f;
            }
        }
        return new SmartBrushResult { Contour = o.Contour, AlphaMask = alpha, FgHist = o.FgHist, BgHist = o.BgHist };
    }

    /// <summary>Bilinear resize of a 0..1 mask.</summary>
    private static float[] ResampleMask(float[] src, int sw, int sh, int dw, int dh)
    {
        var dst = new float[dw * dh];
        System.Threading.Tasks.Parallel.For(0, dh, y =>
        {
            float fy = ((y + 0.5f) * sh / dh) - 0.5f;
            int y0 = (int)MathF.Floor(fy);
            float ty = fy - y0;
            int ya = Math.Clamp(y0, 0, sh - 1), yb = Math.Clamp(y0 + 1, 0, sh - 1);
            for (int x = 0; x < dw; x++)
            {
                float fx = ((x + 0.5f) * sw / dw) - 0.5f;
                int x0 = (int)MathF.Floor(fx);
                float tx = fx - x0;
                int xa = Math.Clamp(x0, 0, sw - 1), xb = Math.Clamp(x0 + 1, 0, sw - 1);
                float top = (src[(ya * sw) + xa] * (1 - tx)) + (src[(ya * sw) + xb] * tx);
                float bot = (src[(yb * sw) + xa] * (1 - tx)) + (src[(yb * sw) + xb] * tx);
                dst[(y * dw) + x] = (top * (1 - ty)) + (bot * ty);
            }
        });
        return dst;
    }

    /// <summary>
    /// Propagates the mask of <paramref name="prevFrame"/> onto <paramref name="nextFrame"/>. Returns null when the object is lost.
    /// <paramref name="fgHist"/>/<paramref name="bgHist"/> are the key-frame colour models (used if CPU fallback runs).
    /// </summary>
    public static SmartBrushResult? PropagateStep(
        FrameRgb prevFrame,
        float[] prevMask,
        FrameRgb nextFrame,
        float[]? fgHist,
        float[]? bgHist)
    {
        RotoSegmenter.Output? o = SamMtClient.TryPropagateStep(prevFrame, prevMask, nextFrame, RotoMask.MaxPoints);
        if (o == null)
        {
            if ((fgHist == null || fgHist.Length == 0 || bgHist == null || bgHist.Length == 0)
                && prevMask.Length == prevFrame.Width * prevFrame.Height)
            {
                var prevBytes = new byte[prevMask.Length];
                for (int i = 0; i < prevMask.Length; i++)
                    prevBytes[i] = prevMask[i] > 0.5f ? (byte)1 : (byte)0;
                RotoSegmenter.MaskModels(prevFrame, prevBytes, out fgHist, out bgHist);
            }
            o = RotoFlow.PropagateStep(prevFrame, prevMask, nextFrame, fgHist, bgHist, RotoMask.MaxPoints);
        }
        return o == null ? null : SmartBrushResult.From(o);
    }
}
