// Multi-Lens Video Wall: NxN tiled video wall with crisp borders.
// sparky:frame
float4 Effect(EffectInput e)
{
    float g = max(floor(e.values.x + 0.5), 2.0);
    float b = saturate(e.values.y / 100.0) * 0.1;
    float mixA = saturate(e.values.z / 100.0);
    float2 f = frac(e.uv * g);
    float mask = step(b, f.x) * step(f.x, 1.0 - b) * step(b, f.y) * step(f.y, 1.0 - b);
    float3 col = Fetch(saturate(f)).rgb * mask;
    return float4(lerp(e.color.rgb, col, mixA), e.color.a);
}
