// Directional Blur: 24-tap jittered linear-light premultiplied blur along an angle, with spill-out padding.
// sparky:pad
//
// values : x Amount (% width)  y Angle (deg)  z Bias (%)  w Repeat Edges (0/1)

float4 Effect(EffectInput e)
{
    float amt = max(e.values.x / 100.0, 0.0);
    if (amt < 0.0001)
        return e.color;

    bool room      = e.values2.w > 0.0 || e.values3.x > 0.0;
    bool clampEdge = e.values.w > 0.5;
    bool self      = e.uv.x >= 0.0 && e.uv.x <= 1.0 && e.uv.y >= 0.0 && e.uv.y <= 1.0;
    if (room && clampEdge && !self)
        return e.color;

    float  rad    = radians(e.values.y);
    float2 dir    = float2(cos(rad), sin(rad) * e.aspect) * amt;
    float  bias   = clamp(e.values.z / 100.0, -1.0, 1.0);
    float  jitter = SpIgn(SpUvToPixel(e.uv, e.aspect, 1080.0)) - 0.5;

    float4 sum = 0.0;
    float  wsum = 0.0;
    const int TAPS = 24;
    [unroll]
    for (int i = 0; i < TAPS; i++)
    {
        float t  = (((float)i + 0.5 + jitter) / (float)TAPS) * 2.0 - 1.0 + bias;
        float w  = 1.0 - 0.35 * abs(t - bias);
        float2 q = e.uv + dir * t;
        bool  on = q.x >= 0.0 && q.x <= 1.0 && q.y >= 0.0 && q.y <= 1.0;
        float4 s = Fetch(saturate(q));
        float use = (clampEdge || on) ? 1.0 : 0.0;
        sum  += float4(SpSrgbToLinear(max(s.rgb, 0.0)) * s.a, s.a) * (w * use);
        wsum += w;
    }

    sum /= max(wsum, 0.0001);
    return sum.a > 0.0001 ? float4(SpLinearToSrgb(sum.rgb / sum.a), sum.a) : float4(0.0, 0.0, 0.0, 0.0);
}
