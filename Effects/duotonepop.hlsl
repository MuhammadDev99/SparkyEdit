// sparky:pointwise
// Two-color graphic duotone map
float4 Effect(EffectInput e)
{
    float contrast = e.Param(0, 35.0) * 0.01;
    float3 darkCol = e.ParamColor(4, float3(0.10, 0.04, 0.30)).rgb;
    float3 lightCol = e.ParamColor(8, float3(1.0, 0.35, 0.55)).rgb;

    float4 src = e.Sample(e.uv);
    float luma = dot(src.rgb, float3(0.299, 0.587, 0.114));
    float t = lerp(luma, smoothstep(0.05, 0.95, luma), contrast);
    float3 duo = lerp(darkCol, lightCol, t);

    return float4(lerp(src.rgb, saturate(duo), e.master), src.a);
}
