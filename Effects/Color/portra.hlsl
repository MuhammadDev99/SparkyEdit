// Pastel Film Portrait: lifted shadows & creamy highlight roll-off.
// sparky:pointwise
// sparky:linear
float4 Effect(EffectInput e)
{
    float inten = saturate(e.values.x / 100.0);
    float lift = saturate(e.values.y / 100.0) * 0.04;
    float warm = e.values.z / 100.0;
    float3 lin = SpSrgbToLinear(max(e.color.rgb, 0.0));
    float3 p = lin + lift;
    p.r *= 1.0 + warm * 0.18;
    p.b *= 1.0 - warm * 0.14;
    p = SpSaturation(p, 0.92);
    float3 outLin = SpTonemapAgx(max(lerp(lin, p, inten), 0.0) * 1.12);
    return float4(SpDither8(SpLinearToSrgb(saturate(outLin)), SpUvToPixel(e.uv, e.aspect, 1080.0)), e.color.a);
}
