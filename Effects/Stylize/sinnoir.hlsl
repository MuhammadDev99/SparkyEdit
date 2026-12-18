// Sin City Accent Noir: crushed B&W noir preserving one vibrant accent hue.
// values : x Accent Hue (deg)   y Hue Width (deg)   z Contrast (%)   w Accent Boost (%)
// values2: x Grain (%)          y Mix (%)
// sparky:frame
// sparky:pointwise

float4 Effect(EffectInput e)
{
    float targetH = e.values.x / 360.0;
    float widthH  = max(e.values.y / 360.0, 0.01);
    float contr   = e.values.z / 100.0;
    float boost   = e.values.w / 100.0;
    float grain   = saturate(e.values2.x / 100.0);
    float mixAmt  = saturate(e.values2.y / 100.0);

    float3 src = e.color.rgb;
    float3 hsv = SpRgbToHsv(src);

    float dh = abs(hsv.x - targetH);
    dh = min(dh, 1.0 - dh);
    float accentMask = (1.0 - smoothstep(widthH * 0.4, widthH, dh)) * smoothstep(0.18, 0.42, hsv.y);

    float luma = saturate((SpLuma(src) - 0.45) * contr + 0.45);
    float g    = (SpIgn(SpUvToPixel(e.uv, e.aspect, 1080.0)) - 0.5) * 0.08 * grain;
    float3 noir = saturate(luma + g).xxx;
    float3 accentCol = SpSaturation(src, boost);

    float3 outRgb = lerp(noir, accentCol, accentMask);
    return float4(lerp(src, outRgb, mixAmt), e.color.a);
}
