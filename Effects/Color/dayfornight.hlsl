// Hollywood Day-for-Night: silvery-blue moonlight conversion in linear light.
// values : x Intensity (%)   y Darkness (%)   z Moonlight Blue (%)   w Contrast (%)
// values2: x Desaturate (%)
// sparky:pointwise
// sparky:linear

float4 Effect(EffectInput e)
{
    float inten = saturate(e.values.x / 100.0);
    float dark  = saturate(e.values.y / 100.0);
    float blue  = saturate(e.values.z / 100.0);
    float contr = e.values.w / 100.0;
    float desat = saturate(e.values2.x / 100.0);

    float3 lin = SpSrgbToLinear(max(e.color.rgb, 0.0));
    float3 des = SpSaturation(lin, 1.0 - desat);
    float  lum = SpLuma(lin);

    // Darken exposure while protecting bright highlights
    float  expMul = lerp(1.0, 0.18 + 0.55 * pow(saturate(lum), 2.5), dark);
    float3 moon   = des * expMul;
    moon = max(SpContrast(moon, contr, 0.08), 0.0);

    float3 moonTint = lerp(float3(1.0, 1.0, 1.0), float3(0.55, 0.78, 1.35), blue);
    moon *= moonTint;

    float3 outLin = lerp(lin, moon, inten);
    outLin = SpTonemapAgx(max(outLin, 0.0) * 1.12);

    float3 rgb = SpLinearToSrgb(saturate(outLin));
    rgb = SpDither8(rgb, SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
