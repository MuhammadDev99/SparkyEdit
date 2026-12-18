// sparky:linear
// Luminance-driven horizontal pixel drift
float4 Effect(EffectInput e)
{
    float thresh = e.Param(0, 45.0) * 0.01;
    float drift  = e.Param(1, 55.0) * 0.001;
    float angleDeg = e.Param(2, 0.0);

    float4 src = e.Sample(e.uv);
    float luma = dot(src.rgb, float3(0.299, 0.587, 0.114));
    float mask = smoothstep(thresh, 1.0, luma);

    float rad = radians(angleDeg);
    float2 dir = float2(cos(rad), sin(rad));
    float2 uv1 = saturate(e.uv - dir * drift * mask);
    float2 uv2 = saturate(e.uv - dir * drift * mask * 0.5);

    float3 sorted = lerp(src.rgb, (e.Sample(uv1).rgb + e.Sample(uv2).rgb) * 0.5, mask);
    return float4(lerp(src.rgb, sorted, e.master), src.a);
}
