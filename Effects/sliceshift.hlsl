// sparky:frame
// Kinetic horizontal slice displacement
float4 Effect(EffectInput e)
{
    float slices = max(floor(e.Param(0, 14.0)), 2.0);
    float shift  = e.Param(1, 35.0) * 0.001;
    float speed  = e.Param(2, 1.8);

    float4 src = e.Sample(e.uv);
    float idx = floor(e.uv.y * slices);
    float dir = (fmod(idx, 2.0) < 0.5) ? 1.0 : -1.0;
    float wave = sin(e.time * speed + idx * 1.7);
    float2 uv = float2(frac(e.uv.x + dir * shift * wave), e.uv.y);

    float3 col = e.Sample(uv).rgb;
    return float4(lerp(src.rgb, col, e.master), src.a);
}
