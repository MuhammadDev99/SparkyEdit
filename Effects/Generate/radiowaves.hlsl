// Radio Waves: expanding concentric circles or N-sided polygons with spin and glow.
// sparky:frame
//
// values  : rgba Color
// values2 : x Sides (0=Circle, 3..8=Polygon)  y Frequency  z Thickness (%)  w Speed (%)
// values3 : xy Centre (uv)  z Spin (deg/sec)

float4 Effect(EffectInput e)
{
    int    sides = (int)(e.values2.x + 0.5);
    float  freq  = max(e.values2.y, 0.5);
    float  thick = clamp(e.values2.z / 100.0, 0.02, 0.95) * 0.45;
    float  spd   = e.values2.w / 100.0;
    float2 ctr   = e.values3.xy;
    float  spin  = radians(e.values3.z) * e.time;

    float2 p = (e.uv - ctr) * float2(e.aspect, 1.0);
    float  d;
    if (sides >= 3)
    {
        float a   = atan2(p.y, p.x) + spin;
        float sec = 6.2831853 / (float)sides;
        d = cos(floor(0.5 + a / sec) * sec - a) * length(p);
    }
    else
    {
        d = length(p);
    }

    float phase = d * freq - e.time * spd * 1.6;
    float wave  = abs(frac(phase) - 0.5);
    float fade  = smoothstep(0.0, 0.05, d) * (1.0 - smoothstep(0.45, 1.05, d));

    float lineM = smoothstep(thick, thick * 0.2, wave);
    float glowM = exp(-wave / max(thick * 0.9, 0.02)) * 0.45;
    float3 addC = e.values.rgb * (lineM + glowM) * fade;

    return float4(saturate(e.color.rgb + addC), e.color.a);
}
