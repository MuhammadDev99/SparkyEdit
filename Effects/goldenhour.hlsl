// sparky:linear
// Golden Hour directional sun warmth and atmospheric glow
float4 Effect(EffectInput e)
{
    float warmth   = e.Param(0, 65.0) * 0.01;
    float sunGlow  = e.Param(1, 50.0) * 0.01;
    float angleDeg = e.Param(2, 35.0);
    float contrast = e.Param(3, 15.0) * 0.01;
    float3 sunCol  = e.ParamColor(4, float3(1.0, 0.72, 0.34)).rgb;

    float4 src = e.Sample(e.uv);
    float rad = radians(angleDeg);
    float2 dir = float2(cos(rad), sin(rad));
    float grad = saturate(dot(e.uv - 0.5, dir) + 0.55);

    float luma = dot(src.rgb, float3(0.299, 0.587, 0.114));
    float hi = smoothstep(0.45, 0.98, luma);

    // Warm up highlights and directional sunwash
    float3 warmTint = lerp(float3(1.0, 0.94, 0.88), sunCol * 1.35, warmth * 0.75);
    float3 col = src.rgb * warmTint;
    col += sunCol * (hi * sunGlow * 0.45 + grad * sunGlow * 0.22);

    // Gentle filmic S-curve contrast
    col = lerp(col, smoothstep(0.0, 1.0, col), contrast * 0.65);

    float3 outRgb = lerp(src.rgb, saturate(col), e.master);
    return float4(outRgb, src.a);
}
