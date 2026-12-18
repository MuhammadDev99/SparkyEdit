// 3-Strip Technicolor: lush dye-transfer crimson/cyan separation.
// sparky:pointwise
// sparky:linear
float4 Effect(EffectInput e)
{
    float inten = saturate(e.values.x / 100.0);
    float sat = e.values.y / 100.0;
    float contr = e.values.z / 100.0;
    float3 lin = SpSrgbToLinear(max(e.color.rgb, 0.0));
    float3 tech = float3(
        lin.r * 1.18 - lin.g * 0.10 - lin.b * 0.08,
        lin.g * 1.10 - lin.r * 0.05 - lin.b * 0.05,
        lin.b * 1.06 + lin.g * 0.08 - lin.r * 0.14
    );
    tech = SpSaturation(max(SpContrast(max(tech, 0.0), contr, 0.18), 0.0), sat);
    float3 outLin = SpTonemapAgx(max(lerp(lin, tech, inten), 0.0) * 1.12);
    return float4(SpDither8(SpLinearToSrgb(saturate(outLin)), SpUvToPixel(e.uv, e.aspect, 1080.0)), e.color.a);
}
