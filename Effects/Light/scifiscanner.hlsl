// Biometric Scan Beam: sweeping laser bar + grid trail.
// sparky:frame
// sparky:pointwise
float4 Effect(EffectInput e)
{
    float spd = e.values2.x / 100.0;
    float inten = e.values2.y / 100.0;
    float scanY = 0.5 + 0.45 * sin(e.time * spd * 2.2);
    float d = abs(e.uv.y - scanY);
    float beam = exp(-d / 0.012) + exp(-d / 0.06) * 0.35;
    float2 gp = float2(e.uv.x * e.aspect, e.uv.y) * 28.0;
    float2 gf = abs(frac(gp) - 0.5);
    float grid = (1.0 - smoothstep(0.02, 0.06, min(gf.x, gf.y))) * exp(-d / 0.14);
    float3 rgb = SpBlendScreen(e.color.rgb, saturate(e.values.rgb * (beam + grid * 0.6) * inten * e.color.a));
    return float4(rgb, e.color.a);
}
