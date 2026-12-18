// Tritone & Colorama: 3-color luminance ramp in linear light with optional animated hue cycling.
// sparky:pointwise
//
// values  : rgba Shadows
// values2 : rgba Midtones
// values3 : rgba Highlights
// values4 : x Cycle Speed (%)  y Blend (%)

float4 Effect(EffectInput e)
{
    float blend = saturate(e.values4.y / 100.0);
    if (blend < 0.001)
        return e.color;

    float  l   = SpLuma(e.color.rgb);
    float3 sL  = SpSrgbToLinear(max(e.values.rgb, 0.0));
    float3 mL  = SpSrgbToLinear(max(e.values2.rgb, 0.0));
    float3 hL  = SpSrgbToLinear(max(e.values3.rgb, 0.0));

    float3 ramp = l < 0.5
        ? lerp(sL, mL, smoothstep(0.0, 0.5, l))
        : lerp(mL, hL, smoothstep(0.5, 1.0, l));

    float spd = max(e.values4.x / 100.0, 0.0);
    if (spd > 0.001)
        ramp = SpHueRotate(ramp, e.time * spd * 3.14159265);

    float3 mapped = SpLinearToSrgb(max(ramp, 0.0));
    float3 rgb = SpDither8(lerp(e.color.rgb, mapped, blend), SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
