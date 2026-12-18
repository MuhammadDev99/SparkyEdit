// sparky:frame
// Multi-layer drifting snowfall
float HashSnow(float2 p)
{
    p = frac(p * float2(127.1, 311.7));
    p += dot(p, p + 19.19);
    return frac(p.x * p.y);
}

float4 Effect(EffectInput e)
{
    float amount = e.Param(0, 65.0) * 0.01;
    float speed  = e.Param(1, 1.0);
    float wind   = e.Param(2, 25.0) * 0.01;
    float size   = e.Param(3, 1.0);

    float4 src = e.Sample(e.uv);
    float snow = 0.0;
    float aspect = e.resolution.x / max(e.resolution.y, 1.0);

    [unroll]
    for (int i = 0; i < 4; i++)
    {
        float fi = float(i + 1);
        float scale = 8.0 + fi * 6.0;
        float2 uv = e.uv * float2(scale * aspect, scale);
        uv.y -= e.time * speed * (0.9 + fi * 0.35);
        uv.x -= e.time * wind * (1.1 + fi * 0.25) + sin(uv.y * 0.5 + fi) * 0.35;

        float2 id = floor(uv);
        float2 gv = frac(uv) - 0.5;
        float r = HashSnow(id + fi * 31.0);
        if (r > (1.0 - amount * 0.4))
        {
            float2 offs = float2(HashSnow(id + 5.2) - 0.5, HashSnow(id + 9.4) - 0.5) * 0.5;
            float d = length(gv - offs);
            float rad = (0.14 + 0.08 * (1.0 / fi)) * size;
            snow += smoothstep(rad, rad * 0.25, d) * (0.85 - fi * 0.12);
        }
    }

    float3 col = lerp(src.rgb, float3(0.95, 0.98, 1.0), saturate(snow));
    return float4(lerp(src.rgb, col, e.master), src.a);
}
