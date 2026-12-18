// Tilt-Shift: rotatable linear miniature DOF blur + saturation/contrast pop.
// sparky:frame
//
// values  : x Blur Amount (%)  y Focus Position (%)  z Focus Band (%)  w Angle (deg)
// values2 : x Falloff (%)  y Saturation Pop (%)  z Contrast Pop (%)

float4 Effect(EffectInput e)
{
    float blurAmt = saturate(e.values.x / 100.0);
    float focusY  = saturate(e.values.y / 100.0);
    float band    = saturate(e.values.z / 100.0) * 0.5;
    float ang     = radians(e.values.w);
    float falloff = max(saturate(e.values2.x / 100.0) * 0.65, 0.02);
    float satPop  = saturate(e.values2.y / 100.0);
    float conPop  = saturate(e.values2.z / 100.0);

    float2 nrm = float2(-sin(ang), cos(ang));
    float2 p   = e.uv - float2(0.5, focusY);
    float  d   = abs(dot(p, nrm));
    float  coc = smoothstep(band, band + falloff, d) * blurAmt;

    float3 col = e.color.rgb;
    if (coc > 0.005)
    {
        float2 rad = float2(1.0 / max(e.aspect, 0.1), 1.0) * (coc * 0.022);
        static const float2 taps[16] = {
            float2( 1.000,  0.000), float2( 0.707,  0.707), float2( 0.000,  1.000), float2(-0.707,  0.707),
            float2(-1.000,  0.000), float2(-0.707, -0.707), float2( 0.000, -1.000), float2( 0.707, -0.707),
            float2( 0.500,  0.200), float2(-0.200,  0.500), float2(-0.500, -0.200), float2( 0.200, -0.500),
            float2( 0.350, -0.350), float2( 0.350,  0.350), float2(-0.350,  0.350), float2(-0.350, -0.350)
        };
        float3 acc = col;
        [unroll] for (int i = 0; i < 16; i++)
        {
            acc += Fetch(saturate(e.uv + taps[i] * rad)).rgb;
        }
        col = acc / 17.0;
    }

    float l = SpLuma(col);
    col = lerp(l.xxx, col, 1.0 + satPop * 0.75);
    col = saturate((col - 0.5) * (1.0 + conPop * 0.45) + 0.5);

    return float4(col, e.color.a);
}
