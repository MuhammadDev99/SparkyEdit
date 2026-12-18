// Thermal / FLIR Vision: false-color infrared palettes.
// values : x Palette (0..3)   y Contrast (%)   z Heat Shift (%)   w Noise (%)
// values2: x Mix (%)
// sparky:pointwise

float4 Effect(EffectInput e)
{
    int   pal   = clamp((int)(e.values.x + 0.5), 0, 3);
    float contr = e.values.y / 100.0;
    float shift = e.values.z / 100.0;
    float noise = saturate(e.values.w / 100.0) * 0.08;
    float mixA  = saturate(e.values2.x / 100.0);

    float heat = dot(e.color.rgb, float3(0.42, 0.44, 0.14));
    heat = saturate((heat - 0.5) * contr + 0.5 + shift);
    float n = (SpIgn(SpUvToPixel(e.uv, e.aspect, 1080.0) + float2(e.time * 37.0, e.time * 19.0)) - 0.5) * noise;
    heat = saturate(heat + n);

    float3 col = float3(0.0, 0.0, 0.0);
    if (pal == 0)
    {
        // Ironbow
        float3 c0 = float3(0.04, 0.02, 0.16);
        float3 c1 = float3(0.48, 0.05, 0.52);
        float3 c2 = float3(0.95, 0.32, 0.08);
        float3 c3 = float3(1.00, 0.92, 0.45);
        col = (heat < 0.33) ? lerp(c0, c1, heat / 0.33) : (heat < 0.66) ? lerp(c1, c2, (heat - 0.33) / 0.33) : lerp(c2, c3, (heat - 0.66) / 0.34);
    }
    else if (pal == 1)
    {
        // Predator
        float3 c0 = float3(0.02, 0.08, 0.55);
        float3 c1 = float3(0.05, 0.78, 0.65);
        float3 c2 = float3(0.95, 0.92, 0.12);
        float3 c3 = float3(1.00, 0.12, 0.08);
        col = (heat < 0.35) ? lerp(c0, c1, heat / 0.35) : (heat < 0.7) ? lerp(c1, c2, (heat - 0.35) / 0.35) : lerp(c2, c3, (heat - 0.7) / 0.3);
    }
    else if (pal == 2)
    {
        // White Hot
        col = heat.xxx;
    }
    else
    {
        // Arctic
        float3 c0 = float3(0.02, 0.05, 0.12);
        float3 c1 = float3(0.10, 0.52, 0.85);
        float3 c2 = float3(0.92, 0.98, 1.00);
        col = (heat < 0.5) ? lerp(c0, c1, heat * 2.0) : lerp(c1, c2, (heat - 0.5) * 2.0);
    }

    return float4(lerp(e.color.rgb, col, mixA), e.color.a);
}
