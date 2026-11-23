namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;

/// <summary>
/// Measures how a layer moves ON SCREEN from one frame to the next and writes it into the effects that ask for it (Motion Blur: its .hlsl carries the marker <c>sparky:motion</c>).
/// <para>
/// A layer is a flat quad, so where its picture sits on screen is a homography H(frame): uv -> (x / w, y / w) of the layer's final model matrix (the one the renderer gets: keys, tracking, physics,
/// sequences, the camera clip's view and the perspective fold are all in it). The pixel at uv now shows the layer point that sat at the same screen place one frame ago:
/// <c>uvPrev = Hprev^-1(Hnow(uv))</c>, and will show <c>uvNext = Hnext^-1(Hnow(uv))</c>. The velocity toward the previous frame is <c>(uvPrev - uvNext) / (next - prev)</c> in uv per frame,
/// centred on this frame (no lag, no lead). The field is fitted with an affine map <c>V(uv) = t + A (uv - 0.5)</c> (it captures slide, turn, zoom and shear; perspective is right to first order),
/// which is six floats: they go into floats 9..14 of the effect's values (values3.yzw, values4.xyz). The shader does the rest.
/// </para>
/// Pure maths (no GPU, no UI), allocation free for the layers that have no such effect.
/// </summary>
public static class MotionBlurMotion
{
    /// <summary>The marker an effect's HLSL carries to receive the layer's movement.</summary>
    public const string Marker = "sparky:motion";

    /// <summary>First float of the six (of the effect's 16): Tx, Ty, a00, a01, a10, a11 follow. Keep in step with Effects/Blur/motionblur.hlsl.</summary>
    public const int FirstFloat = 9;

    private static readonly ConcurrentDictionary<int, bool> s_wants = new();

    /// <summary>True when this effect carries the marker (cached like <see cref="Wants"/>).</summary>
    public static bool IsMotionBlur(SparkyEdit.EffectsPanel.ShaderEffectDefinition def)
        => s_wants.GetOrAdd(def.ShaderIndex, _ => def.Shader.Contains(Marker, StringComparison.Ordinal));

    /// <summary>True when one of the effects carries the marker. Cached per renderer index (a replaced effect gets a new index).</summary>
    public static bool Wants(IReadOnlyList<LayerEffect> effects)
    {
        for (int i = 0; i < effects.Count; i++)
        {
            SparkyEdit.EffectsPanel.ShaderEffectDefinition def = effects[i].Def;
            if (s_wants.GetOrAdd(def.ShaderIndex, _ => def.Shader.Contains(Marker, StringComparison.Ordinal)))
                return true;
        }
        return false;
    }

    /// <summary>First float of the two that carry the room around the picture (per side, in picture widths / heights): values2.w and values3.x. Keep in step with EffectLibrary.WithStrength (marker sparky:pad).</summary>
    public const int PadFloat = 7;

    /// <summary>Largest room added on each side (picture widths / heights): the quad is at most 2.5 times as wide / tall. A smear longer than that is cut there.</summary>
    public const double MaxPad = 0.75;

    /// <summary>
    /// Fills the movement of every effect that wants it and the room its smear needs outside the picture. <paramref name="firstFrame"/> / <paramref name="lastFrame"/> bound the frames that may be asked
    /// (the clip's own range), so the first and last frame use a one sided difference. <paramref name="modelAt"/> returns the layer's final model matrix at a frame. <paramref name="aspect"/> = picture width / height.
    /// <paramref name="canPad"/>: the layer is a picture whose quad may be made bigger (not text, not an adjustment layer, not inside a shader transition).
    /// Returns the room (X per side in picture widths, Y in picture heights; 0, 0 = none): the caller draws the quad that much bigger. Every Motion Blur on the layer gets the same room (the quad is one).
    /// </summary>
    public static (float X, float Y) Fill(IReadOnlyList<LayerEffect> effects, int frame, int firstFrame, int lastFrame, Func<int, Matrix4x4> modelAt, double aspect, bool canPad, MotionMeasure? measure = null)
    {
        int prev = Math.Max(frame - 1, firstFrame);
        int next = Math.Min(frame + 1, Math.Max(lastFrame, firstFrame));
        float[] m = new float[6];
        if (next > prev)
        {
            if (measure != null)
                measure(prev, frame, next, m);   // a 3D object: its movement on the canvas, see MeasureObject
            else
                Measure(modelAt(prev), modelAt(frame), modelAt(next), next - prev, m);
        }

        float padX = 0f, padY = 0f;
        for (int i = 0; i < effects.Count; i++)
        {
            if (!s_wants.GetOrAdd(effects[i].Def.ShaderIndex, _ => effects[i].Def.Shader.Contains(Marker, StringComparison.Ordinal)))
                continue;
            float[] v = effects[i].Values;
            if (v.Length < FirstFloat + 6)
                continue;
            Array.Copy(m, 0, v, FirstFloat, 6);
            if (canPad && v[ShaderEffectDefinitionStrengthSlot] > 0f)
            {
                (float x, float y) = PadOf(v, aspect, m);
                // Stage 4 of the multi pass plan: rooms of the effects on a layer are SUMMED (each effect smears what the one before it left), not maxed. The quad is one, so the layer's room is the total.
                padX = Math.Min(padX + x, (float)EffectReach.MaxPad);
                padY = Math.Min(padY + y, (float)EffectReach.MaxPad);
            }
        }

        // One quad, so every Motion Blur on the layer maps its uv with the same room
        for (int i = 0; i < effects.Count; i++)
        {
            if (!s_wants.GetOrAdd(effects[i].Def.ShaderIndex, _ => effects[i].Def.Shader.Contains(Marker, StringComparison.Ordinal)))
                continue;
            float[] v = effects[i].Values;
            if (v.Length < FirstFloat + 6)
                continue;
            v[PadFloat] = padX;
            v[PadFloat + 1] = padY;
        }
        return (padX, padY);
    }

    /// <summary>Fills the six numbers (Tx, Ty, a00, a01, a10, a11) of the layer's movement from the frame before, this one and the one after. Used instead of <see cref="Measure"/> for a 3D object.</summary>
    public delegate void MotionMeasure(int prev, int now, int next, float[] result);

    /// <summary>
    /// The movement of a built-in 3D object / imported model ON THE CANVAS, as the same six numbers <see cref="Measure"/> gives a flat picture, in canvas uv per frame (toward the previous frame). The effect of such an
    /// object runs on a canvas sized picture of it alone (SR_BeginIsolate), so uv is the canvas'. <paramref name="projectedAt"/> returns the object's matrix at a frame: unit mesh -> world, camera view and perspective
    /// fold already applied (the matrix the renderer's camera then divides by W). Nine points of the mesh's box (the centre and the eight corners) are followed through the three frames and V(uv) = t + A (uv - 0.5)
    /// is fitted to their velocities by least squares (a little ridge on A keeps a flat or edge on object stable): a slide, a zoom (depth) and a turn come out right to first order, a spin about its own axis as a swirl.
    /// All zeros when the object does not move or is behind the camera.
    /// </summary>
    public static void MeasureObject(Func<int, Matrix4x4> projectedAt, int prev, int now, int next, double canvasAspect, float[] result)
    {
        Array.Clear(result, 0, 6);
        int span = next - prev;
        if (span <= 0 || !(canvasAspect > 0.0) || !double.IsFinite(canvasAspect))
            return;
        Matrix4x4 mPrev = projectedAt(prev), mNow = projectedAt(now), mNext = projectedAt(next);

        double halfH = ScenePolicy.CanvasWorldHeight / 2.0, halfW = halfH * canvasAspect;
        bool Screen(Matrix4x4 m, Vector3 p, out double u, out double v)
        {
            Vector4 c = Vector4.Transform(new Vector4(p, 1f), m);   // row vectors, like the renderer
            u = v = 0.0;
            if (!(c.W > 1e-6f) || !float.IsFinite(c.X) || !float.IsFinite(c.Y))
                return false;
            u = c.X / c.W / (2.0 * halfW) + 0.5;
            v = 0.5 - c.Y / c.W / (2.0 * halfH);
            return true;
        }

        // normal equations of  V = t + a * x + b * y  (x, y = uv - 0.5), one right hand side per component of V
        double n = 0, sx = 0, sy = 0, sxx = 0, sxy = 0, syy = 0;
        double[] rhs = new double[6];   // [sum Vx, sum Vx*x, sum Vx*y, sum Vy, sum Vy*x, sum Vy*y]
        for (int i = 0; i < 9; i++)
        {
            int c = i - 1;   // 0 = the centre, 1..8 = the corners of the box
            Vector3 p = i == 0 ? Vector3.Zero : new Vector3((c & 1) == 0 ? -0.5f : 0.5f, (c & 2) == 0 ? -0.5f : 0.5f, (c & 4) == 0 ? -0.5f : 0.5f);
            if (!Screen(mNow, p, out double un, out double vn) || !Screen(mPrev, p, out double up, out double vp) || !Screen(mNext, p, out double ux, out double vx))
                continue;
            double x = un - 0.5, y = vn - 0.5;
            double velX = (up - ux) / span, velY = (vp - vx) / span;
            n += 1; sx += x; sy += y; sxx += x * x; sxy += x * y; syy += y * y;
            rhs[0] += velX; rhs[1] += velX * x; rhs[2] += velX * y;
            rhs[3] += velY; rhs[4] += velY * x; rhs[5] += velY * y;
        }
        if (n < 3)
            return;

        double ridge = 1e-3 * n;
        // 3x3 system  [n sx sy; sx sxx+r sxy; sy sxy syy+r] * (t, a, b) = rhs
        double a11 = n, a12 = sx, a13 = sy, a21 = sx, a22 = sxx + ridge, a23 = sxy, a31 = sy, a32 = sxy, a33 = syy + ridge;
        double det = a11 * (a22 * a33 - a23 * a32) - a12 * (a21 * a33 - a23 * a31) + a13 * (a21 * a32 - a22 * a31);
        if (Math.Abs(det) < 1e-18)
            return;
        double[] Solve(double r1, double r2, double r3)
        {
            double dt = r1 * (a22 * a33 - a23 * a32) - a12 * (r2 * a33 - a23 * r3) + a13 * (r2 * a32 - a22 * r3);
            double da = a11 * (r2 * a33 - a23 * r3) - r1 * (a21 * a33 - a23 * a31) + a13 * (a21 * r3 - r2 * a31);
            double db = a11 * (a22 * r3 - r2 * a32) - a12 * (a21 * r3 - r2 * a31) + r1 * (a21 * a32 - a22 * a31);
            return [dt / det, da / det, db / det];
        }
        double[] fx = Solve(rhs[0], rhs[1], rhs[2]);
        double[] fy = Solve(rhs[3], rhs[4], rhs[5]);
        double[] r = [fx[0], fy[0], fx[1], fx[2], fy[1], fy[2]];   // Tx, Ty, a00, a01, a10, a11
        for (int i = 0; i < 6; i++)
        {
            if (!double.IsFinite(r[i]))
            {
                Array.Clear(result, 0, 6);
                return;
            }
            result[i] = (float)r[i];
        }
    }

    private const int ShaderEffectDefinitionStrengthSlot = SparkyEdit.EffectsPanel.ShaderEffectDefinition.StrengthSlot;

    /// <summary>
    /// How far outside the picture the smear of one Motion Blur reaches, per side, in picture widths (X) and heights (Y). <paramref name="v"/> = the effect's values (Mode, Amount, Angle, Shutter, Centre x, y ...,
    /// see motionblur.speffect), <paramref name="m"/> = the clip's movement (Tx, Ty, a00, a01, a10, a11). Found by sending the picture's outline (32 points) through the inverse of what a tap does,
    /// for five moments of the shutter: where would a pixel have to be to receive that outline's colour? Less than 0.2 % of the picture is no room at all (a clip that stands still keeps its own quad).
    /// </summary>
    public static (float X, float Y) PadOf(float[] v, double aspect, float[] m)
    {
        int mode = (int)(v[0] + 0.5f);
        double amount = v[1];
        double angle = v[2] * Math.PI / 180.0;
        double shutter = Math.Max(v[3], 0f) / 360.0;
        double cx = v[4], cy = v[5];
        aspect = aspect > 0.0 && double.IsFinite(aspect) ? aspect : 1.0;

        double minX = 0, maxX = 1, minY = 0, maxY = 1;
        bool any = false;
        for (int i = 0; i < 32; i++)
        {
            double f = (i % 8) / 8.0;
            (double qx, double qy) = (i / 8) switch { 0 => (f, 0.0), 1 => (1.0, f), 2 => (1.0 - f, 1.0), _ => (0.0, 1.0 - f) };
            for (int k = -2; k <= 2; k++)
            {
                double t = k * 0.25;
                double x, y;
                if (mode == 0)
                {
                    x = qx - Math.Cos(angle) * amount / 100.0 * t;
                    y = qy + Math.Sin(angle) * aspect * amount / 100.0 * t;
                }
                else if (mode == 1)
                {
                    double kk = shutter * t;
                    double a = 1 + kk * m[2], b = kk * m[3], c = kk * m[4], d = 1 + kk * m[5];
                    double det = a * d - b * c;
                    if (Math.Abs(det) < 1e-6)
                        continue;
                    double rx = qx - 0.5 - kk * m[0], ry = qy - 0.5 - kk * m[1];
                    x = 0.5 + (d * rx - b * ry) / det;
                    y = 0.5 + (-c * rx + a * ry) / det;
                }
                else if (mode == 2)
                {
                    double sc = 1 + amount / 100.0 * t;
                    if (sc < 0.2)
                        continue;
                    x = cx + (qx - cx) / sc;
                    y = cy + (qy - cy) / sc;
                }
                else
                {
                    double ang = amount * Math.PI / 180.0 * t;
                    double px = (qx - cx) * aspect, py = qy - cy;
                    x = cx + (px * Math.Cos(ang) + py * Math.Sin(ang)) / aspect;
                    y = cy + (-px * Math.Sin(ang) + py * Math.Cos(ang));
                }
                if (!double.IsFinite(x) || !double.IsFinite(y))
                    continue;
                any = true;
                minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
            }
        }
        if (!any)
            return (0f, 0f);

        double px2 = Math.Max(-minX, maxX - 1.0), py2 = Math.Max(-minY, maxY - 1.0);
        px2 = px2 < 0.002 ? 0.0 : Math.Min(px2 + 0.01, MaxPad);
        py2 = py2 < 0.002 ? 0.0 : Math.Min(py2 + 0.01, MaxPad);
        return ((float)px2, (float)py2);
    }

    /// <summary>
    /// The six numbers (Tx, Ty, a00, a01, a10, a11) of V(uv) = t + A (uv - 0.5): uv per frame, toward the previous frame, from the model matrices of the frame before, this one and the one after
    /// (<paramref name="span"/> frames apart). All zeros when the layer does not move or the maths is not usable (a collapsed or non finite matrix).
    /// </summary>
    public static void Measure(Matrix4x4 prev, Matrix4x4 now, Matrix4x4 next, int span, float[] result)
    {
        Array.Clear(result, 0, 6);
        if (span <= 0 || !Homography3(now, out double[] hNow) || !Homography3(prev, out double[] hPrev) || !Homography3(next, out double[] hNext))
            return;
        if (!Invert(hPrev, out double[] iPrev) || !Invert(hNext, out double[] iNext))
            return;

        const double d = 0.25;
        (double x, double y) Vel(double u, double v)
        {
            if (!Apply(hNow, u, v, out double sx, out double sy))
                return (double.NaN, double.NaN);
            if (!Apply(iPrev, sx, sy, out double pu, out double pv) || !Apply(iNext, sx, sy, out double nu, out double nv))
                return (double.NaN, double.NaN);
            return ((pu - nu) / span, (pv - nv) / span);
        }

        var c = Vel(0.5, 0.5);
        var xp = Vel(0.5 + d, 0.5);
        var xm = Vel(0.5 - d, 0.5);
        var yp = Vel(0.5, 0.5 + d);
        var ym = Vel(0.5, 0.5 - d);

        double[] r =
        [
            c.x, c.y,
            (xp.x - xm.x) / (2 * d), (yp.x - ym.x) / (2 * d),   // a00 = dVx/du, a01 = dVx/dv
            (xp.y - xm.y) / (2 * d), (yp.y - ym.y) / (2 * d),   // a10 = dVy/du, a11 = dVy/dv
        ];
        for (int i = 0; i < 6; i++)
        {
            if (!double.IsFinite(r[i]))
            {
                Array.Clear(result, 0, 6);
                return;
            }
            result[i] = (float)r[i];
        }
    }

    // uv (u, v, 1) -> [x y w] of the model matrix (row vector convention): local = (u - 0.5, 0.5 - v, 0, 1), as the vertex shader does
    private static bool Homography3(Matrix4x4 m, out double[] h)
    {
        h =
        [
            m.M11, -m.M21, -0.5 * m.M11 + 0.5 * m.M21 + m.M41,
            m.M12, -m.M22, -0.5 * m.M12 + 0.5 * m.M22 + m.M42,
            m.M14, -m.M24, -0.5 * m.M14 + 0.5 * m.M24 + m.M44,
        ];
        foreach (double v in h)
        {
            if (!double.IsFinite(v))
                return false;
        }
        return true;
    }

    private static bool Apply(double[] h, double u, double v, out double x, out double y)
    {
        double w = h[6] * u + h[7] * v + h[8];
        x = y = 0.0;
        if (Math.Abs(w) < 1e-12)
            return false;
        x = (h[0] * u + h[1] * v + h[2]) / w;
        y = (h[3] * u + h[4] * v + h[5]) / w;
        return true;
    }

    private static bool Invert(double[] h, out double[] inv)
    {
        double a = h[0], b = h[1], c = h[2], d = h[3], e = h[4], f = h[5], g = h[6], i2 = h[7], j = h[8];
        double co0 = e * j - f * i2, co1 = f * g - d * j, co2 = d * i2 - e * g;
        double det = a * co0 + b * co1 + c * co2;
        inv = new double[9];
        if (Math.Abs(det) < 1e-18)
            return false;
        double k = 1.0 / det;
        inv[0] = co0 * k;           inv[1] = (c * i2 - b * j) * k; inv[2] = (b * f - c * e) * k;
        inv[3] = co1 * k;           inv[4] = (a * j - c * g) * k;  inv[5] = (c * d - a * f) * k;
        inv[6] = co2 * k;           inv[7] = (b * g - a * i2) * k; inv[8] = (a * e - b * d) * k;
        return true;
    }
}
