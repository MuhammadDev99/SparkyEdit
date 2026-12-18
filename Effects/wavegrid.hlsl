// sparky:frame
// Crossed sinusoidal water-mesh warp
float4 Effect(EffectInput e)
{
    float amp   = e.Param(0, 22.0) * 0.001;
    float freq  = e.Param(1, 10.0);
    float speed = e.Param(2, 2.0);

    float4 src = e.Sample(e.uv);
    float2 offset = float2(
        sin(e.uv.y * freq + e.time * speed),
        cos(e.uv.x * freq * 1.15 - e.time * speed * 0.9)
    ) * amp;

    float3 col = e.Sample(saturate(e.uv + offset)).rgb;
    return float4(lerp(src.rgb, col, e.master), src.a);
}
