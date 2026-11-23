namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using SparkyEdit.TimelinePanel.Core;

/// <summary>
/// The host half of Auto Motion Blur (Effects/Blur/automotionblur.speffect, its .hlsl carries the marker <c>sparky:automotion</c>): works out, for every frame, the movement the shader blurs along,
/// so nobody has to guess an angle.
/// <para>
/// Two sources, which add (both are affine fields in the picture's uv, <c>V(uv) = t + A (uv - 0.5)</c>, uv per TIMELINE frame, the same six numbers Motion Blur uses, see <see cref="MotionBlurMotion"/>):
/// the FOOTAGE's own movement (a camera pan / tilt / zoom / roll found in the pictures of the video file, <see cref="ContentMotionCache"/>) and the CLIP's movement (its Position / Scale / Rotation keys,
/// tracking, a camera clip: <see cref="MotionBlurMotion.Measure"/> on the layer's model matrices). The sum is scaled by Amount, then shortened when the longest smear in the picture would pass Max length.
/// </para>
/// Floats of the effect (see the .speffect): 0 Motion source, 1 Amount, 2 Shutter angle, 3 Smoothing, 4 Max length, 5 Highlights; 7 and 8 = room around the picture, 9..14 = the movement (written here).
/// Pure maths apart from the cache lookup, allocation free for the layers that have no such effect.
/// </summary>
public static class AutoMotionBlur
{
    /// <summary>The marker the effect's HLSL carries. (Not "sparky:motion": that one belongs to Motion Blur, and this text does not contain it.)</summary>
    public const string Marker = "sparky:automotion";

    private const int FSource = 0, FAmount = 1, FShutter = 2, FSmoothing = 3, FMaxLength = 4;

    private static readonly ConcurrentDictionary<int, bool> s_wants = new();

    /// <summary>What the footage of a layer is, for the movement lookup.</summary>
    /// <param name="Path">The file (the original).</param>
    /// <param name="ProxyPath">Its proxy, measured instead when it exists (null = none).</param>
    /// <param name="FileFps">Frame rate of the file.</param>
    /// <param name="Frame">The source frame of the file shown at this timeline frame (<c>floor(seconds * FileFps)</c>).</param>
    /// <param name="PerTimelineFrame">How many source frames the footage advances per timeline frame, signed: speed * fileFps / timelineFps, negative for a clip that plays backwards.</param>
    /// <param name="RangeLo">First source frame the clip uses (-1 = unknown: nothing is measured ahead).</param>
    /// <param name="RangeHi">Last source frame the clip uses.</param>
    public readonly record struct Footage(string Path, string? ProxyPath, double FileFps, int Frame, double PerTimelineFrame, int RangeLo, int RangeHi);

    /// <summary>True when the effect carries the marker. Cached per renderer index (a replaced effect gets a new index).</summary>
    public static bool IsAuto(SparkyEdit.EffectsPanel.ShaderEffectDefinition def)
        => s_wants.GetOrAdd(def.ShaderIndex, _ => def.Shader.Contains(Marker, StringComparison.Ordinal));

    /// <summary>True when one of the effects carries the marker.</summary>
    public static bool Wants(IReadOnlyList<LayerEffect> effects)
    {
        for (int i = 0; i < effects.Count; i++)
        {
            if (IsAuto(effects[i].Def))
                return true;
        }
        return false;
    }

    /// <summary>True when one of the clip's effects is an Auto Motion Blur (the playback engine puts the cache's version in the signature of such a frame: it is drawn again once its movement is measured).</summary>
    public static bool ClipUses(ClipEffects? effects)
    {
        if (effects == null)
            return false;
        for (int i = 0; i < effects.Items.Count; i++)
        {
            if (SparkyEdit.EffectsPanel.EffectLibrary.Find(effects.Items[i].Ref.DefId) is { } def && IsAuto(def))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Fills the movement of every Auto Motion Blur of the layer and the room its smear needs outside the picture.
    /// <paramref name="footage"/>: the layer's video file (null for a picture, text, adjustment layer: only the clip's own movement exists then).
    /// <paramref name="modelAt"/>: the layer's final model matrix at a timeline frame; <paramref name="firstFrame"/> / <paramref name="lastFrame"/>: the clip's own range (one sided differences at the ends).
    /// <paramref name="aspect"/> = picture width / height. <paramref name="canPad"/>: the quad may be drawn bigger (see <see cref="MotionBlurMotion.Fill"/>).
    /// <paramref name="otherRoom"/>: the room a Motion Blur on the same layer already asked for (one quad, one room). Returns the room for the quad: the SUM of all of them (Stage 4 of the multi pass plan), and every effect that uses room is given it.
    /// </summary>
    public static (float X, float Y) Fill(IReadOnlyList<LayerEffect> effects, Footage? footage, int frame, int firstFrame, int lastFrame, Func<int, Matrix4x4> modelAt,
        double aspect, bool canPad, (float X, float Y) otherRoom, MotionBlurMotion.MotionMeasure? measure = null)
    {
        aspect = aspect > 0.0 && double.IsFinite(aspect) ? aspect : 1.0;

        // The clip's own movement: only measured when some effect wants it
        float[]? clipMotion = null;
        float padX = otherRoom.X, padY = otherRoom.Y;

        for (int i = 0; i < effects.Count; i++)
        {
            if (!IsAuto(effects[i].Def))
                continue;
            float[] v = effects[i].Values;
            if (v.Length < MotionBlurMotion.FirstFloat + 6)
                continue;

            int source = (int)(v[FSource] + 0.5f);          // 0 footage + position, 1 footage only, 2 position only
            var sum = new float[6];

            if (source != 2 && footage is { } f)
                AddFootage(f, Math.Clamp((int)(v[FSmoothing] + 0.5f), 0, 8), sum);

            if (source != 1)
            {
                if (clipMotion == null)
                {
                    clipMotion = new float[6];
                    int prev = Math.Max(frame - 1, firstFrame);
                    int next = Math.Min(frame + 1, Math.Max(lastFrame, firstFrame));
                    if (next > prev)
                    {
                        if (measure != null)
                            measure(prev, frame, next, clipMotion);   // a 3D object: its movement on the canvas
                        else
                            MotionBlurMotion.Measure(modelAt(prev), modelAt(frame), modelAt(next), next - prev, clipMotion);
                    }
                }
                for (int k = 0; k < 6; k++)
                    sum[k] += clipMotion[k];
            }

            float shutter = Math.Max(v[FShutter], 0f) / 360f;
            Finish(sum, EffectiveAmount(v[FAmount]), v[FMaxLength] / 100f, shutter, aspect);
            Array.Copy(sum, 0, v, MotionBlurMotion.FirstFloat, 6);

            if (canPad && v[SparkyEdit.EffectsPanel.ShaderEffectDefinition.StrengthSlot] > 0f && shutter > 0f)
            {
                // The same outline test Motion Blur's Follow Motion does: [mode 1, -, -, shutter angle] and the movement
                float[] probe = [1f, 0f, 0f, v[FShutter], 0.5f, 0.5f];
                (float x, float y) = MotionBlurMotion.PadOf(probe, aspect, sum);
                // Stage 4 of the multi pass plan: summed with what the effects in front asked for (see MotionBlurMotion.Fill)
                padX = Math.Min(padX + x, (float)EffectReach.MaxPad);
                padY = Math.Min(padY + y, (float)EffectReach.MaxPad);
            }
        }

        // One quad, so everything on the layer that smears maps its uv with the same room
        for (int i = 0; i < effects.Count; i++)
        {
            if (!IsAuto(effects[i].Def) && !MotionBlurMotion.IsMotionBlur(effects[i].Def))
                continue;
            float[] v = effects[i].Values;
            if (v.Length < MotionBlurMotion.FirstFloat + 6)
                continue;
            v[MotionBlurMotion.PadFloat] = padX;
            v[MotionBlurMotion.PadFloat + 1] = padY;
        }
        return (padX, padY);
    }

    /// <summary>
    /// The Amount slider (0..400 %) as a factor. Up to 100 % it is the plain percentage (100 % = the movement as it is). Above 100 % the slider is stretched so that its end, 400 %, acts like 4000 %
    /// (a factor of 40): 100 % -> 1, 250 % -> 20.5, 400 % -> 40.
    /// </summary>
    public static float EffectiveAmount(float sliderPercent)
    {
        float a = Math.Max(sliderPercent, 0f);
        return a <= 100f ? a / 100f : 1f + (a - 100f) * (39f / 300f);
    }

    /// <summary>Adds the measured movement of the footage (per timeline frame, smoothed over <paramref name="radius"/> frames either side) to <paramref name="sum"/>. Nothing is added while it is not measured yet.</summary>
    private static void AddFootage(Footage f, int radius, float[] sum)
    {
        if (!ContentMotionCache.Instance.TryGet(f.Path, f.ProxyPath, f.FileFps, f.Frame, radius, f.RangeLo, f.RangeHi, out float[] m))
            return;
        // per SOURCE frame -> per TIMELINE frame (speed, frame rates, direction of play)
        float scale = (float)f.PerTimelineFrame;
        if (!float.IsFinite(scale))
            return;
        for (int k = 0; k < 6; k++)
            sum[k] += m[k] * scale;
    }

    /// <summary>
    /// Scales the movement by <paramref name="amount"/> (1 = as it is), then shortens it so that the longest smear of the picture (the shutter's share of the movement, at the centre and the four corners,
    /// in picture widths) is at most <paramref name="maxLength"/>. Not finite = no movement.
    /// </summary>
    public static void Finish(float[] m, float amount, float maxLength, float shutter, double aspect)
    {
        for (int k = 0; k < 6; k++)
        {
            m[k] *= amount;
            if (!float.IsFinite(m[k]))
            {
                Array.Clear(m, 0, 6);
                return;
            }
        }

        double longest = 0.0;
        for (int c = 0; c < 5; c++)
        {
            double u = c == 4 ? 0.0 : (c & 1) == 0 ? -0.5 : 0.5;
            double w = c == 4 ? 0.0 : (c & 2) == 0 ? -0.5 : 0.5;
            double vx = m[0] + m[2] * u + m[3] * w;
            double vy = m[1] + m[4] * u + m[5] * w;
            longest = Math.Max(longest, Math.Sqrt(vx * vx + (vy / aspect) * (vy / aspect)) * shutter);
        }
        if (longest > maxLength && longest > 0.0)
        {
            float k = (float)(maxLength / longest);
            for (int i = 0; i < 6; i++)
                m[i] *= k;
        }
    }
}
