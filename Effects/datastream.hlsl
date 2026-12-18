// sparky:frame
// Cascading vertical cyber data rain
float HashData(float2 p)
{
    p = frac(p * float2(127.1, 311.7));
    p += dot(p, p + 41.2);
    return frac(p.x * p.y);
}

float4 Effect(EffectInput e)
{
    float density   = e.Param(0, 65.0) * 0.01;
    float speed     = e.Param(1, 1.5);
    float cols      = e.Param(2, 48.0);
    float3 rainCol  = e.ParamColor(4, float3(0.15, 0.95, 0.55)).rgb;

    float4 src = e.Sample(e.uv);
    float colId = floor(e.uv.x * cols);
    float colRnd = HashData(float2(colId, 7.0));
    float y = frac(e.uv.y - e.time * speed * (0.4 + colRnd * 0.8) + colRnd);

    float trail = pow(1.0 - y, 4.5) * step(1.0 - density, HashData(float2(colId, 19.0)));
    float glyph = step(0.35, HashData(float2(colId, floor(e.uv.y * cols * 1.4 - e.time * 4.0))));
    float head  = smoothstep(0.05, 0.0, y) * step(1.0 - density, HashData(float2(colId, 19.0)));

    float3 overlay = rainCol * trail * (0.45 + 0.55 * glyph) + float3(0.85, 1.0, 0.92) * head;
    float3 col = src.rgb + overlay * 0.85;

    return float4(lerp(src.rgb, saturate(col), e.master), src.a);
}
