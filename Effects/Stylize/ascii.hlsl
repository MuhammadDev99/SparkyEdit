// ASCII / Matrix: procedural 5x5 bitmap glyph mosaic (Color ASCII, Matrix Rain, Mono Terminal).
// sparky:frame
//
// values  : rgba Tint
// values2 : x Mode (0=Color ASCII, 1=Matrix Rain, 2=Mono)  y Cell Size (px)  z Contrast (%)  w Rain Speed (%)
// values3 : x Background (%)  y Mix (%)

float GlyphMask5x5(int level, float2 cellUv)
{
    int x = clamp((int)floor(cellUv.x * 5.0), 0, 4);
    int y = clamp((int)floor(cellUv.y * 5.0), 0, 4);

    if (level <= 0) return 0.0; // space
    if (level == 1) return (x == 2 && y == 3) ? 1.0 : 0.0; // .
    if (level == 2) return (x == 2 && (y == 1 || y == 3)) ? 1.0 : 0.0; // :
    if (level == 3) return (y == 2 && x >= 1 && x <= 3) ? 1.0 : 0.0; // -
    if (level == 4) return ((x == 2 && y >= 1 && y <= 3) || (y == 2 && x >= 1 && x <= 3)) ? 1.0 : 0.0; // +
    if (level == 5) // *
        return ((x == 2 || y == 2 || x == y || x + y == 4) && x >= 1 && x <= 3 && y >= 1 && y <= 3) ? 1.0 : 0.0;
    if (level == 6) // #
        return (x == 1 || x == 3 || y == 1 || y == 3) ? 1.0 : 0.0;
    // @ (dense block with center cutout)
    return (x >= 0 && x <= 4 && y >= 0 && y <= 4 && !(x == 2 && y == 2)) ? 1.0 : 0.0;
}

float4 Effect(EffectInput e)
{
    float mixA = saturate(e.values3.y / 100.0);
    if (mixA < 0.002)
        return e.color;

    int   mode     = (int)(e.values2.x + 0.5);
    float cellPx   = clamp(e.values2.y, 6.0, 36.0);
    float contrast = max(e.values2.z / 100.0, 0.2);
    float rainSpd  = max(e.values2.w / 100.0, 0.0);
    float bgAmt    = saturate(e.values3.x / 100.0);

    float2 grid   = float2(1280.0, 1280.0 / max(e.aspect, 0.25)) / cellPx;
    float2 cellId = floor(e.uv * grid);
    float2 cellUv = frac(e.uv * grid);
    float2 ctrUv  = saturate((cellId + 0.5) / grid);

    float4 samp = Fetch(ctrUv);
    float  luma = saturate((SpLuma(samp.rgb) - 0.5) * contrast + 0.5);

    int    lvl   = clamp((int)floor(luma * 7.99), 0, 7);
    float  glyph = GlyphMask5x5(lvl, cellUv);

    float3 fgCol;
    if (mode == 0) // Color ASCII
    {
        fgCol = samp.rgb * (0.4 + 0.9 * luma);
    }
    else if (mode == 1) // Matrix Rain
    {
        float colSpd = 0.6 + SpHash11(cellId.x * 13.37) * 1.4;
        float colOff = SpHash11(cellId.x * 7.19) * 20.0;
        float rain   = frac(e.uv.y * 1.6 - e.time * rainSpd * colSpd * 0.45 + colOff);
        float head   = smoothstep(0.08, 0.0, rain);
        float trail  = smoothstep(0.85, 0.02, rain);
        float flick  = SpHash12(cellId + floor(e.time * 12.0));
        int   mLvl   = clamp((int)floor((luma * 0.65 + trail * 0.35 + flick * 0.15) * 7.99), 1, 7);
        glyph = GlyphMask5x5(mLvl, cellUv);
        fgCol = lerp(e.values.rgb * (0.35 + 0.9 * luma) * (0.3 + 0.9 * trail), float3(0.88, 1.0, 0.92), head);
    }
    else // Mono Terminal
    {
        fgCol = e.values.rgb * (0.3 + 0.9 * luma);
    }

    float3 bgCol = samp.rgb * (bgAmt * 0.35);
    float3 asciiRgb = lerp(bgCol, fgCol, glyph);

    return float4(lerp(e.color.rgb, saturate(asciiRgb), mixA), e.color.a);
}
