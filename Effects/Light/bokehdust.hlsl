// Golden Bokeh Dust: drifting multi-layer parallax bokeh orbs.
// values : xyzw Color 1
// values2: xyzw Color 2
// values3: x Density (%)   y Orb Size (%)   z Speed (%)   w Intensity (%)
// values4: x Softness (%)
// sparky:frame
// sparky:pointwise

float3 BokehLayer(float2 uv, float scale, float t, float dens, float sizeMul, float soft, float3 c1, float3 c2)
{
    float2 p = uv * scale + float2(t * 0.22, -t * 0.35);
    float2 id = floor(p);
    float2 f  = frac(p) - 0.5;

    float h1 = SpHash12(id);
    float2 h2 = SpHash22(id + 13.7);
    float active = step(1.0 - dens * 0.45, h1);

    float2 center = (h2 - 0.5) * 0.45 + float2(sin(t + h1 * 6.0), cos(t * 0.8 + h1 * 6.0)) * 0.08;
    float  rad = lerp(0.10, 0.28, h1) * sizeMul;
    float  d   = length(f - center);
    float  orb = 1.0 - smoothstep(rad * (1.0 - soft), rad, d);
    float  twinkle = 0.65 + 0.35 * sin(t * 2.5 + h1 * 12.0);
    float3 col = lerp(c1, c2, h2.x);
    return col * orb * active * twinkle;
}

float4 Effect(EffectInput e)
{
    float dens    = saturate(e.values3.x / 100.0);
    float sizeMul = lerp(0.45, 1.35, saturate(e.values3.y / 100.0));
    float spd     = e.values3.z / 100.0;
    float inten   = e.values3.w / 100.0;
    float soft    = saturate(e.values4.x / 100.0) * 0.65 + 0.1;

    float t = e.time * spd * 0.65;
    float2 p = float2(e.uv.x * e.aspect, e.uv.y);

    float3 b =
        BokehLayer(p, 4.5,  t * 1.1, dens, sizeMul, soft, e.values.rgb, e.values2.rgb) * 0.85 +
        BokehLayer(p + float2(0.3, 0.7), 8.0,  t * 0.7, dens, sizeMul, soft, e.values2.rgb, e.values.rgb) * 0.65 +
        BokehLayer(p + float2(0.8, 0.2), 14.0, t * 0.4, dens, sizeMul, soft, e.values.rgb, e.values2.rgb) * 0.45;

    float3 rgb = SpBlendScreen(e.color.rgb, saturate(b * inten * e.color.a));
    rgb = SpDither8(rgb, SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
