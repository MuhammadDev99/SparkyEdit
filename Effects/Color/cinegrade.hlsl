// sparky:linear   <- Fetch() hands out earlier passes unclamped, so HDR light (glow, flashes) reaches this grade and the tonemap rolls it off instead of clipping it
// Cine Grade: a cinematic grade in three steps (SparkyStd). 1) exposure in linear light, 2) contrast, saturation, hue, warmth and tint in OKLab (perceptual: a hue shift keeps the brightness),
// 3) an AgX tonemap that rolls highlights off like film instead of clipping, then dither so dark gradients do not band.
// Pointwise (it only uses e.color): it fuses into the pass in front of it.
// Parameters (see cinegrade.speffect): values.x = Exposure (EV), .y = Contrast %, .z = Saturation %, .w = Hue Shift (degrees), values2.x = Warmth, .y = Tint, .z = Tonemap %.

float4 Effect(EffectInput e)
{
    float ev       = e.values.x;
    float contrast = e.values.y / 100.0;
    float sat      = e.values.z / 100.0;
    float hue      = radians(e.values.w);
    float warmth   = e.values2.x / 100.0;
    float tint     = e.values2.y / 100.0;
    float tone     = saturate(e.values2.z / 100.0);

    float3 lin = SpSrgbToLinear(max(e.color.rgb, 0.0)) * exp2(ev);   // the picture in linear light, exposed

    float3 lab = SpRgbToOklab(lin);
    lab.x = (lab.x - 0.57) * contrast + 0.57;                        // contrast around the lightness of scene grey (0.18 linear)
    lab.yz *= sat;
    float cs = cos(hue);
    float sn = sin(hue);
    lab.yz = float2(cs * lab.y - sn * lab.z, sn * lab.y + cs * lab.z);
    lab.y += tint * 0.04;                                            // green (-) .. magenta (+)
    lab.z += warmth * 0.05;                                          // blue (-) .. orange (+)
    lin = max(SpOklabToRgb(lab), 0.0);

    lin = lerp(saturate(lin), SpTonemapAgx(lin), tone);              // Tonemap 0 % = a hard clip, 100 % = the AgX curve

    float3 outc = SpLinearToSrgb(lin);
    outc = SpDither8(outc, SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(saturate(outc), e.color.a);
}
