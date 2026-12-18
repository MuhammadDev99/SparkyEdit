// Pen & Ink Stippling: variable-density ink stipple dots on archival paper.
// sparky:frame
float4 Effect(EffectInput e)
{
    float dens = max(e.values2.x, 12.0);
    float contr = e.values2.y / 100.0;
    float mixA = saturate(e.values2.z / 100.0);

    float luma = saturate((SpLuma(e.color.rgb) - 0.5) * contr + 0.5);
    float2 p = float2(e.uv.x * e.aspect, e.uv.y) * dens;
    float2 rnd = SpHash22(floor(p)) - 0.5;
    float d = length(frac(p) - 0.5 - rnd * 0.45);
    float dotM = 1.0 - smoothstep((1.0 - luma) * 0.48 - 0.08, (1.0 - luma) * 0.48 + 0.08, d);
    float3 outRgb = lerp(float3(0.96, 0.94, 0.89), e.values.rgb, dotM);
    return float4(lerp(e.color.rgb, outRgb, mixA), e.color.a);
}
