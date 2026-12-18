// sparky:pointwise
// Phosphor emerald sci-fi color grade
float4 Effect(EffectInput e)
{
    float tint     = e.Param(0, 75.0) * 0.01;
    float contrast = e.Param(1, 30.0) * 0.01;
    float glow     = e.Param(2, 25.0) * 0.01;

    float4 src = e.Sample(e.uv);
    float luma = dot(src.rgb, float3(0.25, 0.65, 0.10));
    float c = lerp(luma, smoothstep(0.05, 0.95, luma), contrast);

    float3 emerald = float3(c * 0.42, pow(c, 0.85) * 1.05, c * 0.52);
    emerald += float3(0.05, 0.22, 0.08) * smoothstep(0.65, 1.0, c) * glow;

    float3 col = lerp(src.rgb, emerald, tint);
    return float4(lerp(src.rgb, saturate(col), e.master), src.a);
}
