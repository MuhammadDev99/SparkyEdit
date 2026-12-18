// Retro Console LCD: quantized pixels + LCD grid + classic 4-color palettes.
// values : x Palette (0..3)   y Pixel Size (px)   z Grid Depth (%)   w Contrast (%)
// values2: x Vignette (%)     y Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    int   pal    = clamp((int)(e.values.x + 0.5), 0, 3);
    float pxSize = max(floor(e.values.y + 0.5), 2.0);
    float gridD  = saturate(e.values.z / 100.0);
    float contr  = e.values.w / 100.0;
    float vig    = saturate(e.values2.x / 100.0);
    float mixAmt = saturate(e.values2.y / 100.0);

    float2 res  = float2(1080.0 * max(e.aspect, 0.1), 1080.0) / pxSize;
    float2 cell = floor(e.uv * res);
    float2 f    = frac(e.uv * res);
    float2 qUv  = saturate((cell + 0.5) / res);

    float luma = saturate((SpLuma(Fetch(qUv).rgb) - 0.5) * contr + 0.5);
    float q = clamp(floor(luma * 4.0), 0.0, 3.0);

    float3 c0, c1, c2, c3;
    if (pal == 0) { c0 = float3(0.08, 0.10, 0.08); c1 = float3(0.28, 0.34, 0.28); c2 = float3(0.58, 0.65, 0.55); c3 = float3(0.84, 0.88, 0.78); }
    else if (pal == 1) { c0 = float3(0.11, 0.17, 0.32); c1 = float3(0.49, 0.15, 0.33); c2 = float3(0.98, 0.38, 0.25); c3 = float3(1.00, 0.92, 0.56); }
    else if (pal == 2) { c0 = float3(0.08, 0.06, 0.18); c1 = float3(0.26, 0.22, 0.55); c2 = float3(0.55, 0.52, 0.86); c3 = float3(0.88, 0.92, 1.00); }
    else { c0 = float3(0.08, 0.04, 0.01); c1 = float3(0.36, 0.18, 0.04); c2 = float3(0.75, 0.45, 0.08); c3 = float3(1.00, 0.78, 0.22); }

    float3 col = (q < 0.5) ? c0 : (q < 1.5) ? c1 : (q < 2.5) ? c2 : c3;

    float gap = (1.0 - smoothstep(0.78, 0.96, f.x)) * (1.0 - smoothstep(0.78, 0.96, f.y));
    col *= lerp(1.0, 0.55 + 0.45 * gap, gridD);
    col *= SpVignette(e.uv, e.aspect, vig * 0.65, 0.55);

    return float4(lerp(e.color.rgb, saturate(col), mixAmt), e.color.a);
}
