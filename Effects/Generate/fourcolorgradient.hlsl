// 4-Color Gradient: animated 4-corner mesh gradient (15 floats total).
// sparky:frame
//
// values  : rgba Top Left
// values2 : rgba Top Right
// values3 : rgba Bottom Left
// values4 : x 4th Corner Hue (deg)  y Motion Speed (%)  z Blend (%)

float3 HueToRgb(float hueDeg)
{
    float h = frac(hueDeg / 360.0) * 6.0;
    float3 rgb = saturate(abs(fmod(h + float3(0.0, 4.0, 2.0), 6.0) - 3.0) - 1.0);
    return lerp(float3(0.95, 0.95, 0.95), rgb, 0.88);
}

float4 Effect(EffectInput e)
{
    float blend = saturate(e.values4.z / 100.0);
    if (blend < 0.002)
        return e.color;

    float spd = max(e.values4.y / 100.0, 0.0) * 0.8;
    float t   = e.time * spd;

    float2 p0 = float2(0.15, 0.15) + float2(cos(t * 1.1),       sin(t * 0.9)) * 0.14;
    float2 p1 = float2(0.85, 0.15) + float2(sin(t * 0.8 + 1.4), cos(t * 1.2)) * 0.14;
    float2 p2 = float2(0.15, 0.85) + float2(cos(t * 0.9 + 2.7), sin(t * 1.0)) * 0.14;
    float2 p3 = float2(0.85, 0.85) + float2(sin(t * 1.2 + 4.1), cos(t * 0.8)) * 0.14;

    float2 d0 = (e.uv - p0) * float2(e.aspect, 1.0);
    float2 d1 = (e.uv - p1) * float2(e.aspect, 1.0);
    float2 d2 = (e.uv - p2) * float2(e.aspect, 1.0);
    float2 d3 = (e.uv - p3) * float2(e.aspect, 1.0);

    float w0 = 1.0 / (dot(d0, d0) + 0.12);
    float w1 = 1.0 / (dot(d1, d1) + 0.12);
    float w2 = 1.0 / (dot(d2, d2) + 0.12);
    float w3 = 1.0 / (dot(d3, d3) + 0.12);

    float3 c0 = e.values.rgb;
    float3 c1 = e.values2.rgb;
    float3 c2 = e.values3.rgb;
    float3 c3 = HueToRgb(e.values4.x);

    float3 grad = (c0 * w0 + c1 * w1 + c2 * w2 + c3 * w3) / max(w0 + w1 + w2 + w3, 1e-4);
    float3 outc = lerp(e.color.rgb, saturate(grad), blend);
    return float4(outc, e.color.a);
}
