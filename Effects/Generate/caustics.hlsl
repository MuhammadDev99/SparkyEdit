// Water Caustics: dual-layer animated caustic ridges with underwater refraction.
// sparky:frame
//
// values  : rgba Color
// values2 : x Scale  y Speed (%)  z Intensity (%)  w Sharpness (%)
// values3 : x Refract (%)  y Chromatic (%)

float CausticPattern(float2 p, float t, float sharp)
{
    float2 q = p;
    float v1 = sin(q.x * 1.7 + t + sin(q.y * 1.4 - t * 0.8));
    float v2 = sin(q.y * 1.9 - t * 1.1 + cos(q.x * 1.5 + t * 0.7));
    float v3 = sin((q.x + q.y) * 1.3 + t * 0.9);
    float c  = 1.0 - abs(v1 + v2 + v3) / 3.0;
    return pow(saturate(c), lerp(2.0, 7.5, sharp));
}

float4 Effect(EffectInput e)
{
    float inten = max(e.values2.z / 100.0, 0.0);
    float refr  = saturate(e.values3.x / 100.0) * 0.025;
    if (inten < 0.002 && refr < 0.0002)
        return e.color;

    float scale = max(e.values2.x, 0.5);
    float spd   = max(e.values2.y / 100.0, 0.0) * 1.8;
    float sharp = saturate(e.values2.w / 100.0);
    float chrm  = saturate(e.values3.y / 100.0) * 0.08;

    float2 p = (e.uv - 0.5) * float2(e.aspect, 1.0) * scale;
    float  t = e.time * spd;

    float cR = CausticPattern(p + float2( chrm, 0.0), t, sharp);
    float cG = CausticPattern(p, t, sharp);
    float cB = CausticPattern(p - float2( chrm, 0.0), t, sharp);

    float2 rOff = float2(cR - cB, cG - 0.35) * refr;
    float4 src  = Fetch(saturate(e.uv + rOff));

    float3 caus = float3(cR, cG, cB) * e.values.rgb * inten;
    return float4(saturate(src.rgb + caus), src.a);
}
