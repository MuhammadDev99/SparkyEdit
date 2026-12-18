// Tungsten Night Film: cool cyan shadows + warm amber highlights.
// sparky:pointwise
// sparky:linear
float4 Effect(EffectInput e)
{
    float inten = saturate(e.values.x / 100.0);
    float coolS = saturate(e.values.y / 100.0);
    float warmH = saturate(e.values.z / 100.0);
    float3 lin = SpSrgbToLinear(max(e.color.rgb, 0.0));
    float lum = SpLuma(lin);
    float3 c = lin + float3(0.0, 0.018, 0.028) * coolS * (1.0 - smoothstep(0.0, 0.35, lum));
    c *= lerp(float3(1.0, 1.0, 1.0), float3(1.16, 1.02, 0.82), warmH * smoothstep(0.25, 0.9, lum));
    float3 outLin = SpTonemapAgx(max(lerp(lin, c, inten), 0.0) * 1.12);
    return float4(SpDither8(SpLinearToSrgb(saturate(outLin)), SpUvToPixel(e.uv, e.aspect, 1080.0)), e.color.a);
}
