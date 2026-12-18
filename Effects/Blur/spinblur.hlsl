// Radial Spin Blur: jittered linear-light premultiplied rotational blur around Centre.
// sparky:frame
//
// values  : x Angle (deg)  y Samples  zw Centre (uv)
// values2 : x Edge Mode (0=Clamp, 1=Mirror, 2=Transparent)

float4 SpinTap(float2 uv, int edge)
{
    if (edge == 1)
        return Fetch(1.0 - abs(float2(SpMod(uv.x, 2.0), SpMod(uv.y, 2.0)) - 1.0));
    if (edge == 2 && (uv.x < 0.0 || uv.x > 1.0 || uv.y < 0.0 || uv.y > 1.0))
        return float4(0.0, 0.0, 0.0, 0.0);
    return Fetch(saturate(uv));
}

float4 Effect(EffectInput e)
{
    float span = radians(max(e.values.x, 0.0));
    if (span < 0.0005)
        return e.color;

    int    n      = (int)clamp(e.values.y + 0.5, 8.0, 48.0);
    float2 ctr    = e.values.zw;
    int    edge   = (int)(e.values2.x + 0.5);
    float2 p      = (e.uv - ctr) * float2(e.aspect, 1.0);
    float  jitter = SpIgn(SpUvToPixel(e.uv, e.aspect, 1080.0)) - 0.5;

    float4 sum = 0.0;
    [unroll]
    for (int i = 0; i < 48; i++)
    {
        if (i >= n)
            break;
        float  t  = (((float)i + 0.5 + jitter) / (float)n) - 0.5;
        float2 rp = SpRotate(p, t * span);
        float2 q  = rp / float2(e.aspect, 1.0) + ctr;
        float4 s  = SpinTap(q, edge);
        sum += float4(SpSrgbToLinear(max(s.rgb, 0.0)) * s.a, s.a);
    }

    sum /= (float)n;
    return sum.a > 0.0001 ? float4(SpLinearToSrgb(sum.rgb / sum.a), sum.a) : float4(0.0, 0.0, 0.0, 0.0);
}
