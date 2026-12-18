// sparky:linear
// Dutch angle tilt with cinema letterbox bars
float4 Effect(EffectInput e)
{
    float angleDeg = e.Param(0, 8.0);
    float barSize  = e.Param(1, 12.0) * 0.01;
    float zoom     = e.Param(2, 1.15);

    float4 src = e.Sample(e.uv);
    float aspect = e.resolution.x / max(e.resolution.y, 1.0);
    float rad = radians(angleDeg);
    float c = cos(rad);
    float s = sin(rad);

    float2 p = (e.uv - 0.5) * float2(aspect, 1.0) / max(zoom, 0.5);
    float2 rp = float2(p.x * c - p.y * s, p.x * s + p.y * c);
    float2 uv = rp / float2(aspect, 1.0) + 0.5;

    float inside = step(0.0, uv.x) * step(uv.x, 1.0) * step(0.0, uv.y) * step(uv.y, 1.0);
    float bars = step(barSize, e.uv.y) * step(e.uv.y, 1.0 - barSize);

    float3 col = e.Sample(saturate(uv)).rgb * inside * bars;
    return float4(lerp(src.rgb, col, e.master), src.a);
}
