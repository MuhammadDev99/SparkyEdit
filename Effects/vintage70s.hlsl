// sparky:pointwise
// Faded 70s retro print curve
float4 Effect(EffectInput e)
{
    float fade     = e.Param(0, 45.0) * 0.01;
    float warmth   = e.Param(1, 55.0) * 0.01;
    float sat      = e.Param(2, 75.0) * 0.01;

    float4 src = e.Sample(e.uv);
    float luma = dot(src.rgb, float3(0.299, 0.587, 0.114));
    float3 c = lerp(float3(luma, luma, luma), src.rgb, sat);

    // Lift blacks into warm brown/teal and tint highlights mustard
    c = c * (1.0 - fade * 0.22) + float3(0.07, 0.05, 0.04) * fade;
    c += float3(0.10, 0.07, -0.04) * smoothstep(0.35, 1.0, luma) * warmth;

    return float4(lerp(src.rgb, saturate(c), e.master), src.a);
}
