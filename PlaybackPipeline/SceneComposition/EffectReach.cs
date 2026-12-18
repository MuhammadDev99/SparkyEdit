namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

/// <summary>
/// Room around the picture for effects that reach OUTSIDE it without measuring any movement (Glow: marker <c>sparky:reach</c> in its .hlsl). Same mechanism as Motion Blur's smear
/// (marker <c>sparky:pad</c>, see <see cref="MotionBlurMotion"/>): the scene builder draws the picture's quad bigger and the effect wrapper maps its uv back onto the picture.
/// <para>
/// A <c>sparky:reach</c> effect says how far it reaches in float 1, as a percentage of the picture's WIDTH (Glow: Radius); the same distance in picture heights is that times the aspect.
/// The quad is one, so the room is the SUM of everything on the layer (Motion Blur, Auto Motion Blur and these; Stage 4 of the multi pass plan, it used to be the largest) and every effect carrying <c>sparky:pad</c> is given it (floats 7, 8).
/// </para>
/// </summary>
public static class EffectReach
{
    /// <summary>The marker an effect's HLSL carries to get room from its float 1.</summary>
    public const string ReachMarker = "sparky:reach";

    /// <summary>The marker an effect's HLSL carries to receive the room (floats 7, 8). Keep in step with EffectLibrary.WithStrength.</summary>
    public const string PadMarker = "sparky:pad";

    /// <summary>Largest room added on each side (picture widths / heights) for a reach effect: the quad is at most 5 times as wide / tall. A longer reach is cut there.</summary>
    public const double MaxPad = 2.0;

    private static readonly ConcurrentDictionary<int, bool> s_reach = new();
    private static readonly ConcurrentDictionary<int, bool> s_pad = new();

    private static bool Reaches(SparkyEdit.EffectsPanel.ShaderEffectDefinition def)
        => s_reach.GetOrAdd(def.ShaderIndex, _ => def.Shader.Contains(ReachMarker, StringComparison.Ordinal) || s_movers.ContainsKey(def.Id) || s_extents.ContainsKey(def.Id));

    /// <summary>
    /// What a picture that is pushed around needs as room, per side (X in picture widths, Y in picture heights): the drift (in picture heights, x and y), the roll (degrees, about the centre) and the zoom.
    /// <paramref name="amp"/> = how far the effect zooms about the centre on its own (Handheld's breathing, Impact Shake's punch; 0 = none). <paramref name="hide"/> = "Zoom to hide edges": the shaders then
    /// scale the picture up by 1 / s0 first (the same formula as in the .hlsl files), and that bigger picture needs the room too, or it would be cut at the quad.
    /// </summary>
    private static (double X, double Y) Move(double driftX, double driftY, double rollDegrees, double aspect, bool hide, double amp = 0.0)
    {
        double rad = 0.5 * Math.Sqrt(aspect * aspect + 1.0);                       // the picture's corner from its centre (the bound the shaders use)
        double roll = Math.Max(rollDegrees, 0.0) * Math.PI / 180.0 * rad;
        double d = Math.Max(Math.Max(driftX, driftY), 0.0) + roll;                 // the shaders' D
        double s0 = hide ? Math.Max(0.25, 1.0 - d / (0.5 * Math.Min(aspect, 1.0)) - amp) : 1.0;
        double scaleUp = 1.0 / Math.Max(0.1, s0 - amp);                            // the most the content is scaled up
        double grow = 0.5 * (Math.Min(scaleUp, 10.0) - 1.0);                       // per side, in the picture's own width / height
        return ((Math.Max(driftX, 0.0) + roll) / aspect + grow, Math.Max(driftY, 0.0) + roll + grow);
    }

    /// <summary>
    /// Effects that MOVE the picture (shake, sway, handheld...): the room they need per side from their own parameters (<c>v</c> = the effect's floats, in the order of its .speffect, "Zoom to hide edges" included).
    /// Keyed by the effect's id. Each of these effects also carries the marker <c>sparky:pad</c> in its .hlsl (that is what makes the host draw the bigger quad and what keeps floats 7, 8 free: the library starts
    /// later parameters at float 9), and its shader must not clamp its taps to the picture when it has room (see handheld.hlsl). To give another effect room without a Reach marker: add its id here and the marker to its .hlsl.
    /// </summary>
    private static readonly Dictionary<string, Func<float[], double, (double X, double Y)>> s_movers = new(StringComparer.Ordinal)
    {
        // Amount, Speed, Rotation, Tremor, Breathing, Motion blur, Seed, (7, 8 = room), Zoom to hide edges = float 9. Drift + half a tremor on top, the roll, the breathing zoom.
        ["handheld"]    = (v, a) => { double d = Math.Max(v[0], 0f) / 100.0 * (1.0 + 0.5 * Math.Clamp(v[3] / 100.0, 0.0, 1.0)); return Move(d, d, v[2], a, v[9] > 0.5f, Math.Clamp(v[4] / 100.0, 0.0, 0.9)); },
        // Amount, Frequency, Rotation, Motion blur, Seed, Zoom to hide edges
        ["camerashake"] = (v, a) => { double d = Math.Max(v[0], 0f) / 100.0; return Move(d, d, v[2], a, v[5] > 0.5f); },
        // Intensity, Interval, Decay, Frequency, Rotation, Zoom punch, Motion blur, (7, 8 = room), Seed = float 9, Zoom to hide edges = float 10
        ["impactshake"] = (v, a) => { double d = Math.Max(v[0], 0f) / 100.0; return Move(d, d, v[4], a, v[10] > 0.5f, Math.Clamp(v[5] / 100.0, 0.0, 0.9)); },
        // Roll, Drift, Bob, Speed, Zoom to hide edges
        ["sway"]        = (v, a) => Move(Math.Max(v[1], 0f) / 100.0, Math.Max(v[2], 0f) / 100.0, v[0], a, v[4] > 0.5f),
        // Amount, Frequency, Direction, Motion blur, Seed, Zoom to hide edges
        ["vibrate"]     = (v, a) => { double d = Math.Max(v[0], 0f) / 100.0; return Move(d, d, 0.0, a, v[5] > 0.5f); },
    };

    /// <summary>
    /// Effects that SPREAD pixels outside the picture in a way that is not a plain radius (shadows, outlines, blur): the room they need per side, worked out from their own parameters
    /// (<c>v</c> = the effect's floats, by float OFFSET, a colour is four of them; X in picture widths, Y in picture heights). Keyed by the effect's id, together with <c>// sparky:pad</c> in its .hlsl.
    /// This is the whole recipe for "this effect must never be confined to the picture": the marker, one line here, and a shader that does not clamp its taps to the picture (see dropshadow.hlsl).
    /// The shift is symmetric (the quad grows on every side), so a shadow that goes down right still gets room on the other two sides: it costs memory, not quality.
    /// </summary>
    private static readonly Dictionary<string, Func<float[], double, (double X, double Y)>> s_extents = new(StringComparer.Ordinal)
    {
        // Color (0..3), Direction (4), Distance (5), Softness (6), Shadow Only = float 9 (7, 8 = room): the shifted, blurred copy reaches distance along the direction plus the softness all round
        ["dropshadow"] = (v, a) => Shifted(v[4], Math.Max(v[5], 0f) / 100.0, Math.Max(v[6], 0f) / 100.0, a),
        // Color (0..3), Direction (4), Length (5), Fade (6): the shadow runs the whole length along the direction
        ["longshadow"] = (v, a) => Shifted(v[4], Math.Max(v[5], 0f) / 100.0, 0.0, a),
        // Color (0..3), Width (4), Position (5: 0 outside, 1 inside, 2 centre): the ring reaches out by the width (half of it when centred, nothing when inside)
        ["outline"]    = (v, a) => { int pos = (int)(v[5] + 0.5f); double w = Math.Max(v[4], 0f) / 100.0; double r = pos == 0 ? w : pos == 2 ? 0.5 * w : 0.0; return (r, r * a); },
        // Radius (0), Repeat Edges (1): with Repeat Edges ON the picture keeps its own edge (blur.hlsl returns nothing in the room), with it OFF the blur fades out past the picture
        ["blur"]       = (v, a) => v[1] > 0.5f ? (0.0, 0.0) : (Math.Max(v[0], 0f) / 100.0, Math.Max(v[0], 0f) / 100.0 * a),
        // Threshold (0), Radius (1), Intensity (2), Falloff (3), Anamorphic (4), Saturation (5), Chromatic (6): wide atmospheric pyramid + anamorphic horizontal stretch
        ["glow"]       = (v, a) => { double r = Math.Max(v[1], 0f) / 100.0; if (r < 0.001) return (0.0, 0.0); double falloff = Math.Clamp(v[3] / 100.0, 0.0, 1.0); double anam = Math.Clamp(v[4] / 100.0, 0.0, 1.0); double tail = 2.2 + 1.4 * falloff; return (r * tail * (1.0 + 1.8 * anam), r * tail * (1.0 - 0.55 * anam) * a); },
        // Intensity (0), Length (1), Threshold (2), Falloff (3), Source (4..5), Warmth (6): rays shoot out past the picture by a fraction of Length
        ["godrays"]    = (v, a) => { double len = Math.Clamp(v[1], 0f, 100f) / 100.0 * 0.45; return len < 0.002 ? (0.0, 0.0) : (len, len * a); },
        // Amount (0), Angle (1), Bias (2), Repeat Edges (3): when Repeat Edges is OFF, spills along the blur direction
        ["directionalblur"] = (v, a) => { if (v[3] > 0.5f) return (0.0, 0.0); double amt = Math.Max(v[0], 0f) / 100.0; double rad = v[1] * Math.PI / 180.0; return (amt * Math.Abs(Math.Cos(rad)), amt * Math.Abs(Math.Sin(rad)) * a); },
        // Amount (0), Scale (1), Complexity (2), Speed (3), Edge Mode (4): animated curl/fBm displacement
        ["turbulentdisplace"] = (v, a) => { double amt = Math.Max(v[0], 0f) / 100.0 * 0.15; return amt < 0.001 ? (0.0, 0.0) : (amt, amt * a); },
        // Glow Radius (0), Thickness (1), Intensity (2), Turbulence (3), Speed (4), Hue (5), Core Heat (6): plasma edge glow
        ["energyoutline"] = (v, a) => { double r = Math.Max(v[0], 0f) / 100.0 * 2.5; return r < 0.002 ? (0.0, 0.0) : (r, r * a); },
    };

    /// <summary>Room for a copy of the picture shifted <paramref name="distance"/> (picture widths) along <paramref name="degrees"/> (0 = up, clockwise) and softened by <paramref name="soft"/> (picture widths).</summary>
    private static (double X, double Y) Shifted(double degrees, double distance, double soft, double aspect)
    {
        double rad = degrees * Math.PI / 180.0;
        return (distance * Math.Abs(Math.Sin(rad)) + soft, (distance * Math.Abs(Math.Cos(rad)) + soft) * aspect);
    }

    private static bool UsesPad(SparkyEdit.EffectsPanel.ShaderEffectDefinition def)
        => s_pad.GetOrAdd(def.ShaderIndex, _ => def.Shader.Contains(PadMarker, StringComparison.Ordinal));

    /// <summary>True when one of the effects carries <see cref="ReachMarker"/>.</summary>
    public static bool Wants(IReadOnlyList<LayerEffect> effects)
    {
        for (int i = 0; i < effects.Count; i++)
        {
            if (Reaches(effects[i].Def))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Merges the room of the reach effects with <paramref name="otherRoom"/> (what Motion Blur / Auto Motion Blur already asked for) and gives the result to every effect of the layer that carries
    /// <see cref="PadMarker"/>. <paramref name="aspect"/> = picture width / height. <paramref name="canPad"/>: the quad may be drawn bigger (see <see cref="MotionBlurMotion.Fill"/>).
    /// Returns the room (X per side in picture widths, Y in picture heights; 0, 0 = none).
    /// </summary>
    public static (float X, float Y) Fill(IReadOnlyList<LayerEffect> effects, double aspect, bool canPad, (float X, float Y) otherRoom)
    {
        aspect = aspect > 0.0 && double.IsFinite(aspect) ? aspect : 1.0;
        float padX = otherRoom.X, padY = otherRoom.Y;

        if (canPad)
        {
            for (int i = 0; i < effects.Count; i++)
            {
                if (!Reaches(effects[i].Def))
                    continue;
                float[] v = effects[i].Values;
                if (v.Length < MotionBlurMotion.PadFloat + 2 || v[SparkyEdit.EffectsPanel.ShaderEffectDefinition.StrengthSlot] <= 0f)
                    continue;
                double roomX, roomY;
                if (s_movers.TryGetValue(effects[i].Def.Id, out var mover))
                {
                    (roomX, roomY) = mover(v, aspect);          // a mover: its own formula, a little extra for the blur's earlier samples
                    if (roomX < 0.0005 && roomY < 0.0005)
                        continue;
                    roomX += 0.005;
                    roomY += 0.005;
                }
                else if (s_extents.TryGetValue(effects[i].Def.Id, out var extent))
                {
                    (roomX, roomY) = extent(v, aspect);
                    if (roomX < 0.0005 && roomY < 0.0005)
                        continue;
                    roomX += 0.005;
                    roomY += 0.005;
                }
                else
                {
                    double reach = Math.Max(v[1], 0f) / 100.0;
                    if (reach < 0.002)
                        continue;
                    roomX = reach + 0.01;
                    roomY = (reach * aspect) + 0.01;
                }
                // Stage 4 of the multi pass plan: SUMMED (Glow's halo is smeared further by a Motion Blur behind it), clamped to MaxPad in total
                padX = Math.Min(padX + (float)roomX, (float)MaxPad);
                padY = Math.Min(padY + (float)roomY, (float)MaxPad);
            }
        }

        // One quad, so everything on the layer that uses room maps its uv with the same one
        for (int i = 0; i < effects.Count; i++)
        {
            if (!UsesPad(effects[i].Def))
                continue;
            float[] v = effects[i].Values;
            if (v.Length < MotionBlurMotion.PadFloat + 2)
                continue;
            v[MotionBlurMotion.PadFloat] = padX;
            v[MotionBlurMotion.PadFloat + 1] = padY;
        }
        return (padX, padY);
    }
}
