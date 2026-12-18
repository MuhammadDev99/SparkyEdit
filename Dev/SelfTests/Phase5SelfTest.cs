namespace SparkyEdit.Dev.SelfTests;

using SparkyEdit.AssetPanel;
using SparkyEdit.EffectsPanel;
using SparkyEdit.Features;
using System;
using System.IO;
using System.Linq;

/// <summary>
/// <c>SparkyEdit --phase5-test</c> checks Phase 5 color features without a window or GPU:
/// InputColorSpace metadata, colorgrade.speffect loading, and the colorwheels effect file.
/// </summary>
public static class Phase5SelfTest
{
    public const string Flag = "--phase5-test";

    public static int Run(string[] args)
    {
        try
        {
            TestColorSpaceAndEffect();
            TestColorWheelsEffectFile();
            Console.WriteLine("Phase5SelfTest: all passed");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Phase5SelfTest FAILED: {ex.Message}\n{ex}");
            return 1;
        }
    }

    private static void Check(string name, bool ok)
    {
        if (!ok)
            throw new InvalidOperationException($"Check failed: {name}");
    }

    private static void TestColorSpaceAndEffect()
    {
        var meta = new VideoMetadata
        {
            FilePath = "a.mov",
            FileName = "a.mov",
            ColorSpace = InputColorSpace.SLog3,
            Width = 1920,
            Height = 1080,
            FrameRate = 24,
        };
        Check("InputColorSpace stored", meta.ColorSpace == InputColorSpace.SLog3);

        string effectPath = Path.Combine(AppContext.BaseDirectory, "Effects", "Color", "colorgrade.speffect");
        if (!File.Exists(effectPath))
            effectPath = Path.Combine(Directory.GetCurrentDirectory(), "Effects", "Color", "colorgrade.speffect");
        Check("colorgrade.speffect exists", File.Exists(effectPath));
        string json = File.ReadAllText(effectPath);
        Check("colorgrade has Exposure and Saturation", json.Contains("\"Exposure\"") && json.Contains("\"Saturation\""));
    }

    private static void TestColorWheelsEffectFile()
    {
        // The effect file: the shader reads the 12 values in exactly this order. (Keys are lower-cased by the loader.)
        string effectPath = Path.Combine(AppContext.BaseDirectory, "Effects", "Color", "colorwheels.speffect");
        if (!File.Exists(effectPath))
            effectPath = Path.Combine(Directory.GetCurrentDirectory(), "Effects", "Color", "colorwheels.speffect");
        Check("colorwheels.speffect exists", File.Exists(effectPath));
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(effectPath));
        string[] keys = [.. doc.RootElement.GetProperty("params").EnumerateArray().Select(p => p.GetProperty("key").GetString() ?? string.Empty)];
        string[] expected = [.. new[] { "lift", "gamma", "gain" }.SelectMany(g => new[] { g + "r", g + "g", g + "b", g + "master" })];
        Check("colorwheels declares the 12 keys in shader order", keys.SequenceEqual(expected));
        Check("colorwheels.hlsl exists", File.Exists(Path.ChangeExtension(effectPath, ".hlsl")));
    }
}
