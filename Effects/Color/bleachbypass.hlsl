// Cinema Bleach Bypass: silver-retention lab process in linear light.
// values : x Intensity (%)   y Contrast (%)   z Desaturate (%)   w Shadow Crush (%)
// values2: x Highlight Metal (%)   y Cool Cast (%)
// sparky:pointwise
// sparky:linear

float4 Effect(EffectInput e)
{
    float inten = saturate(e.values.x / 100.0);
    float contr = e.values.y / 100.0;
    float desat = saturate(e.values.z / 100.0);
    float crush = saturate(e.values.w / 100.0);
    float metal = saturate(e.values2.x / 100.0);
    float cool  = e.values2.y / 100.0;

    float3 lin = SpSrgbToLinear(max(e.color.rgb, 0.0));
    float  lum = SpLuma(lin);
    float3 des = SpSaturation(lin, 1.0 - desat);

    // Overlay silver-halide luminance onto desaturated color
    float3 silver = lum.xxx;
    float3 bypassed = lerp(
        2.0 * des * silver,
        1.0 - 2.0 * (1.0 - saturate(des)) * (1.0 - saturate(silver)),
        step(0.18, lum)
    );
    bypassed = max(SpContrast(bypassed, contr, 0.18), 0.0);
    bypassed = max(bypassed - crush * 0.04 * (1.0 - smoothstep(0.0, 0.2, lum)), 0.0);
    bypassed = lerp(bypassed, bypassed + silver * metal * 0.25, smoothstep(0.3, 0.9, lum));

    bypassed.b *= 1.0 + cool * 0.18;
    bypassed.r *= 1.0 - cool * 0.14;

    float3 outLin = lerp(lin, bypassed, inten);
    outLin = SpTonemapAgx(max(outLin, 0.0) * 1.12);

    float3 rgb = SpLinearToSrgb(saturate(outLin));
    rgb = SpDither8(rgb, SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
