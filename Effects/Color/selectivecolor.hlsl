// Selective Color (HSL): isolate a hue range to shift/grade it or desaturate the rest of the frame.
// sparky:pointwise
//
// values  : x Target Hue (deg)  y Hue Width (deg)  z Min Saturation (%)  w Softness (%)
// values2 : x Hue Shift (deg)   y Saturation (%)   z Lightness (%)       w Desaturate Outside (%)
// values3 : x Show Matte (0/1)

float4 Effect(EffectInput e)
{
    float3 hsv     = SpRgbToHsv(e.color.rgb);
    float  targetH = frac(e.values.x / 360.0);
    float  halfW   = clamp(e.values.y / 360.0, 0.01, 0.5) * 0.5;
    float  minSat  = saturate(e.values.z / 100.0);
    float  soft    = saturate(e.values.w / 100.0) * 0.25 + 0.01;

    float dh = abs(hsv.x - targetH);
    dh = min(dh, 1.0 - dh);

    float hMask = 1.0 - smoothstep(halfW * (1.0 - soft * 0.5), halfW + soft * 0.35, dh);
    float sMask = smoothstep(max(0.0, minSat - soft * 0.4), minSat + 0.05, hsv.y);
    float mask  = saturate(hMask * sMask);

    if (e.values3.x > 0.5)
        return float4(mask.xxx, e.color.a);

    float3 shiftedHsv = hsv;
    shiftedHsv.x = frac(hsv.x + e.values2.x / 360.0);
    shiftedHsv.y = saturate(hsv.y * (1.0 + e.values2.y / 100.0));
    shiftedHsv.z = saturate(hsv.z * (1.0 + e.values2.z / 100.0));
    float3 graded = SpHsvToRgb(shiftedHsv);

    float3 outside = SpSaturation(e.color.rgb, 1.0 - saturate(e.values2.w / 100.0));
    float3 rgb     = lerp(outside, graded, mask);
    return float4(rgb, e.color.a);
}
