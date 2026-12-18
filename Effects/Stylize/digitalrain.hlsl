// Binary Code Cascade: crisp falling 0/1 streams modulated by luma.
// sparky:frame
float4 Effect(EffectInput e)
{
    float cols = max(e.values2.x, 8.0);
    float spd = e.values2.y / 100.0;
    float mixA = saturate(e.values2.z / 100.0);

    float2 grid = float2(cols * max(e.aspect, 0.1), cols);
    float2 cell = floor(e.uv * grid);
    float2 f = frac(e.uv * grid) - 0.5;
    float bit = step(0.5, SpHash12(cell + floor(e.time * 6.0 * spd)));
    float glyph = (bit > 0.5)
        ? (1.0 - smoothstep(0.08, 0.14, abs(f.x))) * step(abs(f.y), 0.35)
        : (1.0 - smoothstep(0.08, 0.14, abs(length(f) - 0.24)));

    float trail = frac(e.uv.y * 0.4 - e.time * spd * 0.35 + SpHash11(cell.x) * 4.0);
    float3 code = e.values.rgb * glyph * pow(trail, 2.0) * (0.35 + SpLuma(e.color.rgb) * 1.2);
    return float4(lerp(e.color.rgb, saturate(e.color.rgb * 0.35 + code), mixA), e.color.a);
}
