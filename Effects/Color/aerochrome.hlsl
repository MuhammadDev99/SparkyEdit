// Kodak Aerochrome Infrared: false-color infrared film grade (crimson foliage, deep cobalt skies).
// values : x Intensity (%)   y Crimson Shift (%)   z Sky Depth (%)   w Skin Protect (%)
// values2: x Contrast (%)    y Warmth (%)
// sparky:pointwise
// sparky:linear

float4 Effect(EffectInput e)
{
    float intensity  = saturate(e.values.x / 100.0);
    float crimShift  = saturate(e.values.y / 100.0);
    float skyDepth   = saturate(e.values.z / 100.0);
    float skinProt   = saturate(e.values.w / 100.0);
    float contrast   = e.values2.x / 100.0;
    float warmth     = e.values2.y / 100.0;

    float3 lin = SpSrgbToLinear(max(e.color.rgb, 0.0));
    float  r = lin.r, g = lin.g, b = lin.b;
    float  luma = SpLuma(lin);

    // Detect green foliage dominance
    float greenExcess = saturate((g - max(r, b) * 0.88) * 3.5);
    // Detect warm skin-tone region (R > G > B)
    float skinMask = saturate((r - g) * 4.0) * saturate((g - b) * 3.0) * saturate(1.0 - greenExcess * 2.0);
    float protect  = 1.0 - skinMask * skinProt;

    // Classic Aerochrome IR channel remapping: Green -> Infrared Red, Red -> Green, Blue -> Blue
    float3 irFoliage = float3(
        g * (1.25 + crimShift * 0.35),
        r * lerp(0.45, 0.18, crimShift),
        lerp(b * 0.55, g * 0.42, crimShift)
    );

    float3 aero = lerp(lin, irFoliage, greenExcess * protect);

    // Deepen blue / cyan skies toward dramatic cobalt-black
    float skyMask = saturate((b - r * 0.85) * 3.0) * (1.0 - greenExcess);
    aero *= lerp(1.0, 1.0 - skyDepth * 0.62, skyMask);
    aero.b += skyMask * skyDepth * 0.04;

    // Filmic contrast + warmth in linear light
    aero = max(SpContrast(aero, contrast, 0.18), 0.0);
    aero.r *= 1.0 + warmth * 0.18;
    aero.b *= 1.0 - warmth * 0.16;

    float3 outLin = lerp(lin, aero, intensity);
    outLin = SpTonemapAgx(outLin * 1.15);

    float3 rgb = SpLinearToSrgb(saturate(outLin));
    rgb = SpDither8(rgb, SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
