// sparky:pointwise
// Sub-zero arctic blue grade
float4 Effect(EffectInput e)
{
    float chill    = e.Param(0, 70.0) * 0.01;
    float crisp    = e.Param(1, 35.0) * 0.01;
    float iceGlow  = e.Param(2, 25.0) * 0.01;

    float4 src = e.Sample(e.uv);
    float3 c = src.rgb;
    c = lerp(c, smoothstep(0.03, 0.96, c), crisp * 0.65);

    float luma = dot(c, float3(0.299, 0.587, 0.114));
    float3 cold = float3(c.r * 0.72, c.g * 0.94, c.b * 1.18);
    cold += float3(0.04, 0.10, 0.16) * (1.0 - luma) * chill;
    cold += float3(0.10, 0.18, 0.22) * smoothstep(0.65, 1.0, luma) * iceGlow;

    float3 col = lerp(src.rgb, cold, chill);
    return float4(lerp(src.rgb, saturate(col), e.master), src.a);
}
