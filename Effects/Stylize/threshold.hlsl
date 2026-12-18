// Threshold (Manga Ink): crisp 1-bit or duotone ink cut with optional paper grain.
// sparky:pointwise
//
// values  : x Threshold (%)  y Softness (%)  z Grain (%)  w Invert (0/1)
// values2 : rgba Dark Color
// values3 : rgba Light Color

float4 Effect(EffectInput e)
{
    float th    = saturate(e.values.x / 100.0);
    float soft  = saturate(e.values.y / 100.0) * 0.35 + 0.002;
    float grain = saturate(e.values.z / 100.0) * 0.25;
    bool  inv   = e.values.w > 0.5;

    float l = SpLuma(e.color.rgb);
    if (grain > 0.001)
        l += (SpIgn(SpUvToPixel(e.uv, e.aspect, 1080.0)) - 0.5) * grain;

    float m = smoothstep(th - soft, th + soft, l);
    if (inv)
        m = 1.0 - m;

    float3 rgb = lerp(e.values2.rgb, e.values3.rgb, m);
    return float4(rgb, e.color.a);
}
