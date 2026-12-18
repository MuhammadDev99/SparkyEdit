// Kodachrome 64 Slide: warm slide film curve & punchy reds/yellows.
// sparky:pointwise
// sparky:linear
float4 Effect(EffectInput e)
{
    float inten = saturate(e.values.x / 100.0);
    float warm = saturate(e.values.y / 100.0);
    float contr = e.values.z / 100.0;
    float3 lin = SpSrgbToLinear(max(e.color.rgb, 0.0));
    float3 koda = max(SpContrast(lin, contr, 0.18), 0.0);
    koda *= lerp(float3(1.0, 1.0, 1.0), float3(1.12, 1.03, 0.85), warm);
    koda = SpSaturation(koda, 1.18);
    float3 outLin = SpTonemapAgx(max(lerp(lin, koda, inten), 0.0) * 1.12);
    return float4(SpDither8(SpLinearToSrgb(saturate(outLin)), SpUvToPixel(e.uv, e.aspect, 1080.0)), e.color.a);
}
