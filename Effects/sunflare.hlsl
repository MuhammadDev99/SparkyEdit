// sparky:linear
// Positionable optical sun flare with ghost rings
float4 Effect(EffectInput e)
{
    float2 center  = e.ParamPoint(0, float2(0.75, 0.25));
    float intensity = e.Param(2, 85.0) * 0.01;
    float size      = e.Param(3, 1.0);
    float3 sunCol   = e.ParamColor(4, float3(1.0, 0.78, 0.42)).rgb;

    float4 src = e.Sample(e.uv);
    float aspect = e.resolution.x / max(e.resolution.y, 1.0);
    float2 d = (e.uv - center) * float2(aspect, 1.0);
    float dist = length(d) / max(size, 0.2);

    float core = exp(-dist * 12.0);
    float corona = exp(-dist * 3.2) * 0.55;
    float angle = atan2(d.y, d.x);
    float rays = 0.7 + 0.3 * sin(angle * 12.0 + e.time * 0.5);

    // Secondary lens ghosts mirrored through frame center
    float2 ghost1Pos = lerp(center, float2(0.5, 0.5), 1.45);
    float2 ghost2Pos = lerp(center, float2(0.5, 0.5), 2.1);
    float g1 = smoothstep(0.16, 0.11, length((e.uv - ghost1Pos) * float2(aspect, 1.0)));
    float g2 = smoothstep(0.09, 0.05, length((e.uv - ghost2Pos) * float2(aspect, 1.0)));

    float3 flare = sunCol * (core * 1.4 + corona * rays) + float3(0.45, 0.75, 1.0) * g1 * 0.25 + float3(1.0, 0.55, 0.35) * g2 * 0.3;
    float3 col = src.rgb + flare * intensity;

    return float4(lerp(src.rgb, saturate(col), e.master), src.a);
}
