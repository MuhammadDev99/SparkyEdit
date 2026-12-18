// Matrix Digital Rain: cascading 5x5 procedural glyph columns over footage.
// values : xyzw Rain Color
// values2: x Columns   y Speed (%)   z Glow (%)   w Video Blend (%)
// values3: x Trail Length (%)   y Mix (%)
// sparky:frame

float MatrixGlyph(float2 f, float seed)
{
    float2 g = floor(f * 5.0);
    if (g.x < 0.5 || g.x > 3.5 || g.y < 0.5 || g.y > 3.5)
    {
        float border = step(0.5, SpHash13(float3(g, seed)));
        return border * 0.45;
    }
    return step(0.42, SpHash13(float3(g, seed)));
}

float4 Effect(EffectInput e)
{
    float cols   = max(floor(e.values2.x + 0.5), 8.0);
    float spd    = e.values2.y / 100.0;
    float glow   = e.values2.z / 100.0;
    float vBlend = saturate(e.values2.w / 100.0);
    float trailL = lerp(1.0, 4.5, 1.0 - saturate(e.values3.x / 100.0));
    float mixAmt = saturate(e.values3.y / 100.0);

    float2 grid = float2(cols, cols / max(e.aspect, 0.1));
    float2 cell = floor(e.uv * grid);
    float2 f    = frac(e.uv * grid);

    float colHash = SpHash11(cell.x * 13.7);
    float colSpd  = (0.6 + 0.8 * colHash) * spd * 6.5;
    float headY   = frac(e.uv.y * 0.35 - e.time * colSpd * 0.05 + colHash * 10.0);
    float tail    = pow(saturate(headY), trailL);
    float isHead  = smoothstep(0.95, 0.995, headY);

    float glyphSeed = floor(e.time * (4.0 + colHash * 8.0) + cell.y * 3.1 + cell.x * 17.0);
    float glyph = MatrixGlyph(f, glyphSeed);

    float luma = SpLuma(e.color.rgb);
    float3 rain = lerp(e.values.rgb, float3(0.88, 1.0, 0.92), isHead) * glyph * tail * glow * (0.35 + 1.15 * luma);
    float3 outRgb = e.color.rgb * vBlend * 0.55 + rain;

    return float4(lerp(e.color.rgb, saturate(outRgb), mixAmt), e.color.a);
}
