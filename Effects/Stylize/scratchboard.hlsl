// Etched Scratchboard: white/gold etched lines on pitch-black clayboard.
// sparky:frame
float4 Effect(EffectInput e)
{
    float str = e.values2.x / 100.0;
    float hatch = saturate(e.values2.y / 100.0);
    float mixA = saturate(e.values2.z / 100.0);

    float2 px = float2(1.0 / (1280.0 * max(e.aspect, 0.1)), 1.0 / 720.0) * 1.5;
    float gx = SpLuma(Fetch(saturate(e.uv + float2(px.x, 0.0))).rgb) - SpLuma(Fetch(saturate(e.uv - float2(px.x, 0.0))).rgb);
    float gy = SpLuma(Fetch(saturate(e.uv + float2(0.0, px.y))).rgb) - SpLuma(Fetch(saturate(e.uv - float2(0.0, px.y))).rgb);
    float edge = smoothstep(0.08, 0.32, length(float2(gx, gy)) * 2.5 * str);
    float luma = SpLuma(e.color.rgb);
    float lines = smoothstep(0.45, 0.85, sin((e.uv.x * e.aspect + e.uv.y) * 180.0) * 0.5 + 0.5) * luma * hatch;
    float3 outRgb = lerp(float3(0.03, 0.03, 0.04), e.values.rgb, saturate(max(edge, lines)));
    return float4(lerp(e.color.rgb, outRgb, mixA), e.color.a);
}
