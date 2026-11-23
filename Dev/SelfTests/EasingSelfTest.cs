namespace SparkyEdit.Dev.SelfTests;

using SparkyEdit.ScriptPanel.Api;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// <c>SparkyEdit.exe --easing-test</c> checks the script API's easing without media files or a GPU: every name parses, the plain eases
/// are copied by a speed curve closely enough, the overshooting ones really overshoot, errors name the valid names, and a speed curve put on a key
/// changes the value the engine evaluates. Exit code 0 = all passed.
/// </summary>
public static class EasingSelfTest
{
    public const string Flag = "--easing-test";

    private static int _failures;

    public static int Run(string[] args)
    {
        _ = args;

        // 1. Every listed name parses, and the ends are exact
        foreach (string name in Easing.Names)
        {
            EaseSpec spec = Easing.Parse(name);
            Check($"{name}: starts at 0 and ends at 1", spec.Fn(0.0) == 0.0 && spec.Fn(1.0) == 1.0);
            Check($"{name}: name round-trips", spec.Name == name);
        }

        // 2. Spellings
        Check("spelling: ease-out-cubic", Easing.Parse("ease-out-cubic").Name == "outCubic");
        Check("spelling: OUT BACK", Easing.Parse("OUT BACK").Name == "outBack");
        Check("spelling: easeInOut", Easing.Parse("easeInOut").Name == "inOutCubic");
        Check("spelling: bare 'out'", Easing.Parse("out").Name == "outCubic");
        Check("spelling: 'smooth'", Easing.Parse("smooth").Name == "inOutCubic");

        // 3. Plain eases: one speed curve, close to the real function, never past the ends
        foreach (string name in Easing.Names.Where(n => n != "linear" && !Easing.Parse(n).Bakes))
        {
            EaseSpec spec = Easing.Parse(name);
            SpeedCurve? curve = spec.ToSpeedCurve();
            Check($"{name}: has a speed curve", curve != null);
            if (curve == null)
                continue;

            double worst = 0.0;
            double previous = 0.0;
            bool monotone = true;
            for (int i = 0; i <= 200; i++)
            {
                double u = i / 200.0;
                double got = curve.Ease(u);
                worst = Math.Max(worst, Math.Abs(got - spec.Fn(u)));
                monotone &= got >= previous - 1e-12;
                previous = got;
            }
            double tolerance = name.EndsWith("Circ", StringComparison.Ordinal) ? 0.06 : 0.01; // Circ starts straight up: a monotone cubic cannot copy that
            Check($"{name}: curve within {tolerance:0.00} of the function (worst {worst:0.0000})", worst <= tolerance);
            Check($"{name}: curve never runs backwards", monotone);
        }
        Check("linear: no speed curve (constant speed)", Easing.Parse("linear").ToSpeedCurve() == null);

        // 4. Overshooting eases: they bake, and they really go past the ends
        double Peak(string e) => Enumerable.Range(0, 1001).Max(i => Easing.Parse(e).Fn(i / 1000.0));
        double Trough(string e) => Enumerable.Range(0, 1001).Min(i => Easing.Parse(e).Fn(i / 1000.0));
        Check("outBack: bakes", Easing.Parse("outBack").Bakes);
        Check("outBack: about 10 % past the end", Peak("outBack") is > 1.09 and < 1.11);
        Check("outBack:2.5 overshoots more", Peak("outBack:2.5") > Peak("outBack") + 0.05);
        Check("inBack: dips below the start", Trough("inBack") < -0.08);
        Check("outElastic: rings past the end", Peak("outElastic") > 1.3);
        Check("inElastic: rings below the start", Trough("inElastic") < -0.3);
        Check("outBounce: stays inside 0..1", Trough("outBounce") >= 0.0 && Peak("outBounce") <= 1.0);
        Check("outBounce: is not monotone (it bounces)", Enumerable.Range(1, 1000).Any(i => Easing.Parse("outBounce").Fn(i / 1000.0) < Easing.Parse("outBounce").Fn((i - 1) / 1000.0)));
        Check("a baked ease has no speed curve", Throws<InvalidOperationException>(() => Easing.Parse("outBack").ToSpeedCurve()));

        // 5. Errors teach the valid names
        Check("unknown name: error lists the valid names", ThrowsWith<ArgumentException>(() => Easing.Parse("bogus"), "Valid names"));
        Check("empty name is an error", Throws<ArgumentException>(() => Easing.Parse("")));
        Check("a number on a non-Back ease is an error", Throws<ArgumentException>(() => Easing.Parse("outCubic:2")));
        Check("a bad overshoot number is an error", Throws<ArgumentException>(() => Easing.Parse("outBack:abc")));

        // 6. The engine: a speed curve on the first key changes what a clip evaluates at the middle of the segment
        EffectRef transform = EffectRegistry.Transform.Ref;
        SpeedCurve outCubic = Easing.Parse("outCubic").ToSpeedCurve()!;
        ClipEffects? fx = ClipEffects.WithAnimated(null, transform, "position", true, 0);
        fx = ClipEffects.WithValue(fx, transform, "position", new ParamValue(0, 0, 0), Components.All, 0, Interpolation.Linear);
        fx = ClipEffects.WithValue(fx, transform, "position", new ParamValue(100, 0, 0), Components.All, 30, Interpolation.Linear);
        double linearMid = ClipEffects.Get(fx, transform, "position", 15).X;
        Check("engine: without a curve the middle is 50", Math.Abs(linearMid - 50.0) < 1e-6);

        ClipEffects? eased = ClipEffects.WithKeySpeedCurve(fx, transform, "position", [0], outCubic);
        double easedMid = ClipEffects.Get(eased, transform, "position", 15).X;
        Check($"engine: with outCubic the middle is {100.0 * outCubic.Ease(0.5):0.0} (got {easedMid:0.0})", Math.Abs(easedMid - (100.0 * outCubic.Ease(0.5))) < 1e-6);
        Check("engine: outCubic is ahead of linear at the middle", easedMid > 80.0);
        Check("engine: the curve does not change the end values",
            Math.Abs(ClipEffects.Get(eased, transform, "position", 0).X) < 1e-6 && Math.Abs(ClipEffects.Get(eased, transform, "position", 30).X - 100.0) < 1e-6);

        Console.WriteLine(_failures == 0 ? "easing-test: all passed" : $"easing-test: {_failures} FAILED");
        return _failures == 0 ? 0 : 1;
    }

    private static bool Throws<T>(Action action) where T : Exception
    {
        try
        {
            action();
        }
        catch (T)
        {
            return true;
        }
        return false;
    }

    private static bool ThrowsWith<T>(Action action, string text) where T : Exception
    {
        try
        {
            action();
        }
        catch (T e)
        {
            return e.Message.Contains(text, StringComparison.Ordinal);
        }
        return false;
    }

    private static void Check(string name, bool ok)
    {
        if (!ok)
            _failures++;
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {name}");
    }
}
