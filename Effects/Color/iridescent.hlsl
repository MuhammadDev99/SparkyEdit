// Iridescent Oil Slick: thin-film spectral interference sheen.
// values : x Intensity (%)   y Frequency   z Phase (deg)   w Speed (%)
// values2: x Metallic (%)    y Saturation (%)
// sparky:pointwise
// sparky:linear

float4 Effect(EffectInput e)
{
    float intensity = saturate(e.values.x / 100.0);
    float freq      = e.values.y;
    float phase     = e.values.z / 360.0 + e.time * (e.values.w / 100.0) * 0.25;
    float metallic  = saturate(e.values2.x / 100.0);
    float sat       = e.values2.y / 100.0;

    float3 lin  = SpSrgbToLinear(max(e.color.rgb, 0.0));
    float  luma = SpLuma(lin);

    float  t    = luma * freq + (e.uv.x * 0.35 + e.uv.y * 0.25) * freq * 0.5 + phase;
    float3 film = SpPalette(t, float3(0.55, 0.55, 0.55), float3(0.45, 0.45, 0.45), float3(1.0, 1.0, 1.0), float3(0.0, 0.33, 0.67));
    film = SpSrgbToLinear(saturate(film));

    float3 sheen = lerp(lin * film * 2.2, film * (0.25 + 1.25 * luma), metallic);
    float3 outLin = lerp(lin, sheen, intensity);
    outLin = SpSaturation(outLin, sat);
    outLin = SpTonemapAgx(max(outLin, 0.0) * 1.1);

    float3 rgb = SpLinearToSrgb(saturate(outLin));
    rgb = SpDither8(rgb, SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
