// sparky:frame
// Hexagonal angular kaleidoscope mirror
float4 Effect(EffectInput e)
{
    float sides    = max(floor(e.Param(0, 6.0)), 3.0);
    float rotSpeed = e.Param(1, 0.35);
    float zoom     = e.Param(2, 1.0);

    float4 src = e.Sample(e.uv);
    float aspect = e.resolution.x / max(e.resolution.y, 1.0);
    float2 p = (e.uv - 0.5) * float2(aspect, 1.0) / max(zoom, 0.25);

    float r = length(p);
    float a = atan2(p.y, p.x) + e.time * rotSpeed;
    float sector = 6.2831853 / sides;
    a = abs(frac(a / sector) * 2.0 - 1.0) * (sector * 0.5);

    float2 mapped = float2(cos(a), sin(a)) * r;
    float2 sampleUv = mapped / float2(aspect, 1.0) + 0.5;
    sampleUv = abs(frac(sampleUv * 0.5) * 2.0 - 1.0);

    float3 col = e.Sample(sampleUv).rgb;
    return float4(lerp(src.rgb, col, e.master), src.a);
}
