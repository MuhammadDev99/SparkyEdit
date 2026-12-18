// sparky:linear
// Pointwise primary color grade: fuses into the existing pass without extra render targets.
float4 Effect(EffectInput e)
{
    float4 c = e.color;
    float3 rgb = c.rgb;

    // e.values = floats 0..3, values2 = 4..7, values3 = 8..11, in the order colorgrade.speffect declares them.
    float exposure = e.values.x;
    float contrast = e.values.y * 0.01;
    float highlights = e.values.z * 0.01;
    float shadows = e.values.w * 0.01;
    float temp = e.values2.x * 0.003;
    float tint = e.values2.y * 0.003;
    float sat = e.values2.z * 0.01;
    float lift = e.values2.w * 0.005;
    float gammaVal = max(0.25, e.values3.x * 0.01);
    float gain = e.values3.y * 0.01;

    // Exposure + White Balance
    rgb *= exp2(exposure);
    rgb.r += temp;
    rgb.b -= temp;
    rgb.g += tint;

    // Lift / Gamma / Gain
    rgb = max(0.0, rgb * gain + lift);
    rgb = pow(rgb, 1.0 / gammaVal);

    // Highlights & Shadows
    float luma = dot(rgb, float3(0.2126, 0.7152, 0.0722));
    float hiMask = smoothstep(0.45, 1.0, luma);
    float shMask = 1.0 - smoothstep(0.0, 0.55, luma);
    rgb += rgb * (highlights * hiMask * 0.5 + shadows * shMask * 0.5);

    // Contrast around 0.5 pivot & Saturation
    rgb = (rgb - 0.5) * contrast + 0.5;
    float luma2 = dot(rgb, float3(0.2126, 0.7152, 0.0722));
    rgb = lerp(float3(luma2, luma2, luma2), rgb, sat);

    return float4(saturate(rgb), c.a);
}
