// sparky:pointwise
// Velvia vivid slide film look
float4 Effect(EffectInput e)
{
    float sat      = e.Param(0, 45.0) * 0.01;
    float contrast = e.Param(1, 30.0) * 0.01;
    float shadow   = e.Param(2, 20.0) * 0.01;

    float4 src = e.Sample(e.uv);
    float3 c = src.rgb;

    // Deepen shadows slightly
    c = pow(max(c, 0.0), 1.0 + shadow * 0.45);
    // S-curve contrast
    c = lerp(c, c * c * (3.0 - 2.0 * c), contrast * 0.8);

    float luma = dot(c, float3(0.299, 0.587, 0.114));
    c = lerp(float3(luma, luma, luma), c, 1.0 + sat * 0.85);
    // Subtle magenta/emerald slide signature
    c.r *= 1.04;
    c.g *= 1.02;
    c.b *= 0.97;

    return float4(lerp(src.rgb, saturate(c), e.master), src.a);
}
