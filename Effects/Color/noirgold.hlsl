// Noir & Gold Duotone: deep velvet blacks & champagne gold highlights.
// sparky:pointwise
float4 Effect(EffectInput e)
{
    float inten = saturate(e.values.x / 100.0);
    float contr = e.values3.x / 100.0;
    float luma = saturate((SpLuma(e.color.rgb) - 0.5) * contr + 0.5);
    float3 duo = lerp(float3(0.03, 0.03, 0.04), e.values2.rgb, pow(luma, 0.9));
    return float4(lerp(e.color.rgb, saturate(duo), inten), e.color.a);
}
