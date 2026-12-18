// sparky:frame
// Analog VHS tracking noise and horizontal tear
float HashVhs(float2 p)
{
    p = frac(p * float2(123.34, 456.21));
    p += dot(p, p + 45.32);
    return frac(p.x * p.y);
}

float4 Effect(EffectInput e)
{
    float tear   = e.Param(0, 45.0) * 0.01;
    float snow   = e.Param(1, 35.0) * 0.01;
    float speed  = e.Param(2, 1.2);

    float4 src = e.Sample(e.uv);
    float barCenter = frac(e.time * speed * 0.28);
    float bar = smoothstep(0.14, 0.0, abs(e.uv.y - barCenter));

    float lineNoise = HashVhs(float2(floor(e.uv.y * 240.0), floor(e.time * 24.0)));
    float2 uv = float2(frac(e.uv.x + (lineNoise - 0.5) * 0.06 * bar * tear), e.uv.y);

    float3 taped = e.Sample(uv).rgb;
    float staticDots = step(0.75, HashVhs(e.uv * 320.0 + e.time * 17.0)) * bar * snow;
    taped = lerp(taped, float3(0.9, 0.92, 0.95), staticDots);

    return float4(lerp(src.rgb, saturate(taped), e.master), src.a);
}
