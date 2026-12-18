// Scatter: quantized grain particle dispersion (Omnidirectional, Horizontal, Vertical, Radial Out).
// sparky:frame
//
// values  : x Amount (%)  y Grain Size (px)  z Direction (0..3)  w Fade Out (%)
// values2 : x Animate (%)  y Seed

float4 Effect(EffectInput e)
{
    float amt = saturate(e.values.x / 100.0);
    if (amt < 0.002)
        return e.color;

    float grainPx = clamp(e.values.y, 1.0, 24.0);
    int   dirMode = (int)(e.values.z + 0.5);
    float fadeOut = saturate(e.values.w / 100.0);
    float anim    = max(e.values2.x / 100.0, 0.0);
    float seed    = e.values2.y * 0.73 + floor(e.time * 24.0 * anim) * 1.31;

    float2 grid   = float2(1280.0, 1280.0 / max(e.aspect, 0.25)) / grainPx;
    float2 cellId = floor(e.uv * grid);
    float2 rnd    = SpHash22(cellId + seed);

    float2 disp;
    if (dirMode == 1) // Horizontal
        disp = float2((rnd.x - 0.5) * 2.0, 0.0);
    else if (dirMode == 2) // Vertical
        disp = float2(0.0, (rnd.y - 0.5) * 2.0);
    else if (dirMode == 3) // Radial Out
    {
        float2 p = e.uv - 0.5;
        float  r = length(p);
        float2 rDir = r > 1e-4 ? p / r : (rnd - 0.5);
        disp = rDir * (0.4 + rnd.x * 0.9);
    }
    else // Omnidirectional
        disp = (rnd - 0.5) * 2.0;

    float2 suv = e.uv + float2(disp.x / max(e.aspect, 0.1), disp.y) * (amt * 0.14);
    if (suv.x < 0.0 || suv.x > 1.0 || suv.y < 0.0 || suv.y > 1.0)
        return float4(0.0, 0.0, 0.0, 0.0);

    float4 col = Fetch(suv);
    float  keep = (rnd.x > amt * fadeOut * 0.85) ? 1.0 : 0.0;
    return float4(col.rgb, col.a * lerp(1.0, keep, fadeOut));
}
