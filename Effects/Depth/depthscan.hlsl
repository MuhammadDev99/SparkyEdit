// Depth LiDAR Scan: glowing 3D pulse wave and topographical contours through scene depth.
// sparky:depth
// sparky:pointwise
//
// values : xyzw Scan Color
// values2: x Scan Depth (%)   y Speed (%)   z Pulse Width (%)   w Contour Lines
// values3: x Line Glow (%)    y Trail Fade (%)   z Darken Scene (%)   w Grid Overlay (%)

float4 Effect(EffectInput e)
{
    if (HasDepth() < 0.5)
        return e.color;

    float d = FetchDepth(e.uv);
    float speed = e.values2.y / 100.0;
    float scanPos = frac(e.values2.x / 100.0 + e.time * speed * 0.45);
    float width = max(e.values2.z / 100.0, 0.02);

    // Distance behind and around the sweeping wave
    float delta = scanPos - d;
    if (delta < -0.5) delta += 1.0;
    if (delta >  0.5) delta -= 1.0;

    float wave = exp(-abs(delta) / (width * 0.45));
    float trailAmt = saturate(e.values3.y / 100.0);
    float trail = (delta > 0.0) ? exp(-delta / max(width * (0.6 + trailAmt * 2.5), 0.05)) * trailAmt : 0.0;
    float energy = saturate(max(wave, trail * 0.75));

    // Topographical contour rings
    float contourCount = e.values2.w;
    float contours = 0.0;
    if (contourCount > 0.5)
    {
        float f = abs(frac(d * contourCount) - 0.5);
        float fw = max(fwidth(d * contourCount), 0.04);
        contours = 1.0 - smoothstep(0.03, 0.03 + fw * 1.4, f);
    }

    // Subtle spatial screen grid modulated by depth
    float gridAmt = saturate(e.values3.w / 100.0);
    float2 gp = SpCentered(e.uv, e.aspect) * 28.0;
    float2 gf = abs(frac(gp) - 0.5);
    float grid = (1.0 - smoothstep(0.02, 0.06, min(gf.x, gf.y))) * gridAmt;

    float darken = saturate(e.values3.z / 100.0);
    float3 base = e.color.rgb * lerp(1.0, 0.25 + 0.75 * energy, darken);

    float glow = e.values3.x / 100.0;
    float3 scanCol = e.values.rgb;
    float3 hotCol  = lerp(scanCol, float3(1.0, 1.0, 1.0), 0.45 * wave);

    float3 addLight = hotCol * (wave * 0.85 + contours * energy * 1.15 + grid * energy * 0.55) * glow;
    float3 rgb = saturate(base + addLight * e.color.a);
    return float4(rgb, e.color.a);
}
