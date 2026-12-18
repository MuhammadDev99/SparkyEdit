// Prismatic Rainbow Veil: silky spectral prism light leak.
// values : x Intensity (%)   y Scale   z Speed (%)   w Angle (deg)
// values2: x Spread (%)      y Warmth (%)
// sparky:frame
// sparky:pointwise

float4 Effect(EffectInput e)
{
    float inten  = e.values.x / 100.0;
    float scale  = e.values.y;
    float spd    = e.values.z / 100.0;
    float ang    = radians(e.values.w);
    float spread = saturate(e.values2.x / 100.0);
    float warmth = e.values2.y / 100.0;

    float2 p = SpRotate(SpCentered(e.uv, e.aspect), ang);
    float  t = e.time * spd * 0.35;

    float  w = SpFbm(p * scale + float2(t, -t * 0.5), 3);
    float  band = exp(-pow((p.x + (w - 0.5) * 0.35) / (0.15 + spread * 0.45), 2.0));
    float3 prism = SpPalette(p.x * scale * 0.65 + w * 0.8 + t * 0.2, float3(0.5, 0.5, 0.5), float3(0.5, 0.5, 0.5), float3(1.0, 1.0, 1.0), float3(0.0, 0.33, 0.67));

    prism.r *= 1.0 + warmth * 0.25;
    prism.b *= 1.0 - warmth * 0.22;

    float3 rgb = SpBlendScreen(e.color.rgb, saturate(prism * band * inten * e.color.a));
    rgb = SpDither8(rgb, SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
