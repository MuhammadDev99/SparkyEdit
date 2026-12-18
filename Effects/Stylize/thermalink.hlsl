// Fluorescent Blacklight: deep UV violet shadows + electric neon contours.
// sparky:frame
float4 Effect(EffectInput e)
{
    float glow = e.values.x / 100.0;
    float hShift = e.values.y / 360.0;
    float mixA = saturate(e.values.z / 100.0);

    float2 px = float2(1.0 / (1280.0 * max(e.aspect, 0.1)), 1.0 / 720.0) * 1.8;
    float gx = SpLuma(Fetch(saturate(e.uv + float2(px.x, 0.0))).rgb) - SpLuma(Fetch(saturate(e.uv - float2(px.x, 0.0))).rgb);
    float gy = SpLuma(Fetch(saturate(e.uv + float2(0.0, px.y))).rgb) - SpLuma(Fetch(saturate(e.uv - float2(0.0, px.y))).rgb);
    float edge = smoothstep(0.08, 0.35, length(float2(gx, gy)) * 2.5);

    float3 neon = SpPalette(SpLuma(e.color.rgb) * 1.2 + hShift, float3(0.5, 0.5, 0.5), float3(0.5, 0.5, 0.5), float3(1.0, 1.0, 1.0), float3(0.0, 0.33, 0.67));
    float3 outRgb = float3(0.06, 0.02, 0.14) + neon * (edge + pow(SpLuma(e.color.rgb), 2.0) * 0.55) * glow;
    return float4(lerp(e.color.rgb, saturate(outRgb), mixA), e.color.a);
}
