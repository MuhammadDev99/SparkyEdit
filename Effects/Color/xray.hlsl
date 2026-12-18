// X-Ray Radiograph: inverted high-contrast cyan-blue radiograph.
// values : xyzw Tint
// values2: x Intensity (%)   y Contrast (%)   z Glow (%)   w Invert (0/1)
// sparky:pointwise

float4 Effect(EffectInput e)
{
    float intensity = saturate(e.values2.x / 100.0);
    float contr     = e.values2.y / 100.0;
    float glow      = e.values2.z / 100.0;
    float invert    = e.values2.w;

    float luma = SpLuma(e.color.rgb);
    if (invert > 0.5)
        luma = 1.0 - luma;

    float c = saturate((luma - 0.5) * contr + 0.5);
    float3 rad = lerp(float3(0.01, 0.03, 0.08), e.values.rgb, pow(c, 0.85));
    rad += float3(0.85, 0.96, 1.0) * pow(c, 3.2) * glow;

    return float4(lerp(e.color.rgb, saturate(rad), intensity), e.color.a);
}
