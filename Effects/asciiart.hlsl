// sparky:linear
// Procedural glyph density ASCII mosaic
float4 Effect(EffectInput e)
{
    float cellPx   = e.Param(0, 10.0);
    float keepColor = e.Param(1, 55.0) * 0.01;
    float contrast = e.Param(2, 30.0) * 0.01;
    float3 termCol = e.ParamColor(4, float3(0.20, 1.0, 0.45)).rgb;

    float4 src = e.Sample(e.uv);
    float2 grid = max(e.resolution / max(cellPx, 2.0), float2(4.0, 4.0));
    float2 cellUv = (floor(e.uv * grid) + 0.5) / grid;
    float2 local = frac(e.uv * grid) - 0.5;

    float3 cellCol = e.Sample(cellUv).rgb;
    float luma = dot(cellCol, float3(0.299, 0.587, 0.114));
    luma = lerp(luma, smoothstep(0.05, 0.95, luma), contrast);

    // Procedural glyph shape that fills more area as luma increases
    float crossMask = min(abs(local.x), abs(local.y));
    float ringMask  = abs(length(local) - 0.26);
    float glyph = step(0.12, luma) * smoothstep(0.08 + luma * 0.22, 0.02, min(crossMask, ringMask));
    if (luma > 0.72) glyph = max(glyph, smoothstep(0.45, 0.15, length(local)));

    float3 mono = termCol * glyph * (0.35 + luma * 0.85);
    float3 colored = cellCol * glyph * 1.25;
    float3 col = lerp(mono, colored, keepColor);

    return float4(lerp(src.rgb, saturate(col), e.master), src.a);
}
