// Aged Parchment Map: burned charred edges, sepia ink, tea-stain blotches, grain.
// values : x Age (%)   y Burn Edges (%)   z Stains (%)   w Contrast (%)
// values2: x Grain (%) y Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float age    = saturate(e.values.x / 100.0);
    float burn   = saturate(e.values.y / 100.0);
    float stains = saturate(e.values.z / 100.0);
    float contr  = e.values.w / 100.0;
    float grain  = saturate(e.values2.x / 100.0);
    float mixAmt = saturate(e.values2.y / 100.0);

    float luma = saturate((SpLuma(e.color.rgb) - 0.5) * contr + 0.5);
    float3 ink   = float3(0.18, 0.11, 0.06);
    float3 paper = float3(0.91, 0.81, 0.63);
    float3 aged  = lerp(ink, paper, luma);

    float2 p = float2(e.uv.x * e.aspect, e.uv.y);
    float  blotch = SpFbm(p * 3.5, 3);
    aged *= lerp(1.0, 0.72 + 0.35 * blotch, stains);

    float  tooth = (SpFbm(p * 45.0, 3) - 0.5) * 0.14 * grain;
    aged = saturate(aged + tooth);

    // Burned charred edges
    float dEdge = min(min(e.uv.x, 1.0 - e.uv.x), min(e.uv.y, 1.0 - e.uv.y));
    float charNoise = SpFbm(p * 9.0, 3) * 0.12;
    float charMask  = smoothstep(0.02, 0.18, dEdge + charNoise - 0.04);
    aged = lerp(float3(0.10, 0.06, 0.03), aged, lerp(1.0, charMask, burn));

    float3 outRgb = lerp(e.color.rgb, aged, age);
    return float4(lerp(e.color.rgb, outRgb, mixAmt), e.color.a);
}
