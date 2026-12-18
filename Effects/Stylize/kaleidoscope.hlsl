// Kaleidoscope: radial wedge mirroring with spin, zoom, and mirrored edge wrap.
// sparky:frame
//
// values  : x Segments  y Rotation (deg)  z Spin Speed (deg/s)  w Zoom (%)
// values2 : xy Centre (uv)

float4 Effect(EffectInput e)
{
    float segs = max(round(e.values.x), 2.0);
    float rot  = radians(e.values.y + e.values.z * e.time);
    float zoom = max(e.values.w / 100.0, 0.1);

    float2 p = (e.uv - e.values2.xy) * float2(e.aspect, 1.0);
    p = SpRotate(p, rot) / zoom;
    p = SpKaleido(p, segs);
    p = SpRotate(p, -rot);

    float2 uv = p / float2(e.aspect, 1.0) + e.values2.xy;
    float2 q  = 1.0 - abs(float2(SpMod(uv.x, 2.0), SpMod(uv.y, 2.0)) - 1.0);
    return Fetch(q);
}
