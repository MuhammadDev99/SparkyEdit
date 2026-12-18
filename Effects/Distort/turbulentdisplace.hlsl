// Turbulent Displace: animated curl + fBm organic displacement with spill-out padding.
// sparky:pad
// sparky:frame
//
// values : x Amount (%)  y Scale  z Complexity (1..8)  w Speed (%)
// values2: x Edge Mode (0=Clamp, 1=Transparent)  w/values3.x pad room (reserved)

float4 Effect(EffectInput e)
{
    float amt = max(e.values.x / 100.0, 0.0) * 0.08;
    if (amt < 0.0001)
        return e.color;

    float scale = max(e.values.y, 0.2);
    int   oct   = (int)clamp(e.values.z + 0.5, 1.0, 8.0);
    float t     = e.time * max(e.values.w / 100.0, 0.0) * 0.5;
    bool  trans = e.values2.x > 0.5;
    bool  room  = e.values2.w > 0.0 || e.values3.x > 0.0;

    float2 p = SpCentered(e.uv, e.aspect) * scale;
    float2 c = SpCurl(p, t);
    float  f = SpFbm(p + float2(t * 0.4, -t * 0.3), oct) - 0.5;
    float2 disp = (c * 0.65 + float2(f, -f) * 0.7) * amt;
    disp.y *= e.aspect;

    float2 q = e.uv + disp;
    bool   on = q.x >= 0.0 && q.x <= 1.0 && q.y >= 0.0 && q.y <= 1.0;
    if ((room || trans) && !on)
        return float4(0.0, 0.0, 0.0, 0.0);
    return Fetch(saturate(q));
}
