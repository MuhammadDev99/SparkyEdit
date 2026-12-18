// CAD Technical Blueprint: white-on-blue wireframe edges + drafting grid.
// sparky:frame
float4 Effect(EffectInput e)
{
    float str = e.values2.x / 100.0;
    float gridA = saturate(e.values2.y / 100.0);
    float mixA = saturate(e.values2.z / 100.0);

    float2 px = float2(1.0 / (1280.0 * max(e.aspect, 0.1)), 1.0 / 720.0) * 1.5;
    float gx = SpLuma(Fetch(saturate(e.uv + float2(px.x, 0.0))).rgb) - SpLuma(Fetch(saturate(e.uv - float2(px.x, 0.0))).rgb);
    float gy = SpLuma(Fetch(saturate(e.uv + float2(0.0, px.y))).rgb) - SpLuma(Fetch(saturate(e.uv - float2(0.0, px.y))).rgb);
    float edge = smoothstep(0.08, 0.32, length(float2(gx, gy)) * 2.5 * str);

    float2 gp = float2(e.uv.x * e.aspect, e.uv.y) * 24.0;
    float2 gf = abs(frac(gp) - 0.5);
    float gLine = (1.0 - smoothstep(0.015, 0.045, min(gf.x, gf.y))) * gridA * 0.35;

    float3 outRgb = lerp(e.values.rgb, float3(0.92, 0.96, 1.0), saturate(edge + gLine));
    return float4(lerp(e.color.rgb, outRgb, mixA), e.color.a);
}
