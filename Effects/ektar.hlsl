// sparky:pointwise
// Ektar warm punchy negative look
float4 Effect(EffectInput e)
{
    float warmth   = e.Param(0, 40.0) * 0.01;
    float punch    = e.Param(1, 35.0) * 0.01;
    float fade     = e.Param(2, 10.0) * 0.01;

    float4 src = e.Sample(e.uv);
    float3 c = src.rgb;

    c = lerp(c, smoothstep(0.02, 0.96, c), punch * 0.7);
    c.r += warmth * 0.08 * (1.0 - c.r);
    c.g += warmth * 0.03 * (1.0 - c.g);
    c.b -= warmth * 0.04 * c.b;

    float luma = dot(c, float3(0.299, 0.587, 0.114));
    c = lerp(float3(luma, luma, luma), c, 1.25);
    c = lerp(c, c * 0.9 + 0.06, fade);

    return float4(lerp(src.rgb, saturate(c), e.master), src.a);
}
