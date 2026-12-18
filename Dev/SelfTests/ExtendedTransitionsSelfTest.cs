namespace SparkyEdit.Dev.SelfTests;

using Newtonsoft.Json.Linq;
using SparkyEdit.AssetPanel;
using SparkyEdit.Features;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TransitionControlsPanel;
using SparkyEdit.TransitionsPanel;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

/// <summary>
/// <c>SparkyEdit --trans-ext-test</c> checks the 128-parameter limit for picture transitions (Layer, Pair, and Scene; Audio stays at 4).
/// Part 1 needs no GPU: library limits, compact <see cref="TransitionSettings"/> storage/equality/hash, <see cref="TransitionSettingsMath"/>, and save/load round-trip (including <c>#100</c> fallback).
/// Part 2 renders on the GPU via <see cref="TransitionPreviewRenderer"/>: a 128-param Pair transition, a 128-param Layer transition, a 16-param Pair transition (including index 15), and a 4-param Layer transition right after (no leakage).
/// </summary>
public static class ExtendedTransitionsSelfTest
{
    public const string Flag = "--trans-ext-test";

    private static int _failures;

    public static int Run(string[] args)
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "sparky-trans-ext-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            TestLibraryAndSettings();
            TestSaveRoundTrip(tempRoot);
            TestRendering();
        }
        catch (Exception ex)
        {
            Console.WriteLine("ExtendedTransitionsSelfTest: crashed: " + ex);
            return 1;
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }

        if (_failures > 0)
        {
            Console.WriteLine($"ExtendedTransitionsSelfTest: {_failures} check(s) FAILED");
            return 1;
        }
        Console.WriteLine("ExtendedTransitionsSelfTest: all passed");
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

    // ---------------------------------------------------------------------------------------------------------- shaders & registration

    private const string LayerProbeShader = @"
float4 Transition(TransitionInput t)
{
    if (t.incoming < 0.5)
        return float4(0.0, 0.0, 0.0, 0.0);
    int i = (int)(t.uv.x * 128.0);
    float v = SparkyParam(t, i);
    return float4(v, v, v, 1.0);
}";

    private const string PairProbeShader = @"
float4 Transition(PairInput t)
{
    int i = (int)(t.uv.x * 128.0);
    float v = SparkyParam(t, i);
    return float4(v, v, v, 1.0);
}";

    private static string Json(string id, string mode, string shader, int paramCount)
    {
        var arr = new JArray();
        for (int i = 0; i < paramCount; i++)
        {
            arr.Add(new JObject
            {
                ["name"] = $"P{i}",
                ["default"] = 0,
                ["min"] = 0,
                ["max"] = 1,
                ["step"] = 0.01,
            });
        }
        var o = new JObject
        {
            ["id"] = id,
            ["name"] = id,
            ["description"] = "self test",
            ["category"] = "Test",
            ["shaderSource"] = shader,
            ["params"] = arr,
        };
        if (mode != "layer")
            o["mode"] = mode;
        return o.ToString();
    }

    private static TransitionDefinition Register(string id, string mode, string shader, int paramCount)
    {
        bool ok = TransitionLibrary.RegisterEmbedded(Json(id, mode, shader, paramCount));
        Check($"{id} registers", ok);
        return TransitionLibrary.Find(id) ?? throw new InvalidOperationException(id + " was not registered");
    }

    // ---------------------------------------------------------------------------------------------------------- part 1: CPU

    private static void TestLibraryAndSettings()
    {
        Check("ParamLimit is 128 for Layer, Pair, and Scene",
            TransitionDefinition.TotalFloats == 128
            && TransitionDefinition.MaxPairParams == 128
            && TransitionSettings.MaxPairParams == 128
            && TransitionDefinition.ParamLimit(TransitionMode.Layer) == 128
            && TransitionDefinition.ParamLimit(TransitionMode.Pair) == 128
            && TransitionDefinition.ParamLimit(TransitionMode.Scene) == 128);

        TransitionDefinition smallLayer = Register("trext.smalllayer", "layer", LayerProbeShader, 2);
        Check("small transition keeps compact DefaultParams (4)", smallLayer.Params.Count == 2 && smallLayer.DefaultParams.Length == 4);

        TransitionDefinition bigLayer = Register("trext.biglayer128", "layer", LayerProbeShader, 128);
        Check("layer transition accepts 128 params", bigLayer.Params.Count == 128 && bigLayer.DefaultParams.Length == 128);

        TransitionDefinition overLayer = Register("trext.overlayer", "layer", LayerProbeShader, 129);
        Check("layer transition drops 129th param", overLayer.Params.Count == 128);

        TransitionDefinition bigPair = Register("trext.bigpair128", "pair", PairProbeShader, 128);
        Check("pair transition accepts 128 params", bigPair.Params.Count == 128 && bigPair.DefaultParams.Length == 128);

        // TransitionSettings: From, WithParam, indexer 0..127, equality & GetHashCode
        float[] vals = new float[128];
        for (int i = 0; i < 128; i++)
            vals[i] = (i + 1) * 0.25f;
        TransitionSettings s1 = TransitionSettings.From(vals);
        bool allMatch = true;
        for (int i = 0; i < 128; i++)
            allMatch &= Math.Abs(s1[i] - vals[i]) < 1e-6f;
        Check("TransitionSettings.From and indexer preserve all 128 values", allMatch && s1[128] == 0f && s1[-1] == 0f);

        TransitionSettings baseSettings = new(1f, 2f, 3f, 4f);
        TransitionSettings modified = baseSettings.WithParam(100, 7.5f);
        TransitionSettings reverted = modified.WithParam(100, 0f);
        Check("WithParam(100) changes value and differs from base", modified[100] == 7.5f && modified != baseSettings);
        Check("WithParam(100, 0) canonicalizes back to equal baseSettings", reverted == baseSettings && reverted.GetHashCode() == baseSettings.GetHashCode());

        // TransitionSettingsMath
        TransitionSettings eff = TransitionSettingsMath.Effective(bigLayer, null);
        Check("Effective(null) matches defaults", eff == new TransitionSettings(0f, 0f, 0f, 0f));
        TransitionSettings? set127 = TransitionSettingsMath.WithParam(bigLayer, null, 127, 0.75);
        Check("TransitionSettingsMath.WithParam(127) sets param 127", set127 != null && Math.Abs(set127[127] - 0.75f) < 1e-5f);
        TransitionSettings? reset127 = TransitionSettingsMath.ResetParam(bigLayer, set127, 127);
        Check("TransitionSettingsMath.ResetParam(127) normalizes back to null", reset127 == null);
    }

    private static void TestSaveRoundTrip(string tempRoot)
    {
        TransitionDefinition bigPair = TransitionLibrary.Find("trext.bigpair128")!;
        var tl = new Timeline { Name = "TransExt", FrameRate = FrameRate.Fps30 };
        TimelineEditor.Timeline.ReplaceAll([tl], tl);
        TimelineEditor.History.ClearAll();

        Track track = tl.EnsureTrackExists(0);
        var imgA = new ImageAsset { Name = "A", Metadata = new ImageMetadata { Width = 256, Height = 144 } };
        var imgB = new ImageAsset { Name = "B", Metadata = new ImageMetadata { Width = 256, Height = 144 } };
        var clipA = new Clip { Type = ClipType.Image, Asset = imgA, Track = track, Start = 0, Duration = 60, IsEnabled = true };
        var clipB = new Clip { Type = ClipType.Image, Asset = imgB, Track = track, Start = 60, Duration = 60, IsEnabled = true };
        track.Clips.Add(clipA);
        track.Clips.Add(clipB);

        var asset = new TransitionAsset { Name = bigPair.Name, DefinitionId = bigPair.Id };
        var tr = new Transition
        {
            Asset = asset,
            Type = TransitionType.Between,
            ClipLeft = clipA,
            ClipRight = clipB,
            LeftDuration = 15,
            RightDuration = 15,
            Settings = new TransitionSettings(0f, 0f, 0f, 0f).WithParam(100, 0.42f).WithParam(127, 0.88f),
        };
        track.Transitions.Add(tr);

        string path = Path.Combine(tempRoot, "transext.sparky");
        SparkyFile file = SparkyMapper.Snapshot("TransExtTest", "SelfTest", path);
        SparkyIo.Write(path, file);
        SparkyFile read = SparkyIo.Read(path);
        var warnings = new List<LoadWarning>();
        LoadedProject loaded = SparkyMapper.Build(read, path, warnings);
        Timeline lt = loaded.Timelines.First(t => t.Name == "TransExt");
        Transition loadedTr = lt.Tracks[0].Transitions[0];
        Check("save/load round-trip preserves params 100 and 127",
            loadedTr.Settings != null
            && Math.Abs(loadedTr.Settings[100] - 0.42f) < 1e-4f
            && Math.Abs(loadedTr.Settings[127] - 0.88f) < 1e-4f);

        // Also check #100 and #127 fallback when definition is unknown (strip embedded definition so def resolves to null)
        JObject root = JObject.Parse(File.ReadAllText(path));
        foreach (JToken a in (JArray)root["Assets"]!)
        {
            if (a is JObject ao && (string?)ao["TransitionId"] == bigPair.Id)
            {
                ao["TransitionId"] = "trext.unknown_def_for_test";
                ao.Remove("TransitionDefinition");
            }
        }
        JObject trObj = (JObject)((JArray)((JObject)((JArray)((JObject)((JArray)root["Timelines"]!)[0])["Tracks"]!)[0])["Transitions"]!)[0];
        trObj["Params"] = new JObject { ["#100"] = 0.42, ["#127"] = 0.88 };
        string unknownPath = Path.Combine(tempRoot, "transext_unknown.sparky");
        File.WriteAllText(unknownPath, root.ToString());
        SparkyFile readUnknown = SparkyIo.Read(unknownPath);
        LoadedProject loadedUnknown = SparkyMapper.Build(readUnknown, unknownPath, new List<LoadWarning>());
        Transition ltUnknown = loadedUnknown.Timelines.First(t => t.Name == "TransExt").Tracks[0].Transitions[0];
        Check("save/load #100 and #127 fallback works when definition is unknown",
            ltUnknown.Settings != null
            && Math.Abs(ltUnknown.Settings[100] - 0.42f) < 1e-4f
            && Math.Abs(ltUnknown.Settings[127] - 0.88f) < 1e-4f);
    }

    // ---------------------------------------------------------------------------------------------------------- part 2: GPU

    private static bool Pattern(int kind, int index) => kind switch
    {
        0 => ((index * 7) + 3) % 5 < 3,   // 128-param pair
        1 => ((index * 11) + 1) % 7 < 4,  // 128-param layer
        2 => (index % 3) != 0 || index == 15, // 16-param pair (explicitly tests index 15)
        _ => (index & 1) == 0,            // 4-param layer
    };

    private static float[] ValuesFor(int count, int kind)
    {
        var arr = new float[count];
        for (int i = 0; i < count; i++)
            arr[i] = Pattern(kind, i) ? 1f : 0f;
        return arr;
    }

    private static void TestRendering()
    {
        TransitionDefinition pair128 = TransitionLibrary.Find("trext.bigpair128")!;
        TransitionDefinition layer128 = TransitionLibrary.Find("trext.biglayer128")!;
        TransitionDefinition pair16 = Register("trext.pair16", "pair", PairProbeShader, 16);
        TransitionDefinition layer4 = Register("trext.layer4", "layer", LayerProbeShader, 4);

        byte[]? pixels = null;
        if (!Render(pair128, ValuesFor(128, 0), ref pixels, out string? error))
        {
            Console.WriteLine("ExtendedTransitionsSelfTest: part 2 (drawing) SKIPPED: " + error);
            return;
        }
        CheckColumns("128-param pair transition", pixels!, i => Pattern(0, i));

        if (Render(layer128, ValuesFor(128, 1), ref pixels, out error))
            CheckColumns("128-param layer transition", pixels!, i => Pattern(1, i));
        else
            Check("128-param layer transition renders: " + error, false);

        if (Render(pair16, ValuesFor(16, 2), ref pixels, out error))
            CheckColumns("16-param pair transition (including index 15)", pixels!, i => i < 16 && Pattern(2, i));
        else
            Check("16-param pair transition renders: " + error, false);

        if (Render(layer4, ValuesFor(4, 3), ref pixels, out error))
            CheckColumns("4-param layer transition after 128-param sees zeros in 4..127", pixels!, i => i < 4 && Pattern(3, i));
        else
            Check("4-param layer transition renders: " + error, false);
    }

    private static bool Render(TransitionDefinition def, float[] values, ref byte[]? pixels, out string? error)
    {
        TransitionPreviewRenderer renderer;
        try
        {
            renderer = TransitionPreviewRenderer.Instance;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        return renderer.TryRenderCustom(def, 0.5, null, null, values, 1, ref pixels, out error);
    }

    private static void CheckColumns(string what, byte[] bgra, Func<int, bool> expected)
    {
        int w = TransitionPreviewRenderer.Width, h = TransitionPreviewRenderer.Height;
        int row = h / 2;
        var bad = new StringBuilder();
        int wrong = 0;
        for (int i = 0; i < 128; i++)
        {
            int x = (int)((i + 0.5) * w / 128.0);
            bool on = bgra[((row * w) + x) * 4 + 2] > 128; // R of BGRA
            if (on != expected(i))
            {
                wrong++;
                if (bad.Length < 120)
                    bad.Append(' ').Append(i);
            }
        }
        Check($"{what}: all 128 columns right ({wrong} wrong:{bad})", wrong == 0);
    }
}
