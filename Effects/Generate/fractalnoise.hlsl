// Fractal Noise: animated clouds, ridged energy, and turbulence with domain warp and Screen/Replace mix.
// sparky:pointwise
// sparky:frame
//
// values  : x Style (0=Clouds, 1=Ridged, 2=Turbulence)  y Scale  z Detail (1..8)  w Speed (%)
// values2 : x Contrast (%)  y Warp (%)  z Mix (%)
// values3 : rgba Color

float4 Effect(EffectInput e)
{
    int   style = (int)(e.values.x + 0.5);
    float scale = max(e.values.y, 0.2);
    int   oct   = (int)clamp(e.values.z + 0.5, 1.0, 8.0);
    float t     = e.time * max(e.values.w / 100.0, 0.0) * 0.4;
    float cont  = max(e.values2.x / 100.0, 0.1);
    float warp  = saturate(e.values2.y / 100.0) * 1.2;
    float mixA  = saturate(e.values2.z / 100.0);

    float2 p = SpCentered(e.uv, e.aspect) * scale + float2(t * 0.6, -t * 0.35);
    if (warp > 0.001)
        p = SpDomainWarp(p, warp, t);

    float n = 0.0;
    if (style == 1)
        n = SpRidged(p, oct);
    else if (style == 2)
        n = SpTurbulence(p, oct);
    else
        n = SpFbm(p, oct);

    n = saturate(SpContrast(n.xxx, cont, 0.5).x);
    float3 noiseCol = n * e.values3.rgb;

    float3 screen = SpBlendScreen(e.color.rgb, noiseCol);
    float3 outRgb = lerp(noiseCol, screen, mixA);
    outRgb = SpDither8(outRgb, SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(outRgb, mixA > 0.001 ? e.color.a : 1.0);
}
