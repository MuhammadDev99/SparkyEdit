// Triangular Zig-Zag Warp: sharp geometric zig-zag displacement.
// sparky:frame
float4 Effect(EffectInput e)
{
    float amp = (e.values.x / 100.0) * 0.05;
    float freq = e.values.y;
    float spd = e.values.z / 100.0;
    float zig = abs(frac(e.uv.y * freq + e.time * spd * 0.8) - 0.5) * 4.0 - 1.0;
    return float4(Fetch(saturate(e.uv + float2(zig * amp, 0.0))).rgb, e.color.a);
}
