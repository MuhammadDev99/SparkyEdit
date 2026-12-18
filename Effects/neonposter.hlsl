// sparky:linear
// Quantized synth-pop posterize with neon edge ink
float4 Effect(EffectInput e)
{
    float bands    = max(floor(e.Param(0, 5.0)), 2.0);
    float edgeAmt  = e.Param(1, 80.0) * 0.01;
    float satBoost = e.Param(2, 45.0) * 0.01;

    float4 src = e.Sample(e.uv);
    float3 q = floor(src.rgb * bands + 0.5) / bands;
    float luma = dot(q, float3(0.299, 0.587, 0.114));
    q = lerp(float3(luma, luma, luma), q, 1.0 + satBoost);

    float2 px = e.texelSize * 1.5;
    float3 dX = e.Sample(e.uv + float2(px.x, 0.0)).rgb - e.Sample(e.uv - float2(px.x, 0.0)).rgb;
    float3 dY = e.Sample(e.uv + float2(0.0, px.y)).rgb - e.Sample(e.uv - float2(0.0, px.y)).rgb;
    float edge = smoothstep(0.18, 0.55, length(dX) + length(dY));

    float3 neonInk = 0.5 + 0.5 * cos(6.28318 * (luma + float3(0.0, 0.33, 0.67)));
    float3 col = lerp(q, neonInk * 1.25, edge * edgeAmt);

    return float4(lerp(src.rgb, saturate(col), e.master), src.a);
}
