// sparky:frame
// Rising procedural fire embers
float HashEmber(float2 p)
{
    p = frac(p * float2(234.34, 435.345));
    p += dot(p, p + 34.23);
    return frac(p.x * p.y);
}

float4 Effect(EffectInput e)
{
    float density  = e.Param(0, 60.0) * 0.01;
    float speed    = e.Param(1, 1.2);
    float glowSize = e.Param(2, 1.0);
    float3 emberCol = e.ParamColor(4, float3(1.0, 0.42, 0.08)).rgb;

    float4 src = e.Sample(e.uv);
    float3 acc = float3(0.0, 0.0, 0.0);

    [unroll]
    for (int layer = 0; layer < 3; layer++)
    {
        float fl = float(layer + 1);
        float scale = 14.0 + fl * 9.0;
        float2 uv = e.uv * float2(scale * (e.resolution.x / max(e.resolution.y, 1.0)), scale);
        uv.y += e.time * speed * (1.2 + fl * 0.45);
        uv.x += sin(uv.y * 0.4 + e.time * 1.5 + fl) * 0.6;

        float2 id = floor(uv);
        float2 gv = frac(uv) - 0.5;
        float r = HashEmber(id + fl * 17.0);
        if (r > (1.0 - density * 0.35))
        {
            float2 offs = float2(HashEmber(id + 3.1) - 0.5, HashEmber(id + 7.7) - 0.5) * 0.55;
            float d = length(gv - offs);
            float flicker = 0.55 + 0.45 * sin(e.time * (6.0 + r * 8.0) + r * 20.0);
            float core = smoothstep(0.22 * glowSize, 0.01, d) * flicker;
            float halo = exp(-d * 6.5 / max(glowSize, 0.25)) * 0.55 * flicker;
            acc += (emberCol * halo + float3(1.0, 0.88, 0.55) * core);
        }
    }

    float bottomGlow = smoothstep(0.95, 0.15, e.uv.y) * 0.14 * density;
    float3 col = src.rgb + acc + emberCol * bottomGlow;
    return float4(lerp(src.rgb, saturate(col), e.master), src.a);
}
