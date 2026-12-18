// Cross-Process Film: E-6-in-C-41 cyan shadows, golden highlights, and S-curve contrast.
// values : x Intensity (%)   y Contrast (%)   z Cyan Shadows (%)   w Yellow Highlights (%)
// values2: x Magenta Mids (%)   y Saturation (%)
// sparky:pointwise
// sparky:linear

float4 Effect(EffectInput e)
{
    float intensity = saturate(e.values.x / 100.0);
    float contr     = e.values.y / 100.0;
    float cyanSh    = saturate(e.values.z / 100.0);
    float yelHi     = saturate(e.values.w / 100.0);
    float magMid    = saturate(e.values2.x / 100.0);
    float sat       = e.values2.y / 100.0;

    float3 lin = SpSrgbToLinear(max(e.color.rgb, 0.0));
    float  lum = SpLuma(lin);

    float shMask  = 1.0 - smoothstep(0.0, 0.35, lum);
    float hiMask  = smoothstep(0.25, 0.90, lum);
    float midMask = saturate(4.0 * lum * (1.0 - lum));

    float3 cp = SpContrast(lin, contr, 0.18);
    cp = max(cp, 0.0);

    // Shadow cyan-green lift
    cp += float3(0.0, 0.035, 0.045) * cyanSh * shMask;
    // Highlight warm golden lift
    cp *= lerp(float3(1.0, 1.0, 1.0), float3(1.18, 1.08, 0.78), yelHi * hiMask);
    // Midtone magenta push
    cp *= lerp(float3(1.0, 1.0, 1.0), float3(1.08, 0.92, 1.06), magMid * midMask);

    cp = SpSaturation(cp, sat);
    float3 outLin = lerp(lin, cp, intensity);
    outLin = SpTonemapAgx(max(outLin, 0.0) * 1.12);

    float3 rgb = SpLinearToSrgb(saturate(outLin));
    rgb = SpDither8(rgb, SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
