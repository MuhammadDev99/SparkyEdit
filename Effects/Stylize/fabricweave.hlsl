// Woven Tapestry: interlocking warp and weft textile threads.
// sparky:frame
float4 Effect(EffectInput e)
{
    float count = max(e.values.x, 8.0);
    float depth = saturate(e.values.y / 100.0);
    float sat = e.values.z / 100.0;
    float mixA = saturate(e.values.w / 100.0);

    float2 p = float2(e.uv.x * e.aspect, e.uv.y) * count;
    float2 cell = floor(p);
    float2 f = frac(p) - 0.5;
    float alt = SpMod(cell.x + cell.y, 2.0);
    float thread = (alt < 0.5) ? (1.0 - abs(f.x) * 1.6) : (1.0 - abs(f.y) * 1.6);
    float shade = lerp(1.0, saturate(0.45 + 0.7 * thread), depth);
    float3 outRgb = SpSaturation(e.color.rgb, sat) * shade;
    return float4(lerp(e.color.rgb, saturate(outRgb), mixA), e.color.a);
}
