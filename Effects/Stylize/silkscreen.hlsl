// Warhol Pop Silkscreen: bold 4-tone pop-art screen print.
// sparky:frame
float4 Effect(EffectInput e)
{
    float contr = e.values4.x / 100.0;
    float mixA = saturate(e.values4.y / 100.0);
    float luma = saturate((SpLuma(e.color.rgb) - 0.5) * contr + 0.5);
    float3 outRgb = (luma < 0.25) ? e.values.rgb : (luma < 0.55) ? e.values2.rgb : (luma < 0.80) ? e.values3.rgb : float3(0.98, 0.95, 0.35);
    return float4(lerp(e.color.rgb, outRgb, mixA), e.color.a);
}
