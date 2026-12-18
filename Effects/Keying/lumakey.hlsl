// Luma Key / Unmult: knocks out black or white backgrounds with optical Unmult color recovery.
// sparky:pointwise
// sparky:cuts
//
// values  : x Threshold (%)  y Softness (%)  z Unmult Color (0/1)  w Key White (0/1)
// values2 : x Invert (0/1)

float4 Effect(EffectInput e)
{
    float th   = saturate(e.values.x / 100.0);
    float soft = saturate(e.values.y / 100.0) * 0.5;
    bool  unmult   = e.values.z > 0.5;
    bool  keyWhite = e.values.w > 0.5;
    bool  invert   = e.values2.x > 0.5;

    float3 rgb = e.color.rgb;
    float  val = keyWhite ? (1.0 - SpLuma(rgb)) : (unmult ? max(rgb.r, max(rgb.g, rgb.b)) : SpLuma(rgb));

    float lo = th - soft * 0.5;
    float hi = th + max(soft, 0.002);
    float m  = smoothstep(lo, hi, val);
    if (invert)
        m = 1.0 - m;

    if (unmult && !keyWhite && !invert)
        rgb = saturate(rgb / max(m, 0.001));

    return float4(rgb, e.color.a * m);
}
