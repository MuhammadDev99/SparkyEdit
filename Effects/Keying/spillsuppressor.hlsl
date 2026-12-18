// Spill Suppressor: luminance-preserving green/blue/magenta despill.
// sparky:pointwise
//
// values  : x Spill Color (0=Green, 1=Blue, 2=Red)  y Amount (%)  z Balance (%)  w Luma Preserve (%)
// values2 : x Desaturate Spill (%)

float4 Effect(EffectInput e)
{
    float amt = max(e.values.y / 100.0, 0.0);
    if (amt < 0.002)
        return e.color;

    int   mode     = (int)(e.values.x + 0.5);
    float bal      = saturate(e.values.z / 100.0);
    float lumaKeep = saturate(e.values.w / 100.0);
    float desat    = saturate(e.values2.x / 100.0);

    float3 rgb = e.color.rgb;
    float  origL = SpLuma(rgb);
    float3 outc = rgb;
    float  spill = 0.0;

    if (mode == 0) // Green Screen
    {
        float limit = lerp(rgb.r, rgb.b, bal);
        spill = max(0.0, rgb.g - limit);
        outc.g = rgb.g - spill * amt;
    }
    else if (mode == 1) // Blue Screen
    {
        float limit = lerp(rgb.r, rgb.g, bal);
        spill = max(0.0, rgb.b - limit);
        outc.b = rgb.b - spill * amt;
    }
    else // Red / Magenta
    {
        float limit = lerp(rgb.g, rgb.b, bal);
        spill = max(0.0, rgb.r - limit);
        outc.r = rgb.r - spill * amt;
    }

    if (spill > 0.001)
    {
        float newL = SpLuma(outc);
        outc += (origL - newL) * lumaKeep;
        float gray = SpLuma(outc);
        float dAmt = saturate(spill * 3.0) * desat;
        outc = lerp(outc, gray.xxx, dAmt);
    }

    return float4(saturate(outc), e.color.a);
}
