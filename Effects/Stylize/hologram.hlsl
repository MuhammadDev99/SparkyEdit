// Sci-Fi Hologram: scanlines, edge-boosted glow, glitch slices, and flicker.
// values : xyzw Color
// values2: x Scanlines (%)   y Edge Glow (%)   z Glitch (%)   w Speed (%)
// values3: x Flicker (%)     y Opacity (%)     z Chroma Split (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float scanAmt  = saturate(e.values2.x / 100.0);
    float edgeAmt  = e.values2.y / 100.0;
    float glitch   = saturate(e.values2.z / 100.0);
    float spd      = e.values2.w / 100.0;
    float flicker  = saturate(e.values3.x / 100.0);
    float opacity  = saturate(e.values3.y / 100.0);
    float chroma   = saturate(e.values3.z / 100.0) * 0.008;

    float t = e.time * spd;

    // Periodic horizontal glitch slice offset
    float band = floor(e.uv.y * 42.0);
    float gt   = floor(t * 14.0);
    float gRnd = SpHash12(float2(band, gt));
    float burst = step(0.84, SpHash11(gt * 1.37));
    float xOff = (gRnd - 0.5) * 0.05 * glitch * burst * step(0.7, gRnd);

    float2 uv = saturate(float2(e.uv.x + xOff, e.uv.y));
    float2 px = float2(1.0 / (1280.0 * max(e.aspect, 0.1)), 1.0 / 720.0) * 2.0;

    float r = SpLuma(Fetch(saturate(uv + float2(chroma, 0.0))).rgb);
    float g = SpLuma(Fetch(uv).rgb);
    float b = SpLuma(Fetch(saturate(uv - float2(chroma, 0.0))).rgb);
    float luma = (r + g + b) / 3.0;

    // Sobel-style edge highlight
    float lx = SpLuma(Fetch(saturate(uv + float2(px.x, 0.0))).rgb) - SpLuma(Fetch(saturate(uv - float2(px.x, 0.0))).rgb);
    float ly = SpLuma(Fetch(saturate(uv + float2(0.0, px.y))).rgb) - SpLuma(Fetch(saturate(uv - float2(0.0, px.y))).rgb);
    float edge = saturate(length(float2(lx, ly)) * 3.5);

    // Scrolling scanlines + wide sweeping beam
    float scan = 0.5 + 0.5 * sin(uv.y * 280.0 - t * 8.0);
    float scanMul = lerp(1.0, 0.45 + 0.55 * scan, scanAmt);
    float beam = exp(-abs(frac(uv.y - t * 0.35) - 0.5) * 14.0) * 0.35;

    float flk = 1.0 - flicker * 0.3 * SpHash11(floor(t * 24.0));

    float3 holo = e.values.rgb * (luma * 1.15 + edge * edgeAmt * 0.8 + beam) * scanMul * flk;
    holo += float3(r - b, 0.0, b - r) * 0.35 * step(0.001, chroma);

    float alpha = e.color.a * opacity * saturate(0.35 + luma * 0.65 + edge * 0.5) * scanMul;
    return float4(saturate(holo), alpha);
}
