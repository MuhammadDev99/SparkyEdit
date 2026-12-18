// sparky:frame
// Diagonal rainbow light leak and shimmering prism dust
float Hash21(float2 p)
{
    p = frac(p * float2(123.34, 456.21));
    p += dot(p, p + 45.32);
    return frac(p.x * p.y);
}

float4 Effect(EffectInput e)
{
    float intensity = e.Param(0, 65.0) * 0.01;
    float angleDeg  = e.Param(1, -30.0);
    float speed     = e.Param(2, 1.0);
    float sparkles  = e.Param(3, 45.0) * 0.01;

    float4 src = e.Sample(e.uv);
    float rad = radians(angleDeg);
    float2 dir = float2(cos(rad), sin(rad));
    float phase = dot(e.uv - 0.5, dir) * 2.2 - e.time * speed * 0.35;

    float3 spectrum = 0.5 + 0.5 * cos(6.28318 * (phase + float3(0.0, 0.33, 0.67)));
    float band = smoothstep(0.6, 0.0, abs(frac(phase * 0.45 + 0.5) - 0.5) * 1.8);

    float2 cell = floor(e.uv * float2(64.0, 36.0));
    float2 fuv  = frac(e.uv * float2(64.0, 36.0)) - 0.5;
    float rnd = Hash21(cell);
    float tw = 0.5 + 0.5 * sin(e.time * (3.0 + rnd * 4.0) + rnd * 12.0);
    float dotMask = smoothstep(0.28, 0.02, length(fuv)) * step(0.86, rnd) * tw;

    float3 addLight = spectrum * (band * 0.55 + dotMask * sparkles * 1.4) * intensity;
    float3 col = 1.0 - (1.0 - src.rgb) * (1.0 - saturate(addLight));

    return float4(lerp(src.rgb, saturate(col), e.master), src.a);
}
