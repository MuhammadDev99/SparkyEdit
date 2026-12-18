// 3D Anaglyph Stereoscopic: Red/Cyan, Green/Magenta, or Amber/Blue channel offset.
// values : x Mode (0..2)   y Separation (%)   z Vertical Shift (%)   w Desaturate (%)
// values2: x Contrast (%)  y Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    int   mode   = clamp((int)(e.values.x + 0.5), 0, 2);
    float sep    = e.values.y / 100.0;
    float vShift = e.values.z / 100.0;
    float desat  = saturate(e.values.w / 100.0);
    float contr  = e.values2.x / 100.0;
    float mixAmt = saturate(e.values2.y / 100.0);

    float2 off = float2(sep * 0.5, vShift * 0.5);
    float3 leftC  = Fetch(saturate(e.uv - off)).rgb;
    float3 rightC = Fetch(saturate(e.uv + off)).rgb;

    leftC  = saturate((SpSaturation(leftC,  1.0 - desat) - 0.5) * contr + 0.5);
    rightC = saturate((SpSaturation(rightC, 1.0 - desat) - 0.5) * contr + 0.5);

    float3 outRgb = float3(0.0, 0.0, 0.0);
    if (mode == 0)
        outRgb = float3(leftC.r, rightC.g, rightC.b);
    else if (mode == 1)
        outRgb = float3(rightC.r, leftC.g, rightC.b);
    else
        outRgb = float3(leftC.r, leftC.g * 0.9 + rightC.g * 0.1, rightC.b);

    return float4(lerp(e.color.rgb, outRgb, mixAmt), e.color.a);
}
