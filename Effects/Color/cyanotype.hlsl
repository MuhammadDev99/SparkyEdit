// Cyanotype Blueprint: Prussian-blue sun-print with drafting grid and cotton paper.
// values : x Intensity (%)   y Contrast (%)   z Grid (%)   w Paper Grain (%)
// values2: x Brush Edge (%)  y Invert (0/1)
// sparky:frame

float4 Effect(EffectInput e)
{
    float inten  = saturate(e.values.x / 100.0);
    float contr  = e.values.y / 100.0;
    float gridA  = saturate(e.values.z / 100.0);
    float grain  = saturate(e.values.w / 100.0);
    float brush  = saturate(e.values2.x / 100.0);
    float invert = e.values2.y;

    float luma = SpLuma(e.color.rgb);
    if (invert > 0.5)
        luma = 1.0 - luma;
    luma = saturate((luma - 0.5) * contr + 0.5);

    float3 prussian = float3(0.03, 0.11, 0.28);
    float3 midCyan  = float3(0.10, 0.35, 0.65);
    float3 paper    = float3(0.95, 0.96, 0.94);

    float3 print = (luma < 0.5)
        ? lerp(prussian, midCyan, luma * 2.0)
        : lerp(midCyan, paper, (luma - 0.5) * 2.0);

    // Faint architectural drafting grid
    if (gridA > 0.01)
    {
        float2 gp = float2(e.uv.x * e.aspect, e.uv.y) * 24.0;
        float2 gf = abs(frac(gp) - 0.5);
        float  gLine = 1.0 - smoothstep(0.015, 0.045, min(gf.x, gf.y));
        print = lerp(print, float3(0.85, 0.92, 1.0), gLine * gridA * 0.35);
    }

    float tooth = (SpFbm(e.uv * float2(e.aspect, 1.0) * 60.0, 3) - 0.5) * 0.1 * grain;
    print = saturate(print + tooth);

    // Hand-coated brush border
    float border = SpVignette(e.uv, e.aspect, brush * 0.65, 0.22);
    print = lerp(paper, print, border);

    return float4(lerp(e.color.rgb, print, inten), e.color.a);
}
