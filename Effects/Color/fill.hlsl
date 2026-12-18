// Fill: solid or 2-color directional gradient override preserving alpha.
// sparky:frame
//
// values  : rgba Color
// values2 : rgba Color 2
// values3 : x Gradient (%)  y Angle (deg)  z Opacity (%)

float4 Effect(EffectInput e)
{
    float op = saturate(e.values3.z / 100.0);
    if (op < 0.002)
        return e.color;

    float gradAmt = saturate(e.values3.x / 100.0);
    float ang     = radians(e.values3.y);
    float2 dir    = float2(cos(ang), sin(ang));
    float  t      = saturate(dot(e.uv - 0.5, dir) + 0.5);

    float3 fillRgb = lerp(e.values.rgb, lerp(e.values.rgb, e.values2.rgb, t), gradAmt);
    float3 outRgb  = lerp(e.color.rgb, fillRgb, op);
    return float4(outRgb, e.color.a);
}
