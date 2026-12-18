// Digital Pixel Melt: vertical barcode/waterfall pixel column stretch.
// values : x Amount (%)   y Column Scale   z Threshold (%)   w Speed (%)
// values2: x Seed         y Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float amt    = saturate(e.values.x / 100.0) * 0.45;
    float cols   = max(e.values.y, 8.0);
    float thr    = saturate(e.values.z / 100.0);
    float spd    = e.values.w / 100.0;
    float seed   = e.values2.x;
    float mixAmt = saturate(e.values2.y / 100.0);

    float colId = floor(e.uv.x * cols);
    float h     = SpHash11(colId * 3.7 + seed);
    float wave  = 0.5 + 0.5 * sin(e.time * spd * 2.0 + h * 12.0);
    float active = step(thr, h);

    float meltY = max(e.uv.y - amt * h * wave * active, 0.0);
    float3 col  = Fetch(saturate(float2((colId + 0.5) / cols, meltY))).rgb;
    float3 outRgb = lerp(e.color.rgb, col, active);

    return float4(lerp(e.color.rgb, outRgb, mixAmt), e.color.a);
}
