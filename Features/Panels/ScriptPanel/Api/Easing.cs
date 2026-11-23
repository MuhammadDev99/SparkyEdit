namespace SparkyEdit.ScriptPanel.Api;

using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

/// <summary>
/// One named easing: a function from time progress (0..1) to value progress, and whether it can be a plain
/// <see cref="SpeedCurve"/> or has to be BAKED into extra keyframes.
/// <para>
/// A <see cref="SpeedCurve"/> is monotone and stays between the two key values, so it can only change the PACE. The in / out / inOut
/// families (Sine, Quad, Cubic, Quart, Quint, Expo, Circ) are exactly that, so they become one curve on one key segment and need no extra keys.
/// Back, Elastic and Bounce go past the end value (or turn around), which a speed curve cannot do: <see cref="Bakes"/> is true and the caller
/// writes a key every few frames instead.
/// </para>
/// </summary>
internal readonly record struct EaseSpec(string Name, Func<double, double> Fn, bool Bakes)
{
    // Where the handles of the speed curve are taken. Even spacing plus extra ones near both ends: the steep easings (Expo, Quint) are
    // all at the ends, and a monotone cubic through evenly spaced points is too soft there. Measured worst case: under 0.5 % of the
    // whole change for every easing but Circ (about 5 %: it starts straight up, which a monotone cubic cannot copy).
    private static readonly double[] HandleTimes = BuildHandleTimes();

    private static double[] BuildHandleTimes()
    {
        var times = new SortedSet<double>();
        for (int k = 1; k <= 12; k++)
            times.Add(k / 13.0);
        foreach (double t in new[] { 0.025, 0.05, 0.075, 0.925, 0.95, 0.975 })
            times.Add(t);
        return [.. times];
    }

    /// <summary>The speed curve for this easing (null = constant speed, which is what "linear" is). Only for easings that do not bake.</summary>
    public SpeedCurve? ToSpeedCurve()
    {
        if (Bakes)
            throw new InvalidOperationException($"'{Name}' goes past its end value, which a speed curve cannot do.");
        if (Name == "linear")
            return null;
        var fn = Fn; // a struct's lambda cannot use 'this': copy the delegate first
        return SpeedCurve.Create(HandleTimes.Select(t => new CurveHandle(t, Math.Clamp(fn(t), 0.0, 1.0))));
    }
}

/// <summary>Easing names as a script writes them ("outCubic", "ease-out-cubic", "OUT BACK", "outBack:2.5") turned into an <see cref="EaseSpec"/>.</summary>
internal static class Easing
{
    private const double DefaultBack = 1.70158; // the classic overshoot: about 10 % past the end value

    private static readonly string[] SmoothFamilies = ["Sine", "Quad", "Cubic", "Quart", "Quint", "Expo", "Circ"];
    private static readonly string[] BakedFamilies = ["Back", "Elastic", "Bounce"];

    /// <summary>Every valid name, for the guide and for error messages.</summary>
    public static IReadOnlyList<string> Names { get; } = BuildNames();

    private static List<string> BuildNames()
    {
        var names = new List<string> { "linear" };
        foreach (string family in SmoothFamilies.Concat(BakedFamilies))
        {
            names.Add("in" + family);
            names.Add("out" + family);
            names.Add("inOut" + family);
        }
        return names;
    }

    public static EaseSpec Parse(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec))
            throw Unknown(spec);

        string text = spec.Trim();
        double? amount = null;
        int colon = text.IndexOf(':');
        if (colon >= 0)
        {
            if (!double.TryParse(text[(colon + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) || parsed < 0 || parsed > 10)
                throw new ArgumentException($"Easing '{spec}': the number after ':' is the overshoot (0 to 10, default {DefaultBack}), for example \"outBack:2.5\".");
            amount = parsed;
            text = text[..colon];
        }

        string key = Normalize(text);
        if (key == "linear")
        {
            if (amount != null)
                throw new ArgumentException("Easing 'linear' takes no number.");
            return new EaseSpec("linear", static u => u, false);
        }

        string mode;
        string family;
        if (key.StartsWith("inout", StringComparison.Ordinal))
            (mode, family) = ("inOut", key[5..]);
        else if (key.StartsWith("in", StringComparison.Ordinal))
            (mode, family) = ("in", key[2..]);
        else if (key.StartsWith("out", StringComparison.Ordinal))
            (mode, family) = ("out", key[3..]);
        else
            throw Unknown(spec);

        string? canonical = SmoothFamilies.Concat(BakedFamilies).FirstOrDefault(f => string.Equals(f, family, StringComparison.OrdinalIgnoreCase));
        if (canonical == null)
            throw Unknown(spec);
        if (amount != null && canonical != "Back")
            throw new ArgumentException($"Easing '{spec}': only the Back easings take a number after ':' (their overshoot).");

        Func<double, double> fn = Compose(mode, InFunction(canonical, amount ?? DefaultBack));
        return new EaseSpec(mode + canonical, fn, BakedFamilies.Contains(canonical));
    }

    /// <summary>Lower case, no spaces, dashes or underscores, no "ease" prefix; bare "in", "out", "inOut", "ease", "smooth" mean the Cubic ones.</summary>
    private static string Normalize(string text)
    {
        string key = string.Concat(text.Where(static c => c is not (' ' or '-' or '_')));
        key = key.ToLowerInvariant();
        if (key.StartsWith("ease", StringComparison.Ordinal))
            key = key[4..];
        return key switch
        {
            "" or "smooth" => "inoutcubic",
            "in" => "incubic",
            "out" => "outcubic",
            "inout" => "inoutcubic",
            "none" => "linear",
            _ => key,
        };
    }

    // out and inOut are built from the "in" form, so each family is written once. For Elastic and Bounce this gives the standard curves
    // (out = 1 - in(1 - u) is exactly the usual outElastic / outBounce).
    private static Func<double, double> Compose(string mode, Func<double, double> @in)
    {
        Func<double, double> f = mode switch
        {
            "in" => @in,
            "out" => u => 1.0 - @in(1.0 - u),
            _ => u => u < 0.5 ? @in(2.0 * u) / 2.0 : 1.0 - (@in(2.0 * (1.0 - u)) / 2.0),
        };
        return u => u <= 0.0 ? 0.0 : u >= 1.0 ? 1.0 : f(u); // the ends are exact whatever the formula says
    }

    private static Func<double, double> InFunction(string family, double back)
    {
        const double c4 = 2.0 * Math.PI / 3.0;
        return family switch
        {
            "Sine" => static u => 1.0 - Math.Cos(u * Math.PI / 2.0),
            "Quad" => static u => u * u,
            "Cubic" => static u => u * u * u,
            "Quart" => static u => Math.Pow(u, 4),
            "Quint" => static u => Math.Pow(u, 5),
            "Expo" => static u => u <= 0.0 ? 0.0 : Math.Pow(2.0, (10.0 * u) - 10.0),
            "Circ" => static u => 1.0 - Math.Sqrt(Math.Max(0.0, 1.0 - (u * u))),
            "Back" => u => ((back + 1.0) * u * u * u) - (back * u * u),
            "Elastic" => static u => -Math.Pow(2.0, (10.0 * u) - 10.0) * Math.Sin(((10.0 * u) - 10.75) * c4),
            _ => static u => 1.0 - OutBounce(1.0 - u), // Bounce
        };
    }

    private static double OutBounce(double u)
    {
        const double n1 = 7.5625;
        const double d1 = 2.75;
        if (u < 1.0 / d1)
            return n1 * u * u;
        if (u < 2.0 / d1)
        {
            u -= 1.5 / d1;
            return (n1 * u * u) + 0.75;
        }
        if (u < 2.5 / d1)
        {
            u -= 2.25 / d1;
            return (n1 * u * u) + 0.9375;
        }
        u -= 2.625 / d1;
        return (n1 * u * u) + 0.984375;
    }

    private static ArgumentException Unknown(string? spec) =>
        new($"Unknown easing '{spec}'. Valid names: {string.Join(", ", Names)} (case, spaces and dashes are ignored; Back also takes an overshoot, \"outBack:2.5\").");
}
