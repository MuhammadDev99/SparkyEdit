namespace SparkyEdit.AssetPanel;

using System;
using System.Collections.Generic;

/// <summary>
/// A reusable PBR (Cook-Torrance GGX) surface material in the asset panel. Can be assigned to any 3D primitive, imported glTF model,
/// or 3D extruded text clip via the Material effect or by dragging the asset onto the clip on the timeline.
/// </summary>
public sealed class MaterialAsset : Asset
{
    public override AssetType Type => AssetType.Material;

    /// <summary>Base albedo colour in sRGB 0xAARRGGBB.</summary>
    public uint BaseColor { get; set; } = 0xFFDCE2EC;

    public double Metallic { get; set; } = 0.0;
    public double Roughness { get; set; } = 0.42;
    public double Opacity { get; set; } = 1.0;
    public double NormalStrength { get; set; } = 1.0;
    public double AoStrength { get; set; } = 1.0;

    /// <summary>Emissive tint in sRGB 0xAARRGGBB.</summary>
    public uint EmissiveColor { get; set; } = 0xFF000000;
    public double EmissiveStrength { get; set; } = 0.0;
    public double UvTiling { get; set; } = 1.0;

    public string? AlbedoMapPath { get; set; }
    public string? MetallicMapPath { get; set; }
    public string? RoughnessMapPath { get; set; }
    public string? OpacityMapPath { get; set; }
    public string? NormalMapPath { get; set; }
    public string? AoMapPath { get; set; }
    public string? EmissiveMapPath { get; set; }

    /// <summary>Bumped whenever any property or map path changes so thumbnails and GPU caches refresh.</summary>
    public int Version { get; private set; }

    public void BumpVersion() => Version++;
}

public readonly record struct PbrMaterialPreset(
    string Name,
    uint BaseColor,
    double Metallic,
    double Roughness,
    uint EmissiveColor = 0xFF000000,
    double EmissiveStrength = 0.0);

public static class PbrMaterialPresets
{
    public static readonly IReadOnlyList<PbrMaterialPreset> All =
    [
        new("Gold",          0xFFFFD15C, 1.00, 0.22),
        new("Chrome",        0xFFF2F5FA, 1.00, 0.08),
        new("Brushed Metal", 0xFFC2C9D2, 0.92, 0.34),
        new("Copper",        0xFFF09874, 1.00, 0.24),
        new("Glossy Plastic",0xFF2E6BF5, 0.00, 0.14),
        new("Matte Concrete",0xFF9498A0, 0.00, 0.88),
        new("Rubber",        0xFF282B30, 0.00, 0.78),
        new("Emissive Neon", 0xFF141824, 0.00, 0.25, 0xFF2AD4FF, 2.8),
    ];

    public static MaterialAsset Create(PbrMaterialPreset preset, string? name = null) => new()
    {
        Name = name ?? preset.Name,
        BaseColor = preset.BaseColor,
        Metallic = preset.Metallic,
        Roughness = preset.Roughness,
        EmissiveColor = preset.EmissiveColor,
        EmissiveStrength = preset.EmissiveStrength,
    };

    public static void Apply(MaterialAsset asset, PbrMaterialPreset preset)
    {
        asset.BaseColor = preset.BaseColor;
        asset.Metallic = preset.Metallic;
        asset.Roughness = preset.Roughness;
        asset.EmissiveColor = preset.EmissiveColor;
        asset.EmissiveStrength = preset.EmissiveStrength;
        asset.BumpVersion();
    }
}
