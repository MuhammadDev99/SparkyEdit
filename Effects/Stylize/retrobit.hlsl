// Retro 1-Bit / Bayer Dither: ordered 4x4 Bayer matrix + classic hardware palettes.
// values : xyzw Dark Color
// values2: xyzw Light Color
// values3: x Palette (0..4)   y Pixel Size (px)   z Dither (%)   w Contrast (%)
// values4: x Mix (%)
// sparky:frame

float Bayer4(int2 p)
{
    int x = p.x & 3;
    int y = p.y & 3;
    int idx = x + y * 4;
    static const float m[16] = {
         0.0/16.0,  8.0/16.0,  2.0/16.0, 10.0/16.0,
        12.0/16.0,  4.0/16.0, 14.0/16.0,  6.0/16.0,
         3.0/16.0, 11.0/16.0,  1.0/16.0,  9.0/16.0,
        15.0/16.0,  7.0/16.0, 13.0/16.0,  5.0/16.0
    };
    return m[idx] - 0.5;
}

float4 Effect(EffectInput e)
{
    int   pal    = clamp((int)(e.values3.x + 0.5), 0, 4);
    float pxSize = max(floor(e.values3.y + 0.5), 1.0);
    float dither = saturate(e.values3.z / 100.0);
    float contr  = e.values3.w / 100.0;
    float mixAmt = saturate(e.values4.x / 100.0);

    float2 res = float2(1080.0 * max(e.aspect, 0.1), 1080.0) / pxSize;
    float2 cell = floor(e.uv * res);
    float2 qUv  = saturate((cell + 0.5) / res);

    float3 src = Fetch(qUv).rgb;
    float  luma = saturate((SpLuma(src) - 0.5) * contr + 0.5);
    float  b = Bayer4((int2)cell) * dither;

    float3 outRgb = float3(0.0, 0.0, 0.0);
    if (pal == 0)
    {
        float bit = step(0.5, luma + b);
        outRgb = lerp(float3(0.04, 0.04, 0.05), float3(0.95, 0.95, 0.92), bit);
    }
    else if (pal == 1)
    {
        // 4-shade Game Boy DMG green
        float q = clamp(floor((luma + b * 0.45) * 4.0), 0.0, 3.0);
        if (q < 0.5)      outRgb = float3(0.06, 0.22, 0.06);
        else if (q < 1.5) outRgb = float3(0.19, 0.38, 0.19);
        else if (q < 2.5) outRgb = float3(0.55, 0.67, 0.06);
        else              outRgb = float3(0.61, 0.74, 0.06);
    }
    else if (pal == 2)
    {
        float bit = step(0.5, luma + b);
        outRgb = lerp(float3(0.05, 0.02, 0.0), float3(1.0, 0.65, 0.08), bit);
    }
    else if (pal == 3)
    {
        // CGA Cyan / Magenta / White / Black
        float q = clamp(floor((luma + b * 0.45) * 4.0), 0.0, 3.0);
        if (q < 0.5)      outRgb = float3(0.0, 0.0, 0.0);
        else if (q < 1.5) outRgb = float3(0.85, 0.22, 0.85);
        else if (q < 2.5) outRgb = float3(0.22, 0.88, 0.92);
        else              outRgb = float3(0.96, 0.96, 0.96);
    }
    else
    {
        float bit = step(0.5, luma + b);
        outRgb = lerp(e.values.rgb, e.values2.rgb, bit);
    }

    return float4(lerp(e.color.rgb, outRgb, mixAmt), e.color.a);
}
