// Lens Flare: linear-HDR optical flare with starburst, anamorphic streak, and chromatic iris ghosts.
// sparky:pointwise
// sparky:frame
//
// values  : xy Source (uv)  z Intensity (%)  w Scale (%)
// values2 : x Anamorphic (%)  y Ghosts (%)  z Rays (%)
// values3 : rgba Color

float FlareRing(float2 p, float2 pos, float r, float w)
{
    float d = abs(length(p - pos) - r);
    return smoothstep(w, 0.0, d);
}

float FlareDisc(float2 p, float2 pos, float r)
{
    return smoothstep(r, r * 0.2, length(p - pos));
}

float4 Effect(EffectInput e)
{
    float intensity = max(e.values.z / 100.0, 0.0);
    if (intensity < 0.001)
        return e.color;

    float scale = max(e.values.w / 100.0, 0.1);
    float anam  = max(e.values2.x / 100.0, 0.0);
    float ghost = max(e.values2.y / 100.0, 0.0);
    float rays  = max(e.values2.z / 100.0, 0.0);

    float2 p   = SpCentered(e.uv, e.aspect);
    float2 src = SpCentered(e.values.xy, e.aspect);
    float2 d   = (p - src) / scale;
    float  r   = length(d);
    float  ang = atan2(d.y, d.x);

    float core = exp(-r * 14.0) * 1.4 + exp(-r * 4.5) * 0.45;
    float star = pow(abs(cos(ang * 3.0)), 14.0) * exp(-r * 5.0) * rays;
    float streak = exp(-abs(d.y) * 55.0) * exp(-abs(d.x) * 2.2) * anam * 0.9;

    float3 tintLin = SpSrgbToLinear(max(e.values3.rgb, 0.0));
    float3 flare = (core + star + streak) * tintLin;

    if (ghost > 0.001)
    {
        float2 axis = -src;
        float3 g = 0.0;
        g += float3(0.35, 0.65, 1.00) * FlareDisc(p, src + axis * 0.45, 0.045 * scale) * 0.22;
        g += float3(1.00, 0.55, 0.30) * FlareRing(p, src + axis * 0.85, 0.08 * scale, 0.015 * scale) * 0.28;
        g += float3(0.40, 0.95, 0.70) * FlareDisc(p, src + axis * 1.25, 0.065 * scale) * 0.18;
        g += float3(0.75, 0.45, 1.00) * FlareRing(p, src + axis * 1.65, 0.12 * scale, 0.02 * scale) * 0.24;
        g += float3(1.00, 0.80, 0.40) * FlareDisc(p, src + axis * 1.95, 0.03 * scale) * 0.30;
        flare += SpSrgbToLinear(g) * ghost;
    }

    float3 srcLin = SpSrgbToLinear(max(e.color.rgb, 0.0));
    float3 litLin = srcLin + flare * intensity;

    const float kneeTop = 0.8;
    float3 over = max(litLin - kneeTop, 0.0);
    litLin = min(litLin, kneeTop) + (1.0 - kneeTop) * (1.0 - exp(-over / (1.0 - kneeTop)));

    float3 rgb = SpDither8(SpLinearToSrgb(max(litLin, 0.0)), SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
