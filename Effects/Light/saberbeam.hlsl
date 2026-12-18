// Saber Energy Beam: blazing energy beam between two points with turbulent flames.
// values : xyzw Core Color
// values2: xy Start (0..1)   zw End (0..1)
// values3: x Thickness (%)   y Glow (%)   z Turbulence (%)   w Speed (%)
// values4: x Preset (0..3)
// sparky:frame
// sparky:pointwise

float4 Effect(EffectInput e)
{
    float2 a = (e.values2.xy - 0.5) * float2(e.aspect, 1.0);
    float2 b = (e.values2.zw - 0.5) * float2(e.aspect, 1.0);
    float2 p = SpCentered(e.uv, e.aspect);

    float thick = lerp(0.004, 0.032, saturate(e.values3.x / 100.0));
    float glow  = e.values3.y / 100.0;
    float turb  = e.values3.z / 100.0;
    float spd   = e.values3.w / 100.0;
    int   pres  = clamp((int)(e.values4.x + 0.5), 0, 3);

    float t = e.time * spd;
    float2 ab = b - a;
    float  proj = clamp(dot(p - a, ab) / max(dot(ab, ab), 1e-5), 0.0, 1.0);
    float2 closest = a + ab * proj;
    float  d = length(p - closest);

    float flame = SpFbm(float2(proj * 8.0 - t * 2.2, d * 12.0 - t * 1.4), 3) * 0.035 * turb;
    float dTurb = max(d - flame * exp(-d * 10.0), 0.0);

    float core = exp(-(d * d) / (thick * thick * 0.35));
    float halo = exp(-dTurb / (thick * 2.8)) * 0.75 + exp(-dTurb / (thick * 8.0)) * 0.35;

    float3 beamCol = e.values.rgb;
    if (pres == 1) beamCol = float3(1.0, 0.42, 0.08);
    else if (pres == 2) beamCol = float3(0.45, 0.78, 1.0);
    else if (pres == 3) beamCol = float3(0.95, 0.18, 0.85);

    float3 saber = beamCol * halo * glow + lerp(beamCol, float3(1.0, 1.0, 1.0), 0.88) * core * (0.8 + 0.6 * glow);
    float3 rgb = SpBlendScreen(e.color.rgb, saturate(saber * e.color.a));
    rgb = SpDither8(rgb, SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
