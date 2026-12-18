namespace SparkyEdit.TransitionsPanel;

using System;

/// <summary>
/// The gains of an audio transition. <c>leaving</c> is the gain of the clip that ends, <c>arriving</c> of the one that starts, at progress p (0..1, already shaped by the speed curve).
/// Used by the mixer (playback and export) and by the preview on the cards, so what the card draws is what is heard.
/// Curves: 0 = constant power (the two gains keep the loudness steady, the usual crossfade), 1 = constant gain (linear), 2 = exponential, 3 = smooth (S-curve).
/// </summary>
public static class AudioTransitionMath
{
    public const string Crossfade = "crossfade";
    public const string Dip = "dip";

    /// <summary>The gain of a signal that fades IN: x = 0 silent, x = 1 full. Fading out is the same curve backwards.</summary>
    public static float Fade(int curve, double x)
    {
        x = Math.Clamp(x, 0.0, 1.0);
        return curve switch
        {
            1 => (float)x,
            2 => (float)(x * x),
            3 => (float)(x * x * (3.0 - (2.0 * x))),
            _ => (float)Math.Sin(x * Math.PI / 2.0),
        };
    }

    public static void Gains(string mode, float curveValue, float hold, double p, out float leaving, out float arriving)
    {
        p = Math.Clamp(double.IsFinite(p) ? p : 0.0, 0.0, 1.0);
        int curve = Math.Clamp((int)Math.Round(curveValue), 0, 3);

        if (mode == Dip)
        {
            // Out over the first part, silence for "hold", in over the last part
            double h = Math.Clamp(double.IsFinite(hold) ? hold : 0.0, 0.0, 0.9);
            double half = (1.0 - h) / 2.0;
            double o = half > 0.0 ? Math.Clamp(p / half, 0.0, 1.0) : (p < 0.5 ? 0.0 : 1.0);
            double i = half > 0.0 ? Math.Clamp((p - ((1.0 + h) / 2.0)) / half, 0.0, 1.0) : (p >= 0.5 ? 1.0 : 0.0);
            leaving = Fade(curve, 1.0 - o);
            arriving = Fade(curve, i);
            return;
        }

        leaving = Fade(curve, 1.0 - p);
        arriving = Fade(curve, p);
    }
}
