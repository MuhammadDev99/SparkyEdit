// sparky:pointwise
// Airy lifted pastel color grade
float4 Effect(EffectInput e)
{
    float lift    = e.Param(0, 45.0) * 0.01;
    float softness = e.Param(1, 35.0) * 0.01;
    float blush   = e.Param(2, 30.0) * 0.01;

    float4 src = e.Sample(e.uv);
    float3 c = lerp(src.rgb, float3(0.95, 0.92, 0.96), lift * 0.22);
    c = pow(max(c, 0.0), 1.0 - softness * 0.25);

    float luma = dot(c, float3(0.299, 0.587, 0.114));
    c = lerp(float3(luma, luma, luma), c, 0.82);
    c += float3(0.06, 0.02, 0.05) * blush;

    return float4(lerp(src.rgb, saturate(c), e.master), src.a);
}
