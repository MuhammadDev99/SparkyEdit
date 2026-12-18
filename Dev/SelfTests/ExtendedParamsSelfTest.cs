namespace SparkyEdit.Dev.SelfTests;

using Newtonsoft.Json.Linq;
using SparkyEdit.EffectsPanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

/// <summary>
/// <c>SparkyEdit --fx-ext-test</c> checks the 128 float limit of picture effects (floats 0..15 in the constant buffer, 16..127 in the structured buffer g_FxPX).
/// Part 1 needs no GPU: how the loader lays parameters out (position 15 is the master strength and is skipped, a colour / point never straddles a float4), what <see cref="ShaderEffectDefinition.Pack"/>
/// writes and how long the array is (16 floats for an ordinary effect, so nothing extra is ever sent for it).
/// Part 2 draws: an effect with 127 sliders writes "parameter i is on" as a white / black column i of the picture, and chains of two and three effects (one of them starts a second pass with Fetch)
/// check that every effect reads ITS OWN extended floats. Without a usable GPU / window part 2 is reported as skipped (it exits 0 then), run it on a machine with one before changing the renderer.
/// </summary>
public static class ExtendedParamsSelfTest
{
    public const string Flag = "--fx-ext-test";

    private static int _failures;

    public static int Run(string[] args)
    {
        try
        {
            TestLayout();
            TestPack();
            TestRendering();
        }
        catch (Exception ex)
        {
            Console.WriteLine("ExtendedParamsSelfTest: crashed: " + ex);
            return 1;
        }

        if (_failures > 0)
        {
            Console.WriteLine($"ExtendedParamsSelfTest: {_failures} check(s) FAILED");
            return 1;
        }
        Console.WriteLine("ExtendedParamsSelfTest: all passed");
        return 0;
    }

    private static void Check(string what, bool ok)
    {
        if (!ok)
        {
            _failures++;
            Console.WriteLine("FAILED: " + what);
        }
    }

    // ---------------------------------------------------------------------------------------------------------- building effects

    private const string ProbeShader = @"
float4 Effect(EffectInput e)
{
    int i = (int)(e.uv.x * 128.0);
    float v = i == 15 ? 0.0 : SparkyParam(e, i);
    return float4(v, v, v, 1.0);
}";

    // multiplies what the effects before it drew by its own pattern (an AND of the patterns)
    private const string AndShader = @"
float4 Effect(EffectInput e)
{
    int i = (int)(e.uv.x * 128.0);
    float v = i == 15 ? 0.0 : SparkyParam(e, i);
    return float4(e.color.rgb * v, 1.0);
}";

    // the same through Fetch: such an effect starts a pass of its own (the multi pass renderer)
    private const string FetchAndShader = @"
float4 Effect(EffectInput e)
{
    int i = (int)(e.uv.x * 128.0);
    float v = i == 15 ? 0.0 : SparkyParam(e, i);
    return float4(Fetch(e.uv).rgb * v, 1.0);
}";

    private static string Json(string id, string shader, IEnumerable<(string Name, string Type)> parameters)
    {
        var arr = new JArray();
        foreach ((string name, string type) in parameters)
        {
            var p = new JObject { ["name"] = name, ["default"] = 0, ["min"] = 0, ["max"] = 1, ["step"] = 0.01, ["decimals"] = 2 };
            if (type != "slider")
                p["type"] = type;
            if (type == "color")
                p["default"] = new JArray(0, 0, 0, 1);
            else if (type == "point")
                p["default"] = new JArray(0, 0);
            arr.Add(p);
        }
        return new JObject
        {
            ["id"] = id,
            ["name"] = id,
            ["description"] = "self test",
            ["category"] = "Test",
            ["shaderSource"] = shader,
            ["params"] = arr,
        }.ToString();
    }

    private static ShaderEffectDefinition Register(string id, string shader, IEnumerable<(string Name, string Type)> parameters)
    {
        bool ok = EffectLibrary.RegisterEmbedded(Json(id, shader, parameters));
        Check($"{id} registers", ok);
        return EffectLibrary.FindById(id) ?? throw new InvalidOperationException(id + " was not registered");
    }

    private static IEnumerable<(string, string)> Sliders(int n) => Enumerable.Range(0, n).Select(i => ($"P{i}", "slider"));

    // ---------------------------------------------------------------------------------------------------------- part 1

    private static void TestLayout()
    {
        Check("limits: 128 floats, 127 usable, 16 in the constant buffer", ShaderEffectDefinition.TotalFloats == 128 && ShaderEffectDefinition.MaxParamFloats == 127 && ShaderEffectDefinition.MaxFloats == 16 && ShaderEffectDefinition.ExtFloats == 112);

        // a small effect: nothing changed (offsets 0..n-1, a 16 float array: no extended data is ever sent for it)
        ShaderEffectDefinition small = Register("fxext.small", ProbeShader, Sliders(15));
        Check("small: 15 parameters at 0..14", small.Params.Count == 15 && small.Params.Select(p => p.Offset).SequenceEqual(Enumerable.Range(0, 15)));
        Check("small: its values array has 16 floats", small.ValueLength == 16 && small.NewValues().Length == 16);

        // 127 sliders: position 15 (the strength) is skipped, the last one sits at 127
        ShaderEffectDefinition big = Register("fxext.big", ProbeShader, Sliders(127));
        Check("big: all 127 parameters are kept", big.Params.Count == 127);
        Check("big: positions 0..14 then 16..127", big.Params.Select(p => p.Offset).SequenceEqual(Enumerable.Range(0, 15).Concat(Enumerable.Range(16, 112))));
        Check("big: its values array has 128 floats", big.ValueLength == 128 && big.NewValues().Length == 128);

        // the 128th parameter does not fit: left out, the rest stays
        ShaderEffectDefinition over = Register("fxext.over", ProbeShader, Sliders(128));
        Check("over: 127 kept, the 128th left out", over.Params.Count == 127 && over.Params[^1].Offset == 127);

        // a point that would touch position 15 starts at 16, a colour after 14 sliders starts at 16 as well
        var pointAfter14 = Sliders(14).Append(("Pt", "point")).Append(("After", "slider"));
        ShaderEffectDefinition a = Register("fxext.pt14", ProbeShader, pointAfter14);
        Check("point after 14 sliders starts at 16 (not across the strength)", a.Params[14].Offset == 16 && a.Params[15].Offset == 18);

        ShaderEffectDefinition b = Register("fxext.col14", ProbeShader, Sliders(14).Append(("Col", "color")));
        Check("colour after 14 sliders starts at 16", b.Params[14].Offset == 16 && b.ValueLength == 128);

        ShaderEffectDefinition c = Register("fxext.pt15", ProbeShader, Sliders(15).Append(("Pt", "point")));
        Check("point after 15 sliders starts at 16", c.Params[15].Offset == 16);

        ShaderEffectDefinition d = Register("fxext.col3", ProbeShader, Sliders(3).Append(("Col", "color")).Append(("Pt", "point")));
        Check("colour after 3 sliders starts at 4 (unchanged rule), a point follows at 8", d.Params[3].Offset == 4 && d.Params[4].Offset == 8 && d.ValueLength == 16);

        // a colour must not straddle a float4 inside the extended region either
        ShaderEffectDefinition e = Register("fxext.colx", ProbeShader, Sliders(17).Append(("Col", "color")));
        Check("colour after 17 sliders (positions 0..14, 16, 17) starts at 20", e.Params[17].Offset == 20);
    }

    private static void TestPack()
    {
        ShaderEffectDefinition big = EffectLibrary.FindById("fxext.big")!;
        float[] v = big.NewValues();
        big.Pack(key => key == ShaderEffectDefinition.StrengthKey ? new ParamValue(100) : new ParamValue(1 + int.Parse(key.TrimStart('p', 'P'))), v, 0);
        bool allThere = true;
        for (int i = 0; i < big.Params.Count; i++)
            allThere &= Math.Abs(v[big.Params[i].Offset] - (1 + i)) < 1e-4;
        Check("Pack writes every parameter at its position (also 16..127)", allThere);
        Check("Pack leaves position 15 to the strength (100% = 1)", Math.Abs(v[ShaderEffectDefinition.StrengthSlot] - 1f) < 1e-5);

        ShaderEffectDefinition small = EffectLibrary.FindById("fxext.small")!;
        float[] s = small.NewValues();
        small.Pack(key => key == ShaderEffectDefinition.StrengthKey ? new ParamValue(100) : new ParamValue(0.5), s, 0);
        Check("an ordinary effect packs into 16 floats", s.Length == 16 && Math.Abs(s[0] - 0.5f) < 1e-5 && Math.Abs(s[15] - 1f) < 1e-5);
    }

    // ---------------------------------------------------------------------------------------------------------- part 2

    // which of the 128 positions an effect switches on: different for each effect, mixed over the whole range (also the 16 | 112 border)
    private static bool On(int effect, int position) => effect switch
    {
        0 => ((position * 7) + 3) % 5 < 3,
        1 => ((position * 11) + 1) % 7 < 5,
        _ => ((position * 5) + 2) % 3 != 0,
    };

    private static IReadOnlyDictionary<string, double[]> Values(ShaderEffectDefinition def, int effect)
    {
        var map = new Dictionary<string, double[]>(StringComparer.Ordinal);
        foreach (ShaderEffectParam p in def.Params)
            map[p.Key] = [On(effect, p.Offset) ? 1.0 : 0.0];
        return map;
    }

    private static void TestRendering()
    {
        ShaderEffectDefinition probe0 = Register("fxext.probe0", ProbeShader, Sliders(127));
        ShaderEffectDefinition probe1 = Register("fxext.probe1", AndShader, Sliders(127));
        ShaderEffectDefinition probe2 = Register("fxext.probe2", FetchAndShader, Sliders(127));
        ShaderEffectDefinition small = EffectLibrary.FindById("fxext.small")!;

        byte[]? pixels = null;

        // one effect
        if (!Render([(probe0, Values(probe0, 0))], ref pixels, out string? error))
        {
            Console.WriteLine("ExtendedParamsSelfTest: part 2 (drawing) SKIPPED: " + error);
            return;
        }
        CheckColumns("one effect with 127 parameters", pixels!, p => On(0, p));

        // two effects fused into one pass: each reads its own floats (slot 0 and slot 1)
        if (Render([(probe0, Values(probe0, 0)), (probe1, Values(probe1, 1))], ref pixels, out error))
            CheckColumns("two effects of one pass (AND)", pixels!, p => On(0, p) && On(1, p));
        else
            Check("two effects render: " + error, false);

        // three effects, the last one calls Fetch (a pass of its own)
        if (Render([(probe0, Values(probe0, 0)), (probe1, Values(probe1, 1)), (probe2, Values(probe2, 2))], ref pixels, out error))
            CheckColumns("three effects over two passes (AND)", pixels!, p => On(0, p) && On(1, p) && On(2, p));
        else
            Check("three effects render: " + error, false);

        // an effect WITHOUT extended floats in the middle of the chain must not disturb the slots around it
        var smallValues = new Dictionary<string, double[]>(StringComparer.Ordinal);
        foreach (ShaderEffectParam p in small.Params)
            smallValues[p.Key] = [1.0];
        ShaderEffectDefinition passThrough = Register("fxext.pass", @"float4 Effect(EffectInput e) { return e.color; }", Sliders(2));
        if (Render([(probe0, Values(probe0, 0)), (passThrough, new Dictionary<string, double[]>()), (probe1, Values(probe1, 1))], ref pixels, out error))
            CheckColumns("an effect without extended floats between two that have them", pixels!, p => On(0, p) && On(1, p));
        else
            Check("chain with a plain effect renders: " + error, false);

        // a second draw right after: the extended floats of the first must not leak into it
        if (Render([(small, smallValues)], ref pixels, out error))
        {
            // 'small' writes SparkyParam for positions 0..14 = 1 (white), 15 = 0, and 16..127 = zero floats: black
            CheckColumns("an ordinary effect after one with extended floats sees zeros there", pixels!, p => p < 15);
        }
        else
        {
            Check("ordinary effect renders: " + error, false);
        }
    }

    private static bool Render(IReadOnlyList<(ShaderEffectDefinition Def, IReadOnlyDictionary<string, double[]> Values)> chain, ref byte[]? pixels, out string? error)
    {
        EffectPreviewRenderer renderer;
        try
        {
            renderer = EffectPreviewRenderer.Instance;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        return renderer.TryRenderChain(chain, 0.5, null, 1, ref pixels, out error);
    }

    private static void CheckColumns(string what, byte[] bgra, Func<int, bool> expected)
    {
        int w = EffectPreviewRenderer.Width, h = EffectPreviewRenderer.Height;
        int row = h / 2;
        var bad = new StringBuilder();
        int wrong = 0;
        for (int i = 0; i < 128; i++)
        {
            if (i == 15)
                continue; // the strength: the wrapper keeps it away from the effect
            int x = (int)((i + 0.5) * w / 128.0);
            bool on = bgra[((row * w) + x) * 4 + 2] > 128; // R of BGRA
            if (on != expected(i))
            {
                wrong++;
                if (bad.Length < 120)
                    bad.Append(' ').Append(i);
            }
        }
        Check($"{what}: all 127 columns right ({wrong} wrong:{bad})", wrong == 0);
    }
}
