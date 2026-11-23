namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using SparkyEdit.AssetPanel;
using SparkyEdit.EffectsPanel;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;

/// <summary>
/// The Handheld effect on a built-in 3D object (cube, sphere) or an imported model.
/// Handheld only drifts, rolls and zooms: it never deforms. On a flat picture that is done by the effect's shader (handheld.hlsl). On a 3D object it must be a real move of the object, not a resampled picture of it:
/// then the depth buffer, the shadow, the lighting and the depth of field all see the object where it really is, and nothing is resampled (no blur).
/// Like tracking (<see cref="SparkyEdit.Tracking.TrackOffset"/>) and Physics the result is ADDED on top of the clip's own Position, Rotation and Scale whenever the clip is drawn (<see cref="SceneBuilder.Param"/>).
/// <see cref="SceneBuilder"/> leaves the effect out of the object's picture chain (see <c>ObjectEffectsOf</c>), so it never moves the object twice.
/// The motion is the shader's, value for value (same noise, same speeds): drift + tremor -> Position, the roll -> Rotation Z, the breathing zoom -> Scale.
/// It moves the object about its OWN pivot (the shader turns and zooms the picture about the canvas centre). "Zoom to hide edges" and the effect's own "Motion blur" do nothing here: a 3D object has no picture edge to hide,
/// and the Motion Blur effect measures the object's real movement (including this one) by itself.
/// Particle clouds and flat layers keep the picture path.
/// </summary>
public static class HandheldOffset
{
    /// <summary>The library id of the Handheld effect (handheld.speffect).</summary>
    public const string EffectId = "handheld";

    /// <summary>The move of one frame: Position in picture heights, the roll in degrees, the scale factor of the picture.</summary>
    public readonly record struct Motion(double ContentX, double ContentY, double RollDegrees, double Scale, double CanvasAspect);

    /// <summary>True for a clip Handheld moves as a real transform: a cube, a sphere or an imported model.</summary>
    public static bool CanCarry(Clip clip) =>
        clip.Type == ClipType.ThreeD && (clip.Asset is ModelAsset || clip.Asset is PrimitiveAsset { Shape: PrimitiveShape.Cube or PrimitiveShape.Sphere });

    /// <summary>True when this effect is Handheld.</summary>
    public static bool IsHandheld(ShaderEffectDefinition def) => string.Equals(def.Id, EffectId, StringComparison.Ordinal);

    // ------------------------------------------------------------------------------------------------------ what the scene builder calls

    /// <summary><paramref name="position"/> with the drift and tremor added (Position units: percent of the canvas). Unchanged for a clip without Handheld.</summary>
    public static ParamValue ApplyPosition(Clip clip, int localFrame, ParamValue position, EffectScrubSession? scrub)
    {
        if (At(clip, localFrame, scrub) is not { } m)
            return position;

        // The shader samples the picture at (p * z + off): the content moves by -off, in picture heights (x: along the canvas width, y: down the picture)
        double dx = m.ContentX / m.CanvasAspect * 100.0 / ScenePolicy.PositionPercentOfCanvas;
        double dy = m.ContentY * 100.0 / ScenePolicy.PositionPercentOfCanvas * (ScenePolicy.PositionYPointsDown ? 1.0 : -1.0);
        return new ParamValue(position.X + dx, position.Y + dy, position.Z, position.W);
    }

    /// <summary><paramref name="rotation"/> with the roll added (degrees, about Z). Unchanged for a clip without Handheld.</summary>
    public static ParamValue ApplyRotation(Clip clip, int localFrame, ParamValue rotation, EffectScrubSession? scrub)
        => At(clip, localFrame, scrub) is { } m ? new ParamValue(rotation.X, rotation.Y, rotation.Z + m.RollDegrees, rotation.W) : rotation;

    /// <summary><paramref name="scale"/> multiplied by the breathing zoom (percent, all three axes: the object grows, it is not stretched). Unchanged for a clip without Handheld.</summary>
    public static ParamValue ApplyScale(Clip clip, int localFrame, ParamValue scale, EffectScrubSession? scrub)
        => At(clip, localFrame, scrub) is { } m ? new ParamValue(scale.X * m.Scale, scale.Y * m.Scale, scale.Z * m.Scale, scale.W) : scale;

    // ------------------------------------------------------------------------------------------------------ the motion

    /// <summary>The Handheld move of the clip at a clip-local frame. Null: the clip carries none (or it is switched off, or its amounts are zero).</summary>
    public static Motion? At(Clip clip, int localFrame, EffectScrubSession? scrub)
    {
        if (!CanCarry(clip) || !FindEffect(clip, out ShaderEffectDefinition def, out EffectRef fx))
            return null;

        Timeline? timeline = clip.Track?.Timeline;
        if (timeline == null)
            return null;

        // The effect's floats in the order of handheld.speffect: Amount, Speed, Rotation, Tremor, Breathing, Motion blur, Seed, (7, 8 = room), Zoom to hide edges = float 9; the Strength in the last slot
        float[] v = new float[ShaderEffectDefinition.MaxFloats];
        def.Pack(key => SceneBuilder.Param(clip, fx, key, localFrame, scrub), v, 0);

        double strength = Math.Clamp(v[ShaderEffectDefinition.StrengthSlot], 0.0, 1.0);
        double amt = Math.Max(v[0], 0f) / 100.0 * strength;               // picture heights
        double speed = v[1];
        double rot = Math.Max(v[2], 0f) * Math.PI / 180.0 * strength;
        double tremor = Math.Clamp(v[3] / 100.0, 0.0, 1.0);
        double breath = v[4] / 100.0 * strength;
        double seed = v[6] * 4.0;
        if (amt < 0.00001 && rot < 0.00001 && breath < 0.00001)
            return null;

        double fps = Math.Max(1.0, timeline.FrameRate.ToFps());
        double t = Math.Max(0, localFrame) * clip.Speed / fps;            // what the shader sees as e.time
        double x = t * 0.9 * speed;                                       // the slow wander
        double y = t * 7.5 * speed;                                       // the fine tremor

        double offX = F(x, seed) * amt + N(y, seed + 6.0) * (amt * 0.5 * tremor);
        double offY = F(x, seed + 1.0) * amt + N(y, seed + 7.0) * (amt * 0.5 * tremor);
        double roll = F(x * 1.3, seed + 2.0) * rot;
        double z = Math.Max(0.1, 1.0 + breath * Math.Sin(6.2831853 * 0.22 * speed * t + seed));

        double aspect = Math.Max(1e-6, (double)Math.Max(1, timeline.Width) / Math.Max(1, timeline.Height));
        // The picture is sampled at (R(a) * p * z + off), so the content moves by -off, turns by -a and is zoomed by 1 / z
        return new Motion(-offX, -offY, -roll * 180.0 / Math.PI, 1.0 / z, aspect);
    }

    /// <summary>The first switched on Handheld of the clip.</summary>
    private static bool FindEffect(Clip clip, out ShaderEffectDefinition def, out EffectRef fx)
    {
        def = null!;
        fx = default;
        if (!clip.FxEnabled || clip.Effects == null)
            return false;
        for (int i = 0; i < clip.Effects.Items.Count; i++)
        {
            EffectInstance inst = clip.Effects.Items[i];
            if (inst.Enabled && EffectLibrary.Find(inst.Ref.DefId) is { } found && IsHandheld(found))
            {
                def = found;
                fx = inst.Ref;
                return true;
            }
        }
        return false;
    }

    // ------------------------------------------------------------------------------------------------------ handheld.hlsl, the same noise (H, N, F)

    private static double Frac(double v) => v - Math.Floor(v);

    private static double H(double n)
    {
        double p = Frac((n + 0.37) * 0.1031);
        p *= p + 33.33;
        p *= p + p;
        return Frac(p);
    }

    private static double N(double x, double k)
    {
        double i = Math.Floor(x);
        double f = x - i;
        f = f * f * f * (f * (f * 6.0 - 15.0) + 10.0);
        double a = H(i + k * 57.0), b = H(i + 1.0 + k * 57.0);
        return (a + (b - a) * f) * 2.0 - 1.0;
    }

    private static double F(double x, double k) => (N(x, k) + 0.5 * N(x * 2.17 + 11.3, k + 0.5)) * 0.6667;
}
