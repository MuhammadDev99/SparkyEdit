// Woodcut Engraving: carved linocut variable-width wavy lines.
// values : xyzw Ink Color
// values2: xyzw Paper Color
// values3: x Line Count   y Angle (deg)   z Wave (%)   w Contrast (%)
// values4: x Paper Grain (%)   y Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float lines  = max(e.values3.x, 8.0);
    float ang    = radians(e.values3.y);
    float wave   = saturate(e.values3.z / 100.0);
    float contr  = e.values3.w / 100.0;
    float grain  = saturate(e.values4.x / 100.0);
    float mixAmt = saturate(e.values4.y / 100.0);

    float2 p = SpRotate(SpCentered(e.uv, e.aspect), ang);
    float  wobble = (SpPerlin(p * 12.0) - 0.5) * 0.03 * wave;
    float  stripe = abs(frac((p.y + wobble) * lines) - 0.5) * 2.0;

    float  luma = saturate((SpLuma(e.color.rgb) - 0.5) * contr + 0.5);
    float  inkMask = 1.0 - smoothstep(luma - 0.08, luma + 0.08, stripe);

    float  paperN = (SpFbm(e.uv * float2(e.aspect, 1.0) * 60.0, 3) - 0.5) * 0.1 * grain;
    float3 paper  = saturate(e.values2.rgb + paperN);
    float3 print  = lerp(paper, e.values.rgb, inkMask);

    return float4(lerp(e.color.rgb, print, mixAmt), e.color.a);
}
