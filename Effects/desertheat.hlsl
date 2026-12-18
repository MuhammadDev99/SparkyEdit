// sparky:pointwise
// Sun-baked ochre and terracotta look
float4 Effect(EffectInput e)
{
    float heat   = e.Param(0, 70.0) * 0.01;
    float dust   = e.Param(1, 25.0) * 0.01;
    float punch  = e.Param(2, 20.0) * 0.01;

    float4 src = e.Sample(e.uv);
    float3 c = src.rgb;
    c = lerp(c, smoothstep(0.02, 0.95, c), punch * 0.6);

    float3 ochre = float3(c.r * 1.16 + 0.04, c.g * 0.98 + 0.01, c.b * 0.68);
    ochre = lerp(ochre, float3(0.76, 0.62, 0.45), dust * 0.25);

    float3 col = lerp(src.rgb, ochre, heat);
    return float4(lerp(src.rgb, saturate(col), e.master), src.a);
}
