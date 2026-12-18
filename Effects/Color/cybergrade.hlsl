// Neon Cyber Grade: electric indigo shadows & neon cyan/magenta highlights.
// sparky:pointwise
// sparky:linear
float4 Effect(EffectInput e)
{
    float inten = saturate(e.values.x / 100.0);
    float contr = e.values.y / 100.0;
    float pop = e.values.z / 100.0;
    float3 lin = SpSrgbToLinear(max(e.color.rgb, 0.0));
    float lum = SpLuma(lin);
    float3 cyb = max(SpContrast(lin, contr, 0.18), 0.0);
    cyb += float3(0.02, 0.01, 0.06) * (1.0 - smoothstep(0.0, 0.4, lum)) * pop;
    cyb *= lerp(float3(1.0, 1.0, 1.0), float3(1.15, 0.85, 1.28), pop * smoothstep(0.3, 0.9, lum));
    float3 outLin = SpTonemapAgx(max(lerp(lin, cyb, inten), 0.0) * 1.12);
    return float4(SpDither8(SpLinearToSrgb(saturate(outLin)), SpUvToPixel(e.uv, e.aspect, 1080.0)), e.color.a);
}
