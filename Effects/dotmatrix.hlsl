// sparky:linear
// Jumbotron LED dot matrix screen
float4 Effect(EffectInput e)
{
    float pitch    = e.Param(0, 10.0);
    float dotSize  = e.Param(1, 78.0) * 0.01;
    float glow     = e.Param(2, 35.0) * 0.01;

    float4 src = e.Sample(e.uv);
    float2 grid = max(e.resolution / max(pitch, 3.0), float2(4.0, 4.0));
    float2 cellUv = (floor(e.uv * grid) + 0.5) / grid;
    float2 local = frac(e.uv * grid) - 0.5;

    float3 ledCol = e.Sample(cellUv).rgb;
    float d = length(local);
    float mask = smoothstep(0.5 * dotSize, 0.25 * dotSize, d);
    float halo = exp(-d * 5.0) * glow;

    float3 col = ledCol * (mask * 1.15 + halo);
    return float4(lerp(src.rgb, saturate(col), e.master), src.a);
}
